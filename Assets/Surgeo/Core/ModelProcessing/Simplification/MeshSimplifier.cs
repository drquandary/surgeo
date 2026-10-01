using System;
using System.Collections.Generic;
using Surgeo.Core.Geometry;

namespace Surgeo.Core.Processing
{
    /// <summary>
    /// Quadric error metric edge collapse (Garland and Heckbert 1997) with a binary heap of candidate collapses.
    /// Boundary, non manifold and submesh border edges carry planar penalty quadrics so open surfaces and material
    /// borders keep their shape. Collapses that would fold a triangle, create slivers or break the local manifold
    /// structure (link condition) are rejected. Runs at asset build time; allocation is not a concern here.
    /// The output is compact (no dead vertices), keeps UVs (interpolated along the collapsed edge) and
    /// <see cref="MeshData.TriangleSubMeshIds"/>, and rebuilds the submesh ranges.
    /// </summary>
    public static class MeshSimplifier
    {
        private const byte FlagMeshBoundary = 1;
        private const byte FlagSubMeshBoundary = 2;
        private const byte FlagNonManifold = 4;

        public static MeshData Simplify(MeshData mesh, int targetTriangles) => Simplify(mesh, SimplifyOptions.ForTriangles(targetTriangles));

        public static MeshData Simplify(MeshData mesh, SimplifyOptions options)
        {
            options ??= new SimplifyOptions();
            var ctx = new Context(mesh, options);
            ctx.Run();
            return ctx.BuildOutput();
        }

        /// <summary>Collapses until the vertex count (one particle per vertex in surface mode) fits the budget.</summary>
        public static MeshData SimplifyToParticleBudget(MeshData mesh, int maxParticles, SimplifyOptions options)
        {
            var o = options == null ? new SimplifyOptions() : options.Clone();
            o.TargetVertexCount = Math.Max(3, maxParticles);
            o.TargetTriangleCount = 0;
            return Simplify(mesh, o);
        }

        // ------------------------------------------------------------------------------------------------ quadric

        /// <summary>Symmetric 4x4 quadric stored as 10 doubles: p^T A p + 2 b.p + c.</summary>
        private struct Quadric
        {
            public double A00, A01, A02, A11, A12, A22, B0, B1, B2, C;

            public void AddPlane(double nx, double ny, double nz, double d, double w)
            {
                A00 += w * nx * nx; A01 += w * nx * ny; A02 += w * nx * nz;
                A11 += w * ny * ny; A12 += w * ny * nz; A22 += w * nz * nz;
                B0 += w * nx * d; B1 += w * ny * d; B2 += w * nz * d;
                C += w * d * d;
            }

            public void Add(in Quadric q)
            {
                A00 += q.A00; A01 += q.A01; A02 += q.A02; A11 += q.A11; A12 += q.A12; A22 += q.A22;
                B0 += q.B0; B1 += q.B1; B2 += q.B2; C += q.C;
            }

            public static Quadric Sum(in Quadric a, in Quadric b)
            {
                var q = a; q.Add(b); return q;
            }

            public double Evaluate(double x, double y, double z)
            {
                double v = x * (A00 * x + 2.0 * A01 * y + 2.0 * A02 * z) + y * (A11 * y + 2.0 * A12 * z) + z * A22 * z
                         + 2.0 * (B0 * x + B1 * y + B2 * z) + C;
                return v < 0.0 ? 0.0 : v;
            }

