using UnityEngine;

namespace Surgeo.Runtime
{
    /// <summary>
    /// A laparoscopic port (trocar): a cannula with a valve head, placed through the abdominal wall. The transform sits
    /// at the pivot (the middle of the wall, where instruments lever), its +Z along the cannula into the abdomen. Body
    /// (cannula and head) slides along the axis while the trocar goes in (<see cref="Insertion"/> 0: the obturator's
    /// tip touches the skin, 1: fully in, <see cref="Inside"/> of cannula beyond the pivot). The obturator (the pointed inner
    /// rod used to place it) comes out after placement. An instrument in the port turns the trocar with it about the
    /// pivot (<see cref="AlignWith"/>).
    /// </summary>
    [AddComponentMenu("Surgeo/Endoscopy/Trocar")]
    public sealed class Trocar : MonoBehaviour
    {
        public string Label = "port";
        [Tooltip("Inner diameter (m): 0.005 or 0.012.")]
        public float Diameter = 0.012f;
        public Transform Body;
        public Transform Obturator;
        [Tooltip("Cannula beyond the pivot when fully in (m), before Deeper.")]
        public float InsideLength = 0.04f;
        [Tooltip("How much farther in (m) the cannula sits when fully in: set from the wall's thickness along its axis, so its end shows in the gas (from a thick or slanted wall a 4 cm cannula ended in the wall and the instruments came out of the lining).")]
        public float Deeper;
        [Tooltip("Depth of the pivot under the skin (m).")]
        public float PivotDepth = 0.015f;
        [Tooltip("How far the obturator's tip stands out of the cannula (m).")]
        public float ObturatorTip = 0.012f;
        [Range(0f, 1f)] public float Insertion = 1f;
        [Tooltip("0: the obturator in; 1: pulled out of the head (then hidden).")]
        [Range(0f, 1f)] public float ObturatorOut = 0f;
        public float ObturatorLength = 0.2f;

        Vector3 _obturatorRest;
        bool _rest;
        CapsuleCollider _cannula;

        /// <summary>
        /// A capsule collider round the part of the cannula past the pivot (its outer radius; kinematic): the soft bodies
        /// (the gall bladder, the bowel) are pushed off it as off a shaft. It follows the cannula as it goes in, out and
        /// deeper (<see cref="Apply"/>). Returns the collider (the one there already, when called again).
        /// </summary>
        public CapsuleCollider AddCannulaCollider()
        {
            if (_cannula != null) return _cannula;
            var go = new GameObject("Cannula collider");
            go.transform.SetParent(transform, false);
            _cannula = go.AddComponent<CapsuleCollider>();
            _cannula.direction = 2;
            // 2.6 mm over the cannula's bore: its wall, and room for a drawn triangle sagging between two particles held off it.
            // 3.5 mm over the bore (at 2.6 mm the gall bladder's drawn surface came 2.6 mm into the cannula, c49).
            _cannula.radius = 0.5f * Diameter + 0.0035f;
            var rb = go.AddComponent<Rigidbody>();
            rb.isKinematic = true;
            rb.useGravity = false;
            Apply();
            return _cannula;
        }

        void Awake() { if (Obturator != null) { _obturatorRest = Obturator.localPosition; _rest = true; } }

        void LateUpdate()
        {
            long fcStart = Surgeo.Runtime.FrameCost.Begin();
            try { Apply(); }
            finally { Surgeo.Runtime.FrameCost.End("Script Trocar LateUpdate", fcStart); }
        }

        /// <summary>The cannula beyond the pivot when fully in (m).</summary>
        public float Inside => InsideLength + Deeper;

        /// <summary>The distance the body is back along the axis at Insertion 0 (from where it is when fully in).</summary>
        public float Travel => Inside + ObturatorTip + PivotDepth;

        /// <summary>World position of the pointed tip (the obturator's while it is in, else the cannula's).</summary>
        public Vector3 TipPosition => transform.position + transform.forward * (Inside + (ObturatorOut < 0.5f ? ObturatorTip : 0f) - (1f - Insertion) * Travel);

        public void Apply()
        {
            if (Body != null) Body.localPosition = new Vector3(0f, 0f, Deeper - (1f - Insertion) * Travel);
            if (_cannula != null)
            {
                // From 5 mm past the pivot (the wall round it is static) to the cannula's end, where it is now.
                float back = (1f - Insertion) * Travel, z0 = 0.005f, z1 = Inside - back;
                bool on = z1 > z0 + 0.002f;
                if (_cannula.enabled != on) _cannula.enabled = on;
                if (on)
                {
                    _cannula.center = new Vector3(0f, 0f, 0.5f * (z0 + z1));
                    _cannula.height = (z1 - z0) + 2f * _cannula.radius;
                }
            }
            if (Obturator != null)
            {
                if (!_rest) { _obturatorRest = Obturator.localPosition; _rest = true; }
                Obturator.localPosition = _obturatorRest - Vector3.forward * (ObturatorOut * ObturatorLength);
                Obturator.gameObject.SetActive(ObturatorOut < 0.999f);
            }
        }

        /// <summary>Turns the trocar about its pivot so the cannula lies along the direction (world).</summary>
        public void AlignWith(Vector3 direction)
        {
            if (direction.sqrMagnitude < 1e-10f) return;
            Vector3 up = Vector3.ProjectOnPlane(transform.up, direction);
            if (up.sqrMagnitude < 1e-8f) up = Vector3.ProjectOnPlane(Vector3.up, direction);
            transform.rotation = Quaternion.LookRotation(direction.normalized, up.normalized);
        }
    }
}
