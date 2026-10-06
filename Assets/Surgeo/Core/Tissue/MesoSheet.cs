using System;
using System.Collections.Generic;
using Surgeo.Core.Geometry;

namespace Surgeo.Core.Tissue
{
    /// <summary>
    /// A mesentery-like fold (a mesoappendix, a mesentery, a ligament) as an open sheet between a tube organ and the root
    /// it hangs from: along the organ's centre line (samples line, radii), from the organ's surface on the side Up
    /// (the free edge, t = 0, where the fold meets the organ) out to the root (t = 1) at Height(s) beyond it, s being 0 at
    /// the first line point and 1 at the last. A grid of along by across quads, triangles facing Normal side (the cross
    /// of the line direction and Up, so the sheet's front faces that way). The parameters (s, t) of every vertex come
    /// with it, so a caller can find the root row, the free edge and the ends.
    /// </summary>
    public static class MesoSheet
    {
        public sealed class Result
        {
            public MeshData Mesh;
            /// <summary>Per vertex: s (0 first line point, 1 last) and t (0 the organ's edge, 1 the root).</summary>
            public Vec2[] Params;
        }

        /// <summary>
        /// Builds the sheet. edgeInset (0..1) puts the free edge that share of the radius inside the organ's surface (the
        /// fold reaches into the organ wall); bend (m) curves the sheet towards back over its height (back * bend * t^2).
        /// </summary>
        public static Result Build(Vec3[] line, float[] radii, Vec3 up, Func<float, float> height, int along, int across, float edgeInset = 0.1f, Vec3 back = default, float bend = 0f, string name = "meso")
        {
            if (line == null || line.Length < 2) throw new ArgumentException("the line needs two points");
            along = Math.Max(2, along);
            across = Math.Max(1, across);
            // Arc length of the line.
            var cum = new float[line.Length];
            for (int i = 1; i < line.Length; i++) cum[i] = cum[i - 1] + Vec3.Distance(line[i - 1], line[i]);
            float total = Math.Max(1e-6f, cum[line.Length - 1]);
            Vec3 At(float s, out Vec3 dir, out float r)
            {
                float d = s * total;
                int i = 1;
                while (i < line.Length - 1 && cum[i] < d) i++;
                float seg = Math.Max(1e-9f, cum[i] - cum[i - 1]);
                float u = Math.Max(0f, Math.Min(1f, (d - cum[i - 1]) / seg));
                dir = (line[i] - line[i - 1]).Normalized;
                r = radii != null ? radii[i - 1] + (radii[i] - radii[i - 1]) * u : 0f;
                return line[i - 1] + (line[i] - line[i - 1]) * u;
            }
            var pos = new Vec3[(along + 1) * (across + 1)];
            var prm = new Vec2[pos.Length];
            for (int a = 0; a <= along; a++)
            {
                float s = (float)a / along;
                Vec3 c = At(s, out Vec3 dir, out float r);
                Vec3 u = (up - dir * Vec3.Dot(up, dir)).Normalized;
                float h = Math.Max(0f, height(s));
                for (int k = 0; k <= across; k++)
                {
                    float t = (float)k / across;
                    Vec3 p = c + u * (r * (1f - edgeInset) + t * (h + r * edgeInset));
                    if (bend != 0f) p += back * (bend * t * t);
                    pos[a * (across + 1) + k] = p;
                    prm[a * (across + 1) + k] = new Vec2(s, t);
                }
            }
            var tris = new List<int>(along * across * 6);
            for (int a = 0; a < along; a++)
                for (int k = 0; k < across; k++)
                {
                    int i0 = a * (across + 1) + k, i1 = i0 + 1, j0 = i0 + across + 1, j1 = j0 + 1;
                    tris.Add(i0); tris.Add(j0); tris.Add(i1);
                    tris.Add(i1); tris.Add(j0); tris.Add(j1);
                }
            return new Result { Mesh = new MeshData(pos, tris.ToArray(), name), Params = prm };
        }
    }
}
