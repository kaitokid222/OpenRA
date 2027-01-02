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
using OpenRA.Primitives;
using OpenRA.Support;
using OpenRA.Traits;

namespace OpenRA.Mods.Common.Traits
{
	// Called after armour and other damage modifiers, before hit, kill or disposal notifications.
	public interface IInterceptDamage
	{
		bool TryInterceptDamage(Actor self, Actor attacker, Damage damage, bool ignoreModifiers);
	}

	public class HealthInfo : TraitInfo, IHealthInfo, IRulesetLoaded, IEditorActorOptions
	{
		[Desc("HitPoints")]
		public readonly int HP = 0;

		[ConsumedConditionReference]
		[Desc("Maximum health as a percentage of base HP. Changes preserve the fraction of health remaining.")]
		public readonly IntegerExpression MaxHPModifier = null;

		[Desc("Trigger interfaces such as AnnounceOnKill?")]
		public readonly bool NotifyAppliedDamage = true;

		[Desc("Display order for the health slider in the map editor")]
		public readonly int EditorHealthDisplayOrder = 2;

		public override object Create(ActorInitializer init) { return new Health(init, this); }

		public void RulesetLoaded(Ruleset rules, ActorInfo ai)
		{
			if (!ai.HasTraitInfo<HitShapeInfo>())
				throw new YamlException("Actors with Health need at least one HitShape trait!");
		}

		int IHealthInfo.MaxHP => HP;

		public long MaximumMilliHP(IReadOnlyDictionary<string, int> variables) =>
			(long)Math.Clamp((decimal)HP * (MaxHPModifier?.Evaluate(variables) ?? 100) * Damage.Scale / 100,
				Damage.Scale, (long)int.MaxValue * Damage.Scale);

		IEnumerable<EditorActorOption> IEditorActorOptions.ActorOptions(ActorInfo ai, World world)
		{
			yield return new EditorActorSlider("Health", EditorHealthDisplayOrder, 0, 100, 5,
				actor =>
				{
					var init = actor.GetInitOrDefault<HealthInit>();
					return init?.Value ?? 100;
				},
				(actor, value) => actor.ReplaceInit(new HealthInit((int)value)));
		}
	}

	public class Health : IHealth, ISync, ITick, INotifyCreated, INotifyOwnerChanged, IObservesVariables
	{
		public readonly HealthInfo Info;
		INotifyDamageStateChanged[] notifyDamageStateChanged;
		INotifyDamage[] notifyDamage;
		INotifyDamage[] notifyDamagePlayer;
		IInterceptDamage[] interceptors;
		ILiveModifiers liveModifiers;
		IDamageModifier[] damageModifiers;
		IDamageModifier[] damageModifiersPlayer;
		INotifyKilled[] notifyKilled;
		INotifyKilled[] notifyKilledPlayer;

		public int DisplayHP { get; private set; }

		public Health(ActorInitializer init, HealthInfo info)
		{
			Info = info;
			MaxMilliHP = MilliHP = (long)Math.Max(1, info.HP) * Damage.Scale;

			var healthInit = init.GetOrDefault<HealthInit>();
			if (healthInit?.SourceRatio is { } ratio)
			{
				// The destination may have a different base HP or different research.
				// Preserve the original ratio until the first actual hit or repair.
				(lastHP, lastMaxHP) = ratio;
				MilliHP = Rescale(lastHP, lastMaxHP, MaxMilliHP);
			}
			else
			{
				if (healthInit != null)
					MilliHP = Rescale(healthInit.Value, 100, MaxMilliHP);
				RememberHealth();
			}

			DisplayHP = HP;
		}

		[VerifySync]
		public long MilliHP { get; private set; }
		[VerifySync]
		public long MaxMilliHP { get; private set; }
		public int HP => Damage.Visible(MilliHP);
		public int MaxHP => Damage.Visible(MaxMilliHP);

		// Keep the last actual fraction. Repeated research or changes of owner
		// must not apply the rounding error of the previous upgrade again.
		[VerifySync]
		long lastHP;
		[VerifySync]
		long lastMaxHP;

		internal (long Current, long Maximum) HealthRatio => (lastHP, lastMaxHP);

		void RememberHealth()
		{
			lastHP = MilliHP;
			lastMaxHP = MaxMilliHP;
		}

		static long Rescale(long value, long previous, long next) =>
			value == 0 ? 0 : Math.Max(1L, (long)((decimal)value * next / previous));

		IEnumerable<VariableObserver> IObservesVariables.GetVariableObservers()
		{
			if (Info.MaxHPModifier != null)
				yield return new VariableObserver(UpdateMaxHP, Info.MaxHPModifier.Variables);
		}

