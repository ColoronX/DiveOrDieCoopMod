using System;
using System.Collections;
using System.Collections.Generic;
using System.Reflection;
using DiveOrDieCoop.Diving;
using DiveOrDieCoop.Networking;
using DiveOrDieCoop.Networking.Protocol;
using DRS.Coroutines;
using DRS.Patterns;
using ED.Basics;
using ED.Diving;
using FMODUnity;
using HarmonyLib;
using UnityEngine;
using UnityEngine.SceneManagement;
using Attribute = ED.Basics.Attribute;

namespace DiveOrDieCoop.Patches
{
	internal sealed class VisualOnlyProjectile : MonoBehaviour
	{
	}

	[HarmonyPatch]
	public static class TeammateCombatFxPatches
	{
		// Projectile reflection caches
		private static readonly FieldInfo ProjDamageField = AccessTools.Field(typeof(Projectile), "_damage");
		private static readonly FieldInfo ProjRecoverableField = AccessTools.Field(typeof(Projectile), "_recoverable");
		private static readonly FieldInfo ProjEffectsField = AccessTools.Field(typeof(Projectile), "_effects");
		private static readonly FieldInfo ProjDestroyOnTriggerField = AccessTools.Field(typeof(Projectile), "_destroyOnTriggerContact");
		private static readonly FieldInfo ProjBubblesVfxField = AccessTools.Field(typeof(Projectile), "_bubblesVfx");

		// NeedleGun reflection caches
		private static readonly FieldInfo NeedleAmmoPrefabsField = AccessTools.Field(typeof(UsableItem_NeedleGun), "ammoPrefabs");
		private static readonly FieldInfo NeedleBloodDartField = AccessTools.Field(typeof(UsableItem_NeedleGun), "bloodDartPrefab");
		private static readonly FieldInfo NeedleSoundField = AccessTools.Field(typeof(UsableItem_NeedleGun), "playerNailgunSound");
		private static readonly FieldInfo NeedleShootTimescaleField = AccessTools.Field(typeof(UsableItem_NeedleGun), "_shootAnimationTimescale");

		// ElectricPulseGenerator reflection caches
		private static readonly FieldInfo PulseChargeField = AccessTools.Field(typeof(UsableItem_ElectricPulseGenerator), "_currentCharge");
		private static readonly FieldInfo PulseCostField = AccessTools.Field(typeof(UsableItem_ElectricPulseGenerator), "_consumedChargePerUse");
		private static readonly FieldInfo PulseRadiusField = AccessTools.Field(typeof(UsableItem_ElectricPulseGenerator), "_pulseRadius");
		private static readonly FieldInfo PulseVfxField = AccessTools.Field(typeof(UsableItem_ElectricPulseGenerator), "_pulseVFX");
		private static readonly FieldInfo PulseSfxField = AccessTools.Field(typeof(UsableItem_ElectricPulseGenerator), "_pulseSFX");

		// DivingKnife reflection caches
		private static readonly FieldInfo KnifeSoundField = AccessTools.Field(typeof(UsableItem_DivingKnife), "playerKnifeSound");
		private static readonly FieldInfo KnifeDefaultVfxField = AccessTools.Field(typeof(UsableItem_DivingKnife), "_defaultVFX");
		private static readonly FieldInfo KnifeBubblesVfxField = AccessTools.Field(typeof(UsableItem_DivingKnife), "_bubblesVFX");
		private static readonly FieldInfo KnifeAnimNameField = AccessTools.Field(typeof(UsableItem_DivingKnife), "_knifeAnimationName");
		private static readonly FieldInfo KnifeBloodAnimNameField = AccessTools.Field(typeof(UsableItem_DivingKnife), "_bloodKnifeAnimationName");
		private static readonly FieldInfo KnifeTimescaleField = AccessTools.Field(typeof(UsableItem_DivingKnife), "_knifeAnimationTimescale");

		// Runtime asset caches (cleared on Single scene load to avoid stale references)
		private static readonly Dictionary<string, Projectile> ProjectilePrefabCache = new Dictionary<string, Projectile>(StringComparer.OrdinalIgnoreCase);
		private static EventReference _cachedNailgunSfx;
		private static bool _hasNailgunSfx;
		private static GameObject _cachedPulseVfx;
		private static EventReference _cachedPulseSfx;
		private static bool _hasPulseSfx;
		private static EventReference _cachedKnifeSfx;
		private static bool _hasKnifeSfx;
		private static GameObject _cachedKnifeVfxTemplate;

