using System;
using System.Collections.Generic;
using UnityEngine;

namespace Surgeo.Runtime
{
    /// <summary>
    /// Forceps: two jaw rigidbodies hinged to the handle body. The squeeze of the holding hand (index and thumb curl,
    /// or the pinch strength) drives the hinge springs toward OpenAngle * (1 - Squeeze). When both jaw tips touch the
    /// same collider (rigid) or are within TipProximity of particles of the same soft body, the jaws grip: a FixedJoint
    /// from JawA to the rigidbody, or a SoftBodyGrabConstraint anchored at JawTipA (boundary particles included, so
    /// wound edges can be held). Released when the squeeze drops below ReleaseSqueeze, the joint breaks or the
    /// attachment force exceeds BreakForce. Hinge joints are created at Awake when the jaws have none.
    /// </summary>
    public class ForcepsTool : SurgicalTool
    {
        [Header("Jaws")]
        public Rigidbody JawA;
        public Rigidbody JawB;
        public Transform JawTipA;
        public Transform JawTipB;
        [Tooltip("Hinge angle (degrees) of each jaw when fully open.")]
        public float OpenAngle = 25f;
        [Tooltip("Hinge axis in the handle's local space (used when creating hinges).")]
        public Vector3 HingeAxisLocal = Vector3.right;
        [Tooltip("Sign of the opening rotation of jaw A / jaw B around the hinge axis.")]
        public float JawADirection = 1f;
        public float JawBDirection = -1f;
        public float JawSpring = 50f;
        public float JawDamper = 2f;

        [Header("Grip")]
        [Tooltip("Squeeze above which the jaws can grip.")]
        public float GripSqueeze = 0.6f;
        [Tooltip("Squeeze below which a grip is released.")]
        public float ReleaseSqueeze = 0.3f;
        [Tooltip("Distance (m) from a jaw tip to the nearest particle that counts as touching a soft body.")]
        public float TipProximity = 0.01f;
        public float SoftAttachRadius = 0.008f;
        public float SoftAttachCompliance = 1e-6f;
        public float BreakForce = 150f;
        public float BreakTorque = 30f;

        HingeJoint _hingeA, _hingeB;
        HandContactTracker _trackerA, _trackerB;
        FixedJoint _fixed;
        SoftBodyGrabConstraint _soft;
        int _ownerId;
        float _squeezeOverride = -1f;
        readonly List<int> _scratch = new List<int>(32);
        JointBreakRelay _relay;
        bool _jointBroke;

        /// <summary>0 open .. 1 closed.</summary>
        public float Squeeze { get; private set; }
        public bool IsGripping { get; private set; }
        public Rigidbody GrippedRigid { get; private set; }
        public SoftBodyObject GrippedSoft { get; private set; }
        public float EstimatedForce { get; private set; }
        public Vector3 GripCenter { get; private set; }
        public int OwnerId => _ownerId;

        public event Action<ForcepsTool> Gripped;
        public event Action<ForcepsTool> GripReleased;

        protected override void Awake()
        {
            base.Awake();
            Kind = SurgicalToolKind.Forceps;
            _ownerId = GrabOwnerIds.Next();
            if (JawA != null) { _hingeA = EnsureHinge(JawA, JawADirection); _trackerA = EnsureTracker(JawA); }
            if (JawB != null) { _hingeB = EnsureHinge(JawB, JawBDirection); _trackerB = EnsureTracker(JawB); }
            if (JawTipA == null && JawA != null) JawTipA = JawA.transform;
            if (JawTipB == null && JawB != null) JawTipB = JawB.transform;
            IgnoreOwnParts();
        }

