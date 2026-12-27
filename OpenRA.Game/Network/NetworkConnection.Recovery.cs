// Copyright (c) The OpenRA Developers and Contributors. GPL-3.0-or-later; see COPYING.
using System;
using System.IO;
using System.Security.Cryptography;
using System.Threading;

namespace OpenRA.Network
{
	public sealed partial class NetworkConnection
	{
		byte[] seatKey;
		ResumeTicket ticket;
		int boundAttempt;
		long gamePollAt = -1;
		long nextGapReport;
		volatile int polledFrame;
		volatile bool polledWhileRebuilding;
		int boundEpoch = 1;
		internal string OriginalLobby;
		internal RecoveryClient Recovery { get; private set; }

		void RecordGamePoll(OrderManager manager)
		{
			polledFrame = manager.NetFrameNumber - 1;
			polledWhileRebuilding = manager.Rebuilding;
			Interlocked.Exchange(ref gamePollAt, Game.RunTime);
		}

		// Runs on the socket reader. It must not access the live world,
		// answer pings or mask an unresponsive game thread from the server.
		void ReportGameThreadGap(long now)
		{
			if (now < nextGapReport)
				return;

			var poll = Interlocked.Read(ref gamePollAt);
			if (poll < 0 || now - poll < 10000)
				return;

			nextGapReport = now + 10000;
			Log.WriteRecovery("perf", $"Recovery socket t={now}ms, net={polledFrame}, game poll gap={now - poll}ms, " +
				$"rebuilding={polledWhileRebuilding}, last receive={ReceivedAt}ms, last pong={PongAt}ms, " +
				$"pending={receivedPackets.Count}, outbound={BufferedSendBytes}B.");
		}

		internal void PrepareSeat(HandshakeResponse response, string challenge)
		{
			if (Target.Resume != null)
			{
				ticket = Target.Resume;
				response.Password = null;
				response.AuthSignature = null;
				response.Fingerprint = null;
				if (!string.IsNullOrEmpty(challenge) && challenge.Length <= 256)
					ticket.Sign(response, challenge);
				else
					response.ResumeSlot = ticket.Slot;
				return;
			}

			using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
			seatKey = key.ExportPkcs8PrivateKey();
			response.SeatPublicKey = Convert.ToBase64String(key.ExportSubjectPublicKeyInfo());
		}

		internal void StartRecovery(OrderManager manager)
		{
			if (Recovery != null)
				return;

			sender = new RecoverySender(WritePacket, tcp.Close);
			Recovery = new RecoveryClient(manager, this, boundEpoch, boundAttempt);
			var settings = manager.LobbyInfo.GlobalSettings;
			var local = manager.LocalClient;
			if (seatKey == null || local == null || local.IsObserver || (!settings.Dedicated && local.IsAdmin))
				return;

			try
			{
				ticket = new ResumeTicket(settings, local.Index, EndPoint, seatKey, Target.DirectoryUrl);
				ticket.Save();
			}
			catch (Exception e) when (e is IOException || e is UnauthorizedAccessException || e is CryptographicException)
			{
				Log.Write("client", $"Cannot persist resume ticket ({e.GetType().Name}).");
				TextNotificationsManager.AddSystemLine(RecoveryMessages.NoTicket);
			}
		}

		internal void ClearRecoveryQueues()
		{
			// Do not clear the socket queue. It may already contain the new epoch.
			sentOrders.Clear();
			sentImmediateOrders.Clear();
			queuedSyncPackets.Clear();
			sentSync.Clear();
		}

		internal void SendRecovery(byte[] data)
		{
			var packet = new byte[4 + data.Length];
			data.CopyTo(packet, 4);
			Send(packet);
		}

		public ConnectionTarget ReturnTarget => ticket == null ? null : new ConnectionTarget(ticket.Host, ticket.Port, ticket);

		internal void ForgetTicket()
		{
			ticket?.Forget();
			ticket = null;
		}

		void ReceiveRecovery(OrderManager manager, byte[] data)
		{
			try
			{
				using var reader = RecoveryWire.Open(data, 4, out var op, out var epoch, out var attempt);
				if (op == RecoveryOp.Bind)
				{
					var id = reader.ReadInt32();
					RecoveryIO.RequireEnd(reader);
					if (manager.GameStarted || ticket == null || id != ticket.Slot || boundAttempt != 0 ||
						epoch <= 0 || attempt <= 0)
						throw new InvalidDataException("Invalid resume binding.");

					clientId = id;
					boundEpoch = epoch;
					boundAttempt = attempt;
					manager.Rebuilding = true;
					return;
				}

				if (Recovery == null)
					throw new InvalidDataException("Unexpected recovery message before game start.");

				Recovery.Receive(op, epoch, attempt, reader);
			}
			catch (Exception e) when (e is InvalidDataException || e is IOException || e is ArgumentException ||
				e is OverflowException || e is FormatException)
			{
				Log.Write("client", $"Invalid recovery transmission ({e.GetType().Name}).");
				tcp?.Close();
			}
		}
	}
}
