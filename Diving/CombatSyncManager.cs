using System;
using System.Collections;
using System.Reflection;
using BepInEx.Logging;
using DiveOrDieCoop.Networking;
using DiveOrDieCoop.Networking.Protocol;
using DRS.Coroutines;
using DRS.Patterns;
using ED.Basics;
using ED.Diving;
using HarmonyLib;
using UnityEngine;
using Attribute = ED.Basics.Attribute;

namespace DiveOrDieCoop.Diving
{
	public sealed class CombatSyncManager : MonoBehaviour
	{
		public static CombatSyncManager Instance { get; private set; }

		public static bool IsApplyingNetworkDeath;
		public static bool IsApplyingNetworkStatus;
		public static bool IsApplyingRemoteDamage;

		private static readonly FieldInfo DamageFeedbackField =
			AccessTools.Field(typeof(AIEntityDamageProcessor), "_entityDamageFeedback");
		private static readonly FieldInfo InvulnerableFeedbackField =
			AccessTools.Field(typeof(AIEntityDamageProcessor), "_feedbackOnInvulnerableDamage");

		private ManualLogSource _log;
		private NetworkManager _subscribedNetworkManager;
		private int _currentDamageOriginPeerId = -1;

		public int CurrentDamageOriginPeerId => this._currentDamageOriginPeerId;

		private void Awake()
		{
			if (Instance != null && Instance != this)
			{
				Destroy(this.gameObject);
				return;
			}

			Instance = this;
			this.gameObject.hideFlags = HideFlags.HideAndDontSave;
			DontDestroyOnLoad(this.gameObject);
			this._log = BepInEx.Logging.Logger.CreateLogSource(PluginInfo.NAME + ".CombatSync");
		}

		private void Update()
		{
			NetworkManager net = NetworkManager.Instance;
			if (net != null && !ReferenceEquals(net, this._subscribedNetworkManager))
			{
				if (this._subscribedNetworkManager != null)
					this._subscribedNetworkManager.MessageReceived -= this.OnMessageReceived;

				this._subscribedNetworkManager = net;
				this._subscribedNetworkManager.MessageReceived += this.OnMessageReceived;
			}

			if (net != null && net.IsConnected)
			{
				if (net.IsHost)
				{
					Patches.SpecialEnemiesSyncPatches.TickHostRemoteLatches();
					Patches.SpecialEnemiesSyncPatches.TickHostRemoteSpiderGrabs();
				}
				else
				{
					Patches.SpecialEnemiesSyncPatches.TickClientSpiderGrab();
				}
			}
		}

		public void BroadcastEntityDefeated(Transform targetTransform)
		{
			if (targetTransform == null)
				return;

			Entity entity = targetTransform.GetComponent<Entity>() ?? targetTransform.GetComponentInParent<Entity>();
			if (entity != null)
				WorldSyncManager.Instance?.OnHostEntityDied(entity, "SyncedDeath");
		}

		public void SendClientDamageToHost(
			Entity entity,
			int value,
			EntityAttributeID attribute,
			IDamageSource source,
			bool ignoreResistance)
		{
			NetworkManager net = this._subscribedNetworkManager;
			if (net == null || !net.IsConnected || net.IsHost || entity == null)
				return;

			int netId = EntityNetId.GetNetId(entity);
			if (netId <= 0)
			{
				this._log.LogWarning($"[Client] Dropped damage to '{entity.name}': NetId is 0.");
				return;
			}

			DamageParameters p = source != null ? source.DamageParameters : default(DamageParameters);

			EntityDamageMessage msg = new EntityDamageMessage
			{
				NetId = netId,
				DamageValue = value,
				DamagedAttribute = (int)attribute,
				DamageType = (int)p.DamageType,
				IgnoreResistance = ignoreResistance,
				DamageSourceName = source?.DamageSourceName ?? string.Empty,
				KnockbackDirX = p.DamageKnockbackDirection.x,
				KnockbackDirY = p.DamageKnockbackDirection.y,
				KnockbackIntensity = p.DamageKnockbackIntensity,
				FreezeDuration = p.DamageFreezeDuration,
				DamagePointX = p.DamagePoint.x,
				DamagePointY = p.DamagePoint.y
			};

			net.SendToHost(msg.ToNetMessage(), reliable: true);
			if (Plugin.VerboseEnemySyncLogs)
				this._log.LogInfo($"[Client] Sent EntityDamage: netId={netId}, dmg={value}, attr={attribute}, type={p.DamageType}, src={msg.DamageSourceName}");
		}

