using System;
using System.Reflection;
using DiveOrDieCoop.Networking;
using DiveOrDieCoop.Networking.Protocol;
using DiveOrDieCoop.Patches;
using DRS.Patterns;
using ED.Diving;
using HarmonyLib;
using UnityEngine;

namespace DiveOrDieCoop.Diving
{
	public sealed class RemoteDiverController : MonoBehaviour, IDamageable
	{
		public int PeerId => this._peerId;
		public bool IsAlive { get; private set; } = true;
		public int CurrentHealth { get; private set; } = 100;

		private struct DiverSnapshotFrame
		{
			public float NominalTime;
			public Vector2 Pos;
			public Vector2 Vel;
			public float RotZ;
		}

		private const int SnapshotBufferSize = 12;
		private const float InterpolationBackTimeSeconds = 0.10f;
		private const float MaxExtrapolationSeconds = 0.15f;

		private bool _hasSmoothedPos;
		private Vector2 _smoothedPos;
		private float _smoothedRotZ;

		private DivingWaypoint _waypoint;
		private int _peerId;
		private string _playerName = string.Empty;

		private Entity _entity;
		private Rigidbody2D _rigidbody;
		private bool _hasSnapshot;

		private readonly DiverSnapshotFrame[] _snapshotBuffer = new DiverSnapshotFrame[SnapshotBufferSize];
		private int _snapshotCount;
		private float _lastNominalTime;
		private Vector2 _lastVelocity;

		private bool _deathStarted;

		private Component _skeleton;
		private object _animationState;
		private MethodInfo _setAnimationMethod;
		private MethodInfo _setEmptyAnimationMethod;
		private MethodInfo _addEmptyAnimationMethod;
		private PropertyInfo _trackEntryTimeScaleProp;

		private string _currentAnim0;
		private string _currentAnim1;
		private string _lastOneShotAnim1;
		private float _suppressSnapshotAnim1Until;

		private WakeTriggerDetection _wakeDetector;
		private int _wakeDetectorId;
		private ParticleSystemUtility _scooterParticles;

		public void Initialize(int peerId = 0)
		{
			this._peerId = peerId;
			this._entity = base.GetComponentInChildren<Entity>(true);
			this._rigidbody = base.GetComponent<Rigidbody2D>();
			this._hasSnapshot = false;
			this._snapshotCount = 0;
			this._lastNominalTime = 0f;
			this._deathStarted = false;
			this.IsAlive = true;

			Type skeletonType = Type.GetType("Spine.Unity.SkeletonAnimation, spine-unity") ?? Type.GetType("Spine.Unity.SkeletonAnimation, Assembly-CSharp");

			if (skeletonType != null)
			{
				this._skeleton = base.GetComponentInChildren(skeletonType, true);

				if (this._skeleton != null)
				{
					PropertyInfo stateProp = skeletonType.GetProperty("AnimationState");

					if (stateProp != null)
					{
						this._animationState = stateProp.GetValue(this._skeleton);

						if (this._animationState != null)
						{
							this._setAnimationMethod = this._animationState.GetType().GetMethod("SetAnimation", new Type[] { typeof(int), typeof(string), typeof(bool) });
							this._setEmptyAnimationMethod = this._animationState.GetType().GetMethod("SetEmptyAnimation", new Type[] { typeof(int), typeof(float) });
							this._addEmptyAnimationMethod = this._animationState.GetType().GetMethod("AddEmptyAnimation", new Type[] { typeof(int), typeof(float), typeof(float) });
						}
					}
				}
			}
		}

