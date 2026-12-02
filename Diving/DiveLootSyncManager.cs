using System;
using System.Collections.Generic;
using BepInEx.Logging;
using DiveOrDieCoop.Networking;
using DiveOrDieCoop.Networking.Protocol;
using DRS.Patterns;
using ED.Diving;
using HarmonyLib;
using UnityEngine;
using UnityEngine.SceneManagement;

namespace DiveOrDieCoop.Diving
{
	public sealed class DiveLootSyncManager : MonoBehaviour
	{
		private const int MaxCollectiblesPerBatch = 64;

		public static DiveLootSyncManager Instance { get; private set; }
		public bool IsApplyingNetworkSpawn { get; set; }

		private readonly Dictionary<int, CollectibleObject> _collectiblesByNetId = new Dictionary<int, CollectibleObject>();
		private readonly Dictionary<int, CollectibleSpawnEntry> _hostSpawnEntries = new Dictionary<int, CollectibleSpawnEntry>();
		private readonly List<int> _pendingHostSpawns = new List<int>();
		private int _nextSpawnNetId = 1;
		private int _nextDropId = 1000000;
		private bool _inDivingScene;
		private NetworkManager _subscribedNetworkManager;
		private ManualLogSource _log;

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
			this._log = BepInEx.Logging.Logger.CreateLogSource(PluginInfo.NAME + ".DiveLootSync");
			SceneManager.sceneLoaded += this.OnSceneLoaded;
		}

		private void OnSceneLoaded(Scene scene, LoadSceneMode mode)
		{
			if (mode != LoadSceneMode.Single)
				return;

			bool isDiving = scene.name == "_Diving" || FindAnyObjectByType<DivingOrchestrator>() != null;
			this._inDivingScene = isDiving;
			this.ResetRegistry();
		}

		private void Update()
		{
			if (NetworkManager.Instance != null && !ReferenceEquals(NetworkManager.Instance, this._subscribedNetworkManager))
			{
				if (this._subscribedNetworkManager != null)
					this._subscribedNetworkManager.MessageReceived -= this.OnMessageReceived;

				this._subscribedNetworkManager = NetworkManager.Instance;
				this._subscribedNetworkManager.MessageReceived += this.OnMessageReceived;
			}

			if (this._inDivingScene &&
				this._subscribedNetworkManager != null &&
				this._subscribedNetworkManager.IsConnected &&
				this._subscribedNetworkManager.IsHost)
			{
				this.FlushPendingHostSpawns();
			}

			Patches.SyncFlaresPatch.ProcessPending();
		}

		public void ResetRegistry()
		{
			this._collectiblesByNetId.Clear();
			this._hostSpawnEntries.Clear();
			this._pendingHostSpawns.Clear();
			this._nextSpawnNetId = 1;
			this._nextDropId = 1000000;
			this.IsApplyingNetworkSpawn = false;
			Patches.SyncFlaresPatch.ClearRemoteFlares();
		}

		public void OnHostDivingInitialized()
		{
			NetworkManager net = this._subscribedNetworkManager;
			if (net == null || !net.IsConnected || !net.IsHost)
				return;

			this._pendingHostSpawns.Clear();
			foreach (int peerId in net.ConnectedPeers.Keys)
				this.SendAllCollectiblesToPeer(peerId);
		}

		private static bool IsPersistentPoolManagedId(string id)
		{
			if (string.IsNullOrEmpty(id))
				return false;

			return id == "WaterproofLocker" ||
				id == "Beacon" ||
				id == "Extractor" ||
				id.StartsWith("BloodGates_", StringComparison.Ordinal);
		}

