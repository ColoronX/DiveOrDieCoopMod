using System;
using System.Collections;
using System.Collections.Generic;
using System.Reflection;
using DiveOrDieCoop.Diving;
using DiveOrDieCoop.Networking;
using DiveOrDieCoop.Networking.Protocol;
using DRS.Coroutines;
using DRS.Patterns;
using ED.Diving;
using FMODUnity;
using HarmonyLib;
using UnityEngine;
using UnityEngine.SceneManagement;

namespace DiveOrDieCoop.Patches
{
	[HarmonyPatch]
	public static class SpecialEnemiesSyncPatches
	{
		private sealed class RemoteLatchEntry
		{
			public AIEntityController Controller;
			public AIEntityDamageProcessor DamageProcessor;
			public Rigidbody2D RigidBody;
			public RemoteDiverController Target;
			public int PeerId;
			public float DamageTimer;
			public float TickRate;
			public int DamagePerTick;
			public bool DrainHealth;
			public bool DrainSanity;
			public string SourceName;
			public Vector3 LocalOffset;
			public Vector3 OriginalScale;
			public StudioEventEmitter LatchedSfx;
		}

		private static readonly FieldInfo ControllerField = AccessTools.Field(typeof(AIEntityControllerState), "_controller");

		// RainChord
		private static readonly FieldInfo RainChordLocationField = AccessTools.Field(typeof(RainChordController), "_playerLocation");
		private static readonly FieldInfo RainChordAggroRoutineField = AccessTools.Field(typeof(RainChordController), "_aggroRoutine");
		private static readonly MethodInfo RainChordRoutineMethod = AccessTools.Method(typeof(RainChordController), "OnDespairScreamingRoutine");

		private static readonly FieldInfo RainChordChaseSpeedField = AccessTools.Field(typeof(RainChordChasingState), "_chasingSpeed");
		private static readonly FieldInfo RainChordSprintDistField = AccessTools.Field(typeof(RainChordChasingState), "_sprintOverDistance");
		private static readonly FieldInfo RainChordSprintMultField = AccessTools.Field(typeof(RainChordChasingState), "_sprintSpeedMult");
		private static readonly FieldInfo RainChordHeadField = AccessTools.Field(typeof(RainChordChasingState), "_headTransform");
		private static readonly FieldInfo RainChordReachedDistField = AccessTools.Field(typeof(RainChordChasingState), "_hasReachedChasingDistance");
		private static readonly FieldInfo RainChordDevourTriggerField = AccessTools.Field(typeof(RainChordChasingState), "_devourTrigger");
		private static readonly FieldInfo RainChordDevourSfxField = AccessTools.Field(typeof(RainChordChasingState), "_devourSfxEmitter");
		private static readonly FieldInfo RainChordRemainingChaseField = AccessTools.Field(typeof(AIChaseState), "_remainingChaseDuration");

		private static readonly FieldInfo RainChordHeadDmgTimerField = AccessTools.Field(typeof(RainChordRoamingState), "_headCollisionDamageTimer");
		private static readonly FieldInfo RainChordKnockbackField = AccessTools.Field(typeof(RainChordRoamingState), "_knockbackIntensity");

		private sealed class HostRemoteSpiderGrab
		{
			public SpiderController Spider;
			public SpiderLatchState LatchState;
			public RemoteDiverController Target;
			public int PeerId;
			public int SpiderNetId;
			public float GrabTimer;
			public float Watchdog;
			public bool Phase2Started;
			public bool DealtBiteDamage;
			public bool Released;
			public Action<string> OnAnimEvent;
			public Action<string> OnAnimComplete;
		}

		// Spider / WebCoral
		private static readonly FieldInfo SpiderBiomeField = AccessTools.Field(typeof(SpiderChasingState), "_biome");
		private static readonly FieldInfo SpiderRigidbodyField = AccessTools.Field(typeof(SpiderChasingState), "_rigidbody");
		private static readonly FieldInfo SpiderGrabTriggerField = AccessTools.Field(typeof(SpiderChasingState), "_grabTrigger");
		private static readonly FieldInfo SpiderGrabTimerField = AccessTools.Field(typeof(SpiderChasingState), "_grabTimer");
		private static readonly FieldInfo SpiderGrabInvulnField = AccessTools.Field(typeof(SpiderChasingState), "_grabInvulnerabilityTime");
		private static readonly FieldInfo WebCoralBiomeField = AccessTools.Field(typeof(ProtoWebCoral), "_biome");
		private static readonly FieldInfo WebCoralManagerListField = AccessTools.Field(typeof(ProtoWebCoralManager), "_webCorals");
		private static readonly FieldInfo WebCoralManagerDistField = AccessTools.Field(typeof(ProtoWebCoralManager), "_activationDistance");

		private static readonly FieldInfo SpiderLatchGrabSfxField = AccessTools.Field(typeof(SpiderLatchState), "_grabSfxEmitter");
		private static readonly FieldInfo SpiderLatchBiteSfxField = AccessTools.Field(typeof(SpiderLatchState), "_grabBiteSfxEmitter");
		private static readonly FieldInfo SpiderLatchBiteVfxField = AccessTools.Field(typeof(SpiderLatchState), "_biteEventVfx");
		private static readonly FieldInfo SpiderLatchKillVfxField = AccessTools.Field(typeof(SpiderLatchState), "_killEventVfx");

		// TentacleGroup / Tentacle
		private static readonly FieldInfo TentacleListField = AccessTools.Field(typeof(TentacleGroup), "_tentacles");
		private static readonly FieldInfo TentacleParentGroupField = AccessTools.Field(typeof(Tentacle), "_parentGroup");
		private static readonly FieldInfo TentacleIsDeadField = AccessTools.Field(typeof(Tentacle), "_isDead");

		private static readonly Dictionary<int, float> SpiderPeerGrabCooldownUntil = new Dictionary<int, float>();
		private static readonly Dictionary<int, int> SpiderAggroPeerBySpiderId = new Dictionary<int, int>();
		private static readonly List<RemoteLatchEntry> ActiveRemoteLatches = new List<RemoteLatchEntry>();
		private static readonly List<HostRemoteSpiderGrab> ActiveHostSpiderGrabs = new List<HostRemoteSpiderGrab>();

		// Scoped per-UpdateState / web-trigger spider context on Host
		internal static RemoteDiverController ActiveSpiderRemoteTarget;
		private static int _pendingWebTriggerPeerId = -1;
		private static Vector2 _spiderPreUpdatePos;
		private static bool _hasSpiderPreUpdatePos;

		// Client active spider grab state
		private static SpiderLatchState _clientGrabLatchState;
		private static int _clientGrabSpiderNetId;
		private static int _clientGrabInputLock = -1;
		private static float _clientGrabWatchdog;

		private static bool _applyingRemoteWebTouch;
		private static bool _applyingRemoteMine;
		private static bool _applyingRemoteTentacleCut;
		private static bool _applyingRemoteTentacleState;
		private static bool _inTentacleKillAll;
		private static readonly BepInEx.Logging.ManualLogSource SpecialLog =
			BepInEx.Logging.Logger.CreateLogSource(PluginInfo.NAME + ".SpecialEnemies");

		static SpecialEnemiesSyncPatches()
		{
			SceneManager.sceneLoaded += (scene, mode) =>
			{
				if (mode == LoadSceneMode.Single)
				{
					SpiderPeerGrabCooldownUntil.Clear();
					SpiderAggroPeerBySpiderId.Clear();
					ActiveRemoteLatches.Clear();
					ActiveHostSpiderGrabs.Clear();
					ActiveSpiderRemoteTarget = null;
					_pendingWebTriggerPeerId = -1;
					_hasSpiderPreUpdatePos = false;
					ReleaseClientSpiderGrab(applyThrow: false, throwDir: Vector2.zero, throwForce: 0f);
				}
			};
		}

		// =================================================================
		// 1. RainChord (Leviathan): multi-diver aggro, chase, collision & devour
		// =================================================================

		[HarmonyPatch(typeof(RainChordController), nameof(RainChordController.OnDespairScreaming))]
		[HarmonyPrefix]
		private static bool RainChord_OnDespairScreaming_Prefix(RainChordController __instance)
		{
			if (!EnemyCoopSyncPatches.IsMultiplayerHost())
				return true;

			if (RainChordAggroRoutineField?.GetValue(__instance) != null)
				return false;

			PlayerController host = Singleton<PlayerController>.HasInstance() ? Singleton<PlayerController>.Instance : null;
			PlayerLocation loc = RainChordLocationField?.GetValue(__instance) as PlayerLocation;
			bool hostValid = host != null && !host.IsDead && (loc == null || loc.IsInLocation("Biome5", 0));
			if (hostValid)
				return true;

			if (CombatSyncManager.AreAllDiversDead())
				return false;

			// Allow Despair scream near a RemoteDiver to aggro RainChord even when Host is away/dead
			if (RainChordRoutineMethod?.Invoke(__instance, null) is IEnumerator routine && Singleton<CoroutineManager>.HasInstance())
			{
				Singleton<CoroutineManager>.Instance.CallCoroutine(routine);
			}
			return false;
		}

