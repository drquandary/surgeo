using System.Collections.Generic;
using Surgeo.Core.Deformable;
using UnityEngine;

namespace Surgeo.Runtime
{
    /// <summary>
    /// Holds a soft sheet (a mesentery-like fold) where it is fixed and where it meets another body: the particles near
    /// the Pinned points stay where they are (the root), the particles near the Linked points (and the LinkedIndices
    /// particles) follow the nearest particle of Follow (the organ in the fold's free edge) at their rest offset from
    /// it, every physics step before the soft bodies step. With Turn the offset is kept in a frame of three particles of
    /// Follow round that one, so it turns with the organ (a fixed offset left a sheet that followed an organ that turned
    /// stretched into strips). Points are in the Space transform's local space (the patient root). When the sheet is cut
    /// (its topology changes) the anchors are found again from the rest positions.
    /// </summary>
    [AddComponentMenu("Surgeo/Tissue/Sheet Anchors")]
    [DefaultExecutionOrder(-50)]
    public sealed class SheetAnchors : MonoBehaviour
    {
        public SoftBodyObject Sheet;
        public SoftBodyObject Follow;
        public Transform Space;
        public Vector3[] Pinned = new Vector3[0];
        public Vector3[] Linked = new Vector3[0];
        [Tooltip("Particles within this distance (m, rest) of a point are anchored.")]
        public float Radius = 0.0025f;
        public float Compliance = 1e-6f;
        [Tooltip("Particles of the sheet (by index) that follow too, besides those near the Linked points.")]
        public List<int> LinkedIndices = new List<int>();
        [Tooltip("The rest offset turns with the followed body (a frame of three of its particles).")]
        public bool Turn;
        [Tooltip("Each linked particle keeps the offset it has now from its partner (in the turning frame as it is now), not the rest offset: set up after the bodies moved, the rest offset snapped the linked particles to where they lay at rest round their partner (the cystic duct's stump and the peritoneum over the triangle jumped onto the gall bladder in one frame, recorded run m17v).")]
        public bool KeepCurrent;
        [Tooltip("An anchor's target moves at most this fast (m/s, world; 0: at once): found again after a cut, a pin starts where its particle is and goes back to its rest place, and a link where its target was, so a cut does not snap the anchors; a link follows its partner no faster than this (a turning frame swung links 10 mm in one step while the hook divided the peritoneum over Calot's triangle, jump probe, run j9, step 10).")]
        public float MaxTargetSpeed;

        public int PinnedCount { get; private set; }
        /// <summary>The owner id of the pinned particles' attachments.</summary>
        public int PinOwner => _ownerPin;
        public int LinkedCount { get; private set; }
        /// <summary>The anchors by the owner id of their links' attachments. The dissect world leaves out the links between two
        /// bodies it holds: both are particles of its one solver and the shared blocks join them, and a link's target is where
        /// the partner was when the solver was last read back, a frame or two late, so the two chased each other and the
        /// tissue flipped between two places on alternate frames (run dw26).</summary>
        public static readonly Dictionary<int, SheetAnchors> LinkAnchors = new Dictionary<int, SheetAnchors>();
        void OnDestroy() { LinkAnchors.Remove(_ownerLink); }

        struct Link { public int Sheet, Follow, A, B; public Vector3 Offset; }

        readonly List<Link> _links = new List<Link>();
        readonly List<(int particle, Vector3 goal)> _pins = new List<(int, Vector3)>();
        // The target each anchored particle was last given (world), kept across a cut.
        readonly Dictionary<int, Vector3> _shown = new Dictionary<int, Vector3>();
        readonly HashSet<int> _letGo = new HashSet<int>();
        readonly List<int> _scratch = new List<int>(64);
        int _ownerPin, _ownerLink;
        int _topology = int.MinValue;
        SoftBodyState _state;

        void Awake()
        {
            _ownerPin = GrabOwnerIds.Next();
            _ownerLink = GrabOwnerIds.Next();
            LinkAnchors[_ownerLink] = this;
        }

        Vector3 W(Vector3 local) => Space != null ? Space.TransformPoint(local) : local;

