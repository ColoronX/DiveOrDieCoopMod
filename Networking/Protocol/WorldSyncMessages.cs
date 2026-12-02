using System;
using System.Collections.Generic;
using System.IO;

namespace DiveOrDieCoop.Networking.Protocol
{
	[Flags]
	public enum EntitySyncFlags : byte
	{
		None = 0,
		Active = 1 << 0,
		Pacified = 1 << 1,
		Foamed = 1 << 2,
		HasGraphicsScale = 1 << 3,
		IsDead = 1 << 4
	}

	public struct EntitySyncEntry
	{
		public int NetId;
		public float PosX;
		public float PosY;
		public float VelX;
		public float VelY;
		public float RotZ;
		public float RootScaleX;
		public float RootScaleY;
		public float GfxScaleY;
		public float AnimSpeed;
		public int Health;
		public EntitySyncFlags Flags;

		public const int NoHealthValue = int.MinValue;
	}

	public sealed class EntitySyncBatchMessage
	{
		public uint Sequence;
		public float ServerTime;
		public List<EntitySyncEntry> Entries = new List<EntitySyncEntry>();

		public NetMessage ToNetMessage()
		{
			using (MemoryStream stream = new MemoryStream(16 + this.Entries.Count * 45))
			using (BinaryWriter writer = new BinaryWriter(stream))
			{
				writer.Write(this.Sequence);
				writer.Write(this.ServerTime);
				writer.Write((ushort)this.Entries.Count);
				for (int i = 0; i < this.Entries.Count; i++)
				{
					EntitySyncEntry entry = this.Entries[i];
					writer.Write(entry.NetId);
					writer.Write(entry.PosX);
					writer.Write(entry.PosY);
					writer.Write(entry.VelX);
					writer.Write(entry.VelY);
					writer.Write(entry.RotZ);
					writer.Write(entry.RootScaleX);
					writer.Write(entry.RootScaleY);
					writer.Write(entry.GfxScaleY);
					writer.Write(entry.AnimSpeed);
					writer.Write(entry.Health);
					writer.Write((byte)entry.Flags);
				}
				return new NetMessage(MessageType.EntitySyncBatch, stream.ToArray());
			}
		}

		public static EntitySyncBatchMessage FromPayload(byte[] payload)
		{
			using (MemoryStream stream = new MemoryStream(payload))
			using (BinaryReader reader = new BinaryReader(stream))
			{
				EntitySyncBatchMessage message = new EntitySyncBatchMessage
				{
					Sequence = reader.ReadUInt32(),
					ServerTime = reader.ReadSingle()
				};
				int count = reader.ReadUInt16();
				message.Entries.Capacity = count;
				for (int i = 0; i < count; i++)
				{
					message.Entries.Add(new EntitySyncEntry
					{
						NetId = reader.ReadInt32(),
						PosX = reader.ReadSingle(),
						PosY = reader.ReadSingle(),
						VelX = reader.ReadSingle(),
						VelY = reader.ReadSingle(),
						RotZ = reader.ReadSingle(),
						RootScaleX = reader.ReadSingle(),
						RootScaleY = reader.ReadSingle(),
						GfxScaleY = reader.ReadSingle(),
						AnimSpeed = reader.ReadSingle(),
						Health = reader.ReadInt32(),
						Flags = (EntitySyncFlags)reader.ReadByte()
					});
				}
				return message;
			}
		}

		public static void WriteString(BinaryWriter writer, string value)
		{
			byte[] bytes = System.Text.Encoding.UTF8.GetBytes(value ?? string.Empty);
			writer.Write(bytes.Length);
			writer.Write(bytes);
		}

		public static string ReadString(BinaryReader reader)
		{
			int length = reader.ReadInt32();
			byte[] bytes = reader.ReadBytes(length);
			return System.Text.Encoding.UTF8.GetString(bytes);
		}
	}

	public sealed class EntityDefeatedMessage
	{
		public int NetId;
		public string DamageSourceName;

		public NetMessage ToNetMessage()
		{
			using (MemoryStream stream = new MemoryStream())
			using (BinaryWriter writer = new BinaryWriter(stream))
			{
				writer.Write(this.NetId);
				EntitySyncBatchMessage.WriteString(writer, this.DamageSourceName);
				return new NetMessage(MessageType.EntityDefeated, stream.ToArray());
			}
		}

		public static EntityDefeatedMessage FromPayload(byte[] payload)
		{
			using (MemoryStream stream = new MemoryStream(payload))
			using (BinaryReader reader = new BinaryReader(stream))
			{
				EntityDefeatedMessage msg = new EntityDefeatedMessage
				{
					NetId = reader.ReadInt32()
				};
				if (stream.Position < stream.Length)
					msg.DamageSourceName = EntitySyncBatchMessage.ReadString(reader);
				return msg;
			}
		}
	}

	public struct EntitySpawnEntry
	{
		public int NetId;
		public ulong SceneKeyHash;
		public string PrefabPath;
		public string EntityDataId;
		public float PosX;
		public float PosY;
		public float RotZ;
		public float RootScaleX;
		public float RootScaleY;
		public float GfxScaleY;
		public int Health;
		public float AnimSpeed;
		public EntitySyncFlags Flags;
		public string Anim0;
		public bool Anim0Loop;
		public string Anim1;
		public bool Anim1Loop;
	}

	public sealed class EntitySpawnBatchMessage
	{
		public float ServerTime;
		public List<EntitySpawnEntry> Entries = new List<EntitySpawnEntry>();

