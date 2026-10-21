using System;
using System.Collections.Generic;
using Surgeo.Core.Geometry;

namespace Surgeo.Core.Processing
{
    /// <summary>
    /// Voxel tools to fill the gaps between parts of an anatomy that has no connective tissue between them (the
    /// BodyParts3D organs float in empty space, where a patient has fat, omentum and mesentery): the morphological
    /// closing of the parts (the space a ball of a given radius cannot get into) minus the parts themselves is the set of
    /// narrow gaps between them, and its surface (surface nets over a blurred indicator) is a mesh of filling tissue.
    ///
    /// Grids are flat arrays of nx by ny by nz voxels, index (x * ny + y) * nz + z; positions are voxel centres,
    /// origin + (i + 0.5) * voxel.
    /// </summary>
    public static class GapFill
    {
        public static int Index(int x, int y, int z, int ny, int nz) => (x * ny + y) * nz + z;

        /// <summary>
        /// Squared Euclidean distance (in voxels squared) from every voxel to the nearest set voxel (0 on a set voxel;
        /// float.MaxValue when none is set). Exact (Felzenszwalb and Huttenlocher, one axis at a time).
        /// </summary>
        public static float[] DistanceSquared(bool[] set, int nx, int ny, int nz) => DistanceSquared(set, nx, ny, nz, null);

        /// <summary>As above, into into when it has the grid's length (else a new array).</summary>
        public static float[] DistanceSquared(bool[] set, int nx, int ny, int nz, float[] into)
        {
            int n = nx * ny * nz;
            var d = into != null && into.Length == n ? into : new float[n];
            const float inf = 1e20f;
            for (int i = 0; i < n; i++) d[i] = set[i] ? 0f : inf;
            int m = Math.Max(nx, Math.Max(ny, nz));
            // Each line is transformed on its own (with its own buffers), so the lines of a pass run in parallel and the
            // result is the same as one after another.
            System.Threading.Tasks.Parallel.For(0, nx, () => new LineBuffers(m), (x, _, lb) =>
            {
                for (int y = 0; y < ny; y++)
                {
                    int b = Index(x, y, 0, ny, nz);
                    for (int z = 0; z < nz; z++) lb.F[z] = d[b + z];
                    Line(lb.F, nz, lb.G, lb.V, lb.Zb);
                    for (int z = 0; z < nz; z++) d[b + z] = lb.G[z];
                }
                return lb;
            }, _ => { });
            System.Threading.Tasks.Parallel.For(0, nx, () => new LineBuffers(m), (x, _, lb) =>
            {
                for (int z = 0; z < nz; z++)
                {
                    for (int y = 0; y < ny; y++) lb.F[y] = d[Index(x, y, z, ny, nz)];
                    Line(lb.F, ny, lb.G, lb.V, lb.Zb);
                    for (int y = 0; y < ny; y++) d[Index(x, y, z, ny, nz)] = lb.G[y];
                }
                return lb;
            }, _ => { });
            System.Threading.Tasks.Parallel.For(0, ny, () => new LineBuffers(m), (y, _, lb) =>
            {
                for (int z = 0; z < nz; z++)
                {
                    for (int x = 0; x < nx; x++) lb.F[x] = d[Index(x, y, z, ny, nz)];
                    Line(lb.F, nx, lb.G, lb.V, lb.Zb);
                    for (int x = 0; x < nx; x++) d[Index(x, y, z, ny, nz)] = lb.G[x];
                }
                return lb;
            }, _ => { });
            for (int i = 0; i < n; i++) if (d[i] >= inf * 0.5f) d[i] = float.MaxValue;
            return d;
        }

        /// <summary>
        /// As <see cref="DistanceSquared"/>, and the index of the nearest set voxel of every voxel (-1 when none is set).
        /// The same lower envelopes carry the index of the site that wins each one.
        /// </summary>
        public static float[] DistanceSquaredNearest(bool[] set, int nx, int ny, int nz, out int[] nearest) => DistanceSquaredNearest(set, nx, ny, nz, out nearest, null, null);

