// Copyright (c) The OpenRA Developers and Contributors. GPL-3.0-or-later; see COPYING.
using System;
using System.Collections.Generic;
using System.IO;

namespace OpenRA.Network
{
	public sealed partial class OrderManager
	{
		internal bool Rebuilding;
		internal RecoveryMetrics RecoveryStats;
		internal double LastSealMilliseconds;
		internal bool BackgroundSeals;
		internal System.Threading.Tasks.Task<byte[]> PendingSeal;
		public string RecoveryStatus { get; internal set; }
		public int RecoveryTarget { get; internal set; }
		public int LastRestoredFrame { get; internal set; }
		public int LastRollbackTicks { get; internal set; }

		internal void RecordConflict(int frame)
		{
			Log.WriteRecovery("client", $"Sync conflict at frame {frame}, local frame {NetFrameNumber - 1}.");
			if (generateSyncReport)
				syncReport.DumpSyncReport(frame);
		}

		internal RecoverySync LastRecoverySync;
		readonly Queue<int[]> recoveryControllers = new();
		int receivedFrame;
		internal int[] RecoverySlots { get; private set; }
		internal int NextRecoveryFrame => receivedFrame + 1;

		internal void ReceiveRecoveryFrame(RecoveryFrame frame)
		{
			if (frame.Number != NextRecoveryFrame || RecoverySlots.Length != frame.Packets.Length)
				throw new InvalidDataException("Non-contiguous recovery frame.");

			recoveryControllers.Enqueue(frame.Controllers);
			for (var i = 0; i < frame.Packets.Length; i++)
				ReceiveOrders(RecoverySlots[i], (frame.Number, new OrderPacket(new MemoryStream(frame.Packets[i], false))));
			receivedFrame++;
		}

		internal void ResumeInput(int lastAccepted)
		{
			if (lastAccepted < NetFrameNumber - 1 || lastAccepted > NetFrameNumber)
				throw new InvalidDataException("Invalid input resumption boundary.");

			sentOrdersFrame = lastAccepted;
		}

		internal void ResetForRecovery()
		{
			Rebuilding = true;
			localOrders.Clear();
			localImmediateOrders.Clear();
			pendingOrders.Clear();
			syncForFrame.Clear();
			processClientOrders.Clear();
			processClientsToRemove.Clear();
			recoveryControllers.Clear();
			LocalFrameNumber = NetFrameNumber = receivedFrame = sentOrdersFrame = 0;
			LastRecoverySync = default;
			PendingSeal = null;
			IsOutOfSync = false;
			tickScale = 1;
		}

		// Complete one network interval. This is the only fast-forward path used
		// by both the dedicated verifier and a client catching up in the background.
		internal void ReplayFrame(RecoveryFrame frame, Dictionary<int, RecoverySync> checks)
		{
			if (!Rebuilding || frame.Number != NetFrameNumber)
				throw new InvalidOperationException("Invalid reconstruction boundary.");

			ReceiveRecoveryFrame(frame);
			for (var i = 0; i < LobbyInfo.GlobalSettings.NetFrameInterval; i++)
			{
				if (!TryTick())
					throw new InvalidDataException("Incomplete recovery frame.");

				World.Tick();
			}

			if (checks != null && checks.TryGetValue(frame.Number, out var expected) && !LastRecoverySync.Matches(expected))
				throw new InvalidDataException($"Checkpoint mismatch at frame {frame.Number}.");
		}
	}
}
