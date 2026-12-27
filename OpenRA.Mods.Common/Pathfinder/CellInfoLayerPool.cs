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
using System.Threading;

namespace OpenRA.Mods.Common.Pathfinder
{
	sealed class CellInfoLayerPool
	{
		const int MaxPoolSize = 4;
		readonly Lock poolLock = new();
		readonly Stack<SearchLayer> pool = new(MaxPoolSize);
		readonly Map map;

		// A short search can visit just a handful of cells even on a very large map.
		// Keep the dense lookup, but reset only cells touched by the previous search.
		public sealed class SearchLayer
		{
			readonly CellLayer<CellInfo> cells;
			readonly List<CPos> touched = [];
			readonly int clearThreshold;

			public SearchLayer(Map map)
			{
				cells = new CellLayer<CellInfo>(map);

				// For large flood fills prefer a contiguous clear and cap the scratch list.
				clearThreshold = Math.Max(1, cells.Size.Width * cells.Size.Height / 16);
			}

			public CellInfo this[CPos pos]
			{
				get => cells[pos];
				set
				{
					if (touched.Count < clearThreshold && cells[pos].Status == CellStatus.Unvisited)
						touched.Add(pos);

					cells[pos] = value;
				}
			}

			public void Clear()
			{
				if (touched.Count == clearThreshold)
					cells.Clear();
				else
					foreach (var cell in touched)
						cells[cell] = default;

				touched.Clear();
			}
		}

		public CellInfoLayerPool(Map map)
		{
			this.map = map;
		}

		public PooledCellInfoLayer Get()
		{
			return new PooledCellInfoLayer(this);
		}

		SearchLayer GetLayer()
		{
			SearchLayer layer = null;
			lock (poolLock)
				if (pool.Count > 0)
					layer = pool.Pop();

			// As the default value of CellInfo represents an Unvisited location,
			// we don't need to initialize the values in the layer,
			// we can just clear them to the defaults.
			if (layer == null)
				layer = new SearchLayer(map);
			else
				layer.Clear();

			return layer;
		}

		void ReturnLayer(SearchLayer layer)
		{
			lock (poolLock)
				if (pool.Count < MaxPoolSize)
					pool.Push(layer);
		}

		public sealed class PooledCellInfoLayer : IDisposable
		{
			CellInfoLayerPool layerPool;
			List<SearchLayer> layers = [];

			public PooledCellInfoLayer(CellInfoLayerPool layerPool)
			{
				this.layerPool = layerPool;
			}

			public SearchLayer GetLayer()
			{
				var layer = layerPool.GetLayer();
				layers.Add(layer);
				return layer;
			}

			public void Dispose()
			{
				if (layerPool != null)
					foreach (var layer in layers)
						layerPool.ReturnLayer(layer);

				layers = null;
				layerPool = null;
			}
		}
	}
}