		private static bool _spawningVisualProjectile;
		private static bool _loadedResourceProjectiles;
		private static MethodInfo _particlePlayMethod;
		private static MethodInfo _particleStopMethod;

		static TeammateCombatFxPatches()
		{
			SceneManager.sceneLoaded += (scene, mode) =>
			{
				if (mode == LoadSceneMode.Single)
				{
					ProjectilePrefabCache.Clear();
					_cachedPulseVfx = null;
					_cachedKnifeVfxTemplate = null;
					_hasNailgunSfx = false;
					_hasPulseSfx = false;
					_hasKnifeSfx = false;
					_loadedResourceProjectiles = false;
				}
			};
		}

		// -----------------------------------------------------------------
		// 1. Outgoing Hooks (NeedleGun darts, ElectricPulse, BlackOrb, Knife)
		// -----------------------------------------------------------------

		[HarmonyPatch(typeof(Projectile), nameof(Projectile.Launch))]
		[HarmonyPostfix]
		private static void Projectile_Launch_Postfix(Projectile __instance)
		{
			if (_spawningVisualProjectile || __instance == null || __instance.GetComponent<VisualOnlyProjectile>() != null)
				return;

			NetworkManager net = NetworkManager.Instance;
			if (net == null || !net.IsConnected)
				return;

			string prefabName = __instance.gameObject.name.Replace("(Clone)", string.Empty).Trim();
			Vector3 pos = __instance.transform.position;
			float rotZ = __instance.transform.eulerAngles.z;

			float shootTimescale = 1f;
			UsableItem_NeedleGun gun = Singleton<PlayerController>.HasInstance()
				? Singleton<PlayerController>.Instance?.GetUsable<UsableItem_NeedleGun>()
				: null;
			if (gun != null && NeedleShootTimescaleField != null)
				shootTimescale = (float)NeedleShootTimescaleField.GetValue(gun);

			SendToolVfx(net, new ToolVfxMessage
			{
				SourcePeerId = net.LocalPeerId,
				Kind = ToolVfxKind.NeedleDart,
				PosX = pos.x,
				PosY = pos.y,
				RotZ = rotZ,
				FloatArg = shootTimescale,
				StringArg = prefabName
			});
		}

		// Prevent visual-only teammate darts from dealing damage, applying foam/pacify, or spawning recovered darts.
		[HarmonyPatch(typeof(Projectile), "DealDamage")]
		[HarmonyPrefix]
		private static bool Projectile_DealDamage_VisualOnly_Prefix(Projectile __instance)
		{
			return __instance == null || __instance.GetComponent<VisualOnlyProjectile>() == null;
		}

		[HarmonyPatch(typeof(Projectile), "OnCollisionEnter2D")]
		[HarmonyPrefix]
		private static bool Projectile_OnCollision_VisualOnly_Prefix(Projectile __instance, Collision2D collision)
		{
			if (__instance == null || __instance.GetComponent<VisualOnlyProjectile>() == null)
				return true;

			if (collision?.collider != null && IsDiverCollider(collision.collider))
				return false;

			DestroyVisualProjectile(__instance);
			return false;
		}

		[HarmonyPatch(typeof(Projectile), "OnTriggerEnter2D")]
		[HarmonyPrefix]
		private static bool Projectile_OnTrigger_VisualOnly_Prefix(Projectile __instance, Collider2D collision)
		{
			if (__instance == null || __instance.GetComponent<VisualOnlyProjectile>() == null)
				return true;

			// Match vanilla Projectile.OnTriggerEnter2D: ignore ambient/location/wake/detection triggers;
			// only destroy on an actual non-diver IDamageable if _destroyOnTriggerContact is set.
			if (collision == null || IsDiverCollider(collision))
				return false;

			bool destroyOnTrigger = (bool)(ProjDestroyOnTriggerField?.GetValue(__instance) ?? false);
			if (destroyOnTrigger && collision.TryGetComponent<IDamageable>(out _))
				DestroyVisualProjectile(__instance);

			return false;
		}

		private static bool IsDiverCollider(Collider2D col)
		{
			return col.GetComponentInParent<PlayerController>() != null ||
				col.GetComponentInParent<RemoteDiverController>() != null;
		}

