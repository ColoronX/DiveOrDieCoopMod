using System;
using System.Collections.Generic;
using System.Reflection;
using DiveOrDieCoop.Diving;
using DRS.Patterns;
using ED.Diving;
using HarmonyLib;
using UnityEngine;
using UnityEngine.SceneManagement;

namespace DiveOrDieCoop.Patches
{
	[HarmonyPatch]
	public static class RosterEnemySyncPatches
	{
		private static readonly FieldInfo ControllerField = AccessTools.Field(typeof(AIEntityControllerState), "_controller");

		// BeaconJellyfish
		private static readonly FieldInfo BeaconAimedLightField = AccessTools.Field(typeof(BeaconJellyfishChasingState), "_aimedLight");

		// BoonFish / Parasite
		private static readonly FieldInfo BoonFishTargetField = AccessTools.Field(typeof(BoonFishFleeState), "_fleeingFromTarget");
		private static readonly MethodInfo BoonFishFindDirMethod = AccessTools.Method(typeof(BoonFishFleeState), "FindDirectionToFlee");
		private static readonly FieldInfo ParasiteTargetField = AccessTools.Field(typeof(ParasiteFleeState), "_fleeingFromTarget");

		// Locust
		private static readonly FieldInfo LocustHitTargetField = AccessTools.Field(typeof(LocustJumpingState), "_hasHitTarget");
		private static readonly FieldInfo LocustDamageField = AccessTools.Field(typeof(LocustJumpingState), "_damage");
		private static readonly FieldInfo LocustFreezeField = AccessTools.Field(typeof(LocustJumpingState), "_damageFreezeDuration");
		private static readonly FieldInfo LocustKnockbackField = AccessTools.Field(typeof(LocustJumpingState), "_damageKnockback");

		// Sunless
		private static readonly FieldInfo SunlessBlackBoxField = AccessTools.Field(typeof(SunlessRoamState), "_blackBoxTransform");
		private static readonly FieldInfo SunlessAggroDistField = AccessTools.Field(typeof(SunlessRoamState), "_aggroDistanceFromBlackBox");
		private static readonly FieldInfo SunlessForceDriftingField = AccessTools.Field(typeof(SunlessChasingState), "_forceDrifting");
		private static readonly FieldInfo SunlessDriftingTimeField = AccessTools.Field(typeof(SunlessChasingState), "_driftingTime");
		private static readonly FieldInfo SunlessDamageField = AccessTools.Field(typeof(SunlessChasingState), "_damage");
		private static readonly FieldInfo SunlessDamageSourceField = AccessTools.Field(typeof(SunlessChasingState), "_damageSource");
		private static readonly MethodInfo SunlessStartDriftingMethod = AccessTools.Method(typeof(SunlessChasingState), "StartDrifting");

		// Despair
		private static readonly FieldInfo DespairAggroRangeField = AccessTools.Field(typeof(DespairIdleState), "_aggroRange");
		private static readonly FieldInfo DespairDamageRangeField = AccessTools.Field(typeof(DespairIdleState), "_damageRange");
		private static readonly FieldInfo DespairDamageIntervalField = AccessTools.Field(typeof(DespairIdleState), "_damageInterval");
		private static readonly FieldInfo DespairHealthDmgField = AccessTools.Field(typeof(DespairIdleState), "_healthDamagePerInterval");
		private static readonly FieldInfo DespairSanityDmgField = AccessTools.Field(typeof(DespairIdleState), "_sanityDamagePerInterval");
		private static readonly FieldInfo DespairScreamingField = AccessTools.Field(typeof(DespairIdleState), "_screaming");
		private static readonly FieldInfo DespairAggroTimeField = AccessTools.Field(typeof(DespairIdleState), "_aggroTime");
		private static readonly FieldInfo DespairDamageSourceField = AccessTools.Field(typeof(DespairIdleState), "_damageSource");

		// RainPsalmist
		private static readonly FieldInfo PsalmistDamageIntervalField = AccessTools.Field(typeof(RainPsalmistIdleState), "_damageInterval");
		private static readonly FieldInfo PsalmistDamageTimerField = AccessTools.Field(typeof(RainPsalmistIdleState), "_damageTimer");
		private static readonly FieldInfo PsalmistDamageSourceField = AccessTools.Field(typeof(RainPsalmistIdleState), "_damageSource");

		// Stalker
		private static readonly FieldInfo StalkerCloseRangeField = AccessTools.Field(typeof(StalkerRoamingState), "_closeRangeDetection");

		// Sunless & BlackBox extended reflection caches
		private static readonly FieldInfo SunlessLinkedBoxField = AccessTools.Field(typeof(SunlessController), "_linkedBlackBox");
		private static readonly FieldInfo SunlessFadeoutDurationField = AccessTools.Field(typeof(SunlessController), "_fadeoutDuration");
		private static readonly FieldInfo SunlessDyingAlphaField = AccessTools.Field(typeof(SunlessController), "_dyingAlphaThreshold");
		private static readonly FieldInfo SunlessControllerDeathSfxField = AccessTools.Field(typeof(SunlessController), "_deathSfx");
		private static readonly FieldInfo SunlessChaseTargetField = AccessTools.Field(typeof(SunlessChasingState), "_target");
		private static readonly FieldInfo SunlessDamageTriggerGoField = AccessTools.Field(typeof(SunlessChasingState), "_damageTriggerGo");
		private static readonly FieldInfo CollectibleCollectedField = AccessTools.Field(typeof(CollectibleObject), "_collected");

