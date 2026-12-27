// Copyright (c) The OpenRA Developers and Contributors. GPL-3.0-or-later; see COPYING.
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Threading.Tasks;

namespace OpenRA.Network
{
	sealed class RecoveryClient : IDisposable
	{
		readonly OrderManager manager;
		readonly NetworkConnection network;
		readonly bool soundDisabled;
		readonly Queue<RecoveryFrame> tail = new();
		readonly List<RecoveryFrame> recordingTail = [];
		readonly List<(int Hash, ulong Defeats)> recordingReports = [];
		readonly Queue<(int Frame, RecoverySync Sync, Task<byte[]> Seal)> reports = new();
		int epoch;
		int attempt;
		int target;
		int received;
		int commit = -1;
		int lastAccepted;
		int lostTicks;
		long nextReport;
		long nextRequest;
		long nextNotice;
		bool joining;
		bool returning;
		bool sentProof;
		bool failed;
		RecoveryDownload download;
		Task<RecoveryTimeline> unpack;
		RecoveryTimeline history;
		MemoryStream partialFrame;
		Task<RecoveryImage> upload;
		int uploaded;
		long nextUpload;
		long transferStart;
		long rebuildingSince;
		long replayStart;
		int requestedImage;
		int witnessFrame = -1;
		int witnessBatch;
		Task<byte[]> witness;

		public RecoveryClient(OrderManager manager, NetworkConnection network, int epoch, int attempt)
		{
			this.manager = manager;
			this.network = network;
			this.epoch = epoch;
			this.attempt = attempt;
			soundDisabled = Game.Sound.DisableAllSounds;
			returning = joining = attempt != 0;
			if (joining)
				Begin();
		}

		void Send(RecoveryOp op, Action<BinaryWriter> payload = null)
		{
			network.SendRecovery(RecoveryWire.Packet(op, epoch, attempt, payload));
		}

		public void SendInput(int frame, OrderPacket orders)
		{
			var payload = orders.Serialize(frame);
			if (payload.Length > Server.Connection.MaxOrderLength - RecoveryWire.HeaderSize)
			{
				TextNotificationsManager.AddSystemLine(RecoveryMessages.OrdersTooLarge);
				payload = BitConverter.GetBytes(frame);
			}

			Send(RecoveryOp.Input, w => w.Write(payload));
		}

		public void SendSync(int frame)
		{
			var sync = manager.LastRecoverySync;
			reports.Enqueue((frame, sync, manager.PendingSeal));
			FlushReports();
			network.Recorder?.Receive(0, OrderIO.SerializeSync((frame, sync.Hash, sync.Defeats)));
		}

		// Digesting several megabytes of visibility data need not cost a
		// render frame. Reports after a pending digest stay ordered on TCP.
		void FlushReports()
		{
			while (reports.TryPeek(out var item))
			{
				var sync = item.Sync;
				if (item.Seal != null)
				{
					if (!item.Seal.IsCompleted && reports.Count < 32)
						return;

					sync = new RecoverySync(sync.Hash, sync.Defeats, sync.Ended, sync.WorldTick, item.Seal.GetAwaiter().GetResult());
				}

				reports.Dequeue();
				Send(RecoveryOp.Sync, w =>
				{
					w.Write(item.Frame);
					sync.Write(w);
				});
			}
		}

		void Begin()
		{
			upload = null;
			requestedImage = 0;
			witnessFrame = -1;
			witness = null;
			manager.Rebuilding = true;
			manager.RecoveryStatus = RecoveryMessages.Checking;
			rebuildingSince = Game.RunTime;
			network.ClearRecoveryQueues();
			Game.Sound.DisableAllSounds = true;
			commit = -1;
			manager.RecoveryTarget = lostTicks = target = received = 0;
			history = null;
			unpack = null;
			download = null;
			sentProof = failed = false;
			tail.Clear();
			recordingTail.Clear();
			recordingReports.Clear();
			reports.Clear();
			partialFrame?.Dispose();
			partialFrame = null;
		}

