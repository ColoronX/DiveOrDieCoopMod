using System;
using System.Collections.Generic;
using BepInEx.Logging;
using DiveOrDieCoop.Networking;
using DiveOrDieCoop.Networking.Protocol;
using DRS.Patterns;
using ED.Diving;
using UnityEngine;
using UnityEngine.SceneManagement;

namespace DiveOrDieCoop.Diving
{
	public sealed class WorldSyncManager : MonoBehaviour
	{
		private sealed class HostTrackedEntity
		{
			public int NetId;
			public Entity Entity;
			public AIEntityController AI;
			public Transform SyncTransform;
			public Rigidbody2D RigidBody;
			public ulong SceneKeyHash;
			public string PrefabPath;
			public Vector2 LastSamplePos;
			public float LastSampleTime;
			public Vector2 ComputedVelocity;
			public bool IsFoamed;
			public bool IsDead;
			public string Anim0 = string.Empty;
			public bool Anim0Loop = true;
			public string Anim1 = string.Empty;
			public bool Anim1Loop;
		}

		private struct PeerLastSent
		{
			public Vector2 Pos;
			public float RotZ;
			public float GfxScaleY;
			public int Health;
			public EntitySyncFlags Flags;
			public float SentTime;
		}

		public static WorldSyncManager Instance { get; private set; }

		public const float SnapshotIntervalSeconds = 1f / 25f; // 25 Hz
		public const float InterpolationBackTimeSeconds = 0.075f; // 75 ms jitter buffer
		public const float InterestRadius = 45f;
		private const float InterestRadiusSqr = InterestRadius * InterestRadius;
		private const float AnimInterestRadiusSqr = (InterestRadius + 10f) * (InterestRadius + 10f);
		private const float HeartbeatIntervalSeconds = 1.0f;
		private const int MaxSnapshotEntriesPerPacket = 20;
		private const int MaxSpawnEntriesPerPacket = 32;

		public bool IsApplyingNetworkSpawn { get; set; }
		public string PendingSpawnPrefabPath { get; set; }

		public float ClientRenderTime =>
			this._clientClockInitialized
				? (Time.unscaledTime + this._clientServerTimeOffset) - InterpolationBackTimeSeconds
				: 0f;

		private ManualLogSource _log;
		private NetworkManager _subscribedNetworkManager;
		private bool _inDivingScene;
		private float _diveStartTime;
		private float _snapshotTimer;
		private uint _syncSequence;

		// Client adaptive clock
		private bool _clientClockInitialized;
		private float _clientServerTimeOffset;
		private float _lastSyncRequestTime;
		private bool _clientReceivedInitialSync;
		private bool _clientLoggedFirstSnapshot;

		// Host state
		private readonly Dictionary<int, HostTrackedEntity> _hostEntities = new Dictionary<int, HostTrackedEntity>();
		private readonly List<int> _pendingHostSpawns = new List<int>();
		private readonly Dictionary<int, Dictionary<int, PeerLastSent>> _peerLastSent = new Dictionary<int, Dictionary<int, PeerLastSent>>();
		private readonly List<EntitySyncEntry> _batchBuffer = new List<EntitySyncEntry>(MaxSnapshotEntriesPerPacket);
		private readonly List<int> _pruneBuffer = new List<int>(16);

		// Client state
		private readonly Dictionary<string, GameObject> _prefabCache = new Dictionary<string, GameObject>();
		private readonly Dictionary<ulong, EntitySpawnEntry> _pendingSceneSpawns = new Dictionary<ulong, EntitySpawnEntry>();
		private readonly List<Entity> _unboundClientClones = new List<Entity>();
		private float _pendingSceneSpawnServerTime;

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
			this._log = BepInEx.Logging.Logger.CreateLogSource(PluginInfo.NAME + ".WorldSync");
			SceneManager.sceneLoaded += this.OnSceneLoaded;
		}

		private void OnSceneLoaded(Scene scene, LoadSceneMode mode)
		{
			bool hasDivingOrchestrator = scene.name == "_Diving" || FindAnyObjectByType<DivingOrchestrator>() != null;
			bool isClient = NetworkManager.Instance != null && NetworkManager.Instance.IsConnected && !NetworkManager.Instance.IsHost;

			if (mode == LoadSceneMode.Single && hasDivingOrchestrator)
			{
				this.ResetDiveState(true);
				int registered = EntityNetId.InitializeSceneRegistry(isClient);
				if (Plugin.VerboseEnemySyncLogs)
					this._log.LogInfo($"Entered diving scene '{scene.name}' (sceneEntities={registered}, isClient={isClient}).");
				return;
			}

			if (mode == LoadSceneMode.Additive && (this._inDivingScene || hasDivingOrchestrator))
			{
				if (!this._inDivingScene)
					this.ResetDiveState(true);

				EntityNetId.InitializeSceneRegistry(isClient);
				this.TryResolvePendingSceneSpawns();
				return;
			}

			if (mode == LoadSceneMode.Single && !hasDivingOrchestrator)
			{
				this.ResetDiveState(false);
			}
		}

