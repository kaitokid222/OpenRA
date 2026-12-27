// Copyright (c) The OpenRA Developers and Contributors. GPL-3.0-or-later; see COPYING.
using System;
using System.Collections.Generic;
using System.IO;
using System.Runtime.InteropServices;
using OpenRA.Activities;
using OpenRA.Network;
using OpenRA.Server;

namespace OpenRA
{
	// Additional deterministic state that is intentionally absent from the legacy
	// replay checksum. Implementations must not include local/UI/bot planning data.
	public interface IRecoveryState
	{
		void WriteRecoveryState(BinaryWriter writer);
	}

	public interface ISubstituteOrders
	{
		bool Allows(Player player, Order order);
	}

	public sealed partial class World
	{
		readonly Dictionary<int, int> controllers = [];
		int endGameSteps;

		public bool HasRecovery => LobbyInfo.GlobalSettings.RecoveryInterval > 0;
		public bool Rebuilding => IsReplay || Game.IsReconstructing || OrderManager.Rebuilding;

		// A delayed objective result is part of the world. A wall clock can
		// finish the same game at different frames on a stalled peer, and
		// will not even run when the verifier plays back at full speed.
		public void ScheduleRecoveryEnd(int milliseconds)
		{
			if (IsGameOver)
				return;

			var step = Math.Max(1, Timestep);
			var ticks = (int)Math.Max(1, ((long)milliseconds + step - 1) / step);
			if (endGameSteps == 0 || ticks < endGameSteps)
				endGameSteps = ticks;
		}

		public int ControllerFor(Session.Client client)
		{
			var source = client.IsBot ? client.BotControllerClientIndex : client.Index;
			return controllers.TryGetValue(source, out var controller) ? controller : source;
		}

		public bool LocallyControlled(Player player)
		{
			if (Rebuilding || player.WinState != WinState.Undefined)
				return false;

			var source = player.InitialController;
			return (controllers.TryGetValue(source, out var owner) ? owner : source) == OrderManager.Connection.LocalClientId;
		}

		public bool UnderSubstituteControl(Player player)
		{
			return HasRecovery && !player.IsBot && player.Playable &&
				controllers.TryGetValue(player.ClientIndex, out var id) && id >= 0 && id != player.ClientIndex;
		}

		internal void SetControllers(int[] slots, int[] assignments)
		{
			for (var i = 0; i < slots.Length; i++)
				controllers[slots[i]] = assignments[i];
		}

		static void WriteActivity(BinaryWriter writer, Activity activity)
		{
			for (var current = activity; current != null; current = current.NextActivity)
			{
				writer.Write(current.GetType().FullName);
				writer.Write((byte)current.State);
				WriteActivity(writer, current.RecoveryChild);
			}

			writer.Write(string.Empty);
		}

		internal RecoveryImage.CaptureBuffer CapturedImage { get; private set; }

		// Positive numbers identify the order boundary. A negative number
		// identifies the proof after the last world tick of the interval.
		internal byte[] RecoverySeal() => CaptureRecoveryImage(-OrderManager.NetFrameNumber).Seal();

		RecoveryImage.CaptureBuffer NewBuffer()
		{
			var cells = Map.Tiles.RecoveryValues.Length;
			return new RecoveryImage.CaptureBuffer(cells * (Players.Length * 7 + 10) + 524288);
		}

		internal RecoveryImage.CaptureBuffer CaptureWitness()
		{
			// Preserve the regular order-boundary image. Its upload may be
			// requested while the end-of-interval digest is being computed.
			var witness = NewBuffer();
			witness.Capture(this, -OrderManager.NetFrameNumber);
			return witness;
		}

		internal RecoveryImage.CaptureBuffer CaptureRecoveryImage(int frame)
		{
			if (CapturedImage == null || CapturedImage.Busy)
				CapturedImage = NewBuffer();

			CapturedImage.Capture(this, frame);
			return CapturedImage;
		}

		internal void WriteRecoveryImage(BinaryWriter w, int frame)
		{
			w.Write(RecoveryImage.Signature);
			w.Write(RecoveryImage.Format);
			w.Write(ProtocolVersion.Orders);
			w.Write(Game.EngineVersion);
			w.Write(Game.ModData.Manifest.Metadata.Version);
			w.Write(LobbyInfo.GlobalSettings.GameUid ?? "");
			w.Write(frame);
			w.Write(Map.Uid);
			w.Write(WorldTick);
			w.Write(Paused);
			w.Write(IsGameOver);
			w.Write(endGameSteps);
			w.Write(nextAID);
			SharedRandom.WriteState(w);
			w.Write(LobbyInfo.Clients.Count);
			foreach (var slot in LobbyInfo.Clients)
			{
				w.Write(slot.Index);
				w.Write(ControllerFor(slot));
				w.Write(slot.Team);
				w.Write(slot.Slot ?? "");
				w.Write(slot.Bot ?? "");
			}

			w.Write(Map.Tiles.RecoveryValues.Length);
			foreach (var tile in Map.Tiles.RecoveryValues)
			{
				w.Write(tile.Type);
				w.Write(tile.Index);
			}

			w.Write(MemoryMarshal.AsBytes(Map.Resources.RecoveryValues));
			w.Write(Map.Height.RecoveryValues);
			w.Write(Map.Ramp.RecoveryValues);
			w.Write(Map.CustomTerrain.RecoveryValues);

			w.Write(Players.Length);
			foreach (var p in Players)
			{
				w.Write(p.PlayerActor.ActorID);
				w.Write(p.ClientIndex);
				w.Write((byte)p.WinState);
				w.Write(p.UnlockedRenderPlayer);
				w.Write(p.Shroud != null);
				p.Shroud?.WriteRecoveryState(w);
			}

			w.Write(actors.Count);
			foreach (var a in actors.Values)
			{
				w.Write(a.ActorID);
				w.Write(a.Generation);
				w.Write(a.Info.Name);
				w.Write(a.Owner?.PlayerActor.ActorID ?? uint.MaxValue);
				w.Write(a.OccupiesSpace != null);
				if (a.OccupiesSpace != null)
				{
					var position = a.CenterPosition;
					w.Write(position.X);
					w.Write(position.Y);
					w.Write(position.Z);
				}

				WriteActivity(w, a.CurrentActivity);
				w.Write(a.SyncHashes.Length);
				foreach (var h in a.SyncHashes)
					RecoveryValues.Write(w, h.Trait);
			}

			w.Write(syncedEffects.Count);
			foreach (var effect in syncedEffects)
			{
				RecoveryValues.Write(w, effect);
				if (effect is IRecoveryState custom)
					custom.WriteRecoveryState(w);
			}

			foreach (var pair in ActorsWithTrait<IRecoveryState>())
			{
				w.Write(pair.Actor.ActorID);
				w.Write(pair.Trait.GetType().FullName);
				pair.Trait.WriteRecoveryState(w);
			}

			w.Write(uint.MaxValue);
		}
	}
}
