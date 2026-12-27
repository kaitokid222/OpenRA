#region Copyright & License Information
/*
 * Copyright (c) The OpenRA Developers and Contributors
 * This file is part of OpenRA, which is free software. It is made
 * available to you under the terms of the GNU General Public License
 * as published by the Free Software Foundation, either version 3 of
 * the License, or (at your option) any later version. For more
 * information, see COPYING.
 */
#endregion

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using OpenRA.FileFormats;

namespace OpenRA.Network
{
	public sealed class ReplayRecorder
	{
		// Arbitrary value.
		const int CreateReplayFileMaxRetryCount = 128;

		public ReplayMetadata Metadata;
		internal string FilePath { get; private set; }
		BinaryWriter writer;
		readonly Func<string> chooseFilename;
		MemoryStream preStartBuffer = new();
		long historyStart;

		// Record build metadata only. Passwords, authentication challenges and
		// seat proofs must never be recoverable from a recording.
		static byte[] PublicHandshake(byte[] packet)
		{
			if (!OrderIO.TryParseOrderPacket(packet, out var orders))
				return null;

			var order = orders.Orders.GetOrders(null).FirstOrDefault();
			if (order == null)
				return null;

			string data;
			var mod = Game.ModData.Manifest;
			if (order.OrderString == "HandshakeRequest")
				data = new HandshakeRequest { Mod = mod.Id, Version = mod.Metadata.Version }.Serialize();
			else if (order.OrderString == "HandshakeResponse")
				data = new HandshakeResponse
				{
					Mod = mod.Id,
					Version = mod.Metadata.Version,
					OrdersProtocol = Server.ProtocolVersion.Orders,
					Client = new Session.Client()
				}.Serialize();
			else
				return null;

			var sanitized = new Order(order.OrderString, null, false)
			{
				Type = OrderType.Handshake,
				IsImmediate = true,
				TargetString = data
			};

			return new OrderPacket([sanitized]).Serialize(0);
		}

		static bool IsGameStart(byte[] data)
		{
			if (!OrderIO.TryParseOrderPacket(data, out var orders))
				return false;

			return orders.Frame == 0 && orders.Orders.GetOrders(null).Any(o => o.OrderString == "StartGame");
		}

		public ReplayRecorder(Func<string> chooseFilename)
		{
			this.chooseFilename = chooseFilename;

			writer = new BinaryWriter(preStartBuffer);
		}

		void StartSavingReplay(byte[] initialContent)
		{
			var filename = chooseFilename();
			var mod = Game.ModData.Manifest;
			var dir = Path.Combine(Platform.SupportDir, "Replays", mod.Id, mod.Metadata.Version);

			if (!Directory.Exists(dir))
				Directory.CreateDirectory(dir);

			FileStream file = null;
			var id = -1;
			while (file == null)
			{
				var fullFilename = Path.Combine(dir, id < 0 ? $"{filename}.orarep" : $"{filename}-{id}.orarep");
				id++;
				try
				{
					file = new FileStream(fullFilename, FileMode.CreateNew, FileAccess.Write, FileShare.None);
				}
				catch (IOException ex)
				{
					if (id > CreateReplayFileMaxRetryCount)
						throw new ArgumentException($"Error creating replay file \"{filename}.orarep\"", ex);
				}
			}

			FilePath = file.Name;
			file.Write(initialContent);
			writer = new BinaryWriter(file);
		}

		public void Receive(int clientID, byte[] data)
		{
			if (disposed) // TODO: This can be removed once NetworkConnection is fixed to dispose properly.
				return;

			if (data.Length > 4 && data[4] == (byte)OrderType.Handshake)
			{
				data = PublicHandshake(data);
				if (data == null)
					return;
			}

			var starting = preStartBuffer != null && IsGameStart(data);
			if (starting)
			{
				writer.Flush();
				var preStartData = preStartBuffer.ToArray();
				preStartBuffer = null;
				StartSavingReplay(preStartData);
			}

			writer.Write(clientID);
			writer.Write(data.Length);
			writer.Write(data);
			if (starting)
				historyStart = writer.BaseStream.Position;
		}

		internal void RecordFrame(RecoveryFrame frame)
		{
			Receive(0, RecoveryWire.ReplayData(frame));
		}

		// Rewind to just after the initial lobby and StartGame. A replay created
		// on rejoin or after rollback contains exactly one continuous branch.
		internal void ReplaceHistory(RecoveryTimeline history, IEnumerable<RecoveryFrame> suffix = null,
			IReadOnlyList<(int Hash, ulong Defeats)> reports = null)
		{
			if (historyStart == 0 || disposed)
				return;

			writer.Flush();
			writer.BaseStream.SetLength(historyStart);
			writer.BaseStream.Position = historyStart;
			foreach (var frame in history.Frames.Concat(suffix ?? []))
			{
				RecordFrame(frame);
				if (reports != null && frame.Number <= reports.Count)
				{
					var (hash, defeats) = reports[frame.Number - 1];
					Receive(0, OrderIO.SerializeSync((frame.Number, hash, defeats)));
				}
				else if (history.Checks.TryGetValue(frame.Number, out var sync))
					Receive(0, OrderIO.SerializeSync((frame.Number, sync.Hash, sync.Defeats)));
			}
		}

		public void ReceiveFrame(int clientID, int frame, byte[] data)
		{
			var ms = new MemoryStream(4 + data.Length);
			ms.Write(frame);
			ms.Write(data);
			Receive(clientID, ms.GetBuffer());
		}

		bool disposed;

		public void Dispose()
		{
			if (disposed)
				return;
			disposed = true;

			if (Metadata != null)
			{
				if (Metadata.GameInfo != null)
					Metadata.GameInfo.EndTimeUtc = DateTime.UtcNow;
				Metadata.Write(writer);
			}

			preStartBuffer?.Dispose();
			writer.Close();
		}
	}
}
