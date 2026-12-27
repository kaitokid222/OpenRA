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
using System.Linq;
using System.Numerics;
using System.Runtime.InteropServices;
using OpenRA.Graphics;
using OpenRA.Mods.Common.Traits;
using OpenRA.Orders;
using OpenRA.Primitives;
using OpenRA.Traits;
using OpenRA.Widgets;

namespace OpenRA.Mods.Common.Widgets
{
	public sealed class RadarWidget : Widget, IDisposable
	{
		public readonly uint ColorFog = Color.FromArgb(128, Color.Black).ToArgb();
		public readonly uint ColorShroud = Color.Black.ToArgb();

		public string WorldInteractionController = null;
		public int AnimationLength = 5;
		public string RadarOnlineSound = null;
		public string RadarOfflineSound = null;
		public string SoundUp;
		public string SoundDown;
		public Func<bool> IsEnabled = () => true;
		public Action AfterOpen = () => { };
		public Action AfterClose = () => { };
		public Action<float> Animating = _ => { };

		readonly ModData modData;
		readonly World world;
		readonly WorldRenderer worldRenderer;
		readonly RadarPings radarPings;
		readonly IRadarTerrainLayer[] radarTerrainLayers;
		readonly bool isRectangularIsometric;
		readonly int cellWidth;
		readonly string worldSelectCursor = ChromeMetrics.Get<string>("WorldSelectCursor");
		readonly string worldDefaultCursor = ChromeMetrics.Get<string>("WorldDefaultCursor");
		readonly GameSettings gameSettings;

		float radarMinimapHeight;
		int frame;
		bool hasRadar;
		bool cachedEnabled;
		bool isMinimapMoving;
		MouseButton minimapMoveButton;

		float previewScale = 0;
		float previewScaleY;
		int2 previewOrigin = int2.Zero;
		Rectangle mapRect = Rectangle.Empty;

		Rectangle radarBounds;
		Sprite terrainSprite;
		Sprite actorSprite;
		Sprite shroudSprite;
		readonly List<(CPos Cell, Color Color)> signature = [];
		Dictionary<MPos, uint> actorCells = [];
		Dictionary<MPos, uint> previousActorCells = [];
		Shroud shroud;
		PlayerRadarTerrain playerRadarTerrain;
		Player currentPlayer;

		[ObjectCreator.UseCtor]
		public RadarWidget(ModData modData, World world, WorldRenderer worldRenderer)
		{
			this.modData = modData;
			this.world = world;
			this.worldRenderer = worldRenderer;
			gameSettings = Game.Settings.Game;

			radarPings = world.WorldActor.TraitOrDefault<RadarPings>();
			radarTerrainLayers = world.WorldActor.TraitsImplementing<IRadarTerrainLayer>().ToArray();
			isRectangularIsometric = world.Map.Grid.Type == MapGridType.RectangularIsometric;
			cellWidth = isRectangularIsometric ? 2 : 1;
		}

		void CellTerrainColorChanged(MPos uv)
		{
			UpdateTerrainColor(uv);
		}

		void CellTerrainColorChanged(CPos cell)
		{
			UpdateTerrainColor(cell.ToMPos(world.Map));
		}

		public override void Initialize(WidgetArgs args)
		{
			base.Initialize(args);

			MapBoundsChanged();

			var player = world.Type == WorldType.Regular ? world.LocalPlayer ?? world.RenderPlayer : null;
			SetPlayer(player, true);

			if (player == null)
			{
				// Set initial terrain data
				foreach (var uv in world.Map.AllCells.MapCoords)
					UpdateTerrainColor(uv);
			}

			world.RenderPlayerChanged += WorldOnRenderPlayerChanged;
		}

		public override void Relayout()
		{
			base.Relayout();
			if (terrainSprite != null)
				MapBoundsChanged();
		}

