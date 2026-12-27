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
using System.IO;
using System.Linq;
using OpenRA.GameRules;
using OpenRA.Graphics;
using OpenRA.Network;
using OpenRA.Traits;

namespace OpenRA.Effects
{
	public class DelayedImpact : IEffect, ISync, IRecoveryState
	{
		[VerifySync]
		readonly Target target;
		readonly IWarhead wh;
		readonly WarheadArgs args;

		[VerifySync]
		int delay;

		[VerifySync]
		Actor Source => args.SourceActor;

		void IRecoveryState.WriteRecoveryState(BinaryWriter writer)
		{
			var profile = Source.World.Map.Rules.Weapons.FirstOrDefault(p => p.Value == args.Weapon);
			writer.Write(profile.Key ?? "");
			writer.Write(args.Weapon?.Warheads.IndexOf(wh) ?? -1);
			writer.Write(wh.GetType().FullName);
			RecoveryValues.Position(writer, args.ImpactPosition);
			writer.Write(args.ImpactOrientation.Roll.Angle);
			writer.Write(args.ImpactOrientation.Pitch.Angle);
			writer.Write(args.ImpactOrientation.Yaw.Angle);
			writer.Write(args.Source.HasValue);
			if (args.Source.HasValue)
				RecoveryValues.Position(writer, args.Source.Value);
			writer.Write(args.WeaponTarget.Actor?.ActorID ?? uint.MaxValue);
			writer.Write(args.DamageBonus);
			writer.Write(args.DamageModifiers.Length);
			foreach (var modifier in args.DamageModifiers)
				writer.Write(modifier);
		}

		public DelayedImpact(int delay, IWarhead wh, Target target, WarheadArgs args)
		{
			this.wh = wh;
			this.delay = delay;
			this.target = target;
			this.args = args;
		}

		public void Tick(World world)
		{
			if (--delay <= 0)
				world.AddFrameEndTask(w => { w.Remove(this); wh.DoImpact(target, args); });
		}

		public IEnumerable<IRenderable> Render(WorldRenderer wr) { yield break; }
	}
}