		public void RegisterHostMapCollectible(
			CollectibleObject collectible,
			string itemId,
			Vector3 position,
			bool useDropPrefab,
			bool isBlessed,
			bool isUnique,
			bool keenEyed,
			string uniqueSubId = "")
		{
			if (collectible == null || this.IsApplyingNetworkSpawn)
				return;

			if (!useDropPrefab && (IsPersistentPoolManagedId(itemId) || IsPersistentPoolManagedItem(collectible)))
				return;

			DynamicEntityNetId existingTag = collectible.gameObject.GetComponent<DynamicEntityNetId>();
			if (existingTag != null && int.TryParse(existingTag.Id, out int existingId) && existingId > 0)
				return;

			int netId = useDropPrefab ? this._nextDropId++ : this._nextSpawnNetId++;
			this._collectiblesByNetId[netId] = collectible;

			DynamicEntityNetId tag = existingTag ?? collectible.gameObject.AddComponent<DynamicEntityNetId>();
			tag.Id = netId.ToString();

			NetworkManager net = this._subscribedNetworkManager;
			if (net == null || !net.IsConnected || !net.IsHost)
				return;

			CollectibleSpawnFlags flags = CollectibleSpawnFlags.None;
			if (useDropPrefab) flags |= CollectibleSpawnFlags.UseDropPrefab;
			if (isBlessed) flags |= CollectibleSpawnFlags.IsBlessed;
			if (isUnique) flags |= CollectibleSpawnFlags.IsUnique;
			if (keenEyed) flags |= CollectibleSpawnFlags.KeenEyed;

			this._hostSpawnEntries[netId] = new CollectibleSpawnEntry
			{
				NetId = netId,
				ItemId = itemId ?? string.Empty,
				UniqueSubId = uniqueSubId ?? string.Empty,
				PosX = position.x,
				PosY = position.y,
				PosZ = position.z,
				Flags = flags
			};
			this._pendingHostSpawns.Add(netId);
		}

		private void FlushPendingHostSpawns()
		{
			if (this._pendingHostSpawns.Count == 0)
				return;

			NetworkManager net = this._subscribedNetworkManager;
			if (net == null || net.ConnectedPeers.Count == 0)
			{
				this._pendingHostSpawns.Clear();
				return;
			}

			CollectibleSpawnBatchMessage batch = new CollectibleSpawnBatchMessage();
			for (int i = 0; i < this._pendingHostSpawns.Count; i++)
			{
				int netId = this._pendingHostSpawns[i];
				if (!this._hostSpawnEntries.TryGetValue(netId, out CollectibleSpawnEntry entry))
					continue;
				if (!this._collectiblesByNetId.TryGetValue(netId, out CollectibleObject obj) || obj == null || obj.IsCollected)
					continue;

				batch.Entries.Add(entry);
				if (batch.Entries.Count >= MaxCollectiblesPerBatch)
				{
					net.Broadcast(batch.ToNetMessage(), reliable: true);
					batch.Entries.Clear();
				}
			}

			if (batch.Entries.Count > 0)
				net.Broadcast(batch.ToNetMessage(), reliable: true);

			this._pendingHostSpawns.Clear();
		}

		private void SendAllCollectiblesToPeer(int peerId)
		{
			NetworkManager net = this._subscribedNetworkManager;
			if (net == null || !net.IsHost)
				return;

			CollectibleSpawnBatchMessage batch = new CollectibleSpawnBatchMessage();
			foreach (var kvp in this._hostSpawnEntries)
			{
				if (!this._collectiblesByNetId.TryGetValue(kvp.Key, out CollectibleObject obj) || obj == null || obj.IsCollected)
					continue;

				batch.Entries.Add(kvp.Value);
				if (batch.Entries.Count >= MaxCollectiblesPerBatch)
				{
					net.SendToPeer(peerId, batch.ToNetMessage(), reliable: true);
					batch.Entries.Clear();
				}
			}

			if (batch.Entries.Count > 0)
				net.SendToPeer(peerId, batch.ToNetMessage(), reliable: true);

			Patches.RosterEnemySyncPatches.SendCollectedBlackBoxesToPeer(peerId);
			Patches.InteractionTriggerPatch.SendCompletedIllusionsToPeer(peerId);
		}

