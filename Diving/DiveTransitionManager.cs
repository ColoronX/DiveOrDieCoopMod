using System;
using System.Collections;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using BepInEx.Logging;
using DiveOrDieCoop.Hub;
using DiveOrDieCoop.Networking;
using DiveOrDieCoop.Networking.Protocol;
using DRS.Patterns;
using ED.Basics;
using ED.Diving;
using ED.Hub;
using HarmonyLib;
using UnityEngine;
using UnityEngine.InputSystem;
using UnityEngine.SceneManagement;

namespace DiveOrDieCoop.Diving
{
	public sealed class DiveTransitionManager : MonoBehaviour
	{
		public static DiveTransitionManager Instance { get; private set; }
		public static bool IsLaunchingSynchronizedDive { get; private set; }

		public DiveStatus LocalStatus { get; private set; } = DiveStatus.InHub;
		public bool IsPerformingFinalOutro { get; private set; }
		public bool IsLocalReady { get; private set; }
		public Transform ActiveSpectatorTarget { get; private set; }
		public bool IsSpectating =>
			this.LocalStatus != DiveStatus.Active &&
			this.LocalStatus != DiveStatus.InHub &&
			!this.IsPerformingFinalOutro;

		public bool IsPeerSpectating(int peerId)
		{
			return this._peerStatuses.TryGetValue(peerId, out DiveStatus status) &&
				(status == DiveStatus.Dead || status == DiveStatus.Surfaced);
		}

		public readonly Dictionary<int, bool> PeerReadyStates =
			new Dictionary<int, bool>();

		public readonly Dictionary<int, string> PeerSurvivorClaims =
			new Dictionary<int, string>();

		public readonly Dictionary<int, string> PeerSurfaceSpotSelections =
			new Dictionary<int, string>();

		private readonly Dictionary<int, DiveStatus> _peerStatuses =
			new Dictionary<int, DiveStatus>();

		public int ActiveDiveSeed { get; private set; }
		public string ActiveSurfaceSpotId { get; private set; } = "Default";

		public string ClaimedSurvivorId { get; set; } = string.Empty;

		public SurvivorData LocalClaimedSurvivor { get; set; }

		private static readonly FieldInfo MainCamBrainField =
			AccessTools.Field(typeof(MainVirtualCameraManager), "_mainCinemachineBrain");
		private static readonly FieldInfo MainVcamField =
			AccessTools.Field(typeof(MainVirtualCameraManager), "_mainVirtualCamera");
		internal static readonly FieldInfo EntranceVcamField =
			AccessTools.Field(typeof(ProtoEntrance), "VirtualCamera");

		private static PropertyInfo _brainActiveVcamProp;
		private static PropertyInfo _vcamFollowProp;
		private static PropertyInfo _vcamLookAtProp;

		private NetworkManager _subscribedNetworkManager;
		private ManualLogSource _log;
		private string _spectatorBannerText = string.Empty;
		private SurfaceTrigger _pendingSurfaceTrigger;
		private int _spectatorPeerId = -1;
		private int _lastLoggedSpectatorPeerId = -2;
		private float _spectatorAtmoTimer;
		private ProtoEntrance[] _cachedEntrances;
		private Collider2D[][] _cachedEntranceColliders;
		private Component[] _cachedEntranceVcams;
		private readonly HashSet<SpriteRenderer> _spectatorFadedRenderers = new HashSet<SpriteRenderer>();
		private readonly HashSet<SpriteRenderer> _spectatorCurrentlyHidden = new HashSet<SpriteRenderer>();
		private readonly List<SpriteRenderer> _spectatorRestoredScratch = new List<SpriteRenderer>(16);
		private readonly HashSet<GameObject> _spectatorActivatedVcams = new HashSet<GameObject>();
		private readonly HashSet<GameObject> _spectatorActiveVcamsScratch = new HashSet<GameObject>();
		private readonly List<GameObject> _spectatorVcamRemoveScratch = new List<GameObject>(8);
		private readonly HashSet<GameObject> _spectatorActivatedObjects = new HashSet<GameObject>();
		private readonly HashSet<GameObject> _spectatorActiveObjectsScratch = new HashSet<GameObject>();
		private readonly HashSet<GameObject> _spectatorDeactivatedObjects = new HashSet<GameObject>();
		private readonly HashSet<GameObject> _spectatorDeactiveObjectsScratch = new HashSet<GameObject>();
		private readonly List<GameObject> _spectatorObjRemoveScratch = new List<GameObject>(16);
		private static readonly FieldInfo PlayerVisionLightField =
			AccessTools.Field(typeof(PlayerController), "_visionLight");
		private GameObject _spectatorWakeDetector;
		private Transform _activeSpectatorVision;
		private static FieldInfo _brainUpdateMethodField;
		private GameObject _spectatorCameraProxy;
		private Transform _spectatorProxyTarget;
		private object _origBrainUpdateMethod;
		private bool _hasOrigBrainUpdateMethod;
		private UnityEngine.Object _overriddenExtraVcam;
		private Transform _overriddenExtraVcamOrigFollow;
		private Transform _overriddenExtraVcamOrigLookAt;

		internal bool IsSpectatorManagedVcam(GameObject vcamGo)
		{
			return this.IsSpectating && vcamGo != null && this._spectatorActivatedVcams.Contains(vcamGo);
		}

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

			this._log =
				BepInEx.Logging.Logger.CreateLogSource(
					PluginInfo.NAME + ".Transition");

			SceneManager.sceneLoaded += this.OnSceneLoaded;
		}

		private void OnSceneLoaded(Scene scene, LoadSceneMode mode)
		{
			if (scene.name == "_Diving")
			{
				this.LocalStatus = DiveStatus.Active;
				this.IsPerformingFinalOutro = false;
				this._spectatorBannerText = string.Empty;
				this._pendingSurfaceTrigger = null;
				this._spectatorPeerId = -1;
				this._lastLoggedSpectatorPeerId = -2;
				this.ActiveSpectatorTarget = null;
				this._cachedEntrances = null;
				this._cachedEntranceColliders = null;
				this._cachedEntranceVcams = null;
				this._spectatorFadedRenderers.Clear();
				this._spectatorActivatedVcams.Clear();
				this.DestroySpectatorHelpers();

				this.BroadcastStatus(DiveStatus.Active);
			}
			else if (scene.name == "_Hub" || scene.name == "MainMenu" || scene.name == "_MainMenu")
			{
				this.LocalStatus = DiveStatus.InHub;
				this.IsLocalReady = false;
				this.IsPerformingFinalOutro = false;
				this._spectatorBannerText = string.Empty;
				this._pendingSurfaceTrigger = null;
				this.ClaimedSurvivorId = string.Empty;

				this.PeerReadyStates.Clear();
				this.PeerSurvivorClaims.Clear();
				this.PeerSurfaceSpotSelections.Clear();

				this._peerStatuses.Clear();
				this._spectatorPeerId = -1;
				this._lastLoggedSpectatorPeerId = -2;
				this.ActiveSpectatorTarget = null;
				this._cachedEntrances = null;
				this._cachedEntranceColliders = null;
				this._cachedEntranceVcams = null;
				this._spectatorFadedRenderers.Clear();
				this._spectatorActivatedVcams.Clear();
				this.DestroySpectatorHelpers();

				if (Singleton<GameFlowManager>.HasInstance())
					Singleton<GameFlowManager>.Instance.ReleaseAllLockLevels();

				Time.timeScale = 1f;

				if (scene.name == "_Hub")
					this.BroadcastStatus(DiveStatus.InHub);
			}
		}

