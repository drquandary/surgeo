using System;
using System.Collections.Generic;
using Surgeo.Core;
using Surgeo.Core.Deformable;
using Surgeo.Core.Tissue;
using Unity.Burst;
using Unity.Collections.LowLevel.Unsafe;
using Unity.Jobs;
using Unity.Mathematics;
using UnityEngine;

namespace Surgeo.Runtime
{
    /// <summary>
    /// An organ held in its bed on another organ (the gall bladder in its fossa on the liver): the particles of the body
    /// whose rest position lies within Reach of the bed (BedPoints, the other organ's surface under it) are held at their
    /// rest place, which moves with the other organ when it is lifted (Lift, a <see cref="OrganSlide"/> scaled by the
    /// weight of the Follow blend, as the liver is when the fundus is pushed up). The bed is released in bands along the
    /// organ's line (Line, from its neck to its fundus): Release(t) frees every band before share t, as the surgeon
    /// dissects the organ off its bed from the neck up.
    /// </summary>
    [AddComponentMenu("Surgeo/Tissue/Tissue Bed")]
    [DefaultExecutionOrder(-50)]
    public sealed class TissueBed : MonoBehaviour
    {
        public LayeredTissueBody Layered;
        public SoftBodyObject Body;
        [Tooltip("Patient root: BedPoints, Line and the lift are in its local space.")]
        public Transform Space;
        public Vector3[] BedPoints = new Vector3[0];
        public Vector3[] Line = new Vector3[0];
        public float Reach = 0.004f;
        public float Compliance = 1e-5f;
        public int Bands = 12;
        [Tooltip("A released band lets go over this many seconds (its compliance up to LetGoCompliance, then off): let go of at once, the gall bladder drawn by the graspers sprang off its bed in a frame at the first bed stroke (recorded run m17v). 0: at once.")]
        public float LetGoSeconds = 0.8f;
        public float LetGoCompliance = 1e-1f;
        [Tooltip("Shares of the line at its start and its end that are not held (a free neck, a free fundus).")]
        public float FreeStart, FreeEnd;
        [Header("Lift of the bed (patient space)")]
        public MeshBlend Follow;
        public Vector3 LiftDirection = new Vector3(0f, 0.86f, 0.5f);
        public float LiftDistance;
        public float LiftRightFull, LiftRightNone = 1f, LiftLowFull = 1f, LiftLowNone = 2f;

        [Header("On the organ's drawn surface")]
        [Tooltip("The organs under the bed as they are drawn (with their blends and the pushes off the shafts). When set, each held place keeps its place on its nearest triangle of them (its share along two of its edges and its height off it, at least Gap) and the lift is not used: held at their rest places, the gall bladder's bed lay 4 mm in liver segment V as built and 8 mm once the liver moved (c39).")]
        public List<MeshFilter> Surfaces = new List<MeshFilter>();
        [Tooltip("The least height (m) of a held place off the surface it is on.")]
        public float Gap = 0.001f;
        [Tooltip("A held place farther (m) than this from every surface keeps its rest place.")]
        public float BindReach = 0.012f;
        /// <summary>True for a face that lies against another organ (given its centre and its front, towards the body): no held place is put on it, none is pushed off it. The faces between two liver segments meet at the gall bladder's fossa; held 1 mm off one, the bed lay inside the segment next to it (c43: 12 mm in segment V).</summary>
        [NonSerialized] public Func<Vector3, Vector3, MeshFilter, bool> Internal;
        public int InternalFaces { get; private set; }
        /// <summary>True for a point inside an organ (the static anatomy as built): a held place found inside one (the liver's segments overlap: a place 1 mm off segment IV's face lay 9 mm inside segment V, c47) is moved out along its triangle's front until it is not.</summary>
        [NonSerialized] public Func<Vector3, bool> InsideOrgan;
        public int PlacesOutOfOrgans { get; private set; }

        /// <summary>Another owner holds the body in its bed (DissectWorld): this bed's holds are taken off and none are made; Release still records how far it is released.</summary>
        [NonSerialized] public bool Suspended;
        bool _suspendedDone;
        public int HeldCount { get; private set; }
        public float Released { get; private set; }
        /// <summary>Held places on the surfaces, and how far (m) the most was moved out of them as built.</summary>
        public int BoundCount { get; private set; }
        public float LargestLift { get; private set; }

        struct Item { public int Particle; public int Band; public Vector3 Rest; }

        readonly List<Item> _items = new List<Item>();
        int[] _owners;
        bool[] _bandOn;
        float[] _letGoAt; // when each band started to let go (-1: held, or gone)
        SoftBodyState _state;
        OrganSlide _lift;

        SoftBodyObject B => Body != null ? Body : (Layered != null ? Layered.Body : null);

