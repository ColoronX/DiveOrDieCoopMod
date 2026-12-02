using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using DiveOrDieCoop.Networking;
using DiveOrDieCoop.Networking.LAN;
#if STEAMWORKS_NET
using DiveOrDieCoop.Networking.Steam;
using Steamworks;
#endif
using HarmonyLib;
using TMPro;
using UnityEngine;
using UnityEngine.EventSystems;
using UnityEngine.InputSystem;
using UnityEngine.UI;

namespace DiveOrDieCoop.Patches
{
	public enum HostModeType
	{
		None,
		Steam,
		Lan
	}

	public enum CoopMenuState
	{
		Root,           // [ CO-OP ]
		HostOrJoin,     // [ HOST ] [ JOIN ]
		HostSteamOrLan, // [ STEAM ] [ LAN ] -> Slot picker & Host
		JoinSteamOrLan  // [ STEAM ] [ LAN ] -> Native button list (Steam / LAN)
	}

	public enum NativeJoinListMode
	{
		None,
		Steam,
		Lan
	}

	[HarmonyPatch(typeof(MainMenu))]
	public static class MainMenuCoopPatch
	{
		public static bool IsHostCoopMode { get; private set; }
		public static HostModeType CurrentHostMode { get; private set; } = HostModeType.None;

		private static Button _btn1;
		private static Button _btn2;
		private static Button _templateBtn;
		private static Transform _menuParent;
		private static List<Button> _mainButtons;
		private static CoopMenuState _currentState = CoopMenuState.Root;

		private static Vector2 _fullSize;
		private static Vector2 _halfSize;
		private static Vector2 _centerPos;
		private static Vector2 _leftPos;
		private static Vector2 _rightPos;
		private static float _stepY;

		private static bool _suppressClickCheck;
		private static readonly List<RaycastResult> _raycastResultsBuffer = new List<RaycastResult>();
		private static bool _slotSelectionActive;

		// Native Join button list state (uses only cloned MainMenu buttons)
		private static NativeJoinListMode _joinListMode = NativeJoinListMode.None;
		private static readonly List<Button> _hiddenMainButtons = new List<Button>();
		private static readonly List<Button> _joinListButtons = new List<Button>();
		private static readonly object _lanLock = new object();
		private static readonly List<DiscoveredHost> _discoveredLanHosts = new List<DiscoveredHost>();
		private static CancellationTokenSource _lanCts;
		private static volatile bool _isLanDiscovering;
		private static volatile bool _lanListDirty;
		private static bool _wasLanDiscovering;
		private static bool _wasSteamRefreshing;
		private static ConnectionState _lastNetState = ConnectionState.Disconnected;
		private static string _lastSteamStatus = string.Empty;

