using System;
using System.Collections.Generic;
using System.Linq;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Text;
using System.Threading;
using BepInEx.Logging;
using DiveOrDieCoop.Diving;
using DiveOrDieCoop.Hub;
using DiveOrDieCoop.Networking;
using DiveOrDieCoop.Networking.LAN;
using DiveOrDieCoop.Networking.Protocol;
#if STEAMWORKS_NET
using DiveOrDieCoop.Networking.Steam;
using Steamworks;
#endif
using DRS.Patterns;
using ED.Diving;
using UnityEngine;
using UnityEngine.InputSystem;
using UnityEngine.SceneManagement;

namespace DiveOrDieCoop.UI
{
	public sealed class CoopDebugOverlay : MonoBehaviour
	{
		public static CoopDebugOverlay Instance { get; private set; }

		private const string Success = "#55ff55";
		private const string Info = "#55ffff";
		private const string Warning = "#ffaa55";
		private const string Danger = "#ff5555";
		private const string Muted = "#aaaaaa";
		private static readonly Color DangerButtonColor = new Color(1f, 0.4f, 0.4f);

		private int _selectedTab;
		private bool _visible;
		private Vector2 _scrollPos;
		private Rect _windowRect = new Rect(30, 30, 520, 560);
		private string _addressField = "127.0.0.1";
		private string _portField = "27511";
		private string _steamIdField = string.Empty;
		private string _status = string.Empty;
		private ManualLogSource _log;
		private NetworkManager _subscribedNet;

		private readonly List<string> _logEntries = new List<string>();
		private readonly object _logLock = new object();
		private readonly object _discoveredLock = new object();
		private readonly List<DiscoveredHost> _discovered = new List<DiscoveredHost>();
		private CancellationTokenSource _discoveryCts;
		private volatile bool _isDiscoveringLan;

		private readonly List<string> _cachedLocalIps = new List<string>();
		private bool _ipsCached;

		private bool _lockGameInput;
		private int _inputLockHandle = -1;

		private GUIStyle _richLabel;
		private GUIStyle _wrapRichLabel;

		private void Awake()
		{
			if (Instance != null && Instance != this) { Destroy(this.gameObject); return; }
			Instance = this;
			this._log = BepInEx.Logging.Logger.CreateLogSource("DiveOrDieCoop.Overlay");
			SceneManager.sceneLoaded += this.OnSceneLoaded;
		}

		private void OnSceneLoaded(Scene scene, LoadSceneMode mode)
		{
			if (mode == LoadSceneMode.Single)
				this.ReleaseInputLock();
		}

		private void OnDisable()
		{
			this.ReleaseInputLock();
			this.UnsubscribeNetwork();
		}

		private void OnDestroy()
		{
			SceneManager.sceneLoaded -= this.OnSceneLoaded;
			this.ReleaseInputLock();
			this.CancelDiscovery();
			this.UnsubscribeNetwork();
			if (Instance == this) Instance = null;
		}

		public void OpenToSteamTab()
		{
			this.SetVisible(true);
			this._selectedTab = 0;
#if STEAMWORKS_NET
			SteamLobbyManager.Instance?.RefreshLobbies();
#endif
		}

		private void Update()
		{
			NetworkManager net = NetworkManager.Instance;
			if (net != null && !ReferenceEquals(net, this._subscribedNet))
			{
				this.UnsubscribeNetwork();
				this._subscribedNet = net;
				this._subscribedNet.StatusChanged += this.OnStatusChanged;
				this._subscribedNet.ConnectionRejected += this.OnConnectionRejected;
			}

			bool toggle = false;
			if (Keyboard.current != null && Keyboard.current.f6Key.wasPressedThisFrame)
				toggle = true;
			else
			{
				try { if (Input.GetKeyDown(KeyCode.F6)) toggle = true; } catch { }
			}

			if (toggle)
				this.SetVisible(!this._visible);
		}

		private void SetVisible(bool visible)
		{
			this._visible = visible;
			if (visible && this._lockGameInput)
				this.AcquireInputLock();
			else if (!visible)
				this.ReleaseInputLock();
		}

		private void AcquireInputLock()
		{
			if (this._inputLockHandle != -1)
				return;

			if (Singleton<GameFlowManager>.HasInstance() && Singleton<GameFlowManager>.Instance != null)
				this._inputLockHandle = Singleton<GameFlowManager>.Instance.SetLockLevel(InputLockLevel.SOFT_LOCKED);
		}