		private static void DestroyVisualProjectile(Projectile proj)
		{
			if (proj == null)
				return;

			Component bubbles = ProjBubblesVfxField?.GetValue(proj) as Component;
			if (bubbles != null)
			{
				if (_particleStopMethod == null)
					_particleStopMethod = bubbles.GetType().GetMethod("Stop", Type.EmptyTypes);
				_particleStopMethod?.Invoke(bubbles, null);
				bubbles.transform.SetParent(null, true);
				UnityEngine.Object.Destroy(bubbles.gameObject, 2f);
			}

			UnityEngine.Object.Destroy(proj.gameObject);
		}

		[HarmonyPatch(typeof(UsableItem_ElectricPulseGenerator), "UseInternal")]
		[HarmonyPrefix]
		private static void ElectricPulse_Use_Prefix(UsableItem_ElectricPulseGenerator __instance, out bool __state)
		{
			__state = false;
			if (__instance == null || !Singleton<PlayerController>.HasInstance() || Singleton<PlayerController>.Instance?.Entity == null)
				return;

			float curCharge = (float)(PulseChargeField?.GetValue(__instance) ?? 0f);
			float baseCost = (float)(PulseCostField?.GetValue(__instance) ?? 0f);
			float mult = Singleton<PlayerController>.Instance.Entity.GetAttributeValue(EntityAttributeID.ELECTRONIC_CHARGE_CONSUMPTION) / 100f;
			__state = curCharge >= baseCost * mult;
		}

		[HarmonyPatch(typeof(UsableItem_ElectricPulseGenerator), "UseInternal")]
		[HarmonyPostfix]
		private static void ElectricPulse_Use_Postfix(UsableItem_ElectricPulseGenerator __instance, bool __state)
		{
			if (!__state || __instance == null)
				return;

			NetworkManager net = NetworkManager.Instance;
			if (net == null || !net.IsConnected)
				return;

			if (_cachedPulseVfx == null)
				_cachedPulseVfx = PulseVfxField?.GetValue(__instance) as GameObject;
			if (!_hasPulseSfx && PulseSfxField != null)
			{
				_cachedPulseSfx = (EventReference)PulseSfxField.GetValue(__instance);
				_hasPulseSfx = !_cachedPulseSfx.IsNull;
			}

			Vector3 pos = Singleton<PlayerController>.HasInstance()
				? Singleton<PlayerController>.Instance.transform.position
				: __instance.transform.position;
			float radius = (float)(PulseRadiusField?.GetValue(__instance) ?? 5f);

			SendToolVfx(net, new ToolVfxMessage
			{
				SourcePeerId = net.LocalPeerId,
				Kind = ToolVfxKind.ElectricPulse,
				PosX = pos.x,
				PosY = pos.y,
				FloatArg = radius
			});
		}

		[HarmonyPatch(typeof(UsableItem_BlackOrb), "UseInternal")]
		[HarmonyPostfix]
		private static void BlackOrb_Use_Postfix(UsableItem_BlackOrb __instance)
		{
			NetworkManager net = NetworkManager.Instance;
			if (net == null || !net.IsConnected)
				return;

			Vector3 pos = Singleton<PlayerController>.HasInstance()
				? Singleton<PlayerController>.Instance.transform.position
				: __instance.transform.position;

			SendToolVfx(net, new ToolVfxMessage
			{
				SourcePeerId = net.LocalPeerId,
				Kind = ToolVfxKind.BlackOrb,
				PosX = pos.x,
				PosY = pos.y,
				FloatArg = 6f
			});
		}

		[HarmonyPatch(typeof(UsableItem_DivingKnife), "UseInternal")]
		[HarmonyPostfix]
		private static void DivingKnife_Use_Postfix(UsableItem_DivingKnife __instance)
		{
			NetworkManager net = NetworkManager.Instance;
			if (net == null || !net.IsConnected)
				return;

			if (!_hasKnifeSfx && KnifeSoundField != null)
			{
				_cachedKnifeSfx = (EventReference)KnifeSoundField.GetValue(__instance);
				_hasKnifeSfx = !_cachedKnifeSfx.IsNull;
			}

			Vector3 pos = __instance.transform.position;
			float rotZ = __instance.transform.eulerAngles.z;
			float knifeTimescale = (float)(KnifeTimescaleField?.GetValue(__instance) ?? 1f);
			bool isEldritch = __instance.Data != null && __instance.Data.GetAttribute(ItemAttributeID.ELDRITCH_DAMAGE_TYPE)?.Value > 0;
			string animName = (isEldritch
				? KnifeBloodAnimNameField?.GetValue(__instance) as string
				: KnifeAnimNameField?.GetValue(__instance) as string) ?? "knife";

			SendToolVfx(net, new ToolVfxMessage
			{
				SourcePeerId = net.LocalPeerId,
				Kind = ToolVfxKind.KnifeSlash,
				PosX = pos.x,
				PosY = pos.y,
				RotZ = rotZ,
				FloatArg = knifeTimescale,
				StringArg = animName
			});
		}

