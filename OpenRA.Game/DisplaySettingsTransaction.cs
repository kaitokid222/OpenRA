using System;
using System.IO;
using System.Linq;

namespace OpenRA
{
	// Recovery metadata only: Game.Settings remains the sole settings store.
	public static class DisplaySettingsTransaction
	{
		static GraphicSettings previous;
		static long deadline;
		static Action expired;
		public static bool IsPending => previous != null;
		public static bool AwaitingStartupConfirmation { get; private set; }
		static string RecoveryPath => Path.Combine(Platform.SupportDir, "display-recovery.yaml");

		public static bool HasChanges(GraphicSettings a, GraphicSettings b) => a.Mode != b.Mode ||
			a.WindowedSize != b.WindowedSize || a.FullscreenSize != b.FullscreenSize ||
			a.VideoDisplay != b.VideoDisplay || a.GLProfile != b.GLProfile || a.UIScale != b.UIScale;

		public static void Begin(GraphicSettings knownGood)
		{
			if (IsPending)
				return;
			previous = knownGood.Clone();

			// Reopening options before a requested renderer restart must not turn the
			// untested profile into the new known-good profile.
			if (File.Exists(RecoveryPath))
			{
				try
				{
					var saved = MiniYaml.FromFile(RecoveryPath, false).Single(n => n.Key == "Previous");
					var pending = new GraphicSettings();
					FieldLoader.Load(pending, saved.Value);
					previous.GLProfile = pending.GLProfile;
				}
				catch (Exception e) when (e is IOException || e is YamlException || e is InvalidOperationException)
				{
					Log.Write("graphics", $"Discarding invalid display recovery metadata: {e.Message}");
				}
			}

			WriteRecovery(false);
		}

		static void WriteRecovery(bool tryOnce)
		{
			Directory.CreateDirectory(Platform.SupportDir);
			var temporary = RecoveryPath + ".tmp";
			new[] { new MiniYamlNode("Previous", FieldSaver.Save(previous)), new MiniYamlNode("TryOnce", tryOnce.ToString()) }.WriteToFile(temporary);
			File.Move(temporary, RecoveryPath, true);
		}

		public static void RecoverAtStartup(Settings settings)
		{
			if (!File.Exists(RecoveryPath))
				return;
			try
			{
				var nodes = MiniYaml.FromFile(RecoveryPath, false).ToList();
				var saved = nodes.Single(n => n.Key == "Previous");
				previous = new GraphicSettings();
				FieldLoader.Load(previous, saved.Value);
				var tryOnce = nodes.Any(n => n.Key == "TryOnce" && bool.TryParse(n.Value.Value, out var value) && value);
				if (tryOnce)
				{
					WriteRecovery(false);
					AwaitingStartupConfirmation = true;
					return;
				}

				FieldLoader.Load(settings.Graphics, FieldSaver.Save(previous));
				settings.Save();
				Clear();
			}
			catch (Exception e) when (e is IOException || e is YamlException || e is InvalidOperationException)
			{
				// A corrupt recovery file must not lock the user out of the application.
				Console.WriteLine($"Unable to read display recovery metadata: {e.Message}");
				settings.Graphics.Mode = WindowMode.Windowed;
				settings.Graphics.WindowedSize = new int2(1280, 720);
				settings.Graphics.GLProfile = GLProfile.Automatic;
				settings.Graphics.UIScale = 1;
				settings.Save();
				previous = null;
				File.Move(RecoveryPath, RecoveryPath + ".invalid", true);
			}
		}

		public static bool Preview(Action onExpired)
		{
			if (previous == null)
				throw new InvalidOperationException("Display preview requires a known-good snapshot.");
			try
			{
				Game.Renderer.ApplyWindowSettings(Game.Settings.Graphics);
				deadline = Game.RunTime + 15000;
				expired = onExpired;
				return true;
			}
			catch (Exception e)
			{
				Log.Write("graphics", $"Display change rejected: {e}");
				Rollback();
				return false;
			}
		}

		public static void Confirm()
		{
			if (previous == null)
				return;
			Game.Settings.Save();
			if (!AwaitingStartupConfirmation && previous.GLProfile != Game.Settings.Graphics.GLProfile)
			{
				var oldProfile = previous.GLProfile;
				previous = Game.Settings.Graphics.Clone();
				previous.GLProfile = oldProfile;
				WriteRecovery(true);
				previous = null;
				deadline = 0;
				expired = null;
			}
			else
				Clear();
		}

		public static void Rollback()
		{
			if (previous == null)
				return;
			FieldLoader.Load(Game.Settings.Graphics, FieldSaver.Save(previous));
			try { Game.Renderer?.ApplyWindowSettings(Game.Settings.Graphics); }
			catch (Exception e) { Log.Write("graphics", $"Display rollback: {e}"); }
			Game.Settings.Save();
			Clear();
		}

		static void Clear()
		{
			previous = null;
			deadline = 0;
			expired = null;
			AwaitingStartupConfirmation = false;
			if (File.Exists(RecoveryPath))
				File.Delete(RecoveryPath);
		}

		public static void Tick()
		{
			if (deadline == 0 || Game.RunTime < deadline)
				return;
			var notify = expired;
			Rollback();
			notify?.Invoke();
		}
	}
}
