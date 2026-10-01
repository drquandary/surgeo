using NUnit.Framework;
using UnityEngine;
using Surgeo.Runtime;

namespace Surgeo.Tests
{
    /// <summary>
    /// Pure math of the hand tracking layer: finger curl, pinch strength, hand scale, the procedural layout, the
    /// palm frame and the ConfigurableJoint target rotation helper. No scene objects, so these run in EditMode.
    /// </summary>
    public class HandTrackingTests
    {
        static Pose[] NewJoints()
        {
            var joints = new Pose[HandTrackingData.JointCount];
            for (int i = 0; i < joints.Length; i++) joints[i] = Pose.identity;
            return joints;
        }

        /// <summary>Lays a finger chain out along successive directions (one per bone), starting at the metacarpal joint.</summary>
        static void LayFinger(Pose[] joints, FingerId finger, Vector3 start, Vector3[] directions, float[] lengths)
        {
            HandJointId[] chain = HandJointLayout.FingerChains[(int)finger];
            Vector3 p = start;
            joints[(int)chain[0]] = new Pose(p, Quaternion.identity);
            for (int k = 0; k < directions.Length; k++)
            {
                p += directions[k].normalized * lengths[k];
                joints[(int)chain[k + 1]] = new Pose(p, Quaternion.identity);
            }
        }

        [Test]
        public void StraightFingerHasZeroCurl()
        {
            var joints = NewJoints();
            var dirs = new[] { Vector3.forward, Vector3.forward, Vector3.forward, Vector3.forward };
            var lens = new[] { 0.065f, 0.04f, 0.025f, 0.022f };
            LayFinger(joints, FingerId.Index, new Vector3(-0.02f, 0f, 0.03f), dirs, lens);
            Assert.AreEqual(0f, HandTrackingMath.ComputeCurl(joints, FingerId.Index), 1e-3f);

            var thumbDirs = new[] { new Vector3(-0.6f, -0.1f, 0.8f), new Vector3(-0.6f, -0.1f, 0.8f), new Vector3(-0.6f, -0.1f, 0.8f) };
            LayFinger(joints, FingerId.Thumb, new Vector3(-0.02f, 0f, 0.02f), thumbDirs, new[] { 0.045f, 0.032f, 0.028f });
            Assert.AreEqual(0f, HandTrackingMath.ComputeCurl(joints, FingerId.Thumb), 1e-3f);
        }

        [Test]
        public void FoldedFingerHasFullCurl()
        {
            var joints = NewJoints();
            // Each phalanx turns 90 degrees relative to the previous one: 270 degrees of flexion.
            var dirs = new[] { Vector3.forward, Vector3.down, Vector3.back, Vector3.up };
            var lens = new[] { 0.065f, 0.04f, 0.025f, 0.022f };
            LayFinger(joints, FingerId.Middle, Vector3.zero, dirs, lens);
            Assert.AreEqual(1f, HandTrackingMath.ComputeCurl(joints, FingerId.Middle), 1e-4f);

            var thumbDirs = new[] { Vector3.forward, Vector3.down, Vector3.back };
            LayFinger(joints, FingerId.Thumb, Vector3.zero, thumbDirs, new[] { 0.045f, 0.032f, 0.028f });
            Assert.AreEqual(1f, HandTrackingMath.ComputeCurl(joints, FingerId.Thumb), 1e-4f);
        }

        [Test]
        public void HalfFoldedFingerHasIntermediateCurl()
        {
            var joints = NewJoints();
            // 40 degrees at each of the three joints: 120 of 240 degrees.
            Vector3 d0 = Vector3.forward;
            Vector3 d1 = Quaternion.AngleAxis(40f, Vector3.right) * d0;
            Vector3 d2 = Quaternion.AngleAxis(40f, Vector3.right) * d1;
            Vector3 d3 = Quaternion.AngleAxis(40f, Vector3.right) * d2;
            LayFinger(joints, FingerId.Ring, Vector3.zero, new[] { d0, d1, d2, d3 }, new[] { 0.06f, 0.04f, 0.027f, 0.023f });
            Assert.AreEqual(0.5f, HandTrackingMath.ComputeCurl(joints, FingerId.Ring), 1e-3f);
        }