		// Prevent Client ElectricPulse / BlackOrb from killing networked enemies locally before Host confirms.
		[HarmonyPatch(typeof(AIEntityDamageProcessor), nameof(AIEntityDamageProcessor.Die))]
		[HarmonyPrefix]
		private static bool AIEntityDamageProcessor_Die_ClientGuard_Prefix(AIEntityDamageProcessor __instance)
		{
			if (!EnemyCoopSyncPatches.IsMultiplayerClient() || CombatSyncManager.IsApplyingNetworkDeath)
				return true;

			Entity entity = __instance.GetComponent<Entity>() ?? __instance.GetComponentInParent<Entity>();
			return entity == null || EntityNetId.GetNetId(entity) <= 0;
		}

		private static void SendToolVfx(NetworkManager net, ToolVfxMessage msg)
		{
			NetMessage packet = msg.ToNetMessage();
			if (net.IsHost)
				net.Broadcast(packet, reliable: true);
			else
				net.SendToHost(packet, reliable: true);
		}

		// -----------------------------------------------------------------
		// 2. Incoming Message Handling & Relay
		// -----------------------------------------------------------------

		public static void HandleMessage(int peerId, NetMessage message)
		{
			NetworkManager net = NetworkManager.Instance;
			if (net == null || message == null)
				return;

			ToolVfxMessage msg = ToolVfxMessage.FromPayload(message.Payload);

			if (net.IsHost)
			{
				msg.SourcePeerId = peerId;
				ApplyRemoteToolVfx(msg, isHostAuthoritative: true);
				net.Broadcast(msg.ToNetMessage(), peerId, reliable: true);
			}
			else
			{
				if (msg.SourcePeerId == net.LocalPeerId)
					return;

				ApplyRemoteToolVfx(msg, isHostAuthoritative: false);
			}
		}

		private static void ApplyRemoteToolVfx(ToolVfxMessage msg, bool isHostAuthoritative)
		{
			Vector3 pos = new Vector3(msg.PosX, msg.PosY, 0f);
			RemoteDiverController remoteDiver = DiveSyncManager.Instance?.GetRemoteDiver(msg.SourcePeerId);
			Transform attachParent = remoteDiver != null ? remoteDiver.transform : null;

			switch (msg.Kind)
			{
				case ToolVfxKind.NeedleDart:
					remoteDiver?.PlayOneShotTrack1Anim("gun_shoot", msg.FloatArg > 0.01f ? msg.FloatArg : 1f);
					SpawnVisualDart(msg.StringArg, pos, msg.RotZ, remoteDiver);
					break;

				case ToolVfxKind.ElectricPulse:
					PlayRemoteElectricPulse(pos, attachParent, msg.FloatArg, isHostAuthoritative, remoteDiver);
					break;

				case ToolVfxKind.BlackOrb:
					PlayRemoteBlackOrb(pos, attachParent, msg.FloatArg, isHostAuthoritative, remoteDiver);
					break;

				case ToolVfxKind.KnifeSlash:
					remoteDiver?.PlayOneShotTrack1Anim(string.IsNullOrEmpty(msg.StringArg) ? "knife" : msg.StringArg, msg.FloatArg > 0.01f ? msg.FloatArg : 1f);
					PlayRemoteKnifeSlash(pos, msg.RotZ);
					break;
			}
		}

		// -----------------------------------------------------------------
		// 3. Per-Tool Visual Playback (+ Host Authoritative AoE for Pulse/Orb)
		// -----------------------------------------------------------------