        void FixedUpdate()
        {
            long fcStart = Surgeo.Runtime.FrameCost.Begin();
            try
            {
                if (Sheet == null || Sheet.State == null) return;
                if (!ReferenceEquals(_state, Sheet.State) || Sheet.State.TopologyVersion != _topology) Setup();
                SoftBodyState s = Sheet.State;
                Matrix4x4 toSim = Sheet.WorldToSim;
                var items = s.Attachments.Items;
                float most = MaxTargetSpeed * Time.fixedDeltaTime;
                if (MaxTargetSpeed > 0f && _pins.Count > 0)
                {
                    // The pins back to their rest places, no faster than MaxTargetSpeed.
                    int pk = 0;
                    for (int i = 0; i < s.Attachments.Count && pk < _pins.Count; i++)
                    {
                        if (items[i].Owner != _ownerPin) continue;
                        var (particle, goal) = _pins[pk++];
                        Vector3 at = _shown.TryGetValue(particle, out Vector3 w) ? w : goal;
                        if (at == goal) continue;
                        at = Vector3.MoveTowards(at, goal, most);
                        _shown[particle] = at;
                        items[i].Target = CoreConvert.ToVec3(toSim.MultiplyPoint3x4(at));
                    }
                }
                if (Follow == null || Follow.State == null || _links.Count == 0) return;
                if (DissectWorld.Instance != null && DissectWorld.Instance.LinksLeft(Sheet, Follow)) return;
                // The linked particles' targets: where their partner is now, at the rest offset.
                int k = 0;
                for (int i = 0; i < s.Attachments.Count && k <= _links.Count; i++)
                {
                    if (items[i].Owner != _ownerLink) continue;
                    // Attachments of the owner were added in link order.
                    if (k >= _links.Count) break;
                    Link l = _links[k++];
                    if (l.Follow >= Follow.State.ParticleCount) continue;
                    Vector3 o = Follow.GetParticleWorldPosition(l.Follow);
                    Vector3 target = o + l.Offset;
                    if (l.A >= 0 && l.A < Follow.State.ParticleCount && l.B >= 0 && l.B < Follow.State.ParticleCount)
                    {
                        Frame(o, Follow.GetParticleWorldPosition(l.A), Follow.GetParticleWorldPosition(l.B), out Vector3 e1, out Vector3 e2, out Vector3 n);
                        target = o + e1 * l.Offset.x + e2 * l.Offset.y + n * l.Offset.z;
                    }
                    if (MaxTargetSpeed > 0f)
                    {
                        if (_shown.TryGetValue(l.Sheet, out Vector3 was)) target = Vector3.MoveTowards(was, target, most);
                        _shown[l.Sheet] = target;
                    }
                    items[i].Target = CoreConvert.ToVec3(toSim.MultiplyPoint3x4(target));
                }
            }
            finally { Surgeo.Runtime.FrameCost.End("Script SheetAnchors FixedUpdate", fcStart); }
        }

        /// <summary>
        /// Lets go of the sheet where it follows the given particles of Follow (a piece of the organ taken out: the
        /// appendix in the bag): the sheet there stays where the rest of it holds it. Kept after a cut. (The fold had
        /// followed the specimen out through the port and stretched into long strips across the picture.)
        /// </summary>
        public void LetGoOf(IReadOnlyList<int> followParticles)
        {
            foreach (int p in followParticles) _letGo.Add(p);
            if (Sheet != null && Sheet.State != null) Setup();
        }

        /// <summary>Follows the whole organ again (a reset).</summary>
        public void HoldAll()
        {
            if (_letGo.Count == 0) return;
            _letGo.Clear();
            if (Sheet != null && Sheet.State != null) Setup();
        }

