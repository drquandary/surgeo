using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using UnityEngine;
using UnityEngine.Profiling;
using UnityEngine.Rendering;
using UnityEngine.SceneManagement;
using Debug = UnityEngine.Debug;

namespace Surgeo.Runtime
{
    /// <summary>
    /// CT organs drawn straight from the CT as volumetric splats with their insides (Tools/CtSplat/ct2splat.py): every
    /// voxel of the organ carries the tissue that is really there (parenchyma, wall, lumen contents, bile, vessels,
    /// cortex and medulla ...) and a signed distance to the organ's own surface. Splats are made only where the distance
    /// (with the cuts taken away: max(organ, -cut)) is near zero, so a cut makes new splats on its faces from the tissue
    /// inside. The splats move with a displacement lattice that the organ's drawn mesh drives (its vertices, whatever
    /// writes them: OrganGive, the liver lift, the soft body solver) and that is filled harmonically inside, so the inside
    /// moves with the organ too. The organ's own renderer keeps running for every probe and audit (forceRenderingOff) and
    /// casts the shadows from a shadows only copy, as StaticSplatRenderer.
    ///
    ///   -surgeo-ct-splats [case]           on (case folder under Resources/Surgeo/CtSplat, default s1086)
    ///   -surgeo-ct-splat-sub n             splats per voxel edge (default 2: 0.75 mm from the 1.5 mm CT)
    ///   -surgeo-ct-splat-size f            quad half size in splat spacings (default 1.15)
    ///   -surgeo-ct-splat-band f            shell thickness in splat spacings (default 1.6)
    ///   -surgeo-ct-splat-lattice mm        lattice cell (default 4)
    ///   -surgeo-ct-splat-iters n           harmonic fill passes a frame (default 12, warm started)
    ///   -surgeo-ct-splat-cut-mm r          energy tools (hook, scissors, sealer, scalpel) cut a groove of this radius
    ///                                      where an active tip touches a CT organ (default 1.2, 0 = off)
    ///   -surgeo-ct-splat-test-cut mm       a test cut this deep, 30 mm long, into the liver where the scope looks at
    ///                                      frame 90 after attaching (shows the inside; off by default)
    /// Logged: "Surgeo: CT splats ..." per organ and every 300 frames (main thread, GPU, splat counts, cuts).
    /// </summary>
    [DisallowMultipleComponent]
    [DefaultExecutionOrder(311)]
    public sealed class CtSplatOrgan : MonoBehaviour
    {
        [System.Runtime.InteropServices.StructLayout(System.Runtime.InteropServices.LayoutKind.Sequential)]
        private struct Splat { public Vector3 Rest; public uint Color; public Vector3 N; public uint Flags; }   // 32 bytes

        // ---- the volume (BodyParts3D source frame, mm)
        private int _nx, _ny, _nz, _primary;
        private Vector3 _origin; private float _h;
        private sbyte[] _sdf; private byte[] _mat, _shade;
        private float[] _cut;          // cut field: distance to the cut volume (mm), + outside; null until the first cut
        private string _layer;

        // ---- mapping: local = _s * catalog(mm) + _t, catalog(mm) = (x, z, y) * 0.001
        private float _s; private Vector3 _t;

        // ---- splats
        private int _sub; private float _hs, _band, _size;
        private Splat[] _cpu; private int _capacity, _live;
        private readonly Dictionary<int, int> _slotOf = new Dictionary<int, int>(1 << 16);
        private readonly Stack<int> _free = new Stack<int>();
        private int _dirtyLo = int.MaxValue, _dirtyHi = -1;
        private int _sx, _sy, _sz;

        // ---- GPU
        private MeshFilter _filter; private MeshRenderer _renderer;
        private ComputeShader _cs;
        private int _kClear, _kScatter, _kFix, _kJacobi, _kSkin;
        private GraphicsBuffer _splats, _vb, _restVerts, _srcVb, _latAcc, _latA, _latB, _latFixed;
        private Mesh _mesh, _source; private int _srcStride, _srcPosOff;
        private Vector3[] _restLocal;
        private int _latX, _latY, _latZ, _latN; private Vector3 _latOrigin; private float _latCell, _fixQ;
        private GameObject _drawObject, _shadowObject; private MeshFilter _shadowFilter;
        private bool _active; private int _lastVersion = int.MinValue, _iters;
        private float _cutR; private readonly Dictionary<LapInstrument, Vector3> _lastTip = new Dictionary<LapInstrument, Vector3>();
        private int _cutStamps; private double _cutMs;

        private static readonly List<CtSplatOrgan> s_All = new List<CtSplatOrgan>();
        private static string s_ShotDir;
        private static int s_ShotsAt = -1;
        private static int s_Pending, s_Total, s_Frames, s_GpuFrames, s_LastFrame = -1, s_TestCutAt = -1;
        private static double s_MainMs, s_GpuMs;
        private static CustomSampler s_Sampler; private static Recorder s_Recorder;
        private static readonly Stopwatch s_Watch = new Stopwatch();

        public static bool On => SurgeoCommandLine.Has("-surgeo-ct-splats");

        // the CT layers and the English names the CT patient catalog gives their parts
        private static readonly (string layer, string english)[] Layers =
        {
            ("liver", "Liver (CT"), ("gallbladder", "Gall bladder (hollow organ wall)"), ("stomach", "Stomach (CT"), ("duodenum", "Duodenum (CT"),
            ("pancreas", "Pancreas (CT"), ("spleen", "Spleen (CT"), ("kidney_left", "Left kidney (CT"), ("kidney_right", "Right kidney (CT"),
            ("adrenal_gland_left", "Left adrenal gland (CT"), ("adrenal_gland_right", "Right adrenal gland (CT"),
        };

        // tissue palette (sRGB), index = material id of ct2splat.py
        private static readonly Color32[] Palette =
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
        private const float TintGain = 4f;
        private Vector3 _baseLin = Vector3.one;

        // ------------------------------------------------------------------ install

        [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.AfterSceneLoad)]
        private static void Install()
        {
            if (!On) return;
            SceneManager.sceneLoaded += (s, m) => s_Pending = 2;
            s_Pending = 2;
            var go = new GameObject("Surgeo CT splat attacher") { hideFlags = HideFlags.HideAndDontSave };
            DontDestroyOnLoad(go);
            go.AddComponent<Attacher>();
        }

