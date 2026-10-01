using System;
using System.Collections.Generic;
using Surgeo.Core.Spatial;
using Surgeo.Core.Topology;

namespace Surgeo.Core.Deformable
{
    /// <summary>
    /// Where the swept blade quad crosses one surface triangle: the segment P0 P1. Edge0 / Edge1 say which edge of the
    /// triangle (0 = corners 0-1, 1 = corners 1-2, 2 = corners 2-0) each endpoint lies on, or -1 when the endpoint is
    /// inside the triangle (the cut starts or ends there). T0 / T1 are the parameters along those edges from the
    /// lower corner index of the edge (corner i toward corner i + 1).
    /// </summary>
    public struct TriangleCut
    {
        public int Slot;
        public Vec3 P0, P1;
        public int Edge0, Edge1;
        public float T0, T1;

        public float Length => Vec3.Distance(P0, P1);
        public bool StartsInside => Edge0 < 0;
        public bool EndsInside => Edge1 < 0;

        public override string ToString() => "TriangleCut[slot " + Slot + ": edge " + Edge0 + " t " + T0.ToString("0.###") + " -> edge " + Edge1 + " t " + T1.ToString("0.###") + "]";
    }

    /// <summary>
    /// Finds the surface triangles a <see cref="BladeSweep"/> passes through and the segment of each that the swept quad
    /// covers. Narrow phase: the three triangle edges are clipped against the two quad triangles and the four quad edges
    /// against the surface triangle (MathUtil.SegmentTriangle); the two most distant crossing points are the cut segment.
    /// Broad phase: an optional spatial hash of triangle boxes (see <see cref="BuildTriangleHash"/>), or a scan over
    /// every alive slot with a bounds test, which costs about 10 ns per slot and is fine for a few thousand triangles.
    /// One instance holds the scratch buffers, so Find does not allocate after warm up.
    /// </summary>
    public sealed class BladeIntersectionDetector
    {
        /// <summary>Crossing points closer than this fraction of the longest triangle edge are the same point.</summary>
        public const float MergeFraction = 1e-4f;
        /// <summary>Cut segments shorter than this fraction of the longest triangle edge (a graze) are ignored.</summary>
        public const float MinSegmentFraction = 2e-3f;

        private readonly List<int> _candidates = new List<int>(256);
        private int[] _stamps = new int[256];
        private int _stamp;
        private readonly Vec3[] _points = new Vec3[16];
        private readonly int[] _edges = new int[16];
        private readonly float[] _params = new float[16];

        public int Find(SoftBodyState state, in BladeSweep sweep, SpatialHash triangleHash, List<TriangleCut> results)
        {
            return Find(state.Positions, state.Surface, in sweep, triangleHash, results);
        }

        /// <summary>Same over any topology with a position array (render meshes). Results are appended; returns how many were added.</summary>
        public int Find(Vec3[] positions, TopologyMesh topology, in BladeSweep sweep, SpatialHash triangleHash, List<TriangleCut> results)
        {
            int before = results.Count;
            if (sweep.IsDegenerate) return 0;
            Bounds3 sb = sweep.Bounds;
            sb.Expand(1e-6f);
            int[] raw = topology.RawTriangles;
            int slots = topology.TriangleSlotCount;
            if (triangleHash != null)
            {
                _candidates.Clear();
                if (_stamps.Length < slots) _stamps = new int[Math.Max(slots, _stamps.Length * 2)];
                _stamp++;
                if (_stamp == int.MaxValue) { Array.Clear(_stamps, 0, _stamps.Length); _stamp = 1; }
                triangleHash.QueryBoxUnique(sb.Min, sb.Max, _candidates, _stamps, _stamp);
                for (int k = 0; k < _candidates.Count; k++) TestSlot(_candidates[k], positions, raw, slots, in sweep, in sb, results);
            }
            else
            {
                for (int t = 0; t < slots; t++) TestSlot(t, positions, raw, slots, in sweep, in sb, results);
            }
            return results.Count - before;
        }

        private void TestSlot(int t, Vec3[] positions, int[] raw, int slots, in BladeSweep sweep, in Bounds3 sb, List<TriangleCut> results)
        {
            if (t < 0 || t >= slots) return;
            int i = t * 3;
            int a = raw[i];
            if (a < 0) return;
            Vec3 p = positions[a], q = positions[raw[i + 1]], r = positions[raw[i + 2]];
            if (!Bounds3.FromTriangle(p, q, r).Intersects(sb)) return;
            if (IntersectTriangle(p, q, r, in sweep, out TriangleCut cut, _points, _edges, _params))
            {
                cut.Slot = t;
                results.Add(cut);
            }
        }

