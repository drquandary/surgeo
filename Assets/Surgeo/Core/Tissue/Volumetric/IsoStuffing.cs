using System;
using System.Collections.Generic;
using Surgeo.Core.Geometry;
using Surgeo.Core.Spatial;

namespace Surgeo.Core.Tissue
{
    /// <summary>A tetrahedral mesh: node positions and tetrahedra (four node indices each, positive volume).</summary>
    public sealed class TetMeshData
    {
        public Vec3[] Nodes;
        /// <summary>Four node indices per tetrahedron, ordered so that the signed volume is positive.</summary>
        public int[] Tets;
        public int TetCount => Tets.Length / 4;
        public int NodeCount => Nodes.Length;

        public double Volume()
        {
            double v = 0;
            for (int t = 0; t < TetCount; t++) v += MathUtil.TetVolume(Nodes[Tets[4 * t]], Nodes[Tets[4 * t + 1]], Nodes[Tets[4 * t + 2]], Nodes[Tets[4 * t + 3]]);
            return v;
        }

        /// <summary>The boundary faces (a face used by one tetrahedron), wound outward.</summary>
        public int[] BoundaryFaces()
        {
            var count = new Dictionary<(int, int, int), int>();
            var faces = new List<(int, int, int)>();
            for (int t = 0; t < TetCount; t++)
                foreach (var f in TetFaces(Tets, t))
                {
                    var key = SortedKey(f.Item1, f.Item2, f.Item3);
                    count[key] = count.TryGetValue(key, out int n) ? n + 1 : 1;
                    faces.Add(f);
                }
            var result = new List<int>();
            foreach (var f in faces)
                if (count[SortedKey(f.Item1, f.Item2, f.Item3)] == 1) { result.Add(f.Item1); result.Add(f.Item2); result.Add(f.Item3); }
            return result.ToArray();
        }

        /// <summary>The four faces of tetrahedron t, each wound outward (for a positively oriented tetrahedron).</summary>
        public static IEnumerable<(int, int, int)> TetFaces(int[] tets, int t)
        {
            int a = tets[4 * t], b = tets[4 * t + 1], c = tets[4 * t + 2], d = tets[4 * t + 3];
            yield return (a, c, b);
            yield return (a, b, d);
            yield return (a, d, c);
            yield return (b, c, d);
        }

        public static (int, int, int) SortedKey(int a, int b, int c)
        {
            if (a > b) (a, b) = (b, a);
            if (b > c) (b, c) = (c, b);
            if (a > b) (a, b) = (b, a);
            return (a, b, c);
        }

        /// <summary>Smallest and largest dihedral angle over all tetrahedra (degrees).</summary>
        public void DihedralRange(out float min, out float max)
        {
            min = 180f; max = 0f;
            for (int t = 0; t < TetCount; t++)
            {
                TetDihedrals(Nodes[Tets[4 * t]], Nodes[Tets[4 * t + 1]], Nodes[Tets[4 * t + 2]], Nodes[Tets[4 * t + 3]], out float lo, out float hi);
                min = Math.Min(min, lo); max = Math.Max(max, hi);
            }
        }

        public static void TetDihedrals(Vec3 a, Vec3 b, Vec3 c, Vec3 d, out float min, out float max)
        {
            Vec3[] p = { a, b, c, d };
            min = 180f; max = 0f;
            for (int i = 0; i < 4; i++)
                for (int j = i + 1; j < 4; j++)
                {
                    // Edge (i, j); the two other vertices k, l. The angle between the faces (i, j, k) and (i, j, l).
                    int k = -1, l = -1;
                    for (int m = 0; m < 4; m++) { if (m == i || m == j) continue; if (k < 0) k = m; else l = m; }
                    Vec3 e = (p[j] - p[i]).Normalized;
                    Vec3 u = p[k] - p[i]; u -= e * Vec3.Dot(u, e);
                    Vec3 v = p[l] - p[i]; v -= e * Vec3.Dot(v, e);
                    float cos = Vec3.Dot(u.Normalized, v.Normalized);
                    float ang = MathUtil.SafeAcos(cos) * 180f / MathF.PI;
                    min = Math.Min(min, ang); max = Math.Max(max, ang);
                }
        }
    }

