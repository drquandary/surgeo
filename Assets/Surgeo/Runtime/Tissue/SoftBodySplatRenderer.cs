using System;
using System.Collections.Generic;
using System.Diagnostics;
using Surgeo.Core;
using Surgeo.Core.Deformable;
using UnityEngine;
using UnityEngine.Profiling;
using UnityEngine.Rendering;
using UnityEngine.SceneManagement;
using Debug = UnityEngine.Debug;

namespace Surgeo.Runtime
{
    /// <summary>
    /// The Dissectible Anatomy way of drawing (see <see cref="DissectSplatRenderer"/>) for an ordinary XPBD soft body
    /// (the lap chole gall bladder wall and the like): no triangle surface, but a grid of volumetric splats filling the
    /// body's rest volume, each bound to the tetrahedron (volume constraint) that holds it, with its signed distance to
    /// the body's rest surface. Every frame DissectSplat.compute skins the splats in a thin shell at the surface through
    /// the smooth deformation gradient (per particle mean of its tets' F), pushes them onto the zero level and writes
    /// them as small alpha tested disks into a mesh drawn by HDRP with the body's own Surgeo/TissueHDRP materials (first
    /// submesh: outer surface; second: every other submesh of the wall, the lumen side). Physics, contact and clip
    /// audits are untouched; the old MeshRenderer is only hidden. Nothing is read back from the GPU.
    ///
    ///   -surgeo-body-splats [mm]          on (spacing in mm, world scale; default 0.3)
    ///   -surgeo-body-splat-names a;b      bodies whose name starts with one of these (default the gall bladder wall)
    ///   -surgeo-body-splat-size f         quad half size in spacings (default 0.8)
    ///   -surgeo-body-splat-band f         shell thickness in spacings (default 1.0)
    ///   -surgeo-body-splat-smooth n       Taubin passes on the rest surface before the distance field (default 4)
    /// After a cut or tear of the body (topology change) the splats are baked again from the new tets and surface.
    /// Costs are logged every 300 frames ("Surgeo: body splats ...").
    /// </summary>
    [DisallowMultipleComponent]
    [DefaultExecutionOrder(300)]
    public sealed class SoftBodySplatRenderer : MonoBehaviour
    {
        public const string DefaultNames = "Gall bladder (hollow organ wall)";

        public SoftBodyObject Body;
        public float SpacingWorld = 0.0003f;
        public float SplatSize = 0.8f;
        public float Band = 1.0f;
        public int SmoothPasses = 4;

        [System.Runtime.InteropServices.StructLayout(System.Runtime.InteropServices.LayoutKind.Sequential)]
        private struct SplatRest { public Vector3 Pos; public float D0; public Vector3 N0; public float Sub; }   // 32 bytes

        [System.Runtime.InteropServices.StructLayout(System.Runtime.InteropServices.LayoutKind.Sequential)]
        private struct SplatBind { public int Slot; public float W0, W1, W2, W3; public float Dc; public Vector3 Nc; }   // 36 bytes

        private ComputeShader _cs;
        private int _kCopy, _kParticle, _kSkin;
        private GraphicsBuffer _pos, _copyParticles, _dmInv, _copyWeight, _copyF, _used, _start, _copyList, _particleF, _restBuf, _bindBuf, _vb;
        private Mesh _mesh;
        private GameObject _drawObject, _shadowObject;
        private MeshFilter _shadowFilter;
        private MeshRenderer _oldRenderer;
        private int _count, _tetCount, _usedCount, _particles;
        private float _h;
        private int _topologyVersion = int.MinValue;
        private bool _active, _failed;
        private Action _afterStep;
        private CustomSampler _sampler;
        private Recorder _recorder;
        private readonly Stopwatch _watch = new Stopwatch();
        private double _mainMs, _gpuMs, _bakeMs;
        private int _frames, _gpuFrames, _bakes;

        // ------------------------------------------------------------------ command line

        [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.AfterSceneLoad)]
        private static void Install()
        {
            if (!SurgeoCommandLine.Has("-surgeo-body-splats")) return;
            SceneManager.sceneLoaded += (s, m) => TryAttach();
            TryAttach();
        }

