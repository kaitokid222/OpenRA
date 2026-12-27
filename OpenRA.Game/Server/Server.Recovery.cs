// Copyright (c) The OpenRA Developers and Contributors. GPL-3.0-or-later; see COPYING.
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using OpenRA.Network;

namespace OpenRA.Server
{
	public sealed partial class Server
	{
		RecoveryMatch recovery;
		public bool HasRecovery => recovery != null;
		public bool LoadingRecoveryWorld => recovery?.Loading == true;
		public bool IsReserved => recovery?.Reserved == true;
		public bool KeepMatchAlive => recovery?.KeepAlive == true;
		public int ConnectedPlayers => recovery?.ConnectedPlayers ?? LobbyInfo.NonBotPlayers.Count();

		void PrepareRecovery()
		{
			if (!IsMultiplayer || !Settings.EnableRecovery ||
				GameSave != null || !LobbyInfo.NonBotPlayers.Any() || LobbyInfo.NonBotClients.Count() > RecoveryTimeline.MaxSlots ||
				(Type != ServerType.Dedicated && LobbyInfo.NonBotClients.Count() < 2))
				return;

			var settings = LobbyInfo.GlobalSettings;
			var speeds = ModData.GetOrCreate<GameSpeeds>();
			var speed = speeds.Speeds[settings.OptionOrDefault("gamespeed", speeds.DefaultSpeed)];
			settings.RecoveryInterval = Math.Max(1, speed.FramesIn(60000, settings.NetFrameInterval));
			settings.EnableGameSaves = false;
			recovery = new RecoveryMatch(this, speed);
		}

		// All state transitions are serialized with ordinary game events. Tasks
		// receive immutable input and can never mutate the lobby or frame history.
		internal sealed partial class RecoveryMatch : IDisposable
		{
			readonly Server server;
			readonly GameSpeed speed;
			readonly RecoveryJournal journal;
			readonly RecoveryVerifier verifier;
			readonly RecoveryRoster roster;
			int epoch = 1;
			bool faulted;
			bool disposed;
			int lastGoodTick;
			long nextTimeout;
			long nextStats;
			long lastCommittedTime;
			int frameAtStats;
			long nextPump;

			public bool Reserved => roster.Reserved;
			public bool Loading => repair != null || journal.Confirmed == 0;
			public bool KeepAlive => !roster.Ended && !faulted && roster.Seats.Any(s => s.Combatant);
			public int ConnectedPlayers => roster.Seats.Count(s => s.Connected && !s.Observer);
			IEnumerable<Connection> Live => server.Conns.Where(c => c.Validated);
			Connection[] Peers => Live.ToArray();

			public RecoveryMatch(Server server, GameSpeed speed)
			{
				this.server = server;
				this.speed = speed;
				roster = new RecoveryRoster(server.LobbyInfo, speed.OrderLatency,
					id => server.Conns.Single(c => c.PlayerIndex == id).SeatPublicKey);
				journal = new RecoveryJournal(server.LobbyInfo.Serialize(), roster.Ids);
				verifier = new RecoveryVerifier(server.Map.Uid, server.Settings.RecoveryCacheSeconds);
				nextStats = Game.RunTime + 10000;
			}

			void Send(Connection peer, byte[] packet)
			{
				server.DispatchOrdersToClient(peer, 0, 0, packet);
			}

			void Notify(RecoveryOp op, Action<BinaryWriter> payload = null)
			{
				var packet = RecoveryWire.Packet(op, epoch, 0, payload);
				foreach (var connection in Peers)
					Send(connection, packet);
			}

			void ResetPacing()
			{
				var connected = Live.Select(c => c.PlayerIndex).ToArray();
				if (connected.Length == 0)
					return;

				server.orderBuffer = new OrderBuffer();
				server.orderBuffer.Start(speed, connected);
				foreach (var c in Peers)
					server.DispatchFrameToClient(c, c.PlayerIndex, CreateTickScaleFrame(1f));
			}

			public bool Resume(Connection connection, HandshakeResponse response)
			{
				var now = Game.RunTime;
				var settings = server.LobbyInfo.GlobalSettings;
				var seat = roster.Get(response.ResumeSlot);
				var ip = ((IPEndPoint)connection.EndPoint).Address.ToString();
				if (!KeepAlive || roster.Expired(now) || seat == null || !seat.CanReturn ||
					(server.Type != ServerType.Dedicated && seat.Admin) || transfers.Values.Any(t => t.Seat == seat) || deferred.Values.Any(t => t.Seat == seat) ||
					response.Mod != server.ModData.Manifest.Id || response.Version != server.ModData.Manifest.Metadata.Version ||
					response.Engine != Game.EngineVersion || response.OrdersProtocol != ProtocolVersion.Orders ||
					server.Settings.Ban.Contains(ip) || server.TempBans.Contains(ip) ||
					!ResumeTicket.Verify(response, connection.AuthToken, seat.PublicKey, settings))
					return false;

				StartReturn(connection, seat, now);
				return true;
			}

