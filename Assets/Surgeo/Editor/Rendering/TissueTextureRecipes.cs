using System;
using static Surgeo.Editor.Rendering.ProceduralTextures;

namespace Surgeo.Editor.Rendering
{
    /// <summary>
    /// Procedural, tileable textures for the Surgeo/Tissue shader and the operating room. Plain C# (no UnityEngine):
    /// TissueMaterialLibrary writes the results as PNG assets, and the same code can be run outside Unity to look at
    /// the images. One tile covers 1 / TextureScale metres (about 7 cm with the default 14 tiles per metre), so a
    /// lattice period of 48 per tile means features about 1.5 mm apart.
    ///
    /// The colours are artistic choices meant to look plausible under the operating room lights, not measured tissue
    /// reflectance. Every texture is RGBA8, row major, bottom row first (Unity's Texture2D order).
    ///   albedo: sRGB colour.
    ///   mask (linear): R relief height, G smoothness variation (0.5 = none), B cavity occlusion (1 = open),
    ///   A vessel mask.
    /// </summary>
    public static class TissueTextureRecipes
    {
        /// <summary>Version of the recipes: a change makes TissueMaterialLibrary write every set again (2: softer fat lobules).</summary>
        public const int Version = 2;

        /// <summary>Texture sets (recipes). Several material looks can share one set with a different tint.</summary>
        public static readonly string[] TissueNames = { "Liver", "Kidney", "Skin", "Muscle", "Fat", "Brain", "Mucosa", "Tendon", "Cartilage", "Bone", "Vessel", "Nerve", "Bowel", "Spleen", "Gland" };

        public sealed class TextureSet
        {
            public int Size;
            public byte[] Albedo;
            public byte[] Mask;
        }

        struct Rgb
        {
            public float R, G, B;
            public Rgb(float r, float g, float b) { R = r; G = g; B = b; }
            public static Rgb S(int r, int g, int b) => new Rgb(r / 255f, g / 255f, b / 255f);
            public static Rgb Mix(Rgb a, Rgb b, float t) { t = Clamp01(t); return new Rgb(a.R + (b.R - a.R) * t, a.G + (b.G - a.G) * t, a.B + (b.B - a.B) * t); }
            public Rgb Scale(float k) => new Rgb(R * k, G * k, B * k);
        }

        delegate void Pixel(float u, float v, out Rgb albedo, out float height, out float smooth, out float cavity, out float vessel);

        public static TextureSet Generate(string tissue, int size)
        {
            Pixel p = tissue switch
            {
                "Liver" => Liver,
                "Kidney" => Kidney,
                "Skin" => Skin,
                "Muscle" => Muscle,
                "Fat" => Fat,
                "Brain" => Brain,
                "Mucosa" => Mucosa,
                "Tendon" => Tendon,
                "Cartilage" => Cartilage,
                "Bone" => Bone,
                "Vessel" => Vessel,
                "Nerve" => Nerve,
                "Bowel" => Bowel,
                "Spleen" => Spleen,
                "Gland" => Gland,
                _ => Mucosa
            };
            var set = new TextureSet { Size = size, Albedo = new byte[size * size * 4], Mask = new byte[size * size * 4] };
            for (int y = 0; y < size; y++)
            {
                float v = (y + 0.5f) / size;
                for (int x = 0; x < size; x++)
                {
                    float u = (x + 0.5f) / size;
                    p(u, v, out Rgb c, out float h, out float sm, out float cav, out float ves);
                    int i = (y * size + x) * 4;
                    set.Albedo[i] = ToByte(c.R); set.Albedo[i + 1] = ToByte(c.G); set.Albedo[i + 2] = ToByte(c.B); set.Albedo[i + 3] = 255;
                    set.Mask[i] = ToByte(h); set.Mask[i + 1] = ToByte(sm); set.Mask[i + 2] = ToByte(cav); set.Mask[i + 3] = ToByte(ves);
                }
            }
            return set;
        }

        // ------------------------------------------------------------------ tissues

