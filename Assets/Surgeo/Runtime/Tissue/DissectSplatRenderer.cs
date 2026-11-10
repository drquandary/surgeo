using System;
using System.Collections.Generic;
using System.Diagnostics;
using Surgeo.Core;
using Surgeo.Core.Geometry;
using Surgeo.Core.Tissue;
using UnityEngine;
using UnityEngine.Profiling;
using UnityEngine.Rendering;
using Debug = UnityEngine.Debug;

namespace Surgeo.Runtime
{
    /// <summary>
    /// Draws a <see cref="VolumetricOrganBody"/> the way the Dissectible Anatomy demo does (McGraw and Myers 2026,
    /// github.com/temcgraw/dissectible_anatomy): not as a triangle surface but as volumetric splats. The organ's rest
    /// volume is filled with a regular grid of splats (SplatSpacing apart). Each splat keeps its signed distance to the
    /// organ surface and the surface normal (rest frame), and is bound to the tetrahedron copy that holds it (the
    /// virtual node copies the cut makes), so it moves with that piece of tissue. Every frame a compute shader takes the
    /// distance to the organ surface and to the cut faces of the splat's own piece, keeps only the splats in a thin
    /// shell at the zero level (the surface and the walls of every cut), pushes each onto the zero level and draws it as
    /// a small quad stretched by the local deformation gradient (smooth F, averaged over the copies round each particle).
    /// A cut needs no new surface: the splats inside simply find themselves at the cut and turn on.
    ///
    /// The quads are drawn by HDRP with the organ's own Surgeo/TissueHDRP materials (capsule and cut look) as alpha
    /// tested round disks (_SurgeoSplat = 1: disk alpha against a per pixel dither, so TAA/DLSS blends the edges).
    /// The physics, the cutting and the old renderer's data are untouched; the old MeshRenderer is only hidden.
    /// Nothing is read back from the GPU. Main thread work per frame: one particle upload and four dispatches; after
    /// a cut, the splats in the changed tetrahedra are bound again (CPU) and the binding is uploaded.
    ///
    ///   -surgeo-organ-splats [mm]     turn it on (spacing in mm of the organ's own frame, default 1)
    ///   -surgeo-organ-splat-size f    quad half size in spacings (default 0.8)
    ///   -surgeo-organ-splat-band f    shell thickness in spacings (default 1.0)
    ///   -surgeo-organ-splat-both      draw the old surface as well (for side by side checks)
    /// Costs are logged every 300 frames ("Surgeo: organ splats ...").
    /// </summary>
    [DisallowMultipleComponent]
    [DefaultExecutionOrder(300)]
    public sealed class DissectSplatRenderer : MonoBehaviour
    {
        public float SplatSpacing = 0.001f;
        public float SplatSize = 0.8f;
        public float Band = 1.0f;
        public bool KeepOldSurface;

        public int SplatCount => _count;
        public double BakeMilliseconds { get; private set; }
        public double LastBindMilliseconds { get; private set; }

        [System.Runtime.InteropServices.StructLayout(System.Runtime.InteropServices.LayoutKind.Sequential)]
        private struct SplatRest { public Vector3 Pos; public float D0; public Vector3 N0; public float Pad; }   // 32 bytes

        [System.Runtime.InteropServices.StructLayout(System.Runtime.InteropServices.LayoutKind.Sequential)]
        private struct SplatBind { public int Slot; public float W0, W1, W2, W3; public float Dc; public Vector3 Nc; }   // 36 bytes

        private VolumetricOrganBody _organ;
        private ComputeShader _cs;
        private int _kCopy, _kParticle, _kSkin;
        private GraphicsBuffer _pos, _copyParticles, _dmInv, _copyWeight, _copyF, _used, _start, _copyList, _particleF;
        private GraphicsBuffer _restBuf, _bindBuf, _vb;
        private Mesh _mesh;
        private GameObject _drawObject;
        private MeshRenderer _oldRenderer;
        private int _renderVersion = int.MinValue;
        private int _count, _usedCount, _copyCount;

        // grid
        private Vec3 _lo;
        private float _h;
        private int _nx, _ny, _nz;
        private int[] _gridToSplat;
        // per splat (CPU)
        private Vec3[] _sPos;
        private float[] _sD0;
        private int[] _sGrid, _sTet;
        private float[] _sScore;
        private SplatRest[] _rest;
        private SplatBind[] _bind;

        // copy layout (rebuilt after a cut)
        private int[] _cParticles = Array.Empty<int>();
        private Vector3[] _cDmInv = Array.Empty<Vector3>();
        private float[] _cWeight = Array.Empty<float>();
        private VnCopy[] _cRef = Array.Empty<VnCopy>();
        private int[] _sLocal;
        private int[] _uUsed = Array.Empty<int>(), _uStart = Array.Empty<int>(), _uList = Array.Empty<int>();
        private readonly Dictionary<int, List<int>> _tetSlots = new Dictionary<int, List<int>>();
        private readonly Dictionary<int, long> _tetSig = new Dictionary<int, long>(), _tetSigNew = new Dictionary<int, long>();
        private readonly List<int> _changed = new List<int>();
        private readonly SmallHull _hull = new SmallHull();
        private readonly Vec3[] _fn = new Vec3[4];
        private readonly float[] _fo = new float[4];

        private readonly Stopwatch _watch = new Stopwatch();
        private double _mainMs, _bindMs;
        private int _frames, _binds;
        private CustomSampler _sampler;
        private Recorder _recorder;
        private double _gpuMs; private int _gpuFrames;

        // ------------------------------------------------------------------ command line