        [Test]
        public void CurlIgnoresDegenerateBones()
        {
            var joints = NewJoints();
            // Tip coincides with the distal joint: that segment is skipped, the rest is straight.
            var dirs = new[] { Vector3.forward, Vector3.forward, Vector3.forward, Vector3.forward };
            var lens = new[] { 0.055f, 0.032f, 0.02f, 0f };
            LayFinger(joints, FingerId.Pinky, Vector3.zero, dirs, lens);
            Assert.AreEqual(0f, HandTrackingMath.ComputeCurl(joints, FingerId.Pinky), 1e-3f);
        }

        [Test]
        public void PinchStrengthMapsDistance()
        {
            Assert.AreEqual(0f, HandTrackingMath.ComputePinchStrength(0.04f), 1e-5f);
            Assert.AreEqual(0f, HandTrackingMath.ComputePinchStrength(0.10f), 1e-5f);
            Assert.AreEqual(1f, HandTrackingMath.ComputePinchStrength(0.01f), 1e-5f);
            Assert.AreEqual(1f, HandTrackingMath.ComputePinchStrength(0f), 1e-5f);
            Assert.AreEqual(0.5f, HandTrackingMath.ComputePinchStrength(0.025f), 1e-5f);
        }

        [Test]
        public void ScaleIsWristToMiddleTipOverReference()
        {
            var joints = NewJoints();
            joints[(int)HandJointId.Wrist] = new Pose(Vector3.zero, Quaternion.identity);
            joints[(int)HandJointId.MiddleTip] = new Pose(new Vector3(0f, 0f, 0.19f), Quaternion.identity);
            Assert.AreEqual(1f, HandTrackingMath.ComputeScale(joints), 1e-5f);
            joints[(int)HandJointId.MiddleTip] = new Pose(new Vector3(0f, 0f, 0.152f), Quaternion.identity);
            Assert.AreEqual(0.8f, HandTrackingMath.ComputeScale(joints), 1e-4f);
            joints[(int)HandJointId.MiddleTip] = new Pose(Vector3.zero, Quaternion.identity);
            Assert.AreEqual(1f, HandTrackingMath.ComputeScale(joints), 1e-5f, "degenerate data falls back to 1");
        }

        [Test]
        public void ProceduralLayoutOpenAndClosed()
        {
            var data = HandTrackingData.Create(Handedness.Right);
            SimulatedHandLayout.Fill(ref data, Handedness.Right, Vector3.zero, Quaternion.identity, null, 1f);
            Assert.IsTrue(data.IsTracked);
            for (int f = 0; f < HandTrackingData.FingerCount; f++)
                Assert.Less(data.FingerCurl[f], 0.05f, "open finger " + f);
            Assert.AreEqual(1f, data.Scale, 0.03f, "reference hand is 0.19 m from wrist to middle tip");
            Assert.Less(data.PinchStrengthIndex, 0.05f);
            Assert.IsFalse(data.PinchIndex);

            var closed = new[] { 1f, 1f, 1f, 1f, 1f };
            SimulatedHandLayout.Fill(ref data, Handedness.Right, Vector3.zero, Quaternion.identity, closed, 1f);
            for (int f = 0; f < HandTrackingData.FingerCount; f++)
                Assert.Greater(data.FingerCurl[f], 0.9f, "closed finger " + f);
            // Folded finger tips end up below the palm plane (toward the palm, -Y).
            Assert.Less(data.TipPosition(FingerId.Index).y, -0.01f);
        }

        [Test]
        public void ProceduralLayoutIsMirroredForTheLeftHand()
        {
            var right = HandTrackingData.Create(Handedness.Right);
            var left = HandTrackingData.Create(Handedness.Left);
            SimulatedHandLayout.Fill(ref right, Handedness.Right, Vector3.zero, Quaternion.identity, null, 1f);
            SimulatedHandLayout.Fill(ref left, Handedness.Left, Vector3.zero, Quaternion.identity, null, 1f);
            for (int i = 0; i < HandTrackingData.JointCount; i++)
            {
                Vector3 r = right.Joints[i].position;
                Vector3 l = left.Joints[i].position;
                Assert.AreEqual(-r.x, l.x, 1e-5f, "joint " + (HandJointId)i);
                Assert.AreEqual(r.y, l.y, 1e-5f);
                Assert.AreEqual(r.z, l.z, 1e-5f);
            }
            // The thumb of a right hand (palm down, fingers forward) is on the -X side.
            Assert.Less(right.TipPosition(FingerId.Thumb).x, 0f);
            Assert.Greater(left.TipPosition(FingerId.Thumb).x, 0f);
        }