        // Liver: dark red brown under a glossy capsule; the hexagonal lobules (1 to 2 mm) show faintly, with mottling
        // and a few capsular vessels.
        static void Liver(float u, float v, out Rgb c, out float h, out float sm, out float cav, out float ves)
        {
            Worley(u, v, 44, 11, 0.85f, out float f1, out float f2, out float id);
            float border = 1f - Smooth(0.0f, 0.12f, f2 - f1);
            float mottle = Fbm(u, v, 5, 4, 12);
            float fine = Fbm(u, v, 64, 2, 13);
            c = Rgb.Mix(Rgb.S(124, 46, 40), Rgb.S(100, 34, 30), border * 0.5f);
            c = c.Scale(1f + mottle * 0.12f + (id - 0.5f) * 0.08f + fine * 0.04f);
            float patch = Smooth(-0.1f, 0.4f, Fbm(u, v, 3, 2, 16));
            ves = Clamp01(VesselNetwork(u, v, 3, 14, 0.0035f, 0.12f, 0.5f) * 0.85f + VesselNetwork(u, v, 8, 15, 0.0018f, 0.1f, 0.42f) * 0.6f * patch);
            h = Clamp01(0.55f + (0.45f - f1) * 0.5f - border * 0.25f + fine * 0.05f - ves * 0.1f);
            sm = Clamp01(0.5f + mottle * 0.25f - border * 0.1f);
            cav = 1f - border * 0.25f;
        }

        // Kidney: smoother and more uniform than liver, deep red brown capsule with fine vessels.
        static void Kidney(float u, float v, out Rgb c, out float h, out float sm, out float cav, out float ves)
        {
            float mottle = Fbm(u, v, 4, 5, 21);
            float fine = Fbm(u, v, 48, 3, 22);
            c = Rgb.S(112, 38, 34).Scale(1f + mottle * 0.1f + fine * 0.05f);
            ves = Clamp01(VesselNetwork(u, v, 4, 23, 0.003f, 0.12f, 0.48f) * 0.7f + VesselNetwork(u, v, 10, 24, 0.0016f, 0.1f, 0.42f) * 0.45f);
            h = Clamp01(0.5f + fine * 0.25f + mottle * 0.1f);
            sm = Clamp01(0.55f + mottle * 0.2f);
            cav = 1f - Clamp01(-fine) * 0.2f;
        }

        // Skin: a mid skin tone (tint the material for other tones), fine pores, criss-cross wrinkles, blotches of
        // redness. Skin is much drier than internal tissue; the material sets a thin wet film.
        static void Skin(float u, float v, out Rgb c, out float h, out float sm, out float cav, out float ves)
        {
            Worley(u, v, 150, 31, 0.9f, out float f1, out _, out float id);
            float pore = 1f - Smooth(0.06f, 0.2f, f1);
            float wrinkleA = Ridged(u, v, 14, 3, 32);
            float wrinkleB = Ridged(v, u, 22, 3, 33);
            float crease = Clamp01(Smooth(0.72f, 0.95f, wrinkleA) * 0.7f + Smooth(0.75f, 0.97f, wrinkleB) * 0.5f);
            float blotch = Fbm(u, v, 4, 4, 34);
            float tone = Fbm(u, v, 24, 3, 35);
            c = Rgb.S(212, 158, 134);
            c = Rgb.Mix(c, Rgb.S(205, 128, 112), Clamp01(blotch * 0.8f + 0.25f));
            c = c.Scale(1f + tone * 0.04f - pore * 0.12f - crease * 0.06f);
            ves = 0f;
            h = Clamp01(0.6f + tone * 0.05f - pore * 0.35f - crease * 0.3f);
            sm = Clamp01(0.5f + tone * 0.2f - pore * 0.3f + (id - 0.5f) * 0.1f);
            cav = 1f - Clamp01(pore * 0.6f + crease * 0.4f);
        }