        /// <summary>As above, into the buffers given when they have the grid's length (else new arrays).</summary>
        public static float[] DistanceSquaredNearest(bool[] set, int nx, int ny, int nz, out int[] nearest, float[] dInto, int[] nearestInto)
        {
            int n = nx * ny * nz;
            var d = dInto != null && dInto.Length == n ? dInto : new float[n];
            nearest = nearestInto != null && nearestInto.Length == n ? nearestInto : new int[n];
            const float inf = 1e20f;
            for (int i = 0; i < n; i++) { d[i] = set[i] ? 0f : inf; nearest[i] = set[i] ? i : -1; }
            int m = Math.Max(nx, Math.Max(ny, nz));
            int[] near = nearest;
            for (int pass = 0; pass < 3; pass++)
            {
                // pass 0 along z, 1 along y, 2 along x; the lines of a pass in parallel (each with its own buffers: the
                // same result as one after another)
                int la = pass == 0 ? nx : pass == 1 ? nx : ny;
                int lb = pass == 0 ? ny : pass == 1 ? nz : nz;
                int len = pass == 0 ? nz : pass == 1 ? ny : nx;
                int ps = pass;
                System.Threading.Tasks.Parallel.For(0, la, () => new LineBuffers(m), (a, _, buf) =>
                {
                    float[] f = buf.F, g = buf.G, zb = buf.Zb;
                    int[] v = buf.V, fi = buf.Fi, arg = buf.Arg;
                    for (int b = 0; b < lb; b++)
                    {
                        for (int q = 0; q < len; q++)
                        {
                            int idx = ps == 0 ? Index(a, b, q, ny, nz) : ps == 1 ? Index(a, q, b, ny, nz) : Index(q, a, b, ny, nz);
                            f[q] = d[idx];
                            fi[q] = near[idx];
                        }
                        Line(f, len, g, v, zb, arg);
                        for (int q = 0; q < len; q++)
                        {
                            int idx = ps == 0 ? Index(a, b, q, ny, nz) : ps == 1 ? Index(a, q, b, ny, nz) : Index(q, a, b, ny, nz);
                            d[idx] = g[q];
                            near[idx] = g[q] >= inf * 0.5f ? -1 : fi[arg[q]];
                        }
                    }
                    return buf;
                }, _ => { });
            }
            for (int i = 0; i < n; i++) if (d[i] >= inf * 0.5f) { d[i] = float.MaxValue; nearest[i] = -1; }
            return d;
        }

        /// <summary>One dimensional squared distance transform of f (lower envelope of parabolas; Felzenszwalb and Huttenlocher).</summary>
        private static void Line(float[] f, int n, float[] d, int[] v, float[] zf) => Line(f, n, d, v, zf, null);

        /// <summary>As above; arg (when given) gets the position of the parabola that wins at every q.</summary>
        private static void Line(float[] f, int n, float[] d, int[] v, float[] zf, int[] arg)
        {
            // Doubles: the far values (1e20) plus q squared must keep their differences.
            if (_z == null || _z.Length < n + 1) _z = new double[n + 1];
            double[] z = _z;
            int k = 0;
            v[0] = 0;
            z[0] = double.NegativeInfinity;
            z[1] = double.PositiveInfinity;
            for (int q = 1; q < n; q++)
            {
                double s = ((f[q] + (double)q * q) - (f[v[k]] + (double)v[k] * v[k])) / (2.0 * (q - v[k]));
                while (s <= z[k])
                {
                    k--;
                    s = ((f[q] + (double)q * q) - (f[v[k]] + (double)v[k] * v[k])) / (2.0 * (q - v[k]));
                }
                k++;
                v[k] = q;
                z[k] = s;
                z[k + 1] = double.PositiveInfinity;
            }
            k = 0;
            for (int q = 0; q < n; q++)
            {
                while (z[k + 1] < q) k++;
                double dq = q - v[k];
                d[q] = (float)Math.Min(1e20, dq * dq + f[v[k]]);
                if (arg != null) arg[q] = v[k];
            }
        }

        [ThreadStatic] private static double[] _z;

        sealed class LineBuffers
        {
            public readonly float[] F, G, Zb;
            public readonly int[] V, Fi, Arg;
            public LineBuffers(int m) { F = new float[m]; G = new float[m]; V = new int[m]; Zb = new float[m + 1]; Fi = new int[m]; Arg = new int[m]; }
        }

