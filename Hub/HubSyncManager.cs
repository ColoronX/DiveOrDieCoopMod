using System;
using System.Collections.Generic;
using System.Reflection;
using BepInEx.Logging;
using DiveOrDieCoop.Diving;
using DiveOrDieCoop.Networking;
using DiveOrDieCoop.Networking.Protocol;
using DRS.Patterns;
using ED.Hub;
using HarmonyLib;
using Newtonsoft.Json;
using Newtonsoft.Json.Converters;
using Newtonsoft.Json.Serialization;
using UnityEngine;
using UnityEngine.SceneManagement;

namespace DiveOrDieCoop.Hub
{
	public sealed class HubSyncManager : MonoBehaviour
	{
		public static HubSyncManager Instance { get; private set; }
		public static bool IsApplyingSync { get; private set; } = false;
		private const float SendIntervalSeconds = 1f;

		public bool HasReceivedPostDiveSync { get; set; }

		public class HubStateContractResolver : DefaultContractResolver
		{
			protected override JsonProperty CreateProperty(MemberInfo member, MemberSerialization memberSerialization)
			{
				JsonProperty prop = base.CreateProperty(member, memberSerialization);

				if (member is PropertyInfo propertyInfo)
				{
					if (propertyInfo.GetIndexParameters().Length > 0)
					{
						prop.Ignored = true;
						return prop;
					}

					if (!prop.Writable && propertyInfo.GetSetMethod(true) != null)
					{
						prop.Writable = true;
					}

					if (propertyInfo.Name == "LastGainedExperience")
					{
						prop.Ignored = false;
						prop.Writable = true;
					}
				}

				return prop;
			}
		}

		public static readonly JsonSerializerSettings JsonSettings = new JsonSerializerSettings
		{
			ContractResolver = new HubStateContractResolver(),
			Converters = { new StringEnumConverter() },
			NullValueHandling = NullValueHandling.Ignore,
			ObjectCreationHandling = ObjectCreationHandling.Replace,
			ReferenceLoopHandling = ReferenceLoopHandling.Ignore
		};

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
			this._log = BepInEx.Logging.Logger.CreateLogSource(PluginInfo.NAME + ".HubSync");
			SceneManager.sceneLoaded += this.OnSceneLoaded;
		}

		private void Update()
		{
			NetworkManager net = NetworkManager.Instance;
			if (net != null && !ReferenceEquals(net, this._subscribedNetworkManager))
			{
				if (this._subscribedNetworkManager != null)
				{
					this._subscribedNetworkManager.MessageReceived -= this.OnMessageReceived;
					this._subscribedNetworkManager.PeerConnected -= this.OnPeerConnected;
				}
				this._subscribedNetworkManager = net;
				this._subscribedNetworkManager.MessageReceived += this.OnMessageReceived;
				this._subscribedNetworkManager.PeerConnected += this.OnPeerConnected;
			}

			if (this._currentOrchestrator == null || net == null || !net.IsHost) return;
			if (SceneManager.GetActiveScene().name == "_Diving") return;

			this._sendTimer += Time.deltaTime;
			if (this._sendTimer >= SendIntervalSeconds)
			{
				this._sendTimer = 0f;
				this.SendHubStateIfChanged();
			}
		}

		public void ForceSendSync()
		{
			this._sendTimer = SendIntervalSeconds; 
		}

		private void OnPeerConnected(PeerInfo peer)
		{
			if (NetworkManager.Instance == null) return;

			if (NetworkManager.Instance.IsHost)
			{
				this.SendFullStateTo(peer.PeerId);
			}
			else
			{
				NetworkManager.Instance.SendToHost(new HubSyncRequestMessage().ToNetMessage());
			}
		}

		public void SendFullStateTo(int peerId)
		{
			GameState gs = Singleton<GameState>.Instance;
			if (gs == null || gs.CampState == null || gs.ProgressionState == null) return;

			try
			{
				string campJson = JsonConvert.SerializeObject(gs.CampState, Formatting.None, JsonSettings);
				string progJson = JsonConvert.SerializeObject(gs.ProgressionState, Formatting.None, JsonSettings);
				string poolJson = gs.PoolState != null ? JsonConvert.SerializeObject(gs.PoolState, Formatting.None, JsonSettings) : string.Empty;

				NetworkManager.Instance?.SendToPeer(peerId, new HubStateSyncMessage
				{
					CampStateJson = campJson,
					ProgressionStateJson = progJson,
					PoolStateJson = poolJson
				}.ToNetMessage());
				this.SendMapFogToPeer(peerId);
				this._log.LogInfo($"[Host] Sent synchronized Hub state to peer {peerId}.");
			}
			catch (Exception ex)
			{
				this._log.LogWarning($"Failed to serialize state for peer {peerId}: {ex.Message}");
			}
		}

