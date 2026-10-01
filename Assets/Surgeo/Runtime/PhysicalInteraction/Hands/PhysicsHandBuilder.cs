using System.Collections.Generic;
using UnityEngine;

namespace Surgeo.Runtime
{
    /// <summary>Resolves the hand layer once, falling back to Default when the project does not define it.</summary>
    public static class HandLayers
    {
        static string _cachedName;
        static int _cachedLayer = -1;

        public static int Resolve(string layerName)
        {
            if (_cachedLayer >= 0 && _cachedName == layerName) return _cachedLayer;
            int layer = string.IsNullOrEmpty(layerName) ? -1 : LayerMask.NameToLayer(layerName);
            if (layer < 0)
            {
                Debug.LogWarning("[Surgeo] Layer '" + layerName + "' does not exist in the project settings, physics hands use the Default layer. Add the layer to keep hand colliders on their own layer.");
                layer = 0;
            }
            _cachedName = layerName;
            _cachedLayer = layer;
            return layer;
        }
    }

    /// <summary>
    /// Creates the rigidbodies, joints and colliders of a <see cref="PhysicsHand"/>. Sizes come from the first
    /// tracked frame (bone lengths from joint positions); the procedural layout is the fallback so building works
    /// without tracking. Bones are laid out straight along each finger's metacarpal direction, so the joint drives'
    /// zero is the open hand and the limits are relative to it; the tracked rotations are mapped through a constant
    /// per finger offset (tracked joint frame to body frame).
    ///
    /// Hierarchy (flat rigidbodies for stable interpolation):
    ///   hand root (PhysicsHand, PhysicsGrabConstraint, aggregate HandContactTracker)
    ///     Wrist (Rigidbody, HandContactTracker) / Palm (BoxCollider)
    ///     Thumb (PhysicsFinger) / ThumbMetacarpal, ThumbProximal, ThumbDistal (Rigidbody, CapsuleCollider, ConfigurableJoint, HandContactTracker; distal also has the tip SphereCollider and a Tip transform)
    ///     Index .. Pinky (PhysicsFinger) / Proximal, Intermediate, Distal
    /// The hand root must not move (tracking data is in world space, so the hands do not live under the XR origin).
    /// </summary>
    public static class PhysicsHandBuilder
    {
        static PhysicsMaterial _sharedMaterial;

