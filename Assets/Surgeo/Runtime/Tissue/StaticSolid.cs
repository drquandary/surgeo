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
    public static class StaticSolid
    {
        public const float ClampM = 0.008f;
        const float Unit = 1e-5f;
        public static uint[] Packed { get; private set; }
        public static Vector3 Origin { get; private set; }
        public static float Cell { get; private set; }
        public static Vector3Int Dims { get; private set; }
        public static int Version { get; private set; }
        public static bool Active => Packed != null;
        static long s_DirtyMin = long.MaxValue, s_DirtyMax = -1;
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

        /// <summary>The cells (uint pairs) changed since the last call, as [first, count); false when nothing changed.</summary>
        public static bool TakeDirty(out int first, out int count)
        {
            first = count = 0;
            if (s_DirtyMax < 0) return false;
            first = (int)(s_DirtyMin >> 1); count = (int)(s_DirtyMax >> 1) - first + 1;
            s_DirtyMin = long.MaxValue; s_DirtyMax = -1;
            return true;
        }

        static int Get(long idx) { uint w = Packed[idx >> 1]; int v = (int)((idx & 1) != 0 ? (w >> 16) : (w & 0xFFFF)); return (v << 16) >> 16; }
        static void Set(long idx, int v)
        {
            uint u = (uint)(v & 0xFFFF); long k = idx >> 1; uint w = Packed[k];
            Packed[k] = (idx & 1) != 0 ? (w & 0x0000FFFFu) | (u << 16) : (w & 0xFFFF0000u) | u;
            if (idx < s_DirtyMin) s_DirtyMin = idx;
            if (idx > s_DirtyMax) s_DirtyMax = idx;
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
            s_DirtyMin = 0; s_DirtyMax = cells - 1;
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
                if (q < Get(idx))
                {
                    Set(idx, Mathf.Clamp(q, -(int)(ClampM / Unit), (int)(ClampM / Unit))); touched++;
                    if (i < s_BoxMin.x) s_BoxMin.x = i; if (j < s_BoxMin.y) s_BoxMin.y = j; if (k < s_BoxMin.z) s_BoxMin.z = k;
                    if (i > s_BoxMax.x) s_BoxMax.x = i; if (j > s_BoxMax.y) s_BoxMax.y = j; if (k > s_BoxMax.z) s_BoxMax.z = k;
                }
            }
            Version++; s_Organs++; s_Ms += watch.Elapsed.TotalMilliseconds;
            Debug.Log("[Surgeo] static-solid: '" + name + "' merged: " + touched + " cells lowered, " + watch.ElapsedMilliseconds + " ms (" + s_Organs + " organs, " + s_Ms.ToString("0") + " ms in all).");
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
}
