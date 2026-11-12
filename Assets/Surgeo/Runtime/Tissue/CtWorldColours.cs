using System;
using System.Collections.Generic;
using System.IO;
using UnityEngine;
using Debug = UnityEngine.Debug;

namespace Surgeo.Runtime
{
    /// <summary>
    /// The CT patient's tissue for the dissect world's splats: -surgeo-dissect-world-ct [case] (default s1086_body).
    /// Each organ of the CT patient has a volume (Resources/Surgeo/CtSplat/CASE/CT_layer.bytes, written by
    /// Tools/CtSplat/export_unity.py: signed distance, tissue id and CT shade a voxel). For a splat at rest the colour is
    /// the tissue there (the wall, the bile, the bowel contents, the vessels grown in the liver) times its CT shade, so a
    /// cut shows what the CT has inside. The volume is placed on the organ's mesh by the same bounds fit CtSplatOrgan uses
    /// (catalog metres = (x, z, y) * 0.001 of the volume's millimetres, one scale and an offset, checked against the mesh).
    /// Colours are tints of the organ's base colour (the splat material's _SurgeoSplat 2 mode: albedo x vertex colour x
    /// gain), so the organ's own textures and wetness stay.
    /// </summary>
    public sealed class CtWorldColours
    {
        public static bool On => SurgeoCommandLine.Has("-surgeo-dissect-world-ct");
        static string Case
        {
            get { string s = SurgeoCommandLine.RawValue("-surgeo-dissect-world-ct"); return string.IsNullOrEmpty(s) || s.StartsWith("-") ? "s1086_body" : s; }
        }

        // the CT layers by the start of the part's name in the CT patient catalog
        static readonly (string layer, string english)[] Layers =
        {
            ("liver", "Liver (CT"), ("gallbladder", "Gall bladder"), ("stomach", "Stomach (CT"), ("duodenum", "Duodenum (CT"),
            ("pancreas", "Pancreas (CT"), ("spleen", "Spleen (CT"), ("kidney_left", "Left kidney (CT"), ("kidney_right", "Right kidney (CT"),
            ("adrenal_gland_left", "Left adrenal gland (CT"), ("adrenal_gland_right", "Right adrenal gland (CT"),
            ("colon", "Colon (CT"), ("small_bowel", "Small bowel (CT"),
        };
        // tissue palette (sRGB), index = material id of ct2splat.py (same as CtSplatOrgan)
        static readonly Color32[] Palette =
        {
            new Color32(0,0,0,255), new Color32(214,160,140,255), new Color32(236,200,110,255), new Color32(160,50,45,255),
            new Color32(215,175,150,255), new Color32(236,228,205,255), new Color32(170,70,55,255), new Color32(98,40,30,255),
            new Color32(70,12,20,255), new Color32(150,150,110,255), new Color32(55,75,20,255), new Color32(205,130,120,255),
            new Color32(120,95,50,255), new Color32(125,45,40,255), new Color32(90,30,35,255), new Color32(100,30,50,255),
            new Color32(220,170,130,255), new Color32(220,150,60,255), new Color32(175,35,35,255), new Color32(70,25,55,255),
            new Color32(215,140,140,255), new Color32(140,40,40,255), new Color32(90,8,12,255), new Color32(215,165,145,255),
            new Color32(230,210,120,255), new Color32(200,210,215,255), new Color32(235,225,190,255), new Color32(220,190,180,255),
            new Color32(180,90,80,255), new Color32(180,70,70,255), new Color32(215,185,170,255), new Color32(60,20,45,255),
        };
        const float MinGain = 4f;

        int _nx, _ny, _nz, _primary;
        Vector3 _origin; float _h;
        sbyte[] _sdf; byte[] _mat, _shade;
        float _s = 1f; Vector3 _t;           // frame = _s * catalog(m) + _t
        Vector3 _baseLin = Vector3.one;
        public string Layer { get; private set; }
        public float Gain { get; private set; } = MinGain;
        public float FitMm { get; private set; }