    /// <summary>
    /// Tetrahedral meshes of a closed surface by isosurface stuffing (Labelle and Shewchuk 2007): a body centred cubic
    /// lattice (cube corners and cube centres, each tetrahedron two neighbouring centres and one edge of the cube face
    /// between them) is laid over the object; lattice vertices near the surface are moved onto it (warping), and the
    /// lattice tetrahedra that cross the surface are cut by fixed stencils. The boundary of the result follows the
    /// surface at the lattice resolution; the tetrahedra keep good dihedral angles. Signed distance is negative inside.
    /// Quadrilateral faces of the stencils are split along the diagonal through their smallest vertex id, the same rule
    /// on both sides of the face, so the mesh is conforming (Dompierre et al. 1999 show that this rule always lets a
    /// prism or pyramid be split into tetrahedra).
    /// </summary>
    public static class IsoStuffing
    {
        /// <summary>Warp thresholds as fractions of the edge length (Labelle and Shewchuk 2007, the pair for dihedral angles of 10.7 to 164.8 degrees).</summary>
        public const float AlphaLong = 0.21509f, AlphaShort = 0.35900f;

        /// <summary>Tetrahedral mesh of the closed surface with lattice spacing h (cube edge).</summary>
        public static TetMeshData Build(MeshData surface, float h)
        {
            if (surface == null || surface.TriangleCount < 4) throw new ArgumentException("The surface is empty.");
            if (!(h > 0f)) throw new ArgumentException("The spacing must be positive.");
            var bvh = new TriangleBVH(surface.Positions, surface.Triangles);
            return Build(p => bvh.SignedDistance(p), Bounds3.FromPoints(surface.Positions, surface.VertexCount), h);
        }