		private void OnSceneLoaded(Scene scene, LoadSceneMode mode)
		{
			if (scene.name == "_Hub")
			{
				this.HasReceivedPostDiveSync = false;
				this._lastCampJson = null;
				this._lastProgJson = null;
				this._lastPoolJson = null;
			}

			HubOrchestrator orchestrator = FindAnyObjectByType<HubOrchestrator>();
			if (orchestrator != null && this._currentOrchestrator != orchestrator)
			{
				this._currentOrchestrator = orchestrator;
				if (NetworkManager.Instance != null && NetworkManager.Instance.IsConnected)
				{
					if (NetworkManager.Instance.IsHost)
					{
						this.RefreshLocalLibraryMapFromDisk();
						foreach (int peerId in NetworkManager.Instance.ConnectedPeers.Keys)
							this.SendMapFogToPeer(peerId);
					}
					else
					{
						NetworkManager.Instance.SendToHost(new HubSyncRequestMessage().ToNetMessage());
						if (this._clientSyncedMapFogPng != null)
							this.ApplyMapFogToLibraryUi(this._clientSyncedMapFogPng);
					}
				}
				else
				{
					this.RefreshLocalLibraryMapFromDisk();
				}
			}
			else if (orchestrator == null && this._currentOrchestrator != null)
			{
				this._currentOrchestrator = null;
				this._lastCampJson = null;
				this._lastProgJson = null;
				this._lastPoolJson = null;
			}
		}

		private void SendHubStateIfChanged()
		{
			GameState gs = Singleton<GameState>.Instance;
			if (gs == null || gs.CampState == null || gs.ProgressionState == null) return;

			if (this._currentOrchestrator == null || !Singleton<SceneLoader>.HasInstance() || Singleton<SceneLoader>.Instance.LoadedScene != SceneLoader.eScene.Hub)
			{
				return;
			}

			this.ReconcileHostCraftObjectives();

			try
			{
				string campJson = JsonConvert.SerializeObject(gs.CampState, Formatting.None, JsonSettings);
				string progJson = JsonConvert.SerializeObject(gs.ProgressionState, Formatting.None, JsonSettings);
				string poolJson = gs.PoolState != null ? JsonConvert.SerializeObject(gs.PoolState, Formatting.None, JsonSettings) : string.Empty;

				if (campJson != this._lastCampJson || progJson != this._lastProgJson || poolJson != this._lastPoolJson)
				{
					this._lastCampJson = campJson;
					this._lastProgJson = progJson;
					this._lastPoolJson = poolJson;
					NetworkManager.Instance?.Broadcast(new HubStateSyncMessage
					{
						CampStateJson = campJson,
						ProgressionStateJson = progJson,
						PoolStateJson = poolJson
					}.ToNetMessage());
				}
			}
			catch { }
		}

		private static MethodInfo _loadImageMethod;
		private byte[] _clientSyncedMapFogPng;

		private void SendMapFogToPeer(int peerId)
		{
			NetworkManager net = NetworkManager.Instance;
			GameState gs = Singleton<GameState>.Instance;
			if (net == null || !net.IsHost || gs == null || gs.CurrentSaveSlot < 0)
				return;

			try
			{
				string mapPath = DiveOrDieCoop.Patches.CoopSavePathHelper.MapPath(gs.CurrentSaveSlot);
				byte[] pngBytes = System.IO.File.Exists(mapPath)
					? System.IO.File.ReadAllBytes(mapPath)
					: Array.Empty<byte>();
				net.SendToPeer(peerId, new NetMessage(MessageType.MapFogSync, pngBytes), reliable: true);
			}
			catch (Exception ex)
			{
				this._log.LogWarning($"[Host] Failed to send map fog to peer {peerId}: {ex.Message}");
			}
		}