		public void SendClientFoamToHost(Entity entity, float duration)
		{
			NetworkManager net = this._subscribedNetworkManager;
			if (net == null || !net.IsConnected || net.IsHost || entity == null)
				return;

			int netId = EntityNetId.GetNetId(entity);
			if (netId <= 0)
				return;

			net.SendToHost(new ApplyFoamMessage
			{
				NetId = netId,
				Duration = duration
			}.ToNetMessage(), reliable: true);
		}

		public void SendClientPacifyToHost(Entity entity, float duration)
		{
			NetworkManager net = this._subscribedNetworkManager;
			if (net == null || !net.IsConnected || net.IsHost || entity == null)
				return;

			int netId = EntityNetId.GetNetId(entity);
			if (netId <= 0)
				return;

			net.SendToHost(new ApplyPacifyMessage
			{
				NetId = netId,
				Duration = duration
			}.ToNetMessage(), reliable: true);
		}

		public void BroadcastHurtFeedback(Entity entity, int damageValue, EntityHurtFeedbackKind kind)
		{
			NetworkManager net = this._subscribedNetworkManager;
			if (net == null || !net.IsConnected || !net.IsHost || entity == null)
				return;

			int netId = EntityNetId.GetNetId(entity);
			if (netId <= 0)
				return;

			int health = entity.Attributes.ContainsKey(EntityAttributeID.HEALTH)
				? entity.GetAttributeValue(EntityAttributeID.HEALTH)
				: EntitySyncEntry.NoHealthValue;

			net.Broadcast(new EntityHurtFeedbackMessage
			{
				NetId = netId,
				DamageValue = damageValue,
				Kind = kind,
				ResultingHealth = health
			}.ToNetMessage(), this._currentDamageOriginPeerId, reliable: true);
		}

		public void SendMonsterDamageToPlayer(
			int targetPeerId,
			int value,
			EntityAttributeID attribute,
			IDamageSource source,
			bool ignoreResistance = false)
		{
			NetworkManager net = this._subscribedNetworkManager;
			if (net == null || !net.IsConnected || !net.IsHost || targetPeerId <= 0)
				return;

			DamageParameters p = source != null ? source.DamageParameters : default(DamageParameters);
			int sourceEntityNetId = p.DamagingEntity != null ? EntityNetId.GetNetId(p.DamagingEntity) : 0;

			RemotePlayerDamagedMessage msg = new RemotePlayerDamagedMessage
			{
				TargetPeerId = targetPeerId,
				DamageValue = value,
				DamagedAttribute = (int)attribute,
				DamageType = (int)p.DamageType,
				IgnoreResistance = ignoreResistance,
				DamageSourceName = source?.DamageSourceName ?? string.Empty,
				KnockbackDirX = p.DamageKnockbackDirection.x,
				KnockbackDirY = p.DamageKnockbackDirection.y,
				KnockbackIntensity = p.DamageKnockbackIntensity,
				FreezeDuration = p.DamageFreezeDuration,
				DamagePointX = p.DamagePoint.x,
				DamagePointY = p.DamagePoint.y,
				SourceEntityNetId = sourceEntityNetId
			};

			net.SendToPeer(targetPeerId, msg.ToNetMessage(), reliable: true);
		}

		public void SendMonsterDamageToPlayer(
			int targetPeerId,
			int value,
			EntityAttributeID attribute,
			string sourceName,
			Vector2 knockbackDir = default(Vector2),
			float knockbackIntensity = 0f)
		{
			DamageSource src = new DamageSource(sourceName ?? string.Empty)
			{
				DamageParameters = new DamageParameters
				{
					DamageType = DamageType.BLUNT,
					DamageKnockbackDirection = knockbackDir,
					DamageKnockbackIntensity = knockbackIntensity
				}
			};
			this.SendMonsterDamageToPlayer(targetPeerId, value, attribute, src, false);
		}