            /// <summary>Minimiser of the quadric (A p = -b). Fails when A is (numerically) rank deficient.</summary>
            public bool TryOptimal(out double x, out double y, out double z)
            {
                double det = A00 * (A11 * A22 - A12 * A12) - A01 * (A01 * A22 - A12 * A02) + A02 * (A01 * A12 - A11 * A02);
                double scale = (A00 + A11 + A22) / 3.0;
                x = y = z = 0.0;
                if (!(Math.Abs(det) > 1e-10 * scale * scale * scale) || scale <= 0.0) return false;
                double inv = 1.0 / det;
                double i00 = (A11 * A22 - A12 * A12) * inv, i01 = (A02 * A12 - A01 * A22) * inv, i02 = (A01 * A12 - A02 * A11) * inv;
                double i11 = (A00 * A22 - A02 * A02) * inv, i12 = (A02 * A01 - A00 * A12) * inv, i22 = (A00 * A11 - A01 * A01) * inv;
                x = -(i00 * B0 + i01 * B1 + i02 * B2);
                y = -(i01 * B0 + i11 * B1 + i12 * B2);
                z = -(i02 * B0 + i12 * B1 + i22 * B2);
                return !(double.IsNaN(x) || double.IsNaN(y) || double.IsNaN(z) || double.IsInfinity(x) || double.IsInfinity(y) || double.IsInfinity(z));
            }

            /// <summary>Minimiser restricted to the segment p(t) = a + t (b - a), t in [0,1].</summary>
            public double SegmentOptimum(Vec3 a, Vec3 b)
            {
                double dx = b.x - a.x, dy = b.y - a.y, dz = b.z - a.z;
                double adx = A00 * dx + A01 * dy + A02 * dz;
                double ady = A01 * dx + A11 * dy + A12 * dz;
                double adz = A02 * dx + A12 * dy + A22 * dz;
                double dAd = dx * adx + dy * ady + dz * adz;
                if (!(dAd > 1e-300)) return 0.5;
                double dAu = a.x * adx + a.y * ady + a.z * adz;
                double bd = B0 * dx + B1 * dy + B2 * dz;
                double t = -(dAu + bd) / dAd;
                if (double.IsNaN(t)) return 0.5;
                return t < 0.0 ? 0.0 : (t > 1.0 ? 1.0 : t);
            }
        }

        // ------------------------------------------------------------------------------------------------ heap

        private struct Candidate
        {
            public float Cost;
            public int U, V;
            public int VersionU, VersionV;
            public Vec3 Position;
            public byte Attempts;
        }

        /// <summary>Array backed binary min heap keyed on Candidate.Cost.</summary>
        private sealed class CandidateHeap
        {
            private Candidate[] _items;
            private int _count;
            public int Count => _count;

            public CandidateHeap(int capacity) { _items = new Candidate[Math.Max(16, capacity)]; }

            public void Push(in Candidate c)
            {
                if (_count == _items.Length) Array.Resize(ref _items, _items.Length * 2);
                int i = _count++;
                _items[i] = c;
                // sift up
                while (i > 0)
                {
                    int parent = (i - 1) >> 1;
                    if (_items[parent].Cost <= _items[i].Cost) break;
                    var tmp = _items[parent]; _items[parent] = _items[i]; _items[i] = tmp;
                    i = parent;
                }
            }

            public Candidate Pop()
            {
                var top = _items[0];
                _count--;
                if (_count > 0)
                {
                    _items[0] = _items[_count];
                    SiftDown(0);
                }
                return top;
            }

            private void SiftDown(int i)
            {
                while (true)
                {
                    int l = 2 * i + 1, r = l + 1, best = i;
                    if (l < _count && _items[l].Cost < _items[best].Cost) best = l;
                    if (r < _count && _items[r].Cost < _items[best].Cost) best = r;
                    if (best == i) break;
                    var tmp = _items[best]; _items[best] = _items[i]; _items[i] = tmp;
                    i = best;
                }
            }

            /// <summary>Drops entries the predicate rejects and re heapifies (Floyd). Used to bound heap growth.</summary>
            public void Compact(Func<Candidate, bool> keep)
            {
                int w = 0;
                for (int i = 0; i < _count; i++) if (keep(_items[i])) _items[w++] = _items[i];
                _count = w;
                for (int i = (_count >> 1) - 1; i >= 0; i--) SiftDown(i);
            }
        }

        // ------------------------------------------------------------------------------------------------ context

        private sealed class Context
        {
            private readonly SimplifyOptions _o;
            private readonly string _name;
            private readonly int _subMeshCount;
            private readonly int[] _materials;

