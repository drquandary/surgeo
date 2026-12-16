using System;
using System.Collections.Generic;
using System.Diagnostics;
using UnityEngine;
using UnityEngine.Profiling;
using UnityEngine.Rendering;
using UnityEngine.SceneManagement;
using Debug = UnityEngine.Debug;

namespace Surgeo.Runtime
{
    /// <summary>
    /// The Dissectible Anatomy way of drawing (see <see cref="DissectSplatRenderer"/>) for the static organs of a scene
    /// (the lap chole liver, bowel, stomach and the rest that OrganGive pushes): a sparse grid of splats round the organ
    /// with their signed distance to a smoothed copy of its surface, the ones in a thin shell pushed onto the zero level
    /// and drawn as small alpha tested disks with the organ's own Surgeo/TissueHDRP materials. Each splat is bound to the
    /// mesh triangle nearest to it, so it follows whatever writes the mesh's vertices (OrganGive's pushes, the liver
    /// lift): the GPU reads the drawn mesh's vertex buffer every frame (DissectSplat.compute SkinStatic), nothing comes
    /// back to the CPU. The old renderer keeps running for every probe and audit; only its drawing is turned off
    /// (forceRenderingOff).
    ///
    ///   -surgeo-static-splats [mm]        on (spacing in mm, world scale; default 0.8)
    ///   -surgeo-static-splat-size f       quad half size in spacings (default 1.0)
    ///   -surgeo-static-splat-band f       shell thickness in spacings (default 1.5)
    ///   -surgeo-static-splat-smooth n     Taubin passes on the surface before the distance field (default 3)
    ///   -surgeo-static-splat-max n        splat budget for the whole scene (default 1,500,000)
    /// Which organs: every MeshFilter that an OrganGive pushes (its Organs list), else every renderer whose materials are
    /// all Surgeo/TissueHDRP and that is not a soft body. Logged per organ ("Surgeo: static splats ...").
    /// </summary>
    [DisallowMultipleComponent]
    [DefaultExecutionOrder(310)]
    public sealed partial class StaticSplatRenderer : MonoBehaviour
    {
        public float SpacingWorld = 0.0008f;
        public float SplatSize = 1.0f;
        public float Band = 1.5f;
        /// <summary>A sheet seen from inside (the wall's lining): its splats face the eye and it casts no shadow of its own.</summary>
        public bool Inward;
        static Camera s_Eye;
        // -surgeo-hollow-probe 1 (default off): skin splats seen from their inside are drawn flat magenta (SkinStatic)
        static readonly bool s_RtClean = SurgeoCommandLine.RawValue("-surgeo-world-rt-clean") == "1";
        private bool _rtSaved;
        private UnityEngine.Experimental.Rendering.RayTracingMode _rtOld;
        static readonly bool s_HollowProbe = SurgeoCommandLine.RawValue("-surgeo-hollow-probe") is "1" or "2";
        public int SmoothPasses = 3;
        // -surgeo-static-lining-grow 1 (default off): the lining's splats grow with the stretch of their triangle (DissectSplat.compute SkinStatic). The
        // follow growth (commit 62df3498) is only for -surgeo-static-follow-mm sheets and the lining is never one (Follow.cs: Inward), so on the lining,
        // which the gas, the table tilt and OrganGive stretch a lot, fixed-size splats parted and the dark background showed through as pinholes and
        // hairline dashes (run lining_adrenal, frames 330 / 700 / 1000 / 1200 / 1500, the wall at the top). The build stores each splat's rest triangle area in Pad2.
        static readonly bool s_LiningGrow = SurgeoCommandLine.RawValue("-surgeo-static-lining-grow") == "1";

        [System.Runtime.InteropServices.StructLayout(System.Runtime.InteropServices.LayoutKind.Sequential)]
        private struct StaticSplat
        {
            public int Tri; public float U, V, Sub;
            public Vector3 Off; public float Pad;
            public Vector3 N; public float Pad2;
            public Vector3 Rest; public float Pad3;
        }   // 64 bytes

        private MeshFilter _filter;
        private MeshRenderer _renderer;
        private ComputeShader _cs;
        private int _kStatic;
        private GraphicsBuffer _splats, _tris, _vb;
        private Mesh _mesh, _source;
        private GraphicsBuffer _srcVb;
        private int _srcStride, _srcPosOff, _srcVertexCount;
        private GameObject _drawObject, _shadowObject;
        private MeshFilter _shadowFilter;
        private MeshRenderer _skinRenderer;
        // Use the same source triangles and material as the shadow proxy. Never
        // expose a stale mesh under splats displaced independently on the GPU.
        static readonly bool s_StaticSkin = SurgeoCommandLine.RawValue("-surgeo-static-skin") == "1";
        bool CanCover => s_StaticSkin && !s_HollowProbe && !s_Dent && !_followOn && !Inward;
        private int _count;
        private float _halfLocal;
        private bool _active;
        public int SplatCount => _count;

        private static int s_Total, s_Budget = 1_500_000;
        private static CustomSampler s_Sampler;
        private static Recorder s_Recorder;
        private static readonly Stopwatch s_Watch = new Stopwatch();
        private static double s_MainMs, s_GpuMs; private static int s_Frames, s_GpuFrames, s_LastFrame = -1, s_Organs;

