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

using System.Collections.Frozen;
using System.Collections.Generic;
using System.Linq;
using OpenRA.GameRules;
using OpenRA.Mods.Common.Traits;
using OpenRA.Primitives;
using OpenRA.Traits;
using Hit = OpenRA.Traits.Damage;

namespace OpenRA.Mods.Common.Warheads
{
	public interface IDamageProfile
	{
		IEnumerable<(DamageWarhead Hit, int Delay)> KnownDamage { get; }
	}

	public static class DamageProfiles
	{
		public static IEnumerable<(DamageWarhead Hit, int Delay)> KnownDamage(this WeaponInfo weapon)
		{
			foreach (var head in weapon.Warheads)
				if (head is DamageWarhead damage)
					yield return (damage, damage.Delay);
				else if (head is IDamageProfile profile)
					foreach (var child in profile.KnownDamage)
						yield return child;
		}
	}

	public abstract class DamageWarhead : Warhead
	{
		[Desc("How much (raw) damage to deal.")]
		public readonly int Damage = 0;

		[Desc("Extra base damage per point of firepower bonus. Does not affect healing.")]
		public readonly int BonusPerPoint = 1;

		[Desc("Types of damage that this warhead causes. Leave empty for no damage types.")]
		public readonly BitSet<DamageType> DamageTypes = default;

		[Desc("Damage percentage versus each armor type.")]
		public readonly FrozenDictionary<string, int> Versus = FrozenDictionary<string, int>.Empty;

		public override bool IsValidAgainst(Actor victim, Actor firedBy)
		{
			// Cannot be damaged without a Health trait
			if (!victim.Info.HasTraitInfo<IHealthInfo>())
				return false;

			return base.IsValidAgainst(victim, firedBy);
		}

		public override void DoImpact(in Target target, WarheadArgs args)
		{
			var firedBy = args.SourceActor;

			// Used by traits or warheads that damage a single actor, rather than a position
			if (target.Type == TargetType.Actor)
			{
				var victim = target.Actor;

				if (!IsValidAgainst(victim, firedBy))
					return;

				// PERF: Avoid using TraitsImplementing<HitShape> that needs to find the actor in the trait dictionary.
				var closestActiveShape = (HitShape)victim.EnabledTargetablePositions.MinByOrDefault(t =>
				{
					if (t is HitShape h)
						return h.DistanceFromEdge(victim, victim.CenterPosition);
					else
						return WDist.MaxValue;
				});

				// Cannot be damaged without an active HitShape
				if (closestActiveShape == null)
					return;

				InflictDamage(victim, firedBy, closestActiveShape, args);
			}
			else if (target.Type != TargetType.Invalid)
				DoImpact(target.CenterPosition, firedBy, args);
		}

		protected virtual int DamageVersus(Actor victim, HitShape shape, WarheadArgs args)
		{
			// If no Versus values are defined, DamageVersus would return 100 anyway, so we might as well do that early.
			if (Versus.Count == 0)
				return 100;

			var armor = victim.TraitsImplementing<Armor>()
				.Where(a => !a.IsTraitDisabled && a.Info.Type != null && Versus.ContainsKey(a.Info.Type) &&
					(shape.Info.ArmorTypes.IsEmpty || shape.Info.ArmorTypes.Contains(a.Info.Type)))
				.Select(a => Versus[a.Info.Type]);

			return Util.ApplyPercentageModifiers(100, armor);
		}

		// Also used by weapon tooltips before target-specific modifiers.
		public decimal ModifiedDamage(int bonus, IEnumerable<int> modifiers)
		{
			var amount = Damage > 0 ? System.Math.Max(0, Damage + (decimal)bonus * BonusPerPoint) : Damage;
			foreach (var modifier in modifiers)
				amount = Util.ScalePercent(amount, modifier);
			return amount;
		}

		// Shared by the simulation and read-only previews. A zero multiplier is
		// an immunity. Healing bypasses both armor and the minimum weapon hit.
		public Hit ResolveDamage(int bonus, IEnumerable<int> modifiers, int materialPercent, long armorPoints)
		{
			// Limit only values far outside the native HP domain before
			// multiplying by the fixed scale and material percentage.
			var modified = System.Math.Clamp(ModifiedDamage(bonus, modifiers), -1000000000000000000m, 1000000000000000000m);
			var amount = System.Math.Clamp(modified * Hit.Scale * (materialPercent / 100m), long.MinValue / 2, long.MaxValue / 2);
			if (amount <= 0)
				return Hit.FromMilli((long)amount, DamageTypes);

			amount = System.Math.Max(Hit.MinimumHit, amount - armorPoints * Hit.Scale);
			return Hit.FromMilli((long)amount, DamageTypes, Hit.MinimumHit);
		}

		protected virtual void InflictDamage(Actor victim, Actor firedBy, HitShape shape, WarheadArgs args)
		{
			var points = 0L;
			if (Damage > 0)
				foreach (var armor in victim.TraitsImplementing<Armor>())
					if (!armor.IsTraitDisabled && armor.Points > 0 &&
						(armor.Info.Type == null || shape.Info.ArmorTypes.IsEmpty || shape.Info.ArmorTypes.Contains(armor.Info.Type)))
						points += armor.Points;

			if (Damage > 0 && victim.TraitOrDefault<ILiveModifiers>() is { } live)
				points = System.Math.Max(0, points + live.ArmorPoints);

			var hp = args.DamageResolved == null ? null : victim.TraitOrDefault<IHealth>();
			var before = hp?.MilliHP ?? 0;
			victim.InflictDamage(firedBy, ResolveDamage(args.DamageBonus, args.DamageModifiers,
				DamageVersus(victim, shape, args), points));
			if (hp != null)
				args.DamageResolved(victim, before - hp.MilliHP);
		}

		protected abstract void DoImpact(WPos pos, Actor firedBy, WarheadArgs args);
	}
}