		void WorldOnRenderPlayerChanged(Player player)
		{
			SetPlayer(player);

			// Set initial terrain data
			foreach (var uv in world.Map.AllCells.MapCoords)
				UpdateTerrainColor(uv);
		}

		void SetPlayer(Player player, bool forceUpdate = false)
		{
			currentPlayer = player;

			var newShroud = player?.Shroud;

			if (newShroud != shroud)
			{
				if (shroud != null)
					shroud.OnShroudChanged -= UpdateShroudCell;

				if (newShroud != null)
				{
					newShroud.OnShroudChanged += UpdateShroudCell;
					foreach (var puv in world.Map.ProjectedCells)
						UpdateShroudCell(puv);
				}

				shroud = newShroud;
			}

			var newPlayerRadarTerrain = currentPlayer?.PlayerActor.TraitOrDefault<PlayerRadarTerrain>();

			if (forceUpdate || newPlayerRadarTerrain != playerRadarTerrain)
			{
				if (playerRadarTerrain != null)
					playerRadarTerrain.CellTerrainColorChanged -= CellTerrainColorChanged;
				else
				{
					world.Map.Tiles.CellEntryChanged -= CellTerrainColorChanged;
					foreach (var rtl in radarTerrainLayers)
						rtl.CellEntryChanged -= CellTerrainColorChanged;
				}

				if (newPlayerRadarTerrain != null)
					newPlayerRadarTerrain.CellTerrainColorChanged += CellTerrainColorChanged;
				else
				{
					world.Map.Tiles.CellEntryChanged += CellTerrainColorChanged;
					foreach (var rtl in radarTerrainLayers)
						rtl.CellEntryChanged += CellTerrainColorChanged;
				}

				playerRadarTerrain = newPlayerRadarTerrain;
			}
		}

		void MapBoundsChanged()
		{
			var map = world.Map;

			// The minimap is drawn in cell space, so we need to
			// unproject the bounds to find the extent of the map.
			// TODO: This attempt to find the map bounds accounting for projected cell heights is bogus.
			// When a map with height is involved, the bounds may not be optimal, this needs fixing.
			var projectedLeft = map.Bounds.Left;
			var projectedRight = map.Bounds.Right;
			var projectedTop = map.Bounds.Top;
			var projectedBottom = map.Bounds.Bottom;
			var top = int.MaxValue;
			var bottom = int.MinValue;
			var left = projectedLeft * cellWidth;
			var right = projectedRight * cellWidth;

			for (var x = projectedLeft; x < projectedRight; x++)
			{
				// Unprojects check can fail and return an empty list.
				// This happens when the map tile is outside the map projected space,
				// e.g. if a tile on the bottom edge has a height > 0.
				// Guard against this by using the map bounds as a fallback.
				var allTop = map.Unproject(new PPos(x, projectedTop));
				var allBottom = map.Unproject(new PPos(x, projectedBottom));

				if (allTop.Count > 0)
					top = Math.Min(top, allTop.MinBy(uv => uv.V).V);
				else
					top = map.Bounds.Top;

				if (allBottom.Count > 0)
					bottom = Math.Max(bottom, allBottom.MaxBy(uv => uv.V).V);
				else
					bottom = map.Bounds.Bottom;
			}

			var b = Rectangle.FromLTRB(left, top, right, bottom);
			var rb = RenderBounds;
			previewScale = Math.Min(rb.Width * 1f / b.Width, rb.Height / (b.Height * world.Map.Grid.MinimapVerticalScale));
			previewScaleY = previewScale * world.Map.Grid.MinimapVerticalScale;
			previewOrigin = new int2((int)((rb.Width - previewScale * b.Width) / 2), (int)((rb.Height - previewScaleY * b.Height) / 2));
			mapRect = new Rectangle(previewOrigin.X, previewOrigin.Y, (int)(previewScale * b.Width), (int)(previewScaleY * b.Height));

			UpdateMapRectOrigin();
			if (terrainSprite != null && b == radarBounds)
				return;

			// Only the playable part of the map is drawn. Keep each layer separate so
			// moving a unit never forces another upload of the terrain and fog.
			var reloading = terrainSprite != null;
			DisposeLayers();
			radarBounds = b;
			Sprite CreateLayer()
			{
				var sheet = new Sheet(SheetType.BGRA, b.Size.NextPowerOf2());
				sheet.CreateBuffer();
				return new Sprite(sheet, new Rectangle(int2.Zero, b.Size), TextureChannel.RGBA);
			}

			terrainSprite = CreateLayer();
			shroudSprite = CreateLayer();

			// Cells outside the playable projection never receive shroud updates.
			MemoryMarshal.Cast<byte, uint>(shroudSprite.Sheet.GetData()).Fill(ColorShroud);
			shroudSprite.Sheet.CommitBufferedData();
			actorSprite = CreateLayer();
			if (reloading)
			{
				foreach (var uv in map.AllCells.MapCoords)
					UpdateTerrainColor(uv);
				if (shroud != null)
					foreach (var puv in map.ProjectedCells)
						UpdateShroudCell(puv);
			}
		}

