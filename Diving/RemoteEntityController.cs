using System;
using System.Reflection;
using DiveOrDieCoop.Networking.Protocol;
using ED.Diving;
using HarmonyLib;
using UnityEngine;

namespace DiveOrDieCoop.Diving
{
	public sealed class RemoteEntityController : MonoBehaviour
	{
		private struct Snapshot
		{
			public float ServerTime;
			public Vector2 Pos;
			public Vector2 Vel;
			public float RotZ;
		}

		private const int BufferSize = 8;
		private const float TeleportThresholdSqr = 36f; // 6 units
		private const float MaxExtrapolationSeconds = 0.12f;

		private static readonly FieldInfo RainChordPartsField = AccessTools.Field(typeof(RainChordMovement), "_bodyParts");
		private static readonly FieldInfo RainChordLineField = AccessTools.Field(typeof(RainChordMovement), "_lineRenderer");
		private static readonly FieldInfo RainChordMinDistField = AccessTools.Field(typeof(RainChordMovement), "_minDistance");
		private static readonly FieldInfo RainChordTurnRateField = AccessTools.Field(typeof(RainChordMovement), "_maxTurnRate");

		private static readonly FieldInfo BeaconChaseAimedLightField = AccessTools.Field(typeof(BeaconJellyfishChasingState), "_aimedLight");
		private static readonly FieldInfo BeaconChaseBodyLightField = AccessTools.Field(typeof(BeaconJellyfishChasingState), "_bodyLight");
		private static readonly FieldInfo BeaconChaseIntensityField = AccessTools.Field(typeof(BeaconJellyfishChasingState), "_targetLightDangerIntensity");
		private static readonly FieldInfo BeaconChaseColorField = AccessTools.Field(typeof(BeaconJellyfishChasingState), "_dangerLightColor");
		private static readonly FieldInfo BeaconChaseAnimField = AccessTools.Field(typeof(BeaconJellyfishChasingState), "AnimationAggroName");
		private static readonly FieldInfo BeaconRoamColorField = AccessTools.Field(typeof(BeaconJellyfishRoamingState), "_roamingLightColor");
		private static PropertyInfo _light2DIntensityProp;
		private static PropertyInfo _light2DColorProp;

		public int NetId { get; private set; }
		public bool IsDead { get; private set; }
		public Entity Entity => this._entity;
		public AIEntityController AIController => this._aiController;
		public AIEntityDamageProcessor DamageProcessor => this._damageProcessor;

		private Entity _entity;
		private AIEntityController _aiController;
		private EntityMovement _movement;
		private Transform _syncTransform;
		private Rigidbody2D _rigidbody;
		private EntitySpineGraphics _spineGraphics;
		private AIEntityDamageProcessor _damageProcessor;
		private DamageTrigger[] _damageTriggers;
		private EntityDetectionBehaviour[] _detections;
		private EntityPathSeeker _pathSeeker;

		private RainChordBodyPart[] _rainChordParts;
		private LineRenderer _rainChordLine;
		private Vector3[] _rainChordLinePositions;
		private float _rainChordMinDist = 2.5f;
		private float _rainChordMaxTurnRate = 90f;

		private readonly Snapshot[] _buffer = new Snapshot[BufferSize];
		private int _count;
		private float _latestServerTime = float.NegativeInfinity;

		private bool _isFoamed;
		private bool _isPacified;
		private bool _collidersDisabledForLatch;

		private Behaviour[] _nonBeaconLights;
		private bool _isBeaconJellyfish;
		private bool _beaconIsChasing;
		private Behaviour _beaconAimedLight;
		private Behaviour _beaconBodyLight;
		private float _beaconDangerIntensity = 2f;
		private Color _beaconDangerColor = Color.red;
		private Color _beaconRoamColor = Color.cyan;
		private string _beaconAggroAnim = "aggro";

