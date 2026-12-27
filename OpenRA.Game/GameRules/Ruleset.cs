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
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Linq;
using System.Threading.Tasks;
using OpenRA.FileSystem;
using OpenRA.GameRules;
using OpenRA.Traits;

namespace OpenRA
{
	public sealed record CommandCatalogs(MiniYaml Buttons, MiniYaml Abilities, MiniYaml CommandCards, MiniYaml Requirements)
	{
		public bool IsEmpty => Buttons == null && Abilities == null && CommandCards == null && Requirements == null;
	}

	// Optional mod-owned catalogs. Compile once per isolated set of game rules
	// before IRulesetLoaded captures references. No simulation state lives here.
	public interface IRulesetCatalogLoader : IGlobalModData
	{
		IRulesetCatalog Load(ModData mod, IReadOnlyFileSystem files, MiniYaml weapons, MiniYaml effects, MiniYaml behaviors, CommandCatalogs commands = null);
	}

	public interface IRulesetCatalog
	{
		IReadOnlyDictionary<string, WeaponInfo> Weapons { get; }
		IEnumerable<string> FluentKeys { get; }
		bool GrantsCondition(string name);
		bool ConsumesCondition(string name);
		IEnumerable<TraitInfo> PrepareActor(ActorInfo actor);
		void Validate(Ruleset rules);
	}

	public class Ruleset
	{
		public readonly IRulesetCatalog Catalog;
		public readonly ActorInfoDictionary Actors;
		public readonly IReadOnlyDictionary<string, WeaponInfo> Weapons;
		public readonly IReadOnlyDictionary<string, SoundInfo> Voices;
		public readonly IReadOnlyDictionary<string, SoundInfo> Notifications;
		public readonly IReadOnlyDictionary<string, MusicInfo> Music;
		public readonly ITerrainInfo TerrainInfo;
		public readonly IReadOnlyDictionary<string, MiniYamlNode> ModelSequences;

		// A catalog, its bound weapon callbacks and the actor types referenced by
		// spawn/morph effects form one graph. Changing only the tileset never
		// invokes RulesetLoaded a second time on those shared objects.
		Ruleset(Ruleset bound, ITerrainInfo terrain)
		{
			Catalog = bound.Catalog;
			Actors = bound.Actors;
			Weapons = bound.Weapons;
			Voices = bound.Voices;
			Notifications = bound.Notifications;
			Music = bound.Music;
			ModelSequences = bound.ModelSequences;
			TerrainInfo = terrain;
		}

		public Ruleset(
			IReadOnlyDictionary<string, ActorInfo> actors,
			IReadOnlyDictionary<string, WeaponInfo> weapons,
			IReadOnlyDictionary<string, SoundInfo> voices,
			IReadOnlyDictionary<string, SoundInfo> notifications,
			IReadOnlyDictionary<string, MusicInfo> music,
			ITerrainInfo terrainInfo,
			IReadOnlyDictionary<string, MiniYamlNode> modelSequences,
			IRulesetCatalog catalog = null)
		{
			Catalog = catalog;
			Actors = new ActorInfoDictionary(actors);
			Weapons = weapons;
			Voices = voices;
			Notifications = notifications;
			Music = music;
			TerrainInfo = terrainInfo;
			ModelSequences = modelSequences;
			Catalog?.Validate(this);

			foreach (var a in Actors.Values)
			{
				foreach (var t in a.TraitInfos<IRulesetLoaded>())
				{
					try
					{
						t.RulesetLoaded(this, a);
					}
					catch (YamlException e)
					{
						throw new YamlException($"Actor type {a.Name}: {e.Message}");
					}
				}
			}

			foreach (var weapon in Weapons)
			{
				if (weapon.Value.Projectile is IRulesetLoaded<WeaponInfo> projectileLoaded)
				{
					try
					{
						projectileLoaded.RulesetLoaded(this, weapon.Value);
					}
					catch (YamlException e)
					{
						throw new YamlException($"Projectile type {weapon.Key}: {e.Message}");
					}
				}

				foreach (var warhead in weapon.Value.Warheads)
				{
					if (warhead is IRulesetLoaded<WeaponInfo> cacher)
					{
						try
						{
							cacher.RulesetLoaded(this, weapon.Value);
						}
						catch (YamlException e)
						{
							throw new YamlException($"Weapon type {weapon.Key}: {e.Message}");
						}
					}
				}
			}
		}

		public IEnumerable<KeyValuePair<string, MusicInfo>> InstalledMusic { get { return Music.Where(m => m.Value.Exists); } }