		public void OnLocalItemDropped(CollectibleObject spawnedCollectible, string itemId, Vector3 position)
		{
			if (spawnedCollectible == null || this.IsApplyingNetworkSpawn)
				return;

			NetworkManager net = this._subscribedNetworkManager;
			if (net == null || !net.IsConnected)
				return;

			DynamicEntityNetId existingTag = spawnedCollectible.gameObject.GetComponent<DynamicEntityNetId>();
			if (existingTag != null && int.TryParse(existingTag.Id, out int existingId) && existingId >= 1000000)
				return;

			int dropId = this._nextDropId++;
			this._collectiblesByNetId[dropId] = spawnedCollectible;

			DynamicEntityNetId tag = existingTag ?? spawnedCollectible.gameObject.AddComponent<DynamicEntityNetId>();
			tag.Id = dropId.ToString();

			if (net.IsHost)
			{
				bool isBlessed = !string.IsNullOrEmpty(itemId) && itemId.EndsWith("_Blessed", StringComparison.Ordinal);
				string baseId = isBlessed ? itemId.Substring(0, itemId.Length - "_Blessed".Length) : itemId;
				this._hostSpawnEntries[dropId] = new CollectibleSpawnEntry
				{
					NetId = dropId,
					ItemId = baseId ?? string.Empty,
					UniqueSubId = string.Empty,
					PosX = position.x,
					PosY = position.y,
					PosZ = position.z,
					Flags = CollectibleSpawnFlags.UseDropPrefab | (isBlessed ? CollectibleSpawnFlags.IsBlessed : CollectibleSpawnFlags.None)
				};
			}

			CollectibleSpawnMessage msg = new CollectibleSpawnMessage
			{
				ItemId = itemId,
				PosX = position.x,
				PosY = position.y,
				PosZ = position.z,
				NetId = dropId
			};

			if (net.IsHost)
				net.Broadcast(msg.ToNetMessage());
			else
				net.SendToHost(msg.ToNetMessage());
		}

		private static bool IsPersistentPoolManagedItem(CollectibleObject collectible)
		{
			string id = collectible?.Data?.Id;
			if (string.IsNullOrEmpty(id))
				return false;

			return id == "WaterproofLocker" ||
				id == "Beacon" ||
				id == "Extractor" ||
				id.StartsWith("BloodGates_", StringComparison.Ordinal);
		}

		public void OnItemCollectedNatively(CollectibleObject collectible)
		{
			if (collectible == null || !collectible.IsCollected)
				return;

			// Placed persistent pool items (no drop NetId >= 1000000) are synced by their dedicated
			// patches; dropped items (e.g. a dropped WaterproofLocker from backpack) have NetId >= 1000000
			// and must sync normally as collectibles.
			if (IsPersistentPoolManagedItem(collectible))
			{
				DynamicEntityNetId dropTag = collectible.GetComponent<DynamicEntityNetId>();
				if (dropTag == null || !int.TryParse(dropTag.Id, out int dropNetId) || dropNetId < 1000000)
					return;
			}

			NetworkManager net = this._subscribedNetworkManager;
			if (net == null || !net.IsConnected)
				return;

			int netId = 0;
			DynamicEntityNetId tag = collectible.GetComponent<DynamicEntityNetId>();
			if (tag != null && int.TryParse(tag.Id, out int parsedId) && parsedId > 0)
			{
				netId = parsedId;
				if (!this._collectiblesByNetId.Remove(netId))
					return;
				this._hostSpawnEntries.Remove(netId);
			}
			else if (!collectible.selfSpawn && string.IsNullOrEmpty(collectible.selfSpawnDataId))
			{
				return;
			}

			DiveStateSyncMessage msg = new DiveStateSyncMessage
			{
				Action = DiveStateAction.DestroyCollectible,
				IntArg1 = netId,
				StringArg = collectible.Data != null ? collectible.Data.Id : string.Empty,
				PosX = collectible.transform.position.x,
				PosY = collectible.transform.position.y
			};

			if (net.IsHost)
				net.Broadcast(msg.ToNetMessage());
			else
				net.SendToHost(msg.ToNetMessage());
		}

		private void OnMessageReceived(int peerId, NetMessage message)
		{
			if (this._subscribedNetworkManager == null)
				return;

			if (!this._inDivingScene && !Singleton<DivingOrchestrator>.HasInstance())
				return;

			switch (message.Type)
			{
				case MessageType.FlareSync:
					HandleFlare(peerId, message);
					return;

				case MessageType.ObstacleSync:
					Patches.SharedObstacleSyncPatch.HandleMessage(peerId, message);
					return;

				case MessageType.IdolPowerSync:
					Patches.SharedIdolPowersPatch.HandleMessage(peerId, message);
					return;

				case MessageType.FlashlightSync:
					Patches.SyncFlashlightPatch.HandleMessage(peerId, message);
					return;

				case MessageType.ScooterSync:
					Patches.SyncScooterPatch.HandleMessage(peerId, message);
					return;

				case MessageType.BeaconSync:
					Patches.SyncBeaconPatch.HandleMessage(peerId, message);
					return;

				case MessageType.ExtractorSync:
					Patches.SyncExtractorPatch.HandleMessage(peerId, message);
					return;

				case MessageType.BloodGateSync:
					Patches.SyncBloodGatesPatch.HandleMessage(peerId, message);
					return;

				case MessageType.LockerSync:
					Patches.SyncWaterproofLockerPatch.HandleMessage(peerId, message);
					return;

				case MessageType.DiveStateSync:
					HandleDiveState(peerId, message);
					return;

				case MessageType.CollectibleSpawn:
					HandleCollectibleSpawn(peerId, message);
					return;

				case MessageType.CollectibleSpawnBatch:
					if (!this._subscribedNetworkManager.IsHost)
						HandleCollectibleSpawnBatch(CollectibleSpawnBatchMessage.FromPayload(message.Payload));
					return;

				case MessageType.WorldSyncRequest:
					if (this._subscribedNetworkManager.IsHost)
						this.SendAllCollectiblesToPeer(peerId);
					return;
			}
		}