        // Skeletal muscle: fibres along u in fascicles, lighter connective tissue between fascicles, a few vessels.
        static void Muscle(float u, float v, out Rgb c, out float h, out float sm, out float cav, out float ves)
        {
            float fibres = FbmAniso(u, v, 1, 200, 3, 41);
            float band = Frac(v * 12f + Fbm(u, v, 2, 2, 42) * 0.25f);
            float seam = (1f - Smooth(0f, 0.0028f, MathF.Min(band, 1f - band) / 12f)) * Smooth(-0.3f, 0.2f, Fbm(u, v, 3, 2, 45));
            float mottle = Fbm(u, v, 4, 3, 43);
            c = Rgb.S(150, 38, 40).Scale(1f + fibres * 0.12f + mottle * 0.08f);
            c = Rgb.Mix(c, Rgb.S(188, 108, 104), seam * 0.45f);
            ves = Clamp01(VesselNetwork(u, v, 3, 44, 0.0025f, 0.08f, 0.25f) * 0.5f);
            h = Clamp01(0.5f + fibres * 0.3f - seam * 0.2f);
            sm = Clamp01(0.45f + fibres * 0.2f + seam * 0.15f);
            cav = 1f - seam * 0.3f;
        }

        // Fat: soft yellow lobules of two sizes (about 8 and 3 mm, irregular), only faintly outlined by thin septa: the
        // lobules show as low domes (relief and shading) and slight changes of tone, not as a mosaic of outlines. The
        // small vessels are drawn by the shader (_SurgeoVessels) and a few here.
        static void Fat(float u, float v, out Rgb c, out float h, out float sm, out float cav, out float ves)
        {
            float wu = u + Fbm(u, v, 3, 3, 51) * 0.09f, wv = v + Fbm(u + 0.5f, v, 3, 3, 52) * 0.09f;
            Worley(Frac(wu), Frac(wv), 9, 53, 1f, out float f1, out float f2, out float id);
            Worley(Frac(wu * 2f + 0.37f), Frac(wv * 2f + 0.61f), 11, 57, 1f, out float g1, out float g2, out float id2);
            float edgeL = f2 - f1, edgeS = (g2 - g1) * 1.3f;
            float septum = Math.Max(1f - Smooth(0f, 0.035f, edgeL), 0.35f * (1f - Smooth(0f, 0.03f, edgeS)));
            float dome = Smooth(0f, 0.5f, edgeL) * 0.6f + Smooth(0f, 0.45f, edgeS) * 0.4f;
            float grain = Fbm(u, v, 48, 2, 55);
            float tone = Fbm(u, v, 3, 3, 56);
            Rgb gold = Rgb.S(230, 186, 92), pale = Rgb.S(238, 206, 128);
            c = Rgb.Mix(gold, pale, 0.5f + tone * 0.9f + (id - 0.5f) * 0.35f + (id2 - 0.5f) * 0.2f);
            c = c.Scale(0.9f + dome * 0.12f + grain * 0.03f);
            c = Rgb.Mix(c, Rgb.S(214, 150, 112), septum * 0.17f);
            ves = Clamp01(VesselNetwork(u, v, 4, 54, 0.0018f, 0.1f, 0.3f) * 0.45f);
            h = Clamp01(0.3f + dome * 0.6f + grain * 0.05f);
            sm = Clamp01(0.55f + dome * 0.3f - septum * 0.2f);
            cav = 1f - septum * 0.25f;
        }

        // Brain surface: pinkish grey with the vessels of the pia running over it.
        static void Brain(float u, float v, out Rgb c, out float h, out float sm, out float cav, out float ves)
        {
            float mottle = Fbm(u, v, 5, 4, 61);
            float fine = Fbm(u, v, 40, 3, 62);
            c = Rgb.S(204, 164, 154).Scale(1f + mottle * 0.07f + fine * 0.03f);
            ves = Clamp01(VesselNetwork(u, v, 2, 63, 0.005f, 0.15f, 0.45f) + VesselNetwork(u, v, 5, 64, 0.0028f, 0.12f, 0.4f) * 0.8f + VesselNetwork(u, v, 12, 65, 0.0015f, 0.1f, 0.35f) * 0.45f);
            h = Clamp01(0.5f + fine * 0.2f + ves * 0.15f);
            sm = Clamp01(0.5f + mottle * 0.2f);
            cav = 1f - Clamp01(-mottle) * 0.2f;
        }