		void UpdateMapRectOrigin()
		{
			var origin = RenderOrigin;
			mapRect = new Rectangle(previewOrigin.X + origin.X, previewOrigin.Y + origin.Y, mapRect.Width, mapRect.Height);
		}

		void SetCell(Sheet sheet, MPos uv, uint left, uint right)
		{
			var y = uv.V - radarBounds.Top;
			if ((uint)y >= radarBounds.Height)
				return;

			// Odd isometric rows are shifted right by one pixel. Either half of
			// an edge cell can lie outside the cropped texture.
			var x = uv.U * cellWidth + (isRectangularIsometric ? uv.V & 1 : 0) - radarBounds.Left;
			var pixels = MemoryMarshal.Cast<byte, uint>(sheet.GetData());
			var index = y * sheet.Size.Width + x;
			if (isRectangularIsometric && (uint)(x - 1) < radarBounds.Width && pixels[index - 1] != left)
			{
				pixels[index - 1] = left;
				sheet.CommitBufferedData();
			}

			var color = isRectangularIsometric ? right : left;
			if ((uint)x < radarBounds.Width && pixels[index] != color)
			{
				pixels[index] = color;
				sheet.CommitBufferedData();
			}
		}

		void UpdateTerrainColor(MPos uv)
		{
			var (leftColor, rightColor) = playerRadarTerrain != null && playerRadarTerrain.IsInitialized ?
				playerRadarTerrain[uv] : PlayerRadarTerrain.GetColor(world.Map, radarTerrainLayers, uv);

			SetCell(terrainSprite.Sheet, uv, leftColor, rightColor);
		}

		void UpdateShroudCell(PPos puv)
		{
			var color = 0u;
			var cv = currentPlayer.Shroud.GetVisibility(puv);
			if (!cv.HasFlag(Shroud.CellVisibility.Explored))
				color = ColorShroud;
			else if (!cv.HasFlag(Shroud.CellVisibility.Visible))
				color = ColorFog;

			foreach (var uv in world.Map.Unproject(puv))
				SetCell(shroudSprite.Sheet, uv, color, color);
		}

		public override string GetCursor(int2 pos)
		{
			if (world == null || !hasRadar)
				return null;

			var worldPos = MinimapPixelToWorldCoords(pos);
			var wpos = new WPos((int)worldPos.X, (int)worldPos.Y, 0);
			var cell = world.Map.CellContaining(wpos);

			var worldPixel = worldRenderer.ScreenPxPosition(wpos);
			var location = worldRenderer.Viewport.WorldToViewPx(worldPixel);
			var mi = new MouseInput
			{
				Location = location,
				Button = ActionButton,
				Modifiers = Game.GetModifierKeys()
			};

			var cursor = world.OrderGenerator.GetCursor(world, cell, worldPixel, mi);

			// We can't select through the minimap in Mouse Control Types other than Classic,
			// as they move the minimap on left click, so don't show the selection cursor for them
			if (cursor == null || (gameSettings.MouseControlStyle != MouseControlStyle.Classic && cursor == worldSelectCursor))
				cursor = worldDefaultCursor;

			return modData.Cursors.ContainsKey(cursor + "-minimap") ? cursor + "-minimap" : cursor;
		}