            private Vec3[] _p;
            private Vec2[] _uv;
            private readonly bool _hasUv;
            private readonly bool _hadNormals;
            private int[] _tri;        // 3 per triangle, first corner -1 when dead
            private int[] _sub;        // submesh id per triangle
            private List<int>[] _vt;   // alive triangles per vertex (null when the vertex is dead)
            private Quadric[] _q;
            private int[] _version;
            private byte[] _flags;
            private int _aliveTris, _aliveVerts;
            private int _triCount, _vertCount;

            private readonly CandidateHeap _heap;
            private int[] _mark, _mark2, _pushStamp;
            private int _stamp, _stamp2, _pushCounter;
            private int _initialEdges;

            public Context(MeshData mesh, SimplifyOptions o)
            {
                _o = o;
                _name = mesh.Name;
                var src = mesh.Clone();
                if (src.Positions == null) src.Positions = Array.Empty<Vec3>();
                if (src.Triangles == null) src.Triangles = Array.Empty<int>();
                if (src.Triangles.Length % 3 != 0) Array.Resize(ref src.Triangles, src.Triangles.Length - src.Triangles.Length % 3);
                if (src.TriangleSubMeshIds != null && src.TriangleSubMeshIds.Length != src.TriangleCount) src.TriangleSubMeshIds = null;
                ProcessingUtil.EnsureTriangleSubMeshIds(src);
                _materials = ProcessingUtil.MaterialIndices(src, out _subMeshCount);
                _hadNormals = src.HasNormals;
                _hasUv = src.HasUVs;

                _p = src.Positions;
                _uv = _hasUv ? src.UVs : null;
                _vertCount = _p.Length;

                // Keep only structurally valid triangles.
                int n = src.TriangleCount;
                var tri = new List<int>(n * 3);
                var sub = new List<int>(n);
                for (int t = 0; t < n; t++)
                {
                    if (!ProcessingUtil.IsIndexValid(src.Triangles, t, _p)) continue;
                    int a = src.Triangles[t * 3], b = src.Triangles[t * 3 + 1], c = src.Triangles[t * 3 + 2];
                    if (a == b || b == c || a == c) continue;
                    tri.Add(a); tri.Add(b); tri.Add(c);
                    sub.Add(src.TriangleSubMeshIds[t]);
                }
                _tri = tri.ToArray();
                _sub = sub.ToArray();
                _triCount = _sub.Length;
                _aliveTris = _triCount;

                _vt = new List<int>[_vertCount];
                for (int t = 0; t < _triCount; t++)
                {
                    for (int k = 0; k < 3; k++)
                    {
                        int v = _tri[t * 3 + k];
                        (_vt[v] ??= new List<int>(8)).Add(t);
                    }
                }
                _aliveVerts = 0;
                for (int v = 0; v < _vertCount; v++) if (_vt[v] != null) _aliveVerts++;

                _q = new Quadric[_vertCount];
                _version = new int[_vertCount];
                _flags = new byte[_vertCount];
                _mark = new int[_vertCount];
                _mark2 = new int[_vertCount];
                _pushStamp = new int[_vertCount];
                _heap = new CandidateHeap(_triCount * 2 + 16);
                InitQuadricsAndFlags();
            }

            // ---------------------------------------------------------------- init

