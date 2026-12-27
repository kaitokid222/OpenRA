// Copyright (c) The OpenRA Developers and Contributors. GPL-3.0-or-later; see COPYING.
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using OpenRA.Network;

namespace OpenRA.Server
{
	// Pending inputs live on their seats. Only released complete frames are
	// journalled. Consecutive hash reports are committed in order, never on
	// arrival of an arbitrary first peer's victory/defeat report.
	sealed class RecoveryJournal
	{
		sealed class Reports
		{
			public readonly HashSet<int> Senders = [];
			public readonly RecoverySync First;
			public Reports(RecoverySync first) { First = first; }
		}

		readonly Dictionary<int, Reports> pending = [];
		readonly List<RecoveryFrame> frames = [];
		readonly Dictionary<int, RecoverySync> checks = [];
		readonly Dictionary<int, RecoverySync> single = [];
		readonly List<(int Frame, Task<byte[]> Data)> checkpoints = [];
		readonly List<RecoveryImage> images = [];

		// Keep the most recent independently reproduced world and an immutable
		// boundary for irreversible human defeats, even between periodic seals.
		RecoveryTimeline certified;
		RecoveryProof certificate;
		RecoveryTimeline settled;
		ulong finalDefeats;
		readonly int[] slots;
		public readonly string Initial;
		public int Count => frames.Count;
		public int Confirmed { get; private set; }
		public RecoveryFrame this[int frame] => frames[frame - 1];

		public RecoveryJournal(string initial, int[] slots)
		{
			Initial = initial;
			this.slots = slots;
		}

		public void Append(RecoveryFrame frame)
		{
			if (frame.Number != Count + 1 || frame.Packets.Length != slots.Length)
				throw new InvalidDataException("Incomplete recovery entry.");

			frames.Add(frame);
		}

		public bool Report(RecoverySeat seat, int frame, RecoverySync sync)
		{
			if (frame != seat.LastSync + 1 || frame > Count || frame <= Confirmed)
				throw new InvalidDataException("Invalid sync frame.");

			seat.LastSync = frame;
			if (!pending.TryGetValue(frame, out var reports))
				pending.Add(frame, reports = new Reports(sync));

			if (!reports.Senders.Add(seat.Id))
				throw new InvalidDataException("Duplicate sync sender.");

			return reports.First.Matches(sync);
		}

		public bool TryConfirm(RecoverySeat[] seats, out RecoverySync sync)
		{
			var next = Confirmed + 1;
			if (!pending.TryGetValue(next, out var reports) ||
				seats.Any(s => s.Connected && s.FirstSync <= next && !reports.Senders.Contains(s.Id)))
			{
				sync = default;
				return false;
			}

			Confirmed = next;
			sync = reports.First;
			pending.Remove(next);
			if (reports.Senders.Count > 1)
			{
				checks.Add(next, sync);
				if (sync.Seal != null)
					Save(next);
			}
			else
				single.Add(next, sync);

			return true;
		}

		// The last human may leave with a few released frames in flight.
		// Once every original reporter has gone, those acknowledgments can
		// never arrive. Only an independently verified prefix may fill the gap.
		public void CertifyVacant(RecoveryProof proof)
		{
			if (proof.Frame != Count)
				throw new InvalidDataException("Stale proof of an empty game.");

			pending.Clear();
			Confirmed = proof.Frame;
			if (Confirmed > 0)
			{
				single.Remove(Confirmed);
				checks[Confirmed] = proof.Sync;
			}
		}

		public bool TryGetSync(int frame, out RecoverySync sync)
		{
			return checks.TryGetValue(frame, out sync) || single.TryGetValue(frame, out sync);
		}

		public void SetFinality(int frame, RecoverySync sync, ulong defeated)
		{
			finalDefeats |= defeated;
			if (settled != null && frame <= settled.Count)
				return;

			settled = Capture(frame);
			settled.Checks[frame] = sync;
		}

		public bool Compatible(RecoveryProof proof)
		{
			return (proof.Sync.Defeats & finalDefeats) == finalDefeats &&
				(settled == null || proof.Frame >= settled.Count) &&
				(certified == null || proof.Frame != certified.Count || certificate.Matches(proof));
		}