		MouseButton ActionButton => world.OrderGenerator is ILeftClickOrderGenerator ? MouseButton.Left : world.OrderGenerator.ActionButton;

		public override bool HandleMouseInput(MouseInput mi)
		{
			if (!mapRect.Contains(mi.Location))
				return false;

			if (!hasRadar)
				return true;

			if (world.OrderGenerator is ILeftClickOrderGenerator && mi.Button == MouseButton.Right)
			{
				if (mi.Event == MouseInputEvent.Up)
					world.CancelInputMode();
				return true;
			}

			var worldCoords = MinimapPixelToWorldCoords(mi.Location);
			if ((mi.Event == MouseInputEvent.Down && mi.Button != ActionButton) ||
				(mi.Event == MouseInputEvent.Move && isMinimapMoving && mi.Button == minimapMoveButton))
			{
				worldRenderer.Viewport.Center(worldCoords);
				isMinimapMoving = true;
				minimapMoveButton = mi.Button;
			}
			else if (mi.Event == MouseInputEvent.Down && WorldInteractionController != null)
			{
				var wpos = new WPos((int)worldCoords.X, (int)worldCoords.Y, 0);

				// fake a mousedown/mouseup here
				var location = worldRenderer.Viewport.WorldToViewPx(worldRenderer.ScreenPxPosition(wpos));
				var fakemi = new MouseInput
				{
					Event = MouseInputEvent.Down,
					Button = mi.Button,
					Modifiers = mi.Modifiers,
					Location = location,
				};

				var controller = Ui.Root.Get<WorldInteractionControllerWidget>(WorldInteractionController);
				controller.HandleMouseInput(fakemi);
				fakemi.Event = MouseInputEvent.Up;
				controller.HandleMouseInput(fakemi);
			}
			else if (mi.Event == MouseInputEvent.Up && mi.Button == minimapMoveButton)
			{
				isMinimapMoving = false;
				minimapMoveButton = MouseButton.None;
			}

			return true;
		}

		public override void Draw()
		{
			if (world == null)
				return;

			var o = new Vector2(mapRect.Location.X, mapRect.Location.Y + mapRect.Height * (1 - radarMinimapHeight) / 2);
			var s = new Vector2(mapRect.Size.Width, mapRect.Size.Height * radarMinimapHeight);

			WidgetUtils.DrawSprite(terrainSprite, o, s);
			WidgetUtils.DrawSprite(actorSprite, o, s);

			if (shroud != null)
				WidgetUtils.DrawSprite(shroudSprite, o, s);

			// Draw viewport rect
			if (hasRadar)
			{
				var tl = CellToMinimapPixel(world.Map.CellContaining(worldRenderer.ProjectedPosition(worldRenderer.Viewport.TopLeft)));
				var br = CellToMinimapPixel(world.Map.CellContaining(worldRenderer.ProjectedPosition(worldRenderer.Viewport.BottomRight)));

				Game.Renderer.EnableScissor(mapRect);
				DrawRadarPings();
				Game.Renderer.RgbaColorRenderer.DrawRect(tl.ToVector3(), br.ToVector3(), 1, Color.White);
				Game.Renderer.DisableScissor();
			}
		}

		void DrawRadarPings()
		{
			if (radarPings == null)
				return;

			foreach (var radarPing in radarPings.Pings.Where(e => e.IsVisible()))
			{
				var c = radarPing.Color;
				var pingCell = world.Map.CellContaining(radarPing.Position);
				var points = radarPing.Points(CellToMinimapPixel(pingCell)).ToArray();
				Game.Renderer.RgbaColorRenderer.DrawPolygon(points, 2, c);
			}
		}

