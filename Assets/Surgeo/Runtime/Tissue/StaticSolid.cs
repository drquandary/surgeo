using System;
using UnityEngine;

namespace Surgeo.Runtime
{
    /// <summary>
    /// -surgeo-static-solid 1: one combined signed distance field of all static level-set organs (negative inside), built while each organ's
    /// redistanced distance is live (StaticSplatRenderer.LevelSetBake calls AddOrgan), over the operative region plus 3 cm, at 1 mm.
    /// The lining is left out (it is a shell the world sits inside; no inside test for it here). The world's NodeShapes kernel projects any
    /// particle that is closer than its radius to a static organ back out along the field's gradient (DissectWorld.Solid.cs, DissectWorld.compute).
    /// Values are int16 pairs in a uint array, units of 1e-5 m, clamped to +-8 mm: 2 bytes a cell. Query: Distance(world, out normal).
    /// Paper: the environment constraint is the SDF projection SceneCollision (xpbd_3d_compact_collision_ugrid_cs.glsl:114, :157, :210, :269-280,
    /// sdf_3d.h.glsl). DEVIATION D-F: the paper's scene SDF is an analytic box (the walls), omega relaxed; ours is a sampled grid of the static
    /// organs' meshes, projected fully (zero compliance), and a particle that starts inside an organ keeps that depth (the CT meshes overlap).
    /// </summary>
    public static partial class StaticSolid
    {
        public const float ClampM = 0.008f;
        const float Unit = 1e-5f;
        public static uint[] Packed { get; private set; }
        public static Vector3 Origin { get; private set; }
        public static float Cell { get; private set; }
        public static Vector3Int Dims { get; private set; }
        public static int Version { get; private set; }
        public static bool Active => Packed != null;

        // Diagnostic copy of the vertices used for the last layer placement.
        // The packed field is a resampled grid, not an exact triangle distance.
        public static Vector3[] CopyPlacedVertices(MeshFilter filter)
        {
            if (!Active || filter == null) return null;
            foreach (Layer layer in s_Layers)
                if (layer.F == filter && layer.Merged != null)
                    return (Vector3[])layer.Merged.Clone();
            return null;
        }
        static long[] s_SlabMin, s_SlabMax; static long s_SlabCells;      // the changed cells of each z slab (first, last)
        // Each organ keeps its band cells (the cells that are not the outside plateau) as a sparse list, so that an organ OrganGive has moved can be placed again:
        // Follow() watches each layer's drawn mesh against the pose it was last placed at (round robin, one a frame) and, when it has moved more than 1 mm, scatters
        // the rest pose band cells by the local displacement (a 4 mm block field of the vertices' cur - rest), then rebuilds the combined field over the old and new
        // boxes as the minimum over all layers' placed cells. No reseed: a particle keeps the clearance it was first seen with, so a moving organ pushes the tissue
        // it reaches instead of being grandfathered through it. Chosen over a per-organ displacement field in the shader because the field stays one grid, and the
        // kernel is unchanged. The cost is a CPU rebuild of the box (about 10-30 ms for the mesocolon) at most once every 20 frames per organ.
        sealed class Layer
        {
            public string Name; public Transform T; public MeshFilter F; public Vector3[] Rest, Merged; public Mesh M; public int Ver = int.MinValue;
            public int FVer;      // -surgeo-static-follow-solid: the follow field's version last placed
            public int[] RestIdx, PlacedIdx; public short[] RestVal, PlacedVal;
            public Vector3Int RestMin, RestMax, PlacedMin, PlacedMax; public int LastFrame = -1000;
        }
        static readonly System.Collections.Generic.List<Layer> s_Layers = new System.Collections.Generic.List<Layer>();
        static int s_Rr, s_LastRemerge = -1000;
        static Vector3Int s_BoxMin = new Vector3Int(int.MaxValue, int.MaxValue, int.MaxValue), s_BoxMax = new Vector3Int(-1, -1, -1);