		// Per-Despair-per-peer scream damage timers on Host
		private static readonly Dictionary<long, float> DespairScreamTimers = new Dictionary<long, float>();

		// Per-dive BlackBox & Sunless sync state
		private static readonly HashSet<int> DyingSunlessIds = new HashSet<int>();
		private static readonly List<KeyValuePair<Vector2, string>> CollectedBlackBoxes = new List<KeyValuePair<Vector2, string>>();
		private static readonly HashSet<string> ClaimedBlackBoxUniqueIds = new HashSet<string>(StringComparer.Ordinal);
		private static bool _capturingBlackBoxLoot;
		private static string _capturedBlackBoxItemId;

		static RosterEnemySyncPatches()
		{
			SceneManager.sceneLoaded += (scene, mode) =>
			{
				if (mode == LoadSceneMode.Single)
				{
					DespairScreamTimers.Clear();
					DyingSunlessIds.Clear();
					CollectedBlackBoxes.Clear();
					ClaimedBlackBoxUniqueIds.Clear();
					_capturingBlackBoxLoot = false;
					_capturedBlackBoxItemId = null;
				}
				else if (mode == LoadSceneMode.Additive && CollectedBlackBoxes.Count > 0)
				{
					for (int i = 0; i < CollectedBlackBoxes.Count; i++)
						ApplyCollectedBlackBoxAt(CollectedBlackBoxes[i].Key);
				}
			};
		}

		// -----------------------------------------------------------------
		// 1. BeaconJellyfish: aim spotlight toward nearest living diver
		// -----------------------------------------------------------------

		[HarmonyPatch(typeof(BeaconJellyfishChasingState), nameof(BeaconJellyfishChasingState.UpdateState))]
		[HarmonyPostfix]
		private static void BeaconJellyfish_Update_Postfix(BeaconJellyfishChasingState __instance)
		{
			if (!EnemyCoopSyncPatches.IsMultiplayerHost())
				return;

			Component aimedLight = BeaconAimedLightField?.GetValue(__instance) as Component;
			if (aimedLight == null)
				return;

			AIEntityController ctrl = ControllerField?.GetValue(__instance) as AIEntityController;
			Transform target = (ctrl?.EntityDetection?.Entities != null && ctrl.EntityDetection.Entities.Count > 0)
				? ctrl.EntityDetection.Entities[0]
				: CombatSyncManager.FindNearestLivingDiver(aimedLight.transform.position);

			if (target != null)
				aimedLight.transform.up = (target.position - aimedLight.transform.position).normalized;
		}

		// -----------------------------------------------------------------
		// 2. BoonFish & Parasite: flee from the nearest/triggering diver
		// -----------------------------------------------------------------

		[HarmonyPatch(typeof(BoonFishFleeState), nameof(BoonFishFleeState.EnterState))]
		[HarmonyPostfix]
		private static void BoonFish_EnterFlee_Postfix(BoonFishFleeState __instance, bool __result)
		{
			if (!__result || !EnemyCoopSyncPatches.IsMultiplayerHost())
				return;

			AIEntityController ctrl = ControllerField?.GetValue(__instance) as AIEntityController;
			Transform target = (ctrl?.EntityDetection?.Entities != null && ctrl.EntityDetection.Entities.Count > 0)
				? ctrl.EntityDetection.Entities[0]
				: CombatSyncManager.FindNearestLivingDiver(__instance.transform.position);

			if (target != null && target != (BoonFishTargetField?.GetValue(__instance) as Transform))
			{
				BoonFishTargetField?.SetValue(__instance, target);
				BoonFishFindDirMethod?.Invoke(__instance, null);
			}
		}

		[HarmonyPatch(typeof(ParasiteFleeState), nameof(ParasiteFleeState.EnterState))]
		[HarmonyPostfix]
		private static void Parasite_EnterFlee_Postfix(ParasiteFleeState __instance, bool __result)
		{
			if (!__result || !EnemyCoopSyncPatches.IsMultiplayerHost())
				return;

			AIEntityController ctrl = ControllerField?.GetValue(__instance) as AIEntityController;
			Transform target = (ctrl?.EntityDetection?.Entities != null && ctrl.EntityDetection.Entities.Count > 0)
				? ctrl.EntityDetection.Entities[0]
				: CombatSyncManager.FindNearestLivingDiver(__instance.transform.position);

			if (target != null)
				ParasiteTargetField?.SetValue(__instance, target);
		}

		// -----------------------------------------------------------------
		// 3. Locust: route jump impact damage to RemoteDiver instead of Host
		// -----------------------------------------------------------------

