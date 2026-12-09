using System;
using System.Collections.Generic;
using UnityEngine;

namespace Surgeo.Runtime
{
    /// <summary>
    /// Two default-off switches against the white specks on the organs' splat surfaces (HOLES_REVIEW.md section 3: the wet highlights break into
    /// specks over the per-splat normals, which come from the central difference of a voxel-scale distance). No shader is changed.
    ///
    /// -surgeo-levelset-normal-smooth R (voxels, 1 to 3; default 0: off). DEVIATION D-NS from the paper's central-difference normal
    /// (image_redist_3d_cs.glsl:36-60): the level-set splat's normal is the gradient of a weighted least-squares plane through the distance over the
    /// (2R+1)^3 voxels round it (Gaussian weights, sigma 0.6 R + 0.15 voxels), for the world's organs (DissectWorld.LevelSet.cs) and the static ones
    /// (StaticSplatRenderer.LevelSet.cs). A neighbour that does not fit the central-difference plane within half a voxel plus half its offset (past
    /// a fold of the distance: the middle of a thin duct, a crease) or lies outside the trusted band is left out, so a thin tube keeps its two sides.
    /// The distance, the band and the splats kept are unchanged: only the direction of each kept splat's normal.
    ///
    /// -surgeo-splat-shine F (0.2 to 1; default off): the world's and the static organs' splat materials with a wet film (_SurgeoWet.x > 0) are
    /// copied at run time (same name, same keywords) with the film's smoothness (_SurgeoWet.y), its ripple relief (_SurgeoWet.w) and the base
    /// smoothness remap ends times F, and HDRP's geometric specular AA (already on in those materials) widened to at least 0.25 variance / 0.45 threshold.
    /// The baked assets are not changed. Tools and other materials without a wet film are left as they are.
    /// </summary>
    public static class SplatSurface
    {
        public static readonly int NormalSmoothR = ReadR();
        static readonly float s_Shine = ReadShine();

        static int ReadR()
        {
            string v = SurgeoCommandLine.RawValue("-surgeo-levelset-normal-smooth");
            if (string.IsNullOrEmpty(v) || !int.TryParse(v, System.Globalization.NumberStyles.Integer, System.Globalization.CultureInfo.InvariantCulture, out int r) || r <= 0) return 0;
            return Mathf.Clamp(r, 1, 3);
        }

        static float ReadShine()
        {
            string v = SurgeoCommandLine.RawValue("-surgeo-splat-shine");
            if (string.IsNullOrEmpty(v) || !float.TryParse(v, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out float f) || !(f > 0f) || f >= 1f) return 0f;
            return Mathf.Clamp(f, 0.2f, 1f);
        }

        // ------------------------------------------------------------------ normals

        static int[] s_Off;      // offsets packed (dx, dy, dz) triples
        static float[] s_W;
        static bool s_NormalLogged;
        // per side (0 world, 1 static): normals done, sum of the turn (degrees), samples left out
        static readonly long[] s_Count = new long[2], s_Dropped = new long[2];
        static readonly double[] s_Turn = new double[2];

        static void Prepare()
        {
            if (s_Off != null) return;
            int r = NormalSmoothR;
            float sig = 0.6f * r + 0.15f;
            var off = new List<int>(); var w = new List<float>();
            for (int dz = -r; dz <= r; dz++) for (int dy = -r; dy <= r; dy++) for (int dx = -r; dx <= r; dx++)
            {
                if (dx == 0 && dy == 0 && dz == 0) continue;
                off.Add(dx); off.Add(dy); off.Add(dz);
                w.Add(Mathf.Exp(-(dx * dx + dy * dy + dz * dz) / (2f * sig * sig)));
            }
            s_W = w.ToArray(); s_Off = off.ToArray();
            if (!s_NormalLogged)
            {
                s_NormalLogged = true;
                Debug.Log("[Surgeo] levelset-normal-smooth: on (-surgeo-levelset-normal-smooth " + r + "): level-set splat normals from a least-squares plane over " + s_W.Length + " neighbours (Gaussian sigma " + sig.ToString("0.00") + " voxels), not the central difference; folds and out-of-band voxels left out.");
            }
        }

        /// <summary>
        /// The smoothed gradient at voxel (i, j, k) of dist (metres, positive inside; |d| over 1e8 = outside the trusted band), in the central difference's
        /// units (twice the voxel size times the gradient), so callers use it as they used g0. g0 is the central difference; s the voxel size (metres).
        /// </summary>
        public static Vector3 SmoothGrad(float[] dist, int nx, int ny, int nz, int i, int j, int k, Vector3 g0, float s, bool world)
        {
            Prepare();
            int nxy = nx * ny;
            float d0 = dist[i + nx * j + nxy * k];
            Vector3 gv = 0.5f * g0;      // per voxel step
            float sx = 0f, sy = 0f, sz = 0f, wx = 0f, wy = 0f, wz = 0f;
            int dropped = 0;
            for (int q = 0, o = 0; q < s_W.Length; q++, o += 3)
            {
                int dx = s_Off[o], dy = s_Off[o + 1], dz = s_Off[o + 2];
                int ii = Mathf.Clamp(i + dx, 0, nx - 1), jj = Mathf.Clamp(j + dy, 0, ny - 1), kk = Mathf.Clamp(k + dz, 0, nz - 1);
                float d = dist[ii + nx * jj + nxy * kk];
                if (d > 1e8f || d < -1e8f) { dropped++; continue; }
                float dd = d - d0;
                float pred = gv.x * dx + gv.y * dy + gv.z * dz;
                float len = Mathf.Sqrt(dx * dx + dy * dy + dz * dz);
                if (Mathf.Abs(dd - pred) > s * (0.5f + 0.5f * len)) { dropped++; continue; }
                float w = s_W[q];
                // the least-squares plane over a symmetric stencil: each axis apart (sum w o_a dd / sum w o_a^2)
                sx += w * dx * dd; wx += w * dx * dx;
                sy += w * dy * dd; wy += w * dy * dy;
                sz += w * dz * dd; wz += w * dz * dz;
            }
            if (wx <= 0f || wy <= 0f || wz <= 0f) return g0;
            Vector3 g = 2f * new Vector3(sx / wx, sy / wy, sz / wz);
            if (!(g.sqrMagnitude > 1e-30f)) return g0;
            int side = world ? 0 : 1;
            s_Count[side]++; s_Dropped[side] += dropped;
            float m0 = g0.magnitude;
            if (m0 > 1e-20f) s_Turn[side] += Vector3.Angle(g0, g);
            return g;
        }

