using System;
using System.Collections.Generic;
using Surgeo.Core.Topology;

namespace Surgeo.Core.Tissue
{
    /// <summary>The particles a <see cref="VirtualNodeMesh"/> works on (the solver state owns them).</summary>
    public interface IVnParticles
    {
        /// <summary>Current position of particle p.</summary>
        Vec3 Position(int p);
        /// <summary>Current velocity of particle p.</summary>
        Vec3 Velocity(int p);
        /// <summary>A new particle at rest position rest, now at position with velocity. Returns its index.</summary>
        int Add(Vec3 rest, Vec3 position, Vec3 velocity);
        /// <summary>Particle p is no longer used by any tetrahedron copy.</summary>
        void Retire(int p);
        /// <summary>The live position array (index = particle).</summary>
        Vec3[] PositionArray { get; }
    }

    /// <summary>
    /// One copy of a tetrahedron: the part of its material on one side of the cuts (the real corners) with a particle
    /// for every corner; the particles of the other corners are virtual nodes (virtual node algorithm, Molino, Bao and
    /// Fedkiw 2004), shared with the neighbouring copies the material connects to.
    /// </summary>
    public struct VnCopy
    {
        public int Id;
        public int Tet;
        /// <summary>Bit k set: corner k is real (material of this copy reaches it).</summary>
        public byte Real;
        public ParticleQuad P;
        /// <summary>Fraction of the tetrahedron's volume that is this copy's material (1 when uncut).</summary>
        public float Frac;
        public bool IsValid => Real != 0;
        public bool IsReal(int k) => (Real & (1 << k)) != 0;
        public override string ToString() => "copy " + Id + " tet " + Tet + " real " + Convert.ToString(Real, 2).PadLeft(4, '0') + " P " + P[0] + "," + P[1] + "," + P[2] + "," + P[3] + " frac " + Frac.ToString("0.###");
    }

    /// <summary>Four particle ids stored inline. No separate array per copy or recomputation item.</summary>
    public struct ParticleQuad
    {
        private int _a, _b, _c, _d;
        public int this[int k]
        {
            get { switch (k) { case 0: return _a; case 1: return _b; case 2: return _c; case 3: return _d; default: throw new ArgumentOutOfRangeException(nameof(k)); } }
            set { switch (k) { case 0: _a = value; break; case 1: _b = value; break; case 2: _c = value; break; case 3: _d = value; break; default: throw new ArgumentOutOfRangeException(nameof(k)); } }
        }
    }

    /// <summary>
    /// Tetrahedral mesh that can be cut anywhere (after Molino, Bao and Fedkiw 2004 and Sifakis, Der and Fedkiw 2007).
    /// A cut is kept in the material (rest) frame: the blade triangles seen by each tetrahedron and, for every edge the
    /// blade crossed, the crossing point. The corners of a tetrahedron that stay joined by uncut edges form a piece of
    /// material; each piece becomes a copy of the tetrahedron. A corner that belongs to a copy's piece is real, the others
    /// are virtual. For each mesh node, the copies around it are grouped by the material they share across faces; each
    /// group gets its own particle. So a cut through a tetrahedron separates it only when the material is separated
    /// (the neighbours on the cut are split too), and a crack that ends inside the tissue stays closed at its tip.
    /// Deepening, joining and crossing cuts need nothing special: every cut only adds crossed edges.
    ///
    /// Longest edge bisection (Rivara) refines the mesh locally before a cut, so the cut is resolved finer than the
    /// mesh far from it; split edges pass their crossing point to the half that holds it, new edges are tested against
    /// the stored blade triangles.
    /// </summary>
    public sealed partial class VirtualNodeMesh
    {
        public struct Tri { public Vec3 A, B, C; public Tri(Vec3 a, Vec3 b, Vec3 c) { A = a; B = b; C = c; } }

        public readonly List<Vec3> Rest = new List<Vec3>();
        private readonly List<int> _tets = new List<int>();
        private readonly List<bool> _alive = new List<bool>();
        private readonly List<int> _parent = new List<int>();
        private readonly List<List<int>> _nodeTets = new List<List<int>>();
        private readonly List<List<Tri>> _blade = new List<List<Tri>>();
        private readonly Dictionary<long, float> _edgeCut = new Dictionary<long, float>(EdgeKeyComparer.Instance);
        private readonly List<List<VnCopy>> _copies = new List<List<VnCopy>>();
        private readonly List<float> _restVolume = new List<float>();
        private int _nextCopyId;
        public IVnParticles Particles;
        /// <summary>Optional worker-owned compiled kernels; null keeps the managed geometry reference.</summary>
        public CutGeometryKernels GeometryKernels;

        /// <summary>Conservative local search; disable only to compare against the exhaustive reference path.</summary>
        public bool UseLocalSearch = true;
        private readonly RestTetIndex _restIndex = new RestTetIndex();
        private readonly List<int> _searchTets = new List<int>(256);
        private int[] _particleNode = new int[0], _particleUses = new int[0];
        private Vec3[] _sideCentre = new Vec3[0];
        private bool[] _sideValid = new bool[0];
        private int _indexedParticles;

        private void IndexCopy(VnCopy copy, int delta)
        {
            for (int k = 0; k < 4; k++)
            {
                int p = copy.P[k];
                if (p >= _particleUses.Length)
                {
                    int size = Math.Max(p + 1, Math.Max(32, _particleUses.Length * 2));
                    Array.Resize(ref _particleNode, size); Array.Resize(ref _particleUses, size);
                    Array.Resize(ref _sideCentre, size); Array.Resize(ref _sideValid, size);
                }
                _indexedParticles = Math.Max(_indexedParticles, p + 1);
                _particleNode[p] = Node(copy.Tet, k);
                _particleUses[p] += delta;
                _sideValid[p] = false;
            }
        }

        /// <summary>Same first-copy convention as an ascending full-mesh scan, found through node adjacency.</summary>
        public int SideOf(int p, Vec3 origin, Vec3 normal)
        {
            if (p < 0 || p >= _indexedParticles || _particleUses[p] == 0) return 0;
            if (!_sideValid[p])
            {
                int firstTet = int.MaxValue;
                VnCopy first = default;
                int node = _particleNode[p];
                foreach (int t in _nodeTets[node])
                {
                    if (!_alive[t] || t >= firstTet) continue;
                    int slot = SlotOf(t, node);
                    foreach (VnCopy copy in _copies[t])
                        if (copy.P[slot] == p && copy.Real != 0) { first = copy; firstTet = t; break; }
                }
                if (!first.IsValid) return 0;
                Vec3 centre = Vec3.Zero;
                int count = 0;
                for (int k = 0; k < 4; k++) if (first.IsReal(k)) { centre += Rest[Node(firstTet, k)]; count++; }
                _sideCentre[p] = centre * (1f / count);
                _sideValid[p] = true;
            }
            return Vec3.Dot(_sideCentre[p] - origin, normal) >= 0f ? 1 : -1;
        }

