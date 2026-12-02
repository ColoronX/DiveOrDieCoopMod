using System.IO;

namespace DiveOrDieCoop.Networking.Protocol
{
	public sealed class EntityDamageMessage
	{
		public int NetId;
		public int DamageValue;
		public int DamagedAttribute;
		public int DamageType;
		public bool IgnoreResistance;
		public string DamageSourceName;
		public float KnockbackDirX;
		public float KnockbackDirY;
		public float KnockbackIntensity;
		public float FreezeDuration;
		public float DamagePointX;
		public float DamagePointY;

		public NetMessage ToNetMessage()
		{
			using (MemoryStream stream = new MemoryStream())
			using (BinaryWriter writer = new BinaryWriter(stream))
			{
				writer.Write(this.NetId);
				writer.Write(this.DamageValue);
				writer.Write(this.DamagedAttribute);
				writer.Write(this.DamageType);
				writer.Write(this.IgnoreResistance);
				EntitySyncBatchMessage.WriteString(writer, this.DamageSourceName);
				writer.Write(this.KnockbackDirX);
				writer.Write(this.KnockbackDirY);
				writer.Write(this.KnockbackIntensity);
				writer.Write(this.FreezeDuration);
				writer.Write(this.DamagePointX);
				writer.Write(this.DamagePointY);
				return new NetMessage(MessageType.EntityDamage, stream.ToArray());
			}
		}

		public static EntityDamageMessage FromPayload(byte[] payload)
		{
			using (MemoryStream stream = new MemoryStream(payload))
			using (BinaryReader reader = new BinaryReader(stream))
			{
				return new EntityDamageMessage
				{
					NetId = reader.ReadInt32(),
					DamageValue = reader.ReadInt32(),
					DamagedAttribute = reader.ReadInt32(),
					DamageType = reader.ReadInt32(),
					IgnoreResistance = reader.ReadBoolean(),
					DamageSourceName = EntitySyncBatchMessage.ReadString(reader),
					KnockbackDirX = reader.ReadSingle(),
					KnockbackDirY = reader.ReadSingle(),
					KnockbackIntensity = reader.ReadSingle(),
					FreezeDuration = reader.ReadSingle(),
					DamagePointX = reader.ReadSingle(),
					DamagePointY = reader.ReadSingle()
				};
			}
		}
	}

	public enum EntityHurtFeedbackKind : byte
	{
		Hurt = 0,
		Immune = 1,
		Invulnerable = 2
	}

	public sealed class EntityHurtFeedbackMessage
	{
		public int NetId;
		public int DamageValue;
		public EntityHurtFeedbackKind Kind;
		public int ResultingHealth;

		public NetMessage ToNetMessage()
		{
			using (MemoryStream stream = new MemoryStream())
			using (BinaryWriter writer = new BinaryWriter(stream))
			{
				writer.Write(this.NetId);
				writer.Write(this.DamageValue);
				writer.Write((byte)this.Kind);
				writer.Write(this.ResultingHealth);
				return new NetMessage(MessageType.EntityHurtFeedback, stream.ToArray());
			}
		}

		public static EntityHurtFeedbackMessage FromPayload(byte[] payload)
		{
			using (MemoryStream stream = new MemoryStream(payload))
			using (BinaryReader reader = new BinaryReader(stream))
			{
				return new EntityHurtFeedbackMessage
				{
					NetId = reader.ReadInt32(),
					DamageValue = reader.ReadInt32(),
					Kind = (EntityHurtFeedbackKind)reader.ReadByte(),
					ResultingHealth = reader.ReadInt32()
				};
			}
		}
	}

	public sealed class RemotePlayerDamagedMessage
	{
		public int TargetPeerId;
		public int DamageValue;
		public int DamagedAttribute;
		public int DamageType;
		public bool IgnoreResistance;
		public string DamageSourceName;
		public float KnockbackDirX;
		public float KnockbackDirY;
		public float KnockbackIntensity;
		public float FreezeDuration;
		public float DamagePointX;
		public float DamagePointY;
		public int SourceEntityNetId;

