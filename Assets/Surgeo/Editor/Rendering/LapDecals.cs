using UnityEngine;

namespace Surgeo.Editor.Rendering
{
    /// <summary>
    /// HDRP decal materials for the laparoscopic port sites: a fresh skin incision (a dark red slit with a thin blood
    /// edge and a little wet blood round it) and a closed one (the line with blue nylon stitches across it). Textures
    /// are drawn here (signed distances, no image files), 256 by 128, the incision along the long side.
    /// </summary>
    public static class LapDecals
    {
        public static Material Incision(string folder)
        {
            SurgeoEditorUtil.EnsureFolder(folder);
            Texture2D t = Draw(false);
            Texture2D saved = BloodStainMaterials.SaveTexture(t, folder + "/PortIncision.png");
            return BloodStainMaterials.Decal(folder + "/PortIncision.mat", saved, 0.85f, true);
        }

        public static Material Closure(string folder)
        {
            SurgeoEditorUtil.EnsureFolder(folder);
            Texture2D t = Draw(true);
            Texture2D saved = BloodStainMaterials.SaveTexture(t, folder + "/PortClosure.png");
            return BloodStainMaterials.Decal(folder + "/PortClosure.mat", saved, 0.45f, true);
        }

        static Texture2D Draw(bool closed)
        {
            const int w = 256, h = 128;
            var tex = new Texture2D(w, h, TextureFormat.RGBA32, true);
            var px = new Color[w * h];
            var rnd = new System.Random(closed ? 11 : 7);
            float Noise(float x, float y) => Mathf.PerlinNoise(x * 0.06f + 13.1f, y * 0.06f + 3.7f);
            for (int y = 0; y < h; y++)
                for (int x = 0; x < w; x++)
                {
                    // u along the incision (-1..1), v across (-1..1), the slit half width shrinking to the ends.
                    float u = (x + 0.5f) / w * 2f - 1f, v = (y + 0.5f) / h * 2f - 1f;
                    float along = Mathf.Clamp01(1f - u * u);
                    float half = (closed ? 0.03f : 0.11f) * Mathf.Sqrt(along) * (0.85f + 0.3f * Noise(x, y));
                    float d = Mathf.Abs(v) - half; // < 0 inside the slit
                    Color c = new Color(0f, 0f, 0f, 0f);
                    if (!closed)
                    {
                        // Inside: dark red wound (fat and blood); the edge: a red rim; round it a thin wet smear.
                        if (d < 0f) c = Color.Lerp(new Color(0.22f, 0.02f, 0.03f, 1f), new Color(0.45f, 0.06f, 0.05f, 1f), Mathf.Clamp01(-d / 0.06f) * 0.6f);
                        else
                        {
                            float rim = Mathf.Clamp01(1f - d / 0.12f);
                            float smear = Mathf.Clamp01(1f - d / 0.35f) * Noise(x * 1.7f, y * 1.3f) * along;
                            float a = Mathf.Max(rim * rim * 0.9f, smear * 0.45f);
                            c = new Color(0.42f, 0.05f, 0.05f, a * along);
                        }
                    }
                    else
                    {
                        // A thin dark line with a faint red edge.
                        float line = Mathf.Clamp01(1f - Mathf.Max(0f, d) / 0.05f) * along;
                        c = new Color(0.30f, 0.08f, 0.07f, line * 0.85f);
                        // Three interrupted stitches across (blue nylon), each a short bar with knots.
                        for (int k = -1; k <= 1; k++)
                        {
                            float cx = k * 0.42f;
                            float du = Mathf.Abs(u - cx), dv = Mathf.Abs(v);
                            if (du < 0.025f && dv < 0.55f) c = new Color(0.05f, 0.08f, 0.25f, 1f);
                            if (Mathf.Abs(u - (cx + 0.04f)) < 0.04f && Mathf.Abs(v - 0.58f) < 0.06f) c = new Color(0.04f, 0.06f, 0.2f, 1f);
                        }
                    }
                    px[y * w + x] = c;
                }
            tex.SetPixels(px);
            tex.Apply(true, false);
            return tex;
        }

        /// <summary>
        /// The liver's raw surface where the gall bladder has been taken off its bed: dark red liver with brown and black
        /// coagulated streaks along the hook's strokes and a ragged edge (alpha), 256 by 512, the bed's length along v.
        /// </summary>
        public static Material LiverBed(string folder)
        {
            SurgeoEditorUtil.EnsureFolder(folder);
            const int w = 256, h = 512;
            var tex = new Texture2D(w, h, TextureFormat.RGBA32, true);
            var px = new Color[w * h];
            for (int y = 0; y < h; y++)
                for (int x = 0; x < w; x++)
                {
                    float u = (x + 0.5f) / w * 2f - 1f, v = (y + 0.5f) / h * 2f - 1f;
                    float n = Mathf.PerlinNoise(x * 0.05f + 3.3f, y * 0.05f + 1.7f);
                    float edge = Mathf.Sqrt(u * u + Mathf.Pow(Mathf.Abs(v), 2.4f)) + (n - 0.5f) * 0.25f;
                    float a = Mathf.Clamp01((1f - edge) / 0.12f);
                    // Strokes of the hook: streaks across the bed, coagulated brown to black.
                    float streak = Mathf.PerlinNoise(x * 0.02f + 9.1f, y * 0.35f + 4.2f);
                    float burn = Mathf.Clamp01((streak - 0.55f) * 3.5f);
                    Color raw = Color.Lerp(new Color(0.30f, 0.05f, 0.04f), new Color(0.42f, 0.10f, 0.07f), n);
                    Color c = Color.Lerp(raw, Color.Lerp(new Color(0.32f, 0.20f, 0.12f), new Color(0.06f, 0.04f, 0.03f), burn * burn), burn * 0.85f);
                    c.a = a * 0.95f;
                    px[y * w + x] = c;
                }
            tex.SetPixels(px);
            tex.Apply(true, false);
            Texture2D saved = BloodStainMaterials.SaveTexture(tex, folder + "/LiverBed.png");
            return BloodStainMaterials.Decal(folder + "/LiverBed.mat", saved, 0.55f, true);
        }
    }
}