        /// <summary>The world box of the cells lowered since the last call (for re-seeding only the particles there); false when none.</summary>
        public static bool TakeDirtyBox(out Vector3 min, out Vector3 max)
        {
            min = max = Vector3.zero;
            if (s_BoxMax.x < 0) return false;
            min = Origin + new Vector3(s_BoxMin.x, s_BoxMin.y, s_BoxMin.z) * Cell - Vector3.one * Cell;
            max = Origin + new Vector3(s_BoxMax.x, s_BoxMax.y, s_BoxMax.z) * Cell + Vector3.one * Cell;
            s_BoxMin = new Vector3Int(int.MaxValue, int.MaxValue, int.MaxValue); s_BoxMax = new Vector3Int(-1, -1, -1);
            return true;
        }
        static long s_Organs; static double s_Ms;

        /// <summary>The cells (uint pairs) changed since the last call, one range [first, count) per z slab that has any (more than 64 slabs: one range over them all).</summary>
        public static void TakeDirty(System.Collections.Generic.List<Vector2Int> ranges)
        {
            ranges.Clear();
            if (s_SlabMin == null) return;
            for (int z = 0; z < s_SlabMin.Length; z++)
            {
                if (s_SlabMax[z] < 0) continue;
                int first = (int)(s_SlabMin[z] >> 1); ranges.Add(new Vector2Int(first, (int)(s_SlabMax[z] >> 1) - first + 1));
                s_SlabMin[z] = long.MaxValue; s_SlabMax[z] = -1;
            }
            if (ranges.Count > 64)
            {
                int a = int.MaxValue, b = -1;
                foreach (Vector2Int r in ranges) { a = Mathf.Min(a, r.x); b = Mathf.Max(b, r.x + r.y - 1); }
                ranges.Clear(); ranges.Add(new Vector2Int(a, b - a + 1));
            }
        }

        public static void ClearDirty()
        {
            if (s_SlabMin == null) return;
            for (int z = 0; z < s_SlabMin.Length; z++) { s_SlabMin[z] = long.MaxValue; s_SlabMax[z] = -1; }
        }

        static int Get(long idx) { uint w = Packed[idx >> 1]; int v = (int)((idx & 1) != 0 ? (w >> 16) : (w & 0xFFFF)); return (v << 16) >> 16; }
        static void Set(long idx, int v)
        {
            uint u = (uint)(v & 0xFFFF); long k = idx >> 1; uint w = Packed[k];
            Packed[k] = (idx & 1) != 0 ? (w & 0x0000FFFFu) | (u << 16) : (w & 0xFFFF0000u) | u;
            int z = (int)(idx / s_SlabCells);
            if (idx < s_SlabMin[z]) s_SlabMin[z] = idx;
            if (idx > s_SlabMax[z]) s_SlabMax[z] = idx;
        }

        /// <summary>Makes the grid over 'region' (world bounds) at 1 mm (raised past 80M cells); once.</summary>
        internal static void Ensure(Bounds region)
        {
            if (Packed != null) return;
            float cell = 0.001f;
            Vector3 size = region.size;
            while (true)
            {
                long c = (long)(Mathf.CeilToInt(size.x / cell) + 1) * (Mathf.CeilToInt(size.y / cell) + 1) * (Mathf.CeilToInt(size.z / cell) + 1);
                if (c <= 80_000_000L) break;
                cell *= 1.1f;
            }
            Cell = cell; Origin = region.min;
            Dims = new Vector3Int(Mathf.CeilToInt(size.x / cell) + 1, Mathf.CeilToInt(size.y / cell) + 1, Mathf.CeilToInt(size.z / cell) + 1);
            long cells = (long)Dims.x * Dims.y * Dims.z;
            Packed = new uint[(cells + 1) / 2];
            uint plus = (uint)((int)(ClampM / Unit) & 0xFFFF);
            uint both = plus | (plus << 16);
            for (long i = 0; i < Packed.LongLength; i++) Packed[i] = both;
            s_SlabCells = (long)Dims.x * Dims.y; s_SlabMin = new long[Dims.z]; s_SlabMax = new long[Dims.z];
            for (int z = 0; z < Dims.z; z++) { s_SlabMin[z] = long.MaxValue; s_SlabMax[z] = -1; }
            s_BoxMin = new Vector3Int(int.MaxValue, int.MaxValue, int.MaxValue); s_BoxMax = new Vector3Int(-1, -1, -1);
            Debug.Log("[Surgeo] static-solid: grid " + Dims.x + " x " + Dims.y + " x " + Dims.z + " = " + cells + " cells of " + (cell * 1e3f).ToString("0.##") + " mm, " + (Packed.LongLength * 4 >> 20) + " MB.");
        }

