using System.Collections.Generic;
using UnityEngine;
using XRHandSubsystem = UnityEngine.XR.Hands.XRHandSubsystem;
using XRHand = UnityEngine.XR.Hands.XRHand;
using XRHandJoint = UnityEngine.XR.Hands.XRHandJoint;
using XRHandJointID = UnityEngine.XR.Hands.XRHandJointID;
using XRHandJointTrackingState = UnityEngine.XR.Hands.XRHandJointTrackingState;

namespace Surgeo.Runtime
{
    /// <summary>
    /// Hand tracking through Unity XR Hands (OpenXR hand tracking on Quest). Finds the running XRHandSubsystem,
    /// subscribes to its updatedHands event and keeps a world space copy of both hands. XR Hands joint poses are
    /// in session space (relative to the XR origin), so they are transformed by <see cref="XROrigin"/>.
    /// </summary>
    public class OpenXRHandTrackingProvider : MonoBehaviour, IHandTrackingProvider
    {
        [Tooltip("XR origin transform (session space to world). Found automatically when empty.")]
        public Transform XROrigin;
        public bool AutoFindXROrigin = true;
        [Tooltip("Seconds between attempts to find the hand subsystem while none is running.")]
        public float RetryInterval = 1f;

        // HandJointId order -> XR Hands joint id (XR Hands names the pinky "Little").
        static readonly XRHandJointID[] JointMap =
        {
            XRHandJointID.Wrist, XRHandJointID.Palm,
            XRHandJointID.ThumbMetacarpal, XRHandJointID.ThumbProximal, XRHandJointID.ThumbDistal, XRHandJointID.ThumbTip,
            XRHandJointID.IndexMetacarpal, XRHandJointID.IndexProximal, XRHandJointID.IndexIntermediate, XRHandJointID.IndexDistal, XRHandJointID.IndexTip,
            XRHandJointID.MiddleMetacarpal, XRHandJointID.MiddleProximal, XRHandJointID.MiddleIntermediate, XRHandJointID.MiddleDistal, XRHandJointID.MiddleTip,
            XRHandJointID.RingMetacarpal, XRHandJointID.RingProximal, XRHandJointID.RingIntermediate, XRHandJointID.RingDistal, XRHandJointID.RingTip,
            XRHandJointID.LittleMetacarpal, XRHandJointID.LittleProximal, XRHandJointID.LittleIntermediate, XRHandJointID.LittleDistal, XRHandJointID.LittleTip
        };

        XRHandSubsystem _subsystem;
        HandTrackingData _left;
        HandTrackingData _right;
        float _nextRetry;
        readonly List<XRHandSubsystem> _scratch = new List<XRHandSubsystem>(4);

        public XRHandSubsystem Subsystem => _subsystem;
        public bool IsAvailable => _subsystem != null && _subsystem.running;
        public string Name => "OpenXR (Unity XR Hands)";

        void Awake()
        {
            _left = HandTrackingData.Create(Handedness.Left);
            _right = HandTrackingData.Create(Handedness.Right);
        }

        void OnEnable()
        {
            if (XROrigin == null && AutoFindXROrigin)
            {
                var origin = FindAnyObjectByType<Unity.XR.CoreUtils.XROrigin>();
                if (origin != null) XROrigin = origin.transform;
            }
            TryFindSubsystem();
        }

        void OnDisable()
        {
            if (_subsystem != null) _subsystem.updatedHands -= OnUpdatedHands;
            _subsystem = null;
            _left.IsTracked = false;
            _right.IsTracked = false;
        }

        void Update()
        {
            if (_subsystem != null && _subsystem.running) return;
            if (Time.unscaledTime < _nextRetry) return;
            _nextRetry = Time.unscaledTime + Mathf.Max(0.1f, RetryInterval);
            TryFindSubsystem();
        }

        void TryFindSubsystem()
        {
            _scratch.Clear();
            SubsystemManager.GetSubsystems(_scratch);
            XRHandSubsystem found = null;
            for (int i = 0; i < _scratch.Count; i++)
            {
                if (_scratch[i].running) { found = _scratch[i]; break; }
            }
            if (found == null && _scratch.Count > 0) found = _scratch[0];
            if (found == _subsystem) return;
            if (_subsystem != null) _subsystem.updatedHands -= OnUpdatedHands;
            _subsystem = found;
            if (_subsystem != null)
            {
                _subsystem.updatedHands += OnUpdatedHands;
                Debug.Log("[Surgeo] XR Hands subsystem found" + (_subsystem.running ? " (running)" : " (not running yet)"));
            }
        }

        void OnUpdatedHands(XRHandSubsystem subsystem, XRHandSubsystem.UpdateSuccessFlags flags, XRHandSubsystem.UpdateType updateType)
        {
            // Dynamic runs once per frame before Update; BeforeRender is for visuals only.
            if (updateType != XRHandSubsystem.UpdateType.Dynamic) return;
            bool leftJoints = (flags & XRHandSubsystem.UpdateSuccessFlags.LeftHandJoints) != 0;
            bool rightJoints = (flags & XRHandSubsystem.UpdateSuccessFlags.RightHandJoints) != 0;
            CopyHand(subsystem.leftHand, leftJoints, ref _left);
            CopyHand(subsystem.rightHand, rightJoints, ref _right);
        }

        void CopyHand(XRHand hand, bool jointsUpdated, ref HandTrackingData d)
        {
            d.EnsureArrays();
            bool tracked = hand.isTracked;
            if (!tracked)
            {
                d.IsTracked = false;
                d.Confidence = 0f;
                return;
            }
            if (!jointsUpdated)
            {
                // Root pose may still be fresh; keep the last joint layout.
                d.IsTracked = true;
                return;
            }
            int valid = 0;
            for (int i = 0; i < HandTrackingData.JointCount; i++)
            {
                XRHandJoint joint = hand.GetJoint(JointMap[i]);
                bool hasPose = (joint.trackingState & XRHandJointTrackingState.Pose) != 0;
                if (hasPose && joint.TryGetPose(out Pose p))
                {
                    d.Joints[i] = ToWorld(p);
                    valid++;
                }
                // else: keep the previous pose of that joint (last known).
            }
            if (valid == 0)
            {
                // Joints not available yet, use the root pose for the wrist so the hand still has a position.
                d.Joints[(int)HandJointId.Wrist] = ToWorld(hand.rootPose);
            }
            d.IsTracked = true;
            d.Confidence = valid / (float)HandTrackingData.JointCount;
            d.Timestamp = Time.unscaledTimeAsDouble;
            d.ComputeDerived();
        }

        Pose ToWorld(Pose sessionPose)
        {
            if (XROrigin == null) return sessionPose;
            return new Pose(XROrigin.TransformPoint(sessionPose.position), XROrigin.rotation * sessionPose.rotation);
        }

        public bool TryGetHand(Handedness hand, ref HandTrackingData data)
        {
            if (hand == Handedness.Left) data.CopyFrom(_left); else data.CopyFrom(_right);
            return data.IsTracked && IsAvailable;
        }
    }
}
