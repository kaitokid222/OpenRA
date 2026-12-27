// Copyright (c) The OpenRA Developers and Contributors. GPL-3.0-or-later; see COPYING.
using System;
using System.Collections.Concurrent;
using System.IO;
using System.Net.Sockets;
using System.Threading;

namespace OpenRA.Network
{
	// A single background writer preserves the exact packet order. A stalled
	// TCP write must not stall simulation, rendering or local input. Once the
	// bounded queue fills, resume via a new connection instead of silently
	// dropping a command or building up an unbounded stale backlog.
	sealed class RecoverySender : IDisposable
	{
		internal const int MaxBytes = 2 * 1024 * 1024;
		readonly BlockingCollection<(byte[] Data, bool Pong)> packets = new(256);
		readonly Action<byte[], bool> write;
		readonly Action failed;
		int buffered;
		volatile bool stopping;

		public int Buffered => Volatile.Read(ref buffered);

		public RecoverySender(Action<byte[], bool> write, Action failed)
		{
			this.write = write;
			this.failed = failed;
			new Thread(WriteLoop) { Name = "Multiplayer send", IsBackground = true }.Start();
		}

		public bool TryQueue(byte[] data, bool pong)
		{
			if (stopping || data.Length > MaxBytes)
				return false;

			var total = Interlocked.Add(ref buffered, data.Length);
			try
			{
				if (total <= MaxBytes && packets.TryAdd((data, pong)))
					return true;
			}
			catch (InvalidOperationException) { /* Connection already closed. */ }

			Interlocked.Add(ref buffered, -data.Length);
			return false;
		}

		void WriteLoop()
		{
			try
			{
				foreach (var (data, pong) in packets.GetConsumingEnumerable())
				{
					try
					{
						if (!stopping)
							write(data, pong);
					}
					finally
					{
						Interlocked.Add(ref buffered, -data.Length);
					}
				}
			}
			catch (Exception e) when (e is IOException || e is SocketException || e is InvalidOperationException)
			{
				if (!stopping)
				{
					Dispose();
					failed();
				}
			}
			finally
			{
				while (packets.TryTake(out var packet))
					Interlocked.Add(ref buffered, -packet.Data.Length);
			}
		}

		public void Dispose()
		{
			stopping = true;
			packets.CompleteAdding();
		}
	}
}