		private void ReleaseInputLock()
		{
			if (this._inputLockHandle == -1)
				return;

			if (Singleton<GameFlowManager>.HasInstance() && Singleton<GameFlowManager>.Instance != null)
				Singleton<GameFlowManager>.Instance.ReleaseLockLevel(this._inputLockHandle);

			this._inputLockHandle = -1;
		}

		private void UnsubscribeNetwork()
		{
			if (this._subscribedNet != null)
			{
				this._subscribedNet.StatusChanged -= this.OnStatusChanged;
				this._subscribedNet.ConnectionRejected -= this.OnConnectionRejected;
				this._subscribedNet = null;
			}
		}

		private void OnGUI()
		{
			if (!this._visible) return;

			this.EnsureStyles();

			float maxW = Mathf.Min(540f, Screen.width - 20f);
			float maxH = Mathf.Min(580f, Screen.height - 20f);
			this._windowRect.width = Mathf.Max(360f, maxW);
			this._windowRect.height = Mathf.Max(320f, maxH);
			this._windowRect.x = Mathf.Clamp(this._windowRect.x, 0f, Mathf.Max(0f, Screen.width - this._windowRect.width));
			this._windowRect.y = Mathf.Clamp(this._windowRect.y, 0f, Mathf.Max(0f, Screen.height - this._windowRect.height));

			this._windowRect = GUI.Window(
				99281,
				this._windowRect,
				this.DrawOverlayWindow,
				$"Dive or Die CO-OP Debug v{PluginInfo.VERSION} [F6]");
		}

		private void EnsureStyles()
		{
			if (this._richLabel == null)
			{
				this._richLabel = new GUIStyle(GUI.skin.label) { richText = true };
				this._wrapRichLabel = new GUIStyle(GUI.skin.label) { richText = true, wordWrap = true };
			}
		}

		private void DrawOverlayWindow(int windowId)
		{
			NetworkManager net = NetworkManager.Instance;

			if (net == null)
			{
				GUILayout.Label("NetworkManager not ready.");
				GUI.DragWindow(new Rect(0, 0, 10000, 25));
				return;
			}

			this.DrawHeader(net);
			GUILayout.Space(6);
			this._selectedTab = GUILayout.Toolbar(this._selectedTab, new[] { "Steam", "LAN", "Session", "Diagnostics" });
			GUILayout.Space(6);

			float scrollHeight = Mathf.Max(160f, this._windowRect.height - 155f);
			this._scrollPos = GUILayout.BeginScrollView(this._scrollPos, GUILayout.Height(scrollHeight));

			switch (this._selectedTab)
			{
				case 0:
					this.DrawSteamTab(net);
					break;
				case 1:
					this.DrawLanTab(net);
					break;
				case 2:
					this.DrawPeersTab(net);
					break;
				case 3:
					this.DrawDiagnosticsTab(net);
					break;
			}

			GUILayout.EndScrollView();
			GUILayout.Space(4);
			this.DrawBottomBar(net);
			GUI.DragWindow(new Rect(0, 0, 10000, 25));
		}

		private void DrawHeader(NetworkManager net)
		{
			GUILayout.BeginHorizontal("box");
			GUILayout.Label($"<b>Status:</b> {this.GetStateBadge(net)}", this._richLabel, GUILayout.ExpandWidth(true));
			string peersText = net.IsHost ? $"{net.ConnectedPeers.Count}/{net.MaxPlayers}" : net.ConnectedPeers.Count.ToString();
			GUILayout.Label($"<b>Peers:</b> {peersText}", this._richLabel, GUILayout.Width(85));
			GUILayout.Label($"<b>Role:</b> {this.GetRole(net)}", this._richLabel, GUILayout.Width(95));
			if (GUILayout.Button("X", GUILayout.Width(24), GUILayout.Height(20)))
				this.SetVisible(false);
			GUILayout.EndHorizontal();
		}