        /// <summary>
        /// Merges one organ's distance (dist: positive inside, local units, voxel (i,j,k) centred at O + (i + 0.5, j + 0.5, k + 0.5) s, x fastest; values past the
        /// trusted band are +-1e9) into the combined field as the minimum of the signed distances (negative inside). tr: the organ's transform.
        /// </summary>
        internal static void AddOrgan(string name, float[] dist, int nx, int ny, int nz, Vector3 O, float s, Transform tr, Func<Vector3, bool> skip = null)
        {
            if (Packed == null) return;
            var watch = System.Diagnostics.Stopwatch.StartNew();
            float scale = Mathf.Max(1e-6f, (tr.lossyScale.x + tr.lossyScale.y + tr.lossyScale.z) / 3f);
            float cl = ClampM / scale;
            Matrix4x4 w2l = tr.worldToLocalMatrix;
            Vector3 lo = new Vector3(float.MaxValue, float.MaxValue, float.MaxValue), hi = -lo;
            for (int c = 0; c < 8; c++)
            {
                Vector3 pw = tr.TransformPoint(O + new Vector3((c & 1) != 0 ? nx * s : 0f, (c & 2) != 0 ? ny * s : 0f, (c & 4) != 0 ? nz * s : 0f));
                lo = Vector3.Min(lo, pw); hi = Vector3.Max(hi, pw);
            }
            int i0 = Mathf.Max(0, Mathf.CeilToInt((lo.x - Origin.x) / Cell)), i1 = Mathf.Min(Dims.x - 1, Mathf.FloorToInt((hi.x - Origin.x) / Cell));
            int j0 = Mathf.Max(0, Mathf.CeilToInt((lo.y - Origin.y) / Cell)), j1 = Mathf.Min(Dims.y - 1, Mathf.FloorToInt((hi.y - Origin.y) / Cell));
            int k0 = Mathf.Max(0, Mathf.CeilToInt((lo.z - Origin.z) / Cell)), k1 = Mathf.Min(Dims.z - 1, Mathf.FloorToInt((hi.z - Origin.z) / Cell));
            int nxy = nx * ny; long touched = 0;
            var lIdx = new System.Collections.Generic.List<int>(); var lVal = new System.Collections.Generic.List<short>();
            int clampQ = (int)(ClampM / Unit);
            for (int k = k0; k <= k1; k++) for (int j = j0; j <= j1; j++) for (int i = i0; i <= i1; i++)
            {
                Vector3 pwc = Origin + new Vector3(i, j, k) * Cell;
                if (skip != null && skip(pwc)) continue;      // a part the world draws and simulates (a radius-clipped organ): not in this static solid
                Vector3 pl = w2l.MultiplyPoint3x4(pwc);
                float gx = (pl.x - O.x) / s - 0.5f, gy = (pl.y - O.y) / s - 0.5f, gz = (pl.z - O.z) / s - 0.5f;
                int x0 = Mathf.FloorToInt(gx), y0 = Mathf.FloorToInt(gy), z0 = Mathf.FloorToInt(gz);
                if (x0 < 0 || y0 < 0 || z0 < 0 || x0 + 1 >= nx || y0 + 1 >= ny || z0 + 1 >= nz) continue;
                float fx = gx - x0, fy = gy - y0, fz = gz - z0;
                int b = x0 + nx * y0 + nxy * z0;
                float c000 = Mathf.Clamp(dist[b], -cl, cl), c100 = Mathf.Clamp(dist[b + 1], -cl, cl), c010 = Mathf.Clamp(dist[b + nx], -cl, cl), c110 = Mathf.Clamp(dist[b + nx + 1], -cl, cl);
                float c001 = Mathf.Clamp(dist[b + nxy], -cl, cl), c101 = Mathf.Clamp(dist[b + nxy + 1], -cl, cl), c011 = Mathf.Clamp(dist[b + nxy + nx], -cl, cl), c111 = Mathf.Clamp(dist[b + nxy + nx + 1], -cl, cl);
                float v = Mathf.Lerp(Mathf.Lerp(Mathf.Lerp(c000, c100, fx), Mathf.Lerp(c010, c110, fx), fy), Mathf.Lerp(Mathf.Lerp(c001, c101, fx), Mathf.Lerp(c011, c111, fx), fy), fz);
                int q = Mathf.RoundToInt(-v * scale / Unit);      // negative inside
                long idx = i + (long)Dims.x * (j + (long)Dims.y * k);
                if (q < clampQ) { lIdx.Add((int)idx); lVal.Add((short)Mathf.Clamp(q, -clampQ, clampQ)); }      // the organ's own band, for Follow
                if (q < Get(idx))
                {
                    Set(idx, Mathf.Clamp(q, -(int)(ClampM / Unit), (int)(ClampM / Unit))); touched++;
                    if (i < s_BoxMin.x) s_BoxMin.x = i; if (j < s_BoxMin.y) s_BoxMin.y = j; if (k < s_BoxMin.z) s_BoxMin.z = k;
                    if (i > s_BoxMax.x) s_BoxMax.x = i; if (j > s_BoxMax.y) s_BoxMax.y = j; if (k > s_BoxMax.z) s_BoxMax.z = k;
                }
            }
            if (lIdx.Count > 0)
            {
                var layer = new Layer { Name = name, T = tr, F = tr.GetComponent<MeshFilter>(), RestIdx = lIdx.ToArray(), RestVal = lVal.ToArray() };
                layer.PlacedIdx = layer.RestIdx; layer.PlacedVal = layer.RestVal;
                BoxOf(layer.RestIdx, out Vector3Int bmn, out Vector3Int bmx); layer.RestMin = layer.PlacedMin = bmn; layer.RestMax = layer.PlacedMax = bmx;
                if (layer.F != null && layer.F.sharedMesh != null && layer.F.sharedMesh.isReadable) { layer.Rest = layer.F.sharedMesh.vertices; layer.Merged = layer.Rest; layer.M = layer.F.sharedMesh; layer.Ver = MeshBlend.VersionOf(layer.M); }
                s_Layers.RemoveAll(e => e.T == tr); s_Layers.Add(layer);
            }
            Version++; s_Organs++; s_Ms += watch.Elapsed.TotalMilliseconds;
            Debug.Log("[Surgeo] static-solid: '" + name + "' merged: " + touched + " cells lowered, " + watch.ElapsedMilliseconds + " ms (" + s_Organs + " organs, " + s_Ms.ToString("0") + " ms in all).");
        }