		public void ConfigureHostCombatProxy(bool isHost, GameObject localPlayerTemplate)
		{
			this.CacheScooterParticles(localPlayerTemplate);

			if (!isHost)
			{
				foreach (WakeTriggerDetection detector in base.GetComponentsInChildren<WakeTriggerDetection>(true))
					DestroyImmediate(detector);

				this._wakeDetector = null;
				this._wakeDetectorId = 0;
				base.gameObject.layer = 2;
				base.gameObject.tag = "Untagged";

				foreach (Collider2D col in base.GetComponentsInChildren<Collider2D>(true))
				{
					if (col != null)
						col.gameObject.tag = "Untagged";
				}
				return;
			}

			int playerLayer = LayerMask.NameToLayer("Player");
			if (playerLayer >= 0)
				base.gameObject.layer = playerLayer;

			base.gameObject.tag = "Player";

			if (this._rigidbody != null)
			{
				this._rigidbody.bodyType = RigidbodyType2D.Kinematic;
				this._rigidbody.simulated = true;
				this._rigidbody.useFullKinematicContacts = true;
			}

			// Ensure all non-trigger body colliders sit on Player layer/tag and expose IDamageable
			Collider2D[] remoteCols = base.GetComponentsInChildren<Collider2D>(true);
			for (int i = 0; i < remoteCols.Length; i++)
			{
				Collider2D col = remoteCols[i];
				if (col == null || col.GetComponent<WakeTriggerDetection>() != null)
					continue;

				if (!col.isTrigger)
				{
					col.enabled = true;
					if (playerLayer >= 0)
						col.gameObject.layer = playerLayer;
					col.gameObject.tag = "Player";

					if (col.gameObject != base.gameObject && col.GetComponent<IDamageable>() == null)
					{
						RemoteDiverHitboxProxy proxy = col.gameObject.AddComponent<RemoteDiverHitboxProxy>();
						proxy.Owner = this;
					}
				}
			}

			if (localPlayerTemplate != null)
			{
				Collider2D[] localCols = localPlayerTemplate.GetComponentsInChildren<Collider2D>(true);
				for (int i = 0; i < localCols.Length; i++)
				{
					if (localCols[i] == null) continue;
					for (int j = 0; j < remoteCols.Length; j++)
					{
						if (remoteCols[j] == null) continue;
						Physics2D.IgnoreCollision(localCols[i], remoteCols[j], true);
					}
				}
			}

			this._wakeDetector = base.GetComponentInChildren<WakeTriggerDetection>(true);
			string wakeSource = "cloned";

			if (this._wakeDetector == null)
			{
				WakeTriggerDetection sceneDetector = UnityEngine.Object.FindAnyObjectByType<WakeTriggerDetection>(FindObjectsInactive.Include);
				GameObject wakeObj = new GameObject("RemoteWakeDetector");
				wakeObj.transform.SetParent(base.transform, false);
				wakeObj.transform.localPosition = Vector3.zero;
				wakeObj.layer = sceneDetector != null ? sceneDetector.gameObject.layer : (playerLayer >= 0 ? playerLayer : 0);

				Collider2D srcCol = sceneDetector != null ? sceneDetector.GetComponent<Collider2D>() : null;
				if (srcCol is CircleCollider2D srcCircle)
				{
					CircleCollider2D dst = wakeObj.AddComponent<CircleCollider2D>();
					dst.radius = srcCircle.radius;
					dst.offset = srcCircle.offset;
					dst.isTrigger = true;
					wakeSource = $"circle(r={srcCircle.radius:F1},layer={wakeObj.layer})";
				}
				else if (srcCol is BoxCollider2D srcBox)
				{
					BoxCollider2D dst = wakeObj.AddComponent<BoxCollider2D>();
					dst.size = srcBox.size;
					dst.offset = srcBox.offset;
					dst.isTrigger = true;
					wakeSource = $"box({srcBox.size.x:F1}x{srcBox.size.y:F1},layer={wakeObj.layer})";
				}
				else
				{
					CircleCollider2D dst = wakeObj.AddComponent<CircleCollider2D>();
					dst.radius = 35f;
					dst.isTrigger = true;
					wakeSource = $"fallback(r=35,layer={wakeObj.layer})";
				}

				this._wakeDetector = wakeObj.AddComponent<WakeTriggerDetection>();
			}

			if (this._wakeDetector != null)
			{
				this._wakeDetector.enabled = true;
				this._wakeDetectorId = this._wakeDetector.GetInstanceID();
				Collider2D wakeCol = this._wakeDetector.GetComponent<Collider2D>();
				if (wakeCol != null)
					wakeCol.enabled = true;
			}

			if (Plugin.VerboseEnemySyncLogs)
			{
				BepInEx.Logging.Logger.CreateLogSource(PluginInfo.NAME + ".RemoteDiver")
					.LogInfo($"[Host] Configured combat/wake proxy for peer {this._peerId}: layer={base.gameObject.layer}, wake={wakeSource}.");
			}
		}