		public NetMessage ToNetMessage()
		{
			using (MemoryStream stream = new MemoryStream())
			using (BinaryWriter writer = new BinaryWriter(stream))
			{
				writer.Write(this.TargetPeerId);
				writer.Write(this.DamageValue);
				writer.Write(this.DamagedAttribute);
				writer.Write(this.DamageType);
				writer.Write(this.IgnoreResistance);
				EntitySyncBatchMessage.WriteString(writer, this.DamageSourceName);
				writer.Write(this.KnockbackDirX);
				writer.Write(this.KnockbackDirY);
				writer.Write(this.KnockbackIntensity);
				writer.Write(this.FreezeDuration);
				writer.Write(this.DamagePointX);
				writer.Write(this.DamagePointY);
				writer.Write(this.SourceEntityNetId);
				return new NetMessage(MessageType.RemotePlayerDamaged, stream.ToArray());
			}
		}

		public static RemotePlayerDamagedMessage FromPayload(byte[] payload)
		{
			using (MemoryStream stream = new MemoryStream(payload))
			using (BinaryReader reader = new BinaryReader(stream))
			{
				return new RemotePlayerDamagedMessage
				{
					TargetPeerId = reader.ReadInt32(),
					DamageValue = reader.ReadInt32(),
					DamagedAttribute = reader.ReadInt32(),
					DamageType = reader.ReadInt32(),
					IgnoreResistance = reader.ReadBoolean(),
					DamageSourceName = EntitySyncBatchMessage.ReadString(reader),
					KnockbackDirX = reader.ReadSingle(),
					KnockbackDirY = reader.ReadSingle(),
					KnockbackIntensity = reader.ReadSingle(),
					FreezeDuration = reader.ReadSingle(),
					DamagePointX = reader.ReadSingle(),
					DamagePointY = reader.ReadSingle(),
					SourceEntityNetId = reader.ReadInt32()
				};
			}
		}
	}

	public sealed class WebTouchedMessage
	{
		public int Biome;
		public float ContactPosX;
		public float ContactPosY;
		public float SpawnPosX;
		public float SpawnPosY;
		public int BlessedSpiderIndex;
		public bool IsDestroyed;

		public NetMessage ToNetMessage()
		{
			using (MemoryStream stream = new MemoryStream())
			using (BinaryWriter writer = new BinaryWriter(stream))
			{
				writer.Write(this.Biome);
				writer.Write(this.ContactPosX);
				writer.Write(this.ContactPosY);
				writer.Write(this.SpawnPosX);
				writer.Write(this.SpawnPosY);
				writer.Write(this.BlessedSpiderIndex);
				writer.Write(this.IsDestroyed);
				return new NetMessage(MessageType.WebTouched, stream.ToArray());
			}
		}

		public static WebTouchedMessage FromPayload(byte[] payload)
		{
			using (MemoryStream stream = new MemoryStream(payload))
			using (BinaryReader reader = new BinaryReader(stream))
			{
				return new WebTouchedMessage
				{
					Biome = reader.ReadInt32(),
					ContactPosX = reader.ReadSingle(),
					ContactPosY = reader.ReadSingle(),
					SpawnPosX = reader.ReadSingle(),
					SpawnPosY = reader.ReadSingle(),
					BlessedSpiderIndex = reader.ReadInt32(),
					IsDestroyed = reader.ReadBoolean()
				};
			}
		}
	}

	public sealed class ApplyFoamMessage
	{
		public int NetId;
		public float Duration;

		public NetMessage ToNetMessage()
		{
			using (MemoryStream stream = new MemoryStream())
			using (BinaryWriter writer = new BinaryWriter(stream))
			{
				writer.Write(this.NetId);
				writer.Write(this.Duration);
				return new NetMessage(MessageType.ApplyFoam, stream.ToArray());
			}
		}

