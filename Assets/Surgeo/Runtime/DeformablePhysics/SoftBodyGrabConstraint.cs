using System;
using System.Collections.Generic;
using Surgeo.Core;
using Surgeo.Core.Deformable;
using UnityEngine;

namespace Surgeo.Runtime
{
    /// <summary>
    /// A grasp on a soft body: attachment constraints on the particles near a world point, weighted by distance,
    /// whose targets follow an anchor transform (a finger tip, a forceps jaw). One instance per (hand or jaw) x body.
    /// <see cref="Update"/> moves the targets rigidly with the anchor through SoftBodyObject.MoveAttachments and must be
    /// called every FixedUpdate before the manager steps (the manager runs last in FixedUpdate, see SoftBodyManager).
    /// <see cref="EstimatedForce"/> is the sum over the attachments of |p - target| / (compliance + w h^2), the force
    /// one XPBD pass would apply to close the residual; it is what the grasp code compares against the grip strength.
    /// </summary>
    public sealed class SoftBodyGrabConstraint
    {
        private readonly SoftBodyObject _body;
        private readonly int _owner;
        private readonly List<int> _particles = new List<int>(32);
        private readonly List<Vector3> _localOffsets = new List<Vector3>(32);
        private readonly List<float> _weights = new List<float>(32);
        private readonly Func<Vector3, Vector3> _map;
        private Transform _anchor;
        private Vector3 _prevAnchorPosition;
        private Quaternion _prevAnchorRotation;
        private Matrix4x4 _delta;
        private Vector3 _localCenter;
        private float _compliance;
        private bool _attached;

        public SoftBodyGrabConstraint(SoftBodyObject body, int owner)
        {
            _body = body ?? throw new ArgumentNullException(nameof(body));
            _owner = owner;
            _map = MapTarget;
        }

        public SoftBodyObject Body => _body;
        public int Owner => _owner;
        public bool IsAttached => _attached;
        public int ParticleCount => _attached ? _particles.Count : 0;
        public Transform Anchor => _anchor;
        public IReadOnlyList<int> Particles => _particles;
        /// <summary>True when the solver broke at least one of this grasp's attachments during the last step (slip).</summary>
        public bool SlippedThisStep => _attached && _body.AttachmentsBrokenThisStep(_owner);

        /// <summary>Current world position of the grasp centre (follows the anchor).</summary>
        public Vector3 WorldCenter => _attached && _anchor != null ? _anchor.TransformPoint(_localCenter) : Vector3.zero;

        /// <summary>
        /// Picks the particles within worldRadius of worldCenter (closest first, boundaryOnly restricts to boundary particles,
        /// for grabbing a wound edge), weights them 1 at the centre down to 0.25 at the radius and creates the attachments.
        /// Returns false when no particle is in range.
        /// </summary>
        public bool Attach(Vector3 worldCenter, float worldRadius, Transform anchor, float compliance = 1e-6f, float breakForce = 0f, bool boundaryOnly = false)
        {
            Release();
            if (anchor == null || _body.State == null) return false;
            _particles.Clear();
            int found = _body.FindParticlesNear(worldCenter, worldRadius, _particles, boundaryOnly);
            if (found == 0) return false;
            _anchor = anchor;
            _compliance = Mathf.Max(0f, compliance);
            _localOffsets.Clear();
            _weights.Clear();
            float invR = worldRadius > 1e-6f ? 1f / worldRadius : 0f;
            for (int i = 0; i < _particles.Count; i++)
            {
                int p = _particles[i];
                Vector3 pw = _body.GetParticleWorldPosition(p);
                float d = Vector3.Distance(pw, worldCenter) * invR;
                float w = Mathf.Clamp(1f - 0.75f * d * d, 0.25f, 1f);
                _weights.Add(w);
                _localOffsets.Add(anchor.InverseTransformPoint(pw));
                _body.AddAttachment(p, pw, _compliance, w, _owner, breakForce);
            }
            _localCenter = anchor.InverseTransformPoint(worldCenter);
            _prevAnchorPosition = anchor.position;
            _prevAnchorRotation = anchor.rotation;
            _attached = true;
            return true;
        }

        /// <summary>Moves every target with the anchor's motion since the last call. Call every FixedUpdate.</summary>
        public void Update()
        {
            if (!_attached) return;
            if (_anchor == null || _body == null || _body.State == null) { Release(); return; }
            Vector3 pos = _anchor.position;
            Quaternion rot = _anchor.rotation;
            if (pos == _prevAnchorPosition && rot == _prevAnchorRotation) return;
            // Rigid delta from the previous anchor pose to the current one (scale is not part of a grasp).
            Matrix4x4 now = Matrix4x4.TRS(pos, rot, Vector3.one);
            Matrix4x4 before = Matrix4x4.TRS(_prevAnchorPosition, _prevAnchorRotation, Vector3.one);
            _delta = now * before.inverse;
            _body.MoveAttachments(_owner, _map);
            _prevAnchorPosition = pos;
            _prevAnchorRotation = rot;
        }

        private Vector3 MapTarget(Vector3 worldTarget) => _delta.MultiplyPoint3x4(worldTarget);

        /// <summary>Snaps every target to its stored anchor local offset (removes drift after many Update calls).</summary>
        public void Resync()
        {
            if (!_attached || _anchor == null) return;
            var state = _body.State;
            if (state == null) return;
            Matrix4x4 worldToSim = _body.WorldToSim;
            var att = state.Attachments;
            for (int i = 0; i < att.Count; i++)
            {
                ref AttachmentConstraintData a = ref att.Items[i];
                if (a.Owner != _owner) continue;
                int k = _particles.IndexOf(a.Particle);
                if (k < 0) continue;
                a.Target = CoreConvert.ToVec3(worldToSim.MultiplyPoint3x4(_anchor.TransformPoint(_localOffsets[k])));
            }
        }

        public void Release()
        {
            if (_attached && _body != null) _body.RemoveAttachments(_owner);
            _attached = false;
            _anchor = null;
            _particles.Clear();
            _localOffsets.Clear();
            _weights.Clear();
        }

        /// <summary>Sum of the per attachment residual forces (newtons, world units), see the class summary.</summary>
        public float EstimatedForce
        {
            get
            {
                if (!_attached) return 0f;
                var state = _body.State;
                if (state == null) return 0f;
                float substeps = Mathf.Max(1, _body.Substeps);
                float h = Time.fixedDeltaTime / substeps;
                float h2 = h * h;
                float sum = 0f;
                var att = state.Attachments;
                for (int i = 0; i < att.Count; i++)
                {
                    ref AttachmentConstraintData a = ref att.Items[i];
                    if (a.Owner != _owner) continue;
                    if (a.Particle < 0 || a.Particle >= state.ParticleCount) continue;
                    float w = state.InvMass[a.Particle];
                    if (w <= 0f) continue;
                    // Simulation space is metric (masses come from the sim geometry), so the residual stays in sim units.
                    float residual = Vec3.Distance(state.Positions[a.Particle], a.Target);
                    // compliance is in m/N, w h^2 in m/N as well: residual / (compliance + w h^2) is a force.
                    sum += a.Weight * residual / Mathf.Max(1e-9f, a.Compliance + w * h2);
                }
                return sum;
            }
        }
    }
}