		[HarmonyPatch(typeof(RainChordChasingState), nameof(RainChordChasingState.UpdateState))]
		[HarmonyPrefix]
		private static bool RainChordChase_Update_Prefix(RainChordChasingState __instance)
		{
			if (!EnemyCoopSyncPatches.IsMultiplayerHost())
				return true;

			Transform head = RainChordHeadField?.GetValue(__instance) as Transform;
			if (head == null)
				return true;

			Transform nearest = CombatSyncManager.FindNearestLivingDiver(head.position);
			if (nearest == null)
				return true;

			RemoteDiverController remote = nearest.GetComponent<RemoteDiverController>() ?? nearest.GetComponentInParent<RemoteDiverController>();
			if (remote == null)
				return true; // nearest is Host -> native code handles it

			AIEntityController ctrl = ControllerField?.GetValue(__instance) as AIEntityController;
			if (ctrl == null)
				return true;

			float remaining = (float)(RainChordRemainingChaseField?.GetValue(__instance) ?? 0f);
			if (remaining <= 0f)
			{
				ctrl.ChangeState(AIEntityControllerStateType.ROAM);
				return false;
			}
			RainChordRemainingChaseField?.SetValue(__instance, remaining - GameFlowManager.DeltaTime);

			bool reached = (bool)(RainChordReachedDistField?.GetValue(__instance) ?? false);
			float sprintDist = (float)(RainChordSprintDistField?.GetValue(__instance) ?? 20f);
			if (!reached)
			{
				reached = Vector2.Distance(remote.transform.position, head.position) <= sprintDist;
				RainChordReachedDistField?.SetValue(__instance, reached);
				RainChordRemainingChaseField?.SetValue(__instance, __instance.ChaseDuration);
			}

			float chaseSpeed = (float)(RainChordChaseSpeedField?.GetValue(__instance) ?? 300f);
			float sprintMult = (float)(RainChordSprintMultField?.GetValue(__instance) ?? 5f);
			float mult = reached ? 1f : sprintMult;

			ctrl.EntityMovement.SetSpeed(chaseSpeed * mult);
			if (ctrl.EntityMovement is RainChordMovement rcm)
				rcm.SetTarget(remote.transform.position);

			return false;
		}

		[HarmonyPatch(typeof(RainChordRoamingState), nameof(RainChordRoamingState.OnHeadCollideWithPlayer), new[] { typeof(Collider2D) })]
		[HarmonyPrefix]
		private static bool RainChord_HeadCollider_Prefix(RainChordRoamingState __instance, Collider2D collision)
		{
			return HandleRainChordHeadHit(__instance, collision != null ? collision.transform : null, enforceCooldown: false);
		}

		[HarmonyPatch(typeof(RainChordRoamingState), nameof(RainChordRoamingState.OnHeadCollideWithPlayer), new[] { typeof(Collision2D) })]
		[HarmonyPrefix]
		private static bool RainChord_HeadCollision_Prefix(RainChordRoamingState __instance, Collision2D collision)
		{
			return HandleRainChordHeadHit(__instance, collision?.collider != null ? collision.collider.transform : null, enforceCooldown: true);
		}

		private static bool HandleRainChordHeadHit(RainChordRoamingState state, Transform hitTransform, bool enforceCooldown)
		{
			if (!EnemyCoopSyncPatches.IsMultiplayerHost() || hitTransform == null)
				return true;

			RemoteDiverController remote = hitTransform.GetComponent<RemoteDiverController>() ?? hitTransform.GetComponentInParent<RemoteDiverController>();
			if (remote == null)
				return true;

			if (enforceCooldown)
			{
				float timer = (float)(RainChordHeadDmgTimerField?.GetValue(state) ?? 0f);
				if (timer < state.HeadCollisionDamageCooldown)
					return false;
				RainChordHeadDmgTimerField?.SetValue(state, 0f);
			}

			if (remote.IsAlive)
			{
				AIEntityController ctrl = ControllerField?.GetValue(state) as AIEntityController;
				Vector2 up = (ctrl?.EntityMovement as RainChordMovement)?.GetBodyPart(0)?.transform.up ?? Vector2.up;
				float kb = (float)(RainChordKnockbackField?.GetValue(state) ?? 10f);

				DamageSource src = new DamageSource("rain chord head collision")
				{
					DamageParameters = new DamageParameters
					{
						DamageType = DamageType.BLUNT,
						DamagingEntity = ctrl?.Entity,
						DamageKnockbackDirection = up * (UnityEngine.Random.Range(0, 2) == 0 ? 1f : -1f),
						DamageKnockbackIntensity = kb,
						DamagePoint = remote.transform.position
					}
				};
				remote.ReceiveDamage(state.HeadCollisionDamage, EntityAttributeID.HEALTH, src);
			}

			return false;
		}

		[HarmonyPatch(typeof(RainChordChasingState), nameof(RainChordChasingState.DevourPlayer))]
		[HarmonyPrefix]
		private static bool RainChord_DevourPlayer_Prefix(RainChordChasingState __instance)
		{
			if (!EnemyCoopSyncPatches.IsMultiplayerHost())
				return true;

			Collider2D trigger = RainChordDevourTriggerField?.GetValue(__instance) as Collider2D;
			Vector2 mouthPos = trigger != null ? (Vector2)trigger.transform.position : (Vector2)__instance.transform.position;

			PlayerController host = Singleton<PlayerController>.HasInstance() ? Singleton<PlayerController>.Instance : null;
			float hostSqr = (host != null && !host.IsDead)
				? ((Vector2)host.transform.position - mouthPos).sqrMagnitude
				: float.MaxValue;

			RemoteDiverController closestRemote = null;
			float remoteSqr = float.MaxValue;
			if (DiveSyncManager.Instance != null)
			{
				foreach (RemoteDiverController remote in DiveSyncManager.Instance.GetAllRemoteDivers())
				{
					if (remote == null || !remote.IsAlive) continue;
					float sqr = ((Vector2)remote.transform.position - mouthPos).sqrMagnitude;
					if (sqr < remoteSqr)
					{
						remoteSqr = sqr;
						closestRemote = remote;
					}
				}
			}

			if (closestRemote != null && remoteSqr < hostSqr)
			{
				AIEntityController ctrl = ControllerField?.GetValue(__instance) as AIEntityController;
				DamageSource src = new DamageSource("rain chord devour")
				{
					DamageParameters = new DamageParameters { DamagingEntity = ctrl?.Entity, DamageType = DamageType.BLUNT }
				};
				closestRemote.ReceiveDamage(99999, EntityAttributeID.HEALTH, src, ignoreResistance: true);
				(RainChordDevourSfxField?.GetValue(__instance) as StudioEventEmitter)?.Play();
				return false;
			}

			return true;
		}

		// =================================================================
		// 2. Spider: web touch/destroy sync + multi-diver chase & bite
		// =================================================================

		[HarmonyPatch(typeof(SpiderManager), nameof(SpiderManager.WebTouched))]
		[HarmonyPrefix]
		private static bool SpiderManager_WebTouched_Prefix(SpiderManager __instance, Vector2 contactPoint, Vector2 spawnPoint, int blessedSpiderIndex)
		{
			if (!EnemyCoopSyncPatches.IsMultiplayerClient())
				return true;

			NetworkManager.Instance.SendToHost(new WebTouchedMessage
			{
				Biome = (int)__instance._biome,
				ContactPosX = contactPoint.x,
				ContactPosY = contactPoint.y,
				SpawnPosX = spawnPoint.x,
				SpawnPosY = spawnPoint.y,
				BlessedSpiderIndex = blessedSpiderIndex,
				IsDestroyed = false
			}.ToNetMessage(), reliable: true);
			return false;
		}

		[HarmonyPatch(typeof(ProtoWebCoralManager), "Update")]
		[HarmonyPrefix]
		private static bool ProtoWebCoralManager_Update_HostMultiDiver_Prefix(ProtoWebCoralManager __instance)
		{
			if (!EnemyCoopSyncPatches.IsMultiplayerHost())
				return true;

			List<ProtoWebCoral> corals = WebCoralManagerListField?.GetValue(__instance) as List<ProtoWebCoral>;
			if (corals == null)
				return true;

			float activationDist = (float)(WebCoralManagerDistField?.GetValue(__instance) ?? 30f);
			float activationSqr = activationDist * activationDist;

			for (int i = 0; i < corals.Count; i++)
			{
				ProtoWebCoral coral = corals[i];
				if (coral == null) continue;

				float nearestSqr = CombatSyncManager.GetSqrDistanceToNearestLivingDiver(coral.transform.position);
				bool shouldBeActive = nearestSqr <= activationSqr;
				if (coral.gameObject.activeSelf != shouldBeActive)
					coral.gameObject.SetActive(shouldBeActive);
			}

			return false;
		}

		[HarmonyPatch(typeof(ProtoWebCoral), "OnTriggerEnter2D")]
		[HarmonyPrefix]
		private static bool ProtoWebCoral_OnTriggerEnter2D_Prefix(ProtoWebCoral __instance, Collider2D collision)
		{
			if (collision == null || !collision.gameObject.CompareTag("Player"))
				return true;

			NetworkManager net = NetworkManager.Instance;
			if (net == null || !net.IsConnected)
				return true;

			RemoteDiverController remote = collision.GetComponent<RemoteDiverController>() ?? collision.GetComponentInParent<RemoteDiverController>();
			if (remote != null)
			{
				// Never apply blessed web slow to local PlayerController when a RemoteDiver touches a coral.
				if (net.IsHost && remote.IsAlive && Singleton<DivingOrchestrator>.HasInstance())
				{
					BiomeEnum biome = WebCoralBiomeField != null ? (BiomeEnum)WebCoralBiomeField.GetValue(__instance) : BiomeEnum.WEB;
					Vector2 contact = collision.ClosestPoint(__instance.transform.position);
					TriggerHostWebForPeer(remote.PeerId, biome, contact, Vector2.zero, __instance.BlessedSpiderIndex, isDestroyed: false);
				}
				return false;
			}

			if (net.IsHost)
				_pendingWebTriggerPeerId = PeerInfo.HostPeerId;

			return true;
		}

