#if IRONPOINTX
// Copyright (c) The OpenRA Developers and Contributors. GPL-3.0-or-later; see COPYING.
using System;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using IronPointX.Core.Content;
using OpenRA.Server;

namespace OpenRA.Network
{
	/// <summary>One receiver per connection. Only the game thread registers a verified map.</summary>
	public sealed class MapTransfer : IDisposable
	{
		internal const int PartSize = 48 * 1024;
		readonly OrderManager manager;
		int revision = -1;
		string wire;
		long offset = -1, requested;
		CancellationTokenSource transfer;
		Task<string> preparing;
		ContentLock selection;
		volatile string detail;

		Session.Global Global => manager.LobbyInfo.GlobalSettings;
		public string Failure { get; private set; }
		public bool Ready => Global.PackageRevision == 0 || (revision == Global.PackageRevision &&
			manager.LocalClient?.PackageConfirmed == revision && Failure == null);
		public bool CanRetry => Failure != null && (string.IsNullOrEmpty(Global.PackageError) || manager.LocalClient?.IsAdmin == true);
		public string Summary => selection == null ? null : string.Join(" · ", selection.Mods.Prepend(selection.Map).Select(s => $"{s.Id} {s.Version}"));
		public string Status => Failure ?? (Ready ? Summary : offset >= 0 ?
			$"Karte {selection.Map.Id} · {offset * 100 / selection.Map.Size} %" : detail ?? "Paketprüfung …");

		internal MapTransfer(OrderManager manager) { this.manager = manager; }

		static string Hash(string value) => Package.Hash(new MemoryStream(Package.Utf8.GetBytes(value)));
		internal static string Runtime => Hash($"{Game.EngineVersion}|orders={ProtocolVersion.Orders}|package=1|script=1");
		internal static string Confirmation(Session.Global gs) => Hash($"{gs.PackageRevision}|{gs.Map}|{gs.PackageSelection}|{Runtime}");

		internal static string Error(Exception ex)
		{
			var value = ex is InvalidDataException || ex is FormatException ? ex.Message :
				ex is OperationCanceledException ? "Zeitüberschreitung der Paketprüfung." : "Paket konnte nicht geladen werden. Details stehen im Protokoll.";
			value = value.Replace('\r', ' ').Replace('\n', ' ').Replace('\t', ' ').Replace('#', ' ');
			return value.Length > 300 ? value[..300] : value;
		}

		void Issue(string command) => manager.IssueOrder(Order.Command($"ipx_pack {revision} {command}"));

		internal void Observe(bool retry = false)
		{
			var global = Global;
			if (manager.GameStarted || manager.Rebuilding || manager.Connection is not NetworkConnection || global.PackageRevision == 0)
				return;

			if (!retry && revision == global.PackageRevision && wire == global.PackageSelection &&
				(string.IsNullOrEmpty(global.PackageError) || Failure == global.PackageError))
				return;

			Dispose();
			revision = global.PackageRevision;
			wire = global.PackageSelection;
			selection = null;
			Failure = null;
			detail = null;
			if (!string.IsNullOrEmpty(global.PackageError))
			{
				Failure = global.PackageError;
				return;
			}

			if (string.IsNullOrEmpty(wire))
				return;

			try
			{
				var content = ContentSession.Active;
				if (content == null || global.PackageRuntime != Runtime)
					throw new InvalidDataException("Engine, Befehlsformat oder Paket- und Skriptversion stimmen nicht überein.");

				selection = ContentLock.FromWire(wire);
				if (!selection.Mods.Contains(PackageStamp.From(content.Mount.Base)))
					throw new InvalidDataException($"Andere Basismod erforderlich: {Summary}");

				if (content.Matches.HasMap(selection.Map))
					Prepare();
				else
				{
					var part = content.Matches.Partial(selection.Map);
					offset = File.Exists(part) ? new FileInfo(part).Length : 0;
					if (offset >= selection.Map.Size)
					{
						File.Delete(part);
						offset = 0;
					}

					Request();
				}
			}
			catch (Exception ex) { Fail(ex); }
		}

		void Request()
		{
			requested = Game.RunTime;
			Issue("get " + offset);
		}

		internal void Part(string packet)
		{
			if (offset < 0 || manager.GameStarted || revision != Global.PackageRevision || selection == null)
				return;
			var args = packet.Split(' ', 3);
			if (args.Length != 3 || !int.TryParse(args[0], out var rev) || revision != rev ||
				!long.TryParse(args[1], out var at) || at != offset)
				return;

			try
			{
				if (args[2].Length > PartSize * 4 / 3 || args[2] == "-")
					throw new InvalidDataException("Kartentransfer abgebrochen.");
				var bytes = Convert.FromBase64String(args[2]);
				if (bytes.Length == 0 || offset + bytes.Length > selection.Map.Size)
					throw new InvalidDataException("Ungültige Größe des Kartenabschnitts.");

				var part = ContentSession.Active.Matches.Partial(selection.Map);
				Directory.CreateDirectory(Path.GetDirectoryName(part));
				using (var file = new FileStream(part, FileMode.Append, FileAccess.Write, FileShare.None))
				{
					if (file.Length != offset)
						throw new InvalidDataException("Kartentransfer wurde unterbrochen.");

					file.Write(bytes);
					offset += bytes.Length;
				}

				if (offset < selection.Map.Size)
					Request();
				else
					Prepare();
			}
			catch (Exception ex) { Fail(ex); }
		}

