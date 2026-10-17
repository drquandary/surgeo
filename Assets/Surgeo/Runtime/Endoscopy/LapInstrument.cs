using UnityEngine;

namespace Surgeo.Runtime
{
    public enum LapTool { Scope, Grasper, Dissector, Scissors, Sealer, Suction, LoopApplier, BagIntroducer, VeressNeedle, Scalpel, NeedleDriver, Hook, ClipApplier }

    /// <summary>
    /// A laparoscopic instrument: a long shaft along its local +Z (handle at the origin, the working point Tip at the
    /// end), jaws that open about their local X axis, and an optional port it passes through. Through a port the
    /// instrument moves like a lever about the port's pivot in the abdominal wall (the fulcrum): <see cref="PlaceTip"/>
    /// puts the tip at a point with the shaft through the pivot, turned about the shaft by a roll angle.
    /// </summary>
    [AddComponentMenu("Surgeo/Endoscopy/Lap Instrument")]
    public sealed class LapInstrument : MonoBehaviour
    {
        public LapTool Tool = LapTool.Grasper;
        [Tooltip("The working point between the jaws; its forward is the shaft axis.")]
        public Transform Tip;
        public Transform JawA, JawB;
        [Tooltip("How far each jaw turns open (degrees).")]
        public float JawOpenDegrees = 28f;
        [Tooltip("Only jaw A moves (single action jaws: scissors with one fixed blade, a sealer's lower jaw fixed).")]
        public bool SingleAction;
        [Range(0f, 1f)] public float Jaw;
        public float ShaftRadius = 0.0025f;
        [Tooltip("The port the instrument is in (null: free).")]
        public Trocar Port;
        [Tooltip("Energy: the sealer is sealing (smoke, steam; the procedure reads it).")]
        public bool Active;
        [Tooltip("The jaws hold tissue (set by the surgeon script): the organs do not give way round the jaws, the held tissue lies between them.")]
        public bool Holding;

        Quaternion _restA, _restB;
        bool _haveRest;

        void Awake() => CacheRest();

        void CacheRest()
        {
            if (_haveRest) return;
            if (JawA != null) _restA = JawA.localRotation;
            if (JawB != null) _restB = JawB.localRotation;
            _haveRest = true;
        }

        void LateUpdate()
        {
            long fcStart = Surgeo.Runtime.FrameCost.Begin();
            try { ApplyJaws(); }
            finally { Surgeo.Runtime.FrameCost.End("Script LapInstrument LateUpdate", fcStart); }
        }

        public void ApplyJaws()
        {
            CacheRest();
            float a = JawOpenDegrees * Mathf.Clamp01(Jaw);
            if (JawA != null) JawA.localRotation = _restA * Quaternion.Euler(-a * (SingleAction ? 2f : 1f), 0f, 0f);
            // Jaw B is built as jaw A turned half way round the shaft (its local x the other way): the same turn opens it.
            if (JawB != null && !SingleAction) JawB.localRotation = _restB * Quaternion.Euler(-a, 0f, 0f);
        }

        /// <summary>How far (m) the jaws reach past the tip along the shaft now (their meshes' bounds; 0 without jaws).</summary>
        public float JawReach()
        {
            if (Tip == null || (JawA == null && JawB == null)) return 0f;
            float best = 0f;
            Vector3 axis = transform.forward, tip = Tip.position;
            foreach (Transform jaw in new[] { JawA, JawB })
            {
                if (jaw == null) continue;
                foreach (MeshFilter f in jaw.GetComponentsInChildren<MeshFilter>(true))
                {
                    if (f.sharedMesh == null) continue;
                    Bounds b = f.sharedMesh.bounds;
                    for (int k = 0; k < 8; k++)
                    {
                        Vector3 corner = new Vector3((k & 1) == 0 ? b.min.x : b.max.x, (k & 2) == 0 ? b.min.y : b.max.y, (k & 4) == 0 ? b.min.z : b.max.z);
                        best = Mathf.Max(best, Vector3.Dot(f.transform.TransformPoint(corner) - tip, axis));
                    }
                }
            }
            return best;
        }

        /// <summary>Distance (m) from the instrument's origin to the tip along the shaft.</summary>
        public float TipDistance => Tip != null ? Tip.localPosition.z : 0.35f;

        /// <summary>
        /// Puts the tip at the point with the shaft through the pivot (world), the instrument's up as close to upHint
        /// as the shaft allows, then turned about the shaft by roll degrees.
        /// </summary>
        public void PlaceTip(Vector3 tip, Vector3 pivot, Vector3 upHint, float roll = 0f)
        {
            Vector3 axis = tip - pivot;
            if (axis.sqrMagnitude < 1e-10f) axis = transform.forward;
            axis.Normalize();
            Vector3 up = Vector3.ProjectOnPlane(upHint, axis);
            if (up.sqrMagnitude < 1e-8f) up = Vector3.ProjectOnPlane(Vector3.up, axis);
            if (up.sqrMagnitude < 1e-8f) up = Vector3.ProjectOnPlane(Vector3.forward, axis);
            Quaternion rot = Quaternion.AngleAxis(roll, axis) * Quaternion.LookRotation(axis, up.normalized);
            transform.SetPositionAndRotation(tip - rot * (Tip != null ? Tip.localPosition : Vector3.forward * TipDistance), rot);
        }

        /// <summary>
        /// A capsule collider round the shaft, from shaftFrom (m along the shaft from the instrument's origin) to spare (m)
        /// short of where the working end starts (the jaws' hinge, the hook's wire, the tip of a tube): the soft bodies
        /// (the gall bladder, the ducts, the bowel with the appendix) collide with it and are pushed off the shaft, while
        /// the jaws, the hook and the tip still reach the tissue they work on. Radius: the shaft's plus gap. The
        /// instrument gets a kinematic rigidbody (the script moves it). Returns the collider (the one there already, when
        /// called again).
        /// </summary>
        public CapsuleCollider AddShaftCollider(float shaftFrom = 0.1f, float spare = 0.003f, float gap = 0.0008f)
        {
            Transform existing = transform.Find("Shaft collider");
            if (existing != null && existing.TryGetComponent(out CapsuleCollider have)) return have;
            float work = JawA != null && JawA.parent != null && JawA.parent != transform ? JawA.parent.localPosition.z
                       : Tool == LapTool.Hook && Tip != null ? Tip.localPosition.z - 0.009f
                       : TipDistance;
            float z1 = work - spare, z0 = Mathf.Min(shaftFrom, z1 - 0.01f);
            var go = new GameObject("Shaft collider");
            go.transform.SetParent(transform, false);
            var cap = go.AddComponent<CapsuleCollider>();
            cap.direction = 2;
            cap.radius = ShaftRadius + gap;
            cap.center = new Vector3(0f, 0f, 0.5f * (z0 + z1));
            cap.height = (z1 - z0) + 2f * cap.radius;
            if (!TryGetComponent(out Rigidbody rb)) rb = gameObject.AddComponent<Rigidbody>();
            rb.isKinematic = true;
            rb.useGravity = false;
            return cap;
        }

        /// <summary>How far the tip lies beyond the pivot along the shaft (m); negative while the tip is outside.</summary>
        public float Depth(Vector3 pivot) => Tip != null ? Vector3.Dot(Tip.position - pivot, transform.forward) : 0f;
    }
}