		private void HandleFlare(int peerId, NetMessage message)
		{
			FlareSyncMessage msg = FlareSyncMessage.FromPayload(message.Payload);

			if (this._subscribedNetworkManager.IsHost)
			{
				msg.SourcePeerId = peerId;
				Patches.SyncFlaresPatch.HandleRemoteFlare(msg);
				this._subscribedNetworkManager.Broadcast(msg.ToNetMessage(), peerId);
			}
			else
			{
				Patches.SyncFlaresPatch.HandleRemoteFlare(msg);
			}
		}

		private void HandleDiveState(int peerId, NetMessage message)
		{
			DiveStateSyncMessage msg = DiveStateSyncMessage.FromPayload(message.Payload);

			if (msg.Action == DiveStateAction.DestroyCollectible)
			{
				if (msg.IntArg1 > 0)
					this.DespawnByNetId(msg.IntArg1);
				else
					this.DespawnSceneCollectibleNear(new Vector2(msg.PosX, msg.PosY), msg.StringArg);
			}
			else if (msg.Action == DiveStateAction.CollectBlackBox)
			{
				Patches.RosterEnemySyncPatches.HandleRemoteBlackBoxCollected(new Vector2(msg.PosX, msg.PosY), msg.StringArg);
			}
			else if (msg.Action == DiveStateAction.IllusionCompleted)
			{
				Patches.InteractionTriggerPatch.HandleRemoteIllusionCompleted(msg.IntArg1);
			}

			if (this._subscribedNetworkManager.IsHost)
				this._subscribedNetworkManager.Broadcast(message, peerId);
		}

		private void HandleCollectibleSpawnBatch(CollectibleSpawnBatchMessage msg)
		{
			CollectibleManager manager = Singleton<DivingOrchestrator>.Instance?.CollectibleManager;
			if (manager == null || msg == null)
				return;

			this.IsApplyingNetworkSpawn = true;
			try
			{
				for (int i = 0; i < msg.Entries.Count; i++)
				{
					CollectibleSpawnEntry entry = msg.Entries[i];
					if (this._collectiblesByNetId.TryGetValue(entry.NetId, out CollectibleObject existing) && existing != null)
						continue;

					Vector3 pos = new Vector3(entry.PosX, entry.PosY, entry.PosZ);
					bool useDrop = (entry.Flags & CollectibleSpawnFlags.UseDropPrefab) != 0;
					bool isBlessed = (entry.Flags & CollectibleSpawnFlags.IsBlessed) != 0;
					bool isUnique = (entry.Flags & CollectibleSpawnFlags.IsUnique) != 0;
					bool keenEyed = (entry.Flags & CollectibleSpawnFlags.KeenEyed) != 0;

					CollectibleObject spawned = null;
					if (isUnique)
					{
						spawned = SpawnUniqueOnClient(entry.ItemId, entry.UniqueSubId, pos);
					}
					else if (isBlessed)
					{
						spawned = manager.SpawnBlessedCollectible(entry.ItemId, pos, useDrop, null, keenEyed);
					}
					else
					{
						spawned = manager.SpawnCollectible(entry.ItemId, pos, useDrop, null, keenEyed, false);
					}

					if (spawned != null)
					{
						this._collectiblesByNetId[entry.NetId] = spawned;
						DynamicEntityNetId tag = spawned.gameObject.GetComponent<DynamicEntityNetId>()
							?? spawned.gameObject.AddComponent<DynamicEntityNetId>();
						tag.Id = entry.NetId.ToString();
					}
				}
			}
			catch (Exception ex)
			{
				this._log.LogWarning($"[Client] CollectibleSpawnBatch error: {ex.Message}");
			}
			finally
			{
				this.IsApplyingNetworkSpawn = false;
			}
		}