		public void Receive(RecoveryOp op, int branch, int request, BinaryReader reader)
		{
			if (branch < epoch)
				return;

			// When the last live client disappears while we are still
			// catching up, restart at the new frozen boundary.
			if (op == RecoveryOp.Restart && branch >= epoch && request > attempt && manager.Rebuilding && returning)
			{
				if (reader.ReadInt32() != manager.Connection.LocalClientId)
					throw new InvalidDataException("Invalid checkpoint restart.");

				RecoveryIO.RequireEnd(reader);
				epoch = branch;
				attempt = request;
				joining = false;
				Begin();
				return;
			}

			// A repair supersedes every queued ACK, input and in-flight attempt.
			if (op == RecoveryOp.Freeze && branch > epoch && request > 0)
			{
				var frame = reader.ReadInt32();
				RecoveryIO.RequireEnd(reader);
				if (!manager.Rebuilding)
					manager.RecordConflict(frame);

				epoch = branch;
				attempt = request;
				joining = false;
				Begin();
				return;
			}

			if (branch != epoch || (request != attempt && !(request == 0 && (commit >= 0 || op == RecoveryOp.Fault))))
				return;

			switch (op)
			{
				case RecoveryOp.RequestWitness:
					witnessBatch = reader.ReadInt32();
					witnessFrame = reader.ReadInt32();
					if (witnessFrame < 0 || witnessFrame > RecoveryTimeline.MaxFrames ||
						witnessFrame > received || witnessBatch <= 0)
						throw new InvalidDataException("Invalid recovery proof request.");

					witness = null;
					break;
				case RecoveryOp.RequestImage:
				{
					var number = reader.ReadInt32();
					if (!manager.Rebuilding && upload == null && number > requestedImage && number < manager.NetFrameNumber)
					{
						requestedImage = number;
						uploaded = 0;
						upload = manager.World.CapturedImage?.Pack(number);
					}

					break;
				}

				case RecoveryOp.Play:
					ReadFrame(reader);
					break;
				case RecoveryOp.Restore:
				{
					if (!manager.Rebuilding || request == 0 || download != null || history != null || unpack != null)
						throw new InvalidDataException("Unexpected checkpoint start.");

					target = received = reader.ReadInt32();
					if (target < 0 || target > RecoveryTimeline.MaxFrames)
						throw new InvalidDataException("Invalid checkpoint target.");

					transferStart = Game.RunTime;
					download = new RecoveryDownload(reader.ReadInt32(), RecoveryIO.ReadBytes(reader, 32, 32));
					RequestBlocks();
					break;
				}

				case RecoveryOp.Block:
				{
					if (download == null)
						return;

					var block = reader.ReadInt32();
					var bytes = RecoveryIO.ReadBytes(reader, (int)(reader.BaseStream.Length - reader.BaseStream.Position), RecoveryWire.BlockSize);
					if (download.Accept(block, bytes))
					{
						if (download.Complete)
						{
							var full = download.Finish();
							Log.WriteRecovery("client", $"Recovery {epoch}/{attempt} downloaded {full.Length} bytes through {target} in {Game.RunTime - transferStart}ms.");
							var session = network.OriginalLobby;
							unpack = Task.Run(() => RecoveryTimeline.Unpack(full, session));
							download = null;
						}
						else if (download.NextBlock % RecoveryWire.Window == 0)
							RequestBlocks();
					}
					else if (block > download.NextBlock && Game.RunTime >= nextRequest)
						RequestBlocks();

					break;
				}

				case RecoveryOp.Commit:
					commit = reader.ReadInt32();
					lostTicks = reader.ReadInt32();
					lastAccepted = reader.ReadInt32();
					if (!sentProof || commit != received || commit < target)
						throw new InvalidDataException("Invalid commit boundary.");
					break;
				case RecoveryOp.Abort:
					manager.RecoveryStatus = RecoveryMessages.Aborted;
					failed = true;
					TextNotificationsManager.AddSystemLine(manager.RecoveryStatus);
					break;
				case RecoveryOp.Fault:
					manager.Rebuilding = failed = true;
					manager.RecoveryStatus = RecoveryMessages.Failed;
					TextNotificationsManager.AddSystemLine(manager.RecoveryStatus);
					break;
				case RecoveryOp.Finished:
					network.ForgetTicket();
					break;
				case RecoveryOp.Wait:
				{
					var seat = manager.LobbyInfo.ClientWithIndex(reader.ReadInt32());
					var seconds = reader.ReadInt32();
					if (seat != null)
						TextNotificationsManager.AddSystemLine(RecoveryMessages.Wait, "player", seat.Name, "seconds", seconds);
					break;
				}

				case RecoveryOp.Handover:
				{
					var seat = manager.LobbyInfo.ClientWithIndex(reader.ReadInt32());
					var state = reader.ReadByte();
					if (seat != null)
						TextNotificationsManager.AddSystemLine(state == 0 ? RecoveryMessages.Return :
							state == 1 ? RecoveryMessages.Ai : RecoveryMessages.Pause, "player", seat.Name);
					break;
				}

				default:
					throw new InvalidDataException("Invalid server recovery message.");
			}

			RecoveryIO.RequireEnd(reader);
		}

