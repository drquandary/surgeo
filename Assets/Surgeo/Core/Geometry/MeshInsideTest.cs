using System;
using System.Collections.Generic;

namespace Surgeo.Core.Geometry
{
    /// <summary>
    /// Which side of a triangle mesh a point is on, and how far it is from the mesh, for meshes that need not be closed:
    /// the generalized winding number (Jacobson et al. 2013; the far field as one dipole a cell, Barill et al. 2018). For a
    /// closed mesh it is 1 inside and 0 outside (-1 inside when its triangles face in); across a hole it falls off
    /// smoothly instead of flipping, so a mesh with holes or slivers (BodyParts3D parts, triangles under 5 mm²) still
    /// gives a sound answer away from the hole. Inside means |winding| over 0.5 whichever way the triangles face.
    /// Triangles go in cells of Cell (each by its centroid); a cell farther than Far times its radius counts as its dipole
    /// (the area weighted normal at the area weighted centroid), a nearer one triangle by triangle (exact solid angles).
    /// Blocks of 4 x 4 x 4 cells do the same one level up. Not thread safe to build; Winding and Nearest may be called
    /// from many threads at once once built.
    /// </summary>
    public sealed class MeshInsideTest
    {
        public float Cell = 0.01f;
        public float Far = 2.5f;

        Vec3[] _a = Array.Empty<Vec3>(), _b = Array.Empty<Vec3>(), _c = Array.Empty<Vec3>();
        int _count;
        Vec3 _min, _max;
        int _nx, _ny, _nz;
        // Cells: triangles by centroid (start offsets into _order), dipole sums.
        int[] _cellStart = Array.Empty<int>(), _order = Array.Empty<int>();
        Vec3[] _cellN = Array.Empty<Vec3>(), _cellC = Array.Empty<Vec3>();
        float[] _cellR = Array.Empty<float>();
        int[] _occupied = Array.Empty<int>();
        int _occupiedCount;
        // Blocks of 4 cells a side.
        const int B = 4;
        int _bx, _by, _bz;
        Vec3[] _blockN = Array.Empty<Vec3>(), _blockC = Array.Empty<Vec3>();
        float[] _blockR = Array.Empty<float>();
        int[] _blockCells = Array.Empty<int>(), _blockStart = Array.Empty<int>();
        int[] _blocks = Array.Empty<int>();
        int _blockCount;
        // Nearest triangle search: every triangle in each cell its bounds touch.
        int[] _touchStart = Array.Empty<int>(), _touch = Array.Empty<int>();

        public int TriangleCount => _count;
        public Vec3 Min => _min;
        public Vec3 Max => _max;