        [Test]
        public void ProceduralLayoutFollowsTheWristPose()
        {
            var data = HandTrackingData.Create(Handedness.Right);
            Vector3 pos = new Vector3(1f, 2f, 3f);
            Quaternion rot = Quaternion.AngleAxis(90f, Vector3.up);
            SimulatedHandLayout.Fill(ref data, Handedness.Right, pos, rot, null, 1f);
            Assert.AreEqual(0f, Vector3.Distance(data.Wrist.position, pos), 1e-5f);
            // Fingers point along the wrist's forward, which is world +X after a 90 degree yaw.
            Vector3 toMiddleTip = data.TipPosition(FingerId.Middle) - pos;
            Assert.Greater(Vector3.Dot(toMiddleTip.normalized, Vector3.right), 0.99f);
            for (int f = 0; f < HandTrackingData.FingerCount; f++) Assert.Less(data.FingerCurl[f], 0.05f);
        }

        [Test]
        public void PalmFramePointsOutOfThePalmForBothHands()
        {
            var right = HandTrackingData.Create(Handedness.Right);
            var left = HandTrackingData.Create(Handedness.Left);
            SimulatedHandLayout.Fill(ref right, Handedness.Right, Vector3.zero, Quaternion.identity, null, 1f);
            SimulatedHandLayout.Fill(ref left, Handedness.Left, Vector3.zero, Quaternion.identity, null, 1f);
            HandTrackingMath.PalmFrame(right.Joints, Handedness.Right, out Vector3 cr, out Vector3 fr, out Vector3 nr);
            HandTrackingMath.PalmFrame(left.Joints, Handedness.Left, out Vector3 cl, out Vector3 fl, out Vector3 nl);
            Assert.Greater(Vector3.Dot(nr, Vector3.down), 0.95f, "right palm normal");
            Assert.Greater(Vector3.Dot(nl, Vector3.down), 0.95f, "left palm normal");
            Assert.Greater(Vector3.Dot(fr, Vector3.forward), 0.95f);
            Assert.Greater(Vector3.Dot(fl, Vector3.forward), 0.95f);
            Assert.Greater(cr.z, 0.03f);
            Assert.Greater(cl.z, 0.03f);
        }

        [Test]
        public void TrackingDataCopyIsDeep()
        {
            var a = HandTrackingData.Create(Handedness.Left);
            var b = HandTrackingData.Create(Handedness.Right);
            Assert.AreEqual(HandTrackingData.JointCount, a.Joints.Length);
            Assert.AreEqual(HandTrackingData.FingerCount, a.FingerCurl.Length);
            SimulatedHandLayout.Fill(ref a, Handedness.Left, Vector3.one, Quaternion.identity, new[] { 0.3f, 0.6f, 0f, 0f, 0f }, 1f);
            b.CopyFrom(a);
            Assert.AreNotSame(a.Joints, b.Joints);
            Assert.AreEqual(a.Handedness, b.Handedness);
            Assert.AreEqual(a.FingerCurl[1], b.FingerCurl[1], 1e-6f);
            Assert.AreEqual(0f, Vector3.Distance(a.TipPosition(FingerId.Index), b.TipPosition(FingerId.Index)), 1e-6f);
            a.Joints[0] = new Pose(Vector3.zero, Quaternion.identity);
            Assert.AreEqual(0f, Vector3.Distance(b.Joints[0].position, Vector3.one), 1e-6f, "copy keeps its own array");
        }

