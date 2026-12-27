// Copyright (c) The OpenRA Developers and Contributors. GPL-3.0-or-later; see COPYING.
using System;
using System.Diagnostics;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using OpenRA.Network;

namespace OpenRA.Server
{
	// An idle child holds one exact, frozen world. It cannot replace Game.World
	// on a LAN host. Closing the pipe releases it even when the parent exits.
	sealed class RecoveryVerifier : IDisposable
	{
		readonly SemaphoreSlim gate = new(1, 1);
		readonly string map;
		readonly string localMap;
		readonly int keepSeconds;
		Process process;
		string directory;
		Timer eviction;
		long generation;
		bool disposed;

		public int LastStartFrame { get; private set; }

		public RecoveryVerifier(string map, int keepSeconds = 120)
		{
			this.map = map;

			// Only the host chooses a local package. Never take a path from
			// a ticket, remote client or replay archive.
			var preview = Game.ModData.MapCache[map];
			if (preview.Status == MapStatus.Available && preview.Class == MapClassification.User)
				localMap = Path.GetFullPath(preview.Path);

			this.keepSeconds = Math.Clamp(keepSeconds, 0, 600);
		}

		public static async Task<RecoveryProof> Verify(byte[] packed, string map, CancellationToken cancellation)
		{
			using var verifier = new RecoveryVerifier(map, 0);
			return await verifier.Run(packed, cancellation).ConfigureAwait(false);
		}

		void Start()
		{
			directory = Path.Combine(Platform.SupportDir, "Recovery", Guid.NewGuid().ToString("N"));
			Directory.CreateDirectory(directory);
			var start = new ProcessStartInfo
			{
				WorkingDirectory = Platform.EngineDir,
				UseShellExecute = false,
				CreateNoWindow = true,
				RedirectStandardInput = true,
				RedirectStandardOutput = true,
				RedirectStandardError = true
			};

			var dll = Path.Combine(AppContext.BaseDirectory, "OpenRA.Server.dll");
			var host = Path.Combine(AppContext.BaseDirectory, OperatingSystem.IsWindows() ? "OpenRA.Server.exe" : "OpenRA.Server");
			if (Path.GetFileNameWithoutExtension(Environment.ProcessPath).Equals("dotnet", StringComparison.OrdinalIgnoreCase))
			{
				start.FileName = Environment.ProcessPath;
				start.ArgumentList.Add(dll);
			}
			else
				start.FileName = host;

			// Use the host's immutable content projection, including the selected package version.
			start.ArgumentList.Add("Game.Mod=" + Path.GetFullPath(Game.ModData.Manifest.Package.Name));
			start.ArgumentList.Add("Game.Recovery=" + map);
			if (localMap != null)
				start.ArgumentList.Add("Game.RecoveryMap=" + localMap);

			start.ArgumentList.Add("Game.RecoveryWorker=True");
			start.ArgumentList.Add("Engine.EngineDir=" + Platform.EngineDir);
			start.ArgumentList.Add("Engine.SupportDir=" + directory);
			start.ArgumentList.Add("Sound.Mute=True");
			start.ArgumentList.Add("Game.FetchNews=False");
			start.ArgumentList.Add("Debug.CheckVersion=False");

			// A verifier is never the managed room's primary server.
			start.Environment.Remove("IPX_ROOM_STATUS");
			start.Environment.Remove("IPX_ROOM_PARENT");
			process = Process.Start(start);
			process.BeginErrorReadLine();
		}

		// A fixed timeout can reject a valid long match on a cold machine.
		// Budget roughly 1/4 of real time at normal speed, plus initialization.
		// Reservation and per-seat inactivity deadlines run independently.
		internal static int Budget(int frames) =>
			(int)Math.Clamp(120000L + 30L * frames, 300000L, RecoveryRoster.Reservation);