		private void ResetDiveState(bool enteringDive)
		{
			this._inDivingScene = enteringDive;
			this._diveStartTime = Time.unscaledTime;
			this._snapshotTimer = 0f;
			this._syncSequence = 0;
			this._clientClockInitialized = false;
			this._clientServerTimeOffset = 0f;
			this._lastSyncRequestTime = -10f;
			this._clientReceivedInitialSync = false;
			this._clientLoggedFirstSnapshot = false;

			EntityNetId.Clear();
			this._hostEntities.Clear();
			this._pendingHostSpawns.Clear();
			this._peerLastSent.Clear();
			this._pendingSceneSpawns.Clear();
			this._unboundClientClones.Clear();
			this.IsApplyingNetworkSpawn = false;
			this.PendingSpawnPrefabPath = null;
		}

		private void Update()
		{
			NetworkManager net = NetworkManager.Instance;
			if (net != null && !ReferenceEquals(net, this._subscribedNetworkManager))
			{
				if (this._subscribedNetworkManager != null)
				{
					this._subscribedNetworkManager.MessageReceived -= this.OnMessageReceived;
					this._subscribedNetworkManager.PeerDisconnected -= this.OnPeerDisconnected;
				}

				this._subscribedNetworkManager = net;
				this._subscribedNetworkManager.MessageReceived += this.OnMessageReceived;
				this._subscribedNetworkManager.PeerDisconnected += this.OnPeerDisconnected;
			}

			if (!this._inDivingScene &&
				Singleton<DivingOrchestrator>.HasInstance() &&
				Singleton<DivingOrchestrator>.Instance != null)
			{
				bool isClient = net != null && net.IsConnected && !net.IsHost;
				this.ResetDiveState(true);
				int registered = EntityNetId.InitializeSceneRegistry(isClient);
				if (Plugin.VerboseEnemySyncLogs)
					this._log.LogInfo($"Detected active DivingOrchestrator in Update (sceneEntities={registered}, isClient={isClient}).");
			}

			if (!this._inDivingScene || net == null || !net.IsConnected)
				return;

			if (net.IsHost)
			{
				this.FlushPendingHostSpawns(net);

				this._snapshotTimer += Time.unscaledDeltaTime;
				if (this._snapshotTimer >= SnapshotIntervalSeconds)
				{
					this._snapshotTimer %= SnapshotIntervalSeconds;
					this.BroadcastHostSnapshots(net);
				}
			}
			else
			{
				if (this._pendingSceneSpawns.Count > 0)
					this.TryResolvePendingSceneSpawns();

				if (!this._clientReceivedInitialSync &&
					Singleton<DivingOrchestrator>.HasInstance() &&
					Singleton<DivingOrchestrator>.Instance.IsPlayerInitialized &&
					Time.unscaledTime - this._lastSyncRequestTime >= 1.5f)
				{
					this.RequestWorldSync();
				}
			}
		}

		public void OnHostDivingInitialized()
		{
			NetworkManager net = this._subscribedNetworkManager;
			if (net == null || !net.IsConnected || !net.IsHost)
				return;

			this._pendingHostSpawns.Clear();
			if (Plugin.VerboseEnemySyncLogs)
				this._log.LogInfo($"[Host] Dive initialized with {this._hostEntities.Count} tracked entities; pushing full sync to {net.ConnectedPeers.Count} peer(s).");

			foreach (int peerId in net.ConnectedPeers.Keys)
				this.SendFullWorldToPeer(peerId);
		}

		public void RequestWorldSync()
		{
			NetworkManager net = this._subscribedNetworkManager;
			if (net == null || !net.IsConnected || net.IsHost)
				return;

			this._lastSyncRequestTime = Time.unscaledTime;
			net.SendToHost(new WorldSyncRequestMessage().ToNetMessage(), reliable: true);
		}

