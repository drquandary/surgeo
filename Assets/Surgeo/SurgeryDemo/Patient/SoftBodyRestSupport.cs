using System.Collections.Generic;
using UnityEngine;
using Surgeo.Core;
using Surgeo.Core.Deformable;
using Surgeo.Runtime;

namespace Surgeo.Demo
{
    /// <summary>
    /// Holds every particle of a soft body loosely at the place it had when the body started, standing in for the tissue
    /// around it that the model does not include: the fat and muscle of the abdominal wall under a skin patch cut out of a
    /// whole body skin, the ligaments and neighbouring organs around a liver. Without it the skin patch (a curved shell
    /// with nothing under it) collapses onto the organ and folds, and a soft organ flattens on the table like an excised
    /// one. Each particle gets one soft attachment, so hands, forceps and probes still deform the tissue locally and an
    /// incision can still be pulled open. Each particle is held at its rest position. Along a cut the support becomes
    /// softer (CutRadius, CutComplianceScale), like tissue separated along an incision: the wound edges still keep their
    /// shape against gravity but a light pull opens them.
    /// Boundary particles are left to <see cref="SoftBodyRimAnchor"/> when the body has one, and the edges of an incision
    /// (boundary particles too) stay free, so retractors can open the wound. Two exceptions get the softened support, or
    /// they would hang down or fall through the body: a cut edge particle with no inside neighbour (a strip one or two
    /// particles wide between blade passes), and every particle of a loose piece that nothing holds. <see cref="Release"/> lets particles go for good (a piece cut
    /// free and lifted out keeps no hold to where it used to lie).
    /// </summary>
    [RequireComponent(typeof(SoftBodyObject))]
    [AddComponentMenu("Surgeo/Demo/Soft Body Rest Support")]
    public class SoftBodyRestSupport : MonoBehaviour, IPatientPartReset
    {
        [Tooltip("Attachment compliance (m/N). 0.1 m/N: a 0.1 N pull on one particle moves it 1 cm, while gravity on a skin particle (about 0.3 g) moves it about 0.3 mm.")]
        public float Compliance = 0.1f;
        [Range(0f, 1f)] public float Weight = 1f;
        [Tooltip("Particles within this distance (m) of a cut get the softer support below. 0 keeps the normal support everywhere.")]
        public float CutRadius = 0.02f;
        [Tooltip("Compliance multiplier near a cut. 5 with Compliance 0.1: gravity sags a skin particle about 1.5 mm, a 0.02 N pull opens it 1 cm.")]
        public float CutComplianceScale = 5f;
        [Tooltip("The held places go with the body as a whole (the rest shape moved by the body's best rigid fit every physics step): it keeps its shape where it is carried instead of being held where it lay. For an organ taken out (a gall bladder off its bed): without any hold its hollow wall crumpled.")]
        public bool FollowShape;

        public int SupportedCount { get; private set; }
        /// <summary>The owner id of this support's attachments.</summary>
        public int Owner => _owner;
        public int SoftenedCount => _softened.Count;
        public int ReleasedCount => _released.Count;

        private SoftBodyObject _body;
        private int _owner;
        private int _known;
        private readonly HashSet<int> _softened = new HashSet<int>();
        private readonly HashSet<int> _released = new HashSet<int>();
        private readonly List<int> _near = new List<int>();

        private void Awake()
        {
            _body = GetComponent<SoftBodyObject>();
            _owner = GrabOwnerIds.Next();
        }

        private void OnEnable()
        {
            if (_body != null) _body.TopologyChanged += OnTopologyChanged;
            Pin();
        }

        private void Start() { if (SupportedCount == 0) Pin(); }

        private void OnDisable()
        {
            if (_body != null) _body.TopologyChanged -= OnTopologyChanged;
            Unpin();
        }

        public void OnPatientReset() { _softened.Clear(); _released.Clear(); FollowShape = false; _turn = Quat.Identity; Pin(); }

