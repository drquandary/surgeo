using System.Collections.Generic;
using UnityEngine;

namespace Surgeo.Runtime
{
    /// <summary>
    /// For the tool checks (-surgeo-selfcheck-tools 1, DissectWorld.ToolChecks.cs). Two readings of the static organs' kept depth grids
    /// (StaticSplatRenderer.Depth.cs), both sampled trilinearly between the 2 mm cells (the old reading took the nearest cell, up to
    /// 1.7 mm off near a surface):
    ///   * AS BUILT (StaticDepthAsBuiltAlong): the organ where it is without the instruments' dents. Check (e) reads the DRAWN surface
    ///     (DepthLocal: the query point is taken back through the mesh's displacement, OrganGive's dent included), so an instrument
    ///     reads clear of the very dent it makes: in run I5 every (e) line read 0.00 mm. Here the point is taken back through the
    ///     displacement of OrganGive.BuiltMesh (the mesh as built, or as a blend left it: the gas, the tilt), not of the dented copy.
    ///     A static organ cannot give way (it is not simulated); a dent is drawing only.
    ///   * DRAWN (StaticFirstAlong): the first point of a segment inside a drawn static surface (for the action-in-view test: what the
    ///     camera sees).
    /// The parts of organs the world took as particles are skipped (DepthSkip), as check (e) does: those are the particles' to judge.
    /// Test-only readings; nothing here is written.
    /// </summary>
    public sealed partial class StaticSplatRenderer
    {
        sealed class BuiltMap { public DisplacementField Field; public Mesh Mesh; public int Ver = int.MinValue, Frame = -1000; }
        static readonly Dictionary<DepthGrid, BuiltMap> s_BuiltMaps = new Dictionary<DepthGrid, BuiltMap>();
        static readonly List<DepthGrid> s_TcNear = new List<DepthGrid>();
        static readonly List<DisplacementField> s_TcNearField = new List<DisplacementField>();
        static readonly List<Matrix4x4> s_TcNearInv = new List<Matrix4x4>();
        static readonly List<Bounds> s_TcBounds = new List<Bounds>();      // each kept grid's organ bounds (+40 mm), read once a frame
        static int s_TcBoundsFrame = -1;

        /// <summary>The displacement that takes a world point of the organ as built (no dent) back to the grid's bake pose; null when none is needed.</summary>
        static DisplacementField BuiltField(DepthGrid g)
        {
            if (g.F == null || g.Rest == null) return null;
            OrganGive give = LapInstrument.Give;
            Mesh m = give != null ? give.BuiltMesh(g.F) : g.F.sharedMesh;
            if (m == null || !m.isReadable || m.vertexCount != g.Rest.Length) return null;
            int ver = MeshBlend.VersionOf(m);
            if (m == g.BakeMesh && ver == g.BakeVer) return null;      // as baked: no work
            if (!s_BuiltMaps.TryGetValue(g, out BuiltMap b)) s_BuiltMaps[g] = b = new BuiltMap();
            if (b.Field == null || ((m != b.Mesh || ver != b.Ver) && Time.frameCount - b.Frame >= 10))
            {
                Vector3[] cur = m.vertices;
                var keys = new Vector3[cur.Length]; var vals = new Vector3[cur.Length];
                for (int v = 0; v < cur.Length; v++) { keys[v] = g.T.TransformPoint(cur[v]); vals[v] = g.T.TransformPoint(g.Rest[v]) - keys[v]; }
                b.Field = DisplacementField.Build(keys, vals, 0.004f); b.Mesh = m; b.Ver = ver; b.Frame = Time.frameCount;
            }
            return b.Field;
        }

        /// <summary>The grid's depth (m, positive inside) at a point of its own space, trilinear between the cell centres; false outside the grid.</summary>
        static bool GridTrilinear(DepthGrid g, Vector3 lp, out float depth)
        {
            depth = 0f;
            float ux = (lp.x - g.Origin.x) / g.Cell - 0.5f, uy = (lp.y - g.Origin.y) / g.Cell - 0.5f, uz = (lp.z - g.Origin.z) / g.Cell - 0.5f;
            if (ux < -0.5f || uy < -0.5f || uz < -0.5f || ux > g.Nx - 0.5f || uy > g.Ny - 0.5f || uz > g.Nz - 0.5f) return false;
            int i0 = Mathf.Clamp(Mathf.FloorToInt(ux), 0, g.Nx - 1), j0 = Mathf.Clamp(Mathf.FloorToInt(uy), 0, g.Ny - 1), k0 = Mathf.Clamp(Mathf.FloorToInt(uz), 0, g.Nz - 1);
            int i1 = Mathf.Min(i0 + 1, g.Nx - 1), j1 = Mathf.Min(j0 + 1, g.Ny - 1), k1 = Mathf.Min(k0 + 1, g.Nz - 1);
            float fx = Mathf.Clamp01(ux - i0), fy = Mathf.Clamp01(uy - j0), fz = Mathf.Clamp01(uz - k0);
            int sx = g.Nx, sxy = g.Nx * g.Ny;
            float c000 = g.D[i0 + sx * j0 + sxy * k0], c100 = g.D[i1 + sx * j0 + sxy * k0], c010 = g.D[i0 + sx * j1 + sxy * k0], c110 = g.D[i1 + sx * j1 + sxy * k0];
            float c001 = g.D[i0 + sx * j0 + sxy * k1], c101 = g.D[i1 + sx * j0 + sxy * k1], c011 = g.D[i0 + sx * j1 + sxy * k1], c111 = g.D[i1 + sx * j1 + sxy * k1];
            float c00 = c000 + (c100 - c000) * fx, c10 = c010 + (c110 - c010) * fx, c01 = c001 + (c101 - c001) * fx, c11 = c011 + (c111 - c011) * fx;
            float c0 = c00 + (c10 - c00) * fy, c1 = c01 + (c11 - c01) * fy;
            depth = (c0 + (c1 - c0) * fz) * DepthUnit;
            return true;
        }