		private void Update()
		{
			if (NetworkManager.Instance != null &&
				!ReferenceEquals(
					NetworkManager.Instance,
					this._subscribedNetworkManager))
			{
				if (this._subscribedNetworkManager != null)
				{
					this._subscribedNetworkManager.MessageReceived -=
						this.OnMessageReceived;

					this._subscribedNetworkManager.PeerDisconnected -=
						this.OnPeerDisconnected;

					this._subscribedNetworkManager.PeerConnected -=
						this.OnPeerConnected;
				}

				this._subscribedNetworkManager =
					NetworkManager.Instance;

				this._subscribedNetworkManager.MessageReceived +=
					this.OnMessageReceived;

				this._subscribedNetworkManager.PeerDisconnected +=
					this.OnPeerDisconnected;

				this._subscribedNetworkManager.PeerConnected +=
					this.OnPeerConnected;
			}

			if (this.LocalStatus != DiveStatus.Active &&
				this.LocalStatus != DiveStatus.InHub &&
				!this.IsPerformingFinalOutro &&
				SceneManager.GetActiveScene().name == "_Diving")
			{
				this.UpdateSpectatorTarget();

				if (Keyboard.current != null)
				{
					if (Keyboard.current.rightArrowKey.wasPressedThisFrame)
						this.SelectNextSpectator(1);
					else if (Keyboard.current.leftArrowKey.wasPressedThisFrame)
						this.SelectNextSpectator(-1);
				}
			}
		}

		/*
		 * CLIENT STAGING ONLY.
		 *
		 * This function does NOT initialize DivingState and does NOT load
		 * the Diving scene. The native Hub UI remains active.
		 */
		public void ToggleClientReady(string survivorId)
		{
			NetworkManager net = this._subscribedNetworkManager;

			if (net == null ||
				!net.IsConnected ||
				net.IsHost)
			{
				return;
			}

			int peerId = net.LocalPeerId;

			if (peerId < 0)
				peerId = 1;

			bool newReady = !this.IsLocalReady;

			if (!newReady)
			{
				this.IsLocalReady = false;
				this.ClaimedSurvivorId = string.Empty;

				this.PeerReadyStates[peerId] = false;
				this.PeerSurvivorClaims.Remove(peerId);
				this.PeerSurfaceSpotSelections.Remove(peerId);
			}
			else
			{
				this.IsLocalReady = true;
				this.ClaimedSurvivorId = survivorId ?? string.Empty;

				string skinId =
					this.LocalClaimedSurvivor?.GraphicsData?.SkinId ??
					string.Empty;

				string surfaceSpotId =
					EnsureValidSurfaceSpotId(
						Singleton<GameState>.Instance?.ProgressionState?.selectedSurfaceSpotId);

				string claimPayload =
					$"{this.ClaimedSurvivorId}|{skinId}";

				this.PeerReadyStates[peerId] = true;
				this.PeerSurvivorClaims[peerId] = claimPayload;
				this.PeerSurfaceSpotSelections[peerId] = surfaceSpotId;
			}

			string selectedSurface =
				this.PeerSurfaceSpotSelections.TryGetValue(
					peerId,
					out string localSurface)
					? localSurface
					: string.Empty;

			string selectedClaim =
				this.PeerSurvivorClaims.TryGetValue(
					peerId,
					out string localClaim)
					? localClaim
					: string.Empty;

			net.SendToHost(
				new DiveReadyStatusMessage
				{
					PeerId = peerId,
					IsReady = this.IsLocalReady,
					SelectedSurvivorId = selectedClaim,
					SelectedSurfaceSpotId = selectedSurface
				}.ToNetMessage());

			this.RefreshDeck();
		}

		private void RefreshDeck()
		{
			MenuDivingDeck deck =
				FindAnyObjectByType<MenuDivingDeck>();

			if (deck != null && deck.IsDisplayed)
			{
				deck.UpdateSurvivorList();
				AccessTools.Method(typeof(MenuDivingDeck), "UpdateSelectedSurvivor")?.Invoke(deck, null);
			}
		}

		public bool AreAllPeersReady()
		{
			if (this._subscribedNetworkManager == null ||
				!this._subscribedNetworkManager.IsConnected)
			{
				return true;
			}

			return this._subscribedNetworkManager.ConnectedPeers.All(
				p => this.PeerReadyStates.TryGetValue(
					p.Key,
					out bool ready) && ready);
		}

		public bool IsSurvivorClaimedByTeammate(string survivorId)
		{
			if (string.IsNullOrEmpty(survivorId) ||
				this._subscribedNetworkManager == null ||
				!this._subscribedNetworkManager.IsConnected)
			{
				return false;
			}

			int myPeerId =
				this._subscribedNetworkManager.LocalPeerId;

			foreach (var kvp in this.PeerSurvivorClaims)
			{
				if (kvp.Key == myPeerId)
					continue;

				if (GetSurvivorId(kvp.Value) == survivorId)
					return true;
			}

			return false;
		}

		private static string GetSurvivorId(string claim)
		{
			if (string.IsNullOrEmpty(claim))
				return string.Empty;

			int separator = claim.IndexOf('|');

			return separator >= 0
				? claim.Substring(0, separator)
				: claim;
		}

		public void HostLaunchSynchronizedDive(bool preserveExistingDivingState = false)
		{
			if (this._subscribedNetworkManager == null ||
				!this._subscribedNetworkManager.IsHost)
			{
				return;
			}

			if (!this.AreAllPeersReady())
			{
				this._log.LogWarning(
					"[Host] Attempted to start expedition before all peers were ready.");

				return;
			}

			/*
			 * Final authority:
			 * the host's current Hub surface selection determines the
			 * single world all players will enter.
			 */
			this.ActiveSurfaceSpotId =
				EnsureValidSurfaceSpotId(
					Singleton<GameState>.Instance?.ProgressionState?.selectedSurfaceSpotId);

			HashSet<string> claimedSurvivors =
				new HashSet<string>();

			foreach (string claim in this.PeerSurvivorClaims.Values)
			{
				string survivorId = GetSurvivorId(claim);

				if (string.IsNullOrEmpty(survivorId))
					continue;

				if (!claimedSurvivors.Add(survivorId))
				{
					this._log.LogError(
						$"[Host] Cannot start expedition. Survivor '{survivorId}' is claimed by multiple players.");

					return;
				}
			}

			this.ActiveDiveSeed = Environment.TickCount;

			UnityEngine.Random.InitState(
				this.ActiveDiveSeed);

			this.EnsureDivingStateInitialized(preserveExistingDivingState);

			string hostSurvivorId =
				this.LocalClaimedSurvivor?.Id ??
				this.ClaimedSurvivorId ??
				string.Empty;

			string hostSkinId =
				this.LocalClaimedSurvivor?.GraphicsData?.SkinId ??
				string.Empty;

			this.PeerSurvivorClaims[PeerInfo.HostPeerId] =
				$"{hostSurvivorId}|{hostSkinId}";

			// Refresh every peer's suit SkinId from Host's authoritative CampState and push
			// a final HubStateSync before DiveSeed so every client launches with exact tools/suits.
			CampState camp = Singleton<GameState>.Instance?.CampState;
			if (camp != null)
			{
				foreach (int peerId in new List<int>(this.PeerSurvivorClaims.Keys))
				{
					string sId = GetSurvivorId(this.PeerSurvivorClaims[peerId]);
					SurvivorData sData = !string.IsNullOrEmpty(sId) ? camp.GetSurvivor(sId) : null;
					if (sData?.GraphicsData != null && !string.IsNullOrEmpty(sData.GraphicsData.SkinId))
						this.PeerSurvivorClaims[peerId] = $"{sId}|{sData.GraphicsData.SkinId}";
				}
			}

			foreach (int peerId in this._subscribedNetworkManager.ConnectedPeers.Keys)
				HubSyncManager.Instance?.SendFullStateTo(peerId);

			this._subscribedNetworkManager.Broadcast(
				new DiveSeedMessage
				{
					Seed = this.ActiveDiveSeed,
					SurfaceSpotId = this.ActiveSurfaceSpotId,
					PeerSurvivorClaims = new Dictionary<int, string>(
						this.PeerSurvivorClaims)
				}.ToNetMessage());

			this.ExecuteDiveSceneLoad(preserveExistingDivingState);
		}