		static IReadOnlyDictionary<string, T> MergeOrDefault<T>(string name,
			IReadOnlyFileSystem fileSystem,
			IEnumerable<string> files,
			MiniYaml additional,
			IReadOnlyDictionary<string, T> defaults,
			Func<MiniYamlNode, T> makeObject,
			Func<MiniYamlNode, bool> filterNode = null)
		{
			if (additional == null && defaults != null)
				return defaults;

			IEnumerable<MiniYamlNode> yamlNodes = MiniYaml.Load(fileSystem, files, additional);

			// Optionally, the caller can filter out elements from the loaded set of nodes. Default behavior is unfiltered.
			if (filterNode != null)
				yamlNodes = yamlNodes.Where(k => !filterNode(k));

			return yamlNodes.ToDictionaryWithConflictLog(k => k.Key.ToLowerInvariant(), makeObject, "LoadFromManifest<" + name + ">");
		}

		static IRulesetCatalog LoadCatalog(ModData modData, IReadOnlyFileSystem files, MiniYaml weapons,
			MiniYaml effects, MiniYaml behaviors, CommandCatalogs commands = null)
		{
			if (modData.GetOrNull<IRulesetCatalogLoader>() is { } loader)
				return loader.Load(modData, files, weapons, effects, behaviors, commands);

			if (commands?.IsEmpty == false || AnyCustomYaml(effects) || AnyCustomYaml(behaviors))
				throw new YamlException("This mod does not support custom catalogs.");

			return null;
		}

		static ActorInfo LoadActor(ModData modData, MiniYamlNode node, IRulesetCatalog catalog) =>
			new(modData.ObjectCreator, node.Key.ToLowerInvariant(), node.Value, catalog);

		public static Ruleset LoadDefaults(ModData modData)
		{
			var m = modData.Manifest;
			var fs = modData.DefaultFileSystem;

			Ruleset ruleset = null;
			void LoadRuleset()
			{
				var catalog = LoadCatalog(modData, fs, null, null, null);
				var actors = MergeOrDefault("Manifest,Rules", fs, m.Rules, null, null,
					k => LoadActor(modData, k, catalog),
					filterNode: n => n.Key.StartsWith(ActorInfo.AbstractActorPrefix));

				var weapons = catalog?.Weapons ?? MergeOrDefault("Manifest,Weapons", fs, m.Weapons, null, null,
					k => new WeaponInfo(k.Value));

				var voices = MergeOrDefault("Manifest,Voices", fs, m.Voices, null, null,
					k => new SoundInfo(k.Value));

				var notifications = MergeOrDefault("Manifest,Notifications", fs, m.Notifications, null, null,
					k => new SoundInfo(k.Value));

				var music = MergeOrDefault("Manifest,Music", fs, m.Music, null, null,
					k => new MusicInfo(k.Key, k.Value));

				var modelSequences = MergeOrDefault("Manifest,ModelSequences", fs, m.ModelSequences, null, null,
					k => k);

				// The default ruleset does not include a preferred tileset
				ruleset = new Ruleset(actors, weapons, voices, notifications, music, null, modelSequences, catalog);
			}

			if (modData.IsOnMainThread)
			{
				modData.HandleLoadingProgress();

				var loader = new Task(LoadRuleset);
				loader.Start();

				// Animate the loadscreen while we wait
				while (!loader.Wait(40))
					modData.HandleLoadingProgress();
			}
			else
				LoadRuleset();

			return ruleset;
		}

		public static Ruleset LoadDefaultsForTileSet(ModData modData, string tileSet)
		{
			var dr = modData.DefaultRules;
			var terrainInfo = modData.DefaultTerrainInfo[tileSet];

			return dr.Catalog != null ? new Ruleset(dr, terrainInfo) :
				new Ruleset(dr.Actors, dr.Weapons, dr.Voices, dr.Notifications, dr.Music, terrainInfo, dr.ModelSequences, dr.Catalog);
		}