		[HarmonyPatch("Start")]
		[HarmonyPostfix]
		private static void Start_Postfix(MainMenu __instance)
		{
			try
			{
				IsHostCoopMode = false;
				CurrentHostMode = HostModeType.None;
				_currentState = CoopMenuState.Root;
				_suppressClickCheck = false;
				_slotSelectionActive = false;
				_joinListMode = NativeJoinListMode.None;
				ClearJoinListButtons();
				_hiddenMainButtons.Clear();
				CancelLanDiscovery();

				Button continueBtn = AccessTools.Field(typeof(MainMenu), "_continueButton")?.GetValue(__instance) as Button;
				Button newGameBtn = AccessTools.Field(typeof(MainMenu), "_newGameButton")?.GetValue(__instance) as Button;
				_mainButtons = AccessTools.Field(typeof(MainMenu), "_mainButtons")?.GetValue(__instance) as List<Button>;

				Button templateBtn = (newGameBtn != null && newGameBtn.gameObject.activeInHierarchy) ? newGameBtn : continueBtn;
				if (templateBtn == null) return;

				_templateBtn = templateBtn;
				_menuParent = templateBtn.transform.parent;

				RectTransform contRt = continueBtn != null ? continueBtn.GetComponent<RectTransform>() : null;
				RectTransform newRt = newGameBtn != null ? newGameBtn.GetComponent<RectTransform>() : null;
				RectTransform templRt = templateBtn.GetComponent<RectTransform>();

				float posX = templRt.anchoredPosition.x;
				float topY = templRt.anchoredPosition.y;
				float stepY = templRt.rect.height > 0 ? templRt.rect.height + 12f : 55f;

				if (contRt != null && newRt != null)
				{
					float diff = Mathf.Abs(contRt.anchoredPosition.y - newRt.anchoredPosition.y);
					if (diff > 10f) stepY = diff;
					topY = Mathf.Max(contRt.anchoredPosition.y, newRt.anchoredPosition.y);
				}

				_stepY = stepY;
				float fullWidth = templRt.rect.width > 0 ? templRt.rect.width : 280f;
				float btnHeight = templRt.rect.height > 0 ? templRt.rect.height : 45f;
				float spacing = 8f;
				float halfWidth = (fullWidth - spacing) * 0.5f;

				_fullSize = new Vector2(fullWidth, btnHeight);
				_halfSize = new Vector2(halfWidth, btnHeight);

				_centerPos = new Vector2(posX, topY + stepY);
				_leftPos = new Vector2(posX - (halfWidth * 0.5f + spacing * 0.5f), topY + stepY);
				_rightPos = new Vector2(posX + (halfWidth * 0.5f + spacing * 0.5f), topY + stepY);

				if (continueBtn != null) continueBtn.onClick.AddListener(ResetToDefaultMenu);
				if (newGameBtn != null) newGameBtn.onClick.AddListener(ResetToDefaultMenu);

				if (_btn1 != null) UnityEngine.Object.Destroy(_btn1.gameObject);
				if (_btn2 != null) UnityEngine.Object.Destroy(_btn2.gameObject);

				_btn1 = CloneMenuButton(templateBtn, _menuParent, "CoopMenuBtn1");
				_btn2 = CloneMenuButton(templateBtn, _menuParent, "CoopMenuBtn2");

				CopyRectTransform(templRt, _btn1.GetComponent<RectTransform>());
				CopyRectTransform(templRt, _btn2.GetComponent<RectTransform>());

				_btn1.onClick = new Button.ButtonClickedEvent();
				_btn1.onClick.AddListener(() =>
				{
					_suppressClickCheck = true;

					switch (_currentState)
					{
						case CoopMenuState.Root: // [ CO-OP ] -> [ HOST ] [ JOIN ]
							SetMenuState(CoopMenuState.HostOrJoin);
							SelectButton(_btn1);
							break;

						case CoopMenuState.HostOrJoin: // [ HOST ] -> [ STEAM ] [ LAN ]
							SetMenuState(CoopMenuState.HostSteamOrLan);
							SelectButton(_btn1);
							break;

						case CoopMenuState.HostSteamOrLan: // [ STEAM ] (Host) -> Slot Picker
							IsHostCoopMode = true;
							CurrentHostMode = HostModeType.Steam;
							_slotSelectionActive = true;
							__instance.SetSlotMode(true);
							__instance.OpenSlotGroup();
							break;

						case CoopMenuState.JoinSteamOrLan: // [ STEAM ] (Join) -> Native Steam Join Buttons
							IsHostCoopMode = false;
							CurrentHostMode = HostModeType.None;
							OpenNativeJoinList(NativeJoinListMode.Steam);
							break;
					}
				});

				_btn2.onClick = new Button.ButtonClickedEvent();
				_btn2.onClick.AddListener(() =>
				{
					_suppressClickCheck = true;

					switch (_currentState)
					{
						case CoopMenuState.HostOrJoin: // [ JOIN ] -> [ STEAM ] [ LAN ]
							IsHostCoopMode = false;
							CurrentHostMode = HostModeType.None;
							SetMenuState(CoopMenuState.JoinSteamOrLan);
							SelectButton(_btn1);
							break;

						case CoopMenuState.HostSteamOrLan: // [ LAN ] (Host) -> Slot Picker
							IsHostCoopMode = true;
							CurrentHostMode = HostModeType.Lan;
							_slotSelectionActive = true;
							__instance.SetSlotMode(true);
							__instance.OpenSlotGroup();
							break;

						case CoopMenuState.JoinSteamOrLan: // [ LAN ] (Join) -> Native LAN Join Buttons
							IsHostCoopMode = false;
							CurrentHostMode = HostModeType.None;
							OpenNativeJoinList(NativeJoinListMode.Lan);
							break;
					}
				});

				if (_mainButtons != null)
				{
					_mainButtons.Add(_btn1);
					_mainButtons.Add(_btn2);
				}

				if (__instance.gameObject.GetComponent<MainMenuClickOutsideWatcher>() == null)
				{
					__instance.gameObject.AddComponent<MainMenuClickOutsideWatcher>();
				}

				SetMenuState(CoopMenuState.Root);
			}
			catch (Exception ex)
			{
				Debug.LogWarning($"[MainMenuCoopPatch] Error creating CO-OP buttons: {ex.Message}");
			}
		}