        public static void AttachIfRequested(VolumetricOrganBody organ)
        {
            if (!SurgeoCommandLine.Has("-surgeo-organ-splats")) return;
            var r = organ.GetComponent<DissectSplatRenderer>();
            if (r == null) r = organ.gameObject.AddComponent<DissectSplatRenderer>();
            string mm = SurgeoCommandLine.RawValue("-surgeo-organ-splats");
            if (!string.IsNullOrEmpty(mm) && !mm.StartsWith("-") && float.TryParse(mm, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out float v) && v > 0) r.SplatSpacing = v * 1e-3f;
            string s = SurgeoCommandLine.RawValue("-surgeo-organ-splat-size");
            if (!string.IsNullOrEmpty(s) && float.TryParse(s, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out v) && v > 0) r.SplatSize = v;
            s = SurgeoCommandLine.RawValue("-surgeo-organ-splat-band");
            if (!string.IsNullOrEmpty(s) && float.TryParse(s, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out v) && v > 0) r.Band = v;
            r.KeepOldSurface = SurgeoCommandLine.Has("-surgeo-organ-splat-both");
            r.Bind(organ);
        }

        // ------------------------------------------------------------------ build

        public void Bind(VolumetricOrganBody organ)
        {
            Release();
            _organ = organ;
            _cs = Resources.Load<ComputeShader>("Surgeo/DissectSplat");
            if (_cs == null || !SystemInfo.supportsComputeShaders) { Debug.LogError("Surgeo: DissectSplat compute shader missing or unsupported; organ splats off."); enabled = false; return; }
            _cs = Instantiate(_cs);
            _kCopy = _cs.FindKernel("CopyMatrices"); _kParticle = _cs.FindKernel("ParticleMatrices"); _kSkin = _cs.FindKernel("SkinSplats");
            _sampler = CustomSampler.Create("Surgeo.OrganSplats", true);
            _recorder = _sampler.GetRecorder(); _recorder.enabled = true;
            var watch = Stopwatch.StartNew();
            Bake();
            BakeMilliseconds = watch.Elapsed.TotalMilliseconds;
            BuildDrawObject();
            _renderVersion = int.MinValue;
            Debug.Log("Surgeo: organ splats on '" + organ.name + "': " + _count + " splats " + (SplatSpacing * 1e3f).ToString("0.###") + " mm apart (grid " + _nx + "x" + _ny + "x" + _nz +
                      "), quad half size " + SplatSize.ToString("0.##") + ", band " + Band.ToString("0.##") + "; baked in " + BakeMilliseconds.ToString("0") + " ms.");
        }

        private float FrameScale()
        {
            // The spacing is given in the organ's local frame; the model lives in simulation space.
            Matrix4x4 m = _organ.Body.SimToWorld;
            Matrix4x4 l = transform.worldToLocalMatrix * m;
            return CoreConvert.UniformScale(l);
        }

