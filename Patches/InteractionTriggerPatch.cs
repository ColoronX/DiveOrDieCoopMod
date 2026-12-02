using System;
using System.Collections.Generic;
using System.Reflection;
using BepInEx.Logging;
using DiveOrDieCoop.Networking;
using DiveOrDieCoop.Networking.Protocol;
using DRS.Patterns;
using ED.Diving;
using HarmonyLib;
using UnityEngine;
using UnityEngine.SceneManagement;

namespace DiveOrDieCoop.Patches
{
	[HarmonyPatch]
	public static class InteractionTriggerPatch
	{
		private static readonly ManualLogSource Log =
			BepInEx.Logging.Logger.CreateLogSource(PluginInfo.NAME + ".Interaction");

		private static readonly FieldInfo InteractablesListField =
			AccessTools.Field(typeof(DivingInteractionManager), "_interactableObjectsInRange");
		private static readonly FieldInfo ActiveIndexField =
			AccessTools.Field(typeof(DivingInteractionManager), "_activeInteractionIndex");
		private static readonly PropertyInfo ActiveInteractionProp =
			AccessTools.Property(typeof(DivingInteractionManager), nameof(DivingInteractionManager.ActiveInteraction));

		private static bool IsInteractableValid(IInteractable item)
		{
			if (item == null)
				return false;

			if (item is UnityEngine.Object uObj && uObj == null)
				return false;

			if (item is Component comp && (comp == null || !comp.gameObject.activeInHierarchy))
				return false;

			if (item is CollectibleObject collectible && collectible.IsCollected)
				return false;

			if (item is Warper warper && warper.disabled)
				return false;

			return true;
		}

		private static void ClearInvalidActiveInteraction(DivingInteractionManager mgr)
		{
			IInteractable active = mgr.ActiveInteraction;
			if (active == null)
				return;

			if (active is UnityEngine.Object uObj && uObj != null)
			{
				mgr.SetActiveInteractable(active, false);
				return;
			}

			ActiveInteractionProp?.SetValue(mgr, null);
			ActiveIndexField?.SetValue(mgr, -1);
		}

		[HarmonyPatch(typeof(DivingInteractionManager), "Update")]
		[HarmonyPrefix]
		private static void DivingInteractionManager_Update_Prefix(DivingInteractionManager __instance)
		{
			if (!Singleton<PlayerController>.HasInstance() || Singleton<PlayerController>.Instance == null)
				return;

			List<IInteractable> list = InteractablesListField?.GetValue(__instance) as List<IInteractable>;
			if (list == null)
				return;

			for (int i = list.Count - 1; i >= 0; i--)
			{
				IInteractable item = list[i];
				if (!IsInteractableValid(item))
				{
					if (ReferenceEquals(__instance.ActiveInteraction, item))
						ClearInvalidActiveInteraction(__instance);

					list.RemoveAt(i);
				}
			}

			if (!IsInteractableValid(__instance.ActiveInteraction))
			{
				ClearInvalidActiveInteraction(__instance);
				if (list.Count > 0)
					__instance.SetActiveInteractable(list[0], true);
			}
		}

		[HarmonyPatch(typeof(DivingInteractionManager), nameof(DivingInteractionManager.RemoveInteractable))]
		[HarmonyPostfix]
		private static void DivingInteractionManager_RemoveInteractable_Postfix(DivingInteractionManager __instance)
		{
			List<IInteractable> list = InteractablesListField?.GetValue(__instance) as List<IInteractable>;
			if (list == null)
				return;

			for (int i = list.Count - 1; i >= 0; i--)
			{
				if (!IsInteractableValid(list[i]))
					list.RemoveAt(i);
			}

			if (!IsInteractableValid(__instance.ActiveInteraction))
			{
				ClearInvalidActiveInteraction(__instance);
				if (list.Count > 0)
					__instance.SetActiveInteractable(list[0], true);
			}
		}

		[HarmonyPatch(typeof(DivingInteractionManager), nameof(DivingInteractionManager.SwapActiveInteractable))]
		[HarmonyPrefix]
		private static void DivingInteractionManager_SwapActiveInteractable_Prefix(DivingInteractionManager __instance, out IInteractable __state)
		{
			__state = __instance.ActiveInteraction;
			List<IInteractable> list = InteractablesListField?.GetValue(__instance) as List<IInteractable>;
			if (list == null || list.Count == 0)
				return;

			for (int i = list.Count - 1; i >= 0; i--)
			{
				if (!IsInteractableValid(list[i]))
					list.RemoveAt(i);
			}

			if (list.Count > 0 && IsInteractableValid(__instance.ActiveInteraction))
			{
				int curIdx = list.IndexOf(__instance.ActiveInteraction);
				if (curIdx >= 0)
					ActiveIndexField?.SetValue(__instance, curIdx);
			}
			else
			{
				ActiveIndexField?.SetValue(__instance, -1);
			}
		}

