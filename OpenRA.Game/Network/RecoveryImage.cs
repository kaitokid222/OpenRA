// Copyright (c) The OpenRA Developers and Contributors. GPL-3.0-or-later; see COPYING.
using System;
using System.IO;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Threading.Tasks;

namespace OpenRA.Network
{
	// A candidate image has no power to create engine objects. The command
	// archive determines all object constructors and references. The worker
	// must independently reproduce the image at the same order boundary.
	sealed class RecoveryImage
	{
		internal const uint Signature = 0x53585049; // IPXS
		internal const int Format = 3;
		public const int MaxPackedBytes = 4 * 1024 * 1024;
		const int MaxExpandedBytes = 64 * 1024 * 1024;
		public readonly int Frame;
		public readonly byte[] Bytes;

		public RecoveryImage(int frame, byte[] bytes)
		{
			Frame = frame;
			Bytes = bytes;
		}

		public bool Matches(byte[] seal)
		{
			if (Bytes == null || Bytes.Length == 0 || Bytes.Length > MaxPackedBytes || seal?.Length != 32 || Frame <= 0)
				return false;

			try
			{
				using var stream = new DeflateStream(new MemoryStream(Bytes, false), CompressionMode.Decompress);
				using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
				var buffer = new byte[16384];
				var length = 0;
				int size;
				while ((size = stream.Read(buffer, 0, buffer.Length)) > 0)
				{
					if (length + size > MaxExpandedBytes)
						return false;

					hash.AppendData(buffer, 0, size);
					length += size;
				}

				// The frame, schema, mod, map and protocol are included in the seal.
				return length >= 32 && hash.GetHashAndReset().AsSpan().SequenceEqual(seal);
			}
			catch (Exception e) when (e is IOException || e is InvalidDataException)
			{
				return false;
			}
		}

		// Reuse a single writable buffer in steady state. Never write into a
		// buffer still owned by an asynchronous compressor.
		internal sealed class CaptureBuffer
		{
			readonly MemoryStream stream;
			readonly BinaryWriter writer;
			Task<RecoveryImage> packing;
			Task<byte[]> hashing;
			int frame;

			public CaptureBuffer(int capacity)
			{
				stream = new MemoryStream(Math.Min(MaxExpandedBytes, capacity));
				writer = new BinaryWriter(stream);
			}

			public bool Busy => (packing != null && !packing.IsCompleted) || (hashing != null && !hashing.IsCompleted);

			public void Capture(World world, int number)
			{
				if (Busy)
					throw new InvalidOperationException("Checkpoint buffer is still in use.");

				frame = number;
				packing = null;
				hashing = null;
				stream.SetLength(0);
				world.WriteRecoveryImage(writer, frame);
				writer.Flush();
			}

			public byte[] Seal() => SHA256.HashData(stream.GetBuffer().AsSpan(0, (int)stream.Length));

			public Task<byte[]> SealInBackground() => hashing ??= Task.Run(Seal);

			public Task<RecoveryImage> Pack(int requested)
			{
				if (frame != requested || frame <= 0 || stream.Length > MaxExpandedBytes)
					return null;

				var length = (int)stream.Length;
				var data = stream.GetBuffer();
				return packing ??= Task.Run(() =>
				{
					using var compressed = new MemoryStream();
					using (var zip = new DeflateStream(compressed, CompressionLevel.Fastest, true))
						zip.Write(data, 0, length);

					return compressed.Length <= MaxPackedBytes ? new RecoveryImage(requested, compressed.ToArray()) : null;
				});
			}
		}
	}
}
