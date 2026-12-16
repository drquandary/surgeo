using System;
using System.Collections.Generic;
using UnityEngine;
using Debug = UnityEngine.Debug;

namespace Surgeo.Runtime
{
    /// <summary>
    /// A coarse copy of the signed distance of each static organ on the paper's surface (-surgeo-static-levelset), kept for the self-check
    /// of how deep an instrument lies inside an organ that no particle represents, so nothing pushes it
    /// (-surgeo-selfcheck 1, DissectWorld.SelfCheck: check "static"). Taken from the redistanced field the bake already has: 2 mm cells,
    /// one signed byte each in units of 0.25 mm (so +-31 mm; positive inside), a few MB in all. The organ's rest mesh: where an organ
    /// has been pushed since (OrganGive) a query point is taken back to that rest pose by the nearest vertex's displacement (DepthLocal), so the depth is of the
    /// surface that is drawn, not of the place the organ was baked at (the mesocolon: OrganGive pushed it 15 mm off the line of sight, the grid stayed put and (e) read
    /// the tools 6-10 mm inside it while the drawn sheet was far away). The lining (Inward) is not kept: the instruments'
    /// shafts go through it at their ports.
    /// </summary>
    public sealed partial class StaticSplatRenderer
    {
        sealed class DepthGrid
        {
            public string Name; public Transform T; public Vector3 Origin; public float Cell; public int Nx, Ny, Nz; public sbyte[] D;
            // what the world has of this organ (decided lazily, again every 300 frames: an auto-add entry resolves late): Whole, taken whole; Cropped, the part within ClipR of the tool paths or the main tissue
            public int StateFrame = -100000; public bool Whole, Cropped, Logged; public float ClipR;
            // the drawn surface is the CURRENT mesh (OrganGive and the blends move it; the splats ride it), the grid is the rest pose it was baked at: a query point is
            // taken back to the rest pose by a block displacement field of the mesh (DisplacementField: rest - cur keyed by current position, 4 mm blocks), rebuilt at most
            // once per 10 frames and only for a grid that is asked about a point near it (its renderer's bounds + 20 mm) and whose mesh has changed since the bake
            public MeshFilter F; public Renderer R; public Vector3[] Rest; public Mesh BakeMesh; public int BakeVer;
            public DisplacementField Field; public Mesh FieldMesh; public int FieldVer = int.MinValue, FieldFrame = -1000;
            public DrawnSurface Drawn;
        }

        // CPU copy of the organ's CURRENT mesh (OrganGive and the blends included), in world space, with a BVH over its triangles.
        // Keyed by the mesh and MeshBlend.VersionOf plus the local-to-world matrix: a query never rebuilds it while those are unchanged.
        sealed class DrawnSurface
        {
            public Mesh Mesh;
            public int Version;
            public Matrix4x4 L2W;
            public bool Tried, Ready, BvhReady;
            public Vector3[] V;                 // world vertices
            public int[] T;                     // triangle indices
            public Bounds[] TB;                 // world triangle bounds
            public Vector3[] Center;            // world triangle centroids (the crop rule uses these)
            public Bounds Bounds;               // exact world bounds of all triangles
            public int[] Order;                 // triangle order of the BVH leaves
            public DrawnNode[] Nodes;
            public bool[] Skip;                 // triangle centroid in the world's crop (null: no crop)
            public int ActiveState = int.MinValue;
            public float ActiveClip;
        }

        struct DrawnNode
        {
            public Bounds Box;
            public int Left, Right, Start, Count;      // Count > 0: leaf [Start, Start+Count); else children
        }

        struct DrawnTriComparer : IComparer<int>
        {
            public Vector3[] Center; public int Axis;
            public int Compare(int x, int y) { return Center[x][Axis].CompareTo(Center[y][Axis]); }
        }

        const int DrawnLeafSize = 8;
        static readonly int[] s_DrawnStack = new int[128];