            private void InitQuadricsAndFlags()
            {
                // Mean area normalises the quadrics so the singularity test and penalty weights are scale independent.
                double totalArea = 0.0;
                for (int t = 0; t < _triCount; t++) totalArea += MathUtil.TriangleArea(_p[_tri[t * 3]], _p[_tri[t * 3 + 1]], _p[_tri[t * 3 + 2]]);
                double meanArea = _triCount > 0 ? totalArea / _triCount : 1.0;
                if (!(meanArea > 1e-300)) meanArea = 1.0;
                double invMean = 1.0 / meanArea;

                // Edge census: triangle count and submesh consistency per edge.
                var edgeCount = new Dictionary<long, int>(_triCount * 3 / 2 + 16, Topology.EdgeKeyComparer.Instance);
                var edgeSub = new Dictionary<long, int>(_triCount * 3 / 2 + 16, Topology.EdgeKeyComparer.Instance);
                for (int t = 0; t < _triCount; t++)
                {
                    int i = t * 3;
                    int s = _sub[t];
                    for (int e = 0; e < 3; e++)
                    {
                        long key = Topology.TopologyMesh.EdgeKey(_tri[i + e], _tri[i + (e + 1) % 3]);
                        edgeCount.TryGetValue(key, out int c);
                        edgeCount[key] = c + 1;
                        if (edgeSub.TryGetValue(key, out int es)) { if (es != s) edgeSub[key] = -2; }
                        else edgeSub[key] = s;
                    }
                }
                _initialEdges = edgeCount.Count;

                for (int t = 0; t < _triCount; t++)
                {
                    int i = t * 3;
                    int a = _tri[i], b = _tri[i + 1], c = _tri[i + 2];
                    Vec3 pa = _p[a], pb = _p[b], pc = _p[c];
                    Vec3 raw = MathUtil.TriangleNormalRaw(pa, pb, pc);
                    float len = raw.Length;
                    if (len <= 1e-30f) continue;
                    double area = len * 0.5;
                    double nx = raw.x / len, ny = raw.y / len, nz = raw.z / len;
                    double d = -(nx * pa.x + ny * pa.y + nz * pa.z);
                    double w = area * invMean;
                    _q[a].AddPlane(nx, ny, nz, d, w);
                    _q[b].AddPlane(nx, ny, nz, d, w);
                    _q[c].AddPlane(nx, ny, nz, d, w);

                    for (int e = 0; e < 3; e++)
                    {
                        int u = _tri[i + e], v = _tri[i + (e + 1) % 3];
                        long key = Topology.TopologyMesh.EdgeKey(u, v);
                        int count = edgeCount[key];
                        bool subBorder = edgeSub[key] == -2;
                        byte flag = 0;
                        if (count == 1) flag |= FlagMeshBoundary;
                        else if (count > 2) flag |= FlagNonManifold;
                        if (subBorder) flag |= FlagSubMeshBoundary;
                        if (flag == 0) continue;
                        _flags[u] |= flag; _flags[v] |= flag;
                        bool penalise = ((flag & (FlagMeshBoundary | FlagNonManifold)) != 0 && _o.PreserveBoundary)
                                     || (subBorder && _o.PreserveSubMeshBoundaries);
                        if (!penalise) continue;
                        // Plane through the edge, perpendicular to the triangle: pulls the collapsed vertex onto the border line.
                        Vec3 pu = _p[u], pv = _p[v];
                        Vec3 edge = pv - pu;
                        Vec3 pn = Vec3.Cross(edge, raw);
                        float pl = pn.Length;
                        if (pl <= 1e-30f) continue;
                        pn = pn / pl;
                        double pd = -(pn.x * pu.x + pn.y * pu.y + pn.z * pu.z);
                        double pw = _o.BoundaryWeight * edge.LengthSq * invMean;
                        _q[u].AddPlane(pn.x, pn.y, pn.z, pd, pw);
                        _q[v].AddPlane(pn.x, pn.y, pn.z, pd, pw);
                    }
                }

                foreach (var kv in edgeCount)
                {
                    Topology.TopologyMesh.DecodeEdgeKey(kv.Key, out int u, out int v);
                    PushEdge(u, v, 0);
                }
            }

            // ---------------------------------------------------------------- locks and placement

            private bool Locked(int v)
            {
                byte f = _flags[v];
                if (_o.PreserveBoundary && (f & (FlagMeshBoundary | FlagNonManifold)) != 0) return true;
                if (_o.PreserveSubMeshBoundaries && (f & FlagSubMeshBoundary) != 0) return true;
                return false;
            }