        /// <summary>Builds from vertices (count used) and triangle indices (three a triangle).</summary>
        public void Build(Vec3[] vertices, int vertexCount, int[] triangles, int indexCount)
        {
            int n = indexCount / 3;
            if (_a.Length < n) { _a = new Vec3[n]; _b = new Vec3[n]; _c = new Vec3[n]; }
            _count = 0;
            _min = new Vec3(float.MaxValue); _max = new Vec3(float.MinValue);
            for (int t = 0; t < n; t++)
            {
                int ia = triangles[3 * t], ib = triangles[3 * t + 1], ic = triangles[3 * t + 2];
                if ((uint)ia >= (uint)vertexCount || (uint)ib >= (uint)vertexCount || (uint)ic >= (uint)vertexCount) continue;
                Vec3 a = vertices[ia], b = vertices[ib], c = vertices[ic];
                _a[_count] = a; _b[_count] = b; _c[_count] = c; _count++;
                _min = Vec3.Min(_min, Vec3.Min(a, Vec3.Min(b, c)));
                _max = Vec3.Max(_max, Vec3.Max(a, Vec3.Max(b, c)));
            }
            if (_count == 0) { _nx = _ny = _nz = 0; _occupiedCount = 0; _blockCount = 0; return; }
            float cell = MathF.Max(1e-4f, Cell);
            _min -= new Vec3(cell * 0.01f); _max += new Vec3(cell * 0.01f);
            Vec3 size = _max - _min;
            _nx = Math.Max(1, (int)MathF.Ceiling(size.x / cell));
            _ny = Math.Max(1, (int)MathF.Ceiling(size.y / cell));
            _nz = Math.Max(1, (int)MathF.Ceiling(size.z / cell));
            int cells = _nx * _ny * _nz;
            if (_cellStart.Length < cells + 1) { _cellStart = new int[cells + 1]; _cellN = new Vec3[cells]; _cellC = new Vec3[cells]; _cellR = new float[cells]; _occupied = new int[cells]; _touchStart = new int[cells + 1]; }
            Array.Clear(_cellStart, 0, cells + 1);
            if (_order.Length < _count) _order = new int[_count];
            var home = new int[_count];
            for (int t = 0; t < _count; t++)
            {
                Vec3 m = (_a[t] + _b[t] + _c[t]) * (1f / 3f);
                int h = CellOf(m);
                home[t] = h;
                _cellStart[h + 1]++;
            }
            for (int i = 0; i < cells; i++) _cellStart[i + 1] += _cellStart[i];
            var fill = new int[cells];
            for (int t = 0; t < _count; t++) { int h = home[t]; _order[_cellStart[h] + fill[h]++] = t; }
            _occupiedCount = 0;
            for (int h = 0; h < cells; h++)
            {
                int s = _cellStart[h], e = _cellStart[h + 1];
                if (s == e) { _cellN[h] = Vec3.Zero; _cellC[h] = Vec3.Zero; _cellR[h] = 0f; continue; }
                Vec3 nsum = Vec3.Zero, csum = Vec3.Zero; float area = 0f;
                for (int k = s; k < e; k++)
                {
                    int t = _order[k];
                    Vec3 cr = Vec3.Cross(_b[t] - _a[t], _c[t] - _a[t]);
                    float ar = 0.5f * cr.Length;
                    nsum += cr * 0.5f;
                    csum += (_a[t] + _b[t] + _c[t]) * (ar / 3f);
                    area += ar;
                }
                Vec3 centre = area > 1e-20f ? csum / area : (_a[_order[s]] + _b[_order[s]] + _c[_order[s]]) * (1f / 3f);
                float r = 0f;
                for (int k = s; k < e; k++)
                {
                    int t = _order[k];
                    r = MathF.Max(r, MathF.Max(Vec3.Distance(_a[t], centre), MathF.Max(Vec3.Distance(_b[t], centre), Vec3.Distance(_c[t], centre))));
                }
                _cellN[h] = nsum; _cellC[h] = centre; _cellR[h] = r;
                _occupied[_occupiedCount++] = h;
            }
            BuildBlocks();
            BuildTouch(cell);
        }

        void BuildBlocks()
        {
            _bx = (_nx + B - 1) / B; _by = (_ny + B - 1) / B; _bz = (_nz + B - 1) / B;
            int blocks = _bx * _by * _bz;
            if (_blockN.Length < blocks) { _blockN = new Vec3[blocks]; _blockC = new Vec3[blocks]; _blockR = new float[blocks]; _blockStart = new int[blocks + 1]; _blocks = new int[blocks]; }
            Array.Clear(_blockStart, 0, blocks + 1);
            var of = new int[_occupiedCount];
            for (int k = 0; k < _occupiedCount; k++)
            {
                int h = _occupied[k];
                int x = h % _nx, y = (h / _nx) % _ny, z = h / (_nx * _ny);
                int bi = x / B + (y / B) * _bx + (z / B) * _bx * _by;
                of[k] = bi;
                _blockStart[bi + 1]++;
            }
            for (int i = 0; i < blocks; i++) _blockStart[i + 1] += _blockStart[i];
            if (_blockCells.Length < _occupiedCount) _blockCells = new int[_occupiedCount];
            var fill = new int[blocks];
            for (int k = 0; k < _occupiedCount; k++) { int bi = of[k]; _blockCells[_blockStart[bi] + fill[bi]++] = _occupied[k]; }
            _blockCount = 0;
            for (int bi = 0; bi < blocks; bi++)
            {
                int s = _blockStart[bi], e = _blockStart[bi + 1];
                if (s == e) continue;
                Vec3 nsum = Vec3.Zero, csum = Vec3.Zero; float w = 0f;
                for (int k = s; k < e; k++) { int h = _blockCells[k]; nsum += _cellN[h]; float a = _cellN[h].Length + 1e-12f; csum += _cellC[h] * a; w += a; }
                Vec3 centre = csum / w;
                float r = 0f;
                for (int k = s; k < e; k++) { int h = _blockCells[k]; r = MathF.Max(r, Vec3.Distance(_cellC[h], centre) + _cellR[h]); }
                _blockN[bi] = nsum; _blockC[bi] = centre; _blockR[bi] = r;
                _blocks[_blockCount++] = bi;
            }
        }