		[HarmonyPatch(typeof(DivingInteractionManager), nameof(DivingInteractionManager.SwapActiveInteractable))]
		[HarmonyPostfix]
		private static void DivingInteractionManager_SwapActiveInteractable_Postfix(DivingInteractionManager __instance, IInteractable __state)
		{
			List<IInteractable> list = InteractablesListField?.GetValue(__instance) as List<IInteractable>;
			int count = list?.Count ?? 0;

			if (count > 1 && ReferenceEquals(__instance.ActiveInteraction, __state))
			{
				int curIdx = list.IndexOf(__state);
				int nextIdx = (curIdx + 1) % count;
				__instance.SetActiveInteractable(__state, false);
				__instance.SetActiveInteractable(list[nextIdx], true);
			}

			string role = NetworkManager.Instance != null && NetworkManager.Instance.IsConnected
				? (NetworkManager.Instance.IsHost ? "Host" : "Client")
				: "Solo";
			string prevName = (__state as Component)?.name ?? "null";
			string nextName = (__instance.ActiveInteraction as Component)?.name ?? "null";
			int activeIdx = (int)(ActiveIndexField?.GetValue(__instance) ?? -1);

			Log.LogInfo($"[{role}] SwapActiveInteractable: count={count}, idx={activeIdx}, '{prevName}' -> '{nextName}'.");
		}

		[HarmonyPatch(typeof(DivingInteractionManager), nameof(DivingInteractionManager.AddInteractable))]
		[HarmonyPostfix]
		private static void DivingInteractionManager_AddInteractable_Diag_Postfix(DivingInteractionManager __instance, IInteractable iObject, bool forceActivation)
		{
			if (NetworkManager.Instance == null || !NetworkManager.Instance.IsConnected || NetworkManager.Instance.IsHost)
				return;

			List<IInteractable> list = InteractablesListField?.GetValue(__instance) as List<IInteractable>;
			string objName = (iObject as Component)?.name ?? iObject?.GetType().Name ?? "null";
			string activeName = (__instance.ActiveInteraction as Component)?.name ?? "null";
			Log.LogInfo($"[Client] AddInteractable('{objName}', force={forceActivation}) -> count={list?.Count ?? 0}, active='{activeName}'.");
		}

		[HarmonyPatch(typeof(DivingInteractionManager), nameof(DivingInteractionManager.RemoveInteractable))]
		[HarmonyPrefix]
		private static void DivingInteractionManager_RemoveInteractable_Diag_Prefix(DivingInteractionManager __instance, IInteractable iObject)
		{
			if (NetworkManager.Instance == null || !NetworkManager.Instance.IsConnected || NetworkManager.Instance.IsHost)
				return;

			string objName = (iObject as Component)?.name ?? iObject?.GetType().Name ?? "null";
			Log.LogInfo($"[Client] RemoveInteractable('{objName}').");
		}

		[HarmonyPatch(typeof(DivingInteractionManager), nameof(DivingInteractionManager.SetActiveInteractable))]
		[HarmonyPrefix]
		private static bool DivingInteractionManager_SetActiveInteractable_Guard_Prefix(DivingInteractionManager __instance, IInteractable iObject, bool state)
		{
			if (!state && (iObject == null || (iObject is UnityEngine.Object uObj && uObj == null)))
			{
				ActiveInteractionProp?.SetValue(__instance, null);
				ActiveIndexField?.SetValue(__instance, -1);
				return false;
			}
			return true;
		}