        /// <summary>A short text of the normal smoothing so far (world or static), for the bake's log line; resets the static side's figures.</summary>
        public static string NormalText(bool world)
        {
            int side = world ? 0 : 1;
            long n = s_Count[side];
            string t = "; normals smoothed (-surgeo-levelset-normal-smooth " + NormalSmoothR + "): " + n + (n > 0 ? ", mean turn from the central difference " + (s_Turn[side] / n).ToString("0.0") + " degrees, " + (s_Dropped[side] / (double)n).ToString("0.0") + " of " + (s_W != null ? s_W.Length : 0) + " neighbours left out on average" : "");
            if (!world) { s_Count[1] = 0; s_Dropped[1] = 0; s_Turn[1] = 0; }
            return t;
        }

        /// <summary>The static organ's figures as their own line (StaticSplatRenderer.LevelSet.cs, after its kept voxels); nothing when off.</summary>
        public static void LogStatic(string organ)
        {
            if (NormalSmoothR <= 0) return;
            Debug.Log("[Surgeo] levelset-normal-smooth: static '" + organ + "'" + NormalText(false) + ".");
        }

        // ------------------------------------------------------------------ materials

        static readonly Dictionary<Material, Material> s_Dull = new Dictionary<Material, Material>();
        static bool s_ShineLogged;

        /// <summary>-surgeo-splat-shine F: the wet splat materials in mats replaced by their duller copies (one copy per material); nothing when off.</summary>
        public static void Dull(Material[] mats, string who)
        {
            if (s_Shine <= 0f || mats == null) return;
            int swapped = 0;
            for (int i = 0; i < mats.Length; i++)
            {
                Material src = mats[i];
                if (src == null || !src.HasProperty("_SurgeoWet") || !(src.GetVector("_SurgeoWet").x > 0f)) continue;
                if (!s_Dull.TryGetValue(src, out Material m))
                {
                    m = new Material(src) { name = src.name };      // the same name: the census tells splat materials by it ("_Splat")
                    Vector4 wet = src.GetVector("_SurgeoWet");
                    var before = new System.Text.StringBuilder();
                    before.Append("wet film smoothness ").Append(wet.y.ToString("0.00")).Append(" -> ").Append((wet.y * s_Shine).ToString("0.00"));
                    wet.y *= s_Shine; wet.w *= s_Shine;
                    m.SetVector("_SurgeoWet", wet);
                    if (m.HasProperty("_SmoothnessRemapMin") && m.HasProperty("_SmoothnessRemapMax"))
                    {
                        float a = m.GetFloat("_SmoothnessRemapMin"), b = m.GetFloat("_SmoothnessRemapMax");
                        m.SetFloat("_SmoothnessRemapMin", a * s_Shine); m.SetFloat("_SmoothnessRemapMax", b * s_Shine);
                        before.Append(", base ").Append(a.ToString("0.00")).Append('-').Append(b.ToString("0.00")).Append(" -> ").Append((a * s_Shine).ToString("0.00")).Append('-').Append((b * s_Shine).ToString("0.00"));
                    }
                    if (m.HasProperty("_Smoothness")) m.SetFloat("_Smoothness", m.GetFloat("_Smoothness") * s_Shine);
                    bool aa = m.IsKeywordEnabled("_ENABLE_GEOMETRIC_SPECULAR_AA");
                    if (aa && m.HasProperty("_SpecularAAScreenSpaceVariance")) m.SetFloat("_SpecularAAScreenSpaceVariance", Mathf.Max(m.GetFloat("_SpecularAAScreenSpaceVariance"), 0.25f));
                    if (aa && m.HasProperty("_SpecularAAThreshold")) m.SetFloat("_SpecularAAThreshold", Mathf.Max(m.GetFloat("_SpecularAAThreshold"), 0.45f));
                    before.Append(aa ? ", specular AA widened" : ", specular AA off in this material (left)");
                    s_Dull[src] = m;
                    if (!s_ShineLogged) { s_ShineLogged = true; Debug.Log("[Surgeo] splat-shine: on (-surgeo-splat-shine " + s_Shine.ToString("0.00") + "): the organs' wet splat materials copied duller at run time (assets unchanged)."); }
                    Debug.Log("[Surgeo] splat-shine: '" + src.name + "' (first used by '" + who + "'): " + before + ".");
                }
                mats[i] = m; swapped++;
            }
        }
    }
}
