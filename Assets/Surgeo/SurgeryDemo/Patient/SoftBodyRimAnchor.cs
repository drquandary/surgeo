using UnityEngine;
using Surgeo.Core.Deformable;
using Surgeo.Runtime;

namespace Surgeo.Demo
{
    /// <summary>Parts that need to redo their setup after <see cref="PatientAssembly.ResetPatient"/> rebuilt the soft bodies.</summary>
    public interface IPatientPartReset
    {
        void OnPatientReset();
    }

    /// <summary>
    /// Holds the open rim of a surface soft body (a skin patch cut out of a larger model) in place with attachment
    /// constraints on its boundary particles, so the patch stays taut over what lies under it instead of sliding off.
    /// Only the particles that are boundary particles when it pins are held; the edges of a later incision stay free.
    /// Generic: any open surface body can use it (a cloth pinned along its edge).
    /// </summary>
    [RequireComponent(typeof(SoftBodyObject))]
    [AddComponentMenu("Surgeo/Demo/Soft Body Rim Anchor")]
    public class SoftBodyRimAnchor : MonoBehaviour, IPatientPartReset
    {
        [Tooltip("Attachment compliance (m/N); 0 holds the rim rigidly.")]
        public float Compliance = 1e-7f;
        [Range(0f, 1f)] public float Weight = 1f;

        public int PinnedCount { get; private set; }
        public int OwnerId => _owner;

        private SoftBodyObject _body;
        private int _owner;

        private void Awake()
        {
            _body = GetComponent<SoftBodyObject>();
            _owner = GrabOwnerIds.Next();
        }

        private void OnEnable() { Pin(); }

        private void Start() { if (PinnedCount == 0) Pin(); }

        private void OnDisable() { Unpin(); }

        public void OnPatientReset() { Pin(); }

        /// <summary>Creates one attachment per boundary particle at its current world position.</summary>
        public void Pin()
        {
            Unpin();
            if (_body == null || !_body.IsReady || _body.State == null) return;
            SoftBodyState state = _body.State;
            for (int i = 0; i < state.ParticleCount; i++)
            {
                if ((state.Flags[i] & ParticleFlags.Boundary) == 0) continue;
                _body.AddAttachment(i, _body.GetParticleWorldPosition(i), Mathf.Max(0f, Compliance), Weight, _owner, 0f);
                PinnedCount++;
            }
        }

        public void Unpin()
        {
            if (_body != null && _body.State != null) _body.RemoveAttachments(_owner);
            PinnedCount = 0;
        }
    }
}