		private void OnMessageReceived(int peerId, NetMessage message)
		{
			NetworkManager net = this._subscribedNetworkManager;
			if (net == null || message == null)
				return;

			if (!Singleton<DivingOrchestrator>.HasInstance())
				return;

			switch (message.Type)
			{
				case MessageType.EntityDamage:
					if (net.IsHost)
						this.HandleHostEntityDamage(peerId, EntityDamageMessage.FromPayload(message.Payload));
					break;

				case MessageType.EntityHurtFeedback:
					if (!net.IsHost)
						this.HandleClientHurtFeedback(EntityHurtFeedbackMessage.FromPayload(message.Payload));
					break;

				case MessageType.ApplyFoam:
					if (net.IsHost)
						this.HandleHostApplyFoam(ApplyFoamMessage.FromPayload(message.Payload));
					break;

				case MessageType.EntityPacify:
					if (net.IsHost)
						this.HandleHostApplyPacify(ApplyPacifyMessage.FromPayload(message.Payload));
					break;

				case MessageType.RemotePlayerDamaged:
					if (!net.IsHost)
						this.HandleClientRemotePlayerDamaged(RemotePlayerDamagedMessage.FromPayload(message.Payload));
					break;

				case MessageType.WebTouched:
					if (net.IsHost)
						Patches.SpecialEnemiesSyncPatches.HandleHostWebTouched(peerId, WebTouchedMessage.FromPayload(message.Payload));
					break;

				case MessageType.MineDetonated:
					Patches.SpecialEnemiesSyncPatches.HandleMineDetonated(peerId, message);
					break;

				case MessageType.TentacleCut:
					Patches.SpecialEnemiesSyncPatches.HandleTentacleCut(peerId, message);
					break;

				case MessageType.DamageLatchedLeeches:
					if (net.IsHost)
						Patches.SpecialEnemiesSyncPatches.HandleHostDamageLatchedLeeches(peerId, DamageLatchedLeechesMessage.FromPayload(message.Payload));
					break;

				case MessageType.SpiderGrab:
					if (!net.IsHost)
						Patches.SpecialEnemiesSyncPatches.HandleClientSpiderGrab(SpiderGrabMessage.FromPayload(message.Payload));
					break;

				case MessageType.TentacleGroupState:
					if (!net.IsHost)
						Patches.SpecialEnemiesSyncPatches.HandleClientTentacleGroupState(TentacleGroupStateMessage.FromPayload(message.Payload));
					break;

				case MessageType.ToolVfx:
					Patches.TeammateCombatFxPatches.HandleMessage(peerId, message);
					break;
			}
		}

		private void HandleHostEntityDamage(int peerId, EntityDamageMessage msg)
		{
			Entity entity = EntityNetId.ResolveEntity(msg.NetId);
			if (entity == null)
			{
				this._log.LogWarning($"[Host] EntityDamage from peer {peerId}: unknown NetId {msg.NetId}.");
				return;
			}

			AIEntityDamageProcessor processor = entity.GetComponentInChildren<AIEntityDamageProcessor>(true);
			if (processor == null)
			{
				this._log.LogWarning($"[Host] EntityDamage from peer {peerId}: NetId {msg.NetId} ('{entity.name}') has no AIEntityDamageProcessor.");
				return;
			}

			int hpBefore = entity.Attributes.ContainsKey(EntityAttributeID.HEALTH)
				? entity.GetAttributeValue(EntityAttributeID.HEALTH)
				: -1;

			RemoteDiverController attacker = DiveSyncManager.Instance?.GetRemoteDiver(peerId);
			Entity attackerEntity = attacker != null ? attacker.GetComponentInChildren<Entity>(true) : null;

			DamageSource source = new DamageSource(msg.DamageSourceName ?? string.Empty)
			{
				DamageParameters = new DamageParameters
				{
					DamagingEntity = attackerEntity,
					DamageType = (DamageType)msg.DamageType,
					DamageKnockbackDirection = new Vector2(msg.KnockbackDirX, msg.KnockbackDirY),
					DamageKnockbackIntensity = msg.KnockbackIntensity,
					DamageFreezeDuration = msg.FreezeDuration,
					DamagePoint = new Vector2(msg.DamagePointX, msg.DamagePointY)
				}
			};

			int prevOrigin = this._currentDamageOriginPeerId;
			this._currentDamageOriginPeerId = peerId;
			try
			{
				processor.ReceiveDamage(
					msg.DamageValue,
					(EntityAttributeID)msg.DamagedAttribute,
					source,
					msg.IgnoreResistance);

				if (Plugin.VerboseEnemySyncLogs)
				{
					int hpAfter = entity.Attributes.ContainsKey(EntityAttributeID.HEALTH)
						? entity.GetAttributeValue(EntityAttributeID.HEALTH)
						: -1;
					this._log.LogInfo($"[Host] Applied peer {peerId} damage to NetId {msg.NetId} ('{entity.name}'): dmg={msg.DamageValue}, HP {hpBefore}->{hpAfter}, active={entity.gameObject.activeInHierarchy}");
				}
			}
			catch (Exception ex)
			{
				this._log.LogWarning($"[Host] Failed applying client damage to NetId {msg.NetId}: {ex.Message}");
			}
			finally
			{
				this._currentDamageOriginPeerId = prevOrigin;
			}
		}

