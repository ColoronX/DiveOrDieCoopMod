using System.Collections.Generic;
using System.Text;
using ED.Diving;
using UnityEngine;

namespace DiveOrDieCoop.Diving
{
	public sealed class EntityNetIdTag : MonoBehaviour
	{
		public int NetId;
		public ulong SceneKeyHash;
		public string PrefabPath = string.Empty;
		public bool IsScenePlaced;
	}

	public static class EntityNetId
	{
		private static readonly Dictionary<int, Entity> _entitiesByNetId = new Dictionary<int, Entity>();
		private static readonly Dictionary<int, int> _instanceToNetId = new Dictionary<int, int>();
		private static readonly Dictionary<ulong, Entity> _sceneEntitiesByKey = new Dictionary<ulong, Entity>();
		private static readonly Stack<Transform> _pathStack = new Stack<Transform>(16);
		private static readonly StringBuilder _pathBuilder = new StringBuilder(128);
		private static int _nextNetId = 1;

		public static IReadOnlyDictionary<int, Entity> AllEntities => _entitiesByNetId;

		public static void Clear()
		{
			_entitiesByNetId.Clear();
			_instanceToNetId.Clear();
			_sceneEntitiesByKey.Clear();
			_nextNetId = 1;
		}

		public static int AllocateNetId()
		{
			return _nextNetId++;
		}

		public static ulong RegisterSceneEntity(Entity entity)
		{
			if (entity == null)
				return 0UL;

			EntityNetIdTag existingTag = entity.GetComponent<EntityNetIdTag>();
			if (existingTag != null && existingTag.SceneKeyHash != 0UL)
			{
				_sceneEntitiesByKey[existingTag.SceneKeyHash] = entity;
				return existingTag.SceneKeyHash;
			}

			ulong key = ComputeSceneEntityKey(entity);
			while (key == 0UL || (_sceneEntitiesByKey.TryGetValue(key, out Entity existing) && existing != null && existing != entity))
			{
				key++;
			}

			_sceneEntitiesByKey[key] = entity;

			EntityNetIdTag tag = existingTag ?? entity.gameObject.AddComponent<EntityNetIdTag>();
			tag.SceneKeyHash = key;
			tag.IsScenePlaced = true;
			return key;
		}

		public static Entity ResolveSceneEntity(ulong sceneKeyHash)
		{
			if (sceneKeyHash == 0UL)
				return null;

			if (_sceneEntitiesByKey.TryGetValue(sceneKeyHash, out Entity entity))
			{
				if (entity != null)
					return entity;

				_sceneEntitiesByKey.Remove(sceneKeyHash);
			}

			return null;
		}

		public static void Register(int netId, Entity entity, ulong sceneKeyHash = 0UL, string prefabPath = null)
		{
			if (netId <= 0 || entity == null)
				return;

			int instanceId = entity.GetInstanceID();
			if (_instanceToNetId.TryGetValue(instanceId, out int oldNetId) && oldNetId != netId)
			{
				_entitiesByNetId.Remove(oldNetId);
			}

			_entitiesByNetId[netId] = entity;
			_instanceToNetId[instanceId] = netId;

			EntityNetIdTag tag = entity.GetComponent<EntityNetIdTag>() ?? entity.gameObject.AddComponent<EntityNetIdTag>();
			tag.NetId = netId;
			if (sceneKeyHash != 0UL)
				tag.SceneKeyHash = sceneKeyHash;
			if (!string.IsNullOrEmpty(prefabPath))
				tag.PrefabPath = prefabPath;
		}

		public static void Register(int netId, Transform target)
		{
			if (target == null)
				return;

			Entity entity = target.GetComponent<Entity>() ?? target.GetComponentInParent<Entity>();
			if (entity != null)
				Register(netId, entity);
		}

		public static void Unregister(Entity entity)
		{
			if (entity == null)
				return;

			int instanceId = entity.GetInstanceID();
			if (_instanceToNetId.TryGetValue(instanceId, out int netId))
			{
				_instanceToNetId.Remove(instanceId);
				if (_entitiesByNetId.TryGetValue(netId, out Entity mapped) && (mapped == null || mapped == entity))
					_entitiesByNetId.Remove(netId);
			}

			EntityNetIdTag tag = entity.GetComponent<EntityNetIdTag>();
			if (tag != null)
			{
				if (tag.NetId > 0 && _entitiesByNetId.TryGetValue(tag.NetId, out Entity byTag) && (byTag == null || byTag == entity))
					_entitiesByNetId.Remove(tag.NetId);
				if (tag.SceneKeyHash != 0UL && _sceneEntitiesByKey.TryGetValue(tag.SceneKeyHash, out Entity byKey) && (byKey == null || byKey == entity))
					_sceneEntitiesByKey.Remove(tag.SceneKeyHash);
			}
		}

