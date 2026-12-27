using System;
using OpenRA.Widgets;

namespace OpenRA.Mods.Common.Widgets.Logic
{
	public static class DisplaySettingsPrompt
	{
		[FluentReference]
		const string FailedTitle = "dialog-display-failed.title";

		[FluentReference]
		const string FailedText = "dialog-display-failed.text";

		[FluentReference]
		const string PreviewTitle = "dialog-display-preview.title";

		[FluentReference]
		const string PreviewText = "dialog-display-preview.text";

		[FluentReference]
		const string PreviewConfirm = "dialog-display-preview.confirm";

		[FluentReference]
		const string PreviewCancel = "dialog-display-preview.cancel";

		static bool startupPromptOpen;

		public static void CheckStartup()
		{
			if (!DisplaySettingsTransaction.AwaitingStartupConfirmation || startupPromptOpen)
				return;

			startupPromptOpen = true;
			Show(() => startupPromptOpen = false, () => startupPromptOpen = false);
		}

		public static void Show(Action accepted, Action rejected)
		{
			Widget prompt = null;
			void Expired()
			{
				if (prompt != null && Ui.CurrentWindow() == prompt)
					Ui.CloseWindow();
				rejected();
			}

			if (!DisplaySettingsTransaction.Preview(Expired))
			{
				ConfirmationDialogs.ButtonPrompt(Game.ModData, FailedTitle, FailedText,
					onCancel: rejected, cancelText: "button-back");
				return;
			}

			ConfirmationDialogs.ButtonPrompt(Game.ModData, PreviewTitle, PreviewText,
				onConfirm: () => { DisplaySettingsTransaction.Confirm(); accepted(); }, confirmText: PreviewConfirm,
				onCancel: () => { DisplaySettingsTransaction.Rollback(); rejected(); }, cancelText: PreviewCancel);
			prompt = Ui.CurrentWindow();
		}
	}
}
