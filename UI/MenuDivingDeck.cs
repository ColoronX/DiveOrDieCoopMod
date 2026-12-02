using System.Collections.Generic;
using DiveOrDieCoop.Diving;
using DiveOrDieCoop.Networking;
using DRS.Patterns;
using ED.Hub;
using HarmonyLib;
using TMPro;
using UnityEngine;
using UnityEngine.SceneManagement;
using UnityEngine.UI;

namespace DiveOrDieCoop.Patches
{
	[HarmonyPatch(typeof(MenuDivingDeck))]
	public static class MenuDivingDeckPatches
	{
		private static string _defaultDiveButtonText;
		private static bool _hasCoopOverride;

		[HarmonyPatch("InitializeInternal")]
		[HarmonyPostfix]
		private static void InitializeInternal_Postfix()
		{
			_defaultDiveButtonText = null;
			_hasCoopOverride = false;
		}

		private static bool IsCoopDiveButtonLabel(string text)
		{
			if (string.IsNullOrEmpty(text))
				return false;

			return text == "READY UP" ||
				text == "UNREADY" ||
				text == "START EXPEDITION" ||
				text.StartsWith("WAITING (");
		}

		private static bool IsValidDefaultDiveButtonLabel(string text)
		{
			if (string.IsNullOrWhiteSpace(text))
				return false;

			string trimmed = text.Trim();
			if (trimmed == "-" || trimmed.Contains("<sprite"))
				return false;

			return !IsCoopDiveButtonLabel(trimmed);
		}

		private static TextMeshProUGUI FindDiveButtonLabel(Button diveBtn)
		{
			if (diveBtn == null)
				return null;

			TextMeshProUGUI[] texts = diveBtn.GetComponentsInChildren<TextMeshProUGUI>(true);
			TextMeshProUGUI fallback = null;
			for (int i = 0; i < texts.Length; i++)
			{
				TextMeshProUGUI t = texts[i];
				if (t == null) continue;
				if (fallback == null) fallback = t;

				foreach (MonoBehaviour mb in t.GetComponents<MonoBehaviour>())
				{
					if (mb != null && mb.GetType().Name.IndexOf("LocalizeTextMesh", System.StringComparison.OrdinalIgnoreCase) >= 0)
						return t;
				}
			}
			return fallback;
		}

		private static void RestoreDefaultDiveButtonText(TextMeshProUGUI btnTxt)
		{
			if (btnTxt == null)
				return;

			if (IsValidDefaultDiveButtonLabel(_defaultDiveButtonText))
				btnTxt.text = _defaultDiveButtonText;

			foreach (MonoBehaviour mb in btnTxt.GetComponents<MonoBehaviour>())
			{
				if (mb != null && mb.GetType().Name.IndexOf("LocalizeTextMesh", System.StringComparison.OrdinalIgnoreCase) >= 0)
				{
					mb.enabled = false;
					mb.enabled = true;
					break;
				}
			}

			if (!IsValidDefaultDiveButtonLabel(btnTxt.text))
			{
				string loc = Singleton<LocUtility>.HasInstance()
					? Singleton<LocUtility>.Instance.GetLocStringText("inputHint_dive")
					: null;
				btnTxt.text = !string.IsNullOrEmpty(loc) && loc != "inputHint_dive" ? loc : "DIVE";
			}
		}

		[HarmonyPatch("UpdateSurvivorList")]
		[HarmonyPostfix]
		private static void UpdateSurvivorList_Postfix(MenuDivingDeck __instance)
		{
			NetworkManager net = NetworkManager.Instance;
			if (net == null || !net.IsConnected || net.ConnectedPeers.Count == 0)
				return;

			List<SurvivorPortrait> portraits =
				AccessTools.Field(typeof(MenuDivingDeck), "_survivorPortraits")?.GetValue(__instance) as List<SurvivorPortrait>;

			if (portraits == null)
				return;

			foreach (SurvivorPortrait portrait in portraits)
			{
				if (portrait?.GetData() == null)
					continue;

				if (DiveTransitionManager.Instance != null &&
					DiveTransitionManager.Instance.IsSurvivorClaimedByTeammate(portrait.GetData().Id))
				{
					portrait.SetDesatMat(false);
				}
			}
		}

