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
using System.Linq;
using OpenRA.Traits;

namespace OpenRA.Mods.Common.Traits
{
	// Terrain tools can apply individual cells without occupying the rest of the footprint.
	public interface IPartialBuildingFootprintInfo : ITraitInfoInterface { }

	public static class BuildingUtils
	{
		static readonly CVec[] LineDirections = [new(1, 0), new(0, 1), new(-1, 0), new(0, -1)];

		public static bool IsCellBuildable(this World world, CPos cell, ActorInfo ai, BuildingInfo bi, Actor toIgnore = null)
		{
			if (!world.Map.Contains(cell))
				return false;

			if (!bi.AllowInvalidPlacement)
			{
				// Replaceable actors are rare, so avoid initializing state unless we have to
				var checkReplacements = ai != null && ai.HasTraitInfo<ReplacementInfo>();
				HashSet<string> acceptedReplacements = null;

				var foundActors = false;
				foreach (var a in world.ActorMap.GetActorsAt(cell))
				{
					if (a == toIgnore)
						continue;

					// If this is potentially a replacement actor we must check *all* cell occupants
					// before we know the placement is invalid
					// Otherwise, we can bail immediately
					if (!checkReplacements)
						return false;

					foundActors = true;
					foreach (var r in a.TraitsImplementing<Replaceable>())
					{
						if (r.IsTraitDisabled)
							continue;

						acceptedReplacements ??= [];

						acceptedReplacements.UnionWith(r.Info.Types);
					}
				}

				// Replacements are enabled and the cell contained at least one (not ignored) actor or building bib
				var foundBuilding = world.WorldActor.Trait<BuildingInfluence>().AnyBuildingAt(cell);
				if (foundActors || foundBuilding)
				{
					// The cell contains at least one actor, and none were replaceable
					if (acceptedReplacements == null)
						return false;

					// The cell contains at least one replaceable actor, but not of the types we accept
					var foundReplacement = ai.TraitInfos<ReplacementInfo>()
						.Any(r => r.ReplaceableTypes.Overlaps(acceptedReplacements));

					if (!foundReplacement)
						return false;
				}
			}
			else
			{
				// HACK: To preserve legacy behaviour, AllowInvalidPlacement should display red placement indicators
				// if (and only if) there is a building or bib in the cell
				if (world.WorldActor.Trait<BuildingInfluence>().AnyBuildingAt(cell))
					return false;
			}

			// Buildings can never be placed on ramps
			return world.Map.Ramp[cell] == 0 && bi.TerrainTypes.Contains(world.Map.GetTerrainInfo(cell).Type);
		}

		// Exits and rally points may be walkable even when resources prevent construction.
		public static bool CanPlaceBuildingTile(this World world, CPos cell, ActorInfo ai, BuildingInfo bi, IResourceLayer resources, Actor toIgnore = null)
		{
			return world.IsCellBuildable(cell, ai, bi, toIgnore) && resources?.GetResource(cell).Type == null;
		}

		public static bool CanPlaceBuilding(this World world, CPos cell, ActorInfo ai, BuildingInfo bi, Actor toIgnore)
		{
			if (bi.AllowInvalidPlacement)
				return true;

			var resources = world.WorldActor.TraitOrDefault<IResourceLayer>();
			bool CanPlace(CPos t) => world.CanPlaceBuildingTile(t, ai, bi, resources, toIgnore);
			return bi is IPartialBuildingFootprintInfo ? bi.Tiles(cell).Any(CanPlace) : bi.Tiles(cell).All(CanPlace);
		}

		public static IEnumerable<(CPos Cell, Actor Actor)> GetLineBuildCells(World world, CPos cell, ActorInfo ai, BuildingInfo bi, Player owner)
		{
			var lbi = ai.TraitInfo<LineBuildInfo>();
			var segment = string.IsNullOrEmpty(lbi.SegmentType) ? ai : world.Map.Rules.Actors[lbi.SegmentType];
			var building = segment.TraitInfo<BuildingInfo>();

			if (world.CanPlaceBuilding(cell, ai, bi, null))
				yield return (cell, null);

			var resources = world.WorldActor.TraitOrDefault<IResourceLayer>();
			foreach (var direction in LineDirections)
			{
				for (var distance = 1; distance < lbi.Range; distance++)
				{
					var candidate = cell + distance * direction;
					if (!world.Map.Contains(candidate) || !owner.Shroud.IsExplored(candidate))
						break;

					if (world.CanPlaceBuildingTile(candidate, segment, building, resources))
						continue;

					var node = world.ActorMap.GetActorsAt(candidate).FirstOrDefault(a =>
						(!lbi.RequireOwnedNodes || a.Owner == owner) && a.Info.TraitInfos<LineBuildNodeInfo>()
							.Any(info => info.Types.Overlaps(lbi.NodeTypes) && info.Connections.Contains(direction)));
					if (node != null && Enumerable.Range(1, distance - 1).All(i =>
						building.IsCloseEnoughToBase(world, owner, segment, cell + i * direction)))
						for (var i = 1; i < distance; i++)
							yield return (cell + i * direction, node);

					break;
				}
			}
		}
	}
}