		public void OnLocalEntityRegistered(Entity entity)
		{
			if (entity == null || entity.CompareTag("Player") || entity.IsDestructible)
				return;

			NetworkManager net = this._subscribedNetworkManager;
			if (net == null || !net.IsConnected)
				return;

			if (!net.IsHost)
			{
				if (!this.IsApplyingNetworkSpawn)
				{
					bool isClientClone = entity.gameObject.name.EndsWith("(Clone)", StringComparison.Ordinal);
					if (isClientClone)
					{
						// Deduplicate local blessed replacements (e.g. EntityBlessedReplacement)
						// if Host already spawned & bound this exact entity at the same spot.
						if (HasBoundClientEntityAt(entity.gameObject.name, entity.transform.position, 1.5f))
						{
							Singleton<DivingOrchestrator>.Instance?.EntityManager?.RemoveEntity(entity);
							Destroy(entity.gameObject);
							if (Plugin.VerboseEnemySyncLogs)
								this._log.LogInfo($"[Client] Removed duplicate local clone '{entity.gameObject.name}' at ({entity.transform.position.x:F1},{entity.transform.position.y:F1}).");
							return;
						}

						RemoteEntityController cloneRemote = entity.GetComponent<RemoteEntityController>()
							?? entity.gameObject.AddComponent<RemoteEntityController>();
						if (cloneRemote.NetId <= 0)
							cloneRemote.Initialize(0);

						this._unboundClientClones.Add(entity);
						return;
					}

					// Immediately suppress local AI/physics on any client-side scene entity
					// so it never wanders before Host binds its NetId.
					RemoteEntityController remote = entity.GetComponent<RemoteEntityController>()
						?? entity.gameObject.AddComponent<RemoteEntityController>();
					if (remote.NetId <= 0)
						remote.Initialize(0);

					ulong key = EntityNetId.RegisterSceneEntity(entity);
					if (this._pendingSceneSpawns.TryGetValue(key, out EntitySpawnEntry pending))
					{
						this._pendingSceneSpawns.Remove(key);
						this.BindClientSceneEntity(entity, pending, this._pendingSceneSpawnServerTime);
					}
				}
				return;
			}

			if (EntityNetId.GetNetId(entity) > 0)
				return;

			int netId = EntityNetId.AllocateNetId();
			string prefabPath = this.PendingSpawnPrefabPath;
			ulong sceneKeyHash = 0UL;

			EntityNetIdTag existingTag = entity.GetComponent<EntityNetIdTag>();
			bool isClone = entity.gameObject.name.EndsWith("(Clone)", StringComparison.Ordinal);

			if (string.IsNullOrEmpty(prefabPath))
			{
				if (!isClone || (existingTag != null && existingTag.IsScenePlaced))
				{
					sceneKeyHash = EntityNetId.RegisterSceneEntity(entity);
				}
				else
				{
					string cleanName = entity.gameObject.name.Replace("(Clone)", string.Empty).Trim();
					if (cleanName.StartsWith("Entity_", StringComparison.Ordinal))
						prefabPath = "Prefabs/Entities/" + cleanName;
					else if (!string.IsNullOrEmpty(entity.EntityDataId))
						prefabPath = "Prefabs/Entities/Entity_" + entity.EntityDataId;
				}
			}

			EntityNetId.Register(netId, entity, sceneKeyHash, prefabPath);

			Transform syncTransform = entity.transform;
			Rigidbody2D rb = entity.GetComponent<Rigidbody2D>();

			RainChordMovement rainChord = entity.GetComponent<RainChordMovement>();
			if (rainChord != null)
			{
				RainChordBodyPart head = rainChord.GetBodyPart(0);
				if (head != null)
				{
					syncTransform = head.transform;
					if (head.Rigidbody != null)
						rb = head.Rigidbody;
				}
			}

			HostTrackedEntity tracked = new HostTrackedEntity
			{
				NetId = netId,
				Entity = entity,
				AI = entity.GetComponent<AIEntityController>(),
				SyncTransform = syncTransform,
				RigidBody = rb,
				SceneKeyHash = sceneKeyHash,
				PrefabPath = prefabPath ?? string.Empty,
				LastSamplePos = syncTransform.position,
				LastSampleTime = Time.unscaledTime
			};

			this._hostEntities[netId] = tracked;
			this._pendingHostSpawns.Add(netId);
		}

		public void OnLocalEntityUnregistered(Entity entity)
		{
			if (entity == null)
				return;

			int netId = EntityNetId.GetNetId(entity);
			EntityNetId.Unregister(entity);

			if (netId > 0)
			{
				this._hostEntities.Remove(netId);
				foreach (var peerMap in this._peerLastSent.Values)
					peerMap.Remove(netId);
			}
		}

		public void OnHostEntityDied(Entity entity, string damageSourceName)
		{
			if (entity == null)
				return;

			int netId = EntityNetId.GetNetId(entity);
			if (netId <= 0)
				return;

			if (this._hostEntities.TryGetValue(netId, out HostTrackedEntity tracked))
				tracked.IsDead = true;

			NetworkManager net = this._subscribedNetworkManager;
			if (net != null && net.IsConnected && net.IsHost)
			{
				net.Broadcast(new EntityDefeatedMessage
				{
					NetId = netId,
					DamageSourceName = damageSourceName ?? "SyncedDeath"
				}.ToNetMessage(), reliable: true);
			}
		}

		public void OnHostEntityFoamChanged(Entity entity, bool isFoamed)
		{
			if (entity == null)
				return;

			int netId = EntityNetId.GetNetId(entity);
			if (netId > 0 && this._hostEntities.TryGetValue(netId, out HostTrackedEntity tracked))
				tracked.IsFoamed = isFoamed;
		}