            /// <summary>Counts alive triangles on edge (u,v) and tells whether the edge is a preserved feature edge.</summary>
            private int EdgeTriangles(int u, int v, out bool feature)
            {
                feature = false;
                var lu = _vt[u];
                if (lu == null) return 0;
                int count = 0, firstSub = -1;
                bool mixed = false;
                for (int i = 0; i < lu.Count; i++)
                {
                    int t = lu[i];
                    int k = t * 3;
                    if (_tri[k] == v || _tri[k + 1] == v || _tri[k + 2] == v)
                    {
                        count++;
                        if (firstSub < 0) firstSub = _sub[t]; else if (_sub[t] != firstSub) mixed = true;
                    }
                }
                if (_o.PreserveBoundary && (count == 1 || count > 2)) feature = true;
                if (_o.PreserveSubMeshBoundaries && mixed) feature = true;
                return count;
            }

            private void PushEdge(int u, int v, byte attempts)
            {
                if (_vt[u] == null || _vt[v] == null) return;
                bool lu = Locked(u), lv = Locked(v);
                Vec3 pos;
                float cost;
                if (lu && lv)
                {
                    EdgeTriangles(u, v, out bool feature);
                    if (!feature) return; // would drag two different feature curves together
                    pos = OptimalPosition(u, v, out cost);
                }
                else if (lu) { pos = _p[u]; cost = (float)Quadric.Sum(_q[u], _q[v]).Evaluate(pos.x, pos.y, pos.z); }
                else if (lv) { pos = _p[v]; cost = (float)Quadric.Sum(_q[u], _q[v]).Evaluate(pos.x, pos.y, pos.z); }
                else pos = OptimalPosition(u, v, out cost);
                if (float.IsNaN(cost) || float.IsInfinity(cost)) return;
                if (attempts > 0) cost = cost * (1f + 4f * attempts) + 1e-6f * attempts;
                _heap.Push(new Candidate { Cost = cost, U = u, V = v, VersionU = _version[u], VersionV = _version[v], Position = pos, Attempts = attempts });
            }

            private Vec3 OptimalPosition(int u, int v, out float cost)
            {
                var q = Quadric.Sum(_q[u], _q[v]);
                Vec3 pu = _p[u], pv = _p[v];
                Vec3 best = Vec3.Zero;
                double bestCost = double.PositiveInfinity;
                if (q.TryOptimal(out double x, out double y, out double z))
                {
                    var p = new Vec3((float)x, (float)y, (float)z);
                    // Ill conditioned quadrics can send the optimum far away; keep it near the edge.
                    Vec3 mid = (pu + pv) * 0.5f;
                    float edgeLen = Vec3.Distance(pu, pv);
                    if (Vec3.Distance(p, mid) <= 2f * edgeLen + 1e-12f)
                    {
                        bestCost = q.Evaluate(x, y, z);
                        best = p;
                    }
                }
                double t = q.SegmentOptimum(pu, pv);
                Vec3 ps = Vec3.Lerp(pu, pv, (float)t);
                double cs = q.Evaluate(ps.x, ps.y, ps.z);
                if (cs < bestCost) { bestCost = cs; best = ps; }
                double cu = q.Evaluate(pu.x, pu.y, pu.z);
                if (cu < bestCost) { bestCost = cu; best = pu; }
                double cv = q.Evaluate(pv.x, pv.y, pv.z);
                if (cv < bestCost) { bestCost = cv; best = pv; }
                cost = (float)bestCost;
                return best;
            }

            // ---------------------------------------------------------------- validity

            private static bool Contains(int[] tri, int t, int v)
            {
                int k = t * 3;
                return tri[k] == v || tri[k + 1] == v || tri[k + 2] == v;
            }

            /// <summary>Link condition plus valence guard: the collapse must not create non manifold edges or folded triangle pairs.</summary>
            private bool TopologyAllows(int u, int v)
            {
                var lu = _vt[u];
                var lv = _vt[v];
                if (lu == null || lv == null) return false;
                _stamp++;
                for (int i = 0; i < lu.Count; i++)
                {
                    int k = lu[i] * 3;
                    for (int j = 0; j < 3; j++) { int w = _tri[k + j]; if (w != u) _mark[w] = _stamp; }
                }
                _stamp2++;
                int common = 0, edgeTris = 0;
                for (int i = 0; i < lv.Count; i++)
                {
                    int t = lv[i];
                    int k = t * 3;
                    bool hasU = false;
                    for (int j = 0; j < 3; j++) if (_tri[k + j] == u) hasU = true;
                    if (hasU) edgeTris++;
                    for (int j = 0; j < 3; j++)
                    {
                        int w = _tri[k + j];
                        if (w == v || w == u) continue;
                        if (_mark[w] != _stamp || _mark2[w] == _stamp2) continue;
                        _mark2[w] = _stamp2;
                        common++;
                        // A closed fan of three around w would collapse into a folded double triangle.
                        if ((_flags[w] & FlagMeshBoundary) == 0 && _vt[w] != null && _vt[w].Count <= 3) return false;
                    }
                }
                return edgeTris > 0 && common == edgeTris;
            }