        // Mucosa and generic soft tissue: pink with soft folds and fine vessels.
        static void Mucosa(float u, float v, out Rgb c, out float h, out float sm, out float cav, out float ves)
        {
            float folds = Ridged(u, v, 5, 3, 71);
            float fine = Fbm(u, v, 36, 3, 72);
            float mottle = Fbm(u, v, 4, 3, 73);
            c = Rgb.S(212, 128, 120).Scale(1f + mottle * 0.1f + fine * 0.04f - (1f - folds) * 0.1f);
            ves = Clamp01(VesselNetwork(u, v, 4, 74, 0.0028f, 0.12f, 0.4f) * 0.6f + VesselNetwork(u, v, 10, 75, 0.0016f, 0.1f, 0.35f) * 0.4f);
            h = Clamp01(folds * 0.7f + fine * 0.1f + 0.1f);
            sm = Clamp01(0.55f + mottle * 0.2f);
            cav = 0.75f + folds * 0.25f;
        }

        // Tendon and fascia: silvery white collagen fibres along u.
        static void Tendon(float u, float v, out Rgb c, out float h, out float sm, out float cav, out float ves)
        {
            float fibres = FbmAniso(u, v, 2, 260, 3, 81);
            float wave = FbmAniso(u, v, 6, 40, 2, 82);
            c = Rgb.S(230, 222, 206).Scale(1f + fibres * 0.06f + wave * 0.03f);
            ves = 0f;
            h = Clamp01(0.5f + fibres * 0.3f + wave * 0.1f);
            sm = Clamp01(0.6f + fibres * 0.2f);
            cav = 1f - Clamp01(-fibres) * 0.15f;
        }

        // Cartilage: smooth bluish white, faintly translucent looking.
        static void Cartilage(float u, float v, out Rgb c, out float h, out float sm, out float cav, out float ves)
        {
            float mottle = Fbm(u, v, 4, 4, 91);
            float fine = Fbm(u, v, 32, 3, 92);
            c = Rgb.S(214, 220, 224).Scale(1f + mottle * 0.05f + fine * 0.02f);
            ves = 0f;
            h = Clamp01(0.5f + fine * 0.15f);
            sm = Clamp01(0.6f + mottle * 0.15f);
            cav = 1f;
        }

        // Bone: ivory with fine pores.
        static void Bone(float u, float v, out Rgb c, out float h, out float sm, out float cav, out float ves)
        {
            Worley(u, v, 90, 101, 0.9f, out float f1, out _, out _);
            float pit = 1f - Smooth(0.05f, 0.2f, f1);
            float mottle = Fbm(u, v, 5, 4, 102);
            c = Rgb.S(226, 214, 186).Scale(1f + mottle * 0.07f - pit * 0.2f);
            ves = 0f;
            h = Clamp01(0.6f + mottle * 0.1f - pit * 0.4f);
            sm = Clamp01(0.4f + mottle * 0.2f - pit * 0.2f);
            cav = 1f - pit * 0.5f;
        }

        // Blood vessel wall: pale pinkish cream with fine lengthwise fibres and tiny vessels of the wall (vasa
        // vasorum). Arteries use it nearly as it is; veins tint it towards the dark blood that shows through their thin
        // wall.
        static void Vessel(float u, float v, out Rgb c, out float h, out float sm, out float cav, out float ves)
        {
            float fibres = FbmAniso(u, v, 2, 180, 3, 111);
            float mottle = Fbm(u, v, 5, 3, 112);
            float fine = Fbm(u, v, 40, 2, 113);
            c = Rgb.S(226, 188, 176).Scale(1f + fibres * 0.05f + mottle * 0.07f + fine * 0.03f);
            ves = Clamp01(VesselNetwork(u, v, 6, 114, 0.0018f, 0.1f, 0.3f) * 0.6f);
            h = Clamp01(0.5f + fibres * 0.2f + fine * 0.1f);
            sm = Clamp01(0.6f + mottle * 0.15f + fibres * 0.1f);
            cav = 1f - Clamp01(-fine) * 0.1f;
        }