        /// <summary>
        /// Cut segment of the swept quad through triangle (p, q, r). scratch arrays need at least 12 entries. Returns false
        /// when the quad misses the triangle or only grazes it.
        /// </summary>
        public static bool IntersectTriangle(Vec3 p, Vec3 q, Vec3 r, in BladeSweep sweep, out TriangleCut cut, Vec3[] pts, int[] edges, float[] ts)
        {
            cut = default;
            cut.Edge0 = cut.Edge1 = -1;
            sweep.Quad(out Vec3 qa, out Vec3 qb, out Vec3 qc, out Vec3 qd);
            float longest = MathF.Max(Vec3.Distance(p, q), MathF.Max(Vec3.Distance(q, r), Vec3.Distance(r, p)));
            if (longest < MathUtil.SmallEpsilon) return false;
            float mergeDist = longest * MergeFraction;
            int n = 0;
            // Corners lying in the blade plane (a ring of vertices exactly under the cut) are crossing points themselves; the
            // ray tests below are numerically arbitrary there, so add them explicitly when they fall inside the quad.
            Vec3 pn = sweep.PlaneNormal;
            if (pn.LengthSq > 0.5f)
            {
                float onPlane = longest * 1e-5f, inside = longest * 1e-4f;
                for (int corner = 0; corner < 3; corner++)
                {
                    Vec3 v = corner == 0 ? p : (corner == 1 ? q : r);
                    if (MathF.Abs(Vec3.Dot(v - qa, pn)) > onPlane) continue;
                    float d0 = Vec3.DistanceSq(v, MathUtil.ClosestPointOnTriangle(v, qa, qb, qc, out _));
                    float d1 = Vec3.DistanceSq(v, MathUtil.ClosestPointOnTriangle(v, qa, qc, qd, out _));
                    if (MathF.Min(d0, d1) > inside * inside) continue;
                    // A corner is the start (t = 0) of its own edge.
                    n = AddPoint(pts, edges, ts, n, v, corner, 0f, mergeDist);
                }
            }
            // Triangle edges against the two quad triangles.
            for (int e = 0; e < 3; e++)
            {
                Vec3 s0 = e == 0 ? p : (e == 1 ? q : r);
                Vec3 s1 = e == 0 ? q : (e == 1 ? r : p);
                if (MathUtil.SegmentTriangle(s0, s1, qa, qb, qc, out float t, out Vec3 hit)) n = AddPoint(pts, edges, ts, n, hit, e, t, mergeDist);
                if (MathUtil.SegmentTriangle(s0, s1, qa, qc, qd, out t, out hit)) n = AddPoint(pts, edges, ts, n, hit, e, t, mergeDist);
            }
            // Quad edges against the triangle: interior endpoints.
            if (MathUtil.SegmentTriangle(qa, qb, p, q, r, out _, out Vec3 h0)) n = AddPoint(pts, edges, ts, n, h0, -1, 0f, mergeDist);
            if (MathUtil.SegmentTriangle(qb, qc, p, q, r, out _, out Vec3 h1)) n = AddPoint(pts, edges, ts, n, h1, -1, 0f, mergeDist);
            if (MathUtil.SegmentTriangle(qc, qd, p, q, r, out _, out Vec3 h2)) n = AddPoint(pts, edges, ts, n, h2, -1, 0f, mergeDist);
            if (MathUtil.SegmentTriangle(qd, qa, p, q, r, out _, out Vec3 h3)) n = AddPoint(pts, edges, ts, n, h3, -1, 0f, mergeDist);
            if (n < 2) return false;
            // Most distant pair.
            int bi = -1, bj = -1;
            float best = -1f;
            for (int i = 0; i < n; i++)
                for (int j = i + 1; j < n; j++)
                {
                    float d = Vec3.DistanceSq(pts[i], pts[j]);
                    if (d > best) { best = d; bi = i; bj = j; }
                }
            if (best < longest * longest * MinSegmentFraction * MinSegmentFraction) return false;
            // Prefer edge endpoints over interior ones when both lie at the same place (an interior point on an edge is an edge point).
            cut.P0 = pts[bi]; cut.Edge0 = edges[bi]; cut.T0 = ts[bi];
            cut.P1 = pts[bj]; cut.Edge1 = edges[bj]; cut.T1 = ts[bj];
            return true;
        }