        private void FixedUpdate()
        {
            if (FollowShape) Follow();
            else _turn = Quat.Identity;
        }

        private Quat _turn = Quat.Identity;

        /// <summary>Moves the held places with the body: each to its rest position under the held particles' best rigid fit (<see cref="RigidFit"/>, started from the last one).</summary>
        private void Follow()
        {
            if (_body == null || _body.State == null || SupportedCount == 0) return;
            SoftBodyState s = _body.State;
            if (s.RestPositions == null) return;
            int n = s.ParticleCount;
            if (!RigidFit.Fit(s.Positions, s.RestPositions, _supported, n, ref _turn, out Vec3 c, out Vec3 c0)) return;
            var items = s.Attachments.Items;
            for (int i = 0; i < s.Attachments.Count; i++)
            {
                if (items[i].Owner != _owner) continue;
                int p = items[i].Particle;
                if (p >= 0 && p < n) items[i].Target = RigidFit.Place(s.RestPositions[p], _turn, c, c0);
            }
        }

        /// <summary>Stops supporting these particles (until a reset) and pins the rest again.</summary>
        public void Release(IEnumerable<int> particles)
        {
            if (particles == null) return;
            foreach (int p in particles) _released.Add(p);
            if (SupportedCount > 0 || _known > 0) Pin();
        }

        public bool IsReleased(int particle) => _released.Contains(particle);

        /// <summary>One soft attachment per particle (boundary particles skipped when a rim anchor holds them).</summary>
        public void Pin()
        {
            Unpin();
            if (_body == null || !_body.IsReady || _body.IsRigid || _body.State == null) return;
            bool skipBoundary = GetComponent<SoftBodyRimAnchor>() != null;
            SoftBodyState state = _body.State;
            for (int i = 0; i < state.ParticleCount; i++) Support(i, skipBoundary);
            LooseParticleCount = 0;
            EdgeOnlyCount = 0;
            if (skipBoundary)
            {
                SupportEdgeOnlyParticles();
                SupportLoosePieces();
            }
            _known = state.ParticleCount;
            // Pinned again (a cut) while it follows the body: straight to the followed places, not back to where it lay.
            if (FollowShape) Follow();
        }

        /// <summary>Cut edge particles without an inside neighbour that got support at the last pin (narrow strips).</summary>
        public int EdgeOnlyCount { get; private set; }

        /// <summary>True when this support holds the particle (at the last pin).</summary>
        public bool IsSupported(int particle) => _supported.Contains(particle);

        private readonly HashSet<int> _supported = new HashSet<int>();
        private bool[] _hasInside = System.Array.Empty<bool>();

        /// <summary>
        /// A wound edge particle is held in place through its inside neighbours, which have support. A cut edge particle
        /// with no inside neighbour at all lies in a strip one or two particles wide between blade passes; left free it
        /// hangs down through the body like a string. Those get the softened support too.
        /// </summary>
        private void SupportEdgeOnlyParticles()
        {
            SoftBodyState state = _body.State;
            int n = state.ParticleCount;
            if (_hasInside.Length < n) _hasInside = new bool[n * 2];
            System.Array.Clear(_hasInside, 0, n);
            var dist = state.Distance;
            for (int k = 0; k < dist.Count; k++)
            {
                int a = dist.Items[k].A, b = dist.Items[k].B;
                if (a < 0 || b < 0 || a >= n || b >= n) continue;
                if ((state.Flags[a] & ParticleFlags.Boundary) == 0) _hasInside[b] = true;
                if ((state.Flags[b] & ParticleFlags.Boundary) == 0) _hasInside[a] = true;
            }
            for (int i = 0; i < n; i++)
            {
                ParticleFlags f = state.Flags[i];
                if ((f & ParticleFlags.CutGenerated) == 0 || (f & ParticleFlags.Boundary) == 0 || _hasInside[i]) continue;
                if (_supported.Contains(i)) continue;
                int before = SupportedCount;
                Support(i, false);
                if (SupportedCount > before) EdgeOnlyCount++;
            }
        }