		[HarmonyPatch(typeof(LocustJumpingState), nameof(LocustJumpingState.OnAttackTriggerEnter))]
		[HarmonyPrefix]
		private static bool Locust_OnAttackTriggerEnter_Prefix(LocustJumpingState __instance, Transform target)
		{
			if (!EnemyCoopSyncPatches.IsMultiplayerHost() || target == null)
				return true;

			RemoteDiverController remote = target.GetComponent<RemoteDiverController>() ?? target.GetComponentInParent<RemoteDiverController>();
			if (remote == null)
				return true;

			bool hasHit = (bool)(LocustHitTargetField?.GetValue(__instance) ?? false);
			if (!hasHit && remote.IsAlive)
			{
				AIEntityController ctrl = ControllerField?.GetValue(__instance) as AIEntityController;
				int dmg = (int)(LocustDamageField?.GetValue(__instance) ?? 10);
				float freeze = (float)(LocustFreezeField?.GetValue(__instance) ?? 0.2f);
				float kb = (float)(LocustKnockbackField?.GetValue(__instance) ?? 100f);

				DamageSource src = new DamageSource("locust")
				{
					DamageParameters = new DamageParameters
					{
						DamagingEntity = ctrl?.Entity,
						DamageType = DamageType.BLUNT,
						DamageFreezeDuration = freeze,
						DamageKnockbackDirection = target.position - (ctrl != null ? ctrl.transform.position : __instance.transform.position),
						DamageKnockbackIntensity = kb,
						DamagePoint = ctrl != null ? ctrl.transform.position : __instance.transform.position
					}
				};

				remote.ReceiveDamage(dmg, EntityAttributeID.HEALTH, src);
			}

			LocustHitTargetField?.SetValue(__instance, true);
			return false;
		}

		// -----------------------------------------------------------------
		// 4. Sunless: aggro & damage RemoteDivers near BlackBox
		// -----------------------------------------------------------------

		[HarmonyPatch(typeof(SunlessRoamState), nameof(SunlessRoamState.UpdateState))]
		[HarmonyPostfix]
		private static void SunlessRoam_Update_Postfix(SunlessRoamState __instance)
		{
			if (!EnemyCoopSyncPatches.IsMultiplayerHost())
				return;

			AIEntityController ctrl = ControllerField?.GetValue(__instance) as AIEntityController;
			if (ctrl == null || ctrl.CurrentState != AIEntityControllerStateType.ROAM)
				return;

			List<Transform> detected = ctrl.EntityDetection?.Entities;
			if (detected == null || detected.Count == 0)
				return;

			Transform blackBox = SunlessBlackBoxField?.GetValue(__instance) as Transform;
			float aggroDist = (float)(SunlessAggroDistField?.GetValue(__instance) ?? 40f);
			float aggroDistSqr = aggroDist * aggroDist;

			for (int i = 0; i < detected.Count; i++)
			{
				if (detected[i] == null)
					continue;

				RemoteDiverController remote = detected[i].GetComponentInParent<RemoteDiverController>();
				if (remote == null || !remote.IsAlive)
					continue;

				if (blackBox == null || Vector2.SqrMagnitude((Vector2)remote.transform.position - (Vector2)blackBox.position) < aggroDistSqr)
				{
					ctrl.ChangeState(AIEntityControllerStateType.CHASE);
					return;
				}
			}
		}

		[HarmonyPatch(typeof(DivingOrchestrator), "SceneLoadedAndInitialized")]
		[HarmonyPriority(Priority.High)]
		[HarmonyPrefix]
		private static void DivingOrchestrator_SunlessInit_Prefix()
		{
			if (EnemyCoopSyncPatches.IsMultiplayerHost())
			{
				foreach (SunlessController sunless in UnityEngine.Object.FindObjectsByType<SunlessController>(FindObjectsInactive.Include, FindObjectsSortMode.None))
				{
					if (sunless == null)
						continue;

					Entity entity = sunless.Entity ?? sunless.GetComponent<Entity>();
					if (entity != null && EntityNetId.GetNetId(entity) <= 0)
						WorldSyncManager.Instance?.OnLocalEntityRegistered(entity);
				}
			}
			else if (EnemyCoopSyncPatches.IsMultiplayerClient())
			{
				foreach (SunlessController sunless in UnityEngine.Object.FindObjectsByType<SunlessController>(FindObjectsInactive.Include, FindObjectsSortMode.None))
				{
					if (sunless != null)
						DisableSunlessDamageTrigger(sunless);
				}
			}
		}

		[HarmonyPatch(typeof(SunlessController), nameof(SunlessController.Initialize))]
		[HarmonyPostfix]
		private static void SunlessController_Initialize_Postfix(SunlessController __instance, Entity entity)
		{
			if (__instance == null)
				return;

			CollectibleBlackBox linkedBox = SunlessLinkedBoxField?.GetValue(__instance) as CollectibleBlackBox;
			if (linkedBox != null && linkedBox.IsCollected)
			{
				KillSunlessImmediately(__instance);
				return;
			}

			if (EnemyCoopSyncPatches.IsMultiplayerHost())
			{
				Entity e = entity ?? __instance.Entity ?? __instance.GetComponent<Entity>();
				if (e != null && EntityNetId.GetNetId(e) <= 0)
					WorldSyncManager.Instance?.OnLocalEntityRegistered(e);
			}
			else if (EnemyCoopSyncPatches.IsMultiplayerClient())
			{
				DisableSunlessDamageTrigger(__instance);
				RemoteEntityController remote = __instance.GetComponent<RemoteEntityController>();
				remote?.EnforceClientSimulationSuppressed();
			}
		}