		private void ExecuteDiveSceneLoad(bool preserveExistingDivingState = false)
		{
			this.EnsureDivingStateInitialized(preserveExistingDivingState);

			if (this.ActiveDiveSeed != 0)
				UnityEngine.Random.InitState(this.ActiveDiveSeed);

			GameState gs =
				Singleton<GameState>.Instance;

			if (gs?.ProgressionState != null)
			{
				gs.ProgressionState.selectedSurfaceSpotId =
					EnsureValidSurfaceSpotId(
						this.ActiveSurfaceSpotId);
			}

			this.LocalStatus = DiveStatus.Active;

			this.BroadcastStatus(DiveStatus.Active);

			if (Singleton<SceneLoader>.HasInstance())
			{
				IsLaunchingSynchronizedDive = true;
				try
				{
					Singleton<SceneLoader>.Instance.LoadScene(
						SceneLoader.eScene.Diving,
						true,
						false,
						false);
				}
				finally
				{
					IsLaunchingSynchronizedDive = false;
				}
			}
		}

		public static string EnsureValidSurfaceSpotId(
			string spotId = null)
		{
			GameState gs =
				Singleton<GameState>.Instance;

			string valid =
				!string.IsNullOrEmpty(spotId)
					? spotId
					: gs?.ProgressionState?.selectedSurfaceSpotId;

			if (string.IsNullOrEmpty(valid))
				valid = "Default";

			if (gs?.ProgressionState != null)
				gs.ProgressionState.selectedSurfaceSpotId =
					valid;

			return valid;
		}

		public void EnsureDivingStateInitialized(bool preserveExisting = false)
		{
			GameState gs =
				Singleton<GameState>.Instance;

			if (gs == null)
				return;

			if (gs.ProgressionState == null)
			{
				AccessTools.Field(
					typeof(GameState),
					"_progressionState")?.SetValue(
						gs,
						new ProgressionState());
			}

			CampState camp = gs.CampState;

			if (camp == null)
				return;

			SurvivorData diver =
				this.LocalClaimedSurvivor;

			if (diver == null)
			{
				string mySurvivorId =
					this.ClaimedSurvivorId;

				if (string.IsNullOrEmpty(mySurvivorId))
				{
					int myPeerId =
						this._subscribedNetworkManager != null
							? this._subscribedNetworkManager.LocalPeerId
							: PeerInfo.HostPeerId;

					if (myPeerId < 0)
						myPeerId = PeerInfo.HostPeerId;

					if (this.PeerSurvivorClaims.TryGetValue(
						myPeerId,
						out string claim))
					{
						mySurvivorId =
							GetSurvivorId(claim);
					}
				}

				if (!string.IsNullOrEmpty(mySurvivorId))
					diver = camp.GetSurvivor(mySurvivorId);
			}

			if (diver == null &&
				camp.Survivors != null &&
				camp.Survivors.Count > 0)
			{
				diver =
					camp.Survivors.FirstOrDefault(
						s => s != null && s.CanDive())
					?? camp.Survivors[0];
			}

			if (diver == null)
				return;

			this.LocalClaimedSurvivor = diver;
			this.ClaimedSurvivorId = diver.Id;

			int peerId =
				this._subscribedNetworkManager != null
					? this._subscribedNetworkManager.LocalPeerId
					: PeerInfo.HostPeerId;

			if (peerId < 0)
				peerId = PeerInfo.HostPeerId;

			this.PeerSurvivorClaims[peerId] =
				$"{diver.Id}|{diver.GraphicsData?.SkinId ?? string.Empty}";

			if (diver.Suit == null ||
				diver.OxygenTank == null)
			{
				diver.UpdateDefaultEquipment();
			}

			if (preserveExisting && gs.ProgressionState.divingState != null)
				return;

			Dictionary<string, Item> initialInventory =
				new Dictionary<string, Item>();

			if (diver.Usables != null)
			{
				foreach (Item item in diver.Usables)
				{
					if (item?.Data != null &&
						!initialInventory.ContainsKey(item.Data.Id))
					{
						initialInventory[item.Data.Id] =
							item.Clone();
					}
				}
			}

			gs.ProgressionState.divingState =
				new DivingState(
					diver,
					initialInventory,
					new List<Item>());
		}

		public void OnLocalPlayerDied()
		{
			if (this._subscribedNetworkManager == null ||
				!this._subscribedNetworkManager.IsConnected ||
				this._subscribedNetworkManager.ConnectedPeers.Count == 0)
			{
				return;
			}

			if (this.LocalStatus != DiveStatus.Dead)
			{
				this.LocalStatus = DiveStatus.Dead;
				this.BroadcastStatus(DiveStatus.Dead);
				this.ScatterDeadDiverLootImmediately();

				string deadSurvivorId =
					this.ClaimedSurvivorId;

				if (this._subscribedNetworkManager.IsHost)
				{
					SurvivorData victim =
						Singleton<GameState>.Instance?
							.CampState?
							.GetSurvivor(deadSurvivorId);

					if (victim != null)
					{
						Singleton<GameState>.Instance
							.CampState
							.KillSurvivor(
								victim,
								"Abyssal Death");
					}

					this.CheckIfAllDivingPeersFinished();
				}
				else
				{
					this._subscribedNetworkManager.SendToHost(
						new DiverDiedMessage
						{
							PeerId =
								this._subscribedNetworkManager.LocalPeerId,
							SurvivorId = deadSurvivorId,
							DeathSource = "Abyssal Death"
						}.ToNetMessage());
				}

				this.EnterSpectatorMode(
					"DIED - SPECTATING TEAMMATE");

				DiveSyncManager.Instance?
					.SendImmediateLocalSnapshot();
			}
		}

		public void EnterSpectatorMode(
			string bannerText)
		{
			this._spectatorBannerText = bannerText;
			Time.timeScale = 1f;

			PlayerController player =
				Singleton<PlayerController>.Instance;

			if (player != null)
			{
				player.SetIntangible(true);
				player.SetInvulnerable(true);
				player.SetStoppedMovement(true);
				player.PauseOxygenDepletion(true);
				player.enabled = false;

				if (this.LocalStatus != DiveStatus.Dead)
				{
					Collider2D col =
						player.GetComponent<Collider2D>();

					if (col != null)
						col.enabled = false;

					if (player.RigidBody != null)
					{
						player.RigidBody.linearVelocity =
							Vector2.zero;

						player.RigidBody.bodyType = RigidbodyType2D.Kinematic;
					}
				}
			}

			DeathPanel deathPanel =
				FindAnyObjectByType<DeathPanel>();

			if (deathPanel != null)
			{
				try { deathPanel.SetFaderAlpha(0f); } catch { }
				deathPanel.gameObject.SetActive(false);
			}

			DivingUISanityFeedback sanityFeedback =
				FindAnyObjectByType<DivingUISanityFeedback>(FindObjectsInactive.Include);
			if (sanityFeedback != null)
			{
				try { AccessTools.Method(typeof(DivingUISanityFeedback), "StopAllFeedback")?.Invoke(sanityFeedback, null); } catch { }
				sanityFeedback.enabled = false;
			}

			if (player != null)
			{
				try { player.TempHideSanityFeedback(); } catch { }

				foreach (WakeTriggerDetection det in player.GetComponentsInChildren<WakeTriggerDetection>(true))
				{
					if (det != null)
						det.enabled = false;
				}
			}

			this._spectatorPeerId = -1;
			this.SelectNextSpectator(1);
		}

		private void UpdateSpectatorTarget()
		{
			List<RemoteDiverController> alive =
				DiveSyncManager.Instance?.GetAliveRemoteDivers();

			if (alive == null || alive.Count == 0)
			{
				this.ActiveSpectatorTarget = null;
				this.SetSpectatorVisionTarget(null);
				return;
			}

			RemoteDiverController target =
				alive.FirstOrDefault(
					x => x.PeerId == this._spectatorPeerId);

			if (target == null)
			{
				this._spectatorPeerId =
					alive[0].PeerId;

				target = alive[0];
			}

			this.ActiveSpectatorTarget = target.transform;
			this.ApplySpectatorCameraTarget(target.transform, alive.Count);

			try
			{
				this.SetSpectatorVisionTarget(target.transform);
			}
			catch (Exception ex)
			{
				this._log.LogWarning($"SetSpectatorVisionTarget failed: {ex.Message}");
			}

			try
			{
				this.UpdateSpectatorWakeDetector(target.transform.position);
			}
			catch (Exception ex)
			{
				this._log.LogWarning($"UpdateSpectatorWakeDetector failed: {ex.Message}");
			}

			try
			{
				this.UpdateSpectatorOcclusionAndAtmosphere(target.transform.position);
			}
			catch (Exception ex)
			{
				this._log.LogWarning($"UpdateSpectatorOcclusionAndAtmosphere failed: {ex.Message}");
			}
		}

