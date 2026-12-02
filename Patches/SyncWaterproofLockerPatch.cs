using System;
using System.Reflection;
using System.Collections.Generic;
using DiveOrDieCoop.Hub;
using DiveOrDieCoop.Networking;
using DiveOrDieCoop.Networking.Protocol;
using DRS.Patterns;
using ED.Diving;
using FMOD.Studio;
using FMODUnity;
using HarmonyLib;
using UnityEngine;

namespace DiveOrDieCoop.Patches
{
	[HarmonyPatch]
	public static class SyncWaterproofLockerPatch
	{
		private enum LockerAction
		{
			CreateRequest = 1,
			Create = 2,
			Remove = 3,
			AddItem = 4,
			RemoveItem = 5
		}

		public static bool IsApplyingRemoteLocker;

		public static void HandleMessage(int peerId, NetMessage message)
		{
			DiveStateSyncMessage msg = DiveStateSyncMessage.FromPayload(message.Payload);

			switch ((LockerAction)msg.IntArg1)
			{
				case LockerAction.CreateRequest:
					if (!NetworkManager.Instance.IsHost)
						return;

					GameState gs = Singleton<GameState>.Instance;
					if (gs?.PoolState == null)
						return;

					int uniqueId = gs.PoolState.NextPersistentItemUniqueId;
					PersistentContainer container = new PersistentContainer(
						msg.PosX,
						msg.PosY,
						"Locker_" + uniqueId,
						uniqueId,
						16,
						new InventoryState()
					);

					gs.PoolState.AddPersistentContainer(container);
					Singleton<PersistentPoolItemManager>.Instance.SpawnLocker(container);
					break;

				case LockerAction.Create:
					if (NetworkManager.Instance.IsHost)
						return;

					if (int.TryParse(msg.StringArg, out int createId))
						ApplyCreate(createId, msg.PosX, msg.PosY);
					break;

				case LockerAction.Remove:
					if (int.TryParse(msg.StringArg, out int removeId))
					{
						ApplyRemove(removeId);

						if (NetworkManager.Instance.IsHost)
							NetworkManager.Instance.Broadcast(message, peerId);
					}
					break;

				case LockerAction.AddItem:
					ApplyItemChange(msg.StringArg, true);

					if (NetworkManager.Instance.IsHost)
						NetworkManager.Instance.Broadcast(message, peerId);
					break;

				case LockerAction.RemoveItem:
					ApplyItemChange(msg.StringArg, false);

					if (NetworkManager.Instance.IsHost)
						NetworkManager.Instance.Broadcast(message, peerId);
					break;
			}
		}

		private static void ApplyCreate(int uniqueId, float posX, float posY)
		{
			PersistentContainer existing = FindLockerById(uniqueId);
			if (existing != null)
				return;

			GameState gs = Singleton<GameState>.Instance;
			if (gs?.PoolState == null)
				return;

			PersistentContainer container = new PersistentContainer(
				posX,
				posY,
				"Locker_" + uniqueId,
				uniqueId,
				16,
				new InventoryState()
			);

			gs.PoolState.AddPersistentContainer(container);

			IsApplyingRemoteLocker = true;

			try
			{
				Singleton<PersistentPoolItemManager>.Instance.SpawnLocker(container);
			}
			finally
			{
				IsApplyingRemoteLocker = false;
			}
		}