		[HarmonyPatch(typeof(SunlessChasingState), nameof(SunlessChasingState.UpdateState))]
		[HarmonyPrefix]
		private static void SunlessChase_Update_Prefix(SunlessChasingState __instance, out bool __state)
		{
			__state = false;
			if (!EnemyCoopSyncPatches.IsMultiplayerHost() || EnemyCoopSyncPatches.ChasingRemoteDiver)
				return;

			Transform target = SunlessChaseTargetField?.GetValue(__instance) as Transform;
			RemoteDiverController remoteTarget = target != null ? target.GetComponentInParent<RemoteDiverController>() : null;
			bool shouldSuppressHostSafeZone = remoteTarget != null && remoteTarget.IsAlive;

			if (!shouldSuppressHostSafeZone)
			{
				Transform nearest = CombatSyncManager.FindNearestLivingDiver(__instance.transform.position);
				if (nearest != null && nearest.GetComponentInParent<RemoteDiverController>() != null)
					shouldSuppressHostSafeZone = true;
			}

			if (shouldSuppressHostSafeZone)
			{
				EnemyCoopSyncPatches.ChasingRemoteDiver = true;
				EnemyCoopSyncPatches.PretendLocalAlive = true;
				__state = true;
			}
		}

		[HarmonyPatch(typeof(SunlessChasingState), nameof(SunlessChasingState.UpdateState))]
		[HarmonyFinalizer]
		private static Exception SunlessChase_Update_Finalizer(bool __state, Exception __exception)
		{
			if (__state)
			{
				EnemyCoopSyncPatches.ChasingRemoteDiver = false;
				EnemyCoopSyncPatches.PretendLocalAlive = false;
			}
			return __exception;
		}

		[HarmonyPatch(typeof(SunlessController), "LinkedBoxHasBeenCollected")]
		[HarmonyPrefix]
		private static bool SunlessController_LinkedBoxCollected_Prefix(SunlessController __instance)
		{
			if (__instance == null)
				return false;

			DiveOrDieCoop.Networking.NetworkManager net = DiveOrDieCoop.Networking.NetworkManager.Instance;
			if (net == null || !net.IsConnected)
				return true;

			StartSafeSunlessDeath(__instance);
			return false;
		}

		[HarmonyPatch(typeof(SunlessDeathState), nameof(SunlessDeathState.EnterState))]
		[HarmonyPrefix]
		private static bool SunlessDeathState_EnterState_Prefix(SunlessDeathState __instance, ref bool __result)
		{
			if (__instance == null)
				return true;

			AIEntityController ctrl = ControllerField?.GetValue(__instance) as AIEntityController;
			Entity entity = ctrl?.Entity ?? __instance.GetComponent<Entity>() ?? __instance.GetComponentInParent<Entity>();

			if (EnemyCoopSyncPatches.IsMultiplayerHost() && entity != null)
				WorldSyncManager.Instance?.OnHostEntityDied(entity, "BlackBoxCollected");

			DiveOrDieCoop.Networking.NetworkManager net = DiveOrDieCoop.Networking.NetworkManager.Instance;
			if (net != null && net.IsConnected && !IsViewerNear(__instance.transform.position))
			{
				UnityEngine.Object.Destroy(__instance.gameObject);
				__result = true;
				return false;
			}

			return true;
		}

		[HarmonyPatch(typeof(CollectibleBlackBox), "OnTriggerEnter2D")]
		[HarmonyPatch(typeof(CollectibleBlackBox), "OnTriggerStay2D")]
		[HarmonyPrefix]
		private static bool CollectibleBlackBox_OnTrigger_Prefix(Collider2D collision)
		{
			if (collision == null || !Singleton<PlayerController>.HasInstance() || Singleton<PlayerController>.Instance == null)
				return false;

			return collision.GetComponentInParent<PlayerController>() == Singleton<PlayerController>.Instance;
		}

		[HarmonyPatch(typeof(CollectibleBlackBox), "OnTriggerExit2D")]
		[HarmonyPrefix]
		private static bool CollectibleBlackBox_OnTriggerExit_Prefix(Collider2D other)
		{
			if (other == null || !Singleton<PlayerController>.HasInstance() || Singleton<PlayerController>.Instance == null)
				return false;

			return other.GetComponentInParent<PlayerController>() == Singleton<PlayerController>.Instance;
		}

		[HarmonyPatch(typeof(CollectibleBlackBox), nameof(CollectibleBlackBox.TryCollectItem))]
		[HarmonyPrefix]
		private static void CollectibleBlackBox_TryCollect_Prefix(CollectibleBlackBox __instance, out bool __state)
		{
			__state = __instance != null && !__instance.IsCollected;
			if (__state)
			{
				_capturingBlackBoxLoot = true;
				_capturedBlackBoxItemId = null;
			}
		}

		[HarmonyPatch(typeof(CollectibleBlackBox), nameof(CollectibleBlackBox.TryCollectItem))]
		[HarmonyPostfix]
		private static void CollectibleBlackBox_TryCollect_Postfix(CollectibleBlackBox __instance, bool __state)
		{
			if (!__state || __instance == null || !__instance.IsCollected)
				return;

			string rolledItemId = _capturedBlackBoxItemId ?? string.Empty;
			Vector2 pos = __instance.transform.position;
			RecordCollectedBlackBox(pos, rolledItemId);

			DiveOrDieCoop.Networking.NetworkManager net = DiveOrDieCoop.Networking.NetworkManager.Instance;
			if (net == null || !net.IsConnected)
				return;

			var msg = new DiveOrDieCoop.Networking.Protocol.DiveStateSyncMessage
			{
				Action = DiveOrDieCoop.Networking.Protocol.DiveStateAction.CollectBlackBox,
				StringArg = rolledItemId,
				PosX = pos.x,
				PosY = pos.y
			};

			if (net.IsHost)
				net.Broadcast(msg.ToNetMessage(), reliable: true);
			else
				net.SendToHost(msg.ToNetMessage(), reliable: true);
		}

