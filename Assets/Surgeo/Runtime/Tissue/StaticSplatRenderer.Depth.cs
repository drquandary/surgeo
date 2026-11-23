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
            // taken back to the rest pose by the displacement of the nearest vertex (cur - rest), so the depth is of the surface that is drawn
            public MeshFilter F; public Vector3[] Rest, Cur; public Mesh CurMesh; public int CurVer = int.MinValue; public long Corrected;
        }

        /// <summary>The point in the grid's own (rest pose) space that matches a world point of the drawn, possibly displaced, surface.</summary>
        static Vector3 DepthLocal(DepthGrid g, Vector3 world)
        {
            Vector3 lp = g.T.InverseTransformPoint(world);
            if (g.F == null || g.Rest == null) return lp;
            Mesh m = g.F.sharedMesh;
            if (m == null || m.vertexCount != g.Rest.Length) return lp;
            int ver = MeshBlend.VersionOf(m);
            if (m != g.CurMesh || ver != g.CurVer || g.Cur == null) { g.Cur = m.vertices; g.CurMesh = m; g.CurVer = ver; }
            float best = float.MaxValue; int bi = -1;
            Vector3[] cur = g.Cur;
            for (int i = 0; i < cur.Length; i++) { float d = (cur[i] - lp).sqrMagnitude; if (d < best) { best = d; bi = i; } }
            if (bi < 0) return lp;
            Vector3 disp = cur[bi] - g.Rest[bi];
            if (disp.sqrMagnitude > 1e-12f) g.Corrected++;
            return lp - disp;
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
            if (_filter != null && _filter.sharedMesh != null) { g.F = _filter; g.Rest = _filter.sharedMesh.vertices; }      // the rest pose the grid was baked from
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
                if (g.T == null || (exclude != null && exclude.Contains(g.Name)) || DepthSkip(g, world)) continue;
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
                if (g.T == null || into.Contains(g.Name) || DepthSkip(g, world)) continue;
                Vector3 u = (DepthLocal(g, world) - g.Origin) / g.Cell;
                int i = Mathf.FloorToInt(u.x), j = Mathf.FloorToInt(u.y), k = Mathf.FloorToInt(u.z);
                if (i < 0 || j < 0 || k < 0 || i >= g.Nx || j >= g.Ny || k >= g.Nz) continue;
                if (g.D[i + g.Nx * j + g.Nx * g.Ny * k] * DepthUnit > -margin) into.Add(g.Name);
            }
        }

        public static int StaticDepthOrgans => s_Depth.Count;
    }
}
