using System;
using System.Collections.Generic;
using System.Reflection;
using System.Runtime.CompilerServices;
using DiveOrDieCoop.Diving;
using DiveOrDieCoop.Networking;
using DiveOrDieCoop.Networking.Protocol;
using DRS.Patterns;
using DRS.Utility;
using ED.Diving;
using FMODUnity;
using HarmonyLib;
using UnityEngine;
using UnityEngine.SceneManagement;

namespace DiveOrDieCoop.Patches
{
	[HarmonyPatch]
	public static class EnemyCoopSyncPatches
	{
		private static readonly ConditionalWeakTable<EntitySpineGraphics, Entity> SpineEntityCache =
			new ConditionalWeakTable<EntitySpineGraphics, Entity>();

		// Reflection caches (avoids referencing spine-unity directly & speeds up hot paths)
		private static readonly FieldInfo SpawnerEntityTypeField = AccessTools.Field(typeof(EntitySpawner), "_entityType");
		private static readonly FieldInfo SpawnerBiomeField = AccessTools.Field(typeof(EntitySpawner), "_biomeForBlessing");

		private static readonly FieldInfo SpineSkeletonAnimField = AccessTools.Field(typeof(EntitySpineGraphics), "_skeletonAnimation");
		private static readonly FieldInfo SpineRendererField = AccessTools.Field(typeof(EntitySpineGraphics), "_skeletonRenderer");
		private static readonly FieldInfo SpineCullingTimerField = AccessTools.Field(typeof(EntitySpineGraphics), "_cullingCheckTimer");
		private static readonly FieldInfo SpineCullingIntervalField = AccessTools.Field(typeof(EntitySpineGraphics), "_cullingCheckInterval");
		private static MethodInfo _skeletonAnimUpdateMethod;

		private static readonly FieldInfo WakeComponentsField = AccessTools.Field(typeof(MonoBehaviourWakeTrigger), "_components");
		private static readonly FieldInfo WakeGameObjectsField = AccessTools.Field(typeof(MonoBehaviourWakeTrigger), "_gameObjects");
		private static readonly FieldInfo WakeRigidbodiesField = AccessTools.Field(typeof(MonoBehaviourWakeTrigger), "_rigidbodies2d");

		internal static readonly FieldInfo ChaseTargetField = AccessTools.Field(typeof(AIChaseState), "_chaseTarget");
		internal static readonly FieldInfo ChaseControllerField = AccessTools.Field(typeof(AIEntityControllerState), "_controller");
		private static readonly FieldInfo ChaseRemainingField = AccessTools.Field(typeof(AIChaseState), "_remainingChaseDuration");

		private static readonly FieldInfo SharkAttackTriggeredField = AccessTools.Field(typeof(FacelessSharkChasingState), "_attackTriggered");
		private static readonly FieldInfo SharkAttackPhaseField = AccessTools.Field(typeof(FacelessSharkChasingState), "_attackPhase");
		private static readonly FieldInfo SharkHitPlayerField = AccessTools.Field(typeof(FacelessSharkChasingState), "_hitPlayer");
		private static readonly FieldInfo SharkAttackDetectionField = AccessTools.Field(typeof(FacelessSharkChasingState), "_attackTriggerDetection");
		private static readonly FieldInfo SharkEnvMaskField = AccessTools.Field(typeof(FacelessSharkChasingState), "_environmentCollisionMask");
		private static readonly FieldInfo SharkKnockbackField = AccessTools.Field(typeof(FacelessSharkChasingState), "_knockbackIntensity");
		private static readonly FieldInfo SharkFreezeField = AccessTools.Field(typeof(FacelessSharkChasingState), "_freezeDuration");

		private static readonly FieldInfo DmgIgnoreField = AccessTools.Field(typeof(AIEntityDamageProcessor), "_ignoreDamage");
		private static readonly FieldInfo DmgValidTypesField = AccessTools.Field(typeof(AIEntityDamageProcessor), "_validDamageTypes");
		private static readonly FieldInfo DmgFeedbackField = AccessTools.Field(typeof(AIEntityDamageProcessor), "_entityDamageFeedback");
		private static readonly FieldInfo DmgInvulnFeedbackField = AccessTools.Field(typeof(AIEntityDamageProcessor), "_feedbackOnInvulnerableDamage");
		private static readonly FieldInfo DmgControllerField = AccessTools.Field(typeof(AIEntityDamageProcessor), "_damagedEntityController");

		private static readonly FieldInfo PacifyDurationField = AccessTools.Field(typeof(ProjectileEffect_Pacification), "_pacificationDuration");
		private static readonly FieldInfo StalkerRoamCloseRangeField = AccessTools.Field(typeof(StalkerRoamingState), "_closeRangeDetection");
		private static readonly FieldInfo StalkerChaseCloseRangeField = AccessTools.Field(typeof(StalkerChasingState), "_closeRangeDetection");
		private static readonly FieldInfo NeedleGunTimeScaleIdField = AccessTools.Field(typeof(UsableItem_NeedleGun), "_timeScaleId");

		// Host ref-counted WakeTriggers: wakeTriggerInstanceId -> set of detectorInstanceIds
		private static readonly Dictionary<int, HashSet<int>> WakeRefCounts = new Dictionary<int, HashSet<int>>();
		private static readonly Dictionary<int, WakeTrigger> WakeTriggersById = new Dictionary<int, WakeTrigger>();

		// Host per-shark-per-peer aura timers
		private static readonly Dictionary<long, float> SharkAuraTimers = new Dictionary<long, float>();

		// Scoped flags during multi-diver chase/aggro evaluation
		internal static bool ChasingRemoteDiver;
		internal static bool PretendLocalAlive;

		static EnemyCoopSyncPatches()
		{
			SceneManager.sceneLoaded += OnSceneLoaded;
		}

