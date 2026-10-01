using System.Collections.Generic;
using UnityEngine;
using Surgeo.Core.Deformable;
using Surgeo.Runtime;

namespace Surgeo.Demo
{
    /// <summary>
    /// Pins the particles of a soft body whose rest position lies inside a sphere (or outside it, with Outside), given
    /// in the body's own local space. Stands in for what holds an organ in place where it continues into tissue the
    /// scene does not simulate: the base of an appendix where it joins the caecum, the two ends of a bowel segment
    /// where the next static segment starts. Each pinned particle gets one attachment at its rest position.
    /// </summary>
    [RequireComponent(typeof(SoftBodyObject))]
    [AddComponentMenu("Surgeo/Demo/Soft Body Region Anchor")]
    public class SoftBodyRegionAnchor : MonoBehaviour, IPatientPartReset
    {
        [Tooltip("Centre of the region in the body's local space (the space of its mesh).")]
        public Vector3 LocalCenter;
        [Tooltip("Radius of the region (metres, local space).")]
        public float Radius = 0.01f;
        [Tooltip("Pin the particles outside the sphere instead of inside.")]
        public bool Outside;
        [Tooltip("Attachment compliance (m/N); 0 holds rigidly.")]
        public float Compliance = 1e-6f;
        [Range(0f, 1f)] public float Weight = 1f;

        public int PinnedCount => _pinned.Count;
        /// <summary>The particles this anchor holds (valid until the next topology change).</summary>
        public IReadOnlyList<int> PinnedParticles => _pinned;

        private SoftBodyObject _body;
        private int _owner;
        private readonly List<int> _pinned = new List<int>();

        private void Awake()
        {
            _body = GetComponent<SoftBodyObject>();
            _owner = GrabOwnerIds.Next();
        }

        private void OnEnable() { Pin(); }

        private void Start() { if (_pinned.Count == 0) Pin(); }

        private void OnDisable() { Unpin(); }

        public void OnPatientReset() { Pin(); }

        /// <summary>True when the local point lies in the pinned region.</summary>
        public bool InRegion(Vector3 localPoint) => ((localPoint - LocalCenter).sqrMagnitude <= Radius * Radius) != Outside;

        public bool IsPinned(int particle) => _pinned.Contains(particle);

        public void Pin()
        {
            Unpin();
            if (_body == null || !_body.IsReady || _body.IsRigid || _body.State == null) return;
            SoftBodyState state = _body.State;
            Matrix4x4 simToWorld = _body.SimToWorld;
            for (int i = 0; i < state.ParticleCount; i++)
            {
                if (state.InvMass != null && i < state.InvMass.Length && state.InvMass[i] <= 0f) continue;
                Vector3 world = simToWorld.MultiplyPoint3x4(CoreConvert.ToVector3(state.RestPositions[i]));
                if (!InRegion(transform.InverseTransformPoint(world))) continue;
                _body.AddAttachment(i, world, Mathf.Max(0f, Compliance), Weight, _owner, 0f);
                _pinned.Add(i);
            }
        }

        public void Unpin()
        {
            if (_body != null && _body.State != null) _body.RemoveAttachments(_owner);
            _pinned.Clear();
        }
    }
}