		public void Initialize(int netId)
		{
			this.NetId = netId;
			this.IsDead = false;
			this._count = 0;
			this._latestServerTime = float.NegativeInfinity;

			this._entity = this.GetComponent<Entity>();
			this._aiController = this.GetComponent<AIEntityController>();
			this._movement = this.GetComponent<EntityMovement>();
			this._syncTransform = this.transform;
			this._rigidbody = this.GetComponent<Rigidbody2D>();
			this._spineGraphics = this.GetComponentInChildren<EntitySpineGraphics>(true);
			this._damageProcessor = this.GetComponentInChildren<AIEntityDamageProcessor>(true);
			this._damageTriggers = this.GetComponentsInChildren<DamageTrigger>(true);
			this._detections = this.GetComponentsInChildren<EntityDetectionBehaviour>(true);
			this._pathSeeker = this.GetComponent<EntityPathSeeker>();

			this.InitializeVisualLightHelpers();

			if (this._movement is RainChordMovement rainChord)
			{
				this._rainChordParts = RainChordPartsField?.GetValue(rainChord) as RainChordBodyPart[];
				this._rainChordLine = RainChordLineField?.GetValue(rainChord) as LineRenderer;
				this._rainChordMinDist = (float)(RainChordMinDistField?.GetValue(rainChord) ?? 2.5f);
				this._rainChordMaxTurnRate = (float)(RainChordTurnRateField?.GetValue(rainChord) ?? 90f);

				if (this._rainChordParts != null && this._rainChordParts.Length > 0 && this._rainChordParts[0] != null)
				{
					this._syncTransform = this._rainChordParts[0].transform;
					if (this._rainChordParts[0].Rigidbody != null)
						this._rigidbody = this._rainChordParts[0].Rigidbody;
					this._rainChordLinePositions = new Vector3[this._rainChordParts.Length];
				}
			}

			this.EnforceClientSimulationSuppressed();
		}

		public void EnforceClientSimulationSuppressed()
		{
			if (!this.IsDead)
			{
				if (this._aiController != null)
					this._aiController.enabled = false;

				if (this._movement != null)
				{
					this._movement.ImmediateStop();
					this._movement.enabled = false;
				}
			}

			if (this._pathSeeker != null)
				this._pathSeeker.enabled = false;

			if (this._detections != null)
			{
				for (int i = 0; i < this._detections.Length; i++)
				{
					if (this._detections[i] != null)
						this._detections[i].enabled = false;
				}
			}

			if (this._damageTriggers != null)
			{
				for (int i = 0; i < this._damageTriggers.Length; i++)
				{
					if (this._damageTriggers[i] != null)
						this._damageTriggers[i].enabled = false;
				}
			}

			if (this._rigidbody != null)
			{
				this._rigidbody.linearVelocity = Vector2.zero;
				this._rigidbody.angularVelocity = 0f;
				this._rigidbody.bodyType = RigidbodyType2D.Kinematic;
				this._rigidbody.useFullKinematicContacts = true;
				this._rigidbody.interpolation = RigidbodyInterpolation2D.None;
			}

			if (this._rainChordParts != null)
			{
				for (int i = 0; i < this._rainChordParts.Length; i++)
				{
					Rigidbody2D partRb = this._rainChordParts[i]?.Rigidbody;
					if (partRb != null)
					{
						partRb.linearVelocity = Vector2.zero;
						partRb.angularVelocity = 0f;
						partRb.bodyType = RigidbodyType2D.Kinematic;
						partRb.useFullKinematicContacts = true;
						partRb.interpolation = RigidbodyInterpolation2D.None;
					}
				}
			}
		}