        void FixedUpdate()
        {
            long fcStart = Surgeo.Runtime.FrameCost.Begin();
            try
            {
                SoftBodyObject body = B;
                if (body == null || body.State == null) return;
                if (Suspended)
                {
                    // the dissect world holds the body in its bed (blocks of particles the two organs share); Release still counts
                    if (_owners != null && !_suspendedDone) { foreach (int o in _owners) body.RemoveAttachments(o); HeldCount = 0; }
                    _suspendedDone = true;
                    return;
                }
                _suspendedDone = false;
                if (!ReferenceEquals(_state, body.State)) Setup(body);
                if (_items.Count == 0) return;
                float w = Follow != null ? Follow.Weight : 0f;
                Matrix4x4 toSim = body.WorldToSim;
                bool on = Surfaces.Count > 0 && Bound(body);
                var items = body.State.Attachments.Items;
                int count = body.State.Attachments.Count;
                bool letting = false;
                for (int j = 0; j < count; j++)
                {
                    int band = System.Array.IndexOf(_owners, items[j].Owner);
                    if (band < 0) continue;
                    if (_letGoAt[band] >= 0f)
                    {
                        float g = Mathf.Clamp01((Time.time - _letGoAt[band]) / Mathf.Max(1e-3f, LetGoSeconds));
                        items[j].Compliance = Mathf.Exp(Mathf.Lerp(Mathf.Log(Compliance), Mathf.Log(Mathf.Max(Compliance, LetGoCompliance)), g));
                        letting = true;
                    }
                    if (!_restOf.TryGetValue(items[j].Particle, out Vector3 rest)) continue;
                    Vector3 world;
                    if (on && _placeOf.TryGetValue(items[j].Particle, out Vector3 placed)) world = placed;
                    else
                    {
                        Vector3 local = rest + (_lift != null && w > 0f ? CoreConvert.ToVector3(_lift.Shift(CoreConvert.ToVec3(rest))) * w : Vector3.zero);
                        world = Space != null ? Space.TransformPoint(local) : local;
                    }
                    items[j].Target = CoreConvert.ToVec3(toSim.MultiplyPoint3x4(world));
                }
                if (letting) Drop(body, false);
            }
            finally { Surgeo.Runtime.FrameCost.End("Script TissueBed FixedUpdate", fcStart); }
        }

        /// <summary>Takes off the bands that have let go for LetGoSeconds (all letting go ones with now).</summary>
        void Drop(SoftBodyObject body, bool now)
        {
            for (int k = 0; k < _owners.Length; k++)
            {
                if (_letGoAt[k] < 0f || (!now && Time.time - _letGoAt[k] < LetGoSeconds)) continue;
                body.RemoveAttachments(_owners[k]);
                _letGoAt[k] = -1f;
                foreach (Item it in _items) if (it.Band == k) HeldCount--;
            }
        }

        // ------------------------------------------------------------------ on the drawn surface

        struct Bind { public int Surface, A, B, C; public float U, V, H, Sign; public Vector3 At; }

        sealed class Surf
        {
            public MeshFilter Filter;
            public Mesh Mesh;
            public long Key = long.MinValue;
            public readonly List<Vector3> Local = new List<Vector3>(16384);
            public Vector3[] World = new Vector3[0];
            public int[] Used = new int[0];
        }

        readonly Dictionary<int, Bind> _bind = new Dictionary<int, Bind>();
        Surf[] _surfs;
        bool _bindTried;

        /// <summary>True when the held places are bound to the surfaces (bound the first time, at the bed as built), the surfaces' drawn vertices read again when they changed.</summary>
        bool Bound(SoftBodyObject body)
        {
            if (!_bindTried) { _bindTried = true; BindAll(body); }
            if (_bind.Count == 0 || _surfs == null) return false;
            bool changed = _placeOf.Count == 0;
            foreach (Surf s in _surfs)
            {
                if (s == null || s.Filter == null) continue;
                Mesh m = s.Filter.sharedMesh;
                if (m == null || !m.isReadable) continue;
                long key = ((long)m.GetInstanceID() << 32) ^ ((long)MeshBlend.VersionOf(m) << 16) ^ OrganGive.Writes;
                if (key == s.Key && m == s.Mesh) continue;
                if (m.vertexCount != s.World.Length) continue; // another mesh: the places stay where they were last
                s.Key = key;
                s.Mesh = m;
                long cr = Surgeo.Runtime.FrameCost.Begin();
                m.GetVertices(s.Local);
                Surgeo.Runtime.FrameCost.End("TissueBed read", cr);
                Matrix4x4 tw = s.Filter.transform.localToWorldMatrix;
                // Placed again only when a vertex the bed uses moved (a push anywhere bumps OrganGive.Writes: placed again
                // on every write, the beds took 13 ms a frame, p18, step 12).
                float moved2 = 0f;
                foreach (int i in s.Used)
                {
                    Vector3 w = tw.MultiplyPoint3x4(s.Local[i]);
                    moved2 = Mathf.Max(moved2, (w - s.World[i]).sqrMagnitude);
                    s.World[i] = w;
                }
                if (moved2 > 1e-10f) changed = true;
            }
            if (changed) { long cp = Surgeo.Runtime.FrameCost.Begin(); Place(); Surgeo.Runtime.FrameCost.End("TissueBed place", cp); }
            return true;
        }

