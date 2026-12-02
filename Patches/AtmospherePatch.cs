using System.Collections;
using System.Collections.Generic;
using System.Reflection;
using DiveOrDieCoop.Diving;
using DRS.Coroutines;
using DRS.Patterns;
using ED.Diving;
using HarmonyLib;
using UnityEngine;
using UnityEngine.SceneManagement;

namespace DiveOrDieCoop.Patches
{
	[HarmonyPatch]
	public static class AtmospherePatch
	{
		private static readonly FieldInfo AtmoAdjustersDictField =
			AccessTools.Field(typeof(AtmosphereManager), "_atmosphereAdjusters");
		private static readonly FieldInfo ActiveAdjusterField =
			AccessTools.Field(typeof(AtmosphereManager), "_activeAtmosphereAdjuster");

		private static AtmosphereAdjuster[] _cachedAdjusters;
		private static VolumeTrigger2D[] _cachedVolumeTriggers;
		private static readonly Dictionary<int, bool> SpectatorVolumeStates = new Dictionary<int, bool>();
		private static bool _syncingSpectatorVolume;
		private static UnderwaterAtmosphereController _cachedUnderwaterAtmo;
		private static Transform _origDepthTracker;

		static AtmospherePatch()
		{
			SceneManager.sceneLoaded += (scene, mode) =>
			{
				_cachedAdjusters = null;
				_cachedVolumeTriggers = null;
				if (mode == LoadSceneMode.Single)
				{
					SpectatorVolumeStates.Clear();
					_cachedUnderwaterAtmo = null;
					_origDepthTracker = null;
				}
			};
		}

		[HarmonyPatch(typeof(AtmosphereManager), "GetCurrentIntensity")]
		[HarmonyPrefix]
		private static bool AtmosphereManager_GetCurrentIntensity_Spectator_Prefix(AtmosphereManager __instance, ref float __result)
		{
			if (DiveTransitionManager.Instance == null || !DiveTransitionManager.Instance.IsSpectating)
				return true;

			Transform target = DiveTransitionManager.Instance.ActiveSpectatorTarget;
			AtmosphereAdjuster adj = ActiveAdjusterField?.GetValue(__instance) as AtmosphereAdjuster;
			if (target == null || adj == null || adj.Collider == null)
				return true;

			float t = Mathf.Clamp01((target.position.y - adj.Collider.bounds.min.y) / adj.Collider.bounds.size.y);
			__result = Mathf.Lerp(adj.IntensityRange.x, adj.IntensityRange.y, t);
			return false;
		}

		[HarmonyPatch(typeof(AtmosphereManager), "GetCurrentColor")]
		[HarmonyPrefix]
		private static bool AtmosphereManager_GetCurrentColor_Spectator_Prefix(AtmosphereManager __instance, ref Color __result)
		{
			if (DiveTransitionManager.Instance == null || !DiveTransitionManager.Instance.IsSpectating)
				return true;

			Transform target = DiveTransitionManager.Instance.ActiveSpectatorTarget;
			AtmosphereAdjuster adj = ActiveAdjusterField?.GetValue(__instance) as AtmosphereAdjuster;
			if (target == null || adj == null || adj.Collider == null)
				return true;

			float t = Mathf.Clamp01((target.position.y - adj.Collider.bounds.min.y) / adj.Collider.bounds.size.y);
			__result = Color.Lerp(adj.LowerColor, adj.UpperColor, t);
			return false;
		}

		[HarmonyPatch(typeof(ProtoBiomeAtmosphereAdjuster), "GetCurrentIntensity")]
		[HarmonyPrefix]
		private static bool ProtoBiomeAtmo_GetCurrentIntensity_Spectator_Prefix(ProtoBiomeAtmosphereAdjuster __instance, ref float __result)
		{
			if (DiveTransitionManager.Instance == null || !DiveTransitionManager.Instance.IsSpectating)
				return true;

			Transform target = DiveTransitionManager.Instance.ActiveSpectatorTarget;
			if (target == null || __instance.collider == null)
				return true;

			float t = Mathf.Clamp01((target.position.y - __instance.collider.bounds.min.y) / __instance.collider.bounds.size.y);
			__result = Mathf.Lerp(__instance.intensityRange.x, __instance.intensityRange.y, t);
			return false;
		}