        // ------------------------------------------------------------------ command line

        [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.AfterSceneLoad)]
        private static void Install()
        {
            if (!SurgeoCommandLine.Has("-surgeo-static-splats")) return;
            SceneManager.sceneLoaded += (s, m) => s_Pending = 3;
            s_Pending = 3;
            var go = new GameObject("Surgeo static splat attacher") { hideFlags = HideFlags.HideAndDontSave };
            DontDestroyOnLoad(go);
            go.AddComponent<Attacher>();
        }

        private static int s_Pending;

        /// <summary>Attaches a few frames after a scene loads (the scene builders' runtime parts and OrganGive set up first).</summary>
        [DefaultExecutionOrder(310)]
        private sealed class Attacher : MonoBehaviour
        {
            private void Update()
            {
                if (s_Pending <= 0) return;
                if (--s_Pending > 0) return;
                TryAttach();
            }

            private void LateUpdate() { FrameAll(); DrainOnDemand(); }
        }

        private static readonly List<StaticSplatRenderer> s_All = new List<StaticSplatRenderer>();
        private static long s_Dispatched;
        private int _lastVersion = int.MinValue;

        /// <summary>
        /// Once a frame for every organ, in one command buffer: an organ is skinned again only when the mesh it draws
        /// changed (another mesh swapped in, or MeshBlend's write count for it moved), and every organ once every 30
        /// frames (round robin) for writers that do not report.
        /// </summary>
        private static void FrameAll()
        {
            if (s_All.Count == 0) return;
            s_Watch.Restart();
            if (s_LastFrame >= 0) { s_Frames++; if (s_Recorder != null && s_Recorder.isValid && s_Recorder.gpuElapsedNanoseconds > 0) { s_GpuMs += s_Recorder.gpuElapsedNanoseconds * 1e-6; s_GpuFrames++; } }
            s_LastFrame = Time.frameCount;
            if (s_Sampler == null) { s_Sampler = CustomSampler.Create("Surgeo.StaticSplats", true); s_Recorder = s_Sampler.GetRecorder(); s_Recorder.enabled = true; }
            CommandBuffer cmd = null;
            int dispatched = 0;
            DentGather();
            FillEyeGather();   // -surgeo-static-fill: the eye the interior splats face (no cost when off)
            FollowPoll();      // -surgeo-static-follow-mm: the world's positions read back for the following sheets (no cost when none follows)
            if (s_SolidOn) StaticSolid.Follow();      // -surgeo-static-solid: an organ OrganGive moved is placed again in the combined field
            for (int i = 0; i < s_All.Count; i++)
            {
                StaticSplatRenderer r = s_All[i];
                if (r == null || !r._active) continue;
                if (r.Frame(i % 30 == Time.frameCount % 30, ref cmd)) dispatched++;
            }
            if (cmd != null)
            {
                cmd.EndSample(s_Sampler);
                Graphics.ExecuteCommandBuffer(cmd);
                CommandBufferPool.Release(cmd);
            }
            s_Dispatched += dispatched;
            DentReport();
            s_MainMs += s_Watch.Elapsed.TotalMilliseconds;
            if (s_Frames >= 300)
            {
                Debug.Log("Surgeo: static splats: " + s_Organs + " organs, " + s_Total + " splats, main thread " + (s_MainMs / s_Frames).ToString("0.000") + " ms a frame, organs skinned " +
                          (s_Dispatched / (double)s_Frames).ToString("0.0") + " a frame, GPU skin " + (s_GpuFrames > 0 ? (s_GpuMs / s_GpuFrames).ToString("0.000") + " ms" : "n/a") + ".");
                s_MainMs = s_GpuMs = 0; s_Frames = s_GpuFrames = 0; s_Dispatched = 0;
            }
        }

        private static float Arg(string flag, float fallback)
        {
            string s = SurgeoCommandLine.RawValue(flag);
            return !string.IsNullOrEmpty(s) && !s.StartsWith("-") && float.TryParse(s, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out float v) && v > 0 ? v : fallback;
        }