        HingeJoint EnsureHinge(Rigidbody jaw, float direction)
        {
            HingeJoint hinge = jaw.GetComponent<HingeJoint>();
            if (hinge == null)
            {
                hinge = jaw.gameObject.AddComponent<HingeJoint>();
                Vector3 axisWorld = Body != null ? Body.transform.TransformDirection(HingeAxisLocal) : transform.TransformDirection(HingeAxisLocal);
                hinge.axis = jaw.transform.InverseTransformDirection(axisWorld).normalized;
                hinge.anchor = Vector3.zero;
                hinge.autoConfigureConnectedAnchor = true;
                hinge.useLimits = true;
                float lo = Mathf.Min(0f, direction * OpenAngle) - 3f;
                float hi = Mathf.Max(0f, direction * OpenAngle) + 3f;
                hinge.limits = new JointLimits { min = lo, max = hi };
                hinge.enableCollision = false;
                if (Body != null) hinge.connectedBody = Body;
            }
            hinge.useSpring = true;
            hinge.spring = new JointSpring { spring = JawSpring, damper = JawDamper, targetPosition = direction * OpenAngle };
            jaw.useGravity = false;
            jaw.interpolation = RigidbodyInterpolation.Interpolate;
            jaw.collisionDetectionMode = CollisionDetectionMode.ContinuousDynamic;
            return hinge;
        }

        HandContactTracker EnsureTracker(Rigidbody jaw)
        {
            HandContactTracker t = jaw.GetComponent<HandContactTracker>();
            if (t == null) t = jaw.gameObject.AddComponent<HandContactTracker>();
            t.IgnoreBodies = new[] { Body, JawA, JawB };
            return t;
        }

        void IgnoreOwnParts()
        {
            var parts = new List<Rigidbody>(3);
            if (Body != null) parts.Add(Body);
            if (JawA != null) parts.Add(JawA);
            if (JawB != null) parts.Add(JawB);
            for (int i = 0; i < parts.Count; i++)
            {
                var ci = parts[i].GetComponentsInChildren<Collider>();
                for (int k = i + 1; k < parts.Count; k++)
                {
                    var ck = parts[k].GetComponentsInChildren<Collider>();
                    for (int a = 0; a < ci.Length; a++)
                        for (int b = 0; b < ck.Length; b++)
                            if (ci[a].attachedRigidbody == parts[i] && ck[b].attachedRigidbody == parts[k]) Physics.IgnoreCollision(ci[a], ck[b], true);
                }
            }
        }

        /// <summary>Scripted squeeze (tests, automation). A negative value returns control to the holding hand.</summary>
        public void SetSqueeze(float value) { _squeezeOverride = value < 0f ? -1f : Mathf.Clamp01(value); }

        public override void OnReleased(PhysicsHand hand)
        {
            // Dropping the forceps opens them (the object slides out) unless a script drives the squeeze.
            if (!IsHeld && _squeezeOverride < 0f && IsGripping) ReleaseGrip();
        }

        void FixedUpdate()
        {
            long fcStart = Surgeo.Runtime.FrameCost.Begin();
            try
            {
                // Squeeze source.
                if (_squeezeOverride >= 0f) Squeeze = _squeezeOverride;
                else if (IsHeld)
                {
                    float[] curl = Holder.Tracked.FingerCurl;
                    float fromCurl = curl != null ? (curl[(int)FingerId.Thumb] + curl[(int)FingerId.Index]) * 0.5f : 0f;
                    Squeeze = Mathf.Clamp01(Mathf.Max(fromCurl, Holder.Tracked.PinchStrengthIndex));
                }
                else Squeeze = 0f;
    
                float angle = OpenAngle * (1f - Squeeze);
                DriveHinge(_hingeA, JawADirection * angle);
                DriveHinge(_hingeB, JawBDirection * angle);
    
                if (IsGripping)
                {
                    bool drop = Squeeze < ReleaseSqueeze;
                    if (_soft != null)
                    {
                        if (GrippedSoft == null || !_soft.IsAttached) drop = true;
                        else
                        {
                            _soft.Update();
                            EstimatedForce = _soft.EstimatedForce;
                            if (BreakForce > 0f && EstimatedForce > BreakForce) drop = true;
                        }
                    }
                    else
                    {
                        if (GrippedRigid == null || _fixed == null || _jointBroke) drop = true;
                        else
                        {
                            EstimatedForce = _fixed.currentForce.magnitude;
                            if (BreakForce > 0f && EstimatedForce > BreakForce) drop = true;
                        }
                    }
                    if (drop) ReleaseGrip();
                    return;
                }
    
                if (Squeeze < GripSqueeze || JawA == null) return;
                TryGrip();
            }
            finally { Surgeo.Runtime.FrameCost.End("Script ForcepsTool FixedUpdate", fcStart); }
        }

