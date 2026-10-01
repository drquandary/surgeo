using System;
using System.Collections.Generic;

namespace Surgeo.Core.Deformable
{
    /// <summary>
    /// Builds <see cref="SoftBodyAssetData.CollisionProxyTriangles"/>: a coarse subset of the simulation surface
    /// triangles (over particle indices) used only for broad phase work such as blade sweeps and coarse overlap
    /// tests. Exact collision response works on particles, so the proxy may have gaps between its triangles; what
    /// matters is that it is cheap and covers the whole extent of the surface.
    ///
    /// Version 1 selects one triangle per cell of a uniform grid over triangle centroids (cell edge about
    /// sqrt(area / target)) plus the triangles touching the six extreme vertices so the proxy bounds equal the
    /// surface bounds. When the target is 0 or not smaller than the surface, the proxy is a copy of the surface.
    /// </summary>
    public static class CollisionProxyGenerator
    {
        private const string Stage = "collisionProxy";

        public static void Generate(SoftBodyAssetData asset, BuildSettings settings, BuildReport report)
        {
            if (asset == null) throw new ArgumentNullException(nameof(asset));
            settings ??= new BuildSettings();
            report ??= new BuildReport();
            int[] tris = asset.SurfaceTriangles ?? Array.Empty<int>();
            int triCount = tris.Length / 3;
            int target = settings.CollisionProxyTriangles;
            if (triCount == 0)
            {
                asset.CollisionProxyTriangles = Array.Empty<int>();
                report.CollisionProxyTriangles = 0;
                return;
            }
            if (target <= 0 || target >= triCount)
            {
                asset.CollisionProxyTriangles = (int[])tris.Clone();
                report.CollisionProxyTriangles = triCount;
                report.Info(Stage, "Collision proxy uses the full simulation surface (" + triCount + " triangles).");
                return;
            }

            Vec3[] pos = asset.RestPositions;
            var centroids = new Vec3[triCount];
            var bounds = Bounds3.Empty;
            double area = 0.0;
            for (int t = 0; t < triCount; t++)
            {
                Vec3 a = pos[tris[t * 3]], b = pos[tris[t * 3 + 1]], c = pos[tris[t * 3 + 2]];
                centroids[t] = (a + b + c) * (1f / 3f);
                area += MathUtil.TriangleArea(a, b, c);
                bounds.Encapsulate(a); bounds.Encapsulate(b); bounds.Encapsulate(c);
            }
            // A surface crossing a 3D grid touches about 1.5 cells per cell area, so the cell is widened to land near the target.
            float cell = MathF.Max(1e-6f, MathF.Sqrt((float)area / target) * 1.25f);
            List<int> selected = null;
            for (int attempt = 0; attempt < 6; attempt++)
            {
                selected = SelectOnePerCell(centroids, bounds, cell);
                if (selected.Count <= target * 1.5f) break;
                cell *= 1.25f;
            }

            // Guarantee full extent coverage: the triangles that own the extreme vertices along every axis.
            var chosen = new HashSet<int>(selected);
            var extreme = new int[6];
            for (int k = 0; k < 6; k++) extreme[k] = -1;
            var extremeValue = new float[6];
            for (int t = 0; t < triCount; t++)
            {
                for (int j = 0; j < 3; j++)
                {
                    Vec3 p = pos[tris[t * 3 + j]];
                    for (int axis = 0; axis < 3; axis++)
                    {
                        float v = p[axis];
                        if (extreme[axis * 2] < 0 || v < extremeValue[axis * 2]) { extreme[axis * 2] = t; extremeValue[axis * 2] = v; }
                        if (extreme[axis * 2 + 1] < 0 || v > extremeValue[axis * 2 + 1]) { extreme[axis * 2 + 1] = t; extremeValue[axis * 2 + 1] = v; }
                    }
                }
            }
            for (int k = 0; k < 6; k++) if (extreme[k] >= 0 && chosen.Add(extreme[k])) selected.Add(extreme[k]);
            selected.Sort();

            var proxy = new int[selected.Count * 3];
            for (int i = 0; i < selected.Count; i++)
            {
                int t = selected[i] * 3;
                proxy[i * 3] = tris[t]; proxy[i * 3 + 1] = tris[t + 1]; proxy[i * 3 + 2] = tris[t + 2];
            }
            asset.CollisionProxyTriangles = proxy;
            report.CollisionProxyTriangles = selected.Count;
            report.Info(Stage, "Collision proxy: " + selected.Count + " of " + triCount + " surface triangles (target " + target + ", cell " + cell.ToString("0.####") + ").");
        }

        private static List<int> SelectOnePerCell(Vec3[] centroids, Bounds3 bounds, float cell)
        {
            var firstInCell = new Dictionary<Vec3i, int>();
            float inv = 1f / cell;
            for (int t = 0; t < centroids.Length; t++)
            {
                Vec3 d = (centroids[t] - bounds.Min) * inv;
                var key = new Vec3i(MathUtil.FloorToInt(d.x), MathUtil.FloorToInt(d.y), MathUtil.FloorToInt(d.z));
                if (!firstInCell.ContainsKey(key)) firstInCell[key] = t;
            }
            var result = new List<int>(firstInCell.Count);
            foreach (var kv in firstInCell) result.Add(kv.Value);
            return result;
        }
    }
}
