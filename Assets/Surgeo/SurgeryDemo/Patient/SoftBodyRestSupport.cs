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
        [Tooltip("With FollowShape: each held place goes with its own patch of the body (the rest shape fitted to the held particles within about LocalPatch of it) instead of with the body as a whole. A part a grasp draws carries its neighbours along and the rest stays: fitted as one block, the support held the gall bladder's free side where it was while a grasp drew the next particles 20 to 37 mm away (census p1s).")]
        public bool FollowLocal;
        [Tooltip("Patch cell size (m) for FollowLocal: a patch is the held particles in a cell and the cells round it.")]
        public float LocalPatch = 0.008f;
        [Tooltip("Seconds over which a released particle's support softens to ReleaseCompliance instead of letting go at once (0: at once). Let go at once while the liver's lift had drawn the bed 13 mm from where the support held the gall bladder, about 600 particles round the pouch's grasp sprang 16 mm in one physics step (run j14v, step 9).")]
        public float ReleaseSeconds = 0f;
        [Tooltip("Compliance (m/N) a released particle's support softens to over ReleaseSeconds; it is then as good as gone (taken off at the next pin).")]
        public float ReleaseCompliance = 100f;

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
        private readonly Dictionary<int, float> _fading = new Dictionary<int, float>(); // released particle, when it began to let go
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
            long fcStart = Surgeo.Runtime.FrameCost.Begin();
            try
            {
                if (FollowShape) Follow();
                else _turn = Quat.Identity;
                if (_fading.Count > 0) Fade();
            }
            finally { Surgeo.Runtime.FrameCost.End("Script SoftBodyRestSupport FixedUpdate", fcStart); }
        }

        /// <summary>Softens the supports of the particles letting go, from Compliance to ReleaseCompliance on a log scale over ReleaseSeconds.</summary>
        private void Fade()
        {
            if (_body == null || _body.State == null) return;
            var items = _body.State.Attachments.Items;
            bool any = false;
            float lo = Mathf.Log(Mathf.Max(1e-9f, Compliance)), hi = Mathf.Log(Mathf.Max(Compliance, ReleaseCompliance, 1e-9f));
            for (int i = 0; i < _body.State.Attachments.Count; i++)
            {
                if (items[i].Owner != _owner || !_fading.TryGetValue(items[i].Particle, out float from)) continue;
                float g = Mathf.Clamp01((Time.time - from) / Mathf.Max(1e-3f, ReleaseSeconds));
                items[i].Compliance = Mathf.Exp(Mathf.Lerp(lo, hi, g));
                if (g < 1f) any = true;
            }
            if (!any) _fading.Clear();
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
            if (FollowLocal && (_patchKnown != n || _patchMembers == null)) BuildPatches(s);
            if (FollowLocal && _patchMembers != null)
                for (int k = 0; k < _patchMembers.Length; k++)
                    _patchOk[k] = RigidFit.Fit(s.Positions, s.RestPositions, _patchMembers[k], n, ref _patchTurn[k], out _patchC[k], out _patchC0[k]);
            var items = s.Attachments.Items;
            for (int i = 0; i < s.Attachments.Count; i++)
            {
                if (items[i].Owner != _owner) continue;
                int p = items[i].Particle;
                if (p < 0 || p >= n) continue;
                int k = FollowLocal && _homePatch != null && p < _homePatch.Length ? _homePatch[p] : -1;
                items[i].Target = k >= 0 && _patchOk[k] ? RigidFit.Place(s.RestPositions[p], _patchTurn[k], _patchC[k], _patchC0[k])
                    : RigidFit.Place(s.RestPositions[p], _turn, c, c0);
            }
        }

        private int[][] _patchMembers;
        private int[] _homePatch;
        private Quat[] _patchTurn;
        private Vec3[] _patchC, _patchC0;
        private bool[] _patchOk;
        private int _patchKnown = -1;

        /// <summary>Patches on the rest shape: the held particles of each occupied cell and of the 26 cells round it.</summary>
        private void BuildPatches(SoftBodyState s)
        {
            int n = s.ParticleCount;
            float cell = Mathf.Max(1e-4f, LocalPatch * _body.WorldToSimScale), inv = 1f / cell;
            long Key(int x, int y, int z) => ((long)(x & 0x1FFFFF) << 42) | ((long)(y & 0x1FFFFF) << 21) | (long)(z & 0x1FFFFF);
            var cells = new Dictionary<long, List<int>>();
            var cellOf = new Dictionary<int, (int x, int y, int z)>();
            foreach (int p in _supported)
            {
                if (p < 0 || p >= n) continue;
                Vec3 r = s.RestPositions[p];
                int x = Mathf.FloorToInt(r.x * inv), y = Mathf.FloorToInt(r.y * inv), z = Mathf.FloorToInt(r.z * inv);
                long key = Key(x, y, z);
                if (!cells.TryGetValue(key, out var list)) cells[key] = list = new List<int>();
                list.Add(p);
                cellOf[p] = (x, y, z);
            }
            var index = new Dictionary<long, int>();
            var members = new List<int[]>();
            foreach (var kv in cells)
            {
                int any = kv.Value[0];
                var (x, y, z) = cellOf[any];
                var m = new List<int>();
                for (int dx = -1; dx <= 1; dx++) for (int dy = -1; dy <= 1; dy++) for (int dz = -1; dz <= 1; dz++)
                    if (cells.TryGetValue(Key(x + dx, y + dy, z + dz), out var near)) m.AddRange(near);
                index[kv.Key] = members.Count;
                members.Add(m.ToArray());
            }
            _patchMembers = members.ToArray();
            _patchTurn = new Quat[_patchMembers.Length];
            for (int k = 0; k < _patchTurn.Length; k++) _patchTurn[k] = _turn;
            _patchC = new Vec3[_patchMembers.Length]; _patchC0 = new Vec3[_patchMembers.Length]; _patchOk = new bool[_patchMembers.Length];
            _homePatch = new int[n];
            for (int p = 0; p < n; p++) _homePatch[p] = -1;
            foreach (var kv in cellOf) _homePatch[kv.Key] = index[Key(kv.Value.x, kv.Value.y, kv.Value.z)];
            _patchKnown = n;
        }

        /// <summary>Stops supporting these particles (until a reset) and pins the rest again.</summary>
        public void Release(IEnumerable<int> particles)
        {
            if (particles == null) return;
            if (ReleaseSeconds > 0f && SupportedCount > 0)
            {
                foreach (int p in particles) if (_released.Add(p) && _supported.Contains(p) && !_fading.ContainsKey(p)) _fading[p] = Time.time;
                return;
            }
            foreach (int p in particles) _released.Add(p);
            if (SupportedCount > 0 || _known > 0) Pin();
        }

        public bool IsReleased(int particle) => _released.Contains(particle);

        /// <summary>One soft attachment per particle (boundary particles skipped when a rim anchor holds them).</summary>
        public void Pin()
        {
            _fading.Clear();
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
            _patchKnown = -1;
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
