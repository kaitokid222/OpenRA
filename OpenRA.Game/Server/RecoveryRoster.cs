// Copyright (c) The OpenRA Developers and Contributors. GPL-3.0-or-later; see COPYING.
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using OpenRA.Network;

namespace OpenRA.Server
{
	// All mutations happen on the server event loop. Times use its monotonic
	// millisecond clock, including while the world is paused or being rewound.
	sealed class RecoverySeat
	{
		public const int Grace = 60000;
		public readonly int Id;
		public readonly bool Observer;
		public readonly bool Admin;
		public readonly string PublicKey;
		public readonly Dictionary<int, byte[]> Pending = [];
		public bool Connected { get; private set; } = true;
		public bool Eliminated;
		public long Deadline { get; private set; }
		public int LastInput;
		public int LastSync;
		public int FirstSync;
		public int HumanFrom;
		public int Controller;
		public long NextNotice;
		int missedTicks;

		// A rollback can complete with no live peers, or while a seat is
		// still catching up. Keep the notice across interrupted transfers.
		public void RecordRollback(int ticks)
		{
			if (!Connected && Combatant && ticks > 0)
				missedTicks = (int)Math.Min(int.MaxValue, (long)missedTicks + ticks);
		}

		public int TakeRollbackNotice()
		{
			var value = missedTicks;
			missedTicks = 0;
			return value;
		}

		public bool Combatant => !Observer && !Eliminated;
		public bool CanReturn => !Connected && Combatant;
		public bool InGrace(long now) => CanReturn && now < Deadline;

		public RecoverySeat(Session.Client client, string key)
		{
			Id = Controller = client.Index;
			Observer = client.IsObserver;
			Admin = client.IsAdmin;
			PublicKey = key;
			FirstSync = 1;
		}

		public void Disconnect(long now, long lastPacket, bool silence)
		{
			if (!Connected)
				return;

			Connected = false;
			Deadline = (silence ? Math.Min(now, lastPacket) : now) + Grace;
			NextNotice = now;
		}

		public void Attach(int committed, int latency)
		{
			Connected = true;
			Deadline = 0;
			ResetInput(committed, latency);

			// A stalled peer can already have submitted the next source frame.
			// Keep it exactly once and tell the new transport where to resume.
			if (Pending.ContainsKey(HumanFrom))
			{
				LastInput++;
				HumanFrom++;
			}
		}

		public void ResetInput(int committed, int latency)
		{
			LastInput = LastSync = committed;
			FirstSync = committed + 1;
			HumanFrom = committed + latency + 1;
		}

		public void Accept(int sourceFrame, int latency, int committed, byte[] payload)
		{
			if (!Connected || sourceFrame != LastInput + 1 || sourceFrame > committed + 1 ||
				sourceFrame + latency <= committed || payload.Length > Connection.MaxOrderLength)
				throw new InvalidDataException("Invalid input frame.");

			Pending.Add(sourceFrame + latency, payload);
			LastInput = sourceFrame;
		}

		public bool Blocks(int frame, long now)
		{
			// A genuine accepted order always wins, even if its owner has since
			// dropped. Only an as-yet unfilled frame may change controller.
			return !Pending.ContainsKey(frame) && frame >= HumanFrom && (Connected || InGrace(now));
		}

		public int Owner(int frame, long now, int substitute)
		{
			if (Pending.ContainsKey(frame))
				return Id;

			if (Connected && frame < HumanFrom)
				return Controller;

			if (Connected || InGrace(now))
				return Id;

			return substitute;
		}
	}

	sealed class RecoveryRoster
	{
		public const int Reservation = 30 * 60 * 1000;
		public readonly RecoverySeat[] Seats;
		public readonly int[] Ids;
		public readonly int Latency;
		public long ReservedUntil { get; private set; }
		public bool Reserved => ReservedUntil != 0;
		public bool Ended;
		public bool Expired(long now) => Reserved && now >= ReservedUntil;

		public RecoveryRoster(Session lobby, int latency, Func<int, string> key)
		{
			Seats = lobby.NonBotClients.Select(c => new RecoverySeat(c, key(c.Index))).ToArray();
			Ids = Seats.Select(s => s.Id).ToArray();
			Latency = latency;
			Reset(0);
		}

		public RecoverySeat Get(int slot) => Seats.FirstOrDefault(s => s.Id == slot);

		public void Refresh(long now)
		{
			if (Ended || Seats.Any(s => s.Combatant && s.Connected) || !Seats.Any(s => s.Combatant))
				ReservedUntil = 0;
			else if (ReservedUntil == 0)
				ReservedUntil = now + Reservation;
		}

		public void Reset(int frame, int[] controllers = null)
		{
			for (var i = 0; i < Seats.Length; i++)
			{
				var seat = Seats[i];
				seat.Controller = controllers == null ? seat.Id : controllers[i];
				seat.Pending.Clear();
				seat.ResetInput(frame, Latency);
			}
		}

		public RecoveryFrame Take(int number, long now)
		{
			if (Reserved || !Seats.Any(s => s.Connected) || Seats.Any(s => s.Blocks(number, now)))
				return null;

			var fallback = Seats.FirstOrDefault(s => s.Connected && s.Combatant) ??
				Seats.First(s => s.Connected);
			var packets = new byte[Seats.Length][];
			var controllers = new int[Seats.Length];
			for (var i = 0; i < Seats.Length; i++)
			{
				var seat = Seats[i];
				var id = seat.Owner(number, now, fallback.Id);
				if (id != seat.Id && Get(id)?.Connected != true)
					id = fallback.Id;

				controllers[i] = id;
				packets[i] = seat.Pending.Remove(number, out var bytes) ? bytes : [];
				seat.Controller = id;
			}

			return new RecoveryFrame(number, controllers, packets);
		}
	}

	// A joining player may briefly hold new releases only once, and only if a
	// small remaining tail stopped shrinking over three one-second samples.
	sealed class RecoveryCatchUp
	{
		public const int MaxHold = 5000;
		long lastSample = -1;
		int previous = int.MaxValue;
		int lastProgress;
		int stalled;
		public long Until { get; private set; }
		public bool Holding(long now) => Until != 0 && now < Until;
		public long Held(long now) => Until == 0 ? 0 : Math.Clamp(now - (Until - MaxHold), 0, MaxHold);

		public bool Sample(long now, int gap, int maxGap, int progress)
		{
			var elapsed = now - lastSample;
			if ((lastSample >= 0 && elapsed < 1000) || Until != 0)
				return false;

			// Never hold a live match for a motionless client. Even with the
			// other peers stopped, the measured rate must cover the remaining tail.
			var advance = progress - lastProgress;
			stalled = gap >= previous && advance > 0 ? stalled + 1 : 0;
			previous = gap;
			lastProgress = progress;
			lastSample = now;
			if (gap < 1 || gap > maxGap || stalled < 3 || (long)advance * MaxHold < gap * elapsed)
				return false;

			Until = now + MaxHold;
			return true;
		}
	}
}
