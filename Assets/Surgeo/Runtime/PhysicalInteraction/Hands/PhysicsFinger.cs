using UnityEngine;

namespace Surgeo.Runtime
{
    /// <summary>
    /// One finger of a <see cref="PhysicsHand"/>: a chain of phalanx rigidbodies connected by ConfigurableJoints whose
    /// slerp drives follow the tracked joint rotations. Built by <see cref="PhysicsHandBuilder"/>.
    /// Thumb: metacarpal, proximal, distal. Other fingers: proximal, intermediate, distal.
    /// </summary>
    public class PhysicsFinger : MonoBehaviour
    {
        public FingerId Id;
        public Rigidbody[] Phalanges;
        public ConfigurableJoint[] Joints;
        /// <summary>Sphere collider at the finger tip (on the distal phalanx).</summary>
        public Collider Tip;
        /// <summary>Transform at the tip, child of the distal phalanx. Anchor for soft body grabs.</summary>
        public Transform TipTransform;
        /// <summary>Tracked joint at the base of each phalanx, parallel to <see cref="Phalanges"/>.</summary>
        public HandJointId[] BoneJoints;
        /// <summary>Bone lengths used for the colliders (metres).</summary>
        public float[] BoneLengths;
        /// <summary>Rotation from the tracked joint frame of this finger to the phalanx body frame (constant per finger).</summary>
        public Quaternion FrameOffset = Quaternion.identity;
        /// <summary>Rotation of each phalanx relative to its connected body at joint creation (the drive's zero).</summary>
        public Quaternion[] RestLocal;
        public HandContactTracker[] Trackers;

        public float Curl { get; internal set; }
        public bool InContact { get; internal set; }

        public Rigidbody Distal => Phalanges != null && Phalanges.Length > 0 ? Phalanges[Phalanges.Length - 1] : null;

        public Vector3 TipPosition => TipTransform != null ? TipTransform.position : (Distal != null ? Distal.position : transform.position);

        /// <summary>Highest impulse contact of this finger this step, if any.</summary>
        public bool TryGetStrongestContact(out HandContactTracker.Contact contact)
        {
            contact = default;
            float best = -1f;
            if (Trackers == null) return false;
            for (int t = 0; t < Trackers.Length; t++)
            {
                var list = Trackers[t].Current;
                for (int i = 0; i < list.Count; i++)
                {
                    if (list[i].Impulse > best) { best = list[i].Impulse; contact = list[i]; }
                }
            }
            return best >= 0f;
        }
    }
}
