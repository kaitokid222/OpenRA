// Copyright (c) The OpenRA Developers and Contributors. GPL-3.0-or-later; see COPYING.
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Threading;
using System.Threading.Tasks;
using OpenRA.Network;

namespace OpenRA.Server
{
	public sealed partial class Server
	{
		internal sealed partial class RecoveryMatch
		{
			// Share one read-only reconstruction across simultaneous joiners.
			// The worker ends after verification and does no steady-state work.
			sealed class Work : IDisposable
			{
				readonly CancellationTokenSource cancellation = new();
				public readonly RecoveryTimeline History;
				public readonly Task<byte[]> Packed;
				public readonly Task<RecoveryProof> Verification;
				public readonly long Started;
				public readonly bool Rollback;
				public byte[] Digest;

				public Work(RecoveryTimeline history, RecoveryVerifier verifier, bool rollback)
				{
					History = history;
					Started = Game.RunTime;
					Rollback = rollback;
					Packed = Task.Run(() =>
					{
						var data = history.PackValidated();
						Digest = SHA256.HashData(data);
						return data;
					});

					Verification = Run(verifier, cancellation.Token);
				}

				async Task<RecoveryProof> Run(RecoveryVerifier verifier, CancellationToken token)
				{
					var bytes = await Packed.ConfigureAwait(false);
					return await verifier.Run(bytes, token, History.Count).ConfigureAwait(false);
				}

				public void Dispose()
				{
					cancellation.Cancel();
					cancellation.Dispose();
				}
			}

			sealed class Transfer
			{
				public readonly int Id;
				public readonly Connection Peer;
				public readonly RecoverySeat Seat;
				public readonly RecoveryCatchUp CatchUp = new();
				public readonly long Started;
				public bool Offered;
				public int Sent;
				public int Progress;
				public int Matched;
				public readonly Queue<(int Frame, RecoverySync Sync)> Samples = new();
				public RecoveryProof? Proof;
				public long LastRequest;
				public int Requests;

				public Transfer(int id, Connection peer, RecoverySeat seat)
				{
					Id = id;
					Peer = peer;
					Seat = seat;
					Started = Game.RunTime;
				}
			}

			readonly Dictionary<Connection, Transfer> transfers = [];

			// A pending return has no vote on a live repair and retains its
			// original seat reservation while the active peers settle the branch.
			readonly Dictionary<Connection, Transfer> deferred = [];
			int nextAttempt;
			int witnessBatch;
			readonly Dictionary<Connection, byte[]> witnesses = [];
			Work activeWork;
			Work repair;
			int conflict;
			int conflictTick;
			int lastRepairFrame = -1;
			long lastRepairTime;
			int repairAttempts;

			void StartReturn(Connection connection, RecoverySeat seat, long now)
			{
				if (activeWork == null)
				{
					activeWork = new Work(journal.Capture(journal.Count), verifier, false);

					// FIFO order puts the request exactly after this prefix. The
					// live peers send their own end-of-interval digest without a pause.
					witnessBatch++;
					foreach (var peer in Peers)
					{
						witnesses.Add(peer, null);
						Send(peer, RecoveryWire.Packet(RecoveryOp.RequestWitness, epoch, 0, w =>
						{
							w.Write(witnessBatch);
							w.Write(activeWork.History.Count);
						}));
					}
				}

				var t = new Transfer(++nextAttempt, connection, seat);
				(repair == null ? transfers : deferred).Add(connection, t);
				Send(connection, RecoveryWire.Packet(RecoveryOp.Bind, epoch, t.Id, w => w.Write(seat.Id)));
				server.SendOrderTo(connection, "SyncInfo", journal.Initial);
				server.SendOrderTo(connection, "StartGame", "");
				Log.WriteRecovery($"Authenticated return for seat {seat.Id} at {now}ms. Target {activeWork.History.Count}.");
			}

			void Witness(Connection peer, BinaryReader reader, bool available)
			{
				var batch = reader.ReadInt32();
				var frame = reader.ReadInt32();
				var digest = available ? RecoveryIO.ReadBytes(reader, 32, 32) : null;
				RecoveryIO.RequireEnd(reader);
				if (activeWork == null || batch != witnessBatch ||
					!witnesses.TryGetValue(peer, out var previous) || previous != null)
					return;

				if (frame != activeWork.History.Count)
					throw new InvalidDataException("Stale proof of the live world.");

				if (!available)
				{
					Log.WriteRecovery($"Live proof unavailable at frame {frame}. Cancelling pending returns.");
					foreach (var transfer in transfers.Values.ToArray())
						Abort(transfer);

					StopWork();
					return;
				}

				witnesses[peer] = digest;
			}