		[HarmonyPatch(typeof(CollectibleBlackBox), nameof(CollectibleBlackBox.TryCollectItem))]
		[HarmonyFinalizer]
		private static Exception CollectibleBlackBox_TryCollect_Finalizer(Exception __exception)
		{
			_capturingBlackBoxLoot = false;
			_capturedBlackBoxItemId = null;
			return __exception;
		}

		internal static void OnBlackBoxItemAdded(Item item)
		{
			if (_capturingBlackBoxLoot && item?.Data != null)
				_capturedBlackBoxItemId = item.Data.Id;
		}

		[HarmonyPatch(typeof(CampState), nameof(CampState.HasUniqueItemBeenObtainedBefore), new[] { typeof(string) })]
		[HarmonyPostfix]
		private static void CampState_HasUniqueItem_BlackBoxDedup_Postfix([HarmonyArgument(0)] string id, ref bool __result)
		{
			if (_capturingBlackBoxLoot && !__result && !string.IsNullOrEmpty(id) && ClaimedBlackBoxUniqueIds.Contains(id))
				__result = true;
		}

		public static void SendCollectedBlackBoxesToPeer(int peerId)
		{
			DiveOrDieCoop.Networking.NetworkManager net = DiveOrDieCoop.Networking.NetworkManager.Instance;
			if (net == null || !net.IsHost || CollectedBlackBoxes.Count == 0)
				return;

			for (int i = 0; i < CollectedBlackBoxes.Count; i++)
			{
				Vector2 pos = CollectedBlackBoxes[i].Key;
				string itemId = CollectedBlackBoxes[i].Value;
				net.SendToPeer(peerId, new DiveOrDieCoop.Networking.Protocol.DiveStateSyncMessage
				{
					Action = DiveOrDieCoop.Networking.Protocol.DiveStateAction.CollectBlackBox,
					StringArg = itemId ?? string.Empty,
					PosX = pos.x,
					PosY = pos.y
				}.ToNetMessage(), reliable: true);
			}
		}

		public static void HandleRemoteBlackBoxCollected(Vector2 pos, string rolledItemId)
		{
			RecordCollectedBlackBox(pos, rolledItemId);
			ApplyCollectedBlackBoxAt(pos);
		}

		private static void RecordCollectedBlackBox(Vector2 pos, string rolledItemId)
		{
			if (!string.IsNullOrEmpty(rolledItemId) &&
				rolledItemId != "BlackTear" &&
				rolledItemId != "BlackOrb" &&
				rolledItemId != "BlackFlower")
			{
				ClaimedBlackBoxUniqueIds.Add(rolledItemId);
			}

			for (int i = 0; i < CollectedBlackBoxes.Count; i++)
			{
				if ((CollectedBlackBoxes[i].Key - pos).sqrMagnitude < 0.25f)
					return;
			}

			CollectedBlackBoxes.Add(new KeyValuePair<Vector2, string>(pos, rolledItemId ?? string.Empty));
		}

		private static void ApplyCollectedBlackBoxAt(Vector2 pos)
		{
			CollectibleBlackBox best = null;
			float bestSqr = 5.0625f;

			foreach (CollectibleBlackBox box in UnityEngine.Object.FindObjectsByType<CollectibleBlackBox>(FindObjectsInactive.Include, FindObjectsSortMode.None))
			{
				if (box == null)
					continue;

				float sqr = ((Vector2)box.transform.position - pos).sqrMagnitude;
				if (sqr < bestSqr)
				{
					bestSqr = sqr;
					best = box;
				}
			}

			if (best == null)
				return;

			if (!best.IsCollected)
			{
				if (best.gameObject.activeInHierarchy)
				{
					try { best.DisableCollection(); }
					catch { ForceHideBlackBox(best); }
				}
				else
				{
					ForceHideBlackBox(best);
				}
			}

			NotifyLinkedSunlessBlackBoxCollected(best);
		}

		private static void ForceHideBlackBox(CollectibleBlackBox box)
		{
			if (box == null)
				return;

			CollectibleCollectedField?.SetValue(box, true);
			if (box.proximityFeedback != null)
				box.proximityFeedback.SetActive(false);

			if (Singleton<DivingInteractionManager>.HasInstance())
				Singleton<DivingInteractionManager>.Instance.RemoveInteractable(box);

			foreach (Collider2D col in box.GetComponentsInChildren<Collider2D>(true))
			{
				if (col != null)
					col.enabled = false;
			}

			foreach (SpriteRenderer sr in box.GetComponentsInChildren<SpriteRenderer>(true))
			{
				if (sr != null)
					sr.enabled = false;
			}
		}

		private static void NotifyLinkedSunlessBlackBoxCollected(CollectibleBlackBox box)
		{
			if (box == null)
				return;

			foreach (SunlessController sunless in UnityEngine.Object.FindObjectsByType<SunlessController>(FindObjectsInactive.Include, FindObjectsSortMode.None))
			{
				if (sunless == null)
					continue;

				CollectibleBlackBox linked = SunlessLinkedBoxField?.GetValue(sunless) as CollectibleBlackBox;
				if (linked == box)
					StartSafeSunlessDeath(sunless);
			}
		}

