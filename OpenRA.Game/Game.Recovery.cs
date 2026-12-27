// Copyright (c) The OpenRA Developers and Contributors. GPL-3.0-or-later; see COPYING.
using System;
using System.IO;
using System.Linq;
using OpenRA.Network;

namespace OpenRA
{
	public static partial class Game
	{
		public static bool IsReconstructing { get; private set; }

		public static void RunRecovery(Arguments args, string mapUid)
		{
			var timer = System.Diagnostics.Stopwatch.StartNew();
			InitializeRecovery(args, mapUid);
			var input = Path.Combine(Platform.SupportDir, "history.ipxr");
			var output = Path.Combine(Platform.SupportDir, "verified.bin");
			var persistent = args.GetValue("Game.RecoveryWorker", "False") == "True";
			RecoveryCheckpoint checkpoint = null;

			do
			{
				var id = persistent ? Console.ReadLine() : null;
				if (persistent && !Guid.TryParseExact(id, "N", out _))
					break;

				if (checkpoint != null)
					timer.Restart();

				if (new FileInfo(input).Length > RecoveryTimeline.MaxPackedBytes)
					throw new InvalidDataException("Recovery file too large.");

				var history = RecoveryTimeline.Unpack(File.ReadAllBytes(input));
				var lobby = Session.Deserialize(history.SessionData, "Recovery");
				if (lobby.GlobalSettings.Map != mapUid)
					throw new InvalidDataException("Recovery map mismatch.");

				checkpoint = RecoveryCheckpoint.Load(checkpoint, history, lobby);

				var from = checkpoint.Frame;
				var loadMs = timer.ElapsedMilliseconds;
				var proof = checkpoint.Advance(history);
				if (!persistent)
				{
					File.WriteAllBytes(output, RecoveryIO.Encode(proof.Write));
					Console.WriteLine($"Recovery verified {history.Count} frames. Load {loadMs}ms, replay {timer.ElapsedMilliseconds - loadMs}ms.");
					break;
				}

				var replayMs = timer.ElapsedMilliseconds - loadMs;
				File.WriteAllBytes(output, RecoveryIO.Encode(w =>
				{
					w.Write(from);
					w.Write(loadMs);
					w.Write(replayMs);
					proof.Write(w);
				}));
				Console.WriteLine(id);
				Console.Out.Flush();
			}
			while (persistent);
		}

		internal static OrderManager BeginRecoverySimulation(Session lobby)
		{
			if (!IsReconstructing)
				throw new InvalidOperationException("Reconstruction requires an isolated process.");

			var manager = new OrderManager(new RecoveryConnection()) { LobbyInfo = lobby, Rebuilding = true };
			JoinInner(manager);
			StartGame(lobby.GlobalSettings.Map, WorldType.Regular);
			return manager;
		}

		// A recovery process loads only the requested map. Do not initialize the
		// shellmap, input loop, profile service, mod registration or NAT traversal.
		public static void InitializeRecovery(Arguments args, string mapUid)
		{
			if (ModData != null || string.IsNullOrEmpty(mapUid))
				throw new InvalidOperationException("Recovery requires a fresh process and a map.");

			IsReconstructing = true;
			var engine = args.GetValue("Engine.EngineDir", null);
			var support = args.GetValue("Engine.SupportDir", null);
			if (engine != null)
				Platform.OverrideEngineDir(engine);
			if (support != null)
				Platform.OverrideSupportDir(support);

			InitializeSettings(args);
			foreach (var channel in new[] { "perf", "debug", "server", "sound", "graphics", "geoip", "nat", "client" })
				Log.AddChannel(channel, channel + ".log");

			var platform = new SimulationPlatform();
			Sound = new Sound(platform, Settings.Sound) { DisableAllSounds = true };
			var mod = args.GetValue("Game.Mod", null);
			var explicitMod = mod != null && Directory.Exists(mod);
			Mods = new InstalledMods([Path.Combine(Platform.EngineDir, "mods")], explicitMod ? [mod] : []);
			var id = explicitMod ? new DirectoryInfo(mod).Name : mod ?? Mods.Keys.Single();
			Renderer = new Renderer(platform, Settings.Graphics, Mods[id].RendererConstants.VertexBatchSize);
			ModData = new ModData(Mods[id], Mods);
			Renderer.InitializeFonts(ModData);
			ModData.MapCache.LoadPreviewImages = false;
			ModData.MapCache.LoadMaps(ModData, mapUid, args.GetValue("Game.RecoveryMap", null));
			if (ModData.MapCache[mapUid].Status != MapStatus.Available)
				throw new InvalidDataException("Recovery map not installed.");
		}
	}
}