        // Diagnostic only. Unsigned distance cannot tell inside from outside.
        internal static string PeakMeshSample(string organ, Vector3 point)
        {
            foreach (DepthGrid g in s_Depth)
            {
                if (g.Name != organ || g.F == null || g.T == null) continue;
                Mesh mesh = g.F.sharedMesh;
                if (mesh == null || !mesh.isReadable || mesh.vertexCount == 0) continue;
                for (int k = 0; k < mesh.subMeshCount; k++)
                    if (mesh.GetTopology(k) != MeshTopology.Triangles) return "mesh=unsupported";
                var v = mesh.vertices;
                var tri = mesh.triangles;
                if (tri.Length == 0) continue;
                var matrix = g.F.transform.localToWorldMatrix;
                for (int j = 0; j < v.Length; j++) v[j] = matrix.MultiplyPoint3x4(v[j]);
                float best = float.PositiveInfinity;
                for (int j = 0; j < tri.Length; j += 3)
                {
                    float sq = TissueBed.PointTriangleDistanceSq(point, v[tri[j]], v[tri[j+1]], v[tri[j+2]]);
                    if (sq < best) best = sq;
                }
                int age = g.Field == null ? -1 : Time.frameCount - g.FieldFrame;
                return FormattableString.Invariant($"mesh_unsigned_mm={Mathf.Sqrt(best)*1000f:F3} field_age_frames={age} mesh_version={MeshBlend.VersionOf(mesh)} field_version={g.FieldVer}");
            }
            return "mesh=unavailable";
        }

        /// <summary>Maximum radius minus unsigned distance to a nearby displayed triangle.
        /// Additional surface check only. Keep signed fields for containment.</summary>
        public static float DrawnSegmentOverlap(Vector3 a, Vector3 b, float radius)
        {
            float reach = Mathf.Max(0f, radius);
            float best = float.PositiveInfinity;
            Bounds query = DrawnSegmentBounds(a, b, reach);
            for (int i = 0; i < s_Depth.Count; i++)
            {
                DepthGrid g = s_Depth[i];
                if (g.T == null || g.F == null || g.R == null) continue;
                if (!g.R.enabled || !g.R.gameObject.activeInHierarchy) continue;      // what Frame draws (forceRenderingOff is always set)
                DepthState(g);
                if (g.Whole) continue;
                Mesh m = g.F.sharedMesh;
                if (m == null || !m.isReadable) continue;
                DrawnSurface d = g.Drawn;
                if (d == null) g.Drawn = d = new DrawnSurface();
                int ver = MeshBlend.VersionOf(m);
                Matrix4x4 l2w = g.F.transform.localToWorldMatrix;
                bool same = d.Tried && d.Mesh == m && d.Version == ver && d.L2W.Equals(l2w);
                if (!same)
                {
                    // Lazy broadphase: renderer bounds only decide whether to read/build a changed mesh. Once built, the
                    // exact world bounds of the displaced triangles are used. The margin covers bounds quantization.
                    Bounds coarse = g.R.bounds;
                    coarse.Expand(0.01f);
                    if (!coarse.Intersects(query)) continue;
                    DrawnRefresh(d, m, ver, l2w);
                }
                if (!d.Ready || !d.Bounds.Intersects(query)) continue;
                DrawnActiveUpdate(g, d);
                best = Mathf.Min(best, DrawnBvhDistanceSq(d, a, b, query));
                if (best == 0f) break;
            }
            return reach - Mathf.Sqrt(best);
        }

        static Bounds DrawnSegmentBounds(Vector3 a, Vector3 b, float reach)
        {
            Vector3 lo = Vector3.Min(a, b) - Vector3.one * reach, hi = Vector3.Max(a, b) + Vector3.one * reach;
            return new Bounds((lo + hi) * 0.5f, hi - lo);
        }

