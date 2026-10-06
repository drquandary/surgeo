using System;
using System.Collections.Generic;
using Surgeo.Core.Geometry;

namespace Surgeo.Core.Processing
{
    /// <summary>
    /// A box of voxels: nx by ny by nz cubes of side Voxel from Origin. Index (x * ny + y) * nz + z, as <see cref="GapFill"/>;
    /// positions are voxel centres, Origin + (i + 0.5) * Voxel.
    /// </summary>
    public sealed class VoxelSpace
    {
        public readonly Vec3 Origin;
        public readonly float Voxel;
        public readonly int Nx, Ny, Nz;

        public VoxelSpace(Vec3 origin, float voxel, int nx, int ny, int nz)
        {
            if (voxel <= 0f) throw new ArgumentOutOfRangeException(nameof(voxel));
            if (nx < 1 || ny < 1 || nz < 1) throw new ArgumentOutOfRangeException(nameof(nx));
            Origin = origin;
            Voxel = voxel;
            Nx = nx; Ny = ny; Nz = nz;
        }

        /// <summary>The space over a box (min, max), padded by pad voxels on every side.</summary>
        public static VoxelSpace Around(Vec3 min, Vec3 max, float voxel, int pad = 2)
        {
            Vec3 o = min - new Vec3(pad * voxel, pad * voxel, pad * voxel);
            int nx = (int)Math.Ceiling((max.x - min.x) / voxel) + 2 * pad;
            int ny = (int)Math.Ceiling((max.y - min.y) / voxel) + 2 * pad;
            int nz = (int)Math.Ceiling((max.z - min.z) / voxel) + 2 * pad;
            return new VoxelSpace(o, voxel, Math.Max(1, nx), Math.Max(1, ny), Math.Max(1, nz));
        }

        public int Count => Nx * Ny * Nz;
        public Vec3 Max => Origin + new Vec3(Nx * Voxel, Ny * Voxel, Nz * Voxel);
        public int Index(int x, int y, int z) => (x * Ny + y) * Nz + z;
        public bool InRange(int x, int y, int z) => x >= 0 && y >= 0 && z >= 0 && x < Nx && y < Ny && z < Nz;
        public Vec3 Centre(int x, int y, int z) => Origin + new Vec3((x + 0.5f) * Voxel, (y + 0.5f) * Voxel, (z + 0.5f) * Voxel);
        public Vec3 Centre(int index) { Coords(index, out int x, out int y, out int z); return Centre(x, y, z); }

        public void Coords(int index, out int x, out int y, out int z)
        {
            z = index % Nz;
            y = (index / Nz) % Ny;
            x = index / (Nz * Ny);
        }

        /// <summary>The voxel that contains the point, or -1 outside the space.</summary>
        public int IndexOf(Vec3 p)
        {
            int x = (int)Math.Floor((p.x - Origin.x) / Voxel), y = (int)Math.Floor((p.y - Origin.y) / Voxel), z = (int)Math.Floor((p.z - Origin.z) / Voxel);
            return InRange(x, y, z) ? Index(x, y, z) : -1;
        }

        /// <summary>A field given at the voxel centres, read at a point by trilinear interpolation (clamped to the box).</summary>
        public float Sample(float[] field, Vec3 p)
        {
            float fx = (p.x - Origin.x) / Voxel - 0.5f, fy = (p.y - Origin.y) / Voxel - 0.5f, fz = (p.z - Origin.z) / Voxel - 0.5f;
            fx = Math.Max(0f, Math.Min(Nx - 1.001f, fx));
            fy = Math.Max(0f, Math.Min(Ny - 1.001f, fy));
            fz = Math.Max(0f, Math.Min(Nz - 1.001f, fz));
            int x0 = (int)fx, y0 = (int)fy, z0 = (int)fz;
            int x1 = Math.Min(Nx - 1, x0 + 1), y1 = Math.Min(Ny - 1, y0 + 1), z1 = Math.Min(Nz - 1, z0 + 1);
            float tx = fx - x0, ty = fy - y0, tz = fz - z0;
            float c00 = field[Index(x0, y0, z0)] * (1 - tx) + field[Index(x1, y0, z0)] * tx;
            float c10 = field[Index(x0, y1, z0)] * (1 - tx) + field[Index(x1, y1, z0)] * tx;
            float c01 = field[Index(x0, y0, z1)] * (1 - tx) + field[Index(x1, y0, z1)] * tx;
            float c11 = field[Index(x0, y1, z1)] * (1 - tx) + field[Index(x1, y1, z1)] * tx;
            float c0 = c00 * (1 - ty) + c10 * ty, c1 = c01 * (1 - ty) + c11 * ty;
            return c0 * (1 - tz) + c1 * tz;
        }
    }

    /// <summary>
    /// Marks the voxels of a <see cref="VoxelSpace"/> that a triangle mesh fills or touches. A label array, when given,
    /// gets the label of the last mesh that marked a voxel.
    /// </summary>
    public static class MeshVoxels
    {
        // Column centres a little off the voxel grid, so a ray does not pass exactly through mesh vertices or edges.
        private const float JitterX = 0.013f, JitterZ = 0.017f;

