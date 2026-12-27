// Copyright (c) The OpenRA Developers and Contributors. GPL-3.0-or-later; see COPYING.
using System;
using System.Collections.Generic;
using System.IO;
using System.Runtime.CompilerServices;

[assembly: InternalsVisibleTo("OpenRA.Test")]
#if IRONPOINTX
[assembly: InternalsVisibleTo("IronPointX.SimulationTests")]
#endif

namespace OpenRA.Network
{
	sealed class RecoveryConnection : IConnection
	{
		public int LocalClientId => -1;
		public void StartGame() { }
		public void Send(int frame, IEnumerable<Order> orders) => throw new InvalidOperationException("Playback generated orders.");
		public void SendImmediate(IEnumerable<Order> orders) => throw new InvalidOperationException("Playback sent a message.");
		public void SendSync(int frame, int syncHash, ulong defeatState) { }
		public void Receive(OrderManager orderManager) { }
		public void Dispose() { }
	}

	readonly struct RecoveryProof
	{
		public readonly int Frame;
		public readonly RecoverySync Sync;
		public readonly byte[] Seal;

		RecoveryProof(int frame, RecoverySync sync, byte[] seal)
		{
			Frame = frame;
			Sync = sync;
			Seal = seal;
		}

		public static RecoveryProof Create(OrderManager manager)
		{
			if (manager.LocalFrameNumber != (manager.NetFrameNumber - 1) * manager.LobbyInfo.GlobalSettings.NetFrameInterval)
				throw new InvalidOperationException("Incomplete recovery tick.");

			return new RecoveryProof(manager.NetFrameNumber - 1, manager.LastRecoverySync, manager.World.RecoverySeal());
		}

		public bool Matches(RecoveryProof other) => Frame == other.Frame && Sync.Matches(other.Sync) &&
			Seal.AsSpan().SequenceEqual(other.Seal);

		public void Write(BinaryWriter writer)
		{
			writer.Write(Frame);
			Sync.Write(writer);
			writer.Write(Seal);
		}

		public static RecoveryProof Read(BinaryReader reader)
		{
			return new RecoveryProof(reader.ReadInt32(), RecoverySync.Read(reader), RecoveryIO.ReadBytes(reader, 32, 32));
		}
	}
}