		private static CollectibleObject SpawnUniqueOnClient(string uniqueId, string uniqueSubId, Vector3 pos)
		{
			CollectibleData clonedData = Singleton<GameDatabase>.Instance?.GetClonedData<CollectibleData>(uniqueId);
			if (clonedData == null)
				return null;

			if (!string.IsNullOrEmpty(uniqueSubId))
				clonedData.uniqueIdForNonUniqueItems = uniqueSubId;

			GameObject prefab = Resources.Load<GameObject>("Prefabs/Collectibles/Collectible_" + clonedData.GetPrefabId());
			if (prefab == null)
				return null;

			GameObject go = Instantiate(prefab);
			GameObject parent = GameObject.Find("Collectibles parent");
			if (parent != null)
				go.transform.SetParent(parent.transform);
			go.transform.position = pos;

			CollectibleObject obj = go.GetComponentInChildren<CollectibleObject>(true);
			if (obj != null)
			{
				obj.IsUnique = true;
				obj.SetData(clonedData, false);
			}
			return obj;
		}

		private void HandleCollectibleSpawn(int peerId, NetMessage message)
		{
			CollectibleSpawnMessage msg = CollectibleSpawnMessage.FromPayload(message.Payload);

			this.IsApplyingNetworkSpawn = true;

			try
			{
				CollectibleManager manager = Singleton<DivingOrchestrator>.Instance?.CollectibleManager;

				if (manager != null)
				{
					Vector3 spawnPos = new Vector3(msg.PosX, msg.PosY, msg.PosZ);
					CollectibleObject spawned;

					if (!string.IsNullOrEmpty(msg.ItemId) && msg.ItemId.EndsWith("_Blessed", StringComparison.Ordinal))
					{
						string baseId = msg.ItemId.Substring(0, msg.ItemId.Length - "_Blessed".Length);
						spawned = manager.SpawnBlessedCollectible(baseId, spawnPos, true, null, false);
					}
					else
					{
						spawned = manager.SpawnCollectible(msg.ItemId, spawnPos, true, null, false);
					}

					if (spawned != null)
					{
						this._collectiblesByNetId[msg.NetId] = spawned;

						DynamicEntityNetId tag = spawned.gameObject.GetComponent<DynamicEntityNetId>()
							?? spawned.gameObject.AddComponent<DynamicEntityNetId>();

						tag.Id = msg.NetId.ToString();
					}
				}
			}
			catch { }
			finally
			{
				this.IsApplyingNetworkSpawn = false;
			}

			if (this._subscribedNetworkManager.IsHost)
				this._subscribedNetworkManager.Broadcast(message, peerId);
		}

		private void DespawnByNetId(int netId)
		{
			this._hostSpawnEntries.Remove(netId);
			if (!this._collectiblesByNetId.TryGetValue(netId, out CollectibleObject target) || target == null)
				return;

			this._collectiblesByNetId.Remove(netId);

			try
			{
				Singleton<DivingInteractionManager>.Instance?.RemoveInteractable(target);
				target.DisableCollection();
				Destroy(target.gameObject);
			}
			catch { }
		}

		private static readonly System.Reflection.FieldInfo CollectibleCollectedField =
			AccessTools.Field(typeof(CollectibleObject), "_collected");

		private void DespawnSceneCollectibleNear(Vector2 pos, string itemId)
		{
			CollectibleObject bestActive = null;
			float bestActiveSqr = 2.25f;
			CollectibleObject bestInactive = null;
			float bestInactiveSqr = 2.25f;

			foreach (CollectibleObject obj in FindObjectsByType<CollectibleObject>(FindObjectsInactive.Include, FindObjectsSortMode.None))
			{
				if (obj == null || obj.IsCollected) continue;
				if (!string.IsNullOrEmpty(itemId))
				{
					string objId = obj.Data != null ? obj.Data.Id : obj.selfSpawnDataId;
					if (!string.IsNullOrEmpty(objId) && !string.Equals(objId, itemId, StringComparison.Ordinal))
						continue;
				}

				float sqr = ((Vector2)obj.transform.position - pos).sqrMagnitude;
				if (obj.gameObject.activeInHierarchy)
				{
					if (sqr < bestActiveSqr)
					{
						bestActiveSqr = sqr;
						bestActive = obj;
					}
				}
				else if (sqr < bestInactiveSqr)
				{
					bestInactiveSqr = sqr;
					bestInactive = obj;
				}
			}

			CollectibleObject best = bestActive != null ? bestActive : bestInactive;
			if (best != null)
			{
				try
				{
					Singleton<DivingInteractionManager>.Instance?.RemoveInteractable(best);
					best.DisableCollection();
				}
				catch
				{
					CollectibleCollectedField?.SetValue(best, true);
				}
			}
		}