		public static Ruleset Load(ModData modData, IReadOnlyFileSystem fileSystem, string tileSet,
			MiniYaml mapRules, MiniYaml mapWeapons, MiniYaml mapVoices, MiniYaml mapNotifications,
			MiniYaml mapMusic, MiniYaml mapModelSequences, MiniYaml mapEffects = null, MiniYaml mapBehaviors = null,
			IEnumerable<string> ruleSources = null, IRulesetCatalogLoader catalogSources = null, CommandCatalogs commands = null)
		{
			var m = modData.Manifest;
			var dr = modData.DefaultRules;

			Ruleset ruleset = null;
			void LoadRuleset()
			{
				// References run in both directions. An indirect effect may need
				// an actor binding, and a rules-only change may replace a spawn target.
				var localCatalog = commands?.IsEmpty == false || mapWeapons != null || mapEffects != null || mapBehaviors != null || catalogSources != null ||
					(dr.Catalog != null && (mapRules != null || ruleSources != null || mapVoices != null || mapNotifications != null ||
						mapMusic != null || mapModelSequences != null));
				if (!localCatalog && dr.Catalog != null)
				{
					ruleset = new Ruleset(dr, modData.DefaultTerrainInfo[tileSet]);
					return;
				}

				var catalog = catalogSources != null ? catalogSources.Load(modData, fileSystem, mapWeapons, mapEffects, mapBehaviors, commands) :
					localCatalog ? LoadCatalog(modData, fileSystem, mapWeapons, mapEffects, mapBehaviors, commands) : dr.Catalog;
				var actors = MergeOrDefault("Rules", fileSystem, ruleSources ?? m.Rules, mapRules, localCatalog || ruleSources != null ? null : dr.Actors,
					k => LoadActor(modData, k, catalog),
					filterNode: n => n.Key.StartsWith(ActorInfo.AbstractActorPrefix));

				var weapons = catalog?.Weapons ?? MergeOrDefault("Weapons", fileSystem, m.Weapons, mapWeapons, dr.Weapons,
					k => new WeaponInfo(k.Value));

				var voices = MergeOrDefault("Voices", fileSystem, m.Voices, mapVoices, dr.Voices,
					k => new SoundInfo(k.Value));

				var notifications = MergeOrDefault("Notifications", fileSystem, m.Notifications, mapNotifications, dr.Notifications,
					k => new SoundInfo(k.Value));

				var music = MergeOrDefault("Music", fileSystem, m.Music, mapMusic, dr.Music,
					k => new MusicInfo(k.Key, k.Value));

				// TODO: Add support for merging custom terrain modifications
				var terrainInfo = modData.DefaultTerrainInfo[tileSet];

				var modelSequences = dr.ModelSequences;
				if (mapModelSequences != null)
					modelSequences = MergeOrDefault("ModelSequences", fileSystem, m.ModelSequences, mapModelSequences, dr.ModelSequences,
						k => k);

				ruleset = new Ruleset(actors, weapons, voices, notifications, music, terrainInfo, modelSequences, catalog);
			}

			if (modData.IsOnMainThread)
			{
				modData.HandleLoadingProgress();

				var loader = new Task(LoadRuleset);
				loader.Start();

				// Animate the loadscreen while we wait
				while (!loader.Wait(40))
					modData.HandleLoadingProgress();
			}
			else
				LoadRuleset();

			return ruleset;
		}

		static bool AnyCustomYaml(MiniYaml yaml)
		{
			return yaml != null && (yaml.Value != null || yaml.Nodes.Length > 0);
		}

		static bool AnyFlaggedTraits(ModData modData, IEnumerable<MiniYamlNode> actors)
		{
			foreach (var actorNode in actors)
			{
				foreach (var traitNode in actorNode.Value.Nodes)
				{
					try
					{
						var traitName = traitNode.Key.Split('@')[0];
						var traitType = modData.ObjectCreator.FindType(traitName + "Info");
						if (traitType != null && traitType.GetInterface(nameof(ILobbyCustomRulesIgnore)) == null)
							return true;
					}
					catch (Exception ex)
					{
						Log.Write("debug", "Error in AnyFlaggedTraits\n" + ex.ToString());
					}
				}
			}

			return false;
		}

		public static bool DefinesUnsafeCustomRules(ModData modData, IReadOnlyFileSystem fileSystem,
			MiniYaml mapRules, MiniYaml mapWeapons, MiniYaml mapVoices, MiniYaml mapNotifications, MiniYaml mapSequences,
			MiniYaml mapEffects = null, MiniYaml mapBehaviors = null, CommandCatalogs commands = null)
		{
			if (commands?.IsEmpty == false || AnyCustomYaml(mapEffects) || AnyCustomYaml(mapBehaviors))
				return true;

			// Maps that define any weapon, voice, notification, or sequence overrides are always flagged
			if (AnyCustomYaml(mapWeapons) || AnyCustomYaml(mapVoices) || AnyCustomYaml(mapNotifications) || AnyCustomYaml(mapSequences))
				return true;

			// Any trait overrides that aren't explicitly whitelisted are flagged
			if (mapRules == null)
				return false;

			if (AnyFlaggedTraits(modData, mapRules.Nodes))
				return true;

			if (mapRules.Value != null)
			{
				var mapFiles = FieldLoader.GetValue<ImmutableArray<string>>("value", mapRules.Value);
				foreach (var f in mapFiles)
					if (AnyFlaggedTraits(modData, MiniYaml.FromStream(fileSystem.Open(f), f)))
						return true;
			}

			return false;
		}
	}
}