		public void ApplySpawnState(float serverTime, in EntitySpawnEntry entry)
		{
			bool shouldBeActive = (entry.Flags & EntitySyncFlags.Active) != 0;
			if (this.gameObject.activeSelf != shouldBeActive)
				this.gameObject.SetActive(shouldBeActive);

			this.EnsureGraphicsAwake(shouldBeActive);

			Transform syncT = this._syncTransform != null ? this._syncTransform : this.transform;
			syncT.position = new Vector3(entry.PosX, entry.PosY, syncT.position.z);
			syncT.rotation = Quaternion.Euler(0f, 0f, entry.RotZ);
			this.SnapRainChordTailToHead();

			this.ApplyScalesAndAttributes(
				entry.RootScaleX,
				entry.RootScaleY,
				entry.GfxScaleY,
				entry.AnimSpeed,
				entry.Health,
				entry.Flags);

			this.EnforceClientSimulationSuppressed();

			this._count = 0;
			this._latestServerTime = float.NegativeInfinity;
			this.InsertSnapshot(serverTime, new Vector2(entry.PosX, entry.PosY), Vector2.zero, entry.RotZ);

			if (this._spineGraphics != null)
			{
				if (!string.IsNullOrEmpty(entry.Anim0))
				{
					this._spineGraphics.PlayAnimation(entry.Anim0, 0, entry.Anim0Loop, false);
					this.UpdateLatchColliderState(entry.Anim0);
				}

				if (!string.IsNullOrEmpty(entry.Anim1))
					this._spineGraphics.PlayAnimation(entry.Anim1, 1, entry.Anim1Loop, !entry.Anim1Loop);
			}

			if ((entry.Flags & EntitySyncFlags.IsDead) != 0 && !this.IsDead)
				this.TriggerNetworkDeath("SyncedDeath");
		}

		public void PushSnapshot(float serverTime, in EntitySyncEntry entry)
		{
			if (this.IsDead)
				return;

			bool wasActive = this.gameObject.activeSelf;
			bool shouldBeActive = (entry.Flags & EntitySyncFlags.Active) != 0;
			if (wasActive != shouldBeActive)
				this.gameObject.SetActive(shouldBeActive);

			this.EnsureGraphicsAwake(shouldBeActive);

			if ((entry.Flags & EntitySyncFlags.IsDead) != 0)
			{
				this.TriggerNetworkDeath("SyncedDeath");
				return;
			}

			if (serverTime <= this._latestServerTime)
				return;

			Vector2 targetPos = new Vector2(entry.PosX, entry.PosY);
			Vector2 targetVel = new Vector2(entry.VelX, entry.VelY);

			bool snapRequired = !wasActive && shouldBeActive;
			Transform syncT = this._syncTransform != null ? this._syncTransform : this.transform;
			if (!snapRequired && this._count > 0)
			{
				Vector2 currentPos = syncT.position;
				if ((targetPos - currentPos).sqrMagnitude > TeleportThresholdSqr)
					snapRequired = true;
			}

			if (snapRequired)
			{
				this._count = 0;
				syncT.position = new Vector3(targetPos.x, targetPos.y, syncT.position.z);
				syncT.rotation = Quaternion.Euler(0f, 0f, entry.RotZ);
				this.SnapRainChordTailToHead();
			}

			this.InsertSnapshot(serverTime, targetPos, targetVel, entry.RotZ);
			this.ApplyScalesAndAttributes(
				entry.RootScaleX,
				entry.RootScaleY,
				entry.GfxScaleY,
				entry.AnimSpeed,
				entry.Health,
				entry.Flags);
		}

		public void ApplyAnim(EntityAnimMessage msg)
		{
			if (this._spineGraphics == null || msg == null)
				return;

			try
			{
				switch (msg.Action)
				{
					case EntityAnimAction.Play:
						if (!string.IsNullOrEmpty(msg.AnimName))
						{
							this._spineGraphics.PlayAnimation(msg.AnimName, msg.Layer, msg.Loop, msg.QueueEmpty);
							if (msg.Layer == 0)
							{
								this.UpdateLatchColliderState(msg.AnimName);
								this.UpdateBeaconJellyfishAnimVisuals(msg.AnimName);
							}
						}
						break;

					case EntityAnimAction.Queue:
						if (!string.IsNullOrEmpty(msg.AnimName))
							this._spineGraphics.QueueAnimation(msg.AnimName, msg.Layer, msg.Loop, msg.FloatArg1);
						break;

					case EntityAnimAction.AddEmpty:
						this._spineGraphics.AddEmptyAnimation(msg.Layer, msg.FloatArg1, msg.FloatArg2);
						break;

					case EntityAnimAction.SetSpeed:
						this._spineGraphics.ChangeAnimationSpeed(msg.FloatArg1);
						break;
				}
			}
			catch { }
		}