        private Vec3[] _searchRest=Array.Empty<Vec3>();
        private List<int> SearchTets(Bounds3 worldBox)
        {
            if (!UseLocalSearch || !worldBox.IsValid)
            {
                _searchTets.Clear();
                for (int t = 0; t < _alive.Count; t++) if (_alive[t]) _searchTets.Add(t);
                return _searchTets;
            }
            using var profile = CutProfiling.Measure(CutPhase.SearchIndex);
            // Every current copy corner is its rest node plus a displacement within this interval.
            // Therefore a world-space overlap implies a rest-box overlap with this inverse expansion.
            // Includes virtual nodes, ignores retired particles, and follows translation and deformation.
            Vec3 low = Vec3.PositiveInfinity, high = Vec3.NegativeInfinity;
            Vec3[] positions = Particles.PositionArray;
            if(GeometryKernels?.Displacement!=null)
            {
                if(_searchRest.Length<Rest.Count) Array.Resize(ref _searchRest,Math.Max(Rest.Count,_searchRest.Length*3/2+256));
                Rest.CopyTo(0,_searchRest,0,Rest.Count);
                if(!GeometryKernels.Bounds(positions,_searchRest,Rest.Count,_particleNode,_particleUses,_indexedParticles,out low,out high))
                {
                    _searchTets.Clear();
                    for(int t=0;t<_alive.Count;t++) if(_alive[t]) _searchTets.Add(t);
                    return _searchTets;
                }
            }
            else for (int p = 0; p < _indexedParticles; p++)
            {
                if (_particleUses[p] == 0) continue;
                Vec3 d = positions[p] - Rest[_particleNode[p]];
                // Non-finite poses cannot safely exclude any tetrahedron.
                if (!float.IsFinite(d.x + d.y + d.z))
                {
                    _searchTets.Clear();
                    for (int t = 0; t < _alive.Count; t++) if (_alive[t]) _searchTets.Add(t);
                    return _searchTets;
                }
                low = Vec3.Min(low, d); high = Vec3.Max(high, d);
            }
            Bounds3 restBox = new Bounds3(worldBox.Min - high, worldBox.Max - low);
            // Roundoff guard; the exact current-space tests remain authoritative.
            restBox.Expand(1e-6f * Math.Max(1f, Math.Max(restBox.Min.Length, restBox.Max.Length)));
            _restIndex.Query(restBox, _searchTets);
            return _searchTets;
        }

        // One workspace per mesh. Operations are sequential; no static buffers shared by organs.
        private readonly HashSet<int> _changed = new HashSet<int>();
        private readonly HashSet<int> _created = new HashSet<int>();
        private readonly HashSet<int> _refined = new HashSet<int>();
        private readonly Dictionary<int, List<VnCopy>> _oldCopies = new Dictionary<int, List<VnCopy>>();
        private readonly HashSet<int> _still = new HashSet<int>();
        private readonly Dictionary<int, int> _candidates = new Dictionary<int, int>();
        private readonly List<int> _queueA = new List<int>(), _queueB = new List<int>();
        private readonly List<int> _bisectStar = new List<int>(32);
        private readonly Vec3[] _cutX = new Vec3[4];
        private Vec3[] _planeN = new Vec3[2];
        private float[] _planeD = new float[2];

        /// <summary>Copies removed and added by the last Cut or Refine (removed ones are snapshots of the old copies).</summary>
        public readonly List<VnCopy> Removed = new List<VnCopy>(), Added = new List<VnCopy>();
        /// <summary>Particles no copy uses any more after the last operation.</summary>
        public readonly List<int> Retired = new List<int>();
        /// <summary>Tetrahedra whose copies changed in the last operation (includes new ones).</summary>
        public readonly List<int> ChangedTets = new List<int>();

        public int TetSlotCount => _alive.Count;
        public int NodeCount => Rest.Count;
        public bool IsAlive(int t) => t >= 0 && t < _alive.Count && _alive[t];
        public int Node(int t, int k) => _tets[4 * t + k];
        /// <summary>The copies of tetrahedron t (do not modify).</summary>
        public List<VnCopy> Copies(int t) => _copies[t];
        public float RestVolume(int t) => _restVolume[t];
        public IReadOnlyList<int> TetsOf(int node) => _nodeTets[node];
        public int CutEdgeCount => _edgeCut.Count;
        public int AliveTetCount { get { int n = 0; foreach (bool a in _alive) if (a) n++; return n; } }

        /// <summary>Cut points stay this fraction of the edge away from its ends (keeps every piece a solid with volume).</summary>
        public const float EdgeMargin = 0.03f;

        public static long EdgeKey(int a, int b) => TopologyMesh.EdgeKey(a, b);
        private static void DecodeKey(long key, out int a, out int b) => TopologyMesh.DecodeEdgeKey(key, out a, out b);

        /// <summary>Whether face (a, b, c) belongs to exactly one live tetrahedron (it is on the mesh's boundary).</summary>
        public bool IsBoundaryFace(int a, int b, int c)
        {
            int n = 0;
            foreach (int t in _nodeTets[a]) if (_alive[t] && SlotOf(t, b) >= 0 && SlotOf(t, c) >= 0) n++;
            return n == 1;
        }

        /// <summary>Number of live tetrahedra that have edge (a, b).</summary>
        public int EdgeTetCount(int a, int b)
        {
            int n = 0;
            foreach (int t in _nodeTets[a]) if (_alive[t] && SlotOf(t, b) >= 0) n++;
            return n;
        }

        /// <summary>Where edge (a, b) is cut, as a fraction from a to b; false when it is not cut.</summary>
        public bool EdgeCut(int a, int b, out float t)
        {
            if (!_edgeCut.TryGetValue(EdgeKey(a, b), out t)) return false;
            if (a > b) t = 1f - t;
            return true;
        }

        /// <summary>Builds from a tetrahedral mesh; particle i is node i (the particle store must already hold them).</summary>
        public static VirtualNodeMesh Build(TetMeshData mesh, IVnParticles particles)
        {
            var m = new VirtualNodeMesh { Particles = particles };
            m.Rest.AddRange(mesh.Nodes);
            for (int i = 0; i < mesh.NodeCount; i++) m._nodeTets.Add(new List<int>(24));
            for (int t = 0; t < mesh.TetCount; t++)
            {
                int id = m.AddTet(mesh.Tets[4 * t], mesh.Tets[4 * t + 1], mesh.Tets[4 * t + 2], mesh.Tets[4 * t + 3], -1);
                var c = new VnCopy { Id = m._nextCopyId++, Tet = id, Real = 0xF, Frac = 1f };
                for (int k = 0; k < 4; k++) c.P[k] = m.Node(id, k);
                m._copies[id].Add(c);
                m.IndexCopy(c, 1);
            }
            m._restIndex.SealInitial();
            return m;
        }

        private int AddTet(int a, int b, int c, int d, int parent)
        {
            int id = _alive.Count;
            _tets.Add(a); _tets.Add(b); _tets.Add(c); _tets.Add(d);
            _alive.Add(true);
            _parent.Add(parent);
            _blade.Add(null); // own blade triangles; a child also sees its parents' (BladeOf walks up)
            _copies.Add(new List<VnCopy>(1));
            _restVolume.Add(MathUtil.TetVolume(Rest[a], Rest[b], Rest[c], Rest[d]));
            _nodeTets[a].Add(id); _nodeTets[b].Add(id); _nodeTets[c].Add(id); _nodeTets[d].Add(id);
            var restBox = Bounds3.Empty;
            restBox.Encapsulate(Rest[a]); restBox.Encapsulate(Rest[b]); restBox.Encapsulate(Rest[c]); restBox.Encapsulate(Rest[d]);
            _restIndex.Add(restBox);
            TouchTet(id);
            return id;
        }

        private int SlotOf(int t, int node)
        {
            for (int k = 0; k < 4; k++) if (_tets[4 * t + k] == node) return k;
            return -1;
        }

        private static readonly int[,] EdgeSlots = { { 0, 1 }, { 0, 2 }, { 0, 3 }, { 1, 2 }, { 1, 3 }, { 2, 3 } };

        // ================================================================== cutting

