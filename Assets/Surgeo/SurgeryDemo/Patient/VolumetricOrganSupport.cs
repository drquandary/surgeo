using System;
using System.Collections.Generic;
using UnityEngine;
using Surgeo.Core;
using Surgeo.Core.Deformable;
using Surgeo.Runtime;

namespace Surgeo.Demo
{
    /// <summary>
    /// Holds a <see cref="VolumetricOrganBody"/> loosely where it lies, standing in for the ligaments, vessels and
    /// neighbouring organs the model does not include (the organ cutting lab's support, as a component). Every particle
    /// gets one soft attachment to its rest position. Particles a cut makes are supported too, when the cut is committed
    /// (the worker's CutGeometryCommitted, or the body's TopologyChanged for a cut made on the Unity thread), except the
    /// particles of a wound (a second particle at a rest point that already has one): the wound edges hang free and the
    /// incision shows as a line. A rebuilt organ (a new state) is supported again from scratch. <see cref="Release"/>
    /// lets particles go for good (a piece cut off and lifted out).
    /// </summary>
    [RequireComponent(typeof(VolumetricOrganBody))]
    [AddComponentMenu("Surgeo/Demo/Volumetric Organ Support")]
    public class VolumetricOrganSupport : MonoBehaviour, IPatientPartReset
    {
        [Tooltip("Attachment compliance (m/N); the organ cutting lab uses 0.05.")]
        public float Compliance = 0.05f;
        [Range(0f, 1f)] public float Weight = 1f;

        public int SupportedCount { get; private set; }
        public int ReleasedCount => _released.Count;

        private VolumetricOrganBody _organ;
        private SoftBodyObject _body;
        private SoftBodyState _state;
        private int _owner, _known;
        private readonly HashSet<(long, long, long)> _restKeys = new HashSet<(long, long, long)>();
        private readonly HashSet<int> _released = new HashSet<int>();
        private readonly HashSet<int> _wound = new HashSet<int>();

        private void Awake()
        {
            _organ = GetComponent<VolumetricOrganBody>();
            _body = GetComponent<SoftBodyObject>();
            _owner = GrabOwnerIds.Next();
        }

        private void OnEnable()
        {
            if (_organ != null) _organ.CutGeometryCommitted += OnCommitted;
            if (_body != null) _body.TopologyChanged += OnTopologyChanged;
            Refresh();
        }

        private void OnDisable()
        {
            if (_organ != null) _organ.CutGeometryCommitted -= OnCommitted;
            if (_body != null) _body.TopologyChanged -= OnTopologyChanged;
            if (_body != null && _body.State != null) _body.RemoveAttachments(_owner);
            _state = null;
        }

        // The organ builds in its Start (execution order -200); a rebuild (reset, Build) makes a new state.
        private void Start() => Refresh();
        private void FixedUpdate()
        {
            long fcStart = Surgeo.Runtime.FrameCost.Begin();
            try { Refresh(); }
            finally { Surgeo.Runtime.FrameCost.End("Script VolumetricOrganSupport FixedUpdate", fcStart); }
        }

        public void OnPatientReset() { _released.Clear(); _state = null; Refresh(); }

        private void OnCommitted(VolumetricOrganBody organ) => SupportNew();
        private void OnTopologyChanged(SoftBodyObject body) => SupportNew();

        /// <summary>Supports everything again when the organ has a state this support has not seen (built or rebuilt).</summary>
        private void Refresh()
        {
            if (_body == null || _organ == null || _organ.Model == null || _body.State == null) return;
            if (ReferenceEquals(_state, _body.State)) return;
            SupportAll();
        }

        /// <summary>One soft attachment on every particle at its rest position (released ones and fixed ones excepted).</summary>
        public void SupportAll()
        {
            if (_body == null || _body.State == null) return;
            SoftBodyState s = _body.State;
            _body.RemoveAttachments(_owner);
            _state = s;
            _restKeys.Clear();
            _wound.Clear();
            SupportedCount = 0;
            for (int i = 0; i < s.ParticleCount; i++)
            {
                _restKeys.Add(RestKey(s.RestPositions[i]));
                Support(s, i);
            }
            _known = s.ParticleCount;
            _body.Solver?.Wake();
        }

        /// <summary>Supports the particles made since the last call (not the second particle of a wound).</summary>
        public void SupportNew()
        {
            if (_body == null || _body.State == null) return;
            SoftBodyState s = _body.State;
            if (!ReferenceEquals(_state, s)) { SupportAll(); return; }
            if (s.ParticleCount < _known) { SupportAll(); return; }
            for (int i = _known; i < s.ParticleCount; i++)
            {
                if (_restKeys.Add(RestKey(s.RestPositions[i]))) Support(s, i);
                else _wound.Add(i);
            }
            _known = s.ParticleCount;
        }

        /// <summary>Stops supporting these particles (until a reset or rebuild).</summary>
        public void Release(IEnumerable<int> particles)
        {
            if (particles == null || _body == null || _body.State == null) return;
            foreach (int p in particles) _released.Add(p);
            // Attachments of this owner on released particles go: remove all, then support the others again.
            SoftBodyState s = _body.State;
            _body.RemoveAttachments(_owner);
            SupportedCount = 0;
            for (int i = 0; i < s.ParticleCount && i < _known; i++) Support(s, i);
            _body.Solver?.Wake();
        }

        public bool IsReleased(int particle) => _released.Contains(particle);

        private void Support(SoftBodyState s, int i)
        {
            if (_released.Contains(i) || _wound.Contains(i)) return;
            if (s.InvMass != null && i < s.InvMass.Length && s.InvMass[i] <= 0f) return;
            s.AddAttachment(i, s.RestPositions[i], Mathf.Max(0f, Compliance), Weight, _owner);
            SupportedCount++;
        }

        private static (long, long, long) RestKey(Vec3 r) => ((long)Math.Round(r.x * 1e7), (long)Math.Round(r.y * 1e7), (long)Math.Round(r.z * 1e7));
    }
}