        static Vector3 Unit(Vector3 v) { float m = v.magnitude; return m > 1e-20f ? v / m : Vector3.zero; }

        readonly Dictionary<int, Vector3> _placeOf = new Dictionary<int, Vector3>();
        // The surfaces' triangles near the bed (each in the cells its bounds, grown by 2 mm, touch) and their front (the
        // side the body lay on as built).
        readonly Dictionary<long, List<int>> _triCells = new Dictionary<long, List<int>>();
        readonly List<(int s, int a, int b, int c, float sign)> _nearTris = new List<(int, int, int, int, float)>();
        float _triInv = 1f / 0.006f;
        float _logAt = -1e9f;

        /// <summary>The held places now: each on its own triangle, then out of every triangle of the surfaces it lies behind (up to 8 mm), to Gap in front of it (held on segment IV's surface, a place could lie in segment V next to it).</summary>
        void Place()
        {
            int moved = 0;
            float most = 0f;
            if (UseBurst) { PlaceBurst(out moved, out most); LogPlaced(moved, most); return; }
            foreach (var kv in _bind)
            {
                Vector3 p = PlaceOf(kv.Value);
                Vector3[] bv = _surfs[kv.Value.Surface].World;
                // Divided by its length, not normalized (zero under 1e-5: a triangle under 5 square mm had no normal, and every
                // neighbour then failed the facing test below).
                Vector3 nb = Unit(Vector3.Cross(bv[kv.Value.B] - bv[kv.Value.A], bv[kv.Value.C] - bv[kv.Value.A])) * kv.Value.Sign;
                // The triangles near the place as built (where they were put in cells): they stay its neighbours as the
                // surfaces move (looked up where the place is now, a lifted liver's had left their cells).
                Vector3 at = kv.Value.At;
                long key = CellKey(Mathf.FloorToInt(at.x * _triInv), Mathf.FloorToInt(at.y * _triInv), Mathf.FloorToInt(at.z * _triInv));
                if (!_triCells.TryGetValue(key, out List<int> list)) { _placeOf[kv.Key] = p; continue; }
                for (int pass = 0; pass < 2; pass++)
                {
                    float push = 0f;
                    Vector3 dir = Vector3.zero;
                    foreach (int ti in list)
                    {
                        var t = _nearTris[ti];
                        Vector3[] v = _surfs[t.s].World;
                        Vector3 a = v[t.a], b = v[t.b], c = v[t.c];
                        Vector3 n = Vector3.Cross(b - a, c - a);
                        float len = n.magnitude;
                        if (len < 1e-12f) continue;
                        n *= t.sign / len;
                        // Facing about as its own triangle does (not a face between two segments, across the surface).
                        if (Vector3.Dot(n, nb) < 0.5f) continue;
                        float h = Vector3.Dot(p - a, n);
                        if (h >= Gap || h < -0.008f) continue;
                        // Behind the triangle itself (its foot inside it), not beside it.
                        Vector3 f = p - n * h;
                        if (!Inside(f, a, b, c, n)) continue;
                        if (Gap - h > push) { push = Gap - h; dir = n; }
                    }
                    if (push <= 0f) break;
                    p += dir * push;
                    if (pass == 0) { moved++; most = Mathf.Max(most, push); }
                }
                _placeOf[kv.Key] = p;
            }
            LogPlaced(moved, most);
        }

        void LogPlaced(int moved, float most)
        {
            if (moved > 0 && Time.time - _logAt > 5f)
            {
                _logAt = Time.time;
                Debug.Log("[Surgeo] Tissue bed of " + (B != null ? B.name : name) + ": " + moved + " held places lay behind another of its surfaces (at most " + (most * 1000f).ToString("0.0") + " mm short of " + (Gap * 1000f).ToString("0.0") + " mm in front of it): put in front.");
            }
        }

        [Tooltip("The held places worked out in Burst (in C# the beds were 14 ms a frame, p29, step 10, with the checks off).")]
        public bool UseBurst = true;
        bool _flatValid;
        int[] _flatKey = new int[0], _flatTri = new int[0], _flatStart = new int[0], _surfOffset = new int[0];
        float[] _flatSign = new float[0];
        // Per bind: A, B, C (over all surfaces), U, V, H, Sign.
        int[] _bindCorner = new int[0];
        float4[] _bindShare = new float4[0];
        Vector3[] _allWorld = new Vector3[0], _placed = new Vector3[0];