		public static ApplyFoamMessage FromPayload(byte[] payload)
		{
			using (MemoryStream stream = new MemoryStream(payload))
			using (BinaryReader reader = new BinaryReader(stream))
			{
				return new ApplyFoamMessage
				{
					NetId = reader.ReadInt32(),
					Duration = reader.ReadSingle()
				};
			}
		}
	}

	public sealed class ApplyPacifyMessage
	{
		public int NetId;
		public float Duration;

		public NetMessage ToNetMessage()
		{
			using (MemoryStream stream = new MemoryStream())
			using (BinaryWriter writer = new BinaryWriter(stream))
			{
				writer.Write(this.NetId);
				writer.Write(this.Duration);
				return new NetMessage(MessageType.EntityPacify, stream.ToArray());
			}
		}

		public static ApplyPacifyMessage FromPayload(byte[] payload)
		{
			using (MemoryStream stream = new MemoryStream(payload))
			using (BinaryReader reader = new BinaryReader(stream))
			{
				return new ApplyPacifyMessage
				{
					NetId = reader.ReadInt32(),
					Duration = reader.ReadSingle()
				};
			}
		}
	}

	public sealed class MineDetonatedMessage
	{
		public float PosX;
		public float PosY;

		public NetMessage ToNetMessage()
		{
			using (MemoryStream stream = new MemoryStream())
			using (BinaryWriter writer = new BinaryWriter(stream))
			{
				writer.Write(this.PosX);
				writer.Write(this.PosY);
				return new NetMessage(MessageType.MineDetonated, stream.ToArray());
			}
		}

		public static MineDetonatedMessage FromPayload(byte[] payload)
		{
			using (MemoryStream stream = new MemoryStream(payload))
			using (BinaryReader reader = new BinaryReader(stream))
			{
				return new MineDetonatedMessage
				{
					PosX = reader.ReadSingle(),
					PosY = reader.ReadSingle()
				};
			}
		}
	}

	public sealed class TentacleCutMessage
	{
		public float GroupPosX;
		public float GroupPosY;
		public int TentacleIndex;

		public NetMessage ToNetMessage()
		{
			using (MemoryStream stream = new MemoryStream())
			using (BinaryWriter writer = new BinaryWriter(stream))
			{
				writer.Write(this.GroupPosX);
				writer.Write(this.GroupPosY);
				writer.Write(this.TentacleIndex);
				return new NetMessage(MessageType.TentacleCut, stream.ToArray());
			}
		}

		public static TentacleCutMessage FromPayload(byte[] payload)
		{
			using (MemoryStream stream = new MemoryStream(payload))
			using (BinaryReader reader = new BinaryReader(stream))
			{
				return new TentacleCutMessage
				{
					GroupPosX = reader.ReadSingle(),
					GroupPosY = reader.ReadSingle(),
					TentacleIndex = reader.ReadInt32()
				};
			}
		}
	}

	public sealed class DamageLatchedLeechesMessage
	{
		public float GripDamage;
		public bool KillAll;

		public NetMessage ToNetMessage()
		{
			using (MemoryStream stream = new MemoryStream())
			using (BinaryWriter writer = new BinaryWriter(stream))
			{
				writer.Write(this.GripDamage);
				writer.Write(this.KillAll);
				return new NetMessage(MessageType.DamageLatchedLeeches, stream.ToArray());
			}
		}

		public static DamageLatchedLeechesMessage FromPayload(byte[] payload)
		{
			using (MemoryStream stream = new MemoryStream(payload))
			using (BinaryReader reader = new BinaryReader(stream))
			{
				return new DamageLatchedLeechesMessage
				{
					GripDamage = reader.ReadSingle(),
					KillAll = reader.ReadBoolean()
				};
			}
		}
	}

	public enum SpiderGrabAction : byte
	{
		StartGrab = 0,
		BiteVfx = 1,
		Throw = 2,
		Kill = 3,
		Release = 4
	}

	public sealed class SpiderGrabMessage
	{
		public int SpiderNetId;
		public int TargetPeerId;
		public SpiderGrabAction Action;
		public float ThrowDirX;
		public float ThrowDirY;
		public float ThrowForce;

