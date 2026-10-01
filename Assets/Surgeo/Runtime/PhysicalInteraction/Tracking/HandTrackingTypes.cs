using System;
using UnityEngine;

namespace Surgeo.Runtime
{
    public enum Handedness { Left, Right }

    public enum FingerId { Thumb = 0, Index = 1, Middle = 2, Ring = 3, Pinky = 4 }

    /// <summary>
    /// Joint layout used by every tracking provider. Same order as the OpenXR / Unity XR Hands layout
    /// (XR Hands calls the pinky "Little"). Metacarpal joints sit at the wrist end of the metacarpal bone.
    /// </summary>
    public enum HandJointId
    {
        Wrist = 0, Palm = 1,
        ThumbMetacarpal, ThumbProximal, ThumbDistal, ThumbTip,
        IndexMetacarpal, IndexProximal, IndexIntermediate, IndexDistal, IndexTip,
        MiddleMetacarpal, MiddleProximal, MiddleIntermediate, MiddleDistal, MiddleTip,
        RingMetacarpal, RingProximal, RingIntermediate, RingDistal, RingTip,
        PinkyMetacarpal, PinkyProximal, PinkyIntermediate, PinkyDistal, PinkyTip,
        Count
    }

    /// <summary>One tracking sample of one hand, in world space. Arrays are allocated once by <see cref="Create"/>.</summary>
    public struct HandTrackingData
    {
        public bool IsTracked;
        public float Confidence;
        public Handedness Handedness;
        /// <summary>Hand size relative to an average adult hand (wrist to middle tip 0.19 m).</summary>
        public float Scale;
        public Pose Wrist;
        public Pose Palm;
        /// <summary>Indexed by <see cref="HandJointId"/>, length <see cref="HandJointId.Count"/>.</summary>
        public Pose[] Joints;
        /// <summary>0 open .. 1 closed, indexed by <see cref="FingerId"/>.</summary>
        public float[] FingerCurl;
        public bool PinchIndex;
        public float PinchStrengthIndex;
        /// <summary>Unscaled game time of the sample (seconds). Extra field, not part of the contract.</summary>
        public double Timestamp;

        public const int JointCount = (int)HandJointId.Count;
        public const int FingerCount = 5;

        public static HandTrackingData Create(Handedness handedness = Handedness.Right)
        {
            var d = new HandTrackingData
            {
                Handedness = handedness,
                Scale = 1f,
                Wrist = Pose.identity,
                Palm = Pose.identity,
                Joints = new Pose[JointCount],
                FingerCurl = new float[FingerCount]
            };
            for (int i = 0; i < JointCount; i++) d.Joints[i] = Pose.identity;
            return d;
        }

        /// <summary>Makes sure the arrays exist with the right length (they are shared by reference when the struct is copied).</summary>
        public void EnsureArrays()
        {
            if (Joints == null || Joints.Length != JointCount) Joints = new Pose[JointCount];
            if (FingerCurl == null || FingerCurl.Length != FingerCount) FingerCurl = new float[FingerCount];
        }

        /// <summary>Copies everything, including array contents, without allocating when the arrays already exist.</summary>
        public void CopyFrom(in HandTrackingData src)
        {
            EnsureArrays();
            IsTracked = src.IsTracked;
            Confidence = src.Confidence;
            Handedness = src.Handedness;
            Scale = src.Scale;
            Wrist = src.Wrist;
            Palm = src.Palm;
            PinchIndex = src.PinchIndex;
            PinchStrengthIndex = src.PinchStrengthIndex;
            Timestamp = src.Timestamp;
            if (src.Joints != null) Array.Copy(src.Joints, Joints, Math.Min(src.Joints.Length, JointCount));
            if (src.FingerCurl != null) Array.Copy(src.FingerCurl, FingerCurl, Math.Min(src.FingerCurl.Length, FingerCount));
        }

        public Vector3 TipPosition(FingerId finger) => Joints[(int)HandJointLayout.Tip(finger)].position;