		private static void SpawnVisualDart(string prefabName, Vector3 pos, float rotZ, RemoteDiverController shooter)
		{
			EnsureNeedleGunAssetsCached();

			if (_hasNailgunSfx)
				RuntimeManager.PlayOneShot(_cachedNailgunSfx, pos);

			Projectile template = ResolveProjectileTemplate(prefabName);
			if (template == null)
				return;

			_spawningVisualProjectile = true;
			try
			{
				Projectile clone = UnityEngine.Object.Instantiate(template, pos, Quaternion.Euler(0f, 0f, rotZ));
				clone.gameObject.AddComponent<VisualOnlyProjectile>();

				ProjDamageField?.SetValue(clone, 0);
				ProjRecoverableField?.SetValue(clone, false);
				if (ProjEffectsField?.GetValue(clone) is IList effects)
					effects.Clear();

				// Ignore physical collisions with local player and the remote shooter so the dart never self-destructs on spawn
				Collider2D[] dartCols = clone.GetComponentsInChildren<Collider2D>(true);
				IgnoreCollisionsWithTransform(dartCols, Singleton<PlayerController>.HasInstance() ? Singleton<PlayerController>.Instance?.transform : null);
				if (shooter != null)
					IgnoreCollisionsWithTransform(dartCols, shooter.transform);

				clone.Launch();
			}
			catch { }
			finally
			{
				_spawningVisualProjectile = false;
			}
		}

		private static void IgnoreCollisionsWithTransform(Collider2D[] dartCols, Transform targetRoot)
		{
			if (dartCols == null || targetRoot == null)
				return;

			Collider2D[] targetCols = targetRoot.GetComponentsInChildren<Collider2D>(true);
			for (int i = 0; i < dartCols.Length; i++)
			{
				if (dartCols[i] == null) continue;
				for (int j = 0; j < targetCols.Length; j++)
				{
					if (targetCols[j] == null) continue;
					Physics2D.IgnoreCollision(dartCols[i], targetCols[j], true);
				}
			}
		}

		private static void PlayRemoteElectricPulse(Vector3 pos, Transform parent, float radius, bool isHostAuthoritative, RemoteDiverController remoteDiver)
		{
			EnsurePulseAssetsCached();

			if (_hasPulseSfx)
				RuntimeManager.PlayOneShot(_cachedPulseSfx, pos);

			if (_cachedPulseVfx != null)
			{
				GameObject vfx = UnityEngine.Object.Instantiate(_cachedPulseVfx, pos, Quaternion.identity, parent);
				UnityEngine.Object.Destroy(vfx, 5f);
			}

			if (!isHostAuthoritative)
				return;

			// Execute authoritative Electric Pulse enemy effects on Host for Client's pulse
			float pulseRadius = radius > 0.1f ? radius : 5f;
			int enemyLayerMask = 1 << LayerMask.NameToLayer("Enemy");
			Entity casterEntity = remoteDiver != null ? remoteDiver.GetComponentInChildren<Entity>(true) : null;
			DamageSource pulseSrc = new DamageSource("electric pulse")
			{
				DamageParameters = new DamageParameters
				{
					DamagingEntity = casterEntity,
					DamageType = DamageType.ELECTRIC,
					DamagePoint = pos
				}
			};

			foreach (Collider2D col in Physics2D.OverlapCircleAll(pos, pulseRadius, enemyLayerMask))
			{
				if (col != null && col.TryGetComponent<Entity>(out Entity entity))
				{
					if (entity.EntityDataId == "SanityLeech" || entity.EntityDataId == "Locust")
					{
						entity.GetComponentInChildren<AIEntityDamageProcessor>(true)?.Die(pulseSrc);
					}
					else
					{
						entity.GetComponent<AIEntityController>()?.OnDamageReceived(EntityAttributeID.HEALTH, 0, pulseSrc);
					}
				}
			}
		}