		void ReadFrame(BinaryReader reader)
		{
			var number = reader.ReadInt32();
			var length = reader.ReadInt32();
			var offset = reader.ReadInt32();
			if (number != received + 1 || length < 5 || length > RecoveryWire.MaxFrameBytes ||
				offset != (partialFrame?.Length ?? 0) || (partialFrame != null && length != partialFrame.Capacity))
				throw new InvalidDataException("Unexpected frame part.");

			partialFrame ??= new MemoryStream(length);
			var part = RecoveryIO.ReadBytes(reader, Math.Min(length - offset, RecoveryWire.BlockSize), RecoveryWire.BlockSize);
			partialFrame.Write(part);
			if (partialFrame.Length < length)
				return;

			partialFrame.Position = 0;
			using var frameReader = new BinaryReader(partialFrame);
			var frame = RecoveryFrame.Read(frameReader, manager.RecoverySlots, number);
			RecoveryIO.RequireEnd(frameReader);
			partialFrame = null;
			received = number;

			if (manager.Rebuilding)
			{
				if (!sentProof || tail.Count >= 8192)
					throw new InvalidDataException("Recovery tail out of bounds.");

				manager.RecoveryTarget = received;
				tail.Enqueue(frame);
				if (network.Recorder != null)
					recordingTail.Add(frame);
			}
			else
			{
				manager.ReceiveRecoveryFrame(frame);
				network.Recorder?.RecordFrame(frame);
			}
		}

		// The request is queued between the last frame of the prefix and
		// the first of the suffix. Sample after all world ticks in the prefix,
		// before applying the next frame, even when waiting for input.
		void PumpWitness()
		{
			if (witnessFrame < 0 || manager.Rebuilding)
				return;

			if (witness == null)
			{
				if (manager.LocalFrameNumber < witnessFrame * manager.LobbyInfo.GlobalSettings.NetFrameInterval)
					return;

				if (manager.NetFrameNumber != witnessFrame + 1 ||
					manager.LocalFrameNumber != witnessFrame * manager.LobbyInfo.GlobalSettings.NetFrameInterval)
				{
					FinishWitness(null);
					return;
				}

				witness = manager.World.CaptureWitness().SealInBackground();
			}

			if (!witness.IsCompleted)
				return;

			FinishWitness(witness.IsCompletedSuccessfully ? witness.Result : null);
		}

		// A missed optional checkpoint aborts this return only. It must not
		// terminate a healthy game or manufacture a divergent state report.
		void FinishWitness(byte[] digest)
		{
			if (digest == null)
				Log.WriteRecovery("client", $"Live state proof unavailable at frame {witnessFrame}.");

			Send(digest == null ? RecoveryOp.WitnessUnavailable : RecoveryOp.Witness, w =>
			{
				w.Write(witnessBatch);
				w.Write(witnessFrame);
				if (digest != null)
					w.Write(digest);
			});
			witnessFrame = -1;
			witness = null;
		}

		// Send at most 8 KiB per 100ms, after processing all live traffic.
		// If compression or the connection is too slow the server skips it.
		public void PumpImage()
		{
			FlushReports();
			PumpWitness();
			if (upload == null || !upload.IsCompleted || Game.RunTime < nextUpload || network.BufferedSendBytes > 0)
				return;

			if (!upload.IsCompletedSuccessfully || upload.Result == null)
			{
				upload = null;
				return;
			}

			var image = upload.Result;
			var size = Math.Min(RecoveryWire.ImageBlockSize, image.Bytes.Length - uploaded);
			Send(RecoveryOp.ImageBlock, w =>
			{
				w.Write(image.Frame);
				w.Write(image.Bytes.Length);
				w.Write(uploaded);
				w.Write(image.Bytes, uploaded, size);
			});
			uploaded += size;
			nextUpload = Game.RunTime + 100;
			if (uploaded == image.Bytes.Length)
				upload = null;
		}

		void RequestBlocks()
		{
			Send(RecoveryOp.RequestBlocks, w => w.Write(download.NextBlock));
			nextRequest = Game.RunTime + 2500;
		}

		void Load(RecoveryTimeline timeline)
		{
			if (timeline.Count != target)
				throw new InvalidDataException("Checkpoint target differs from manifest.");

			if (!joining)
			{
				manager.ResetForRecovery();
				manager.LobbyInfo = Session.Deserialize(timeline.SessionData, "Recovery");
				Game.StartGame(manager.LobbyInfo.GlobalSettings.Map, WorldType.Regular);
			}

			history = timeline;

			// Expose the counter only after the previous world has been
			// replaced. Its frame number does not describe this download.
			manager.RecoveryTarget = target;
			replayStart = Game.RunTime;
			manager.RecoveryStatus = RecoveryMessages.CatchingUp;
			nextReport = nextNotice = 0;
		}