		private static void OpenNativeJoinList(NativeJoinListMode mode)
		{
			_joinListMode = mode;
			_lastNetState = NetworkManager.Instance != null ? NetworkManager.Instance.State : ConnectionState.Disconnected;
			_lastSteamStatus = string.Empty;

			HideNativeMainButtons();
			if (_btn1 != null) _btn1.gameObject.SetActive(false);
			if (_btn2 != null) _btn2.gameObject.SetActive(false);

			if (mode == NativeJoinListMode.Steam)
			{
#if STEAMWORKS_NET
				if (SteamRuntime.IsInitialized && SteamLobbyManager.Instance != null)
				{
					SteamLobbyManager.Instance.RefreshLobbies();
					_wasSteamRefreshing = SteamLobbyManager.Instance.IsRefreshing;
				}
#endif
				RebuildJoinListButtons();
			}
			else
			{
				StartLanDiscovery();
				RebuildJoinListButtons();
			}
		}

		internal static void CloseNativeJoinList(bool cancelConnect = true)
		{
			if (_joinListMode == NativeJoinListMode.None)
				return;

			_joinListMode = NativeJoinListMode.None;
			CancelLanDiscovery();
			ClearJoinListButtons();
			RestoreNativeMainButtons();

			if (cancelConnect)
			{
				NetworkManager net = NetworkManager.Instance;
				if (net != null && !net.IsHost && (net.State == ConnectionState.Connecting || net.IsReconnecting))
					net.Disconnect();
			}

			_suppressClickCheck = true;
			SetMenuState(CoopMenuState.JoinSteamOrLan);
			SelectButton(_btn1);
		}

		internal static void TickNativeJoinList()
		{
			if (_joinListMode == NativeJoinListMode.None)
				return;

			if (WasEscapePressed())
			{
				CloseNativeJoinList();
				return;
			}

			bool dirty = false;

			NetworkManager net = NetworkManager.Instance;
			ConnectionState curState = net != null ? net.State : ConnectionState.Disconnected;
			if (curState != _lastNetState)
			{
				_lastNetState = curState;
				dirty = true;
			}

			if (_joinListMode == NativeJoinListMode.Steam)
			{
#if STEAMWORKS_NET
				SteamLobbyManager lobbyMgr = SteamLobbyManager.Instance;
				if (lobbyMgr != null)
				{
					string st = lobbyMgr.Status ?? string.Empty;
					if (st != _lastSteamStatus)
					{
						_lastSteamStatus = st;
						dirty = true;
					}

					if (_wasSteamRefreshing != lobbyMgr.IsRefreshing)
					{
						_wasSteamRefreshing = lobbyMgr.IsRefreshing;
						dirty = true;
					}
				}
#endif
			}
			else
			{
				if (_lanListDirty || _wasLanDiscovering != _isLanDiscovering)
				{
					_lanListDirty = false;
					_wasLanDiscovering = _isLanDiscovering;
					dirty = true;
				}
			}

			if (dirty)
				RebuildJoinListButtons();
		}