		private void HandleClientHurtFeedback(EntityHurtFeedbackMessage msg)
		{
			Entity entity = EntityNetId.ResolveEntity(msg.NetId);
			if (entity == null)
				return;

			if (msg.ResultingHealth != EntitySyncEntry.NoHealthValue)
				entity.SetAttributeValue(EntityAttributeID.HEALTH, msg.ResultingHealth);

			AIEntityDamageProcessor processor = entity.GetComponentInChildren<AIEntityDamageProcessor>(true);
			if (processor == null)
				return;

			try
			{
				switch (msg.Kind)
				{
					case EntityHurtFeedbackKind.Hurt:
						EntityDamageFeedback hurtFb = DamageFeedbackField?.GetValue(processor) as EntityDamageFeedback;
						hurtFb?.DisplayHurtFeedback(msg.DamageValue);
						break;

					case EntityHurtFeedbackKind.Immune:
						EntityDamageFeedback immuneFb = DamageFeedbackField?.GetValue(processor) as EntityDamageFeedback;
						immuneFb?.DisplayImmuneFeedback();
						break;

					case EntityHurtFeedbackKind.Invulnerable:
						EntityFeedbackOnInvulnerableDamage invFb = InvulnerableFeedbackField?.GetValue(processor) as EntityFeedbackOnInvulnerableDamage;
						invFb?.TriggerDamageFeedback();
						break;
				}
			}
			catch { }
		}

		private void HandleHostApplyFoam(ApplyFoamMessage msg)
		{
			Entity entity = EntityNetId.ResolveEntity(msg.NetId);
			if (entity == null)
				return;

			AIEntityController ai = entity.GetComponent<AIEntityController>();
			ai?.ApplyFoam(msg.Duration);
		}

		private void HandleHostApplyPacify(ApplyPacifyMessage msg)
		{
			Entity entity = EntityNetId.ResolveEntity(msg.NetId);
			if (entity == null)
				return;

			Attribute pacified = entity.GetAttribute(EntityAttributeID.PACIFIED);
			if (pacified == null)
				return;

			string modId = "CoopPacify_" + Guid.NewGuid().ToString("N");
			pacified.AddAdditiveModifier(modId, 1, Attribute.RatioHandling.KeepRatio, Attribute.AttributeMethod.HIGHEST_VALUE);
			entity.Graphics?.TogglePacifyParticles(true);

			if (Singleton<CoroutineManager>.HasInstance())
				Singleton<CoroutineManager>.Instance.StartCoroutine(RemovePacifyAfter(entity, Mathf.Max(0.5f, msg.Duration), modId));
			else
				this.StartCoroutine(RemovePacifyAfter(entity, Mathf.Max(0.5f, msg.Duration), modId));
		}

		private static IEnumerator RemovePacifyAfter(Entity entity, float duration, string modId)
		{
			yield return new WaitForSeconds(duration);
			if (entity == null)
				yield break;

			Attribute pacified = entity.GetAttribute(EntityAttributeID.PACIFIED);
			pacified?.RemoveAdditiveModifier(modId, Attribute.RatioHandling.KeepRatio);
			if (pacified == null || pacified.Value <= 0)
				entity.Graphics?.TogglePacifyParticles(false);
		}

