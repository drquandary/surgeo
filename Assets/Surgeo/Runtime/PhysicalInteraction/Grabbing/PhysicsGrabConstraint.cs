using System;
using System.Collections.Generic;
using UnityEngine;

namespace Surgeo.Runtime
{
    /// <summary>Forwards OnJointBreak from the GameObject that holds the joint (the wrist body) to listeners.</summary>
    public class JointBreakRelay : MonoBehaviour
    {
        public event Action<float> Broke;
        void OnJointBreak(float breakForce) { Broke?.Invoke(breakForce); }
    }

    /// <summary>
    /// Per hand grab: a temporary ConfigurableJoint from the wrist body to a rigid object, or a SoftBodyGrabConstraint
    /// on a soft body (particles near the grasp centre attached to the anchoring finger tip). Starts when the
    /// <see cref="GraspDetector"/> reports a grasp, releases when it reports none for ReleaseSteps consecutive steps,
    /// when the joint breaks, or when the estimated force exceeds the break force (slip). Both hands may hold the
    /// same rigidbody (each with its own joint); the Type then reads TwoHanded on both.
    /// </summary>
    [RequireComponent(typeof(PhysicsHand))]
    public class PhysicsGrabConstraint : MonoBehaviour
    {
        public static readonly List<PhysicsGrabConstraint> Active = new List<PhysicsGrabConstraint>(2);
        /// <summary>Fired after any hand grabbed something (instance events of every constraint, in one place).</summary>
        public static event Action<PhysicsGrabConstraint> AnyGrabbed;
        /// <summary>Fired before any hand releases (GrabbedBody / GrabbedSoftBody are still valid inside the handler).</summary>
        public static event Action<PhysicsGrabConstraint> AnyReleased;

        [Tooltip("Grabbing disabled while false (the hand still pushes things).")]
        public bool Enabled = true;

        PhysicsHand _hand;
        ConfigurableJoint _joint;
        JointBreakRelay _relay;
        SoftBodyGrabConstraint _soft;
        GraspType _ownType;
        int _noneSteps;
        float _breakForce;
        bool _jointBroke;
        int _ownerId;
        GrabReleaseReason _lastReason;

        public PhysicsHand Hand => _hand;
        public bool IsGrabbing { get; private set; }
        public Rigidbody GrabbedBody { get; private set; }
        public SoftBodyObject GrabbedSoftBody { get; private set; }
        public GraspType Type { get; private set; }
        /// <summary>Joint force (rigid) or attachment force (soft) of the last step, N.</summary>
        public float EstimatedForce { get; private set; }
        public float BreakForce => _breakForce;
        public Vector3 GrabCenter { get; private set; }
        public FingerId AnchorFinger { get; private set; }
        public float GripAtGrab { get; private set; }
        public float GrabTime { get; private set; }
        public GrabReleaseReason LastReleaseReason => _lastReason;
        /// <summary>Owner id used for SoftBodyGrabConstraint attachments of this hand.</summary>
        public int OwnerId => _ownerId;
        public GameObject GrabbedObject => GrabbedBody != null ? GrabbedBody.gameObject : (GrabbedSoftBody != null ? GrabbedSoftBody.gameObject : null);

        public event Action<PhysicsGrabConstraint> Grabbed;
        public event Action<PhysicsGrabConstraint> Released;

        void Awake()
        {
            _hand = GetComponent<PhysicsHand>();
            _ownerId = GrabOwnerIds.Next();
        }

        void OnEnable() { if (!Active.Contains(this)) Active.Add(this); }

        void OnDisable()
        {
            Active.Remove(this);
            if (IsGrabbing) Release(GrabReleaseReason.Forced);
        }