        private void Bake()
        {
            VolumetricOrganModel model = _organ.Model;
            VirtualNodeMesh mesh = model.Mesh;
            MeshData surf = model.SourceSurface;
            float simPerLocal = 1f / Math.Max(1e-9f, FrameScale());
            _h = SplatSpacing * simPerLocal;
            float h = _h;

            Vec3 lo = Vec3.PositiveInfinity, hi = Vec3.NegativeInfinity;
            foreach (Vec3 p in surf.Positions) { lo = Vec3.Min(lo, p); hi = Vec3.Max(hi, p); }
            for (int t = 0; t < mesh.TetSlotCount; t++)
            {
                if (!mesh.IsAlive(t)) continue;
                for (int k = 0; k < 4; k++) { Vec3 p = mesh.Rest[mesh.Node(t, k)]; lo = Vec3.Min(lo, p); hi = Vec3.Max(hi, p); }
            }
            lo -= new Vec3(2f * h); hi += new Vec3(2f * h);
            _lo = lo;
            _nx = (int)Math.Ceiling((hi.x - lo.x) / h) + 1; _ny = (int)Math.Ceiling((hi.y - lo.y) / h) + 1; _nz = (int)Math.Ceiling((hi.z - lo.z) / h) + 1;
            long n = (long)_nx * _ny * _nz;
            if (n > 40_000_000) throw new InvalidOperationException("organ splat grid too large (" + n + " points); raise the spacing");

            // 1) signed distance to the source surface near it (smooth vertex normals give the sign and the normal)
            int vn = surf.Positions.Length;
            var vnorm = new Vec3[vn];
            for (int t = 0; t < surf.TriangleCount; t++)
            {
                surf.GetTriangle(t, out int a, out int b, out int c);
                Vec3 fn = Vec3.Cross(surf.Positions[b] - surf.Positions[a], surf.Positions[c] - surf.Positions[a]);
                vnorm[a] += fn; vnorm[b] += fn; vnorm[c] += fn;
            }
            for (int i = 0; i < vn; i++) { float l = vnorm[i].Length; vnorm[i] = l > 0 ? vnorm[i] / l : Vec3.UnitY; }
            float far = 2.5f * h;
            var dist2 = new float[n];
            var near = new Vec3[n];
            var nrm = new Vec3[n];
            for (long g = 0; g < n; g++) dist2[g] = float.PositiveInfinity;
            for (int t = 0; t < surf.TriangleCount; t++)
            {
                surf.GetTriangle(t, out int a, out int b, out int c);
                Vec3 A = surf.Positions[a], B = surf.Positions[b], C = surf.Positions[c];
                Vec3 tlo = Vec3.Min(A, Vec3.Min(B, C)) - new Vec3(far), thi = Vec3.Max(A, Vec3.Max(B, C)) + new Vec3(far);
                GridRange(tlo, thi, out int i0, out int j0, out int k0, out int i1, out int j1, out int k1);
                for (int k = k0; k <= k1; k++)
                for (int j = j0; j <= j1; j++)
                for (int i = i0; i <= i1; i++)
                {
                    long g = i + (long)_nx * (j + (long)_ny * k);
                    Vec3 p = GridPos(i, j, k);
                    Vec3 q = ClosestOnTriangle(p, A, B, C, out float u, out float v, out float w);
                    float d2 = Vec3.DistanceSq(p, q);
                    if (d2 < dist2[g])
                    {
                        dist2[g] = d2; near[g] = q;
                        Vec3 nq = vnorm[a] * u + vnorm[b] * v + vnorm[c] * w;
                        float l = nq.Length; nrm[g] = l > 0 ? nq / l : Vec3.UnitY;
                    }
                }
            }

            // 2) the tetrahedron that holds each point (or, near the surface, the one it is least outside of)
            var tet = new int[n];
            var score = new float[n];
            for (long g = 0; g < n; g++) { tet[g] = -1; score[g] = float.NegativeInfinity; }
            for (int t = 0; t < mesh.TetSlotCount; t++)
            {
                if (!mesh.IsAlive(t)) continue;
                AssignTet(t, tet, score, null, 1.5f * h);
            }

            // 3) keep the points inside the organ (or within half a spacing outside of it) that have a tetrahedron
            var keep = new List<long>(1 << 16);
            var d0 = new float[n];
            for (long g = 0; g < n; g++)
            {
                if (tet[g] < 0) continue;
                float d;
                if (dist2[g] <= far * far)
                {
                    Vec3 p = GridPos(g);
                    float s = Vec3.Dot(p - near[g], nrm[g]) >= 0f ? 1f : -1f;
                    d = s * (float)Math.Sqrt(dist2[g]);
                }
                else
                {
                    if (score[g] < -1e-4f) continue;       // far from the surface and outside every tetrahedron
                    d = -far;                               // deep inside
                    nrm[g] = Vec3.UnitY;
                }
                if (d > 0.5f * h) continue;
                if (score[g] < -1e-4f && d < -0.5f * h) continue;  // inside the surface but outside the tet mesh, deep: the tets will not move it well
                d0[g] = d;
                keep.Add(g);
            }
            _count = keep.Count;
            _gridToSplat = new int[n];
            for (long g = 0; g < n; g++) _gridToSplat[g] = -1;
            _sPos = new Vec3[_count]; _sD0 = new float[_count]; _sGrid = new int[_count]; _sTet = new int[_count]; _sScore = new float[_count]; _sLocal = new int[_count];
            _rest = new SplatRest[_count]; _bind = new SplatBind[_count];
            for (int s = 0; s < _count; s++)
            {
                long g = keep[s];
                _gridToSplat[g] = s;
                Vec3 p = GridPos(g);
                _sPos[s] = p; _sD0[s] = d0[g]; _sGrid[s] = (int)g; _sTet[s] = tet[g]; _sScore[s] = score[g];
                _rest[s] = new SplatRest { Pos = new Vector3(p.x, p.y, p.z), D0 = d0[g], N0 = new Vector3(nrm[g].x, nrm[g].y, nrm[g].z) };
                _bind[s] = new SplatBind { Slot = -1, Dc = 1e9f };
            }
        }

        private void GridRange(Vec3 lo, Vec3 hi, out int i0, out int j0, out int k0, out int i1, out int j1, out int k1)
        {
            i0 = Math.Max(0, (int)Math.Ceiling((lo.x - _lo.x) / _h)); i1 = Math.Min(_nx - 1, (int)Math.Floor((hi.x - _lo.x) / _h));
            j0 = Math.Max(0, (int)Math.Ceiling((lo.y - _lo.y) / _h)); j1 = Math.Min(_ny - 1, (int)Math.Floor((hi.y - _lo.y) / _h));
            k0 = Math.Max(0, (int)Math.Ceiling((lo.z - _lo.z) / _h)); k1 = Math.Min(_nz - 1, (int)Math.Floor((hi.z - _lo.z) / _h));
        }
        private Vec3 GridPos(int i, int j, int k) => new Vec3(_lo.x + i * _h, _lo.y + j * _h, _lo.z + k * _h);
        private Vec3 GridPos(long g) { int i = (int)(g % _nx); long r = g / _nx; int j = (int)(r % _ny); int k = (int)(r / _ny); return GridPos(i, j, k); }

        /// <summary>Barycentric score of the grid points round tetrahedron t: the smallest barycentric coordinate times the tet's size (about a distance; at least 0 inside).</summary>
        private void AssignTet(int t, int[] tetOfGrid, float[] scoreOfGrid, int[] splatOnly, float pad)
        {
            VirtualNodeMesh mesh = _organ.Model.Mesh;
            Vec3 A = mesh.Rest[mesh.Node(t, 0)], B = mesh.Rest[mesh.Node(t, 1)], C = mesh.Rest[mesh.Node(t, 2)], D = mesh.Rest[mesh.Node(t, 3)];
            if (!Inverse(B - A, C - A, D - A, out Mat3 inv, out float vol6)) return;
            float size = (float)Math.Cbrt(Math.Abs(vol6));
            Vec3 tlo = Vec3.Min(Vec3.Min(A, B), Vec3.Min(C, D)) - new Vec3(pad), thi = Vec3.Max(Vec3.Max(A, B), Vec3.Max(C, D)) + new Vec3(pad);
            GridRange(tlo, thi, out int i0, out int j0, out int k0, out int i1, out int j1, out int k1);
            for (int k = k0; k <= k1; k++)
            for (int j = j0; j <= j1; j++)
            for (int i = i0; i <= i1; i++)
            {
                long g = i + (long)_nx * (j + (long)_ny * k);
                if (splatOnly != null && _gridToSplat[g] < 0) continue;
                Vec3 b = inv * (GridPos(i, j, k) - A);
                float b0 = 1f - b.x - b.y - b.z;
                float sc = Math.Min(Math.Min(b0, b.x), Math.Min(b.y, b.z)) * size;
                if (sc > scoreOfGrid[g]) { scoreOfGrid[g] = sc; tetOfGrid[g] = t; }
            }
        }