        private static void TryAttach()
        {
            s_Budget = (int)Arg("-surgeo-static-splat-max", s_Every ? 4_000_000f : 1_500_000f);
            if (s_Region) s_Budget = (int)Mathf.Min(s_Budget, Arg("-surgeo-static-levelset-region-max", s_OnDemand ? 0.5f * s_Budget : s_Budget));      // region: with on-demand the prebake leaves it half (ConvertNow sets the whole cap again)
            if (s_LevelSet) LevelSetBegin();      // the operative region first: the 'every' selection and the bake's N both read it
            if (s_Every) Debug.Log("[Surgeo] static-levelset-every: total splat cap " + s_Budget + " (raised from 1500000 unless -surgeo-static-splat-max is given).");
            var targets = new List<MeshFilter>();
            var seen = new HashSet<MeshFilter>();
            var linings = new HashSet<MeshFilter>();
            foreach (OrganGive g in FindObjectsByType<OrganGive>(FindObjectsSortMode.None))
                foreach (MeshFilter f in g.Organs) if (f != null && (!DissectWorld.ClaimsStatic(f.name) || DissectWorld.AddClipped(f.name, out _)) && seen.Add(f)) targets.Add(f);   // the dissect world draws its own organs
            // the wall's lining too (it was the last thing left drawn as a mesh): its splats ride its triangles, so they go with the gas and the dents
            if (SurgeoCommandLine.RawValue("-surgeo-static-splat-lining") != "0")
                foreach (OrganGive g in FindObjectsByType<OrganGive>(FindObjectsSortMode.None)) if (g.Lining != null && seen.Add(g.Lining)) { targets.Add(g.Lining); linings.Add(g.Lining); }
            var extras = new HashSet<MeshFilter>();
            if (s_Every)
            {
                // -surgeo-static-levelset-every 1: every plain tissue mesh in the cavity (the census's rule, IsPlainTissueMesh), not only OrganGive's
                var cand = new List<MeshRenderer>();
                foreach (MeshRenderer r in FindObjectsByType<MeshRenderer>(FindObjectsSortMode.None)) if (IsPlainTissueMesh(r, false, false)) cand.Add(r);
                ClassifyCavity(cand);
                int found = 0, unreadable = 0;
                foreach (MeshRenderer r in cand)
                {
                    if (!IsPlainTissueMesh(r, true, false)) continue;
                    MeshFilter f = r.GetComponent<MeshFilter>();
                    if (f == null || seen.Contains(f) || f.GetComponent<StaticSplatRenderer>() != null || f.GetComponent<CtSplatOrgan>() != null) continue;
                    if (DissectWorld.ClaimsStatic(f.name) && !DissectWorld.AddClipped(f.name, out _)) continue;      // a world organ
                    if (!IsPlainTissueMesh(r, true, true)) { Debug.LogWarning("[Surgeo] static-levelset-every: '" + f.name + "' has a mixed material set: it stays a plain mesh."); continue; }
                    if (!f.sharedMesh.isReadable) { unreadable++; Debug.LogWarning("[Surgeo] static-levelset-every: '" + f.name + "' mesh is not readable: it stays a plain mesh."); continue; }
                    seen.Add(f); targets.Add(f); extras.Add(f); found++;
                }
                Debug.Log("[Surgeo] static-levelset-every: " + found + " more tissue meshes taken" + (s_CavActive ? " (cavity side of the lining, or within 20 mm of a world tissue)" : " (no lining: everywhere)") + (unreadable > 0 ? ", " + unreadable + " not readable" : "") + ".");
            }
            if (targets.Count == 0)
            {
                foreach (MeshRenderer r in FindObjectsByType<MeshRenderer>(FindObjectsSortMode.None))
                {
                    if (!r.enabled || r.GetComponent<SoftBodyObject>() != null || r.GetComponentInParent<SoftBodyObject>() != null) continue;
                    bool tissue = r.sharedMaterials.Length > 0;
                    foreach (Material m in r.sharedMaterials) if (m == null || m.shader == null || m.shader.name != "Surgeo/TissueHDRP" || m.name.EndsWith("_Splat")) tissue = false;
                    var f = r.GetComponent<MeshFilter>();
                    if (tissue && f != null && seen.Add(f)) targets.Add(f);
                }
            }
            RegionSelect(targets, seen, linings, extras);      // -surgeo-static-levelset-region 1: the organs by geometry (StaticSplatRenderer.LevelSet.cs; nothing when off)
            // nearest the cavity first does not matter for a fixed budget; largest last so small organs are never starved
            if (s_LevelSet)
            {
                // the region first, nearest first: when the total cap is passed the organs farthest from the operation are the ones left on the old skin
                targets.Sort((a, b) =>
                {
                    if (s_Region) return RegionOrder(a, b, linings);      // -surgeo-static-levelset-region: by geometry only (StaticSplatRenderer.LevelSet.cs)
                    float da = s_LsRegionKnown ? s_LsRegion.SqrDistance(a.GetComponent<Renderer>() != null ? a.GetComponent<Renderer>().bounds.center : Vector3.zero) : 0f;
                    float db = s_LsRegionKnown ? s_LsRegion.SqrDistance(b.GetComponent<Renderer>() != null ? b.GetComponent<Renderer>().bounds.center : Vector3.zero) : 0f;
                    int c = da.CompareTo(db);
                    return c != 0 ? c : Area(a).CompareTo(Area(b));
                });
            }
            else targets.Sort((a, b) => Area(a).CompareTo(Area(b)));
            float mm = Arg("-surgeo-static-splats", 0.8f);
            int made = 0, lsIdx = 0;
            if (s_LevelSet) Debug.Log("[Surgeo] static-levelset: attach pass starts: Unity native " + NativeMB().ToString("0") + " MB allocated, " + ReservedMB().ToString("0") + " MB reserved.");
            foreach (MeshFilter f in targets)
            {
                if (f.GetComponent<StaticSplatRenderer>() != null || f.GetComponent<CtSplatOrgan>() != null || f.sharedMesh == null) continue;
                var r = f.gameObject.AddComponent<StaticSplatRenderer>();
                r.SpacingWorld = mm * 1e-3f;
                r.Inward = linings.Contains(f);
                r.Extra = extras.Contains(f);
                r.SplatSize = Arg("-surgeo-static-splat-size", 1.0f);
                r.Band = Arg("-surgeo-static-splat-band", 1.5f);
                r.SmoothPasses = (int)Arg("-surgeo-static-splat-smooth", 3f);
                if (r.Build()) made++;
                else if (s_Region && !linings.Contains(f)) Destroy(r);      // region: a failed bake leaves no component, so on-demand may still convert it (ConvertNow refuses an organ that has one)
                if (s_LevelSet && ++lsIdx % 20 == 0) Debug.Log("[Surgeo] static-levelset: after " + lsIdx + " organs: Unity native " + NativeMB().ToString("0") + " MB allocated, " + ReservedMB().ToString("0") + " MB reserved, managed " + (GC.GetTotalMemory(false) >> 20) + " MB.");
            }
            RegionAfter();      // -surgeo-static-levelset-region 1: names the old choice's in-region organs not on the paper surface now (nothing when off)
            if (s_LevelSet) LevelSetEnd();
            Debug.Log("Surgeo: static splats: " + made + " of " + targets.Count + " organs drawn as splats, " + s_Total + " splats in all (" + mm.ToString("0.###") + " mm, budget " + s_Budget + ").");
        }