		private void ApplySyncedMapFog(byte[] pngBytes)
		{
			this._clientSyncedMapFogPng = pngBytes ?? Array.Empty<byte>();

			try
			{
				string mapPath = DiveOrDieCoop.Patches.CoopSavePathHelper.MapPath(-1);
				if (this._clientSyncedMapFogPng.Length > 0)
				{
					string dir = System.IO.Path.GetDirectoryName(mapPath);
					if (!string.IsNullOrEmpty(dir))
						System.IO.Directory.CreateDirectory(dir);
					System.IO.File.WriteAllBytes(mapPath, this._clientSyncedMapFogPng);
				}
				else if (System.IO.File.Exists(mapPath))
				{
					System.IO.File.Delete(mapPath);
				}
			}
			catch (Exception ex)
			{
				this._log.LogWarning($"[Client] Failed writing synced map fog file: {ex.Message}");
			}

			this.ApplyMapFogToLibraryUi(this._clientSyncedMapFogPng);
		}

		public void RefreshLocalLibraryMapFromDisk()
		{
			NetworkManager net = NetworkManager.Instance;
			bool isClient = net != null && net.IsConnected && !net.IsHost;

			if (isClient && this._clientSyncedMapFogPng != null)
			{
				this.ApplyMapFogToLibraryUi(this._clientSyncedMapFogPng);
				return;
			}

			GameState gs = Singleton<GameState>.Instance;
			int slot = isClient ? -1 : (gs != null ? gs.CurrentSaveSlot : -1);
			if (!isClient && slot < 0)
				return;

			try
			{
				string mapPath = DiveOrDieCoop.Patches.CoopSavePathHelper.MapPath(slot);
				byte[] pngBytes = System.IO.File.Exists(mapPath)
					? System.IO.File.ReadAllBytes(mapPath)
					: Array.Empty<byte>();
				this.ApplyMapFogToLibraryUi(pngBytes);
			}
			catch (Exception ex)
			{
				this._log.LogWarning($"Failed refreshing local library map from disk: {ex.Message}");
			}
		}

		private void ApplyMapFogToLibraryUi(byte[] pngBytes)
		{
			MenuLibraryTabMap tabMap = FindAnyObjectByType<MenuLibraryTabMap>(FindObjectsInactive.Include);
			if (tabMap == null)
				return;

			try
			{
				RenderTexture unveilRt = AccessTools.Field(typeof(MenuLibraryTabMap), "_unveilRenderTexture")?.GetValue(tabMap) as RenderTexture;
				if (unveilRt != null)
				{
					if (!unveilRt.IsCreated())
						unveilRt.Create();
					if (pngBytes != null && pngBytes.Length > 0)
					{
						if (_loadImageMethod == null)
						{
							Type imgConv = AccessTools.TypeByName("UnityEngine.ImageConversion");
							_loadImageMethod = imgConv?.GetMethod("LoadImage", new[] { typeof(Texture2D), typeof(byte[]) });
						}

						if (_loadImageMethod != null)
						{
							Texture2D tex = new Texture2D(2, 2);
							bool loaded = (bool)_loadImageMethod.Invoke(null, new object[] { tex, pngBytes });
							if (loaded)
								Graphics.Blit(tex, unveilRt);
							Destroy(tex);
						}
					}
					else
					{
						RenderTexture prev = RenderTexture.active;
						RenderTexture.active = unveilRt;
						GL.Clear(false, true, Const.FOG_COLOR);
						RenderTexture.active = prev;
					}
				}

				CampState camp = Singleton<GameState>.Instance?.CampState;
				List<ED.Diving.MapLocation> allLocs = AccessTools.Field(typeof(MenuLibraryTabMap), "_mapLocations")?.GetValue(tabMap) as List<ED.Diving.MapLocation>;
				if (camp != null && allLocs != null)
				{
					List<ED.Diving.MapLocation> unlocked = new List<ED.Diving.MapLocation>();
					for (int i = 0; i < allLocs.Count; i++)
					{
						ED.Diving.MapLocation loc = allLocs[i];
						if (loc != null && camp.GetItem(ItemType.MAP, loc.LocationId) != null)
							unlocked.Add(loc);
					}

					AccessTools.Field(typeof(MenuLibraryTabMap), "_unlockedMapLocations")?.SetValue(tabMap, unlocked);
					AccessTools.Method(typeof(MenuLibraryTabMap), "InitializeLocations")?.Invoke(tabMap, new object[] { unlocked });
					AccessTools.Method(typeof(MenuLibraryTabMap), "RefreshNoAreaCover")?.Invoke(tabMap, null);
				}
			}
			catch (Exception ex)
			{
				this._log.LogWarning($"[Client] Failed applying synced map fog to Library UI: {ex.Message}");
			}
		}