		[HarmonyPatch(typeof(ProtoBiomeAtmosphereAdjuster), "GetCurrentColor")]
		[HarmonyPrefix]
		private static bool ProtoBiomeAtmo_GetCurrentColor_Spectator_Prefix(ProtoBiomeAtmosphereAdjuster __instance, ref Color __result)
		{
			if (DiveTransitionManager.Instance == null || !DiveTransitionManager.Instance.IsSpectating)
				return true;

			Transform target = DiveTransitionManager.Instance.ActiveSpectatorTarget;
			if (target == null || __instance.collider == null)
				return true;

			float t = Mathf.Clamp01((target.position.y - __instance.collider.bounds.min.y) / __instance.collider.bounds.size.y);
			__result = Color.Lerp(__instance.lowerColor, __instance.upperColor, t);
			return false;
		}

		[HarmonyPatch(typeof(VolumeTrigger2D), nameof(VolumeTrigger2D.OnTriggerEnter2D))]
		[HarmonyPatch(typeof(VolumeTrigger2D), nameof(VolumeTrigger2D.OnTriggerExit2D))]
		[HarmonyPrefix]
		private static bool VolumeTrigger2D_LocalPlayerOnly_Prefix([HarmonyArgument(0)] Collider2D other)
		{
			if (_syncingSpectatorVolume)
				return true;

			if (other == null || !Singleton<PlayerController>.HasInstance() || Singleton<PlayerController>.Instance == null)
				return false;

			return other.GetComponentInParent<PlayerController>() == Singleton<PlayerController>.Instance;
		}

		[HarmonyPatch(typeof(AtmosphereAdjuster), "OnTriggerEnter2D")]
		[HarmonyPrefix]
		private static bool OnTriggerEnter2D_Prefix(Collider2D collision)
		{
			if (collision == null) return true;

			if (Singleton<PlayerController>.HasInstance() && Singleton<PlayerController>.Instance != null)
			{
				if (collision.GetComponentInParent<PlayerController>() != Singleton<PlayerController>.Instance)
				{
					return false;
				}
			}
			return true;
		}

		[HarmonyPatch(typeof(AtmosphereAdjuster), "OnTriggerExit2D")]
		[HarmonyPrefix]
		private static bool OnTriggerExit2D_Prefix(Collider2D collision)
		{
			if (collision == null) return true;

			if (Singleton<PlayerController>.HasInstance() && Singleton<PlayerController>.Instance != null)
			{
				if (collision.GetComponentInParent<PlayerController>() != Singleton<PlayerController>.Instance)
				{
					return false;
				}
			}
			return true;
		}

		[HarmonyPatch(typeof(DiverIntroAnim), nameof(DiverIntroAnim.PlayIntroAnim))]
		[HarmonyPostfix]
		private static void DiverIntroAnim_PlayIntroAnim_Postfix()
		{
			if (Singleton<CoroutineManager>.HasInstance())
				Singleton<CoroutineManager>.Instance.StartCoroutine(SyncAtmosphereAfterIntroFrame());
		}

		[HarmonyPatch(typeof(DiverIntroAnim), "OnAnimCompleted")]
		[HarmonyPostfix]
		private static void DiverIntroAnim_OnAnimCompleted_Postfix()
		{
			ResyncLocalAtmosphereToPlayerPosition();
		}

		[HarmonyPatch(typeof(DiverIntroAnim), "BeckoningTidesIntroPartTwo")]
		[HarmonyPostfix]
		private static void DiverIntroAnim_BeckoningTides_Postfix()
		{
			ResyncLocalAtmosphereToPlayerPosition();
		}

		private static IEnumerator SyncAtmosphereAfterIntroFrame()
		{
			yield return null;
			yield return null;
			ResyncLocalAtmosphereToPlayerPosition();
		}

		private static void ResyncLocalAtmosphereToPlayerPosition()
		{
			if (!Singleton<PlayerController>.HasInstance() || Singleton<PlayerController>.Instance == null)
				return;

			ResyncAtmosphereToPosition(Singleton<PlayerController>.Instance.transform.position);
		}