        /// <summary>Recomputes curls, pinch, scale and the wrist/palm copies from the joint poses.</summary>
        public void ComputeDerived(float pinchOverride = -1f)
        {
            EnsureArrays();
            Wrist = Joints[(int)HandJointId.Wrist];
            Palm = Joints[(int)HandJointId.Palm];
            for (int f = 0; f < FingerCount; f++) FingerCurl[f] = HandTrackingMath.ComputeCurl(Joints, (FingerId)f);
            float d = Vector3.Distance(Joints[(int)HandJointId.ThumbTip].position, Joints[(int)HandJointId.IndexTip].position);
            float pinch = HandTrackingMath.ComputePinchStrength(d);
            if (pinchOverride >= 0f && pinchOverride > pinch) pinch = pinchOverride;
            PinchStrengthIndex = pinch;
            PinchIndex = pinch >= HandTrackingMath.PinchOnThreshold;
            Scale = HandTrackingMath.ComputeScale(Joints);
        }
    }

    /// <summary>Static description of the joint hierarchy.</summary>
    public static class HandJointLayout
    {
        /// <summary>Joint chain per finger from the metacarpal to the tip. The thumb has no intermediate joint.</summary>
        public static readonly HandJointId[][] FingerChains =
        {
            new[] { HandJointId.ThumbMetacarpal, HandJointId.ThumbProximal, HandJointId.ThumbDistal, HandJointId.ThumbTip },
            new[] { HandJointId.IndexMetacarpal, HandJointId.IndexProximal, HandJointId.IndexIntermediate, HandJointId.IndexDistal, HandJointId.IndexTip },
            new[] { HandJointId.MiddleMetacarpal, HandJointId.MiddleProximal, HandJointId.MiddleIntermediate, HandJointId.MiddleDistal, HandJointId.MiddleTip },
            new[] { HandJointId.RingMetacarpal, HandJointId.RingProximal, HandJointId.RingIntermediate, HandJointId.RingDistal, HandJointId.RingTip },
            new[] { HandJointId.PinkyMetacarpal, HandJointId.PinkyProximal, HandJointId.PinkyIntermediate, HandJointId.PinkyDistal, HandJointId.PinkyTip }
        };

        public static readonly string[] FingerNames = { "Thumb", "Index", "Middle", "Ring", "Pinky" };

        public static HandJointId Tip(FingerId finger)
        {
            var chain = FingerChains[(int)finger];
            return chain[chain.Length - 1];
        }

        public static HandJointId Metacarpal(FingerId finger) => FingerChains[(int)finger][0];
        public static HandJointId Proximal(FingerId finger) => FingerChains[(int)finger][1];
        public static HandJointId Distal(FingerId finger) { var c = FingerChains[(int)finger]; return c[c.Length - 2]; }

        /// <summary>Parent joint in the hierarchy. Wrist returns Wrist.</summary>
        public static HandJointId Parent(HandJointId joint)
        {
            if (joint == HandJointId.Wrist || joint == HandJointId.Palm) return HandJointId.Wrist;
            for (int f = 0; f < FingerChains.Length; f++)
            {
                var c = FingerChains[f];
                for (int i = 0; i < c.Length; i++)
                {
                    if (c[i] != joint) continue;
                    return i == 0 ? HandJointId.Wrist : c[i - 1];
                }
            }
            return HandJointId.Wrist;
        }

        /// <summary>Finger of a joint; false for the wrist and the palm.</summary>
        public static bool TryFingerOf(HandJointId joint, out FingerId finger)
        {
            for (int f = 0; f < FingerChains.Length; f++)
            {
                var c = FingerChains[f];
                for (int i = 0; i < c.Length; i++)
                {
                    if (c[i] == joint) { finger = (FingerId)f; return true; }
                }
            }
            finger = FingerId.Thumb;
            return false;
        }

        public static string Name(HandJointId joint) => joint.ToString();
    }

