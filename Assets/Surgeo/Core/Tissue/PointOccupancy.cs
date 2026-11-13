using System;

namespace Surgeo.Core.Tissue
{
    /// <summary>
    /// Where a cloud of tissue points is, for questions asked many times a frame: how far a point is from the nearest
    /// tissue point (up to a cap) and where a line of sight first comes too near one. The points are binned into a
    /// dense grid of cells over their box; each cell keeps the mean of its points, so distances are to those means
    /// (within half a cell of the true nearest point). Built off the main thread from a read-back of a particle
    /// solver's positions (the dissect world), it stands in for surfaces the planners cannot ask the solver about.
    /// A built grid is not changed again: build a new one and swap the reference.
    /// </summary>
    public sealed class PointOccupancy
    {
        public readonly float Cell;
        public readonly Vec3 Origin;
        public readonly int Nx, Ny, Nz;
        public readonly int Points;
        readonly int[] _count;
        readonly float[] _mx, _my, _mz;
        readonly int[] _tag;

        /// <summary>
        /// keep: which points count (null: all). Points outside the box (centre, half size) are left out; a box with a
        /// half size of zero means the points' own box.
        /// </summary>
        public PointOccupancy(Vec3[] points, int count, Func<int, bool> keep, float cell, Vec3 boxCentre, Vec3 boxHalf)
            : this(count, i => points[i], keep, cell, boxCentre, boxHalf, null) { }

        /// <summary>The same with the points read through a function (another vector type's array).</summary>
        /// <summary>tag: a number kept per cell (that of the first point binned there; which organ), read back by the Out queries.</summary>
        public PointOccupancy(int count, Func<int, Vec3> point, Func<int, bool> keep, float cell, Vec3 boxCentre, Vec3 boxHalf, Func<int, int> tag = null)
        {
            Cell = Math.Max(1e-4f, cell);
            Vec3 lo, hi;
            if (boxHalf.x > 0f && boxHalf.y > 0f && boxHalf.z > 0f) { lo = boxCentre - boxHalf; hi = boxCentre + boxHalf; }
            else
            {
                lo = new Vec3(float.MaxValue, float.MaxValue, float.MaxValue); hi = new Vec3(float.MinValue, float.MinValue, float.MinValue);
                bool any = false;
                for (int i = 0; i < count; i++)
                {
                    if (keep != null && !keep(i)) continue;
                    Vec3 p = point(i);
                    if (float.IsNaN(p.x) || float.IsNaN(p.y) || float.IsNaN(p.z)) continue;
                    any = true;
                    lo = new Vec3(Math.Min(lo.x, p.x), Math.Min(lo.y, p.y), Math.Min(lo.z, p.z));
                    hi = new Vec3(Math.Max(hi.x, p.x), Math.Max(hi.y, p.y), Math.Max(hi.z, p.z));
                }
                if (!any) { lo = Vec3.Zero; hi = Vec3.Zero; }
            }
            Origin = lo;
            // At most 256 cells a side: a stray point far away must not ask for gigabytes.
            Nx = Math.Min(256, Math.Max(1, (int)Math.Ceiling((hi.x - lo.x) / Cell) + 1));
            Ny = Math.Min(256, Math.Max(1, (int)Math.Ceiling((hi.y - lo.y) / Cell) + 1));
            Nz = Math.Min(256, Math.Max(1, (int)Math.Ceiling((hi.z - lo.z) / Cell) + 1));
            int n = Nx * Ny * Nz;
            _count = new int[n]; _mx = new float[n]; _my = new float[n]; _mz = new float[n];
            _tag = tag != null ? new int[n] : null;
            int kept = 0;
            for (int i = 0; i < count; i++)
            {
                if (keep != null && !keep(i)) continue;
                Vec3 p = point(i);
                if (float.IsNaN(p.x) || float.IsNaN(p.y) || float.IsNaN(p.z)) continue;
                int x = (int)Math.Floor((p.x - lo.x) / Cell), y = (int)Math.Floor((p.y - lo.y) / Cell), z = (int)Math.Floor((p.z - lo.z) / Cell);
                if (x < 0 || y < 0 || z < 0 || x >= Nx || y >= Ny || z >= Nz) continue;
                int c = (z * Ny + y) * Nx + x;
                if (_tag != null && _count[c] == 0) _tag[c] = tag(i);
                _count[c]++; _mx[c] += p.x; _my[c] += p.y; _mz[c] += p.z;
                kept++;
            }
            for (int c = 0; c < n; c++)
                if (_count[c] > 1) { float inv = 1f / _count[c]; _mx[c] *= inv; _my[c] *= inv; _mz[c] *= inv; }
            Points = kept;
        }