		private static void OnSceneLoaded(Scene scene, LoadSceneMode mode)
		{
			if (mode == LoadSceneMode.Single)
			{
				WakeRefCounts.Clear();
				WakeTriggersById.Clear();
				SharkAuraTimers.Clear();
			}
		}

		public static bool IsMultiplayerHost()
		{
			NetworkManager net = NetworkManager.Instance;
			return net != null && net.IsConnected && net.IsHost;
		}

		public static bool IsMultiplayerClient()
		{
			NetworkManager net = NetworkManager.Instance;
			return net != null && net.IsConnected && !net.IsHost;
		}

		internal static bool IsChasingRemoteDiver => ChasingRemoteDiver;
		internal static bool ShouldPretendLocalPlayerAlive() => PretendLocalAlive;

		internal static bool HasLivingRemoteDiverTarget(AIEntityControllerState state)
		{
			if (state == null)
				return false;

			if (state is AIChaseState)
			{
				Transform chaseTarget = ChaseTargetField?.GetValue(state) as Transform;
				RemoteDiverController remoteTarget = chaseTarget != null ? chaseTarget.GetComponentInParent<RemoteDiverController>() : null;
				if (remoteTarget != null && remoteTarget.IsAlive)
					return true;
			}

			AIEntityController ctrl = ChaseControllerField?.GetValue(state) as AIEntityController;
			List<Transform> detected = ctrl?.EntityDetection?.Entities;
			if (detected != null && detected.Count > 0 && detected[0] != null)
			{
				RemoteDiverController remote = detected[0].GetComponentInParent<RemoteDiverController>();
				if (remote != null && remote.IsAlive)
					return true;
			}

			EntityDetectionBehaviour closeDet = null;
			if (state is StalkerRoamingState)
				closeDet = StalkerRoamCloseRangeField?.GetValue(state) as EntityDetectionBehaviour;
			else if (state is StalkerChasingState)
				closeDet = StalkerChaseCloseRangeField?.GetValue(state) as EntityDetectionBehaviour;

			if (closeDet?.Entities != null && closeDet.Entities.Count > 0 && closeDet.Entities[0] != null)
			{
				RemoteDiverController remote = closeDet.Entities[0].GetComponentInParent<RemoteDiverController>();
				if (remote != null && remote.IsAlive)
					return true;
			}

			return false;
		}

		public static void OnHostWakeDetectorRemoved(int detectorId)
		{
			if (!IsMultiplayerHost() || WakeRefCounts.Count == 0)
				return;

			List<int> toSleep = null;
			foreach (var kvp in WakeRefCounts)
			{
				if (kvp.Value.Remove(detectorId) && kvp.Value.Count == 0)
				{
					if (toSleep == null)
						toSleep = new List<int>();
					toSleep.Add(kvp.Key);
				}
			}

			if (toSleep == null)
				return;

			for (int i = 0; i < toSleep.Count; i++)
			{
				int wakeId = toSleep[i];
				WakeRefCounts.Remove(wakeId);
				if (WakeTriggersById.TryGetValue(wakeId, out WakeTrigger trigger))
				{
					WakeTriggersById.Remove(wakeId);
					if (trigger != null)
						trigger.Sleep();
				}
			}
		}

		// -----------------------------------------------------------------
		// 1. Host-Authoritative Spawning & Entity Lifecycle
		// -----------------------------------------------------------------

		[HarmonyPatch(typeof(EntitySpawnerGroup), nameof(EntitySpawnerGroup.Initialize))]
		[HarmonyPrefix]
		private static bool EntitySpawnerGroup_Initialize_Prefix()
		{
			return !IsMultiplayerClient();
		}

		[HarmonyPatch(typeof(BiomeBoonFishSpawnerGroup), nameof(BiomeBoonFishSpawnerGroup.SpawnBoonFish))]
		[HarmonyPrefix]
		private static bool BiomeBoonFishSpawnerGroup_SpawnBoonFish_Prefix()
		{
			return !IsMultiplayerClient();
		}

		[HarmonyPatch(typeof(EntitySpawner), nameof(EntitySpawner.SpawnEntity))]
		[HarmonyPrefix]
		private static bool EntitySpawner_SpawnEntity_Prefix(EntitySpawner __instance)
		{
			if (IsMultiplayerClient())
				return false;

			if (IsMultiplayerHost() && WorldSyncManager.Instance != null)
			{
				string entityType = SpawnerEntityTypeField?.GetValue(__instance) as string ?? string.Empty;
				string prefabPath = "Prefabs/Entities/Entity_" + entityType;

				if (SpawnerBiomeField != null)
				{
					BiomeBlessedEnum biome = (BiomeBlessedEnum)SpawnerBiomeField.GetValue(__instance);
					if (biome != BiomeBlessedEnum.NONE &&
						Singleton<GameState>.HasInstance() &&
						Singleton<GameState>.Instance.ProgressionState != null &&
						Singleton<GameState>.Instance.ProgressionState.IsGameEventDone("BlessedBiome_" + (int)biome))
					{
						string blessedPath = prefabPath + "_Blessed";
						if (Resources.Load(blessedPath) != null)
							prefabPath = blessedPath;
					}
				}

				WorldSyncManager.Instance.PendingSpawnPrefabPath = prefabPath;
			}

			return true;
		}

		[HarmonyPatch(typeof(EntitySpawner), nameof(EntitySpawner.SpawnEntity))]
		[HarmonyFinalizer]
		private static Exception EntitySpawner_SpawnEntity_Finalizer(Exception __exception)
		{
			if (WorldSyncManager.Instance != null)
				WorldSyncManager.Instance.PendingSpawnPrefabPath = null;

			return __exception;
		}

