using System;
using System.Collections.Generic;
using System.Text;
using DiveOrDieCoop.Networking;
using DiveOrDieCoop.Networking.Protocol;
using ED.Basics;
using ED.Diving;
using HarmonyLib;
using UnityEngine;
using UnityEngine.SceneManagement;

namespace DiveOrDieCoop.Patches
{
	internal sealed class ObstacleNetIdTag : MonoBehaviour
	{
		public string Key;
	}

	[HarmonyPatch]
	public static class SharedObstacleSyncPatch
	{
		private enum ObstacleKind
		{
			Any = 0,
			Destructible = 1,
			Vine = 2,
			WebCoral = 3,
			SimpleDestructible = 4
		}

		public static bool IsApplyingNetworkBreak;

		private static readonly HashSet<int> BrokenInstanceIds = new HashSet<int>();
		private static readonly Stack<Transform> PathStack = new Stack<Transform>(16);
		private static readonly StringBuilder PathBuilder = new StringBuilder(128);

		static SharedObstacleSyncPatch()
		{
			SceneManager.sceneLoaded += (scene, mode) =>
			{
				if (mode == LoadSceneMode.Single)
					BrokenInstanceIds.Clear();

				if (scene.name == "_Diving" || mode == LoadSceneMode.Additive)
					FreezeSceneObstacleKeys();
			};
		}

		private static void FreezeSceneObstacleKeys()
		{
			FreezeKeysFor(UnityEngine.Object.FindObjectsByType<VineDamageProcessor>(FindObjectsInactive.Include, FindObjectsSortMode.None));
			FreezeKeysFor(UnityEngine.Object.FindObjectsByType<DestructibleDamageProcessor>(FindObjectsInactive.Include, FindObjectsSortMode.None));
			FreezeKeysFor(UnityEngine.Object.FindObjectsByType<SimpleDestructibleDamageProcessor>(FindObjectsInactive.Include, FindObjectsSortMode.None));
			FreezeKeysFor(UnityEngine.Object.FindObjectsByType<ProtoWebCoral>(FindObjectsInactive.Include, FindObjectsSortMode.None));
		}

		private static void FreezeKeysFor<T>(T[] components) where T : Component
		{
			if (components == null)
				return;

			for (int i = 0; i < components.Length; i++)
			{
				T c = components[i];
				if (c == null) continue;

				ObstacleNetIdTag tag = c.GetComponent<ObstacleNetIdTag>();
				if (tag == null)
				{
					tag = c.gameObject.AddComponent<ObstacleNetIdTag>();
					tag.Key = ComputeObstacleKeyRaw(c);
				}
			}
		}

		[HarmonyPatch(typeof(DestructibleDamageProcessor), nameof(DestructibleDamageProcessor.Die))]
		[HarmonyPostfix]
		private static void Destructible_Die_Postfix(DestructibleDamageProcessor __instance)
		{
			if (__instance == null)
				return;

			bool firstBreak = BrokenInstanceIds.Add(__instance.GetInstanceID());
			if (!firstBreak || IsApplyingNetworkBreak)
				return;

			BroadcastBreak(ObstacleKind.Destructible, __instance);
		}

		[HarmonyPatch(typeof(VineDamageProcessor), nameof(VineDamageProcessor.Die))]
		[HarmonyPostfix]
		private static void Vine_Die_Postfix(VineDamageProcessor __instance)
		{
			if (__instance == null)
				return;

			bool firstBreak = BrokenInstanceIds.Add(__instance.GetInstanceID());
			if (!firstBreak || IsApplyingNetworkBreak)
				return;

			BroadcastBreak(ObstacleKind.Vine, __instance);
		}

		[HarmonyPatch(typeof(SimpleDestructibleDamageProcessor), nameof(SimpleDestructibleDamageProcessor.Die))]
		[HarmonyPostfix]
		private static void SimpleDestructible_Die_Postfix(SimpleDestructibleDamageProcessor __instance)
		{
			if (__instance == null)
				return;

			bool firstBreak = BrokenInstanceIds.Add(__instance.GetInstanceID());
			if (!firstBreak || IsApplyingNetworkBreak)
				return;

			BroadcastBreak(ObstacleKind.SimpleDestructible, __instance);
		}

		[HarmonyPatch(typeof(ProtoWebCoral), "Die")]
		[HarmonyPostfix]
		private static void WebCoral_Die_Postfix(ProtoWebCoral __instance)
		{
			if (__instance == null)
				return;

			bool firstBreak = BrokenInstanceIds.Add(__instance.GetInstanceID());
			if (!firstBreak || IsApplyingNetworkBreak)
				return;

			BroadcastBreak(ObstacleKind.WebCoral, __instance);
		}

		private static void BroadcastBreak(ObstacleKind kind, Component target)
		{
			NetworkManager net = NetworkManager.Instance;
			if (net == null || !net.IsConnected || target == null)
				return;

			Vector3 pos = target.transform.position;
			DiveStateSyncMessage msg = new DiveStateSyncMessage
			{
				IntArg1 = (int)kind,
				StringArg = GetOrComputeObstacleKey(target),
				PosX = pos.x,
				PosY = pos.y
			};

			if (net.IsHost)
				net.Broadcast(msg.ToNetMessage(MessageType.ObstacleSync));
			else
				net.SendToHost(msg.ToNetMessage(MessageType.ObstacleSync));
		}

		public static void HandleMessage(int peerId, NetMessage message)
		{
			DiveStateSyncMessage msg = DiveStateSyncMessage.FromPayload(message.Payload);
			ApplyRemoteBreak((ObstacleKind)msg.IntArg1, msg.StringArg, msg.PosX, msg.PosY);

			if (NetworkManager.Instance != null && NetworkManager.Instance.IsHost)
				NetworkManager.Instance.Broadcast(message, peerId);
		}

