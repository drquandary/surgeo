using System;
using System.Collections.Generic;
using UnityEngine;

namespace Surgeo.Runtime
{
    /// <summary>
    /// A physical hand: a wrist rigidbody that follows the tracked wrist with a velocity controller and five finger
    /// chains of ConfigurableJoints whose drives follow the tracked joint rotations. Built on the first tracked frame
    /// (bone lengths come from the tracking data) by <see cref="PhysicsHandBuilder"/>. Never teleports except when
    /// farther than the snap distance from the tracked pose.
    /// </summary>
    [DefaultExecutionOrder(-50)]
    public class PhysicsHand : MonoBehaviour
    {
        public Handedness Handedness = Handedness.Right;
        public PhysicsHandSettings Settings;
        [Tooltip("Optional XR origin, stored for reference by the builder.")]
        public Transform XROrigin;
        [Tooltip("Build the rigidbodies automatically on the first tracked frame.")]
        public bool AutoBuild = true;
        [Tooltip("Build at Start from the procedural layout at this transform's pose when no tracking is available yet.")]
        public bool BuildWithoutTracking = false;

        [Header("Built parts (filled by the builder)")]
        public Rigidbody WristBody;
        public Transform PalmCollider;
        public PhysicsFinger[] Fingers;

        HandTrackingData _tracked;
        bool _built;
        bool _snapLogged;
        int _snapCount;
        float _gripStrength;
        readonly HashSet<Collider> _ownColliders = new HashSet<Collider>();
        readonly List<Rigidbody> _bodies = new List<Rigidbody>(20);
        HandContactTracker _contacts;
        GraspDetector _grasp;
        PhysicsGrabConstraint _grabConstraint;
        Quaternion _wristRestOffset = Quaternion.identity;
        bool _trackedThisStep;

        public static readonly List<PhysicsHand> All = new List<PhysicsHand>(2);

        /// <summary>Last tracking sample (world space). Valid after the first successful TryGet.</summary>
        public HandTrackingData Tracked => _tracked;
        public bool IsTracking { get; private set; }
        /// <summary>0..1, mean finger curl weighted toward fingers that touch something.</summary>
        public float GripStrength => _gripStrength;
        public HandContactTracker Contacts => _contacts;
        public GraspDetector Grasp => _grasp;
        public PhysicsGrabConstraint GrabConstraint => _grabConstraint;
        public bool IsBuilt => _built;
        public int SnapCount => _snapCount;
        public IReadOnlyList<Rigidbody> Bodies => _bodies;
        public PhysicsHandSettings EffectiveSettings => Settings != null ? Settings : PhysicsHandSettings.Default;

        public Vector3 PalmCenter => PalmCollider != null ? PalmCollider.position : (WristBody != null ? WristBody.position : transform.position);
        /// <summary>Unit vector out of the palm (the palm box is built with its local up pointing out of the back of the hand).</summary>
        public Vector3 PalmNormal => PalmCollider != null ? -PalmCollider.up : -transform.up;
        public Vector3 PalmForward => PalmCollider != null ? PalmCollider.forward : transform.forward;

        public event Action<PhysicsHand> Built;
        public event Action<PhysicsHand> Snapped;

        public static void Build(PhysicsHand hand, Transform xrOrigin) => PhysicsHandBuilder.Build(hand, xrOrigin);

        void Awake()
        {
            _tracked = HandTrackingData.Create(Handedness);
            _grasp = new GraspDetector(EffectiveSettings);
            _grabConstraint = GetComponent<PhysicsGrabConstraint>();
            if (_grabConstraint == null) _grabConstraint = gameObject.AddComponent<PhysicsGrabConstraint>();
        }

        void OnEnable() { if (!All.Contains(this)) All.Add(this); }
        void OnDisable() { All.Remove(this); }

        void Start()
        {
            if (_built) return;
            if (WristBody != null)
            {
                // Parts saved with the scene: adopt them.
                PhysicsHandBuilder.Build(this, XROrigin);
                return;
            }
            if (BuildWithoutTracking)
            {
                HandTrackingHub.TryGet(Handedness, ref _tracked);
                PhysicsHandBuilder.Build(this, XROrigin);
            }
        }