		private static void RebuildJoinListButtons()
		{
			ClearJoinListButtons();
			if (_templateBtn == null || _menuParent == null)
				return;

			NetworkManager net = NetworkManager.Instance;
			bool idle = net != null && net.State == ConnectionState.Disconnected && !net.IsReconnecting;
			int row = 0;

			if (_joinListMode == NativeJoinListMode.Steam)
			{
#if STEAMWORKS_NET
				bool steamReady = SteamRuntime.IsInitialized;
				SteamLobbyManager lobbyMgr = SteamLobbyManager.Instance;
				bool refreshing = lobbyMgr != null && lobbyMgr.IsRefreshing;

				AddJoinRowButton(
					ref row,
					refreshing ? "SEARCHING..." : "REFRESH LOBBIES",
					idle && steamReady && !refreshing,
					() =>
					{
						_suppressClickCheck = true;
						SteamLobbyManager.Instance?.RefreshLobbies();
						_wasSteamRefreshing = SteamLobbyManager.Instance != null && SteamLobbyManager.Instance.IsRefreshing;
						RebuildJoinListButtons();
					});

				if (!idle)
				{
					AddJoinRowButton(ref row, "CONNECTING...", false, null);
				}
				else if (!steamReady)
				{
					AddJoinRowButton(ref row, "STEAM OFFLINE", false, null);
				}
				else if (lobbyMgr == null || lobbyMgr.Lobbies.Count == 0)
				{
					if (!refreshing)
						AddJoinRowButton(ref row, "NO LOBBIES FOUND", false, null);
				}
				else
				{
					List<SteamLobbyManager.LobbyEntry> sorted = lobbyMgr.Lobbies
						.OrderByDescending(x => x.Players < x.MaxPlayers)
						.ThenByDescending(x => x.Players)
						.ThenBy(x => x.Name)
						.Take(4)
						.ToList();

					foreach (SteamLobbyManager.LobbyEntry lobby in sorted)
					{
						bool full = lobby.Players >= lobby.MaxPlayers;
						CSteamID lobbyId = lobby.LobbyId;
						string label = $"{lobby.Name} ({lobby.Players}/{lobby.MaxPlayers})";
						AddJoinRowButton(
							ref row,
							label,
							idle && !full,
							() =>
							{
								_suppressClickCheck = true;
								SteamLobbyManager.Instance?.JoinLobby(lobbyId);
							});
					}
				}

				if (steamReady)
				{
					AddJoinRowButton(
						ref row,
						"STEAM FRIENDS",
						true,
						() =>
						{
							_suppressClickCheck = true;
							SteamFriends.ActivateGameOverlay("Friends");
						});
				}
#else
				AddJoinRowButton(ref row, "STEAM UNAVAILABLE", false, null);
#endif
			}
			else if (_joinListMode == NativeJoinListMode.Lan)
			{
				AddJoinRowButton(
					ref row,
					_isLanDiscovering ? "SEARCHING LAN..." : "SEARCH LAN",
					idle && !_isLanDiscovering,
					() =>
					{
						_suppressClickCheck = true;
						StartLanDiscovery();
						RebuildJoinListButtons();
					});

				if (!idle)
				{
					AddJoinRowButton(ref row, "CONNECTING...", false, null);
				}
				else
				{
					List<DiscoveredHost> hosts;
					lock (_lanLock)
						hosts = new List<DiscoveredHost>(_discoveredLanHosts);

					if (hosts.Count == 0)
					{
						if (!_isLanDiscovering)
							AddJoinRowButton(ref row, "NO LAN HOSTS FOUND", false, null);
					}
					else
					{
						int maxShow = Mathf.Min(hosts.Count, 5);
						for (int i = 0; i < maxShow; i++)
						{
							DiscoveredHost host = hosts[i];
							bool full = host.CurrentPlayers >= host.MaxPlayers;
							string addr = host.Address;
							int port = host.TcpPort;
							string hostName = string.IsNullOrEmpty(host.HostPlayerName) ? addr : host.HostPlayerName;
							string label = $"{hostName} ({host.CurrentPlayers}/{host.MaxPlayers})";

							AddJoinRowButton(
								ref row,
								label,
								idle && !full,
								() =>
								{
									_suppressClickCheck = true;
									NetworkManager.Instance?.ConnectLan(addr, port);
								});
						}
					}
				}
			}

			Button backBtn = AddJoinRowButton(
				ref row,
				idle ? "BACK" : "CANCEL",
				true,
				() =>
				{
					_suppressClickCheck = true;
					CloseNativeJoinList();
				});

			SelectButton(backBtn);
		}