        private static float Arg(string flag, float fallback)
        {
            string s = SurgeoCommandLine.RawValue(flag);
            return !string.IsNullOrEmpty(s) && !s.StartsWith("-") && float.TryParse(s, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out float v) && v > 0 ? v : fallback;
        }

        private static void TryAttach()
        {
            string names = SurgeoCommandLine.RawValue("-surgeo-body-splat-names");
            string[] prefixes = (string.IsNullOrEmpty(names) || names.StartsWith("-") ? DefaultNames : names).Split(';');
            foreach (SoftBodyObject b in FindObjectsByType<SoftBodyObject>(FindObjectsSortMode.None))
            {
                if (b.GetComponent<SoftBodySplatRenderer>() != null || b.GetComponent<VolumetricOrganBody>() != null) continue;
                if (DissectWorld.ClaimsBody(b.name) && !DissectWorld.OldSkin(b.name)) continue;   // the dissect world draws it from its own particles
                bool match = false;
                foreach (string p in prefixes) if (p.Length > 0 && b.name.StartsWith(p.Trim(), StringComparison.Ordinal)) match = true;
                if (DissectWorld.OldSkin(b.name)) match = true;
                if (!match) continue;
                var r = b.gameObject.AddComponent<SoftBodySplatRenderer>();
                r.Body = b;
                r.SpacingWorld = Arg("-surgeo-body-splats", 0.3f) * 1e-3f;
                r.SplatSize = Arg("-surgeo-body-splat-size", 0.8f);
                r.Band = Arg("-surgeo-body-splat-band", 1.0f);
                r.SmoothPasses = (int)Arg("-surgeo-body-splat-smooth", 4f);
                Debug.Log("Surgeo: body splats on '" + b.name + "' (" + (r.SpacingWorld * 1e3f).ToString("0.###") + " mm).");
            }
        }

        // ------------------------------------------------------------------ life cycle

        private void Start()
        {
            if (Body == null) Body = GetComponent<SoftBodyObject>();
            ComputeShader cs = Resources.Load<ComputeShader>("Surgeo/DissectSplat");
            if (cs == null || !SystemInfo.supportsComputeShaders) { Debug.LogError("Surgeo: DissectSplat compute shader missing or unsupported; body splats off."); enabled = false; return; }
            _cs = Instantiate(cs);
            _kCopy = _cs.FindKernel("CopyMatrices"); _kParticle = _cs.FindKernel("ParticleMatrices"); _kSkin = _cs.FindKernel("SkinSplats");
            _sampler = CustomSampler.Create("Surgeo.BodySplats", true);
            _recorder = _sampler.GetRecorder(); _recorder.enabled = true;
        }

        private void Update()
        {
            if (_failed || _cs == null || Body == null || !Body.IsReady || Body.State == null) return;
            if (_active && Body.State.TopologyVersion == _topologyVersion) return;
            try
            {
                var w = Stopwatch.StartNew();
                Build();
                _bakeMs = w.Elapsed.TotalMilliseconds; _bakes++;
                Debug.Log("Surgeo: body splats '" + Body.name + "': " + _count + " splats " + (SpacingWorld * 1e3f).ToString("0.###") + " mm apart in " + _tetCount + " tets, baked in " +
                          _bakeMs.ToString("0") + " ms" + (_bakes > 1 ? " (again after a topology change)" : "") + ".");
            }
            catch (Exception e)
            {
                Debug.LogError("Surgeo: body splats on '" + Body.name + "' failed, old drawing kept: " + e);
                _failed = true; Release(); return;
            }
            if (_afterStep == null && SoftBodyManager.Overlap) { _afterStep = Step; SoftBodyManager.AddAfterStep(1000, _afterStep); }
        }

        private void LateUpdate()
        {
            if (_active && _afterStep == null) Step();
        }

        private void OnDestroy()
        {
            if (_afterStep != null) { SoftBodyManager.RemoveAfterStep(_afterStep); _afterStep = null; }
            Release();
        }

        private void OnDisable() { if (_oldRenderer != null) _oldRenderer.forceRenderingOff = false; }
        private void OnEnable() { if (_oldRenderer != null && _active) _oldRenderer.forceRenderingOff = true; }

