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
using System.Collections.Frozen;
using System.Collections.Generic;
using System.Linq;

namespace OpenRA.Traits
{
	[Desc("Attach this to the `World` actor.")]
	[TraitLocation(SystemActors.World | SystemActors.EditorWorld)]
	public class FactionInfo : TraitInfo<Faction>
	{
		[FluentReference]
		[Desc("This is the name exposed to the players.")]
		public readonly string Name = null;

		[Desc("This is the internal name for owner checks.")]
		public readonly string InternalName = null;

		[Desc("Pick a random faction as the player's faction out of this list.")]
		public readonly FrozenSet<string> RandomFactionMembers = [];

		[Desc("The side that the faction belongs to. For example, England belongs to the 'Allies' side.")]
		public readonly string Side = null;

		[FluentReference(optional: true)]
		[Desc("This is shown in the lobby as a tooltip.")]
		public readonly string Description = null;

		public readonly bool Selectable = true;
		public readonly string[] Slots = [];

		public static bool AllowsBot(PlayerReference slot, IBotInfo bot) => slot.AllowBots &&
			(slot.AllowedBots.Length == 0 || slot.AllowedBots.Contains(bot.Type));

		// Slots, bot profiles and random selection share one set of eligible factions.
		public static FactionInfo[] Available(IEnumerable<FactionInfo> factions, PlayerReference slot, IBotInfo bot = null)
		{
			if (bot != null && !AllowsBot(slot, bot))
				return [];

			var allowed = factions.Where(f =>
				(f.Selectable || (slot.LockFaction && slot.Faction == f.InternalName)) &&
				(f.Slots.Length == 0 || f.Slots.Contains(slot.Name))).ToArray();
			var normal = allowed.Where(f => f.RandomFactionMembers.Count == 0 &&
				(slot.AllowedFactions.Length == 0 || slot.AllowedFactions.Contains(f.InternalName)) &&
				(bot == null || bot.Factions.Length == 0 || bot.Factions.Contains(f.InternalName))).ToArray();
			var ids = normal.Select(f => f.InternalName).ToHashSet();
			return normal.Concat(allowed.Where(f => f.RandomFactionMembers.Overlaps(ids))).ToArray();
		}

		public static string[] Choices(IEnumerable<FactionInfo> factions, PlayerReference slot, IBotInfo bot = null)
		{
			return Available(factions, slot, bot).Where(f => !slot.LockFaction || slot.Faction == f.InternalName)
				.Select(f => f.InternalName).ToArray();
		}
	}

	public class Faction { /* we're only interested in the Info */ }
}