		[HarmonyPatch(typeof(ProtoWebCoral), "OnTriggerEnter2D")]
		[HarmonyFinalizer]
		private static Exception ProtoWebCoral_OnTriggerEnter2D_Finalizer(Exception __exception)
		{
			_pendingWebTriggerPeerId = -1;
			return __exception;
		}

		[HarmonyPatch(typeof(SpiderManager), nameof(SpiderManager.WebDestroyed))]
		[HarmonyPrefix]
		private static bool SpiderManager_WebDestroyed_Prefix(SpiderManager __instance, Vector2 contactPoint, Vector2 spawnPoint, int blessedSpiderIndex)
		{
			// On Host, ignore duplicate WebDestroyed triggered by SharedObstacleSyncPatch.ApplyRemoteBreak
			// because Client's WebTouchedMessage(IsDestroyed=true) already alerted Spider with the Client's peerId.
			if (EnemyCoopSyncPatches.IsMultiplayerHost() && SharedObstacleSyncPatch.IsApplyingNetworkBreak)
				return false;

			if (EnemyCoopSyncPatches.IsMultiplayerHost() && !_applyingRemoteWebTouch)
				_pendingWebTriggerPeerId = PeerInfo.HostPeerId;

			if (!EnemyCoopSyncPatches.IsMultiplayerClient())
				return true;

			NetworkManager.Instance.SendToHost(new WebTouchedMessage
			{
				Biome = (int)__instance._biome,
				ContactPosX = contactPoint.x,
				ContactPosY = contactPoint.y,
				SpawnPosX = spawnPoint.x,
				SpawnPosY = spawnPoint.y,
				BlessedSpiderIndex = blessedSpiderIndex,
				IsDestroyed = true
			}.ToNetMessage(), reliable: true);
			return false;
		}

		[HarmonyPatch(typeof(SpiderManager), nameof(SpiderManager.WebDestroyed))]
		[HarmonyFinalizer]
		private static Exception SpiderManager_WebDestroyed_Finalizer(Exception __exception)
		{
			if (!_applyingRemoteWebTouch)
				_pendingWebTriggerPeerId = -1;
			return __exception;
		}

		[HarmonyPatch(typeof(SpiderController), nameof(SpiderController.WebTouched))]
		[HarmonyPrefix]
		private static void SpiderController_WebTouched_Attribution_Prefix(SpiderController __instance, Vector3 contactPoint)
		{
			if (!EnemyCoopSyncPatches.IsMultiplayerHost() || __instance == null)
				return;

			if (_pendingWebTriggerPeerId >= 0)
			{
				SpiderAggroPeerBySpiderId[__instance.GetInstanceID()] = _pendingWebTriggerPeerId;
				if (Plugin.VerboseEnemySyncLogs)
					SpecialLog.LogInfo($"[Spider] WebTouched on '{__instance.name}' attributed to peer {_pendingWebTriggerPeerId} at ({contactPoint.x:F1},{contactPoint.y:F1}).");
			}
		}

		[HarmonyPatch(typeof(SpiderController), nameof(SpiderController.WebTouched))]
		[HarmonyPostfix]
		private static void SpiderController_WebTouched_Pivot_Postfix(SpiderController __instance, Vector3 contactPoint)
		{
			if (!EnemyCoopSyncPatches.IsMultiplayerHost() || __instance == null || _pendingWebTriggerPeerId < 0)
				return;

			if (__instance.CurrentState == AIEntityControllerStateType.CHASE)
			{
				SpiderChasingState chase = __instance.GetState(AIEntityControllerStateType.CHASE) as SpiderChasingState;
				if (chase != null)
				{
					EntityPathSeeker seeker = AccessTools.Field(typeof(SpiderChasingState), "_pathSeeker")?.GetValue(chase) as EntityPathSeeker;
					seeker?.SearchPath((Vector2)contactPoint);
				}
			}
		}

		[HarmonyPatch(typeof(SpiderChasingState), nameof(SpiderChasingState.ExitState))]
		[HarmonyPostfix]
		private static void SpiderChase_ExitState_Postfix(SpiderChasingState __instance)
		{
			AIEntityController ctrl = ControllerField?.GetValue(__instance) as AIEntityController;
			if (ctrl != null)
				SpiderAggroPeerBySpiderId.Remove(ctrl.GetInstanceID());
		}

		public static void HandleHostWebTouched(int peerId, WebTouchedMessage msg)
		{
			TriggerHostWebForPeer(
				peerId,
				(BiomeEnum)msg.Biome,
				new Vector2(msg.ContactPosX, msg.ContactPosY),
				new Vector2(msg.SpawnPosX, msg.SpawnPosY),
				msg.BlessedSpiderIndex,
				msg.IsDestroyed);
		}

		private static void TriggerHostWebForPeer(int peerId, BiomeEnum biome, Vector2 contact, Vector2 spawn, int blessedSpiderIndex, bool isDestroyed)
		{
			if (!EnemyCoopSyncPatches.IsMultiplayerHost() || !Singleton<DivingOrchestrator>.HasInstance())
				return;

			var managers = Singleton<DivingOrchestrator>.Instance.EntityManager?.SpiderManagers;
			if (managers == null || !managers.TryGetValue(biome, out SpiderManager mgr) || mgr == null)
				return;

			bool prevWeb = _applyingRemoteWebTouch;
			bool prevChase = EnemyCoopSyncPatches.ChasingRemoteDiver;
			bool prevAlive = EnemyCoopSyncPatches.PretendLocalAlive;
			int prevPeer = _pendingWebTriggerPeerId;

			_applyingRemoteWebTouch = true;
			_pendingWebTriggerPeerId = peerId;
			EnemyCoopSyncPatches.ChasingRemoteDiver = true;
			EnemyCoopSyncPatches.PretendLocalAlive = true;
			try
			{
				if (isDestroyed)
					mgr.WebDestroyed(contact, spawn, blessedSpiderIndex);
				else
					mgr.WebTouched(contact, spawn, blessedSpiderIndex);
			}
			finally
			{
				_applyingRemoteWebTouch = prevWeb;
				_pendingWebTriggerPeerId = prevPeer;
				EnemyCoopSyncPatches.ChasingRemoteDiver = prevChase;
				EnemyCoopSyncPatches.PretendLocalAlive = prevAlive;
			}
		}

		private static RemoteDiverController ResolveSpiderRemoteTarget(SpiderChasingState state)
		{
			AIEntityController ctrl = ControllerField?.GetValue(state) as AIEntityController;
			if (ctrl != null && SpiderAggroPeerBySpiderId.TryGetValue(ctrl.GetInstanceID(), out int aggroPeerId))
			{
				if (aggroPeerId == PeerInfo.HostPeerId)
				{
					PlayerController host = Singleton<PlayerController>.HasInstance() ? Singleton<PlayerController>.Instance : null;
					if (host != null && !host.IsDead)
						return null; // Host disturbed the coral -> chase Host
				}
				else
				{
					RemoteDiverController blamed = DiveSyncManager.Instance?.GetRemoteDiver(aggroPeerId);
					if (blamed != null && blamed.IsAlive)
						return blamed; // Client disturbed the coral -> chase that Client
				}
			}

			Transform target = (ctrl?.EntityDetection?.Entities != null && ctrl.EntityDetection.Entities.Count > 0)
				? ctrl.EntityDetection.Entities[0]
				: CombatSyncManager.FindNearestLivingDiver(state.transform.position);

			RemoteDiverController remote = target != null ? target.GetComponentInParent<RemoteDiverController>() : null;
			return (remote != null && remote.IsAlive) ? remote : null;
		}

		[HarmonyPatch(typeof(SpiderChasingState), nameof(SpiderChasingState.UpdateState))]
		[HarmonyPriority(Priority.High)]
		[HarmonyPrefix]
		private static bool SpiderChase_Update_Prefix(SpiderChasingState __instance)
		{
			ActiveSpiderRemoteTarget = null;
			_hasSpiderPreUpdatePos = false;

			if (!EnemyCoopSyncPatches.IsMultiplayerHost())
				return true;

			RemoteDiverController remoteTarget = ResolveSpiderRemoteTarget(__instance);
			if (remoteTarget != null || _applyingRemoteWebTouch)
			{
				ActiveSpiderRemoteTarget = remoteTarget;
				EnemyCoopSyncPatches.ChasingRemoteDiver = true;
				EnemyCoopSyncPatches.PretendLocalAlive = true;

				Rigidbody2D rb = SpiderRigidbodyField?.GetValue(__instance) as Rigidbody2D;
				if (rb != null)
				{
					_spiderPreUpdatePos = rb.position;
					_hasSpiderPreUpdatePos = true;
				}
			}

			// Intercept grab trigger before GrabTeleportFix strips RemoteDiver, so Spider performs
			// a real native grab -> bite -> throw/execute -> ROAM sequence on the Client.
			float grabTimer = (float)(SpiderGrabTimerField?.GetValue(__instance) ?? 0f);
			float grabInvuln = (float)(SpiderGrabInvulnField?.GetValue(__instance) ?? 1f);
			if (grabTimer >= grabInvuln)
			{
				EntityTriggerDetectionBehaviour grabTrigger = SpiderGrabTriggerField?.GetValue(__instance) as EntityTriggerDetectionBehaviour;
				if (grabTrigger?.Entities != null && grabTrigger.Entities.Count > 0)
				{
					for (int i = 0; i < grabTrigger.Entities.Count; i++)
					{
						Transform t = grabTrigger.Entities[i];
						if (t == null) continue;
						RemoteDiverController remote = t.GetComponent<RemoteDiverController>() ?? t.GetComponentInParent<RemoteDiverController>();
						if (remote != null && remote.IsAlive)
						{
							SpiderController spider = ControllerField?.GetValue(__instance) as SpiderController;
							if (spider != null && TryStartHostRemoteSpiderGrab(spider, remote))
							{
								grabTrigger.Clear();
								return false;
							}
						}
					}
				}
			}

			return true;
		}