        private void Release()
        {
            _active = false;
            foreach (GraphicsBuffer b in new[] { _pos, _copyParticles, _dmInv, _copyWeight, _copyF, _used, _start, _copyList, _particleF, _restBuf, _bindBuf, _vb }) b?.Dispose();
            _pos = _copyParticles = _dmInv = _copyWeight = _copyF = _used = _start = _copyList = _particleF = _restBuf = _bindBuf = _vb = null;
            if (_drawObject != null) Destroy(_drawObject);
            if (_shadowObject != null) Destroy(_shadowObject);
            _shadowObject = null;
            if (_mesh != null) Destroy(_mesh);
            _drawObject = null; _mesh = null;
            if (_oldRenderer != null) _oldRenderer.forceRenderingOff = false;
            if (_contact != null)
            {
                if (Body != null && Body.SplatContact == _contact) Body.SplatContact = null;
                _contact.Retire();
                _contact = null;
            }
        }

        private SplatFieldContact _contact;

        /// <summary>
        /// The contact points (-surgeo-splat-contact): the outer shell splats (first submesh, within half a spacing of the
        /// rest surface), one a cube of the contact spacing (the nearest the surface), with their tets and weights.
        /// </summary>
        private void BuildContact(SoftBodyState st, List<SplatRest> restList, List<SplatBind> bindList, float h)
        {
            float cell = SplatFieldContact.SpacingWorld * Body.WorldToSimScale;
            var best = new Dictionary<long, int>(1 << 14);
            for (int s = 0; s < restList.Count; s++)
            {
                SplatRest r = restList[s];
                if (r.Sub > 0.5f || Math.Abs(r.D0) > 0.5f * h) continue;
                long key = Key((int)Math.Floor(r.Pos.x / cell) + 100000, (int)Math.Floor(r.Pos.y / cell) + 100000, (int)Math.Floor(r.Pos.z / cell) + 100000);
                if (best.TryGetValue(key, out int was) && Math.Abs(restList[was].D0) <= Math.Abs(r.D0)) continue;
                best[key] = s;
            }
            int n = best.Count;
            var tet = new int[4 * n]; var w = new float[4 * n]; var pos = new Vector3[n];
            int k = 0;
            foreach (int s in best.Values)
            {
                SplatBind bd = bindList[s];
                VolumeConstraintData c = st.Volume.Items[bd.Slot];
                tet[4 * k] = c.A; tet[4 * k + 1] = c.B; tet[4 * k + 2] = c.C; tet[4 * k + 3] = c.D;
                w[4 * k] = bd.W0; w[4 * k + 1] = bd.W1; w[4 * k + 2] = bd.W2; w[4 * k + 3] = bd.W3;
                pos[k] = restList[s].Pos;
                k++;
            }
            _contact = new SplatFieldContact(tet, w, pos, st.ParticleCount, st.TopologyVersion);
            Body.SplatContact = _contact;
            Debug.Log("Surgeo: splat contact '" + Body.name + "': " + n + " points " + (SplatFieldContact.SpacingWorld * 1e3f).ToString("0.###") + " mm apart from the outer shell splats, " +
                      (SplatFieldContact.Apply ? "kept out of the static fields in " + (SplatFieldContact.LastOnly ? "the last substep" : "every substep") : "measure only") + ".");
        }

        // ------------------------------------------------------------------ bake

