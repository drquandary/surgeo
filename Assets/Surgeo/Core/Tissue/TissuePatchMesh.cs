using System;
using Surgeo.Core.Geometry;

namespace Surgeo.Core.Tissue
{
    /// <summary>
    /// Surface patches for <see cref="LayeredTissueModel"/>: a rectangular grid in the XZ plane with +Y out of the body,
    /// optionally bent around the Z axis like the front of an abdomen. The diagonals alternate in a checkerboard, so
    /// the patch has no preferred shear direction.
    /// </summary>
    public static class TissuePatchMesh
    {
        /// <summary>
        /// Grid patch centred on the origin: width along X, length along Z (metres), about spacing between vertices.
        /// With curvatureRadius above 0 the patch is wrapped on a cylinder of that radius around an axis parallel to Z
        /// below the patch (arc length along X is kept), so the centre stays at the origin and the sides fall away.
        /// </summary>
        public static MeshData Grid(float width, float length, float spacing, float curvatureRadius = 0f)
        {
            if (!(width > 0f) || !(length > 0f) || !(spacing > 0f)) throw new ArgumentException("Patch size and spacing must be positive.");
            int nx = Math.Max(1, (int)Math.Round(width / spacing));
            int nz = Math.Max(1, (int)Math.Round(length / spacing));
            var pos = new Vec3[(nx + 1) * (nz + 1)];
            for (int j = 0; j <= nz; j++)
            {
                for (int i = 0; i <= nx; i++)
                {
                    float x = -0.5f * width + width * i / nx;
                    float z = -0.5f * length + length * j / nz;
                    pos[j * (nx + 1) + i] = Bend(x, z, curvatureRadius);
                }
            }
            var tris = new int[nx * nz * 6];
            int k = 0;
            for (int j = 0; j < nz; j++)
            {
                for (int i = 0; i < nx; i++)
                {
                    int v00 = j * (nx + 1) + i, v10 = v00 + 1, v01 = v00 + nx + 1, v11 = v01 + 1;
                    // Counter clockwise seen from +Y: (v00, v01, v10) has normal +Y for x right and z forward.
                    if (((i + j) & 1) == 0)
                    {
                        tris[k++] = v00; tris[k++] = v01; tris[k++] = v10;
                        tris[k++] = v10; tris[k++] = v01; tris[k++] = v11;
                    }
                    else
                    {
                        tris[k++] = v00; tris[k++] = v01; tris[k++] = v11;
                        tris[k++] = v00; tris[k++] = v11; tris[k++] = v10;
                    }
                }
            }
            return new MeshData(pos, tris, "TissuePatch");
        }

        /// <summary>
        /// Tube along X for a hollow organ wall (<see cref="LayeredTissueSpec.Shell"/>): outer radius, length (metres),
        /// about spacing between vertices, centred on the origin, triangles wound so their normals point out. Both ends are
        /// open (a segment of bowel; the rim columns are pinned), or with closedEnd the +X end is closed by a hemisphere
        /// (the blind tip of an appendix). The diagonals alternate, so the tube has no preferred twist.
        /// </summary>
        public static MeshData Tube(float radius, float length, float spacing, bool closedEnd = false)
        {
            if (!(radius > 0f) || !(length > 0f) || !(spacing > 0f)) throw new ArgumentException("Tube size and spacing must be positive.");
            int seg = Math.Max(6, (int)Math.Round(2f * MathF.PI * radius / spacing));
            int nx = Math.Max(1, (int)Math.Round(length / spacing));
            var pos = new System.Collections.Generic.List<Vec3>();
            var tris = new System.Collections.Generic.List<int>();
            for (int j = 0; j <= nx; j++)
            {
                float x = -0.5f * length + length * j / nx;
                for (int q = 0; q < seg; q++)
                {
                    float th = 2f * MathF.PI * q / seg;
                    pos.Add(new Vec3(x, radius * MathF.Cos(th), radius * MathF.Sin(th)));
                }
            }
            void Quad(int a, int b, int c, int d, bool flip)
            {
                // a, b on one ring, c, d the next ring (c above a, d above b).
                if (!flip) { tris.Add(a); tris.Add(b); tris.Add(d); tris.Add(a); tris.Add(d); tris.Add(c); }
                else { tris.Add(a); tris.Add(b); tris.Add(c); tris.Add(b); tris.Add(d); tris.Add(c); }
            }
            for (int j = 0; j < nx; j++)
                for (int q = 0; q < seg; q++)
                {
                    int a = j * seg + q, b = j * seg + (q + 1) % seg;
                    Quad(a, b, a + seg, b + seg, ((j + q) & 1) == 1);
                }
            if (closedEnd)
            {
                // Hemisphere rings from the last tube ring to the pole.
                int rings = Math.Max(2, (int)Math.Round(0.5f * MathF.PI * radius / spacing));
                int prevStart = nx * seg;
                float x0 = 0.5f * length;
                for (int r = 1; r < rings; r++)
                {
                    float phi = 0.5f * MathF.PI * r / rings;
                    float rr = radius * MathF.Cos(phi), x = x0 + radius * MathF.Sin(phi);
                    int start = pos.Count;
                    for (int q = 0; q < seg; q++)
                    {
                        float th = 2f * MathF.PI * q / seg;
                        pos.Add(new Vec3(x, rr * MathF.Cos(th), rr * MathF.Sin(th)));
                    }
                    for (int q = 0; q < seg; q++)
                        Quad(prevStart + q, prevStart + (q + 1) % seg, start + q, start + (q + 1) % seg, ((r + q) & 1) == 1);
                    prevStart = start;
                }
                int pole = pos.Count;
                pos.Add(new Vec3(x0 + radius, 0f, 0f));
                for (int q = 0; q < seg; q++) { tris.Add(prevStart + q); tris.Add(prevStart + (q + 1) % seg); tris.Add(pole); }
            }
            // Wind every triangle outward: away from the nearest point of the axis (inside the hemisphere, its centre).
            for (int t = 0; t + 2 < tris.Count; t += 3)
            {
                Vec3 a = pos[tris[t]], b = pos[tris[t + 1]], c = pos[tris[t + 2]];
                Vec3 centroid = (a + b + c) * (1f / 3f);
                Vec3 axis = new Vec3(Math.Max(-0.5f * length, Math.Min(0.5f * length, centroid.x)), 0f, 0f);
                if (Vec3.Dot(Vec3.Cross(b - a, c - a), centroid - axis) < 0f) { int tmp = tris[t + 1]; tris[t + 1] = tris[t + 2]; tris[t + 2] = tmp; }
            }
            return new MeshData(pos.ToArray(), tris.ToArray(), closedEnd ? "TissueTubeClosed" : "TissueTube");
        }

        /// <summary>A flat point (x, 0, z) wrapped on the cylinder of radius r (no change when r is 0).</summary>
        public static Vec3 Bend(float x, float z, float r)
        {
            if (!(r > 0f)) return new Vec3(x, 0f, z);
            float a = x / r;
            return new Vec3(r * MathF.Sin(a), r * (MathF.Cos(a) - 1f), z);
        }
    }
}