		private static Button AddJoinRowButton(ref int rowIndex, string label, bool interactable, Action onClick)
		{
			Button btn = CloneMenuButton(_templateBtn, _menuParent, $"CoopJoinBtn_{rowIndex}");
			RectTransform rt = btn.GetComponent<RectTransform>();
			CopyRectTransform(_templateBtn.GetComponent<RectTransform>(), rt);
			rt.sizeDelta = _fullSize;
			rt.anchoredPosition = new Vector2(_centerPos.x, _centerPos.y - rowIndex * _stepY);
			btn.transform.SetAsLastSibling();
			btn.interactable = interactable;

			TextMeshProUGUI tmp = btn.GetComponentInChildren<TextMeshProUGUI>(true);
			if (tmp != null)
			{
				tmp.text = label;
				tmp.enableAutoSizing = true;
				tmp.fontSizeMin = 12f;
				tmp.fontSizeMax = tmp.fontSize > 0 ? tmp.fontSize : 24f;
				tmp.overflowMode = TextOverflowModes.Ellipsis;
				tmp.gameObject.SetActive(true);
			}

			btn.onClick = new Button.ButtonClickedEvent();
			if (onClick != null)
				btn.onClick.AddListener(() => onClick());

			_joinListButtons.Add(btn);
			rowIndex++;
			return btn;
		}

		private static void ClearJoinListButtons()
		{
			for (int i = 0; i < _joinListButtons.Count; i++)
			{
				if (_joinListButtons[i] != null)
					UnityEngine.Object.Destroy(_joinListButtons[i].gameObject);
			}
			_joinListButtons.Clear();
		}

		private static void HideNativeMainButtons()
		{
			_hiddenMainButtons.Clear();
			if (_mainButtons == null)
				return;

			for (int i = 0; i < _mainButtons.Count; i++)
			{
				Button b = _mainButtons[i];
				if (b == null || b == _btn1 || b == _btn2)
					continue;

				if (b.gameObject.activeSelf)
				{
					_hiddenMainButtons.Add(b);
					b.gameObject.SetActive(false);
				}
			}
		}

		private static void RestoreNativeMainButtons()
		{
			for (int i = 0; i < _hiddenMainButtons.Count; i++)
			{
				if (_hiddenMainButtons[i] != null)
					_hiddenMainButtons[i].gameObject.SetActive(true);
			}
			_hiddenMainButtons.Clear();
		}

		private static void StartLanDiscovery()
		{
			CancelLanDiscovery();

			int discoveryPort = NetworkManager.Instance != null
				? NetworkManager.Instance.DiscoveryPort
				: LanHostDiscovery.DefaultDiscoveryPort;

			lock (_lanLock)
				_discoveredLanHosts.Clear();

			_lanCts = new CancellationTokenSource();
			CancellationToken token = _lanCts.Token;
			_isLanDiscovering = true;
			_wasLanDiscovering = true;
			_lanListDirty = true;

			Thread thread = new Thread(() =>
			{
				try
				{
					using (LanHostDiscovery discovery = new LanHostDiscovery())
					{
						discovery.HostFound += host =>
						{
							lock (_lanLock)
							{
								_discoveredLanHosts.RemoveAll(h => h.Address == host.Address && h.TcpPort == host.TcpPort);
								_discoveredLanHosts.Add(host);
								_lanListDirty = true;
							}
						};

						discovery.DiscoverHosts(discoveryPort, TimeSpan.FromSeconds(2.5), token);
					}
				}
				catch { }
				finally
				{
					_isLanDiscovering = false;
					_lanListDirty = true;
				}
			})
			{
				IsBackground = true,
				Name = "DiveOrDieCoop-NativeLanDiscovery"
			};

			thread.Start();
		}