        /// <summary>
        /// The morphological closing of a set with a ball of radius r (voxels): the voxels a ball that stays out of the
        /// set cannot reach. Gaps narrower than about 2 r between set voxels are closed; the set itself is kept. Space
        /// beyond the grid counts as open (the grid is padded inside).
        /// </summary>
        public static bool[] Closing(bool[] set, int nx, int ny, int nz, float r)
        {
            int pad = (int)Math.Ceiling(r) + 1;
            int px = nx + 2 * pad, py = ny + 2 * pad, pz = nz + 2 * pad;
            var big = new bool[px * py * pz];
            for (int x = 0; x < nx; x++)
                for (int y = 0; y < ny; y++)
                    for (int z = 0; z < nz; z++)
                        big[Index(x + pad, y + pad, z + pad, py, pz)] = set[Index(x, y, z, ny, nz)];
            float r2 = r * r;
            float[] d = DistanceSquared(big, px, py, pz);
            var outside = new bool[big.Length]; // not in the dilation
            for (int i = 0; i < big.Length; i++) outside[i] = d[i] > r2;
            float[] e = DistanceSquared(outside, px, py, pz);
            var closed = new bool[set.Length];
            for (int x = 0; x < nx; x++)
                for (int y = 0; y < ny; y++)
                    for (int z = 0; z < nz; z++)
                    {
                        int i = Index(x, y, z, ny, nz);
                        closed[i] = set[i] || e[Index(x + pad, y + pad, z + pad, py, pz)] > r2;
                    }
            return closed;
        }

        /// <summary>Removes the 6 connected components of the set smaller than minVoxels; returns how many were removed.</summary>
        public static int RemoveSmall(bool[] set, int nx, int ny, int nz, int minVoxels)
        {
            int n = set.Length, removed = 0;
            var label = new int[n];
            var stack = new Stack<int>();
            var members = new List<int>();
            int next = 1;
            for (int s = 0; s < n; s++)
            {
                if (!set[s] || label[s] != 0) continue;
                members.Clear();
                stack.Push(s);
                label[s] = next;
                while (stack.Count > 0)
                {
                    int i = stack.Pop();
                    members.Add(i);
                    int z = i % nz, y = (i / nz) % ny, x = i / (nz * ny);
                    void Visit(int xx, int yy, int zz)
                    {
                        if (xx < 0 || yy < 0 || zz < 0 || xx >= nx || yy >= ny || zz >= nz) return;
                        int j = Index(xx, yy, zz, ny, nz);
                        if (!set[j] || label[j] != 0) return;
                        label[j] = next;
                        stack.Push(j);
                    }
                    Visit(x - 1, y, z); Visit(x + 1, y, z); Visit(x, y - 1, z); Visit(x, y + 1, z); Visit(x, y, z - 1); Visit(x, y, z + 1);
                }
                if (members.Count < minVoxels) { foreach (int i in members) set[i] = false; removed++; }
                next++;
            }
            return removed;
        }

        /// <summary>
        /// The 6 connected region of voxels not in the wall set that holds the seed voxel (a cavity bounded by the wall
        /// voxels). reachesEdge: the region touches the grid's edge (the wall has a gap, or the seed is outside it).
        /// Null when the seed is out of the grid or a wall voxel.
        /// </summary>
        public static bool[] FloodFrom(bool[] wall, int nx, int ny, int nz, int seed, out bool reachesEdge, out int count)
        {
            reachesEdge = false;
            count = 0;
            if (seed < 0 || seed >= wall.Length || wall[seed]) return null;
            var reached = new bool[wall.Length];
            var queue = new int[Math.Min(wall.Length, 1 << 20)];
            int head = 0, tail = 0, size = 0;
            void Push(int i)
            {
                if (size == queue.Length)
                {
                    // Grow the ring buffer (unwrapped).
                    var bigger = new int[queue.Length * 2];
                    for (int k = 0; k < size; k++) bigger[k] = queue[(head + k) % queue.Length];
                    queue = bigger; head = 0; tail = size;
                }
                queue[tail] = i; tail = (tail + 1) % queue.Length; size++;
            }
            reached[seed] = true;
            Push(seed);
            while (size > 0)
            {
                int i = queue[head]; head = (head + 1) % queue.Length; size--;
                count++;
                int z = i % nz, y = (i / nz) % ny, x = i / (nz * ny);
                if (x == 0 || y == 0 || z == 0 || x == nx - 1 || y == ny - 1 || z == nz - 1) reachesEdge = true;
                if (x > 0) Visit(i - ny * nz);
                if (x < nx - 1) Visit(i + ny * nz);
                if (y > 0) Visit(i - nz);
                if (y < ny - 1) Visit(i + nz);
                if (z > 0) Visit(i - 1);
                if (z < nz - 1) Visit(i + 1);
            }
            return reached;

            void Visit(int j)
            {
                if (wall[j] || reached[j]) return;
                reached[j] = true;
                Push(j);
            }
        }

