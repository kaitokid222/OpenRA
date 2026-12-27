// Copyright (c) The OpenRA Developers and Contributors. GPL-3.0-or-later; see COPYING.
using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using OpenRA.Server;

namespace OpenRA.Network
{
	// An immutable, complete network frame. Indexes into both arrays always use
	// the initial lobby order, even after a slot loses its transport connection.
	sealed class RecoveryFrame
	{
		public readonly int Number;
		public readonly int[] Controllers;
		public readonly byte[][] Packets;

		public RecoveryFrame(int number, int[] controllers, byte[][] packets)
		{
			Number = number;
			Controllers = controllers;
			Packets = packets;
		}

		public void Write(BinaryWriter writer)
		{
			writer.Write(Number);
			writer.Write((byte)Packets.Length);
			for (var i = 0; i < Packets.Length; i++)
			{
				writer.Write(Controllers[i]);
				writer.Write(Packets[i].Length);
				writer.Write(Packets[i]);
			}
		}

		public static void ValidateOrders(byte[] packet)
		{
			if (packet.Length == 0)
				return;

			using var reader = new BinaryReader(new MemoryStream(packet, false));
			while (reader.BaseStream.Position < packet.Length)
			{
				var order = Order.Deserialize(null, reader);
				if (order == null || order.Type != OrderType.Fields || string.IsNullOrEmpty(order.OrderString))
					throw new InvalidDataException("Invalid order in a world frame.");
			}
		}

		public static RecoveryFrame Read(BinaryReader reader, int[] slots, int expected)
		{
			var number = reader.ReadInt32();
			var count = reader.ReadByte();
			if (number != expected || count != slots.Length || count == 0)
				throw new InvalidDataException("Invalid recovery frame boundary.");

			var controllers = new int[count];
			var packets = new byte[count][];
			for (var i = 0; i < count; i++)
			{
				controllers[i] = reader.ReadInt32();
				if (controllers[i] < -1 || (controllers[i] >= 0 && !slots.Contains(controllers[i])))
					throw new InvalidDataException("Unknown controller.");

				packets[i] = RecoveryIO.ReadBytes(reader, reader.ReadInt32(), Connection.MaxOrderLength);
			}

			return new RecoveryFrame(number, controllers, packets);
		}
	}

	// The phase matches OrderManager.ProcessOrders: after all inputs and before
	// the first World.Tick of the network frame. The verifier also seals the end
	// of the full NetFrameInterval, where loading/committing is allowed.
	readonly struct RecoverySync
	{
		public readonly int Hash;
		public readonly ulong Defeats;
		public readonly bool Ended;
		public readonly int WorldTick;
		public readonly byte[] Seal;

		public RecoverySync(int hash, ulong defeats, bool ended, int worldTick, byte[] seal = null)
		{
			Hash = hash;
			Defeats = defeats;
			Ended = ended;
			WorldTick = worldTick;
			Seal = seal;
		}

		public bool Matches(RecoverySync other) => Hash == other.Hash && Defeats == other.Defeats &&
			Ended == other.Ended && WorldTick == other.WorldTick &&
			(Seal == null ? other.Seal == null : other.Seal != null && Seal.AsSpan().SequenceEqual(other.Seal));

		public void Write(BinaryWriter writer)
		{
			writer.Write(Hash);
			writer.Write(Defeats);
			writer.Write(Ended);
			writer.Write(WorldTick);
			writer.Write(Seal != null);
			if (Seal != null)
				writer.Write(Seal);
		}

		public static RecoverySync Read(BinaryReader reader)
		{
			return new RecoverySync(reader.ReadInt32(), reader.ReadUInt64(), reader.ReadBoolean(),
				reader.ReadInt32(), reader.ReadBoolean() ? RecoveryIO.ReadBytes(reader, 32, 32) : null);
		}
	}

	static class RecoveryIO
	{
		public static byte[] Encode(Action<BinaryWriter> write)
		{
			using var stream = new MemoryStream();
			using var writer = new BinaryWriter(stream, Encoding.UTF8, true);
			write(writer);
			writer.Flush();
			return stream.ToArray();
		}

		public static byte[] ReadBytes(BinaryReader reader, int length, int limit)
		{
			if (length < 0 || length > limit || length > reader.BaseStream.Length - reader.BaseStream.Position)
				throw new InvalidDataException("Invalid recovery payload length.");

			return reader.ReadBytes(length);
		}

		public static void RequireEnd(BinaryReader reader)
		{
			if (reader.BaseStream.Position != reader.BaseStream.Length)
				throw new InvalidDataException("Trailing data in recovery payload.");
		}
	}

	// A portable checkpoint is event-sourced. It contains the exact, immutable
	// initial state and every accepted input, including AI orders and empty lanes.
	// Loading it never instantiates a CLR type selected by a remote machine.
	sealed class RecoveryTimeline
	{
		const uint Signature = 0x52585049; // IPXR
		const int Format = 2;
		public const int MaxPackedBytes = 32 * 1024 * 1024;
		public const int MaxExpandedBytes = 128 * 1024 * 1024;
		public const int MaxFrames = 1000000;
		public const int MaxSlots = 64;
		public readonly string SessionData;
		public readonly int[] Slots;
		public readonly RecoveryFrame[] Frames;
		public readonly Dictionary<int, RecoverySync> Checks;
		public readonly RecoveryImage Image;
		public int Count => Frames.Length;

		public RecoveryTimeline(string session, int[] slots, RecoveryFrame[] frames, Dictionary<int, RecoverySync> checks, RecoveryImage image = null)
		{
			SessionData = session;
			Slots = slots;
			Frames = frames;
			Checks = checks;
			Image = image;
		}

