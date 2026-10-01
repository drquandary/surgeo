using System;
using System.Runtime.CompilerServices;

namespace Surgeo.Core
{
    public static class MathUtil
    {
        public const float Epsilon = 1e-7f;
        public const float SmallEpsilon = 1e-12f;
        public const float PI = 3.14159265358979f;
        public const float TwoPI = 6.28318530717959f;
        public const float Deg2Rad = PI / 180f;
        public const float Rad2Deg = 180f / PI;

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static float Clamp(float v, float lo, float hi) => v < lo ? lo : (v > hi ? hi : v);
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static int Clamp(int v, int lo, int hi) => v < lo ? lo : (v > hi ? hi : v);
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static float Saturate(float v) => v < 0f ? 0f : (v > 1f ? 1f : v);
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static float Lerp(float a, float b, float t) => a + (b - a) * t;
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static float InverseLerp(float a, float b, float v) => MathF.Abs(b - a) < Epsilon ? 0f : Saturate((v - a) / (b - a));
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static float Sqr(float v) => v * v;
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static float SafeAcos(float c) => MathF.Acos(Clamp(c, -1f, 1f));
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static bool Approximately(float a, float b, float eps = 1e-5f) => MathF.Abs(a - b) <= eps;
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static int FloorToInt(float v) => (int)MathF.Floor(v);
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static int CeilToInt(float v) => (int)MathF.Ceiling(v);
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static int RoundToInt(float v) => (int)MathF.Round(v);

        /// <summary>Signed volume of the tetrahedron (a,b,c,d) = dot(b-a, cross(c-a, d-a)) / 6.</summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static float TetVolume(Vec3 a, Vec3 b, Vec3 c, Vec3 d) => Vec3.Dot(b - a, Vec3.Cross(c - a, d - a)) / 6f;

        /// <summary>Area of triangle (a,b,c).</summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static float TriangleArea(Vec3 a, Vec3 b, Vec3 c) => Vec3.Cross(b - a, c - a).Length * 0.5f;

        /// <summary>Unnormalized triangle normal (length = 2 * area).</summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static Vec3 TriangleNormalRaw(Vec3 a, Vec3 b, Vec3 c) => Vec3.Cross(b - a, c - a);

        public static Vec3 TriangleNormal(Vec3 a, Vec3 b, Vec3 c) => Vec3.Cross(b - a, c - a).Normalized;

        /// <summary>
        /// Triangle quality in [0,1]. 1 = equilateral, 0 = degenerate. Ratio of inradius to circumradius scaled.
        /// </summary>
        public static float TriangleQuality(Vec3 a, Vec3 b, Vec3 c)
        {
            float la = (b - c).LengthSq, lb = (c - a).LengthSq, lc = (a - b).LengthSq;
            float sum = la + lb + lc;
            if (sum < SmallEpsilon) return 0f;
            float area = TriangleArea(a, b, c);
            // 4*sqrt(3)*area / (a^2+b^2+c^2) is 1 for equilateral.
            return Clamp(4f * 1.7320508f * area / sum, 0f, 1f);
        }