		private void HandleClientRemotePlayerDamaged(RemotePlayerDamagedMessage msg)
		{
			NetworkManager net = this._subscribedNetworkManager;
			if (net != null && msg.TargetPeerId > 0 && msg.TargetPeerId != net.LocalPeerId)
				return;

			PlayerController localPlayer = Singleton<PlayerController>.HasInstance() ? Singleton<PlayerController>.Instance : null;
			if (localPlayer == null || localPlayer.DamageProcessor == null || localPlayer.IsDead)
				return;

			Entity damagingEntity = msg.SourceEntityNetId > 0
				? EntityNetId.ResolveEntity(msg.SourceEntityNetId)
				: null;

			DamageSource source = new DamageSource(msg.DamageSourceName ?? string.Empty)
			{
				DamageParameters = new DamageParameters
				{
					DamagingEntity = damagingEntity,
					DamageType = (DamageType)msg.DamageType,
					DamageKnockbackDirection = new Vector2(msg.KnockbackDirX, msg.KnockbackDirY),
					DamageKnockbackIntensity = msg.KnockbackIntensity,
					DamageFreezeDuration = msg.FreezeDuration,
					DamagePoint = new Vector2(msg.DamagePointX, msg.DamagePointY)
				}
			};

			IsApplyingRemoteDamage = true;
			try
			{
				localPlayer.DamageProcessor.ReceiveDamage(
					msg.DamageValue,
					(EntityAttributeID)msg.DamagedAttribute,
					source,
					msg.IgnoreResistance);

				if (damagingEntity != null &&
					localPlayer.Entity != null &&
					localPlayer.Entity.GetAttributeValue(EntityAttributeID.PLAGUEBEARER) > 0)
				{
					this.SendClientPacifyToHost(damagingEntity, 3f);
				}
			}
			catch (Exception ex)
			{
				this._log.LogWarning($"[Client] Failed applying monster damage: {ex.Message}");
			}
			finally
			{
				IsApplyingRemoteDamage = false;
			}
		}

		public static bool AreAllDiversDead()
		{
			PlayerController localPlayer = Singleton<PlayerController>.HasInstance() ? Singleton<PlayerController>.Instance : null;
			if (localPlayer != null && !localPlayer.IsDead)
				return false;

			if (DiveSyncManager.Instance != null)
			{
				foreach (RemoteDiverController remote in DiveSyncManager.Instance.GetAllRemoteDivers())
				{
					if (remote != null && remote.IsAlive)
						return false;
				}
			}

			return true;
		}

		public static Transform FindNearestLivingDiver(Vector3 origin)
		{
			Transform best = null;
			float bestSqr = float.MaxValue;

			PlayerController localPlayer = Singleton<PlayerController>.HasInstance() ? Singleton<PlayerController>.Instance : null;
			if (localPlayer != null && !localPlayer.IsDead)
			{
				best = localPlayer.transform;
				bestSqr = ((Vector2)localPlayer.transform.position - (Vector2)origin).sqrMagnitude;
			}

			if (DiveSyncManager.Instance != null)
			{
				foreach (RemoteDiverController remote in DiveSyncManager.Instance.GetAllRemoteDivers())
				{
					if (remote == null || !remote.IsAlive)
						continue;

					float sqr = ((Vector2)remote.transform.position - (Vector2)origin).sqrMagnitude;
					if (sqr < bestSqr)
					{
						bestSqr = sqr;
						best = remote.transform;
					}
				}
			}

			return best;
		}

		public static float GetSqrDistanceToNearestLivingDiver(Vector2 origin)
		{
			float bestSqr = float.MaxValue;

			PlayerController localPlayer = Singleton<PlayerController>.HasInstance() ? Singleton<PlayerController>.Instance : null;
			if (localPlayer != null && !localPlayer.IsDead)
			{
				bestSqr = ((Vector2)localPlayer.transform.position - origin).sqrMagnitude;
			}

			if (DiveSyncManager.Instance != null)
			{
				foreach (RemoteDiverController remote in DiveSyncManager.Instance.GetAllRemoteDivers())
				{
					if (remote == null || !remote.IsAlive)
						continue;

					float sqr = ((Vector2)remote.transform.position - origin).sqrMagnitude;
					if (sqr < bestSqr)
						bestSqr = sqr;
				}
			}

			return bestSqr;
		}

		private void OnDestroy()
		{
			if (this._subscribedNetworkManager != null)
				this._subscribedNetworkManager.MessageReceived -= this.OnMessageReceived;

			if (Instance == this)
				Instance = null;
		}
	}
}