		private void OnMessageReceived(int peerId, NetMessage message)
		{
			NetworkManager net = NetworkManager.Instance;
			if (net == null) return;

			if (message.Type == MessageType.HubSyncRequest && net.IsHost)
			{
				ProgressionState prog = Singleton<GameState>.Instance?.ProgressionState;
				bool hostPendingHubPreProcess = prog != null &&
					(prog.skippedDay || (prog.divingState != null && prog.divingState.diveFinished && !prog.divingState.postDiveProcessed));
				if (!hostPendingHubPreProcess)
					this.SendFullStateTo(peerId);
			}
			else if (message.Type == MessageType.MapFogSync && !net.IsHost)
			{
				this.ApplySyncedMapFog(message.Payload);
			}
			else if (message.Type == MessageType.HubStateSync)
			{
				HubStateSyncMessage msg = HubStateSyncMessage.FromPayload(message.Payload);

				if (net.IsHost)
				{
					if (HubActionSyncManager.Instance != null && HubActionSyncManager.Instance.AllowClientCampControl)
					{
						this.ApplySyncedState(msg);
						this.ReconcileHostCraftObjectives();
						Singleton<GameState>.Instance?.Save();
						this.RefreshHubUI();
						this.ForceSendSync();
					}
					else
					{
						this.SendFullStateTo(peerId);
					}
					return;
				}

				this.ApplySyncedState(msg);

				string activeScene = SceneManager.GetActiveScene().name;
				bool inGameScene = activeScene == "_Hub" || activeScene == "_Diving" ||
				                   (Singleton<SceneLoader>.HasInstance() && 
				                    (Singleton<SceneLoader>.Instance.LoadedScene == SceneLoader.eScene.Hub || 
				                     Singleton<SceneLoader>.Instance.LoadedScene == SceneLoader.eScene.Diving));

				if (!inGameScene)
				{
					this._log.LogInfo("[Client] Loading into Hub...");
					if (Singleton<SceneLoader>.HasInstance())
					{
						Singleton<SceneLoader>.Instance.LoadScene(SceneLoader.eScene.Hub, false, true, false);
					}
					return;
				}

				this.RefreshHubUI();
			}
		}

		private int _lastObjectiveManagerId;
		private string _lastObjectivesSignature;

		private void SyncHubMenuStateAndObjectives()
		{
			ProgressionState prog = Singleton<GameState>.Instance?.ProgressionState;
			if (prog == null)
				return;

			HubMenuManager menuManager = FindAnyObjectByType<HubMenuManager>();
			if (menuManager != null)
			{
				foreach (string menuId in Const.MENUS)
				{
					try
					{
						menuManager.SetMenuLock(menuId, prog.IsMenuLocked(menuId));
						menuManager.SetMenuMark(menuId, prog.IsMenuMarked(menuId));
						bool highlighted = prog.highlightedMenus != null && prog.highlightedMenus.Contains(menuId);
						menuManager.SetMenuHighlight(menuId, highlighted);
					}
					catch { }
				}

				try
				{
					menuManager.UpdateAvailableMenus();
					menuManager.UpdateMenuNavigation();
					menuManager.UpdateSideBarState();
				}
				catch { }
			}

			NetworkManager net = NetworkManager.Instance;
			if (net != null && net.IsConnected && !net.IsHost)
			{
				ObjectiveManager objMgr = FindAnyObjectByType<ObjectiveManager>();
				if (objMgr != null && objMgr.gameObject.activeInHierarchy)
				{
					string sig = BuildObjectivesSignature(prog.activeObjectives);
					int mgrId = objMgr.GetInstanceID();
					if (mgrId != this._lastObjectiveManagerId || sig != this._lastObjectivesSignature)
					{
						this._lastObjectiveManagerId = mgrId;
						this._lastObjectivesSignature = sig;
						objMgr.UpdateObjectives();
					}
				}
			}
		}