        /// <summary>Reads the current mesh once per mesh version / transform and makes its world-space triangle bounds.</summary>
        static void DrawnRefresh(DrawnSurface d, Mesh m, int version, Matrix4x4 l2w)
        {
            d.Mesh = m; d.Version = version; d.L2W = l2w; d.Tried = true;
            d.Ready = false; d.ActiveState = int.MinValue;
            var tl = new List<int>();
            for (int sm = 0; sm < m.subMeshCount; sm++)
            {
                if (m.GetTopology(sm) != MeshTopology.Triangles) continue;       // the static bake draws the triangle submeshes
                tl.AddRange(m.GetTriangles(sm));
            }
            Vector3[] lv = m.vertices;
            if (lv.Length == 0 || tl.Count < 3) return;
            var wv = d.V != null && d.V.Length == lv.Length ? d.V : new Vector3[lv.Length];
            for (int i = 0; i < lv.Length; i++) wv[i] = l2w.MultiplyPoint3x4(lv[i]);
            int[] tri = tl.ToArray();
            int nt = tri.Length / 3;
            var tb = d.TB != null && d.TB.Length == nt ? d.TB : new Bounds[nt];
            var centre = d.Center != null && d.Center.Length == nt ? d.Center : new Vector3[nt];
            Bounds all = default;
            for (int t = 0; t < nt; t++)
            {
                Vector3 A = wv[tri[3 * t]], B = wv[tri[3 * t + 1]], C = wv[tri[3 * t + 2]];
                Vector3 lo = Vector3.Min(A, Vector3.Min(B, C)), hi = Vector3.Max(A, Vector3.Max(B, C));
                Bounds box = new Bounds((lo + hi) * 0.5f, hi - lo);
                tb[t] = box; centre[t] = (A + B + C) / 3f;
                if (t == 0) all = box; else all.Encapsulate(box);
            }
            d.V = wv; d.T = tri; d.TB = tb; d.Center = centre; d.Bounds = all; d.Ready = true;
            // A permutation of triangle indices stays valid at equal count.
            // Refit every leaf and ancestor after movement, without sorting again.
            if (d.Order == null || d.Order.Length != nt) d.BvhReady = false;
            if (d.BvhReady)
            {
                for (int i = d.Nodes.Length - 1; i >= 0; --i)
                {
                    DrawnNode node = d.Nodes[i];
                    Bounds b;
                    if (node.Count > 0)
                    {
                        b = tb[d.Order[node.Start]];
                        for (int j = 1; j < node.Count; j++) b.Encapsulate(tb[d.Order[node.Start + j]]);
                    }
                    else
                    {
                        b = d.Nodes[node.Left].Box;
                        b.Encapsulate(d.Nodes[node.Right].Box);
                    }
                    d.Nodes[i].Box = b;
                }
            }
        }

        /// <summary>The static splat crop: a triangle is not drawn when its centroid is in the world's part (StaticSplatRenderer.cs inWorld).</summary>
        static void DrawnActiveUpdate(DepthGrid g, DrawnSurface d)
        {
            if (!g.Cropped) { d.Skip = null; d.ActiveState = int.MinValue; return; }
            int nt = d.T.Length / 3;
            if (d.Skip != null && d.ActiveState == g.StateFrame && d.ActiveClip == g.ClipR) return;
            d.ActiveState = g.StateFrame; d.ActiveClip = g.ClipR;
            if (d.Skip == null || d.Skip.Length != nt) d.Skip = new bool[nt];
            for (int t = 0; t < nt; t++) d.Skip[t] = DissectWorld.AddInside(d.Center[t], g.ClipR);
        }

        static void DrawnBvhBuild(DrawnSurface d)
        {
            int n = d.T.Length / 3;
            var order = new int[n];
            for (int i = 0; i < n; i++) order[i] = i;
            var nodes = new List<DrawnNode>(Mathf.Max(16, 2 * n / DrawnLeafSize));
            DrawnBvhSplit(d, order, 0, n, nodes);
            d.Order = order; d.Nodes = nodes.ToArray(); d.BvhReady = true;
        }