		private static void StartSafeSunlessDeath(SunlessController sunless)
		{
			if (sunless == null || !DyingSunlessIds.Add(sunless.GetInstanceID()))
				return;

			if (!sunless.gameObject.activeInHierarchy || sunless.Entity == null || sunless.Entity.Graphics == null)
			{
				KillSunlessImmediately(sunless);
				return;
			}

			if (Singleton<DRS.Coroutines.CoroutineManager>.HasInstance())
				Singleton<DRS.Coroutines.CoroutineManager>.Instance.StartCoroutine(SafeSunlessFadeoutAndDie(sunless));
			else
				KillSunlessImmediately(sunless);
		}

		private static void KillSunlessImmediately(SunlessController sunless)
		{
			if (sunless == null)
				return;

			DyingSunlessIds.Add(sunless.GetInstanceID());
			Entity entity = sunless.Entity ?? sunless.GetComponent<Entity>();
			if (EnemyCoopSyncPatches.IsMultiplayerHost() && entity != null)
				WorldSyncManager.Instance?.OnHostEntityDied(entity, "BlackBoxCollected");

			UnityEngine.Object.Destroy(sunless.gameObject);
		}

		private static System.Collections.IEnumerator SafeSunlessFadeoutAndDie(SunlessController sunless)
		{
			float duration = Mathf.Max(0.01f, (float)(SunlessFadeoutDurationField?.GetValue(sunless) ?? 2f));
			float dyingAlpha = (float)(SunlessDyingAlphaField?.GetValue(sunless) ?? 0.2f);
			bool nearViewer = IsViewerNear(sunless.transform.position);

			if (nearViewer)
			{
				if (SunlessControllerDeathSfxField != null)
				{
					FMODUnity.EventReference sfx = (FMODUnity.EventReference)SunlessControllerDeathSfxField.GetValue(sunless);
					if (!sfx.IsNull)
					{
						FMOD.Studio.EventInstance inst = FMODUnity.RuntimeManager.CreateInstance(sfx);
						inst.start();
						inst.release();
					}
				}

				UnityEngine.Object.FindAnyObjectByType<CameraShaker>()?.SetShakeFor("SunlessDeath", 0.6f, 1f, 2, 2f);
			}

			object skeleton = null;
			PropertyInfo alphaProp = null;
			FieldInfo alphaField = null;

			try
			{
				Type skelAnimType = Type.GetType("Spine.Unity.SkeletonAnimation, spine-unity")
					?? Type.GetType("Spine.Unity.SkeletonAnimation, Assembly-CSharp");
				Component skelAnim = skelAnimType != null ? sunless.Entity?.Graphics?.GetComponentInChildren(skelAnimType, true) : null;
				skeleton = skelAnim?.GetType().GetProperty("Skeleton")?.GetValue(skelAnim);
				if (skeleton != null)
				{
					alphaProp = skeleton.GetType().GetProperty("A");
					if (alphaProp == null)
						alphaField = skeleton.GetType().GetField("A") ?? skeleton.GetType().GetField("a");
				}
			}
			catch { }

			float elapsed = 0f;
			while (elapsed < duration)
			{
				if (sunless == null)
					yield break;

				elapsed += GameFlowManager.DeltaTime;
				float alpha = Mathf.Lerp(1f, dyingAlpha, Mathf.Clamp01(elapsed / duration));
				if (skeleton != null)
				{
					try
					{
						if (alphaProp != null)
							alphaProp.SetValue(skeleton, alpha);
						else if (alphaField != null)
							alphaField.SetValue(skeleton, alpha);
					}
					catch { }
				}
				yield return null;
			}

			if (sunless == null)
				yield break;

			Entity entity = sunless.Entity ?? sunless.GetComponent<Entity>();
			if (EnemyCoopSyncPatches.IsMultiplayerHost() && entity != null)
				WorldSyncManager.Instance?.OnHostEntityDied(entity, "BlackBoxCollected");

			if (sunless.CurrentState != AIEntityControllerStateType.DEATH)
				sunless.ForceChangeState(AIEntityControllerStateType.DEATH);

			if (sunless != null && sunless.CurrentState != AIEntityControllerStateType.DEATH)
				UnityEngine.Object.Destroy(sunless.gameObject);
		}

		private static void DisableSunlessDamageTrigger(SunlessController sunless)
		{
			SunlessChasingState chase = sunless.GetComponent<SunlessChasingState>()
				?? sunless.GetComponentInChildren<SunlessChasingState>(true);
			GameObject triggerGo = chase != null ? SunlessDamageTriggerGoField?.GetValue(chase) as GameObject : null;
			if (triggerGo != null && triggerGo.activeSelf)
				triggerGo.SetActive(false);
		}

		private static bool IsViewerNear(Vector2 worldPos, float maxDist = 45f)
		{
			Transform viewer = null;
			if (DiveTransitionManager.Instance != null &&
				DiveTransitionManager.Instance.IsSpectating &&
				DiveTransitionManager.Instance.ActiveSpectatorTarget != null)
			{
				viewer = DiveTransitionManager.Instance.ActiveSpectatorTarget;
			}
			else if (Singleton<PlayerController>.HasInstance() && Singleton<PlayerController>.Instance != null)
			{
				viewer = Singleton<PlayerController>.Instance.transform;
			}

			return viewer != null && ((Vector2)viewer.position - worldPos).sqrMagnitude <= maxDist * maxDist;
		}