        /// <summary>The binds and their near triangles in flat arrays over all the surfaces' vertices (made once after BindAll).</summary>
        void Flatten()
        {
            _flatValid = true;
            int ns = _surfs.Length, total = 0;
            _surfOffset = new int[ns + 1];
            for (int k = 0; k < ns; k++) { _surfOffset[k] = total; total += _surfs[k] != null ? _surfs[k].World.Length : 0; }
            _surfOffset[ns] = total;
            _allWorld = new Vector3[total];
            int nb = _bind.Count;
            _flatKey = new int[nb]; _bindCorner = new int[3 * nb]; _bindShare = new float4[nb]; _flatStart = new int[nb + 1];
            var tris = new List<int>();
            var signs = new List<float>();
            int i = 0;
            foreach (var kv in _bind)
            {
                Bind bd = kv.Value;
                int o = _surfOffset[bd.Surface];
                _flatKey[i] = kv.Key;
                _bindCorner[3 * i] = o + bd.A; _bindCorner[3 * i + 1] = o + bd.B; _bindCorner[3 * i + 2] = o + bd.C;
                _bindShare[i] = new float4(bd.U, bd.V, bd.H, bd.Sign);
                _flatStart[i] = signs.Count;
                Vector3 at = bd.At;
                long key = CellKey(Mathf.FloorToInt(at.x * _triInv), Mathf.FloorToInt(at.y * _triInv), Mathf.FloorToInt(at.z * _triInv));
                if (_triCells.TryGetValue(key, out List<int> list))
                    foreach (int ti in list)
                    {
                        var t = _nearTris[ti];
                        int to = _surfOffset[t.s];
                        tris.Add(to + t.a); tris.Add(to + t.b); tris.Add(to + t.c);
                        signs.Add(t.sign);
                    }
                i++;
            }
            _flatStart[nb] = signs.Count;
            _flatTri = tris.ToArray();
            _flatSign = signs.ToArray();
            _placed = new Vector3[nb];
        }

        /// <summary>Place's loop in Burst: the same steps over flat copies of the binds, their near triangles and the surfaces' vertices.</summary>
        unsafe void PlaceBurst(out int moved, out float most)
        {
            moved = 0; most = 0f;
            if (!_flatValid) Flatten();
            for (int k = 0; k < _surfs.Length; k++)
            {
                Surf sf = _surfs[k];
                if (sf == null) continue;
                int n = Mathf.Min(sf.World.Length, _surfOffset[k + 1] - _surfOffset[k]);
                System.Array.Copy(sf.World, 0, _allWorld, _surfOffset[k], n);
            }
            int nb = _flatKey.Length;
            if (nb == 0) return;
            int mv = 0;
            float ms = 0f;
            fixed (Vector3* w = _allWorld)
            fixed (int* corner = _bindCorner)
            fixed (float4* share = _bindShare)
            fixed (int* start = _flatStart)
            fixed (int* tri = _flatTri)
            fixed (float* sign = _flatSign)
            fixed (Vector3* outp = _placed)
            {
                var job = new PlaceJob { World = (float3*)w, Corner = corner, Share = share, Start = start, Tri = tri, Sign = sign, Out = (float3*)outp, Count = nb, Gap = Gap, Moved = &mv, Most = &ms };
                job.Run();
            }
            for (int k = 0; k < nb; k++) _placeOf[_flatKey[k]] = _placed[k];
            moved = mv; most = ms;
        }

        [BurstCompile]
        unsafe struct PlaceJob : IJob
        {
            [NativeDisableUnsafePtrRestriction] public float3* World, Out;
            [NativeDisableUnsafePtrRestriction] public int* Corner, Start, Tri, Moved;
            [NativeDisableUnsafePtrRestriction] public float4* Share;
            [NativeDisableUnsafePtrRestriction] public float* Sign, Most;
            public int Count;
            public float Gap;

            public void Execute()
            {
                int moved = 0;
                float most = 0f;
                for (int i = 0; i < Count; i++)
                {
                    float3 a0 = World[Corner[3 * i]], e1 = World[Corner[3 * i + 1]] - a0, e2 = World[Corner[3 * i + 2]] - a0;
                    float4 sh = Share[i];
                    float3 cr = math.cross(e1, e2);
                    float len = math.length(cr);
                    // The place as PlaceOf (normal zero under 1e-12), the facing normal as Unit (zero under 1e-20).
                    float3 p = a0 + e1 * sh.x + e2 * sh.y + (len > 1e-12f ? cr * (sh.w / len) : float3.zero) * sh.z;
                    float3 nb = len > 1e-20f ? cr * (sh.w / len) : float3.zero;
                    for (int pass = 0; pass < 2 && Start[i + 1] > Start[i]; pass++)
                    {
                        float push = 0f;
                        float3 dir = float3.zero;
                        for (int k = Start[i]; k < Start[i + 1]; k++)
                        {
                            float3 a = World[Tri[3 * k]], b = World[Tri[3 * k + 1]], c = World[Tri[3 * k + 2]];
                            float3 n = math.cross(b - a, c - a);
                            float l = math.length(n);
                            if (l < 1e-12f) continue;
                            n *= Sign[k] / l;
                            if (math.dot(n, nb) < 0.5f) continue;
                            float h = math.dot(p - a, n);
                            if (h >= Gap || h < -0.008f) continue;
                            float3 f = p - n * h;
                            if (!Inside(f, a, b, c, n)) continue;
                            if (Gap - h > push) { push = Gap - h; dir = n; }
                        }
                        if (push <= 0f) break;
                        p += dir * push;
                        if (pass == 0) { moved++; most = math.max(most, push); }
                    }
                    Out[i] = p;
                }
                *Moved = moved;
                *Most = most;
            }