		public NetMessage ToNetMessage()
		{
			using (MemoryStream stream = new MemoryStream())
			using (BinaryWriter writer = new BinaryWriter(stream))
			{
				writer.Write(this.SpiderNetId);
				writer.Write(this.TargetPeerId);
				writer.Write((byte)this.Action);
				writer.Write(this.ThrowDirX);
				writer.Write(this.ThrowDirY);
				writer.Write(this.ThrowForce);
				return new NetMessage(MessageType.SpiderGrab, stream.ToArray());
			}
		}

		public static SpiderGrabMessage FromPayload(byte[] payload)
		{
			using (MemoryStream stream = new MemoryStream(payload))
			using (BinaryReader reader = new BinaryReader(stream))
			{
				return new SpiderGrabMessage
				{
					SpiderNetId = reader.ReadInt32(),
					TargetPeerId = reader.ReadInt32(),
					Action = (SpiderGrabAction)reader.ReadByte(),
					ThrowDirX = reader.ReadSingle(),
					ThrowDirY = reader.ReadSingle(),
					ThrowForce = reader.ReadSingle()
				};
			}
		}
	}

	public enum TentacleGroupAction : byte
	{
		Chase = 0,
		Rest = 1,
		RetractAll = 2,
		KillAll = 3
	}

	public sealed class TentacleGroupStateMessage
	{
		public float GroupPosX;
		public float GroupPosY;
		public TentacleGroupAction Action;
		public int TargetPeerId;

		public NetMessage ToNetMessage()
		{
			using (MemoryStream stream = new MemoryStream())
			using (BinaryWriter writer = new BinaryWriter(stream))
			{
				writer.Write(this.GroupPosX);
				writer.Write(this.GroupPosY);
				writer.Write((byte)this.Action);
				writer.Write(this.TargetPeerId);
				return new NetMessage(MessageType.TentacleGroupState, stream.ToArray());
			}
		}

		public static TentacleGroupStateMessage FromPayload(byte[] payload)
		{
			using (MemoryStream stream = new MemoryStream(payload))
			using (BinaryReader reader = new BinaryReader(stream))
			{
				return new TentacleGroupStateMessage
				{
					GroupPosX = reader.ReadSingle(),
					GroupPosY = reader.ReadSingle(),
					Action = (TentacleGroupAction)reader.ReadByte(),
					TargetPeerId = reader.ReadInt32()
				};
			}
		}
	}

	public enum ToolVfxKind : byte
	{
		NeedleDart = 0,
		ElectricPulse = 1,
		BlackOrb = 2,
		KnifeSlash = 3
	}

	public sealed class ToolVfxMessage
	{
		public int SourcePeerId;
		public ToolVfxKind Kind;
		public float PosX;
		public float PosY;
		public float RotZ;
		public float FloatArg;
		public string StringArg;

		public NetMessage ToNetMessage()
		{
			using (MemoryStream stream = new MemoryStream())
			using (BinaryWriter writer = new BinaryWriter(stream))
			{
				writer.Write(this.SourcePeerId);
				writer.Write((byte)this.Kind);
				writer.Write(this.PosX);
				writer.Write(this.PosY);
				writer.Write(this.RotZ);
				writer.Write(this.FloatArg);
				EntitySyncBatchMessage.WriteString(writer, this.StringArg);
				return new NetMessage(MessageType.ToolVfx, stream.ToArray());
			}
		}

		public static ToolVfxMessage FromPayload(byte[] payload)
		{
			using (MemoryStream stream = new MemoryStream(payload))
			using (BinaryReader reader = new BinaryReader(stream))
			{
				return new ToolVfxMessage
				{
					SourcePeerId = reader.ReadInt32(),
					Kind = (ToolVfxKind)reader.ReadByte(),
					PosX = reader.ReadSingle(),
					PosY = reader.ReadSingle(),
					RotZ = reader.ReadSingle(),
					FloatArg = reader.ReadSingle(),
					StringArg = EntitySyncBatchMessage.ReadString(reader)
				};
			}
		}
	}
}