        static void BoxOf(int[] idx, out Vector3Int mn, out Vector3Int mx)
        {
            mn = new Vector3Int(int.MaxValue, int.MaxValue, int.MaxValue); mx = new Vector3Int(-1, -1, -1);
            int dx = Dims.x, dxy = Dims.x * Dims.y;
            foreach (int c in idx)
            {
                int i = c % dx, j = (c / dx) % Dims.y, k = c / dxy;
                if (i < mn.x) mn.x = i; if (j < mn.y) mn.y = j; if (k < mn.z) mn.z = k;
                if (i > mx.x) mx.x = i; if (j > mx.y) mx.y = j; if (k > mx.z) mx.z = k;
            }
        }

        /// <summary>Once a frame: puts back an organ whose drawn mesh has moved more than 1 mm from the pose it was last placed at (one organ checked a frame, at most one re-merged).</summary>
        public static void Follow()
        {
            if (Packed == null || s_Layers.Count == 0) return;
            if (DissectWorld.WorksetOn) { FollowFast(); return; }      // -surgeo-world-workset 1: changed layers first, shorter gaps (StaticSolid.Workset.cs)
            Layer L = s_Layers[s_Rr++ % s_Layers.Count];
            if (L.F == null || L.Rest == null || L.T == null) return;
            Mesh m = L.F.sharedMesh;
            if (m == null || m.vertexCount != L.Rest.Length) return;
            int ver = MeshBlend.VersionOf(m);
            Vector3[] fd = StaticSplatRenderer.FollowLocalOf(L.T, out int fver);      // -surgeo-static-follow-solid: null while off
            if (m == L.M && ver == L.Ver && fver == L.FVer) return;
            if (Time.frameCount - s_LastRemerge < 10) return;      // at most one re-merge in 10 frames, for all organs
            if (Time.frameCount - L.LastFrame < 20) return;      // not marked seen: asked again when its turn comes round
            L.M = m; L.Ver = ver; L.FVer = fver;
            Vector3[] cur = m.vertices;
            if (fd != null && fd.Length == cur.Length) for (int v = 0; v < cur.Length; v++) cur[v] += fd[v];      // the mesh as drawn, follow field included
            float moved = 0f;
            for (int v = 0; v < cur.Length; v++) { float d = (cur[v] - L.Merged[v]).sqrMagnitude; if (d > moved) moved = d; }
            float scale = Mathf.Max(1e-6f, (L.T.lossyScale.x + L.T.lossyScale.y + L.T.lossyScale.z) / 3f);
            moved = Mathf.Sqrt(moved) * scale;
            if (moved < 0.001f) return;
            L.LastFrame = Time.frameCount; s_LastRemerge = Time.frameCount;
            Remerge(L, cur, moved);
        }