		private static string BuildObjectivesSignature(List<ObjectiveData> objectives)
		{
			if (objectives == null || objectives.Count == 0)
				return string.Empty;

			System.Text.StringBuilder sb = new System.Text.StringBuilder(objectives.Count * 24);
			for (int i = 0; i < objectives.Count; i++)
			{
				ObjectiveData o = objectives[i];
				if (o == null) continue;
				sb.Append(o.Id).Append(':').Append(o.ObjectiveGoalCurrentCount).Append(';');
			}
			return sb.ToString();
		}

		private void ReconcileHostCraftObjectives()
		{
			NetworkManager net = NetworkManager.Instance;
			if (net != null && net.IsConnected && !net.IsHost)
				return;

			GameState gs = Singleton<GameState>.Instance;
			CampState camp = gs?.CampState;
			ProgressionState prog = gs?.ProgressionState;
			if (camp == null || prog?.activeObjectives == null || prog.activeObjectives.Count == 0)
				return;

			bool updated = false;
			for (int i = 0; i < prog.activeObjectives.Count; i++)
			{
				ObjectiveData obj = prog.activeObjectives[i];
				if (obj == null ||
					obj.ObjectiveGoal != ObjectiveGoal.CRAFT ||
					string.IsNullOrEmpty(obj.ObjectiveGoalId) ||
					obj.ObjectiveGoalCurrentCount >= obj.ObjectiveGoalRequiredAmount)
				{
					continue;
				}

				if (camp.GetHeldItemCount(ItemType.USABLE_TOOL, obj.ObjectiveGoalId) > 0 ||
					camp.GetHeldItemCount(ItemType.EQUIPMENT, obj.ObjectiveGoalId) > 0 ||
					camp.GetHeldItemCount(ItemType.UPGRADE, obj.ObjectiveGoalId) > 0)
				{
					obj.Autocomplete();
					updated = true;
				}
			}

			if (updated)
			{
				ObjectiveManager objMgr = FindAnyObjectByType<ObjectiveManager>();
				if (objMgr != null && objMgr.gameObject.activeInHierarchy)
					objMgr.UpdateObjectives();

				Singleton<GameState>.Instance?.Save();
				this.ForceSendSync();
			}
		}

		public void RefreshHubUI()
		{
			if (this._currentOrchestrator != null)
			{
				AccessTools.Method(typeof(HubOrchestrator), "UpdateWidgetsAndMenu")?.Invoke(this._currentOrchestrator, null);

				HubEnvironmentManager env = FindAnyObjectByType<HubEnvironmentManager>();
				if (env != null && Singleton<GameState>.Instance?.ProgressionState != null)
				{
					env.SetEnvironment(Singleton<GameState>.Instance.ProgressionState.hubEnvironmentType);
				}

				this.SyncHubMenuStateAndObjectives();
				this.RefreshOpenMenuUI();
			}

			foreach (WidgetMoraleAndNutrition widget in Resources.FindObjectsOfTypeAll<WidgetMoraleAndNutrition>())
			{
				if (widget != null && widget.gameObject.scene.isLoaded)
				{
					widget.UpdateState();
				}
			}
		}