		[HarmonyPatch(typeof(SpiderChasingState), nameof(SpiderChasingState.UpdateState))]
		[HarmonyPostfix]
		private static void SpiderChase_Update_Postfix(SpiderChasingState __instance)
		{
			if (!EnemyCoopSyncPatches.IsMultiplayerHost() || ActiveSpiderRemoteTarget == null || !_hasSpiderPreUpdatePos)
				return;

			// Vanilla SpiderChasingState checks distance to Host (>10u => 12f warp catch-up speed).
			// When chasing a RemoteDiver within 10u, clamp step back down to native threat speed.
			Rigidbody2D rb = SpiderRigidbodyField?.GetValue(__instance) as Rigidbody2D;
			SpiderController spider = ControllerField?.GetValue(__instance) as SpiderController;
			if (rb == null || spider == null || spider.Entity == null)
				return;

			float distToRemote = Vector2.Distance(_spiderPreUpdatePos, ActiveSpiderRemoteTarget.transform.position);
			if (distToRemote > 10f)
				return;

			Vector2 step = rb.position - _spiderPreUpdatePos;
			float stepLen = step.magnitude;
			if (stepLen <= 0.0001f)
				return;

			int threatIdx = 0;
			if (SpiderBiomeField != null && Singleton<DivingOrchestrator>.HasInstance())
			{
				BiomeEnum biome = (BiomeEnum)SpiderBiomeField.GetValue(__instance);
				var managers = Singleton<DivingOrchestrator>.Instance.EntityManager?.SpiderManagers;
				if (managers != null && managers.TryGetValue(biome, out SpiderManager mgr) && mgr != null)
					threatIdx = Mathf.Clamp(mgr.ThreatLevel - 1, 0, spider.SpiderSpeedByThreatLevel.Length - 1);
			}

			float baseSpeed = (spider.SpiderSpeedByThreatLevel != null && spider.SpiderSpeedByThreatLevel.Length > 0)
				? spider.SpiderSpeedByThreatLevel[threatIdx]
				: 1.5f;
			float speedMult = spider.Entity.GetAttributeValue(EntityAttributeID.SPEED_MULT) / 100f;
			float timeScale = spider.Entity.TimeScale != null ? spider.Entity.TimeScale.Value / 100f : 1f;
			float maxStep = Mathf.Max(0.001f, baseSpeed * speedMult * GameFlowManager.DeltaTime * timeScale);

			if (stepLen > maxStep)
				rb.position = _spiderPreUpdatePos + (step / stepLen) * maxStep;
		}

		private static bool TryStartHostRemoteSpiderGrab(SpiderController spider, RemoteDiverController target)
		{
			if (SpiderPeerGrabCooldownUntil.TryGetValue(target.PeerId, out float cooldownUntil) && Time.time < cooldownUntil)
				return false;

			for (int i = 0; i < ActiveHostSpiderGrabs.Count; i++)
			{
				if (ActiveHostSpiderGrabs[i].Spider == spider || ActiveHostSpiderGrabs[i].PeerId == target.PeerId)
					return false;
			}

			SpiderLatchState latchState = spider.GetState(AIEntityControllerStateType.LATCH) as SpiderLatchState;
			if (latchState == null || spider.Entity?.Graphics == null)
				return false;

			int spiderNetId = EntityNetId.GetNetId(spider.Entity);
			if (spiderNetId <= 0)
				return false;

			spider.OnEnterLatchState();
			spider.EntityMovement?.ImmediateStop();
			spider.enabled = false;

			HostRemoteSpiderGrab grab = new HostRemoteSpiderGrab
			{
				Spider = spider,
				LatchState = latchState,
				Target = target,
				PeerId = target.PeerId,
				SpiderNetId = spiderNetId
			};

			grab.OnAnimEvent = eventName => OnHostSpiderGrabAnimEvent(grab, eventName);
			grab.OnAnimComplete = animName => OnHostSpiderGrabAnimComplete(grab, animName);

			EntityGraphics gfx = spider.Entity.Graphics;
			gfx.OnAnimationEventTriggered = (Action<string>)Delegate.Combine(gfx.OnAnimationEventTriggered, grab.OnAnimEvent);
			gfx.OnAnimationCompleteTriggered = (Action<string>)Delegate.Combine(gfx.OnAnimationCompleteTriggered, grab.OnAnimComplete);

			gfx.PlayAnimation(latchState.PlayerGrabAnimation, 0, false, false);
			(SpiderLatchGrabSfxField?.GetValue(latchState) as StudioEventEmitter)?.Play();

			ActiveHostSpiderGrabs.Add(grab);

			NetworkManager.Instance?.SendToPeer(target.PeerId, new SpiderGrabMessage
			{
				SpiderNetId = spiderNetId,
				TargetPeerId = target.PeerId,
				Action = SpiderGrabAction.StartGrab
			}.ToNetMessage(), reliable: true);

			if (Plugin.VerboseEnemySyncLogs)
				SpecialLog.LogInfo($"[SpiderGrab] Started grab on peer {target.PeerId} (hp={target.CurrentHealth}, eatDmg={latchState.EatDamage}, grabAnim={latchState.PlayerGrabAnimation}, throwAnim={latchState.PlayerThrowAnimation}).");
			return true;
		}

		public static void TickHostRemoteSpiderGrabs()
		{
			if (ActiveHostSpiderGrabs.Count == 0)
				return;

			for (int i = ActiveHostSpiderGrabs.Count - 1; i >= 0; i--)
			{
				HostRemoteSpiderGrab grab = ActiveHostSpiderGrabs[i];
				if (grab.Released || grab.Spider == null || grab.Spider.Entity == null || grab.Target == null || !grab.Target.IsAlive)
				{
					FinishHostSpiderGrab(grab, sendRelease: true);
					ActiveHostSpiderGrabs.RemoveAt(i);
					continue;
				}

				float dt = GameFlowManager.DeltaTime * (grab.Spider.Entity.TimeScale != null ? grab.Spider.Entity.TimeScale.Value / 100f : 1f);
				grab.Watchdog += dt;
				grab.GrabTimer += dt;

				if (grab.Watchdog > grab.LatchState.MaxLatchDuration)
				{
					FinishHostSpiderGrab(grab, sendRelease: true);
					ActiveHostSpiderGrabs.RemoveAt(i);
					continue;
				}

				if (!grab.Phase2Started && grab.GrabTimer >= grab.LatchState.GrabTimeBeforeAnim)
				{
					grab.Phase2Started = true;
					int remoteHp = grab.Target.CurrentHealth;
					string nextAnim = remoteHp <= 35 ? grab.LatchState.PlayerEatAnimation : grab.LatchState.PlayerThrowAnimation;
					grab.Spider.Entity.Graphics.PlayAnimation(nextAnim, 0, false, true);
					if (Plugin.VerboseEnemySyncLogs)
						SpecialLog.LogInfo($"[SpiderGrab] Phase2 anim='{nextAnim}' for peer {grab.PeerId} (hp={remoteHp}).");
				}
			}
		}

		private static void ApplyHostSpiderBiteDamage(HostRemoteSpiderGrab grab)
		{
			grab.DealtBiteDamage = true;
			int dmg = Mathf.Max(1, grab.LatchState.EatDamage);
			(SpiderLatchBiteSfxField?.GetValue(grab.LatchState) as StudioEventEmitter)?.Play();
			DamageSource src = new DamageSource("spider")
			{
				DamageParameters = new DamageParameters
				{
					DamagingEntity = grab.Spider.Entity,
					DamageType = DamageType.PIERCE,
					DamagePoint = grab.Target.transform.position
				}
			};
			CombatSyncManager.Instance?.SendMonsterDamageToPlayer(grab.PeerId, dmg, EntityAttributeID.HEALTH, src);
			NetworkManager.Instance?.SendToPeer(grab.PeerId, new SpiderGrabMessage
			{
				SpiderNetId = grab.SpiderNetId,
				TargetPeerId = grab.PeerId,
				Action = SpiderGrabAction.BiteVfx
			}.ToNetMessage(), reliable: true);
		}

