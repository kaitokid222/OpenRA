// Copyright (c) The OpenRA Developers and Contributors. GPL-3.0-or-later; see COPYING.
using System;
using System.IO;
using System.Linq;
using System.Reflection;
using OpenRA.Primitives;
using OpenRA.Traits;

namespace OpenRA.Network
{
	// Same type set as Sync.GenerateHashFunc. Encode each member separately
	// instead of folding multiple values together using the legacy XOR hash.
	static class RecoveryValues
	{
		const BindingFlags Flags = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;
		static readonly ConcurrentCache<Type, MemberInfo[]> Members = new(type =>
			type.GetMembers(Flags).Where(m => (m is FieldInfo or PropertyInfo) && m.IsDefined(typeof(VerifySyncAttribute), true))
				.OrderBy(m => m.DeclaringType.FullName, StringComparer.Ordinal)
				.ThenBy(m => m.Name, StringComparer.Ordinal).ToArray());

		public static void Write(BinaryWriter writer, ISync value)
		{
			var type = value.GetType();
			var members = Members[type];
			writer.Write(type.FullName);
			writer.Write(members.Length);
			foreach (var member in members)
			{
				var field = member is FieldInfo fi ? fi.GetValue(value) : ((PropertyInfo)member).GetValue(value);
				switch (field)
				{
					case null: writer.Write(uint.MaxValue); break;
					case bool flag: writer.Write(flag); break;
					case int number: writer.Write(number); break;
					case long wide: writer.Write(wide); break;
					case int2 pair: writer.Write(pair.X); writer.Write(pair.Y); break;
					case CPos cell: writer.Write(cell.Bits); break;
					case CVec offset: writer.Write(offset.X); writer.Write(offset.Y); break;
					case WAngle angle: writer.Write(angle.Angle); break;
					case WDist distance: writer.Write(distance.Length); break;
					case WPos position: Position(writer, position); break;
					case WVec vector: Vector(writer, vector); break;
					case WRot rotation:
						writer.Write(rotation.Roll.Angle);
						writer.Write(rotation.Pitch.Angle);
						writer.Write(rotation.Yaw.Angle);
						break;
					case Actor actor: writer.Write(actor.ActorID); break;
					case Player player: writer.Write(player.PlayerActor.ActorID); break;
					case Target target:
						writer.Write((byte)target.Type);
						if (target.Type == TargetType.Actor)
							writer.Write(target.Actor.ActorID);
						else if (target.Type == TargetType.FrozenActor)
							writer.Write(target.FrozenActor.ID);
						else if (target.Type == TargetType.Terrain)
							Position(writer, target.CenterPosition);

						break;
					default:
						throw new NotSupportedException($"Unsupported synchronized field {type.Name}.{member.Name}.");
				}
			}
		}

		public static void Position(BinaryWriter writer, WPos value)
		{
			writer.Write(value.X);
			writer.Write(value.Y);
			writer.Write(value.Z);
		}

		public static void Vector(BinaryWriter writer, WVec value)
		{
			writer.Write(value.X);
			writer.Write(value.Y);
			writer.Write(value.Z);
		}
	}
}