		private void OnDestroy()
		{
			SceneManager.sceneLoaded -= this.OnSceneLoaded;
			if (this._subscribedNetworkManager != null)
				this._subscribedNetworkManager.MessageReceived -= this.OnMessageReceived;

			if (Instance == this)
				Instance = null;
		}
	}

	[HarmonyPatch(typeof(CollectibleSpawnerGroup), nameof(CollectibleSpawnerGroup.Initialize))]
	internal static class CollectibleSpawnerGroup_Initialize_CoopPatch
	{
		private static bool Prefix()
		{
			NetworkManager net = NetworkManager.Instance;
			return net == null || !net.IsConnected || net.IsHost;
		}
	}

	[HarmonyPatch(typeof(CollectibleSpawner), nameof(CollectibleSpawner.SpawnCollectible))]
	internal static class CollectibleSpawner_SpawnCollectible_CoopPatch
	{
		private static bool Prefix()
		{
			NetworkManager net = NetworkManager.Instance;
			return net == null || !net.IsConnected || net.IsHost;
		}
	}

	[HarmonyPatch(typeof(UniqueCollectibleSpawner), nameof(UniqueCollectibleSpawner.Initialize))]
	internal static class UniqueCollectibleSpawner_Initialize_CoopPatch
	{
		private static bool Prefix()
		{
			NetworkManager net = NetworkManager.Instance;
			return net == null || !net.IsConnected || net.IsHost;
		}
	}

	[HarmonyPatch(typeof(UniqueCollectibleSpawner), nameof(UniqueCollectibleSpawner.SpawnCollectible))]
	internal static class UniqueCollectibleSpawner_SpawnCollectible_CoopPatch
	{
		private static readonly System.Reflection.FieldInfo UniqueIdField = AccessTools.Field(typeof(UniqueCollectibleSpawner), "_uniqueId");
		private static readonly System.Reflection.FieldInfo UniqueSubIdField = AccessTools.Field(typeof(UniqueCollectibleSpawner), "_uniqueIdForNonUniqueItems");

		private static void Postfix(UniqueCollectibleSpawner __instance)
		{
			NetworkManager net = NetworkManager.Instance;
			if (net == null || !net.IsConnected || !net.IsHost || DiveLootSyncManager.Instance == null || DiveLootSyncManager.Instance.IsApplyingNetworkSpawn)
				return;

			GameObject parent = GameObject.Find("Collectibles parent");
			if (parent == null || parent.transform.childCount == 0)
				return;

			Transform lastChild = parent.transform.GetChild(parent.transform.childCount - 1);
			CollectibleObject obj = lastChild != null ? lastChild.GetComponentInChildren<CollectibleObject>(true) : null;
			if (obj == null)
				return;

			string uniqueId = UniqueIdField?.GetValue(__instance) as string ?? (obj.Data != null ? obj.Data.Id : string.Empty);
			string uniqueSubId = UniqueSubIdField?.GetValue(__instance) as string ?? string.Empty;

			DiveLootSyncManager.Instance.RegisterHostMapCollectible(
				obj,
				uniqueId,
				__instance.transform.position,
				useDropPrefab: false,
				isBlessed: false,
				isUnique: true,
				keenEyed: false,
				uniqueSubId: uniqueSubId);
		}
	}

	[HarmonyPatch(typeof(DivingOrchestrator), "SceneLoadedAndInitialized")]
	internal static class DivingOrchestrator_LootInit_Patch
	{
		private static void Prefix()
		{
			NetworkManager net = NetworkManager.Instance;
			if (net != null && net.IsConnected && net.IsHost)
				DiveLootSyncManager.Instance?.OnHostDivingInitialized();
		}
	}

	[HarmonyPatch(typeof(CollectibleManager), nameof(CollectibleManager.SpawnCollectible), new Type[] { typeof(string), typeof(Vector3), typeof(bool), typeof(Floating), typeof(bool), typeof(bool) })]
	internal static class CollectibleManager_SpawnCollectible_Patch
	{
		private static void Postfix(CollectibleObject __result, string id, Vector3 position, bool useDropPrefab, bool keenEyed)
		{
			if (__result == null || DiveLootSyncManager.Instance == null || DiveLootSyncManager.Instance.IsApplyingNetworkSpawn)
				return;

			if (useDropPrefab)
			{
				DiveLootSyncManager.Instance.OnLocalItemDropped(__result, id, position);
			}
			else if (NetworkManager.Instance != null && NetworkManager.Instance.IsConnected && NetworkManager.Instance.IsHost)
			{
				DiveLootSyncManager.Instance.RegisterHostMapCollectible(
					__result,
					id,
					position,
					useDropPrefab: false,
					isBlessed: false,
					isUnique: false,
					keenEyed: keenEyed);
			}
		}
	}

	[HarmonyPatch(typeof(CollectibleManager), nameof(CollectibleManager.SpawnBlessedCollectible))]
	internal static class CollectibleManager_SpawnBlessedCollectible_Patch
	{
		private static void Postfix(CollectibleObject __result, string id, Vector3 position, bool useDropPrefab, bool keenEyed)
		{
			if (__result == null || DiveLootSyncManager.Instance == null || DiveLootSyncManager.Instance.IsApplyingNetworkSpawn)
				return;

			DynamicEntityNetId existingTag = __result.GetComponent<DynamicEntityNetId>();
			if (existingTag != null && int.TryParse(existingTag.Id, out int existingId) && existingId > 0)
				return;

			if (useDropPrefab)
			{
				string syncedId = __result.Data != null && !string.IsNullOrEmpty(__result.Data.Id)
					? __result.Data.Id
					: id + "_Blessed";
				DiveLootSyncManager.Instance.OnLocalItemDropped(__result, syncedId, position);
			}
			else if (NetworkManager.Instance != null && NetworkManager.Instance.IsConnected && NetworkManager.Instance.IsHost)
			{
				DiveLootSyncManager.Instance.RegisterHostMapCollectible(
					__result,
					id,
					position,
					useDropPrefab: false,
					isBlessed: true,
					isUnique: false,
					keenEyed: keenEyed);
			}
		}
	}

	[HarmonyPatch(typeof(CollectibleObject), nameof(CollectibleObject.TryCollectItem))]
	internal static class CollectibleObject_TryCollectItem_Patch
	{
		private static void Postfix(CollectibleObject __instance)
		{
			if (__instance != null && __instance.IsCollected)
				DiveLootSyncManager.Instance?.OnItemCollectedNatively(__instance);
		}
	}

	[HarmonyPatch(typeof(CollectibleObject))]
	internal static class CollectibleObject_LocalPlayerOnlyTriggers_Patch
	{
		[HarmonyPatch("OnTriggerEnter2D")]
		[HarmonyPrefix]
		private static bool OnTriggerEnter2D_Prefix(Collider2D collision)
		{
			if (collision == null || !Singleton<PlayerController>.HasInstance() || Singleton<PlayerController>.Instance == null)
				return false;
			return collision.GetComponentInParent<PlayerController>() == Singleton<PlayerController>.Instance;
		}

		[HarmonyPatch("OnTriggerStay2D")]
		[HarmonyPrefix]
		private static bool OnTriggerStay2D_Prefix(Collider2D collision)
		{
			if (collision == null || !Singleton<PlayerController>.HasInstance() || Singleton<PlayerController>.Instance == null)
				return false;
			return collision.GetComponentInParent<PlayerController>() == Singleton<PlayerController>.Instance;
		}

		[HarmonyPatch("OnTriggerExit2D")]
		[HarmonyPrefix]
		private static bool OnTriggerExit2D_Prefix(Collider2D other)
		{
			if (other == null || !Singleton<PlayerController>.HasInstance() || Singleton<PlayerController>.Instance == null)
				return false;
			return other.GetComponentInParent<PlayerController>() == Singleton<PlayerController>.Instance;
		}
	}
}