        /// <summary>Tetrahedral mesh of the region where sdf is negative, inside bounds, lattice spacing h.</summary>
        public static TetMeshData Build(Func<Vec3, float> sdf, Bounds3 bounds, float h)
        {
            // Lattice: corners (i, j, k) for i in [0, nx], centres (i + 1/2, ...) for i in [0, nx).
            Vec3 origin = bounds.Min - new Vec3(h, h, h) * 1.01f;
            Vec3 size = bounds.Max - bounds.Min;
            int nx = (int)Math.Ceiling(size.x / h) + 3, ny = (int)Math.Ceiling(size.y / h) + 3, nz = (int)Math.Ceiling(size.z / h) + 3;
            int cornerCount = (nx + 1) * (ny + 1) * (nz + 1), centreCount = nx * ny * nz;
            int Corner(int i, int j, int k) => (i * (ny + 1) + j) * (nz + 1) + k;
            int Centre(int i, int j, int k) => cornerCount + (i * ny + j) * nz + k;
            int latticeCount = cornerCount + centreCount;
            var pos = new Vec3[latticeCount];
            for (int i = 0; i <= nx; i++)
                for (int j = 0; j <= ny; j++)
                    for (int k = 0; k <= nz; k++) pos[Corner(i, j, k)] = origin + new Vec3(i, j, k) * h;
            for (int i = 0; i < nx; i++)
                for (int j = 0; j < ny; j++)
                    for (int k = 0; k < nz; k++) pos[Centre(i, j, k)] = origin + new Vec3(i + 0.5f, j + 0.5f, k + 0.5f) * h;
            var f = new float[latticeCount];
            for (int v = 0; v < latticeCount; v++) f[v] = sdf(pos[v]);

            // The lattice tetrahedra (each: centre c0, centre c1 across a cube face, and one edge (p, q) of that face).
            var lattice = new List<(int, int, int, int)>();
            for (int i = 0; i < nx; i++)
                for (int j = 0; j < ny; j++)
                    for (int k = 0; k < nz; k++)
                    {
                        int c0 = Centre(i, j, k);
                        if (i + 1 < nx) AddFaceTets(lattice, c0, Centre(i + 1, j, k), Corner(i + 1, j, k), Corner(i + 1, j + 1, k), Corner(i + 1, j + 1, k + 1), Corner(i + 1, j, k + 1));
                        if (j + 1 < ny) AddFaceTets(lattice, c0, Centre(i, j + 1, k), Corner(i, j + 1, k), Corner(i + 1, j + 1, k), Corner(i + 1, j + 1, k + 1), Corner(i, j + 1, k + 1));
                        if (k + 1 < nz) AddFaceTets(lattice, c0, Centre(i, j, k + 1), Corner(i, j, k + 1), Corner(i + 1, j, k + 1), Corner(i + 1, j + 1, k + 1), Corner(i, j + 1, k + 1));
                    }

            // Cut points on edges with one vertex inside and one outside (strictly), by bisection on the distance.
            var cutPoint = new Dictionary<long, Vec3>();
            bool IsLong(int a, int b) => (a < cornerCount) == (b < cornerCount);
            void FindCut(int a, int b)
            {
                if (!(f[a] < 0f && f[b] > 0f) && !(f[a] > 0f && f[b] < 0f)) return;
                long key = Key(a, b);
                if (cutPoint.ContainsKey(key)) return;
                Vec3 lo = f[a] < 0f ? pos[a] : pos[b], hi = f[a] < 0f ? pos[b] : pos[a];
                float flo = Math.Min(f[a], f[b]), fhi = Math.Max(f[a], f[b]);
                for (int it = 0; it < 14; it++)
                {
                    // Regula falsi guarded by bisection.
                    float t = MathUtil.Clamp(-flo / Math.Max(1e-12f, fhi - flo), 0.1f, 0.9f);
                    if (it % 2 == 1) t = 0.5f;
                    Vec3 m = Vec3.Lerp(lo, hi, t);
                    float fm = sdf(m);
                    if (fm < 0f) { lo = m; flo = fm; } else { hi = m; fhi = fm; }
                }
                cutPoint[key] = Vec3.Lerp(lo, hi, MathUtil.Clamp(-flo / Math.Max(1e-12f, fhi - flo), 0f, 1f));
            }
            foreach (var (a, b, c, d) in lattice) { FindCut(a, b); FindCut(a, c); FindCut(a, d); FindCut(b, c); FindCut(b, d); FindCut(c, d); }

            // Warping: a vertex with a cut point on one of its edges closer than alpha x edge length moves onto the
            // closest such cut point (and is then on the surface).
            var edgesOf = new Dictionary<int, List<(int other, long key)>>();
            foreach (var kv in cutPoint)
            {
                DecodeKey(kv.Key, out int a, out int b);
                if (!edgesOf.TryGetValue(a, out var la)) edgesOf[a] = la = new List<(int, long)>();
                if (!edgesOf.TryGetValue(b, out var lb)) edgesOf[b] = lb = new List<(int, long)>();
                la.Add((b, kv.Key)); lb.Add((a, kv.Key));
            }
            var order = new List<int>(edgesOf.Keys);
            order.Sort();
            foreach (int v in order)
            {
                if (f[v] == 0f) continue;
                float best = float.MaxValue;
                Vec3 target = Vec3.Zero;
                foreach (var (other, key) in edgesOf[v])
                {
                    if (!cutPoint.TryGetValue(key, out Vec3 c)) continue;
                    float len = Vec3.Distance(pos[v], pos[other]);
                    float alpha = IsLong(v, other) ? AlphaLong : AlphaShort;
                    float d = Vec3.Distance(pos[v], c);
                    if (d < alpha * len && d < best) { best = d; target = c; }
                }
                if (best == float.MaxValue) continue;
                pos[v] = target;
                f[v] = 0f;
                foreach (var (_, key) in edgesOf[v]) cutPoint.Remove(key);
            }

            // Output vertices: lattice vertices used, then cut points.
            var map = new Dictionary<int, int>();
            var cutMap = new Dictionary<long, int>();
            var nodes = new List<Vec3>();
            int NodeOf(int v) { if (!map.TryGetValue(v, out int n)) { n = nodes.Count; nodes.Add(pos[v]); map[v] = n; } return n; }
            int CutOf(int a, int b)
            {
                long key = Key(a, b);
                if (!cutMap.TryGetValue(key, out int n))
                {
                    if (!cutPoint.TryGetValue(key, out Vec3 c)) throw new InvalidOperationException("missing cut point");
                    n = nodes.Count; nodes.Add(c); cutMap[key] = n;
                }
                return n;
            }
            // Global ids for the quad rule: output node ids are made first for every vertex a stencil may use, in lattice
            // order, so the smallest id rule depends on the face only.
            var tets = new List<int>();
            var quads = new List<(int, int, int, int)>(); // not used; kept for clarity
            foreach (var (a, b, c, d) in lattice)
            {
                int[] v = { a, b, c, d };
                int inside = 0, zero = 0, outside = 0;
                foreach (int x in v) { if (f[x] < 0f) inside++; else if (f[x] == 0f) zero++; else outside++; }
                if (inside == 0) continue;
                // Make sure every vertex the stencil needs has its id before any quad diagonal is chosen.
                foreach (int x in v) if (f[x] <= 0f) NodeOf(x);
                for (int i = 0; i < 4; i++)
                    for (int j = i + 1; j < 4; j++)
                        if ((f[v[i]] < 0f && f[v[j]] > 0f) || (f[v[i]] > 0f && f[v[j]] < 0f)) CutOf(v[i], v[j]);
            }
            foreach (var (a, b, c, d) in lattice)
            {
                int[] v = { a, b, c, d };
                var ins = new List<int>(); var zer = new List<int>(); var outs = new List<int>();
                foreach (int x in v) { if (f[x] < 0f) ins.Add(x); else if (f[x] == 0f) zer.Add(x); else outs.Add(x); }
                if (ins.Count == 0) continue;
                // Orientation reference: the lattice tetrahedron's sign.
                if (outs.Count == 0) { Emit(tets, nodes, NodeOf(a), NodeOf(b), NodeOf(c), NodeOf(d)); continue; }
                if (ins.Count == 1)
                {
                    int i0 = NodeOf(ins[0]);
                    var rest = new List<int>();
                    foreach (int z in zer) rest.Add(NodeOf(z));
                    foreach (int o in outs) rest.Add(CutOf(ins[0], o));
                    Emit(tets, nodes, i0, rest[0], rest[1], rest[2]);
                    continue;
                }
                if (ins.Count == 2 && outs.Count == 1)
                {
                    // Pyramid: base quad (i0, i1, c1, c0), apex z.
                    int i0 = NodeOf(ins[0]), i1 = NodeOf(ins[1]), z = NodeOf(zer[0]);
                    int c0 = CutOf(ins[0], outs[0]), c1 = CutOf(ins[1], outs[0]);
                    Pyramid(tets, nodes, i0, i1, c1, c0, z);
                    continue;
                }
                if (ins.Count == 2 && outs.Count == 2)
                {
                    // Prism: triangles (i0, c00, c01) and (i1, c10, c11), with c_kl on edge (i_k, o_l).
                    int i0 = NodeOf(ins[0]), i1 = NodeOf(ins[1]);
                    int c00 = CutOf(ins[0], outs[0]), c01 = CutOf(ins[0], outs[1]), c10 = CutOf(ins[1], outs[0]), c11 = CutOf(ins[1], outs[1]);
                    // Prism with triangle (i0, c00, c10) and (i1?)... the two triangular ends are (i0, i1) edge side: ends are
                    // (i0, c00, c01) and (i1, c10, c11); lateral edges i0-i1, c00-c10, c01-c11.
                    Prism(tets, nodes, i0, c00, c01, i1, c10, c11);
                    continue;
                }
                if (ins.Count == 3)
                {
                    // Prism: ends (i0, i1, i2) and (c0, c1, c2), c_k on edge (i_k, o).
                    int i0 = NodeOf(ins[0]), i1 = NodeOf(ins[1]), i2 = NodeOf(ins[2]);
                    int c0 = CutOf(ins[0], outs[0]), c1 = CutOf(ins[1], outs[0]), c2 = CutOf(ins[2], outs[0]);
                    Prism(tets, nodes, i0, i1, i2, c0, c1, c2);
                    continue;
                }
                throw new InvalidOperationException("unhandled stencil " + ins.Count + "/" + zer.Count + "/" + outs.Count);
            }
            return new TetMeshData { Nodes = nodes.ToArray(), Tets = tets.ToArray() };
        }