		void UpdateMaxHP(Actor self, IReadOnlyDictionary<string, int> variables)
		{
			var next = Info.MaximumMilliHP(variables);
			if (next == MaxMilliHP)
				return;

			var previous = DamageState;
			MilliHP = Rescale(lastHP, lastMaxHP, next);
			DisplayHP = Math.Max(HP, (int)Rescale(DisplayHP, MaxMilliHP, next));
			MaxMilliHP = next;

			if (DamageState != previous)
			{
				var change = new AttackInfo { Attacker = self, Damage = new Damage(0), DamageState = DamageState, PreviousDamageState = previous };
				foreach (var notify in notifyDamageStateChanged)
					notify.DamageStateChanged(self, change);
			}
		}

		public bool IsDead => MilliHP <= 0;
		public bool RemoveOnDeath = true;

		public DamageState DamageState
		{
			get
			{
				if (MilliHP == MaxMilliHP)
					return DamageState.Undamaged;

				if (MilliHP <= 0)
					return DamageState.Dead;

				if (MilliHP * 100 < MaxMilliHP * 25)
					return DamageState.Critical;

				if (MilliHP * 100 < MaxMilliHP * 50)
					return DamageState.Heavy;

				if (MilliHP * 100 < MaxMilliHP * 75)
					return DamageState.Medium;

				return DamageState.Light;
			}
		}

		void INotifyCreated.Created(Actor self)
		{
			notifyDamageStateChanged = self.TraitsImplementing<INotifyDamageStateChanged>().ToArray();
			notifyDamage = self.TraitsImplementing<INotifyDamage>().ToArray();
			notifyDamagePlayer = self.Owner.PlayerActor.TraitsImplementing<INotifyDamage>().ToArray();
			interceptors = self.TraitsImplementing<IInterceptDamage>().ToArray();
			liveModifiers = self.TraitOrDefault<ILiveModifiers>();
			damageModifiers = self.TraitsImplementing<IDamageModifier>().ToArray();
			damageModifiersPlayer = self.Owner.PlayerActor.TraitsImplementing<IDamageModifier>().ToArray();
			notifyKilled = self.TraitsImplementing<INotifyKilled>().ToArray();
			notifyKilledPlayer = self.Owner.PlayerActor.TraitsImplementing<INotifyKilled>().ToArray();
		}

		void INotifyOwnerChanged.OnOwnerChanged(Actor self, Player oldOwner, Player newOwner)
		{
			notifyDamagePlayer = newOwner.PlayerActor.TraitsImplementing<INotifyDamage>().ToArray();
			damageModifiersPlayer = newOwner.PlayerActor.TraitsImplementing<IDamageModifier>().ToArray();
			notifyKilledPlayer = newOwner.PlayerActor.TraitsImplementing<INotifyKilled>().ToArray();
		}

		public void Resurrect(Actor self, Actor repairer)
		{
			if (!IsDead)
				return;

			MilliHP = MaxMilliHP;
			RememberHealth();

			var ai = new AttackInfo
			{
				Attacker = repairer,
				Damage = Damage.FromMilli(-MaxMilliHP),
				DamageState = DamageState,
				PreviousDamageState = DamageState.Dead,
			};

			foreach (var nd in notifyDamage)
				nd.Damaged(self, ai);
			foreach (var nd in notifyDamagePlayer)
				nd.Damaged(self, ai);

			foreach (var nd in notifyDamageStateChanged)
				nd.DamageStateChanged(self, ai);

			if (Info.NotifyAppliedDamage && repairer != null && repairer.IsInWorld && !repairer.IsDead)
			{
				foreach (var nd in repairer.TraitsImplementing<INotifyAppliedDamage>())
					nd.AppliedDamage(repairer, self, ai);
				foreach (var nd in repairer.Owner.PlayerActor.TraitsImplementing<INotifyAppliedDamage>())
					nd.AppliedDamage(repairer, self, ai);
			}
		}

		public void InflictDamage(Actor self, Actor attacker, Damage damage, bool ignoreModifiers) =>
			InflictDamage(self, attacker, damage, ignoreModifiers, false);