		[HarmonyPatch(typeof(DivingOrchestrator), "SceneLoadedAndInitialized")]
		[HarmonyPrefix]
		private static void DivingOrchestrator_SceneLoadedAndInitialized_Prefix()
		{
			if (IsMultiplayerHost())
				WorldSyncManager.Instance?.OnHostDivingInitialized();
			else if (IsMultiplayerClient())
				WorldSyncManager.Instance?.RequestWorldSync();
		}

		[HarmonyPatch(typeof(EntityManager), nameof(EntityManager.AddEntity))]
		[HarmonyPostfix]
		private static void EntityManager_AddEntity_Postfix(Entity entity)
		{
			if (entity == null || WorldSyncManager.Instance == null)
				return;

			if (IsMultiplayerHost() &&
				string.IsNullOrEmpty(WorldSyncManager.Instance.PendingSpawnPrefabPath) &&
				entity.gameObject.name.EndsWith("(Clone)", StringComparison.Ordinal))
			{
				string cleanName = entity.gameObject.name.Replace("(Clone)", string.Empty).Trim();
				if (cleanName.StartsWith("Entity_", StringComparison.Ordinal))
					WorldSyncManager.Instance.PendingSpawnPrefabPath = "Prefabs/Entities/" + cleanName;
			}

			WorldSyncManager.Instance.OnLocalEntityRegistered(entity);
			WorldSyncManager.Instance.PendingSpawnPrefabPath = null;
		}

		[HarmonyPatch(typeof(EntityManager), nameof(EntityManager.RemoveEntity))]
		[HarmonyPrefix]
		private static void EntityManager_RemoveEntity_Prefix(Entity entity)
		{
			WorldSyncManager.Instance?.OnLocalEntityUnregistered(entity);
		}

		[HarmonyPatch(typeof(EntityManager), nameof(EntityManager.EntityDied))]
		[HarmonyPostfix]
		private static void EntityManager_EntityDied_Postfix(Entity entity, IDamageSource source)
		{
			if (IsMultiplayerHost())
				WorldSyncManager.Instance?.OnHostEntityDied(entity, source?.DamageSourceName);
		}

		[HarmonyPatch(typeof(AIEntityController), nameof(AIEntityController.Update))]
		[HarmonyPrefix]
		private static bool AIEntityController_Update_ClientSuppress_Prefix(AIEntityController __instance)
		{
			if (IsMultiplayerClient() && __instance.CurrentState != AIEntityControllerStateType.DEATH)
				return false;

			return true;
		}

		[HarmonyPatch(typeof(AIEntityController), nameof(AIEntityController.FixedUpdate))]
		[HarmonyPrefix]
		private static bool AIEntityController_FixedUpdate_ClientSuppress_Prefix(AIEntityController __instance)
		{
			if (IsMultiplayerClient() && __instance.CurrentState != AIEntityControllerStateType.DEATH)
				return false;

			return true;
		}

		// -----------------------------------------------------------------
		// 2. Native Spine Animation Sync & Host Nearest-Diver Culling
		// -----------------------------------------------------------------

		private static Entity ResolveSpineEntity(EntitySpineGraphics graphics)
		{
			if (graphics == null)
				return null;

			if (SpineEntityCache.TryGetValue(graphics, out Entity cached) && cached != null)
				return cached;

			Entity found = graphics.GetComponent<Entity>() ?? graphics.GetComponentInParent<Entity>();
			if (found != null)
			{
				SpineEntityCache.Remove(graphics);
				SpineEntityCache.Add(graphics, found);
			}
			return found;
		}

		[HarmonyPatch(typeof(EntitySpineGraphics), nameof(EntitySpineGraphics.PlayAnimation), new[] { typeof(string) })]
		[HarmonyPostfix]
		private static void Spine_Play1_Postfix(EntitySpineGraphics __instance, string animationName)
		{
			if (!IsMultiplayerHost()) return;
			Entity e = ResolveSpineEntity(__instance);
			if (e != null)
				WorldSyncManager.Instance?.BroadcastHostEntityAnim(e, EntityAnimAction.Play, 0, animationName, false, false);
		}

		[HarmonyPatch(typeof(EntitySpineGraphics), nameof(EntitySpineGraphics.PlayAnimation), new[] { typeof(string), typeof(int), typeof(bool) })]
		[HarmonyPostfix]
		private static void Spine_Play3_Postfix(EntitySpineGraphics __instance, string animationName, int layer, bool loop)
		{
			if (!IsMultiplayerHost()) return;
			Entity e = ResolveSpineEntity(__instance);
			if (e != null)
				WorldSyncManager.Instance?.BroadcastHostEntityAnim(e, EntityAnimAction.Play, layer, animationName, loop, !loop);
		}

		[HarmonyPatch(typeof(EntitySpineGraphics), nameof(EntitySpineGraphics.PlayAnimation), new[] { typeof(string), typeof(int), typeof(bool), typeof(bool) })]
		[HarmonyPostfix]
		private static void Spine_Play4_Postfix(EntitySpineGraphics __instance, string animationName, int layer, bool loop, bool queueEmpty)
		{
			if (!IsMultiplayerHost()) return;
			Entity e = ResolveSpineEntity(__instance);
			if (e != null)
				WorldSyncManager.Instance?.BroadcastHostEntityAnim(e, EntityAnimAction.Play, layer, animationName, loop, queueEmpty);
		}

		[HarmonyPatch(typeof(EntitySpineGraphics), nameof(EntitySpineGraphics.QueueAnimation))]
		[HarmonyPostfix]
		private static void Spine_Queue_Postfix(EntitySpineGraphics __instance, string animationName, int layer, bool loop, float delay)
		{
			if (!IsMultiplayerHost()) return;
			Entity e = ResolveSpineEntity(__instance);
			if (e != null)
				WorldSyncManager.Instance?.BroadcastHostEntityAnim(e, EntityAnimAction.Queue, layer, animationName, loop, false, delay);
		}