		public override void Tick()
		{
			// Enable/Disable the radar
			var enabled = IsEnabled();
			if (enabled != cachedEnabled)
				Game.Sound.Play(SoundType.UI, enabled ? RadarOnlineSound : RadarOfflineSound);
			cachedEnabled = enabled;

			if (enabled)
			{
				// Resolve overlapping signatures in draw order before comparing with
				// the last tick. Erase only positions that are no longer occupied.
				(previousActorCells, actorCells) = (actorCells, previousActorCells);
				actorCells.Clear();
				foreach (var t in world.ActorsWithTrait<IRadarSignature>())
				{
					if (!t.Actor.IsInWorld || world.FogObscures(t.Actor))
						continue;

					signature.Clear();
					t.Trait.PopulateRadarSignatureCells(t.Actor, signature);
					foreach (var cell in signature)
						if (world.Map.Contains(cell.Cell))
							actorCells[cell.Cell.ToMPos(world.Map)] = cell.Color.ToArgb();
				}

				foreach (var uv in previousActorCells.Keys)
					if (!actorCells.ContainsKey(uv))
						SetCell(actorSprite.Sheet, uv, 0, 0);

				foreach (var (uv, color) in actorCells)
					SetCell(actorSprite.Sheet, uv, color, color);
			}

			var targetFrame = enabled ? AnimationLength : 0;
			hasRadar = enabled && frame == AnimationLength;
			if (frame == targetFrame)
				return;

			frame += enabled ? 1 : -1;

			var animationProgress = (float)frame / AnimationLength;
			radarMinimapHeight = animationProgress;
			Animating(animationProgress);

			// Update map rectangle for event handling
			UpdateMapRectOrigin();

			// Animation is complete
			if (frame == targetFrame)
			{
				if (enabled)
					AfterOpen();
				else
					AfterClose();
			}
		}

		int2 CellToMinimapPixel(CPos p)
		{
			var uv = p.ToMPos(world.Map);
			var dx = (int)(previewScale * cellWidth * (uv.U - world.Map.Bounds.Left));
			var dy = (int)(previewScaleY * (uv.V - world.Map.Bounds.Top));

			// Odd rows are shifted right by 1px
			if (isRectangularIsometric && (uv.V & 1) == 1)
				dx++;

			return new int2(mapRect.X + dx, mapRect.Y + dy);
		}

		Vector2 MinimapPixelToWorldCoords(int2 pixel)
		{
			var u = (pixel.X - mapRect.X) / (previewScale * cellWidth) + world.Map.Bounds.Left;
			var v = (pixel.Y - mapRect.Y) / previewScaleY + world.Map.Bounds.Top;

			if (world.Map.Grid.Type == MapGridType.Rectangular)
			{
				return new Vector2(1024 * u + 512, 1024 * v + 512);
			}
			else
			{
				var y = v / 2.0f - u;
				var x = v - y;
				return new Vector2(724 * (x - y), 724 * (x + y));
			}
		}

		public override void Removed()
		{
			base.Removed();

			if (playerRadarTerrain != null)
				playerRadarTerrain.CellTerrainColorChanged -= CellTerrainColorChanged;
			else
			{
				world.Map.Tiles.CellEntryChanged -= CellTerrainColorChanged;
				foreach (var rtl in radarTerrainLayers)
					rtl.CellEntryChanged -= CellTerrainColorChanged;
			}

			if (shroud != null)
				shroud.OnShroudChanged -= UpdateShroudCell;
			world.RenderPlayerChanged -= WorldOnRenderPlayerChanged;
			Dispose();
		}

		void DisposeLayers()
		{
			terrainSprite?.Sheet.Dispose();
			actorSprite?.Sheet.Dispose();
			shroudSprite?.Sheet.Dispose();
		}

		public void Dispose() => DisposeLayers();
	}
}