		public void InflictDamage(Actor self, Actor attacker, Damage damage, bool ignoreModifiers, bool bypassStasis)
		{
			// Overkill! Don't count extra hits as more kills!
			if (IsDead)
				return;

			// Scripted self-removal (including a defeated owner's army) must still complete.
			if (!bypassStasis && self.IsInStasis && damage.MilliValue > 0 && !(ignoreModifiers && attacker == self && damage.MilliValue >= MaxMilliHP))
				return;

			var oldState = DamageState;

			// Apply any damage modifiers
			if (!ignoreModifiers && damage.Value > 0)
			{
				// PERF: Util.ApplyPercentageModifiers has been manually inlined to
				// avoid unnecessary loop enumerations and allocations
				var appliedDamage = (decimal)damage.MilliValue;
				foreach (var dm in damageModifiers)
				{
					var modifier = dm.GetDamageModifier(attacker, damage);
					if (modifier != 100)
						appliedDamage = Util.ScalePercent(appliedDamage, modifier);
				}

				if (liveModifiers != null)
					foreach (var modifier in liveModifiers.Percentages(ModifierChannel.Damage))
						appliedDamage = Util.ScalePercent(appliedDamage, modifier);

				foreach (var dm in damageModifiersPlayer)
				{
					var modifier = dm.GetDamageModifier(attacker, damage);
					if (modifier != 100)
						appliedDamage = Util.ScalePercent(appliedDamage, modifier);
				}

				damage = Damage.FromMilli(appliedDamage > 0 ? Math.Max(damage.Minimum, (long)appliedDamage) : 0, damage.DamageTypes);
			}

			if (damage.Value > 0)
				foreach (var interceptor in interceptors)
					if (interceptor.TryInterceptDamage(self, attacker, damage, ignoreModifiers))
						return;

			var next = Math.Clamp(MilliHP - damage.MilliValue, 0L, MaxMilliHP);
			if (next != MilliHP)
			{
				MilliHP = next;
				RememberHealth();

				// Display interpolation is suspended while the actor is frozen.
				if (bypassStasis && self.IsInStasis)
					DisplayHP = HP;
			}

			var ai = new AttackInfo
			{
				Attacker = attacker,
				Damage = damage,
				DamageState = DamageState,
				PreviousDamageState = oldState,
			};

			foreach (var nd in notifyDamage)
				nd.Damaged(self, ai);
			foreach (var nd in notifyDamagePlayer)
				nd.Damaged(self, ai);

			if (DamageState != oldState)
				foreach (var nd in notifyDamageStateChanged)
					nd.DamageStateChanged(self, ai);

			if (Info.NotifyAppliedDamage && attacker != null && attacker.IsInWorld && !attacker.IsDead)
			{
				foreach (var nd in attacker.TraitsImplementing<INotifyAppliedDamage>())
					nd.AppliedDamage(attacker, self, ai);
				foreach (var nd in attacker.Owner.PlayerActor.TraitsImplementing<INotifyAppliedDamage>())
					nd.AppliedDamage(attacker, self, ai);
			}

			if (MilliHP == 0)
			{
				foreach (var nd in notifyKilled)
					nd.Killed(self, ai);
				foreach (var nd in notifyKilledPlayer)
					nd.Killed(self, ai);

				if (RemoveOnDeath)
					self.Dispose();
			}
		}

		public void Kill(Actor self, Actor attacker, BitSet<DamageType> damageTypes)
		{
			InflictDamage(self, attacker, new Damage(MaxHP, damageTypes), true);
		}

		void ITick.Tick(Actor self)
		{
			if (HP >= DisplayHP)
				DisplayHP = HP;
			else
				DisplayHP = (2 * DisplayHP + HP) / 3;
		}
	}

	public class HealthInit : ValueActorInit<int>, ISingleInstanceInit
	{
		readonly bool allowZero;
		internal readonly (long Current, long Maximum)? SourceRatio;

		public HealthInit(int value, bool allowZero = false)
			: base(value) { this.allowZero = allowZero; }

		// Preserves the original fraction when a scenario resumes with
		// different owner modifiers. This does not inflict a hit or award XP.
		public static HealthInit FromRatio(long current, long maximum)
		{
			if (maximum <= 0 || current < 0 || current > maximum)
				throw new ArgumentOutOfRangeException(nameof(current));

			return new HealthInit(current, maximum);
		}

		HealthInit(long current, long maximum)
			: this((int)((decimal)current * 100 / maximum), true)
		{
			SourceRatio = (current, maximum);
		}

		// Authored maps still use whole percentages. Live transformations do not.
		internal HealthInit(IHealth source)
			: this((int)(source.MilliHP * 100 / source.MaxMilliHP))
		{
			SourceRatio = source is Health health ? health.HealthRatio : (source.MilliHP, source.MaxMilliHP);
		}

		public override int Value
		{
			get
			{
				var value = base.Value;
				if (value < 0 || (value == 0 && !allowZero))
					return 1;

				return value;
			}
		}
	}
}