		private void RefreshOpenMenuUI()
		{
			HubMenuManager menuManager = FindAnyObjectByType<HubMenuManager>();
			if (menuManager == null || menuManager.CurrentOpenMenu == null) return;

			Menu openMenu = menuManager.CurrentOpenMenu;

			if (openMenu is MenuInfirmary infirmary)
			{
				MenuInfirmaryTreatmentPanel treatmentPanel = AccessTools.Field(typeof(MenuInfirmary), "_treatmentPanel")?.GetValue(infirmary) as MenuInfirmaryTreatmentPanel;
				if (treatmentPanel != null && treatmentPanel.gameObject.activeSelf)
				{
					SurvivorData currentSurvivor = AccessTools.Field(typeof(MenuInfirmaryTreatmentPanel), "_survivorData")?.GetValue(treatmentPanel) as SurvivorData;
					if (currentSurvivor != null)
					{
						SurvivorData freshSurvivor = Singleton<GameState>.Instance?.CampState?.GetSurvivor(currentSurvivor.Id);
						if (freshSurvivor != null)
						{
							treatmentPanel.SetData(freshSurvivor);
						}
					}
				}
				infirmary.UpdateBedCards();
			}
			else if (openMenu is MenuLighthouse lighthouse)
			{
				lighthouse.UpdateVisitingSurvivorList();
				lighthouse.UpdateCampStatus();
				lighthouse.UpdateExpeditionCards();
			}
			else if (openMenu is MenuFishingHut fishingHut)
			{
				fishingHut.UpdateUI();
			}
			else if (openMenu is MenuAltar altar)
			{
				altar.UpdateTributesDisplay();
				altar.UpdateSelectedIdolDisplay();
			}
			else if (openMenu is MenuMemorial memorial)
			{
				memorial.UpdateDeadList();
				memorial.UpdateBurningDetails();
			}
			else if (openMenu is MenuWorkshop workshop)
			{
				Singleton<GameState>.Instance?.CampState?.UpdateAvailableCraftingRecipes();

				var usablesCrafting = AccessTools.Field(typeof(MenuWorkshop), "_usablesCrafting")?.GetValue(workshop) as MenuWorkshopCraftingInventory;
				var upgradesCrafting = AccessTools.Field(typeof(MenuWorkshop), "_upgradesCrafting")?.GetValue(workshop) as MenuWorkshopCraftingInventory;
				var selectedPanel = AccessTools.Field(typeof(MenuWorkshop), "_selectedPanel")?.GetValue(workshop) as MenuWorkshopSelectedPanel;

				usablesCrafting?.UpdateCraftablesList();
				upgradesCrafting?.UpdateCraftablesList();

				if (selectedPanel != null && selectedPanel.gameObject.activeSelf)
				{
					bool isPopupOpen = (bool)(AccessTools.Field(typeof(MenuWorkshopSelectedPanel), "_craftedItemDisplayed")?.GetValue(selectedPanel) ?? false);
					if (!isPopupOpen)
					{
						var craftableData = AccessTools.Field(typeof(MenuWorkshopSelectedPanel), "_craftableData")?.GetValue(selectedPanel) as CraftableItemData;
						if (craftableData != null)
						{
							selectedPanel.Display(craftableData);
						}
					}
				}
			}
			else if (openMenu is MenuDivingDeck divingDeck)
			{
				MenuDivingDeckSurvivorLoadout loadout = AccessTools.Field(typeof(MenuDivingDeck), "_survivorLoadout")?.GetValue(divingDeck) as MenuDivingDeckSurvivorLoadout;
				if (loadout != null && (loadout.SelectionInventory == null || !loadout.SelectionInventory.IsDisplayed))
				{
					SurvivorData current = AccessTools.Field(typeof(MenuDivingDeckSurvivorLoadout), "_survivorData")?.GetValue(loadout) as SurvivorData;
					if (current != null)
					{
						SurvivorData fresh = Singleton<GameState>.Instance?.CampState?.GetSurvivor(current.Id);
						if (fresh != null)
						{
							loadout.SetData(fresh);
							divingDeck.UpdateSelectedSurvivorStats();
						}
					}
				}
			}
			else if (openMenu is MenuTownhall townhall)
			{
				SurvivorLevelUpPanel levelUpPanel = AccessTools.Field(typeof(MenuTownhall), "_survivorLevelUpPanel")?.GetValue(townhall) as SurvivorLevelUpPanel;
				bool levelUpOpen = levelUpPanel != null && levelUpPanel.gameObject.activeSelf;

				if (levelUpOpen)
				{
					FieldInfo curSurvField = AccessTools.Field(typeof(SurvivorLevelUpPanel), "_currentLevelingUpSurvivor");
					SurvivorData cur = curSurvField?.GetValue(levelUpPanel) as SurvivorData;
					SurvivorData fresh = cur != null ? Singleton<GameState>.Instance?.CampState?.GetSurvivor(cur.Id) : null;

					if (fresh == null || fresh.Level >= 12 || fresh.Experience < Const.LEVEL_EXP[fresh.Level - 1])
					{
						object proc = AccessTools.Field(typeof(SurvivorLevelUpPanel), "_currentLevelUpProcess")?.GetValue(levelUpPanel);
						if (proc != null)
							levelUpPanel.CloseButton();
						else
							townhall.OnLevelUpComplete();

						townhall.UpdateSurvivorList();
						townhall.UpdateTownhallLevelUpIndicator();
					}
					else
					{
						curSurvField?.SetValue(levelUpPanel, fresh);
					}
				}
				else
				{
					SurvivorTownhallCard selectedCard = AccessTools.Field(typeof(MenuTownhall), "_selectedSurvivorCard")?.GetValue(townhall) as SurvivorTownhallCard;
					string selectedId = selectedCard?.GetData()?.Id;
					townhall.UpdateSurvivorList();
					townhall.UpdateTownhallLevelUpIndicator();
					if (!string.IsNullOrEmpty(selectedId) && Singleton<GameState>.Instance?.CampState?.GetSurvivor(selectedId) != null)
						townhall.SelectSurvivor(selectedId);
				}
			}
		}