        private static bool Inverse(Vec3 c0, Vec3 c1, Vec3 c2, out Mat3 inv, out float det)
        {
            Mat3 m = Mat3.FromColumns(c0, c1, c2);
            det = Vec3.Dot(c0, Vec3.Cross(c1, c2));
            inv = Mat3.Identity;
            if (!(Math.Abs(det) > 1e-30f)) return false;
            Vec3 r0 = Vec3.Cross(c1, c2) / det, r1 = Vec3.Cross(c2, c0) / det, r2 = Vec3.Cross(c0, c1) / det;
            inv = new Mat3(r0.x, r0.y, r0.z, r1.x, r1.y, r1.z, r2.x, r2.y, r2.z);
            return true;
        }

        private static Vec3 ClosestOnTriangle(Vec3 p, Vec3 a, Vec3 b, Vec3 c, out float u, out float v, out float w)
        {
            // Ericson, Real-Time Collision Detection 5.1.5; (u, v, w) are the weights of a, b, c.
            Vec3 ab = b - a, ac = c - a, ap = p - a;
            float d1 = Vec3.Dot(ab, ap), d2 = Vec3.Dot(ac, ap);
            if (d1 <= 0f && d2 <= 0f) { u = 1; v = 0; w = 0; return a; }
            Vec3 bp = p - b; float d3 = Vec3.Dot(ab, bp), d4 = Vec3.Dot(ac, bp);
            if (d3 >= 0f && d4 <= d3) { u = 0; v = 1; w = 0; return b; }
            float vc = d1 * d4 - d3 * d2;
            if (vc <= 0f && d1 >= 0f && d3 <= 0f) { float t = d1 / (d1 - d3); u = 1 - t; v = t; w = 0; return a + ab * t; }
            Vec3 cp = p - c; float d5 = Vec3.Dot(ab, cp), d6 = Vec3.Dot(ac, cp);
            if (d6 >= 0f && d5 <= d6) { u = 0; v = 0; w = 1; return c; }
            float vb = d5 * d2 - d1 * d6;
            if (vb <= 0f && d2 >= 0f && d6 <= 0f) { float t = d2 / (d2 - d6); u = 1 - t; v = 0; w = t; return a + ac * t; }
            float va = d3 * d6 - d5 * d4;
            if (va <= 0f && (d4 - d3) >= 0f && (d5 - d6) >= 0f) { float t = (d4 - d3) / ((d4 - d3) + (d5 - d6)); u = 0; v = 1 - t; w = t; return b + (c - b) * t; }
            float denom = 1f / (va + vb + vc);
            float vv = vb * denom, ww = vc * denom;
            u = 1f - vv - ww; v = vv; w = ww;
            return a + ab * vv + ac * ww;
        }

        // ------------------------------------------------------------------ binding (after every cut)