        void BuildTouch(float cell)
        {
            int cells = _nx * _ny * _nz;
            Array.Clear(_touchStart, 0, cells + 1);
            // Count, then fill (each triangle into every cell its bounds touch).
            for (int pass = 0; pass < 2; pass++)
            {
                int[] fill = pass == 1 ? new int[cells] : null;
                for (int t = 0; t < _count; t++)
                {
                    Vec3 lo = Vec3.Min(_a[t], Vec3.Min(_b[t], _c[t])), hi = Vec3.Max(_a[t], Vec3.Max(_b[t], _c[t]));
                    Index(lo, out int x0, out int y0, out int z0);
                    Index(hi, out int x1, out int y1, out int z1);
                    for (int z = z0; z <= z1; z++)
                        for (int y = y0; y <= y1; y++)
                            for (int x = x0; x <= x1; x++)
                            {
                                int h = x + y * _nx + z * _nx * _ny;
                                if (pass == 0) _touchStart[h + 1]++;
                                else _touch[_touchStart[h] + fill[h]++] = t;
                            }
                }
                if (pass == 0)
                {
                    for (int i = 0; i < cells; i++) _touchStart[i + 1] += _touchStart[i];
                    if (_touch.Length < _touchStart[cells]) _touch = new int[_touchStart[cells]];
                }
            }
        }

        void Index(Vec3 p, out int x, out int y, out int z)
        {
            float inv = 1f / MathF.Max(1e-4f, Cell);
            x = Math.Clamp((int)((p.x - _min.x) * inv), 0, _nx - 1);
            y = Math.Clamp((int)((p.y - _min.y) * inv), 0, _ny - 1);
            z = Math.Clamp((int)((p.z - _min.z) * inv), 0, _nz - 1);
        }

        int CellOf(Vec3 p) { Index(p, out int x, out int y, out int z); return x + y * _nx + z * _nx * _ny; }

        /// <summary>The generalized winding number at p (0 far outside; 1 or -1 inside a closed mesh, by its facing).</summary>
        public float Winding(Vec3 p)
        {
            if (_count == 0) return 0f;
            double sum = 0.0;
            for (int k = 0; k < _blockCount; k++)
            {
                int bi = _blocks[k];
                Vec3 d = _blockC[bi] - p;
                float dl = d.Length;
                if (dl > Far * _blockR[bi]) { sum += Dipole(_blockN[bi], d, dl); continue; }
                for (int q = _blockStart[bi], qe = _blockStart[bi + 1]; q < qe; q++)
                {
                    int h = _blockCells[q];
                    Vec3 dc = _cellC[h] - p;
                    float dcl = dc.Length;
                    if (dcl > Far * _cellR[h]) { sum += Dipole(_cellN[h], dc, dcl); continue; }
                    for (int i = _cellStart[h], e = _cellStart[h + 1]; i < e; i++)
                    {
                        int t = _order[i];
                        sum += SolidAngle(_a[t] - p, _b[t] - p, _c[t] - p);
                    }
                }
            }
            return (float)(sum / (4.0 * Math.PI));
        }

        /// <summary>Inside: |winding| over 0.5 (either facing).</summary>
        public bool Inside(Vec3 p) => MathF.Abs(Winding(p)) > 0.5f;

        static double Dipole(Vec3 n, Vec3 d, float dl) => dl > 1e-12f ? Vec3.Dot(n, d) / ((double)dl * dl * dl) : 0.0;

        /// <summary>Van Oosterom and Strackee's signed solid angle of the triangle a, b, c (corners relative to the point).</summary>
        public static double SolidAngle(Vec3 a, Vec3 b, Vec3 c)
        {
            double la = a.Length, lb = b.Length, lc = c.Length;
            double det = Vec3.Dot(a, Vec3.Cross(b, c));
            double div = la * lb * lc + Vec3.Dot(a, b) * lc + Vec3.Dot(b, c) * la + Vec3.Dot(c, a) * lb;
            return 2.0 * Math.Atan2(det, div);
        }