		private static void OnHostSpiderGrabAnimEvent(HostRemoteSpiderGrab grab, string eventName)
		{
			if (grab.Released || grab.Spider == null || grab.Target == null)
				return;

			if (Plugin.VerboseEnemySyncLogs)
				SpecialLog.LogInfo($"[SpiderGrab] AnimEvent '{eventName}' for peer {grab.PeerId} (dealtBite={grab.DealtBiteDamage}).");

			if (eventName == "bite")
			{
				ApplyHostSpiderBiteDamage(grab);
				return;
			}

			if (eventName == "kill")
			{
				(SpiderLatchBiteSfxField?.GetValue(grab.LatchState) as StudioEventEmitter)?.Play();
				NetworkManager.Instance?.SendToPeer(grab.PeerId, new SpiderGrabMessage
				{
					SpiderNetId = grab.SpiderNetId,
					TargetPeerId = grab.PeerId,
					Action = SpiderGrabAction.Kill
				}.ToNetMessage(), reliable: true);

				DamageSource src = new DamageSource("spider")
				{
					DamageParameters = new DamageParameters { DamagingEntity = grab.Spider.Entity, DamageType = DamageType.PIERCE }
				};
				CombatSyncManager.Instance?.SendMonsterDamageToPlayer(grab.PeerId, 99999, EntityAttributeID.HEALTH, src, ignoreResistance: true);
				FinishHostSpiderGrab(grab, sendRelease: false);
				return;
			}

			if (eventName == "throw")
			{
				if (!grab.DealtBiteDamage)
					ApplyHostSpiderBiteDamage(grab);

				Vector2 up = grab.Spider.transform.up;
				NetworkManager.Instance?.SendToPeer(grab.PeerId, new SpiderGrabMessage
				{
					SpiderNetId = grab.SpiderNetId,
					TargetPeerId = grab.PeerId,
					Action = SpiderGrabAction.Throw,
					ThrowDirX = up.x,
					ThrowDirY = up.y,
					ThrowForce = grab.LatchState.PlayerThrowForce
				}.ToNetMessage(), reliable: true);
			}
		}

		private static void OnHostSpiderGrabAnimComplete(HostRemoteSpiderGrab grab, string animationName)
		{
			if (grab.Released)
				return;

			if (animationName == "release" || animationName == grab.LatchState.PlayerThrowAnimation || animationName == grab.LatchState.PlayerEatAnimation)
			{
				FinishHostSpiderGrab(grab, sendRelease: true);
			}
		}

		private static void FinishHostSpiderGrab(HostRemoteSpiderGrab grab, bool sendRelease)
		{
			if (grab.Released)
				return;

			grab.Released = true;
			SpiderPeerGrabCooldownUntil[grab.PeerId] = Time.time + 2.5f;

			if (sendRelease)
			{
				NetworkManager.Instance?.SendToPeer(grab.PeerId, new SpiderGrabMessage
				{
					SpiderNetId = grab.SpiderNetId,
					TargetPeerId = grab.PeerId,
					Action = SpiderGrabAction.Release
				}.ToNetMessage(), reliable: true);
			}

			if (grab.Spider != null)
			{
				if (grab.Spider.Entity?.Graphics != null)
				{
					EntityGraphics gfx = grab.Spider.Entity.Graphics;
					gfx.OnAnimationEventTriggered = (Action<string>)Delegate.Remove(gfx.OnAnimationEventTriggered, grab.OnAnimEvent);
					gfx.OnAnimationCompleteTriggered = (Action<string>)Delegate.Remove(gfx.OnAnimationCompleteTriggered, grab.OnAnimComplete);
					gfx.PlayAnimation("idle", 0, true, false);
				}

				grab.Spider.enabled = true;
				grab.Spider.ForceChangeState(AIEntityControllerStateType.ROAM);
			}
		}

		public static void HandleClientSpiderGrab(SpiderGrabMessage msg)
		{
			NetworkManager net = NetworkManager.Instance;
			if (net != null && msg.TargetPeerId > 0 && msg.TargetPeerId != net.LocalPeerId)
				return;

			PlayerController pc = Singleton<PlayerController>.HasInstance() ? Singleton<PlayerController>.Instance : null;
			if (pc == null)
				return;

			switch (msg.Action)
			{
				case SpiderGrabAction.StartGrab:
				{
					Entity spiderEntity = EntityNetId.ResolveEntity(msg.SpiderNetId);
					SpiderController spider = spiderEntity != null ? spiderEntity.GetComponent<SpiderController>() : null;
					SpiderLatchState latch = spider != null ? spider.GetState(AIEntityControllerStateType.LATCH) as SpiderLatchState : null;
					if (latch == null || latch.PlayerGrabParent == null)
						return;

					ReleaseClientSpiderGrab(applyThrow: false, throwDir: Vector2.zero, throwForce: 0f);
					_clientGrabLatchState = latch;
					_clientGrabSpiderNetId = msg.SpiderNetId;
					_clientGrabWatchdog = 0f;

					if (Singleton<GameFlowManager>.HasInstance())
						_clientGrabInputLock = Singleton<GameFlowManager>.Instance.SetLockLevel(InputLockLevel.SOFT_LOCKED);

					Rigidbody2D rb = pc.GetComponent<Rigidbody2D>();
					if (rb != null)
					{
						rb.bodyType = RigidbodyType2D.Kinematic;
						rb.linearVelocity = Vector2.zero;
					}

					Collider2D col = pc.GetComponent<Collider2D>();
					if (col != null)
						col.enabled = false;

					if (latch.GrabTargetIK != null)
						latch.GrabTargetIK.localPosition = latch.InitialGrabPosition;

					pc.transform.SetParent(latch.PlayerGrabParent);
					pc.transform.SetLocalPositionAndRotation(latch.PlayerGrabOffset, Quaternion.Euler(0f, 0f, latch.PlayerRotationOffset));
					(SpiderLatchGrabSfxField?.GetValue(latch) as StudioEventEmitter)?.Play();
					break;
				}

				case SpiderGrabAction.BiteVfx:
				{
					if (_clientGrabLatchState != null)
					{
						(SpiderLatchBiteSfxField?.GetValue(_clientGrabLatchState) as StudioEventEmitter)?.Play();
						GameObject vfx = SpiderLatchBiteVfxField?.GetValue(_clientGrabLatchState) as GameObject;
						if (vfx != null)
							UnityEngine.Object.Instantiate(vfx, pc.transform.position, Quaternion.identity);
					}
					break;
				}

				case SpiderGrabAction.Throw:
				{
					ReleaseClientSpiderGrab(applyThrow: true, throwDir: new Vector2(msg.ThrowDirX, msg.ThrowDirY), throwForce: msg.ThrowForce);
					break;
				}

				case SpiderGrabAction.Kill:
				{
					if (_clientGrabLatchState != null)
					{
						(SpiderLatchBiteSfxField?.GetValue(_clientGrabLatchState) as StudioEventEmitter)?.Play();
						GameObject vfx = SpiderLatchKillVfxField?.GetValue(_clientGrabLatchState) as GameObject;
						if (vfx != null)
							UnityEngine.Object.Instantiate(vfx, pc.transform.position, Quaternion.identity);
					}

					try
					{
						object skelAnim = AccessTools.Field(typeof(PlayerController), "_skeletonAnimation")?.GetValue(pc);
						object skel = skelAnim?.GetType().GetProperty("Skeleton")?.GetValue(skelAnim);
						skel?.GetType().GetMethod("SetAttachment", new[] { typeof(string), typeof(string) })?.Invoke(skel, new object[] { "Head", null });
					}
					catch { }

					ReleaseClientSpiderGrab(applyThrow: false, throwDir: Vector2.zero, throwForce: 0f);
					break;
				}

				case SpiderGrabAction.Release:
				{
					ReleaseClientSpiderGrab(applyThrow: false, throwDir: Vector2.zero, throwForce: 0f);
					break;
				}
			}
		}

		public static void TickClientSpiderGrab()
		{
			if (_clientGrabLatchState == null)
				return;

			PlayerController pc = Singleton<PlayerController>.HasInstance() ? Singleton<PlayerController>.Instance : null;
			if (pc == null || pc.IsDead || _clientGrabLatchState.PlayerGrabParent == null)
			{
				ReleaseClientSpiderGrab(applyThrow: false, throwDir: Vector2.zero, throwForce: 0f);
				return;
			}

			_clientGrabWatchdog += GameFlowManager.DeltaTime;
			if (_clientGrabWatchdog > _clientGrabLatchState.MaxLatchDuration + 1.5f)
			{
				ReleaseClientSpiderGrab(applyThrow: false, throwDir: Vector2.zero, throwForce: 0f);
				return;
			}

			if (pc.transform.parent != _clientGrabLatchState.PlayerGrabParent)
				pc.transform.SetParent(_clientGrabLatchState.PlayerGrabParent);

			pc.transform.SetLocalPositionAndRotation(
				_clientGrabLatchState.PlayerGrabOffset,
				Quaternion.Euler(0f, 0f, _clientGrabLatchState.PlayerRotationOffset));
		}

		private static void ReleaseClientSpiderGrab(bool applyThrow, Vector2 throwDir, float throwForce)
		{
			bool wasGrabbed = _clientGrabLatchState != null || _clientGrabInputLock != -1;
			_clientGrabLatchState = null;
			_clientGrabSpiderNetId = 0;
			_clientGrabWatchdog = 0f;

			if (!wasGrabbed)
				return;

			if (_clientGrabInputLock != -1 && Singleton<GameFlowManager>.HasInstance())
			{
				Singleton<GameFlowManager>.Instance.ReleaseLockLevel(_clientGrabInputLock);
				_clientGrabInputLock = -1;
			}

			PlayerController pc = Singleton<PlayerController>.HasInstance() ? Singleton<PlayerController>.Instance : null;
			if (pc == null)
				return;

			pc.transform.SetParent(null);

			Rigidbody2D rb = pc.GetComponent<Rigidbody2D>();
			if (rb != null)
			{
				rb.bodyType = RigidbodyType2D.Dynamic;
				if (applyThrow && throwForce > 0f)
					rb.AddForce(throwDir.normalized * throwForce);
			}

			Collider2D col = pc.GetComponent<Collider2D>();
			if (col != null)
				col.enabled = true;
		}

		[HarmonyPatch(typeof(SpiderChasingState), nameof(SpiderChasingState.UpdateState))]
		[HarmonyFinalizer]
		private static Exception SpiderChase_Update_Finalizer(Exception __exception)
		{
			ActiveSpiderRemoteTarget = null;
			_hasSpiderPreUpdatePos = false;
			EnemyCoopSyncPatches.ChasingRemoteDiver = false;
			EnemyCoopSyncPatches.PretendLocalAlive = false;
			return __exception;
		}

