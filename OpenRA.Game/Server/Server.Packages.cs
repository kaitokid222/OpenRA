#if IRONPOINTX
// Copyright (c) The OpenRA Developers and Contributors. GPL-3.0-or-later; see COPYING.
using System;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using IronPointX.Core.Content;
using OpenRA.Network;

namespace OpenRA.Server
{
	public sealed partial class Server
	{
		string packageMap;
		PackageSet roomPackages;
		CancellationTokenSource checking;
		bool packageValidationFailed;

		void SelectPackages(bool retry = false)
		{
			var global = LobbyInfo.GlobalSettings;
			var session = ContentSession.Active;
			if (session == null || string.IsNullOrEmpty(global.Map) || (global.Map == packageMap && !retry))
				return;

			packageMap = global.Map;
			checking?.Cancel();
			roomPackages = null;
			packageValidationFailed = false;
			global.PackageSelection = null;
			global.PackageError = null;
			global.PackageRuntime = MapTransfer.Runtime;
			if (IsMultiplayer)
			{
				global.PackageRevision++;
				foreach (var client in LobbyInfo.NonBotClients)
				{
					client.PackageConfirmed = 0;
					if (client.IsReady)
						client.State = Session.ClientState.NotReady;
				}
			}

			try
			{
				var path = ModData.MapCache[global.Map].Path;
				if (string.IsNullOrEmpty(path) || !File.Exists(Path.Combine(path, PackageMount.LockFile)))
				{
					if (IsMultiplayer)
						throw new InvalidDataException("Diese Karte muss zuerst im Editor als .ipxmap gespeichert werden.");

					return;
				}

				var selection = PackageMount.ReadLock(path);
				if (!IsMultiplayer)
				{
					global.PackageSelection = selection.ToWire();
					return;
				}

				var revision = global.PackageRevision;
				checking = new CancellationTokenSource();
				var token = checking.Token;

				// Neither library I/O nor the validation run may block socket handling.
				Task.Run(async () =>
				{
					PackageSet accepted = null;
					string error = null;
					try
					{
						accepted = await session.Matches.ForRoom(selection, token);
					}
					catch (Exception ex)
					{
						if (token.IsCancellationRequested)
							return;

						Log.Write("server", $"Package check {revision}: {ex}");
						error = MapTransfer.Error(ex);
					}

					if (!token.IsCancellationRequested)
						events.Add(new CallbackEvent(() =>
						{
							if (State != ServerState.WaitingPlayers || global.PackageRevision != revision || token.IsCancellationRequested)
								return;

							roomPackages = accepted;
							packageValidationFailed = accepted == null;
							global.PackageSelection = accepted?.Lock.ToWire();
							global.PackageError = error;
							SyncLobbyInfo();
						}));
				});
			}
			catch (Exception ex)
			{
				Log.Write("server", $"Map packages: {ex}");
				packageValidationFailed = true;
				global.PackageError = MapTransfer.Error(ex);
			}
		}

		public bool HasPackages(Session.Client client)
		{
			var revision = LobbyInfo.GlobalSettings.PackageRevision;
			return !IsMultiplayer || revision == 0 ||
				(roomPackages != null && client?.PackageConfirmed == revision);
		}

		bool PackageCommand(string data, Connection conn)
		{
			if (!IsMultiplayer || State != ServerState.WaitingPlayers || !conn.Validated)
				return true;

			var args = data.Split(' ');
			var global = LobbyInfo.GlobalSettings;
			var client = GetClient(conn);
			if (args.Length != 4 || client == null || !int.TryParse(args[1], out var revision) ||
				revision != global.PackageRevision || args[3].Length > 80)
				return true;

			if (args[2] == "retry" && packageValidationFailed && client.IsAdmin)
			{
				SelectPackages(true);
				SyncLobbyInfo();
				return true;
			}

			if (roomPackages == null || HasPackages(client))
				return true;

			if (args[2] == "ack" && args[3] == MapTransfer.Confirmation(global))
			{
				client.PackageConfirmed = revision;
				SyncLobbyClients();
			}
			else if (args[2] == "get" && int.TryParse(args[3], out var offset) &&
				offset >= 0 && offset < roomPackages.Document.Size && conn.QueuedBytes < 2 * Connection.MaxOrderLength)
			{
				// No paths or package kinds are accepted from the client. A room only serves this map.
				try
				{
					using var file = File.OpenRead(roomPackages.Document.Path);
					file.Position = offset;
					var bytes = new byte[Math.Min(MapTransfer.PartSize, roomPackages.Document.Size - offset)];
					var count = file.Read(bytes, 0, bytes.Length);
					SendOrderTo(conn, "PackagePart", $"{revision} {offset} {Convert.ToBase64String(bytes, 0, count)}");
				}
				catch (IOException e)
				{
					Log.Write("server", $"Map transfer: {e}");
					SendOrderTo(conn, "PackagePart", $"{revision} {offset} -");
				}
			}

			return true;
		}
	}
}
#else
namespace OpenRA.Server
{
	public sealed partial class Server
	{
		public bool HasPackages(Network.Session.Client client) => string.IsNullOrEmpty(LobbyInfo.GlobalSettings.PackageSelection);
	}
}
#endif
