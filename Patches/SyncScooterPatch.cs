using System;
using System.Reflection;
using DiveOrDieCoop.Diving;
using DiveOrDieCoop.Networking;
using DiveOrDieCoop.Networking.Protocol;
using HarmonyLib;
using UnityEngine;

namespace DiveOrDieCoop.Patches
{
	[HarmonyPatch]
	public static class SyncScooterPatch
	{
		private static string _currentEquippedScooter = string.Empty;
		private static bool _isLocalScooterActive;
		private static int _localDistParticles;
		private static int _localPassiveParticles;

		[HarmonyPatch(typeof(UsableItem_UnderwaterScooter), "SelectInternal")]
		[HarmonyPostfix]
		private static void Select_Postfix(UsableItem_UnderwaterScooter __instance)
		{
			_currentEquippedScooter = __instance.IsScooterEldritch ? "EldritchScooter" : "Scooter_v1";
			_isLocalScooterActive = false;
			SendScooterState(_currentEquippedScooter, false, _localDistParticles, _localPassiveParticles);
		}

		[HarmonyPatch(typeof(UsableItem_UnderwaterScooter), "DeselectInternal")]
		[HarmonyPostfix]
		private static void Deselect_Postfix()
		{
			_currentEquippedScooter = string.Empty;
			_isLocalScooterActive = false;
			_localDistParticles = 0;
			_localPassiveParticles = 0;
			SendScooterState(string.Empty, false, 0, 0);
		}

		[HarmonyPatch(typeof(UsableItem_UnderwaterScooter), "UseInternal")]
		[HarmonyPostfix]
		private static void Use_Postfix(UsableItem_UnderwaterScooter __instance)
		{
			bool isActive = (bool)(AccessTools.Field(typeof(UsableItem_UnderwaterScooter), "_isScooterActive")?.GetValue(__instance) ?? false);
			_isLocalScooterActive = isActive;
			SendScooterState(_currentEquippedScooter, isActive, _localDistParticles, _localPassiveParticles);
		}

		[HarmonyPatch(typeof(UsableItem_UnderwaterScooter), nameof(UsableItem_UnderwaterScooter.DisableScooter))]
		[HarmonyPostfix]
		private static void DisableScooter_Postfix()
		{
			_isLocalScooterActive = false;
			_localDistParticles = 0;
			_localPassiveParticles = 0;
			SendScooterState(_currentEquippedScooter, false, 0, 0);
		}

		[HarmonyPatch(typeof(PlayerController), nameof(PlayerController.SetScooterParticles))]
		[HarmonyPostfix]
		private static void PlayerController_SetScooterParticles_Postfix(int particleCount)
		{
			if (_localDistParticles == particleCount)
				return;

			_localDistParticles = particleCount;
			SendScooterState(_currentEquippedScooter, _isLocalScooterActive || particleCount > 0, _localDistParticles, _localPassiveParticles);
		}

		[HarmonyPatch(typeof(PlayerController), nameof(PlayerController.SetPassiveScooterParticles))]
		[HarmonyPostfix]
		private static void PlayerController_SetPassiveScooterParticles_Postfix(int particleCount)
		{
			if (_localPassiveParticles == particleCount)
				return;

			_localPassiveParticles = particleCount;
			SendScooterState(_currentEquippedScooter, _isLocalScooterActive || particleCount > 0, _localDistParticles, _localPassiveParticles);
		}

		private static void SendScooterState(string attachmentId, bool isActive, int distParticles, int passiveParticles)
		{
			NetworkManager net = NetworkManager.Instance;
			if (net == null || !net.IsConnected)
				return;

			DiveStateSyncMessage msg = new DiveStateSyncMessage
			{
				StringArg = attachmentId ?? string.Empty,
				IntArg1 = isActive ? 1 : 0,
				IntArg2 = net.IsHost ? PeerInfo.HostPeerId : net.LocalPeerId,
				PosX = distParticles,
				PosY = passiveParticles
			};

			if (net.IsHost)
				net.Broadcast(msg.ToNetMessage(MessageType.ScooterSync));
			else
				net.SendToHost(msg.ToNetMessage(MessageType.ScooterSync));
		}

		public static void HandleMessage(int peerId, NetMessage message)
		{
			DiveStateSyncMessage msg = DiveStateSyncMessage.FromPayload(message.Payload);
			int distParticles = Mathf.RoundToInt(msg.PosX);
			int passiveParticles = Mathf.RoundToInt(msg.PosY);

			if (NetworkManager.Instance.IsHost)
			{
				msg.IntArg2 = peerId;
				SetRemoteScooter(peerId, msg.StringArg, msg.IntArg1 == 1, distParticles, passiveParticles);
				NetworkManager.Instance.Broadcast(msg.ToNetMessage(MessageType.ScooterSync), peerId);
			}
			else
			{
				SetRemoteScooter(msg.IntArg2, msg.StringArg, msg.IntArg1 == 1, distParticles, passiveParticles);
			}
		}

		public static void SetRemoteScooter(int peerId, string attachmentId, bool isActive = false, int distParticles = 0, int passiveParticles = 0)
		{
			RemoteDiverController remote = DiveSyncManager.Instance?.GetRemoteDiver(peerId);
			if (remote == null)
				return;

			if (isActive && distParticles == 0 && passiveParticles == 0)
			{
				distParticles = 15;
				passiveParticles = 10;
			}

			remote.SetScooterParticles(isActive ? distParticles : 0, isActive ? passiveParticles : 0);

			try
			{
				Type skeletonType = Type.GetType("Spine.Unity.SkeletonAnimation, spine-unity") ?? Type.GetType("Spine.Unity.SkeletonAnimation, Assembly-CSharp");
				Component skeletonAnim = remote.GetComponentInChildren(skeletonType, true);

				if (skeletonAnim == null)
					return;

				PropertyInfo skelProp = skeletonAnim.GetType().GetProperty("Skeleton");
				object skel = skelProp?.GetValue(skeletonAnim);

				if (skel == null)
					return;

				MethodInfo setAtt = skel.GetType().GetMethod("SetAttachment", new Type[] { typeof(string), typeof(string) });
				setAtt?.Invoke(skel, new object[] { "EldritchScooter", string.IsNullOrEmpty(attachmentId) ? null : attachmentId });
			}
			catch { }
		}
	}
}