        private static int AddPoint(Vec3[] pts, int[] edges, float[] ts, int n, Vec3 hit, int edge, float t, float mergeDist)
        {
            float m2 = mergeDist * mergeDist;
            for (int i = 0; i < n; i++)
            {
                if (Vec3.DistanceSq(pts[i], hit) > m2) continue;
                // Same point: keep the edge classification when either sample has one.
                if (edges[i] < 0 && edge >= 0) { edges[i] = edge; ts[i] = t; pts[i] = hit; }
                return n;
            }
            if (n >= pts.Length) return n;
            pts[n] = hit; edges[n] = edge; ts[n] = t;
            return n + 1;
        }

        /// <summary>
        /// Spatial hash of the alive surface triangle boxes (item id = slot id; dead slots get a point box far outside the body).
        /// Rebuild it whenever the body moved or its topology changed: O(slots) work, about 0.1 ms for 4000 triangles, so
        /// once per step is affordable. Pass null to Find to skip the broad phase.
        /// </summary>
        public static SpatialHash BuildTriangleHash(SoftBodyState state, SpatialHash reuse = null, Bounds3[] boxes = null)
        {
            return BuildTriangleHash(state.Positions, state.Surface, MathF.Max(1e-5f, state.ParticleSpacing * 2f), reuse, ref boxes);
        }

        public static SpatialHash BuildTriangleHash(Vec3[] positions, TopologyMesh topology, float cellSize, SpatialHash reuse, ref Bounds3[] boxes)
        {
            int slots = topology.TriangleSlotCount;
            if (boxes == null || boxes.Length < slots) boxes = new Bounds3[Math.Max(16, slots + slots / 4)];
            int[] raw = topology.RawTriangles;
            Bounds3 body = Bounds3.Empty;
            for (int t = 0; t < slots; t++)
            {
                int i = t * 3;
                int a = raw[i];
                if (a < 0) continue;
                boxes[t] = Bounds3.FromTriangle(positions[a], positions[raw[i + 1]], positions[raw[i + 2]]);
                body.Encapsulate(boxes[t]);
            }
            // Dead slots share one cell near the body so they never blow up the cell span.
            Vec3 deadSpot = body.IsValid ? body.Max + new Vec3(cellSize * 4f) : Vec3.Zero;
            for (int t = 0; t < slots; t++) if (raw[t * 3] < 0) boxes[t] = new Bounds3(deadSpot, deadSpot);
            SpatialHash hash = reuse != null && MathF.Abs(reuse.CellSize - cellSize) <= cellSize * 0.25f ? reuse : new SpatialHash(cellSize, Math.Max(64, slots));
            hash.BuildBoxes(boxes, slots);
            return hash;
        }
    }

    /// <summary>
    /// One point of a cut path before it becomes a vertex: an existing vertex (Vertex >= 0, the crossing snapped to it),
    /// a point on edge (A, B) at parameter T from A, or a point inside triangle Slot (A is -1).
    /// </summary>
    public struct CutPathNode
    {
        public Vec3 P;
        public int Vertex;
        public int A, B;
        public float T;
        public int Slot;
        public bool IsInterior => Vertex < 0 && A < 0;
    }

    /// <summary>
    /// Orders <see cref="TriangleCut"/>s into chains. Each endpoint is first resolved to the feature it will become:
    /// an existing vertex when it lies within snapFrac (of the edge length, or in barycentric terms) of one, else the edge
    /// it crosses, else the triangle interior. Two cuts are consecutive when they share a feature (a vertex or an edge),
    /// so a sweep through a ring of vertices still forms one loop. Cuts that collapse to a single vertex, or repeat
    /// another cut's feature pair (the triangles above and below an edge lying in the blade plane), are dropped. Open
    /// chains start at a free end; what remains forms closed loops (a slice through a tube). Chains are sorted longest
    /// first. Reusable scratch, no allocation after warm up.
    /// </summary>
    public sealed class CutChainBuilder
    {
        private TopologyMesh _topo;
        private List<TriangleCut> _cuts;
        private Vec3[] _positions;
        private float _snap;
        private readonly Dictionary<long, int> _firstByKey = new Dictionary<long, int>(EdgeKeyComparer.Instance);
        private readonly Dictionary<long, int> _secondByKey = new Dictionary<long, int>(EdgeKeyComparer.Instance);
        private readonly HashSet<long> _pairs = new HashSet<long>(EdgeKeyComparer.Instance);
        private long[] _key0 = new long[64];
        private long[] _key1 = new long[64];
        private CutPathNode[] _node0 = new CutPathNode[64];
        private CutPathNode[] _node1 = new CutPathNode[64];
        private bool[] _visited = new bool[64];
        private readonly List<int> _chainCuts = new List<int>(64);
        private readonly List<int> _chainEntry = new List<int>(64);
        private readonly List<int> _chainStart = new List<int>(8);
        private readonly List<int> _chainCount = new List<int>(8);
        private readonly List<bool> _chainClosed = new List<bool>(8);
        private readonly List<int> _order = new List<int>(8);