        /// <summary>
        /// Marks the voxels whose centre lies inside the mesh: along every column of voxel centres parallel to Y the
        /// crossings with the triangles are sorted and the voxels between the first and second, third and fourth, ...
        /// are inside. A column with an odd count of crossings (a hole in the mesh) is left out. Returns the number of
        /// voxels marked; oddColumns counts the columns left out.
        /// </summary>
        public static int MarkInside(Vec3[] positions, int[] triangles, VoxelSpace s, bool[] into, int[] labels, int label, out int oddColumns)
        {
            oddColumns = 0;
            if (positions == null || triangles == null || positions.Length == 0) return 0;
            var columns = new Dictionary<int, List<float>>();
            float v = s.Voxel;
            Vec3 o = s.Origin;
            for (int t = 0; t + 2 < triangles.Length; t += 3)
            {
                Vec3 a = positions[triangles[t]], b = positions[triangles[t + 1]], c = positions[triangles[t + 2]];
                float x0 = Math.Min(a.x, Math.Min(b.x, c.x)), x1 = Math.Max(a.x, Math.Max(b.x, c.x));
                float z0 = Math.Min(a.z, Math.Min(b.z, c.z)), z1 = Math.Max(a.z, Math.Max(b.z, c.z));
                int i0 = Math.Max(0, (int)Math.Ceiling((x0 - o.x) / v - 0.5f - JitterX)), i1 = Math.Min(s.Nx - 1, (int)Math.Floor((x1 - o.x) / v - 0.5f - JitterX));
                int k0 = Math.Max(0, (int)Math.Ceiling((z0 - o.z) / v - 0.5f - JitterZ)), k1 = Math.Min(s.Nz - 1, (int)Math.Floor((z1 - o.z) / v - 0.5f - JitterZ));
                if (i1 < i0 || k1 < k0) continue;
                float d = (b.z - c.z) * (a.x - c.x) + (c.x - b.x) * (a.z - c.z);
                if (Math.Abs(d) < 1e-14f) continue;
                for (int i = i0; i <= i1; i++)
                    for (int k = k0; k <= k1; k++)
                    {
                        float px = o.x + (i + 0.5f + JitterX) * v, pz = o.z + (k + 0.5f + JitterZ) * v;
                        float w0 = ((b.z - c.z) * (px - c.x) + (c.x - b.x) * (pz - c.z)) / d;
                        float w1 = ((c.z - a.z) * (px - c.x) + (a.x - c.x) * (pz - c.z)) / d;
                        float w2 = 1f - w0 - w1;
                        if (w0 < 0f || w1 < 0f || w2 < 0f) continue;
                        float y = w0 * a.y + w1 * b.y + w2 * c.y;
                        int key = i * s.Nz + k;
                        if (!columns.TryGetValue(key, out List<float> list)) { list = new List<float>(4); columns[key] = list; }
                        list.Add(y);
                    }
            }
            int marked = 0;
            foreach (var kv in columns)
            {
                List<float> ys = kv.Value;
                if ((ys.Count & 1) != 0) { oddColumns++; continue; }
                ys.Sort();
                int i = kv.Key / s.Nz, k = kv.Key % s.Nz;
                for (int q = 0; q + 1 < ys.Count; q += 2)
                {
                    int j0 = Math.Max(0, (int)Math.Ceiling((ys[q] - o.y) / v - 0.5f)), j1 = Math.Min(s.Ny - 1, (int)Math.Floor((ys[q + 1] - o.y) / v - 0.5f));
                    for (int j = j0; j <= j1; j++)
                    {
                        int idx = s.Index(i, j, k);
                        if (!into[idx]) marked++;
                        into[idx] = true;
                        if (labels != null) labels[idx] = label;
                    }
                }
            }
            return marked;
        }

        /// <summary>
        /// Marks the voxels the surface passes through: every triangle is sampled at points no more than half a voxel
        /// apart. Returns the number of voxels newly marked.
        /// </summary>
        public static int MarkSurface(Vec3[] positions, int[] triangles, VoxelSpace s, bool[] into, int[] labels, int label)
        {
            if (positions == null || triangles == null) return 0;
            int marked = 0;
            float step = 0.5f * s.Voxel;
            for (int t = 0; t + 2 < triangles.Length; t += 3)
            {
                Vec3 a = positions[triangles[t]], b = positions[triangles[t + 1]], c = positions[triangles[t + 2]];
                float len = Math.Max(Vec3.Distance(a, b), Math.Max(Vec3.Distance(b, c), Vec3.Distance(c, a)));
                int n = Math.Max(1, (int)Math.Ceiling(len / step));
                for (int i = 0; i <= n; i++)
                    for (int j = 0; j <= n - i; j++)
                    {
                        float u = (float)i / n, w = (float)j / n;
                        Vec3 p = a + (b - a) * u + (c - a) * w;
                        int idx = s.IndexOf(p);
                        if (idx < 0) continue;
                        if (!into[idx]) marked++;
                        into[idx] = true;
                        if (labels != null) labels[idx] = label;
                    }
            }
            return marked;
        }

        /// <summary>True when any vertex of the mesh lies inside the space (with a margin).</summary>
        public static bool Overlaps(Vec3[] positions, VoxelSpace s, float margin = 0f)
        {
            Vec3 lo = s.Origin - new Vec3(margin, margin, margin), hi = s.Max + new Vec3(margin, margin, margin);
            foreach (Vec3 p in positions)
                if (p.x >= lo.x && p.y >= lo.y && p.z >= lo.z && p.x <= hi.x && p.y <= hi.y && p.z <= hi.z) return true;
            return false;
        }
    }
}