		[HarmonyPatch(typeof(SunlessChasingState), nameof(SunlessChasingState.OnPlayerEnterTrigger))]
		[HarmonyPrefix]
		private static bool SunlessChase_OnPlayerEnterTrigger_Prefix(SunlessChasingState __instance, Collider2D collision)
		{
			if (EnemyCoopSyncPatches.IsMultiplayerClient())
				return false;

			if (!EnemyCoopSyncPatches.IsMultiplayerHost())
				return true;

			if (collision == null)
				return false;

			RemoteDiverController remote = collision.GetComponent<RemoteDiverController>() ?? collision.GetComponentInParent<RemoteDiverController>();
			if (remote == null)
			{
				PlayerController pc = collision.GetComponent<PlayerController>() ?? collision.GetComponentInParent<PlayerController>();
				return pc != null && pc == Singleton<PlayerController>.Instance && !pc.IsDead;
			}

			bool forceDrifting = (bool)(SunlessForceDriftingField?.GetValue(__instance) ?? false);
			if (!forceDrifting && remote.IsAlive)
			{
				float driftTime = (float)(SunlessDriftingTimeField?.GetValue(__instance) ?? 3f);
				int dmg = (int)(SunlessDamageField?.GetValue(__instance) ?? 30);
				IDamageSource dmgSrc = SunlessDamageSourceField?.GetValue(__instance) as IDamageSource ?? new DamageSource("sunless");

				SunlessStartDriftingMethod?.Invoke(__instance, new object[] { driftTime });
				remote.ReceiveDamage(dmg, EntityAttributeID.HEALTH, dmgSrc);
				remote.ReceiveDamage(dmg, EntityAttributeID.SANITY, dmgSrc);
				if (__instance.HitPlayerSoundEmitter != null)
					__instance.HitPlayerSoundEmitter.Play();
			}

			return false;
		}

		// -----------------------------------------------------------------
		// 5. Despair: stay aggroed & deal scream AoE damage to RemoteDivers
		// -----------------------------------------------------------------

		[HarmonyPatch(typeof(DespairIdleState), nameof(DespairIdleState.UpdateState))]
		[HarmonyPrefix]
		private static void DespairIdle_Update_Prefix(DespairIdleState __instance)
		{
			if (!EnemyCoopSyncPatches.IsMultiplayerHost() || DiveSyncManager.Instance == null)
				return;

			float aggroRange = (float)(DespairAggroRangeField?.GetValue(__instance) ?? 3.5f);
			float aggroSqr = aggroRange * aggroRange;
			Vector2 pos = __instance.transform.position;

			foreach (RemoteDiverController remote in DiveSyncManager.Instance.GetAllRemoteDivers())
			{
				if (remote == null || !remote.IsAlive)
					continue;

				if (((Vector2)remote.transform.position - pos).sqrMagnitude <= aggroSqr)
				{
					EnemyCoopSyncPatches.PretendLocalAlive = true;
					DespairAggroTimeField?.SetValue(__instance, Time.time);
					break;
				}
			}
		}

		[HarmonyPatch(typeof(DespairIdleState), nameof(DespairIdleState.UpdateState))]
		[HarmonyFinalizer]
		private static Exception DespairIdle_Update_Finalizer(Exception __exception)
		{
			EnemyCoopSyncPatches.PretendLocalAlive = false;
			return __exception;
		}

		[HarmonyPatch(typeof(DespairIdleState), nameof(DespairIdleState.UpdateState))]
		[HarmonyPostfix]
		private static void DespairIdle_Update_Postfix(DespairIdleState __instance)
		{
			if (!EnemyCoopSyncPatches.IsMultiplayerHost() || DiveSyncManager.Instance == null)
				return;

			bool screaming = (bool)(DespairScreamingField?.GetValue(__instance) ?? false);
			if (!screaming)
				return;

			AIEntityController ctrl = ControllerField?.GetValue(__instance) as AIEntityController;
			float dmgRange = (float)(DespairDamageRangeField?.GetValue(__instance) ?? 8f);
			float dmgRangeSqr = dmgRange * dmgRange;
			float dmgInterval = (float)(DespairDamageIntervalField?.GetValue(__instance) ?? 0.5f);
			int hpDmg = (int)(DespairHealthDmgField?.GetValue(__instance) ?? 1);
			int sanityDmg = (int)(DespairSanityDmgField?.GetValue(__instance) ?? 1);
			IDamageSource dmgSrc = DespairDamageSourceField?.GetValue(__instance) as IDamageSource ?? new DamageSource("despair");

			float timeScale = ctrl?.Entity != null
				? ctrl.Entity.GetAttributeValue(EntityAttributeID.ENTITY_TIME_SCALE) / 100f
				: 1f;
			float dt = GameFlowManager.DeltaTime * timeScale;
			int despairId = __instance.GetInstanceID();
			Vector2 pos = __instance.transform.position;

			foreach (RemoteDiverController remote in DiveSyncManager.Instance.GetAllRemoteDivers())
			{
				if (remote == null || !remote.IsAlive)
					continue;

				long key = ((long)despairId << 32) | (uint)remote.PeerId;
				if (((Vector2)remote.transform.position - pos).sqrMagnitude <= dmgRangeSqr)
				{
					DespairScreamTimers.TryGetValue(key, out float timer);
					timer += dt;
					if (timer >= dmgInterval)
					{
						timer = 0f;
						remote.ReceiveDamage(hpDmg, EntityAttributeID.HEALTH, dmgSrc);
						remote.ReceiveDamage(sanityDmg, EntityAttributeID.SANITY, dmgSrc);
					}
					DespairScreamTimers[key] = timer;
				}
				else
				{
					DespairScreamTimers.Remove(key);
				}
			}
		}