        /// <summary>A field from 0 to 1: the set (1 inside, 0 outside) averaged over 3 by 3 by 3 voxels, passes times.</summary>
        public static float[] Blur(bool[] set, int nx, int ny, int nz, int passes)
        {
            int n = set.Length;
            var a = new float[n];
            for (int i = 0; i < n; i++) a[i] = set[i] ? 1f : 0f;
            var b = new float[n];
            for (int p = 0; p < passes; p++)
                for (int axis = 0; axis < 3; axis++)
                {
                    int sx = axis == 0 ? ny * nz : 0, sy = axis == 1 ? nz : 0, sz = axis == 2 ? 1 : 0;
                    int stride = sx + sy + sz;
                    for (int x = 0; x < nx; x++)
                        for (int y = 0; y < ny; y++)
                            for (int z = 0; z < nz; z++)
                            {
                                int i = Index(x, y, z, ny, nz);
                                int c = axis == 0 ? x : axis == 1 ? y : z, len = axis == 0 ? nx : axis == 1 ? ny : nz;
                                float s = a[i], w = 1f;
                                if (c > 0) { s += a[i - stride]; w += 1f; }
                                if (c < len - 1) { s += a[i + stride]; w += 1f; }
                                b[i] = s / w;
                            }
                    float[] t = a; a = b; b = t;
                }
            return a;
        }

