using System;
using System.Collections.Generic;
using UnityEngine;
using Surgeo.Runtime;

namespace Surgeo.Demo
{
    /// <summary>
    /// The parts of the demo patient in one place: the skin patch (cuttable), the soft organ under it, the rigid rib,
    /// the foreign object the procedure removes, and the table. Watches the foreign object and raises
    /// <see cref="ForeignObjectRemovedEvent"/> once it has left the body region; <see cref="ResetPatient"/> puts every
    /// part back (soft bodies are rebuilt from their assets, so cuts disappear too). No anatomy specific physics lives
    /// here: every part is an ordinary SoftBodyObject or Rigidbody.
    /// </summary>
    [AddComponentMenu("Surgeo/Demo/Patient Assembly")]
    public class PatientAssembly : MonoBehaviour
    {
        [Header("Parts")]
        public SoftBodyObject Skin;
        public SoftBodyObject Organ;
        public SoftBodyObject Rib;
        public Rigidbody ForeignObject;
        public Transform Table;
        [Tooltip("Other soft bodies that belong to the patient (reset with it).")]
        public List<SoftBodyObject> OtherSoftBodies = new List<SoftBodyObject>();

        [Header("Foreign object removal")]
        [Tooltip("Extra room (m) around the skin and organ bounds that still counts as inside the body.")]
        public float BodyMargin = 0.02f;
        [Tooltip("Seconds the object has to stay outside the body region before it counts as removed.")]
        public float RemovalHoldSeconds = 0.5f;
        [Tooltip("Lifting the object this far (m) above the top of the skin counts as removed at once.")]
        public float RemovalLiftHeight = 0.15f;

        public bool ForeignObjectRemoved { get; private set; }
        public float ForeignObjectOutsideSeconds { get; private set; }
        public event Action<PatientAssembly> ForeignObjectRemovedEvent;
        public event Action<PatientAssembly> PatientReset;

        private Vector3 _foreignStartPosition;
        private Quaternion _foreignStartRotation;
        private bool _foreignStartCaptured;

        private void Start()
        {
            CaptureForeignObjectPose();
        }

        private void CaptureForeignObjectPose()
        {
            if (ForeignObject == null || _foreignStartCaptured) return;
            _foreignStartPosition = ForeignObject.transform.position;
            _foreignStartRotation = ForeignObject.transform.rotation;
            _foreignStartCaptured = true;
        }

        /// <summary>World bounds of the soft parts (skin, organ, others), expanded by BodyMargin. Empty when nothing is ready.</summary>
        public Bounds BodyBounds
        {
            get
            {
                bool any = false;
                var b = new Bounds();
                Accumulate(Skin, ref b, ref any);
                Accumulate(Organ, ref b, ref any);
                for (int i = 0; i < OtherSoftBodies.Count; i++) Accumulate(OtherSoftBodies[i], ref b, ref any);
                if (!any) return new Bounds(transform.position, Vector3.zero);
                b.Expand(BodyMargin * 2f);
                return b;
            }
        }

        private static void Accumulate(SoftBodyObject body, ref Bounds b, ref bool any)
        {
            if (body == null) return;
            Bounds wb = body.WorldBounds;
            if (!any) { b = wb; any = true; } else b.Encapsulate(wb);
        }

        public bool IsInsideBody(Vector3 worldPoint) => BodyBounds.Contains(worldPoint);

        /// <summary>Highest point of the skin (world y), or the assembly position when there is no skin.</summary>
        public float SkinTopY => Skin != null ? Skin.WorldBounds.max.y : transform.position.y;

        private void FixedUpdate()
        {
            long fcStart = Surgeo.Runtime.FrameCost.Begin();
            try
            {
                if (ForeignObject == null || ForeignObjectRemoved) return;
                Vector3 p = ForeignObject.position;
                bool lifted = p.y > SkinTopY + RemovalLiftHeight;
                bool outside = !IsInsideBody(p);
                if (outside) ForeignObjectOutsideSeconds += Time.fixedDeltaTime; else ForeignObjectOutsideSeconds = 0f;
                if (lifted || ForeignObjectOutsideSeconds >= RemovalHoldSeconds)
                {
                    ForeignObjectRemoved = true;
                    ForeignObjectRemovedEvent?.Invoke(this);
                }
            }
            finally { Surgeo.Runtime.FrameCost.End("Script PatientAssembly FixedUpdate", fcStart); }
        }

        /// <summary>Rebuilds every soft body (from its asset, or its tissue model) to undo cuts and deformation, and puts the foreign object back.</summary>
        public void ResetPatient()
        {
            ResetBody(Skin);
            ResetBody(Organ);
            ResetBody(Rib);
            for (int i = 0; i < OtherSoftBodies.Count; i++) ResetBody(OtherSoftBodies[i]);
            if (ForeignObject != null)
            {
                CaptureForeignObjectPose();
                ForeignObject.linearVelocity = Vector3.zero;
                ForeignObject.angularVelocity = Vector3.zero;
                ForeignObject.position = _foreignStartPosition;
                ForeignObject.rotation = _foreignStartRotation;
                ForeignObject.transform.SetPositionAndRotation(_foreignStartPosition, _foreignStartRotation);
            }
            ForeignObjectRemoved = false;
            ForeignObjectOutsideSeconds = 0f;
            PatientReset?.Invoke(this);
        }

        private static void ResetBody(SoftBodyObject body)
        {
            if (body == null) return;
            if (body.IsRigid) return;
            // Layered tissue and volumetric organs build their simulation from their own model: rebuild both, so the
            // model (incisions, split columns, tetrahedra) and the state stay in step. A volumetric organ that no blade
            // reached keeps its model and only goes back to rest (its build takes seconds).
            var layered = body.GetComponent<LayeredTissueBody>();
            var organ = body.GetComponent<VolumetricOrganBody>();
            if (layered != null) layered.Build();
            else if (organ != null) { if (!organ.ResetUncut()) organ.Build(); } // an uncut organ only goes back to rest
            else if (body.Asset != null && body.Asset.HasData) body.InitializeRuntime();
            else body.ResetToRest();
            // Rim anchors, skinned drivers and similar helpers lost their attachments with the old state.
            var parts = body.GetComponents<IPatientPartReset>();
            for (int i = 0; i < parts.Length; i++) parts[i].OnPatientReset();
        }
    }
}