        /// <summary>The CT layer of a part (by name), or null.</summary>
        public static string LayerOf(string partName)
        {
            if (string.IsNullOrEmpty(partName)) return null;
            string bare = partName;
            if (bare.Length > 3 && bare[0] == 'F' && bare[1] == 'J' && char.IsDigit(bare[2])) { int sp = bare.IndexOf(' '); if (sp > 0) bare = bare.Substring(sp + 1); }
            if (bare.StartsWith("CT_")) { int sp = bare.IndexOf(' '); if (sp > 0) bare = bare.Substring(sp + 1); }
            foreach (var (l, e) in Layers) if (bare.StartsWith(e, StringComparison.Ordinal)) return l;
            return null;
        }

        /// <summary>
        /// The volume of a part, placed on its mesh. meshFrame: the mesh's vertices in the frame the splats' rest places
        /// are in (world or the world's own frame). baseColour: the organ material's _BaseColor (the tints are against it).
        /// Null when the part is not a CT organ, the volume is missing or the fit is off by more than 6 mm.
        /// </summary>
        public static CtWorldColours For(string partName, IList<Vector3> meshFrame, Color baseColour)
        {
            if (!On) return null;
            string layer = LayerOf(partName);
            if (layer == null || meshFrame == null || meshFrame.Count == 0) return null;
            TextAsset data = Resources.Load<TextAsset>("Surgeo/CtSplat/" + Case + "/CT_" + layer);
            if (data == null) { Debug.LogWarning("Surgeo: dissect world CT: no volume CT_" + layer + " for case " + Case + "."); return null; }
            var c = new CtWorldColours { Layer = layer };
            if (!c.Read(data.bytes)) { Debug.LogWarning("Surgeo: dissect world CT: bad volume CT_" + layer + "."); return null; }
            Color bl = baseColour.linear;
            c._baseLin = new Vector3(Mathf.Max(0.02f, bl.r), Mathf.Max(0.02f, bl.g), Mathf.Max(0.02f, bl.b));
            if (!c.Fit(meshFrame)) { Debug.LogWarning("Surgeo: dissect world CT: '" + partName + "' volume fit off by " + c.FitMm.ToString("0.0") + " mm; organ keeps its own colour."); return null; }
            c.Gain = c.GainFor();
            Debug.Log("Surgeo: dissect world CT: '" + partName + "' (" + layer + "): " + c._nx + "x" + c._ny + "x" + c._nz + " volume, fit " + c.FitMm.ToString("0.00") + " mm, scale " + c._s.ToString("0.####") + ", tint gain " + c.Gain.ToString("0.0") + ".");
            return c;
        }

        /// <summary>Packed RGBA8 tint (vertex colour) of the tissue at a rest place; n is the outward normal there (for surface splats, the tissue just inside).</summary>
        public uint ColourAt(Vector3 frame, Vector3 n, bool surface)
        {
            Vector3 u = FrameToVox(frame);
            Vector3 nv = new Vector3(n.x, n.z, n.y);
            if (nv.sqrMagnitude > 1e-12f) nv.Normalize();
            int m;
            if (surface)
            {
                // the organ's own tissue on its outside (run cw2: the bile and vessels just under the surface showed through as
                // blocks, a maze on the gall bladder and specks on the liver); what lies inside shows on the insides and cut faces
                m = _primary;
            }
            else m = MatAt(u);
            if (m == 0) m = NearestMat(u);
            if (m == 0) m = _primary;
            float shade = 0.88f + 0.24f * (ShadeAt(surface ? u - nv * 0.5f : u) - 0.5f);
            return Tint(m, shade);
        }

        /// <summary>The tissue id at a rest place (0 outside the volume's tissue).</summary>
        public int TissueAt(Vector3 frame) => MatAt(FrameToVox(frame));

