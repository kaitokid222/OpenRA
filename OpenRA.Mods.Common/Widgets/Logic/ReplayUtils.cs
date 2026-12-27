#region Copyright & License Information
/*
 * Copyright (c) The OpenRA Developers and Contributors
 * This file is part of OpenRA, which is free software. It is made
 * available to you under the terms of the GNU General Public License
 * as published by the Free Software Foundation, either version 3 of
 * the License, or (at your option) any later version. For more
 * information, see COPYING.
 */
#endregion

using System;
using System.Threading;
using System.Threading.Tasks;
using OpenRA.FileFormats;
using OpenRA.Network;
using OpenRA.Widgets;

namespace OpenRA.Mods.Common.Widgets.Logic
{
	public static class ReplayUtils
	{
		[FluentReference]
		const string IncompatibleReplayTitle = "dialog-incompatible-replay.title";

		[FluentReference]
		const string IncompatibleReplayPrompt = "dialog-incompatible-replay.prompt";

		[FluentReference]
		const string IncompatibleReplayAccept = "dialog-incompatible-replay.confirm";

		[FluentReference]
		const string UnknownVersion = "dialog-incompatible-replay.prompt-unknown-version";

		[FluentReference]
		const string UnknownMod = "dialog-incompatible-replay.prompt-unknown-mod";

		[FluentReference("mod")]
		const string UnvailableMod = "dialog-incompatible-replay.prompt-unavailable-mod";

		[FluentReference("version")]
		const string IncompatibleVersion = "dialog-incompatible-replay.prompt-incompatible-version";

		[FluentReference("map")]
		const string UnavailableMap = "dialog-incompatible-replay.prompt-unavailable-map";

		[FluentReference("reason")]
		internal const string ContentError = "ipx-content-error";

		[FluentReference]
		const string Downloading = "ipx-replay-downloading";

		[FluentReference]
		const string Library = "ipx-library-public";

		static readonly Action DoNothing = () => { };

		public static bool TryJoinReplay(ReplayMetadata replay, ModData modData, Action onCancel = null)
		{
			return TryJoinReplay(replay, modData, onCancel, null);
		}

		internal static bool TryJoinReplay(ReplayMetadata replay, ModData modData, Action onCancel, Action onJoined)
		{
			if (!PromptConfirmReplayCompatibility(replay, modData, onCancel, recover =>
				Download(recover, modData, onCancel ?? DoNothing, () =>
				{
					if (PromptConfirmReplayCompatibility(replay, modData, onCancel))
						Join(replay, modData, onCancel, onJoined);
				})))
				return false;

			return Join(replay, modData, onCancel, onJoined);
		}

		static bool Join(ReplayMetadata replay, ModData modData, Action onCancel, Action onJoined)
		{
			try
			{
				Game.JoinReplay(replay.FilePath);
			}
			catch (Exception ex)
			{
				// A replay may have been removed or truncated after the browser
				// read its metadata. Joining parses it before replacing the game.
				Log.Write("debug", ex.ToString());
				return IncompatibleReplayDialog(modData, onCancel ?? DoNothing, IncompatibleReplayPrompt);
			}

			onJoined?.Invoke();
			return true;
		}

		static void Download(Func<CancellationToken, Task> recover, ModData modData, Action onCancel, Action onReady)
		{
			var cancel = new CancellationTokenSource();
			var token = cancel.Token;
			ConfirmationDialogs.ButtonPrompt(modData, Library, Downloading, onCancel: () =>
			{
				cancel.Cancel();
				onCancel();
			});

			var window = Ui.CurrentWindow();
			Task.Run(async () =>
			{
				Exception failure = null;
				try
				{
					await recover(token).ConfigureAwait(false);
				}
				catch (Exception ex)
				{
					failure = ex;
					Log.Write("debug", $"Replay recovery: {ex}");
				}

				Game.RunAfterTick(() =>
				{
					cancel.Dispose();
					if (token.IsCancellationRequested || modData != Game.ModData || window != Ui.CurrentWindow())
						return;

					Ui.CloseWindow();
					if (failure != null)
						IncompatibleReplayDialog(modData, onCancel, ContentError, "reason",
							failure is System.IO.InvalidDataException ? failure.Message : "Package download failed.");
					else
						onReady();
				});
			});
		}

		public static bool PromptConfirmReplayCompatibility(ReplayMetadata replayMeta, ModData modData, Action onCancel = null,
			Action<Func<CancellationToken, Task>> recover = null)
		{
			onCancel ??= DoNothing;

			if (replayMeta == null)
				return IncompatibleReplayDialog(modData, onCancel, IncompatibleReplayPrompt);

			var version = replayMeta.GameInfo.Version;
			if (version == null)
				return IncompatibleReplayDialog(modData, onCancel, UnknownVersion);

			var mod = replayMeta.GameInfo.Mod;
			if (mod == null)
				return IncompatibleReplayDialog(modData, onCancel, UnknownMod);

			if (!Game.Mods.ContainsKey(mod))
				return IncompatibleReplayDialog(modData, onCancel, UnvailableMod, "mod", mod);

			if (Game.Mods[mod].Metadata.Version != version)
				return IncompatibleReplayDialog(modData, onCancel, IncompatibleVersion, "version", version);

			var info = replayMeta.GameInfo;
			if (string.IsNullOrEmpty(info.PackageSelection) && info.GetMapPreview(modData).Status != MapStatus.Available)
				return IncompatibleReplayDialog(modData, onCancel, UnavailableMap, "map", info.MapUid);

			if (!MapTransfer.Compatible(modData.MapCache, info.MapUid, info.PackageSelection, info.PackageRuntime, out var reason))
			{
				if (recover == null || !Game.Settings.Game.AllowDownloading || MapTransfer.ReplayRecovery(info) is not { } download)
					return IncompatibleReplayDialog(modData, onCancel, ContentError, "reason", reason);

				recover(download);
				return false;
			}

			return true;
		}

		static bool IncompatibleReplayDialog(ModData modData, Action onCancel, string text, params object[] args)
		{
			ConfirmationDialogs.ButtonPrompt(
				modData, IncompatibleReplayTitle, text, textArguments: args, onCancel: onCancel, cancelText: IncompatibleReplayAccept);
			return false;
		}
	}
}