        public int ChainCount => _order.Count;
        public int ChainLength(int chain) => _chainCount[_order[chain]];
        public bool IsClosed(int chain) => _chainClosed[_order[chain]];

        public void Build(Vec3[] positions, TopologyMesh topology, List<TriangleCut> cuts, float snapFrac)
        {
            _topo = topology;
            _cuts = cuts;
            _positions = positions;
            _snap = MathUtil.Clamp(snapFrac, 0f, 0.49f);
            int n = cuts.Count;
            if (_visited.Length < n)
            {
                int cap = Math.Max(n, _visited.Length * 2);
                _visited = new bool[cap]; _key0 = new long[cap]; _key1 = new long[cap]; _node0 = new CutPathNode[cap]; _node1 = new CutPathNode[cap];
            }
            Array.Clear(_visited, 0, n);
            _firstByKey.Clear();
            _secondByKey.Clear();
            _pairs.Clear();
            for (int i = 0; i < n; i++)
            {
                _node0[i] = Resolve(i, 0, out _key0[i]);
                _node1[i] = Resolve(i, 1, out _key1[i]);
                // Collapsed to one vertex, or the same feature pair as an earlier cut: skip.
                bool skip = _key0[i] == _key1[i];
                if (!skip)
                {
                    long pair = PairKey(_key0[i], _key1[i]);
                    if (!_pairs.Add(pair)) skip = true;
                }
                if (skip) { _visited[i] = true; continue; }
                Register(_key0[i], i);
                Register(_key1[i], i);
            }
            _chainCuts.Clear(); _chainEntry.Clear();
            _chainStart.Clear(); _chainCount.Clear(); _chainClosed.Clear(); _order.Clear();
            for (int pass = 0; pass < 2; pass++)
            {
                for (int i = 0; i < n; i++)
                {
                    if (_visited[i]) continue;
                    int entry;
                    if (pass == 0)
                    {
                        if (Partner(i, 0) < 0) entry = 0;
                        else if (Partner(i, 1) < 0) entry = 1;
                        else continue;
                    }
                    else entry = 0;
                    int start = _chainCuts.Count;
                    int cur = i, ent = entry;
                    bool closed = false;
                    while (cur >= 0 && !_visited[cur])
                    {
                        _visited[cur] = true;
                        _chainCuts.Add(cur);
                        _chainEntry.Add(ent);
                        int exit = 1 - ent;
                        int next = Partner(cur, exit);
                        if (next < 0) break;
                        if (_visited[next]) { closed = next == i && _chainCuts.Count - start > 2; break; }
                        long key = exit == 0 ? _key0[cur] : _key1[cur];
                        ent = _key0[next] == key ? 0 : 1;
                        cur = next;
                    }
                    _chainStart.Add(start);
                    _chainCount.Add(_chainCuts.Count - start);
                    _chainClosed.Add(closed);
                    _order.Add(_chainStart.Count - 1);
                }
            }
            for (int i = 1; i < _order.Count; i++)
            {
                int c = _order[i];
                int j = i - 1;
                while (j >= 0 && _chainCount[_order[j]] < _chainCount[c]) { _order[j + 1] = _order[j]; j--; }
                _order[j + 1] = c;
            }
        }

        private static long PairKey(long a, long b)
        {
            unchecked
            {
                long lo = a < b ? a : b, hi = a < b ? b : a;
                return (long)((ulong)lo * 0x9E3779B97F4A7C15UL) ^ (long)((ulong)(hi + 0x7F4A7C15L) * 0xC2B2AE3D27D4EB4FUL);
            }
        }