		private void UpdateLatchColliderState(string animName)
		{
			bool attached = string.Equals(animName, "attached", StringComparison.OrdinalIgnoreCase);
			if (attached == this._collidersDisabledForLatch)
				return;

			this._collidersDisabledForLatch = attached;
			foreach (Collider2D col in this.GetComponents<Collider2D>())
			{
				if (col != null)
					col.enabled = !attached;
			}
		}

		public void SetFoamVisual(bool active)
		{
			if (this._isFoamed == active || this._aiController == null)
				return;

			this._isFoamed = active;
			bool prev = CombatSyncManager.IsApplyingNetworkStatus;
			CombatSyncManager.IsApplyingNetworkStatus = true;
			try
			{
				if (active)
					this._aiController.ApplyFoam(9999f);
				else
					this._aiController.RemoveFoam();
			}
			catch { }
			finally
			{
				CombatSyncManager.IsApplyingNetworkStatus = prev;
			}
		}

		public void SetPacifyVisual(bool active)
		{
			if (this._isPacified == active || this._entity == null)
				return;

			this._isPacified = active;
			try
			{
				this._entity.SetAttributeValue(EntityAttributeID.PACIFIED, active ? 1 : 0);
				this._entity.Graphics?.TogglePacifyParticles(active);
			}
			catch { }
		}

		public void TriggerNetworkDeath(string damageSourceName)
		{
			if (this.IsDead)
				return;

			this.IsDead = true;

			if (!this.gameObject.activeSelf)
				this.gameObject.SetActive(true);

			if (this._movement != null)
			{
				this._movement.ImmediateStop();
				this._movement.enabled = false;
			}

			if (this._rigidbody != null)
			{
				this._rigidbody.linearVelocity = Vector2.zero;
				this._rigidbody.angularVelocity = 0f;
				this._rigidbody.bodyType = RigidbodyType2D.Kinematic;
			}

			if (this._damageTriggers != null)
			{
				for (int i = 0; i < this._damageTriggers.Length; i++)
				{
					if (this._damageTriggers[i] != null)
						this._damageTriggers[i].enabled = false;
				}
			}

			bool prev = CombatSyncManager.IsApplyingNetworkDeath;
			CombatSyncManager.IsApplyingNetworkDeath = true;
			try
			{
				DamageSource src = new DamageSource(string.IsNullOrEmpty(damageSourceName) ? "SyncedDeath" : damageSourceName);

				if (this._damageProcessor != null)
				{
					this._damageProcessor.Die(src);
				}
				else if (this._aiController != null)
				{
					this._aiController.ForceChangeState(AIEntityControllerStateType.DEATH);
				}

				// Allow native death state timers/dissolve/sink animations to update
				// while movement remains stopped and Kinematic.
				if (this._aiController != null && this._aiController.CurrentState == AIEntityControllerStateType.DEATH)
				{
					this._aiController.enabled = true;
				}
			}
			catch { }
			finally
			{
				CombatSyncManager.IsApplyingNetworkDeath = prev;
			}
		}