		private void DrawSteamTab(NetworkManager net)
		{
#if STEAMWORKS_NET
			bool steamReady = SteamRuntime.IsInitialized;

			GUILayout.Label($"<b>Steam Status:</b> {(steamReady ? $"<color={Success}>INITIALIZED</color>" : $"<color={Danger}>NOT INITIALIZED</color>")}", this._richLabel);

			if (!steamReady)
			{
				GUILayout.Label($"<color={Warning}>Steam is offline or not running. LAN is still available.</color>", this._wrapRichLabel);
				return;
			}

			CSteamID myId = SteamUser.GetSteamID();
			string myName = SteamFriends.GetPersonaName();
			GUILayout.BeginHorizontal();
			GUILayout.Label($"<b>User:</b> {myName} ({myId.m_SteamID})", this._richLabel, GUILayout.ExpandWidth(true));
			if (GUILayout.Button("COPY ID", GUILayout.Width(75)))
			{
				GUIUtility.systemCopyBuffer = myId.m_SteamID.ToString();
				this.SetStatus("Copied your SteamID64.");
			}
			GUILayout.EndHorizontal();

			SteamLobbyManager lobbyMgr = SteamLobbyManager.Instance;

			if (lobbyMgr != null && lobbyMgr.CurrentLobby != CSteamID.Nil)
			{
				this.DrawActiveSteamLobby(lobbyMgr);
				return;
			}

			GUILayout.Space(8);
			GUILayout.BeginHorizontal();
			GUILayout.Label("<b>Public Steam Lobbies</b>", this._richLabel);
			GUILayout.FlexibleSpace();

			bool canBrowse = net.State == ConnectionState.Disconnected && !net.IsReconnecting;

			GUI.enabled = canBrowse && !(lobbyMgr != null && lobbyMgr.IsRefreshing);
			if (GUILayout.Button(lobbyMgr != null && lobbyMgr.IsRefreshing ? "SEARCHING..." : "REFRESH", GUILayout.Width(110)))
			{
				lobbyMgr?.RefreshLobbies();
			}
			GUI.enabled = true;

			GUILayout.EndHorizontal();

			if (lobbyMgr != null && !string.IsNullOrEmpty(lobbyMgr.Status))
				GUILayout.Label($"<i>{lobbyMgr.Status}</i>", this._wrapRichLabel);

			if (lobbyMgr == null)
			{
				GUILayout.Label($"<color={Danger}>SteamLobbyManager unavailable.</color>", this._richLabel);
			}
			else if (lobbyMgr.IsRefreshing)
			{
				GUILayout.BeginVertical("box");
				GUILayout.Label("<b>SEARCHING STEAM LOBBIES...</b>", this._richLabel);
				GUILayout.Label($"<color={Muted}>Requesting current public CO-OP sessions.</color>", this._richLabel);
				GUILayout.EndVertical();
			}
			else if (lobbyMgr.Lobbies.Count == 0)
			{
				GUILayout.BeginVertical("box");
				GUILayout.Label("<b>No public CO-OP lobbies found.</b>", this._richLabel);
				GUILayout.Label($"<color={Muted}>Press REFRESH to search again.</color>", this._richLabel);
				GUILayout.EndVertical();
			}
			else
			{
				this.DrawSteamLobbyList(lobbyMgr, canBrowse);
			}

			GUILayout.Space(8);
			GUILayout.Label("<b>Direct Join by SteamID64:</b>", this._richLabel);
			GUILayout.BeginHorizontal();
			this._steamIdField = GUILayout.TextField(this._steamIdField);

			GUI.enabled = canBrowse && !string.IsNullOrEmpty(this._steamIdField.Trim());
			if (GUILayout.Button("CONNECT", GUILayout.Width(80)))
			{
				string id = this._steamIdField.Trim();
				net.ConnectSteam(id);
				this.AddLog($"Connecting to SteamID {id}.");
			}
			GUI.enabled = true;

			GUILayout.EndHorizontal();
#else
			GUILayout.Label("Steamworks support not enabled at compile time (STEAMWORKS_NET).");
#endif
		}

#if STEAMWORKS_NET
		private void DrawActiveSteamLobby(SteamLobbyManager lobbyMgr)
		{
			GUILayout.Space(8);
			GUILayout.Label("<b>Active Steam Lobby</b>", this._richLabel);

			int members = SteamMatchmaking.GetNumLobbyMembers(lobbyMgr.CurrentLobby);
			int limit = SteamMatchmaking.GetLobbyMemberLimit(lobbyMgr.CurrentLobby);
			CSteamID owner = SteamMatchmaking.GetLobbyOwner(lobbyMgr.CurrentLobby);

			GUILayout.BeginVertical("box");
			GUILayout.Label($"<b>Lobby ID:</b> {lobbyMgr.CurrentLobby.m_SteamID}", this._richLabel);
			GUILayout.Label($"<b>Host:</b> {this.GetLobbyOwnerName(owner)} ({owner.m_SteamID})", this._richLabel);
			GUILayout.Label($"<b>Members:</b> {members}/{limit}  •  <b>Type:</b> {lobbyMgr.CurrentLobbyType}", this._richLabel);
			GUILayout.Label($"<b>Role:</b> {(lobbyMgr.IsHostLobby ? $"<color={Success}>LOBBY OWNER</color>" : $"<color={Info}>MEMBER</color>")}", this._richLabel);

			if (!string.IsNullOrEmpty(lobbyMgr.Status))
				GUILayout.Label($"<b>Status:</b> {lobbyMgr.Status}", this._wrapRichLabel);

			GUILayout.Space(6);
			GUILayout.BeginHorizontal();

			if (GUILayout.Button("INVITE FRIENDS"))
				SteamFriends.ActivateGameOverlayInviteDialog(lobbyMgr.CurrentLobby);

			if (GUILayout.Button("COPY LOBBY ID"))
			{
				GUIUtility.systemCopyBuffer = lobbyMgr.CurrentLobby.m_SteamID.ToString();
				this.SetStatus("Lobby ID copied.");
			}

			if (owner != CSteamID.Nil && GUILayout.Button("COPY HOST ID"))
			{
				GUIUtility.systemCopyBuffer = owner.m_SteamID.ToString();
				this.SetStatus("Host SteamID64 copied.");
			}

			GUILayout.EndHorizontal();

			if (lobbyMgr.IsHostLobby)
			{
				GUILayout.Space(4);
				GUILayout.Label("<b>Lobby Privacy</b>", this._richLabel);
				GUILayout.BeginHorizontal();
				this.DrawLobbyPrivacyButton(lobbyMgr, ELobbyType.k_ELobbyTypePublic, "PUBLIC");
				this.DrawLobbyPrivacyButton(lobbyMgr, ELobbyType.k_ELobbyTypeFriendsOnly, "FRIENDS");
				this.DrawLobbyPrivacyButton(lobbyMgr, ELobbyType.k_ELobbyTypePrivate, "PRIVATE");
				GUILayout.EndHorizontal();
			}

			GUILayout.Space(6);
			GUI.color = DangerButtonColor;

			if (GUILayout.Button("LEAVE LOBBY", GUILayout.Height(26)))
			{
				this.AddLog("Disconnecting and leaving Steam lobby.");
				NetworkManager.Instance?.Disconnect();
			}

			GUI.color = Color.white;
			GUILayout.EndVertical();
		}