			void Abort(Transfer t)
			{
				if (!transfers.Remove(t.Peer) && !deferred.Remove(t.Peer))
					return;

				Log.WriteRecovery($"Aborted transfer {t.Id} for seat {t.Seat.Id}, gap {journal.Count - t.Progress}, held {t.CatchUp.Held(Game.RunTime)}ms.");
				Send(t.Peer, RecoveryWire.Packet(RecoveryOp.Abort, epoch, t.Id));
				server.DropClient(t.Peer);
			}

			void ReceiveTransfer(Transfer t, RecoveryOp op, BinaryReader reader)
			{
				var work = activeWork;
				if (work == null)
					return;

				switch (op)
				{
					case RecoveryOp.RequestBlocks:
					{
						if (!t.Offered)
							throw new InvalidDataException("Checkpoint not offered.");

						var first = reader.ReadInt32();
						RecoveryIO.RequireEnd(reader);
						var bytes = work.Packed.Result;
						if (first < 0 || first > (bytes.Length - 1) / RecoveryWire.BlockSize)
							throw new InvalidDataException("Invalid checkpoint range.");

						var now = Game.RunTime;
						if (now - t.LastRequest >= 1000)
						{
							t.Requests = 0;
							t.LastRequest = now;
						}

						if (++t.Requests > 32 || t.Peer.QueuedBytes >= RecoveryWire.Window * RecoveryWire.BlockSize)
							return;

						for (var block = first; block < first + RecoveryWire.Window; block++)
						{
							var offset = block * RecoveryWire.BlockSize;
							if (offset >= bytes.Length)
								break;

							Send(t.Peer, RecoveryWire.Packet(RecoveryOp.Block, epoch, t.Id, w =>
							{
								w.Write(block);
								w.Write(bytes, offset, Math.Min(bytes.Length - offset, RecoveryWire.BlockSize));
							}));
						}

						break;
					}

					case RecoveryOp.Ready:
					{
						var proof = RecoveryProof.Read(reader);
						RecoveryIO.RequireEnd(reader);
						if (!t.Offered || t.Proof.HasValue || proof.Frame != work.History.Count)
							throw new InvalidDataException("Unexpected checkpoint acknowledgment.");

						t.Proof = proof;
						t.Progress = t.Sent = t.Matched = proof.Frame;
						break;
					}

					case RecoveryOp.Progress:
					{
						var progress = reader.ReadInt32();
						var sync = RecoverySync.Read(reader);
						RecoveryIO.RequireEnd(reader);
						if (progress < t.Progress || progress > Math.Max(t.Sent, work.History.Count))
							throw new InvalidDataException("Invalid catch-up progress.");

						// A fast joiner normally reports frames *ahead* of the live
						// peers' sync reports. Compare them as confirmations catch up.
						if (repair == null && progress > Math.Max(t.Progress, work.History.Count))
						{
							if (t.Samples.Count >= 256)
								throw new InvalidDataException("Too many unverified progress reports.");

							t.Samples.Enqueue((progress, sync));
						}

						t.Progress = progress;

						break;
					}

					case RecoveryOp.Failed:
						if (repair != null)
							Fallback();
						else
							Abort(t);

						break;
					default:
						throw new InvalidDataException("Unexpected transfer message.");
				}
			}

			void Offer(Transfer t, Work work)
			{
				t.Offered = true;
				Send(t.Peer, RecoveryWire.Packet(RecoveryOp.Restore, epoch, t.Id, w =>
				{
					w.Write(work.History.Count);
					w.Write(work.Packed.Result.Length);
					w.Write(work.Digest);
				}));
			}

			bool CheckProgress(Transfer t)
			{
				while (t.Samples.TryPeek(out var sample) && sample.Frame <= journal.Confirmed)
				{
					t.Samples.Dequeue();
					if (!journal.TryGetSync(sample.Frame, out var sync))
						continue;

					if (!sync.Matches(sample.Sync))
						return false;

					t.Matched = sample.Frame;
				}

				return true;
			}

