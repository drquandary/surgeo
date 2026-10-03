using UnityEngine;

namespace Surgeo.Runtime
{
    /// <summary>
    /// Textures of blood stains for drawing <see cref="BloodStains"/>: a 2 x 2 atlas of four different splats (sRGB colour,
    /// alpha the coverage). A splat's body reaches <see cref="Radius"/> of its cell's half size, so a drawing sizes its
    /// cell to the stain's radius over Radius.
    ///
    /// Film (a pool on an organ): a round body with a gently lobed edge, darker where it is thick (the middle), brighter
    /// red at the thin edge, and a few satellite drops around it (blood that fell from a few centimetres). Cloth (soaked
    /// into a drape or gauze): fresh red, a more ragged edge (wicking along the fibres), mottled, with a darker rim where
    /// it dries first.
    /// </summary>
    public static class BloodSplatTextures
    {
        /// <summary>Radius of a splat's body as a share of its cell's half size.</summary>
        public const float Radius = 0.72f;

        /// <summary>What the blood lies on: a pool on a smooth surface, soaked into a coloured drape (it reads dark), or into white gauze (fresh red).</summary>
        public enum Look { Pool, Drape, Gauze }

        public static Texture2D Make(bool cloth, int size = 512, int seed = 7) => Make(cloth ? Look.Gauze : Look.Pool, size, seed);

        public static Texture2D Make(Look look, int size = 512, int seed = 7)
        {
            bool cloth = look != Look.Pool;
            bool dark = look == Look.Drape;
            size = Mathf.Max(64, Mathf.NextPowerOfTwo(size));
            var tex = new Texture2D(size, size, TextureFormat.RGBA32, true, false)
            {
                name = "BloodStain" + look,
                wrapMode = TextureWrapMode.Clamp,
                filterMode = FilterMode.Trilinear,
                anisoLevel = 4
            };
            var px = new Color32[size * size];
            int cell = size / 2;
            for (int cy = 0; cy < 2; cy++)
                for (int cx = 0; cx < 2; cx++)
                    Splat(px, size, cx * cell, cy * cell, cell, cloth, dark, seed * 31 + cy * 2 + cx);
            tex.SetPixels32(px);
            tex.Apply(true, false);
            return tex;
        }

        private static void Splat(Color32[] px, int size, int ox, int oy, int cell, bool cloth, bool dark, int seed)
        {
            var rnd = new System.Random(seed);
            // Edge: radius over the angle, a sum of a few waves.
            int waves = cloth ? 18 : 9;
            var amp = new float[waves];
            var phase = new float[waves];
            for (int k = 0; k < waves; k++)
            {
                float fall = cloth ? 0.11f / (1f + 0.25f * k) : 0.09f / (1f + 0.6f * k);
                amp[k] = fall * (0.4f + 0.6f * (float)rnd.NextDouble());
                phase[k] = (float)(rnd.NextDouble() * Mathf.PI * 2f);
            }
            // Satellite drops (film only).
            int sats = cloth ? 0 : 3 + rnd.Next(5);
            var satC = new Vector2[sats];
            var satR = new float[sats];
            for (int i = 0; i < sats; i++)
            {
                float a = (float)(rnd.NextDouble() * Mathf.PI * 2f), d = Radius * (1.12f + 0.2f * (float)rnd.NextDouble());
                satC[i] = new Vector2(Mathf.Cos(a), Mathf.Sin(a)) * d;
                satR[i] = 0.015f + 0.04f * (float)rnd.NextDouble();
            }
            float px1 = 2f / cell; // one pixel in cell units
            float nOff = (float)rnd.NextDouble() * 100f;
            for (int y = 0; y < cell; y++)
                for (int x = 0; x < cell; x++)
                {
                    float u = (x + 0.5f) / cell * 2f - 1f, v = (y + 0.5f) / cell * 2f - 1f;
                    float r = Mathf.Sqrt(u * u + v * v), th = Mathf.Atan2(v, u);
                    float edge = 1f;
                    for (int k = 0; k < waves; k++) edge += amp[k] * Mathf.Cos((k + 2) * th + phase[k]);
                    float R = Radius * edge;
                    float cover = Mathf.Clamp01((R - r) / (1.5f * px1) + 0.5f);
                    for (int i = 0; i < sats; i++)
                        cover = Mathf.Max(cover, Mathf.Clamp01((satR[i] - Vector2.Distance(new Vector2(u, v), satC[i])) / (1.5f * px1) + 0.5f));
                    if (r > 0.97f) cover = 0f; // a clear margin: no bleeding between cells in the mip maps
                    float inner = Mathf.Clamp01(1f - r / Mathf.Max(1e-3f, R));
                    float n1 = Noise(u * 6f + nOff, v * 6f), n2 = Noise(u * 23f + nOff, v * 23f - nOff);
                    Color c;
                    float a;
                    if (cloth)
                    {
                        // Soaked: dark red, mottled by the weave, a darker rim (the edge dries first).
                        float rim = Mathf.SmoothStep(0.25f, 0f, inner);
                        // On a blue green drape blood reads dark (maroon to brown); on white gauze fresh red.
                        c = dark ? Color.Lerp(new Color(0.26f, 0.03f, 0.04f), new Color(0.13f, 0.02f, 0.025f), 0.55f * rim + 0.3f * n1)
                                 : Color.Lerp(new Color(0.48f, 0.04f, 0.05f), new Color(0.27f, 0.02f, 0.025f), 0.55f * rim + 0.3f * n1);
                        c *= 0.85f + 0.3f * n2;
                        a = cover * (0.82f + 0.18f * n2);
                    }
                    else
                    {
                        // A pool: thin and bright at the edge, deep and dark in the middle.
                        float thick = Mathf.SmoothStep(0f, 0.6f, inner);
                        c = Color.Lerp(new Color(0.46f, 0.045f, 0.05f), new Color(0.24f, 0.014f, 0.02f), thick);
                        c *= 0.93f + 0.14f * n1;
                        a = cover;
                    }
                    c.a = a;
                    px[(oy + y) * size + ox + x] = c;
                }
        }

        /// <summary>Value noise in [0, 1].</summary>
        private static float Noise(float x, float y)
        {
            int ix = Mathf.FloorToInt(x), iy = Mathf.FloorToInt(y);
            float fx = x - ix, fy = y - iy;
            fx = fx * fx * (3f - 2f * fx);
            fy = fy * fy * (3f - 2f * fy);
            float a = Hash(ix, iy), b = Hash(ix + 1, iy), c = Hash(ix, iy + 1), d = Hash(ix + 1, iy + 1);
            return Mathf.Lerp(Mathf.Lerp(a, b, fx), Mathf.Lerp(c, d, fx), fy);
        }

        private static float Hash(int x, int y)
        {
            unchecked
            {
                uint h = (uint)(x * 374761393 + y * 668265263);
                h = (h ^ (h >> 13)) * 1274126177u;
                return ((h ^ (h >> 16)) & 0xffffff) / 16777215f;
            }
        }
    }
}