        private static float Area(MeshFilter f)
        {
            Bounds b = f.GetComponent<Renderer>() != null ? f.GetComponent<Renderer>().bounds : new Bounds();
            return b.size.x * b.size.y + b.size.y * b.size.z + b.size.z * b.size.x;
        }

        // ------------------------------------------------------------------ bake

        private bool Build()
        {
            var watch = Stopwatch.StartNew();
            _filter = GetComponent<MeshFilter>();
            _renderer = GetComponent<MeshRenderer>();
            Mesh src = _filter.sharedMesh;
            if (src == null || _renderer == null) return false;
            ComputeShader cs = Resources.Load<ComputeShader>("Surgeo/DissectSplat");
            if (cs == null || !SystemInfo.supportsComputeShaders) { Debug.LogError("Surgeo: DissectSplat compute shader missing; static splats off."); return false; }
            if (!src.isReadable) { Debug.LogWarning("Surgeo: static splats: '" + name + "' mesh is not readable; left as a mesh."); return false; }

            Vector3[] v = src.vertices;
            int nv = v.Length;
            int subCount = src.subMeshCount;
            var triList = new List<int>(src.triangles.Length);
            var triSub = new List<int>(src.triangles.Length / 3);
            for (int sm = 0; sm < subCount; sm++)
            {
                if (src.GetTopology(sm) != MeshTopology.Triangles) continue;
                int[] ix = src.GetTriangles(sm);
                triList.AddRange(ix);
                for (int k = 0; k < ix.Length / 3; k++) triSub.Add(sm);
            }
            int[] tris = triList.ToArray();
            int nt = tris.Length / 3;
            if (nt == 0) return false;

            float scale = Mathf.Max(1e-6f, (transform.lossyScale.x + transform.lossyScale.y + transform.lossyScale.z) / 3f);
            float h = SpacingWorld / scale;

            var bySub = new List<StaticSplat>[subCount];
            for (int sm = 0; sm < subCount; sm++) bySub[sm] = new List<StaticSplat>();
            // -surgeo-world-add "Name:rMM": the world takes the triangles within MM mm of the main tissue; no splats of this skin there
            bool clip = DissectWorld.AddClipped(name, out float clipR);
            bool[] inWorld = null; int clipped = 0;
            if (clip)
            {
                inWorld = new bool[nt];
                for (int t = 0; t < nt; t++) inWorld[t] = DissectWorld.AddInside(transform.TransformPoint((v[tris[3 * t]] + v[tris[3 * t + 1]] + v[tris[3 * t + 2]]) / 3f), clipR);
            }
            // -surgeo-static-levelset 1: the paper's surface for this organ (StaticSplatRenderer.LevelSet.cs); the old bake below runs when it keeps nothing
            if (s_LevelSet && LevelSetBake(v, tris, triSub.ToArray(), bySub, inWorld, out int lsKept)) { _lsBaked = true; goto baked; }      // _lsBaked: OnLevelSet (StaticSplatRenderer.LevelSet.cs)
            if (s_Region && Extra) return false;      // -surgeo-static-levelset-region: an organ it chose is the paper's surface or a plain mesh, never the old skin
            if (s_LevelSet) s_LsFallback++;

            // smoothed copy (welded by position so seams in the uv layout do not split the smoothing)
            var weld = new Dictionary<Vector3, int>(nv);
            var wid = new int[nv];
            var wpos = new List<Vector3>(nv);
            for (int i = 0; i < nv; i++)
            {
                if (!weld.TryGetValue(v[i], out int w)) { w = wpos.Count; weld[v[i]] = w; wpos.Add(v[i]); }
                wid[i] = w;
            }
            int nw = wpos.Count;
            var wt = new int[tris.Length];
            for (int i = 0; i < tris.Length; i++) wt[i] = wid[tris[i]];
            Vector3[] sp = Taubin(wpos.ToArray(), wt, SmoothPasses);
            var wn = new Vector3[nw];
            for (int t = 0; t < nt; t++)
            {
                int a = wt[3 * t], b = wt[3 * t + 1], c = wt[3 * t + 2];
                Vector3 fn = Vector3.Cross(sp[b] - sp[a], sp[c] - sp[a]);
                wn[a] += fn; wn[b] += fn; wn[c] += fn;
            }
            for (int i = 0; i < nw; i++) { float l = wn[i].magnitude; wn[i] = l > 1e-20f ? wn[i] / l : Vector3.up; }

            // sparse grid near the smoothed surface: nearest smoothed triangle of each point
            Bounds bb = src.bounds;
            Vector3 lo = bb.min - Vector3.one * (Band + 2f) * h;
            float reach = (Band + 0.75f) * h;
            var cell = new Dictionary<long, int>(1 << 15);
            var gp = new List<Vector3>(1 << 15);
            var gd2 = new List<float>(1 << 15);
            var gt = new List<int>(1 << 15);
            var gu = new List<Vector3>(1 << 15);   // weights of the nearest point (a, b, c)
            for (int t = 0; t < nt; t++)
            {
                Vector3 A = sp[wt[3 * t]], B = sp[wt[3 * t + 1]], C = sp[wt[3 * t + 2]];
                Vector3 tlo = Vector3.Min(A, Vector3.Min(B, C)) - Vector3.one * reach, thi = Vector3.Max(A, Vector3.Max(B, C)) + Vector3.one * reach;
                int i0 = Mathf.CeilToInt((tlo.x - lo.x) / h), i1 = Mathf.FloorToInt((thi.x - lo.x) / h);
                int j0 = Mathf.CeilToInt((tlo.y - lo.y) / h), j1 = Mathf.FloorToInt((thi.y - lo.y) / h);
                int k0 = Mathf.CeilToInt((tlo.z - lo.z) / h), k1 = Mathf.FloorToInt((thi.z - lo.z) / h);
                if ((long)(i1 - i0 + 1) * (j1 - j0 + 1) * (k1 - k0 + 1) > 4_000_000) continue;   // a huge sliver; skip it
                for (int k = k0; k <= k1; k++)
                for (int j = j0; j <= j1; j++)
                for (int i = i0; i <= i1; i++)
                {
                    Vector3 p = new Vector3(lo.x + i * h, lo.y + j * h, lo.z + k * h);
                    Vector3 q = Closest(p, A, B, C, out float wa, out float wb, out float wc);
                    float d2 = (p - q).sqrMagnitude;
                    if (d2 > reach * reach) continue;
                    long key = ((long)(i + 1) << 42) | ((long)(j + 1) << 21) | (long)(k + 1);
                    if (cell.TryGetValue(key, out int s)) { if (d2 < gd2[s]) { gd2[s] = d2; gt[s] = t; gu[s] = new Vector3(wa, wb, wc); } }
                    else { cell[key] = gp.Count; gp.Add(p); gd2.Add(d2); gt.Add(t); gu.Add(new Vector3(wa, wb, wc)); }
                }
            }

            // keep the shell, put each splat on the zero level, bind it to the original triangle
            int n = gp.Count;
            for (int s = 0; s < n; s++)
            {
                int t = gt[s]; Vector3 w = gu[s];
                if (inWorld != null && inWorld[t]) { clipped++; continue; }
                int a = wt[3 * t], b = wt[3 * t + 1], c = wt[3 * t + 2];
                Vector3 q = sp[a] * w.x + sp[b] * w.y + sp[c] * w.z;
                Vector3 nq = (wn[a] * w.x + wn[b] * w.y + wn[c] * w.z).normalized;
                if (nq.sqrMagnitude < 0.5f) nq = Vector3.up;
                float d = Vector3.Dot(gp[s] - q, nq) >= 0f ? Mathf.Sqrt(gd2[s]) : -Mathf.Sqrt(gd2[s]);
                if (d > 0.5f * h || d < -Band * h) continue;
                Vector3 centre = gp[s] - d * nq;     // on the smoothed zero level (about q; keeps the grid's spread along the surface)
                // bound to the original triangle by the same weights; the offset carries smoothing and the grid spread
                Vector3 baseP = v[tris[3 * t]] * w.x + v[tris[3 * t + 1]] * w.y + v[tris[3 * t + 2]] * w.z;
                bySub[triSub[t]].Add(new StaticSplat { Tri = t, U = w.y, V = w.z, Sub = triSub[t], Off = centre - baseP, N = nq, Rest = centre });
            }
        baked:
            int count = 0; foreach (var l in bySub) count += l.Count;
            if (clip) Debug.Log("Surgeo: static splats '" + name + "': " + clipped + " splats left out inside " + (clipR * 1e3f).ToString("0") + " mm of the main tissue (the world draws that part); " + count + " kept.");
            if (count == 0) return false;
            if (s_Total + count > s_Budget) { Debug.LogWarning("Surgeo: static splats: '" + name + "' would need " + count + " splats, over the budget (" + s_Budget + "); left as a mesh."); return false; }
            _count = count; s_Total += count; s_Organs++;
            var all = new StaticSplat[count];
            int at = 0; var starts = new int[subCount + 1];
            for (int sm = 0; sm < subCount; sm++) { starts[sm] = at; bySub[sm].CopyTo(all, at); at += bySub[sm].Count; }
            starts[subCount] = at;
            if (s_LiningGrow && Inward)
            {
                // the rest area (twice, a cross product's length) of each splat's triangle, for the growth in SkinStatic
                for (int si = 0; si < count; si++)
                {
                    int tt = all[si].Tri;
                    all[si].Pad2 = Vector3.Cross(v[tris[3 * tt + 1]] - v[tris[3 * tt]], v[tris[3 * tt + 2]] - v[tris[3 * tt]]).magnitude;
                }
            }

            _cs = Instantiate(cs);
            _kStatic = _cs.FindKernel("SkinStatic");
            DentRegister();
            FollowRegister();         // -surgeo-static-follow-mm (StaticSplatRenderer.Follow.cs): its buffer always bound
            _splats = new GraphicsBuffer(GraphicsBuffer.Target.Structured, count, 64); _splats.SetData(all);
            _tris = new GraphicsBuffer(GraphicsBuffer.Target.Structured, tris.Length, 4); _tris.SetData(tris);
            if (!_levelSet) _halfLocal = SplatSize * h;
            BuildDrawObject(starts, subCount);
            _active = true;
            s_All.Add(this);
            if (Inward) Debug.Log("Surgeo: static splats: lining '" + name + "': renderer enabled " + _renderer.enabled + ", casts shadows " + _renderer.shadowCastingMode + ", materials " + string.Join(", ", System.Array.ConvertAll(_renderer.sharedMaterials, mm0 => mm0 == null ? "null" : mm0.name + " (" + (mm0.shader != null ? mm0.shader.name : "?") + (mm0.HasProperty("_DoubleSidedEnable") ? ", two sided " + mm0.GetFloat("_DoubleSidedEnable") : "") + ")")) + ".");
            Debug.Log("Surgeo: static splats '" + name + "': " + count + " splats " + (SpacingWorld * 1e3f).ToString("0.###") + " mm apart from " + nt + " triangles, baked in " + watch.ElapsedMilliseconds + " ms.");
            return true;
        }