			void SendSuffix(Transfer t)
			{
				// Keep bandwidth and unverified client queues bounded independently
				// of the size and current speed of the ongoing game.
				var until = Math.Min(journal.Count, Math.Min(t.Progress + 256, t.Sent + 32));
				while (t.Sent < until && t.Peer.QueuedBytes < RecoveryWire.Window * RecoveryWire.BlockSize)
				{
					var frame = journal[++t.Sent];
					RecoveryWire.SendFrame(epoch, t.Id, frame, packet => Send(t.Peer, packet));
				}
			}

			void UpdateTransfers(long now)
			{
				if (activeWork == null || decision != null)
					return;

				var work = activeWork;
				if (transfers.Count == 0 && repair == null)
				{
					StopWork();
					return;
				}

				// If the last active peer disappears while another is joining,
				// the unconfirmed tail needs its own independent proof.
				if (repair == null && !Live.Any() && work.History.Count != journal.Count)
				{
					var waiting = transfers.Values.ToArray();
					StopWork();
					transfers.Clear();
					activeWork = new Work(journal.Capture(journal.Count), verifier, false);
					foreach (var transfer in waiting)
					{
						var t = new Transfer(++nextAttempt, transfer.Peer, transfer.Seat);
						transfers.Add(t.Peer, t);
						Send(t.Peer, RecoveryWire.Packet(RecoveryOp.Restart, epoch, t.Id, w => w.Write(t.Seat.Id)));
					}

					return;
				}

				var verified = work.Verification.IsCompletedSuccessfully;
				var timeout = RecoveryVerifier.Budget(work.History.Count) + RecoverySeat.Grace;
				if (work.Verification.IsFaulted || work.Verification.IsCanceled ||
					((!verified || repair != null) && now - work.Started > timeout) ||
					(verified && (work.Verification.Result.Frame != work.History.Count ||
						((repair != null || !Live.Any()) && !journal.Compatible(work.Verification.Result)))))
				{
					Log.WriteRecovery($"Verification failed for frame {work.History.Count} ({work.Verification.Exception?.GetBaseException().GetType().Name}).");
					if (repair != null)
						Fallback();
					else if (!Live.Any() && work.History.Count > 0)
					{
						// An empty reserved room has no live state to protect. Recover
						// all waiting seats together from the most recent valid prefix.
						foreach (var transfer in transfers.Values)
							deferred.Add(transfer.Peer, transfer);

						transfers.Clear();
						conflict = work.History.Count;
						conflictTick = lastGoodTick + server.LobbyInfo.GlobalSettings.NetFrameInterval;
						StopWork();
						StartRepair(journal.Before(conflict), true);
					}
					else
					{
						foreach (var transfer in transfers.Values.ToArray())
							Abort(transfer);

						StopWork();
					}

					return;
				}

				if (!work.Packed.IsCompletedSuccessfully)
					return;

				// The last human can disconnect after the final orders were
				// released but before anyone reported the end of the game.
				if (verified && repair == null && !Live.Any() && work.Verification.Result.Sync.Ended)
				{
					var proof = work.Verification.Result;
					journal.CertifyVacant(proof);
					AcceptOutcome(proof.Sync, proof.Frame);
				}

				foreach (var t in transfers.Values.ToArray())
				{
					if (repair == null && (roster.Ended || !t.Seat.CanReturn || now - t.Started > timeout))
					{
						Abort(t);
						continue;
					}

					if (!t.Offered)
						Offer(t, work);

					if (!t.Proof.HasValue)
						continue;

					if (verified && !work.Verification.Result.Matches(t.Proof.Value))
					{
						if (repair != null)
						{
							Fallback();
							return;
						}

						Abort(t);
						continue;
					}

					if (repair != null)
						continue;

					SendSuffix(t);
					if (!verified)
						continue;

					if (witnesses.Values.Any(value => value == null) ||
						(Live.Any() && journal.Confirmed < work.History.Count))
						continue;

					// Only the independent verifier may establish a live conflict.
					// A bad report from the joining client can only abort its own return.
					if (witnesses.Values.Any(value => !value.AsSpan().SequenceEqual(work.Verification.Result.Seal)) ||
						(journal.TryGetSync(work.History.Count, out var liveTip) && !liveTip.Matches(work.Verification.Result.Sync)))
					{
						Log.WriteRecovery($"Live state disagrees with independently verified frame {work.History.Count}.");
						Repair(journal.Count);
						return;
					}

					if (!CheckProgress(t) || work.Verification.Result.Sync.Ended)
					{
						Abort(t);
						continue;
					}

					var gap = journal.Count - t.Progress;
					if (t.Sent == journal.Count && gap <= roster.Latency + 2 && journal.Confirmed - t.Matched <= roster.Latency + 2)
					{
						ReturnControl(t);
						continue;
					}

					var maxGap = Math.Max(1, speed.FramesIn(RecoveryCatchUp.MaxHold, server.LobbyInfo.GlobalSettings.NetFrameInterval));
					if (t.CatchUp.Sample(now, gap, maxGap, t.Progress))
					{
						Log.WriteRecovery($"Holding for seat {t.Seat.Id} at {journal.Count}, gap {gap}, maximum {RecoveryCatchUp.MaxHold}ms.");
						Notify(RecoveryOp.Handover, w => { w.Write(t.Seat.Id); w.Write((byte)2); });
					}
					else if (t.CatchUp.Until > 0 && !t.CatchUp.Holding(now))
						Abort(t);
				}

				if (repair != null && verified && transfers.Values.All(t => t.Proof.HasValue))
					CommitRepair(work.Verification.Result);
				else if (repair == null && transfers.Count == 0)
					StopWork();
			}