        private void Build()
        {
            Release();
            SoftBodyState st = Body.State;
            Vec3[] rest = st.RestPositions;
            int np = st.ParticleCount;
            _particles = np;
            _h = SpacingWorld * Body.WorldToSimScale;
            float h = _h;

            // tets (the body's volume constraints)
            int nt = st.Volume.Count;
            if (nt == 0) throw new InvalidOperationException("the body has no tetrahedra (volume constraints)");
            _tetCount = nt;
            var tetP = new int[4 * nt];
            var dmRows = new Vector3[3 * nt];
            var weight = new float[nt];
            var inv = new Mat3[nt];
            double meanVol = 0;
            var ok = new bool[nt];
            for (int t = 0; t < nt; t++)
            {
                VolumeConstraintData c = st.Volume.Items[t];
                tetP[4 * t] = c.A; tetP[4 * t + 1] = c.B; tetP[4 * t + 2] = c.C; tetP[4 * t + 3] = c.D;
                Vec3 a = rest[c.A];
                Mat3 dm = Mat3.FromColumns(rest[c.B] - a, rest[c.C] - a, rest[c.D] - a);
                ok[t] = dm.TryInverse(out Mat3 di);
                if (!ok[t]) di = Mat3.Identity;
                inv[t] = di;
                dmRows[3 * t] = new Vector3(di.m00, di.m01, di.m02); dmRows[3 * t + 1] = new Vector3(di.m10, di.m11, di.m12); dmRows[3 * t + 2] = new Vector3(di.m20, di.m21, di.m22);
                float v = Math.Abs(Vec3.Dot(rest[c.B] - a, Vec3.Cross(rest[c.C] - a, rest[c.D] - a))) / 6f;
                weight[t] = v; meanVol += v;
            }
            meanVol = Math.Max(1e-30, meanVol / nt);
            for (int t = 0; t < nt; t++) weight[t] = ok[t] ? (float)(weight[t] / meanVol) : 0f;

            // grid points inside (or just outside) the tets: sparse, keyed by cell
            Vec3 lo = Vec3.PositiveInfinity;
            for (int i = 0; i < np; i++) lo = Vec3.Min(lo, rest[i]);
            lo -= new Vec3(3f * h);
            var splat = new Dictionary<long, int>(1 << 16);
            var pos = new List<Vec3>(1 << 16);
            var tetOf = new List<int>(1 << 16);
            var score = new List<float>(1 << 16);
            float pad = 0.75f * h;
            for (int t = 0; t < nt; t++)
            {
                if (!ok[t]) continue;
                VolumeConstraintData c = st.Volume.Items[t];
                Vec3 A = rest[c.A], B = rest[c.B], C = rest[c.C], D = rest[c.D];
                float size = (float)Math.Cbrt(Math.Abs(weight[t] * meanVol) * 6.0);
                Vec3 tlo = Vec3.Min(Vec3.Min(A, B), Vec3.Min(C, D)) - new Vec3(pad), thi = Vec3.Max(Vec3.Max(A, B), Vec3.Max(C, D)) + new Vec3(pad);
                int i0 = (int)Math.Ceiling((tlo.x - lo.x) / h), i1 = (int)Math.Floor((thi.x - lo.x) / h);
                int j0 = (int)Math.Ceiling((tlo.y - lo.y) / h), j1 = (int)Math.Floor((thi.y - lo.y) / h);
                int k0 = (int)Math.Ceiling((tlo.z - lo.z) / h), k1 = (int)Math.Floor((thi.z - lo.z) / h);
                for (int k = k0; k <= k1; k++)
                for (int j = j0; j <= j1; j++)
                for (int i = i0; i <= i1; i++)
                {
                    Vec3 p = new Vec3(lo.x + i * h, lo.y + j * h, lo.z + k * h);
                    Vec3 b = inv[t] * (p - A);
                    float sc = Math.Min(Math.Min(1f - b.x - b.y - b.z, b.x), Math.Min(b.y, b.z)) * size;
                    if (sc < -pad) continue;
                    long key = Key(i, j, k);
                    if (splat.TryGetValue(key, out int s)) { if (sc > score[s]) { score[s] = sc; tetOf[s] = t; } }
                    else { splat[key] = pos.Count; pos.Add(p); tetOf.Add(t); score.Add(sc); }
                }
            }

            // signed distance to the (smoothed) rest surface, and its smooth normal and submesh
            int[] tris = st.GetSurfaceTriangles(out int[] slotToCompact);
            int ntri = tris.Length / 3;
            var triSub = new int[ntri];
            for (int slot = 0; slot < slotToCompact.Length; slot++)
            {
                int ci = slotToCompact[slot];
                if (ci >= 0 && slot < st.SurfaceTriangleSubMesh.Count) triSub[ci] = st.SurfaceTriangleSubMesh.Items[slot];
            }
            Vec3[] sp = SmoothSurface(rest, np, tris, SmoothPasses);
            var vnorm = new Vec3[np];
            for (int t = 0; t < ntri; t++)
            {
                int a = tris[3 * t], b = tris[3 * t + 1], c = tris[3 * t + 2];
                Vec3 fn = Vec3.Cross(sp[b] - sp[a], sp[c] - sp[a]);
                vnorm[a] += fn; vnorm[b] += fn; vnorm[c] += fn;
            }
            for (int i = 0; i < np; i++) { float l = vnorm[i].Length; vnorm[i] = l > 0 ? vnorm[i] / l : Vec3.UnitY; }
            int n = pos.Count;
            var d2 = new float[n]; var near = new Vec3[n]; var nrm = new Vec3[n]; var sub = new int[n];
            for (int s = 0; s < n; s++) { d2[s] = float.PositiveInfinity; nrm[s] = Vec3.UnitY; }
            float far = 3f * h;
            for (int t = 0; t < ntri; t++)
            {
                int a = tris[3 * t], b = tris[3 * t + 1], c = tris[3 * t + 2];
                Vec3 A = sp[a], B = sp[b], C = sp[c];
                Vec3 tlo = Vec3.Min(A, Vec3.Min(B, C)) - new Vec3(far), thi = Vec3.Max(A, Vec3.Max(B, C)) + new Vec3(far);
                int i0 = (int)Math.Ceiling((tlo.x - lo.x) / h), i1 = (int)Math.Floor((thi.x - lo.x) / h);
                int j0 = (int)Math.Ceiling((tlo.y - lo.y) / h), j1 = (int)Math.Floor((thi.y - lo.y) / h);
                int k0 = (int)Math.Ceiling((tlo.z - lo.z) / h), k1 = (int)Math.Floor((thi.z - lo.z) / h);
                for (int k = k0; k <= k1; k++)
                for (int j = j0; j <= j1; j++)
                for (int i = i0; i <= i1; i++)
                {
                    if (!splat.TryGetValue(Key(i, j, k), out int s)) continue;
                    Vec3 p = pos[s];
                    Vec3 q = ClosestOnTriangle(p, A, B, C, out float u, out float v, out float w);
                    float dd = Vec3.DistanceSq(p, q);
                    if (dd >= d2[s]) continue;
                    d2[s] = dd; near[s] = q; sub[s] = triSub[t];
                    Vec3 nq = vnorm[a] * u + vnorm[b] * v + vnorm[c] * w;
                    float l = nq.Length; nrm[s] = l > 0 ? nq / l : Vec3.UnitY;
                }
            }

            // keep the points within reach of the surface (inside, or up to half a spacing outside)
            var restList = new List<SplatRest>(n);
            var bindList = new List<SplatBind>(n);
            for (int s = 0; s < n; s++)
            {
                if (!(d2[s] <= far * far)) continue;     // deep inside: never in the shell (no cuts on these bodies yet)
                Vec3 p = pos[s];
                float d = (Vec3.Dot(p - near[s], nrm[s]) >= 0f ? 1f : -1f) * (float)Math.Sqrt(d2[s]);
                if (d > 0.5f * h || d < -(Band + 0.5f) * h) continue;
                int t = tetOf[s];
                VolumeConstraintData c = st.Volume.Items[t];
                Vec3 bc = inv[t] * (p - rest[c.A]);
                restList.Add(new SplatRest { Pos = new Vector3(p.x, p.y, p.z), D0 = d, N0 = new Vector3(nrm[s].x, nrm[s].y, nrm[s].z), Sub = sub[s] != 0 ? 1f : 0f });
                bindList.Add(new SplatBind { Slot = t, W0 = 1f - bc.x - bc.y - bc.z, W1 = bc.x, W2 = bc.y, W3 = bc.z, Dc = 1e9f, Nc = Vector3.up });
            }
            _count = restList.Count;
            if (SplatFieldContact.On && _count > 0) BuildContact(st, restList, bindList, h);
            if (_count == 0) throw new InvalidOperationException("no splats near the surface (spacing " + (SpacingWorld * 1e3f) + " mm)");

            // particle -> tets (CSR) for the smooth F
            var cnt = new int[np];
            for (int t = 0; t < nt; t++) if (weight[t] > 0f) for (int k = 0; k < 4; k++) cnt[tetP[4 * t + k]]++;
            var usedList = new List<int>(np); var startList = new List<int>(np + 1); var at = new int[np];
            int e = 0;
            for (int p = 0; p < np; p++) { if (cnt[p] == 0) continue; usedList.Add(p); startList.Add(e); at[p] = e; e += cnt[p]; }
            startList.Add(e);
            var list = new int[Math.Max(1, e)];
            for (int t = 0; t < nt; t++) if (weight[t] > 0f) for (int k = 0; k < 4; k++) list[at[tetP[4 * t + k]]++] = t;
            _usedCount = usedList.Count;

            // buffers
            _pos = new GraphicsBuffer(GraphicsBuffer.Target.Structured, Math.Max(16, st.Positions.Length), 12);
            _copyParticles = Upload(tetP, 4); _dmInv = Upload(dmRows, 12); _copyWeight = Upload(weight, 4);
            _copyF = new GraphicsBuffer(GraphicsBuffer.Target.Structured, 3 * nt, 12);
            _used = Upload(usedList.ToArray(), 4); _start = Upload(startList.ToArray(), 4); _copyList = Upload(list, 4);
            _particleF = new GraphicsBuffer(GraphicsBuffer.Target.Structured, Math.Max(16, st.Positions.Length), 36);
            _restBuf = Upload(restList.ToArray(), 32); _bindBuf = Upload(bindList.ToArray(), 36);

            BuildDrawObject();
            _topologyVersion = st.TopologyVersion;
            _active = true;
        }