		private static void PlayRemoteBlackOrb(Vector3 pos, Transform parent, float radius, bool isHostAuthoritative, RemoteDiverController remoteDiver)
		{
			SpawnBlackOrbParticlesAt(pos, parent);

			if (!isHostAuthoritative)
				return;

			// Execute authoritative Black Orb kill / 3s pacify on Host for Client's cast
			float orbRadius = radius > 0.1f ? radius : 6f;
			int enemyLayerMask = 1 << LayerMask.NameToLayer("Enemy");
			List<Entity> pacified = new List<Entity>();

			foreach (Collider2D col in Physics2D.OverlapCircleAll(pos, orbRadius, enemyLayerMask))
			{
				if (col == null) continue;

				AIEntityDamageProcessor dmgProc = col.GetComponent<AIEntityDamageProcessor>() ?? col.GetComponentInChildren<AIEntityDamageProcessor>(true);
				if (dmgProc != null && !dmgProc.IgnoreDamage)
				{
					dmgProc.Die(new DamageSource("IdolOfRuin"));
					continue;
				}

				if (col.TryGetComponent<Entity>(out Entity entity))
				{
					Attribute pacAttr = entity.GetAttribute(EntityAttributeID.PACIFIED);
					if (pacAttr != null)
					{
						pacAttr.AddAdditiveModifier("BlackOrb_Coop", 1, Attribute.RatioHandling.KeepRatio, Attribute.AttributeMethod.HIGHEST_VALUE);
						entity.Graphics?.TogglePacifyParticles(true);
						pacified.Add(entity);
					}
				}
			}

			if (pacified.Count > 0 && Singleton<CoroutineManager>.HasInstance())
				Singleton<CoroutineManager>.Instance.StartCoroutine(RemoveBlackOrbPacifyAfter(pacified, 3f));
		}

		private static IEnumerator RemoveBlackOrbPacifyAfter(List<Entity> entities, float delay)
		{
			yield return new WaitForSeconds(delay);
			for (int i = 0; i < entities.Count; i++)
			{
				Entity e = entities[i];
				if (e == null) continue;
				Attribute pacAttr = e.GetAttribute(EntityAttributeID.PACIFIED);
				pacAttr?.RemoveAdditiveModifier("BlackOrb_Coop", Attribute.RatioHandling.KeepRatio);
				if (pacAttr == null || pacAttr.Value <= 0)
					e.Graphics?.TogglePacifyParticles(false);
			}
		}

		private static void SpawnBlackOrbParticlesAt(Vector3 pos, Transform parent)
		{
			if (!Singleton<DivingParticles>.HasInstance() || Singleton<DivingParticles>.Instance == null)
				return;

			Transform root = Singleton<DivingParticles>.Instance.transform;
			for (int i = 0; i < root.childCount; i++)
			{
				Transform child = root.GetChild(i);
				if (child != null && child.name.IndexOf("BlackOrb", StringComparison.OrdinalIgnoreCase) >= 0)
				{
					GameObject clone = UnityEngine.Object.Instantiate(child.gameObject, pos, Quaternion.identity, parent);
					clone.SetActive(true);
					PlayAllParticleSystems(clone);
					UnityEngine.Object.Destroy(clone, 4f);
					return;
				}
			}
		}

		private static void PlayRemoteKnifeSlash(Vector3 pos, float rotZ)
		{
			EnsureKnifeAssetsCached();

			if (_hasKnifeSfx)
				RuntimeManager.PlayOneShot(_cachedKnifeSfx, pos);

			if (_cachedKnifeVfxTemplate != null)
			{
				GameObject vfx = UnityEngine.Object.Instantiate(_cachedKnifeVfxTemplate, pos, Quaternion.Euler(0f, 0f, rotZ));
				vfx.SetActive(true);
				PlayAllParticleSystems(vfx);
				UnityEngine.Object.Destroy(vfx, 2f);
			}
		}

		private static void PlayAllParticleSystems(GameObject go)
		{
			if (go == null)
				return;

			foreach (Component comp in go.GetComponentsInChildren<Component>(true))
			{
				if (comp == null || comp.GetType().Name != "ParticleSystem")
					continue;

				if (_particlePlayMethod == null)
					_particlePlayMethod = comp.GetType().GetMethod("Play", Type.EmptyTypes);

				_particlePlayMethod?.Invoke(comp, null);
			}
		}

		// -----------------------------------------------------------------
		// 4. Asset Discovery Helpers (works even if local player lacks tool)
		// -----------------------------------------------------------------