            /// <summary>Checks the triangles of x that survive the collapse (those without `other`) with x moved to p.</summary>
            private bool FanAllows(int x, int other, Vec3 p)
            {
                var lx = _vt[x];
                for (int i = 0; i < lx.Count; i++)
                {
                    int t = lx[i];
                    int k = t * 3;
                    int a = _tri[k], b = _tri[k + 1], c = _tri[k + 2];
                    if (a == other || b == other || c == other) continue;
                    Vec3 pa = _p[a], pb = _p[b], pc = _p[c];
                    Vec3 oldN = MathUtil.TriangleNormalRaw(pa, pb, pc);
                    float oldQ = MathUtil.TriangleQuality(pa, pb, pc);
                    if (a == x) pa = p; else if (b == x) pb = p; else pc = p;
                    Vec3 newN = MathUtil.TriangleNormalRaw(pa, pb, pc);
                    float newLen = newN.Length;
                    if (newLen <= 1e-30f) return false;
                    if (_o.PreventFlips && oldN.LengthSq > 1e-30f && Vec3.Dot(oldN, newN) <= 0f) return false;
                    float newQ = MathUtil.TriangleQuality(pa, pb, pc);
                    if (newQ < _o.MinTriangleQuality && newQ < oldQ) return false;
                }
                return true;
            }

            private bool GeometryAllows(int u, int v, Vec3 p) => FanAllows(u, v, p) && FanAllows(v, u, p);

            // ---------------------------------------------------------------- collapse

            /// <summary>Merges v into u placed at p.</summary>
            private void Collapse(int u, int v, Vec3 p)
            {
                Vec3 pu = _p[u], pv = _p[v];
                if (_hasUv)
                {
                    float l2 = Vec3.DistanceSq(pu, pv);
                    float t = l2 > 1e-30f ? MathUtil.Saturate(Vec3.Dot(p - pu, pv - pu) / l2) : 0.5f;
                    _uv[u] = Vec2.Lerp(_uv[u], _uv[v], t);
                }
                _p[u] = p;
                _q[u].Add(_q[v]);
                _flags[u] |= _flags[v];
                var lu = _vt[u];
                var lv = _vt[v];
                for (int i = 0; i < lv.Count; i++)
                {
                    int t = lv[i];
                    int k = t * 3;
                    int a = _tri[k], b = _tri[k + 1], c = _tri[k + 2];
                    if (a == u || b == u || c == u)
                    {
                        // Shared triangle dies.
                        int w = a != u && a != v ? a : (b != u && b != v ? b : c);
                        lu.Remove(t);
                        var lw = _vt[w];
                        if (lw != null)
                        {
                            lw.Remove(t);
                            if (lw.Count == 0) { _vt[w] = null; _aliveVerts--; }
                        }
                        _tri[k] = -1; _tri[k + 1] = -1; _tri[k + 2] = -1;
                        _aliveTris--;
                    }
                    else
                    {
                        if (a == v) _tri[k] = u; else if (b == v) _tri[k + 1] = u; else _tri[k + 2] = u;
                        lu.Add(t);
                    }
                }
                _vt[v] = null;
                _aliveVerts--;
                _version[u]++;
                _version[v]++;
                if (lu.Count == 0) { _vt[u] = null; _aliveVerts--; return; }
                // Re queue every edge of u once.
                _pushCounter++;
                for (int i = 0; i < lu.Count; i++)
                {
                    int k = lu[i] * 3;
                    for (int j = 0; j < 3; j++)
                    {
                        int w = _tri[k + j];
                        if (w == u || _pushStamp[w] == _pushCounter) continue;
                        _pushStamp[w] = _pushCounter;
                        PushEdge(u, w, 0);
                    }
                }
            }