		private void ApplyScalesAndAttributes(
			float rootScaleX,
			float rootScaleY,
			float gfxScaleY,
			float animSpeed,
			int health,
			EntitySyncFlags flags)
		{
			if (Mathf.Abs(rootScaleX) > 0.0001f && Mathf.Abs(rootScaleY) > 0.0001f)
			{
				Vector3 scale = this.transform.localScale;
				if (!Mathf.Approximately(scale.x, rootScaleX) || !Mathf.Approximately(scale.y, rootScaleY))
					this.transform.localScale = new Vector3(rootScaleX, rootScaleY, scale.z);
			}

			if ((flags & EntitySyncFlags.HasGraphicsScale) != 0 &&
				Mathf.Abs(gfxScaleY) > 0.0001f &&
				this._entity?.Graphics?.GraphicsObject != null)
			{
				Transform gfxT = this._entity.Graphics.GraphicsObject.transform;
				Vector3 gfxScale = gfxT.localScale;
				if (!Mathf.Approximately(gfxScale.y, gfxScaleY))
					gfxT.localScale = new Vector3(gfxScale.x, gfxScaleY, gfxScale.z);
			}

			if (animSpeed > 0.01f && this._entity?.Graphics != null &&
				Mathf.Abs(this._entity.Graphics.AnimationSpeed - animSpeed) > 0.01f)
			{
				this._entity.Graphics.ChangeAnimationSpeed(animSpeed);
			}

			if (health != EntitySyncEntry.NoHealthValue && this._entity != null)
				this._entity.SetAttributeValue(EntityAttributeID.HEALTH, health);

			this.SetFoamVisual((flags & EntitySyncFlags.Foamed) != 0);
			this.SetPacifyVisual((flags & EntitySyncFlags.Pacified) != 0);
		}

		private void InsertSnapshot(float serverTime, Vector2 pos, Vector2 vel, float rotZ)
		{
			this._latestServerTime = serverTime;

			if (this._count == BufferSize)
			{
				for (int i = 1; i < BufferSize; i++)
					this._buffer[i - 1] = this._buffer[i];
				this._count = BufferSize - 1;
			}

			this._buffer[this._count++] = new Snapshot
			{
				ServerTime = serverTime,
				Pos = pos,
				Vel = vel,
				RotZ = rotZ
			};
		}

		private void Update()
		{
			if (this.IsDead || this._count == 0)
				return;

			if (this._aiController != null && this._aiController.enabled)
				this._aiController.enabled = false;

			if (this._rigidbody != null && this._rigidbody.bodyType != RigidbodyType2D.Kinematic)
			{
				this._rigidbody.linearVelocity = Vector2.zero;
				this._rigidbody.bodyType = RigidbodyType2D.Kinematic;
			}

			WorldSyncManager world = WorldSyncManager.Instance;
			float renderTime = world != null ? world.ClientRenderTime : this._latestServerTime;

			Vector2 pos;
			float rotZ;

			if (this._count == 1 || renderTime <= this._buffer[0].ServerTime)
			{
				pos = this._buffer[0].Pos;
				rotZ = this._buffer[0].RotZ;
			}
			else if (renderTime >= this._buffer[this._count - 1].ServerTime)
			{
				Snapshot newest = this._buffer[this._count - 1];
				float extra = Mathf.Min(renderTime - newest.ServerTime, MaxExtrapolationSeconds);
				float damped = extra * (1f - 0.5f * (extra / MaxExtrapolationSeconds));
				pos = newest.Pos + newest.Vel * damped;
				rotZ = newest.RotZ;
			}
			else
			{
				int upper = 1;
				while (upper < this._count - 1 && this._buffer[upper].ServerTime < renderTime)
					upper++;

				Snapshot a = this._buffer[upper - 1];
				Snapshot b = this._buffer[upper];
				float dt = b.ServerTime - a.ServerTime;
				float t = dt > 0.0001f ? Mathf.Clamp01((renderTime - a.ServerTime) / dt) : 1f;

				pos = EvaluateClampedHermite(a.Pos, a.Vel, b.Pos, b.Vel, dt, t);
				rotZ = Mathf.LerpAngle(a.RotZ, b.RotZ, t);
			}

			Transform syncT = this._syncTransform != null ? this._syncTransform : this.transform;
			syncT.position = new Vector3(pos.x, pos.y, syncT.position.z);
			syncT.rotation = Quaternion.Euler(0f, 0f, rotZ);

			if (this._rainChordParts != null && this._rainChordParts.Length > 0)
				this.UpdateRainChordTailAndLine();

			if (this._isBeaconJellyfish && this._beaconIsChasing && this._beaconAimedLight != null)
			{
				Transform target = CombatSyncManager.FindNearestLivingDiver(this._beaconAimedLight.transform.position);
				if (target != null)
					this._beaconAimedLight.transform.up = (target.position - this._beaconAimedLight.transform.position).normalized;
			}
		}