            static bool Inside(float3 x, float3 a, float3 b, float3 c, float3 n)
            {
                return math.dot(math.cross(b - a, x - a), n) * math.dot(math.cross(b - a, c - a), n) >= 0f &&
                       math.dot(math.cross(c - b, x - b), n) * math.dot(math.cross(c - b, a - b), n) >= 0f &&
                       math.dot(math.cross(a - c, x - c), n) * math.dot(math.cross(a - c, b - c), n) >= 0f;
            }
        }

        static bool Inside(Vector3 x, Vector3 a, Vector3 b, Vector3 c, Vector3 n)
        {
            return Vector3.Dot(Vector3.Cross(b - a, x - a), n) * Vector3.Dot(Vector3.Cross(b - a, c - a), n) >= 0f &&
                   Vector3.Dot(Vector3.Cross(c - b, x - b), n) * Vector3.Dot(Vector3.Cross(c - b, a - b), n) >= 0f &&
                   Vector3.Dot(Vector3.Cross(a - c, x - c), n) * Vector3.Dot(Vector3.Cross(a - c, b - c), n) >= 0f;
        }

        Vector3 PlaceOf(Bind bd)
        {
            Vector3[] v = _surfs[bd.Surface].World;
            Vector3 a = v[bd.A], e1 = v[bd.B] - a, e2 = v[bd.C] - a;
            Vector3 n = Vector3.Cross(e1, e2);
            float len = n.magnitude;
            n = len > 1e-12f ? n * (bd.Sign / len) : Vector3.zero;
            return a + e1 * bd.U + e2 * bd.V + n * bd.H;
        }