        void FixedUpdate()
        {
            long fcStart = Surgeo.Runtime.FrameCost.Begin();
            try
            {
                if (_hand == null || !_hand.IsBuilt) return;
                GraspDetector detector = _hand.Grasp;
                Rigidbody rigid = null;
                SoftBodyObject soft = null;
                Vector3 center = Vector3.zero;
                GraspType type = Enabled ? detector.Evaluate(_hand, out rigid, out soft, out center) : GraspType.None;
    
                if (!IsGrabbing)
                {
                    if (type == GraspType.None) return;
                    if (rigid != null) BeginRigid(rigid, type, center, detector.LastAnchorFinger);
                    else if (soft != null) BeginSoft(soft, type, center, detector.LastAnchorFinger);
                    return;
                }
    
                // Holding: check the constraint, then the grasp condition.
                if (_soft != null)
                {
                    if (GrabbedSoftBody == null) { Release(GrabReleaseReason.TargetLost); return; }
                    if (!_soft.IsAttached) { Release(GrabReleaseReason.JointBroke); return; }
                    _soft.Update();
                    EstimatedForce = _soft.EstimatedForce;
                    if (_breakForce > 0f && EstimatedForce > _breakForce) { Release(GrabReleaseReason.Slipped); return; }
                }
                else
                {
                    if (GrabbedBody == null) { Release(GrabReleaseReason.TargetLost); return; }
                    if (_jointBroke || _joint == null) { Release(GrabReleaseReason.JointBroke); return; }
                    EstimatedForce = _joint.currentForce.magnitude;
                    if (_breakForce > 0f && EstimatedForce > _breakForce) { Release(GrabReleaseReason.Slipped); return; }
                }
    
                bool sameTarget = type != GraspType.None && ((GrabbedBody != null && rigid == GrabbedBody) || (GrabbedSoftBody != null && soft == GrabbedSoftBody));
                if (!sameTarget)
                {
                    _noneSteps++;
                    int releaseSteps = Mathf.Max(1, _hand.EffectiveSettings.ReleaseSteps);
                    if (_noneSteps >= releaseSteps) { Release(GrabReleaseReason.Opened); return; }
                }
                else
                {
                    _noneSteps = 0;
                    if (type != _ownType && type != GraspType.TwoHanded) _ownType = type;
                }
                UpdateTwoHanded();
            }
            finally { Surgeo.Runtime.FrameCost.End("Script PhysicsGrabConstraint FixedUpdate", fcStart); }
        }

        void BeginRigid(Rigidbody target, GraspType type, Vector3 center, FingerId anchor)
        {
            GrabbableRigid marker = target.GetComponent<GrabbableRigid>();
            if (marker != null)
            {
                if (!marker.Grabbable) return;
                if (!marker.AllowTwoHanded && OtherHolderOf(target, null) != null) return;
            }
            PhysicsHandSettings s = _hand.EffectiveSettings;
            float grip = Mathf.Clamp(_hand.GripStrength, 0.25f, 1f);
            float baseForce = marker != null ? marker.BreakForce : s.BreakForcePerGrip;
            _breakForce = baseForce * grip;

            Rigidbody wrist = _hand.WristBody;
            _joint = wrist.gameObject.AddComponent<ConfigurableJoint>();
            _joint.configuredInWorldSpace = false;
            _joint.anchor = wrist.transform.InverseTransformPoint(center);
            _joint.autoConfigureConnectedAnchor = true;
            _joint.xMotion = ConfigurableJointMotion.Locked;
            _joint.yMotion = ConfigurableJointMotion.Locked;
            _joint.zMotion = ConfigurableJointMotion.Locked;
            _joint.angularXMotion = ConfigurableJointMotion.Locked;
            _joint.angularYMotion = ConfigurableJointMotion.Locked;
            _joint.angularZMotion = ConfigurableJointMotion.Locked;
            _joint.enableCollision = false;
            _joint.projectionMode = JointProjectionMode.PositionAndRotation;
            _joint.projectionDistance = 0.01f;
            _joint.projectionAngle = 5f;
            _joint.breakForce = _breakForce;
            _joint.breakTorque = marker != null && marker.BreakTorque > 0f ? marker.BreakTorque : _breakForce * 0.25f;
            _joint.connectedBody = target;

            _relay = wrist.GetComponent<JointBreakRelay>();
            if (_relay == null) _relay = wrist.gameObject.AddComponent<JointBreakRelay>();
            _relay.Broke += OnJointBroke;
            _jointBroke = false;

            GrabbedBody = target;
            GrabbedSoftBody = null;
            Finish(type, center, anchor, grip);
        }