		public NetMessage ToNetMessage()
		{
			using (MemoryStream stream = new MemoryStream())
			using (BinaryWriter writer = new BinaryWriter(stream))
			{
				writer.Write(this.ServerTime);
				writer.Write(this.Entries.Count);
				for (int i = 0; i < this.Entries.Count; i++)
				{
					EntitySpawnEntry e = this.Entries[i];
					writer.Write(e.NetId);
					writer.Write(e.SceneKeyHash);
					EntitySyncBatchMessage.WriteString(writer, e.PrefabPath);
					EntitySyncBatchMessage.WriteString(writer, e.EntityDataId);
					writer.Write(e.PosX);
					writer.Write(e.PosY);
					writer.Write(e.RotZ);
					writer.Write(e.RootScaleX);
					writer.Write(e.RootScaleY);
					writer.Write(e.GfxScaleY);
					writer.Write(e.Health);
					writer.Write(e.AnimSpeed);
					writer.Write((byte)e.Flags);
					EntitySyncBatchMessage.WriteString(writer, e.Anim0);
					writer.Write(e.Anim0Loop);
					EntitySyncBatchMessage.WriteString(writer, e.Anim1);
					writer.Write(e.Anim1Loop);
				}
				return new NetMessage(MessageType.EntitySpawnBatch, stream.ToArray());
			}
		}

		public static EntitySpawnBatchMessage FromPayload(byte[] payload)
		{
			using (MemoryStream stream = new MemoryStream(payload))
			using (BinaryReader reader = new BinaryReader(stream))
			{
				EntitySpawnBatchMessage msg = new EntitySpawnBatchMessage
				{
					ServerTime = reader.ReadSingle()
				};
				int count = reader.ReadInt32();
				msg.Entries.Capacity = count;
				for (int i = 0; i < count; i++)
				{
					msg.Entries.Add(new EntitySpawnEntry
					{
						NetId = reader.ReadInt32(),
						SceneKeyHash = reader.ReadUInt64(),
						PrefabPath = EntitySyncBatchMessage.ReadString(reader),
						EntityDataId = EntitySyncBatchMessage.ReadString(reader),
						PosX = reader.ReadSingle(),
						PosY = reader.ReadSingle(),
						RotZ = reader.ReadSingle(),
						RootScaleX = reader.ReadSingle(),
						RootScaleY = reader.ReadSingle(),
						GfxScaleY = reader.ReadSingle(),
						Health = reader.ReadInt32(),
						AnimSpeed = reader.ReadSingle(),
						Flags = (EntitySyncFlags)reader.ReadByte(),
						Anim0 = EntitySyncBatchMessage.ReadString(reader),
						Anim0Loop = reader.ReadBoolean(),
						Anim1 = EntitySyncBatchMessage.ReadString(reader),
						Anim1Loop = reader.ReadBoolean()
					});
				}
				return msg;
			}
		}
	}

	public enum EntityAnimAction : byte
	{
		Play = 0,
		Queue = 1,
		AddEmpty = 2,
		SetSpeed = 3
	}

	public sealed class EntityAnimMessage
	{
		public int NetId;
		public EntityAnimAction Action;
		public byte Layer;
		public bool Loop;
		public bool QueueEmpty;
		public float FloatArg1;
		public float FloatArg2;
		public string AnimName;

		public NetMessage ToNetMessage()
		{
			using (MemoryStream stream = new MemoryStream())
			using (BinaryWriter writer = new BinaryWriter(stream))
			{
				writer.Write(this.NetId);
				writer.Write((byte)this.Action);
				writer.Write(this.Layer);
				writer.Write(this.Loop);
				writer.Write(this.QueueEmpty);
				writer.Write(this.FloatArg1);
				writer.Write(this.FloatArg2);
				EntitySyncBatchMessage.WriteString(writer, this.AnimName);
				return new NetMessage(MessageType.EntityAnim, stream.ToArray());
			}
		}

		public static EntityAnimMessage FromPayload(byte[] payload)
		{
			using (MemoryStream stream = new MemoryStream(payload))
			using (BinaryReader reader = new BinaryReader(stream))
			{
				return new EntityAnimMessage
				{
					NetId = reader.ReadInt32(),
					Action = (EntityAnimAction)reader.ReadByte(),
					Layer = reader.ReadByte(),
					Loop = reader.ReadBoolean(),
					QueueEmpty = reader.ReadBoolean(),
					FloatArg1 = reader.ReadSingle(),
					FloatArg2 = reader.ReadSingle(),
					AnimName = EntitySyncBatchMessage.ReadString(reader)
				};
			}
		}
	}

	public sealed class WorldSyncRequestMessage
	{
		public NetMessage ToNetMessage()
		{
			return new NetMessage(MessageType.WorldSyncRequest, System.Array.Empty<byte>());
		}
	}

	public sealed class InventoryContributionMessage
	{
		public string ItemId;
		public int Count;

		public NetMessage ToNetMessage()
		{
			using (MemoryStream stream = new MemoryStream())
			using (BinaryWriter writer = new BinaryWriter(stream))
			{
				EntitySyncBatchMessage.WriteString(writer, this.ItemId);
				writer.Write(this.Count);
				return new NetMessage(MessageType.InventoryContribution, stream.ToArray());
			}
		}

		public static InventoryContributionMessage FromPayload(byte[] payload)
		{
			using (MemoryStream stream = new MemoryStream(payload))
			using (BinaryReader reader = new BinaryReader(stream))
			{
				return new InventoryContributionMessage
				{
					ItemId = EntitySyncBatchMessage.ReadString(reader),
					Count = reader.ReadInt32()
				};
			}
		}
	}
}