		[HarmonyPatch(typeof(EntitySpineGraphics), nameof(EntitySpineGraphics.AddEmptyAnimation))]
		[HarmonyPostfix]
		private static void Spine_AddEmpty_Postfix(EntitySpineGraphics __instance, int layer, float mixDuration, float delay)
		{
			if (!IsMultiplayerHost()) return;
			Entity e = ResolveSpineEntity(__instance);
			if (e != null)
				WorldSyncManager.Instance?.BroadcastHostEntityAnim(e, EntityAnimAction.AddEmpty, layer, string.Empty, false, false, mixDuration, delay);
		}

		[HarmonyPatch(typeof(EntitySpineGraphics), nameof(EntitySpineGraphics.ChangeAnimationSpeed))]
		[HarmonyPostfix]
		private static void Spine_Speed_Postfix(EntitySpineGraphics __instance, float speed)
		{
			if (!IsMultiplayerHost()) return;
			Entity e = ResolveSpineEntity(__instance);
			if (e != null)
				WorldSyncManager.Instance?.BroadcastHostEntityAnim(e, EntityAnimAction.SetSpeed, 0, string.Empty, false, false, speed);
		}

		// On Host, keep Spine ticking for enemies near remote divers even when off Host's screen.
		// On Client while spectating, measure culling distance from ActiveSpectatorTarget instead of dead PlayerController.
		[HarmonyPatch(typeof(EntitySpineGraphics), "Update")]
		[HarmonyPrefix]
		private static bool Spine_Update_HostCulling_Prefix(EntitySpineGraphics __instance)
		{
			bool isHostCoop = IsMultiplayerHost() && NetworkManager.Instance.ConnectedPeers.Count > 0;
			Transform spectatorTarget = (IsMultiplayerClient() && DiveTransitionManager.Instance != null && DiveTransitionManager.Instance.IsSpectating)
				? DiveTransitionManager.Instance.ActiveSpectatorTarget
				: null;

			if (!isHostCoop && spectatorTarget == null)
				return true;

			if (!__instance._enableCulling || !__instance.IsUpdating)
				return true;

			Behaviour skelAnim = SpineSkeletonAnimField?.GetValue(__instance) as Behaviour;
			if (skelAnim == null)
				return true;

			if (isHostCoop)
			{
				Renderer renderer = SpineRendererField?.GetValue(__instance) as Renderer;
				if (renderer != null && renderer.isVisible)
					return true;
			}

			float timer = (float)(SpineCullingTimerField?.GetValue(__instance) ?? 0f) + GameFlowManager.DeltaTime;
			float interval = (float)(SpineCullingIntervalField?.GetValue(__instance) ?? 0.2f);
			if (timer >= interval)
			{
				timer = 0f;
				float cullSqr = __instance._cullingDistance * __instance._cullingDistance;
				float distSqr = spectatorTarget != null
					? ((Vector2)skelAnim.transform.position - (Vector2)spectatorTarget.position).sqrMagnitude
					: CombatSyncManager.GetSqrDistanceToNearestLivingDiver(skelAnim.transform.position);
				bool shouldEnable = distSqr < cullSqr;
				if (skelAnim.enabled != shouldEnable)
					skelAnim.enabled = shouldEnable;
			}
			SpineCullingTimerField?.SetValue(__instance, timer);

			if (skelAnim.enabled)
			{
				if (_skeletonAnimUpdateMethod == null)
					_skeletonAnimUpdateMethod = skelAnim.GetType().GetMethod("Update", new[] { typeof(float) });

				_skeletonAnimUpdateMethod?.Invoke(skelAnim, new object[] { GameFlowManager.DeltaTime * __instance.AnimationSpeed });
			}

			return false;
		}

		// -----------------------------------------------------------------
		// 3. Ref-Counted WakeTrigger (Host) & AI Suppression Guard (Client)
		// -----------------------------------------------------------------

		[HarmonyPatch(typeof(WakeTriggerDetection), nameof(WakeTriggerDetection.OnTriggerEnter2D))]
		[HarmonyPrefix]
		private static bool WakeTriggerDetection_Enter_Prefix(WakeTriggerDetection __instance, Collider2D other)
		{
			if (!IsMultiplayerHost() || other == null)
				return true;

			if (!other.TryGetComponent<WakeTrigger>(out WakeTrigger wakeTrigger))
				return false;

			int wakeId = wakeTrigger.GetInstanceID();
			if (!WakeRefCounts.TryGetValue(wakeId, out HashSet<int> detectors))
			{
				detectors = new HashSet<int>();
				WakeRefCounts[wakeId] = detectors;
				WakeTriggersById[wakeId] = wakeTrigger;
			}

			bool wasEmpty = detectors.Count == 0;
			detectors.Add(__instance.GetInstanceID());
			return wasEmpty;
		}

		[HarmonyPatch(typeof(WakeTriggerDetection), nameof(WakeTriggerDetection.OnTriggerExit2D))]
		[HarmonyPrefix]
		private static bool WakeTriggerDetection_Exit_Prefix(WakeTriggerDetection __instance, Collider2D other)
		{
			if (!IsMultiplayerHost() || other == null)
				return true;

			if (!other.TryGetComponent<WakeTrigger>(out WakeTrigger wakeTrigger))
				return false;

			int wakeId = wakeTrigger.GetInstanceID();
			if (!WakeRefCounts.TryGetValue(wakeId, out HashSet<int> detectors))
				return true;

			detectors.Remove(__instance.GetInstanceID());
			if (detectors.Count > 0)
				return false;

			WakeRefCounts.Remove(wakeId);
			WakeTriggersById.Remove(wakeId);
			return true;
		}