        private void Rebind()
        {
            VirtualNodeMesh mesh = _organ.Model.Mesh;
            // Copy layout for the F passes, from every live tetrahedron's copies (the surface renderer keeps copies
            // only for tetrahedra on the surface or a cut, so its list leaves holes where splats sit in inner tets).
            int nc = 0;
            for (int t = 0; t < mesh.TetSlotCount; t++) if (mesh.IsAlive(t)) { List<VnCopy> cl = mesh.Copies(t); if (cl != null) nc += cl.Count; }
            _copyCount = nc;
            if (_cParticles.Length < 4 * nc) { _cParticles = new int[4 * nc + 4096]; _cDmInv = new Vector3[3 * nc + 3072]; _cWeight = new float[nc + 1024]; _cRef = new VnCopy[nc + 1024]; }
            int maxP = 0;
            foreach (var l in _tetSlots.Values) l.Clear();
            _tetSigNew.Clear();
            int ci = 0;
            for (int t = 0; t < mesh.TetSlotCount; t++)
            {
                if (!mesh.IsAlive(t)) continue;
                List<VnCopy> cl = mesh.Copies(t);
                if (cl == null || cl.Count == 0) continue;
                Vec3 r0 = mesh.Rest[mesh.Node(t, 0)];
                Mat3 dm = Mat3.FromColumns(mesh.Rest[mesh.Node(t, 1)] - r0, mesh.Rest[mesh.Node(t, 2)] - r0, mesh.Rest[mesh.Node(t, 3)] - r0);
                if (!dm.TryInverse(out Mat3 d)) d = Mat3.Identity;
                if (!_tetSlots.TryGetValue(t, out List<int> list)) { list = new List<int>(2); _tetSlots[t] = list; }
                long sigT = 0;
                foreach (VnCopy cr in cl)
                {
                    bool live = cr.IsValid;
                    for (int k = 0; k < 4; k++) { int p = cr.P[k]; _cParticles[4 * ci + k] = live ? p : 0; if (live) maxP = Math.Max(maxP, p); }
                    _cDmInv[3 * ci] = new Vector3(d.m00, d.m01, d.m02); _cDmInv[3 * ci + 1] = new Vector3(d.m10, d.m11, d.m12); _cDmInv[3 * ci + 2] = new Vector3(d.m20, d.m21, d.m22);
                    _cWeight[ci] = live ? Math.Max(1e-3f, cr.Frac) : 0f;
                    _cRef[ci] = cr;
                    if (live)
                    {
                        list.Add(ci);
                        long sig = ((long)cr.Id * 1000003L) ^ ((long)cr.Real << 40) ^ ((long)cr.P[0] << 8) ^ ((long)cr.P[3] << 28);
                        sigT = sigT * 31 + sig;
                    }
                    ci++;
                }
                _tetSigNew[t] = sigT;
            }
            // particle -> copies (CSR)
            int np = maxP + 1;
            var cnt = new int[np + 1];
            for (int c = 0; c < nc; c++) if (_cWeight[c] > 0f) for (int k = 0; k < 4; k++) cnt[_cParticles[4 * c + k]]++;
            int used = 0; for (int p = 0; p < np; p++) if (cnt[p] > 0) used++;
            if (_uUsed.Length < used) _uUsed = new int[used + 256];
            if (_uStart.Length < used + 1) _uStart = new int[used + 257];
            var at = new int[np];
            int u = 0, e = 0;
            for (int p = 0; p < np; p++) { if (cnt[p] == 0) continue; _uUsed[u] = p; _uStart[u] = e; at[p] = e; e += cnt[p]; u++; }
            _uStart[u] = e;
            if (_uList.Length < e) _uList = new int[e + 1024];
            for (int c = 0; c < nc; c++) if (_cWeight[c] > 0f) for (int k = 0; k < 4; k++) _uList[at[_cParticles[4 * c + k]]++] = c;
            _usedCount = used;

            // tetrahedra whose copies changed (or are new); splats whose tetrahedron died look for a new one among them
            _changed.Clear();
            foreach (var kv in _tetSigNew)
                if (!_tetSig.TryGetValue(kv.Key, out long s) || s != kv.Value) _changed.Add(kv.Key);
            bool first = _tetSig.Count == 0;
            _tetSig.Clear(); foreach (var kv in _tetSigNew) _tetSig[kv.Key] = kv.Value;
            if (!first)
            {
                bool anyDead = false;
                for (int s = 0; s < _count; s++) if (_sTet[s] < 0 || !mesh.IsAlive(_sTet[s])) { _sScore[s] = float.NegativeInfinity; _sTet[s] = -1; anyDead = true; }
                if (anyDead) foreach (int t in _changed) RetetSplats(t);
            }
            // assign each splat in a changed tetrahedron to the copy (piece) that holds it, with its distance to the piece's cut faces
            // Slots are packed again on every rebind: splats in unchanged tetrahedra keep their piece (the same copy
            // index within the tetrahedron) and only those in changed ones are classified again.
            var touched = new HashSet<int>(_changed);
            for (int s = 0; s < _count; s++)
            {
                int t = _sTet[s];
                if (t < 0 || !mesh.IsAlive(t) || !_tetSlots.TryGetValue(t, out List<int> sl) || sl.Count == 0) { _bind[s].Slot = -1; _sLocal[s] = -1; continue; }
                if (!first && !touched.Contains(t) && _sLocal[s] >= 0 && _sLocal[s] < sl.Count) { _bind[s].Slot = sl[_sLocal[s]]; continue; }
                BindSplat(s, t, mesh);
            }
        }

        private void RetetSplats(int t)
        {
            VirtualNodeMesh mesh = _organ.Model.Mesh;
            Vec3 A = mesh.Rest[mesh.Node(t, 0)], B = mesh.Rest[mesh.Node(t, 1)], C = mesh.Rest[mesh.Node(t, 2)], D = mesh.Rest[mesh.Node(t, 3)];
            if (!Inverse(B - A, C - A, D - A, out Mat3 inv, out float vol6)) return;
            float size = (float)Math.Cbrt(Math.Abs(vol6));
            float pad = 1.5f * _h;
            Vec3 tlo = Vec3.Min(Vec3.Min(A, B), Vec3.Min(C, D)) - new Vec3(pad), thi = Vec3.Max(Vec3.Max(A, B), Vec3.Max(C, D)) + new Vec3(pad);
            GridRange(tlo, thi, out int i0, out int j0, out int k0, out int i1, out int j1, out int k1);
            for (int k = k0; k <= k1; k++)
            for (int j = j0; j <= j1; j++)
            for (int i = i0; i <= i1; i++)
            {
                long g = i + (long)_nx * (j + (long)_ny * k);
                int s = _gridToSplat[g];
                if (s < 0) continue;
                int cur = _sTet[s];
                if (cur >= 0 && _sScore[s] >= 0f) continue;   // already inside a live tetrahedron
                Vec3 b = inv * (_sPos[s] - A);
                float b0 = 1f - b.x - b.y - b.z;
                float sc = Math.Min(Math.Min(b0, b.x), Math.Min(b.y, b.z)) * size;
                if (sc > _sScore[s]) { _sScore[s] = sc; _sTet[s] = t; }
            }
        }