        /// <summary>
        /// The surface of {field > iso} by surface nets: a vertex in every cell (between 8 voxel centres) the surface
        /// crosses, at the mean of its edges' crossings, and a quad (two triangles) across every voxel edge it crosses,
        /// facing out (towards lower field). Then smoothPasses of Laplacian smoothing (half way to the neighbours' mean).
        /// Voxels on the grid's border should be outside, so the surface is closed.
        /// </summary>
        public static MeshData SurfaceNets(float[] field, int nx, int ny, int nz, float iso, Vec3 origin, float voxel, int smoothPasses = 2)
        {
            int cx = nx - 1, cy = ny - 1, cz = nz - 1;
            var cellVertex = new Dictionary<int, int>();
            var positions = new List<Vec3>();
            int CellIndex(int x, int y, int z) => (x * cy + y) * cz + z;
            float F(int x, int y, int z) => field[Index(x, y, z, ny, nz)];
            int[,] corner = { { 0, 0, 0 }, { 1, 0, 0 }, { 0, 1, 0 }, { 1, 1, 0 }, { 0, 0, 1 }, { 1, 0, 1 }, { 0, 1, 1 }, { 1, 1, 1 } };
            int[,] edges = { { 0, 1 }, { 2, 3 }, { 4, 5 }, { 6, 7 }, { 0, 2 }, { 1, 3 }, { 4, 6 }, { 5, 7 }, { 0, 4 }, { 1, 5 }, { 2, 6 }, { 3, 7 } };
            var val = new float[8];
            for (int x = 0; x < cx; x++)
                for (int y = 0; y < cy; y++)
                    for (int z = 0; z < cz; z++)
                    {
                        int inside = 0;
                        for (int c = 0; c < 8; c++)
                        {
                            val[c] = F(x + corner[c, 0], y + corner[c, 1], z + corner[c, 2]);
                            if (val[c] > iso) inside++;
                        }
                        if (inside == 0 || inside == 8) continue;
                        Vec3 sum = Vec3.Zero;
                        int count = 0;
                        for (int e = 0; e < 12; e++)
                        {
                            int a = edges[e, 0], b = edges[e, 1];
                            if ((val[a] > iso) == (val[b] > iso)) continue;
                            float t = (iso - val[a]) / (val[b] - val[a]);
                            sum += new Vec3(corner[a, 0] + t * (corner[b, 0] - corner[a, 0]), corner[a, 1] + t * (corner[b, 1] - corner[a, 1]), corner[a, 2] + t * (corner[b, 2] - corner[a, 2]));
                            count++;
                        }
                        Vec3 local = sum * (1f / count);
                        cellVertex[CellIndex(x, y, z)] = positions.Count;
                        positions.Add(origin + new Vec3((x + 0.5f + local.x) * voxel, (y + 0.5f + local.y) * voxel, (z + 0.5f + local.z) * voxel));
                    }
            var tris = new List<int>();
            var dims = new[] { nx, ny, nz };
            for (int x = 0; x < nx; x++)
                for (int y = 0; y < ny; y++)
                    for (int z = 0; z < nz; z++)
                    {
                        var p = new[] { x, y, z };
                        bool inA = F(x, y, z) > iso;
                        for (int axis = 0; axis < 3; axis++)
                        {
                            if (p[axis] + 1 >= dims[axis]) continue;
                            int qx = x + (axis == 0 ? 1 : 0), qy = y + (axis == 1 ? 1 : 0), qz = z + (axis == 2 ? 1 : 0);
                            bool inB = F(qx, qy, qz) > iso;
                            if (inA == inB) continue;
                            int b = (axis + 1) % 3, c = (axis + 2) % 3;
                            // The four cells round the edge: offsets -b-c, -c, 0, -b (cell coordinates = voxel coordinates).
                            int[] quad = new int[4];
                            bool ok = true;
                            for (int k = 0; k < 4 && ok; k++)
                            {
                                int ob = k == 0 || k == 3 ? -1 : 0, oc = k == 0 || k == 1 ? -1 : 0;
                                var cc = new[] { x, y, z };
                                cc[b] += ob;
                                cc[c] += oc;
                                if (cc[0] < 0 || cc[1] < 0 || cc[2] < 0 || cc[0] >= cx || cc[1] >= cy || cc[2] >= cz) { ok = false; break; }
                                if (!cellVertex.TryGetValue(CellIndex(cc[0], cc[1], cc[2]), out quad[k])) ok = false;
                            }
                            if (!ok) continue;
                            // Winding (0, 1, 2), (0, 2, 3) faces +axis: right when the inside is at the lower voxel.
                            if (inA) { tris.Add(quad[0]); tris.Add(quad[1]); tris.Add(quad[2]); tris.Add(quad[0]); tris.Add(quad[2]); tris.Add(quad[3]); }
                            else { tris.Add(quad[0]); tris.Add(quad[2]); tris.Add(quad[1]); tris.Add(quad[0]); tris.Add(quad[3]); tris.Add(quad[2]); }
                        }
                    }
            Vec3[] pos = positions.ToArray();
            if (smoothPasses > 0 && pos.Length > 0)
            {
                var nbr = new List<int>[pos.Length];
                for (int i = 0; i < pos.Length; i++) nbr[i] = new List<int>(6);
                for (int t = 0; t < tris.Count; t += 3)
                    for (int e = 0; e < 3; e++)
                    {
                        int a = tris[t + e], b = tris[t + (e + 1) % 3];
                        if (!nbr[a].Contains(b)) nbr[a].Add(b);
                        if (!nbr[b].Contains(a)) nbr[b].Add(a);
                    }
                var next = new Vec3[pos.Length];
                for (int pass = 0; pass < smoothPasses; pass++)
                {
                    for (int i = 0; i < pos.Length; i++)
                    {
                        if (nbr[i].Count == 0) { next[i] = pos[i]; continue; }
                        Vec3 m = Vec3.Zero;
                        foreach (int j in nbr[i]) m += pos[j];
                        m = m * (1f / nbr[i].Count);
                        next[i] = pos[i] * 0.5f + m * 0.5f;
                    }
                    Vec3[] sw = pos; pos = next; next = sw;
                }
            }
            return new MeshData(pos, tris.ToArray(), "gap fill");
        }
    }
}