		private void LateUpdate()
		{
			if (!this.IsSpectating || this.ActiveSpectatorTarget == null || this._spectatorCameraProxy == null)
				return;

			Vector3 desired = this.ActiveSpectatorTarget.position;
			Vector3 cur = this._spectatorCameraProxy.transform.position;
			if (((Vector2)desired - (Vector2)cur).sqrMagnitude > 36f)
			{
				this._spectatorCameraProxy.transform.position = desired;
			}
			else
			{
				float t = 1f - Mathf.Exp(-18f * Mathf.Max(0.0001f, Time.unscaledDeltaTime));
				this._spectatorCameraProxy.transform.position = Vector3.Lerp(cur, desired, t);
			}
		}

		private Transform EnsureSpectatorCameraProxy(Transform targetTransform, MainVirtualCameraManager camMgr)
		{
			if (this._spectatorCameraProxy == null)
			{
				this._spectatorCameraProxy = new GameObject("DiveOrDieCoop.SpectatorCameraProxy");
				this._spectatorCameraProxy.transform.position = targetTransform.position;
			}

			try
			{
				object brain = MainCamBrainField?.GetValue(camMgr);
				if (brain != null)
				{
					if (_brainUpdateMethodField == null)
						_brainUpdateMethodField = brain.GetType().GetField("m_UpdateMethod")
							?? brain.GetType().GetField("UpdateMethod");

					if (_brainUpdateMethodField != null && !this._hasOrigBrainUpdateMethod)
					{
						this._origBrainUpdateMethod = _brainUpdateMethodField.GetValue(brain);
						this._hasOrigBrainUpdateMethod = true;
						object lateUpdateVal = Enum.Parse(_brainUpdateMethodField.FieldType, "LateUpdate");
						_brainUpdateMethodField.SetValue(brain, lateUpdateVal);
					}
				}
			}
			catch { }

			if (!ReferenceEquals(this._spectatorProxyTarget, targetTransform))
			{
				this._spectatorProxyTarget = targetTransform;
				this._spectatorCameraProxy.transform.position = targetTransform.position;
				camMgr.OverrideTargetTransform(this._spectatorCameraProxy.transform);
			}

			return this._spectatorCameraProxy.transform;
		}

		private void ApplySpectatorCameraTarget(Transform targetTransform, int aliveCount)
		{
			if (targetTransform == null || !Singleton<MainVirtualCameraManager>.HasInstance())
				return;

			MainVirtualCameraManager camMgr = Singleton<MainVirtualCameraManager>.Instance;
			targetTransform = this.EnsureSpectatorCameraProxy(targetTransform, camMgr);

			string vcamInfo = "main";
			try
			{
				object brain = MainCamBrainField?.GetValue(camMgr);
				UnityEngine.Object mainVcam = MainVcamField?.GetValue(camMgr) as UnityEngine.Object;
				if (brain != null && _brainActiveVcamProp == null)
					_brainActiveVcamProp = brain.GetType().GetProperty("ActiveVirtualCamera");

				UnityEngine.Object activeVcam = _brainActiveVcamProp?.GetValue(brain) as UnityEngine.Object;

				if (activeVcam != null && !ReferenceEquals(activeVcam, mainVcam))
				{
					if (_vcamFollowProp == null)
						_vcamFollowProp = activeVcam.GetType().GetProperty("Follow");
					if (_vcamLookAtProp == null)
						_vcamLookAtProp = activeVcam.GetType().GetProperty("LookAt");

					if (_vcamFollowProp != null && _vcamLookAtProp != null)
					{
						if (!ReferenceEquals(this._overriddenExtraVcam, activeVcam))
						{
							this.RestoreExtraVcamTarget();
							this._overriddenExtraVcam = activeVcam;
							this._overriddenExtraVcamOrigFollow = _vcamFollowProp.GetValue(activeVcam) as Transform;
							this._overriddenExtraVcamOrigLookAt = _vcamLookAtProp.GetValue(activeVcam) as Transform;
						}

						bool isPlayerTrackingVcam = this._overriddenExtraVcamOrigFollow != null ||
							(activeVcam is Component vcamComp && vcamComp.GetComponent<ProtoVCamPlayerRef>() != null);
						if (isPlayerTrackingVcam)
						{
							_vcamFollowProp.SetValue(activeVcam, targetTransform);
							_vcamLookAtProp.SetValue(activeVcam, targetTransform);
						}
						vcamInfo = $"extra:{activeVcam.name}";
					}
				}
				else if (mainVcam != null && this._lastLoggedSpectatorPeerId != this._spectatorPeerId)
				{
					if (_vcamFollowProp == null)
						_vcamFollowProp = mainVcam.GetType().GetProperty("Follow");
					Transform curFollow = _vcamFollowProp?.GetValue(mainVcam) as Transform;
					vcamInfo = $"main:{mainVcam.name}(follow={(curFollow != null ? curFollow.name : "null")})";
				}
			}
			catch { }

			if (this._lastLoggedSpectatorPeerId != this._spectatorPeerId)
			{
				this._lastLoggedSpectatorPeerId = this._spectatorPeerId;
				this._log.LogInfo($"[Spectator] Camera -> peer {this._spectatorPeerId} ('{targetTransform.name}' at {targetTransform.position.x:F1},{targetTransform.position.y:F1}), alive={aliveCount}, vcam={vcamInfo}.");
			}
		}

		private void RestoreExtraVcamTarget()
		{
			if (this._overriddenExtraVcam != null)
			{
				try
				{
					this._overriddenExtraVcam.GetType().GetProperty("Follow")?.SetValue(this._overriddenExtraVcam, this._overriddenExtraVcamOrigFollow);
					this._overriddenExtraVcam.GetType().GetProperty("LookAt")?.SetValue(this._overriddenExtraVcam, this._overriddenExtraVcamOrigLookAt);
				}
				catch { }
				this._overriddenExtraVcam = null;
				this._overriddenExtraVcamOrigFollow = null;
				this._overriddenExtraVcamOrigLookAt = null;
			}
		}

		private void SetSpectatorVisionTarget(Transform target)
		{
			if (target == null)
				Patches.AtmospherePatch.RestoreSpectatorAtmosphere();

			if (ReferenceEquals(this._activeSpectatorVision, target))
				return;

			ToggleTargetVisionLights(this._activeSpectatorVision, false);
			this._activeSpectatorVision = target;
			ToggleTargetVisionLights(this._activeSpectatorVision, true);
		}