		internal static void ResyncAtmosphereToPosition(Vector2 targetPos)
		{
			if (!Singleton<AtmosphereManager>.HasInstance() || Singleton<AtmosphereManager>.Instance == null)
				return;

			AtmosphereManager atmoMgr = Singleton<AtmosphereManager>.Instance;
			object registeredObj = AtmoAdjustersDictField?.GetValue(atmoMgr);
			IDictionary registeredDict = registeredObj as IDictionary;
			IList registeredList = registeredObj as IList;
			bool hasRegistered = registeredDict != null || registeredList != null;
			if (_cachedAdjusters == null)
				_cachedAdjusters = Object.FindObjectsByType<AtmosphereAdjuster>(FindObjectsSortMode.None);

			AtmosphereAdjuster[] adjusters = _cachedAdjusters;

			for (int i = 0; i < adjusters.Length; i++)
			{
				AtmosphereAdjuster adj = adjusters[i];
				if (adj == null || adj.Collider == null)
					continue;

				bool contains = adj.Collider.OverlapPoint(targetPos);
				bool isRegistered = (registeredDict != null && registeredDict.Contains(adj)) ||
					(registeredList != null && registeredList.Contains(adj));

				if (!contains && (!hasRegistered || isRegistered))
				{
					adj.OnTriggerExit2D(null);
				}
				else if (contains && !isRegistered)
				{
					adj.OnTriggerEnter2D(null);
				}
			}

			if (DiveTransitionManager.Instance != null && DiveTransitionManager.Instance.IsSpectating)
				SyncSpectatorVolumesAndDepth(targetPos, DiveTransitionManager.Instance.ActiveSpectatorTarget);
		}

		private static void SyncSpectatorVolumesAndDepth(Vector2 targetPos, Transform targetTransform)
		{
			if (targetTransform != null)
			{
				if (_cachedUnderwaterAtmo == null)
				{
					_cachedUnderwaterAtmo = Object.FindAnyObjectByType<UnderwaterAtmosphereController>();
					if (_cachedUnderwaterAtmo != null && _origDepthTracker == null)
						_origDepthTracker = _cachedUnderwaterAtmo.depthTracker;
				}

				if (_cachedUnderwaterAtmo != null)
					_cachedUnderwaterAtmo.depthTracker = targetTransform;
			}

			Collider2D playerCol = Singleton<PlayerController>.HasInstance() && Singleton<PlayerController>.Instance != null
				? Singleton<PlayerController>.Instance.GetComponent<Collider2D>()
				: null;
			if (playerCol == null)
				return;

			if (_cachedVolumeTriggers == null)
				_cachedVolumeTriggers = Object.FindObjectsByType<VolumeTrigger2D>(FindObjectsSortMode.None);

			_syncingSpectatorVolume = true;
			try
			{
				for (int i = 0; i < _cachedVolumeTriggers.Length; i++)
				{
					VolumeTrigger2D vt = _cachedVolumeTriggers[i];
					if (vt == null) continue;

					Collider2D col = vt.GetComponent<Collider2D>();
					bool inside = col != null && col.enabled && col.OverlapPoint(targetPos);
					int id = vt.GetInstanceID();

					if (!SpectatorVolumeStates.TryGetValue(id, out bool wasInside))
					{
						SpectatorVolumeStates[id] = inside;
						if (inside)
							vt.OnTriggerEnter2D(playerCol);
						else
							vt.OnTriggerExit2D(playerCol);
					}
					else if (inside != wasInside)
					{
						SpectatorVolumeStates[id] = inside;
						if (inside)
							vt.OnTriggerEnter2D(playerCol);
						else
							vt.OnTriggerExit2D(playerCol);
					}
				}
			}
			finally
			{
				_syncingSpectatorVolume = false;
			}
		}

		internal static void RestoreSpectatorAtmosphere()
		{
			SpectatorVolumeStates.Clear();
			if (_cachedUnderwaterAtmo != null && _origDepthTracker != null)
				_cachedUnderwaterAtmo.depthTracker = _origDepthTracker;
		}
	}
}