    /// <summary>Pure functions shared by the providers, the physics hand and the tests.</summary>
    public static class HandTrackingMath
    {
        /// <summary>Sum of flexion angles (degrees) that counts as fully curled for index..pinky (three joints).</summary>
        public const float FingerFullCurlDegrees = 240f;
        /// <summary>Sum of flexion angles (degrees) that counts as fully curled for the thumb (two joints).</summary>
        public const float ThumbFullCurlDegrees = 150f;
        /// <summary>Thumb tip to index tip distance at which the pinch strength is 0.</summary>
        public const float PinchOpenDistance = 0.04f;
        /// <summary>Thumb tip to index tip distance at which the pinch strength is 1.</summary>
        public const float PinchClosedDistance = 0.01f;
        public const float PinchOnThreshold = 0.8f;
        /// <summary>Wrist to middle tip distance of the reference hand (m).</summary>
        public const float ReferenceHandLength = 0.19f;

        /// <summary>
        /// Curl of one finger: normalized sum of the angles between consecutive phalanx directions
        /// (metacarpal to proximal, proximal to intermediate, intermediate to distal, distal to tip).
        /// 0 for a straight finger, 1 (clamped) for a folded one.
        /// </summary>
        public static float ComputeCurl(Pose[] joints, FingerId finger)
        {
            var chain = HandJointLayout.FingerChains[(int)finger];
            float sum = 0f;
            Vector3 prevDir = Vector3.zero;
            bool hasPrev = false;
            for (int i = 0; i + 1 < chain.Length; i++)
            {
                Vector3 dir = joints[(int)chain[i + 1]].position - joints[(int)chain[i]].position;
                float len = dir.magnitude;
                if (len < 1e-5f) continue;
                dir /= len;
                if (hasPrev) sum += Vector3.Angle(prevDir, dir);
                prevDir = dir;
                hasPrev = true;
            }
            float full = finger == FingerId.Thumb ? ThumbFullCurlDegrees : FingerFullCurlDegrees;
            return Mathf.Clamp01(sum / full);
        }

        /// <summary>0 at 4 cm or more, 1 at 1 cm or less, linear in between.</summary>
        public static float ComputePinchStrength(float thumbToIndexDistance)
        {
            return Mathf.Clamp01((PinchOpenDistance - thumbToIndexDistance) / (PinchOpenDistance - PinchClosedDistance));
        }

        /// <summary>Wrist to middle tip distance relative to the reference hand. 1 when the data is degenerate.</summary>
        public static float ComputeScale(Pose[] joints)
        {
            float d = Vector3.Distance(joints[(int)HandJointId.Wrist].position, joints[(int)HandJointId.MiddleTip].position);
            if (d < 0.02f || float.IsNaN(d)) return 1f;
            return d / ReferenceHandLength;
        }

        /// <summary>
        /// Palm frame from joint positions only (independent of the provider's rotation convention):
        /// forward points from the wrist along the middle finger, normal points out of the palm.
        /// </summary>
        public static void PalmFrame(Pose[] joints, Handedness handedness, out Vector3 center, out Vector3 forward, out Vector3 normal)
        {
            Vector3 wrist = joints[(int)HandJointId.Wrist].position;
            Vector3 middle = joints[(int)HandJointId.MiddleProximal].position;
            Vector3 index = joints[(int)HandJointId.IndexProximal].position;
            Vector3 pinky = joints[(int)HandJointId.PinkyProximal].position;
            forward = (middle - wrist).normalized;
            Vector3 across = index - pinky;
            Vector3 n = Vector3.Cross(forward, across);
            if (handedness == Handedness.Left) n = -n;
            normal = n.sqrMagnitude > 1e-10f ? n.normalized : Vector3.down;
            if (forward.sqrMagnitude < 1e-6f) forward = Vector3.forward;
            // A provider that does not fill the palm joint leaves it at the wrist (or at identity); fall back to a fixed offset.
            Vector3 palm = joints[(int)HandJointId.Palm].position;
            center = Vector3.Distance(palm, wrist) > 0.01f ? palm : wrist + forward * 0.07f;
        }
    }
}