        private static GraphicsBuffer Upload<T>(T[] data, int stride) where T : struct
        {
            var b = new GraphicsBuffer(GraphicsBuffer.Target.Structured, Math.Max(1, data.Length), stride);
            if (data.Length > 0) b.SetData(data);
            return b;
        }

        private static long Key(int i, int j, int k) => ((long)(i + 1) << 42) | ((long)(j + 1) << 21) | (long)(k + 1);

        /// <summary>Taubin smoothing of the surface vertices (lambda 0.5, mu -0.53), others unchanged: the physics wall's facets do not show in the field.</summary>
        private static Vec3[] SmoothSurface(Vec3[] rest, int np, int[] tris, int passes)
        {
            var p = new Vec3[np];
            Array.Copy(rest, p, np);
            if (passes <= 0) return p;
            var nb = new List<int>[np];
            for (int t = 0; t + 2 < tris.Length; t += 3)
                for (int k = 0; k < 3; k++)
                {
                    int a = tris[t + k], b = tris[t + (k + 1) % 3];
                    (nb[a] ??= new List<int>(6)).Add(b); (nb[b] ??= new List<int>(6)).Add(a);
                }
            var tmp = new Vec3[np];
            for (int it = 0; it < 2 * passes; it++)
            {
                float f = (it & 1) == 0 ? 0.5f : -0.53f;
                for (int i = 0; i < np; i++)
                {
                    tmp[i] = p[i];
                    List<int> l = nb[i];
                    if (l == null || l.Count == 0) continue;
                    Vec3 m = Vec3.Zero; foreach (int j in l) m += p[j];
                    m /= l.Count;
                    tmp[i] = p[i] + (m - p[i]) * f;
                }
                (p, tmp) = (tmp, p);
            }
            return p;
        }