		// -----------------------------------------------------------------
		// 6. RainPsalmist: sanity tick applies to all living divers in range
		// -----------------------------------------------------------------

		[HarmonyPatch(typeof(RainPsalmistIdleState), nameof(RainPsalmistIdleState.UpdateState))]
		[HarmonyPrefix]
		private static bool RainPsalmistIdle_Update_Prefix(RainPsalmistIdleState __instance)
		{
			if (!EnemyCoopSyncPatches.IsMultiplayerHost())
				return true;

			AIEntityController ctrl = ControllerField?.GetValue(__instance) as AIEntityController;
			List<Transform> detected = ctrl?.EntityDetection?.Entities;
			if (detected == null || detected.Count == 0)
				return true;

			float interval = (float)(PsalmistDamageIntervalField?.GetValue(__instance) ?? 1f);
			float timer = (float)(PsalmistDamageTimerField?.GetValue(__instance) ?? 0f);
			if (timer < interval)
				return true;

			IDamageSource dmgSrc = PsalmistDamageSourceField?.GetValue(__instance) as IDamageSource ?? new DamageSource("rain psalmist");

			for (int i = 0; i < detected.Count; i++)
			{
				Transform t = detected[i];
				if (t == null) continue;

				RemoteDiverController remote = t.GetComponent<RemoteDiverController>() ?? t.GetComponentInParent<RemoteDiverController>();
				if (remote != null)
				{
					if (remote.IsAlive)
						remote.ReceiveDamage(1, EntityAttributeID.SANITY, dmgSrc);
					continue;
				}

				PlayerController localPlayer = t.GetComponent<PlayerController>() ?? t.GetComponentInParent<PlayerController>();
				if (localPlayer != null && !localPlayer.IsDead && localPlayer.DamageProcessor != null)
					localPlayer.DamageProcessor.ReceiveDamage(1, EntityAttributeID.SANITY, dmgSrc);
			}

			PsalmistDamageTimerField?.SetValue(__instance, 0f);
			return false;
		}

		// -----------------------------------------------------------------
		// 7. Stalker: aggro RemoteDivers in close range or with flashlight on
		// -----------------------------------------------------------------

		[HarmonyPatch(typeof(StalkerRoamingState), "CheckChaseConditions")]
		[HarmonyPostfix]
		private static void Stalker_CheckChaseConditions_Postfix(StalkerRoamingState __instance, ref bool __result)
		{
			if (__result || !EnemyCoopSyncPatches.IsMultiplayerHost())
				return;

			AIEntityController ctrl = ControllerField?.GetValue(__instance) as AIEntityController;
			if (ctrl == null || ctrl.Entity.GetAttributeValue(EntityAttributeID.PACIFIED) != 0)
				return;

			EntityDetectionBehaviour closeDet = StalkerCloseRangeField?.GetValue(__instance) as EntityDetectionBehaviour;
			if (closeDet?.Entities != null && closeDet.Entities.Count > 0)
			{
				for (int i = 0; i < closeDet.Entities.Count; i++)
				{
					RemoteDiverController remote = closeDet.Entities[i]?.GetComponentInParent<RemoteDiverController>();
					if (remote != null && remote.IsAlive)
					{
						__result = true;
						return;
					}
				}
			}

			List<Transform> detected = ctrl.EntityDetection?.Entities;
			if (detected != null)
			{
				for (int i = 0; i < detected.Count; i++)
				{
					RemoteDiverController remote = detected[i]?.GetComponentInParent<RemoteDiverController>();
					if (remote != null && remote.IsAlive && IsRemoteDiverLightOn(remote))
					{
						__result = true;
						return;
					}
				}
			}
		}

		private static bool IsRemoteDiverLightOn(RemoteDiverController remote)
		{
			foreach (Behaviour b in remote.GetComponentsInChildren<Behaviour>(true))
			{
				if (b != null && b.enabled && b.gameObject.activeInHierarchy && b.GetType().Name.Contains("Light"))
					return true;
			}
			return false;
		}
	}

	[HarmonyPatch]
	internal static class BlackBox_AddItemCapture_Patch
	{
		[HarmonyTargetMethods]
		private static IEnumerable<MethodBase> TargetMethods()
		{
			MethodInfo exact = AccessTools.Method(typeof(DivingInventoryUI), nameof(DivingInventoryUI.AddItem), new[] { typeof(Item) });
			if (exact != null)
			{
				yield return exact;
				yield break;
			}

			for (Type t = typeof(DivingInventoryUI); t != null && t != typeof(object); t = t.BaseType)
			{
				foreach (MethodInfo m in t.GetMethods(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly))
				{
					if (m.Name == nameof(DivingInventoryUI.AddItem))
					{
						ParameterInfo[] p = m.GetParameters();
						if (p.Length >= 1 && p[0].ParameterType == typeof(Item))
						{
							yield return m;
							yield break;
						}
					}
				}
			}
		}

		[HarmonyPostfix]
		private static void Postfix([HarmonyArgument(0)] Item item)
		{
			RosterEnemySyncPatches.OnBlackBoxItemAdded(item);
		}
	}
}