        static void Remerge(Layer L, Vector3[] cur, float movedM)
        {
            var watch = System.Diagnostics.Stopwatch.StartNew();
            int dx = Dims.x, dy = Dims.y, dxy = dx * dy;
            // 1. the displacement field of the drawn mesh over the rest pose (shared with the depth check): the vertices' cur - rest in 4 mm blocks keyed by rest position
            var keys = new Vector3[cur.Length]; var vals = new Vector3[cur.Length];
            for (int v = 0; v < cur.Length; v++) { keys[v] = L.T.TransformPoint(L.Rest[v]); vals[v] = L.T.TransformVector(cur[v] - L.Rest[v]); }
            DisplacementField field = DisplacementField.Build(keys, vals, 0.004f);
            // 2. the rest band cells scattered by that field
            var ni = new System.Collections.Generic.List<int>(L.RestIdx.Length); var nv = new System.Collections.Generic.List<short>(L.RestIdx.Length);
            for (int e = 0; e < L.RestIdx.Length; e++)
            {
                int c = L.RestIdx[e];
                int i = c % dx, j = (c / dx) % dy, k = c / dxy;
                Vector3 d = field.Sample(Origin + new Vector3(i, j, k) * Cell) / Cell;
                int ti = Mathf.RoundToInt(i + d.x), tj = Mathf.RoundToInt(j + d.y), tk = Mathf.RoundToInt(k + d.z);
                if (ti < 0 || tj < 0 || tk < 0 || ti >= dx || tj >= dy || tk >= Dims.z) continue;
                ni.Add(ti + dx * (tj + dy * tk)); nv.Add(L.RestVal[e]);
            }
            Vector3Int oldMin = L.PlacedMin, oldMax = L.PlacedMax;
            L.PlacedIdx = ni.ToArray(); L.PlacedVal = nv.ToArray(); L.Merged = cur;
            BoxOf(L.PlacedIdx, out Vector3Int pmn, out Vector3Int pmx); L.PlacedMin = pmn; L.PlacedMax = pmx;
            // 3. the combined field over the old and the new box again: the outside plateau, then the minimum of every layer's placed cells in it
            Vector3Int rmn = Vector3Int.Min(oldMin, pmn), rmx = Vector3Int.Max(oldMax, pmx);
            if (rmx.x < 0) return;
            int clampQ = (int)(ClampM / Unit); long region = 0;
            for (int k = rmn.z; k <= rmx.z; k++) for (int j = rmn.y; j <= rmx.y; j++) for (int i = rmn.x; i <= rmx.x; i++)
            {
                long idx = i + (long)dx * (j + (long)dy * k);
                if (Get(idx) != clampQ) Set(idx, clampQ);
                region++;
            }
            foreach (Layer o in s_Layers)
            {
                if (o.PlacedMax.x < rmn.x || o.PlacedMin.x > rmx.x || o.PlacedMax.y < rmn.y || o.PlacedMin.y > rmx.y || o.PlacedMax.z < rmn.z || o.PlacedMin.z > rmx.z) continue;
                int[] pi = o.PlacedIdx; short[] pv = o.PlacedVal;
                for (int e = 0; e < pi.Length; e++)
                {
                    int c = pi[e];
                    int i = c % dx, j = (c / dx) % dy, k = c / dxy;
                    if (i < rmn.x || i > rmx.x || j < rmn.y || j > rmx.y || k < rmn.z || k > rmx.z) continue;
                    if (pv[e] < Get(c)) Set(c, pv[e]);
                }
            }
            Version++;      // the world uploads the changed cells; no reseed box here (see the note on Layer)
            Debug.Log("[Surgeo] static-solid: re-merged '" + L.Name + "': moved up to " + (movedM * 1e3f).ToString("0.0") + " mm, " + L.PlacedIdx.Length + " band cells placed, " + region + " cells rebuilt, " + watch.ElapsedMilliseconds + " ms.");
        }