        /// <summary>
        /// Cuts with blade triangles in the current (world) frame of the particles: every edge between two real corners of
        /// a copy that a triangle crosses is cut there. Returns whether any copy changed.
        /// </summary>
        public bool Cut(IList<Vec3> bladeTriangles)
        {
            BeginOperation();
            int triCount = bladeTriangles.Count / 3;
            if (triCount == 0) return false;
            Bounds3 bb = Bounds3.Empty;
            for (int i = 0; i < bladeTriangles.Count; i++) bb.Encapsulate(bladeTriangles[i]);
            var changed = _changed;
            changed.Clear();
            var x = _cutX;
            Vec3[] pa = Particles.PositionArray;
            // The blade triangles' planes (a degenerate triangle keeps a zero normal: every copy straddles it).
            if (_planeN.Length < triCount)
            {
                Array.Resize(ref _planeN, triCount * 2);
                Array.Resize(ref _planeD, triCount * 2);
            }
            var planeN = _planeN;
            var planeD = _planeD;
            for (int b = 0; b < triCount; b++)
            {
                Vec3 a0 = bladeTriangles[3 * b];
                Vec3 nn = Vec3.Cross(bladeTriangles[3 * b + 1] - a0, bladeTriangles[3 * b + 2] - a0);
                planeN[b] = nn;
                planeD[b] = Vec3.Dot(nn, a0);
            }
            var scanProfile = CutProfiling.Measure(CutPhase.CutScan);
            long copiesVisited = 0, boxesPassed = 0;
            bool profiling = CutProfiling.IsEnabled;
            List<int> candidates = SearchTets(bb);
            CutProfiling.Count(CutCounter.CutSlotsVisited, candidates.Count);
            foreach (int t in candidates)
            {
                if (!_alive[t]) continue;
                List<VnCopy> copies = _copies[t];
                for (int ci = 0; ci < copies.Count; ci++)
                {
                    if (profiling) copiesVisited++;
                    VnCopy c = copies[ci];
                    Vec3 q0 = pa[c.P[0]], q1 = pa[c.P[1]], q2 = pa[c.P[2]], q3 = pa[c.P[3]];
                    if (Math.Max(Math.Max(q0.x, q1.x), Math.Max(q2.x, q3.x)) < bb.Min.x || Math.Min(Math.Min(q0.x, q1.x), Math.Min(q2.x, q3.x)) > bb.Max.x) continue;
                    if (Math.Max(Math.Max(q0.y, q1.y), Math.Max(q2.y, q3.y)) < bb.Min.y || Math.Min(Math.Min(q0.y, q1.y), Math.Min(q2.y, q3.y)) > bb.Max.y) continue;
                    if (Math.Max(Math.Max(q0.z, q1.z), Math.Max(q2.z, q3.z)) < bb.Min.z || Math.Min(Math.Min(q0.z, q1.z), Math.Min(q2.z, q3.z)) > bb.Max.z) continue;
                    if (profiling) boxesPassed++;
                    x[0] = q0; x[1] = q1; x[2] = q2; x[3] = q3;
                    // A copy wholly on one side of every blade triangle's plane neither crosses nor touches the blade.
                    bool straddles = false;
                    for (int b = 0; b < triCount && !straddles; b++)
                    {
                        Vec3 pn = planeN[b];
                        float d0 = Vec3.Dot(pn, q0) - planeD[b], d1 = Vec3.Dot(pn, q1) - planeD[b], d2 = Vec3.Dot(pn, q2) - planeD[b], d3 = Vec3.Dot(pn, q3) - planeD[b];
                        straddles = !((d0 > 0f && d1 > 0f && d2 > 0f && d3 > 0f) || (d0 < 0f && d1 < 0f && d2 < 0f && d3 < 0f));
                    }
                    if (!straddles) continue;
                    float vol = MathUtil.TetVolume(x[0], x[1], x[2], x[3]);
                    if (!(vol > 1e-12f * Math.Abs(_restVolume[t]) + 1e-20f)) continue; // inverted or flat: no reliable map
                    bool seen = false;
                    for (int e = 0; e < 6; e++)
                    {
                        int i = EdgeSlots[e, 0], j = EdgeSlots[e, 1];
                        if (!c.IsReal(i) || !c.IsReal(j)) continue;
                        int ni = _tets[4 * t + i], nj = _tets[4 * t + j];
                        long key = EdgeKey(ni, nj);
                        for (int b = 0; b < triCount; b++)
                        {
                            if (!MathUtil.SegmentTriangle(x[i], x[j], bladeTriangles[3 * b], bladeTriangles[3 * b + 1], bladeTriangles[3 * b + 2], out float s, out _)) continue;
                            seen = true;
                            if (_edgeCut.ContainsKey(key)) break;
                            s = MathUtil.Clamp(s, EdgeMargin, 1f - EdgeMargin);
                            if (SheetSnap > 0f)
                            {
                                // The blade's direction in the rest frame (this tetrahedron's map).
                                Vec3 b0 = ToRest(t, x, bladeTriangles[3 * b]), b1 = ToRest(t, x, bladeTriangles[3 * b + 1]), b2 = ToRest(t, x, bladeTriangles[3 * b + 2]);
                                if (BesideSheet(ni, nj, Vec3.Lerp(Rest[ni], Rest[nj], s), Vec3.Cross(b1 - b0, b2 - b0))) break;
                            }
                            SetEdge(key, ni < nj ? s : 1f - s);
                            MarkEdgeStar(ni, nj, changed);
                            break;
                        }
                    }
                    // Keep the blade triangles that reach this copy (in the rest frame of the tetrahedron) for refinement.
                    if (seen || TrianglesTouchTet(bladeTriangles, x))
                    {
                        TouchTet(t);
                        for (int b = 0; b < triCount; b++)
                            (_blade[t] ??= new List<Tri>(2)).Add(new Tri(ToRest(t, x, bladeTriangles[3 * b]), ToRest(t, x, bladeTriangles[3 * b + 1]), ToRest(t, x, bladeTriangles[3 * b + 2])));
                    }
                }
            }
            scanProfile.Dispose();
            CutProfiling.Count(CutCounter.CutCopiesVisited, copiesVisited);
            CutProfiling.Count(CutCounter.CutBoxesPassed, boxesPassed);
            if (changed.Count == 0) return false;
            using var recomputeProfile = CutProfiling.Measure(CutPhase.CutRecompute);
            Recompute(changed, null);
            return Added.Count > 0 || Removed.Count > 0;
        }

        /// <summary>See VolumetricOrganSpec.SheetSnap (rest frame, metres; 0 is off).</summary>
        public float SheetSnap;

        private readonly List<Vec3> _sheetPts = new List<Vec3>(6);
        private const float ParallelCos = 0.906f; // cos 25 degrees