        private void BindSplat(int s, int t, VirtualNodeMesh mesh)
        {
            Vec3 p = _sPos[s];
            Vec3 A = mesh.Rest[mesh.Node(t, 0)], B = mesh.Rest[mesh.Node(t, 1)], C = mesh.Rest[mesh.Node(t, 2)], D = mesh.Rest[mesh.Node(t, 3)];
            if (!Inverse(B - A, C - A, D - A, out Mat3 inv, out _)) { _bind[s].Slot = -1; return; }
            Vec3 b = inv * (p - A);
            var bind = new SplatBind { Slot = -1, W0 = 1f - b.x - b.y - b.z, W1 = b.x, W2 = b.y, W3 = b.z, Dc = 1e9f };
            _sLocal[s] = -1;
            if (!_tetSlots.TryGetValue(t, out List<int> slots) || slots.Count == 0) { _bind[s] = bind; return; }
            if (slots.Count == 1 && _cRef[slots[0]].Real == 0xF) { bind.Slot = slots[0]; _sLocal[s] = 0; _bind[s] = bind; return; }
            // tetrahedron face planes (outward), to tell the cut faces of a piece from the tet's own faces
            Vec3 cen = (A + B + C + D) * 0.25f;
            Vec3[] fn = _fn; float[] fo = _fo;
            Face(B, C, D, cen, out fn[0], out fo[0]); Face(A, C, D, cen, out fn[1], out fo[1]);
            Face(A, B, D, cen, out fn[2], out fo[2]); Face(A, B, C, cen, out fn[3], out fo[3]);
            float scale = (float)Math.Cbrt(Math.Abs(mesh.RestVolume(t)) * 6.0 + 1e-30);
            float bestOut = float.PositiveInfinity, bestDc = 1e9f; Vec3 bestNc = Vec3.UnitY; int bestSlot = -1, bestLocal = -1;
            for (int li = 0; li < slots.Count; li++)
            {
                int c = slots[li];
                VnCopy cr = _cRef[c];
                if (cr.Real == 0xF)
                {
                    float o4 = float.NegativeInfinity;
                    for (int q = 0; q < 4; q++) o4 = Math.Max(o4, Vec3.Dot(fn[q], p) - fo[q]);
                    if (o4 < bestOut) { bestOut = o4; bestSlot = c; bestLocal = li; bestDc = 1e9f; }
                    continue;
                }
                if (!mesh.Region(t, cr.Real, _hull)) continue;
                float outside = float.NegativeInfinity, dc = 1e9f; Vec3 nc = Vec3.UnitY;
                for (int f = 0; f < _hull.Faces.Count; f++)
                {
                    Vec3 n = _hull.Normals[f]; float o = _hull.Offsets[f];
                    float sd = Vec3.Dot(n, p) - o;                  // > 0 outside this face
                    outside = Math.Max(outside, sd);
                    bool tetFace = false;
                    for (int q = 0; q < 4; q++) if (Vec3.Dot(n, fn[q]) > 0.9999f && Math.Abs(o - fo[q]) < 1e-4f * scale) { tetFace = true; break; }
                    if (!tetFace && -sd < dc) { dc = -sd; nc = n; }
                }
                if (outside < bestOut) { bestOut = outside; bestSlot = c; bestLocal = li; bestDc = dc; bestNc = nc; }
            }
            if (bestSlot < 0 || bestOut > 0.75f * _h) { _bind[s] = bind; return; }
            bind.Slot = bestSlot; _sLocal[s] = bestLocal; bind.Dc = bestDc; bind.Nc = new Vector3(bestNc.x, bestNc.y, bestNc.z);
            _bind[s] = bind;
        }

        private static void Face(Vec3 a, Vec3 b, Vec3 c, Vec3 cen, out Vec3 n, out float o)
        {
            n = Vec3.Cross(b - a, c - a); float l = n.Length; n = l > 0 ? n / l : Vec3.UnitY;
            o = Vec3.Dot(n, a);
            if (Vec3.Dot(n, cen) - o > 0f) { n = -n; o = -o; }
        }

        // ------------------------------------------------------------------ drawing