        public static void Build(PhysicsHand hand, Transform xrOrigin)
        {
            if (hand == null || hand.IsBuilt) return;
            PhysicsHandSettings s = hand.EffectiveSettings;
            if (xrOrigin != null) hand.XROrigin = xrOrigin;
            if (hand.WristBody != null && hand.Fingers != null && hand.Fingers.Length == HandTrackingData.FingerCount)
            {
                // Built earlier (for example in the editor and saved with the scene): adopt the existing parts.
                Adopt(hand);
                return;
            }

            HandTrackingData sample = HandTrackingData.Create(hand.Handedness);
            if (hand.Tracked.IsTracked && hand.Tracked.Joints != null) sample.CopyFrom(hand.Tracked);
            else if (!HandTrackingHub.TryGet(hand.Handedness, ref sample))
            {
                SimulatedHandLayout.Fill(ref sample, hand.Handedness, hand.transform.position, hand.transform.rotation, null, Mathf.Max(0.3f, s.FallbackHandScale));
                Debug.Log("[Surgeo] PhysicsHand " + hand.Handedness + " built from the procedural layout (no tracking yet).");
            }
            float scale = sample.Scale > 0.3f && sample.Scale < 3f ? sample.Scale : 1f;

            Transform root = hand.transform;
            if ((root.lossyScale - Vector3.one).sqrMagnitude > 1e-6f)
                Debug.LogWarning("[Surgeo] PhysicsHand root '" + root.name + "' is scaled; physics hands expect unit scale.");

            int layer = HandLayers.Resolve(s.HandLayerName);
            PhysicsMaterial mat = s.HandPhysicsMaterial != null ? s.HandPhysicsMaterial : SharedMaterial(s);
            Pose[] J = sample.Joints;

            // Wrist body at the tracked wrist pose (so the wrist rest offset is identity).
            Pose wristPose = J[(int)HandJointId.Wrist];
            GameObject wristGo = NewChild(root, "Wrist", wristPose.position, wristPose.rotation, layer);
            Rigidbody wrist = wristGo.AddComponent<Rigidbody>();
            ConfigureBody(wrist, s.WristMass, s, true);

            HandTrackingMath.PalmFrame(J, hand.Handedness, out Vector3 palmCenter, out Vector3 palmForward, out Vector3 palmNormal);
            GameObject palmGo = NewChild(wristGo.transform, "Palm", palmCenter, Quaternion.LookRotation(palmForward, -palmNormal), layer);
            BoxCollider palmBox = palmGo.AddComponent<BoxCollider>();
            palmBox.size = s.PalmBoxSize * scale;
            palmBox.sharedMaterial = mat;

            HandContactTracker wristTracker = wristGo.AddComponent<HandContactTracker>();
            wristTracker.Hand = hand;
            wristTracker.IsWrist = true;
            wristTracker.PalmCollider = palmBox;
            wristGo.AddComponent<JointBreakRelay>();

            var trackers = new List<HandContactTracker>(16) { wristTracker };
            var fingers = new PhysicsFinger[HandTrackingData.FingerCount];
            var allFingerColliders = new List<Collider>(20);
            for (int f = 0; f < HandTrackingData.FingerCount; f++)
            {
                fingers[f] = BuildFinger(hand, (FingerId)f, J, scale, wrist, palmBox, palmNormal, layer, mat, s, trackers, allFingerColliders);
            }

            // Fingers never collide with each other's neighbours at the base: proximal bones of adjacent fingers sit within a radius.
            for (int f = 1; f < fingers.Length - 1; f++)
            {
                IgnorePair(fingers[f].Phalanges[0], fingers[f + 1].Phalanges[0]);
            }
            IgnorePair(fingers[0].Phalanges[0], fingers[1].Phalanges[0]);
            IgnorePair(fingers[0].Phalanges[1], fingers[1].Phalanges[0]);

            HandContactTracker aggregate = root.GetComponent<HandContactTracker>();
            if (aggregate == null) aggregate = root.gameObject.AddComponent<HandContactTracker>();
            aggregate.Hand = hand;
            aggregate.Sources = trackers.ToArray();

            hand.WristBody = wrist;
            hand.PalmCollider = palmGo.transform;
            hand.Fingers = fingers;
            hand.OnBuilt(aggregate, Quaternion.identity);

            HandVisual visual = hand.GetComponent<HandVisual>();
            if (visual != null) visual.Rebuild();
        }

        static void Adopt(PhysicsHand hand)
        {
            Transform root = hand.transform;
            HandContactTracker aggregate = root.GetComponent<HandContactTracker>();
            if (aggregate == null) aggregate = root.gameObject.AddComponent<HandContactTracker>();
            aggregate.Hand = hand;
            var all = hand.GetComponentsInChildren<HandContactTracker>(true);
            var sources = new List<HandContactTracker>(all.Length);
            for (int i = 0; i < all.Length; i++)
            {
                if (all[i] == aggregate) continue;
                all[i].Hand = hand;
                sources.Add(all[i]);
            }
            aggregate.Sources = sources.ToArray();
            if (hand.WristBody.GetComponent<JointBreakRelay>() == null) hand.WristBody.gameObject.AddComponent<JointBreakRelay>();
            hand.OnBuilt(aggregate, Quaternion.identity);
            HandVisual visual = hand.GetComponent<HandVisual>();
            if (visual != null) visual.Rebuild();
        }