        /// <summary>The distance from p to the nearest triangle within maxDistance (float.MaxValue when none), the point and the triangle.</summary>
        public float Nearest(Vec3 p, float maxDistance, out Vec3 near, out int triangle)
        {
            near = p; triangle = -1;
            if (_count == 0) return float.MaxValue;
            float best = maxDistance * maxDistance;
            Index(p - new Vec3(maxDistance), out int x0, out int y0, out int z0);
            Index(p + new Vec3(maxDistance), out int x1, out int y1, out int z1);
            if (p.x + maxDistance < _min.x || p.y + maxDistance < _min.y || p.z + maxDistance < _min.z || p.x - maxDistance > _max.x || p.y - maxDistance > _max.y || p.z - maxDistance > _max.z) return float.MaxValue;
            for (int z = z0; z <= z1; z++)
                for (int y = y0; y <= y1; y++)
                    for (int x = x0; x <= x1; x++)
                    {
                        int h = x + y * _nx + z * _nx * _ny;
                        for (int i = _touchStart[h], e = _touchStart[h + 1]; i < e; i++)
                        {
                            int t = _touch[i];
                            Vec3 q = ClosestOnTriangle(p, _a[t], _b[t], _c[t]);
                            float d2 = (q - p).LengthSq;
                            if (d2 < best) { best = d2; near = q; triangle = t; }
                        }
                    }
            return triangle >= 0 ? MathF.Sqrt(best) : float.MaxValue;
        }

        /// <summary>Triangle t's winding normal, not unit (its length is twice the area): for a side, the sign of a dot with it.</summary>
        public Vec3 TriangleNormal(int t) => Vec3.Cross(_b[t] - _a[t], _c[t] - _a[t]);

        /// <summary>The nearest point of triangle a, b, c to p (Ericson 5.1.5).</summary>
        public static Vec3 ClosestOnTriangle(Vec3 p, Vec3 a, Vec3 b, Vec3 c)
        {
            Vec3 ab = b - a, ac = c - a, ap = p - a;
            float d1 = Vec3.Dot(ab, ap), d2 = Vec3.Dot(ac, ap);
            if (d1 <= 0f && d2 <= 0f) return a;
            Vec3 bp = p - b;
            float d3 = Vec3.Dot(ab, bp), d4 = Vec3.Dot(ac, bp);
            if (d3 >= 0f && d4 <= d3) return b;
            float vc = d1 * d4 - d3 * d2;
            if (vc <= 0f && d1 >= 0f && d3 <= 0f) return a + ab * (d1 / (d1 - d3));
            Vec3 cp = p - c;
            float d5 = Vec3.Dot(ab, cp), d6 = Vec3.Dot(ac, cp);
            if (d6 >= 0f && d5 <= d6) return c;
            float vb = d5 * d2 - d1 * d6;
            if (vb <= 0f && d2 >= 0f && d6 <= 0f) return a + ac * (d2 / (d2 - d6));
            float va = d3 * d6 - d5 * d4;
            if (va <= 0f && (d4 - d3) >= 0f && (d5 - d6) >= 0f) return b + (c - b) * ((d4 - d3) / ((d4 - d3) + (d5 - d6)));
            float denom = 1f / (va + vb + vc);
            float v = vb * denom, w = vc * denom;
            return a + ab * v + ac * w;
        }

        /// <summary>The distance from segment p0..p1 to the nearest triangle within maxDistance of it (float.MaxValue when none).</summary>
        public float NearestToSegment(Vec3 p0, Vec3 p1, float maxDistance, out Vec3 near)
        {
            near = p1;
            if (_count == 0) return float.MaxValue;
            Vec3 lo = Vec3.Min(p0, p1) - new Vec3(maxDistance), hi = Vec3.Max(p0, p1) + new Vec3(maxDistance);
            if (hi.x < _min.x || hi.y < _min.y || hi.z < _min.z || lo.x > _max.x || lo.y > _max.y || lo.z > _max.z) return float.MaxValue;
            float best = maxDistance * maxDistance;
            bool hit = false;
            Index(lo, out int x0, out int y0, out int z0);
            Index(hi, out int x1, out int y1, out int z1);
            for (int z = z0; z <= z1; z++)
                for (int y = y0; y <= y1; y++)
                    for (int x = x0; x <= x1; x++)
                    {
                        int h = x + y * _nx + z * _nx * _ny;
                        for (int i = _touchStart[h], e = _touchStart[h + 1]; i < e; i++)
                        {
                            int t = _touch[i];
                            float d2 = SegmentTriangleDistanceSq(p0, p1, _a[t], _b[t], _c[t], out Vec3 q);
                            if (d2 < best) { best = d2; near = q; hit = true; }
                        }
                    }
            return hit ? MathF.Sqrt(best) : float.MaxValue;
        }