		[HarmonyPatch(typeof(DivingInteractionManager), nameof(DivingInteractionManager.SetActiveInteractable))]
		[HarmonyPostfix]
		private static void DivingInteractionManager_SetActiveInteractable_Diag_Postfix(DivingInteractionManager __instance, IInteractable iObject, bool state)
		{
			if (!state || NetworkManager.Instance == null || !NetworkManager.Instance.IsConnected || NetworkManager.Instance.IsHost)
				return;

			string objName = (iObject as Component)?.name ?? iObject?.GetType().Name ?? "null";
			string activeName = (__instance.ActiveInteraction as Component)?.name ?? "null";
			WidgetInteraction wi = null;
			if (iObject is CollectibleObject co)
				wi = AccessTools.Field(typeof(CollectibleObject), "_widgetInteraction")?.GetValue(co) as WidgetInteraction;
			else if (iObject is Locker lk)
				wi = AccessTools.Field(typeof(Locker), "_widgetInteraction")?.GetValue(lk) as WidgetInteraction;
			else if (iObject is Warper wp)
				wi = AccessTools.Field(typeof(Warper), "_widgetInteraction")?.GetValue(wp) as WidgetInteraction;

			Log.LogInfo($"[Client] SetActiveInteractable('{objName}', true) -> active='{activeName}', widget={(wi != null ? $"activeSelf={wi.gameObject.activeSelf},inHier={wi.gameObject.activeInHierarchy},pos={wi.transform.position}" : "null")}.");
		}

		[HarmonyPatch(typeof(CollectibleObject), nameof(CollectibleObject.SetInRange))]
		[HarmonyFinalizer]
		private static Exception CollectibleObject_SetInRange_Finalizer(CollectibleObject __instance, Exception __exception)
		{
			if (__exception != null)
				Log.LogError($"CollectibleObject.SetInRange threw on '{__instance?.name}': {__exception}");
			return __exception;
		}

		[HarmonyPatch(typeof(InteractionTrigger), "OnTriggerEnter2D")]
		[HarmonyPrefix]
		private static bool OnTriggerEnter2D_Prefix(Collider2D collision)
		{
			if (collision == null || !Singleton<PlayerController>.HasInstance() || Singleton<PlayerController>.Instance == null)
				return false;
			return collision.GetComponentInParent<PlayerController>() == Singleton<PlayerController>.Instance;
		}

		[HarmonyPatch(typeof(InteractionTrigger), "OnTriggerExit2D")]
		[HarmonyPrefix]
		private static bool OnTriggerExit2D_Prefix(Collider2D other)
		{
			if (other == null || !Singleton<PlayerController>.HasInstance() || Singleton<PlayerController>.Instance == null)
				return false;
			return other.GetComponentInParent<PlayerController>() == Singleton<PlayerController>.Instance;
		}

		[HarmonyPatch(typeof(CollectibleObject), "OnTriggerEnter2D")]
		[HarmonyPatch(typeof(Locker), "OnTriggerEnter2D")]
		[HarmonyPatch(typeof(RainSerpent), "OnTriggerEnter2D")]
		[HarmonyPrefix]
		private static bool LocalPlayerOnly_OnTriggerEnter2D_Prefix(Collider2D collision)
		{
			if (collision == null || !Singleton<PlayerController>.HasInstance() || Singleton<PlayerController>.Instance == null)
				return false;
			return collision.GetComponentInParent<PlayerController>() == Singleton<PlayerController>.Instance;
		}

		[HarmonyPatch(typeof(CollectibleObject), "OnTriggerStay2D")]
		[HarmonyPatch(typeof(Locker), "OnTriggerStay2D")]
		[HarmonyPatch(typeof(RainSerpent), "OnTriggerStay2D")]
		[HarmonyPrefix]
		private static bool LocalPlayerOnly_OnTriggerStay2D_Prefix(Collider2D collision)
		{
			if (collision == null || !Singleton<PlayerController>.HasInstance() || Singleton<PlayerController>.Instance == null)
				return false;
			return collision.GetComponentInParent<PlayerController>() == Singleton<PlayerController>.Instance;
		}

		[HarmonyPatch(typeof(CollectibleObject), "OnTriggerExit2D")]
		[HarmonyPatch(typeof(Locker), "OnTriggerExit2D")]
		[HarmonyPatch(typeof(RainSerpent), "OnTriggerExit2D")]
		[HarmonyPatch(typeof(Warper), "OnTriggerExit2D")]
		[HarmonyPrefix]
		private static bool LocalPlayerOnly_OnTriggerExit2D_Prefix(Collider2D other)
		{
			if (other == null || !Singleton<PlayerController>.HasInstance() || Singleton<PlayerController>.Instance == null)
				return false;
			return other.GetComponentInParent<PlayerController>() == Singleton<PlayerController>.Instance;
		}

		[HarmonyPatch(typeof(Warper), "OnTriggerEnter2D")]
		[HarmonyPrefix]
		private static bool Warper_OnTriggerEnter2D_Prefix(Warper __instance, Collider2D collision)
		{
			if (__instance == null || __instance.disabled)
				return false;
			if (collision == null || !Singleton<PlayerController>.HasInstance() || Singleton<PlayerController>.Instance == null)
				return false;
			return collision.GetComponentInParent<PlayerController>() == Singleton<PlayerController>.Instance;
		}