		// =================================================================
		// 3. TentacleGroup / TentacleDamageable: deterministic spawn, state & cut sync
		// =================================================================

		private static UnityEngine.Random.State _savedTentacleRngState;
		private static bool _hasSavedTentacleRng;

		[HarmonyPatch(typeof(TentacleGroup), "Start")]
		[HarmonyPrefix]
		private static void TentacleGroup_Start_Prefix(TentacleGroup __instance)
		{
			NetworkManager net = NetworkManager.Instance;
			if (net == null || !net.IsConnected || DiveTransitionManager.Instance == null)
				return;

			int diveSeed = DiveTransitionManager.Instance.ActiveDiveSeed;
			if (diveSeed == 0)
				return;

			_savedTentacleRngState = UnityEngine.Random.state;
			_hasSavedTentacleRng = true;

			Vector3 p = __instance.transform.position;
			unchecked
			{
				int h = diveSeed;
				h = h * 397 ^ Mathf.RoundToInt(p.x * 10f);
				h = h * 397 ^ Mathf.RoundToInt(p.y * 10f);
				UnityEngine.Random.InitState(h);
			}
		}

		[HarmonyPatch(typeof(TentacleGroup), "Start")]
		[HarmonyPostfix]
		private static void TentacleGroup_Start_Postfix()
		{
			if (_hasSavedTentacleRng)
			{
				UnityEngine.Random.state = _savedTentacleRngState;
				_hasSavedTentacleRng = false;
			}
		}

		[HarmonyPatch(typeof(KillerAlgaeChasingState), nameof(KillerAlgaeChasingState.OnTargetExitRange))]
		[HarmonyPrefix]
		private static bool KillerAlgae_OnTargetExitRange_Prefix(KillerAlgaeChasingState __instance)
		{
			if (!EnemyCoopSyncPatches.IsMultiplayerHost())
				return true;

			AIEntityController ctrl = ControllerField?.GetValue(__instance) as AIEntityController;
			if (ctrl?.EntityDetection?.Entities != null && ctrl.EntityDetection.Entities.Count > 0 && ctrl.EntityDetection.Entities[0] != null)
			{
				TentacleGroup group = AccessTools.Field(typeof(KillerAlgaeChasingState), "_tentacleGroup")?.GetValue(__instance) as TentacleGroup;
				group?.SetTargetEnteredRange(ctrl.EntityDetection.Entities[0]);
				return false;
			}

			return true;
		}

		[HarmonyPatch(typeof(TentacleGroup), nameof(TentacleGroup.SetTargetEnteredRange))]
		[HarmonyPostfix]
		private static void TentacleGroup_SetTargetEntered_Postfix(TentacleGroup __instance, Transform target)
		{
			if (_applyingRemoteTentacleState || !EnemyCoopSyncPatches.IsMultiplayerHost())
				return;

			int targetPeerId = PeerInfo.HostPeerId;
			if (target != null)
			{
				RemoteDiverController remote = target.GetComponent<RemoteDiverController>() ?? target.GetComponentInParent<RemoteDiverController>();
				if (remote != null)
					targetPeerId = remote.PeerId;
			}

			BroadcastTentacleGroupState(__instance, TentacleGroupAction.Chase, targetPeerId);
		}

		[HarmonyPatch(typeof(TentacleGroup), nameof(TentacleGroup.SetTargetExitedRange))]
		[HarmonyPostfix]
		private static void TentacleGroup_SetTargetExited_Postfix(TentacleGroup __instance)
		{
			if (_applyingRemoteTentacleState || !EnemyCoopSyncPatches.IsMultiplayerHost())
				return;

			BroadcastTentacleGroupState(__instance, TentacleGroupAction.Rest, -1);
		}

		[HarmonyPatch(typeof(TentacleGroup), nameof(TentacleGroup.RetractAll))]
		[HarmonyPostfix]
		private static void TentacleGroup_RetractAll_Postfix(TentacleGroup __instance)
		{
			if (_applyingRemoteTentacleState || !EnemyCoopSyncPatches.IsMultiplayerHost())
				return;

			BroadcastTentacleGroupState(__instance, TentacleGroupAction.RetractAll, -1);
		}

		[HarmonyPatch(typeof(TentacleGroup), nameof(TentacleGroup.KillAll))]
		[HarmonyPrefix]
		private static void TentacleGroup_KillAll_Prefix()
		{
			_inTentacleKillAll = true;
		}

		[HarmonyPatch(typeof(TentacleGroup), nameof(TentacleGroup.KillAll))]
		[HarmonyFinalizer]
		private static Exception TentacleGroup_KillAll_Finalizer(TentacleGroup __instance, Exception __exception)
		{
			_inTentacleKillAll = false;
			if (__exception == null && !_applyingRemoteTentacleState && EnemyCoopSyncPatches.IsMultiplayerHost())
				BroadcastTentacleGroupState(__instance, TentacleGroupAction.KillAll, -1);
			return __exception;
		}

		private static void BroadcastTentacleGroupState(TentacleGroup group, TentacleGroupAction action, int targetPeerId)
		{
			if (group == null)
				return;

			NetworkManager.Instance?.Broadcast(new TentacleGroupStateMessage
			{
				GroupPosX = group.transform.position.x,
				GroupPosY = group.transform.position.y,
				Action = action,
				TargetPeerId = targetPeerId
			}.ToNetMessage(), reliable: true);
		}

		public static void HandleClientTentacleGroupState(TentacleGroupStateMessage msg)
		{
			Vector2 groupPos = new Vector2(msg.GroupPosX, msg.GroupPosY);
			TentacleGroup targetGroup = FindTentacleGroupNear(groupPos);
			if (targetGroup == null)
				return;

			_applyingRemoteTentacleState = true;
			try
			{
				switch (msg.Action)
				{
					case TentacleGroupAction.Chase:
					{
						Transform target = ResolveDiverTransformByPeerId(msg.TargetPeerId);
						if (target != null)
							targetGroup.SetTargetEnteredRange(target);
						break;
					}

					case TentacleGroupAction.Rest:
						targetGroup.SetTargetExitedRange();
						break;

					case TentacleGroupAction.RetractAll:
						targetGroup.RetractAll();
						break;

					case TentacleGroupAction.KillAll:
						targetGroup.KillAll(new DamageSource("SyncedFoam"), true);
						break;
				}
			}
			finally
			{
				_applyingRemoteTentacleState = false;
			}
		}

		private static TentacleGroup FindTentacleGroupNear(Vector2 pos)
		{
			TentacleGroup bestActive = null;
			float bestActiveSqr = 6.25f;
			TentacleGroup bestFallback = null;
			float bestFallbackSqr = 6.25f;

			foreach (TentacleGroup group in UnityEngine.Object.FindObjectsByType<TentacleGroup>(FindObjectsInactive.Include, FindObjectsSortMode.None))
			{
				if (group == null) continue;
				float sqr = ((Vector2)group.transform.position - pos).sqrMagnitude;
				if (sqr >= 6.25f) continue;

				List<Tentacle> list = TentacleListField?.GetValue(group) as List<Tentacle>;
				bool populatedActive = group.gameObject.activeInHierarchy && list != null && list.Count > 0;
				if (populatedActive)
				{
					if (sqr < bestActiveSqr)
					{
						bestActiveSqr = sqr;
						bestActive = group;
					}
				}
				else if (sqr < bestFallbackSqr)
				{
					bestFallbackSqr = sqr;
					bestFallback = group;
				}
			}

			return bestActive != null ? bestActive : bestFallback;
		}

		private static Transform ResolveDiverTransformByPeerId(int peerId)
		{
			NetworkManager net = NetworkManager.Instance;
			if (net != null && peerId == net.LocalPeerId)
				return Singleton<PlayerController>.HasInstance() ? Singleton<PlayerController>.Instance.transform : null;

			RemoteDiverController remote = DiveSyncManager.Instance?.GetRemoteDiver(peerId);
			return remote != null ? remote.transform : null;
		}

		[HarmonyPatch(typeof(Tentacle), nameof(Tentacle.Die))]
		[HarmonyPrefix]
		private static void Tentacle_Die_Prefix(Tentacle __instance, out bool __state)
		{
			__state = !(bool)(TentacleIsDeadField?.GetValue(__instance) ?? false);
		}

		[HarmonyPatch(typeof(Tentacle), nameof(Tentacle.Die))]
		[HarmonyPostfix]
		private static void Tentacle_Die_Postfix(Tentacle __instance, bool __state)
		{
			if (!__state || _applyingRemoteTentacleCut || _inTentacleKillAll || __instance == null)
				return;

			NetworkManager net = NetworkManager.Instance;
			if (net == null || !net.IsConnected)
				return;

			TentacleGroup group = (TentacleParentGroupField?.GetValue(__instance) as TentacleGroup)
				?? __instance.GetComponentInParent<TentacleGroup>();
			if (group == null)
			{
				SpecialLog.LogWarning($"Tentacle.Die: could not resolve parent TentacleGroup for '{__instance.name}'.");
				return;
			}

			List<Tentacle> list = TentacleListField?.GetValue(group) as List<Tentacle>;
			if (list == null)
				return;

			int idx = list.IndexOf(__instance);
			if (idx < 0)
				return;

			NetMessage packet = new TentacleCutMessage
			{
				GroupPosX = group.transform.position.x,
				GroupPosY = group.transform.position.y,
				TentacleIndex = idx
			}.ToNetMessage();

			if (net.IsHost)
				net.Broadcast(packet, reliable: true);
			else
				net.SendToHost(packet, reliable: true);

			if (Plugin.VerboseEnemySyncLogs)
				SpecialLog.LogInfo($"Sent TentacleCut (idx={idx}, group={group.transform.position.x:F1},{group.transform.position.y:F1}).");
		}