		internal static void CancelLanDiscovery()
		{
			if (_lanCts != null)
			{
				try { _lanCts.Cancel(); } catch { }
				try { _lanCts.Dispose(); } catch { }
				_lanCts = null;
			}
			_isLanDiscovering = false;
		}

		[HarmonyPatch("ChooseSlot")]
		[HarmonyPrefix]
		private static void ChooseSlot_Prefix(MainMenu __instance, int slotNumber)
		{
			_slotSelectionActive = false;

			if (IsHostCoopMode && NetworkManager.Instance != null)
			{
				if (CurrentHostMode == HostModeType.Steam)
				{
#if STEAMWORKS_NET
					NetworkManager.Instance.HostSteam();
#else
					NetworkManager.Instance.HostLan();
#endif
				}
				else if (CurrentHostMode == HostModeType.Lan)
				{
					NetworkManager.Instance.HostLan();
				}
			}
		}

		[HarmonyPatch("CloseSlotGroup")]
		[HarmonyPostfix]
		private static void CloseSlotGroup_Postfix()
		{
			if (_slotSelectionActive)
			{
				_slotSelectionActive = false;
				ResetToDefaultMenu();
			}
		}

		private static Button CloneMenuButton(Button template, Transform parent, string name)
		{
			Button btn = UnityEngine.Object.Instantiate(template, parent);
			btn.name = name;
			btn.gameObject.SetActive(true);

			foreach (var mb in btn.GetComponentsInChildren<MonoBehaviour>(true))
			{
				if (mb != null && mb.GetType().Name.IndexOf("Loc", StringComparison.OrdinalIgnoreCase) >= 0)
				{
					UnityEngine.Object.DestroyImmediate(mb);
				}
			}

			return btn;
		}

		private static void CopyRectTransform(RectTransform src, RectTransform dst)
		{
			if (src == null || dst == null) return;
			dst.anchorMin = src.anchorMin;
			dst.anchorMax = src.anchorMax;
			dst.pivot = src.pivot;
		}

		private static void SetMenuState(CoopMenuState state)
		{
			_currentState = state;

			switch (state)
			{
				case CoopMenuState.Root:
					if (_btn1 != null)
					{
						_btn1.gameObject.SetActive(true);
						RectTransform rt1 = _btn1.GetComponent<RectTransform>();
						rt1.sizeDelta = _fullSize;
						rt1.anchoredPosition = _centerPos;
						_btn1.transform.SetAsLastSibling();
						SetButtonText(_btn1, "CO-OP");
					}
					if (_btn2 != null)
					{
						_btn2.gameObject.SetActive(false);
					}
					break;

				case CoopMenuState.HostOrJoin:
					if (_btn1 != null)
					{
						_btn1.gameObject.SetActive(true);
						RectTransform rt1 = _btn1.GetComponent<RectTransform>();
						rt1.sizeDelta = _halfSize;
						rt1.anchoredPosition = _leftPos;
						_btn1.transform.SetAsLastSibling();
						SetButtonText(_btn1, "HOST");
					}
					if (_btn2 != null)
					{
						_btn2.gameObject.SetActive(true);
						RectTransform rt2 = _btn2.GetComponent<RectTransform>();
						rt2.sizeDelta = _halfSize;
						rt2.anchoredPosition = _rightPos;
						_btn2.transform.SetAsLastSibling();
						SetButtonText(_btn2, "JOIN");
					}
					break;

				case CoopMenuState.HostSteamOrLan:
				case CoopMenuState.JoinSteamOrLan:
					if (_btn1 != null)
					{
						_btn1.gameObject.SetActive(true);
						RectTransform rt1 = _btn1.GetComponent<RectTransform>();
						rt1.sizeDelta = _halfSize;
						rt1.anchoredPosition = _leftPos;
						_btn1.transform.SetAsLastSibling();
						SetButtonText(_btn1, "STEAM");
					}
					if (_btn2 != null)
					{
						_btn2.gameObject.SetActive(true);
						RectTransform rt2 = _btn2.GetComponent<RectTransform>();
						rt2.sizeDelta = _halfSize;
						rt2.anchoredPosition = _rightPos;
						_btn2.transform.SetAsLastSibling();
						SetButtonText(_btn2, "LAN");
					}
					break;
			}
		}