        /// <summary>
        /// Closest point on triangle (a,b,c) to p. Ericson, Real Time Collision Detection 5.1.5.
        /// Also outputs barycentric coordinates (u,v,w) with p ~ u*a + v*b + w*c.
        /// </summary>
        public static Vec3 ClosestPointOnTriangle(Vec3 p, Vec3 a, Vec3 b, Vec3 c, out Vec3 bary)
        {
            Vec3 ab = b - a, ac = c - a, ap = p - a;
            float d1 = Vec3.Dot(ab, ap), d2 = Vec3.Dot(ac, ap);
            if (d1 <= 0f && d2 <= 0f) { bary = new Vec3(1f, 0f, 0f); return a; }

            Vec3 bp = p - b;
            float d3 = Vec3.Dot(ab, bp), d4 = Vec3.Dot(ac, bp);
            if (d3 >= 0f && d4 <= d3) { bary = new Vec3(0f, 1f, 0f); return b; }

            float vc = d1 * d4 - d3 * d2;
            if (vc <= 0f && d1 >= 0f && d3 <= 0f)
            {
                float denom = d1 - d3;
                float v = denom > SmallEpsilon ? d1 / denom : 0f;
                bary = new Vec3(1f - v, v, 0f);
                return a + ab * v;
            }

            Vec3 cp = p - c;
            float d5 = Vec3.Dot(ab, cp), d6 = Vec3.Dot(ac, cp);
            if (d6 >= 0f && d5 <= d6) { bary = new Vec3(0f, 0f, 1f); return c; }

            float vb = d5 * d2 - d1 * d6;
            if (vb <= 0f && d2 >= 0f && d6 <= 0f)
            {
                float denom = d2 - d6;
                float w = denom > SmallEpsilon ? d2 / denom : 0f;
                bary = new Vec3(1f - w, 0f, w);
                return a + ac * w;
            }

            float va = d3 * d6 - d5 * d4;
            if (va <= 0f && (d4 - d3) >= 0f && (d5 - d6) >= 0f)
            {
                float denom = (d4 - d3) + (d5 - d6);
                float w = denom > SmallEpsilon ? (d4 - d3) / denom : 0f;
                bary = new Vec3(0f, 1f - w, w);
                return b + (c - b) * w;
            }

            // va + vb + vc is the squared cross product (length to the fourth power): a fixed epsilon would call every
            // triangle under about a millimetre degenerate, so the test is relative to the edge lengths.
            float den = va + vb + vc;
            if (!(MathF.Abs(den) > 1e-10f * ab.LengthSq * ac.LengthSq)) { bary = new Vec3(1f, 0f, 0f); return a; }
            float inv = 1f / den;
            float vv = vb * inv, ww = vc * inv;
            bary = new Vec3(1f - vv - ww, vv, ww);
            return a + ab * vv + ac * ww;
        }

        /// <summary>Barycentric coordinates of p relative to triangle (a,b,c), projected onto the triangle plane.</summary>
        public static Vec3 Barycentric(Vec3 p, Vec3 a, Vec3 b, Vec3 c)
        {
            Vec3 v0 = b - a, v1 = c - a, v2 = p - a;
            float d00 = Vec3.Dot(v0, v0), d01 = Vec3.Dot(v0, v1), d11 = Vec3.Dot(v1, v1);
            float d20 = Vec3.Dot(v2, v0), d21 = Vec3.Dot(v2, v1);
            float denom = d00 * d11 - d01 * d01;
            // Relative test (denom scales with length^4; a fixed 1e-12 failed for every triangle under about 1 mm).
            if (!(MathF.Abs(denom) > 1e-10f * d00 * d11)) return new Vec3(1f, 0f, 0f);
            float v = (d11 * d20 - d01 * d21) / denom;
            float w = (d00 * d21 - d01 * d20) / denom;
            return new Vec3(1f - v - w, v, w);
        }

        /// <summary>Barycentric coordinates of p inside tetrahedron (a,b,c,d). Sum is 1. Negative components mean outside.</summary>
        public static bool TetBarycentric(Vec3 p, Vec3 a, Vec3 b, Vec3 c, Vec3 d, out float wa, out float wb, out float wc, out float wd)
        {
            float vol = TetVolume(a, b, c, d);
            // Relative test (volume scales with length^3).
            float scale = MathF.Max((b - a).LengthSq, MathF.Max((c - a).LengthSq, (d - a).LengthSq));
            if (!(MathF.Abs(vol) > 1e-9f * scale * MathF.Sqrt(scale))) { wa = 1f; wb = wc = wd = 0f; return false; }
            float inv = 1f / vol;
            wa = TetVolume(p, b, c, d) * inv;
            wb = TetVolume(a, p, c, d) * inv;
            wc = TetVolume(a, b, p, d) * inv;
            wd = TetVolume(a, b, c, p) * inv;
            return true;
        }