		public static void ApplyRemoteBreak(float x, float y)
		{
			ApplyRemoteBreak(ObstacleKind.Any, string.Empty, x, y);
		}

		private static void ApplyRemoteBreak(ObstacleKind kind, string obstacleKey, float x, float y)
		{
			Vector2 breakPos = new Vector2(x, y);
			const float maxRadiusSqr = 2.5f * 2.5f;
			IsApplyingNetworkBreak = true;

			try
			{
				if (kind == ObstacleKind.Destructible || kind == ObstacleKind.Any)
				{
					DestructibleDamageProcessor target = FindMatchingObstacle(
						UnityEngine.Object.FindObjectsByType<DestructibleDamageProcessor>(FindObjectsInactive.Include, FindObjectsSortMode.None),
						obstacleKey,
						breakPos,
						maxRadiusSqr);
					if (target != null)
					{
						BrokenInstanceIds.Add(target.GetInstanceID());
						target.Die(new DamageSource("SyncedBreak"));
						if (kind != ObstacleKind.Any) return;
					}
				}

				if (kind == ObstacleKind.Vine || kind == ObstacleKind.Any)
				{
					VineDamageProcessor target = FindMatchingObstacle(
						UnityEngine.Object.FindObjectsByType<VineDamageProcessor>(FindObjectsInactive.Include, FindObjectsSortMode.None),
						obstacleKey,
						breakPos,
						maxRadiusSqr);
					if (target != null)
					{
						BrokenInstanceIds.Add(target.GetInstanceID());
						target.Die(new DamageSource("SyncedBreak"));
						if (kind != ObstacleKind.Any) return;
					}
				}

				if (kind == ObstacleKind.SimpleDestructible || kind == ObstacleKind.Any)
				{
					SimpleDestructibleDamageProcessor target = FindMatchingObstacle(
						UnityEngine.Object.FindObjectsByType<SimpleDestructibleDamageProcessor>(FindObjectsInactive.Include, FindObjectsSortMode.None),
						obstacleKey,
						breakPos,
						maxRadiusSqr);
					if (target != null)
					{
						BrokenInstanceIds.Add(target.GetInstanceID());
						target.Die(new DamageSource("SyncedBreak"));
						if (kind != ObstacleKind.Any) return;
					}
				}

				if (kind == ObstacleKind.WebCoral || kind == ObstacleKind.Any)
				{
					ProtoWebCoral target = FindMatchingObstacle(
						UnityEngine.Object.FindObjectsByType<ProtoWebCoral>(FindObjectsInactive.Include, FindObjectsSortMode.None),
						obstacleKey,
						breakPos,
						maxRadiusSqr);
					if (target != null)
					{
						BrokenInstanceIds.Add(target.GetInstanceID());
						target.Die(new DamageSource("SyncedBreak"));
					}
				}
			}
			catch { }
			finally
			{
				IsApplyingNetworkBreak = false;
			}
		}

		private static T FindMatchingObstacle<T>(T[] candidates, string obstacleKey, Vector2 pos, float maxRadiusSqr) where T : Component
		{
			if (candidates == null || candidates.Length == 0)
				return null;

			bool hasKey = !string.IsNullOrEmpty(obstacleKey);
			T bestByPos = null;
			float bestSqr = maxRadiusSqr;

			for (int i = 0; i < candidates.Length; i++)
			{
				T c = candidates[i];
				if (c == null || BrokenInstanceIds.Contains(c.GetInstanceID()))
					continue;

				if (hasKey && string.Equals(GetOrComputeObstacleKey(c), obstacleKey, StringComparison.Ordinal))
					return c;

				float sqr = ((Vector2)c.transform.position - pos).sqrMagnitude;
				if (sqr < bestSqr)
				{
					bestSqr = sqr;
					bestByPos = c;
				}
			}

			return bestByPos;
		}

		private static string GetOrComputeObstacleKey(Component c)
		{
			if (c == null)
				return string.Empty;

			ObstacleNetIdTag tag = c.GetComponent<ObstacleNetIdTag>();
			if (tag != null && !string.IsNullOrEmpty(tag.Key))
				return tag.Key;

			return ComputeObstacleKeyRaw(c);
		}

		private static string ComputeObstacleKeyRaw(Component c)
		{
			if (c == null)
				return string.Empty;

			PathStack.Clear();
			Transform cursor = c.transform;
			while (cursor != null)
			{
				PathStack.Push(cursor);
				cursor = cursor.parent;
			}

			PathBuilder.Length = 0;
			PathBuilder.Append(c.gameObject.scene.name);
			while (PathStack.Count > 0)
			{
				Transform t = PathStack.Pop();
				PathBuilder.Append('/');
				PathBuilder.Append(t.name);
				PathBuilder.Append('#');
				PathBuilder.Append(t.GetSiblingIndex());
			}
			Vector3 pos = c.transform.position;
			PathBuilder.Append('@');
			PathBuilder.Append(Mathf.RoundToInt(pos.x * 10f));
			PathBuilder.Append(',');
			PathBuilder.Append(Mathf.RoundToInt(pos.y * 10f));
			return PathBuilder.ToString();
		}
	}

	[HarmonyPatch(typeof(ProtoTentacleHurtBox), "OnTriggerEnter2D")]
	internal static class ProtoTentacleHurtBox_OnTriggerEnter2D_Patch
	{
		private static bool Prefix(Collider2D collision)
		{
			if (collision == null)
				return false;

			if (collision.name.StartsWith("DiveOrDieCoop.RemoteDiver") ||
				collision.GetComponentInParent<PlayerController>() == null)
				return false;

			return true;
		}
	}
}