		private static void ApplyRemove(int uniqueId)
		{
			GameState gs = Singleton<GameState>.Instance;
			if (gs?.PoolState == null)
				return;

			PersistentContainer target = FindLockerById(uniqueId);
			GameObject shell = null;

			if (target != null && Singleton<PersistentPoolItemManager>.HasInstance())
			{
				var spawnedDict = AccessTools.Field(typeof(PersistentPoolItemManager), "_spawnedLockers")
					?.GetValue(Singleton<PersistentPoolItemManager>.Instance)
					as Dictionary<PersistentContainer, PersistentPoolObject>;

				if (spawnedDict != null && spawnedDict.TryGetValue(target, out PersistentPoolObject poolObj))
				{
					if (poolObj?.collectibleObject != null)
					{
						if (Singleton<DivingInteractionManager>.HasInstance())
							Singleton<DivingInteractionManager>.Instance.RemoveInteractable(poolObj.collectibleObject);

						if (poolObj.collectibleObject.transform.parent != null)
							shell = poolObj.collectibleObject.transform.parent.gameObject;
					}
				}
			}

			// Fallback: locate the Locker component directly by UniqueId in case poolObj was missing or stale.
			FieldInfo lockerContainerField = AccessTools.Field(typeof(Locker), "_persistentContainer");
			foreach (Locker locker in UnityEngine.Object.FindObjectsByType<Locker>(FindObjectsInactive.Include, FindObjectsSortMode.None))
			{
				if (locker == null) continue;
				PersistentContainer c = lockerContainerField?.GetValue(locker) as PersistentContainer;
				if (c != null && c.UniqueId == uniqueId)
				{
					if (Singleton<DivingInteractionManager>.HasInstance())
					{
						Singleton<DivingInteractionManager>.Instance.RemoveInteractable(locker);
						if (locker.collectibleObject != null)
							Singleton<DivingInteractionManager>.Instance.RemoveInteractable(locker.collectibleObject);
					}

					if (shell == null)
						shell = ResolveLockerShellRoot(locker.transform);
				}
			}

			// If the local player currently has this deleted locker open, close LockerWidget cleanly.
			if (Singleton<DivingUIOrchestrator>.HasInstance())
			{
				LockerWidget widget = Singleton<DivingUIOrchestrator>.Instance.GetWidget<LockerWidget>();
				if (widget != null)
				{
					PersistentContainer openContainer = AccessTools.Field(typeof(LockerWidget), "_persistentContainer")
						?.GetValue(widget) as PersistentContainer;
					if (openContainer != null && openContainer.UniqueId == uniqueId)
						widget.Hide();
				}
			}

			IsApplyingRemoteLocker = true;

			try
			{
				if (target != null)
				{
					gs.PoolState.RemovePersistentContainer(target);
					if (Singleton<PersistentPoolItemManager>.HasInstance())
						Singleton<PersistentPoolItemManager>.Instance.DespawnLocker(target);
				}

				if (shell != null)
					UnityEngine.Object.Destroy(shell);
			}
			finally
			{
				IsApplyingRemoteLocker = false;
			}
		}

		private static GameObject ResolveLockerShellRoot(Transform t)
		{
			Transform cur = t;
			while (cur.parent != null && cur.parent.name != "Collectibles parent")
				cur = cur.parent;
			return cur.gameObject;
		}

		[HarmonyPatch(typeof(Locker), nameof(Locker.Interact))]
		[HarmonyPrefix]
		private static bool Locker_Interact_Guard_Prefix(Locker __instance)
		{
			if (__instance == null)
				return false;

			PersistentContainer container = AccessTools.Field(typeof(Locker), "_persistentContainer")
				?.GetValue(__instance) as PersistentContainer;
			if (container == null || FindLockerById(container.UniqueId) == null)
			{
				if (Singleton<DivingInteractionManager>.HasInstance())
					Singleton<DivingInteractionManager>.Instance.RemoveInteractable(__instance);
				UnityEngine.Object.Destroy(ResolveLockerShellRoot(__instance.transform));
				return false;
			}

			return true;
		}

		[HarmonyPatch(typeof(Locker), nameof(Locker.OnPopupClose))]
		[HarmonyPrefix]
		private static bool Locker_OnPopupClose_Guard_Prefix(Locker __instance)
		{
			if (__instance == null || __instance.collectibleObject != null)
				return true;

			// Recover input & timescale if the locker's collectible was destroyed while open
			AccessTools.Method(typeof(Locker), "ResetTimescale")?.Invoke(__instance, null);
			AccessTools.Method(typeof(Locker), "ResetInputLock")?.Invoke(__instance, null);
			if (Singleton<DivingInteractionManager>.HasInstance())
				Singleton<DivingInteractionManager>.Instance.RemoveInteractable(__instance);
			if (Singleton<PlayerController>.HasInstance() && Singleton<PlayerController>.Instance != null)
			{
				Singleton<PlayerController>.Instance.PlayerInput?.SwitchCurrentActionMap("Player");
				Singleton<PlayerController>.Instance.SetStoppedMovement(false);
			}
			return false;
		}

