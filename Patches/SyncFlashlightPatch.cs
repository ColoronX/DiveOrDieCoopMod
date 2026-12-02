using System;
using System.Collections.Generic;
using System.Reflection;
using DiveOrDieCoop.Diving;
using DiveOrDieCoop.Networking;
using DiveOrDieCoop.Networking.Protocol;
using DRS.Patterns;
using HarmonyLib;
using UnityEngine;
using UnityEngine.SceneManagement;

namespace DiveOrDieCoop.Patches
{
	[HarmonyPatch]
	public static class SyncFlashlightPatch
	{
		private static readonly FieldInfo FlashlightField = AccessTools.Field(typeof(PlayerController), "_flashlight");
		private static readonly FieldInfo FlashlightVisionField = AccessTools.Field(typeof(PlayerController), "_flashlightVision");
		private static readonly FieldInfo FlashlightOnField = AccessTools.Field(typeof(PlayerController), "_flashlightOn");

		private static readonly Dictionary<int, bool> RemoteFlashlightStates = new Dictionary<int, bool>();
		private static bool? _lastLocalFlashlightState;
		private static int[] _cachedFlashlightLightIndices;

		static SyncFlashlightPatch()
		{
			SceneManager.sceneLoaded += (scene, mode) =>
			{
				if (mode == LoadSceneMode.Single)
				{
					_lastLocalFlashlightState = null;
					_cachedFlashlightLightIndices = null;
					RemoteFlashlightStates.Clear();
				}
			};
		}

		[HarmonyPatch(typeof(PlayerController), "Update")]
		[HarmonyPostfix]
		private static void PlayerController_Update_Postfix(PlayerController __instance)
		{
			if (__instance == null || !__instance.initialized)
				return;

			NetworkManager net = NetworkManager.Instance;
			if (net == null || !net.IsConnected)
				return;

			bool curState = __instance.IsFlashlightOn();

			if (_lastLocalFlashlightState.HasValue && curState == _lastLocalFlashlightState.Value)
				return;

			_lastLocalFlashlightState = curState;

			DiveStateSyncMessage msg = new DiveStateSyncMessage
			{
				IntArg1 = curState ? 1 : 0,
				IntArg2 = net.IsHost ? PeerInfo.HostPeerId : net.LocalPeerId
			};

			if (net.IsHost)
				net.Broadcast(msg.ToNetMessage(MessageType.FlashlightSync));
			else
				net.SendToHost(msg.ToNetMessage(MessageType.FlashlightSync));
		}

		public static void HandleMessage(int peerId, NetMessage message)
		{
			DiveStateSyncMessage msg = DiveStateSyncMessage.FromPayload(message.Payload);

			if (NetworkManager.Instance.IsHost)
			{
				msg.IntArg2 = peerId;
				SetRemoteFlashlightState(peerId, msg.IntArg1 == 1);
				NetworkManager.Instance.Broadcast(msg.ToNetMessage(MessageType.FlashlightSync), peerId);
			}
			else
			{
				SetRemoteFlashlightState(msg.IntArg2, msg.IntArg1 == 1);
			}
		}

		public static void ApplyCachedFlashlightState(int peerId)
		{
			if (RemoteFlashlightStates.TryGetValue(peerId, out bool isOn))
				SetRemoteFlashlightState(peerId, isOn);
		}

		public static void SetRemoteFlashlightState(int peerId, bool isOn)
		{
			RemoteFlashlightStates[peerId] = isOn;

			RemoteDiverController remote = DiveSyncManager.Instance?.GetRemoteDiver(peerId);
			if (remote == null)
				return;

			// Ensure the Lantern bone isn't hidden at ScaleX=0 if local viewer diver had no flashlight
			if (isOn)
			{
				try
				{
					Type skeletonType = Type.GetType("Spine.Unity.SkeletonAnimation, spine-unity") ?? Type.GetType("Spine.Unity.SkeletonAnimation, Assembly-CSharp");
					Component skelAnim = skeletonType != null ? remote.GetComponentInChildren(skeletonType, true) : null;
					object skel = skelAnim?.GetType().GetProperty("Skeleton")?.GetValue(skelAnim);
					object lanternBone = skel?.GetType().GetMethod("FindBone", new[] { typeof(string) })?.Invoke(skel, new object[] { "Lantern" });
					lanternBone?.GetType().GetProperty("ScaleX")?.SetValue(lanternBone, 1f);
				}
				catch { }
			}

			int[] indices = GetFlashlightLightIndices();
			if (indices != null && indices.Length > 0)
			{
				List<Behaviour> remoteLights = CollectLight2DComponents(remote.gameObject);
				for (int i = 0; i < indices.Length; i++)
				{
					int idx = indices[i];
					if (idx >= 0 && idx < remoteLights.Count && remoteLights[idx] != null)
						remoteLights[idx].enabled = isOn;
				}
				return;
			}

			// Fallback if local PlayerController template isn't available: never disable Oxygen or Vision lights
			foreach (Behaviour behaviour in remote.GetComponentsInChildren<Behaviour>(true))
			{
				if (behaviour == null || behaviour.GetType().Name != "Light2D")
					continue;

				if (behaviour.GetComponent<PlayerVisionLightCollisionRaycaster>() != null ||
					behaviour.gameObject.name.IndexOf("Oxygen", StringComparison.OrdinalIgnoreCase) >= 0 ||
					behaviour.gameObject.name.IndexOf("Vision", StringComparison.OrdinalIgnoreCase) >= 0)
					continue;

				behaviour.enabled = isOn;
			}
		}

		private static int[] GetFlashlightLightIndices()
		{
			if (_cachedFlashlightLightIndices != null)
				return _cachedFlashlightLightIndices;

			PlayerController local = Singleton<PlayerController>.HasInstance() ? Singleton<PlayerController>.Instance : null;
			if (local == null)
				return null;

			List<Behaviour> allLights = CollectLight2DComponents(local.gameObject);
			Behaviour fl = FlashlightField?.GetValue(local) as Behaviour;
			Behaviour flVis = FlashlightVisionField?.GetValue(local) as Behaviour;
			Behaviour flOn = FlashlightOnField?.GetValue(local) as Behaviour;

			List<int> found = new List<int>(3);
			if (fl != null)
			{
				int idx = allLights.IndexOf(fl);
				if (idx >= 0) found.Add(idx);
			}
			if (flVis != null)
			{
				int idx = allLights.IndexOf(flVis);
				if (idx >= 0) found.Add(idx);
			}
			if (flOn != null)
			{
				int idx = allLights.IndexOf(flOn);
				if (idx >= 0) found.Add(idx);
			}

			if (found.Count > 0)
				_cachedFlashlightLightIndices = found.ToArray();

			return _cachedFlashlightLightIndices;
		}

		private static List<Behaviour> CollectLight2DComponents(GameObject root)
		{
			List<Behaviour> result = new List<Behaviour>(8);
			foreach (Behaviour b in root.GetComponentsInChildren<Behaviour>(true))
			{
				if (b != null && b.GetType().Name == "Light2D")
					result.Add(b);
			}
			return result;
		}
	}
}