        // Nerve: pale yellowish white cord of parallel fascicles with thin lighter seams and a few small vessels.
        static void Nerve(float u, float v, out Rgb c, out float h, out float sm, out float cav, out float ves)
        {
            float fibres = FbmAniso(u, v, 1, 220, 3, 121);
            float band = Frac(v * 9f + Fbm(u, v, 3, 3, 122) * 0.9f);
            float seam = (1f - Smooth(0f, 0.06f, MathF.Min(band, 1f - band))) * Smooth(-0.2f, 0.3f, Fbm(u, v, 3, 2, 125));
            float mottle = Fbm(u, v, 4, 3, 123);
            c = Rgb.S(232, 216, 176).Scale(1f + fibres * 0.08f + mottle * 0.05f - seam * 0.05f);
            ves = Clamp01(VesselNetwork(u, v, 4, 124, 0.0016f, 0.08f, 0.3f) * 0.5f);
            h = Clamp01(0.55f + fibres * 0.2f - seam * 0.3f);
            sm = Clamp01(0.55f + fibres * 0.15f);
            cav = 1f - seam * 0.3f;
        }

        // Bowel and stomach serosa: glossy pink with a dense subserosal vessel network, faint circular folds showing
        // through and a few small patches of fat.
        static void Bowel(float u, float v, out Rgb c, out float h, out float sm, out float cav, out float ves)
        {
            float mottle = Fbm(u, v, 4, 4, 131);
            float fine = Fbm(u, v, 36, 2, 132);
            float fold = 0.5f + 0.5f * MathF.Sin((v * 18f + Fbm(u, v, 3, 2, 133) * 0.6f) * MathF.PI * 2f);
            float fat = Smooth(0.25f, 0.45f, Fbm(u, v, 3, 3, 134));
            c = Rgb.S(214, 128, 116).Scale(1f + mottle * 0.1f + fine * 0.03f - fold * 0.05f);
            c = Rgb.Mix(c, Rgb.S(226, 184, 110), fat * 0.55f);
            ves = Clamp01(VesselNetwork(u, v, 3, 135, 0.004f, 0.12f, 0.55f) + VesselNetwork(u, v, 8, 136, 0.002f, 0.1f, 0.5f) * 0.7f);
            h = Clamp01(0.45f + fold * 0.15f + fine * 0.1f + fat * 0.15f + ves * 0.1f);
            sm = Clamp01(0.6f + mottle * 0.15f);
            cav = 1f - (1f - fold) * 0.12f;
        }

        // Spleen: deep purplish red capsule, fine pale speckles of the white pulp showing through, mottled.
        static void Spleen(float u, float v, out Rgb c, out float h, out float sm, out float cav, out float ves)
        {
            Worley(u, v, 70, 141, 0.9f, out float f1, out _, out float id);
            float speck = (1f - Smooth(0.08f, 0.22f, f1)) * Smooth(0.55f, 0.8f, id);
            float mottle = Fbm(u, v, 5, 4, 142);
            float fine = Fbm(u, v, 48, 2, 143);
            c = Rgb.S(118, 40, 58).Scale(1f + mottle * 0.12f + fine * 0.04f);
            c = Rgb.Mix(c, Rgb.S(170, 100, 110), speck * 0.4f);
            ves = Clamp01(VesselNetwork(u, v, 4, 144, 0.0026f, 0.12f, 0.4f) * 0.5f);
            h = Clamp01(0.5f + fine * 0.15f + speck * 0.1f);
            sm = Clamp01(0.55f + mottle * 0.2f);
            cav = 1f - Clamp01(-mottle) * 0.15f;
        }