		// Only called after a client and the isolated worker agree on the
		// complete end-of-interval digest, never for a lone peer's report.
		public void Promote(RecoveryProof proof)
		{
			if (proof.Frame == 0 || proof.Frame > Confirmed || (certified != null && proof.Frame <= certified.Count))
				return;

			if (!TryGetSync(proof.Frame, out var report) || !report.Matches(proof.Sync))
				return;

			single.Remove(proof.Frame);
			checks[proof.Frame] = proof.Sync;
			certified = Capture(proof.Frame);
			certificate = proof;
		}

		// Copy only immutable references on the server thread. Compress outside
		// the event loop, and skip a snapshot if the previous one is still busy.
		void Save(int frame)
		{
			if (checkpoints.Count != 0 && !checkpoints[^1].Data.IsCompleted)
				return;

			checkpoints.RemoveAll(c => c.Data.IsFaulted || c.Data.IsCanceled);
			var snapshot = Capture(frame);
			checkpoints.Add((frame, Task.Run(snapshot.Pack)));
			if (checkpoints.Count > 4)
				checkpoints.RemoveAt(0);
		}

		// Irreversible results require a second observation. The regular
		// single-client fast path can otherwise exclude the absent player
		// before a returning client has a chance to expose a divergence.
		public bool NeedsDecision(int frame, ulong knownDefeats) =>
			single.TryGetValue(frame, out var report) && (report.Ended || report.Defeats != knownDefeats);

		public bool Agreed(int frame) => checks.TryGetValue(frame, out var check) && check.Seal != null;

		public void AttachValidated(RecoveryImage image)
		{
			var index = checkpoints.FindIndex(c => c.Frame == image.Frame);
			if (index < 0 || !Agreed(image.Frame) || images.Any(i => i.Frame == image.Frame))
				return;

			images.Add(image);
			images.RemoveAll(i => i.Frame < checkpoints[0].Frame);
			var snapshot = Capture(image.Frame);
			checkpoints[index] = (image.Frame, Task.Run(snapshot.Pack));
		}

		public RecoveryTimeline Capture(int through)
		{
			if (through < 0 || through > Count)
				throw new InvalidDataException("Checkpoint beyond current history.");

			return new RecoveryTimeline(Initial, slots, frames.Take(through).ToArray(),
				checks.Where(p => p.Key <= through).ToDictionary(p => p.Key, p => p.Value),
				images.LastOrDefault(i => i.Frame <= through));
		}

		// Each stored candidate is independent of the live log. The verifier
		// validates it before use. Corruption skips to the next oldest candidate.
		public RecoveryTimeline Before(int exclusive)
		{
			if (settled != null && exclusive <= settled.Count)
				return null;

			var minimum = settled;
			if (certified != null && certified.Count < exclusive && certified.Count >= (minimum?.Count ?? 0))
				minimum = certified;

			for (var i = checkpoints.Count - 1; i >= 0; i--)
			{
				var (frame, data) = checkpoints[i];
				if (frame <= (minimum?.Count ?? 0))
					break;

				if (frame >= exclusive || !data.IsCompletedSuccessfully)
					continue;

				try
				{
					var result = RecoveryTimeline.Unpack(data.Result, Initial);
					if (result.Count == frame && result.Checks.TryGetValue(result.Count, out var check) && check.Seal != null)
						return result;
				}
				catch (Exception e) when (e is IOException || e is InvalidDataException || e is ArgumentException)
				{
					Log.WriteRecovery($"Skipping invalid recovery checkpoint {frame}.");
				}
			}

			// Never resurrect a surrendered player through an older backup.
			return minimum ?? (exclusive > 0 ? Capture(0) : null);
		}

		public void Restore(RecoveryTimeline timeline, RecoverySync tip)
		{
			if (settled != null && timeline.Count < settled.Count)
				throw new InvalidDataException("A recovery cannot reverse a final outcome.");

			if (certified != null && certified.Count > timeline.Count)
				certified = null;

			frames.Clear();
			frames.AddRange(timeline.Frames);
			pending.Clear();
			checks.Clear();
			single.Clear();
			foreach (var pair in timeline.Checks)
				checks.Add(pair.Key, pair.Value);
			Confirmed = timeline.Count;
			if (Confirmed > 0)
				checks[Confirmed] = tip;
			checkpoints.RemoveAll(c => c.Frame > Confirmed);
			images.RemoveAll(i => i.Frame > Confirmed);
		}
	}
}