        /// <summary>Called by the builder once the rigidbodies exist.</summary>
        internal void OnBuilt(HandContactTracker aggregate, Quaternion wristRestOffset)
        {
            _contacts = aggregate;
            _wristRestOffset = wristRestOffset;
            _built = true;
            _ownColliders.Clear();
            _bodies.Clear();
            var cols = GetComponentsInChildren<Collider>(true);
            for (int i = 0; i < cols.Length; i++) _ownColliders.Add(cols[i]);
            var rbs = GetComponentsInChildren<Rigidbody>(true);
            for (int i = 0; i < rbs.Length; i++) _bodies.Add(rbs[i]);
            Built?.Invoke(this);
        }

        public bool OwnsCollider(Collider c) => c != null && _ownColliders.Contains(c);

        public Transform FingerTip(FingerId finger)
        {
            if (Fingers == null || (int)finger >= Fingers.Length || Fingers[(int)finger] == null) return null;
            var f = Fingers[(int)finger];
            return f.TipTransform != null ? f.TipTransform : (f.Distal != null ? f.Distal.transform : null);
        }

        public Vector3 FingerTipPosition(FingerId finger)
        {
            Transform t = FingerTip(finger);
            if (t != null) return t.position;
            return _tracked.Joints != null ? _tracked.TipPosition(finger) : transform.position;
        }

        void FixedUpdate()
        {
            long fcStart = Surgeo.Runtime.FrameCost.Begin();
            try
            {
                _trackedThisStep = HandTrackingHub.TryGet(Handedness, ref _tracked) && _tracked.IsTracked;
                IsTracking = _trackedThisStep;
    
                if (!_built)
                {
                    if (AutoBuild && _trackedThisStep) PhysicsHandBuilder.Build(this, XROrigin);
                    if (!_built) return;
                }
    
                float dt = Time.fixedDeltaTime;
                var s = EffectiveSettings;
    
                if (_trackedThisStep)
                {
                    DriveWrist(s, dt);
                    DriveFingers(s, false);
                }
                else
                {
                    // Keep the last pose: hold position, relax the finger drives.
                    WristBody.linearVelocity = Vector3.zero;
                    WristBody.angularVelocity = Vector3.zero;
                    DriveFingers(s, true);
                }
                UpdateGrip();
            }
            finally { Surgeo.Runtime.FrameCost.End("Script PhysicsHand FixedUpdate", fcStart); }
        }

        void DriveWrist(PhysicsHandSettings s, float dt)
        {
            Vector3 targetPos = _tracked.Wrist.position;
            Quaternion targetRot = _tracked.Wrist.rotation * _wristRestOffset;
            Vector3 error = targetPos - WristBody.position;
            float dist = error.magnitude;
            if (dist > s.SnapDistance)
            {
                Snap(targetPos, targetRot);
                return;
            }
            Vector3 v = error / dt * s.WristPositionGain;
            float maxSpeed = Mathf.Max(0.01f, s.MaxWristSpeed);
            if (v.sqrMagnitude > maxSpeed * maxSpeed) v = v.normalized * maxSpeed;
            WristBody.linearVelocity = v;

            Vector3 w = ConfigurableJointMath.AngularVelocityToward(WristBody.rotation, targetRot, dt) * s.WristRotationGain;
            float maxAng = Mathf.Max(0.01f, s.MaxWristAngularSpeed);
            if (w.sqrMagnitude > maxAng * maxAng) w = w.normalized * maxAng;
            WristBody.angularVelocity = w;
        }