        private static Vec3 ClosestOnTriangle(Vec3 p, Vec3 a, Vec3 b, Vec3 c, out float u, out float v, out float w)
        {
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

        // ------------------------------------------------------------------ drawing

        private void BuildDrawObject()
        {
            _oldRenderer = GetComponent<MeshRenderer>();
            _drawObject = new GameObject(name + " (splats)");
            _drawObject.transform.SetParent(transform, false);
            _drawObject.layer = gameObject.layer;
            var mf = _drawObject.AddComponent<MeshFilter>();
            var mr = _drawObject.AddComponent<MeshRenderer>();
            // No shadows from the disks (self shadowing acne); the body's own mesh casts them from a shadows only copy.
            mr.shadowCastingMode = ShadowCastingMode.Off;
            MeshFilter oldFilter = GetComponent<MeshFilter>();
            if (_oldRenderer != null && oldFilter != null && _oldRenderer.shadowCastingMode != ShadowCastingMode.Off)
            {
                _shadowObject = new GameObject(name + " (shadow)");
                _shadowObject.transform.SetParent(transform, false);
                _shadowObject.layer = gameObject.layer;
                _shadowFilter = _shadowObject.AddComponent<MeshFilter>();
                _shadowFilter.sharedMesh = oldFilter.sharedMesh;
                var sr = _shadowObject.AddComponent<MeshRenderer>();
                sr.sharedMaterials = _oldRenderer.sharedMaterials;
                sr.shadowCastingMode = ShadowCastingMode.ShadowsOnly;
            }
            Material[] src = _oldRenderer != null ? _oldRenderer.sharedMaterials : new Material[0];
            Material outer = src.Length > 0 ? src[0] : null, inner = src.Length > 0 ? src[src.Length - 1] : null;
            mr.sharedMaterials = new[] { DissectSplatRenderer.SplatMaterial(outer), DissectSplatRenderer.SplatMaterial(inner) };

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
            var flags = MeshUpdateFlags.DontRecalculateBounds | MeshUpdateFlags.DontValidateIndices;
            _mesh.SetIndexBufferParams(idx.Length, IndexFormat.UInt32);
            _mesh.SetIndexBufferData(idx, 0, 0, idx.Length, flags);
            _mesh.subMeshCount = 2;
            _mesh.SetSubMesh(0, new SubMeshDescriptor(0, 6 * _count), flags);
            _mesh.SetSubMesh(1, new SubMeshDescriptor(6 * _count, 6 * _count), flags);
            _mesh.bounds = new Bounds(Vector3.zero, Vector3.one * 10f);
            mf.sharedMesh = _mesh;
            _vb = _mesh.GetVertexBuffer(0);

            _cs.SetInt("_Stride", _mesh.GetVertexBufferStride(0));
            _cs.SetInt("_OffNormal", _mesh.GetVertexAttributeOffset(VertexAttribute.Normal));
            _cs.SetInt("_OffColor", _mesh.GetVertexAttributeOffset(VertexAttribute.Color));
            _cs.SetInt("_OffUV0", _mesh.GetVertexAttributeOffset(VertexAttribute.TexCoord0));
            _cs.SetInt("_OffUV1", _mesh.GetVertexAttributeOffset(VertexAttribute.TexCoord1));
            _cs.SetInt("_OffUV2", _mesh.GetVertexAttributeOffset(VertexAttribute.TexCoord2));
            _cs.SetInt("_OffUV3", _mesh.GetVertexAttributeOffset(VertexAttribute.TexCoord3));
            // forceRenderingOff, not enabled = false: the jump probe and every audit keep seeing the body as drawn
            if (_oldRenderer != null) _oldRenderer.forceRenderingOff = true;
        }

        // ------------------------------------------------------------------ per frame

        private void Step()
        {
            if (!_active || Body == null || Body.State == null || _mesh == null) return;
            SoftBodyState st = Body.State;
            if (st.TopologyVersion != _topologyVersion) return;     // baked again in Update
            _watch.Restart();
            if (_oldRenderer != null)
            {
                if (!_oldRenderer.forceRenderingOff) _oldRenderer.forceRenderingOff = true;
                bool shown = _oldRenderer.enabled && _oldRenderer.gameObject.activeInHierarchy;
                if (_drawObject.activeSelf != shown) _drawObject.SetActive(shown);
                if (_shadowObject != null)
                {
                    if (_shadowObject.activeSelf != shown) _shadowObject.SetActive(shown);
                    MeshFilter of = GetComponent<MeshFilter>();
                    if (of != null && _shadowFilter.sharedMesh != of.sharedMesh) _shadowFilter.sharedMesh = of.sharedMesh;
                }
            }
            int np = st.ParticleCount;
            if (np > _pos.count) return;
            _pos.SetData(st.Positions, 0, 0, np);

            Matrix4x4 m = transform.worldToLocalMatrix * Body.SimToWorld;
            Matrix4x4 nm = m.inverse.transpose;
            _cs.SetVector("_ToLocal0", m.GetRow(0)); _cs.SetVector("_ToLocal1", m.GetRow(1)); _cs.SetVector("_ToLocal2", m.GetRow(2));
            _cs.SetVector("_Normal0", nm.GetRow(0)); _cs.SetVector("_Normal1", nm.GetRow(1)); _cs.SetVector("_Normal2", nm.GetRow(2));
            _cs.SetInt("_CopyCount", _tetCount); _cs.SetInt("_UsedCount", _usedCount); _cs.SetInt("_SplatCount", _count);
            _cs.SetFloat("_Spacing", _h); _cs.SetFloat("_Half", SplatSize * _h); _cs.SetFloat("_Band", Band * _h);
            _cs.SetBuffer(_kCopy, "_Positions", _pos); _cs.SetBuffer(_kCopy, "_CopyParticles", _copyParticles); _cs.SetBuffer(_kCopy, "_DmInv", _dmInv);
            _cs.SetBuffer(_kCopy, "_CopyWeight", _copyWeight); _cs.SetBuffer(_kCopy, "_CopyF", _copyF);
            _cs.SetBuffer(_kParticle, "_Used", _used); _cs.SetBuffer(_kParticle, "_Start", _start); _cs.SetBuffer(_kParticle, "_CopyList", _copyList);
            _cs.SetBuffer(_kParticle, "_CopyWeight", _copyWeight); _cs.SetBuffer(_kParticle, "_CopyF", _copyF); _cs.SetBuffer(_kParticle, "_ParticleF", _particleF);
            _cs.SetBuffer(_kSkin, "_Positions", _pos); _cs.SetBuffer(_kSkin, "_CopyParticles", _copyParticles); _cs.SetBuffer(_kSkin, "_ParticleF", _particleF);
            _cs.SetBuffer(_kSkin, "_Rest", _restBuf); _cs.SetBuffer(_kSkin, "_Bind", _bindBuf); _cs.SetBuffer(_kSkin, "_Vertices", _vb);

            var cmd = CommandBufferPool.Get("Surgeo body splats");
            cmd.BeginSample(_sampler);
            cmd.DispatchCompute(_cs, _kCopy, (_tetCount + 127) / 128, 1, 1);
            if (_usedCount > 0) cmd.DispatchCompute(_cs, _kParticle, (_usedCount + 127) / 128, 1, 1);
            cmd.DispatchCompute(_cs, _kSkin, (_count + 127) / 128, 1, 1);
            cmd.EndSample(_sampler);
            Graphics.ExecuteCommandBuffer(cmd);
            CommandBufferPool.Release(cmd);

            Bounds3 bb = st.Bounds;
            Vector3 c0 = m.MultiplyPoint3x4(new Vector3(bb.Min.x, bb.Min.y, bb.Min.z)), c1 = m.MultiplyPoint3x4(new Vector3(bb.Max.x, bb.Max.y, bb.Max.z));
            var b = new Bounds((c0 + c1) * 0.5f, Vector3.zero); b.Encapsulate(c0); b.Encapsulate(c1); b.Expand(0.02f);
            _mesh.bounds = b;

            _mainMs += _watch.Elapsed.TotalMilliseconds; _frames++;
            if (_recorder != null && _recorder.isValid && _recorder.gpuElapsedNanoseconds > 0) { _gpuMs += _recorder.gpuElapsedNanoseconds * 1e-6; _gpuFrames++; }
            if (_frames >= 300)
            {
                Debug.Log("Surgeo: body splats '" + Body.name + "': " + _count + " splats, main thread " + (_mainMs / _frames).ToString("0.000") + " ms a frame, GPU skin " +
                          (_gpuFrames > 0 ? (_gpuMs / _gpuFrames).ToString("0.000") + " ms" : "n/a") + ", bakes " + _bakes + " (last " + _bakeMs.ToString("0") + " ms).");
                if (_contact != null) Debug.Log("Surgeo: splat contact '" + Body.name + "': " + _contact.Report() + ".");
                _mainMs = _gpuMs = 0; _frames = _gpuFrames = 0;
            }
        }
    }
}