        static void DrawnBvhSplit(DrawnSurface d, int[] order, int start, int count, List<DrawnNode> nodes)
        {
            int at = nodes.Count;
            nodes.Add(new DrawnNode());
            Bounds box = d.TB[order[start]], centres = new Bounds(d.Center[order[start]], Vector3.zero);
            for (int i = 1; i < count; i++)
            {
                int t = order[start + i];
                box.Encapsulate(d.TB[t]); centres.Encapsulate(d.Center[t]);
            }
            Vector3 ext = centres.size;
            int axis = ext.x >= ext.y && ext.x >= ext.z ? 0 : ext.y >= ext.z ? 1 : 2;
            if (count <= DrawnLeafSize || ext[axis] <= 1e-12f)
            {
                nodes[at] = new DrawnNode { Box = box, Left = -1, Right = -1, Start = start, Count = count };
                return;
            }
            Array.Sort(order, start, count, new DrawnTriComparer { Center = d.Center, Axis = axis });
            int mid = start + count / 2;
            DrawnBvhSplit(d, order, start, mid - start, nodes);
            int right = nodes.Count;
            DrawnBvhSplit(d, order, mid, start + count - mid, nodes);
            DrawnNode node = nodes[at];
            node.Box = box; node.Left = at + 1; node.Right = right; node.Start = 0; node.Count = 0;
            nodes[at] = node;
        }

        static float DrawnBvhDistanceSq(DrawnSurface d, Vector3 a, Vector3 b, Bounds query)
        {
            float best = float.PositiveInfinity;
            if (!d.BvhReady) DrawnBvhBuild(d);
            DrawnNode[] nodes = d.Nodes;
            if (nodes == null || nodes.Length == 0) return best;
            int[] stack = s_DrawnStack;
            int sp = 0;
            stack[sp++] = 0;
            while (sp > 0)
            {
                DrawnNode n = nodes[stack[--sp]];
                if (!n.Box.Intersects(query)) continue;
                if (n.Count == 0)
                {
                    stack[sp++] = n.Left;
                    stack[sp++] = n.Right;
                    continue;
                }
                int end = n.Start + n.Count;
                for (int i = n.Start; i < end; i++)
                {
                    int t = d.Order[i];
                    if (d.Skip != null && d.Skip[t]) continue;
                    if (!d.TB[t].Intersects(query)) continue;
                    int k = 3 * t;
                    best = Mathf.Min(best, DrawnSegTriDistanceSq(a, b, d.V[d.T[k]], d.V[d.T[k + 1]], d.V[d.T[k + 2]]));
                    if (best == 0f) return best;
                }
            }
            return best;
        }

        /// <summary>Squared distance from segment p-q to triangle a-b-c: a plane crossing inside the triangle is zero, else the
        /// closest pair is an endpoint of the segment on the triangle or the segment against one of the triangle's edges.</summary>
        static float DrawnSegTriDistanceSq(Vector3 p, Vector3 q, Vector3 a, Vector3 b, Vector3 c)
        {
            Vector3 n = Vector3.Cross(b - a, c - a);
            if (n.sqrMagnitude > 1e-24f)
            {
                float dp = Vector3.Dot(n, p - a), dq = Vector3.Dot(n, q - a);
                if ((dp < 0f && dq > 0f) || (dp > 0f && dq < 0f))
                {
                    Vector3 hit = p + (q - p) * (dp / (dp - dq));
                    if (TissueBed.PointTriangleDistanceSq(hit, a, b, c) <= 1e-12f) return 0f;
                }
            }
            float best = TissueBed.PointTriangleDistanceSq(p, a, b, c);
            float d = TissueBed.PointTriangleDistanceSq(q, a, b, c);
            if (d < best) best = d;
            d = DrawnSegSegDistanceSq(p, q, a, b); if (d < best) best = d;
            d = DrawnSegSegDistanceSq(p, q, b, c); if (d < best) best = d;
            d = DrawnSegSegDistanceSq(p, q, c, a); if (d < best) best = d;
            return best;
        }

