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

        void LateUpdate() => ApplyJaws();

        public void ApplyJaws()
        {
            CacheRest();
            float a = JawOpenDegrees * Mathf.Clamp01(Jaw);
            if (JawA != null) JawA.localRotation = _restA * Quaternion.Euler(-a * (SingleAction ? 2f : 1f), 0f, 0f);
            // Jaw B is built as jaw A turned half way round the shaft (its local x the other way): the same turn opens it.
            if (JawB != null && !SingleAction) JawB.localRotation = _restB * Quaternion.Euler(-a, 0f, 0f);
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

        /// <summary>How far the tip lies beyond the pivot along the shaft (m); negative while the tip is outside.</summary>
        public float Depth(Vector3 pivot) => Tip != null ? Vector3.Dot(Tip.position - pivot, transform.forward) : 0f;
    }
}