        /// <summary>
        /// Whether rest point p (a new cut point on edge (a, b), made by a blade with normal bladeNormal in the rest frame)
        /// lies within SheetSnap beside an existing cut surface and over it, with the blade about parallel to it (within 25
        /// degrees): the cut polygon of a piece of a tetrahedron around edge (a, b) (its cut points on edges to the other
        /// pieces), with p's foot on the polygon's plane inside the polygon. A blade across an old cut is never held back.
        /// </summary>
        private bool BesideSheet(int a, int b, Vec3 p, Vec3 bladeNormal)
        {
            double bl = Math.Sqrt((double)bladeNormal.x * bladeNormal.x + (double)bladeNormal.y * bladeNormal.y + (double)bladeNormal.z * bladeNormal.z);
            if (bl <= 0) return false;
            Vec3 bn = bladeNormal * (float)(1.0 / bl);
            // The tetrahedra around the edge (an old cut that close to p runs through them).
            foreach (int t in _nodeTets[a])
            {
                if (!_alive[t] || _copies[t].Count < 2 || SlotOf(t, b) < 0) continue;
                foreach (VnCopy c in _copies[t])
                {
                    _sheetPts.Clear();
                    for (int e = 0; e < 6; e++)
                    {
                        int i = EdgeSlots[e, 0], j = EdgeSlots[e, 1];
                        if (c.IsReal(i) == c.IsReal(j)) continue;
                        int ni = _tets[4 * t + i], nj = _tets[4 * t + j];
                        if (!_edgeCut.TryGetValue(EdgeKey(ni, nj), out float s)) continue;
                        _sheetPts.Add(ni < nj ? Vec3.Lerp(Rest[ni], Rest[nj], s) : Vec3.Lerp(Rest[nj], Rest[ni], s));
                    }
                    int n = _sheetPts.Count;
                    if (n < 3) continue;
                    // The polygon's plane from its first three points: skip it at once when the blade is not about parallel.
                    Vec3 pn = Vec3.Cross(_sheetPts[1] - _sheetPts[0], _sheetPts[2] - _sheetPts[0]);
                    double pl = Math.Sqrt((double)pn.x * pn.x + (double)pn.y * pn.y + (double)pn.z * pn.z);
                    if (pl <= 0 || Math.Abs(Vec3.Dot(pn, bn)) < ParallelCos * pl) continue;
                    for (int i = 0; i < n; i++)
                        for (int j = i + 1; j < n; j++)
                            for (int k = j + 1; k < n; k++)
                            {
                                Vec3 q0 = _sheetPts[i], q1 = _sheetPts[j], q2 = _sheetPts[k];
                                Vec3 nrm = Vec3.Cross(q1 - q0, q2 - q0);
                                double len = Math.Sqrt((double)nrm.x * nrm.x + (double)nrm.y * nrm.y + (double)nrm.z * nrm.z);
                                if (len <= 0) continue;
                                Vec3 u = nrm * (float)(1.0 / len);
                                if (Math.Abs(Vec3.Dot(u, bn)) < ParallelCos) continue;
                                float d = Vec3.Dot(p - q0, u);
                                if (Math.Abs(d) > SheetSnap) continue;
                                Vec3 w = MathUtil.Barycentric(p - u * d, q0, q1, q2);
                                if (w.x >= -0.02f && w.y >= -0.02f && w.z >= -0.02f) return true;
                            }
                }
            }
            return false;
        }

        private void BeginOperation()
        {
            Removed.Clear(); Added.Clear(); Retired.Clear(); ChangedTets.Clear();
        }

        private void MarkEdgeStar(int a, int b, HashSet<int> set)
        {
            foreach (int t in _nodeTets[a]) if (_alive[t] && SlotOf(t, b) >= 0) set.Add(t);
        }

        private Vec3 ToRest(int t, Vec3[] x, Vec3 p)
        {
            MathUtil.TetBarycentric(p, x[0], x[1], x[2], x[3], out float w0, out float w1, out float w2, out float w3);
            return Rest[_tets[4 * t]] * w0 + Rest[_tets[4 * t + 1]] * w1 + Rest[_tets[4 * t + 2]] * w2 + Rest[_tets[4 * t + 3]] * w3;
        }

        private static bool TrianglesTouchTet(IList<Vec3> tris, Vec3[] x)
        {
            // A blade triangle vertex inside the tetrahedron, or a tetrahedron edge through a triangle, or a triangle edge
            // through a tetrahedron face.
            int n = tris.Count / 3;
            for (int b = 0; b < n; b++)
            {
                Vec3 a = tris[3 * b], bb = tris[3 * b + 1], c = tris[3 * b + 2];
                if (Inside(a, x) || Inside(bb, x) || Inside(c, x)) return true;
                for (int e = 0; e < 6; e++)
                    if (MathUtil.SegmentTriangle(x[EdgeSlots[e, 0]], x[EdgeSlots[e, 1]], a, bb, c, out _, out _)) return true;
                for (int f = 0; f < 4; f++)
                {
                    int f0 = f, f1 = (f + 1) % 4, f2 = (f + 2) % 4;
                    for (int s = 0; s < 3; s++)
                        if (MathUtil.SegmentTriangle(s == 0 ? a : s == 1 ? bb : c, s == 0 ? bb : s == 1 ? c : a, x[f0], x[f1], x[f2], out _, out _)) return true;
                }
            }
            return false;
        }

        private static bool Inside(Vec3 p, Vec3[] x)
        {
            MathUtil.TetBarycentric(p, x[0], x[1], x[2], x[3], out float a, out float b, out float c, out float d);
            return a >= 0f && b >= 0f && c >= 0f && d >= 0f;
        }

        // ================================================================== refinement

        /// <summary>
        /// Refines every tetrahedron for which near(t) holds until its longest edge is at most maxEdge (longest edge
        /// propagation: an edge is bisected in all tetrahedra around it, after each of them had its own longest edge
        /// bisected first when that one is longer). Returns the number of bisected edges.
        /// </summary>
        public int Refine(Func<int, bool> near, float maxEdge, int maxBisections = 4000) => Refine(Bounds3.Empty, near, maxEdge, maxBisections);

        /// <summary>Same, testing near only for tetrahedra with a copy whose current box meets box (when box is valid).</summary>
        public int Refine(Bounds3 box, Func<int, bool> near, float maxEdge, int maxBisections = 4000)
        {
            BeginOperation();
            var created = _created;
            var oldCopies = _oldCopies;
            created.Clear(); oldCopies.Clear();
            int count = 0;
            var queue = _queueA;
            var next = _queueB;
            queue.Clear(); next.Clear();
            Vec3[] pa = box.IsValid ? Particles.PositionArray : null;
            var searchProfile = CutProfiling.Measure(CutPhase.RefineSearch);
            List<int> candidates = SearchTets(box);
            CutProfiling.Count(CutCounter.RefineSlotsVisited, candidates.Count);
            foreach (int t in candidates)
            {
                if (!_alive[t]) continue;
                if (pa != null && !CopyBoxMeets(t, box, pa)) continue;
                if (MaxEdgeSq(t) <= maxEdge * maxEdge) continue;
                if (near(t)) queue.Add(t);
            }
            searchProfile.Dispose();
            CutProfiling.Count(CutCounter.RefineCandidates, queue.Count);
            var bisectProfile = CutProfiling.Measure(CutPhase.RefineBisect);
            while (queue.Count > 0 && count < maxBisections)
            {
                next.Clear();
                foreach (int t in queue)
                {
                    if (!_alive[t]) continue;
                    LongestEdge(t, out int a, out int b, out float len);
                    if (len <= maxEdge) continue;
                    count += BisectLepp(a, b, created, oldCopies, 0);
                    if (count >= maxBisections) break;
                }
                foreach (int t in created) if (_alive[t] && MaxEdgeSq(t) > maxEdge * maxEdge && near(t)) next.Add(t);
                var previous = queue; queue = next; next = previous;
            }
            bisectProfile.Dispose();
            CutProfiling.Count(CutCounter.Bisections, count);
            if (count == 0) return 0;
            // The new tetrahedra, and the ones whose fragments may change, recomputed from the parents' copies.
            var set = _refined;
            set.Clear();
            foreach (int t in created) if (_alive[t]) set.Add(t);
            using var recomputeProfile = CutProfiling.Measure(CutPhase.RefineRecompute);
            Recompute(set, oldCopies);
            return count;
        }

        private float MaxEdgeSq(int t)
        {
            int b = 4 * t;
            Vec3 a0 = Rest[_tets[b]], a1 = Rest[_tets[b + 1]], a2 = Rest[_tets[b + 2]], a3 = Rest[_tets[b + 3]];
            return Math.Max(Math.Max(Math.Max(Vec3.DistanceSq(a0, a1), Vec3.DistanceSq(a0, a2)), Math.Max(Vec3.DistanceSq(a0, a3), Vec3.DistanceSq(a1, a2))), Math.Max(Vec3.DistanceSq(a1, a3), Vec3.DistanceSq(a2, a3)));
        }