        [DefaultExecutionOrder(311)]
        private sealed class Attacher : MonoBehaviour
        {
            private void Update()
            {
                if (s_Pending > 0 && --s_Pending == 0) TryAttach();
                if (s_TestCutAt >= 0 && Time.frameCount >= s_TestCutAt) { s_TestCutAt = -1; TestCut(); }
                if (s_ShotsAt >= 0 && Time.frameCount >= s_ShotsAt) { s_ShotsAt = -1; StartCoroutine(Shots()); }
            }
            private void LateUpdate() => FrameAll();
        }

        private static float Arg(string flag, float fallback)
        {
            string s = SurgeoCommandLine.RawValue(flag);
            return !string.IsNullOrEmpty(s) && !s.StartsWith("-") && float.TryParse(s, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out float v) && v >= 0 ? v : fallback;
        }

        private static string Norm(string s) => s.Replace(" ", "").Replace("_", "").ToLowerInvariant();

        private static void TryAttach()
        {
            string ctCase = SurgeoCommandLine.RawValue("-surgeo-ct-splats");
            if (string.IsNullOrEmpty(ctCase) || ctCase.StartsWith("-")) ctCase = "s1086";
            var renderers = FindObjectsByType<MeshRenderer>(FindObjectsSortMode.None);
            var ctNames = new List<string>();
            foreach (MeshRenderer r in renderers) if (r.name.Contains("(CT")) ctNames.Add(r.name);
            Debug.Log("Surgeo: CT splats: renderers with a CT part: " + string.Join(" | ", ctNames));
            int made = 0;
            foreach (var (layer, english) in Layers)
            {
                TextAsset data = Resources.Load<TextAsset>("Surgeo/CtSplat/" + ctCase + "/CT_" + layer);
                if (data == null) { Debug.LogWarning("Surgeo: CT splats: no volume for " + layer + " in Resources/Surgeo/CtSplat/" + ctCase); continue; }
                string key = Norm(english);
                MeshRenderer best = null;
                foreach (MeshRenderer r in renderers)
                {
                    if (r == null || !r.enabled || r.name.EndsWith("(splats)") || r.name.EndsWith("(shadow)")) continue;
                    var f = r.GetComponent<MeshFilter>();
                    if (f == null || f.sharedMesh == null) continue;
                    if (!Norm(r.name).Contains(key)) continue;
                    // the largest one (a part can have helper renderers under it)
                    if (best == null || f.sharedMesh.vertexCount > best.GetComponent<MeshFilter>().sharedMesh.vertexCount) best = r;
                }
                if (best == null) { Debug.LogWarning("Surgeo: CT splats: no renderer named like '" + english + "' for " + layer + "."); continue; }
                if (best.GetComponent<CtSplatOrgan>() != null) continue;
                var o = best.gameObject.AddComponent<CtSplatOrgan>();
                if (o.Build(data.bytes, layer)) made++; else Destroy(o);
            }
            float tc = Arg("-surgeo-ct-splat-test-cut", 0f);
            if (tc > 0f) s_TestCutAt = Time.frameCount + 90;
            string shots = SurgeoCommandLine.RawValue("-surgeo-ct-splat-shots");
            if (!string.IsNullOrEmpty(shots) && !shots.StartsWith("-")) { s_ShotDir = shots; s_ShotsAt = Time.frameCount + 120; }
            Debug.Log("Surgeo: CT splats: " + made + " of " + Layers.Length + " CT organs drawn from the CT volume, " + s_Total + " splats.");
        }

        // ------------------------------------------------------------------ volume