		private void DrawSteamLobbyList(SteamLobbyManager lobbyMgr, bool canBrowse)
		{
			List<SteamLobbyManager.LobbyEntry> lobbies = lobbyMgr.Lobbies
				.OrderByDescending(x => x.Players < x.MaxPlayers)
				.ThenByDescending(x => x.Players)
				.ThenBy(x => x.Name)
				.ToList();

			foreach (SteamLobbyManager.LobbyEntry lobby in lobbies)
			{
				int freeSlots = Mathf.Max(0, lobby.MaxPlayers - lobby.Players);
				bool full = freeSlots <= 0;

				GUILayout.BeginVertical("box");
				GUILayout.BeginHorizontal();

				GUILayout.BeginVertical(GUILayout.ExpandWidth(true));
				GUILayout.Label($"<b>{lobby.Name}</b>", this._richLabel);

				string ownerName = this.GetLobbyOwnerName(lobby.Owner);
				GUILayout.Label($"<color={Muted}>{ownerName}  •  {lobby.Players}/{lobby.MaxPlayers} players</color>", this._richLabel);
				GUILayout.Label($"<color={Muted}>ID: {lobby.LobbyId.m_SteamID}</color>", this._richLabel);
				GUILayout.EndVertical();

				GUI.enabled = canBrowse && !full;

				if (full)
				{
					GUI.enabled = false;
					GUILayout.Button("FULL", GUILayout.Width(65), GUILayout.Height(32));
					GUI.enabled = true;
				}
				else if (GUILayout.Button("JOIN", GUILayout.Width(65), GUILayout.Height(32)))
				{
					lobbyMgr.JoinLobby(lobby.LobbyId);
					this.AddLog($"Joining lobby {lobby.LobbyId.m_SteamID}.");
				}

				GUILayout.EndHorizontal();
				GUILayout.EndVertical();
			}
		}

		private string GetLobbyOwnerName(CSteamID owner)
		{
			if (owner == CSteamID.Nil) return "Unknown owner";
			try
			{
				string name = SteamFriends.GetFriendPersonaName(owner);
				return string.IsNullOrEmpty(name) ? owner.m_SteamID.ToString() : name;
			}
			catch
			{
				return owner.m_SteamID.ToString();
			}
		}

		private void DrawLobbyPrivacyButton(SteamLobbyManager lobbyMgr, ELobbyType type, string label)
		{
			GUI.enabled = lobbyMgr.CurrentLobbyType != type;
			if (GUILayout.Button(label)) lobbyMgr.SetLobbyType(type);
			GUI.enabled = true;
		}
#endif