        private bool CopyBoxMeets(int t, Bounds3 bb, Vec3[] pa)
        {
            List<VnCopy> copies = _copies[t];
            for (int ci = 0; ci < copies.Count; ci++)
            {
                VnCopy c = copies[ci];
                Vec3 q0 = pa[c.P[0]], q1 = pa[c.P[1]], q2 = pa[c.P[2]], q3 = pa[c.P[3]];
                if (Math.Max(Math.Max(q0.x, q1.x), Math.Max(q2.x, q3.x)) < bb.Min.x || Math.Min(Math.Min(q0.x, q1.x), Math.Min(q2.x, q3.x)) > bb.Max.x) continue;
                if (Math.Max(Math.Max(q0.y, q1.y), Math.Max(q2.y, q3.y)) < bb.Min.y || Math.Min(Math.Min(q0.y, q1.y), Math.Min(q2.y, q3.y)) > bb.Max.y) continue;
                if (Math.Max(Math.Max(q0.z, q1.z), Math.Max(q2.z, q3.z)) < bb.Min.z || Math.Min(Math.Min(q0.z, q1.z), Math.Min(q2.z, q3.z)) > bb.Max.z) continue;
                return true;
            }
            return false;
        }

        private void LongestEdge(int t, out int a, out int b, out float len)
        {
            a = b = -1; len = -1f;
            for (int e = 0; e < 6; e++)
            {
                int u = _tets[4 * t + EdgeSlots[e, 0]], v = _tets[4 * t + EdgeSlots[e, 1]];
                float l = Vec3.Distance(Rest[u], Rest[v]);
                // Ties broken by node ids so that every tetrahedron picks the same edge.
                if (l > len * (1f + 1e-6f) || (Math.Abs(l - len) <= len * 1e-6f && Math.Min(u, v) < Math.Min(a, b)))
                { len = l; a = u; b = v; }
            }
        }

        private int BisectLepp(int a, int b, HashSet<int> created, Dictionary<int, List<VnCopy>> oldCopies, int depth)
        {
            if (depth > 64) return 0;
            int count = 0;
            // First the longer edges of the neighbours around (a, b).
            for (int guard = 0; guard < 64; guard++)
            {
                bool again = false;
                // Restart after recursive refinement: it changes this adjacency list.
                for (int i = 0; i < _nodeTets[a].Count; i++)
                {
                    int t = _nodeTets[a][i];
                    if (!_alive[t] || SlotOf(t, b) < 0) continue;
                    LongestEdge(t, out int la, out int lb, out float len);
                    float ab = Vec3.Distance(Rest[a], Rest[b]);
                    if (EdgeKey(la, lb) != EdgeKey(a, b) && len > ab * (1f + 1e-5f))
                    {
                        count += BisectLepp(la, lb, created, oldCopies, depth + 1);
                        again = true;
                        break;
                    }
                }
                if (!again) break;
            }
            if (EdgeTetCount(a, b) == 0) return count;
            Bisect(a, b, created, oldCopies);
            return count + 1;
        }

        /// <summary>Splits edge (a, b) at its middle in every tetrahedron around it.</summary>
        private void Bisect(int a, int b, HashSet<int> created, Dictionary<int, List<VnCopy>> oldCopies)
        {
            int m = Rest.Count;
            Rest.Add((Rest[a] + Rest[b]) * 0.5f);
            _nodeTets.Add(new List<int>(24));
            // The crossing of (a, b) goes to the half that holds it.
            long key = EdgeKey(a, b);
            if (_edgeCut.TryGetValue(key, out float tab))
            {
                RemoveEdge(key);
                float fromA = a < b ? tab : 1f - tab;
                if (fromA < 0.5f) { float fa = MathUtil.Clamp(fromA * 2f, EdgeMargin, 1f - EdgeMargin); SetEdge(EdgeKey(a, m), a < m ? fa : 1f - fa); }
                else { float fromM = MathUtil.Clamp((fromA - 0.5f) * 2f, EdgeMargin, 1f - EdgeMargin); SetEdge(EdgeKey(m, b), m < b ? fromM : 1f - fromM); }
            }
            _bisectStar.Clear();
            foreach (int t in _nodeTets[a]) if (_alive[t] && SlotOf(t, b) >= 0) _bisectStar.Add(t);
            foreach (int t in _bisectStar)
            {
                _alive[t] = false;
                TouchTet(t);
                // The parent's copies are what the children's particles come from.
                // Dead parents retain their unchanged copy lists for interpolation during this operation.
                if (_copies[t].Count > 0 && !oldCopies.ContainsKey(t)) oldCopies[t] = _copies[t];
                foreach (VnCopy c in _copies[t]) Removed.Add(c);
                int sa = SlotOf(t, a), sb = SlotOf(t, b);
                int n0 = _tets[4 * t], n1 = _tets[4 * t + 1], n2 = _tets[4 * t + 2], n3 = _tets[4 * t + 3];
                // Keep adjacency local as refinement grows; retired tetrahedra are never queried again.
                _nodeTets[n0].Remove(t); _nodeTets[n1].Remove(t); _nodeTets[n2].Remove(t); _nodeTets[n3].Remove(t);
                int c0 = AddTet(sb == 0 ? m : n0, sb == 1 ? m : n1, sb == 2 ? m : n2, sb == 3 ? m : n3, t);
                int c1 = AddTet(sa == 0 ? m : n0, sa == 1 ? m : n1, sa == 2 ? m : n2, sa == 3 ? m : n3, t);
                created.Add(c0); created.Add(c1);
                created.Remove(t);
                // New edges from m to the two other corners: crossed by the stored blade triangles?
                for (int k = 0; k < 4; k++)
                {
                    if (k == sa || k == sb) continue;
                    int o = _tets[4 * t + k];
                    long ek = EdgeKey(m, o);
                    if (_edgeCut.ContainsKey(ek)) continue;
                    for (int anc = t; anc >= 0 && !_edgeCut.ContainsKey(ek); anc = _parent[anc])
                    {
                        List<Tri> own = _blade[anc];
                        if (own == null) continue;
                        foreach (Tri tr in own)
                                if (MathUtil.SegmentTriangle(Rest[m], Rest[o], tr.A, tr.B, tr.C, out float s, out _))
                            {
                                s = MathUtil.Clamp(s, EdgeMargin, 1f - EdgeMargin);
                                SetEdge(ek, m < o ? s : 1f - s);
                                break;
                            }
                    }
                }
            }
        }

        // ================================================================== fragments and virtual nodes

        /// <summary>Masks of the pieces of tetrahedron t: its corners grouped by uncut edges.</summary>
        public List<byte> Fragments(int t)
        {
            var masks = new List<byte>(4);
            Fragments(t, masks);
            return masks;
        }