        internal static Vector3[] Taubin(Vector3[] p, int[] tris, int passes)
        {
            int n = p.Length;
            if (passes <= 0) return p;
            var nb = new List<int>[n];
            for (int t = 0; t + 2 < tris.Length; t += 3)
                for (int k = 0; k < 3; k++)
                {
                    int a = tris[t + k], b = tris[t + (k + 1) % 3];
                    (nb[a] ??= new List<int>(6)).Add(b); (nb[b] ??= new List<int>(6)).Add(a);
                }
            var tmp = new Vector3[n];
            for (int it = 0; it < 2 * passes; it++)
            {
                float f = (it & 1) == 0 ? 0.5f : -0.53f;
                for (int i = 0; i < n; i++)
                {
                    List<int> l = nb[i];
                    if (l == null || l.Count == 0) { tmp[i] = p[i]; continue; }
                    Vector3 m = Vector3.zero; foreach (int j in l) m += p[j];
                    m /= l.Count;
                    tmp[i] = p[i] + (m - p[i]) * f;
                }
                (p, tmp) = (tmp, p);
            }
            return p;
        }

        internal static Vector3 Closest(Vector3 p, Vector3 a, Vector3 b, Vector3 c, out float u, out float v, out float w)
        {
            Vector3 ab = b - a, ac = c - a, ap = p - a;
            float d1 = Vector3.Dot(ab, ap), d2 = Vector3.Dot(ac, ap);
            if (d1 <= 0f && d2 <= 0f) { u = 1; v = 0; w = 0; return a; }
            Vector3 bp = p - b; float d3 = Vector3.Dot(ab, bp), d4 = Vector3.Dot(ac, bp);
            if (d3 >= 0f && d4 <= d3) { u = 0; v = 1; w = 0; return b; }
            float vc = d1 * d4 - d3 * d2;
            if (vc <= 0f && d1 >= 0f && d3 <= 0f) { float t = d1 / (d1 - d3); u = 1 - t; v = t; w = 0; return a + ab * t; }
            Vector3 cp = p - c; float d5 = Vector3.Dot(ab, cp), d6 = Vector3.Dot(ac, cp);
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

        private void BuildDrawObject(int[] starts, int subCount)
        {
            _drawObject = new GameObject(name + " (splats)");
            _drawObject.transform.SetParent(transform, false);
            _drawObject.layer = gameObject.layer;
            var mf = _drawObject.AddComponent<MeshFilter>();
            var mr = _drawObject.AddComponent<MeshRenderer>();
            // Splats do not cast shadows: a surface of overlapping flat disks shadows itself (acne, the organs drew dark in
            // run sp4). The organ's own mesh casts them instead, from a shadows only copy of its renderer.
            mr.shadowCastingMode = ShadowCastingMode.Off;
            if (s_RtClean) mr.rayTracingMode = UnityEngine.Experimental.Rendering.RayTracingMode.Off;
            mr.receiveShadows = _renderer.receiveShadows;
            if ((_renderer.shadowCastingMode != ShadowCastingMode.Off || CanCover) && !Inward)
            {
                _shadowObject = new GameObject(name + " (shadow)");
                _shadowObject.transform.SetParent(transform, false);
                _shadowObject.layer = gameObject.layer;
                _shadowFilter = _shadowObject.AddComponent<MeshFilter>();
                _shadowFilter.sharedMesh = _filter.sharedMesh;
                var sr = _shadowObject.AddComponent<MeshRenderer>();
                sr.sharedMaterials = _renderer.sharedMaterials;
                sr.shadowCastingMode = ShadowCastingMode.ShadowsOnly;
                if (CanCover)
                {
                    _skinRenderer = sr;
                    sr.receiveShadows = _renderer.receiveShadows;
                    if (s_RtClean) sr.rayTracingMode = UnityEngine.Experimental.Rendering.RayTracingMode.Off;
                }
            }
            Material[] src = _renderer.sharedMaterials;
            var mats = new Material[subCount];
            for (int i = 0; i < subCount; i++) mats[i] = DissectSplatRenderer.SplatMaterial(src.Length > i ? src[i] : (src.Length > 0 ? src[src.Length - 1] : null));
            SplatSurface.Dull(mats, name);      // -surgeo-splat-shine (SplatSurface.cs): duller copies of the wet materials; nothing when off
            mr.sharedMaterials = mats;
            var block = new MaterialPropertyBlock(); block.SetFloat("_SurgeoSplat", 2f); mr.SetPropertyBlock(block);   // UV0 = 0 as on the organ meshes

            _mesh = new Mesh { name = name + "_splats", indexFormat = IndexFormat.UInt32 };
            _mesh.vertexBufferTarget |= GraphicsBuffer.Target.Raw;
            _mesh.SetVertexBufferParams(4 * _count,
                new VertexAttributeDescriptor(VertexAttribute.Position, VertexAttributeFormat.Float32, 3),
                new VertexAttributeDescriptor(VertexAttribute.Normal, VertexAttributeFormat.Float32, 3),
                new VertexAttributeDescriptor(VertexAttribute.Color, VertexAttributeFormat.UNorm8, 4),
                new VertexAttributeDescriptor(VertexAttribute.TexCoord0, VertexAttributeFormat.Float32, 2),
                new VertexAttributeDescriptor(VertexAttribute.TexCoord1, VertexAttributeFormat.Float32, 2),
                new VertexAttributeDescriptor(VertexAttribute.TexCoord2, VertexAttributeFormat.Float32, 2),
                new VertexAttributeDescriptor(VertexAttribute.TexCoord3, VertexAttributeFormat.Float32, 2));
            var idx = new int[6 * _count];
            for (int q = 0; q < _count; q++)
            {
                int v = 4 * q, i = 6 * q;
                idx[i] = v; idx[i + 1] = v + 1; idx[i + 2] = v + 2; idx[i + 3] = v; idx[i + 4] = v + 2; idx[i + 5] = v + 3;
            }
            var flags = MeshUpdateFlags.DontRecalculateBounds | MeshUpdateFlags.DontValidateIndices;
            _mesh.SetIndexBufferParams(idx.Length, IndexFormat.UInt32);
            _mesh.SetIndexBufferData(idx, 0, 0, idx.Length, flags);
            _mesh.subMeshCount = subCount;
            for (int sm = 0; sm < subCount; sm++) _mesh.SetSubMesh(sm, new SubMeshDescriptor(6 * starts[sm], 6 * (starts[sm + 1] - starts[sm])), flags);
            Bounds b = _filter.sharedMesh.bounds; b.Expand(Band * _halfLocal * 4f + 0.01f / Mathf.Max(1e-6f, transform.lossyScale.x));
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
            _cs.SetInt("_StaticCount", _count); _cs.SetInt("_StaticFirst", 0);
            _cs.SetFloat("_Half", _halfLocal);
            _cs.SetInt("_GrowRest", s_LiningGrow && Inward ? 1 : 0);
            _cs.SetBuffer(_kStatic, "_Static", _splats);
            _cs.SetBuffer(_kStatic, "_SrcTris", _tris);
            _cs.SetBuffer(_kStatic, "_Vertices", _vb);
            _renderer.forceRenderingOff = true;
            if (s_RtClean && !_rtSaved)
            {
                // the hidden original leaves the ray-tracing structure; the shadows only proxy (if any) keeps casting
                _rtSaved = true; _rtOld = _renderer.rayTracingMode;
                _renderer.rayTracingMode = UnityEngine.Experimental.Rendering.RayTracingMode.Off;
                Debug.Log("[Surgeo] rt-clean: static splats '" + name + "': original renderer and splat renderer taken out of ray tracing");
            }
        }

        /// <summary>The drawn mesh (OrganGive swaps its work copy in and out): its vertex buffer, readable by the compute shader.</summary>
        private bool BindSource()
        {
            Mesh m = _filter.sharedMesh;
            if (m == null) return false;
            if (m == _source && _srcVb != null) return true;
            _srcVb?.Dispose(); _srcVb = null;
            if (m.vertexCount <= 0) return false;
            if ((m.vertexBufferTarget & GraphicsBuffer.Target.Raw) == 0) m.vertexBufferTarget |= GraphicsBuffer.Target.Raw;
            int stream = m.GetVertexAttributeStream(VertexAttribute.Position);
            if (m.GetVertexAttributeFormat(VertexAttribute.Position) != VertexAttributeFormat.Float32) { Debug.LogWarning("Surgeo: static splats: '" + name + "' positions are not float32; splats stay still."); _source = m; return false; }
            _srcVb = m.GetVertexBuffer(stream);
            _srcStride = m.GetVertexBufferStride(stream);
            _srcPosOff = m.GetVertexAttributeOffset(VertexAttribute.Position);
            _srcVertexCount = m.vertexCount;
            _source = m;
            return _srcVb != null;
        }

        private bool Frame(bool refresh, ref CommandBuffer cmd)
        {
            bool shown = _renderer.enabled && _renderer.gameObject.activeInHierarchy;
            if (_drawObject.activeSelf != shown) _drawObject.SetActive(shown);
            if (_shadowObject != null)
            {
                if (_shadowObject.activeSelf != shown) _shadowObject.SetActive(shown);
                if (_shadowFilter.sharedMesh != _filter.sharedMesh) _shadowFilter.sharedMesh = _filter.sharedMesh;
            }
            if (!_renderer.forceRenderingOff) _renderer.forceRenderingOff = true;
            Mesh m = _filter.sharedMesh;
            bool swapped = m != _source;
            if (!BindSource()) return false;
            int version = MeshBlend.VersionOf(m);
            int nDent = DentPrepare();      // -surgeo-static-dent: the instruments' capsules that touch this organ (0: no cost)
            bool follow = FollowPrepare();  // -surgeo-static-follow-mm: a following sheet is skinned when its field changed
            if (_skinRenderer != null)
            {
                bool casts = _renderer.shadowCastingMode != ShadowCastingMode.Off;
                _skinRenderer.enabled = CanCover || casts;
                _skinRenderer.shadowCastingMode = CanCover ? _renderer.shadowCastingMode : ShadowCastingMode.ShadowsOnly;
            }
            bool eyeMoved = FillEyeMoved(); // -surgeo-static-fill: the interior splats turn with the eye
            if (!swapped && !refresh && version == _lastVersion && !s_HollowProbe && !(Inward && !_levelSet && (Time.frameCount & 3) == 0) && nDent == 0 && !_wasDented && !follow && !eyeMoved) return false;
            _lastVersion = version;
            if (s_SrcUpload && !SrcUpload(m, version, refresh)) return false;      // -surgeo-static-src-upload (StaticSplatRenderer.Upload.cs): in-place writes reach the GPU
            if (cmd == null) { cmd = CommandBufferPool.Get("Surgeo static splats"); cmd.BeginSample(s_Sampler); }
            if (Inward && !_levelSet)
            {
                if (s_Eye == null || !s_Eye.isActiveAndEnabled || (Time.frameCount & 63) == 0)
                {
                    s_Eye = null; float eyeTop = float.NegativeInfinity;
                    foreach (Camera eyeC in Camera.allCameras) if (eyeC.isActiveAndEnabled && eyeC.depth > eyeTop) { eyeTop = eyeC.depth; s_Eye = eyeC; }
                }
                Vector3 eyeL = s_Eye != null ? transform.InverseTransformPoint(s_Eye.transform.position) : m.bounds.center;
                cmd.SetComputeVectorParam(_cs, "_FaceEye", new Vector4(eyeL.x, eyeL.y, eyeL.z, 1f));
            }
            else cmd.SetComputeVectorParam(_cs, "_FaceEye", Vector4.zero);
            cmd.SetComputeVectorParam(_cs, "_FillEye", _fillCount > 0 && s_FillEyeOk ? new Vector4(_fillEyeL.x, _fillEyeL.y, _fillEyeL.z, s_FillShade ? 2f : 1f) : Vector4.zero);
            if (s_HollowProbe)
            {
                // -surgeo-hollow-probe 1: the eye in this mesh's space, so SkinStatic can find the skin splats facing away from it
                Camera pc = null; float pTop = float.NegativeInfinity;
                foreach (Camera eyeC in Camera.allCameras) if (eyeC.isActiveAndEnabled && eyeC.depth > pTop) { pTop = eyeC.depth; pc = eyeC; }
                Vector3 pe = pc != null ? transform.InverseTransformPoint(pc.transform.position) : Vector3.zero;
                cmd.SetComputeVectorParam(_cs, "_ProbeEye", new Vector4(pe.x, pe.y, pe.z, pc != null ? 1f : 0f));
            }
            else cmd.SetComputeVectorParam(_cs, "_ProbeEye", Vector4.zero);
            cmd.SetComputeIntParam(_cs, "_SrcStride", _srcStride); cmd.SetComputeIntParam(_cs, "_SrcPosOff", _srcPosOff);
            cmd.SetComputeBufferParam(_cs, _kStatic, "_SrcVerts", _srcVb);
            bool dented = DentParams(cmd, nDent);
            FollowParams(cmd);
            cmd.DispatchCompute(_cs, _kStatic, (_count + 127) / 128, 1, 1);
            Bounds bb = m.bounds; bb.Expand(_halfLocal * 4f + (_followOn ? 0.08f : dented || _wasDented ? 0.03f : 0.01f) / Mathf.Max(1e-6f, transform.lossyScale.x));
            _mesh.bounds = bb;
            return true;
        }

        private void OnDestroy()
        {
            _splats?.Dispose(); _tris?.Dispose(); _vb?.Dispose(); _srcVb?.Dispose(); FollowRelease();
            if (_drawObject != null) Destroy(_drawObject);
            if (_shadowObject != null) Destroy(_shadowObject);
            if (_mesh != null) Destroy(_mesh);
            if (_renderer != null) _renderer.forceRenderingOff = false;
            if (_renderer != null && _rtSaved) _renderer.rayTracingMode = _rtOld;
            if (_active) { s_Total -= _count; s_Organs--; s_All.Remove(this); }
        }
    }
}