		// Called on a background task before a new transfer. If the optional
		// image was damaged in storage, still reproduce the entire input log.
		// On the wire Unpack stays strict: never silently accept a changed blob.
		public byte[] PackValidated()
		{
			if (Image == null || (Checks.TryGetValue(Image.Frame, out var report) && Image.Matches(report.Seal)))
				return Pack();

			Log.Write("server", $"Ignoring damaged state image {Image.Frame}. Rebuilding from accepted commands.");
			return new RecoveryTimeline(SessionData, Slots, Frames, Checks).Pack();
		}

		public byte[] Pack()
		{
			var content = RecoveryIO.Encode(w =>
			{
				w.Write(Game.EngineVersion);
				w.Write(Game.ModData.Manifest.Id);
				w.Write(Game.ModData.Manifest.Metadata.Version);
				w.Write(ProtocolVersion.Orders);
				w.Write(SessionData);
				w.Write(Count);
				foreach (var frame in Frames)
				{
					frame.Write(w);
					var confirmed = Checks.TryGetValue(frame.Number, out var check);
					w.Write(confirmed);
					if (confirmed)
						check.Write(w);
					if (w.BaseStream.Length > MaxExpandedBytes - sizeof(int))
						throw new InvalidDataException("Recovery history exceeds the expanded size limit.");
				}

				// Omit the optional materialized representation when the archive
				// is close to its size limit. The complete journal remains loadable.
				if (Image != null && Image.Frame <= Count && Checks.TryGetValue(Image.Frame, out var report) &&
					report.Seal != null && w.BaseStream.Length + 8 + Image.Bytes.Length <= MaxExpandedBytes)
				{
					w.Write(Image.Frame);
					w.Write(Image.Bytes.Length);
					w.Write(Image.Bytes);
				}
				else
					w.Write(0);
			});

			var result = RecoveryIO.Encode(w =>
			{
				w.Write(Signature);
				w.Write(Format);
				w.Write(content.Length);
				w.Write(SHA256.HashData(content));
				using var stream = new DeflateStream(w.BaseStream, CompressionLevel.Fastest, true);
				stream.Write(content);
			});

			if (result.Length > MaxPackedBytes && Image != null)
				return new RecoveryTimeline(SessionData, Slots, Frames, Checks).Pack();

			if (result.Length > MaxPackedBytes)
				throw new InvalidDataException("Recovery history exceeds the compressed size limit.");
			return result;
		}

		public static RecoveryTimeline Unpack(byte[] packed, string expectedSession = null)
		{
			if (packed.Length > MaxPackedBytes)
				throw new InvalidDataException("Recovery payload exceeds the size limit.");

			using var header = new BinaryReader(new MemoryStream(packed, false));
			if (header.ReadUInt32() != Signature || header.ReadInt32() != Format)
				throw new InvalidDataException("Incompatible checkpoint format.");

			var length = header.ReadInt32();
			if (length < 1 || length > MaxExpandedBytes)
				throw new InvalidDataException("Invalid checkpoint size.");

			var digest = RecoveryIO.ReadBytes(header, 32, 32);
			using var stream = new DeflateStream(header.BaseStream, CompressionMode.Decompress);
			var content = new byte[length];
			var position = 0;
			while (position < length)
			{
				var read = stream.Read(content, position, length - position);
				if (read == 0)
					throw new EndOfStreamException("Truncated checkpoint.");

				position += read;
			}

			if (stream.ReadByte() != -1 || !SHA256.HashData(content).AsSpan().SequenceEqual(digest))
				throw new InvalidDataException("Checkpoint integrity check failed.");

			using var reader = new BinaryReader(new MemoryStream(content, false));
			if (reader.ReadString() != Game.EngineVersion || reader.ReadString() != Game.ModData.Manifest.Id ||
				reader.ReadString() != Game.ModData.Manifest.Metadata.Version || reader.ReadInt32() != ProtocolVersion.Orders)
				throw new InvalidDataException("Incompatible recovery build.");

			var serialized = reader.ReadString();
			if (serialized.Length > 1024 * 1024 || (expectedSession != null && serialized != expectedSession))
				throw new InvalidDataException("Unexpected recovery lobby.");

			var session = Session.Deserialize(serialized, "Recovery");
			var slots = session.NonBotClients.Select(c => c.Index).ToArray();
			var count = reader.ReadInt32();
			if (slots.Length < 1 || slots.Length > MaxSlots || slots.Any(s => s < 0) || slots.Distinct().Count() != slots.Length ||
				session.GlobalSettings.NetFrameInterval < 1 || session.GlobalSettings.NetFrameInterval > 32 ||
				count < 0 || count > MaxFrames || count > (length - reader.BaseStream.Position) / (6 + 8 * slots.Length))
				throw new InvalidDataException("Invalid recovery roster or timeline length.");

			var frames = new RecoveryFrame[count];
			var checks = new Dictionary<int, RecoverySync>();
			for (var i = 0; i < frames.Length; i++)
			{
				frames[i] = RecoveryFrame.Read(reader, slots, i + 1);
				if (reader.ReadBoolean())
					checks.Add(i + 1, RecoverySync.Read(reader));
			}

			RecoveryImage image = null;
			var at = reader.ReadInt32();
			if (at != 0)
			{
				image = new RecoveryImage(at, RecoveryIO.ReadBytes(reader, reader.ReadInt32(), RecoveryImage.MaxPackedBytes));
				if (!checks.TryGetValue(at, out var check) || !image.Matches(check.Seal))
					throw new InvalidDataException("Checkpoint image does not match the agreed state.");
			}

			RecoveryIO.RequireEnd(reader);
			return new RecoveryTimeline(serialized, slots, frames, checks, image);
		}
	}
}