        private bool Read(byte[] b)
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
            return _mat.Length == n && _shade.Length == n;
        }

        private int Vi(int i, int j, int k) => i + _nx * (j + _ny * k);

        private float Raw(int i, int j, int k)
        {
            i = Mathf.Clamp(i, 0, _nx - 1); j = Mathf.Clamp(j, 0, _ny - 1); k = Mathf.Clamp(k, 0, _nz - 1);
            int v = Vi(i, j, k);
            float d = _sdf[v] * (_h / 16f);
            if (_cut != null) d = Mathf.Max(d, -_cut[v]);
            return d;
        }

        /// <summary>Signed distance (mm) at a point in voxel units, cuts taken away.</summary>
        private float Dist(float x, float y, float z)
        {
            if (x < 0 || y < 0 || z < 0 || x > _nx - 1 || y > _ny - 1 || z > _nz - 1) return 8f * _h;
            int i = Mathf.Min((int)x, _nx - 2), j = Mathf.Min((int)y, _ny - 2), k = Mathf.Min((int)z, _nz - 2);
            float fx = x - i, fy = y - j, fz = z - k;
            float a = Mathf.Lerp(Raw(i, j, k), Raw(i + 1, j, k), fx), b = Mathf.Lerp(Raw(i, j + 1, k), Raw(i + 1, j + 1, k), fx);
            float c = Mathf.Lerp(Raw(i, j, k + 1), Raw(i + 1, j, k + 1), fx), e = Mathf.Lerp(Raw(i, j + 1, k + 1), Raw(i + 1, j + 1, k + 1), fx);
            return Mathf.Lerp(Mathf.Lerp(a, b, fy), Mathf.Lerp(c, e, fy), fz);
        }

        private int MatAt(Vector3 u)
        {
            int i = Mathf.RoundToInt(u.x), j = Mathf.RoundToInt(u.y), k = Mathf.RoundToInt(u.z);
            if (i < 0 || j < 0 || k < 0 || i >= _nx || j >= _ny || k >= _nz) return 0;
            return _mat[Vi(i, j, k)];
        }

        private Vector3 MmToLocal(Vector3 mm) => _s * new Vector3(mm.x, mm.z, mm.y) * 0.001f + _t;
        private Vector3 LocalToMm(Vector3 l) { Vector3 c = (l - _t) / (_s * 0.001f); return new Vector3(c.x, c.z, c.y); }
        private Vector3 VoxToMm(Vector3 u) => _origin + u * _h;
        private Vector3 MmToVox(Vector3 mm) => (mm - _origin) / _h;
        private static Vector3 DirMmToLocal(Vector3 d) => new Vector3(d.x, d.z, d.y);

        // ------------------------------------------------------------------ build

        private bool Build(byte[] bytes, string layer)
        {
            var watch = Stopwatch.StartNew();
            _layer = layer;
            _filter = GetComponent<MeshFilter>(); _renderer = GetComponent<MeshRenderer>();
            Mesh src = _filter.sharedMesh;
            _cs = Resources.Load<ComputeShader>("Surgeo/CtSplat");
            if (_cs == null || !SystemInfo.supportsComputeShaders) { Debug.LogError("Surgeo: CT splats: CtSplat compute shader missing."); return false; }
            if (!src.isReadable) { Debug.LogWarning("Surgeo: CT splats: '" + name + "' mesh is not readable."); return false; }
            if (!Read(bytes)) { Debug.LogError("Surgeo: CT splats: bad volume for " + layer); return false; }
            _cs = Instantiate(_cs);
            _sub = Mathf.Max(1, (int)Arg("-surgeo-ct-splat-sub", 2f));
            _hs = _h / _sub;
            _band = Arg("-surgeo-ct-splat-band", 1.6f);
            _size = Arg("-surgeo-ct-splat-size", 1.15f);
            _iters = Mathf.Max(2, ((int)Arg("-surgeo-ct-splat-iters", 12f) + 1) / 2 * 2);
            _cutR = Arg("-surgeo-ct-splat-cut-mm", 1.2f);
            _sx = (_nx - 1) * _sub + 1; _sy = (_ny - 1) * _sub + 1; _sz = (_nz - 1) * _sub + 1;

            // the mesh frame: fit scale and offset of the catalog frame onto the mesh (bounds), then check the fit
            _restLocal = src.vertices;
            if (!FitFrame(src, out float fitMm, out float fitUsed)) return false;

            // base colour of the organ's material (linear) for the tint ratios
            Material m0 = _renderer.sharedMaterial;
            if (m0 != null && m0.HasProperty("_BaseColor")) { Color c = m0.GetColor("_BaseColor").linear; _baseLin = new Vector3(Mathf.Max(0.02f, c.r), Mathf.Max(0.02f, c.g), Mathf.Max(0.02f, c.b)); }

            // extract the shell
            var list = new List<(int key, Splat s)>(1 << 16);
            Extract(0, 0, 0, _sx - 1, _sy - 1, _sz - 1, list);
            if (list.Count == 0) { Debug.LogWarning("Surgeo: CT splats: '" + name + "' has no splats."); return false; }
            _capacity = list.Count + Mathf.Max(list.Count / 2, 40000);
            _cpu = new Splat[_capacity];
            for (int i = 0; i < list.Count; i++) { _cpu[i] = list[i].s; _slotOf[list[i].key] = i; }
            for (int i = _capacity - 1; i >= list.Count; i--) _free.Push(i);
            _live = list.Count; s_Total += _live;

            // GPU: splats, lattice, rest vertices
            _splats = new GraphicsBuffer(GraphicsBuffer.Target.Structured, _capacity, 32); _splats.SetData(_cpu);
            _restVerts = new GraphicsBuffer(GraphicsBuffer.Target.Structured, _restLocal.Length, 12); _restVerts.SetData(_restLocal);
            float scale = Mathf.Max(1e-6f, (transform.lossyScale.x + transform.lossyScale.y + transform.lossyScale.z) / 3f);
            _latCell = Arg("-surgeo-ct-splat-lattice", 4f) * 1e-3f / scale;
            Bounds lb = src.bounds;
            foreach (var p in list) lb.Encapsulate(p.s.Rest);
            lb.Expand(2.5f * _latCell);
            _latOrigin = lb.min;
            _latX = Mathf.CeilToInt(lb.size.x / _latCell) + 1; _latY = Mathf.CeilToInt(lb.size.y / _latCell) + 1; _latZ = Mathf.CeilToInt(lb.size.z / _latCell) + 1;
            _latN = _latX * _latY * _latZ;
            _fixQ = 1e5f / Mathf.Max(1e-6f, lb.size.magnitude);
            _latAcc = new GraphicsBuffer(GraphicsBuffer.Target.Structured, 4 * _latN, 4);
            _latA = new GraphicsBuffer(GraphicsBuffer.Target.Structured, _latN, 12); _latA.SetData(new Vector3[_latN]);
            _latB = new GraphicsBuffer(GraphicsBuffer.Target.Structured, _latN, 12); _latB.SetData(new Vector3[_latN]);
            _latFixed = new GraphicsBuffer(GraphicsBuffer.Target.Structured, _latN, 4);
            _kClear = _cs.FindKernel("LatClear"); _kScatter = _cs.FindKernel("LatScatter"); _kFix = _cs.FindKernel("LatFix");
            _kJacobi = _cs.FindKernel("LatJacobi"); _kSkin = _cs.FindKernel("SkinCt");
            BuildDrawObject();
            _active = true;
            s_All.Add(this);
            Debug.Log("Surgeo: CT splats '" + name + "' (" + layer + "): " + _live + " splats " + _hs.ToString("0.##") + " mm apart from a " + _nx + "x" + _ny + "x" + _nz +
                      " CT volume, lattice " + _latX + "x" + _latY + "x" + _latZ + ", frame fit " + fitMm.ToString("0.00") + " mm (" + fitUsed.ToString("0.###") + " scale), built in " + watch.ElapsedMilliseconds + " ms.");
            return true;
        }

        /// <summary>local = s * catalog + t from the bounds of the volume's surface and of the mesh; checked by the mean
        /// distance from surface splat points to the nearest mesh vertex (sampled).</summary>
        private bool FitFrame(Mesh src, out float fitMm, out float sUsed)
        {
            // volume surface bounds in catalog metres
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
            Bounds mb = src.bounds;
            Vector3 vs = hi - lo, ms = mb.size;
            _s = (ms.x / Mathf.Max(1e-6f, vs.x) + ms.y / Mathf.Max(1e-6f, vs.y) + ms.z / Mathf.Max(1e-6f, vs.z)) / 3f;
            // a scale within 10 % of a power of ten is taken as that (unit change); else the fit's own
            float p10 = Mathf.Pow(10f, Mathf.Round(Mathf.Log10(Mathf.Max(1e-6f, _s))));
            if (Mathf.Abs(_s / p10 - 1f) < 0.1f) _s = p10;
            _t = mb.center - _s * (lo + hi) * 0.5f;
            sUsed = _s;
            // check
            double sum = 0; int n = 0;
            int stepV = Mathf.Max(1, _restLocal.Length / 6000);
            float scale = Mathf.Max(1e-6f, transform.lossyScale.x);
            for (int a = 0; a < surf.Count && n < 300; a += Mathf.Max(1, surf.Count / 300), n++)
            {
                Vector3 l = MmToLocal(surf[a]); float best = float.MaxValue;
                for (int v = 0; v < _restLocal.Length; v += stepV) best = Mathf.Min(best, (_restLocal[v] - l).sqrMagnitude);
                sum += Mathf.Sqrt(best) * scale * 1000.0;
            }
            fitMm = n > 0 ? (float)(sum / n) : 999f;
            if (fitMm > 6f) { Debug.LogWarning("Surgeo: CT splats: '" + name + "' frame fit is off by " + fitMm.ToString("0.0") + " mm (scale " + _s + "); not drawn from the CT."); return false; }
            return true;
        }

        /// <summary>Splats at the sub points of the box (sub grid indices, inclusive) where the cut organ's distance is near zero.</summary>
        private void Extract(int i0, int j0, int k0, int i1, int j1, int k1, List<(int, Splat)> outList)
        {
            float bandMm = _band * _hs;
            float inv = 1f / _sub;
            i0 = Mathf.Max(0, i0); j0 = Mathf.Max(0, j0); k0 = Mathf.Max(0, k0);
            i1 = Mathf.Min(_sx - 1, i1); j1 = Mathf.Min(_sy - 1, j1); k1 = Mathf.Min(_sz - 1, k1);
            float skip = bandMm + 2f * _h;
            for (int k = k0; k <= k1; k++)
            for (int j = j0; j <= j1; j++)
            {
                for (int i = i0; i <= i1; i++)
                {
                    float x = i * inv, y = j * inv, z = k * inv;
                    // quick reject on the voxel value (a coarse distance)
                    float coarse = Raw(Mathf.RoundToInt(x), Mathf.RoundToInt(y), Mathf.RoundToInt(z));
                    if (coarse > skip || coarse < -skip) continue;
                    float d = Dist(x, y, z);
                    if (d > 0.5f * _hs || d < -bandMm) continue;
                    float e = 0.5f * inv;
                    Vector3 g = new Vector3(Dist(x + e, y, z) - Dist(x - e, y, z), Dist(x, y + e, z) - Dist(x, y - e, z), Dist(x, y, z + e) - Dist(x, y, z - e));
                    if (g.sqrMagnitude < 1e-12f) continue;
                    Vector3 nmm = g.normalized;    // outward, mm frame (voxel axes = mm axes)
                    Vector3 u = new Vector3(x, y, z) - nmm * (d / _h);
                    // the tissue just inside
                    int m = MatAt(u - nmm * 0.6f); if (m == 0) m = MatAt(u - nmm * 0.3f); if (m == 0) m = MatAt(u - nmm * 1.2f); if (m == 0) m = _primary;
                    int vi = Vi(Mathf.Clamp(Mathf.RoundToInt(u.x), 0, _nx - 1), Mathf.Clamp(Mathf.RoundToInt(u.y), 0, _ny - 1), Mathf.Clamp(Mathf.RoundToInt(u.z), 0, _nz - 1));
                    float shade = 0.85f + 0.3f * (_shade[vi] / 255f - 0.5f);
                    // a little per splat noise (the CT is 1.5 mm; the sub splats should not show the voxel steps in colour)
                    float jit = 0.94f + 0.12f * Hash(i, j, k);
                    Vector3 nl = DirMmToLocal(nmm).normalized;
                    var s = new Splat { Rest = MmToLocal(VoxToMm(u)), N = nl, Flags = 1u, Color = Tint(m, shade * jit) };
                    outList.Add((i + _sx * (j + _sy * k), s));
                }
            }
        }

        private static float Hash(int i, int j, int k)
        {
            uint h = (uint)(i * 73856093) ^ (uint)(j * 19349663) ^ (uint)(k * 83492791);
            h ^= h >> 13; h *= 0x5bd1e995; h ^= h >> 15;
            return (h & 0xffff) / 65535f;
        }

        private uint Tint(int m, float k)
        {
            Vector3 c;
            if (m == _primary) c = Vector3.one * (k / TintGain);
            else
            {
                Color32 p = Palette[Mathf.Clamp(m, 0, Palette.Length - 1)];
                var lin = new Vector3(Mathf.GammaToLinearSpace(p.r / 255f), Mathf.GammaToLinearSpace(p.g / 255f), Mathf.GammaToLinearSpace(p.b / 255f));
                c = new Vector3(lin.x / _baseLin.x, lin.y / _baseLin.y, lin.z / _baseLin.z) * (k / TintGain);
            }
            uint r = (uint)Mathf.Clamp(Mathf.RoundToInt(c.x * 255f), 0, 255), g = (uint)Mathf.Clamp(Mathf.RoundToInt(c.y * 255f), 0, 255), b = (uint)Mathf.Clamp(Mathf.RoundToInt(c.z * 255f), 0, 255);
            return r | (g << 8) | (b << 16) | (255u << 24);
        }

        // ------------------------------------------------------------------ cuts

        /// <summary>Takes a capsule (organ local frame, rest positions; radius in mm) out of the organ and remakes the
        /// splats round it: the faces of the cut get splats of the tissue inside.</summary>
        public void CutCapsuleRest(Vector3 aLocal, Vector3 bLocal, float radiusMm)
        {
            var w = Stopwatch.StartNew();
            _cut ??= Fill(new float[_nx * _ny * _nz], 1e6f);
            Vector3 a = MmToVox(LocalToMm(aLocal)), b = MmToVox(LocalToMm(bLocal));
            float r = radiusMm / _h, reach = r + _band * _hs / _h + 2f;
            Vector3 lo = Vector3.Min(a, b) - Vector3.one * reach, hi = Vector3.Max(a, b) + Vector3.one * reach;
            int i0 = Mathf.Max(0, Mathf.FloorToInt(lo.x)), j0 = Mathf.Max(0, Mathf.FloorToInt(lo.y)), k0 = Mathf.Max(0, Mathf.FloorToInt(lo.z));
            int i1 = Mathf.Min(_nx - 1, Mathf.CeilToInt(hi.x)), j1 = Mathf.Min(_ny - 1, Mathf.CeilToInt(hi.y)), k1 = Mathf.Min(_nz - 1, Mathf.CeilToInt(hi.z));
            if (i0 > i1 || j0 > j1 || k0 > k1) return;
            Vector3 ab = b - a; float ab2 = Mathf.Max(1e-9f, ab.sqrMagnitude);
            for (int k = k0; k <= k1; k++) for (int j = j0; j <= j1; j++) for (int i = i0; i <= i1; i++)
            {
                Vector3 p = new Vector3(i, j, k);
                float t = Mathf.Clamp01(Vector3.Dot(p - a, ab) / ab2);
                float d = ((p - (a + ab * t)).magnitude - r) * _h;
                int v = Vi(i, j, k);
                if (d < _cut[v]) _cut[v] = d;
            }
            // remake the splats in the box (sub grid)
            int si0 = i0 * _sub, sj0 = j0 * _sub, sk0 = k0 * _sub, si1 = i1 * _sub, sj1 = j1 * _sub, sk1 = k1 * _sub;
            for (int k = sk0; k <= sk1; k++) for (int j = sj0; j <= sj1; j++) for (int i = si0; i <= si1; i++)
            {
                int key = i + _sx * (j + _sy * k);
                if (_slotOf.TryGetValue(key, out int slot)) { _cpu[slot].Flags = 0; _free.Push(slot); _slotOf.Remove(key); _live--; s_Total--; Dirty(slot); }
            }
            var list = new List<(int key, Splat s)>(4096);
            Extract(si0, sj0, sk0, si1, sj1, sk1, list);
            int dropped = 0;
            foreach (var (key, s) in list)
            {
                if (_free.Count == 0) { dropped++; continue; }
                int slot = _free.Pop(); _cpu[slot] = s; _slotOf[key] = slot; _live++; s_Total++; Dirty(slot);
            }
            if (dropped > 0) Debug.LogWarning("Surgeo: CT splats '" + name + "': splat capacity full, " + dropped + " cut face splats dropped.");
            _cutStamps++; _cutMs += w.Elapsed.TotalMilliseconds;
        }

        private static float[] Fill(float[] a, float v) { for (int i = 0; i < a.Length; i++) a[i] = v; return a; }
        private void Dirty(int slot) { if (slot < _dirtyLo) _dirtyLo = slot; if (slot > _dirtyHi) _dirtyHi = slot; }

        /// <summary>A point of the drawn (moved) organ, local frame, back to its rest position: minus the displacement of
        /// the nearest mesh vertices (inverse distance weights of the 6 nearest).</summary>
        private Vector3 ToRest(Vector3 local, Vector3[] cur)
        {
            const int K = 6;
            var bi = new int[K]; var bd = new float[K];
            for (int q = 0; q < K; q++) { bi[q] = -1; bd[q] = float.MaxValue; }
            int n = Mathf.Min(cur.Length, _restLocal.Length);
            for (int v = 0; v < n; v++)
            {
                float d = (cur[v] - local).sqrMagnitude;
                if (d >= bd[K - 1]) continue;
                int at = K - 1; while (at > 0 && bd[at - 1] > d) { bd[at] = bd[at - 1]; bi[at] = bi[at - 1]; at--; }
                bd[at] = d; bi[at] = v;
            }
            Vector3 disp = Vector3.zero; float ws = 0f;
            for (int q = 0; q < K; q++) { if (bi[q] < 0) continue; float w = 1f / (Mathf.Sqrt(bd[q]) + 1e-5f); disp += w * (cur[bi[q]] - _restLocal[bi[q]]); ws += w; }
            return ws > 0f ? local - disp / ws : local;
        }

        private void CutByTools()
        {
            if (_cutR <= 0f) return;
            Vector3[] cur = null;
            foreach (LapInstrument tool in LapInstrumentCache.All())
            {
                if (tool == null || tool.Tip == null) continue;
                bool energy = tool.Tool == LapTool.Hook || tool.Tool == LapTool.Scissors || tool.Tool == LapTool.Sealer || tool.Tool == LapTool.Scalpel;
                if (!energy || !tool.Active) { _lastTip.Remove(tool); continue; }
                Vector3 tipW = tool.Tip.position;
                if (!_renderer.bounds.Contains(tipW) && (_renderer.bounds.ClosestPoint(tipW) - tipW).sqrMagnitude > 1e-4f) { _lastTip.Remove(tool); continue; }
                cur ??= _filter.sharedMesh.vertices;
                Vector3 rest = ToRest(transform.InverseTransformPoint(tipW), cur);
                Vector3 u = MmToVox(LocalToMm(rest));
                float d = Dist(u.x, u.y, u.z);
                if (d > _cutR + 0.6f) { _lastTip[tool] = rest; continue; }
                Vector3 from = _lastTip.TryGetValue(tool, out Vector3 l) && (l - rest).magnitude * transform.lossyScale.x < 0.01f ? l : rest;
                CutCapsuleRest(from, rest, _cutR);
                _lastTip[tool] = rest;
            }
        }

        private static void TestCut()
        {
            float depth = Arg("-surgeo-ct-splat-test-cut", 0f);
            CtSplatOrgan liver = s_All.Find(o => o != null && o._layer == "liver");
            Camera cam = Camera.main;
            if (liver == null || cam == null) { Debug.LogWarning("Surgeo: CT splats: test cut needs the CT liver and a main camera."); return; }
            // the liver point nearest the view ray (rest = drawn at this point: test cut on the mesh as drawn)
            Vector3[] cur = liver._filter.sharedMesh.vertices;
            Ray ray = cam.ViewportPointToRay(new Vector3(0.5f, 0.5f, 0f));
            float best = float.MaxValue; Vector3 hit = Vector3.zero;
            for (int v = 0; v < cur.Length; v++)
            {
                Vector3 w = liver.transform.TransformPoint(cur[v]);
                Vector3 q = w - ray.origin; float along = Vector3.Dot(q, ray.direction); if (along <= 0) continue;
                float off = (q - along * ray.direction).sqrMagnitude + 0.02f * along * along;
                if (off < best) { best = off; hit = w; }
            }
            Vector3 side = Vector3.Cross(ray.direction, cam.transform.up).normalized;
            Vector3 inW = ray.direction * (depth * 1e-3f * 0.5f);
            Vector3 a = liver.ToRest(liver.transform.InverseTransformPoint(hit - side * 0.015f + inW), cur);
            Vector3 b = liver.ToRest(liver.transform.InverseTransformPoint(hit + side * 0.015f + inW), cur);
            liver.CutCapsuleRest(a, b, depth * 0.6f);
            Debug.Log("Surgeo: CT splats: test cut " + depth + " mm into the liver at " + hit.ToString("F4") + ", " + liver._live + " splats now.");
        }

        // ------------------------------------------------------------------ shots (-surgeo-ct-splat-shots DIR)

        /// <summary>Portraits of the CT organs drawn alone (the scope camera, culling only their splats), whole and then
        /// with a cut through the side facing the camera, so the inside shows; PNGs in DIR; quits after when
        /// -surgeo-ct-splat-shots-quit is given. The cuts stay (a look check, not a surgery run).</summary>
        private static System.Collections.IEnumerator Shots()
        {
            Camera cam = Camera.main;
            if (cam == null) { Debug.LogWarning("Surgeo: CT splats: shots need a main camera."); yield break; }
            Directory.CreateDirectory(s_ShotDir);
            const int Layer = 31;
            var organs = s_All.FindAll(o => o != null && o._active);
            var keep = new Dictionary<CtSplatOrgan, int>();
            foreach (var o in organs) keep[o] = o._drawObject.layer;
            Vector3 scopeAt = cam.transform.position;
            Bounds all = new Bounds(organs[0]._renderer.bounds.center, Vector3.zero);
            foreach (var o in organs) all.Encapsulate(o._renderer.bounds);
            Vector3 view = (all.center - scopeAt).normalized;
            if (view.sqrMagnitude < 0.5f) view = Vector3.forward;
            yield return Shot(cam, organs, all, view, "all_whole");
            foreach (var o in organs)
            {
                yield return Shot(cam, new List<CtSplatOrgan> { o }, o._renderer.bounds, view, o._layer + "_whole");
                o.CutFront(view, cam.transform.up);
                yield return null; yield return null;   // the splats of the cut go up and get skinned
                yield return Shot(cam, new List<CtSplatOrgan> { o }, o._renderer.bounds, view, o._layer + "_cut");
            }
            yield return Shot(cam, organs, all, view, "all_cut");
            foreach (var kv in keep) if (kv.Key != null) kv.Key._drawObject.layer = kv.Value;
            Debug.Log("Surgeo: CT splats: shots written to " + s_ShotDir);
            if (SurgeoCommandLine.Has("-surgeo-ct-splat-shots-quit")) Application.Quit();
        }

        private static System.Collections.IEnumerator Shot(Camera cam, List<CtSplatOrgan> show, Bounds b, Vector3 view, string file)
        {
            yield return new WaitForEndOfFrame();
            const int Layer = 31;
            var before = new Dictionary<CtSplatOrgan, int>();
            foreach (var o in s_All) if (o != null) { before[o] = o._drawObject.layer; o._drawObject.layer = show.Contains(o) ? Layer : before[o] == Layer ? 0 : before[o]; }
            Vector3 p0 = cam.transform.position; Quaternion r0 = cam.transform.rotation; int mask0 = cam.cullingMask; RenderTexture t0 = cam.targetTexture;
            float fov = cam.fieldOfView, near = cam.nearClipPlane, far = cam.farClipPlane;
            float dist = b.extents.magnitude / Mathf.Tan(0.5f * Mathf.Deg2Rad * 40f) * 1.05f;
            cam.transform.position = b.center - view * dist;
            cam.transform.rotation = Quaternion.LookRotation(view, Mathf.Abs(Vector3.Dot(view, Vector3.up)) < 0.95f ? Vector3.up : Vector3.forward);
            cam.cullingMask = 1 << Layer; cam.fieldOfView = 40f; cam.nearClipPlane = 0.002f; cam.farClipPlane = dist + 2f * b.extents.magnitude + 0.1f;
            var rt = new RenderTexture(1600, 1200, 24, RenderTextureFormat.ARGB32);
            cam.targetTexture = rt;
            cam.Render(); cam.Render();
            RenderTexture.active = rt;
            var tex = new Texture2D(rt.width, rt.height, TextureFormat.RGB24, false);
            tex.ReadPixels(new Rect(0, 0, rt.width, rt.height), 0, 0); tex.Apply();
            RenderTexture.active = null;
            File.WriteAllBytes(Path.Combine(s_ShotDir, file + ".png"), tex.EncodeToPNG());
            cam.targetTexture = t0; cam.transform.SetPositionAndRotation(p0, r0); cam.cullingMask = mask0; cam.fieldOfView = fov; cam.nearClipPlane = near; cam.farClipPlane = far;
            Destroy(tex); rt.Release(); Destroy(rt);
            foreach (var kv in before) if (kv.Key != null) kv.Key._drawObject.layer = kv.Value;
        }

        /// <summary>Cuts away the part of the organ in front of a plane 15 % of its size in front of its centre (as seen
        /// along viewW), so the face shows the organ's inside: the cut field takes the half space, all splats remade.</summary>
        private void CutFront(Vector3 viewW, Vector3 upW)
        {
            var w = Stopwatch.StartNew();
            Bounds b = _renderer.bounds;
            Vector3 pW = b.center - viewW * (0.15f * b.extents.magnitude);
            Vector3 pMm = LocalToMm(transform.InverseTransformPoint(pW));
            Vector3 nL = transform.InverseTransformDirection(viewW);
            Vector3 nMm = new Vector3(nL.x, nL.z, nL.y).normalized;       // local (catalog) axes to mm axes
            _cut ??= Fill(new float[_nx * _ny * _nz], 1e6f);
            for (int k = 0; k < _nz; k++) for (int j = 0; j < _ny; j++) for (int i = 0; i < _nx; i++)
            {
                float d = Vector3.Dot(VoxToMm(new Vector3(i, j, k)) - pMm, nMm);   // < 0 in front of the plane: cut away
                int v = Vi(i, j, k);
                if (d < _cut[v]) _cut[v] = d;
            }
            foreach (var kv in _slotOf) { _cpu[kv.Value].Flags = 0; _free.Push(kv.Value); Dirty(kv.Value); }
            s_Total -= _live; _live = 0; _slotOf.Clear();
            var list = new List<(int key, Splat s)>(1 << 16);
            Extract(0, 0, 0, _sx - 1, _sy - 1, _sz - 1, list);
            int dropped = 0;
            foreach (var (key, sp) in list)
            {
                if (_free.Count == 0) { dropped++; continue; }
                int slot = _free.Pop(); _cpu[slot] = sp; _slotOf[key] = slot; _live++; s_Total++; Dirty(slot);
            }
            Debug.Log("Surgeo: CT splats '" + name + "': cut open facing the camera, " + _live + " splats (" + dropped + " over capacity), " + w.ElapsedMilliseconds + " ms.");
        }

        // ------------------------------------------------------------------ drawing

        private void BuildDrawObject()
        {
            _drawObject = new GameObject(name + " (splats)");
            _drawObject.transform.SetParent(transform, false);
            _drawObject.layer = gameObject.layer;
            var mf = _drawObject.AddComponent<MeshFilter>();
            var mr = _drawObject.AddComponent<MeshRenderer>();
            mr.shadowCastingMode = ShadowCastingMode.Off;
            mr.receiveShadows = _renderer.receiveShadows;
            if (_renderer.shadowCastingMode != ShadowCastingMode.Off)
            {
                _shadowObject = new GameObject(name + " (shadow)");
                _shadowObject.transform.SetParent(transform, false);
                _shadowObject.layer = gameObject.layer;
                _shadowFilter = _shadowObject.AddComponent<MeshFilter>();
                _shadowFilter.sharedMesh = _filter.sharedMesh;
                var sr = _shadowObject.AddComponent<MeshRenderer>();
                sr.sharedMaterials = _renderer.sharedMaterials;
                sr.shadowCastingMode = ShadowCastingMode.ShadowsOnly;
            }
            mr.sharedMaterial = DissectSplatRenderer.SplatMaterial(_renderer.sharedMaterial);
            var block = new MaterialPropertyBlock();
            block.SetFloat("_SurgeoSplat", 2f);
            block.SetVector("_SurgeoTint", new Vector4(1f, TintGain, 0f, 0f));
            mr.SetPropertyBlock(block);

            _mesh = new Mesh { name = name + "_ctsplats", indexFormat = IndexFormat.UInt32 };
            _mesh.vertexBufferTarget |= GraphicsBuffer.Target.Raw;
            _mesh.SetVertexBufferParams(4 * _capacity,
                new VertexAttributeDescriptor(VertexAttribute.Position, VertexAttributeFormat.Float32, 3),
                new VertexAttributeDescriptor(VertexAttribute.Normal, VertexAttributeFormat.Float32, 3),
                new VertexAttributeDescriptor(VertexAttribute.Color, VertexAttributeFormat.UNorm8, 4),
                new VertexAttributeDescriptor(VertexAttribute.TexCoord0, VertexAttributeFormat.Float32, 2),
                new VertexAttributeDescriptor(VertexAttribute.TexCoord1, VertexAttributeFormat.Float32, 2),
                new VertexAttributeDescriptor(VertexAttribute.TexCoord2, VertexAttributeFormat.Float32, 2),
                new VertexAttributeDescriptor(VertexAttribute.TexCoord3, VertexAttributeFormat.Float32, 2));
            var idx = new int[6 * _capacity];
            for (int q = 0; q < _capacity; q++) { int v = 4 * q, i = 6 * q; idx[i] = v; idx[i + 1] = v + 1; idx[i + 2] = v + 2; idx[i + 3] = v; idx[i + 4] = v + 2; idx[i + 5] = v + 3; }
            var flags = MeshUpdateFlags.DontRecalculateBounds | MeshUpdateFlags.DontValidateIndices;
            _mesh.SetIndexBufferParams(idx.Length, IndexFormat.UInt32);
            _mesh.SetIndexBufferData(idx, 0, 0, idx.Length, flags);
            _mesh.subMeshCount = 1;
            _mesh.SetSubMesh(0, new SubMeshDescriptor(0, idx.Length), flags);
            Bounds b = _filter.sharedMesh.bounds; b.Expand(0.02f / Mathf.Max(1e-6f, transform.lossyScale.x));
            _mesh.bounds = b;
            mf.sharedMesh = _mesh;
            _vb = _mesh.GetVertexBuffer(0);

            _cs.SetInt("_Stride", _mesh.GetVertexBufferStride(0));
            _cs.SetInt("_OffNormal", _mesh.GetVertexAttributeOffset(VertexAttribute.Normal));
            _cs.SetInt("_OffColor", _mesh.GetVertexAttributeOffset(VertexAttribute.Color));
            _cs.SetInt("_OffUV0", _mesh.GetVertexAttributeOffset(VertexAttribute.TexCoord0));
            _cs.SetInt("_OffUV1", _mesh.GetVertexAttributeOffset(VertexAttribute.TexCoord1));
            _cs.SetInt("_OffUV2", _mesh.GetVertexAttributeOffset(VertexAttribute.TexCoord2));
            _cs.SetInt("_OffUV3", _mesh.GetVertexAttributeOffset(VertexAttribute.TexCoord3));
            _cs.SetInt("_SplatCount", _capacity);
            _cs.SetInt("_VertCount", _restLocal.Length);
            _cs.SetFloat("_Half", _size * _hs * 0.001f * _s);
            _cs.SetInts("_LatDim", _latX, _latY, _latZ, _latN);
            _cs.SetVector("_LatOrigin", new Vector4(_latOrigin.x, _latOrigin.y, _latOrigin.z, 1f / _latCell));
            _cs.SetFloat("_LatCell", _latCell);
            _cs.SetFloat("_FixQ", _fixQ);
            _cs.SetBuffer(_kClear, "_LatAcc", _latAcc);
            _cs.SetBuffer(_kScatter, "_LatAcc", _latAcc); _cs.SetBuffer(_kScatter, "_RestVerts", _restVerts);
            _cs.SetBuffer(_kFix, "_LatAcc", _latAcc); _cs.SetBuffer(_kFix, "_LatA", _latA); _cs.SetBuffer(_kFix, "_LatFixed", _latFixed);
            _cs.SetBuffer(_kJacobi, "_LatFixed", _latFixed);
            _cs.SetBuffer(_kSkin, "_LatA", _latA); _cs.SetBuffer(_kSkin, "_Splats", _splats); _cs.SetBuffer(_kSkin, "_Vertices", _vb);
            _renderer.forceRenderingOff = true;
        }

        private bool BindSource()
        {
            Mesh m = _filter.sharedMesh;
            if (m == null) return false;
            if (m == _source && _srcVb != null) return true;
            _srcVb?.Dispose(); _srcVb = null; _source = m;
            if (m.vertexCount != _restLocal.Length) { Debug.LogWarning("Surgeo: CT splats '" + name + "': drawn mesh has " + m.vertexCount + " vertices, rest " + _restLocal.Length + "; splats stay still."); return false; }
            if ((m.vertexBufferTarget & GraphicsBuffer.Target.Raw) == 0) m.vertexBufferTarget |= GraphicsBuffer.Target.Raw;
            int stream = m.GetVertexAttributeStream(VertexAttribute.Position);
            if (m.GetVertexAttributeFormat(VertexAttribute.Position) != VertexAttributeFormat.Float32) return false;
            _srcVb = m.GetVertexBuffer(stream);
            _srcStride = m.GetVertexBufferStride(stream);
            _srcPosOff = m.GetVertexAttributeOffset(VertexAttribute.Position);
            return _srcVb != null;
        }

        private static void FrameAll()
        {
            if (s_All.Count == 0) return;
            s_Watch.Restart();
            if (s_LastFrame >= 0) { s_Frames++; if (s_Recorder != null && s_Recorder.isValid && s_Recorder.gpuElapsedNanoseconds > 0) { s_GpuMs += s_Recorder.gpuElapsedNanoseconds * 1e-6; s_GpuFrames++; } }
            s_LastFrame = Time.frameCount;
            if (s_Sampler == null) { s_Sampler = CustomSampler.Create("Surgeo.CtSplats", true); s_Recorder = s_Sampler.GetRecorder(); s_Recorder.enabled = true; }
            CommandBuffer cmd = CommandBufferPool.Get("Surgeo CT splats");
            cmd.BeginSample(s_Sampler);
            int cuts = 0; double cutMs = 0; int skinned = 0;
            foreach (CtSplatOrgan o in s_All)
            {
                if (o == null || !o._active) continue;
                o.CutByTools();
                if (o.Frame(cmd, Time.frameCount % 30 == s_All.IndexOf(o) % 30)) skinned++;
                cuts += o._cutStamps; cutMs += o._cutMs;
            }
            cmd.EndSample(s_Sampler);
            Graphics.ExecuteCommandBuffer(cmd);
            CommandBufferPool.Release(cmd);
            s_MainMs += s_Watch.Elapsed.TotalMilliseconds;
            if (s_Frames >= 300)
            {
                Debug.Log("Surgeo: CT splats: " + s_All.Count + " organs, " + s_Total + " splats, main thread " + (s_MainMs / s_Frames).ToString("0.000") + " ms a frame (cuts " + cuts + " stamps, " +
                          cutMs.ToString("0.0") + " ms in all), GPU " + (s_GpuFrames > 0 ? (s_GpuMs / s_GpuFrames).ToString("0.000") + " ms" : "n/a") + ", organs skinned " + skinned + " this frame.");
                s_MainMs = s_GpuMs = 0; s_Frames = s_GpuFrames = 0;
            }
        }

        private bool Frame(CommandBuffer cmd, bool refresh)
        {
            bool shown = _renderer.enabled && _renderer.gameObject.activeInHierarchy;
            if (_drawObject.activeSelf != shown) _drawObject.SetActive(shown);
            if (_shadowObject != null)
            {
                if (_shadowObject.activeSelf != shown) _shadowObject.SetActive(shown);
                if (_shadowFilter.sharedMesh != _filter.sharedMesh) _shadowFilter.sharedMesh = _filter.sharedMesh;
            }
            if (!_renderer.forceRenderingOff) _renderer.forceRenderingOff = true;
            bool changed = _dirtyHi >= 0;
            if (changed)
            {
                _splats.SetData(_cpu, _dirtyLo, _dirtyLo, _dirtyHi - _dirtyLo + 1);
                _dirtyLo = int.MaxValue; _dirtyHi = -1;
            }
            Mesh m = _filter.sharedMesh;
            bool swapped = m != _source;
            if (!BindSource()) return false;
            int version = MeshBlend.VersionOf(m);
            if (!swapped && !refresh && !changed && version == _lastVersion && !(GetComponentInParent<SoftBodyObject>() != null)) return false;
            _lastVersion = version;
            int gN = (_latN + 127) / 128;
            cmd.SetComputeIntParam(_cs, "_SrcStride", _srcStride); cmd.SetComputeIntParam(_cs, "_SrcPosOff", _srcPosOff);
            cmd.SetComputeIntParams(_cs, "_LatDim", _latX, _latY, _latZ, _latN);
            cmd.SetComputeVectorParam(_cs, "_LatOrigin", new Vector4(_latOrigin.x, _latOrigin.y, _latOrigin.z, 1f / _latCell));
            cmd.SetComputeFloatParam(_cs, "_LatCell", _latCell); cmd.SetComputeFloatParam(_cs, "_FixQ", _fixQ);
            cmd.SetComputeIntParam(_cs, "_VertCount", _restLocal.Length); cmd.SetComputeIntParam(_cs, "_SplatCount", _capacity);
            cmd.SetComputeFloatParam(_cs, "_Half", _size * _hs * 0.001f * _s);
            cmd.DispatchCompute(_cs, _kClear, gN, 1, 1);
            cmd.SetComputeBufferParam(_cs, _kScatter, "_SrcVerts", _srcVb);
            cmd.DispatchCompute(_cs, _kScatter, (_restLocal.Length + 127) / 128, 1, 1);
            cmd.DispatchCompute(_cs, _kFix, gN, 1, 1);
            for (int it = 0; it < _iters; it++)
            {
                bool even = (it & 1) == 0;
                cmd.SetComputeBufferParam(_cs, _kJacobi, "_LatIn", even ? _latA : _latB);
                cmd.SetComputeBufferParam(_cs, _kJacobi, "_LatOut", even ? _latB : _latA);
                cmd.DispatchCompute(_cs, _kJacobi, gN, 1, 1);
            }
            cmd.DispatchCompute(_cs, _kSkin, (_capacity + 127) / 128, 1, 1);
            Bounds bb = m.bounds; bb.Expand(0.02f / Mathf.Max(1e-6f, transform.lossyScale.x));
            _mesh.bounds = bb;
            return true;
        }

        private void OnDestroy()
        {
            _splats?.Dispose(); _vb?.Dispose(); _restVerts?.Dispose(); _srcVb?.Dispose();
            _latAcc?.Dispose(); _latA?.Dispose(); _latB?.Dispose(); _latFixed?.Dispose();
            if (_drawObject != null) Destroy(_drawObject);
            if (_shadowObject != null) Destroy(_shadowObject);
            if (_mesh != null) Destroy(_mesh);
            if (_renderer != null) _renderer.forceRenderingOff = false;
            if (_active) { s_Total -= _live; s_All.Remove(this); }
        }
    }

    /// <summary>The scene's laparoscopic instruments, found once a second (they are made by the scene builder and do not change).</summary>
    internal static class LapInstrumentCache
    {
        private static LapInstrument[] s_All = Array.Empty<LapInstrument>();
        private static float s_At = -10f;
        public static LapInstrument[] All()
        {
            if (Time.unscaledTime - s_At > 1f) { s_All = UnityEngine.Object.FindObjectsByType<LapInstrument>(FindObjectsSortMode.None); s_At = Time.unscaledTime; }
            return s_All;
        }
    }
}