		void Replay(RecoveryFrame frame, Dictionary<int, RecoverySync> checks)
		{
			manager.ReplayFrame(frame, checks);

			// Store our own observations for every simulated frame, even when
			// only a single unconfirmed peer was present in the original game.
			if (network.Recorder != null && recordingReports.Count == frame.Number - 1)
				recordingReports.Add((manager.LastRecoverySync.Hash, manager.LastRecoverySync.Defeats));
		}

		void Complete()
		{
			// An interrupted download or abandoned repair must never truncate the
			// last playable branch. Stage the suffix until the server commits it.
			network.Recorder?.ReplaceHistory(history, recordingTail, recordingReports);
			recordingReports.Clear();
			recordingTail.Clear();
			while (tail.TryDequeue(out var frame))
				manager.ReceiveRecoveryFrame(frame);

			Log.WriteRecovery("client", $"Recovery {epoch}/{attempt} applied through {commit} ({commit - target} extra frames) in {Game.RunTime - rebuildingSince}ms, " +
				$"discarded {lostTicks} ticks.");
			manager.LastRestoredFrame = commit;
			manager.LastRollbackTicks = lostTicks;
			manager.ResumeInput(lastAccepted);
			manager.Rebuilding = false;
			manager.RecoveryStatus = null;
			manager.LastTickTime.Value = Game.RunTime;
			Game.Sound.DisableAllSounds = soundDisabled;
			attempt = 0;
			commit = -1;
			returning = joining = false;
			history = null;
			if (lostTicks > 0)
				TextNotificationsManager.AddSystemLine(RecoveryMessages.Rollback, "seconds",
					(int)Math.Ceiling(lostTicks * (double)manager.World.Timestep / 1000));
			else
				TextNotificationsManager.AddSystemLine(RecoveryMessages.Restored);
		}

		public void Pump()
		{
			if (failed)
				return;

			try
			{
				if (download != null && Game.RunTime >= nextRequest)
					RequestBlocks();

				if (unpack != null && unpack.IsCompleted)
				{
					Load(unpack.GetAwaiter().GetResult());
					unpack = null;
				}

				if (history == null)
					return;

				// Yield frequently for input, pings and window messages even on a large map.
				var timer = Stopwatch.StartNew();
				do
				{
					var current = manager.NetFrameNumber - 1;
					if (current == commit)
					{
						Complete();
						return;
					}

					if (current < target)
						Replay(history.Frames[current], history.Checks);
					else if (!sentProof)
					{
						var proof = RecoveryProof.Create(manager);
						var elapsed = Math.Max(1L, Game.RunTime - replayStart);
						Log.WriteRecovery("client", $"Recovery {epoch}/{attempt} validated {target} frames in {elapsed}ms ({target * 1000d / elapsed:F1} frames/s).");
						Send(RecoveryOp.Ready, proof.Write);
						sentProof = true;
						break;
					}
					else if (tail.TryDequeue(out var frame))
						Replay(frame, null);
					else
						break;
				}
				while (timer.ElapsedMilliseconds < 12);

				if (commit >= 0)
					return;

				var reached = manager.NetFrameNumber - 1;
				manager.RecoveryStatus = sentProof && tail.Count == 0 ? RecoveryMessages.Checking : RecoveryMessages.CatchingUp;
				if (Game.RunTime >= nextReport)
				{
					Send(RecoveryOp.Progress, w =>
					{
						w.Write(reached);
						manager.LastRecoverySync.Write(w);
					});
					nextReport = Game.RunTime + (sentProof ? 200 : 1000);
				}

				if (Game.RunTime >= nextNotice)
				{
					Log.WriteRecovery("client", $"Recovery {epoch}/{attempt} at frame {reached}, pending {received - reached}.");
					nextNotice = Game.RunTime + 5000;
				}
			}
			catch (Exception e)
			{
				failed = true;
				manager.RecoveryStatus = RecoveryMessages.Failed;
				Log.WriteRecovery("client", $"Restore failed at frame {manager.NetFrameNumber} ({e.GetType().Name}).");
				Send(RecoveryOp.Failed);
			}
		}

		public void Dispose()
		{
			partialFrame?.Dispose();
			if (manager.Rebuilding)
				Game.Sound.DisableAllSounds = soundDisabled;
		}
	}
}