		public void BroadcastHostEntityAnim(
			Entity entity,
			EntityAnimAction action,
			int layer,
			string animName,
			bool loop,
			bool queueEmpty,
			float floatArg1 = 0f,
			float floatArg2 = 0f)
		{
			NetworkManager net = this._subscribedNetworkManager;
			if (net == null || !net.IsConnected || !net.IsHost || entity == null)
				return;

			int netId = EntityNetId.GetNetId(entity);
			if (netId <= 0)
				return;

			if (this._hostEntities.TryGetValue(netId, out HostTrackedEntity tracked))
			{
				if (action == EntityAnimAction.Play)
				{
					if (layer == 0)
					{
						tracked.Anim0 = animName ?? string.Empty;
						tracked.Anim0Loop = loop;
					}
					else if (layer == 1)
					{
						tracked.Anim1 = animName ?? string.Empty;
						tracked.Anim1Loop = loop;
					}
				}
				else if (action == EntityAnimAction.AddEmpty && layer == 1)
				{
					tracked.Anim1 = string.Empty;
					tracked.Anim1Loop = false;
				}
			}

			if (net.ConnectedPeers.Count == 0)
				return;

			NetMessage packet = new EntityAnimMessage
			{
				NetId = netId,
				Action = action,
				Layer = (byte)Mathf.Clamp(layer, 0, 255),
				Loop = loop,
				QueueEmpty = queueEmpty,
				FloatArg1 = floatArg1,
				FloatArg2 = floatArg2,
				AnimName = animName ?? string.Empty
			}.ToNetMessage();

			Vector2 entityPos = entity.transform.position;
			foreach (int peerId in net.ConnectedPeers.Keys)
			{
				if (IsWithinPeerInterest(peerId, entityPos, AnimInterestRadiusSqr))
					net.SendToPeer(peerId, packet, reliable: true);
			}
		}

		private void FlushPendingHostSpawns(NetworkManager net)
		{
			if (this._pendingHostSpawns.Count == 0)
				return;

			if (net.ConnectedPeers.Count == 0)
			{
				this._pendingHostSpawns.Clear();
				return;
			}

			float serverTime = Time.unscaledTime - this._diveStartTime;
			EntitySpawnBatchMessage batch = new EntitySpawnBatchMessage { ServerTime = serverTime };

			for (int i = 0; i < this._pendingHostSpawns.Count; i++)
			{
				int netId = this._pendingHostSpawns[i];
				if (!this._hostEntities.TryGetValue(netId, out HostTrackedEntity tracked) || tracked.Entity == null)
					continue;

				batch.Entries.Add(BuildSpawnEntry(tracked));
				if (batch.Entries.Count >= MaxSpawnEntriesPerPacket)
				{
					net.Broadcast(batch.ToNetMessage(), reliable: true);
					batch.Entries.Clear();
				}
			}

			if (batch.Entries.Count > 0)
				net.Broadcast(batch.ToNetMessage(), reliable: true);

			this._pendingHostSpawns.Clear();
		}

		private void SendFullWorldToPeer(int peerId)
		{
			NetworkManager net = this._subscribedNetworkManager;
			if (net == null || !net.IsHost)
				return;

			float serverTime = Time.unscaledTime - this._diveStartTime;
			EntitySpawnBatchMessage batch = new EntitySpawnBatchMessage { ServerTime = serverTime };

			this._pruneBuffer.Clear();
			foreach (var kvp in this._hostEntities)
			{
				HostTrackedEntity tracked = kvp.Value;
				if (tracked.Entity == null)
				{
					this._pruneBuffer.Add(kvp.Key);
					continue;
				}

				if (tracked.IsDead)
					continue;

				batch.Entries.Add(BuildSpawnEntry(tracked));
				if (batch.Entries.Count >= MaxSpawnEntriesPerPacket)
				{
					net.SendToPeer(peerId, batch.ToNetMessage(), reliable: true);
					batch.Entries.Clear();
				}
			}

			for (int i = 0; i < this._pruneBuffer.Count; i++)
				this._hostEntities.Remove(this._pruneBuffer[i]);

			if (batch.Entries.Count > 0)
				net.SendToPeer(peerId, batch.ToNetMessage(), reliable: true);

			if (Plugin.VerboseEnemySyncLogs)
				this._log.LogInfo($"[Host] Sent full world sync ({this._hostEntities.Count} tracked entities) to peer {peerId}.");
		}

