using System;

namespace Surgeo.Editor.Rendering
{
    /// <summary>
    /// Tileable noise for the procedural tissue and room textures. Everything is periodic over the unit square
    /// (lattice coordinates wrap at the given period), so the textures repeat without seams. Deterministic: the same
    /// seed always gives the same texture. Plain C# (no UnityEngine), so the recipes can be run and checked outside
    /// Unity as well.
    /// </summary>
    public static class ProceduralTextures
    {
        // ------------------------------------------------------------------ hashing

        static uint Hash(int x, int y, int seed)
        {
            unchecked
            {
                uint h = (uint)x * 374761393u + (uint)y * 668265263u + (uint)seed * 2246822519u;
                h = (h ^ (h >> 13)) * 1274126177u;
                return h ^ (h >> 16);
            }
        }

        static float Hash01(int x, int y, int seed) => (Hash(x, y, seed) & 0xFFFFFF) / 16777216f;

        static int Wrap(int i, int period) { int r = i % period; return r < 0 ? r + period : r; }

        static float Fade(float t) => t * t * t * (t * (t * 6f - 15f) + 10f);

        // ------------------------------------------------------------------ gradient noise

        /// <summary>Periodic gradient noise in about -0.7..0.7. u, v in [0,1) cover one period; period = lattice cells per tile.</summary>
        public static float Gradient(float u, float v, int period, int seed)
        {
            float x = u * period, y = v * period;
            int x0 = FloorToInt(x), y0 = FloorToInt(y);
            float fx = x - x0, fy = y - y0;
            float n00 = Grad(Wrap(x0, period), Wrap(y0, period), fx, fy, seed);
            float n10 = Grad(Wrap(x0 + 1, period), Wrap(y0, period), fx - 1f, fy, seed);
            float n01 = Grad(Wrap(x0, period), Wrap(y0 + 1, period), fx, fy - 1f, seed);
            float n11 = Grad(Wrap(x0 + 1, period), Wrap(y0 + 1, period), fx - 1f, fy - 1f, seed);
            float sx = Fade(fx), sy = Fade(fy);
            return Lerp(Lerp(n00, n10, sx), Lerp(n01, n11, sx), sy);
        }

        /// <summary>Periodic gradient noise with separate lattice periods along u and v (stretched features: fibres, brushing).</summary>
        public static float GradientAniso(float u, float v, int periodU, int periodV, int seed)
        {
            float x = u * periodU, y = v * periodV;
            int x0 = FloorToInt(x), y0 = FloorToInt(y);
            float fx = x - x0, fy = y - y0;
            float n00 = Grad(Wrap(x0, periodU), Wrap(y0, periodV), fx, fy, seed);
            float n10 = Grad(Wrap(x0 + 1, periodU), Wrap(y0, periodV), fx - 1f, fy, seed);
            float n01 = Grad(Wrap(x0, periodU), Wrap(y0 + 1, periodV), fx, fy - 1f, seed);
            float n11 = Grad(Wrap(x0 + 1, periodU), Wrap(y0 + 1, periodV), fx - 1f, fy - 1f, seed);
            float sx = Fade(fx), sy = Fade(fy);
            return Lerp(Lerp(n00, n10, sx), Lerp(n01, n11, sx), sy);
        }

        /// <summary>Fractal sum of <see cref="GradientAniso"/>, roughly -1..1.</summary>
        public static float FbmAniso(float u, float v, int periodU, int periodV, int octaves, int seed)
        {
            float sum = 0f, amp = 1f, norm = 0f;
            for (int o = 0; o < octaves; o++)
            {
                sum += GradientAniso(u, v, periodU << o, periodV << o, seed + o * 131) * amp;
                norm += amp;
                amp *= 0.5f;
            }
            return sum / norm * 1.6f;
        }

        static float Grad(int ix, int iy, float dx, float dy, int seed)
        {
            float a = Hash01(ix, iy, seed) * MathF.PI * 2f;
            return MathF.Cos(a) * dx + MathF.Sin(a) * dy;
        }

        /// <summary>Fractal sum of periodic gradient noise, roughly -1..1.</summary>
        public static float Fbm(float u, float v, int basePeriod, int octaves, int seed, float gain = 0.5f)
        {
            float sum = 0f, amp = 1f, norm = 0f;
            int period = basePeriod;
            for (int o = 0; o < octaves; o++)
            {
                sum += Gradient(u, v, period, seed + o * 131) * amp;
                norm += amp;
                amp *= gain;
                period *= 2;
            }
            return sum / norm * 1.6f;
        }

        /// <summary>Ridged fractal noise in 0..1 (1 on the ridges): crease and wrinkle patterns.</summary>
        public static float Ridged(float u, float v, int basePeriod, int octaves, int seed)
        {
            float sum = 0f, amp = 1f, norm = 0f;
            int period = basePeriod;
            for (int o = 0; o < octaves; o++)
            {
                float n = 1f - MathF.Abs(Gradient(u, v, period, seed + o * 71) * 1.4f);
                sum += n * n * amp;
                norm += amp;
                amp *= 0.5f;
                period *= 2;
            }
            return Clamp01(sum / norm);
        }

        // ------------------------------------------------------------------ cellular noise