        /// <summary>Fills masks with the pieces of tetrahedron t (sorted), without allocating.</summary>
        public void Fragments(int t, List<byte> masks)
        {
            masks.Clear();
            int p0 = 0, p1 = 1, p2 = 2, p3 = 3;
            int Find(int i)
            {
                while (true)
                {
                    int pi = i == 0 ? p0 : i == 1 ? p1 : i == 2 ? p2 : p3;
                    if (pi == i) return i;
                    i = pi;
                }
            }
            void Set(int i, int v) { if (i == 0) p0 = v; else if (i == 1) p1 = v; else if (i == 2) p2 = v; else p3 = v; }
            int b = 4 * t;
            for (int e = 0; e < 6; e++)
            {
                int i = EdgeSlots[e, 0], j = EdgeSlots[e, 1];
                if (_edgeCut.Count > 0 && _edgeCut.ContainsKey(EdgeKey(_tets[b + i], _tets[b + j]))) continue;
                int ri = Find(i), rj = Find(j);
                if (ri != rj) Set(ri, rj);
            }
            int m0 = 0, m1 = 0, m2 = 0, m3 = 0;
            for (int k = 0; k < 4; k++)
            {
                int r = Find(k);
                if (r == 0) m0 |= 1 << k; else if (r == 1) m1 |= 1 << k; else if (r == 2) m2 |= 1 << k; else m3 |= 1 << k;
            }
            if (m0 != 0) masks.Add((byte)m0);
            if (m1 != 0) masks.Add((byte)m1);
            if (m2 != 0) masks.Add((byte)m2);
            if (m3 != 0) masks.Add((byte)m3);
            masks.Sort();
        }

        private sealed class Item
        {
            public int Tet;
            public byte Real;
            public ParticleQuad P;
            public VnCopy Old;      // the copy (of this tetrahedron or its parent) its particles come from
            public int OldTet;      // the tetrahedron Old belongs to
            public int Id = -1;     // copy id kept when nothing changed
        }

        /// <summary>
        /// Recomputes the copies of the given tetrahedra (and of every tetrahedron around their corners): pieces, virtual
        /// node groups, particles. oldCopies holds the copies of refined (dead) parents.
        /// </summary>
        private void Recompute(HashSet<int> tets, Dictionary<int, List<VnCopy>> parentCopies)
        {
            ResetPools();
            // New pieces of the changed tetrahedra.
            var items = _items;
            var nodes = _nodesBuf;
            items.Clear(); nodes.Clear();
            var masks = _masksBuf;
            foreach (int t in tets)
            {
                if (!_alive[t]) continue;
                Fragments(t, masks);
                bool same = _copies[t].Count == masks.Count;
                if (same) for (int i = 0; i < masks.Count; i++) if (!HasCopyWithMask(t, masks[i])) { same = false; break; }
                if (same && _copies[t].Count > 0) continue;
                List<Item> list = NewItemList();
                foreach (byte mask in masks)
                {
                    Item it = NewItem(t, mask);
                    FindOld(t, mask, parentCopies, out it.Old, out it.OldTet);
                    list.Add(it);
                }
                items[t] = list;
                for (int k = 0; k < 4; k++) nodes.Add(_tets[4 * t + k]);
            }
            if (nodes.Count == 0) return;
            // Every tetrahedron around those nodes takes part (its copies may get other particles).
            foreach (int n in nodes)
                foreach (int t in _nodeTets[n])
                {
                    if (!_alive[t] || items.ContainsKey(t)) continue;
                    List<Item> list = NewItemList();
                    foreach (VnCopy c in _copies[t])
                    {
                        Item it = NewItem(t, c.Real);
                        it.Old = c; it.OldTet = t; it.Id = c.Id;
                        it.P[0] = c.P[0]; it.P[1] = c.P[1]; it.P[2] = c.P[2]; it.P[3] = c.P[3];
                        list.Add(it);
                    }
                    items[t] = list;
                }
            // Particles for each node of the changed pieces, by groups of copies that share material across faces.
            var nodeList = _nodeListBuf;
            nodeList.Clear();
            nodeList.AddRange(nodes);
            nodeList.Sort();
            foreach (int n in nodeList) AssignNode(n, items, null);
            // Changes: a tetrahedron whose items differ from its copies gets new copies.
            foreach (var kv in items)
            {
                int t = kv.Key;
                bool differs = kv.Value.Count != _copies[t].Count;
                if (!differs)
                    foreach (Item it in kv.Value)
                    {
                        VnCopy match = default;
                        foreach (VnCopy c in _copies[t]) if (c.Real == it.Real) { match = c; break; }
                        if (!match.IsValid || match.P[0] != it.P[0] || match.P[1] != it.P[1] || match.P[2] != it.P[2] || match.P[3] != it.P[3]) { differs = true; break; }
                    }
                if (!differs) continue;
                // Copies are replaced, never modified after publication. The removed values are independent snapshots.
                foreach (VnCopy c in _copies[t]) Removed.Add(c);
                _copies[t].Clear();
                foreach (Item it in kv.Value)
                {
                    var c = new VnCopy { Id = _nextCopyId++, Tet = t, Real = it.Real };
                    c.P = it.P;
                    c.Frac = Fraction(t, it.Real);
                    _copies[t].Add(c);
                    Added.Add(c);
                }
                ChangedTets.Add(t);
                TouchTet(t);
            }
            // Particles no copy uses any more: a removed copy's particle that no copy around its node has now.
            foreach (VnCopy copy in Removed) IndexCopy(copy, -1);
            foreach (VnCopy copy in Added) IndexCopy(copy, 1);
            var still = _still;
            still.Clear();
            foreach (VnCopy c in Added) for (int k = 0; k < 4; k++) still.Add(c.P[k]);
            var candidates = _candidates;
            candidates.Clear();
            foreach (VnCopy c in Removed)
                for (int k = 0; k < 4; k++)
                    if (!still.Contains(c.P[k]) && !candidates.ContainsKey(c.P[k])) candidates[c.P[k]] = NodeOfSlot(c, k);
            foreach (var kv in candidates)
            {
                if (IsUsed(kv.Key, kv.Value)) continue;
                Retired.Add(kv.Key);
                Particles.Retire(kv.Key);
            }
        }

        /// <summary>The node of slot k of copy c (of a live or dead tetrahedron).</summary>
        private int NodeOfSlot(VnCopy c, int k) => _tets[4 * c.Tet + k];

        private bool IsUsed(int p, int node)
        {
            foreach (int t in _nodeTets[node])
            {
                if (!_alive[t]) continue;
                int s = SlotOf(t, node);
                foreach (VnCopy o in _copies[t]) if (o.P[s] == p) return true;
            }
            return false;
        }

        private bool HasCopyWithMask(int t, byte mask)
        {
            foreach (VnCopy c in _copies[t]) if (c.Real == mask) return true;
            return false;
        }

        /// <summary>The copy (of t itself, or of the refined parent chain) whose material holds the piece mask of t.</summary>
        private void FindOld(int t, byte mask, Dictionary<int, List<VnCopy>> parentCopies, out VnCopy old, out int oldTet)
        {
            old = default; oldTet = -1;
            // Real node ids of the piece.
            int src = t;
            List<VnCopy> list = _copies[t];
            if (list.Count == 0)
            {
                // A new tetrahedron: walk up to the first parent with copies.
                src = _parent[t];
                while (src >= 0 && (parentCopies == null || !parentCopies.TryGetValue(src, out list))) src = _parent[src];
                if (src < 0) return;
            }
            int best = -1;
            foreach (VnCopy c in list)
            {
                int score = 0;
                for (int k = 0; k < 4; k++)
                {
                    if ((mask & (1 << k)) == 0) continue;
                    int s = SlotOf(src, _tets[4 * t + k]);
                    if (s >= 0 && c.IsReal(s)) score += 2;
                }
                // A piece of only new nodes: the copy with the most real corners.
                score = score * 8 + CountBits(c.Real);
                if (score > best) { best = score; old = c; oldTet = src; }
            }
        }

        private static int CountBits(byte b) { int n = 0; for (int k = 0; k < 4; k++) if ((b & (1 << k)) != 0) n++; return n; }

