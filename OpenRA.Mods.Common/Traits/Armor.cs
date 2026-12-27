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
using OpenRA.Support;
using OpenRA.Traits;

namespace OpenRA.Mods.Common.Traits
{
	// Type tag for armor type bits
	public class ArmorType { }

	[Desc("Used to define weapon efficiency modifiers with different percentages per Type.")]
	public class ArmorInfo : ConditionalTraitInfo
	{
		public readonly string Type = null;

		[Desc("Points subtracted from each positive weapon hit after Versus and falloff. Minimum damage is half a point.")]
		public readonly int Points = 0;

		[ConsumedConditionReference]
		[Desc("Additional armor points granted by conditions.")]
		public readonly IntegerExpression Bonus = null;

		public int PointsFor(IReadOnlyDictionary<string, int> variables) =>
			(int)System.Math.Clamp((long)Points + (Bonus?.Evaluate(variables) ?? 0), 0, int.MaxValue);

		public override object Create(ActorInitializer init) { return new Armor(this); }
	}

	public class Armor : ConditionalTrait<ArmorInfo>, ISync
	{
		[VerifySync]
		public int Points { get; private set; }

		public Armor(ArmorInfo info)
			: base(info) { Points = info.Points; }

		public override IEnumerable<VariableObserver> GetVariableObservers()
		{
			foreach (var observer in base.GetVariableObservers())
				yield return observer;

			if (Info.Bonus != null)
				yield return new VariableObserver((_, variables) => Points = Info.PointsFor(variables), Info.Bonus.Variables);
		}
	}
}
