using UnityEngine;

namespace Surgeo.Runtime
{
    /// <summary>
    /// Procedural hand skeleton of an average adult hand. Fills a <see cref="HandTrackingData"/> from a wrist pose and
    /// five curl values. Hand space: +Z along the fingers, +Y out of the back of the hand (palm normal is -Y),
    /// +X toward the pinky side of a right hand. The left hand is the mirror image (x negated).
    /// Joint rotations follow the OpenXR convention used by XR Hands: forward along the bone, up out of the back of the hand.
    /// Used by <see cref="SimulatedHandTrackingProvider"/> and as the fallback layout of <see cref="PhysicsHandBuilder"/>.
    /// </summary>
    public static class SimulatedHandLayout
    {
        // Metacarpal joint (wrist end of the metacarpal bone) per finger, right hand, metres.
        static readonly Vector3[] MetacarpalBase =
        {
            new Vector3(-0.018f, -0.006f, 0.022f),
            new Vector3(-0.022f, 0.000f, 0.030f),
            new Vector3(-0.006f, 0.000f, 0.031f),
            new Vector3(0.010f, 0.000f, 0.030f),
            new Vector3(0.025f, -0.002f, 0.026f)
        };

        // Direction of the straight finger in hand space, right hand.
        static readonly Vector3[] OpenDirection =
        {
            new Vector3(-0.66f, -0.12f, 0.74f),
            new Vector3(-0.10f, 0f, 1f),
            new Vector3(0f, 0f, 1f),
            new Vector3(0.10f, 0f, 1f),
            new Vector3(0.22f, 0f, 1f)
        };

        // Bone lengths per finger: metacarpal, proximal, [intermediate], distal (the last one ends at the tip).
        static readonly float[][] BoneLengths =
        {
            new[] { 0.045f, 0.032f, 0.028f },
            new[] { 0.065f, 0.040f, 0.025f, 0.022f },
            new[] { 0.065f, 0.045f, 0.028f, 0.024f },
            new[] { 0.060f, 0.040f, 0.027f, 0.023f },
            new[] { 0.055f, 0.032f, 0.020f, 0.020f }
        };

        // Flexion angle (degrees) of each joint after the metacarpal at curl 1: MCP, PIP, DIP (thumb: MCP, IP).
        static readonly float[][] MaxFlexion =
        {
            new[] { 60f, 90f },
            new[] { 85f, 95f, 60f },
            new[] { 85f, 95f, 60f },
            new[] { 85f, 95f, 60f },
            new[] { 85f, 95f, 60f }
        };

        public static readonly Vector3 PalmCenterLocal = new Vector3(0f, 0f, 0.07f);

        /// <summary>Length of bone <paramref name="k"/> (0 = metacarpal) of the reference hand, metres.</summary>
        public static float GetBoneLength(FingerId finger, int k)
        {
            float[] l = BoneLengths[(int)finger];
            return l[Mathf.Clamp(k, 0, l.Length - 1)];
        }

        /// <summary>
        /// Fills every joint of <paramref name="data"/>. <paramref name="curls"/> may be null (open hand).
        /// The tracked flag, confidence and derived values are set as well.
        /// </summary>
        public static void Fill(ref HandTrackingData data, Handedness handedness, Vector3 wristPosition, Quaternion wristRotation, float[] curls, float scale = 1f, float pinchOverride = -1f)
        {
            data.EnsureArrays();
            data.Handedness = handedness;
            float mirror = handedness == Handedness.Left ? -1f : 1f;
            Vector3 up = Vector3.up;

            data.Joints[(int)HandJointId.Wrist] = new Pose(wristPosition, wristRotation);
            data.Joints[(int)HandJointId.Palm] = new Pose(wristPosition + wristRotation * (Mirror(PalmCenterLocal, mirror) * scale), wristRotation);

            for (int f = 0; f < HandTrackingData.FingerCount; f++)
            {
                var chain = HandJointLayout.FingerChains[f];
                float curl = curls != null && f < curls.Length ? Mathf.Clamp01(curls[f]) : 0f;
                Vector3 openDir = Mirror(OpenDirection[f], mirror).normalized;
                // Flexion axis: positive rotation folds the finger toward the palm (-Y) for both hands.
                Vector3 flexAxis = Vector3.Cross(openDir, Vector3.down).normalized;
                float[] lengths = BoneLengths[f];
                float[] flex = MaxFlexion[f];
                Vector3 p = Mirror(MetacarpalBase[f], mirror) * scale;
                float angle = 0f;
                for (int k = 0; k < lengths.Length; k++)
                {
                    if (k > 0) angle += curl * flex[k - 1];
                    Quaternion bend = Quaternion.AngleAxis(angle, flexAxis);
                    Vector3 dir = bend * openDir;
                    Vector3 boneUp = bend * up;
                    Quaternion localRot = Quaternion.LookRotation(dir, boneUp);
                    data.Joints[(int)chain[k]] = new Pose(wristPosition + wristRotation * p, wristRotation * localRot);
                    p += dir * (lengths[k] * scale);
                    if (k == lengths.Length - 1)
                        data.Joints[(int)chain[k + 1]] = new Pose(wristPosition + wristRotation * p, wristRotation * localRot);
                }
            }

            data.IsTracked = true;
            data.Confidence = 1f;
            data.Timestamp = Application.isPlaying ? Time.unscaledTimeAsDouble : 0.0;
            data.ComputeDerived(pinchOverride);
        }

        static Vector3 Mirror(Vector3 v, float mirror) => new Vector3(v.x * mirror, v.y, v.z);
    }
}