		private static void ApplyItemChange(string value, bool add)
		{
			string[] parts = (value ?? string.Empty).Split('|');

			if (parts.Length != 2 || !int.TryParse(parts[0], out int uniqueId))
				return;

			PersistentContainer target = FindLockerById(uniqueId);
			if (target == null)
				return;

			if (add)
			{
				ItemData data = HubLootSyncManager.ResolveItemData(parts[1]);

				if (data != null)
				{
					target.InventoryState.AddItem(new Item(data, 1));
					RefreshLockerVisualsAndUI(target);
				}
			}
			else
			{
				Item itemToRemove = null;

				foreach (Item item in target.InventoryState.Items.Values)
				{
					if (item != null && item.Data != null && item.Data.Id == parts[1])
					{
						itemToRemove = item;
						break;
					}
				}

				if (itemToRemove != null)
				{
					target.InventoryState.RemoveItem(itemToRemove, 1);
					RefreshLockerVisualsAndUI(target);
				}
			}
		}

		private static PersistentContainer FindLockerById(int uniqueId)
		{
			var poolState = Singleton<GameState>.Instance?.PoolState;

			if (poolState == null || poolState.PersistentContainers == null)
				return null;

			foreach (PersistentContainer container in poolState.PersistentContainers)
			{
				if (container.UniqueId == uniqueId)
					return container;
			}

			return null;
		}

		private static void RefreshLockerVisualsAndUI(PersistentContainer container)
		{
			var spawnedDict = AccessTools.Field(typeof(PersistentPoolItemManager), "_spawnedLockers")
				?.GetValue(Singleton<PersistentPoolItemManager>.Instance)
				as Dictionary<PersistentContainer, PersistentPoolObject>;

			if (spawnedDict != null && spawnedDict.TryGetValue(container, out PersistentPoolObject poolObj))
			{
				if (poolObj?.collectibleObject?.transform.parent != null)
				{
					Locker locker = poolObj.collectibleObject.transform.parent.GetComponentInChildren<Locker>();

					if (locker != null)
						locker.SetLocker(container);
				}
			}

			if (Singleton<DivingUIOrchestrator>.HasInstance())
			{
				LockerWidget widget = Singleton<DivingUIOrchestrator>.Instance.GetWidget<LockerWidget>();

				if (widget != null && widget.gameObject.activeSelf)
				{
					PersistentContainer current = AccessTools.Field(typeof(LockerWidget), "_persistentContainer")
						?.GetValue(widget) as PersistentContainer;

					if (current != null && current.UniqueId == container.UniqueId)
						widget.UpdateLockerInventory();
				}
			}
		}

		[HarmonyPatch(typeof(UsableItem_WaterproofLocker), "UseInternal")]
		[HarmonyPrefix]
		private static bool UseInternal_Locker_Prefix(UsableItem_WaterproofLocker __instance)
		{
			NetworkManager net = NetworkManager.Instance;

			if (net == null || !net.IsConnected || net.IsHost)
				return true;

			Vector2 offset = Vector2.zero;
			FieldInfo offsetField = AccessTools.Field(typeof(UsableItem_WaterproofLocker), "_instantiationOffset");

			if (offsetField != null)
				offset = (Vector2)offsetField.GetValue(__instance);

			Vector2 pos = (Vector2)Singleton<PlayerController>.Instance.transform.position + offset;

			net.SendToHost(new DiveStateSyncMessage
			{
				IntArg1 = (int)LockerAction.CreateRequest,
				PosX = pos.x,
				PosY = pos.y
			}.ToNetMessage(MessageType.LockerSync));

			FieldInfo sfxField = AccessTools.Field(typeof(UsableItem_WaterproofLocker), "_sfx");

			if (sfxField != null)
			{
				EventReference sfx = (EventReference)sfxField.GetValue(__instance);

				if (!sfx.IsNull)
				{
					EventInstance instance = RuntimeManager.CreateInstance(sfx);
					instance.start();
					instance.release();
				}
			}

			return false;
		}