		private void BroadcastHostSnapshots(NetworkManager net)
		{
			if (net.ConnectedPeers.Count == 0 || this._hostEntities.Count == 0)
				return;

			float now = Time.unscaledTime;
			float serverTime = now - this._diveStartTime;
			this._syncSequence++;

			// Update velocities once per tick
			this._pruneBuffer.Clear();
			foreach (var kvp in this._hostEntities)
			{
				HostTrackedEntity tracked = kvp.Value;
				if (tracked.Entity == null)
				{
					this._pruneBuffer.Add(kvp.Key);
					continue;
				}

				Transform syncT = tracked.SyncTransform != null ? tracked.SyncTransform : tracked.Entity.transform;
				Vector2 curPos = syncT.position;
				if (tracked.RigidBody != null && tracked.RigidBody.bodyType == RigidbodyType2D.Dynamic && tracked.Entity.gameObject.activeInHierarchy)
				{
					tracked.ComputedVelocity = tracked.RigidBody.linearVelocity;
				}
				else
				{
					float dt = now - tracked.LastSampleTime;
					tracked.ComputedVelocity = dt > 0.001f ? (curPos - tracked.LastSamplePos) / dt : Vector2.zero;
				}

				tracked.LastSamplePos = curPos;
				tracked.LastSampleTime = now;
			}

			for (int i = 0; i < this._pruneBuffer.Count; i++)
			{
				int deadId = this._pruneBuffer[i];
				this._hostEntities.Remove(deadId);
				EntityNetId.Unregister(deadId);
			}

			foreach (int peerId in net.ConnectedPeers.Keys)
			{
				if (!this._peerLastSent.TryGetValue(peerId, out Dictionary<int, PeerLastSent> lastSentMap))
				{
					lastSentMap = new Dictionary<int, PeerLastSent>();
					this._peerLastSent[peerId] = lastSentMap;
				}

				this._batchBuffer.Clear();

				foreach (var kvp in this._hostEntities)
				{
					HostTrackedEntity tracked = kvp.Value;
					if (tracked.Entity == null || tracked.IsDead)
						continue;

					Vector2 pos = tracked.LastSamplePos;
					if (!IsWithinPeerInterest(peerId, pos, InterestRadiusSqr))
						continue;

					EntitySyncEntry entry = BuildSyncEntry(tracked);

					bool shouldSend = true;
					if (lastSentMap.TryGetValue(tracked.NetId, out PeerLastSent prev))
					{
						bool posChanged = (pos - prev.Pos).sqrMagnitude > 0.0004f;
						bool moving = tracked.ComputedVelocity.sqrMagnitude > 0.01f;
						bool rotChanged = Mathf.Abs(Mathf.DeltaAngle(entry.RotZ, prev.RotZ)) > 0.5f;
						bool stateChanged = entry.Flags != prev.Flags ||
							entry.Health != prev.Health ||
							Mathf.Abs(entry.GfxScaleY - prev.GfxScaleY) > 0.01f;
						bool heartbeat = (serverTime - prev.SentTime) >= HeartbeatIntervalSeconds;

						shouldSend = posChanged || moving || rotChanged || stateChanged || heartbeat;
					}

					if (!shouldSend)
						continue;

					lastSentMap[tracked.NetId] = new PeerLastSent
					{
						Pos = pos,
						RotZ = entry.RotZ,
						GfxScaleY = entry.GfxScaleY,
						Health = entry.Health,
						Flags = entry.Flags,
						SentTime = serverTime
					};

					this._batchBuffer.Add(entry);
					if (this._batchBuffer.Count >= MaxSnapshotEntriesPerPacket)
					{
						SendSnapshotChunk(net, peerId, this._syncSequence, serverTime, this._batchBuffer);
						this._batchBuffer.Clear();
					}
				}

				if (this._batchBuffer.Count > 0)
				{
					SendSnapshotChunk(net, peerId, this._syncSequence, serverTime, this._batchBuffer);
					this._batchBuffer.Clear();
				}
			}
		}

		private static void SendSnapshotChunk(NetworkManager net, int peerId, uint sequence, float serverTime, List<EntitySyncEntry> entries)
		{
			EntitySyncBatchMessage batch = new EntitySyncBatchMessage
			{
				Sequence = sequence,
				ServerTime = serverTime
			};
			batch.Entries.AddRange(entries);
			net.SendToPeer(peerId, batch.ToNetMessage(), reliable: false);
		}

		private static EntitySyncEntry BuildSyncEntry(HostTrackedEntity tracked)
		{
			Entity entity = tracked.Entity;
			Transform t = tracked.SyncTransform != null ? tracked.SyncTransform : entity.transform;

			EntitySyncFlags flags = EntitySyncFlags.None;
			if (entity.gameObject.activeSelf) flags |= EntitySyncFlags.Active;
			if (tracked.IsFoamed) flags |= EntitySyncFlags.Foamed;
			if (tracked.IsDead) flags |= EntitySyncFlags.IsDead;

			int pacified = entity.Attributes.ContainsKey(EntityAttributeID.PACIFIED)
				? entity.GetAttributeValue(EntityAttributeID.PACIFIED)
				: 0;
			if (pacified > 0) flags |= EntitySyncFlags.Pacified;

			float gfxScaleY = 1f;
			if (entity.Graphics?.GraphicsObject != null)
			{
				gfxScaleY = entity.Graphics.GraphicsObject.transform.localScale.y;
				flags |= EntitySyncFlags.HasGraphicsScale;
			}

			int health = entity.Attributes.ContainsKey(EntityAttributeID.HEALTH)
				? entity.GetAttributeValue(EntityAttributeID.HEALTH)
				: EntitySyncEntry.NoHealthValue;

			float animSpeed = entity.Graphics != null ? entity.Graphics.AnimationSpeed : 1f;

			return new EntitySyncEntry
			{
				NetId = tracked.NetId,
				PosX = tracked.LastSamplePos.x,
				PosY = tracked.LastSamplePos.y,
				VelX = tracked.ComputedVelocity.x,
				VelY = tracked.ComputedVelocity.y,
				RotZ = t.eulerAngles.z,
				RootScaleX = t.localScale.x,
				RootScaleY = t.localScale.y,
				GfxScaleY = gfxScaleY,
				AnimSpeed = animSpeed,
				Health = health,
				Flags = flags
			};
		}

