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
    /// has been pushed since (OrganGive) its depth is of the place it was baked at. The lining (Inward) is not kept: the instruments'
    /// shafts go through it at their ports.
    /// </summary>
    public sealed partial class StaticSplatRenderer
    {
        sealed class DepthGrid
        {
            public string Name; public Transform T; public Vector3 Origin; public float Cell; public int Nx, Ny, Nz; public sbyte[] D;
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
                if (g.T == null || (exclude != null && exclude.Contains(g.Name))) continue;
                Vector3 lp = g.T.InverseTransformPoint(world);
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
                if (g.T == null || into.Contains(g.Name)) continue;
                Vector3 u = (g.T.InverseTransformPoint(world) - g.Origin) / g.Cell;
                int i = Mathf.FloorToInt(u.x), j = Mathf.FloorToInt(u.y), k = Mathf.FloorToInt(u.z);
                if (i < 0 || j < 0 || k < 0 || i >= g.Nx || j >= g.Ny || k >= g.Nz) continue;
                if (g.D[i + g.Nx * j + g.Nx * g.Ny * k] * DepthUnit > -margin) into.Add(g.Name);
            }
        }

        public static int StaticDepthOrgans => s_Depth.Count;
    }
}