		[HarmonyPatch(typeof(PersistentPoolItemManager), nameof(PersistentPoolItemManager.SpawnLocker))]
		[HarmonyPostfix]
		private static void SpawnLocker_Postfix(PersistentContainer locker)
		{
			if (IsApplyingRemoteLocker)
				return;

			NetworkManager net = NetworkManager.Instance;
			if (net == null || !net.IsHost || locker == null)
				return;

			net.Broadcast(new DiveStateSyncMessage
			{
				IntArg1 = (int)LockerAction.Create,
				StringArg = locker.UniqueId.ToString(),
				PosX = locker.PosX,
				PosY = locker.PosY
			}.ToNetMessage(MessageType.LockerSync));
		}

		[HarmonyPatch(typeof(PoolState), nameof(PoolState.RemovePersistentContainer))]
		[HarmonyPrefix]
		private static void RemovePersistentContainer_Prefix(PersistentContainer container)
		{
			if (IsApplyingRemoteLocker || container == null)
				return;

			NetworkManager net = NetworkManager.Instance;
			if (net == null || !net.IsConnected)
				return;

			DiveStateSyncMessage msg = new DiveStateSyncMessage
			{
				IntArg1 = (int)LockerAction.Remove,
				StringArg = container.UniqueId.ToString()
			};

			if (net.IsHost)
				net.Broadcast(msg.ToNetMessage(MessageType.LockerSync));
			else
				net.SendToHost(msg.ToNetMessage(MessageType.LockerSync));
		}

		[HarmonyPatch(typeof(LockerWidget), nameof(LockerWidget.TransferItemFromPlayerToLocker))]
		[HarmonyPostfix]
		private static void TransferItemFromPlayerToLocker_Postfix(LockerWidget __instance, Item item)
		{
			SendItemChange(__instance, item, LockerAction.AddItem);
		}

		[HarmonyPatch(typeof(LockerWidget), nameof(LockerWidget.TransferItemFromLockerToPlayer))]
		[HarmonyPostfix]
		private static void TransferItemFromLockerToPlayer_Postfix(LockerWidget __instance, Item item)
		{
			SendItemChange(__instance, item, LockerAction.RemoveItem);
		}

		[HarmonyPatch(typeof(LockerWidget), nameof(LockerWidget.SendItemToSurface))]
		[HarmonyPostfix]
		private static void SendItemToSurface_Postfix(LockerWidget __instance, Item item)
		{
			bool isLockerItem = (bool)(AccessTools.Field(typeof(LockerWidget), "_isLockerItemSelected")?.GetValue(__instance) ?? false);

			if (isLockerItem)
				SendItemChange(__instance, item, LockerAction.RemoveItem);
		}

		private static void SendItemChange(LockerWidget widget, Item item, LockerAction action)
		{
			if (IsApplyingRemoteLocker)
				return;

			NetworkManager net = NetworkManager.Instance;

			if (net == null || !net.IsConnected || item?.Data == null)
				return;

			PersistentContainer container = AccessTools.Field(typeof(LockerWidget), "_persistentContainer")
				?.GetValue(widget) as PersistentContainer;

			if (container == null)
				return;

			DiveStateSyncMessage msg = new DiveStateSyncMessage
			{
				IntArg1 = (int)action,
				StringArg = $"{container.UniqueId}|{item.Data.Id}"
			};

			if (net.IsHost)
				net.Broadcast(msg.ToNetMessage(MessageType.LockerSync));
			else
				net.SendToHost(msg.ToNetMessage(MessageType.LockerSync));
		}
	}
}