        private void BuildDrawObject()
        {
            MeshRenderer organRenderer = _organ.GetComponent<MeshRenderer>();
            _oldRenderer = organRenderer;
            _drawObject = new GameObject(name + " (splats)");
            _drawObject.transform.SetParent(transform, false);
            var mf = _drawObject.AddComponent<MeshFilter>();
            var mr = _drawObject.AddComponent<MeshRenderer>();
            mr.shadowCastingMode = ShadowCastingMode.On;
            Material[] src = organRenderer != null ? organRenderer.sharedMaterials : new Material[0];
            var mats = new Material[2];
            for (int i = 0; i < 2; i++) mats[i] = SplatMaterial(src.Length > i ? src[i] : (src.Length > 0 ? src[0] : null));
            mr.sharedMaterials = mats;

            int quads = 2 * _count;
            _mesh = new Mesh { name = name + "_splats", indexFormat = IndexFormat.UInt32 };
            _mesh.vertexBufferTarget |= GraphicsBuffer.Target.Raw;
            _mesh.SetVertexBufferParams(4 * quads,
                new VertexAttributeDescriptor(VertexAttribute.Position, VertexAttributeFormat.Float32, 3),
                new VertexAttributeDescriptor(VertexAttribute.Normal, VertexAttributeFormat.Float32, 3),
                new VertexAttributeDescriptor(VertexAttribute.Color, VertexAttributeFormat.UNorm8, 4),
                new VertexAttributeDescriptor(VertexAttribute.TexCoord0, VertexAttributeFormat.Float32, 2),
                new VertexAttributeDescriptor(VertexAttribute.TexCoord1, VertexAttributeFormat.Float32, 2),
                new VertexAttributeDescriptor(VertexAttribute.TexCoord2, VertexAttributeFormat.Float32, 2),
                new VertexAttributeDescriptor(VertexAttribute.TexCoord3, VertexAttributeFormat.Float32, 2));
            var idx = new int[6 * quads];
            for (int q = 0; q < quads; q++)
            {
                int v = 4 * q, i = 6 * q;
                idx[i] = v; idx[i + 1] = v + 1; idx[i + 2] = v + 2; idx[i + 3] = v; idx[i + 4] = v + 2; idx[i + 5] = v + 3;
            }
            _mesh.SetIndexBufferParams(idx.Length, IndexFormat.UInt32);
            _mesh.SetIndexBufferData(idx, 0, 0, idx.Length, MeshUpdateFlags.DontRecalculateBounds | MeshUpdateFlags.DontValidateIndices);
            _mesh.subMeshCount = 2;
            _mesh.SetSubMesh(0, new SubMeshDescriptor(0, 6 * _count), MeshUpdateFlags.DontRecalculateBounds | MeshUpdateFlags.DontValidateIndices);
            _mesh.SetSubMesh(1, new SubMeshDescriptor(6 * _count, 6 * _count), MeshUpdateFlags.DontRecalculateBounds | MeshUpdateFlags.DontValidateIndices);
            _mesh.bounds = new Bounds(Vector3.zero, Vector3.one * 10f);
            mf.sharedMesh = _mesh;
            _vb = _mesh.GetVertexBuffer(0);

            _restBuf = new GraphicsBuffer(GraphicsBuffer.Target.Structured, Math.Max(1, _count), 32);
            _restBuf.SetData(_rest);
            _bindBuf = new GraphicsBuffer(GraphicsBuffer.Target.Structured, Math.Max(1, _count), 36);
            _cs.SetInt("_Stride", _mesh.GetVertexBufferStride(0));
            _cs.SetInt("_OffNormal", _mesh.GetVertexAttributeOffset(VertexAttribute.Normal));
            _cs.SetInt("_OffColor", _mesh.GetVertexAttributeOffset(VertexAttribute.Color));
            _cs.SetInt("_OffUV0", _mesh.GetVertexAttributeOffset(VertexAttribute.TexCoord0));
            _cs.SetInt("_OffUV1", _mesh.GetVertexAttributeOffset(VertexAttribute.TexCoord1));
            _cs.SetInt("_OffUV2", _mesh.GetVertexAttributeOffset(VertexAttribute.TexCoord2));
            _cs.SetInt("_OffUV3", _mesh.GetVertexAttributeOffset(VertexAttribute.TexCoord3));
            _cs.SetInt("_SplatCount", _count);
            _cs.SetFloat("_Spacing", _h);
            _cs.SetFloat("_Half", SplatSize * _h);
            _cs.SetFloat("_Band", Band * _h);
            _cs.SetBuffer(_kSkin, "_Rest", _restBuf);
            _cs.SetBuffer(_kSkin, "_Bind", _bindBuf);
            _cs.SetBuffer(_kSkin, "_Vertices", _vb);
            if (organRenderer != null && !KeepOldSurface) organRenderer.enabled = false;
        }

        private static readonly int SplatProp = Shader.PropertyToID("_SurgeoSplat");
        internal static Material SplatMaterial(Material src)
        {
            Material baked = src != null ? Resources.Load<Material>("Surgeo/DissectSplat/" + src.name + "_Splat") : null;
            if (baked != null) return baked;
            var m = src != null ? new Material(src) : new Material(Shader.Find("Surgeo/TissueHDRP"));
            m.name = (src != null ? src.name : "Tissue") + "_Splat (runtime)";
            ConfigureSplatMaterial(m);
            if (src != null) Debug.LogWarning("Surgeo: no baked splat material for '" + src.name + "' (Resources/Surgeo/DissectSplat); using a runtime copy, whose alpha test variant may be missing in a player.");
            return m;
        }

        /// <summary>Alpha tested round disks (the editor bake uses this too).</summary>
        public static void ConfigureSplatMaterial(Material m)
        {
            if (m.HasProperty(SplatProp)) m.SetFloat(SplatProp, 1f);
            if (m.HasProperty("_AlphaCutoffEnable")) m.SetFloat("_AlphaCutoffEnable", 1f);
            if (m.HasProperty("_AlphaCutoff")) m.SetFloat("_AlphaCutoff", 0.5f);
            m.EnableKeyword("_ALPHATEST_ON");
            m.renderQueue = (int)RenderQueue.AlphaTest;
            if (m.HasProperty("_ZTestGBuffer")) m.SetFloat("_ZTestGBuffer", (float)CompareFunction.Equal);
        }

        private void Release()
        {
            _pos?.Dispose(); _copyParticles?.Dispose(); _dmInv?.Dispose(); _copyWeight?.Dispose(); _copyF?.Dispose();
            _used?.Dispose(); _start?.Dispose(); _copyList?.Dispose(); _particleF?.Dispose(); _restBuf?.Dispose(); _bindBuf?.Dispose(); _vb?.Dispose();
            _pos = _copyParticles = _dmInv = _copyWeight = _copyF = _used = _start = _copyList = _particleF = _restBuf = _bindBuf = _vb = null;
            if (_drawObject != null) Destroy(_drawObject);
            if (_mesh != null) Destroy(_mesh);
            _drawObject = null; _mesh = null;
            _tetSig.Clear();
            if (_oldRenderer != null) _oldRenderer.enabled = true;
        }

        private void OnDestroy() => Release();
        private void OnDisable() { if (_oldRenderer != null) _oldRenderer.enabled = true; }
        private void OnEnable() { if (_oldRenderer != null && _drawObject != null && !KeepOldSurface) _oldRenderer.enabled = false; }