        void BeginSoft(SoftBodyObject target, GraspType type, Vector3 center, FingerId anchorFinger)
        {
            if (!target.IsReady) return;
            Transform anchor = _hand.FingerTip(anchorFinger);
            if (anchor == null) anchor = _hand.PalmCollider != null ? _hand.PalmCollider : _hand.WristBody.transform;
            PhysicsHandSettings s = _hand.EffectiveSettings;
            float grip = Mathf.Clamp(_hand.GripStrength, 0.25f, 1f);
            float friction = target.EffectiveMaterial != null ? Mathf.Max(0.1f, target.EffectiveMaterial.Friction) : 0.6f;
            _breakForce = s.BreakForcePerGrip * grip * friction * s.SoftFrictionScale;

            _soft = new SoftBodyGrabConstraint(target, _ownerId);
            // breakForce 0: slip is decided here from EstimatedForce so the release path stays in one place.
            bool ok = _soft.Attach(center, s.SoftAttachRadius, anchor, s.SoftAttachCompliance, 0f, false);
            if (!ok || !_soft.IsAttached)
            {
                _soft = null;
                return;
            }
            GrabbedSoftBody = target;
            GrabbedBody = null;
            Finish(type, center, anchorFinger, grip);
        }

        void Finish(GraspType type, Vector3 center, FingerId anchor, float grip)
        {
            IsGrabbing = true;
            _ownType = type;
            Type = type;
            GrabCenter = center;
            AnchorFinger = anchor;
            GripAtGrab = grip;
            GrabTime = Time.time;
            _noneSteps = 0;
            EstimatedForce = 0f;
            _hand.Grasp.NotifyHeld(GrabbedBody, GrabbedSoftBody);
            UpdateTwoHanded();
            Grabbed?.Invoke(this);
            AnyGrabbed?.Invoke(this);
            GrabEvents.RaiseGrabbed(_hand, GrabbedObject, Type);
        }

        void OnJointBroke(float force) { _jointBroke = true; }

        /// <summary>Releases whatever is held (no op when nothing is).</summary>
        public void ForceRelease() { if (IsGrabbing) Release(GrabReleaseReason.Forced); }

        void Release(GrabReleaseReason reason)
        {
            if (!IsGrabbing) return;
            _lastReason = reason;
            GameObject target = GrabbedObject;
            GraspType type = Type;
            // Listeners see the grabbed references before they are cleared.
            Released?.Invoke(this);
            AnyReleased?.Invoke(this);
            GrabEvents.RaiseReleased(_hand, target, type);

            if (_relay != null) _relay.Broke -= OnJointBroke;
            if (_joint != null) Destroy(_joint);
            _joint = null;
            if (_soft != null) { if (_soft.IsAttached) _soft.Release(); _soft = null; }
            GrabbedBody = null;
            GrabbedSoftBody = null;
            IsGrabbing = false;
            Type = GraspType.None;
            _ownType = GraspType.None;
            _noneSteps = 0;
            EstimatedForce = 0f;
            _hand.Grasp.NotifyReleased();
            // The other hand may drop from TwoHanded back to its own type.
            for (int i = 0; i < Active.Count; i++) if (Active[i] != this) Active[i].UpdateTwoHanded();
        }

        void UpdateTwoHanded()
        {
            if (!IsGrabbing) return;
            PhysicsGrabConstraint other = OtherHolderOf(GrabbedBody, GrabbedSoftBody);
            Type = other != null ? GraspType.TwoHanded : _ownType;
        }

        PhysicsGrabConstraint OtherHolderOf(Rigidbody rigid, SoftBodyObject soft)
        {
            for (int i = 0; i < Active.Count; i++)
            {
                PhysicsGrabConstraint c = Active[i];
                if (c == this || !c.IsGrabbing) continue;
                if (rigid != null && c.GrabbedBody == rigid) return c;
                if (soft != null && c.GrabbedSoftBody == soft) return c;
            }
            return null;
        }

        /// <summary>Hands currently holding <paramref name="body"/>.</summary>
        public static int HoldersOf(Rigidbody body, List<PhysicsGrabConstraint> result)
        {
            result.Clear();
            for (int i = 0; i < Active.Count; i++) if (Active[i].IsGrabbing && Active[i].GrabbedBody == body) result.Add(Active[i]);
            return result.Count;
        }
    }
}