		private void DrawLanTab(NetworkManager net)
		{
			bool idle = net.State == ConnectionState.Disconnected && !net.IsReconnecting;
			string activeScene = SceneManager.GetActiveScene().name;
			bool inHub = activeScene == "_Hub";

			GUILayout.Label("<b>Player Name:</b>", this._richLabel);
			net.LocalPlayerName = GUILayout.TextField(net.LocalPlayerName ?? "Diver");

			if (net.IsHost && net.TransportKind == NetworkTransportKind.Lan)
			{
				this.EnsureLocalIpsCached();
				GUILayout.Space(6);
				GUILayout.BeginVertical("box");
				GUILayout.Label($"<b>Hosting LAN on Port {net.Port}</b>", this._richLabel);
				if (this._cachedLocalIps.Count == 0)
				{
					GUILayout.Label($"<color={Muted}>No active non-loopback IPv4 interfaces detected.</color>", this._richLabel);
				}
				else
				{
					foreach (string ip in this._cachedLocalIps)
					{
						GUILayout.BeginHorizontal();
						GUILayout.Label($"{ip}:{net.Port}", GUILayout.ExpandWidth(true));
						if (GUILayout.Button("COPY", GUILayout.Width(60)))
						{
							GUIUtility.systemCopyBuffer = $"{ip}:{net.Port}";
							this.SetStatus($"Copied {ip}:{net.Port}.");
						}
						GUILayout.EndHorizontal();
					}
				}
				GUILayout.EndVertical();
			}

			GUILayout.Space(6);
			GUI.enabled = idle && inHub;
			if (GUILayout.Button("HOST LAN", GUILayout.Height(28)))
			{
				net.HostLan();
				this.AddLog("Started LAN host.");
			}
			GUI.enabled = true;

			if (idle && !inHub)
				GUILayout.Label($"<color={Muted}>Use CO-OP -> HOST -> LAN on Main Menu (or host from the Hub).</color>", this._wrapRichLabel);

			GUILayout.Space(8);
			GUILayout.Label("<b>Direct Connect (IP : Port):</b>", this._richLabel);
			GUILayout.BeginHorizontal();

			this._addressField = GUILayout.TextField(this._addressField);
			this._portField = GUILayout.TextField(this._portField, GUILayout.Width(70));

			GUI.enabled = idle && !string.IsNullOrWhiteSpace(this._addressField);
			if (GUILayout.Button("CONNECT", GUILayout.Width(80)))
			{
				if (int.TryParse(this._portField, out int port))
				{
					net.ConnectLan(this._addressField.Trim(), port);
					this.AddLog($"Connecting to {this._addressField.Trim()}:{port}.");
				}
			}
			GUI.enabled = true;

			GUILayout.EndHorizontal();

			GUILayout.Space(8);
			GUI.enabled = !this._isDiscoveringLan;
			if (GUILayout.Button(this._isDiscoveringLan ? "SEARCHING LAN..." : "SEARCH LAN HOSTS", GUILayout.Height(26)))
				this.StartDiscovery(net.DiscoveryPort);
			GUI.enabled = true;

			List<DiscoveredHost> hosts = this.SnapshotDiscovered();

			if (hosts.Count > 0)
			{
				GUILayout.Space(4);
				GUILayout.Label("<b>Discovered LAN Hosts:</b>", this._richLabel);

				foreach (DiscoveredHost host in hosts)
				{
					bool full = host.CurrentPlayers >= host.MaxPlayers;
					GUILayout.BeginHorizontal("box");
					GUILayout.Label($"{host.HostPlayerName}\n{host.Address}:{host.TcpPort} ({host.CurrentPlayers}/{host.MaxPlayers})", GUILayout.ExpandWidth(true));

					GUI.enabled = idle && !full;
					if (GUILayout.Button(full ? "FULL" : "JOIN", GUILayout.Width(65), GUILayout.Height(32)))
					{
						net.ConnectLan(host.Address, host.TcpPort);
						this.AddLog($"Joining LAN host {host.Address}:{host.TcpPort}.");
					}
					GUI.enabled = true;

					GUILayout.EndHorizontal();
				}
			}
			else if (!this._isDiscoveringLan)
			{
				GUILayout.Label($"<color={Muted}>Press SEARCH LAN HOSTS to scan port {net.DiscoveryPort}.</color>", this._richLabel);
			}
		}