		private void ApplySyncedState(HubStateSyncMessage msg)
		{
			IsApplyingSync = true;
			try
			{
				CampState newCamp = JsonConvert.DeserializeObject<CampState>(msg.CampStateJson, JsonSettings);
				ProgressionState newProg = !string.IsNullOrEmpty(msg.ProgressionStateJson)
					? JsonConvert.DeserializeObject<ProgressionState>(msg.ProgressionStateJson, JsonSettings)
					: null;
				PoolState newPool = !string.IsNullOrEmpty(msg.PoolStateJson) 
					? JsonConvert.DeserializeObject<PoolState>(msg.PoolStateJson, JsonSettings) 
					: null;

				GameState gs = Singleton<GameState>.Instance;
				if (gs == null) return;

				DivingState localDivingState = gs.ProgressionState?.divingState;

				if (NetworkManager.Instance != null && !NetworkManager.Instance.IsHost)
				{
					AccessTools.Field(typeof(GameState), "_currentSaveSlot")?.SetValue(gs, -1);

					if (newProg != null && localDivingState != null)
					{
						newProg.divingState = localDivingState;
					}
				}

				if (newCamp != null) AccessTools.Field(typeof(GameState), "_campState")?.SetValue(gs, newCamp);
				
				if (NetworkManager.Instance == null || !NetworkManager.Instance.IsHost)
				{
					if (newProg != null) AccessTools.Field(typeof(GameState), "_progressionState")?.SetValue(gs, newProg);
				}
				else
				{
					if (localDivingState != null && gs.ProgressionState != null)
					{
						gs.ProgressionState.divingState = localDivingState;
					}
				}

				if (newPool != null) AccessTools.Field(typeof(GameState), "_poolState")?.SetValue(gs, newPool);

				this.HasReceivedPostDiveSync = true;
			}
			catch (Exception e)
			{
				this._log.LogError("Error deserializing Hub State: " + e);
			}
			finally
			{
				IsApplyingSync = false;
			}
		}

		private void OnDestroy()
		{
			SceneManager.sceneLoaded -= this.OnSceneLoaded;
			if (this._subscribedNetworkManager != null)
			{
				this._subscribedNetworkManager.MessageReceived -= this.OnMessageReceived;
				this._subscribedNetworkManager.PeerConnected -= this.OnPeerConnected;
			}
			if (Instance == this) Instance = null;
		}

		private ManualLogSource _log;
		private NetworkManager _subscribedNetworkManager;
		private HubOrchestrator _currentOrchestrator;
		private float _sendTimer;
		private string _lastCampJson;
		private string _lastProgJson;
		private string _lastPoolJson;
	}

	[HarmonyPatch(typeof(GameState), nameof(GameState.Save))]
	internal static class GameState_Save_Patch
	{
		private static bool Prefix()
		{
			if (NetworkManager.Instance != null && NetworkManager.Instance.IsConnected && !NetworkManager.Instance.IsHost)
			{
				return false;
			}
			return true;
		}
	}

	[HarmonyPatch(typeof(MenuLibraryTabMap), "DisplayInternal")]
	internal static class MenuLibraryTabMap_DisplayInternal_CoopPatch
	{
		private static void Prefix()
		{
			HubSyncManager.Instance?.RefreshLocalLibraryMapFromDisk();
		}
	}
}