        /// <summary>Least squared distance between segment p0..p1 and triangle a, b, c (0 when it crosses), and the triangle's point.</summary>
        public static float SegmentTriangleDistanceSq(Vec3 p0, Vec3 p1, Vec3 a, Vec3 b, Vec3 c, out Vec3 near)
        {
            Vec3 n = Vec3.Cross(b - a, c - a);
            float nl = n.LengthSq;
            if (nl > 1e-30f)
            {
                float s0 = Vec3.Dot(p0 - a, n), s1 = Vec3.Dot(p1 - a, n);
                if ((s0 <= 0f && s1 >= 0f) || (s0 >= 0f && s1 <= 0f))
                {
                    float t = s0 == s1 ? 0f : s0 / (s0 - s1);
                    Vec3 x = p0 + (p1 - p0) * t;
                    if (InTriangle(x, a, b, c, n)) { near = x; return 0f; }
                }
            }
            Vec3 q0 = ClosestOnTriangle(p0, a, b, c);
            float best = (q0 - p0).LengthSq; near = q0;
            Vec3 q1 = ClosestOnTriangle(p1, a, b, c);
            float d = (q1 - p1).LengthSq; if (d < best) { best = d; near = q1; }
            d = SegmentSegmentSq(p0, p1, a, b, out Vec3 e0); if (d < best) { best = d; near = e0; }
            d = SegmentSegmentSq(p0, p1, b, c, out Vec3 e1); if (d < best) { best = d; near = e1; }
            d = SegmentSegmentSq(p0, p1, c, a, out Vec3 e2); if (d < best) { best = d; near = e2; }
            return best;
        }

        static bool InTriangle(Vec3 x, Vec3 a, Vec3 b, Vec3 c, Vec3 n)
            => Vec3.Dot(Vec3.Cross(b - a, x - a), n) >= 0f && Vec3.Dot(Vec3.Cross(c - b, x - b), n) >= 0f && Vec3.Dot(Vec3.Cross(a - c, x - c), n) >= 0f;

        /// <summary>Least squared distance between segments p1..q1 and p2..q2, and the point on the second.</summary>
        public static float SegmentSegmentSq(Vec3 p1, Vec3 q1, Vec3 p2, Vec3 q2, out Vec3 onSecond)
        {
            Vec3 d1 = q1 - p1, d2 = q2 - p2, r = p1 - p2;
            float a = Vec3.Dot(d1, d1), e = Vec3.Dot(d2, d2), f = Vec3.Dot(d2, r);
            float s, t;
            if (a <= 1e-20f && e <= 1e-20f) { onSecond = p2; return (p1 - p2).LengthSq; }
            if (a <= 1e-20f) { s = 0f; t = Math.Clamp(f / e, 0f, 1f); }
            else
            {
                float c = Vec3.Dot(d1, r);
                if (e <= 1e-20f) { t = 0f; s = Math.Clamp(-c / a, 0f, 1f); }
                else
                {
                    float b = Vec3.Dot(d1, d2), den = a * e - b * b;
                    s = den != 0f ? Math.Clamp((b * f - c * e) / den, 0f, 1f) : 0f;
                    t = (b * s + f) / e;
                    if (t < 0f) { t = 0f; s = Math.Clamp(-c / a, 0f, 1f); }
                    else if (t > 1f) { t = 1f; s = Math.Clamp((b - c) / a, 0f, 1f); }
                }
            }
            Vec3 c1 = p1 + d1 * s;
            onSecond = p2 + d2 * t;
            return (c1 - onSecond).LengthSq;
        }
    }
}
