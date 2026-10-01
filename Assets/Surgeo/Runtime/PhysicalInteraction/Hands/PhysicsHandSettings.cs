using UnityEngine;

namespace Surgeo.Runtime
{
    /// <summary>Tuning of the physical hands. One asset shared by both hands; <see cref="Default"/> is used when a hand has none.</summary>
    [CreateAssetMenu(menuName = "Surgeo/Physics Hand Settings", fileName = "PhysicsHandSettings")]
    public class PhysicsHandSettings : ScriptableObject
    {
        [Header("Wrist follow (velocity controller)")]
        [Tooltip("Fraction of the position error corrected per physics step (1 = reach the target in one step when not blocked).")]
        public float WristPositionGain = 1f;
        [Tooltip("Fraction of the rotation error corrected per physics step.")]
        public float WristRotationGain = 1f;
        [Tooltip("Metres per second.")]
        public float MaxWristSpeed = 8f;
        [Tooltip("Radians per second.")]
        public float MaxWristAngularSpeed = 40f;
        public float WristMass = 0.4f;
        public float WristLinearDamping = 0f;
        public float WristAngularDamping = 0.05f;
        [Tooltip("The hand teleports to the tracked pose when it is farther than this (metres).")]
        public float SnapDistance = 0.5f;

        [Header("Finger drives (ConfigurableJoint slerp drive)")]
        public float FingerDriveSpring = 40f;
        public float FingerDriveDamper = 1.5f;
        public float FingerDriveMaxForce = 60f;
        [Tooltip("Drive spring multiplier while the hand is not tracked.")]
        public float RelaxedDriveFactor = 0.2f;
        public float MassPerBone = 0.02f;
        [Tooltip("Angular limits relative to the straight finger, degrees: extension (negative), flexion, abduction (symmetric), twist (symmetric).")]
        public float FingerExtensionLimit = 15f;
        public float FingerFlexionLimit = 110f;
        public float FingerAbductionLimit = 20f;
        public float FingerTwistLimit = 5f;
        public float ThumbFlexionLimit = 80f;
        public float ThumbAbductionLimit = 40f;
        public float ThumbTwistLimit = 30f;

        [Header("Collider radii per phalanx (metres, at hand scale 1)")]
        public float ThumbMetacarpalRadius = 0.011f;
        public float ProximalRadius = 0.009f;
        public float IntermediateRadius = 0.008f;
        public float DistalRadius = 0.0075f;
        public float TipRadius = 0.0065f;
        [Tooltip("Width (across the palm), thickness, length (along the fingers).")]
        public Vector3 PalmBoxSize = new Vector3(0.075f, 0.024f, 0.08f);
        [Tooltip("Distal phalanges collide with the palm box (off for stability in an empty fist).")]
        public bool FingersCollideWithPalm = false;
        [Tooltip("Applied to every hand collider. A high friction material is created when empty.")]
        public PhysicsMaterial HandPhysicsMaterial;
        public float HandFriction = 0.8f;

        [Header("Layer")]
        [Tooltip("Layer of every hand collider. Falls back to Default (with one warning) when the layer does not exist.")]
        public string HandLayerName = "PhysicsHand";

        [Header("Fallback (no tracking at build time)")]
        [Tooltip("Hand scale of the procedural layout used when Build runs before the first tracked frame.")]
        public float FallbackHandScale = 1f;

        [Header("Grasping")]
        [Tooltip("Break force (N) of a rigid grab at grip strength 1 when the object has no GrabbableRigid.")]
        public float BreakForcePerGrip = 300f;
        [Tooltip("Radius (m) of the particle set attached to a finger tip on a soft grab.")]
        public float SoftAttachRadius = 0.015f;
        public float SoftAttachCompliance = 1e-6f;
        [Tooltip("Finger curl above which a finger tip touching a soft body counts as gripping.")]
        public float SoftGrabCurlThreshold = 0.5f;
        [Tooltip("Curl below which a soft grab is released.")]
        public float SoftGrabCurlRelease = 0.3f;
        [Tooltip("Distance (m) from a finger tip to the nearest particle that counts as touching a soft body.")]
        public float SoftContactDistance = 0.015f;
        [Tooltip("dot(thumb normal, finger normal) below which two contacts oppose each other.")]
        public float OppositionDot = -0.3f;
        [Tooltip("Consecutive physics steps a grasp condition must hold before the grab starts.")]
        public int GraspSteps = 3;
        [Tooltip("Consecutive physics steps without a grasp condition before the grab is released.")]
        public int ReleaseSteps = 5;
        [Tooltip("Slip scale for soft grabs: break force = BreakForcePerGrip * grip * material friction * this.")]
        public float SoftFrictionScale = 2f;

        static PhysicsHandSettings _default;

        /// <summary>A runtime instance with the default values (never saved).</summary>
        public static PhysicsHandSettings Default
        {
            get
            {
                if (_default == null)
                {
                    _default = CreateInstance<PhysicsHandSettings>();
                    _default.name = "PhysicsHandSettings (default)";
                    _default.hideFlags = HideFlags.HideAndDontSave;
                }
                return _default;
            }
        }
    }
}
