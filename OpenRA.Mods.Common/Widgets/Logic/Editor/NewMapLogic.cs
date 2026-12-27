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
using System.IO;
using System.Linq;
using OpenRA.FileSystem;
using OpenRA.Mods.Common.Terrain;
using OpenRA.Primitives;
using OpenRA.Widgets;

namespace OpenRA.Mods.Common.Widgets.Logic
{
	public class NewMapLogic : ChromeLogic
	{
		readonly Widget panel;

		[ObjectCreator.UseCtor]
		public NewMapLogic(Action onExit, Action<string> onSelect, Widget widget, World world, ModData modData,
			System.Collections.Generic.Dictionary<string, MiniYaml> logicArgs)
		{
			panel = widget;

			panel.Get<ButtonWidget>("CANCEL_BUTTON").OnClick = () => { Ui.CloseWindow(); onExit(); };

			var selectedTerrain = modData.DefaultTerrainInfo.Values.First();
			var tilesetDropDown = panel.Get<DropDownButtonWidget>("TILESET");
			ScrollItemWidget SetupItem(ITerrainInfo option, ScrollItemWidget template)
			{
				var item = ScrollItemWidget.Setup(template,
					() => selectedTerrain == option,
					() => selectedTerrain = option);

				var itemLabel = FluentProvider.GetMessage(option.Name);
				item.Get<LabelWidget>("LABEL").GetText = () => itemLabel;
				return item;
			}

			var label = new CachedTransform<ITerrainInfo, string>(ti => FluentProvider.GetMessage(ti.Name));
			tilesetDropDown.GetText = () => label.Update(selectedTerrain);
			tilesetDropDown.OnClick = () =>
				tilesetDropDown.ShowDropDown("LABEL_DROPDOWN_TEMPLATE", 210, modData.DefaultTerrainInfo.Values, SetupItem);

			var widthTextField = panel.Get<TextFieldWidget>("WIDTH");
			var heightTextField = panel.Get<TextFieldWidget>("HEIGHT");
			var rowsPerUnit = logicArgs.TryGetValue("RowsPerHeightUnit", out var scale) ? FieldLoader.GetValue<int>("RowsPerHeightUnit", scale.Value) : 1;
			var create = panel.Get<ButtonWidget>("CREATE_BUTTON");
			if (logicArgs.TryGetValue("MaximumSide", out var limit))
			{
				var maxSize = FieldLoader.GetValue<int>("MaximumSide", limit.Value);
				create.IsDisabled = () => !int.TryParse(widthTextField.Text, out var w) || !int.TryParse(heightTextField.Text, out var h)
					|| w < 2 || h < 2 || w > maxSize || h > maxSize;
			}

			create.OnClick = () =>
			{
				if (create.IsDisabled())
					return;
				int.TryParse(widthTextField.Text, out var width);
				int.TryParse(heightTextField.Text, out var height);

				// Require at least a 2x2 playable area so that the
				// ground is visible through the edge shroud
				width = Math.Max(2, width);
				height = checked(Math.Max(2, height) * rowsPerUnit);

				var maxTerrainHeight = world.Map.Grid.MaximumTerrainHeight;
				var map = new Map(Game.ModData, selectedTerrain, new Size(width + 2, height + maxTerrainHeight + 2));
				if (logicArgs.TryGetValue("MapRules", out var rules))
					map.RuleDefinitions = new MiniYaml(rules.Value);
				if (logicArgs.TryGetValue("MapCategory", out var category))
					map.Categories = [category.Value];

				var tl = new PPos(1, 1 + maxTerrainHeight);
				var br = new PPos(width, height + maxTerrainHeight);
				map.SetBounds(tl, br);

				map.PlayerDefinitions = new MapPlayers(map.Rules, 0).ToMiniYaml();

				if (map.Rules.TerrainInfo is ITerrainInfoNotifyMapCreated notifyMapCreated)
					notifyMapCreated.MapCreated(map);

				if (logicArgs.TryGetValue("SaveBeforeEditing", out var save) && FieldLoader.GetValue<bool>("SaveBeforeEditing", save.Value))
				{
					// Some launchers test by UID and need a persistent map before entering the editor.
					void OpenSavedMap(string uid)
					{
						if (map.Package == null || string.IsNullOrEmpty(uid))
							return;

						var path = map.Package.Name;
						using var parent = new Folder(Path.GetDirectoryName(path));
						modData.MapCache.LoadMap(Path.GetFileName(path), parent, MapClassification.User, null);
						if (modData.MapCache[uid].Status != MapStatus.Available)
							return;

						Game.LoadEditor(uid);
						onSelect(uid);
					}

					Ui.OpenWindow("SAVE_MAP_PANEL", new WidgetArgs
					{
						{ "map", map }, { "world", world }, { "actorDefinitions", map.ActorDefinitions },
						{ "playerDefinitions", map.PlayerDefinitions }, { "onSave", (Action<string>)OpenSavedMap },
						{ "onExit", () => { Ui.CloseWindow(); onExit(); Game.RunAfterTick(map.Dispose); } }
					});
					return;
				}

				var package = new ZipFileLoader.ReadWriteZipFile();
				map.Save(package);
				map = new Map(modData, package);
				Game.LoadEditor(map);
				Ui.CloseWindow();
				onSelect(map.Uid);
			};
		}
	}
}