			void ReturnControl(Transfer t)
			{
				var frame = journal.Count;
				if (!Live.Any())
				{
					var proof = activeWork.Verification.Result;
					journal.CertifyVacant(proof);
					AcceptOutcome(proof.Sync, proof.Frame);
					if (roster.Ended || !t.Seat.CanReturn)
					{
						Abort(t);
						return;
					}
				}

				journal.Promote(activeWork.Verification.Result);

				// Without a substitute there will be no controller-change frame
				// to tell the other players that the wait ended.
				if (t.Seat.Controller == t.Seat.Id)
					Notify(RecoveryOp.Handover, w => { w.Write(t.Seat.Id); w.Write((byte)0); });

				transfers.Remove(t.Peer);
				t.Peer.PlayerIndex = t.Seat.Id;
				t.Peer.Validated = true;
				t.Seat.Attach(frame, roster.Latency);
				t.Peer.LastOrdersFrame = t.Seat.LastInput + roster.Latency;
				roster.Refresh(Game.RunTime);
				Send(t.Peer, RecoveryWire.Packet(RecoveryOp.Commit, epoch, t.Id, w =>
				{
					w.Write(frame);
					w.Write(t.Seat.TakeRollbackNotice());
					w.Write(t.Seat.LastInput);
				}));
				ResetPacing();
				Log.WriteRecovery($"Seat {t.Seat.Id} returned at frame {frame}, first input effective {t.Seat.HumanFrom}, " +
					$"recovery took {Game.RunTime - t.Started}ms, gap {frame - t.Progress}, held {t.CatchUp.Held(Game.RunTime)}ms.");
			}

			void Repair(int frame)
			{
				decision?.Dispose();
				decision = null;
				Log.WriteRecovery($"Divergent simulation reports at frame {frame} in epoch {epoch}. Stopping frame release at {journal.Count}.");
				foreach (var t in transfers.Values)
					deferred.Add(t.Peer, t);

				transfers.Clear();
				StopWork();
				candidate = null;
				conflict = frame;
				conflictTick = lastGoodTick + server.LobbyInfo.GlobalSettings.NetFrameInterval;

				// Avoid replay loops if a deterministic error recurs immediately after
				// repair. A failed rollback leaves the match frozen for diagnosis.
				var repeat = lastRepairFrame >= 0 && frame <= lastRepairFrame + roster.Latency + 1 &&
					Game.RunTime - lastRepairTime < 120000;
				repairAttempts = repeat ? repairAttempts + 1 : 0;
				lastRepairFrame = journal.Count;
				if (repairAttempts >= 2)
				{
					Fault();
					return;
				}

				// Input N is sent before the sync report for N, and is effective
				// at N + latency. Preserve *all* complete frames already released
				// to clients, even if a report was delayed. Only the still-pending
				// inputs are discarded on commit. Backups must predate the conflict.
				StartRepair(repeat ? journal.Before(frame) : journal.Capture(journal.Count), repeat);
			}

