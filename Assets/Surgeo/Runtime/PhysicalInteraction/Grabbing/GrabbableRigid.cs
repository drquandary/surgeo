using UnityEngine;

namespace Surgeo.Runtime
{
    /// <summary>
    /// Optional marker on a rigid object. Rigid bodies without it are still grabbable when they have a non kinematic
    /// Rigidbody; the marker tunes the break force and two handed holding, or forbids grabbing.
    /// </summary>
    public class GrabbableRigid : MonoBehaviour
    {
        public bool AllowTwoHanded = true;
        [Tooltip("Force (N) at grip strength 1 above which the grab joint breaks (slips).")]
        public float BreakForce = 200f;
        [Tooltip("Torque (N m) above which the grab joint breaks. 0 = derived from BreakForce.")]
        public float BreakTorque = 0f;
        public bool Grabbable = true;
        [Tooltip("Optional: contacts with these colliders never start a grab (a blade, a needle).")]
        public Collider[] NonGrabColliders;

        public bool IsGrabCollider(Collider c)
        {
            if (NonGrabColliders == null) return true;
            for (int i = 0; i < NonGrabColliders.Length; i++) if (NonGrabColliders[i] == c) return false;
            return true;
        }
    }
}