		private static EntitySpawnEntry BuildSpawnEntry(HostTrackedEntity tracked)
		{
			EntitySyncEntry snap = BuildSyncEntry(tracked);
			string anim0 = tracked.Anim0;
			string anim1 = tracked.Anim1;

			if (string.IsNullOrEmpty(anim0) && tracked.Entity.Graphics != null)
				anim0 = tracked.Entity.Graphics.GetAnimationName(0) ?? string.Empty;

			return new EntitySpawnEntry
			{
				NetId = tracked.NetId,
				SceneKeyHash = tracked.SceneKeyHash,
				PrefabPath = tracked.PrefabPath ?? string.Empty,
				EntityDataId = tracked.Entity.EntityDataId ?? string.Empty,
				PosX = snap.PosX,
				PosY = snap.PosY,
				RotZ = snap.RotZ,
				RootScaleX = snap.RootScaleX,
				RootScaleY = snap.RootScaleY,
				GfxScaleY = snap.GfxScaleY,
				Health = snap.Health,
				AnimSpeed = snap.AnimSpeed,
				Flags = snap.Flags,
				Anim0 = anim0,
				Anim0Loop = tracked.Anim0Loop,
				Anim1 = anim1,
				Anim1Loop = tracked.Anim1Loop
			};
		}

		private static bool IsWithinPeerInterest(int peerId, Vector2 entityPos, float radiusSqr)
		{
			bool isSpectating = DiveTransitionManager.Instance != null && DiveTransitionManager.Instance.IsPeerSpectating(peerId);
			RemoteDiverController ownRemote = DiveSyncManager.Instance?.GetRemoteDiver(peerId);

			if (!isSpectating && ownRemote != null && ownRemote.IsAlive)
				return ((Vector2)ownRemote.transform.position - entityPos).sqrMagnitude <= radiusSqr;

			// Peer is dead or surfaced (spectating): stream enemies near ANY living diver
			PlayerController localHost = Singleton<PlayerController>.HasInstance() ? Singleton<PlayerController>.Instance : null;
			if (localHost != null && !localHost.IsDead &&
				((Vector2)localHost.transform.position - entityPos).sqrMagnitude <= radiusSqr)
			{
				return true;
			}

			if (DiveSyncManager.Instance != null)
			{
				foreach (RemoteDiverController other in DiveSyncManager.Instance.GetAllRemoteDivers())
				{
					if (other == null || !other.IsAlive || other.PeerId == peerId)
						continue;

					if (((Vector2)other.transform.position - entityPos).sqrMagnitude <= radiusSqr)
						return true;
				}
			}

			return false;
		}

		private void OnMessageReceived(int peerId, NetMessage message)
		{
			NetworkManager net = this._subscribedNetworkManager;
			if (net == null || message == null || !this._inDivingScene)
				return;

			switch (message.Type)
			{
				case MessageType.WorldSyncRequest:
					if (net.IsHost)
						this.SendFullWorldToPeer(peerId);
					break;

				case MessageType.EntitySpawnBatch:
					if (!net.IsHost)
						this.HandleClientSpawnBatch(EntitySpawnBatchMessage.FromPayload(message.Payload));
					break;

				case MessageType.EntitySyncBatch:
					if (!net.IsHost)
						this.HandleClientSyncBatch(EntitySyncBatchMessage.FromPayload(message.Payload));
					break;

				case MessageType.EntityAnim:
					if (!net.IsHost)
						this.HandleClientAnim(EntityAnimMessage.FromPayload(message.Payload));
					break;

				case MessageType.EntityDefeated:
					if (!net.IsHost)
						this.HandleClientDefeated(EntityDefeatedMessage.FromPayload(message.Payload));
					break;
			}
		}

		private void UpdateClientClock(float serverTime)
		{
			float measuredOffset = serverTime - Time.unscaledTime;
			if (!this._clientClockInitialized || Mathf.Abs(measuredOffset - this._clientServerTimeOffset) > 0.5f)
			{
				this._clientServerTimeOffset = measuredOffset;
				this._clientClockInitialized = true;
			}
			else
			{
				this._clientServerTimeOffset = Mathf.Lerp(this._clientServerTimeOffset, measuredOffset, 0.08f);
			}
		}