        private static void AddFaceTets(List<(int, int, int, int)> list, int c0, int c1, int p0, int p1, int p2, int p3)
        {
            list.Add((c0, c1, p0, p1));
            list.Add((c0, c1, p1, p2));
            list.Add((c0, c1, p2, p3));
            list.Add((c0, c1, p3, p0));
        }

        private static long Key(int a, int b) => a < b ? ((long)a << 32) | (uint)b : ((long)b << 32) | (uint)a;
        private static void DecodeKey(long key, out int a, out int b) { a = (int)(key >> 32); b = (int)(key & 0xffffffffL); }

        /// <summary>Adds the tetrahedron with positive orientation; drops a flat one.</summary>
        private static void Emit(List<int> tets, List<Vec3> nodes, int a, int b, int c, int d)
        {
            float v = MathUtil.TetVolume(nodes[a], nodes[b], nodes[c], nodes[d]);
            if (v == 0f) return;
            if (v < 0f) (c, d) = (d, c);
            tets.Add(a); tets.Add(b); tets.Add(c); tets.Add(d);
        }

        /// <summary>Pyramid with base quad (q0, q1, q2, q3) in cyclic order and apex: split along the diagonal through the smallest base id.</summary>
        private static void Pyramid(List<int> tets, List<Vec3> nodes, int q0, int q1, int q2, int q3, int apex)
        {
            int m = Math.Min(Math.Min(q0, q1), Math.Min(q2, q3));
            if (m == q0 || m == q2)
            {
                Emit(tets, nodes, q0, q1, q2, apex);
                Emit(tets, nodes, q0, q2, q3, apex);
            }
            else
            {
                Emit(tets, nodes, q1, q2, q3, apex);
                Emit(tets, nodes, q1, q3, q0, apex);
            }
        }