		[HarmonyPatch("UpdateSelectedSurvivor")]
		[HarmonyPatch("UpdateSelectedSurvivorStats")]
		[HarmonyPostfix]
		private static void UpdateSelectedSurvivor_Postfix(MenuDivingDeck __instance)
		{
			Button diveBtn =
				AccessTools.Field(typeof(MenuDivingDeck), "_diveButton")?.GetValue(__instance) as Button;

			if (diveBtn == null)
				return;

			TextMeshProUGUI btnTxt = FindDiveButtonLabel(diveBtn);

			NetworkManager net = NetworkManager.Instance;
			if (net == null || !net.IsConnected || net.ConnectedPeers.Count == 0)
			{
				if (_hasCoopOverride)
				{
					_hasCoopOverride = false;
					diveBtn.interactable = true;
					RestoreDefaultDiveButtonText(btnTxt);
				}
				return;
			}

			GameObject cannotDiveGo =
				AccessTools.Field(typeof(MenuDivingDeck), "_cannotDiveGo")?.GetValue(__instance) as GameObject;

			TextMeshProUGUI cannotDiveTxt =
				AccessTools.Field(typeof(MenuDivingDeck), "_cannotDiveTxt")?.GetValue(__instance) as TextMeshProUGUI;

			SurvivorPortrait selectedPortrait =
				AccessTools.Field(typeof(MenuDivingDeck), "_selectedSurvivorPortrait")?.GetValue(__instance) as SurvivorPortrait;

			if (selectedPortrait?.GetData() == null)
				return;

			SurvivorData selectedSurvivor = selectedPortrait.GetData();
			DiveTransitionManager transition = DiveTransitionManager.Instance;

			if (transition != null &&
				transition.IsSurvivorClaimedByTeammate(selectedSurvivor.Id))
			{
				diveBtn.gameObject.SetActive(false);

				if (cannotDiveGo != null)
					cannotDiveGo.SetActive(true);

				if (cannotDiveTxt != null)
					cannotDiveTxt.text = "CLAIMED BY TEAMMATE";

				return;
			}

			if (!selectedSurvivor.CanDive())
				return;

			if (btnTxt != null && __instance.IsDisplayed && diveBtn.gameObject.activeInHierarchy &&
				string.IsNullOrEmpty(_defaultDiveButtonText) && IsValidDefaultDiveButtonLabel(btnTxt.text))
			{
				_defaultDiveButtonText = btnTxt.text;
			}

			_hasCoopOverride = true;

			if (!net.IsHost)
			{
				bool isReady = transition != null && transition.IsLocalReady;

				diveBtn.interactable = true;
				diveBtn.gameObject.SetActive(true);

				if (cannotDiveGo != null)
					cannotDiveGo.SetActive(false);

				if (btnTxt != null)
					btnTxt.text = isReady ? "UNREADY" : "READY UP";

				return;
			}

			int readyCount = 1;
			int totalPlayers = net.ConnectedPeers.Count + 1;

			if (transition != null)
			{
				foreach (var peer in net.ConnectedPeers)
				{
					if (transition.PeerReadyStates.TryGetValue(peer.Key, out bool ready) && ready)
						readyCount++;
				}
			}

			bool allReady = readyCount >= totalPlayers;

			diveBtn.interactable = allReady;
			diveBtn.gameObject.SetActive(true);

			if (cannotDiveGo != null)
				cannotDiveGo.SetActive(false);

			if (btnTxt != null)
			{
				btnTxt.text = allReady
					? "START EXPEDITION"
					: $"WAITING ({readyCount}/{totalPlayers} READY)";
			}
		}

		[HarmonyPatch("DiveButton")]
		[HarmonyPrefix]
		private static bool DiveButton_Prefix(MenuDivingDeck __instance)
		{
			NetworkManager net = NetworkManager.Instance;

			if (net == null || !net.IsConnected || net.ConnectedPeers.Count == 0)
				return true;

			SurvivorPortrait selectedPortrait =
				AccessTools.Field(typeof(MenuDivingDeck), "_selectedSurvivorPortrait")?.GetValue(__instance) as SurvivorPortrait;

			if (selectedPortrait?.GetData() == null)
				return false;

			SurvivorData selectedSurvivor = selectedPortrait.GetData();
			DiveTransitionManager transition = DiveTransitionManager.Instance;

			if (transition == null)
				return false;

			if (transition.IsSurvivorClaimedByTeammate(selectedSurvivor.Id))
				return false;

			if (!net.IsHost)
			{
				transition.LocalClaimedSurvivor = selectedSurvivor;
				transition.ToggleClientReady(selectedSurvivor.Id);

				AccessTools.Method(
					typeof(MenuDivingDeck),
					"UpdateSelectedSurvivor")?.Invoke(__instance, null);

				return false;
			}

			if (!transition.AreAllPeersReady())
				return false;

			transition.LocalClaimedSurvivor = selectedSurvivor;
			transition.ClaimedSurvivorId = selectedSurvivor.Id;
			transition.PeerSurvivorClaims[PeerInfo.HostPeerId] =
				$"{selectedSurvivor.Id}|{selectedSurvivor.GraphicsData?.SkinId ?? string.Empty}";

			ProgressionState prog = Singleton<GameState>.HasInstance() ? Singleton<GameState>.Instance.ProgressionState : null;
			CampState camp = Singleton<GameState>.HasInstance() ? Singleton<GameState>.Instance.CampState : null;
			bool shouldShowSpotPopup =
				(prog?.surfaceSpotsDiscovered != null && prog.surfaceSpotsDiscovered.Count > 1) ||
				(camp != null && camp.IsStructureActivelyManned("DIVINGDECK"));

			DivingDeckSelectSpotPopup spotPopup =
				AccessTools.Field(typeof(MenuDivingDeck), "_selectSpotPopup")?.GetValue(__instance) as DivingDeckSelectSpotPopup;

			if (shouldShowSpotPopup && spotPopup != null)
			{
				if (spotPopup.IsDisplayed)
					return false;

				if (prog != null)
					prog.divingState = null;

				return true;
			}

			transition.HostLaunchSynchronizedDive();
			return false;
		}
	}

	[HarmonyPatch(typeof(SceneLoader), nameof(SceneLoader.LoadScene), new[] { typeof(SceneLoader.eScene), typeof(bool), typeof(bool), typeof(bool) })]
	internal static class MenuDivingDeck_HostLaunchGuard_Patch
	{
		[HarmonyPrefix]
		private static bool Prefix(SceneLoader.eScene scene)
		{
			if (scene != SceneLoader.eScene.Diving || DiveTransitionManager.IsLaunchingSynchronizedDive)
				return true;

			if (SceneManager.GetActiveScene().name != "_Hub")
				return true;

			NetworkManager net = NetworkManager.Instance;
			if (net == null || !net.IsConnected || !net.IsHost || net.ConnectedPeers.Count == 0)
				return true;

			DiveTransitionManager transition = DiveTransitionManager.Instance;
			if (transition != null && transition.AreAllPeersReady())
				transition.HostLaunchSynchronizedDive(preserveExistingDivingState: true);

			return false;
		}
	}
}