        private static void Grow(ref GraphicsBuffer b, int count, int stride)
        {
            count = Math.Max(16, count);
            if (b != null && b.count >= count) return;
            b?.Dispose();
            b = new GraphicsBuffer(GraphicsBuffer.Target.Structured, Mathf.NextPowerOfTwo(count), stride);
        }

        private void LateUpdate()
        {
            if (_organ == null || _organ.Model == null || _organ.Body == null || _organ.Body.State == null || _organ.TissueRenderer == null || _organ.TissueRenderer.Render == null || _mesh == null) return;
            _watch.Restart();
            VolumetricOrganRender render = _organ.TissueRenderer.Render;
            if (render.Version != _renderVersion)
            {
                var bw = Stopwatch.StartNew();
                Rebind();
                Grow(ref _copyParticles, 4 * _copyCount, 4); _copyParticles.SetData(_cParticles, 0, 0, 4 * _copyCount);
                Grow(ref _dmInv, 3 * _copyCount, 12); _dmInv.SetData(_cDmInv, 0, 0, 3 * _copyCount);
                Grow(ref _copyWeight, _copyCount, 4); _copyWeight.SetData(_cWeight, 0, 0, _copyCount);
                Grow(ref _copyF, 3 * _copyCount, 12);
                Grow(ref _used, _usedCount, 4); _used.SetData(_uUsed, 0, 0, _usedCount);
                Grow(ref _start, _usedCount + 1, 4); _start.SetData(_uStart, 0, 0, _usedCount + 1);
                int listLen = _uStart[_usedCount];
                Grow(ref _copyList, listLen, 4); _copyList.SetData(_uList, 0, 0, listLen);
                _bindBuf.SetData(_bind);
                _renderVersion = render.Version;
                LastBindMilliseconds = bw.Elapsed.TotalMilliseconds;
                _bindMs += LastBindMilliseconds; _binds++;
            }
            var state = _organ.Body.State;
            int np = state.ParticleCount;
            Grow(ref _pos, np, 12);
            _pos.SetData(state.Positions, 0, 0, np);
            Grow(ref _particleF, np, 36);

            Matrix4x4 m = transform.worldToLocalMatrix * _organ.Body.SimToWorld;
            Matrix4x4 nm = m.inverse.transpose;
            _cs.SetVector("_ToLocal0", m.GetRow(0)); _cs.SetVector("_ToLocal1", m.GetRow(1)); _cs.SetVector("_ToLocal2", m.GetRow(2));
            _cs.SetVector("_Normal0", nm.GetRow(0)); _cs.SetVector("_Normal1", nm.GetRow(1)); _cs.SetVector("_Normal2", nm.GetRow(2));
            _cs.SetInt("_CopyCount", _copyCount); _cs.SetInt("_UsedCount", _usedCount);
            _cs.SetBuffer(_kCopy, "_Positions", _pos); _cs.SetBuffer(_kCopy, "_CopyParticles", _copyParticles); _cs.SetBuffer(_kCopy, "_DmInv", _dmInv);
            _cs.SetBuffer(_kCopy, "_CopyWeight", _copyWeight); _cs.SetBuffer(_kCopy, "_CopyF", _copyF);
            _cs.SetBuffer(_kParticle, "_Used", _used); _cs.SetBuffer(_kParticle, "_Start", _start); _cs.SetBuffer(_kParticle, "_CopyList", _copyList);
            _cs.SetBuffer(_kParticle, "_CopyWeight", _copyWeight); _cs.SetBuffer(_kParticle, "_CopyF", _copyF); _cs.SetBuffer(_kParticle, "_ParticleF", _particleF);
            _cs.SetBuffer(_kSkin, "_Positions", _pos); _cs.SetBuffer(_kSkin, "_CopyParticles", _copyParticles); _cs.SetBuffer(_kSkin, "_ParticleF", _particleF);
            _cs.SetBuffer(_kSkin, "_CopyF", _copyF);

            var cmd = CommandBufferPool.Get("Surgeo organ splats");
            cmd.BeginSample(_sampler);
            if (_copyCount > 0) cmd.DispatchCompute(_cs, _kCopy, (_copyCount + 127) / 128, 1, 1);
            if (_usedCount > 0) cmd.DispatchCompute(_cs, _kParticle, (_usedCount + 127) / 128, 1, 1);
            if (_count > 0) cmd.DispatchCompute(_cs, _kSkin, (_count + 127) / 128, 1, 1);
            cmd.EndSample(_sampler);
            Graphics.ExecuteCommandBuffer(cmd);
            CommandBufferPool.Release(cmd);

            Mesh old = _organ.TissueRenderer.Mesh;
            if (old != null) { Bounds b = old.bounds; b.Expand(0.05f); _mesh.bounds = b; }

            _mainMs += _watch.Elapsed.TotalMilliseconds; _frames++;
            if (_recorder != null && _recorder.isValid && _recorder.gpuElapsedNanoseconds > 0) { _gpuMs += _recorder.gpuElapsedNanoseconds * 1e-6; _gpuFrames++; }
            if (_frames >= 300)
            {
                Debug.Log("Surgeo: organ splats '" + _organ.name + "': " + _count + " splats, main thread " + (_mainMs / _frames).ToString("0.000") + " ms a frame (binds " + _binds +
                          (_binds > 0 ? ", " + (_bindMs / _binds).ToString("0.00") + " ms each" : "") + "), GPU skin " + (_gpuFrames > 0 ? (_gpuMs / _gpuFrames).ToString("0.000") + " ms" : "n/a") + ".");
                _mainMs = _bindMs = _gpuMs = 0; _frames = _binds = _gpuFrames = 0;
            }
        }
    }
}