        /// <summary>The grids whose organ's bounds (+40 mm, as DepthNear) meet the segment's box grown by margin, less those excluded.</summary>
        static void TcGatherNear(Vector3 a, Vector3 b, float margin, HashSet<string> exclude)
        {
            s_TcNear.Clear();
            if (s_TcBoundsFrame != Time.frameCount || s_TcBounds.Count != s_Depth.Count)
            {
                s_TcBoundsFrame = Time.frameCount; s_TcBounds.Clear();
                foreach (DepthGrid g in s_Depth)
                {
                    Bounds gb = g.R != null ? g.R.bounds : new Bounds(Vector3.zero, Vector3.one * 1e6f);
                    gb.Expand(0.04f); s_TcBounds.Add(gb);
                }
            }
            Bounds seg = new Bounds(a, Vector3.zero); seg.Encapsulate(b); seg.Expand(2f * margin);
            for (int i = 0; i < s_Depth.Count; i++)
            {
                DepthGrid g = s_Depth[i];
                if (g.T == null || (exclude != null && exclude.Contains(g.Name)) || !s_TcBounds[i].Intersects(seg)) continue;
                s_TcNear.Add(g);
            }
        }

        /// <summary>
        /// The deepest (m, positive inside) a point of the segment a-b (every step m) lies in a static organ AS BUILT (no dent), which organ
        /// and where; negative infinity and null when no kept grid is near. The organs in exclude (a tool's own port's) are left out.
        /// </summary>
        public static float StaticDepthAsBuiltAlong(Vector3 a, Vector3 b, float step, float margin, HashSet<string> exclude, out string organ, out Vector3 at)
        {
            organ = null; at = a;
            float best = float.NegativeInfinity;
            TcGatherNear(a, b, margin, exclude);
            if (s_TcNear.Count == 0) return best;
            s_TcNearField.Clear(); s_TcNearInv.Clear();
            foreach (DepthGrid g in s_TcNear) { s_TcNearField.Add(BuiltField(g)); s_TcNearInv.Add(g.T.worldToLocalMatrix); }
            float len = (b - a).magnitude;
            int n = Mathf.Max(1, Mathf.CeilToInt(len / Mathf.Max(1e-4f, step)));
            for (int i = 0; i <= n; i++)
            {
                Vector3 p = Vector3.Lerp(a, b, i / (float)n);
                for (int gi = 0; gi < s_TcNear.Count; gi++)
                {
                    DepthGrid g = s_TcNear[gi];
                    if (DepthSkip(g, p)) continue;
                    DisplacementField f = s_TcNearField[gi];
                    Vector3 lp = s_TcNearInv[gi].MultiplyPoint3x4(f != null ? p + f.Sample(p) : p);
                    if (!GridTrilinear(g, lp, out float d)) continue;
                    if (d > best) { best = d; organ = g.Name; at = p; }
                }
            }
            return best;
        }

        /// <summary>
        /// The first point from a toward b (every step m) inside a DRAWN static surface by more than minDepth (m): the organ and the point.
        /// False when none. Organs in exclude are left out.
        /// </summary>
        public static bool StaticFirstAlong(Vector3 a, Vector3 b, float step, float minDepth, HashSet<string> exclude, out string organ, out Vector3 at)
        {
            organ = null; at = b;
            TcGatherNear(a, b, step, exclude);
            if (s_TcNear.Count == 0) return false;
            float len = (b - a).magnitude;
            int n = Mathf.Max(1, Mathf.CeilToInt(len / Mathf.Max(1e-4f, step)));
            for (int i = 0; i <= n; i++)
            {
                Vector3 p = Vector3.Lerp(a, b, i / (float)n);
                foreach (DepthGrid g in s_TcNear)
                {
                    if (DepthSkip(g, p)) continue;
                    if (!GridTrilinear(g, DepthLocal(g, p), out float d) || d <= minDepth) continue;
                    organ = g.Name; at = p;
                    return true;
                }
            }
            return false;
        }
    }
}