		private void CacheScooterParticles(GameObject localPlayerTemplate)
		{
			if (localPlayerTemplate == null)
				return;

			PlayerController localPc = localPlayerTemplate.GetComponent<PlayerController>();
			if (localPc == null)
				return;

			ParticleSystemUtility templateUtil = AccessTools.Field(typeof(PlayerController), "_scooterParticuleUtility")
				?.GetValue(localPc) as ParticleSystemUtility;
			if (templateUtil == null)
				return;

			ParticleSystemUtility[] srcUtils = localPlayerTemplate.GetComponentsInChildren<ParticleSystemUtility>(true);
			ParticleSystemUtility[] dstUtils = base.GetComponentsInChildren<ParticleSystemUtility>(true);
			int idx = Array.IndexOf(srcUtils, templateUtil);
			if (idx >= 0 && idx < dstUtils.Length)
				this._scooterParticles = dstUtils[idx];
		}

		public void SetScooterParticles(int perDist, int overTime)
		{
			if (this._scooterParticles == null)
				return;

			if (!this._scooterParticles.gameObject.activeSelf && (perDist > 0 || overTime > 0))
				this._scooterParticles.gameObject.SetActive(true);

			this._scooterParticles.SetEmissionPerDist(Mathf.Max(0, perDist));
			this._scooterParticles.SetEmissionOverTime(Mathf.Max(0, overTime));
		}

		private void ReleaseHostCombatProxy()
		{
			base.gameObject.layer = 2;
			foreach (RemoteDiverHitboxProxy proxy in base.GetComponentsInChildren<RemoteDiverHitboxProxy>(true))
			{
				if (proxy != null)
					proxy.gameObject.layer = 2;
			}

			if (this._wakeDetector != null)
			{
				this._wakeDetector.enabled = false;
				Collider2D wakeCol = this._wakeDetector.GetComponent<Collider2D>();
				if (wakeCol != null)
					wakeCol.enabled = false;
			}

			if (this._wakeDetectorId != 0)
			{
				int id = this._wakeDetectorId;
				this._wakeDetectorId = 0;
				EnemyCoopSyncPatches.OnHostWakeDetectorRemoved(id);
			}
		}

		public void ReceiveDamage(int value, EntityAttributeID damagedAttribute, IDamageSource source)
		{
			this.ReceiveDamage(value, damagedAttribute, source, false);
		}

		public void ReceiveDamage(int value, EntityAttributeID damagedAttribute, IDamageSource source, bool ignoreResistance)
		{
			NetworkManager net = NetworkManager.Instance;
			if (net == null || !net.IsConnected || !net.IsHost || !this.IsAlive || this._peerId <= 0)
				return;

			CombatSyncManager.Instance?.SendMonsterDamageToPlayer(
				this._peerId,
				value,
				damagedAttribute,
				source,
				ignoreResistance);
		}

		public void PlayOneShotTrack1Anim(string animName, float timeScale = 1f)
		{
			if (this._deathStarted || !this.IsAlive || string.IsNullOrEmpty(animName))
				return;

			if (this._animationState == null || this._setAnimationMethod == null)
				return;

			try
			{
				object trackEntry = this._setAnimationMethod.Invoke(this._animationState, new object[] { 1, animName, false });
				if (trackEntry != null)
				{
					if (this._trackEntryTimeScaleProp == null)
						this._trackEntryTimeScaleProp = trackEntry.GetType().GetProperty("TimeScale");

					float clampedScale = Mathf.Clamp(timeScale > 0.01f ? timeScale : 1f, 0.1f, 5f);
					this._trackEntryTimeScaleProp?.SetValue(trackEntry, clampedScale);
				}

				this._addEmptyAnimationMethod?.Invoke(this._animationState, new object[] { 1, 0.1f, 0f });

				this._currentAnim1 = animName;
				this._lastOneShotAnim1 = animName;
				this._suppressSnapshotAnim1Until = Time.time + 0.6f;
			}
			catch { }
		}