        // Gland (pancreas, salivary, thyroid, adrenal, prostate, thymus, testis): small lobules of slightly different
        // tan pink, separated by paler, yellower connective tissue septa.
        static void Gland(float u, float v, out Rgb c, out float h, out float sm, out float cav, out float ves)
        {
            float wu = u + Fbm(u, v, 5, 3, 151) * 0.05f, wv = v + Fbm(u + 0.4f, v, 5, 3, 152) * 0.05f;
            Worley(Frac(wu), Frac(wv), 20, 153, 1f, out float f1, out float f2, out float id);
            float edge = f2 - f1;
            float septum = 1f - Smooth(0f, 0.12f, edge);
            float dome = Smooth(0f, 0.6f, edge);
            float mottle = Fbm(u, v, 4, 3, 154);
            float grain = Fbm(u, v, 64, 2, 156);
            c = Rgb.S(204, 142, 118).Scale(0.92f + (id - 0.5f) * 0.06f + mottle * 0.06f + dome * 0.1f + grain * 0.03f);
            c = Rgb.Mix(c, Rgb.S(222, 188, 146), septum * 0.3f);
            ves = Clamp01(VesselNetwork(u, v, 4, 155, 0.002f, 0.1f, 0.35f) * 0.5f);
            h = Clamp01(0.3f + dome * 0.5f + mottle * 0.05f);
            sm = Clamp01(0.45f + dome * 0.25f - septum * 0.2f);
            cav = 1f - septum * 0.45f;
        }

        // ------------------------------------------------------------------ operating room

        /// <summary>Brushed stainless steel: albedo, normal map and URP metallic/smoothness map (R metallic, A smoothness).</summary>
        public static void BrushedSteel(int size, out byte[] albedo, out byte[] normal, out byte[] metallicGloss)
        {
            var height = new float[size * size];
            albedo = new byte[size * size * 4];
            metallicGloss = new byte[size * size * 4];
            for (int y = 0; y < size; y++)
                for (int x = 0; x < size; x++)
                {
                    float u = (x + 0.5f) / size, v = (y + 0.5f) / size;
                    float brush = FbmAniso(u, v, 2, 512, 2, 201);
                    float smudge = Fbm(u, v, 3, 3, 202);
                    int i = y * size + x;
                    height[i] = brush;
                    float a = 0.7f + brush * 0.04f + smudge * 0.03f;
                    albedo[i * 4] = ToByte(a); albedo[i * 4 + 1] = ToByte(a * 1.01f); albedo[i * 4 + 2] = ToByte(a * 1.03f); albedo[i * 4 + 3] = 255;
                    metallicGloss[i * 4] = 255; metallicGloss[i * 4 + 1] = 0; metallicGloss[i * 4 + 2] = 0;
                    metallicGloss[i * 4 + 3] = ToByte(0.74f + smudge * 0.08f + brush * 0.03f);
                }
            normal = HeightToNormalMap(height, size, 0.6f);
        }

        /// <summary>Surgical drape: blue green woven fabric, albedo and normal map.</summary>
        public static void Drape(int size, out byte[] albedo, out byte[] normal)
        {
            var height = new float[size * size];
            albedo = new byte[size * size * 4];
            const int threads = 128;
            for (int y = 0; y < size; y++)
                for (int x = 0; x < size; x++)
                {
                    float u = (x + 0.5f) / size, v = (y + 0.5f) / size;
                    float tu = MathF.Sin(u * threads * MathF.PI * 2f), tv = MathF.Sin(v * threads * MathF.PI * 2f);
                    bool over = ((int)(u * threads) + (int)(v * threads)) % 2 == 0;
                    float weave = over ? MathF.Abs(tu) : MathF.Abs(tv);
                    float fuzz = Fbm(u, v, 64, 2, 211);
                    float stain = Fbm(u, v, 3, 3, 212);
                    int i = y * size + x;
                    height[i] = weave * 0.8f + fuzz * 0.2f;
                    var c = Rgb.S(38, 108, 122).Scale(0.9f + weave * 0.15f + fuzz * 0.05f + stain * 0.03f);
                    albedo[i * 4] = ToByte(c.R); albedo[i * 4 + 1] = ToByte(c.G); albedo[i * 4 + 2] = ToByte(c.B); albedo[i * 4 + 3] = 255;
                }
            normal = HeightToNormalMap(height, size, 1.5f);
        }