		private void InitializeVisualLightHelpers()
		{
			BeaconJellyfishChasingState chase = this.GetComponent<BeaconJellyfishChasingState>();
			BeaconJellyfishRoamingState roam = this.GetComponent<BeaconJellyfishRoamingState>();

			if (chase != null)
			{
				this._isBeaconJellyfish = true;
				this._beaconAimedLight = BeaconChaseAimedLightField?.GetValue(chase) as Behaviour;
				this._beaconBodyLight = BeaconChaseBodyLightField?.GetValue(chase) as Behaviour;
				this._beaconDangerIntensity = (float)(BeaconChaseIntensityField?.GetValue(chase) ?? 2f);
				if (BeaconChaseColorField != null)
					this._beaconDangerColor = (Color)BeaconChaseColorField.GetValue(chase);
				this._beaconAggroAnim = (BeaconChaseAnimField?.GetValue(chase) as string) ?? "aggro";
				if (roam != null && BeaconRoamColorField != null)
					this._beaconRoamColor = (Color)BeaconRoamColorField.GetValue(roam);
			}

			System.Collections.Generic.List<Behaviour> lights = null;
			foreach (Behaviour b in this.GetComponentsInChildren<Behaviour>(true))
			{
				if (b == null || b.GetType().Name != "Light2D")
					continue;
				if (ReferenceEquals(b, this._beaconAimedLight))
					continue;

				if (lights == null)
					lights = new System.Collections.Generic.List<Behaviour>(4);
				lights.Add(b);
			}
			this._nonBeaconLights = lights != null ? lights.ToArray() : null;
		}

		private void UpdateBeaconJellyfishAnimVisuals(string animName)
		{
			if (!this._isBeaconJellyfish || string.IsNullOrEmpty(animName))
				return;

			bool chasing = string.Equals(animName, this._beaconAggroAnim, StringComparison.OrdinalIgnoreCase);
			if (chasing == this._beaconIsChasing)
				return;

			this._beaconIsChasing = chasing;
			Color targetColor = chasing ? this._beaconDangerColor : this._beaconRoamColor;
			float targetIntensity = chasing ? this._beaconDangerIntensity : 0f;

			if (this._beaconAimedLight != null)
			{
				if (!this._beaconAimedLight.gameObject.activeSelf && chasing)
					this._beaconAimedLight.gameObject.SetActive(true);
				this._beaconAimedLight.enabled = chasing;
				SetLight2DProps(this._beaconAimedLight, targetIntensity, targetColor);
			}

			if (this._beaconBodyLight != null)
				SetLight2DProps(this._beaconBodyLight, -1f, targetColor);

			if (this._spineGraphics?.GraphicsObject != null)
			{
				MeshRenderer mr = this._spineGraphics.GraphicsObject.GetComponent<MeshRenderer>();
				if (mr != null && mr.material != null)
					mr.material.SetColor("_EmissionColor", targetColor);
			}
		}

		private static void SetLight2DProps(Behaviour light, float intensity, Color color)
		{
			if (light == null)
				return;

			if (_light2DIntensityProp == null)
				_light2DIntensityProp = light.GetType().GetProperty("intensity");
			if (_light2DColorProp == null)
				_light2DColorProp = light.GetType().GetProperty("color");

			if (intensity >= 0f)
				_light2DIntensityProp?.SetValue(light, intensity);
			_light2DColorProp?.SetValue(light, color);
		}