        /// <summary>Groups the copies around node n by the material they share across faces and gives each group a particle.</summary>
        private readonly List<Item> _star = new List<Item>(64);
        private readonly Dictionary<int, List<Item>> _items = new Dictionary<int, List<Item>>(256);
        private readonly HashSet<int> _nodesBuf = new HashSet<int>();
        private readonly List<int> _nodeListBuf = new List<int>(256);
        private readonly List<byte> _masksBuf = new List<byte>(4);
        private readonly List<Item> _itemPool = new List<Item>(1024);
        private readonly List<List<Item>> _listPool = new List<List<Item>>(512);
        private int _itemUsed, _listUsed;

        private void ResetPools() { _itemUsed = 0; _listUsed = 0; }

        private Item NewItem(int t, byte real)
        {
            if (_itemUsed == _itemPool.Count) _itemPool.Add(new Item());
            Item it = _itemPool[_itemUsed++];
            it.Tet = t; it.Real = real; it.Old = default; it.OldTet = -1; it.Id = -1;
            it.P[0] = it.P[1] = it.P[2] = it.P[3] = -1;
            return it;
        }

        private List<Item> NewItemList()
        {
            if (_listUsed == _listPool.Count) _listPool.Add(new List<Item>(4));
            List<Item> l = _listPool[_listUsed++];
            l.Clear();
            return l;
        }
        private readonly Dictionary<int, int> _votes = new Dictionary<int, int>();

        private void AssignNode(int n, Dictionary<int, List<Item>> items, HashSet<int> usedBefore)
        {
            var star = _star;
            star.Clear();
            bool whole = true;
            foreach (int t in _nodeTets[n])
            {
                if (!_alive[t]) continue;
                if (!items.TryGetValue(t, out var list)) continue;
                foreach (Item it in list) { star.Add(it); if (it.Real != 0xF) whole = false; }
            }
            int count = star.Count;
            if (count == 0) return;
            if (whole)
            {
                // No piece around n (the usual case in refinement): one group; the particle most members had, or a new one.
                int best0 = -1, bestVotes0 = 0;
                Item src0 = null;
                _votes.Clear();
                foreach (Item it in star)
                {
                    if (!it.Old.IsValid) continue;
                    int s = SlotOf(it.OldTet, n);
                    if (s < 0) { if (src0 == null) src0 = it; continue; }
                    int p = it.Old.P[s];
                    _votes[p] = (_votes.TryGetValue(p, out int v) ? v : 0) + 1;
                }
                foreach (var kv in _votes) if (kv.Value > bestVotes0 || (kv.Value == bestVotes0 && kv.Key < best0)) { best0 = kv.Key; bestVotes0 = kv.Value; }
                int particle0;
                if (best0 >= 0) particle0 = best0;
                else if (src0 != null)
                {
                    particle0 = AddThrough(src0.Old, src0.OldTet, Rest[n]);
                }
                else particle0 = Particles.Add(Rest[n], Rest[n], Vec3.Zero);
                foreach (Item it in star) it.P[SlotOf(it.Tet, n)] = particle0;
                return;
            }
            if (_parentBuf.Length < count) { _parentBuf = new int[count * 2]; _faceBuf = new long[count * 6]; _faceItem = new int[count * 6]; _rootBuf = new int[count * 2]; }
            int[] parent = _parentBuf;
            for (int i = 0; i < count; i++) parent[i] = i;
            int Find(int i) { while (parent[i] != i) i = parent[i] = parent[parent[i]]; return i; }
            // Faces around n (the two other nodes as an edge key) with the items on them, sorted by face.
            int fc = 0;
            for (int i = 0; i < count; i++)
            {
                int t = star[i].Tet;
                int sn = SlotOf(t, n);
                for (int x = 0; x < 4; x++)
                {
                    if (x == sn) continue;
                    for (int y = x + 1; y < 4; y++)
                    {
                        if (y == sn) continue;
                        _faceBuf[fc] = EdgeKey(_tets[4 * t + x], _tets[4 * t + y]);
                        _faceItem[fc] = i;
                        fc++;
                    }
                }
            }
            Array.Sort(_faceBuf, _faceItem, 0, fc);
            for (int r0 = 0; r0 < fc;)
            {
                int r1 = r0 + 1;
                while (r1 < fc && _faceBuf[r1] == _faceBuf[r0]) r1++;
                if (r1 - r0 >= 2)
                {
                    DecodeKey(_faceBuf[r0], out int fu, out int fv);
                    for (int x = r0; x < r1; x++)
                        for (int y = x + 1; y < r1; y++)
                        {
                            Item a = star[_faceItem[x]], b = star[_faceItem[y]];
                            if (a.Tet == b.Tet) continue;
                            // Material shared on the face (n, fu, fv): a face node real in both pieces.
                            if (!(RealIn(a, n) && RealIn(b, n)) && !(RealIn(a, fu) && RealIn(b, fu)) && !(RealIn(a, fv) && RealIn(b, fv))) continue;
                            int ri = Find(_faceItem[x]), rj = Find(_faceItem[y]);
                            if (ri != rj) parent[ri] = rj;
                        }
                }
                r0 = r1;
            }
            // Groups (by root): the one with n real first, then by size.
            int[] root = _rootBuf;
            _groupRoots.Clear();
            for (int i = 0; i < count; i++) { root[i] = Find(i); if (!_groupRoots.Contains(root[i])) _groupRoots.Add(root[i]); }
            _groupOrder.Clear();
            foreach (int r in _groupRoots)
            {
                int size = 0; bool real = false;
                for (int i = 0; i < count; i++) if (root[i] == r) { size++; if (RealIn(star[i], n)) real = true; }
                _groupOrder.Add(((real ? 0 : 1) * 100000 - size, r));
            }
            _groupOrder.Sort();
            _claimed.Clear();
            foreach (var (_, r) in _groupOrder)
            {
                // Candidate particles: what the members' source copies had for n.
                _votes.Clear();
                Item source = null;
                for (int i = 0; i < count; i++)
                {
                    if (root[i] != r) continue;
                    Item it = star[i];
                    if (!it.Old.IsValid) continue;
                    int s = SlotOf(it.OldTet, n);
                    if (s >= 0) { int p = it.Old.P[s]; _votes[p] = (_votes.TryGetValue(p, out int v) ? v : 0) + 1; }
                    else if (source == null) source = it; // n is new (refinement): placed by the source copy's shape
                }
                int best = -1, bestVotes = -1, like = -1;
                foreach (var kv in _votes)
                {
                    if (like < 0) like = kv.Key;
                    if (!_claimed.Contains(kv.Key) && (kv.Value > bestVotes || (kv.Value == bestVotes && kv.Key < best))) { best = kv.Key; bestVotes = kv.Value; }
                }
                int particle;
                if (best >= 0) particle = best;
                else if (like >= 0) particle = AddLike(n,like);
                else if (source != null)
                {
                    particle = AddThrough(source.Old, source.OldTet, Rest[n]);
                }
                else particle = Particles.Add(Rest[n], Rest[n], Vec3.Zero);
                _claimed.Add(particle);
                for (int i = 0; i < count; i++) if (root[i] == r) { Item it = star[i]; it.P[SlotOf(it.Tet, n)] = particle; }
            }
        }

        private int[] _parentBuf = new int[64], _faceItem = new int[192], _rootBuf = new int[64];
        private long[] _faceBuf = new long[192];
        private readonly List<int> _groupRoots = new List<int>(4);
        private readonly List<(int, int)> _groupOrder = new List<(int, int)>(4);
        private readonly HashSet<int> _claimed = new HashSet<int>();

        private bool RealIn(Item it, int node)
        {
            int k = SlotOf(it.Tet, node);
            return k >= 0 && (it.Real & (1 << k)) != 0;
        }