		public static void HandleTentacleCut(int peerId, NetMessage message)
		{
			TentacleCutMessage msg = TentacleCutMessage.FromPayload(message.Payload);
			TentacleGroup group = FindTentacleGroupNear(new Vector2(msg.GroupPosX, msg.GroupPosY));
			if (group == null)
			{
				SpecialLog.LogWarning($"HandleTentacleCut(peer={peerId}): no TentacleGroup near ({msg.GroupPosX:F1},{msg.GroupPosY:F1}).");
			}
			else
			{
				_applyingRemoteTentacleCut = true;
				try
				{
					List<Tentacle> list = TentacleListField?.GetValue(group) as List<Tentacle>;
					if (list != null && msg.TentacleIndex >= 0 && msg.TentacleIndex < list.Count && list[msg.TentacleIndex] != null)
					{
						Tentacle target = list[msg.TentacleIndex];
						bool wasDead = (bool)(TentacleIsDeadField?.GetValue(target) ?? false);
						DamageSource cutSrc = new DamageSource("SyncedCut")
						{
							DamageParameters = new DamageParameters { DamageType = DamageType.SLASH }
						};

						target.Die(cutSrc);

						if (!target.gameObject.activeInHierarchy && target.LineRenderer != null)
							target.LineRenderer.positionCount = 1;

						if (Plugin.VerboseEnemySyncLogs)
							SpecialLog.LogInfo($"HandleTentacleCut(peer={peerId}): applied idx={msg.TentacleIndex}/{list.Count} on '{group.name}' (active={target.gameObject.activeInHierarchy}, wasDead={wasDead}).");
					}
					else
					{
						SpecialLog.LogWarning($"HandleTentacleCut(peer={peerId}): index {msg.TentacleIndex} out of range (count={list?.Count ?? -1}, groupActive={group.gameObject.activeInHierarchy}).");
					}
				}
				finally
				{
					_applyingRemoteTentacleCut = false;
				}
			}

			if (NetworkManager.Instance != null && NetworkManager.Instance.IsHost)
				NetworkManager.Instance.Broadcast(message, peerId, reliable: true);
		}

		// =================================================================
		// 4. MineController: detonation sync
		// =================================================================

		[HarmonyPatch(typeof(MineController), "OnTriggerEnter2D")]
		[HarmonyPrefix]
		private static bool MineController_OnTriggerEnter2D_Prefix(MineController __instance, Collider2D other)
		{
			if (_applyingRemoteMine || other == null)
				return true;

			NetworkManager net = NetworkManager.Instance;
			if (net == null || !net.IsConnected)
				return true;

			if (!other.CompareTag("Player"))
				return false;

			// On Client, only local PlayerController detonates mines
			if (!net.IsHost && other.GetComponentInParent<PlayerController>() == null)
				return false;

			NetMessage packet = new MineDetonatedMessage
			{
				PosX = __instance.transform.position.x,
				PosY = __instance.transform.position.y
			}.ToNetMessage();

			if (net.IsHost)
				net.Broadcast(packet, reliable: true);
			else
				net.SendToHost(packet, reliable: true);

			return true;
		}

		public static void HandleMineDetonated(int peerId, NetMessage message)
		{
			MineDetonatedMessage msg = MineDetonatedMessage.FromPayload(message.Payload);
			Vector2 pos = new Vector2(msg.PosX, msg.PosY);

			_applyingRemoteMine = true;
			try
			{
				foreach (MineController mine in UnityEngine.Object.FindObjectsByType<MineController>(FindObjectsSortMode.None))
				{
					if (mine == null || Vector2.Distance(mine.transform.position, pos) > 1.5f)
						continue;

					if (mine.explosion != null)
						UnityEngine.Object.Instantiate(mine.explosion, mine.transform.position, mine.transform.rotation);
					UnityEngine.Object.Destroy(mine.gameObject);
					break;
				}
			}
			finally
			{
				_applyingRemoteMine = false;
			}

			if (NetworkManager.Instance != null && NetworkManager.Instance.IsHost)
				NetworkManager.Instance.Broadcast(message, peerId, reliable: true);
		}

		// =================================================================
		// 5. SanityLeech & HandRain remote-diver latching + Client knife-off
		// =================================================================

		[HarmonyPatch(typeof(HandRainLatchingState), nameof(HandRainLatchingState.EnterState))]
		[HarmonyPrefix]
		private static bool HandRainLatch_EnterState_Prefix(HandRainLatchingState __instance, ref bool __result)
		{
			AIEntityController ctrl = ControllerField?.GetValue(__instance) as AIEntityController;
			if (ctrl == null || ctrl.EntityDetection == null || ctrl.EntityDetection.Entities.Count == 0)
			{
				ctrl?.ChangeState(AIEntityControllerStateType.CHASE);
				__result = false;
				return false;
			}

			Transform target = ctrl.EntityDetection.Entities[0];
			if (target == null)
			{
				ctrl.ChangeState(AIEntityControllerStateType.CHASE);
				__result = false;
				return false;
			}

			RemoteDiverController remote = target.GetComponent<RemoteDiverController>() ?? target.GetComponentInParent<RemoteDiverController>();
			if (remote != null)
			{
				if (EnemyCoopSyncPatches.IsMultiplayerHost() && remote.IsAlive)
				{
					TryStartRemoteHandLatch(__instance, ctrl, remote);
				}
				else
				{
					ctrl.ChangeState(AIEntityControllerStateType.ROAM);
				}
				__result = false;
				return false;
			}

			if (target.GetComponent<PlayerController>() == null)
			{
				ctrl.ChangeState(AIEntityControllerStateType.CHASE);
				__result = false;
				return false;
			}

			return true;
		}

		public static void TryStartRemoteLeechLatch(LeechLatchState state, AIEntityController ctrl, RemoteDiverController target)
		{
			Vector3 offset = state.LatchingAnchorTransform != null
				? new Vector3(-state.LatchingAnchorTransform.localPosition.x, -state.LatchingAnchorTransform.localPosition.y, 0f)
				: Vector3.zero;

			StartRemoteLatch(new RemoteLatchEntry
			{
				Controller = ctrl,
				DamageProcessor = state.LeechDamageProcessor,
				RigidBody = state.LeechRigidbody,
				Target = target,
				PeerId = target.PeerId,
				TickRate = Mathf.Max(0.25f, state.LeechDamageTickRate),
				DamagePerTick = Mathf.Max(1, state.LeechDamagePerTick),
				DrainHealth = state.LeechDrainHealth,
				DrainSanity = true,
				SourceName = "sanity leech",
				LocalOffset = offset,
				OriginalScale = ctrl.transform.localScale,
				LatchedSfx = state.LatchedSoundEmitter
			}, state.LatchedScale);
		}

		private static void TryStartRemoteHandLatch(HandRainLatchingState state, AIEntityController ctrl, RemoteDiverController target)
		{
			// Only one Hand of Rain can latch onto a diver at a time (matches native PlayerController.AttachRainHand)
			for (int i = 0; i < ActiveRemoteLatches.Count; i++)
			{
				if (ActiveRemoteLatches[i].PeerId == target.PeerId && ActiveRemoteLatches[i].SourceName == "hand of rain")
				{
					ctrl.ChangeState(AIEntityControllerStateType.CHASE);
					return;
				}
			}

			Vector3 offset = state.LatchingAnchorTransform != null
				? new Vector3(-state.LatchingAnchorTransform.localPosition.x, -state.LatchingAnchorTransform.localPosition.y, 0f)
				: Vector3.zero;

			StartRemoteLatch(new RemoteLatchEntry
			{
				Controller = ctrl,
				DamageProcessor = state.DamageProcessor,
				RigidBody = state.Rigidbody,
				Target = target,
				PeerId = target.PeerId,
				TickRate = Mathf.Max(0.25f, state.DamageTickRate),
				DamagePerTick = Mathf.Max(1, state.DamagePerTick),
				DrainHealth = true,
				DrainSanity = false,
				SourceName = "hand of rain",
				LocalOffset = offset,
				OriginalScale = ctrl.transform.localScale,
				LatchedSfx = state.LatchedSoundEmitter
			}, state.LatchedScale);
		}

		private static void StartRemoteLatch(RemoteLatchEntry entry, float latchedScale)
		{
			if (entry.Controller == null || entry.Target == null)
				return;

			for (int i = 0; i < ActiveRemoteLatches.Count; i++)
			{
				if (ActiveRemoteLatches[i].Controller == entry.Controller)
					return;
			}

			ED.Basics.Attribute grip = entry.Controller.Entity?.GetAttribute(EntityAttributeID.GRIP);
			if (grip != null)
				entry.Controller.Entity.SetAttributeValue(EntityAttributeID.GRIP, grip.Max);

			if (entry.RigidBody != null)
			{
				entry.RigidBody.linearVelocity = Vector2.zero;
				entry.RigidBody.bodyType = RigidbodyType2D.Kinematic;
			}

			foreach (Collider2D col in entry.Controller.GetComponents<Collider2D>())
				col.enabled = false;

			entry.Controller.EntityDetection.AutomaticDetection = false;
			entry.Controller.enabled = false;
			entry.Controller.transform.localScale = new Vector3(latchedScale, latchedScale, 1f);
			entry.Controller.Entity?.Graphics?.PlayAnimation("attached", 0, true);
			if (entry.LatchedSfx != null && !entry.LatchedSfx.IsActive)
				entry.LatchedSfx.Play();

			ActiveRemoteLatches.Add(entry);
		}