		private static void EnsureNeedleGunAssetsCached()
		{
			if (_hasNailgunSfx && ProjectilePrefabCache.Count > 0)
				return;

			CacheNeedleGuns(Resources.FindObjectsOfTypeAll<UsableItem_NeedleGun>());

			if (!_loadedResourceProjectiles && (ProjectilePrefabCache.Count == 0 || !_hasNailgunSfx))
			{
				_loadedResourceProjectiles = true;
				CacheNeedleGuns(Resources.LoadAll<UsableItem_NeedleGun>("Prefabs"));
				foreach (Projectile proj in Resources.LoadAll<Projectile>("Prefabs"))
				{
					if (proj == null) continue;
					string clean = proj.gameObject.name.Replace("(Clone)", string.Empty).Trim();
					if (!ProjectilePrefabCache.ContainsKey(clean))
						ProjectilePrefabCache[clean] = proj;
				}
			}
		}

		private static void CacheNeedleGuns(UsableItem_NeedleGun[] guns)
		{
			if (guns == null)
				return;

			for (int g = 0; g < guns.Length; g++)
			{
				UsableItem_NeedleGun gun = guns[g];
				if (gun == null) continue;

				if (!_hasNailgunSfx && NeedleSoundField != null)
				{
					_cachedNailgunSfx = (EventReference)NeedleSoundField.GetValue(gun);
					_hasNailgunSfx = !_cachedNailgunSfx.IsNull;
				}

				if (NeedleAmmoPrefabsField?.GetValue(gun) is List<Projectile> prefabs)
				{
					for (int i = 0; i < prefabs.Count; i++)
					{
						if (prefabs[i] != null)
							ProjectilePrefabCache[prefabs[i].gameObject.name] = prefabs[i];
					}
				}

				if (NeedleBloodDartField?.GetValue(gun) is Projectile bloodDart && bloodDart != null)
					ProjectilePrefabCache[bloodDart.gameObject.name] = bloodDart;
			}
		}

		private static Projectile ResolveProjectileTemplate(string prefabName)
		{
			if (string.IsNullOrEmpty(prefabName))
				return null;

			if (ProjectilePrefabCache.TryGetValue(prefabName, out Projectile cached) && cached != null)
				return cached;

			foreach (Projectile proj in Resources.FindObjectsOfTypeAll<Projectile>())
			{
				if (proj == null || proj.GetComponent<VisualOnlyProjectile>() != null)
					continue;

				string clean = proj.gameObject.name.Replace("(Clone)", string.Empty).Trim();
				if (!ProjectilePrefabCache.ContainsKey(clean))
					ProjectilePrefabCache[clean] = proj;

				if (string.Equals(clean, prefabName, StringComparison.OrdinalIgnoreCase))
					return proj;
			}

			foreach (Projectile fallback in ProjectilePrefabCache.Values)
			{
				if (fallback != null)
					return fallback;
			}

			return null;
		}

		private static void EnsurePulseAssetsCached()
		{
			if (_cachedPulseVfx != null && _hasPulseSfx)
				return;

			foreach (UsableItem_ElectricPulseGenerator pulse in Resources.FindObjectsOfTypeAll<UsableItem_ElectricPulseGenerator>())
			{
				if (pulse == null) continue;

				if (_cachedPulseVfx == null)
					_cachedPulseVfx = PulseVfxField?.GetValue(pulse) as GameObject;

				if (!_hasPulseSfx && PulseSfxField != null)
				{
					_cachedPulseSfx = (EventReference)PulseSfxField.GetValue(pulse);
					_hasPulseSfx = !_cachedPulseSfx.IsNull;
				}

				if (_cachedPulseVfx != null && _hasPulseSfx)
					break;
			}
		}

		private static void EnsureKnifeAssetsCached()
		{
			if (_hasKnifeSfx && _cachedKnifeVfxTemplate != null)
				return;

			foreach (UsableItem_DivingKnife knife in Resources.FindObjectsOfTypeAll<UsableItem_DivingKnife>())
			{
				if (knife == null) continue;

				if (!_hasKnifeSfx && KnifeSoundField != null)
				{
					_cachedKnifeSfx = (EventReference)KnifeSoundField.GetValue(knife);
					_hasKnifeSfx = !_cachedKnifeSfx.IsNull;
				}

				if (_cachedKnifeVfxTemplate == null)
				{
					Component vfxComp = (KnifeDefaultVfxField?.GetValue(knife) as Component)
						?? (KnifeBubblesVfxField?.GetValue(knife) as Component);
					if (vfxComp != null)
						_cachedKnifeVfxTemplate = vfxComp.gameObject;
				}

				if (_hasKnifeSfx && _cachedKnifeVfxTemplate != null)
					break;
			}
		}
	}
}