		private static void ToggleTargetVisionLights(Transform target, bool enabled)
		{
			if (target == null)
				return;

			PlayerController localPlayer = Singleton<PlayerController>.HasInstance() ? Singleton<PlayerController>.Instance : null;
			PlayerVisionLightCollisionRaycaster localRaycaster = localPlayer != null
				? localPlayer.GetComponentInChildren<PlayerVisionLightCollisionRaycaster>(true)
				: null;
			bool localUsesRaycaster = localRaycaster != null && localRaycaster.enabled;

			PlayerVisionLightCollisionRaycaster remoteRaycaster = target.GetComponentInChildren<PlayerVisionLightCollisionRaycaster>(true);
			if (remoteRaycaster != null)
			{
				remoteRaycaster.enabled = enabled && localUsesRaycaster;
				foreach (Behaviour b in remoteRaycaster.GetComponents<Behaviour>())
				{
					if (b != null && b.GetType().Name == "Light2D")
						b.enabled = enabled;
				}
			}

			if (localPlayer == null)
				return;

			Behaviour localVisionLight = PlayerVisionLightField?.GetValue(localPlayer) as Behaviour;
			if (localVisionLight == null)
				return;

			int visionIdx = -1;
			int curIdx = 0;
			foreach (Behaviour b in localPlayer.GetComponentsInChildren<Behaviour>(true))
			{
				if (b == null || b.GetType().Name != "Light2D") continue;
				if (ReferenceEquals(b, localVisionLight))
				{
					visionIdx = curIdx;
					break;
				}
				curIdx++;
			}

			if (visionIdx < 0)
				return;

			int remoteIdx = 0;
			foreach (Behaviour b in target.GetComponentsInChildren<Behaviour>(true))
			{
				if (b == null || b.GetType().Name != "Light2D") continue;
				if (remoteIdx == visionIdx)
				{
					if (enabled && !b.gameObject.activeSelf)
						b.gameObject.SetActive(true);
					b.enabled = enabled;
					break;
				}
				remoteIdx++;
			}
		}

		private static void ToggleVisionLight(PlayerVisionLightCollisionRaycaster raycaster, bool enabled)
		{
			if (raycaster == null)
				return;

			raycaster.enabled = enabled;
			foreach (Behaviour b in raycaster.GetComponents<Behaviour>())
			{
				if (b != null && b.GetType().Name == "Light2D")
					b.enabled = enabled;
			}
		}

		private void UpdateSpectatorWakeDetector(Vector3 targetPos)
		{
			if (this._spectatorWakeDetector == null)
			{
				GameObject go = new GameObject("DiveOrDieCoop.SpectatorWakeDetector");
				Rigidbody2D rb = go.AddComponent<Rigidbody2D>();
				rb.bodyType = RigidbodyType2D.Kinematic;
				rb.simulated = true;
				rb.useFullKinematicContacts = true;

				PlayerController localPlayer = Singleton<PlayerController>.HasInstance()
					? Singleton<PlayerController>.Instance
					: null;
				WakeTriggerDetection srcDetector = localPlayer != null
					? localPlayer.GetComponentInChildren<WakeTriggerDetection>(true)
					: FindAnyObjectByType<WakeTriggerDetection>(FindObjectsInactive.Include);

				go.layer = srcDetector != null ? srcDetector.gameObject.layer : 0;

				Collider2D srcCol = srcDetector != null ? srcDetector.GetComponent<Collider2D>() : null;
				if (srcCol is CircleCollider2D srcCircle)
				{
					CircleCollider2D dst = go.AddComponent<CircleCollider2D>();
					dst.radius = srcCircle.radius;
					dst.offset = srcCircle.offset;
					dst.isTrigger = true;
				}
				else if (srcCol is BoxCollider2D srcBox)
				{
					BoxCollider2D dst = go.AddComponent<BoxCollider2D>();
					dst.size = srcBox.size;
					dst.offset = srcBox.offset;
					dst.isTrigger = true;
				}
				else
				{
					CircleCollider2D dst = go.AddComponent<CircleCollider2D>();
					dst.radius = 35f;
					dst.isTrigger = true;
				}

				go.AddComponent<WakeTriggerDetection>();
				this._spectatorWakeDetector = go;
			}

			this._spectatorWakeDetector.transform.position = targetPos;
		}

		private void DestroySpectatorHelpers()
		{
			this.SetSpectatorVisionTarget(null);
			this.RestoreExtraVcamTarget();
			this._lastLoggedSpectatorPeerId = -2;
			foreach (GameObject vcamGo in this._spectatorActivatedVcams)
			{
				if (vcamGo != null)
					vcamGo.SetActive(false);
			}
			this._spectatorActivatedVcams.Clear();
			foreach (GameObject go in this._spectatorActivatedObjects)
			{
				if (go != null)
					go.SetActive(false);
			}
			this._spectatorActivatedObjects.Clear();
			foreach (GameObject go in this._spectatorDeactivatedObjects)
			{
				if (go != null)
					go.SetActive(true);
			}
			this._spectatorDeactivatedObjects.Clear();
			if (this._hasOrigBrainUpdateMethod)
			{
				try
				{
					if (Singleton<MainVirtualCameraManager>.HasInstance())
					{
						object brain = MainCamBrainField?.GetValue(Singleton<MainVirtualCameraManager>.Instance);
						if (brain != null && _brainUpdateMethodField != null)
							_brainUpdateMethodField.SetValue(brain, this._origBrainUpdateMethod);
					}
				}
				catch { }
				this._hasOrigBrainUpdateMethod = false;
				this._origBrainUpdateMethod = null;
			}

			this._spectatorProxyTarget = null;
			if (this._spectatorCameraProxy != null)
			{
				Destroy(this._spectatorCameraProxy);
				this._spectatorCameraProxy = null;
			}

			if (this._spectatorWakeDetector != null)
			{
				Destroy(this._spectatorWakeDetector);
				this._spectatorWakeDetector = null;
			}
		}

		private void EnsureEntrancesCached()
		{
			if (this._cachedEntrances != null)
				return;

			this._cachedEntrances = FindObjectsByType<ProtoEntrance>(FindObjectsSortMode.None);
			int len = this._cachedEntrances.Length;
			this._cachedEntranceColliders = new Collider2D[len][];
			this._cachedEntranceVcams = new Component[len];

			for (int i = 0; i < len; i++)
			{
				ProtoEntrance e = this._cachedEntrances[i];
				if (e == null) continue;
				this._cachedEntranceColliders[i] = e.GetComponentsInChildren<Collider2D>(false);
				this._cachedEntranceVcams[i] = EntranceVcamField?.GetValue(e) as Component;
			}
		}

		private bool IsPointInsideCachedEntrance(int index, Vector2 targetPos)
		{
			Collider2D[] cols = this._cachedEntranceColliders[index];
			if (cols == null) return false;
			for (int i = 0; i < cols.Length; i++)
			{
				Collider2D col = cols[i];
				if (col != null && col.enabled && col.OverlapPoint(targetPos))
					return true;
			}
			return false;
		}

		private void UpdateSpectatorEntranceObjects(Vector2 targetPos)
		{
			this._spectatorActiveObjectsScratch.Clear();
			this._spectatorDeactiveObjectsScratch.Clear();

			for (int i = 0; i < this._cachedEntrances.Length; i++)
			{
				ProtoEntrance entrance = this._cachedEntrances[i];
				if (entrance == null || !this.IsPointInsideCachedEntrance(i, targetPos))
					continue;

				if (entrance.ObjectsToActivate != null)
				{
					for (int j = 0; j < entrance.ObjectsToActivate.Count; j++)
					{
						GameObject go = entrance.ObjectsToActivate[j];
						if (go == null) continue;
						this._spectatorActiveObjectsScratch.Add(go);
						if (!go.activeSelf && this._spectatorActivatedObjects.Add(go))
							go.SetActive(true);
					}
				}

				if (entrance.ObjectsToDeactivate != null)
				{
					for (int j = 0; j < entrance.ObjectsToDeactivate.Count; j++)
					{
						GameObject go = entrance.ObjectsToDeactivate[j];
						if (go == null) continue;
						this._spectatorDeactiveObjectsScratch.Add(go);
						if (go.activeSelf && this._spectatorDeactivatedObjects.Add(go))
							go.SetActive(false);
					}
				}
			}

			if (this._spectatorActivatedObjects.Count > 0)
			{
				this._spectatorObjRemoveScratch.Clear();
				foreach (GameObject go in this._spectatorActivatedObjects)
				{
					if (go == null || !this._spectatorActiveObjectsScratch.Contains(go))
					{
						if (go != null)
							go.SetActive(false);
						this._spectatorObjRemoveScratch.Add(go);
					}
				}
				for (int i = 0; i < this._spectatorObjRemoveScratch.Count; i++)
					this._spectatorActivatedObjects.Remove(this._spectatorObjRemoveScratch[i]);
			}

			if (this._spectatorDeactivatedObjects.Count > 0)
			{
				this._spectatorObjRemoveScratch.Clear();
				foreach (GameObject go in this._spectatorDeactivatedObjects)
				{
					if (go == null || !this._spectatorDeactiveObjectsScratch.Contains(go))
					{
						if (go != null)
							go.SetActive(true);
						this._spectatorObjRemoveScratch.Add(go);
					}
				}
				for (int i = 0; i < this._spectatorObjRemoveScratch.Count; i++)
					this._spectatorDeactivatedObjects.Remove(this._spectatorObjRemoveScratch[i]);
			}
		}

