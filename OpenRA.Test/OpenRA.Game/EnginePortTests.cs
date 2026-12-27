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
using System.Linq;
using NUnit.Framework;
using OpenRA.Mods.Common.Warheads;
using OpenRA.Network;

namespace OpenRA.Test
{
	[TestFixture]
	sealed class EnginePortTests
	{
		[Test]
		public void SpeedKeepsFractionalFrameTime()
		{
			var speed = FieldLoader.Load<GameSpeed>(new MiniYaml(null,
			[
				new MiniYamlNode("Name", "fast"),
				new MiniYamlNode("OrderLatency", "3"),
				new MiniYamlNode("Timestep", "40"),
				new MiniYamlNode("SpeedPercent", "120")
			]));

			Assert.That(Enumerable.Range(0, 30).Sum(frame => speed.FrameInterval(frame, speed.Timestep)), Is.EqualTo(1000));
			Assert.That(speed.FramesIn(1000, 3), Is.EqualTo(10));
			Assert.That(speed.Timestep, Is.EqualTo(40));
		}

		[TestCase(10, 2, 75, 2, 7000)]
		[TestCase(10, 0, 0, 4, 0)]
		[TestCase(1, 0, 50, 20, 500)]
		[TestCase(-3, 5, 50, 20, -1500)]
		public void DamageUsesThousandthsAndKeepsImmunityAndHealing(int damage, int bonus, int percent, int armor, long expected)
		{
			var hit = FieldLoader.Load<TargetDamageWarhead>(new MiniYaml(null, [new MiniYamlNode("Damage", damage.ToStringInvariant())]));
			Assert.That(hit.ResolveDamage(bonus, [percent], 100, armor).MilliValue, Is.EqualTo(expected));
		}

		[Test]
		public void RecoveryFrameRoundTripChecksTheControllerAndFrame()
		{
			var frame = new RecoveryFrame(12, [3, -1], [[1, 2], []]);
			var data = RecoveryIO.Encode(frame.Write);
			using var reader = new BinaryReader(new MemoryStream(data));
			var restored = RecoveryFrame.Read(reader, [3, 4], 12);
			RecoveryIO.RequireEnd(reader);
			Assert.That(restored.Controllers, Is.EqualTo(frame.Controllers));
			Assert.That(restored.Packets, Is.EqualTo(frame.Packets));

			reader.BaseStream.Position = 0;
			Assert.Throws<InvalidDataException>(() => RecoveryFrame.Read(reader, [3, 4], 13));
			reader.BaseStream.Position = 0;
			Assert.Throws<InvalidDataException>(() => RecoveryFrame.Read(reader, [1, 4], 12));
		}

		[Test]
		public void RecoveryProtocolPreservesAttemptAndRejectsTruncation()
		{
			var packet = RecoveryWire.Packet(RecoveryOp.Ready, 7, 2, w => w.Write(125));
			using var reader = RecoveryWire.Open(packet, 0, out var op, out var epoch, out var attempt);
			Assert.That((op, epoch, attempt), Is.EqualTo((RecoveryOp.Ready, 7, 2)));
			Assert.That(reader.ReadInt32(), Is.EqualTo(125));
			RecoveryIO.RequireEnd(reader);
			Assert.Throws<InvalidDataException>(() => RecoveryWire.Open(packet[..9], 0, out _, out _, out _));
		}

		[Test]
		public void PingIsLocalToTheConnection()
		{
			var client = new Session.Client { Index = 4, State = Session.ClientState.Ready };
			client.UpdatePing(42);
			Assert.That(client.AveragePing, Is.EqualTo(42));
			Assert.That(client.Serialize().Value.Nodes.Select(n => n.Key), Does.Not.Contain("averagePing").And.Not.Contain("pingExpires"));
			client.State = Session.ClientState.Disconnected;
			Assert.That(client.AveragePing, Is.Null);
		}

		[Test]
		public void InvalidMinimapScaleIsRejected()
		{
			var invalid = new MiniYaml(null, [new MiniYamlNode("MinimapVerticalScale", "0")]);
			Assert.Throws<YamlException>(() => new MapGrid(invalid));
		}

#if !IRONPOINTX
		[Test]
		public void StandaloneGameRejectsPackageBoundRecordingsBeforeLookingUpTheMap()
		{
			Assert.That(MapTransfer.Compatible(null, "uid", "exact packages", null, out var error), Is.False);
			Assert.That(error, Is.Not.Empty);
		}
#endif
	}
}