        /// <summary>Finds the anchored particles again (after a cut) and makes their attachments.</summary>
        public void Setup()
        {
            SoftBodyState s = Sheet.State;
            _state = s;
            _topology = s.TopologyVersion;
            Sheet.RemoveAttachments(_ownerPin);
            Sheet.RemoveAttachments(_ownerLink);
            _links.Clear();
            _pins.Clear();
            Matrix4x4 sheetToWorld = Sheet.SimToWorld;
            var taken = new HashSet<int>();
            PinnedCount = 0;
            foreach (Vector3 local in Pinned)
            {
                Vector3 w = W(local);
                foreach (int p in RestNear(Sheet, w, Radius))
                {
                    if (!taken.Add(p)) continue;
                    Vector3 goal = sheetToWorld.MultiplyPoint3x4(CoreConvert.ToVector3(s.RestPositions[p]));
                    Vector3 start = goal;
                    if (MaxTargetSpeed > 0f)
                    {
                        // Where it was last held, or (new) where it is.
                        if (!_shown.TryGetValue(p, out start)) start = Sheet.GetParticleWorldPosition(p);
                        _shown[p] = start;
                        _pins.Add((p, goal));
                    }
                    Sheet.AddAttachment(p, start, Compliance, 1f, _ownerPin, 0f);
                    PinnedCount++;
                }
            }
            // The root pins hold the sheet where it is fixed to the anatomy, on purpose: the solver does not put their targets out.
            if (!Sheet.AnatomyTieOwners.Contains(_ownerPin)) Sheet.AnatomyTieOwners.Add(_ownerPin);
            LinkedCount = 0;
            // Both bodies in the dissect world: its shared blocks join them and it leaves these links out, so none are made
            // (finding 4,550 of them took 1.7 s in one frame at the end of step 13, and each cut found them again, run p41).
            bool left = DissectWorld.Instance != null && DissectWorld.Instance.LinksLeft(Sheet, Follow);
            if (!left && Follow != null && Follow.State != null)
            {
                Matrix4x4 followToWorld = Follow.SimToWorld;
                SoftBodyState f = Follow.State;
                var followRest = new Vector3[f.ParticleCount];
                for (int j = 0; j < followRest.Length; j++) followRest[j] = followToWorld.MultiplyPoint3x4(CoreConvert.ToVector3(f.RestPositions[j]));
                var frames = new Dictionary<int, (int a, int b)>();
                void LinkParticle(int p)
                {
                    if (p < 0 || p >= s.ParticleCount || !taken.Add(p)) return;
                    Vector3 rest = sheetToWorld.MultiplyPoint3x4(CoreConvert.ToVector3(s.RestPositions[p]));
                    int best = -1;
                    float bd = float.MaxValue;
                    for (int j = 0; j < followRest.Length; j++)
                    {
                        float d = (followRest[j] - rest).sqrMagnitude;
                        if (d < bd) { bd = d; best = j; }
                    }
                    if (best < 0 || _letGo.Contains(best)) return;
                    Vector3 partnerRest = followRest[best];
                    // The offset from the partner and the frame round it: at rest, or as they lie now (KeepCurrent).
                    Vector3 self = KeepCurrent ? Sheet.GetParticleWorldPosition(p) : rest;
                    Vector3 partner = KeepCurrent ? Follow.GetParticleWorldPosition(best) : partnerRest;
                    Vector3 off = self - partner;
                    Vector3 worldOff = off;
                    int fa = -1, fb = -1;
                    if (Turn)
                    {
                        if (!frames.TryGetValue(best, out var fr)) { fr = FrameParticles(followRest, best); frames[best] = fr; }
                        fa = fr.a; fb = fr.b;
                        if (fa >= 0 && fb >= 0)
                        {
                            Vector3 pa = KeepCurrent ? Follow.GetParticleWorldPosition(fa) : followRest[fa];
                            Vector3 pb = KeepCurrent ? Follow.GetParticleWorldPosition(fb) : followRest[fb];
                            Frame(partner, pa, pb, out Vector3 e1, out Vector3 e2, out Vector3 n);
                            off = new Vector3(Vector3.Dot(off, e1), Vector3.Dot(off, e2), Vector3.Dot(off, n));
                        }
                    }
                    var link = new Link { Sheet = p, Follow = best, A = fa, B = fb, Offset = off };
                    _links.Add(link);
                    Vector3 target = Follow.GetParticleWorldPosition(best) + worldOff;
                    // Where it was last held, or (new: a particle a cut made) where it is: a cut's new particles linked
                    // at their rest offset jumped 8 to 11 mm onto it in one step (jump probe, run j13, step 10).
                    if (MaxTargetSpeed > 0f)
                    {
                        if (!_shown.TryGetValue(p, out target)) target = Sheet.GetParticleWorldPosition(p);
                        _shown[p] = target;
                    }
                    Sheet.AddAttachment(p, target, Compliance, 1f, _ownerLink, 0f);
                    LinkedCount++;
                }
                foreach (Vector3 local in Linked)
                    foreach (int p in RestNear(Sheet, W(local), Radius)) LinkParticle(p);
                foreach (int p in LinkedIndices) LinkParticle(p);
            }
        }

        /// <summary>
        /// Two particles near particle o (rest, world) for a frame round it: the nearest at least 0.8 mm away, and of
        /// those within 5 mm the one farthest off the line through the two. -1 when there are none.
        /// </summary>
        static (int a, int b) FrameParticles(Vector3[] rest, int o)
        {
            Vector3 p = rest[o];
            int a = -1;
            float ad = float.MaxValue;
            for (int j = 0; j < rest.Length; j++)
            {
                if (j == o) continue;
                float d = (rest[j] - p).sqrMagnitude;
                if (d >= 0.0008f * 0.0008f && d < ad) { ad = d; a = j; }
            }
            if (a < 0) return (-1, -1);
            Vector3 e = (rest[a] - p).normalized;
            int b = -1;
            float bs = 0f;
            for (int j = 0; j < rest.Length; j++)
            {
                if (j == o || j == a) continue;
                Vector3 q = rest[j] - p;
                if (q.sqrMagnitude > 0.005f * 0.005f) continue;
                float side = Vector3.Cross(e, q).sqrMagnitude;
                if (side > bs) { bs = side; b = j; }
            }
            return bs > 1e-10f ? (a, b) : (a, -1);
        }

        /// <summary>An orthonormal frame at o from two other points: e1 towards a, n the normal of the three, e2 = n x e1.</summary>
        static void Frame(Vector3 o, Vector3 a, Vector3 b, out Vector3 e1, out Vector3 e2, out Vector3 n)
        {
            e1 = (a - o).normalized;
            n = Vector3.Cross(e1, b - o); n /= Mathf.Max(1e-30f, n.magnitude);
            e2 = Vector3.Cross(n, e1);
        }

        /// <summary>Particles whose rest position (world) lies within radius of the point.</summary>
        List<int> RestNear(SoftBodyObject body, Vector3 world, float radius)
        {
            _scratch.Clear();
            SoftBodyState s = body.State;
            Matrix4x4 m = body.SimToWorld;
            float r2 = radius * radius;
            for (int i = 0; i < s.ParticleCount; i++)
                if ((m.MultiplyPoint3x4(CoreConvert.ToVector3(s.RestPositions[i])) - world).sqrMagnitude <= r2) _scratch.Add(i);
            return new List<int>(_scratch);
        }
    }
}