        void DriveHinge(HingeJoint hinge, float target)
        {
            if (hinge == null) return;
            JointSpring spring = hinge.spring;
            if (Mathf.Abs(spring.targetPosition - target) < 0.01f && spring.spring == JawSpring) return;
            spring.spring = JawSpring;
            spring.damper = JawDamper;
            spring.targetPosition = target;
            hinge.spring = spring;
        }

        void TryGrip()
        {
            // Rigid: both jaws touch the same collider that is not one of our parts.
            if (_trackerA != null && _trackerB != null)
            {
                var a = _trackerA.Current;
                var b = _trackerB.Current;
                for (int i = 0; i < a.Count; i++)
                {
                    Rigidbody rb = a[i].OtherBody;
                    if (rb == null || rb.isKinematic) continue;
                    if (SoftBodyLookup.BodyOf(a[i].Other) != null) continue;
                    for (int k = 0; k < b.Count; k++)
                    {
                        if (b[k].Other != a[i].Other) continue;
                        BeginRigid(rb, (a[i].Point + b[k].Point) * 0.5f);
                        return;
                    }
                }
            }
            // Soft: both tips within TipProximity of particles of the same body (or a single jaw forceps: tip A only).
            Vector3 tipA = JawTipA != null ? JawTipA.position : JawA.position;
            SoftBodyObject bodyA = SoftBodyLookup.FindBodyNear(tipA, TipProximity, _scratch, out _);
            if (bodyA == null) return;
            Vector3 center = tipA;
            if (JawTipB != null)
            {
                Vector3 tipB = JawTipB.position;
                if (!SoftBodyLookup.IsNear(bodyA, tipB, TipProximity, _scratch)) return;
                center = (tipA + tipB) * 0.5f;
            }
            BeginSoft(bodyA, center);
        }

        void BeginRigid(Rigidbody target, Vector3 center)
        {
            _fixed = JawA.gameObject.AddComponent<FixedJoint>();
            _fixed.enableCollision = false;
            _fixed.breakForce = BreakForce > 0f ? BreakForce : float.PositiveInfinity;
            _fixed.breakTorque = BreakTorque > 0f ? BreakTorque : float.PositiveInfinity;
            _fixed.connectedBody = target;
            _relay = JawA.GetComponent<JointBreakRelay>();
            if (_relay == null) _relay = JawA.gameObject.AddComponent<JointBreakRelay>();
            _relay.Broke += OnJointBroke;
            _jointBroke = false;
            GrippedRigid = target;
            GrippedSoft = null;
            FinishGrip(center);
        }

        void BeginSoft(SoftBodyObject target, Vector3 center)
        {
            if (!target.IsReady) return;
            Transform anchor = JawTipA != null ? JawTipA : JawA.transform;
            _soft = new SoftBodyGrabConstraint(target, _ownerId);
            if (!_soft.Attach(center, SoftAttachRadius, anchor, SoftAttachCompliance, 0f, false) || !_soft.IsAttached)
            {
                _soft = null;
                return;
            }
            GrippedSoft = target;
            GrippedRigid = null;
            FinishGrip(center);
        }

        void FinishGrip(Vector3 center)
        {
            IsGripping = true;
            GripCenter = center;
            EstimatedForce = 0f;
            Gripped?.Invoke(this);
        }

        void OnJointBroke(float force) { _jointBroke = true; }

        /// <summary>Opens the jaws' hold (no op when not gripping).</summary>
        public void ReleaseGrip()
        {
            if (!IsGripping) return;
            GripReleased?.Invoke(this);
            if (_relay != null) _relay.Broke -= OnJointBroke;
            if (_fixed != null) Destroy(_fixed);
            _fixed = null;
            if (_soft != null) { if (_soft.IsAttached) _soft.Release(); _soft = null; }
            GrippedRigid = null;
            GrippedSoft = null;
            IsGripping = false;
            EstimatedForce = 0f;
        }

        protected override void OnDisable()
        {
            base.OnDisable();
            ReleaseGrip();
        }
    }
}