        [Test]
        public void TargetRotationIsIdentityWhenTrackedEqualsRest()
        {
            Vector3[] axes = { Vector3.right, Vector3.up, new Vector3(1f, 1f, 0f).normalized };
            Vector3[] secondaries = { Vector3.up, Vector3.forward, new Vector3(-1f, 1f, 0.5f).normalized };
            Quaternion[] rests = { Quaternion.identity, Quaternion.Euler(20f, -35f, 10f), Quaternion.AngleAxis(120f, new Vector3(0.3f, 0.5f, -0.8f).normalized) };
            for (int i = 0; i < axes.Length; i++)
            {
                for (int r = 0; r < rests.Length; r++)
                {
                    Quaternion q = ConfigurableJointMath.TargetRotationLocal(axes[i], secondaries[i], rests[r], rests[r]);
                    Assert.Less(Quaternion.Angle(q, Quaternion.identity), 0.1f, "axis " + i + " rest " + r);
                }
            }
        }

        [Test]
        public void TargetRotationEncodesTheFlexionDelta()
        {
            // Body frame of a phalanx: X is the flexion axis, Y the abduction axis, Z runs along the bone.
            Quaternion rest = Quaternion.identity;
            Quaternion target = Quaternion.AngleAxis(30f, Vector3.right);
            Quaternion q = ConfigurableJointMath.TargetRotationLocal(Vector3.right, Vector3.up, target, rest);
            Assert.AreEqual(30f, Quaternion.Angle(q, Quaternion.identity), 0.1f);
            q.ToAngleAxis(out float angle, out Vector3 axis);
            if (angle > 180f) { angle = 360f - angle; axis = -axis; }
            Assert.AreEqual(1f, Mathf.Abs(Vector3.Dot(axis.normalized, Vector3.right)), 1e-3f, "rotation stays on the joint's primary axis");
            // Joint space is the inverse of world space (Unity's helper convention): the target is the inverse delta.
            Assert.Less(Quaternion.Angle(q, Quaternion.AngleAxis(-30f, Vector3.right)), 0.1f);

            // A non trivial rest pose: the same delta applied on top of it gives the same joint target.
            Quaternion rest2 = Quaternion.Euler(15f, 40f, -20f);
            Quaternion target2 = rest2 * Quaternion.AngleAxis(30f, Vector3.right);
            Quaternion q2 = ConfigurableJointMath.TargetRotationLocal(Vector3.right, Vector3.up, target2, rest2);
            Assert.Less(Quaternion.Angle(q, q2), 0.1f);
        }

        [Test]
        public void AngularVelocityTowardShortestArc()
        {
            Quaternion from = Quaternion.identity;
            Quaternion to = Quaternion.AngleAxis(90f, Vector3.up);
            Vector3 w = ConfigurableJointMath.AngularVelocityToward(from, to, 0.5f);
            Assert.AreEqual(Mathf.PI, w.magnitude, 1e-4f);
            Assert.Greater(Vector3.Dot(w.normalized, Vector3.up), 0.999f);

            // 270 degrees one way is 90 degrees the other way.
            Quaternion far = Quaternion.AngleAxis(270f, Vector3.up);
            Vector3 w2 = ConfigurableJointMath.AngularVelocityToward(from, far, 1f);
            Assert.AreEqual(Mathf.PI * 0.5f, w2.magnitude, 1e-4f);
            Assert.Less(Vector3.Dot(w2.normalized, Vector3.up), -0.999f);

            Assert.AreEqual(0f, ConfigurableJointMath.AngularVelocityToward(to, to, 0.02f).magnitude, 1e-6f);
        }

        [Test]
        public void JointLayoutParentsAndFingers()
        {
            Assert.AreEqual(HandJointId.Wrist, HandJointLayout.Parent(HandJointId.IndexMetacarpal));
            Assert.AreEqual(HandJointId.IndexMetacarpal, HandJointLayout.Parent(HandJointId.IndexProximal));
            Assert.AreEqual(HandJointId.ThumbProximal, HandJointLayout.Parent(HandJointId.ThumbDistal));
            Assert.AreEqual(HandJointId.PinkyDistal, HandJointLayout.Parent(HandJointId.PinkyTip));
            Assert.AreEqual(HandJointId.PinkyTip, HandJointLayout.Tip(FingerId.Pinky));
            Assert.IsTrue(HandJointLayout.TryFingerOf(HandJointId.RingIntermediate, out FingerId f));
            Assert.AreEqual(FingerId.Ring, f);
            Assert.IsFalse(HandJointLayout.TryFingerOf(HandJointId.Palm, out _));
            Assert.AreEqual(26, HandTrackingData.JointCount);
        }
    }
}
