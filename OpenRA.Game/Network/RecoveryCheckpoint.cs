// Copyright (c) The OpenRA Developers and Contributors. GPL-3.0-or-later; see COPYING.
using System;
using System.Collections.Generic;

namespace OpenRA.Network
{
	// A materialized checkpoint never leaves the isolated verifier. Retaining
	// the simulation itself preserves actor references, scheduled callbacks,
	// activities, effects and mod state without accepting runtime types from
	// the network. A portable checkpoint always includes its cold reconstruction
	// path, even if the cached process has already been evicted.
	sealed class RecoveryCheckpoint
	{
		readonly OrderManager manager;
		readonly List<RecoverySync> reports = [];
		RecoveryProof proof;
		RecoveryTimeline prefix;

		public int Frame => prefix?.Count ?? 0;

		RecoveryCheckpoint(Session lobby)
		{
			manager = Game.BeginRecoverySimulation(lobby);
		}

		bool CanContinue(RecoveryTimeline next)
		{
			if (prefix == null || next.Count < Frame || prefix.SessionData != next.SessionData ||
				!proof.Matches(RecoveryProof.Create(manager)))
				return false;

			// A frame number alone does not identify a branch. Newly confirmed
			// single-player frames must agree with the worker's own observations.
			for (var i = 0; i < Frame; i++)
			{
				var left = prefix.Frames[i];
				var right = next.Frames[i];
				if (left.Number != right.Number || !left.Controllers.AsSpan().SequenceEqual(right.Controllers) ||
					(next.Checks.TryGetValue(i + 1, out var sync) && !reports[i].Matches(sync)))
					return false;

				for (var j = 0; j < left.Packets.Length; j++)
					if (!left.Packets[j].AsSpan().SequenceEqual(right.Packets[j]))
						return false;
			}

			return true;
		}

		public static RecoveryCheckpoint Load(RecoveryCheckpoint cached, RecoveryTimeline history, Session lobby)
		{
			return cached != null && cached.CanContinue(history) ? cached : new RecoveryCheckpoint(lobby);
		}

		public RecoveryProof Advance(RecoveryTimeline history)
		{
			for (var i = Frame; i < history.Count; i++)
			{
				manager.ReplayFrame(history.Frames[i], history.Checks);
				reports.Add(manager.LastRecoverySync);
			}

			proof = RecoveryProof.Create(manager);
			prefix = history;
			return proof;
		}
	}
}