		private void HandleClientSpawnBatch(EntitySpawnBatchMessage msg)
		{
			if (msg.Entries.Count > 0)
				this._clientReceivedInitialSync = true;

			this.UpdateClientClock(msg.ServerTime);

			int updated = 0;
			int bound = 0;
			int pending = 0;
			int spawned = 0;

			for (int i = 0; i < msg.Entries.Count; i++)
			{
				EntitySpawnEntry entry = msg.Entries[i];
				Entity existing = EntityNetId.ResolveEntity(entry.NetId);
				if (existing != null)
				{
					RemoteEntityController existingRemote = existing.GetComponent<RemoteEntityController>()
						?? existing.gameObject.AddComponent<RemoteEntityController>();
					if (existingRemote.NetId != entry.NetId)
						existingRemote.Initialize(entry.NetId);
					existingRemote.ApplySpawnState(msg.ServerTime, in entry);
					updated++;
					continue;
				}

				if (entry.SceneKeyHash != 0UL)
				{
					Entity sceneEntity = EntityNetId.ResolveSceneEntity(entry.SceneKeyHash);
					if (sceneEntity != null)
					{
						this.BindClientSceneEntity(sceneEntity, entry, msg.ServerTime);
						bound++;
					}
					else
					{
						this._pendingSceneSpawns[entry.SceneKeyHash] = entry;
						this._pendingSceneSpawnServerTime = msg.ServerTime;
						pending++;
					}
					continue;
				}

				this.SpawnClientPrefabEntity(entry, msg.ServerTime);
				spawned++;
			}

			if (Plugin.VerboseEnemySyncLogs && (msg.Entries.Count >= 5 || pending > 0))
				this._log.LogInfo($"[Client] Applied EntitySpawnBatch: total={msg.Entries.Count} (spawned={spawned}, bound={bound}, updated={updated}, pendingScene={pending}).");
		}

		private void TryResolvePendingSceneSpawns()
		{
			if (this._pendingSceneSpawns.Count == 0)
				return;

			List<KeyValuePair<Entity, EntitySpawnEntry>> toBind = null;
			foreach (var kvp in this._pendingSceneSpawns)
			{
				Entity sceneEntity = EntityNetId.ResolveSceneEntity(kvp.Key);
				if (sceneEntity == null)
					continue;

				if (toBind == null)
					toBind = new List<KeyValuePair<Entity, EntitySpawnEntry>>();
				toBind.Add(new KeyValuePair<Entity, EntitySpawnEntry>(sceneEntity, kvp.Value));
			}

			if (toBind != null)
			{
				for (int i = 0; i < toBind.Count; i++)
					this._pendingSceneSpawns.Remove(toBind[i].Value.SceneKeyHash);

				for (int i = 0; i < toBind.Count; i++)
				{
					if (toBind[i].Key != null)
						this.BindClientSceneEntity(toBind[i].Key, toBind[i].Value, this._pendingSceneSpawnServerTime);
				}
			}
		}

		private void BindClientSceneEntity(Entity entity, EntitySpawnEntry entry, float serverTime)
		{
			EntityNetId.Register(entry.NetId, entity, entry.SceneKeyHash, entry.PrefabPath);
			RemoteEntityController remote = entity.GetComponent<RemoteEntityController>()
				?? entity.gameObject.AddComponent<RemoteEntityController>();
			remote.Initialize(entry.NetId);
			remote.ApplySpawnState(serverTime, in entry);
		}

		private static bool HasBoundClientEntityAt(string cloneName, Vector2 pos, float maxDist)
		{
			float maxSqr = maxDist * maxDist;
			foreach (Entity existing in EntityNetId.AllEntities.Values)
			{
				if (existing == null) continue;
				if (!string.Equals(existing.gameObject.name, cloneName, StringComparison.Ordinal))
					continue;
				if (((Vector2)existing.transform.position - pos).sqrMagnitude <= maxSqr)
					return true;
			}
			return false;
		}

		private Entity TryClaimUnboundClientClone(string prefabName, Vector2 pos, float maxDist)
		{
			string expectedCloneName = prefabName + "(Clone)";
			float maxSqr = maxDist * maxDist;

			for (int i = this._unboundClientClones.Count - 1; i >= 0; i--)
			{
				Entity candidate = this._unboundClientClones[i];
				if (candidate == null)
				{
					this._unboundClientClones.RemoveAt(i);
					continue;
				}

				if (EntityNetId.GetNetId(candidate) > 0)
				{
					this._unboundClientClones.RemoveAt(i);
					continue;
				}

				if (string.Equals(candidate.gameObject.name, expectedCloneName, StringComparison.Ordinal) &&
					((Vector2)candidate.transform.position - pos).sqrMagnitude <= maxSqr)
				{
					this._unboundClientClones.RemoveAt(i);
					return candidate;
				}
			}

			return null;
		}