		[HarmonyPatch(typeof(MonoBehaviourWakeTrigger), nameof(MonoBehaviourWakeTrigger.Sleep))]
		[HarmonyPrefix]
		private static bool MonoBehaviourWakeTrigger_Sleep_ClientSpectatorGuard_Prefix(MonoBehaviourWakeTrigger __instance)
		{
			if (!IsMultiplayerClient() || DiveTransitionManager.Instance == null || !DiveTransitionManager.Instance.IsSpectating)
				return true;

			// While spectating, Host manages entity active states; don't let distant wake triggers
			// on the Client put active streamed enemies' lights/graphics back to sleep.
			if (WakeComponentsField?.GetValue(__instance) is List<MonoBehaviour> comps)
			{
				for (int i = 0; i < comps.Count; i++)
				{
					MonoBehaviour mb = comps[i];
					if (mb != null && mb.GetComponentInParent<RemoteEntityController>() != null)
						return false;
				}
			}

			if (WakeGameObjectsField?.GetValue(__instance) is List<GameObject> gos)
			{
				for (int i = 0; i < gos.Count; i++)
				{
					GameObject go = gos[i];
					if (go != null && go.GetComponentInParent<RemoteEntityController>() != null)
						return false;
				}
			}

			return true;
		}

		[HarmonyPatch(typeof(MonoBehaviourWakeTrigger), nameof(MonoBehaviourWakeTrigger.WakeUp))]
		[HarmonyPostfix]
		private static void MonoBehaviourWakeTrigger_WakeUp_ClientGuard_Postfix(MonoBehaviourWakeTrigger __instance)
		{
			if (!IsMultiplayerClient())
				return;

			if (WakeComponentsField?.GetValue(__instance) is List<MonoBehaviour> comps)
			{
				for (int i = 0; i < comps.Count; i++)
				{
					MonoBehaviour mb = comps[i];
					if (mb == null) continue;
					RemoteEntityController remote = mb.GetComponent<RemoteEntityController>() ?? mb.GetComponentInParent<RemoteEntityController>();
					if (remote != null)
						remote.EnforceClientSimulationSuppressed();
				}
			}

			if (WakeGameObjectsField?.GetValue(__instance) is List<GameObject> gos)
			{
				for (int i = 0; i < gos.Count; i++)
				{
					GameObject go = gos[i];
					if (go == null) continue;
					RemoteEntityController remote = go.GetComponent<RemoteEntityController>() ?? go.GetComponentInParent<RemoteEntityController>();
					if (remote != null)
						remote.EnforceClientSimulationSuppressed();
				}
			}

			if (WakeRigidbodiesField?.GetValue(__instance) is List<Rigidbody2D> rbs)
			{
				for (int i = 0; i < rbs.Count; i++)
				{
					Rigidbody2D rb = rbs[i];
					if (rb == null) continue;
					RemoteEntityController remote = rb.GetComponent<RemoteEntityController>() ?? rb.GetComponentInParent<RemoteEntityController>();
					if (remote != null)
						remote.EnforceClientSimulationSuppressed();
				}
			}
		}

		// -----------------------------------------------------------------
		// 4. Multi-Diver Detection Sorting & Chase/Attack Routing (Host)
		// -----------------------------------------------------------------

		private static bool IsDeadDiver(Transform t)
		{
			if (t == null)
				return true;

			RemoteDiverController remote = t.GetComponent<RemoteDiverController>() ?? t.GetComponentInParent<RemoteDiverController>();
			if (remote != null)
				return !remote.IsAlive;

			PlayerController pc = t.GetComponent<PlayerController>() ?? t.GetComponentInParent<PlayerController>();
			if (pc != null)
				return pc.IsDead;

			return false;
		}

		private static void FilterAndSortDetectedDivers(List<Transform> entities, Vector2 origin)
		{
			if (entities == null || entities.Count == 0)
				return;

			for (int i = entities.Count - 1; i >= 0; i--)
			{
				if (IsDeadDiver(entities[i]))
					entities.RemoveAt(i);
			}

			if (entities.Count > 1)
			{
				entities.Sort((a, b) =>
				{
					float da = ((Vector2)a.position - origin).sqrMagnitude;
					float db = ((Vector2)b.position - origin).sqrMagnitude;
					return da.CompareTo(db);
				});
			}
		}

		[HarmonyPatch(typeof(EntityCircleDetectionBehaviour), nameof(EntityCircleDetectionBehaviour.DetectEntities), new[] { typeof(Vector2) })]
		[HarmonyPostfix]
		private static void CircleDetection_DetectEntities_Postfix(EntityCircleDetectionBehaviour __instance, Vector2 center)
		{
			if (IsMultiplayerHost())
				FilterAndSortDetectedDivers(__instance.Entities, center);
		}

		[HarmonyPatch(typeof(EntityTriggerDetectionBehaviour), "OnTriggerEnter2D")]
		[HarmonyPostfix]
		private static void TriggerDetection_Enter_Postfix(EntityTriggerDetectionBehaviour __instance)
		{
			if (IsMultiplayerHost())
				FilterAndSortDetectedDivers(__instance.Entities, __instance.transform.position);
		}

		[HarmonyPatch(typeof(EntityTriggerDetectionBehaviour), "OnTriggerStay2D")]
		[HarmonyPostfix]
		private static void TriggerDetection_Stay_Postfix(EntityTriggerDetectionBehaviour __instance)
		{
			if (IsMultiplayerHost())
				FilterAndSortDetectedDivers(__instance.Entities, __instance.transform.position);
		}