		private static void SetButtonText(Button btn, string text)
		{
			if (btn == null) return;
			TextMeshProUGUI tmp = btn.GetComponentInChildren<TextMeshProUGUI>(true);
			if (tmp != null)
			{
				tmp.text = text;
				tmp.gameObject.SetActive(true);
			}
		}

		public static void ResetToDefaultMenu()
		{
			IsHostCoopMode = false;
			CurrentHostMode = HostModeType.None;
			_slotSelectionActive = false;

			if (_joinListMode != NativeJoinListMode.None)
			{
				_joinListMode = NativeJoinListMode.None;
				CancelLanDiscovery();
				ClearJoinListButtons();
				RestoreNativeMainButtons();
			}

			SetMenuState(CoopMenuState.Root);
		}

		private static void SelectButton(Button btn)
		{
			if (EventSystem.current != null && btn != null)
			{
				EventSystem.current.SetSelectedGameObject(btn.gameObject);
			}
		}

		private static bool WasEscapePressed()
		{
			if (Keyboard.current != null)
				return Keyboard.current.escapeKey.wasPressedThisFrame;

			try { return Input.GetKeyDown(KeyCode.Escape); }
			catch { return false; }
		}

		internal static bool ConsumeSuppressFlag()
		{
			if (_suppressClickCheck)
			{
				_suppressClickCheck = false;
				return true;
			}
			return false;
		}

		internal static bool IsWatcherSuspended() => _slotSelectionActive || _joinListMode != NativeJoinListMode.None;

		internal static bool IsClickingCoopButtons(Vector2 screenPos)
		{
			if (_currentState == CoopMenuState.Root) return true;
			if (EventSystem.current == null) return true;

			PointerEventData pointerData = new PointerEventData(EventSystem.current)
			{
				position = screenPos
			};

			_raycastResultsBuffer.Clear();
			EventSystem.current.RaycastAll(pointerData, _raycastResultsBuffer);

			foreach (RaycastResult result in _raycastResultsBuffer)
			{
				Transform t = result.gameObject != null ? result.gameObject.transform : null;
				while (t != null)
				{
					if ((_btn1 != null && t == _btn1.transform) || (_btn2 != null && t == _btn2.transform))
						return true;
					t = t.parent;
				}
			}

			return false;
		}

		internal static bool IsCoopButtonSelected()
		{
			if (_currentState == CoopMenuState.Root) return true;
			if (EventSystem.current == null) return true;

			GameObject sel = EventSystem.current.currentSelectedGameObject;
			if (sel == null) return true;

			if (_btn1 != null && sel == _btn1.gameObject) return true;
			if (_btn2 != null && sel == _btn2.gameObject) return true;

			return false;
		}
	}

	/// <summary>
	/// Monitors mouse clicks, navigation, and active native join button polling on the Main Menu.
	/// </summary>
	public sealed class MainMenuClickOutsideWatcher : MonoBehaviour
	{
		private void Update()
		{
			MainMenuCoopPatch.TickNativeJoinList();

			if (MainMenuCoopPatch.IsWatcherSuspended())
			{
				return;
			}

			if (MainMenuCoopPatch.ConsumeSuppressFlag())
			{
				return;
			}

			if (Input.GetMouseButtonDown(0))
			{
				if (!MainMenuCoopPatch.IsClickingCoopButtons(Input.mousePosition))
				{
					MainMenuCoopPatch.ResetToDefaultMenu();
				}
			}

			if (!MainMenuCoopPatch.IsCoopButtonSelected())
			{
				MainMenuCoopPatch.ResetToDefaultMenu();
			}
		}

		private void OnDestroy()
		{
			MainMenuCoopPatch.CancelLanDiscovery();
		}
	}
}