        /// <summary>
        /// Each held particle's rest place on its nearest triangle of the surfaces (within BindReach): its shares along
        /// the triangle's two edges and its height off it, on the side the body lies (the triangle's normal turned to the
        /// body's middle). A place under the surface, or nearer it than Gap, is lifted to Gap, and the places round it
        /// (within 6 mm) by as much, so the body's layers keep their order.
        /// </summary>
        void BindAll(SoftBodyObject body)
        {
            _flatValid = false;
            _bind.Clear();
            BoundCount = 0;
            LargestLift = 0f;
            if (Surfaces.Count == 0 || _items.Count == 0) return;
            SoftBodyState st = body.State;
            Matrix4x4 simToWorld = body.SimToWorld;
            Vector3 centre = Vector3.zero;
            for (int i = 0; i < st.ParticleCount; i++) centre += simToWorld.MultiplyPoint3x4(CoreConvert.ToVector3(st.RestPositions[i]));
            centre /= Mathf.Max(1, st.ParticleCount);
            var places = new Vector3[_items.Count];
            Bounds box = default;
            for (int k = 0; k < _items.Count; k++)
            {
                places[k] = Space != null ? Space.TransformPoint(_items[k].Rest) : _items[k].Rest;
                if (k == 0) box = new Bounds(places[k], Vector3.zero); else box.Encapsulate(places[k]);
            }
            box.Expand(2f * BindReach);
            // The surfaces' triangles near the bed, in cells.
            _surfs = new Surf[Surfaces.Count];
            float cell = Mathf.Max(0.004f, BindReach * 0.5f), inv = 1f / cell;
            var cells = new Dictionary<long, List<(int s, int t)>>();
            var tris = new int[Surfaces.Count][];
            for (int si = 0; si < Surfaces.Count; si++)
            {
                MeshFilter f = Surfaces[si];
                Mesh m = f != null ? f.sharedMesh : null;
                if (m == null || !m.isReadable) continue;
                var s = new Surf { Filter = f, Mesh = m };
                m.GetVertices(s.Local);
                s.World = new Vector3[s.Local.Count];
                Matrix4x4 tw = f.transform.localToWorldMatrix;
                for (int i = 0; i < s.Local.Count; i++) s.World[i] = tw.MultiplyPoint3x4(s.Local[i]);
                tris[si] = m.triangles;
                _surfs[si] = s;
                int[] t = tris[si];
                for (int k = 0; k + 2 < t.Length; k += 3)
                {
                    Vector3 c = (s.World[t[k]] + s.World[t[k + 1]] + s.World[t[k + 2]]) / 3f;
                    if (!box.Contains(c)) continue;
                    long key = CellKey(Mathf.FloorToInt(c.x * inv), Mathf.FloorToInt(c.y * inv), Mathf.FloorToInt(c.z * inv));
                    if (!cells.TryGetValue(key, out var list)) cells[key] = list = new List<(int, int)>(8);
                    list.Add((si, k));
                }
            }
            var heights = new float[_items.Count];
            var binds = new Bind[_items.Count];
            var found = new bool[_items.Count];
            int r = Mathf.CeilToInt(BindReach / cell);
            for (int k = 0; k < _items.Count; k++)
            {
                Vector3 p = places[k];
                int cx = Mathf.FloorToInt(p.x * inv), cy = Mathf.FloorToInt(p.y * inv), cz = Mathf.FloorToInt(p.z * inv);
                float best = BindReach * BindReach;
                for (int x = cx - r; x <= cx + r; x++)
                    for (int y = cy - r; y <= cy + r; y++)
                        for (int z = cz - r; z <= cz + r; z++)
                        {
                            if (!cells.TryGetValue(CellKey(x, y, z), out var list)) continue;
                            foreach (var (si, t) in list)
                            {
                                Vector3[] v = _surfs[si].World;
                                int[] tr = tris[si];
                                float d2 = PointTriangleDistanceSq(p, v[tr[t]], v[tr[t + 1]], v[tr[t + 2]]);
                                if (d2 >= best) continue;
                                if (IsInternal(si, t, v, tr, centre)) continue;
                                best = d2;
                                binds[k] = new Bind { Surface = si, A = tr[t], B = tr[t + 1], C = tr[t + 2] };
                                found[k] = true;
                            }
                        }
                if (!found[k]) continue;
                Bind bd = binds[k];
                Vector3[] w = _surfs[bd.Surface].World;
                Vector3 a = w[bd.A], e1 = w[bd.B] - a, e2 = w[bd.C] - a;
                Vector3 n = Vector3.Cross(e1, e2);
                float len = n.magnitude;
                if (len < 1e-12f) { found[k] = false; continue; }
                n /= len;
                bd.Sign = Vector3.Dot(n, centre - a) >= 0f ? 1f : -1f;
                n *= bd.Sign;
                Vector3 q = p - a;
                bd.H = Vector3.Dot(q, n);
                Vector3 inPlane = q - n * bd.H;
                float d11 = Vector3.Dot(e1, e1), d12 = Vector3.Dot(e1, e2), d22 = Vector3.Dot(e2, e2);
                float det = d11 * d22 - d12 * d12;
                if (Mathf.Abs(det) < 1e-20f) { found[k] = false; continue; }
                float b1 = Vector3.Dot(inPlane, e1), b2 = Vector3.Dot(inPlane, e2);
                bd.U = (b1 * d22 - b2 * d12) / det;
                bd.V = (b2 * d11 - b1 * d12) / det;
                bd.At = p;
                binds[k] = bd;
                heights[k] = bd.H;
            }
            // Lifted to Gap where they lie under it, the places round them (6 mm) as much.
            const float Round = 0.006f;
            for (int k = 0; k < _items.Count; k++)
            {
                if (!found[k]) continue;
                float lift = 0f;
                for (int j = 0; j < _items.Count; j++)
                {
                    if (!found[j] || heights[j] >= Gap) continue;
                    if ((places[j] - places[k]).sqrMagnitude > Round * Round) continue;
                    lift = Mathf.Max(lift, Gap - heights[j]);
                }
                Bind bd = binds[k];
                bd.H = heights[k] + lift;
                _bind[_items[k].Particle] = bd;
                LargestLift = Mathf.Max(LargestLift, lift);
            }
            BoundCount = _bind.Count;
            // A place inside an organ as built (another segment overlapping its own) goes out along its triangle's front, in
            // 1.5 mm steps (at most 25 mm), to Gap past where it leaves the organ.
            PlacesOutOfOrgans = 0;
            float mostOut = 0f;
            if (InsideOrgan != null)
            {
                var keys = new List<int>(_bind.Keys);
                foreach (int key in keys)
                {
                    Bind bd = _bind[key];
                    Vector3 p0 = PlaceOf(bd);
                    if (!InsideOrgan(p0)) continue;
                    Vector3[] w = _surfs[bd.Surface].World;
                    Vector3 n = Unit(Vector3.Cross(w[bd.B] - w[bd.A], w[bd.C] - w[bd.A])) * bd.Sign;
                    float o = 0f;
                    for (o = 0.0015f; o <= 0.025f; o += 0.0015f) if (!InsideOrgan(p0 + n * o)) break;
                    if (o > 0.025f) continue;
                    bd.H += o + Gap;
                    _bind[key] = bd;
                    PlacesOutOfOrgans++;
                    mostOut = Mathf.Max(mostOut, o + Gap);
                }
            }
            // The surfaces' triangles near the held places (within BindReach), each in the cells its bounds grown by 2 mm
            // touch, with its front turned to the body's middle.
            _triCells.Clear();
            _nearTris.Clear();
            var usedOf = new HashSet<int>[_surfs.Length];
            for (int si = 0; si < _surfs.Length; si++) usedOf[si] = new HashSet<int>();
            foreach (Bind bd in _bind.Values) { usedOf[bd.Surface].Add(bd.A); usedOf[bd.Surface].Add(bd.B); usedOf[bd.Surface].Add(bd.C); }
            var seen = new HashSet<long>();
            foreach (var list in cells.Values)
                foreach (var (si, t) in list)
                {
                    if (!seen.Add(((long)si << 32) | (uint)t)) continue;
                    Vector3[] v = _surfs[si].World;
                    int[] tr = tris[si];
                    Vector3 a = v[tr[t]], b = v[tr[t + 1]], c = v[tr[t + 2]];
                    Vector3 n = Vector3.Cross(b - a, c - a);
                    if (n.sqrMagnitude < 1e-24f) continue;
                    if (IsInternal(si, t, v, tr, centre)) continue;
                    float sign = Vector3.Dot(n, centre - a) >= 0f ? 1f : -1f;
                    int ti = _nearTris.Count;
                    _nearTris.Add((si, tr[t], tr[t + 1], tr[t + 2], sign));
                    usedOf[si].Add(tr[t]); usedOf[si].Add(tr[t + 1]); usedOf[si].Add(tr[t + 2]);
                    Vector3 lo = Vector3.Min(a, Vector3.Min(b, c)) - Vector3.one * 0.002f, hi = Vector3.Max(a, Vector3.Max(b, c)) + Vector3.one * 0.002f;
                    for (int x = Mathf.FloorToInt(lo.x * _triInv); x <= Mathf.FloorToInt(hi.x * _triInv); x++)
                        for (int y = Mathf.FloorToInt(lo.y * _triInv); y <= Mathf.FloorToInt(hi.y * _triInv); y++)
                            for (int z = Mathf.FloorToInt(lo.z * _triInv); z <= Mathf.FloorToInt(hi.z * _triInv); z++)
                            {
                                long key = CellKey(x, y, z);
                                if (!_triCells.TryGetValue(key, out List<int> cl)) _triCells[key] = cl = new List<int>(16);
                                cl.Add(ti);
                            }
                }
            // The vertices the binds and those triangles use are the only ones read again.
            for (int si = 0; si < _surfs.Length; si++)
            {
                if (_surfs[si] == null) continue;
                _surfs[si].Used = new int[usedOf[si].Count];
                usedOf[si].CopyTo(_surfs[si].Used);
            }
            var names = new List<string>();
            foreach (Surf s in _surfs) if (s != null && s.Used.Length > 0) names.Add(s.Filter.name);
            Debug.Log("[Surgeo] Tissue bed of " + body.name + ": " + BoundCount + " of " + _items.Count + " held places on the drawn surface of " + (names.Count > 0 ? string.Join(", ", names) : "nothing") + ", the deepest " + (LargestLift * 1000f).ToString("0.0") + " mm under it as built lifted out to " + (Gap * 1000f).ToString("0.0") + " mm off it; " + InternalFaces + " faces against another organ left out; " + PlacesOutOfOrgans + " places that lay inside an organ moved out (at most " + (mostOut * 1000f).ToString("0.0") + " mm).");
        }