		public static void Unregister(Transform target)
		{
			if (target == null)
				return;

			Entity entity = target.GetComponent<Entity>() ?? target.GetComponentInParent<Entity>();
			if (entity != null)
				Unregister(entity);
		}

		public static void Unregister(int netId)
		{
			if (_entitiesByNetId.TryGetValue(netId, out Entity entity))
			{
				_entitiesByNetId.Remove(netId);
				if (entity != null)
					_instanceToNetId.Remove(entity.GetInstanceID());
			}
		}

		public static int GetNetId(Entity entity)
		{
			if (entity == null)
				return 0;

			EntityNetIdTag tag = entity.GetComponent<EntityNetIdTag>();
			if (tag != null && tag.NetId > 0)
				return tag.NetId;

			return _instanceToNetId.TryGetValue(entity.GetInstanceID(), out int netId) ? netId : 0;
		}

		public static int GetNetId(Transform target)
		{
			if (target == null)
				return 0;

			EntityNetIdTag tag = target.GetComponent<EntityNetIdTag>() ?? target.GetComponentInParent<EntityNetIdTag>();
			if (tag != null && tag.NetId > 0)
				return tag.NetId;

			Entity entity = target.GetComponent<Entity>() ?? target.GetComponentInParent<Entity>();
			return GetNetId(entity);
		}

		public static Entity ResolveEntity(int netId)
		{
			if (netId <= 0)
				return null;

			if (_entitiesByNetId.TryGetValue(netId, out Entity entity))
			{
				if (entity != null)
					return entity;

				_entitiesByNetId.Remove(netId);
			}

			return null;
		}

		public static Transform Resolve(int netId)
		{
			Entity entity = ResolveEntity(netId);
			return entity != null ? entity.transform : null;
		}

		public static int InitializeSceneRegistry(bool suppressClientAI = false)
		{
			int count = 0;
			foreach (Entity entity in Object.FindObjectsByType<Entity>(FindObjectsInactive.Include, FindObjectsSortMode.None))
			{
				if (entity == null || entity.CompareTag("Player") || entity.IsDestructible)
					continue;

				if (entity.gameObject.name.EndsWith("(Clone)", System.StringComparison.Ordinal))
					continue;

				RegisterSceneEntity(entity);
				count++;

				if (suppressClientAI)
				{
					RemoteEntityController remote = entity.GetComponent<RemoteEntityController>()
						?? entity.gameObject.AddComponent<RemoteEntityController>();
					if (remote.NetId <= 0)
						remote.Initialize(0);
					else
						remote.EnforceClientSimulationSuppressed();
				}
			}
			return count;
		}

		public static ulong ComputeSceneEntityKey(Entity entity)
		{
			if (entity == null)
				return 0UL;

			_pathStack.Clear();
			Transform cursor = entity.transform;
			while (cursor != null)
			{
				_pathStack.Push(cursor);
				cursor = cursor.parent;
			}

			_pathBuilder.Length = 0;
			_pathBuilder.Append(entity.gameObject.scene.name);
			_pathBuilder.Append('|');
			_pathBuilder.Append(entity.EntityDataId ?? string.Empty);

			while (_pathStack.Count > 0)
			{
				Transform t = _pathStack.Pop();
				_pathBuilder.Append('/');
				_pathBuilder.Append(t.name);
				_pathBuilder.Append('#');
				_pathBuilder.Append(t.GetSiblingIndex());
			}

			// 64-bit FNV-1a hash (position-invariant: scene + EntityDataId + hierarchy/sibling path is unique)
			const ulong fnvOffset = 14695981039346656037UL;
			const ulong fnvPrime = 1099511628211UL;
			ulong hash = fnvOffset;
			for (int i = 0; i < _pathBuilder.Length; i++)
			{
				hash ^= _pathBuilder[i];
				hash *= fnvPrime;
			}

			return hash == 0UL ? 1UL : hash;
		}
	}
}