        private void Register(long key, int cut)
        {
            if (!_firstByKey.ContainsKey(key)) _firstByKey[key] = cut;
            else if (!_secondByKey.ContainsKey(key) && _firstByKey[key] != cut) _secondByKey[key] = cut;
        }

        private static long VertexKey(int v) => ((long)v << 32) | (uint)v;

        /// <summary>Resolves an endpoint to a vertex, an edge or an interior point and returns its feature key.</summary>
        private CutPathNode Resolve(int cut, int end, out long key)
        {
            var c = _cuts[cut];
            var node = new CutPathNode { P = end == 0 ? c.P0 : c.P1, Vertex = -1, A = -1, B = -1, T = 0f, Slot = c.Slot };
            int edge = end == 0 ? c.Edge0 : c.Edge1;
            _topo.GetTriangle(c.Slot, out int a, out int b, out int d);
            int p, q;
            float t;
            if (edge >= 0)
            {
                p = edge == 0 ? a : (edge == 1 ? b : d);
                q = edge == 0 ? b : (edge == 1 ? d : a);
                t = end == 0 ? c.T0 : c.T1;
            }
            else
            {
                Vec3 bary = MathUtil.Barycentric(node.P, _positions[a], _positions[b], _positions[d]);
                if (bary.x >= 1f - _snap) { node.Vertex = a; key = VertexKey(a); return node; }
                if (bary.y >= 1f - _snap) { node.Vertex = b; key = VertexKey(b); return node; }
                if (bary.z >= 1f - _snap) { node.Vertex = d; key = VertexKey(d); return node; }
                float min = MathF.Min(bary.x, MathF.Min(bary.y, bary.z));
                if (min >= _snap)
                {
                    key = -2L - (cut * 2 + end);
                    return node;
                }
                // Close to an edge: treat as a crossing of that edge.
                if (bary.z == min) { p = a; q = b; t = bary.y / MathF.Max(1e-12f, bary.x + bary.y); }
                else if (bary.x == min) { p = b; q = d; t = bary.z / MathF.Max(1e-12f, bary.y + bary.z); }
                else { p = d; q = a; t = bary.x / MathF.Max(1e-12f, bary.z + bary.x); }
                t = MathUtil.Saturate(t);
            }
            if (t <= _snap) { node.Vertex = p; key = VertexKey(p); return node; }
            if (t >= 1f - _snap) { node.Vertex = q; key = VertexKey(q); return node; }
            if (p < q) { node.A = p; node.B = q; node.T = t; }
            else { node.A = q; node.B = p; node.T = 1f - t; }
            key = TopologyMesh.EdgeKey(p, q);
            return node;
        }

        private int Partner(int cut, int end)
        {
            long k = end == 0 ? _key0[cut] : _key1[cut];
            if (k < 0) return -1;
            if (_firstByKey.TryGetValue(k, out int f) && f != cut) return f;
            if (_secondByKey.TryGetValue(k, out int s) && s != cut) return s;
            return -1;
        }

        /// <summary>
        /// Fills nodes with the path points of a chain: the entry of every cut plus the exit of the last (loops omit the
        /// repeated first node). Open chains are oriented along the blade travel: the node nearer the previous blade
        /// segment (Base0, Tip0) comes first. Returns whether the chain is closed.
        /// </summary>
        public bool Nodes(int chain, in BladeSweep sweep, List<CutPathNode> nodes)
        {
            nodes.Clear();
            int c = _order[chain];
            int start = _chainStart[c], count = _chainCount[c];
            bool closed = _chainClosed[c];
            for (int k = 0; k < count; k++)
            {
                int cut = _chainCuts[start + k];
                int entry = _chainEntry[start + k];
                nodes.Add(entry == 0 ? _node0[cut] : _node1[cut]);
                if (k == count - 1 && !closed) nodes.Add(entry == 0 ? _node1[cut] : _node0[cut]);
            }
            if (!closed && nodes.Count >= 2)
            {
                float dStart = Vec3.Distance(nodes[0].P, MathUtil.ClosestPointOnSegment(nodes[0].P, sweep.Base0, sweep.Tip0, out _));
                float dEnd = Vec3.Distance(nodes[nodes.Count - 1].P, MathUtil.ClosestPointOnSegment(nodes[nodes.Count - 1].P, sweep.Base0, sweep.Tip0, out _));
                if (dEnd < dStart) nodes.Reverse();
            }
            return closed;
        }
    }
}
