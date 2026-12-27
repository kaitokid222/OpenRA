// Copyright (c) The OpenRA Developers and Contributors. GPL-3.0-or-later; see COPYING.
using System;
using System.Diagnostics;
using OpenRA.Support;

namespace OpenRA.Network
{
	// Ten-second windows on the simulation thread. The socket read timestamp is
	// independent of this clock's sampling cadence. An unanswered ping paired
	// with fresh input distinguishes a blocked game loop from network silence.
	sealed class RecoveryMetrics
	{
		struct Samples
		{
			int count;
			double total;
			double max;

			public void Add(double elapsed)
			{
				count++;
				total += elapsed;
				max = Math.Max(max, elapsed);
			}

			public string Finish()
			{
				var summary = count == 0 ? "-" : $"{count}x {total / count:F2}/{max:F2}ms";
				this = default;
				return summary;
			}
		}

		readonly NetworkConnection network;
		long nextReport = Game.RunTime + 10000;
		long lastFrameAt = Game.RunTime;
		long waitingSince = -1;
		long waited;
		Samples simulation;
		Samples render;
		Samples bots;
		Samples checkpoint;

		public RecoveryMetrics(NetworkConnection network) { this.network = network; }

		static double Elapsed(long start) => (Stopwatch.GetTimestamp() - start) * 1000d / Stopwatch.Frequency;

		public void Rendered(long start) => render.Add(Elapsed(start));
		public void Sealed(long start) => checkpoint.Add(Elapsed(start));

		public void Tick(OrderManager manager, long start, bool advanced)
		{
			var now = Game.RunTime;
			if (advanced)
			{
				if (waitingSince >= 0)
					waited += now - waitingSince;

				waitingSince = -1;
				lastFrameAt = now;
				simulation.Add(Elapsed(start));
				bots.Add(PerfHistory.Items["bot_tick"].Val + PerfHistory.Items["bot_attack_response"].Val);
			}
			else if (waitingSince < 0)
				waitingSince = now;

			if (now < nextReport)
				return;

			nextReport = now + 10000;
			if (waitingSince >= 0)
			{
				waited += now - waitingSince;
				waitingSince = now;
			}

			Log.WriteRecovery("perf", $"Recovery t={now}ms, net={manager.NetFrameNumber - 1}, world={manager.World.WorldTick}, " +
				$"last receive={network.ReceivedAt}ms, last tick={lastFrameAt}ms, last pong={network.PongAt}ms, " +
				$"waiting={waited}ms, buffered={manager.OrderQueueLength}, outbound={network.BufferedSendBytes}B, " +
				$"suspended={Game.Renderer.WindowIsSuspended}. " +
				$"Count average/max: tick={simulation.Finish()}, " +
				$"bot={bots.Finish()}, render={render.Finish()}, seal={checkpoint.Finish()}.");
			waited = 0;
		}
	}
}