		public void Die(IDamageSource source)
		{
			this.StartDeath("dead", this._lastVelocity);
		}

		public void SetSkin(string skinId)
		{
			if (string.IsNullOrEmpty(skinId) || this._skeleton == null)
				return;

			try
			{
				PropertyInfo skeletonProp = this._skeleton.GetType().GetProperty("Skeleton");
				object skel = skeletonProp?.GetValue(this._skeleton);

				if (skel != null)
				{
					MethodInfo setSkin = skel.GetType().GetMethod("SetSkin", new Type[] { typeof(string) });
					setSkin?.Invoke(skel, new object[] { skinId });
				}
			}
			catch { }
		}

		public void ApplySnapshot(DiverSnapshotMessage snapshot)
		{
			Vector2 targetPosition = new Vector2(snapshot.PosX, snapshot.PosY);
			Quaternion targetRotation = Quaternion.Euler(0f, 0f, snapshot.RotZ);
			bool wasAlive = this.IsAlive;

			this.CurrentHealth = snapshot.Health;
			this.IsAlive = snapshot.IsDead ? false : snapshot.Health > 0;

			float now = Time.unscaledTime;
			if (!this._hasSnapshot)
			{
				base.transform.position = targetPosition;
				base.transform.rotation = targetRotation;
				this._hasSnapshot = true;
				this._snapshotCount = 0;
				this._lastNominalTime = now;
			}

			this._lastVelocity = new Vector2(snapshot.VelX, snapshot.VelY);

			if (!this._deathStarted)
			{
				float nominalTime;
				if (this._snapshotCount == 0)
				{
					nominalTime = now;
					this._hasSmoothedPos = false;
				}
				else
				{
					nominalTime = this._lastNominalTime + DiveSyncManager.SendIntervalSeconds;
					float drift = now - nominalTime;
					if (Mathf.Abs(drift) > 0.25f)
						nominalTime = now;
					else
						nominalTime += drift * 0.12f;

					if (nominalTime <= this._lastNominalTime + 0.005f)
						nominalTime = this._lastNominalTime + 0.005f;
				}

				if ((targetPosition - (Vector2)base.transform.position).sqrMagnitude > 36f)
				{
					this._snapshotCount = 0;
					base.transform.position = targetPosition;
					base.transform.rotation = targetRotation;
					nominalTime = now;
				}

				this._lastNominalTime = nominalTime;
				this.InsertSnapshotFrame(nominalTime, targetPosition, this._lastVelocity, snapshot.RotZ);
			}

			if (wasAlive && !this.IsAlive)
			{
				base.transform.position = targetPosition;
				base.transform.rotation = targetRotation;
				this.StartDeath(
					string.IsNullOrEmpty(snapshot.DeathAnimation) ? "dead" : snapshot.DeathAnimation,
					this._lastVelocity
				);
			}

			if (this._entity != null)
			{
				this._entity.SetAttributeValue(EntityAttributeID.HEALTH, snapshot.Health);
				this._entity.SetAttributeValue(EntityAttributeID.OXYGEN, snapshot.Oxygen);
			}

			Vector3 scale = base.transform.localScale;
			scale.y = snapshot.ScaleY == 0f ? scale.y : snapshot.ScaleY;
			base.transform.localScale = scale;

			if (!this._deathStarted && this._animationState != null && this._setAnimationMethod != null)
			{
				if (snapshot.Anim0 != this._currentAnim0 && !string.IsNullOrEmpty(snapshot.Anim0))
				{
					this._setAnimationMethod.Invoke(this._animationState, new object[] { 0, snapshot.Anim0, true });
					this._currentAnim0 = snapshot.Anim0;
				}

				bool oneShotActive = Time.time < this._suppressSnapshotAnim1Until &&
					(string.IsNullOrEmpty(snapshot.Anim1) || string.Equals(snapshot.Anim1, this._lastOneShotAnim1, StringComparison.Ordinal));

				if (!oneShotActive && snapshot.Anim1 != this._currentAnim1)
				{
					if (string.IsNullOrEmpty(snapshot.Anim1))
					{
						if (this._setEmptyAnimationMethod != null)
							this._setEmptyAnimationMethod.Invoke(this._animationState, new object[] { 1, 0.2f });
					}
					else
					{
						this._setAnimationMethod.Invoke(this._animationState, new object[] { 1, snapshot.Anim1, true });
					}

					this._currentAnim1 = snapshot.Anim1;
				}
			}

			this.UpdateWaypoint(snapshot);
		}