			public void Drop(Connection connection)
			{
				witnesses.Remove(connection);
				if (transfers.Remove(connection, out var transfer) || deferred.Remove(connection, out transfer))
					Log.WriteRecovery($"Cancelled recovery transfer {transfer.Id} for seat {transfer.Seat.Id}, held {transfer.CatchUp.Held(Game.RunTime)}ms.");

				if (!connection.Validated)
					return;

				var seat = roster.Get(connection.PlayerIndex);
				if (seat == null || !seat.Connected)
					return;

				var now = Game.RunTime;
				var quiet = connection.TimeSinceLastResponse;

				// Preserve the running inactivity timer once the existing pinger
				// has reached its two-interval connection-problem threshold.
				seat.Disconnect(now, connection.LastPacketTime, quiet >= 10000);
				roster.Refresh(now);
				Log.WriteRecovery($"Seat {seat.Id} disconnected. Last packet {quiet}ms ago, last input {seat.LastInput}, " +
					$"last sync {seat.LastSync}, committed {journal.Count}, grace {Math.Max(0, seat.Deadline - now)}ms.");
				if (server.Type != ServerType.Dedicated && seat.Admin)
				{
					server.Shutdown();
					return;
				}

				if (!KeepAlive && !Live.Any())
				{
					CloseEmpty();
					return;
				}

				if (repair == null)
					Confirm();
			}

			void CloseEmpty()
			{
				foreach (var trait in server.serverTraits.WithInterface<INotifyServerEmpty>())
					trait.ServerEmpty(server);

				server.Shutdown();
			}

			public void Receive(Connection peer, byte[] data)
			{
				try
				{
					using var reader = RecoveryWire.Open(data, 0, out var op, out var branch, out var request);
					if (branch != epoch || faulted)
						return;

					if (request != 0)
					{
						if (transfers.TryGetValue(peer, out var t) && t.Id == request)
							ReceiveTransfer(t, op, reader);

						return;
					}

					if (!peer.Validated || repair != null)
						return;

					var seat = roster.Get(peer.PlayerIndex);
					switch (op)
					{
						case RecoveryOp.Witness:
						case RecoveryOp.WitnessUnavailable:
							Witness(peer, reader, op == RecoveryOp.Witness);
							break;
						case RecoveryOp.ImageBlock:
							ReceiveImage(peer, reader);
							break;
						case RecoveryOp.Input:
						{
							var frame = reader.ReadInt32();
							var packet = RecoveryIO.ReadBytes(reader, data.Length - RecoveryWire.HeaderSize - 4, Connection.MaxOrderLength);
							RecoveryFrame.ValidateOrders(packet);

							seat.Accept(frame, roster.Latency, journal.Count, packet);
							peer.LastOrdersFrame = frame + roster.Latency;
							server.orderBuffer.AddOrderTimestamp(seat.Id);
							Publish(Game.RunTime);
							break;
						}

						case RecoveryOp.Sync:
						{
							var frame = reader.ReadInt32();
							var sync = RecoverySync.Read(reader);
							RecoveryIO.RequireEnd(reader);
							if (frame % server.LobbyInfo.GlobalSettings.RecoveryInterval == 0 != (sync.Seal != null))
								throw new InvalidDataException("Missing or unexpected state seal.");

							if (!journal.Report(seat, frame, sync))
								Repair(frame);
							else
								Confirm();

							break;
						}

						default:
							throw new InvalidDataException("Unexpected recovery request.");
					}
				}
				catch (Exception e) when (e is IOException || e is InvalidDataException || e is OverflowException || e is ArgumentException)
				{
					Log.WriteRecovery($"Rejected a malformed recovery packet from connection {peer.PlayerIndex} ({e.GetType().Name}).");
					server.DropClient(peer);
				}
			}

			Work decision;

			void Confirm()
			{
				while (decision == null && journal.TryConfirm(roster.Seats, out var sync))
				{
					if (!roster.Ended && journal.NeedsDecision(journal.Confirmed, server.lastDefeatState))
					{
						// Keep playing while checking a lone report, but do not grant
						// control or make an elimination final until independently proven.
						decision = new Work(journal.Capture(journal.Confirmed), verifier, false);
						Log.WriteRecovery($"Checking single-client outcome at frame {journal.Confirmed}.");
						return;
					}

					ConfirmResult(sync);
				}
			}

			void ConfirmResult(RecoverySync sync)
			{
				server.recorder?.Receive(0, OrderIO.SerializeSync((journal.Confirmed, sync.Hash, sync.Defeats)));
				AcceptOutcome(sync, journal.Confirmed);
				if (sync.Seal != null)
					RequestImage(journal.Confirmed, sync.Seal);
			}

			void UpdateDecision()
			{
				var work = decision;
				if (work == null || !work.Verification.IsCompleted)
					return;

				decision = null;
				work.Dispose();
				var frame = work.History.Count;
				if (!work.Verification.IsCompletedSuccessfully || work.Verification.Result.Frame != frame ||
					!journal.Compatible(work.Verification.Result) || !journal.TryGetSync(frame, out var sync) ||
					!sync.Matches(work.Verification.Result.Sync))
				{
					Log.WriteRecovery($"Unconfirmed outcome at frame {frame}. Rebuilding before finalizing any seats.");
					Repair(journal.Count);
					return;
				}

				ConfirmResult(sync);
				Confirm();
			}