		[HarmonyPatch(typeof(Warper), "OnTriggerStay2D")]
		[HarmonyPrefix]
		private static bool Warper_OnTriggerStay2D_Prefix(Warper __instance, Collider2D collision)
		{
			if (collision == null || !Singleton<PlayerController>.HasInstance() || Singleton<PlayerController>.Instance == null)
				return false;

			if (collision.GetComponentInParent<PlayerController>() != Singleton<PlayerController>.Instance)
				return false;

			// Warper.OnTriggerEnter2D calls AddInteractable(this, forceActivation: true).
			// If Warper is already in _interactableObjectsInRange (e.g. player swapped away from it
			// to a nearby collectible), block OnTriggerStay2D from stealing focus back every FixedUpdate.
			if (Singleton<DivingInteractionManager>.HasInstance())
			{
				List<IInteractable> list = InteractablesListField?.GetValue(Singleton<DivingInteractionManager>.Instance) as List<IInteractable>;
				if (list != null && list.Contains(__instance))
					return false;
			}

			return true;
		}

		private static readonly FieldInfo IllusionIdolField =
			AccessTools.Field(typeof(IllusionLevel), "_idol");
		private static readonly FieldInfo IllusionCompleteField =
			AccessTools.Field(typeof(IllusionLevel), "_illusionComplete");
		private static readonly FieldInfo IllusionEnabledField =
			AccessTools.Field(typeof(IllusionLevel), "_illusionEnabled");
		private static readonly MethodInfo IllusionCompleteMethod =
			AccessTools.Method(typeof(IllusionLevel), "CompleteIllusion");
		private static readonly FieldInfo IllusionLevelsDictField =
			AccessTools.Field(typeof(IllusionLevelManager), "_illusionLevelsDict");
		private static readonly FieldInfo IllusionEntranceIdField =
			AccessTools.Field(typeof(IllusionLevelEntrance), "_illusionLevelID");
		private static readonly FieldInfo CollectibleCollectedField =
			AccessTools.Field(typeof(CollectibleObject), "_collected");

		private static readonly HashSet<int> CompletedIllusionIds = new HashSet<int>();
		private static bool _applyingRemoteIllusionComplete;

		static InteractionTriggerPatch()
		{
			SceneManager.sceneLoaded += (scene, mode) =>
			{
				if (mode == LoadSceneMode.Single)
				{
					CompletedIllusionIds.Clear();
					_applyingRemoteIllusionComplete = false;
				}
				else if (mode == LoadSceneMode.Additive && CompletedIllusionIds.Count > 0)
				{
					foreach (int id in CompletedIllusionIds)
						DisableIllusionEntrances(id);
				}
			};
		}

		[HarmonyPatch(typeof(DeadDiver), "OnTriggerEnter2D")]
		[HarmonyPatch(typeof(IllusionLevelEntrance), "OnTriggerEnter2D")]
		[HarmonyPatch(typeof(ProtoIllusionLevel), "OnTriggerEnter2D")]
		[HarmonyPatch(typeof(IllusionLevelStorytellingTrigger), "OnTriggerEnter2D")]
		[HarmonyPatch(typeof(IllusionLevelStorytellingTrigger), "OnTriggerExit2D")]
		[HarmonyPatch(typeof(B6BloodTrigger), "OnTriggerEnter2D")]
		[HarmonyPatch(typeof(B6BloodTrigger), "OnTriggerExit2D")]
		[HarmonyPrefix]
		private static bool LocalPlayerOnly_TriggerArg0_Prefix([HarmonyArgument(0)] Collider2D col)
		{
			if (col == null || !Singleton<PlayerController>.HasInstance() || Singleton<PlayerController>.Instance == null)
				return false;
			return col.GetComponentInParent<PlayerController>() == Singleton<PlayerController>.Instance;
		}