		private void StartDeath(string animationName, Vector2 initialVelocity)
		{
			if (this._deathStarted)
				return;

			this._deathStarted = true;
			this.IsAlive = false;
			this._currentAnim0 = animationName;
			this._currentAnim1 = string.Empty;

			if (this._rigidbody != null)
			{
				this._rigidbody.position = base.transform.position;
				this._rigidbody.rotation = base.transform.eulerAngles.z;
				this._rigidbody.bodyType = RigidbodyType2D.Dynamic;
				this._rigidbody.simulated = true;
				this._rigidbody.gravityScale = 0.1f;
				this._rigidbody.linearVelocity = initialVelocity;
			}

			foreach (Collider2D collider in base.GetComponentsInChildren<Collider2D>(true))
			{
				if (!collider.isTrigger)
					collider.enabled = true;
			}

			this.ReleaseHostCombatProxy();
			this.SetScooterParticles(0, 0);

			if (this._waypoint != null)
				this._waypoint.Toggle(false);

			if (this._animationState != null && this._setAnimationMethod != null)
			{
				try
				{
					this._setAnimationMethod.Invoke(this._animationState, new object[]
					{
						0,
						string.IsNullOrEmpty(animationName) ? "dead" : animationName,
						false
					});
				}
				catch { }
			}

			if (this._animationState != null && this._setEmptyAnimationMethod != null)
			{
				try
				{
					this._setEmptyAnimationMethod.Invoke(this._animationState, new object[] { 1, 0.1f });
				}
				catch { }
			}
		}

		private void UpdateWaypoint(DiverSnapshotMessage snapshot)
		{
			if (string.IsNullOrEmpty(this._playerName) && !string.IsNullOrEmpty(snapshot.PlayerName))
				this._playerName = snapshot.PlayerName;

			if (this._waypoint == null && SingletonObjectPool<DivingWaypointManager, DivingWaypoint>.HasInstance())
			{
				string label = !string.IsNullOrEmpty(this._playerName) ? this._playerName : $"Player {this._peerId}";
				Sprite icon = GetWaypointSprite();

				if (icon != null)
					this._waypoint = SingletonObjectPool<DivingWaypointManager, DivingWaypoint>.Instance.DisplayWaypoint(icon, label, this.transform);
			}

			if (this._waypoint != null)
				this._waypoint.Toggle(this.IsAlive);
		}

		private static Sprite GetWaypointSprite()
		{
			DeadDiverManager mgr = UnityEngine.Object.FindAnyObjectByType<DeadDiverManager>();

			if (mgr != null)
			{
				Sprite s = AccessTools.Field(typeof(DeadDiverManager), "_deadDiverWaypointSprite")?.GetValue(mgr) as Sprite;
				if (s != null)
					return s;
			}

			return Resources.Load<Sprite>("Sprites/UI/Waypoint_Player") ?? Resources.Load<Sprite>("Sprites/UI/Waypoint_Default");
		}

		private void InsertSnapshotFrame(float nominalTime, Vector2 pos, Vector2 vel, float rotZ)
		{
			if (this._snapshotCount == SnapshotBufferSize)
			{
				for (int i = 1; i < SnapshotBufferSize; i++)
					this._snapshotBuffer[i - 1] = this._snapshotBuffer[i];
				this._snapshotCount = SnapshotBufferSize - 1;
			}

			this._snapshotBuffer[this._snapshotCount++] = new DiverSnapshotFrame
			{
				NominalTime = nominalTime,
				Pos = pos,
				Vel = vel,
				RotZ = rotZ
			};
		}