        /// <summary>The distance (m) from p to the nearest tissue point, at most max (max when none is nearer).</summary>
        public float Distance(Vec3 p, float max) => Distance(p, max, out _);

        /// <summary>The same, with the tag of the nearest point's cell (-1: none within max, or no tags).</summary>
        public float Distance(Vec3 p, float max, out int tag)
        {
            tag = -1;
            if (Points == 0 || max <= 0f) return Math.Max(0f, max);
            float fx = (p.x - Origin.x) / Cell, fy = (p.y - Origin.y) / Cell, fz = (p.z - Origin.z) / Cell;
            int cx = (int)Math.Floor(fx), cy = (int)Math.Floor(fy), cz = (int)Math.Floor(fz);
            int reach = (int)Math.Ceiling(max / Cell);
            float best = max * max;
            bool found = false;
            // Shell by shell outward: once a shell lies wholly beyond the best found, the search ends.
            for (int r = 0; r <= reach; r++)
            {
                float shell = (r - 1) * Cell;
                if (r > 1 && shell * shell >= best) break;
                int x0 = cx - r, x1 = cx + r, y0 = cy - r, y1 = cy + r, z0 = cz - r, z1 = cz + r;
                for (int z = Math.Max(z0, 0); z <= Math.Min(z1, Nz - 1); z++)
                for (int y = Math.Max(y0, 0); y <= Math.Min(y1, Ny - 1); y++)
                {
                    bool face = z == z0 || z == z1 || y == y0 || y == y1;
                    int step = face ? 1 : Math.Max(1, x1 - x0);
                    for (int x = x0; x <= x1; x += step)
                    {
                        if (x < 0 || x >= Nx) continue;
                        int c = (z * Ny + y) * Nx + x;
                        if (_count[c] == 0) continue;
                        float dx = _mx[c] - p.x, dy = _my[c] - p.y, dz = _mz[c] - p.z;
                        float d = dx * dx + dy * dy + dz * dz;
                        if (d < best) { best = d; found = true; if (_tag != null) tag = _tag[c]; }
                    }
                }
            }
            // Exactly max when none is nearer (the root of max squared can come out a hair under max).
            return found ? Math.Min(max, (float)Math.Sqrt(best)) : max;
        }

        /// <summary>
        /// Where (m from the lens) the line from the lens to the target first comes within margin of a tissue point,
        /// leaving out the last 'near' of it (the target's own surroundings); -1 when it does not.
        /// </summary>
        public float BlockedAt(Vec3 lens, Vec3 target, float margin, float near) => BlockedAt(lens, target, margin, near, out _);

        /// <summary>The same, with the tag of what blocks it.</summary>
        public float BlockedAt(Vec3 lens, Vec3 target, float margin, float near, out int tag)
        {
            tag = -1;
            Vec3 d = target - lens;
            float len = d.Length;
            float end = len - Math.Max(0f, near);
            if (Points == 0 || end <= 0f) return -1f;
            d = d * (1f / len);
            float step = Math.Max(Cell * 0.5f, 1e-4f);
            for (float s = 0f; s <= end; s += step)
                if (Distance(lens + d * s, margin, out tag) < margin) return s;
            tag = -1;
            return -1f;
        }

        public bool Sees(Vec3 lens, Vec3 target, float margin, float near) => BlockedAt(lens, target, margin, near) < 0f;
    }
}