		void Prepare()
		{
			transfer = new CancellationTokenSource();
			var token = transfer.Token;
			var wanted = selection;
			var received = offset >= 0;
			offset = -1;
			var store = ContentSession.Active.Matches;
			var available = Game.ModData.MapCache[Global.Map].Status == MapStatus.Available;
			preparing = Task.Run(async () =>
			{
				token.ThrowIfCancellationRequested();
				if (received)
					store.FinishMap(wanted.Map);

				var set = await store.ForRoom(wanted, token, info =>
				{
					if (!token.IsCancellationRequested)
						detail = "Prüfe " + info;
				});
				token.ThrowIfCancellationRequested();
				return available ? null : store.Materialize(set);
			}, token);
		}

		internal void Pump()
		{
			if (offset >= 0 && Game.RunTime - requested > 15000)
				Fail(new InvalidDataException("Kartentransfer unterbrochen. Zum Fortsetzen erneut versuchen."));
			if (preparing == null || !preparing.IsCompleted || manager.GameStarted)
				return;

			var result = preparing;
			preparing = null;
			if (revision != Global.PackageRevision || wire != Global.PackageSelection)
				return;
			try
			{
				var folder = result.GetAwaiter().GetResult();
				if (folder != null)
					Game.ModData.MapCache.LoadMaps(Game.ModData, Global.Map, folder);
				Verify(Game.ModData.MapCache, Global.Map, wire);
				detail = "Bestätigung …";
				Issue("ack " + Confirmation(Global));
				Game.SyncLobbyInfo();
			}
			catch (Exception ex) { Fail(ex); }
		}

		internal static void Start(MapCache maps, string uid, Session.Global gs)
		{
			if (string.IsNullOrEmpty(gs.PackageSelection))
				return;

			Verify(maps, uid, gs.PackageSelection);
			if (!Game.IsReconstructing && ContentSession.Active != null)
				ContentSession.Active.Matches.Retain(ContentLock.FromWire(gs.PackageSelection));
		}

		// Only explicit replay playback may access the library. Browsing, save checks
		// and resume tickets must stay offline and must not trigger downloads.
		public static Func<CancellationToken, Task> ReplayRecovery(GameInformation info)
		{
			var content = ContentSession.Active;
			if (content == null || string.IsNullOrEmpty(info.PackageSelection) ||
				!string.IsNullOrEmpty(info.PackageRuntime) && info.PackageRuntime != Runtime)
				return null;

			try
			{
				var selection = ContentLock.FromWire(info.PackageSelection);
				if (content.Matches.NeedsReplayDownload(selection))
					return token => content.Matches.RecoverReplay(selection, token);
			}
			catch (Exception ex)
			{
				Log.Write("debug", $"Replay package list: {ex}");
			}

			return null;
		}

		public static bool Compatible(MapCache maps, string uid, string wire, string runtime, out string error)
		{
			try
			{
				if (!string.IsNullOrEmpty(runtime) && runtime != Runtime)
					throw new InvalidDataException("Diese Aufnahme benötigt die ursprüngliche Engine samt Befehls- und Skriptformat.");
				if (string.IsNullOrEmpty(wire) && maps[uid].Status != MapStatus.Available)
					throw new InvalidDataException($"Ältere Aufnahme ohne Paketliste. Die ursprüngliche Karte {uid} und ihre Spielversion fehlen.");

				Verify(maps, uid, wire);
				error = null;
				return true;
			}
			catch (Exception ex)
			{
				Log.Write("debug", $"Saved package set: {ex}");
				error = Error(ex);
				return false;
			}
		}

		internal static void Verify(MapCache maps, string uid, string wire)
		{
			if (string.IsNullOrEmpty(wire))
				return;

			var expected = ContentLock.FromWire(wire);
			if (maps[uid].Status != MapStatus.Available && ContentSession.Active != null)
				maps.LoadMaps(Game.ModData, uid, ContentSession.Active.Matches.Restore(expected));

			if (maps[uid].Status != MapStatus.Available ||
				PackageMount.ReadLock(maps[uid].Path).Fingerprint() != expected.Fingerprint())
				throw new InvalidDataException($"Die benötigte Karte {expected.Map.Id} {expected.Map.Version} ({expected.Map.Digest}) ist nicht verfügbar.");
		}

		public void Retry()
		{
			if (!CanRetry)
				return;
			if (!string.IsNullOrEmpty(Global.PackageError))
				Issue("retry 0");
			else
				Observe(true);
		}

		void Fail(Exception ex)
		{
			Dispose();
			Failure = Error(ex);
			Log.Write("client", $"Package transfer {revision}: {ex}");
		}

		public void Dispose()
		{
			transfer?.Cancel();
			transfer?.Dispose();
			transfer = null;
			preparing = null;
			offset = -1;
		}
	}
}
#else
using System;
using System.IO;
using System.Threading;
using System.Threading.Tasks;

namespace OpenRA.Network
{
	// Never fall back to a map with a matching UID for a package-bound save or replay.
	public static class MapTransfer
	{
		public static bool Compatible(MapCache maps, string uid, string wire, string runtime, out string error)
		{
			if (!string.IsNullOrEmpty(wire) || !string.IsNullOrEmpty(runtime))
				error = "This match requires the original package runtime.";
			else if (maps[uid].Status != MapStatus.Available)
				error = $"Required map {uid} is unavailable.";
			else
				error = null;

			return error == null;
		}

		internal static void Start(MapCache maps, string uid, Session.Global gs)
		{
			if (!Compatible(maps, uid, gs.PackageSelection, gs.PackageRuntime, out var error))
				throw new InvalidDataException(error);
		}

		public static Func<CancellationToken, Task> ReplayRecovery(GameInformation info) => null;
	}
}
#endif