		public async Task<RecoveryProof> Run(byte[] packed, CancellationToken cancellation, int frames = 0)
		{
			if (packed.Length == 0 || packed.Length > RecoveryTimeline.MaxPackedBytes)
				throw new InvalidDataException("Recovery archive outside verifier limits.");

			await gate.WaitAsync(cancellation).ConfigureAwait(false);
			try
			{
				ObjectDisposedException.ThrowIf(disposed, this);

				var request = ++generation;
				if (eviction != null)
				{
					await eviction.DisposeAsync().ConfigureAwait(false);
					eviction = null;
				}

				if (process?.HasExited == true)
					Stop();

				// Retry a failed warm load from the portable archive in a clean
				// child before treating the journal itself as invalid.
				var warm = process != null;
				RecoveryProof proof;
				try
				{
					proof = await Exchange(packed, Budget(frames), cancellation).ConfigureAwait(false);
				}
				catch (Exception e) when (warm && !cancellation.IsCancellationRequested &&
					(e is IOException || e is InvalidDataException || e is InvalidOperationException))
				{
					Stop();
					proof = await Exchange(packed, Budget(frames), cancellation).ConfigureAwait(false);
				}

				if (keepSeconds == 0)
					Stop();
				else
				{
					eviction = new Timer(_ => Evict(request), null, keepSeconds * 1000, Timeout.Infinite);
				}

				return proof;
			}
			catch
			{
				Stop();
				throw;
			}
			finally
			{
				gate.Release();
			}
		}

		async Task<RecoveryProof> Exchange(byte[] packed, int budget, CancellationToken cancellation)
		{
			cancellation.ThrowIfCancellationRequested();
			if (process == null)
				Start();

			using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
			timeout.CancelAfter(budget);
			var input = Path.Combine(directory, "history.ipxr");
			var output = Path.Combine(directory, "verified.bin");
			await File.WriteAllBytesAsync(input, packed, timeout.Token).ConfigureAwait(false);
			var id = Guid.NewGuid().ToString("N");
			await process.StandardInput.WriteLineAsync(id).ConfigureAwait(false);
			string line;
			do
			{
				line = await process.StandardOutput.ReadLineAsync(timeout.Token).ConfigureAwait(false);
				if (line == null)
					throw new InvalidDataException("Independent recovery process failed.");
			}
			while (line != id);

			File.Delete(input);
			using var reader = new BinaryReader(File.OpenRead(output));
			LastStartFrame = reader.ReadInt32();
			var loadMs = reader.ReadInt64();
			var replayMs = reader.ReadInt64();
			var proof = RecoveryProof.Read(reader);
			RecoveryIO.RequireEnd(reader);
			Log.WriteRecovery($"Recovery verified {proof.Frame} frames from {LastStartFrame}, load {loadMs}ms, replay {replayMs}ms, archive {packed.Length} bytes.");
			return proof;
		}

		void Evict(long request)
		{
			if (!gate.Wait(0))
				return;

			try
			{
				if (generation == request)
					Stop();
			}
			finally
			{
				gate.Release();
			}
		}

		void Stop()
		{
			eviction?.Dispose();
			eviction = null;
			if (process != null)
			{
				try
				{
					if (!process.HasExited)
					{
						process.StandardInput.Close();
						if (!process.WaitForExit(500))
							process.Kill(true);
					}

					process.WaitForExit();
				}
				catch (InvalidOperationException) when (process.HasExited) { }
				finally
				{
					process.Dispose();
					process = null;
				}
			}

			if (directory == null)
				return;

			try
			{
				if (Directory.Exists(directory))
					Directory.Delete(directory, true);
			}
			catch (Exception e) when (e is IOException || e is UnauthorizedAccessException)
			{
				Log.WriteRecovery("Could not remove temporary recovery files.");
			}

			directory = null;
		}

		public void Dispose()
		{
			gate.Wait();
			try
			{
				disposed = true;
				Stop();
			}
			finally
			{
				gate.Release();
			}
		}
	}
}
