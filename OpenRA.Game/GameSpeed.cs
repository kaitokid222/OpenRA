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

using System.Collections.Generic;
using OpenRA.Traits;

namespace OpenRA
{
	public class GameSpeed
	{
		[FluentReference]
		[FieldLoader.Require]
		public readonly string Name;

		[FieldLoader.Require]
		public readonly int Timestep;

		[FieldLoader.Require]
		public readonly int OrderLatency;

		// Scale wall time only. Simulation rules and animations still use the
		// original duration of a tick, including when playing back a recording.
		public readonly int SpeedPercent = 100;

		public int FrameInterval(int frame, int step)
		{
			if (SpeedPercent == 100 || step <= 1)
				return step;

			// Difference of successive deadlines carries fractional milliseconds
			// across frames (e.g. 33, 33, 34 at 30 Hz) without a mutable clock.
			var duration = step * 100L;
			return System.Math.Max(1, (int)((frame + 1L) * duration / SpeedPercent - frame * duration / SpeedPercent));
		}

		public int FramesIn(int milliseconds, int frameInterval) =>
			(int)(milliseconds * (long)SpeedPercent / (100L * Timestep * frameInterval));
	}

	public class GameSpeeds : IGlobalModData
	{
		[FieldLoader.Require]
		public readonly string DefaultSpeed;

		[IncludeFluentReferences(LintDictionaryReference.Values)]
		[FieldLoader.LoadUsing(nameof(LoadSpeeds))]
		public readonly Dictionary<string, GameSpeed> Speeds;

		static object LoadSpeeds(MiniYaml y)
		{
			var ret = new Dictionary<string, GameSpeed>();
			var speedsNode = y.NodeWithKeyOrDefault("Speeds");
			if (speedsNode == null)
				throw new YamlException("Error parsing GameSpeeds: Missing Speeds node!");

			foreach (var node in speedsNode.Value.Nodes)
			{
				try
				{
					var speed = FieldLoader.Load<GameSpeed>(node.Value);
					if (speed.SpeedPercent < 1 || speed.SpeedPercent > 100 * speed.Timestep)
						throw new YamlException($"Invalid SpeedPercent for GameSpeed {node.Key}.");

					ret.Add(node.Key, speed);
				}
				catch (FieldLoader.MissingFieldsException e)
				{
					var label = e.Missing.Length > 1 ? "Required properties missing" : "Required property missing";
					throw new YamlException($"Error parsing GameSpeed {node.Key}: {label}: {e.Missing.JoinWith(", ")}");
				}
			}

			return ret;
		}
	}
}