        static float At(int i, int j, int k)
        {
            i = Mathf.Clamp(i, 0, Dims.x - 1); j = Mathf.Clamp(j, 0, Dims.y - 1); k = Mathf.Clamp(k, 0, Dims.z - 1);
            return Get(i + (long)Dims.x * (j + (long)Dims.y * k)) * Unit;
        }

        static bool Sample(Vector3 p, out float d)
        {
            d = ClampM;
            Vector3 g = (p - Origin) / Cell;
            if (g.x < 0 || g.y < 0 || g.z < 0 || g.x > Dims.x - 1 || g.y > Dims.y - 1 || g.z > Dims.z - 1) return false;
            int x = Mathf.Min(Dims.x - 2 < 0 ? 0 : Dims.x - 2, Mathf.FloorToInt(g.x)), y = Mathf.Min(Dims.y - 2 < 0 ? 0 : Dims.y - 2, Mathf.FloorToInt(g.y)), z = Mathf.Min(Dims.z - 2 < 0 ? 0 : Dims.z - 2, Mathf.FloorToInt(g.z));
            float fx = g.x - x, fy = g.y - y, fz = g.z - z;
            d = Mathf.Lerp(Mathf.Lerp(Mathf.Lerp(At(x, y, z), At(x + 1, y, z), fx), Mathf.Lerp(At(x, y + 1, z), At(x + 1, y + 1, z), fx), fy),
                           Mathf.Lerp(Mathf.Lerp(At(x, y, z + 1), At(x + 1, y, z + 1), fx), Mathf.Lerp(At(x, y + 1, z + 1), At(x + 1, y + 1, z + 1), fx), fy), fz);
            return true;
        }

        /// <summary>
        /// Signed distance (m, negative inside a static level-set organ, +8 mm at most) of a world point, and the outward normal (the field's gradient;
        /// zero where there is none). False outside the grid or when there is no field (distance 8 mm, normal zero).
        /// </summary>
        public static bool Distance(Vector3 world, out Vector3 normal, out float distance)
        {
            normal = Vector3.zero; distance = ClampM;
            if (Packed == null || !Sample(world, out distance)) return false;
            float e = 0.5f * Cell;
            Sample(world + new Vector3(e, 0, 0), out float xp); Sample(world - new Vector3(e, 0, 0), out float xm);
            Sample(world + new Vector3(0, e, 0), out float yp); Sample(world - new Vector3(0, e, 0), out float ym);
            Sample(world + new Vector3(0, 0, e), out float zp); Sample(world - new Vector3(0, 0, e), out float zm);
            Vector3 g = new Vector3(xp - xm, yp - ym, zp - zm);
            if (g.sqrMagnitude > 1e-12f) normal = g.normalized;
            return true;
        }