        /// <summary>Particles of loose pieces (no held particle of their own) that got support at the last pin.</summary>
        public int LooseParticleCount { get; private set; }

        private int[] _labels = System.Array.Empty<int>();
        private int[] _parents = System.Array.Empty<int>();

        /// <summary>
        /// Supports every particle of a piece that nothing holds: no attachment of any owner (this support, the rim
        /// anchor, a grasp), no released particle (released means meant to go) and no fixed particle. With the boundary
        /// left to the rim anchor, such a piece is a sliver cut out between two blade passes, all edge particles.
        /// </summary>
        private void SupportLoosePieces()
        {
            SoftBodyState state = _body.State;
            int n = state.ParticleCount;
            if (n == 0) return;
            if (_labels.Length < n) { _labels = new int[n * 2]; _parents = new int[n * 2]; }
            int pieces = SoftBodyPieces.Label(state, _labels, _parents);
            if (pieces < 2) return;
            var held = new bool[pieces];
            var attachments = state.Attachments;
            for (int k = 0; k < attachments.Count; k++)
            {
                int p = attachments.Items[k].Particle;
                if (p >= 0 && p < n) held[_labels[p]] = true;
            }
            foreach (int p in _released) if (p >= 0 && p < n) held[_labels[p]] = true;
            if (state.InvMass != null)
                for (int i = 0; i < n && i < state.InvMass.Length; i++) if (state.InvMass[i] <= 0f) held[_labels[i]] = true;
            for (int i = 0; i < n; i++)
            {
                if (held[_labels[i]]) continue;
                int before = SupportedCount;
                Support(i, false);
                if (SupportedCount > before) LooseParticleCount++;
            }
        }

        public void Unpin()
        {
            if (_body != null && _body.State != null) _body.RemoveAttachments(_owner);
            _supported.Clear();
            SupportedCount = 0;
            _known = 0;
        }

        private void OnTopologyChanged(SoftBodyObject body)
        {
            if (SupportedCount == 0 || body.State == null) return;
            int count = body.State.ParticleCount;
            if (count < _known) { _softened.Clear(); _released.Clear(); Pin(); return; } // rebuilt (reset): start over
            if (count == _known) return;
            if (CutRadius <= 0f)
            {
                for (int i = _known; i < count; i++) Support(i, false);
                _known = count;
                return;
            }
            // The new particles lie on the cut: soften them and everything near them, then pin everything again.
            for (int i = _known; i < count; i++)
            {
                _softened.Add(i);
                _near.Clear();
                body.FindParticlesNear(body.GetParticleWorldPosition(i), CutRadius, _near, false, false);
                for (int k = 0; k < _near.Count; k++) _softened.Add(_near[k]);
            }
            Pin();
        }

        private void Support(int particle, bool skipBoundary)
        {
            SoftBodyState state = _body.State;
            if (skipBoundary && (state.Flags[particle] & ParticleFlags.Boundary) != 0) return;
            if (_released.Contains(particle)) return;
            if (state.InvMass != null && particle < state.InvMass.Length && state.InvMass[particle] <= 0f) return;
            // Hold at the rest position (not the current one) so a deformation at the moment of pinning is not kept.
            Vector3 target = state.RestPositions != null && particle < state.RestPositions.Length
                ? _body.SimToWorld.MultiplyPoint3x4(CoreConvert.ToVector3(state.RestPositions[particle]))
                : _body.GetParticleWorldPosition(particle);
            float compliance = Mathf.Max(0f, Compliance) * (_softened.Contains(particle) ? Mathf.Max(1f, CutComplianceScale) : 1f);
            _body.AddAttachment(particle, target, compliance, Weight, _owner, 0f);
            _supported.Add(particle);
            SupportedCount++;
        }
    }
}