        /// <summary>Position and velocity of rest point r carried by copy c of tetrahedron t (its affine map).</summary>
        private void MapThrough(VnCopy c, int t, Vec3 r, out Vec3 pos, out Vec3 vel)
        {
            MathUtil.TetBarycentric(r, Rest[_tets[4 * t]], Rest[_tets[4 * t + 1]], Rest[_tets[4 * t + 2]], Rest[_tets[4 * t + 3]], out float w0, out float w1, out float w2, out float w3);
            pos = Particles.Position(c.P[0]) * w0 + Particles.Position(c.P[1]) * w1 + Particles.Position(c.P[2]) * w2 + Particles.Position(c.P[3]) * w3;
            vel = Particles.Velocity(c.P[0]) * w0 + Particles.Velocity(c.P[1]) * w1 + Particles.Velocity(c.P[2]) * w2 + Particles.Velocity(c.P[3]) * w3;
        }

        // ================================================================== material regions

        private readonly SmallHull _hull = new SmallHull();
        private readonly List<Vec3> _regionPts = new List<Vec3>(8);

        /// <summary>Points of the material of piece mask in tetrahedron t (rest frame): its real corners and the cut points on its edges to the other corners.</summary>
        public void RegionPoints(int t, byte mask, List<Vec3> pts)
        {
            pts.Clear();
            for (int k = 0; k < 4; k++) if ((mask & (1 << k)) != 0) pts.Add(Rest[_tets[4 * t + k]]);
            for (int e = 0; e < 6; e++)
            {
                int i = EdgeSlots[e, 0], j = EdgeSlots[e, 1];
                bool ri = (mask & (1 << i)) != 0, rj = (mask & (1 << j)) != 0;
                if (ri == rj) continue;
                int ni = _tets[4 * t + i], nj = _tets[4 * t + j];
                if (!EdgeCut(ni, nj, out float s)) continue;
                pts.Add(Vec3.Lerp(Rest[ni], Rest[nj], s));
            }
        }

        /// <summary>The convex hull of a piece's material (rest frame); false when it has no volume.</summary>
        public bool Region(int t, byte mask, SmallHull hull)
        {
            RegionPoints(t, mask, _regionPts);
            float tol = 1e-5f * (float)Math.Cbrt(Math.Abs(_restVolume[t]) * 6.0 + 1e-30);
            return hull.Build(_regionPts, tol, GeometryKernels?.Hull);
        }

        /// <summary>Volume fraction of piece mask of tetrahedron t (at least 0.01).</summary>
        public float Fraction(int t, byte mask)
        {
            if (mask == 0xF) return 1f;
            if (!Region(t, mask, _hull)) return 0.01f;
            return MathUtil.Clamp((float)(_hull.Volume / Math.Abs(_restVolume[t])), 0.01f, 1f);
        }

        // ================================================================== checks

        /// <summary>Consistency of copies and particles; null when consistent.</summary>
        public string Validate()
        {
            var nodeOf = new Dictionary<int, int>();
            for (int t = 0; t < _alive.Count; t++)
            {
                if (!_alive[t]) continue;
                if (_copies[t].Count == 0) return "tetrahedron " + t + " has no copy";
                if (!(_restVolume[t] > 0f)) return "tetrahedron " + t + " is not positive (" + _restVolume[t] + ")";
                byte all = 0;
                foreach (VnCopy c in _copies[t])
                {
                    if ((all & c.Real) != 0) return "tetrahedron " + t + " has overlapping pieces";
                    all |= c.Real;
                    for (int k = 0; k < 4; k++)
                    {
                        int node = _tets[4 * t + k];
                        if (nodeOf.TryGetValue(c.P[k], out int other) && other != node) return "particle " + c.P[k] + " is used for nodes " + other + " and " + node;
                        nodeOf[c.P[k]] = node;
                    }
                    for (int a = 0; a < 4; a++) for (int b = a + 1; b < 4; b++) if (c.P[a] == c.P[b]) return "copy with a repeated particle: " + c;
                }
                if (all != 0xF) return "tetrahedron " + t + " pieces do not cover it";
            }
            return null;
        }

        /// <summary>Conformity of the live tetrahedra: faces used by more than two, and boundary edges of the boundary faces (0 when closed).</summary>
        public string CheckConformity()
        {
            var count = new Dictionary<(int, int, int), int>();
            int neg = 0;
            for (int t = 0; t < _alive.Count; t++)
            {
                if (!_alive[t]) continue;
                if (!(MathUtil.TetVolume(Rest[_tets[4 * t]], Rest[_tets[4 * t + 1]], Rest[_tets[4 * t + 2]], Rest[_tets[4 * t + 3]]) > 0f)) neg++;
                for (int f = 0; f < 4; f++)
                {
                    int a = _tets[4 * t + (f == 3 ? 1 : 0)], b = _tets[4 * t + (f == 0 ? 2 : f == 1 ? 1 : f == 2 ? 3 : 2)], c = _tets[4 * t + (f == 0 ? 1 : f == 1 ? 3 : f == 2 ? 2 : 3)];
                    var k = TetMeshData.SortedKey(a, b, c);
                    count[k] = count.TryGetValue(k, out int n) ? n + 1 : 1;
                }
            }
            int over = 0;
            var edges = new Dictionary<long, int>(EdgeKeyComparer.Instance);
            foreach (var kv in count)
            {
                if (kv.Value > 2) over++;
                if (kv.Value != 1) continue;
                var (a, b, c) = kv.Key;
                foreach (long e in new[] { EdgeKey(a, b), EdgeKey(b, c), EdgeKey(a, c) }) edges[e] = edges.TryGetValue(e, out int n) ? n + 1 : 1;
            }
            int open = 0, nonManifold = 0;
            foreach (var kv in edges) { if (kv.Value == 1) open++; else if (kv.Value > 2) nonManifold++; }
            // Coincident nodes.
            var pos = new Dictionary<(float, float, float), int>();
            int dup = 0;
            var used = new HashSet<int>();
            for (int t = 0; t < _alive.Count; t++) if (_alive[t]) for (int k = 0; k < 4; k++) used.Add(_tets[4 * t + k]);
            foreach (int n in used) { var key = (Rest[n].x, Rest[n].y, Rest[n].z); if (pos.ContainsKey(key)) dup++; else pos[key] = n; }
            return "non positive " + neg + ", faces over 2 " + over + ", boundary edges open " + open + " non manifold " + nonManifold + ", coincident nodes " + dup;
        }

        /// <summary>Pieces of material: copies joined by shared particles (copies below minFrac are ignored).</summary>
        public int CountPieces(float minFrac = 0.02f)
        {
            var parent = new Dictionary<int, int>();
            int Find(int i) { while (parent[i] != i) i = parent[i] = parent[parent[i]]; return i; }
            void Union(int a, int b) { if (!parent.ContainsKey(a)) parent[a] = a; if (!parent.ContainsKey(b)) parent[b] = b; int ra = Find(a), rb = Find(b); if (ra != rb) parent[ra] = rb; }
            var reals = new HashSet<int>();
            for (int t = 0; t < _alive.Count; t++)
            {
                if (!_alive[t]) continue;
                foreach (VnCopy c in _copies[t])
                {
                    if (c.Frac < minFrac) continue;
                    int first = -1;
                    for (int k = 0; k < 4; k++)
                    {
                        if (!c.IsReal(k)) continue;
                        reals.Add(c.P[k]);
                        if (first < 0) { first = c.P[k]; if (!parent.ContainsKey(first)) parent[first] = first; }
                        else Union(first, c.P[k]);
                    }
                }
            }
            var roots = new HashSet<int>();
            foreach (int p in reals) roots.Add(Find(p));
            return roots.Count;
        }
    }
}