        /// <summary>Squared closest distance between segments p1-q1 and p2-q2 (Ericson 5.1.9, as DissectWorld.ToolChecks' SegSegDist).</summary>
        static float DrawnSegSegDistanceSq(Vector3 p1, Vector3 q1, Vector3 p2, Vector3 q2)
        {
            Vector3 d1 = q1 - p1, d2 = q2 - p2, r = p1 - p2;
            float a = Vector3.Dot(d1, d1), e = Vector3.Dot(d2, d2), f = Vector3.Dot(d2, r);
            const float Eps = 1e-14f;
            float s, t;
            if (a <= Eps && e <= Eps) { s = 0f; t = 0f; }
            else if (a <= Eps) { s = 0f; t = Mathf.Clamp01(f / e); }
            else
            {
                float c = Vector3.Dot(d1, r);
                if (e <= Eps) { t = 0f; s = Mathf.Clamp01(-c / a); }
                else
                {
                    float b = Vector3.Dot(d1, d2), denom = a * e - b * b;
                    s = denom > 1e-7f * a * e ? Mathf.Clamp01((b * f - c * e) / denom) : 0f;
                    t = (b * s + f) / e;
                    if (t < 0f) { t = 0f; s = Mathf.Clamp01(-c / a); }
                    else if (t > 1f) { t = 1f; s = Mathf.Clamp01((b - c) / a); }
                }
            }
            Vector3 d = (p1 + d1 * s) - (p2 + d2 * t);
            return d.sqrMagnitude;
        }

        static bool DepthNear(DepthGrid g, Vector3 world)
        {
            if (g.R == null) return true;
            Bounds b = g.R.bounds; b.Expand(0.04f);
            return b.Contains(world);
        }

        /// <summary>The point in the grid's own (rest pose) space that matches a world point of the drawn, possibly displaced, surface.</summary>
        static Vector3 DepthLocal(DepthGrid g, Vector3 world)
        {
            Vector3 lp = g.T.InverseTransformPoint(world);
            if (g.F == null || g.Rest == null) return lp;
            Mesh m = g.F.sharedMesh;
            if (m == null || m.vertexCount != g.Rest.Length) return lp;
            int ver = MeshBlend.VersionOf(m);
            if (m == g.BakeMesh && ver == g.BakeVer) return lp;      // not moved since the bake: no work
            if (g.Field == null || ((m != g.FieldMesh || ver != g.FieldVer) && Time.frameCount - g.FieldFrame >= 10))
            {
                Vector3[] cur = m.vertices;
                var keys = new Vector3[cur.Length]; var vals = new Vector3[cur.Length];
                for (int v = 0; v < cur.Length; v++) { keys[v] = g.T.TransformPoint(cur[v]); vals[v] = g.T.TransformPoint(g.Rest[v]) - keys[v]; }
                g.Field = DisplacementField.Build(keys, vals, 0.004f); g.FieldMesh = m; g.FieldVer = ver; g.FieldFrame = Time.frameCount;
            }
            return g.T.InverseTransformPoint(world + g.Field.Sample(world));
        }

        static void DepthState(DepthGrid g)
        {
            if (Time.frameCount - g.StateFrame < 300) return;
            g.StateFrame = Time.frameCount;
            bool cropped = DissectWorld.AddClipped(g.Name, out float r);
            g.Cropped = cropped; g.ClipR = r; g.Whole = !cropped && DissectWorld.ClaimsStatic(g.Name);
            if ((g.Cropped || g.Whole) && !g.Logged)
            {
                g.Logged = true;
                Debug.Log("[Surgeo] depth check: '" + g.Name + "' is " + (g.Whole ? "taken whole by the world: skipped" : "cropped by the world (within " + (Mathf.Abs(r) * 1000f).ToString("0") + " mm " + (r < 0f ? "of the tool paths" : "of the main tissue") + "): its cropped part is skipped") + " in the instrument and lens depth checks.");
            }
        }

        // true when the grid does not count at this point: the world has the organ whole, or has this part of it
        static bool DepthSkip(DepthGrid g, Vector3 world)
        {
            DepthState(g);
            return g.Whole || (g.Cropped && DissectWorld.AddInside(world, g.ClipR));
        }
        static readonly List<DepthGrid> s_Depth = new List<DepthGrid>();
        const float DepthCellWorld = 0.002f, DepthUnit = 0.00025f;