		private void UpdateSpectatorOcclusionAndAtmosphere(Vector2 targetPos)
		{
			this.EnsureEntrancesCached();
			this.UpdateSpectatorEntranceObjects(targetPos);

			this._spectatorCurrentlyHidden.Clear();
			this._spectatorActiveVcamsScratch.Clear();

			for (int i = 0; i < this._cachedEntrances.Length; i++)
			{
				ProtoEntrance entrance = this._cachedEntrances[i];
				if (entrance == null || !this.IsPointInsideCachedEntrance(i, targetPos))
					continue;

				if (entrance.FadeOutForegrounds != null && entrance.FadeOutForegrounds.Count > 0)
				{
					for (int j = 0; j < entrance.FadeOutForegrounds.Count; j++)
					{
						SpriteRenderer sr = entrance.FadeOutForegrounds[j];
						if (sr == null) continue;
						this._spectatorCurrentlyHidden.Add(sr);
						this._spectatorFadedRenderers.Add(sr);
					}
				}

				Component vcam = this._cachedEntranceVcams[i];
				if (vcam != null)
				{
					GameObject vcamGo = vcam.gameObject;
					this._spectatorActiveVcamsScratch.Add(vcamGo);

					if (this._spectatorActivatedVcams.Add(vcamGo) && !vcamGo.activeSelf)
						vcamGo.SetActive(true);
				}
			}

			if (this._spectatorActivatedVcams.Count > 0)
			{
				this._spectatorVcamRemoveScratch.Clear();
				foreach (GameObject vcamGo in this._spectatorActivatedVcams)
				{
					if (vcamGo == null || !this._spectatorActiveVcamsScratch.Contains(vcamGo))
					{
						if (vcamGo != null)
							vcamGo.SetActive(false);
						this._spectatorVcamRemoveScratch.Add(vcamGo);
					}
				}

				for (int i = 0; i < this._spectatorVcamRemoveScratch.Count; i++)
					this._spectatorActivatedVcams.Remove(this._spectatorVcamRemoveScratch[i]);
			}

			if (this._spectatorFadedRenderers.Count > 0)
			{
				float fadeStep = Time.deltaTime * 4f;
				this._spectatorRestoredScratch.Clear();

				foreach (SpriteRenderer sr in this._spectatorFadedRenderers)
				{
					if (sr == null)
					{
						this._spectatorRestoredScratch.Add(sr);
						continue;
					}

					bool shouldHide = this._spectatorCurrentlyHidden.Contains(sr);
					float targetAlpha = shouldHide ? 0f : 1f;
					Color c = sr.color;
					c.a = Mathf.MoveTowards(c.a, targetAlpha, fadeStep);
					sr.color = c;

					if (!shouldHide && c.a >= 0.99f)
						this._spectatorRestoredScratch.Add(sr);
				}

				for (int i = 0; i < this._spectatorRestoredScratch.Count; i++)
					this._spectatorFadedRenderers.Remove(this._spectatorRestoredScratch[i]);
			}

			this._spectatorAtmoTimer += Time.deltaTime;
			if (this._spectatorAtmoTimer >= 0.25f)
			{
				this._spectatorAtmoTimer = 0f;
				Patches.AtmospherePatch.ResyncAtmosphereToPosition(targetPos);
			}
		}

		private void SelectNextSpectator(int direction)
		{
			List<RemoteDiverController> alive =
				DiveSyncManager.Instance?.GetAliveRemoteDivers();

			if (alive == null || alive.Count == 0)
				return;

			int currentIndex =
				alive.FindIndex(
					x => x.PeerId == this._spectatorPeerId);

			if (currentIndex < 0)
				currentIndex =
					direction > 0
						? 0
						: alive.Count - 1;
			else
				currentIndex =
					(currentIndex + direction + alive.Count)
					% alive.Count;

			this._spectatorPeerId =
				alive[currentIndex].PeerId;
			this.ActiveSpectatorTarget =
				alive[currentIndex].transform;
			this._spectatorAtmoTimer = 0.25f;
			this.ApplySpectatorCameraTarget(alive[currentIndex].transform, alive.Count);
		}

		private void ScatterDeadDiverLootImmediately()
		{
			try
			{
				PlayerController player =
					Singleton<PlayerController>.Instance;

				CollectibleManager manager =
					Singleton<DivingOrchestrator>.Instance?
						.CollectibleManager;

				if (player == null || manager == null)
					return;

				Vector3 deathPos =
					player.transform.position;

				DivingInventoryUI inventoryUI =
					FindAnyObjectByType<DivingInventoryUI>();

				List<Item> items =
					inventoryUI != null
						? inventoryUI.LoseInventory(false)
						: null;

				if (items != null)
				{
					foreach (Item item in items)
					{
						if (item?.Data == null)
							continue;

						int count =
							Mathf.Max(1, item.Count);

						for (int i = 0; i < count; i++)
						{
							Vector3 dropPos =
								deathPos +
								(Vector3)(
									UnityEngine.Random.insideUnitCircle *
									0.75f);

							manager.SpawnCollectible(
								item.Data.Id,
								dropPos,
								true,
								null,
								false);
						}
					}
				}
			}
			catch (Exception ex)
			{
				this._log.LogWarning(
					$"Failed to scatter loot: {ex.Message}");
			}
		}

		public bool OnSurfacingTriggered(
			SurfaceTrigger trigger)
		{
			if (Time.timeSinceLevelLoad < 6f)
				return false;

			bool isMultiplayer =
				this._subscribedNetworkManager != null &&
				this._subscribedNetworkManager.IsConnected &&
				this._subscribedNetworkManager.ConnectedPeers.Count > 0;

			if (!isMultiplayer ||
				this.IsPerformingFinalOutro)
			{
				return true;
			}

			if (this.LocalStatus != DiveStatus.Surfaced)
			{
				this.LocalStatus = DiveStatus.Surfaced;
				this._pendingSurfaceTrigger = trigger;

				this.BroadcastStatus(
					DiveStatus.Surfaced);

				this.EnterSpectatorMode(
					"SURFACED - SPECTATING TEAMMATE");
			}

			if (this._subscribedNetworkManager.IsHost)
				this.CheckIfAllDivingPeersFinished();

			return false;
		}

		private void BroadcastStatus(
			DiveStatus status)
		{
			if (this._subscribedNetworkManager == null)
				return;

			int myPeerId =
				this._subscribedNetworkManager.LocalPeerId;

			NetMessage message =
				new PlayerDiveStatusMessage
				{
					PeerId = myPeerId,
					Status = status
				}.ToNetMessage();

			if (this._subscribedNetworkManager.IsHost)
				this._subscribedNetworkManager.Broadcast(message);
			else
				this._subscribedNetworkManager.SendToHost(message);
		}

		private void CheckIfAllDivingPeersFinished()
		{
			if (this.LocalStatus == DiveStatus.Active)
				return;

			if (this._subscribedNetworkManager != null &&
				this._subscribedNetworkManager.ConnectedPeers.Count > 0)
			{
				foreach (var kvp in
					this._subscribedNetworkManager.ConnectedPeers)
				{
					if (!this._peerStatuses.TryGetValue(
						kvp.Key,
						out DiveStatus status) ||
						status == DiveStatus.Active)
					{
						return;
					}
				}
			}

			this.IsPerformingFinalOutro = true;

			this._subscribedNetworkManager?.Broadcast(
				new FinalDiveEndedMessage().ToNetMessage());

			this.ExecuteNativeExit();
		}