        // ------------------------------------------------------------------ volume
        bool Read(byte[] b)
        {
            using var br = new BinaryReader(new MemoryStream(b));
            if (new string(br.ReadChars(4)) != "CTSP" || br.ReadInt32() != 1) return false;
            _nx = br.ReadInt32(); _ny = br.ReadInt32(); _nz = br.ReadInt32();
            _origin = new Vector3(br.ReadSingle(), br.ReadSingle(), br.ReadSingle());
            _h = br.ReadSingle(); _primary = br.ReadInt32();
            int nl = br.ReadInt32(); br.ReadBytes(nl);
            int n = _nx * _ny * _nz;
            byte[] raw = br.ReadBytes(n); _sdf = new sbyte[n]; Buffer.BlockCopy(raw, 0, _sdf, 0, n);
            _mat = br.ReadBytes(n); _shade = br.ReadBytes(n);
            return raw.Length == n && _mat.Length == n && _shade.Length == n;
        }

        int Vi(int i, int j, int k) => i + _nx * (j + _ny * k);
        Vector3 VoxToMm(Vector3 u) => _origin + u * _h;
        Vector3 MmToFrame(Vector3 mm) => _s * new Vector3(mm.x, mm.z, mm.y) * 0.001f + _t;
        Vector3 FrameToVox(Vector3 f)
        {
            Vector3 c = (f - _t) / (_s * 0.001f);
            return (new Vector3(c.x, c.z, c.y) - _origin) / _h;
        }

        int MatAt(Vector3 u)
        {
            int i = Mathf.RoundToInt(u.x), j = Mathf.RoundToInt(u.y), k = Mathf.RoundToInt(u.z);
            if (i < 0 || j < 0 || k < 0 || i >= _nx || j >= _ny || k >= _nz) return 0;
            return _mat[Vi(i, j, k)];
        }

        /// <summary>The nearest tissue within two voxels (a place a hair outside the CT organ's own surface).</summary>
        int NearestMat(Vector3 u)
        {
            int ci = Mathf.RoundToInt(u.x), cj = Mathf.RoundToInt(u.y), ck = Mathf.RoundToInt(u.z);
            int best = 0, bestD = int.MaxValue;
            for (int dk = -2; dk <= 2; dk++) for (int dj = -2; dj <= 2; dj++) for (int di = -2; di <= 2; di++)
            {
                int i = ci + di, j = cj + dj, k = ck + dk;
                if (i < 0 || j < 0 || k < 0 || i >= _nx || j >= _ny || k >= _nz) continue;
                int m = _mat[Vi(i, j, k)]; if (m == 0) continue;
                int d = di * di + dj * dj + dk * dk;
                if (d < bestD) { bestD = d; best = m; }
            }
            return best;
        }

        float ShadeAt(Vector3 u)
        {
            float x = Mathf.Clamp(u.x, 0, _nx - 1), y = Mathf.Clamp(u.y, 0, _ny - 1), z = Mathf.Clamp(u.z, 0, _nz - 1);
            int i = Mathf.Min((int)x, _nx - 2), j = Mathf.Min((int)y, _ny - 2), k = Mathf.Min((int)z, _nz - 2);
            float fx = x - i, fy = y - j, fz = z - k;
            float G(int a, int b, int c) => _shade[Vi(a, b, c)];
            return Mathf.Lerp(Mathf.Lerp(Mathf.Lerp(G(i, j, k), G(i + 1, j, k), fx), Mathf.Lerp(G(i, j + 1, k), G(i + 1, j + 1, k), fx), fy),
                              Mathf.Lerp(Mathf.Lerp(G(i, j, k + 1), G(i + 1, j, k + 1), fx), Mathf.Lerp(G(i, j + 1, k + 1), G(i + 1, j + 1, k + 1), fx), fy), fz) / 255f;
        }