        /// <summary>Ray / triangle intersection (Moller Trumbore). Returns t along the ray or false.</summary>
        public static bool RayTriangle(Vec3 origin, Vec3 dir, Vec3 a, Vec3 b, Vec3 c, out float t, out float u, out float v)
        {
            t = 0f; u = 0f; v = 0f;
            Vec3 e1 = b - a, e2 = c - a;
            Vec3 p = Vec3.Cross(dir, e2);
            float det = Vec3.Dot(e1, p);
            if (MathF.Abs(det) < SmallEpsilon) return false;
            float invDet = 1f / det;
            Vec3 s = origin - a;
            u = Vec3.Dot(s, p) * invDet;
            if (u < -1e-6f || u > 1f + 1e-6f) return false;
            Vec3 q = Vec3.Cross(s, e1);
            v = Vec3.Dot(dir, q) * invDet;
            if (v < -1e-6f || u + v > 1f + 1e-6f) return false;
            t = Vec3.Dot(e2, q) * invDet;
            return t >= 0f;
        }

        /// <summary>Segment (p0,p1) against triangle. Returns intersection parameter s in [0,1] along the segment.</summary>
        public static bool SegmentTriangle(Vec3 p0, Vec3 p1, Vec3 a, Vec3 b, Vec3 c, out float s, out Vec3 point)
        {
            Vec3 d = p1 - p0;
            float len = d.Length;
            point = p0; s = 0f;
            if (len < SmallEpsilon) return false;
            Vec3 dir = d / len;
            if (!RayTriangle(p0, dir, a, b, c, out float t, out _, out _)) return false;
            if (t > len) return false;
            s = t / len;
            point = p0 + dir * t;
            return true;
        }

        /// <summary>Closest points between segments (p1,q1) and (p2,q2). Ericson 5.1.9.</summary>
        public static float ClosestPtSegmentSegment(Vec3 p1, Vec3 q1, Vec3 p2, Vec3 q2, out float s, out float t, out Vec3 c1, out Vec3 c2)
        {
            Vec3 d1 = q1 - p1, d2 = q2 - p2, r = p1 - p2;
            float a = Vec3.Dot(d1, d1), e = Vec3.Dot(d2, d2), f = Vec3.Dot(d2, r);
            if (a <= SmallEpsilon && e <= SmallEpsilon) { s = t = 0f; c1 = p1; c2 = p2; return Vec3.DistanceSq(c1, c2); }
            if (a <= SmallEpsilon) { s = 0f; t = Saturate(f / e); }
            else
            {
                float c = Vec3.Dot(d1, r);
                if (e <= SmallEpsilon) { t = 0f; s = Saturate(-c / a); }
                else
                {
                    float b = Vec3.Dot(d1, d2);
                    float denom = a * e - b * b;
                    s = denom != 0f ? Saturate((b * f - c * e) / denom) : 0f;
                    t = (b * s + f) / e;
                    if (t < 0f) { t = 0f; s = Saturate(-c / a); }
                    else if (t > 1f) { t = 1f; s = Saturate((b - c) / a); }
                }
            }
            c1 = p1 + d1 * s;
            c2 = p2 + d2 * t;
            return Vec3.DistanceSq(c1, c2);
        }

        /// <summary>Closest point on segment (a,b) to p, with parameter t in [0,1].</summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static Vec3 ClosestPointOnSegment(Vec3 p, Vec3 a, Vec3 b, out float t)
        {
            Vec3 ab = b - a;
            float l2 = ab.LengthSq;
            if (l2 < SmallEpsilon) { t = 0f; return a; }
            t = Saturate(Vec3.Dot(p - a, ab) / l2);
            return a + ab * t;
        }

        /// <summary>Signed distance of p to plane (n unit, through point o).</summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static float PlaneDistance(Vec3 p, Vec3 o, Vec3 n) => Vec3.Dot(p - o, n);

        /// <summary>Deterministic pseudo random in [0,1) for tests and jitter. Not for security.</summary>
        public static float Hash01(int seed)
        {
            unchecked
            {
                uint h = (uint)seed * 2654435761u;
                h ^= h >> 15; h *= 2246822519u; h ^= h >> 13; h *= 3266489917u; h ^= h >> 16;
                return (h & 0xFFFFFF) / 16777216f;
            }
        }

        public static int NextPowerOfTwo(int v)
        {
            v--; v |= v >> 1; v |= v >> 2; v |= v >> 4; v |= v >> 8; v |= v >> 16; return v + 1;
        }
    }
}