		[HarmonyPatch(typeof(AIChaseState), nameof(AIChaseState.UpdateState))]
		[HarmonyPrefix]
		private static bool AIChaseState_UpdateState_Prefix(AIChaseState __instance)
		{
			if (!IsMultiplayerHost())
				return true;

			Transform chaseTarget = ChaseTargetField?.GetValue(__instance) as Transform;
			RemoteDiverController remoteTarget = chaseTarget != null ? chaseTarget.GetComponentInParent<RemoteDiverController>() : null;
			if (remoteTarget == null)
				return true;

			AIEntityController controller = ChaseControllerField?.GetValue(__instance) as AIEntityController;
			float remaining = (float)(ChaseRemainingField?.GetValue(__instance) ?? 0f);
			if (remaining <= 0f || !remoteTarget.IsAlive)
			{
				controller?.ChangeState(AIEntityControllerStateType.ROAM);
				return false;
			}

			ChaseRemainingField?.SetValue(__instance, remaining - GameFlowManager.DeltaTime);
			return false;
		}

		[HarmonyPatch(typeof(FacelessSharkChasingState), nameof(FacelessSharkChasingState.UpdateState))]
		[HarmonyPrefix]
		private static void FacelessSharkChase_Prefix(FacelessSharkChasingState __instance)
		{
			if (!IsMultiplayerHost()) return;

			if (HasLivingRemoteDiverTarget(__instance))
			{
				ChasingRemoteDiver = true;
				PretendLocalAlive = true;
			}

			// Intercept Shark CHARGE hits on RemoteDiver so Host doesn't damage itself
			bool attackTriggered = (bool)(SharkAttackTriggeredField?.GetValue(__instance) ?? false);
			bool hitPlayer = (bool)(SharkHitPlayerField?.GetValue(__instance) ?? false);
			int phase = SharkAttackPhaseField != null ? Convert.ToInt32(SharkAttackPhaseField.GetValue(__instance)) : -1;

			if (!attackTriggered || hitPlayer || phase != 2) // AttackPhase.CHARGE == 2
				return;

			EntityTriggerDetectionBehaviour atkDet = SharkAttackDetectionField?.GetValue(__instance) as EntityTriggerDetectionBehaviour;
			if (atkDet == null || atkDet.Entities == null || atkDet.Entities.Count == 0)
				return;

			LayerMask envMask = SharkEnvMaskField != null ? (LayerMask)SharkEnvMaskField.GetValue(__instance) : default(LayerMask);

			for (int i = 0; i < atkDet.Entities.Count; i++)
			{
				Transform hit = atkDet.Entities[i];
				if (hit == null) continue;
				if (((1 << hit.gameObject.layer) & envMask) != 0)
					return;

				RemoteDiverController victim = hit.GetComponent<RemoteDiverController>() ?? hit.GetComponentInParent<RemoteDiverController>();
				if (victim != null && victim.IsAlive)
				{
					AIEntityController ctrl = ChaseControllerField?.GetValue(__instance) as AIEntityController;
					Vector2 dir = ctrl?.EntityMovement != null ? ctrl.EntityMovement.Direction.Rotate(30f).normalized : Vector2.right;
					float kb = (float)(SharkKnockbackField?.GetValue(__instance) ?? 10f);
					float freeze = (float)(SharkFreezeField?.GetValue(__instance) ?? 0.5f);

					DamageSource src = new DamageSource("faceless shark")
					{
						DamageParameters = new DamageParameters
						{
							DamagingEntity = ctrl?.Entity,
							DamageType = DamageType.PIERCE,
							DamageKnockbackDirection = dir,
							DamageKnockbackIntensity = kb,
							DamageFreezeDuration = freeze,
							DamagePoint = victim.transform.position
						}
					};

					victim.ReceiveDamage(__instance.AttackDamage, EntityAttributeID.HEALTH, src);
					if (__instance.PlayerHitSoundEmitter != null)
						__instance.PlayerHitSoundEmitter.Play();

					SharkHitPlayerField?.SetValue(__instance, true);
					atkDet.Entities.RemoveAt(i);
					return;
				}
			}
		}

		[HarmonyPatch(typeof(FacelessSharkChasingState), nameof(FacelessSharkChasingState.UpdateState))]
		[HarmonyFinalizer]
		private static Exception FacelessSharkChase_Finalizer(Exception __exception)
		{
			ChasingRemoteDiver = false;
			PretendLocalAlive = false;
			return __exception;
		}

		[HarmonyPatch(typeof(FacelessSharkController), nameof(FacelessSharkController.Update))]
		[HarmonyPostfix]
		private static void FacelessSharkController_Update_Postfix(FacelessSharkController __instance)
		{
			if (!IsMultiplayerHost() || !__instance.SanityDamagingAura || DiveSyncManager.Instance == null)
				return;

			int sharkId = __instance.GetInstanceID();
			float radiusSqr = __instance.SanityDamageAuraRadius * __instance.SanityDamageAuraRadius;

			foreach (RemoteDiverController remote in DiveSyncManager.Instance.GetAllRemoteDivers())
			{
				if (remote == null || !remote.IsAlive)
					continue;

				long key = ((long)sharkId << 32) | (uint)remote.PeerId;
				if (((Vector2)remote.transform.position - (Vector2)__instance.transform.position).sqrMagnitude <= radiusSqr)
				{
					SharkAuraTimers.TryGetValue(key, out float timer);
					timer += GameFlowManager.DeltaTime;
					if (timer >= __instance.SanityDamageAuraTick)
					{
						timer = 0f;
						DamageSource src = new DamageSource("faceless shark")
						{
							DamageParameters = new DamageParameters { DamagingEntity = __instance.Entity }
						};
						CombatSyncManager.Instance?.SendMonsterDamageToPlayer(
							remote.PeerId,
							__instance.SanityDamageAuraAmount,
							EntityAttributeID.SANITY,
							src);
					}
					SharkAuraTimers[key] = timer;
				}
				else
				{
					SharkAuraTimers.Remove(key);
				}
			}
		}