            private bool ReachedTarget()
            {
                if (_o.TargetTriangleCount > 0 && _aliveTris <= _o.TargetTriangleCount) return true;
                if (_o.TargetVertexCount > 0 && _aliveVerts <= _o.TargetVertexCount) return true;
                return false;
            }

            public void Run()
            {
                if (_o.TargetTriangleCount <= 0 && _o.TargetVertexCount <= 0) return;
                int pops = 0;
                int maxAttempts = Math.Max(1, _o.MaxCollapseAttempts);
                while (!ReachedTarget() && _heap.Count > 0 && _aliveTris > 0)
                {
                    var c = _heap.Pop();
                    int u = c.U, v = c.V;
                    if (_vt[u] == null || _vt[v] == null) continue;
                    if (_version[u] != c.VersionU || _version[v] != c.VersionV) continue;
                    if (!TopologyAllows(u, v)) continue;

                    bool lu = Locked(u), lv = Locked(v);
                    bool done = false;
                    if (GeometryAllows(u, v, c.Position)) { Collapse(u, v, c.Position); done = true; }
                    else
                    {
                        // Fall back to subset placements that respect the locks.
                        if (!done && !lv && c.Position != _p[u] && GeometryAllows(u, v, _p[u])) { Collapse(u, v, _p[u]); done = true; }
                        if (!done && !lu && c.Position != _p[v] && GeometryAllows(u, v, _p[v])) { Collapse(u, v, _p[v]); done = true; }
                        if (!done && !lu && !lv)
                        {
                            Vec3 mid = (_p[u] + _p[v]) * 0.5f;
                            if (GeometryAllows(u, v, mid)) { Collapse(u, v, mid); done = true; }
                        }
                    }
                    if (!done && c.Attempts + 1 < maxAttempts) PushEdge(u, v, (byte)(c.Attempts + 1));

                    if ((++pops & 4095) == 0) MaybeCompactHeap();
                }
            }

            private void MaybeCompactHeap()
            {
                int liveEstimate = _aliveTris * 3 / 2 + 1024;
                if (_heap.Count < 4 * liveEstimate || _heap.Count < 2 * _initialEdges) return;
                _heap.Compact(c => _vt[c.U] != null && _vt[c.V] != null && _version[c.U] == c.VersionU && _version[c.V] == c.VersionV);
            }

            // ---------------------------------------------------------------- output

            public MeshData BuildOutput()
            {
                var newIndex = new int[_vertCount];
                for (int i = 0; i < _vertCount; i++) newIndex[i] = -1;
                int vc = 0;
                var tris = new int[_aliveTris * 3];
                var ids = new int[_aliveTris];
                int w = 0;
                for (int t = 0; t < _triCount; t++)
                {
                    int k = t * 3;
                    if (_tri[k] < 0) continue;
                    for (int j = 0; j < 3; j++)
                    {
                        int v = _tri[k + j];
                        if (newIndex[v] < 0) newIndex[v] = vc++;
                        tris[w * 3 + j] = newIndex[v];
                    }
                    ids[w] = _sub[t];
                    w++;
                }
                var pos = new Vec3[vc];
                var uv = _hasUv ? new Vec2[vc] : null;
                for (int i = 0; i < _vertCount; i++)
                {
                    int ni = newIndex[i];
                    if (ni < 0) continue;
                    pos[ni] = _p[i];
                    if (uv != null) uv[ni] = _uv[i];
                }
                var m = new MeshData(pos, tris, _name) { UVs = uv, TriangleSubMeshIds = ids };
                m.RebuildSubMeshesFromIds(_subMeshCount, _materials);
                if (_hadNormals || _o.RecalculateNormals) m.RecalculateNormals();
                return m;
            }
        }
    }
}