		private void DrawPeersTab(NetworkManager net)
		{
			string sceneName = SceneManager.GetActiveScene().name;
			bool inDiving = sceneName == "_Diving";
			GUILayout.Label($"<b>Active Scene:</b> {sceneName}", this._richLabel);

			DiveTransitionManager transition = DiveTransitionManager.Instance;

			if (transition != null)
			{
				GUILayout.Space(6);
				GUILayout.BeginVertical("box");
				GUILayout.Label("<b>Session</b>", this._richLabel);
				GUILayout.Label($"Local Peer: {net.LocalPeerId}  •  Dive Status: {transition.LocalStatus}");
				GUILayout.Label($"Local Survivor: {(string.IsNullOrEmpty(transition.ClaimedSurvivorId) ? "None" : transition.ClaimedSurvivorId)}");
				GUILayout.Label($"Surface: {transition.ActiveSurfaceSpotId}  •  Seed: {transition.ActiveDiveSeed}");
				GUILayout.EndVertical();
			}

			if (net.IsHost && HubActionSyncManager.Instance != null)
			{
				GUILayout.Space(6);
				HubActionSyncManager.Instance.AllowClientCampControl = GUILayout.Toggle(
					HubActionSyncManager.Instance.AllowClientCampControl,
					" Allow Clients Camp Control");
			}

			GUILayout.Space(8);
			GUILayout.Label("<b>Connected Players:</b>", this._richLabel);

			if (net.ConnectedPeers.Count == 0)
			{
				GUILayout.Label($"<color={Muted}>No players connected.</color>", this._richLabel);
			}
			else
			{
				int peerToKick = -1;

				foreach (var kvp in net.ConnectedPeers)
				{
					PeerInfo peer = kvp.Value;

					string claim = transition != null && transition.PeerSurvivorClaims.TryGetValue(peer.PeerId, out string c)
						? c
						: "None";

					bool ready = transition != null &&
						transition.PeerReadyStates.TryGetValue(peer.PeerId, out bool r) &&
						r;

					string surface = transition != null &&
						transition.PeerSurfaceSpotSelections.TryGetValue(peer.PeerId, out string s)
						? s
						: "None";

					GUILayout.BeginVertical("box");
					GUILayout.BeginHorizontal();

					GUILayout.Label($"<b>Peer [{peer.PeerId}]:</b> {peer.PlayerName}", this._richLabel, GUILayout.ExpandWidth(true));

					if (net.IsHost)
					{
						GUI.color = DangerButtonColor;
						if (GUILayout.Button("KICK", GUILayout.Width(60), GUILayout.Height(22)))
							peerToKick = peer.PeerId;
						GUI.color = Color.white;
					}

					GUILayout.EndHorizontal();

					GUILayout.Label($"Survivor: {claim}");

					if (inDiving)
					{
						RemoteDiverController remote = DiveSyncManager.Instance?.GetRemoteDiver(peer.PeerId);
						bool spectating = transition != null && transition.IsPeerSpectating(peer.PeerId);
						if (remote != null)
						{
							string life = spectating ? $"<color={Info}>SPECTATING</color>"
								: (remote.IsAlive ? $"<color={Success}>ALIVE (HP {remote.CurrentHealth})</color>" : $"<color={Danger}>DEAD</color>");
							Vector3 p = remote.transform.position;
							GUILayout.Label($"Dive: {life}  •  Pos ({p.x:F1}, {p.y:F1})", this._richLabel);
						}
						else
						{
							GUILayout.Label($"Dive: <color={Muted}>No remote diver</color>", this._richLabel);
						}
					}
					else
					{
						GUILayout.Label($"Surface: {surface}");
						GUILayout.Label($"Ready: {(ready ? $"<color={Success}>YES</color>" : $"<color={Warning}>NO</color>")}", this._richLabel);
					}

					GUILayout.EndVertical();
				}

				if (peerToKick >= 0)
				{
					net.KickPlayer(peerToKick, "Kicked by host.");
					this.AddLog($"Kicked peer {peerToKick}.");
				}
			}

			GUILayout.Space(8);
			if (net.IsHost && !inDiving && HubSyncManager.Instance != null)
			{
				if (GUILayout.Button("FORCE SYNC HUB STATE", GUILayout.Height(26)))
				{
					HubSyncManager.Instance.ForceSendSync();
					this.SetStatus("Sent full Hub state to all peers.");
				}
			}
			else if (!net.IsHost && net.IsConnected && inDiving && WorldSyncManager.Instance != null)
			{
				if (GUILayout.Button("REQUEST WORLD SYNC", GUILayout.Height(26)))
				{
					WorldSyncManager.Instance.RequestWorldSync();
					this.SetStatus("Requested full entity/loot world sync from host.");
				}
			}
		}