		private void Update()
		{
			if (!this._hasSnapshot || this._deathStarted || this._snapshotCount == 0)
				return;

			float renderTime = Time.unscaledTime - InterpolationBackTimeSeconds;
			Vector2 pos;
			float rotZ;

			if (this._snapshotCount == 1 || renderTime <= this._snapshotBuffer[0].NominalTime)
			{
				pos = this._snapshotBuffer[0].Pos;
				rotZ = this._snapshotBuffer[0].RotZ;
			}
			else if (renderTime >= this._snapshotBuffer[this._snapshotCount - 1].NominalTime)
			{
				DiverSnapshotFrame newest = this._snapshotBuffer[this._snapshotCount - 1];
				float extra = Mathf.Min(renderTime - newest.NominalTime, MaxExtrapolationSeconds);
				float damped = extra * (1f - 0.5f * (extra / MaxExtrapolationSeconds));
				pos = newest.Pos + newest.Vel * damped;
				rotZ = newest.RotZ;
			}
			else
			{
				int upper = 1;
				while (upper < this._snapshotCount - 1 && this._snapshotBuffer[upper].NominalTime < renderTime)
					upper++;

				DiverSnapshotFrame a = this._snapshotBuffer[upper - 1];
				DiverSnapshotFrame b = this._snapshotBuffer[upper];
				float dt = b.NominalTime - a.NominalTime;
				float t = dt > 0.0001f ? Mathf.Clamp01((renderTime - a.NominalTime) / dt) : 1f;

				pos = EvaluateClampedHermite(a.Pos, a.Vel, b.Pos, b.Vel, dt, t);
				rotZ = Mathf.LerpAngle(a.RotZ, b.RotZ, t);
			}

			if (!this._hasSmoothedPos || (pos - this._smoothedPos).sqrMagnitude > 16f)
			{
				this._smoothedPos = pos;
				this._smoothedRotZ = rotZ;
				this._hasSmoothedPos = true;
			}
			else
			{
				float smoothT = 1f - Mathf.Exp(-24f * Mathf.Max(0.0001f, Time.unscaledDeltaTime));
				this._smoothedPos = Vector2.Lerp(this._smoothedPos, pos, smoothT);
				this._smoothedRotZ = Mathf.LerpAngle(this._smoothedRotZ, rotZ, smoothT);
			}

			base.transform.position = new Vector3(this._smoothedPos.x, this._smoothedPos.y, base.transform.position.z);
			base.transform.rotation = Quaternion.Euler(0f, 0f, this._smoothedRotZ);

			if (this._rigidbody != null && this._rigidbody.bodyType == RigidbodyType2D.Kinematic)
			{
				if (this._rigidbody.interpolation != RigidbodyInterpolation2D.None)
					this._rigidbody.interpolation = RigidbodyInterpolation2D.None;
				this._rigidbody.position = base.transform.position;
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

		private void OnDisable()
		{
			this.ReleaseHostCombatProxy();
			this.SetScooterParticles(0, 0);

			if (this._waypoint != null)
				this._waypoint.Toggle(false);
		}

		private void OnDestroy()
		{
			this.ReleaseHostCombatProxy();
			this.SetScooterParticles(0, 0);

			if (this._waypoint != null)
			{
				this._waypoint.Toggle(false);
				this._waypoint = null;
			}
		}
	}

	internal sealed class RemoteDiverHitboxProxy : MonoBehaviour, IDamageable
	{
		public RemoteDiverController Owner;

		public void ReceiveDamage(int value, EntityAttributeID damagedAttribute, IDamageSource source)
		{
			this.Owner?.ReceiveDamage(value, damagedAttribute, source, false);
		}

		public void ReceiveDamage(int value, EntityAttributeID damagedAttribute, IDamageSource source, bool ignoreResistance)
		{
			this.Owner?.ReceiveDamage(value, damagedAttribute, source, ignoreResistance);
		}

		public void Die(IDamageSource source)
		{
			this.Owner?.Die(source);
		}
	}
}