        /// <summary>One scale and an offset that put the volume's surface on the mesh's bounds; the mean distance from volume surface points to the mesh is the check.</summary>
        bool Fit(IList<Vector3> mesh)
        {
            Vector3 lo = Vector3.positiveInfinity, hi = Vector3.negativeInfinity;
            var surf = new List<Vector3>(4096);
            for (int k = 0; k < _nz; k++) for (int j = 0; j < _ny; j++) for (int i = 0; i < _nx; i++)
            {
                int v = Vi(i, j, k);
                if (_sdf[v] > 0 || _sdf[v] < -16) continue;
                Vector3 mm = VoxToMm(new Vector3(i, j, k));
                Vector3 c = new Vector3(mm.x, mm.z, mm.y) * 0.001f;
                lo = Vector3.Min(lo, c); hi = Vector3.Max(hi, c);
                if (((i * 73856093) ^ (j * 19349663) ^ (k * 83492791)) % 97 == 0) surf.Add(mm);
            }
            if (surf.Count == 0) { FitMm = 999f; return false; }
            Vector3 mlo = Vector3.positiveInfinity, mhi = Vector3.negativeInfinity;
            foreach (Vector3 p in mesh) { mlo = Vector3.Min(mlo, p); mhi = Vector3.Max(mhi, p); }
            Vector3 vs = hi - lo, ms = mhi - mlo;
            _s = (ms.x / Mathf.Max(1e-6f, vs.x) + ms.y / Mathf.Max(1e-6f, vs.y) + ms.z / Mathf.Max(1e-6f, vs.z)) / 3f;
            float p10 = Mathf.Pow(10f, Mathf.Round(Mathf.Log10(Mathf.Max(1e-6f, _s))));
            if (Mathf.Abs(_s / p10 - 1f) < 0.1f) _s = p10;
            _t = (mlo + mhi) * 0.5f - _s * (lo + hi) * 0.5f;
            // check: volume surface points to the nearest mesh vertex, in mm of the volume
            double sum = 0; int n = 0;
            int stepV = Mathf.Max(1, mesh.Count / 6000);
            for (int a = 0; a < surf.Count && n < 300; a += Mathf.Max(1, surf.Count / 300), n++)
            {
                Vector3 l = MmToFrame(surf[a]); float best = float.MaxValue;
                for (int v = 0; v < mesh.Count; v += stepV) best = Mathf.Min(best, (mesh[v] - l).sqrMagnitude);
                sum += Mathf.Sqrt(best) / (_s * 0.001f);
            }
            FitMm = n > 0 ? (float)(sum / n) : 999f;
            return FitMm <= 6f;
        }

        float GainFor()
        {
            var seen = new bool[256];
            for (int v = 0; v < _mat.Length; v += 7) seen[_mat[v]] = true;
            float most = 1f;
            for (int m = 1; m < 256; m++)
            {
                if (!seen[m] || m == _primary || m >= Palette.Length) continue;
                Color32 p = Palette[m];
                most = Mathf.Max(most, Mathf.GammaToLinearSpace(p.r / 255f) / _baseLin.x, Mathf.GammaToLinearSpace(p.g / 255f) / _baseLin.y, Mathf.GammaToLinearSpace(p.b / 255f) / _baseLin.z);
            }
            return Mathf.Clamp(most * 1.15f, MinGain, 32f);
        }

        uint Tint(int m, float k)
        {
            Vector3 c;
            if (m == _primary) c = Vector3.one * (k / Gain);
            else
            {
                Color32 p = Palette[Mathf.Clamp(m, 0, Palette.Length - 1)];
                var lin = new Vector3(Mathf.GammaToLinearSpace(p.r / 255f), Mathf.GammaToLinearSpace(p.g / 255f), Mathf.GammaToLinearSpace(p.b / 255f));
                c = new Vector3(lin.x / _baseLin.x, lin.y / _baseLin.y, lin.z / _baseLin.z) * (k / Gain);
            }
            uint r = (uint)Mathf.Clamp(Mathf.RoundToInt(c.x * 255f), 0, 255), g = (uint)Mathf.Clamp(Mathf.RoundToInt(c.y * 255f), 0, 255), b = (uint)Mathf.Clamp(Mathf.RoundToInt(c.z * 255f), 0, 255);
            return r | (g << 8) | (b << 16) | (255u << 24);
        }
    }
}
