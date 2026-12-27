// Copyright (c) The OpenRA Developers and Contributors. GPL-3.0-or-later; see COPYING.
using System;
using System.IO;
using System.Security.Cryptography;
using OpenRA.Server;

namespace OpenRA.Network
{
	enum RecoveryOp : byte
	{
		// Client to server
		Input = 1, Sync, RequestBlocks, Progress, Ready, Failed, ImageBlock, Witness, WitnessUnavailable,

		// Server to client
		Bind = 20, Play, Freeze, Restore, Block, Commit, Abort, Wait, Finished, Fault, Handover, Restart, RequestImage, RequestWitness
	}

	static class RecoveryWire
	{
		public const int BlockSize = 48 * 1024;
		public const int ImageBlockSize = 8 * 1024;
		public const int Window = 4;
		public const int HeaderSize = 10;
		public const int MaxFrameBytes = (Connection.MaxOrderLength + 8) * RecoveryTimeline.MaxSlots + 5;

		public static byte[] Packet(RecoveryOp op, int epoch, int attempt, Action<BinaryWriter> payload = null)
		{
			var data = RecoveryIO.Encode(w =>
			{
				w.Write((byte)OrderType.Recovery);
				w.Write((byte)op);
				w.Write(epoch);
				w.Write(attempt);
				payload?.Invoke(w);
			});

			if (data.Length > Connection.MaxOrderLength)
				throw new InvalidDataException("Recovery packet exceeds the transport limit.");

			return data;
		}

		public static BinaryReader Open(byte[] data, int offset, out RecoveryOp op, out int epoch, out int attempt)
		{
			if (data.Length - offset < HeaderSize || data.Length - offset > Connection.MaxOrderLength ||
				data[offset] != (byte)OrderType.Recovery)
				throw new InvalidDataException("Invalid control packet.");

			var reader = new BinaryReader(new MemoryStream(data, offset + 1, data.Length - offset - 1, false));
			op = (RecoveryOp)reader.ReadByte();
			epoch = reader.ReadInt32();
			attempt = reader.ReadInt32();
			return reader;
		}

		public static void SendFrame(int epoch, int attempt, RecoveryFrame frame, Action<byte[]> send)
		{
			var bytes = RecoveryIO.Encode(frame.Write);
			for (var offset = 0; offset < bytes.Length; offset += BlockSize)
				send(Packet(RecoveryOp.Play, epoch, attempt, w =>
				{
					w.Write(frame.Number);
					w.Write(bytes.Length);
					w.Write(offset);
					w.Write(bytes, offset, Math.Min(bytes.Length - offset, BlockSize));
				}));
		}

		public static byte[] ReplayData(RecoveryFrame frame)
		{
			return RecoveryIO.Encode(w =>
			{
				w.Write(frame.Number);
				w.Write((byte)OrderType.RecoveryFrame);
				frame.Write(w);
			});
		}

		public static RecoveryFrame ReadReplay(byte[] packet, OrderManager manager)
		{
			using var reader = new BinaryReader(new MemoryStream(packet, 5, packet.Length - 5, false));
			var frame = RecoveryFrame.Read(reader, manager.RecoverySlots, manager.NextRecoveryFrame);
			RecoveryIO.RequireEnd(reader);
			if (BitConverter.ToInt32(packet) != frame.Number)
				throw new InvalidDataException("Invalid replay frame number.");

			return frame;
		}
	}

	// Bound both allocation and transfer. A client requests the next small
	// window only after consuming the previous one. Retry from the first gap.
	sealed class RecoveryDownload
	{
		readonly byte[] bytes;
		readonly byte[] expected;
		public int NextBlock { get; private set; }
		public int Count => (bytes.Length + RecoveryWire.BlockSize - 1) / RecoveryWire.BlockSize;
		public bool Complete => NextBlock == Count;

		public RecoveryDownload(int length, byte[] digest)
		{
			if (length < 1 || length > RecoveryTimeline.MaxPackedBytes || digest.Length != 32)
				throw new InvalidDataException("Invalid checkpoint transfer size.");

			bytes = new byte[length];
			expected = digest;
		}

		public bool Accept(int block, ReadOnlySpan<byte> data)
		{
			if (block < 0 || block >= Count)
				throw new InvalidDataException("Unknown checkpoint block.");

			var offset = block * RecoveryWire.BlockSize;
			var target = bytes.AsSpan(offset, Math.Min(RecoveryWire.BlockSize, bytes.Length - offset));
			if (target.Length != data.Length || (block < NextBlock && !target.SequenceEqual(data)))
				throw new InvalidDataException("Invalid checkpoint block.");

			if (block != NextBlock)
				return false;

			data.CopyTo(target);
			NextBlock++;
			return true;
		}

		public byte[] Finish()
		{
			if (!Complete || !SHA256.HashData(bytes).AsSpan().SequenceEqual(expected))
				throw new InvalidDataException("Incomplete or corrupt checkpoint transfer.");

			return bytes;
		}
	}
}