        /// <summary>The query the tools and the camera use: signed distance (negative inside); 8 mm when there is no field or the point is outside the grid.</summary>
        public static float Distance(Vector3 world, out Vector3 normal) { Distance(world, out normal, out float d); return d; }
    }

    /// <summary>
    /// A block field of displacements: the mean of the values of the keys that fall in each block (4 mm), empty blocks filled from their neighbours (6 passes), so a
    /// query is one array read. Built from the keys' world positions; Sample clamps to the box. Shared by StaticSolid.Remerge (keys: rest positions, values: cur - rest)
    /// and the depth check (keys: current positions, values: rest - cur).
    /// </summary>
    internal sealed partial class DisplacementField
    {
        Vector3 _min; float _b; int _bx, _by, _bz; Vector3[] _d;

        public static DisplacementField Build(Vector3[] keys, Vector3[] vals, float block)
        {
            var f = new DisplacementField();
            Vector3 lo = new Vector3(float.MaxValue, float.MaxValue, float.MaxValue), hi = -lo;
            foreach (Vector3 k in keys) { lo = Vector3.Min(lo, k); hi = Vector3.Max(hi, k); }
            float b = block;
            while (true)
            {
                f._bx = Mathf.CeilToInt((hi.x - lo.x) / b) + 5; f._by = Mathf.CeilToInt((hi.y - lo.y) / b) + 5; f._bz = Mathf.CeilToInt((hi.z - lo.z) / b) + 5;
                if ((long)f._bx * f._by * f._bz <= 2_000_000L) break;
                b *= 1.5f;
            }
            f._b = b; f._min = lo - Vector3.one * (2f * b);
            int n = f._bx * f._by * f._bz;
            var sum = new Vector3[n]; var cnt = new int[n];
            for (int v = 0; v < keys.Length; v++)
            {
                int bi = f.Index(keys[v]); sum[bi] += vals[v]; cnt[bi]++;
            }
            var d = new Vector3[n]; var have = new bool[n];
            for (int i = 0; i < n; i++) if (cnt[i] > 0) { d[i] = sum[i] / cnt[i]; have[i] = true; }
            int bx = f._bx, by = f._by, bz = f._bz;
            for (int pass = 0; pass < 6; pass++)
            {
                var nd = (Vector3[])d.Clone(); var nh = (bool[])have.Clone();
                for (int z = 0; z < bz; z++) for (int y = 0; y < by; y++) for (int x = 0; x < bx; x++)
                {
                    int i = x + bx * (y + by * z);
                    if (have[i]) continue;
                    Vector3 a = Vector3.zero; int c = 0;
                    for (int ez = -1; ez <= 1; ez++) for (int ey = -1; ey <= 1; ey++) for (int ex = -1; ex <= 1; ex++)
                    {
                        int xx = x + ex, yy = y + ey, zz = z + ez;
                        if (xx < 0 || yy < 0 || zz < 0 || xx >= bx || yy >= by || zz >= bz) continue;
                        int i2 = xx + bx * (yy + by * zz);
                        if (have[i2]) { a += d[i2]; c++; }
                    }
                    if (c > 0) { nd[i] = a / c; nh[i] = true; }
                }
                d = nd; have = nh;
            }
            if (FillAll) FillRest(d, have, bx, by, bz);      // -surgeo-depth-field-fill 1 (DisplacementField.FillAll.cs); off: blocks past 6 are left at 0
            f._d = d;
            return f;
        }

        int Index(Vector3 p)
        {
            int x = Mathf.Clamp(Mathf.FloorToInt((p.x - _min.x) / _b), 0, _bx - 1), y = Mathf.Clamp(Mathf.FloorToInt((p.y - _min.y) / _b), 0, _by - 1), z = Mathf.Clamp(Mathf.FloorToInt((p.z - _min.z) / _b), 0, _bz - 1);
            return x + _bx * (y + _by * z);
        }

        public Vector3 Sample(Vector3 p) => _d[Index(p)];
    }
}