        static PhysicsFinger BuildFinger(PhysicsHand hand, FingerId id, Pose[] J, float scale, Rigidbody wrist, BoxCollider palmBox, Vector3 palmNormal,
            int layer, PhysicsMaterial mat, PhysicsHandSettings s, List<HandContactTracker> trackers, List<Collider> allColliders)
        {
            HandJointId[] chain = HandJointLayout.FingerChains[(int)id];
            bool thumb = id == FingerId.Thumb;
            int first = thumb ? 0 : 1;
            const int boneCount = 3;

            // Straight direction of the finger: the metacarpal bone (fixed in the palm for index..pinky).
            Vector3 openDir = J[(int)chain[1]].position - J[(int)chain[0]].position;
            if (openDir.sqrMagnitude < 1e-8f) openDir = J[(int)HandJointId.MiddleProximal].position - J[(int)HandJointId.Wrist].position;
            if (openDir.sqrMagnitude < 1e-8f) openDir = wrist.transform.forward;
            openDir.Normalize();
            Vector3 up = -palmNormal - openDir * Vector3.Dot(-palmNormal, openDir);
            if (up.sqrMagnitude < 1e-6f) up = Vector3.Cross(openDir, Vector3.right);
            if (up.sqrMagnitude < 1e-6f) up = Vector3.Cross(openDir, Vector3.up);
            up.Normalize();
            Quaternion boneFrame = Quaternion.LookRotation(openDir, up);
            Quaternion frameOffset = Quaternion.Inverse(J[(int)chain[0]].rotation) * boneFrame;

            var lengths = new float[boneCount];
            for (int k = 0; k < boneCount; k++)
            {
                float l = Vector3.Distance(J[(int)chain[first + k]].position, J[(int)chain[first + k + 1]].position);
                if (float.IsNaN(l) || l < 0.005f) l = SimulatedHandLayout.GetBoneLength(id, first + k) * scale;
                lengths[k] = l;
            }
            float[] radii = thumb
                ? new[] { s.ThumbMetacarpalRadius, s.ProximalRadius, s.DistalRadius }
                : new[] { s.ProximalRadius, s.IntermediateRadius, s.DistalRadius };

            Vector3 basePos = J[(int)chain[first]].position;
            GameObject fingerGo = NewChild(hand.transform, HandJointLayout.FingerNames[(int)id], basePos, boneFrame, layer);
            PhysicsFinger finger = fingerGo.AddComponent<PhysicsFinger>();
            finger.Id = id;
            finger.Phalanges = new Rigidbody[boneCount];
            finger.Joints = new ConfigurableJoint[boneCount];
            finger.BoneJoints = new HandJointId[boneCount];
            finger.BoneLengths = lengths;
            finger.RestLocal = new Quaternion[boneCount];
            finger.Trackers = new HandContactTracker[boneCount];
            finger.FrameOffset = frameOffset;

            Rigidbody prev = wrist;
            Quaternion prevRot = wrist.rotation;
            Vector3 p = basePos;
            for (int k = 0; k < boneCount; k++)
            {
                HandJointId jointId = chain[first + k];
                float len = lengths[k];
                float radius = radii[k] * scale;
                GameObject bone = NewChild(fingerGo.transform, jointId.ToString(), p, boneFrame, layer);
                Rigidbody rb = bone.AddComponent<Rigidbody>();
                ConfigureBody(rb, s.MassPerBone, s, false);

                CapsuleCollider capsule = bone.AddComponent<CapsuleCollider>();
                capsule.direction = 2;
                capsule.radius = radius;
                capsule.height = Mathf.Max(len, radius * 2f);
                capsule.center = new Vector3(0f, 0f, len * 0.5f);
                capsule.sharedMaterial = mat;
                allColliders.Add(capsule);

                if (k == boneCount - 1)
                {
                    SphereCollider tip = bone.AddComponent<SphereCollider>();
                    tip.radius = s.TipRadius * scale;
                    tip.center = new Vector3(0f, 0f, len);
                    tip.sharedMaterial = mat;
                    finger.Tip = tip;
                    allColliders.Add(tip);
                    finger.TipTransform = NewChild(bone.transform, "Tip", p + openDir * len, boneFrame, layer).transform;
                }

                ConfigurableJoint joint = bone.AddComponent<ConfigurableJoint>();
                ConfigureJoint(joint, s, thumb, k);
                joint.connectedBody = prev;

                HandContactTracker tracker = bone.AddComponent<HandContactTracker>();
                tracker.Hand = hand;
                tracker.Finger = id;
                trackers.Add(tracker);

                finger.Phalanges[k] = rb;
                finger.Joints[k] = joint;
                finger.BoneJoints[k] = jointId;
                finger.RestLocal[k] = ConfigurableJointMath.Relative(prevRot, boneFrame);
                finger.Trackers[k] = tracker;

                // Adjacent bones overlap at the joint; the palm box overlaps the finger bases (and the thumb metacarpal).
                IgnorePair(rb, prev);
                bool ignorePalm = !s.FingersCollideWithPalm || k == 0 || (thumb && k <= 1);
                if (ignorePalm) IgnoreWith(rb, palmBox);

                prev = rb;
                prevRot = boneFrame;
                p += openDir * len;
            }
            return finger;
        }

        static void ConfigureBody(Rigidbody rb, float mass, PhysicsHandSettings s, bool isWrist)
        {
            rb.mass = Mathf.Max(0.001f, mass);
            rb.useGravity = false;
            rb.isKinematic = false;
            rb.interpolation = RigidbodyInterpolation.Interpolate;
            rb.collisionDetectionMode = CollisionDetectionMode.ContinuousDynamic;
            rb.linearDamping = isWrist ? s.WristLinearDamping : 0.5f;
            rb.angularDamping = isWrist ? s.WristAngularDamping : 0.5f;
            rb.maxAngularVelocity = isWrist ? Mathf.Max(7f, s.MaxWristAngularSpeed) : 60f;
            rb.solverIterations = 12;
            rb.solverVelocityIterations = 4;
        }