        /// <summary>
        /// Periodic Worley noise: f1 and f2 are the distances (in cell units) to the nearest and second nearest
        /// feature point, id is a random 0..1 value of the nearest cell. jitter 0..1 (1 = fully random points).
        /// </summary>
        public static void Worley(float u, float v, int period, int seed, float jitter, out float f1, out float f2, out float id)
        {
            float x = u * period, y = v * period;
            int cx = FloorToInt(x), cy = FloorToInt(y);
            f1 = 9f; f2 = 9f; id = 0f;
            for (int j = -1; j <= 1; j++)
                for (int i = -1; i <= 1; i++)
                {
                    int gx = cx + i, gy = cy + j;
                    int wx = Wrap(gx, period), wy = Wrap(gy, period);
                    float px = gx + 0.5f + (Hash01(wx, wy, seed) - 0.5f) * jitter;
                    float py = gy + 0.5f + (Hash01(wx, wy, seed + 17) - 0.5f) * jitter;
                    float dx = px - x, dy = py - y;
                    float d = MathF.Sqrt(dx * dx + dy * dy);
                    if (d < f1) { f2 = f1; f1 = d; id = Hash01(wx, wy, seed + 29); }
                    else if (d < f2) f2 = d;
                }
        }

        /// <summary>
        /// Thin meandering lines (0..1, 1 on the line) for vessels: the zero level set of a domain warped noise field.
        /// The distance to the line is estimated as |n| / |grad n|, so the lines keep a constant width (width in
        /// texture units, 0.002 is about one pixel of a 512 texture) instead of swelling where the field is flat.
        /// </summary>
        public static float Veins(float u, float v, int period, int seed, float width, float warp)
        {
            const float e = 0.0004f;
            float n0 = VeinField(u, v, period, seed, warp);
            float nu = VeinField(u + e, v, period, seed, warp);
            float nv = VeinField(u, v + e, period, seed, warp);
            float gx = (nu - n0) / e, gy = (nv - n0) / e;
            float grad = MathF.Sqrt(gx * gx + gy * gy);
            float d = MathF.Abs(n0) / MathF.Max(grad, 1e-3f);
            return 1f - Smooth(0f, width, d);
        }

        static float VeinField(float u, float v, int period, int seed, float warp)
        {
            int wp = Math.Max(1, period / 2);
            float wu = u + Fbm(u, v, wp, 3, seed + 5) * warp;
            float wv = v + Fbm(u + 0.37f, v + 0.11f, wp, 3, seed + 9) * warp;
            return Fbm(Frac(wu), Frac(wv), period, 2, seed + 13);
        }

        /// <summary>
        /// Vessel network (0..1): the edges of a domain warped Voronoi diagram meet in Y junctions like a capillary
        /// bed. A low frequency mask keeps only part of the network (density 0..1) and varies the width, so the result
        /// reads as branching vessels rather than a closed mesh. width in texture units.
        /// </summary>
        public static float VesselNetwork(float u, float v, int period, int seed, float width, float warp, float density)
        {
            int wp = Math.Max(2, period / 2);
            float wu = u + Fbm(u, v, wp, 3, seed + 1) * warp;
            float wv = v + Fbm(u + 0.31f, v + 0.77f, wp, 3, seed + 2) * warp;
            Worley(Frac(wu), Frac(wv), period, seed, 1f, out float f1, out float f2, out _);
            float d = (f2 - f1) * 0.5f / period;
            float keep = Smooth(0.35f, 0.65f, Fbm(u, v, Math.Max(2, period), 2, seed + 3) * 0.5f + density);
            float w = width * (0.4f + 0.8f * keep);
            return (1f - Smooth(0f, w, d)) * keep;
        }

        /// <summary>Distance based line of constant width along the zero crossings of anisotropic noise (fibre seams).</summary>
        public static float AnisoLines(float u, float v, int periodU, int periodV, int seed, float width)
        {
            const float e = 0.0004f;
            float n0 = GradientAniso(u, v, periodU, periodV, seed);
            float nu = GradientAniso(u + e, v, periodU, periodV, seed);
            float nv = GradientAniso(u, v + e, periodU, periodV, seed);
            float gx = (nu - n0) / e, gy = (nv - n0) / e;
            float d = MathF.Abs(n0) / MathF.Max(MathF.Sqrt(gx * gx + gy * gy), 1e-3f);
            return 1f - Smooth(0f, width, d);
        }

        public static float Frac(float x) => x - MathF.Floor(x);

        public static float Smooth(float a, float b, float x)
        {
            float t = Clamp01((x - a) / (b - a));
            return t * t * (3f - 2f * t);
        }

        // ------------------------------------------------------------------ helpers

        public static int FloorToInt(float x) => (int)MathF.Floor(x);
        public static float Lerp(float a, float b, float t) => a + (b - a) * t;
        public static float Clamp01(float x) => x < 0f ? 0f : (x > 1f ? 1f : x);

        /// <summary>
        /// Tangent space normal map (RGBA8, row major) from a tileable height field (row major, size x size, any range).
        /// strength scales the slopes (height units per pixel).
        /// </summary>
        public static byte[] HeightToNormalMap(float[] height, int size, float strength)
        {
            var result = new byte[size * size * 4];
            for (int y = 0; y < size; y++)
                for (int x = 0; x < size; x++)
                {
                    float hl = height[y * size + (x - 1 + size) % size];
                    float hr = height[y * size + (x + 1) % size];
                    float hd = height[((y - 1 + size) % size) * size + x];
                    float hu = height[((y + 1) % size) * size + x];
                    float nx = (hl - hr) * strength, ny = (hd - hu) * strength, nz = 1f;
                    float len = MathF.Sqrt(nx * nx + ny * ny + nz * nz);
                    int i = (y * size + x) * 4;
                    result[i] = ToByte(nx / len * 0.5f + 0.5f);
                    result[i + 1] = ToByte(ny / len * 0.5f + 0.5f);
                    result[i + 2] = ToByte(nz / len * 0.5f + 0.5f);
                    result[i + 3] = 255;
                }
            return result;
        }

        public static byte ToByte(float v)
        {
            int b = (int)MathF.Round(v * 255f);
            return (byte)(b < 0 ? 0 : (b > 255 ? 255 : b));
        }
    }
}