		private void ExecuteNativeExit()
		{
			this.IsPerformingFinalOutro = true;
			this._spectatorBannerText = string.Empty;
			this._spectatorPeerId = -1;
			this.ActiveSpectatorTarget = null;
			this._cachedEntrances = null;
			this._cachedEntranceColliders = null;
			this._cachedEntranceVcams = null;
			this.DestroySpectatorHelpers();
			foreach (SpriteRenderer sr in this._spectatorFadedRenderers)
			{
				if (sr != null)
				{
					Color c = sr.color;
					c.a = 1f;
					sr.color = c;
				}
			}
			this._spectatorFadedRenderers.Clear();

			this.PeerReadyStates.Clear();
			this.PeerSurvivorClaims.Clear();
			this.PeerSurfaceSpotSelections.Clear();

			if (Singleton<MainVirtualCameraManager>.HasInstance())
			{
				Singleton<MainVirtualCameraManager>.Instance
					.ResetTargetTransform();
			}

			if (this._pendingSurfaceTrigger != null)
			{
				SurfaceTrigger trigger =
					this._pendingSurfaceTrigger;

				this._pendingSurfaceTrigger = null;

				try
				{
					MethodInfo triggerInternal =
						AccessTools.Method(
							typeof(SurfaceTrigger),
							"TriggerInternal");

					if (triggerInternal != null &&
						trigger != null)
					{
						trigger.enabled = true;

						PlayerController player =
							Singleton<PlayerController>.Instance;

						if (player != null)
						{
							player.enabled = true;

							Collider2D col =
								player.GetComponent<Collider2D>();

							if (col != null)
								col.enabled = true;
						}

						ParameterInfo[] parameters =
							triggerInternal.GetParameters();

						object[] args =
							parameters.Length == 0
								? null
								: new object[parameters.Length];

						for (int i = 0; i < parameters.Length; i++)
						{
							args[i] =
								parameters[i].ParameterType.IsValueType
									? Activator.CreateInstance(
										parameters[i].ParameterType)
									: null;
						}

						triggerInternal.Invoke(
							trigger,
							args);

						return;
					}
				}
				catch (Exception ex)
				{
					this._log.LogWarning(
						$"Native surface trigger re-invoke failed: {ex.Message}");
				}
			}

			if (this._subscribedNetworkManager != null &&
				this._subscribedNetworkManager.IsHost &&
				Singleton<PlayerController>.HasInstance() &&
				Singleton<PlayerController>.Instance != null)
			{
				try { Singleton<PlayerController>.Instance.SaveCurrentFogReveal(); }
				catch { }
			}

			if (Singleton<SceneLoader>.HasInstance())
			{
				Singleton<SceneLoader>.Instance.LoadScene(
					SceneLoader.eScene.Hub,
					true,
					true,
					false);
			}
		}

		private void OnMessageReceived(
			int peerId,
			NetMessage message)
		{
			if (this._subscribedNetworkManager == null ||
				message == null)
			{
				return;
			}

			if (message.Type == MessageType.DiveReadyStatus)
			{
				DiveReadyStatusMessage msg =
					DiveReadyStatusMessage.FromPayload(
						message.Payload);

				if (this._subscribedNetworkManager.IsHost)
				{
					int targetId = peerId;

					if (!msg.IsReady)
					{
						this.PeerReadyStates[targetId] = false;
						this.PeerSurvivorClaims.Remove(targetId);
						this.PeerSurfaceSpotSelections.Remove(targetId);

						this._subscribedNetworkManager.Broadcast(
							new DiveReadyStatusMessage
							{
								PeerId = targetId,
								IsReady = false,
								SelectedSurvivorId = string.Empty,
								SelectedSurfaceSpotId = string.Empty
							}.ToNetMessage());

						this.RefreshDeck();
						return;
					}

					string requestedClaim =
						msg.SelectedSurvivorId ?? string.Empty;

					string requestedSurvivorId =
						GetSurvivorId(requestedClaim);

					bool duplicate =
						string.IsNullOrEmpty(
							requestedSurvivorId) ||
						this.PeerSurvivorClaims.Any(
							kv =>
								kv.Key != targetId &&
								GetSurvivorId(kv.Value) ==
								requestedSurvivorId);

					if (duplicate)
					{
						this.PeerReadyStates[targetId] = false;
						this.PeerSurvivorClaims.Remove(targetId);
						this.PeerSurfaceSpotSelections.Remove(targetId);

						this._subscribedNetworkManager.SendToPeer(
							targetId,
							new DiveReadyStatusMessage
							{
								PeerId = targetId,
								IsReady = false,
								SelectedSurvivorId = string.Empty,
								SelectedSurfaceSpotId = string.Empty
							}.ToNetMessage());

						this.RefreshDeck();
						return;
					}

					string surfaceSpot =
						EnsureValidSurfaceSpotId(
							msg.SelectedSurfaceSpotId);

					this.PeerReadyStates[targetId] = true;
					this.PeerSurvivorClaims[targetId] =
						requestedClaim;

					this.PeerSurfaceSpotSelections[targetId] =
						surfaceSpot;

					this._subscribedNetworkManager.Broadcast(
						new DiveReadyStatusMessage
						{
							PeerId = targetId,
							IsReady = true,
							SelectedSurvivorId = requestedClaim,
							SelectedSurfaceSpotId = surfaceSpot
						}.ToNetMessage());

					this.RefreshDeck();
					return;
				}

				int canonicalPeerId = msg.PeerId;

				if (canonicalPeerId < 0)
					canonicalPeerId = peerId;

				if (msg.IsReady &&
					!string.IsNullOrEmpty(
						msg.SelectedSurvivorId))
				{
					this.PeerReadyStates[canonicalPeerId] = true;

					this.PeerSurvivorClaims[canonicalPeerId] =
						msg.SelectedSurvivorId;

					this.PeerSurfaceSpotSelections[
						canonicalPeerId] =
						msg.SelectedSurfaceSpotId ?? string.Empty;

					if (canonicalPeerId ==
						this._subscribedNetworkManager.LocalPeerId)
					{
						this.IsLocalReady = true;
						this.ClaimedSurvivorId =
							GetSurvivorId(
								msg.SelectedSurvivorId);
					}
				}
				else
				{
					this.PeerReadyStates[canonicalPeerId] =
						false;

					this.PeerSurvivorClaims.Remove(
						canonicalPeerId);

					this.PeerSurfaceSpotSelections.Remove(
						canonicalPeerId);

					if (canonicalPeerId ==
						this._subscribedNetworkManager.LocalPeerId)
					{
						this.IsLocalReady = false;
						this.ClaimedSurvivorId =
							string.Empty;
					}
				}

				this.RefreshDeck();
				return;
			}

			if (message.Type == MessageType.DiveSeed &&
				!this._subscribedNetworkManager.IsHost)
			{
				DiveSeedMessage msg =
					DiveSeedMessage.FromPayload(
						message.Payload);

				this.ActiveDiveSeed = msg.Seed;

				this.ActiveSurfaceSpotId =
					EnsureValidSurfaceSpotId(
						msg.SurfaceSpotId);

				this.PeerSurvivorClaims.Clear();

				if (msg.PeerSurvivorClaims != null)
				{
					foreach (var kvp in msg.PeerSurvivorClaims)
					{
						this.PeerSurvivorClaims[kvp.Key] =
							kvp.Value;
					}
				}

				/*
				 * THIS is the first time the client is allowed to
				 * initialize its DivingState and load the dive.
				 */
				if (this._subscribedNetworkManager.LocalPeerId >= 0 &&
					this.PeerSurvivorClaims.TryGetValue(
						this._subscribedNetworkManager.LocalPeerId,
						out string ownClaim))
				{
					string ownSurvivorId =
						GetSurvivorId(ownClaim);

					this.ClaimedSurvivorId =
						ownSurvivorId;

					SurvivorData ownSurvivor =
						Singleton<GameState>.Instance?
							.CampState?
							.GetSurvivor(
								ownSurvivorId);

					if (ownSurvivor != null)
						this.LocalClaimedSurvivor =
							ownSurvivor;
				}

				this.ExecuteDiveSceneLoad();
				return;
			}

			if (message.Type == MessageType.DiverDied &&
				this._subscribedNetworkManager.IsHost)
			{
				DiverDiedMessage death =
					DiverDiedMessage.FromPayload(
						message.Payload);

				SurvivorData victim =
					Singleton<GameState>.Instance?
						.CampState?
						.GetSurvivor(
							death.SurvivorId);

				if (victim != null)
				{
					Singleton<GameState>.Instance
						.CampState
						.KillSurvivor(
							victim,
							death.DeathSource);

					Singleton<GameState>.Instance.Save();

					HubSyncManager.Instance?
						.ForceSendSync();
				}

				return;
			}

			if (message.Type == MessageType.PlayerDiveStatus)
			{
				PlayerDiveStatusMessage msg =
					PlayerDiveStatusMessage.FromPayload(
						message.Payload);

				this._peerStatuses[peerId] =
					msg.Status;

				if (this._subscribedNetworkManager.IsHost)
				{
					this._subscribedNetworkManager.Broadcast(
						message,
						peerId);

					if (SceneManager.GetActiveScene().name ==
						"_Diving")
					{
						this.CheckIfAllDivingPeersFinished();
					}
				}

				return;
			}

			if (message.Type == MessageType.FinalDiveEnded &&
				!this._subscribedNetworkManager.IsHost)
			{
				this.ExecuteNativeExit();
			}
		}