        static void ConfigureJoint(ConfigurableJoint j, PhysicsHandSettings s, bool thumb, int k)
        {
            j.configuredInWorldSpace = false;
            j.swapBodies = false;
            j.anchor = Vector3.zero;
            j.autoConfigureConnectedAnchor = true;
            // Body frame: Z along the bone, Y out of the back of the hand, X is the flexion axis (positive folds toward the palm).
            j.axis = Vector3.right;
            j.secondaryAxis = Vector3.up;
            j.xMotion = ConfigurableJointMotion.Locked;
            j.yMotion = ConfigurableJointMotion.Locked;
            j.zMotion = ConfigurableJointMotion.Locked;
            j.angularXMotion = ConfigurableJointMotion.Limited;
            j.angularYMotion = ConfigurableJointMotion.Limited;
            j.angularZMotion = ConfigurableJointMotion.Limited;

            float extension, flexion, abduction, twist;
            if (thumb)
            {
                float fs = s.ThumbFlexionLimit / 80f;
                if (k == 0) { extension = 30f; flexion = 60f * fs; abduction = s.ThumbAbductionLimit; twist = s.ThumbTwistLimit; }
                else if (k == 1) { extension = 15f; flexion = 70f * fs; abduction = 15f; twist = 10f; }
                else { extension = 15f; flexion = 90f * fs; abduction = 5f; twist = 5f; }
            }
            else
            {
                extension = s.FingerExtensionLimit;
                flexion = s.FingerFlexionLimit;
                abduction = k == 0 ? s.FingerAbductionLimit : 5f;
                twist = s.FingerTwistLimit;
            }
            j.lowAngularXLimit = new SoftJointLimit { limit = -extension };
            j.highAngularXLimit = new SoftJointLimit { limit = flexion };
            j.angularYLimit = new SoftJointLimit { limit = abduction };
            j.angularZLimit = new SoftJointLimit { limit = twist };

            j.rotationDriveMode = RotationDriveMode.Slerp;
            j.slerpDrive = new JointDrive { positionSpring = s.FingerDriveSpring, positionDamper = s.FingerDriveDamper, maximumForce = s.FingerDriveMaxForce };
            j.targetRotation = Quaternion.identity;
            j.enableCollision = false;
            j.projectionMode = JointProjectionMode.PositionAndRotation;
            j.projectionDistance = 0.005f;
            j.projectionAngle = 5f;
        }

        static GameObject NewChild(Transform parent, string name, Vector3 worldPos, Quaternion worldRot, int layer)
        {
            var go = new GameObject(name);
            go.layer = layer;
            go.transform.SetParent(parent, false);
            go.transform.SetPositionAndRotation(worldPos, worldRot);
            return go;
        }

        static void IgnorePair(Rigidbody a, Rigidbody b)
        {
            if (a == null || b == null) return;
            var ca = a.GetComponentsInChildren<Collider>();
            var cb = b.GetComponentsInChildren<Collider>();
            for (int i = 0; i < ca.Length; i++)
            {
                if (ca[i].attachedRigidbody != a) continue;
                for (int k = 0; k < cb.Length; k++)
                {
                    if (cb[k].attachedRigidbody != b) continue;
                    Physics.IgnoreCollision(ca[i], cb[k], true);
                }
            }
        }

        static void IgnoreWith(Rigidbody a, Collider other)
        {
            if (a == null || other == null) return;
            var ca = a.GetComponentsInChildren<Collider>();
            for (int i = 0; i < ca.Length; i++)
            {
                if (ca[i].attachedRigidbody != a) continue;
                Physics.IgnoreCollision(ca[i], other, true);
            }
        }

        static PhysicsMaterial SharedMaterial(PhysicsHandSettings s)
        {
            if (_sharedMaterial == null)
            {
                _sharedMaterial = new PhysicsMaterial("SurgeoHand")
                {
                    dynamicFriction = s.HandFriction,
                    staticFriction = Mathf.Min(1f, s.HandFriction + 0.1f),
                    bounciness = 0f,
                    frictionCombine = PhysicsMaterialCombine.Maximum,
                    bounceCombine = PhysicsMaterialCombine.Minimum
                };
            }
            return _sharedMaterial;
        }
    }
}