        readonly Dictionary<long, bool> _internal = new Dictionary<long, bool>();

        /// <summary>Whether the triangle (surface si, first index t) is a face against another organ, its front turned to the body's middle (asked once).</summary>
        bool IsInternal(int si, int t, Vector3[] v, int[] tr, Vector3 centre)
        {
            if (Internal == null) return false;
            long key = ((long)si << 32) | (uint)t;
            if (_internal.TryGetValue(key, out bool known)) return known;
            Vector3 a = v[tr[t]], b = v[tr[t + 1]], c = v[tr[t + 2]];
            Vector3 n = Vector3.Cross(b - a, c - a);
            bool inside = false;
            if (n.sqrMagnitude > 1e-24f)
            {
                n /= n.magnitude;
                if (Vector3.Dot(n, centre - a) < 0f) n = -n;
                inside = Internal((a + b + c) / 3f, n, _surfs[si].Filter);
            }
            _internal[key] = inside;
            if (inside) InternalFaces++;
            return inside;
        }

        static long CellKey(int x, int y, int z) => ((long)(x & 0x1FFFFF) << 42) | ((long)(y & 0x1FFFFF) << 21) | (long)(z & 0x1FFFFF);

        internal static float PointTriangleDistanceSq(Vector3 p, Vector3 a, Vector3 b, Vector3 c)
        {
            // Ericson, closest point on a triangle.
            Vector3 ab = b - a, ac = c - a, ap = p - a;
            float d1 = Vector3.Dot(ab, ap), d2 = Vector3.Dot(ac, ap);
            if (d1 <= 0f && d2 <= 0f) return ap.sqrMagnitude;
            Vector3 bp = p - b;
            float d3 = Vector3.Dot(ab, bp), d4 = Vector3.Dot(ac, bp);
            if (d3 >= 0f && d4 <= d3) return bp.sqrMagnitude;
            float vc = d1 * d4 - d3 * d2;
            if (vc <= 0f && d1 >= 0f && d3 <= 0f) { float v = d1 / (d1 - d3); return (p - (a + ab * v)).sqrMagnitude; }
            Vector3 cp = p - c;
            float d5 = Vector3.Dot(ab, cp), d6 = Vector3.Dot(ac, cp);
            if (d6 >= 0f && d5 <= d6) return cp.sqrMagnitude;
            float vb = d5 * d2 - d1 * d6;
            if (vb <= 0f && d2 >= 0f && d6 <= 0f) { float w = d2 / (d2 - d6); return (p - (a + ac * w)).sqrMagnitude; }
            float va = d3 * d6 - d5 * d4;
            if (va <= 0f && (d4 - d3) >= 0f && (d5 - d6) >= 0f) { float w = (d4 - d3) / ((d4 - d3) + (d5 - d6)); return (p - (b + (c - b) * w)).sqrMagnitude; }
            float denom = 1f / (va + vb + vc);
            float vv = vb * denom, ww = vc * denom;
            return (p - (a + ab * vv + ac * ww)).sqrMagnitude;
        }