        /// <summary>
        /// Cotton gauze: an open plain weave (16 threads a side per tile; the swab tiles it about 0.75 mm a thread),
        /// white fuzzy threads over the darker gaps where the layers under it show, albedo and normal map.
        /// </summary>
        public static void Gauze(int size, out byte[] albedo, out byte[] normal)
        {
            var height = new float[size * size];
            albedo = new byte[size * size * 4];
            const int threads = 16;
            for (int y = 0; y < size; y++)
                for (int x = 0; x < size; x++)
                {
                    float u = (x + 0.5f) / size, v = (y + 0.5f) / size;
                    // Distance to the nearest warp and weft thread (in thread pitches), wobbling a little along them.
                    float wu = u * threads + 0.08f * Fbm(v, u, 6, 2, 231), wv = v * threads + 0.08f * Fbm(u, v, 6, 2, 232);
                    float du = MathF.Abs(wu - MathF.Round(wu)), dv = MathF.Abs(wv - MathF.Round(wv));
                    float warp = 1f - Smooth(0.12f, 0.2f, du), weft = 1f - Smooth(0.12f, 0.2f, dv);
                    bool over = ((int)MathF.Round(wu) + (int)MathF.Round(wv)) % 2 == 0;
                    float thread = MathF.Max(warp * (over ? 1f : 0.8f), weft * (over ? 0.8f : 1f));
                    float fuzz = Fbm(u, v, 48, 2, 233);
                    int i = y * size + x;
                    height[i] = thread * (0.8f + 0.2f * fuzz);
                    float lit = 0.68f + 0.26f * thread + 0.06f * fuzz;
                    var c = Rgb.S(236, 234, 226).Scale(lit);
                    albedo[i * 4] = ToByte(c.R); albedo[i * 4 + 1] = ToByte(c.G); albedo[i * 4 + 2] = ToByte(c.B); albedo[i * 4 + 3] = 255;
                }
            normal = HeightToNormalMap(height, size, 2.5f);
        }

        /// <summary>Operating room floor: speckled sheet vinyl, albedo, normal map and metallic/smoothness map.</summary>
        public static void Floor(int size, out byte[] albedo, out byte[] normal, out byte[] metallicGloss)
        {
            var height = new float[size * size];
            albedo = new byte[size * size * 4];
            metallicGloss = new byte[size * size * 4];
            for (int y = 0; y < size; y++)
                for (int x = 0; x < size; x++)
                {
                    float u = (x + 0.5f) / size, v = (y + 0.5f) / size;
                    Worley(u, v, 96, 221, 1f, out float f1, out _, out float id);
                    float speck = 1f - Smooth(0.08f, 0.16f, f1);
                    float cloud = Fbm(u, v, 4, 4, 222);
                    int i = y * size + x;
                    height[i] = cloud * 0.2f + speck * 0.1f;
                    var c = Rgb.S(128, 138, 134).Scale(1f + cloud * 0.05f);
                    if (speck > 0.5f) c = id < 0.5f ? Rgb.S(90, 96, 94) : Rgb.S(196, 202, 198);
                    albedo[i * 4] = ToByte(c.R); albedo[i * 4 + 1] = ToByte(c.G); albedo[i * 4 + 2] = ToByte(c.B); albedo[i * 4 + 3] = 255;
                    metallicGloss[i * 4] = 0; metallicGloss[i * 4 + 1] = 0; metallicGloss[i * 4 + 2] = 0;
                    metallicGloss[i * 4 + 3] = ToByte(0.55f + cloud * 0.1f);
                }
            normal = HeightToNormalMap(height, size, 0.8f);
        }
    }
}