		private void EnsureGraphicsAwake(bool shouldBeActive)
		{
			if (!shouldBeActive)
				return;

			if (this._spineGraphics != null)
			{
				if (!this._spineGraphics.gameObject.activeSelf)
					this._spineGraphics.gameObject.SetActive(true);

				if (!this._spineGraphics.enabled)
					this._spineGraphics.enabled = true;
			}

			if (this._nonBeaconLights != null)
			{
				for (int i = 0; i < this._nonBeaconLights.Length; i++)
				{
					Behaviour l = this._nonBeaconLights[i];
					if (l == null) continue;
					if (!l.gameObject.activeSelf)
						l.gameObject.SetActive(true);
					if (!l.enabled)
						l.enabled = true;
				}
			}
		}

		private void SnapRainChordTailToHead()
		{
			if (this._rainChordParts == null || this._rainChordParts.Length == 0 || this._rainChordParts[0] == null)
				return;

			Vector3 headPos = this._rainChordParts[0].transform.position;
			for (int i = 1; i < this._rainChordParts.Length; i++)
			{
				if (this._rainChordParts[i] != null)
					this._rainChordParts[i].transform.position = headPos;
			}
		}

		private void UpdateRainChordTailAndLine()
		{
			float dt = Time.deltaTime;
			for (int i = 1; i < this._rainChordParts.Length; i++)
			{
				RainChordBodyPart part = this._rainChordParts[i];
				RainChordBodyPart prev = this._rainChordParts[i - 1];
				if (part == null || prev == null) continue;

				Vector2 diff = (Vector2)prev.transform.position - (Vector2)part.transform.position;
				float mag = diff.magnitude;
				if (mag >= 0.1f)
				{
					float curAngle = Mathf.Atan2(part.transform.right.y, part.transform.right.x) * Mathf.Rad2Deg;
					float tgtAngle = Mathf.Atan2(diff.y, diff.x) * Mathf.Rad2Deg;
					float nextAngle = Mathf.MoveTowardsAngle(curAngle, tgtAngle, this._rainChordMaxTurnRate * dt);
					part.transform.rotation = Quaternion.Euler(0f, 0f, nextAngle);
				}

				if (mag >= this._rainChordMinDist)
				{
					Vector2 snapped = (Vector2)prev.transform.position - diff.normalized * this._rainChordMinDist;
					part.transform.position = new Vector3(snapped.x, snapped.y, part.transform.position.z);
				}
			}

			if (this._rainChordLine != null && this._rainChordLinePositions != null)
			{
				for (int i = 0; i < this._rainChordParts.Length; i++)
					this._rainChordLinePositions[i] = this._rainChordParts[i] != null ? this._rainChordParts[i].transform.position : Vector3.zero;

				this._rainChordLine.positionCount = this._rainChordLinePositions.Length;
				this._rainChordLine.SetPositions(this._rainChordLinePositions);
			}
		}

		private static Vector2 EvaluateClampedHermite(Vector2 p0, Vector2 v0, Vector2 p1, Vector2 v1, float dt, float t)
		{
			Vector2 delta = p1 - p0;
			float maxTangent = delta.magnitude * 2f + 0.1f;

			Vector2 m0 = v0 * dt;
			if (m0.sqrMagnitude > maxTangent * maxTangent)
				m0 = m0.normalized * maxTangent;

			Vector2 m1 = v1 * dt;
			if (m1.sqrMagnitude > maxTangent * maxTangent)
				m1 = m1.normalized * maxTangent;

			float t2 = t * t;
			float t3 = t2 * t;
			float h00 = 2f * t3 - 3f * t2 + 1f;
			float h10 = t3 - 2f * t2 + t;
			float h01 = -2f * t3 + 3f * t2;
			float h11 = t3 - t2;

			return h00 * p0 + h10 * m0 + h01 * p1 + h11 * m1;
		}
	}
}