		private void OnPeerConnected(PeerInfo peer)
		{
			if (this._subscribedNetworkManager == null)
				return;

			if (this._subscribedNetworkManager.IsHost)
			{
				this.RefreshDeck();
				return;
			}

			if (peer.PeerId != PeerInfo.HostPeerId)
				return;

			if (this.LocalStatus == DiveStatus.InHub)
				return;

			this.ExecuteNativeExit();
		}

		private void OnPeerDisconnected(
			int peerId,
			string reason)
		{
			this._peerStatuses.Remove(peerId);
			this.PeerReadyStates.Remove(peerId);
			this.PeerSurvivorClaims.Remove(peerId);
			this.PeerSurfaceSpotSelections.Remove(peerId);

			if (this._spectatorPeerId == peerId)
				this._spectatorPeerId = -1;

			this.RefreshDeck();

			if (this._subscribedNetworkManager != null &&
				this._subscribedNetworkManager.IsHost &&
				SceneManager.GetActiveScene().name ==
				"_Diving")
			{
				this.CheckIfAllDivingPeersFinished();
			}
		}

		private void OnGUI()
		{
			if (this.LocalStatus != DiveStatus.Active &&
				this.LocalStatus != DiveStatus.InHub &&
				!this.IsPerformingFinalOutro &&
				SceneManager.GetActiveScene().name == "_Diving" &&
				!string.IsNullOrEmpty(
					this._spectatorBannerText))
			{
				GUIStyle style =
					new GUIStyle(GUI.skin.box)
					{
						fontSize = 20,
						alignment =
							TextAnchor.MiddleCenter,
						normal =
						{
							textColor =
								Color.white
						}
					};

				GUI.Box(
					new Rect(
						(Screen.width / 2) - 250,
						40,
						500,
						50),
					this._spectatorBannerText,
					style);
			}
		}

		private void OnDestroy()
		{
			SceneManager.sceneLoaded -=
				this.OnSceneLoaded;

			if (this._subscribedNetworkManager != null)
			{
				this._subscribedNetworkManager.MessageReceived -=
					this.OnMessageReceived;

				this._subscribedNetworkManager.PeerDisconnected -=
					this.OnPeerDisconnected;

				this._subscribedNetworkManager.PeerConnected -=
					this.OnPeerConnected;
			}

			if (Instance == this)
				Instance = null;
		}
	}

	[HarmonyPatch(typeof(SurfaceTrigger), "TriggerInternal")]
	internal static class SurfaceTrigger_TriggerInternal_Patch
	{
		private static bool Prefix(
			SurfaceTrigger __instance)
		{
			__instance.enabled = false;

			return DiveTransitionManager.Instance?
				.OnSurfacingTriggered(__instance)
				?? true;
		}
	}

	[HarmonyPatch(
		typeof(PlayerDamageProcessor),
		nameof(PlayerDamageProcessor.Die),
		new Type[]
		{
			typeof(IDamageSource),
			typeof(bool)
		})]
	internal static class PlayerDamageProcessor_Die_Patch
	{
		private static void Postfix()
		{
			DiveTransitionManager.Instance?
				.OnLocalPlayerDied();
		}
	}

	[HarmonyPatch(
		typeof(PlayerDamageFeedback),
		nameof(PlayerDamageFeedback.DisplayDeathFeedback))]
	internal static class PlayerDamageFeedback_DisplayDeathFeedback_Patch
	{
		private static void Postfix(string source)
		{
			DiveSyncManager.Instance?.SetLocalDeathAnimation(
				string.Equals(
					source,
					"oxygen",
					StringComparison.OrdinalIgnoreCase)
					? "death_drowning"
					: "dead");
		}
	}

	[HarmonyPatch(
		typeof(DeathPanel),
		nameof(DeathPanel.Display))]
	internal static class DeathPanel_Display_Patch
	{
		private static bool Prefix(
			DeathPanel __instance)
		{
			bool isMultiplayer =
				NetworkManager.Instance != null &&
				NetworkManager.Instance.IsConnected &&
				NetworkManager.Instance.ConnectedPeers.Count > 0;

			if (isMultiplayer)
			{
				__instance.gameObject.SetActive(false);
				return false;
			}

			return true;
		}
	}

	[HarmonyPatch(typeof(HubOrchestrator), "Start")]
	internal static class HubOrchestrator_Start_Patch
	{
		private static void Postfix()
		{
			if (Singleton<GameFlowManager>.HasInstance())
				Singleton<GameFlowManager>.Instance.ReleaseAllLockLevels();

			Time.timeScale = 1f;
			Cursor.visible = true;
			Cursor.lockState = CursorLockMode.None;

			foreach (CanvasGroup cg in
				UnityEngine.Object.FindObjectsByType<CanvasGroup>(FindObjectsSortMode.None))
			{
				if (cg != null &&
					(cg.name.Contains("Damage") ||
					 cg.name.Contains("Heal") ||
					 cg.name.Contains("Hurt") ||
					 cg.name.Contains("Blood")))
				{
					cg.alpha = 0f;
				}
			}
		}
	}

	[HarmonyPatch(
		typeof(DivingLocationTrigger),
		"OnTriggerExit2D")]
	internal static class DivingLocationTrigger_OnTriggerExit2D_Patch
	{
		private static Exception Finalizer(
			Exception __exception) => null;
	}

	[HarmonyPatch(
		typeof(ExtractorLocationTrigger),
		"OnTriggerExit2D")]
	internal static class ExtractorLocationTrigger_OnTriggerExit2D_Patch
	{
		private static Exception Finalizer(
			Exception __exception) => null;
	}

	[HarmonyPatch(
		typeof(PlayerLocation),
		"OnExitLocation")]
	internal static class PlayerLocation_OnExitLocation_Patch
	{
		private static Exception Finalizer(
			Exception __exception) => null;
	}

	[HarmonyPatch(
		typeof(PlayerDarknessDetection),
		"OnDestroy")]
	internal static class PlayerDarknessDetection_OnDestroy_Patch
	{
		private static Exception Finalizer(
			Exception __exception) => null;
	}

	[HarmonyPatch(typeof(ProtoEntrance), "Update")]
	internal static class ProtoEntrance_SpectatorVcam_Patch
	{
		private static bool Prefix(ProtoEntrance __instance)
		{
			if (DiveTransitionManager.Instance == null || __instance == null)
				return true;

			Component vcam = DiveTransitionManager.EntranceVcamField?.GetValue(__instance) as Component;
			if (vcam != null && DiveTransitionManager.Instance.IsSpectatorManagedVcam(vcam.gameObject))
				return false;

			return true;
		}
	}
}