		private void DrawDiagnosticsTab(NetworkManager net)
		{
			GUILayout.BeginVertical("box");
			GUILayout.Label("<b>Runtime & Sync Telemetry</b>", this._richLabel);
			GUILayout.Label($"Mod v{PluginInfo.VERSION}  •  Protocol v{ProtocolVersion.Current}  •  TimeScale: {Time.timeScale:F2}");

			string sceneName = SceneManager.GetActiveScene().name;
			if (sceneName == "_Diving")
			{
				int syncedEntities = EntityNetId.AllEntities.Count;
				int remoteDivers = DiveSyncManager.Instance != null ? DiveSyncManager.Instance.GetAllRemoteDivers().Count : 0;
				bool spectating = DiveTransitionManager.Instance != null && DiveTransitionManager.Instance.IsSpectating;
				GUILayout.Label($"Entities: {syncedEntities}  •  Remote Divers: {remoteDivers}  •  Spectating: {spectating}");

				if (!net.IsHost && WorldSyncManager.Instance != null)
					GUILayout.Label($"ClientRenderTime: {WorldSyncManager.Instance.ClientRenderTime:F2}s");

				if (net.IsHost && HubLootSyncManager.Instance != null)
					GUILayout.Label($"Tracked Client Backpacks: {HubLootSyncManager.Instance.ClientBackpacks.Count}");
			}
			GUILayout.EndVertical();

			GUILayout.Space(4);
			bool verbose = Plugin.VerboseEnemySyncLogs;
			bool nextVerbose = GUILayout.Toggle(verbose, " Verbose Enemy Sync Logs (saved to config)");
			if (nextVerbose != verbose)
			{
				Plugin.SetVerboseEnemySyncLogs(nextVerbose);
				this.AddLog($"VerboseEnemySyncLogs -> {nextVerbose}");
			}

			bool nextLock = GUILayout.Toggle(this._lockGameInput, " Lock Game Input While Overlay Open");
			if (nextLock != this._lockGameInput)
			{
				this._lockGameInput = nextLock;
				if (nextLock) this.AcquireInputLock();
				else this.ReleaseInputLock();
			}

			GUILayout.Space(6);
			GUILayout.BeginHorizontal();
			GUILayout.Label("<b>Session Log</b>", this._richLabel, GUILayout.ExpandWidth(true));
			if (GUILayout.Button("COPY", GUILayout.Width(60)))
			{
				lock (this._logLock)
					GUIUtility.systemCopyBuffer = string.Join("\n", this._logEntries);
				this.SetStatus("Copied log to clipboard.");
			}
			if (GUILayout.Button("CLEAR", GUILayout.Width(60)))
			{
				lock (this._logLock)
					this._logEntries.Clear();
			}
			GUILayout.EndHorizontal();

			GUILayout.BeginVertical("box");
			lock (this._logLock)
			{
				if (this._logEntries.Count == 0)
				{
					GUILayout.Label($"<color={Muted}>No overlay events.</color>", this._richLabel);
				}
				else
				{
					for (int i = this._logEntries.Count - 1; i >= 0; i--)
						GUILayout.Label(this._logEntries[i], this._wrapRichLabel);
				}
			}
			GUILayout.EndVertical();
		}

		private void DrawBottomBar(NetworkManager net)
		{
			GUILayout.BeginHorizontal();

			if (!string.IsNullOrEmpty(this._status))
				GUILayout.Label($"<i>{this._status}</i>", this._richLabel, GUILayout.ExpandWidth(true));
			else
				GUILayout.FlexibleSpace();

		#if STEAMWORKS_NET
			bool inSteamLobby = SteamLobbyManager.Instance != null && SteamLobbyManager.Instance.CurrentLobby != CSteamID.Nil;
		#endif

			if (net.IsReconnecting)
			{
				if (GUILayout.Button("RETRY", GUILayout.Width(65), GUILayout.Height(24)))
				{
					net.ReconnectNow();
					this.AddLog("Manual reconnect triggered.");
				}
				if (GUILayout.Button("CANCEL", GUILayout.Width(70), GUILayout.Height(24)))
				{
					net.CancelReconnect();
					this.AddLog("Reconnect cancelled.");
				}
			}

		#if STEAMWORKS_NET
			if (net.TransportKind == NetworkTransportKind.Steam && inSteamLobby)
			{
				GUI.color = DangerButtonColor;
				if (GUILayout.Button("DISCONNECT & LEAVE", GUILayout.Width(135), GUILayout.Height(24)))
				{
					this.AddLog("Disconnecting and leaving Steam lobby.");
					net.Disconnect();
				}
				GUI.color = Color.white;
			}
			else
		#endif
			if (net.IsConnected || net.State == ConnectionState.Connecting || net.IsReconnecting)
			{
				GUI.color = DangerButtonColor;
				if (GUILayout.Button("DISCONNECT", GUILayout.Width(95), GUILayout.Height(24)))
				{
					this.AddLog("Disconnect requested.");
					net.Disconnect();
				}
				GUI.color = Color.white;
			}

			GUILayout.EndHorizontal();
		}