			void StartRepair(RecoveryTimeline snapshot, bool rollback)
			{
				if (snapshot == null)
				{
					Fault();
					return;
				}

				epoch++;
				var attempt = ++nextAttempt;
				repair = activeWork = new Work(snapshot, verifier, rollback);
				foreach (var peer in Peers)
				{
					var t = new Transfer(attempt, peer, roster.Get(peer.PlayerIndex));
					transfers.Add(peer, t);
					Send(peer, RecoveryWire.Packet(RecoveryOp.Freeze, epoch, attempt, w => w.Write(conflict)));
				}

				foreach (var pending in deferred.Values.ToArray())
				{
					var t = new Transfer(++nextAttempt, pending.Peer, pending.Seat);
					deferred[t.Peer] = t;
					Send(t.Peer, RecoveryWire.Packet(RecoveryOp.Restart, epoch, t.Id, w => w.Write(t.Seat.Id)));
				}

				Log.WriteRecovery($"Epoch {epoch}, reconstructing through frame {snapshot.Count}. Rollback {rollback}.");
			}

			void Fallback()
			{
				var before = Math.Min(conflict, repair.History.Count);
				StopWork();
				transfers.Clear();
				StartRepair(journal.Before(before), true);
			}

			void CommitRepair(RecoveryProof proof)
			{
				// Start the repetition guard when play resumes. Reconstructing a
				// long match can itself take longer than the observation window.
				lastRepairTime = Game.RunTime;
				var history = repair.History;
				var lost = repair.Rollback ? Math.Max(0, conflictTick - proof.Sync.WorldTick) : 0;
				journal.Restore(history, proof.Sync);
				frameAtStats = history.Count;
				lastCommittedTime = Game.RunTime;
				journal.Promote(proof);
				roster.Reset(history.Count, history.Count == 0 ? null : history.Frames[^1].Controllers);
				roster.Ended = false;
				foreach (var seat in roster.Seats)
				{
					seat.RecordRollback(lost);
					seat.Eliminated = false;
				}

				foreach (var p in server.gameInfo.Players)
				{
					p.Outcome = WinState.Undefined;
					p.OutcomeTimestampUtc = default;
				}

				server.gameInfo.FinalGameTick = 0;
				server.syncForFrame.Clear();
				server.lastDefeatState = 0;
				server.lastDefeatStateFrame = 0;
				server.recorder?.ReplaceHistory(history);
				foreach (var t in transfers.Values.ToArray())
				{
					t.Peer.LastOrdersFrame = history.Count + roster.Latency;
					Send(t.Peer, RecoveryWire.Packet(RecoveryOp.Commit, epoch, t.Id, w =>
					{
						w.Write(history.Count);
						w.Write(lost);
						w.Write(history.Count);
					}));
				}

				transfers.Clear();
				StopWork();
				AcceptOutcome(proof.Sync, proof.Frame);
				foreach (var t in deferred.Values.ToArray())
				{
					if (!t.Seat.CanReturn || roster.Ended)
						Abort(t);
					else
					{
						deferred.Remove(t.Peer);
						transfers.Add(t.Peer, new Transfer(t.Id, t.Peer, t.Seat));
					}
				}

				if (transfers.Count > 0)
					activeWork = new Work(journal.Capture(journal.Count), verifier, false);

				ResetPacing();
				Log.WriteRecovery($"Committed epoch {epoch} at frame {history.Count}, discarded {lost} world ticks.");
			}

			void StopWork()
			{
				witnesses.Clear();
				activeWork?.Dispose();
				activeWork = repair = null;
			}

			void Fault()
			{
				faulted = true;
				StopWork();
				foreach (var peer in Peers)
					Send(peer, RecoveryWire.Packet(RecoveryOp.Fault, epoch, transfers.TryGetValue(peer, out var t) ? t.Id : 0));

				transfers.Clear();
				foreach (var pending in deferred.Values.ToArray())
					Abort(pending);

				Log.WriteRecovery($"Recovery stopped safely at conflict frame {conflict}. No verifiable state remains.");
			}
		}
	}
}