		private void SpawnClientPrefabEntity(EntitySpawnEntry entry, float serverTime)
		{
			if (string.IsNullOrEmpty(entry.PrefabPath))
				return;

			if (!this._prefabCache.TryGetValue(entry.PrefabPath, out GameObject prefab) || prefab == null)
			{
				prefab = Resources.Load<GameObject>(entry.PrefabPath);
				if (prefab == null && !string.IsNullOrEmpty(entry.EntityDataId))
					prefab = Resources.Load<GameObject>("Prefabs/Entities/Entity_" + entry.EntityDataId);

				if (prefab == null)
				{
					this._log.LogWarning($"[Client] Could not load enemy prefab '{entry.PrefabPath}'.");
					return;
				}

				this._prefabCache[entry.PrefabPath] = prefab;
			}

			// If Client's EntityBlessedReplacement already spawned this exact clone at this spot,
			// bind it to entry.NetId instead of creating a stacked duplicate.
			Entity unboundExisting = this.TryClaimUnboundClientClone(prefab.name, new Vector2(entry.PosX, entry.PosY), 1.5f);
			if (unboundExisting != null)
			{
				EntityNetId.Register(entry.NetId, unboundExisting, 0UL, entry.PrefabPath);
				RemoteEntityController existingRemote = unboundExisting.GetComponent<RemoteEntityController>()
					?? unboundExisting.gameObject.AddComponent<RemoteEntityController>();
				existingRemote.Initialize(entry.NetId);
				existingRemote.ApplySpawnState(serverTime, in entry);
				if (Plugin.VerboseEnemySyncLogs)
					this._log.LogInfo($"[Client] Bound existing local clone '{unboundExisting.name}' to NetId {entry.NetId}.");
				return;
			}

			this.IsApplyingNetworkSpawn = true;
			try
			{
				GameObject go = Instantiate(prefab, new Vector3(entry.PosX, entry.PosY, 0f), Quaternion.Euler(0f, 0f, entry.RotZ));
				Entity entity = go.GetComponent<Entity>();
				if (entity == null)
				{
					Destroy(go);
					return;
				}

				entity.Initialize();
				if (go.TryGetComponent<AIEntityController>(out AIEntityController ai))
					ai.Initialize(entity);

				Singleton<DivingOrchestrator>.Instance?.EntityManager?.AddEntity(entity);

				PlayerController localPlayer = Singleton<PlayerController>.HasInstance() ? Singleton<PlayerController>.Instance : null;
				if (localPlayer?.Entity != null && entity.TimeScale != null)
					entity.TimeScale.SetMaxValue(localPlayer.Entity.GetAttributeValue(EntityAttributeID.ENTITY_BASE_TIME_SCALE), true);

				EntityNetId.Register(entry.NetId, entity, 0UL, entry.PrefabPath);
				RemoteEntityController remote = go.AddComponent<RemoteEntityController>();
				remote.Initialize(entry.NetId);
				remote.ApplySpawnState(serverTime, in entry);
			}
			catch (Exception ex)
			{
				this._log.LogWarning($"[Client] Failed to spawn synced enemy '{entry.PrefabPath}': {ex.Message}");
			}
			finally
			{
				this.IsApplyingNetworkSpawn = false;
			}
		}

		private void HandleClientSyncBatch(EntitySyncBatchMessage msg)
		{
			if (!this._clientLoggedFirstSnapshot)
			{
				this._clientLoggedFirstSnapshot = true;
				if (Plugin.VerboseEnemySyncLogs)
					this._log.LogInfo($"[Client] Receiving EntitySyncBatch snapshots (first batch entries={msg.Entries.Count}, seq={msg.Sequence}).");
			}

			this.UpdateClientClock(msg.ServerTime);

			bool missingAny = false;
			for (int i = 0; i < msg.Entries.Count; i++)
			{
				EntitySyncEntry entry = msg.Entries[i];
				Entity entity = EntityNetId.ResolveEntity(entry.NetId);
				if (entity == null)
				{
					missingAny = true;
					continue;
				}

				RemoteEntityController remote = entity.GetComponent<RemoteEntityController>();
				if (remote != null)
					remote.PushSnapshot(msg.ServerTime, in entry);
			}

			if (missingAny && Time.unscaledTime - this._lastSyncRequestTime >= 2f)
				this.RequestWorldSync();
		}

		private void HandleClientAnim(EntityAnimMessage msg)
		{
			Entity entity = EntityNetId.ResolveEntity(msg.NetId);
			if (entity == null)
				return;

			RemoteEntityController remote = entity.GetComponent<RemoteEntityController>();
			remote?.ApplyAnim(msg);
		}

		private void HandleClientDefeated(EntityDefeatedMessage msg)
		{
			Entity entity = EntityNetId.ResolveEntity(msg.NetId);
			if (entity == null)
				return;

			RemoteEntityController remote = entity.GetComponent<RemoteEntityController>();
			if (remote != null)
				remote.TriggerNetworkDeath(msg.DamageSourceName);
		}

		private void OnPeerDisconnected(int peerId, string reason)
		{
			this._peerLastSent.Remove(peerId);
		}

		private void OnDestroy()
		{
			SceneManager.sceneLoaded -= this.OnSceneLoaded;
			if (this._subscribedNetworkManager != null)
			{
				this._subscribedNetworkManager.MessageReceived -= this.OnMessageReceived;
				this._subscribedNetworkManager.PeerDisconnected -= this.OnPeerDisconnected;
			}
			if (Instance == this)
				Instance = null;
		}
	}
}