		private string GetStateBadge(NetworkManager net)
		{
			string suffix = net.TransportKind switch
			{
				NetworkTransportKind.Lan => " (LAN)",
				NetworkTransportKind.Steam => " (STEAM)",
				_ => string.Empty
			};

			switch (net.State)
			{
				case ConnectionState.Connected:
					return $"<color={Success}>CONNECTED{suffix}</color>";
				case ConnectionState.Hosting:
					return $"<color={Info}>HOSTING{suffix}</color>";
				case ConnectionState.Connecting:
					return $"<color={Warning}>CONNECTING{suffix}...</color>";
				default:
					return net.IsReconnecting
						? $"<color={Warning}>RECONNECTING ({net.ReconnectAttempt}/{NetworkManager.MaxReconnectAttempts})</color>"
						: $"<color={Muted}>DISCONNECTED</color>";
			}
		}

		private string GetRole(NetworkManager net)
		{
			if (net.IsHost) return $"<color={Success}>HOST</color>";
			if (net.IsConnected) return $"<color={Info}>CLIENT</color>";
			return "OFFLINE";
		}

		private void OnStatusChanged(string status)
		{
			this.SetStatus(status);
			this.AddLog(status);
		}

		private void OnConnectionRejected(RejectMessage reject)
		{
			string detail = string.IsNullOrEmpty(reject.Detail) ? reject.Reason.ToString() : reject.Detail;
			this.AddLog($"Rejected ({reject.Reason}): {detail}");
		}

		private void SetStatus(string status)
		{
			this._status = status ?? string.Empty;
		}

		private void AddLog(string message)
		{
			if (string.IsNullOrEmpty(message)) return;

			lock (this._logLock)
			{
				this._logEntries.Add($"[{DateTime.Now:HH:mm:ss}] {message}");
				if (this._logEntries.Count > 100) this._logEntries.RemoveAt(0);
			}
		}

		private void EnsureLocalIpsCached()
		{
			if (this._ipsCached)
				return;

			this._ipsCached = true;
			this._cachedLocalIps.Clear();
			try
			{
				foreach (NetworkInterface ni in NetworkInterface.GetAllNetworkInterfaces())
				{
					if (ni.OperationalStatus != OperationalStatus.Up ||
						ni.NetworkInterfaceType == NetworkInterfaceType.Loopback)
						continue;

					foreach (UnicastIPAddressInformation ip in ni.GetIPProperties().UnicastAddresses)
					{
						if (ip.Address.AddressFamily != AddressFamily.InterNetwork)
							continue;

						string addr = ip.Address.ToString();
						if (!addr.StartsWith("169.254.", StringComparison.Ordinal))
							this._cachedLocalIps.Add(addr);
					}
				}
			}
			catch { }
		}

		private void StartDiscovery(int discoveryPort)
		{
			this.CancelDiscovery();
			lock (this._discoveredLock) this._discovered.Clear();

			this._discoveryCts = new CancellationTokenSource();
			CancellationToken token = this._discoveryCts.Token;
			this._isDiscoveringLan = true;

			Thread thread = new Thread(() =>
			{
				try
				{
					using (LanHostDiscovery discovery = new LanHostDiscovery())
					{
						discovery.HostFound += host =>
						{
							lock (this._discoveredLock)
							{
								this._discovered.RemoveAll(h => h.Address == host.Address && h.TcpPort == host.TcpPort);
								this._discovered.Add(host);
							}
						};

						discovery.DiscoverHosts(discoveryPort, TimeSpan.FromSeconds(2.5), token);
					}
				}
				catch { }
				finally
				{
					this._isDiscoveringLan = false;
				}
			})
			{
				IsBackground = true,
				Name = "DiveOrDieCoop-DiscoverySearch"
			};

			thread.Start();
		}

		private void CancelDiscovery()
		{
			if (this._discoveryCts != null)
			{
				try { this._discoveryCts.Cancel(); } catch { }
				try { this._discoveryCts.Dispose(); } catch { }
				this._discoveryCts = null;
			}
			this._isDiscoveringLan = false;
		}

		private List<DiscoveredHost> SnapshotDiscovered()
		{
			lock (this._discoveredLock) return new List<DiscoveredHost>(this._discovered);
		}
	}
}