		// -----------------------------------------------------------------
		// 5. Combat, Status Effects & Client Loot Suppression
		// -----------------------------------------------------------------

		[HarmonyPatch(
			typeof(AIEntityDamageProcessor),
			nameof(AIEntityDamageProcessor.ReceiveDamage),
			new[] { typeof(int), typeof(EntityAttributeID), typeof(IDamageSource), typeof(bool) })]
		[HarmonyPrefix]
		private static bool AIEntityDamageProcessor_ReceiveDamage_Prefix(
			AIEntityDamageProcessor __instance,
			int value,
			EntityAttributeID damagedAttribute,
			IDamageSource source,
			bool ignoreResistance)
		{
			if (!IsMultiplayerClient() || CombatSyncManager.IsApplyingRemoteDamage || CombatSyncManager.IsApplyingNetworkDeath)
				return true;

			Entity entity = (DmgControllerField?.GetValue(__instance) as AIEntityController)?.Entity
				?? __instance.GetComponent<Entity>()
				?? __instance.GetComponentInParent<Entity>();
			if (entity == null || EntityNetId.GetNetId(entity) <= 0)
				return true;

			// Immediate 0 ms local hit/immune/invulnerable feedback for crisp feel
			bool ignoreDamage = (bool)(DmgIgnoreField?.GetValue(__instance) ?? false);
			if (ignoreDamage)
			{
				if (source == null || source.DamageSourceName != "BlackMark")
					(DmgInvulnFeedbackField?.GetValue(__instance) as EntityFeedbackOnInvulnerableDamage)?.TriggerDamageFeedback();
			}
			else
			{
				DamageType validTypes = DmgValidTypesField != null ? (DamageType)DmgValidTypesField.GetValue(__instance) : (DamageType)(-1);
				DamageType incomingType = source != null ? source.DamageParameters.DamageType : (DamageType)0;
				if (validTypes != (DamageType)(-1) && (incomingType & validTypes) == (DamageType)0)
				{
					if (source == null || source.DamageSourceName != "BlackMark")
						(DmgFeedbackField?.GetValue(__instance) as EntityDamageFeedback)?.DisplayImmuneFeedback();
				}
				else if (damagedAttribute == EntityAttributeID.HEALTH)
				{
					(DmgFeedbackField?.GetValue(__instance) as EntityDamageFeedback)?.DisplayHurtFeedback(value);
				}
			}

			CombatSyncManager.Instance?.SendClientDamageToHost(entity, value, damagedAttribute, source, ignoreResistance);
			return false;
		}

		[HarmonyPatch(
			typeof(AIEntityDamageProcessor),
			nameof(AIEntityDamageProcessor.ReceiveDamage),
			new[] { typeof(int), typeof(EntityAttributeID), typeof(IDamageSource), typeof(bool) })]
		[HarmonyPostfix]
		private static void AIEntityDamageProcessor_ReceiveDamage_Postfix(
			AIEntityDamageProcessor __instance,
			int value,
			EntityAttributeID damagedAttribute,
			IDamageSource source)
		{
			if (!IsMultiplayerHost() || NetworkManager.Instance.ConnectedPeers.Count == 0)
				return;

			Entity entity = (DmgControllerField?.GetValue(__instance) as AIEntityController)?.Entity
				?? __instance.GetComponent<Entity>()
				?? __instance.GetComponentInParent<Entity>();
			if (entity == null || EntityNetId.GetNetId(entity) <= 0)
				return;

			bool ignoreDamage = (bool)(DmgIgnoreField?.GetValue(__instance) ?? false);
			if (ignoreDamage)
			{
				if (source == null || source.DamageSourceName != "BlackMark")
					CombatSyncManager.Instance?.BroadcastHurtFeedback(entity, 0, EntityHurtFeedbackKind.Invulnerable);
				return;
			}

			DamageType validTypes = DmgValidTypesField != null ? (DamageType)DmgValidTypesField.GetValue(__instance) : (DamageType)(-1);
			DamageType incomingType = source != null ? source.DamageParameters.DamageType : (DamageType)0;
			if (validTypes != (DamageType)(-1) && (incomingType & validTypes) == (DamageType)0)
			{
				if (source == null || source.DamageSourceName != "BlackMark")
					CombatSyncManager.Instance?.BroadcastHurtFeedback(entity, 0, EntityHurtFeedbackKind.Immune);
				return;
			}

			if (damagedAttribute == EntityAttributeID.HEALTH)
				CombatSyncManager.Instance?.BroadcastHurtFeedback(entity, value, EntityHurtFeedbackKind.Hurt);
		}

		[HarmonyPatch(typeof(AIEntityController), nameof(AIEntityController.ApplyFoam))]
		[HarmonyPrefix]
		private static bool AIEntityController_ApplyFoam_Prefix(AIEntityController __instance, float newFoamDuration)
		{
			if (IsMultiplayerClient() && !CombatSyncManager.IsApplyingNetworkStatus && __instance.Entity != null && EntityNetId.GetNetId(__instance.Entity) > 0)
			{
				CombatSyncManager.Instance?.SendClientFoamToHost(__instance.Entity, newFoamDuration);
				return false;
			}
			return true;
		}

		[HarmonyPatch(typeof(AIEntityController), nameof(AIEntityController.ApplyFoam))]
		[HarmonyPostfix]
		private static void AIEntityController_ApplyFoam_Postfix(AIEntityController __instance)
		{
			if (IsMultiplayerHost() && __instance.Entity != null)
				WorldSyncManager.Instance?.OnHostEntityFoamChanged(__instance.Entity, true);
		}

		[HarmonyPatch(typeof(AIEntityController), nameof(AIEntityController.RemoveFoam))]
		[HarmonyPostfix]
		private static void AIEntityController_RemoveFoam_Postfix(AIEntityController __instance)
		{
			if (IsMultiplayerHost() && __instance.Entity != null)
				WorldSyncManager.Instance?.OnHostEntityFoamChanged(__instance.Entity, false);
		}