        /// <summary>
        /// Triangular prism with ends (a0, a1, a2) and (b0, b1, b2) (lateral edges a_k - b_k): three tetrahedra whose
        /// quadrilateral faces are split along the diagonal through their smallest id.
        /// </summary>
        private static void Prism(List<int> tets, List<Vec3> nodes, int a0, int a1, int a2, int b0, int b1, int b2)
        {
            int[] a = { a0, a1, a2 }, b = { b0, b1, b2 };
            // The diagonal of lateral face k (between lateral edges k and k+1): true when it runs a_k - b_{k+1}.
            var diag = new bool[3];
            for (int k = 0; k < 3; k++)
            {
                int k1 = (k + 1) % 3;
                int m = Math.Min(Math.Min(a[k], a[k1]), Math.Min(b[k], b[k1]));
                diag[k] = m == a[k] || m == b[k1];
            }
            // Try each of the six decompositions: pick a start vertex of the ends and the order.
            // A decomposition: tet (a_k, a_{k+1}, a_{k+2}, X), ... enumerate by brute force over candidate sets.
            foreach (var set in Decompositions(a, b))
            {
                if (!Matches(set, a, b, diag)) continue;
                foreach (var t in set) Emit(tets, nodes, t[0], t[1], t[2], t[3]);
                return;
            }
            throw new InvalidOperationException("prism could not be split");
        }

        private static IEnumerable<int[][]> Decompositions(int[] a, int[] b)
        {
            // The six decompositions of a triangular prism: for each k, cut off a tetrahedron at a corner of one end.
            for (int k = 0; k < 3; k++)
            {
                int k1 = (k + 1) % 3, k2 = (k + 2) % 3;
                // Tet (a_k, a_k1, a_k2, b_k) then pyramid (a_k1, a_k2, b_k2, b_k1) apex b_k split two ways.
                yield return new[] { new[] { a[k], a[k1], a[k2], b[k] }, new[] { a[k1], a[k2], b[k2], b[k] }, new[] { a[k1], b[k2], b[k1], b[k] } };
                yield return new[] { new[] { a[k], a[k1], a[k2], b[k] }, new[] { a[k1], a[k2], b[k1], b[k] }, new[] { a[k2], b[k2], b[k1], b[k] } };
                // Tet (b_k, b_k1, b_k2, a_k) then pyramid (a_k1, a_k2, b_k2, b_k1) apex a_k.
                yield return new[] { new[] { b[k], b[k1], b[k2], a[k] }, new[] { a[k1], a[k2], b[k2], a[k] }, new[] { a[k1], b[k2], b[k1], a[k] } };
                yield return new[] { new[] { b[k], b[k1], b[k2], a[k] }, new[] { a[k1], a[k2], b[k1], a[k] }, new[] { a[k2], b[k2], b[k1], a[k] } };
            }
        }

        /// <summary>Whether a decomposition uses the chosen diagonal on every lateral face.</summary>
        private static bool Matches(int[][] set, int[] a, int[] b, bool[] diag)
        {
            for (int k = 0; k < 3; k++)
            {
                int k1 = (k + 1) % 3;
                // The diagonal used on face k: an edge a_k - b_k1 or a_k1 - b_k present in some tetrahedron.
                bool usesAB = HasEdge(set, a[k], b[k1]), usesBA = HasEdge(set, a[k1], b[k]);
                if (usesAB == usesBA) return false;
                if (usesAB != diag[k]) return false;
            }
            return true;
        }

        private static bool HasEdge(int[][] set, int x, int y)
        {
            foreach (var t in set)
            {
                bool hx = false, hy = false;
                foreach (int v in t) { if (v == x) hx = true; if (v == y) hy = true; }
                if (hx && hy) return true;
            }
            return false;
        }
    }
}