		[HarmonyPatch(typeof(IllusionLevelManager), nameof(IllusionLevelManager.EnterIllusion))]
		[HarmonyPrefix]
		private static bool IllusionLevelManager_EnterIllusion_AlreadyCompleted_Prefix(
			IllusionLevelManager __instance,
			[HarmonyArgument(0)] IllusionLevelID illusionID)
		{
			int id = (int)illusionID;
			if (CompletedIllusionIds.Contains(id))
				return false;

			var dict = IllusionLevelsDictField?.GetValue(__instance) as Dictionary<IllusionLevelID, IllusionLevel>;
			if (dict != null && dict.TryGetValue(illusionID, out IllusionLevel level) && level != null)
			{
				CollectibleObject idol = IllusionIdolField?.GetValue(level) as CollectibleObject;
				if (idol != null && idol.IsCollected)
				{
					CompletedIllusionIds.Add(id);
					IllusionCompleteField?.SetValue(level, true);
					return false;
				}
			}

			return true;
		}

		[HarmonyPatch(typeof(IllusionLevel), nameof(IllusionLevel.EnterIllusion))]
		[HarmonyPrefix]
		private static bool IllusionLevel_EnterIllusion_AlreadyLooted_Prefix(IllusionLevel __instance)
		{
			if (__instance == null)
				return false;

			int id = (int)__instance.ID;
			CollectibleObject idol = IllusionIdolField?.GetValue(__instance) as CollectibleObject;
			if (CompletedIllusionIds.Contains(id) || (idol != null && idol.IsCollected))
			{
				CompletedIllusionIds.Add(id);
				IllusionCompleteField?.SetValue(__instance, true);
				return false;
			}

			return true;
		}

		[HarmonyPatch(typeof(IllusionLevel), "CompleteIllusion")]
		[HarmonyPostfix]
		private static void IllusionLevel_CompleteIllusion_Postfix(IllusionLevel __instance)
		{
			if (__instance == null)
				return;

			int id = (int)__instance.ID;
			CompletedIllusionIds.Add(id);
			DisableIllusionEntrances(id);

			if (_applyingRemoteIllusionComplete)
				return;

			NetworkManager net = NetworkManager.Instance;
			if (net == null || !net.IsConnected)
				return;

			DiveStateSyncMessage msg = new DiveStateSyncMessage
			{
				Action = DiveStateAction.IllusionCompleted,
				IntArg1 = id
			};

			if (net.IsHost)
				net.Broadcast(msg.ToNetMessage(), reliable: true);
			else
				net.SendToHost(msg.ToNetMessage(), reliable: true);
		}

		private static void DisableIllusionEntrances(int illusionId)
		{
			foreach (IllusionLevelEntrance entrance in UnityEngine.Object.FindObjectsByType<IllusionLevelEntrance>(FindObjectsInactive.Include, FindObjectsSortMode.None))
			{
				if (entrance == null || IllusionEntranceIdField == null)
					continue;

				int entranceId = Convert.ToInt32(IllusionEntranceIdField.GetValue(entrance));
				if (entranceId != illusionId)
					continue;

				if (entrance.GetComponentInChildren<Renderer>(true) == null &&
					entrance.transform.parent != null &&
					entrance.transform.parent.GetComponent<RuntimeConditionalDisable>() != null)
				{
					entrance.transform.parent.gameObject.SetActive(false);
				}

				entrance.gameObject.SetActive(false);
			}
		}

		public static void HandleRemoteIllusionCompleted(int illusionId)
		{
			CompletedIllusionIds.Add(illusionId);
			DisableIllusionEntrances(illusionId);

			foreach (IllusionLevel level in UnityEngine.Object.FindObjectsByType<IllusionLevel>(FindObjectsInactive.Include, FindObjectsSortMode.None))
			{
				if (level == null || (int)level.ID != illusionId)
					continue;

				bool enabled = (bool)(IllusionEnabledField?.GetValue(level) ?? false);
				if (enabled && !level.IllusionComplete)
				{
					_applyingRemoteIllusionComplete = true;
					try
					{
						IllusionCompleteMethod?.Invoke(level, null);
					}
					finally
					{
						_applyingRemoteIllusionComplete = false;
					}
				}
				else
				{
					IllusionCompleteField?.SetValue(level, true);
					CollectibleObject idol = IllusionIdolField?.GetValue(level) as CollectibleObject;
					if (idol != null)
						CollectibleCollectedField?.SetValue(idol, true);
				}
			}
		}

		public static void SendCompletedIllusionsToPeer(int peerId)
		{
			NetworkManager net = NetworkManager.Instance;
			if (net == null || !net.IsHost || CompletedIllusionIds.Count == 0)
				return;

			foreach (int id in CompletedIllusionIds)
			{
				net.SendToPeer(peerId, new DiveStateSyncMessage
				{
					Action = DiveStateAction.IllusionCompleted,
					IntArg1 = id
				}.ToNetMessage(), reliable: true);
			}
		}
	}
}