		public static void TickHostRemoteLatches()
		{
			if (ActiveRemoteLatches.Count == 0)
				return;

			for (int i = ActiveRemoteLatches.Count - 1; i >= 0; i--)
			{
				RemoteLatchEntry entry = ActiveRemoteLatches[i];
				if (entry.Controller == null || entry.Controller.Entity == null || entry.Controller.CurrentState == AIEntityControllerStateType.DEATH)
				{
					ActiveRemoteLatches.RemoveAt(i);
					continue;
				}

				int grip = entry.Controller.Entity.GetAttributeValue(EntityAttributeID.GRIP);
				int hp = entry.Controller.Entity.GetAttributeValue(EntityAttributeID.HEALTH);
				if (grip <= 0 || hp <= 0)
				{
					ReleaseRemoteLatch(entry, killCreature: true);
					ActiveRemoteLatches.RemoveAt(i);
					continue;
				}

				if (entry.Target == null || !entry.Target.IsAlive)
				{
					ReleaseRemoteLatch(entry, killCreature: false);
					ActiveRemoteLatches.RemoveAt(i);
					continue;
				}

				entry.Controller.transform.position = entry.Target.transform.position + entry.LocalOffset;
				entry.Controller.transform.rotation = Quaternion.identity;

				float timeScale = entry.Controller.Entity.TimeScale != null
					? entry.Controller.Entity.TimeScale.Value / 100f
					: 1f;
				entry.DamageTimer += GameFlowManager.DeltaTime * timeScale;

				if (entry.DamageTimer >= entry.TickRate)
				{
					entry.DamageTimer = 0f;
					DamageSource src = new DamageSource(entry.SourceName)
					{
						DamageParameters = new DamageParameters
						{
							DamagingEntity = entry.Controller.Entity,
							DamageType = DamageType.GENERIC,
							DamagePoint = entry.Target.transform.position
						}
					};

					if (entry.DrainHealth)
						CombatSyncManager.Instance?.SendMonsterDamageToPlayer(entry.PeerId, entry.DamagePerTick, EntityAttributeID.HEALTH, src, ignoreResistance: true);
					if (entry.DrainSanity)
						CombatSyncManager.Instance?.SendMonsterDamageToPlayer(entry.PeerId, entry.DamagePerTick, EntityAttributeID.SANITY, src, ignoreResistance: true);
				}
			}
		}

		private static void ReleaseRemoteLatch(RemoteLatchEntry entry, bool killCreature)
		{
			if (entry.LatchedSfx != null)
				entry.LatchedSfx.Stop();

			if (entry.Controller == null)
				return;

			entry.Controller.transform.localScale = entry.OriginalScale;
			entry.Controller.enabled = true;

			if (killCreature)
			{
				if (entry.DamageProcessor != null)
					entry.DamageProcessor.Die(new DamageSource("knife"));
				else
					entry.Controller.ForceChangeState(AIEntityControllerStateType.DEATH);
				return;
			}

			foreach (Collider2D col in entry.Controller.GetComponents<Collider2D>())
				col.enabled = true;

			if (entry.RigidBody != null)
				entry.RigidBody.bodyType = RigidbodyType2D.Dynamic;

			if (entry.Controller.EntityDetection != null)
				entry.Controller.EntityDetection.AutomaticDetection = true;

			entry.Controller.ChangeState(AIEntityControllerStateType.ROAM);
		}

		public static void HandleHostDamageLatchedLeeches(int peerId, DamageLatchedLeechesMessage msg)
		{
			if (!EnemyCoopSyncPatches.IsMultiplayerHost())
				return;

			for (int i = ActiveRemoteLatches.Count - 1; i >= 0; i--)
			{
				RemoteLatchEntry entry = ActiveRemoteLatches[i];
				if (entry.PeerId != peerId || entry.Controller == null)
					continue;

				if (msg.KillAll)
				{
					ReleaseRemoteLatch(entry, killCreature: true);
					ActiveRemoteLatches.RemoveAt(i);
					continue;
				}

				if (entry.DamageProcessor != null)
					entry.DamageProcessor.ReceiveDamage(Mathf.Max(1, (int)msg.GripDamage), EntityAttributeID.HEALTH, new DamageSource("knife"));
				else
					entry.Controller.Entity?.AddAttributeValue(EntityAttributeID.GRIP, -Mathf.Max(1, (int)msg.GripDamage));

				break; // matches native PlayerController.DamageLeeches hitting index 0
			}
		}

		[HarmonyPatch(typeof(PlayerController), nameof(PlayerController.DamageLeeches))]
		[HarmonyPostfix]
		private static void PlayerController_DamageLeeches_Client_Postfix(float gripDamage)
		{
			if (!EnemyCoopSyncPatches.IsMultiplayerClient())
				return;

			NetworkManager.Instance.SendToHost(new DamageLatchedLeechesMessage
			{
				GripDamage = gripDamage,
				KillAll = false
			}.ToNetMessage(), reliable: true);
		}

		[HarmonyPatch(typeof(PlayerController), nameof(PlayerController.KillAllLeeches))]
		[HarmonyPostfix]
		private static void PlayerController_KillAllLeeches_Client_Postfix()
		{
			if (!EnemyCoopSyncPatches.IsMultiplayerClient())
				return;

			NetworkManager.Instance.SendToHost(new DamageLatchedLeechesMessage
			{
				GripDamage = 9999f,
				KillAll = true
			}.ToNetMessage(), reliable: true);
		}
	}

	[HarmonyPatch(typeof(EntityPathSeeker))]
	internal static class EntityPathSeeker_SpiderRedirect_Patch
	{
		[HarmonyPatch(nameof(EntityPathSeeker.SearchPath), new[] { typeof(Vector2) })]
		[HarmonyPrefix]
		private static void SearchPath1_Prefix(ref Vector2 destination)
		{
			RedirectDestination(ref destination);
		}

		[HarmonyPatch(nameof(EntityPathSeeker.SearchPath), new[] { typeof(Vector2), typeof(Vector2) })]
		[HarmonyPrefix]
		private static void SearchPath2_Prefix(ref Vector2 destination)
		{
			RedirectDestination(ref destination);
		}

		private static void RedirectDestination(ref Vector2 destination)
		{
			RemoteDiverController remote = SpecialEnemiesSyncPatches.ActiveSpiderRemoteTarget;
			if (remote == null || !remote.IsAlive)
				return;

			PlayerController host = Singleton<PlayerController>.HasInstance() ? Singleton<PlayerController>.Instance : null;
			if (host == null)
				return;

			Vector2 hostPos = host.transform.position;
			if ((destination - hostPos).sqrMagnitude <= 0.25f)
				destination = remote.transform.position;
		}
	}

	[HarmonyPatch]
	internal static class DeterministicSceneEvents_Patch
	{
		private static UnityEngine.Random.State _savedRngState;
		private static bool _hasSavedRng;

		private static void PushDeterministicSeed(Component target)
		{
			_hasSavedRng = false;
			NetworkManager net = NetworkManager.Instance;
			if (net == null || !net.IsConnected || DiveTransitionManager.Instance == null || target == null)
				return;

			int diveSeed = DiveTransitionManager.Instance.ActiveDiveSeed;
			if (diveSeed == 0)
				return;

			_savedRngState = UnityEngine.Random.state;
			_hasSavedRng = true;

			Vector3 p = target.transform.position;
			string name = target.gameObject.name ?? string.Empty;
			unchecked
			{
				int h = diveSeed;
				h = h * 397 ^ Mathf.RoundToInt(p.x * 10f);
				h = h * 397 ^ Mathf.RoundToInt(p.y * 10f);
				h = h * 397 ^ name.GetHashCode();
				UnityEngine.Random.InitState(h);
			}
		}

		private static void PopDeterministicSeed()
		{
			if (_hasSavedRng)
			{
				UnityEngine.Random.state = _savedRngState;
				_hasSavedRng = false;
			}
		}

		[HarmonyPatch(typeof(ChanceToEnable), "Start")]
		[HarmonyPrefix]
		private static void ChanceToEnable_Start_Prefix(ChanceToEnable __instance)
		{
			PushDeterministicSeed(__instance);
		}

		[HarmonyPatch(typeof(ChanceToEnable), "Start")]
		[HarmonyPostfix]
		private static void ChanceToEnable_Start_Postfix()
		{
			PopDeterministicSeed();
		}

		[HarmonyPatch(typeof(EnableChildCount), "Start")]
		[HarmonyPrefix]
		private static void EnableChildCount_Start_Prefix(EnableChildCount __instance)
		{
			PushDeterministicSeed(__instance);
		}

		[HarmonyPatch(typeof(EnableChildCount), "Start")]
		[HarmonyPostfix]
		private static void EnableChildCount_Start_Postfix()
		{
			PopDeterministicSeed();
		}

		[HarmonyPatch(typeof(GameEventTrigger), "OnTriggerEnter2D")]
		[HarmonyPrefix]
		private static bool GameEventTrigger_OnTriggerEnter2D_Prefix(Collider2D other)
		{
			if (other == null || !Singleton<PlayerController>.HasInstance() || Singleton<PlayerController>.Instance == null)
				return false;

			return other.GetComponentInParent<PlayerController>() == Singleton<PlayerController>.Instance;
		}
	}
}