        /// <summary>Teleports every bone so the wrist lands on the target pose (only used beyond the snap distance).</summary>
        public void Snap(Vector3 targetPos, Quaternion targetRot)
        {
            Quaternion dRot = targetRot * Quaternion.Inverse(WristBody.rotation);
            Vector3 wristPos = WristBody.position;
            for (int i = 0; i < _bodies.Count; i++)
            {
                Rigidbody rb = _bodies[i];
                if (rb == null) continue;
                Vector3 rel = rb.position - wristPos;
                rb.position = targetPos + dRot * rel;
                rb.rotation = dRot * rb.rotation;
                rb.linearVelocity = Vector3.zero;
                rb.angularVelocity = Vector3.zero;
            }
            _snapCount++;
            if (!_snapLogged)
            {
                _snapLogged = true;
                Debug.Log("[Surgeo] PhysicsHand " + Handedness + " snapped to the tracked pose (distance above " + EffectiveSettings.SnapDistance + " m). Further snaps are counted silently.");
            }
            Snapped?.Invoke(this);
        }

        void DriveFingers(PhysicsHandSettings s, bool relaxed)
        {
            if (Fingers == null) return;
            float spring = s.FingerDriveSpring * (relaxed ? s.RelaxedDriveFactor : 1f);
            Pose[] joints = _tracked.Joints;
            Quaternion wristRot = _tracked.Wrist.rotation;
            for (int f = 0; f < Fingers.Length; f++)
            {
                PhysicsFinger finger = Fingers[f];
                if (finger == null || finger.Joints == null) continue;
                finger.Curl = _tracked.FingerCurl != null ? _tracked.FingerCurl[f] : 0f;
                for (int j = 0; j < finger.Joints.Length; j++)
                {
                    ConfigurableJoint joint = finger.Joints[j];
                    if (joint == null) continue;
                    var drive = joint.slerpDrive;
                    if (drive.positionSpring != spring)
                    {
                        drive.positionSpring = spring;
                        drive.positionDamper = s.FingerDriveDamper;
                        drive.maximumForce = s.FingerDriveMaxForce;
                        joint.slerpDrive = drive;
                    }
                    if (relaxed || joints == null) continue;
                    // Target: this bone relative to its connected body, both taken from the tracked frames so the
                    // finger shape does not depend on how far the physical wrist lags behind.
                    Quaternion parent = j == 0 ? wristRot * _wristRestOffset : joints[(int)finger.BoneJoints[j - 1]].rotation * finger.FrameOffset;
                    Quaternion child = joints[(int)finger.BoneJoints[j]].rotation * finger.FrameOffset;
                    Quaternion targetLocal = ConfigurableJointMath.Relative(parent, child);
                    ConfigurableJointMath.SetTargetRotationLocal(joint, targetLocal, finger.RestLocal[j]);
                }
            }
        }

        void UpdateGrip()
        {
            if (Fingers == null || _tracked.FingerCurl == null) { _gripStrength = 0f; return; }
            float sum = 0f, weight = 0f;
            for (int f = 0; f < Fingers.Length; f++)
            {
                PhysicsFinger finger = Fingers[f];
                bool touching = false;
                if (finger != null && finger.Trackers != null)
                {
                    for (int t = 0; t < finger.Trackers.Length && !touching; t++)
                        touching = finger.Trackers[t] != null && finger.Trackers[t].Count > 0;
                    finger.InContact = touching;
                }
                float w = touching ? 1f : 0.25f;
                sum += _tracked.FingerCurl[f] * w;
                weight += w;
            }
            _gripStrength = weight > 0f ? Mathf.Clamp01(sum / weight) : 0f;
        }

        /// <summary>Removes the built rigidbodies (the hand rebuilds on the next tracked frame when AutoBuild is on).</summary>
        public void Teardown()
        {
            if (!_built) return;
            _built = false;
            if (_grabConstraint != null) _grabConstraint.ForceRelease();
            var children = new List<Transform>();
            for (int i = 0; i < transform.childCount; i++) children.Add(transform.GetChild(i));
            for (int i = 0; i < children.Count; i++) Destroy(children[i].gameObject);
            WristBody = null; PalmCollider = null; Fingers = null; _contacts = null;
            _ownColliders.Clear(); _bodies.Clear();
        }
    }
}