			void AcceptOutcome(RecoverySync sync, int frame)
			{
				lastGoodTick = sync.WorldTick;
				if (sync.Defeats != server.lastDefeatState)
				{
					var lost = sync.Defeats & ~server.lastDefeatState;
					for (var i = 0; i < server.worldPlayers.Count; i++)
					{
						if ((lost & (1UL << i)) == 0)
							continue;

						server.SetPlayerDefeat(i);
						var player = server.worldPlayers[i];
						var seat = player == null ? null : roster.Get(player.ClientIndex);
						if (seat != null)
						{
							journal.SetFinality(frame, sync, 1UL << i);
							seat.Eliminated = true;
							var owner = Live.FirstOrDefault(c => c.PlayerIndex == seat.Id);
							if (owner != null)
								Send(owner, RecoveryWire.Packet(RecoveryOp.Finished, epoch, 0));
						}
					}

					server.lastDefeatState = sync.Defeats;
					server.lastDefeatStateFrame = frame;
				}

				if (!roster.Ended && (sync.Ended || (sync.Defeats != 0 && !server.AnyUndefinedWinStates())))
				{
					server.gameInfo.FinalGameTick = sync.WorldTick;
					roster.Ended = true;
					Notify(RecoveryOp.Finished);
				}

				roster.Refresh(Game.RunTime);
			}

			public void Publish(long now)
			{
				if (faulted || repair != null || transfers.Values.Any(t => t.CatchUp.Holding(now)))
					return;

				RecoveryFrame frame;
				while ((frame = roster.Take(journal.Count + 1, now)) != null)
				{
					var previous = journal.Count == 0 ? roster.Ids : journal[journal.Count].Controllers;
					journal.Append(frame);
					lastCommittedTime = now;
					var listeners = Peers;
					RecoveryWire.SendFrame(epoch, 0, frame, packet =>
					{
						foreach (var connection in listeners)
							Send(connection, packet);
					});

					server.recorder?.RecordFrame(frame);
					for (var i = 0; i < frame.Controllers.Length; i++)
					{
						var seat = roster.Seats[i];
						if (seat.Combatant && previous[i] != frame.Controllers[i])
						{
							Notify(RecoveryOp.Handover, w =>
							{
								w.Write(seat.Id);
								w.Write((byte)(frame.Controllers[i] == seat.Id ? 0 : 1));
							});
							Log.WriteRecovery($"Seat {seat.Id} controlled by {frame.Controllers[i]} from frame {frame.Number}.");
						}
					}
				}
			}

			public void Tick(long now)
			{
				if (disposed)
					return;

				if (now >= nextTimeout)
				{
					nextTimeout = now + 100;
					foreach (var c in server.Conns.ToArray())
					{
						var bound = c.Validated || transfers.ContainsKey(c) || deferred.ContainsKey(c);
						if (c.TimeSinceLastResponse >= RecoverySeat.Grace || (!bound && c.ConnectionTimer.ElapsedMilliseconds > 10000))
							server.DropClient(c);
					}
				}

				if (roster.Expired(now) || (!KeepAlive && !Live.Any()))
				{
					Log.WriteRecovery("Recovery reservation expired or match closed.");
					CloseEmpty();
					return;
				}

				if (faulted)
					return;

				foreach (var seat in roster.Seats)
					if (seat.InGrace(now) && now >= seat.NextNotice)
					{
						var seconds = (int)Math.Ceiling((seat.Deadline - now) / 1000d);
						Notify(RecoveryOp.Wait, w => { w.Write(seat.Id); w.Write(seconds); });
						seat.NextNotice = now + 15000;
					}

				if (now >= nextPump)
				{
					nextPump = now + 25;
					UpdateImage(now);
					UpdateDecision();
					UpdateTransfers(now);
					Publish(now);
				}

				if (now >= nextStats)
				{
					nextStats = now + 10000;
					Log.WriteRecovery($"Epoch {epoch} frame {journal.Count} (+{journal.Count - frameAtStats}), confirmed {journal.Confirmed}, " +
						$"stall {now - lastCommittedTime}ms. " + string.Join(", ", Live.Select(c =>
							$"Seat {c.PlayerIndex} last receive {c.TimeSinceLastResponse}ms ago, input {roster.Get(c.PlayerIndex).LastInput}, " +
							$"sync {roster.Get(c.PlayerIndex).LastSync}, ping {c.LastPing}ms, outbound {c.QueuedBytes}B.")));
					frameAtStats = journal.Count;
				}
			}

			public void Dispose()
			{
				disposed = true;
				decision?.Dispose();
				activeWork?.Dispose();
				verifier.Dispose();
				transfers.Clear();
				deferred.Clear();
			}
		}
	}
}