		[HarmonyPatch(typeof(ProjectileEffect_Pacification), nameof(ProjectileEffect_Pacification.TriggerEffect))]
		[HarmonyPrefix]
		private static bool ProjectileEffect_Pacification_Prefix(ProjectileEffect_Pacification __instance, Collider2D target)
		{
			if (!IsMultiplayerClient() || target == null)
				return true;

			if (target.TryGetComponent<Entity>(out Entity entity) && EntityNetId.GetNetId(entity) > 0)
			{
				float duration = (float)(PacifyDurationField?.GetValue(__instance) ?? 10f);
				CombatSyncManager.Instance?.SendClientPacifyToHost(entity, duration);
				return false;
			}

			return true;
		}

		[HarmonyPatch(typeof(EntityLoot), nameof(EntityLoot.RollItemDrop), new[] { typeof(Vector2) })]
		[HarmonyPrefix]
		private static bool EntityLoot_RollItemDrop_ClientSuppress_Prefix()
		{
			return !IsMultiplayerClient();
		}

		// Disable Needle Gun aiming bullet-time slow-mo during multiplayer so Host and Client
		// always play at the same simulation speed while preserving crosshair, audio, and VFX.
		[HarmonyPatch(typeof(UsableItem_NeedleGun), nameof(UsableItem_NeedleGun.ToggleAim))]
		[HarmonyPostfix]
		private static void NeedleGun_ToggleAim_NoSlowMo_Postfix(UsableItem_NeedleGun __instance, bool state)
		{
			if (!state)
				return;

			NetworkManager net = NetworkManager.Instance;
			if (net == null || !net.IsConnected || NeedleGunTimeScaleIdField == null)
				return;

			int timeScaleId = (int)NeedleGunTimeScaleIdField.GetValue(__instance);
			if (timeScaleId != -1 && Singleton<GameFlowManager>.HasInstance())
			{
				Singleton<GameFlowManager>.Instance.ReleaseTimeScaleOverwrite(timeScaleId);
				NeedleGunTimeScaleIdField.SetValue(__instance, -1);
			}
		}

	}

	[HarmonyPatch]
	internal static class MultiDiverAIState_Patch
	{
		[HarmonyTargetMethods]
		private static IEnumerable<MethodBase> TargetMethods()
		{
			Type[] stateTypes =
			{
				typeof(RainTouchedIdleState),
				typeof(RainTouchedRoamingState),
				typeof(RainTouchedChasingState),
				typeof(FacelessSharkRoamState),
				typeof(LeechIdleState),
				typeof(LeechRoamingState),
				typeof(LeechChasingState),
				typeof(BeaconJellyfishRoamingState),
				typeof(LocustIdleState),
				typeof(StalkerRoamingState),
				typeof(StalkerChasingState),
				typeof(SunlessRoamState),
				typeof(SunlessChasingState),
				typeof(DespairRoamingState),
				typeof(HandRainRoamingState),
				typeof(HandRainChasingState),
				typeof(SpiderRoamingState)
			};

			foreach (Type type in stateTypes)
			{
				MethodInfo m = AccessTools.DeclaredMethod(type, nameof(AIEntityControllerState.UpdateState));
				if (m != null)
					yield return m;
			}
		}

		[HarmonyPrefix]
		private static void Prefix(AIEntityControllerState __instance)
		{
			if (!EnemyCoopSyncPatches.IsMultiplayerHost())
				return;

			if (EnemyCoopSyncPatches.HasLivingRemoteDiverTarget(__instance))
			{
				EnemyCoopSyncPatches.ChasingRemoteDiver = true;
				EnemyCoopSyncPatches.PretendLocalAlive = true;
			}
		}

		[HarmonyFinalizer]
		private static Exception Finalizer(Exception __exception)
		{
			EnemyCoopSyncPatches.ChasingRemoteDiver = false;
			EnemyCoopSyncPatches.PretendLocalAlive = false;
			return __exception;
		}
	}

	[HarmonyPatch]
	internal static class PlayerLocation_RemoteChase_Patch
	{
		[HarmonyTargetMethods]
		private static IEnumerable<MethodBase> TargetMethods()
		{
			foreach (MethodInfo m in typeof(PlayerLocation).GetMethods(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic))
			{
				if (m.Name == "IsInLocation" || m.Name == "IsInLocations" || m.Name == "IsInStructure")
					yield return m;
			}
		}

		[HarmonyPrefix]
		private static bool Prefix(MethodBase __originalMethod, object[] __args, ref bool __result)
		{
			if (!EnemyCoopSyncPatches.IsChasingRemoteDiver)
				return true;

			if (__originalMethod.Name == "IsInLocations")
			{
				__result = true;
			}
			else if (__originalMethod.Name == "IsInLocation" && __args != null && __args.Length > 0 && __args[0] is string locName)
			{
				__result = !string.Equals(locName, "SurfaceSafeZone", StringComparison.OrdinalIgnoreCase);
			}
			else
			{
				__result = false;
			}

			return false;
		}
	}

	[HarmonyPatch]
	internal static class PlayerController_IsDead_RemoteChase_Patch
	{
		[HarmonyTargetMethods]
		private static IEnumerable<MethodBase> TargetMethods()
		{
			PropertyInfo prop = typeof(PlayerController).GetProperty("IsDead", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
			MethodInfo getter = prop?.GetGetMethod(true);
			if (getter != null)
				yield return getter;
		}

		[HarmonyPrefix]
		private static bool Prefix(ref bool __result)
		{
			if (!EnemyCoopSyncPatches.ShouldPretendLocalPlayerAlive())
				return true;

			__result = false;
			return false;
		}
	}
}