        readonly Dictionary<int, Vector3> _restOf = new Dictionary<int, Vector3>();

        void Setup(SoftBodyObject body)
        {
            _state = body.State;
            _items.Clear();
            _restOf.Clear();
            Bands = Mathf.Max(1, Bands);
            if (_owners == null || _owners.Length != Bands)
            {
                _owners = new int[Bands];
                for (int k = 0; k < Bands; k++) _owners[k] = GrabOwnerIds.Next();
                _bandOn = new bool[Bands];
                _letGoAt = new float[Bands];
            }
            for (int k = 0; k < Bands; k++) _letGoAt[k] = -1f;
            foreach (int o in _owners) body.RemoveAttachments(o);
            _lift = LiftDistance > 0f ? new OrganSlide { Direction = CoreConvert.ToVec3(LiftDirection).Normalized, Distance = LiftDistance, RightFull = LiftRightFull, RightNone = LiftRightNone, LowFull = LiftLowFull, LowNone = LiftLowNone } : null;
            SoftBodyState s = body.State;
            Matrix4x4 simToWorld = body.SimToWorld;
            Matrix4x4 toLocal = Space != null ? Space.worldToLocalMatrix : Matrix4x4.identity;
            float r2 = Reach * Reach;
            // Line arc length for the band of a particle.
            var arc = new float[Line.Length];
            for (int i = 1; i < Line.Length; i++) arc[i] = arc[i - 1] + Vector3.Distance(Line[i - 1], Line[i]);
            float total = Line.Length > 1 ? Mathf.Max(1e-6f, arc[Line.Length - 1]) : 1f;
            for (int i = 0; i < s.ParticleCount; i++)
            {
                Vector3 rest = toLocal.MultiplyPoint3x4(simToWorld.MultiplyPoint3x4(CoreConvert.ToVector3(s.RestPositions[i])));
                bool near = false;
                foreach (Vector3 q in BedPoints) if ((q - rest).sqrMagnitude <= r2) { near = true; break; }
                if (!near) continue;
                float t = LineParameter(rest, arc, total);
                if (t < FreeStart || t > 1f - FreeEnd) continue;
                int band = Mathf.Clamp((int)(t * Bands), 0, Bands - 1);
                _items.Add(new Item { Particle = i, Band = band, Rest = rest });
                _restOf[i] = rest;
            }
            HeldCount = 0;
            int bandsOn = 0;
            for (int k = 0; k < Bands; k++)
            {
                _bandOn[k] = (k + 0.5f) / Bands >= Released;
                if (!_bandOn[k]) continue;
                bandsOn++;
                foreach (Item it in _items)
                {
                    if (it.Band != k) continue;
                    Vector3 world = Space != null ? Space.TransformPoint(it.Rest) : it.Rest;
                    body.AddAttachment(it.Particle, world, Compliance, 1f, _owners[k], 0f);
                    HeldCount++;
                }
            }
            Debug.Log("[Surgeo] Tissue bed of " + body.name + ": " + HeldCount + " particles held in " + bandsOn + " of " + Bands + " bands (" + BedPoints.Length + " bed points).");
        }

        float LineParameter(Vector3 p, float[] arc, float total)
        {
            if (Line.Length < 2) return 0f;
            float best = float.MaxValue, at = 0f;
            for (int i = 0; i + 1 < Line.Length; i++)
            {
                Vector3 a = Line[i], b = Line[i + 1];
                Vector3 ab = b - a;
                float u = Mathf.Clamp01(Vector3.Dot(p - a, ab) / Mathf.Max(1e-10f, ab.sqrMagnitude));
                float d = (a + ab * u - p).sqrMagnitude;
                if (d < best) { best = d; at = (arc[i] + u * Mathf.Sqrt(ab.sqrMagnitude)) / total; }
            }
            return at;
        }

        /// <summary>Frees the bed from the neck up to share t of the line (bands whose middle lies before t).</summary>
        public void Release(float t)
        {
            Released = Mathf.Max(Released, Mathf.Clamp01(t));
            SoftBodyObject body = B;
            if (body == null || _owners == null) return;
            for (int k = 0; k < _owners.Length; k++)
            {
                if (!_bandOn[k] || (k + 0.5f) / _owners.Length >= Released) continue;
                _bandOn[k] = false;
                if (LetGoSeconds > 0f && Application.isPlaying) { _letGoAt[k] = Time.time; continue; }
                body.RemoveAttachments(_owners[k]);
                foreach (Item it in _items) if (it.Band == k) HeldCount--;
            }
        }

        /// <summary>Holds the whole bed again (a reset).</summary>
        public void Restore()
        {
            Released = 0f;
            _state = null;
        }
    }
}
