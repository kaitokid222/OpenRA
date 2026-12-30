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

using System.IO;
using NUnit.Framework;
using OpenRA.FileFormats;
using OpenRA.Network;

namespace OpenRA.Test
{
	[TestFixture]
	sealed class ReplayConnectionTest
	{
		static ReplayConnection ReadReplay(int finalGameTick, params (int Client, byte[] Packet)[] packets)
		{
			var lobby = new Session();
			lobby.Clients.Add(new Session.Client { Index = 1, Slot = "A" });
			lobby.Clients.Add(new Session.Client { Index = 2, Slot = "B" });
			lobby.Clients.Add(new Session.Client { Index = 3, Slot = "C", Bot = "normal" });

			const string Speeds = "DefaultSpeed: normal\nSpeeds:\n\tnormal:\n\t\tName: normal\n\t\tTimestep: 40\n\t\tOrderLatency: 3";
			var gameSpeeds = FieldLoader.Load<GameSpeeds>(new MiniYaml(null, MiniYaml.FromString(Speeds, "test")));
			var path = Path.GetTempFileName();
			try
			{
				using (var writer = new BinaryWriter(File.Create(path)))
				{
					void Write(int client, byte[] packet)
					{
						writer.Write(client);
						writer.Write(packet.Length);
						writer.Write(packet);
					}

					Write(0, new OrderPacket([Order.FromTargetString("SyncInfo", lobby.Serialize(), true)]).Serialize(0));
					Write(0, new OrderPacket([Order.FromTargetString("StartGame", "", true)]).Serialize(0));
					foreach (var (client, packet) in packets)
						Write(client, packet);

					new ReplayMetadata(new GameInformation { FinalGameTick = finalGameTick }).Write(writer);
				}

				return new ReplayConnection(path, gameSpeeds);
			}
			finally
			{
				File.Delete(path);
			}
		}

		static byte[] Orders(int frame) => new OrderPacket([]).Serialize(frame);

		static byte[] Disconnect(int frame, int client)
		{
			using var stream = new MemoryStream();
			using var writer = new BinaryWriter(stream);
			writer.Write(frame);
			writer.Write((byte)OrderType.Disconnect);
			writer.Write(client);
			return stream.ToArray();
		}

		[Test]
		public void InterruptedReplayEndsAtLastCompleteFrame()
		{
			using var replay = ReadReplay(0, (1, Orders(1)), (2, Orders(1)), (1, Orders(2)),
				(1, Orders(3)), (2, Orders(2)), (1, OrderIO.SerializeSync((2, 123, 0))));
			Assert.That(replay.TickCount, Is.EqualTo(2));
			Assert.That(replay.FinalGameTick, Is.Zero);
		}

		[Test]
		public void DisconnectedClientDoesNotLimitTheRemainingPlayer()
		{
			using var replay = ReadReplay(0, (1, Orders(1)), (2, Orders(1)), (0, Disconnect(2, 2)),
				(1, Orders(2)), (1, Orders(3)));
			Assert.That(replay.TickCount, Is.EqualTo(3));
		}

		[Test]
		public void TrailingDisconnectCompletesTheLastFrame()
		{
			using var replay = ReadReplay(0, (1, Orders(1)), (2, Orders(1)), (1, Orders(2)),
				(0, Disconnect(2, 2)), (1, OrderIO.SerializeSync((2, 456, 2))));
			Assert.That(replay.TickCount, Is.EqualTo(2));
		}

		[Test]
		public void MissingFirstOrderLeavesNoCompleteFrame()
		{
			using var replay = ReadReplay(0, (1, Orders(1)));
			Assert.That(replay.TickCount, Is.Zero);
		}

		[Test]
		public void FinishedReplayRetainsItsRecordedLength()
		{
			using var replay = ReadReplay(5, (1, Orders(1)), (2, Orders(1)), (1, Orders(2)), (2, Orders(2)), (1, Orders(3)));
			Assert.That(replay.TickCount, Is.EqualTo(3));
			Assert.That(replay.FinalGameTick, Is.EqualTo(5));
		}
	}
}