        /// <summary>Called from the level-set bake with the organ's distance (local units, positive inside) on its fine grid.</summary>
        private void StaticDepthKeep(Vector3 origin, float s, int nx, int ny, int nz, float[] dist, float scale)
        {
            if (Inward || !(DissectWorld.SelfCheck || DissectWorld.ScopeFree)) return;
            float cellL = DepthCellWorld / Mathf.Max(1e-6f, scale);
            int cx = Mathf.Max(1, Mathf.CeilToInt(nx * s / cellL)), cy = Mathf.Max(1, Mathf.CeilToInt(ny * s / cellL)), cz = Mathf.Max(1, Mathf.CeilToInt(nz * s / cellL));
            if ((long)cx * cy * cz > 40_000_000L) return;
            var g = new DepthGrid { Name = name, T = transform, Origin = origin, Cell = cellL, Nx = cx, Ny = cy, Nz = cz, D = new sbyte[cx * cy * cz] };
            if (_filter != null && _filter.sharedMesh != null) { g.F = _filter; g.R = _renderer; g.Rest = _filter.sharedMesh.vertices; g.BakeMesh = _filter.sharedMesh; g.BakeVer = MeshBlend.VersionOf(_filter.sharedMesh); }      // the rest pose the grid was baked from
            float perUnit = scale / DepthUnit;
            for (int k = 0; k < cz; k++) for (int j = 0; j < cy; j++) for (int i = 0; i < cx; i++)
            {
                int fi = Mathf.Clamp(Mathf.FloorToInt((i + 0.5f) * cellL / s), 0, nx - 1), fj = Mathf.Clamp(Mathf.FloorToInt((j + 0.5f) * cellL / s), 0, ny - 1), fk = Mathf.Clamp(Mathf.FloorToInt((k + 0.5f) * cellL / s), 0, nz - 1);
                float d = dist[fi + nx * fj + nx * ny * fk];
                g.D[i + cx * j + cx * cy * k] = (sbyte)Mathf.Clamp(Mathf.RoundToInt(d * perUnit), -127, 127);
            }
            s_Depth.RemoveAll(e => e.T == null || e.T == g.T);
            s_Depth.Add(g);
        }

        /// <summary>How deep (m, positive inside) a world point lies in the deepest static organ that has a kept grid, and which; negative or -1 outside all.</summary>
        public static float StaticDepthAt(Vector3 world, out string organ, HashSet<string> exclude = null)
        {
            float best = float.NegativeInfinity; organ = null;
            foreach (DepthGrid g in s_Depth)
            {
                if (g.T == null || (exclude != null && exclude.Contains(g.Name)) || !DepthNear(g, world) || DepthSkip(g, world)) continue;
                Vector3 lp = DepthLocal(g, world);
                Vector3 u = (lp - g.Origin) / g.Cell;
                int i = Mathf.FloorToInt(u.x), j = Mathf.FloorToInt(u.y), k = Mathf.FloorToInt(u.z);
                if (i < 0 || j < 0 || k < 0 || i >= g.Nx || j >= g.Ny || k >= g.Nz) continue;
                float d = g.D[i + g.Nx * j + g.Nx * g.Ny * k] * DepthUnit;
                if (d > best) { best = d; organ = g.Name; }
            }
            return best;
        }

        /// <summary>Adds to into the names of the organs a world point lies in, or within margin (m) of (depth over -margin).</summary>
        public static void StaticOrgansNear(Vector3 world, float margin, HashSet<string> into)
        {
            foreach (DepthGrid g in s_Depth)
            {
                if (g.T == null || into.Contains(g.Name) || !DepthNear(g, world) || DepthSkip(g, world)) continue;
                Vector3 u = (DepthLocal(g, world) - g.Origin) / g.Cell;
                int i = Mathf.FloorToInt(u.x), j = Mathf.FloorToInt(u.y), k = Mathf.FloorToInt(u.z);
                if (i < 0 || j < 0 || k < 0 || i >= g.Nx || j >= g.Ny || k >= g.Nz) continue;
                if (g.D[i + g.Nx * j + g.Nx * g.Ny * k] * DepthUnit > -margin) into.Add(g.Name);
            }
        }

        public static int StaticDepthOrgans => s_Depth.Count;
    }
}
