using System.Collections.Generic;
using UnityEngine;
using UnityEngine.Rendering;
using Debug = UnityEngine.Debug;

namespace Surgeo.Runtime
{
    /// <summary>
    /// -surgeo-static-follow-mm R (default 0: off). A static SHEET follows the world organs it lies against, as one surface.
    /// DEVIATION D-FW (not from the paper: its tissue is all particles; here the sheets stay static, variants 3-4 of FAST_PILOT_LOG.md, while the
    /// bowel and the colon they hold are world organs that the tilt gravity, the gas gap and the dissection move). Without it the mesentery's
    /// pleated frill and the mesocolon's edges were left hanging where the atlas put them (chole step 16, adrenal steps 8-13; confirmed by
    /// grav0_adrenal). A first version moved each splat by its own nearest particle and shredded the sheets (follow_ls): here the sheet's mesh
    /// corners move by a smooth field and SkinStatic adds it at the triangle corners, so the splats ride a continuous surface.
    /// Once the world is built, for a static organ that is a sheet (OrganGive.IsSheet), its corners (welded by position) are sorted:
    ///   FOLLOW: a movable world particle within R (DissectWorld.NearestMovingK: not the lining, not pinned, not a worked tissue): it takes the
    ///           inverse-distance mean of its (up to 4) particles' x - rest - drive (how far they went from where the tilt's blend puts them; the
    ///           sheet's own blend already carries the tilt), at most 6 cm;
    ///   FIXED:  over 10 R along the sheet (shortest paths over its edges) from every following corner: it stays (the sheet's root);
    ///   FREE:   the rest: a membrane between them, by Jacobi iterations of the mesh graph's mean (warm started, FollowIters an update; none while the corners stay put).
    /// The world's positions are read back for all following sheets together every FollowEvery frames. Generic: by shape and distance, no names.
    /// </summary>
    public sealed partial class StaticSplatRenderer
    {
        static readonly float s_FollowM = Arg("-surgeo-static-follow-mm", 0f) / 1000f;
        const int FollowK = 4, FollowEvery = 3, FollowIters = 8;
        const float FollowFixedR = 10f;      // FIXED beyond this many R along the sheet (geodesic) from the following corners
        const float FollowCap = 0.06f;
        const float FollowRimR = 0.03f;      // a rim corner joins the nearest moving organ within this (m), past R
        // -surgeo-static-follow-inside F (default 0: off; needs -surgeo-static-follow-mm). A static organ that is NOT a sheet follows too when
        // at least the fraction F of its corners (up to FollowInsideSample of them, evenly spaced) have a movable world particle within
        // FollowInsideR: an organ nested in a world organ, such as vessels that run through a solid organ. Run I2/I3 (12-03): the world liver,
        // lifted, sank about 3 mm into the static portal veins inside it (check (g)); the veins stayed where the atlas put them. The follow
        // field is the sheets' one (corners by their particles' x - rest - drive, the rest a membrane). DEVIATION D-FW, as for the sheets.
        // Generic: by distance, no names.
        static readonly float s_FollowInside = Arg("-surgeo-static-follow-inside", 0f);
        const float FollowInsideR = 0.005f;
        const int FollowInsideSample = 400;
        // -surgeo-static-follow-solid 1 (default 0): StaticSolid's re-merge (the static field the world's particles are pushed out of, and
        // check (g)) takes a following organ's mesh plus its follow field, not the mesh alone. Without it a following sheet or nested organ
        // moved only where it is drawn (the field is added in the skin kernel), so the world tissue was still pushed out of the place it left.
        static readonly bool s_FollowSolid = Arg("-surgeo-static-follow-solid", 0f) > 0.5f;
        static readonly Dictionary<Transform, StaticSplatRenderer> s_FollowBy = new Dictionary<Transform, StaticSplatRenderer>();
        int _fLocalVer;

        /// <summary>-surgeo-static-follow-solid: the follow field (mesh-local, per vertex) of the following organ drawn by t, and its version;
        /// null when the switch is off or t does not follow.</summary>
        internal static Vector3[] FollowLocalOf(Transform t, out int version)
        {
            version = 0;
            if (!s_FollowSolid || t == null || !s_FollowBy.TryGetValue(t, out StaticSplatRenderer r) || r == null || !r._followOn || r._fLocal == null) return null;
            version = r._fLocalVer;
            return r._fLocal;
        }
        // Apply to a copy of the basis vertices before transforming to world space.
        public static bool ApplyFollowOffsets(Transform t, Vector3[] vertices)
        {
            Vector3[] offsets = FollowLocalOf(t, out _);
            if (offsets == null || vertices == null || offsets.Length != vertices.Length) return false;
            for (int i = 0; i < vertices.Length; i++) vertices[i] += offsets[i];
            return true;
        }
        static ComputeBuffer s_FollowDummy;
        // the world's positions and drives as last read back (all following sheets share them)
        static Vector3[] s_FX, s_FD;
        static int s_FVersion, s_FAskedAt = -100, s_FWaiting;
        static bool s_FOkX, s_FOkD;
        static bool s_FollowAny;
        static int s_FBindFrame = -1;

        bool _followOn, _followDone;
        ComputeBuffer _followDisp;
        int _followVersion = -1;
        // welded corners: per source vertex its welded id; per welded id: neighbours, kind (0 free, 1 follow, 2 fixed), particles and weights
        int[] _fWeld, _fNbStart, _fNb;
        byte[] _fKind;
        int[] _fP;
        float[] _fW;
        Vector3[] _fU, _fU2, _fLocal;

        /// <summary>At the build: the kernel's follow buffer is always bound (a dummy while off).</summary>
        void FollowRegister()
        {
            if (s_FollowDummy == null) { s_FollowDummy = new ComputeBuffer(1, 12); s_FollowDummy.SetData(new Vector3[1]); }
            _cs.SetBuffer(_kStatic, "_FollowDisp", s_FollowDummy);
            _cs.SetInt("_FollowOn", 0);
            if (s_FollowM <= 0f || Inward) _followDone = true;
        }

        /// <summary>Once a frame for all organs: asks the world's positions back every FollowEvery frames while any sheet follows.</summary>
        static void FollowPoll()
        {
            if (!s_FollowAny || s_FWaiting > 0 || Time.frameCount - s_FAskedAt < FollowEvery) return;
            DissectWorld w = DissectWorld.Instance;
            if (w == null || !w.FollowReady) return;
            s_FAskedAt = Time.frameCount;
            s_FWaiting = 2; s_FOkX = s_FOkD = false;
            AsyncGPUReadback.Request(w.FollowX, req => { if (!req.hasError) { var d = req.GetData<Vector3>(); if (s_FX == null || s_FX.Length != d.Length) s_FX = new Vector3[d.Length]; d.CopyTo(s_FX); s_FOkX = true; } FollowGot(); });
            AsyncGPUReadback.Request(w.FollowDrive, req => { if (!req.hasError) { var d = req.GetData<Vector3>(); if (s_FD == null || s_FD.Length != d.Length) s_FD = new Vector3[d.Length]; d.CopyTo(s_FD); s_FOkD = true; } FollowGot(); });
        }

        static void FollowGot() { if (--s_FWaiting <= 0) { s_FWaiting = 0; if (s_FOkX && s_FOkD) s_FVersion++; } }      // both read this round, or no new field

        /// <summary>Each frame: sorts the corners once the world is built (sheets only); true when a new field was uploaded (skin this frame).</summary>
        bool FollowPrepare()
        {
            if (!_followOn)
            {
                if (_followDone) return false;
                DissectWorld w = DissectWorld.Instance;
                if (w == null || !w.FollowReady) return false;
                if (s_FBindFrame == Time.frameCount) return false;      // one organ looked at a frame (the shape test reads the whole mesh)
                s_FBindFrame = Time.frameCount;
                _followDone = true;
                if (!FollowBind(w)) return false;
                _followOn = true;
                s_FollowAny = true;
            }
            if (s_FVersion == _followVersion || s_FX == null || s_FD == null) return false;
            _followVersion = s_FVersion;
            return FollowSolve();
        }

        bool FollowBind(DissectWorld w)
        {
            Mesh m = _filter.sharedMesh;
            if (m == null || !m.isReadable) return false;
            Vector3[] lv = m.vertices;
            var wv = new Vector3[lv.Length];
            for (int i = 0; i < lv.Length; i++) wv[i] = transform.TransformPoint(lv[i]);
            if (!OrganGive.IsSheet(m, wv, out string why))
            {
                if (s_FollowInside <= 0f || !FollowInsideOf(w, wv, out why)) return false;
            }
            // weld by position
            var weldOf = new Dictionary<Vector3, int>(lv.Length);
            _fWeld = new int[lv.Length];
            var reps = new List<int>(lv.Length);
            for (int i = 0; i < lv.Length; i++)
            {
                if (!weldOf.TryGetValue(lv[i], out int id)) { id = reps.Count; weldOf[lv[i]] = id; reps.Add(i); }
                _fWeld[i] = id;
            }
            int n = reps.Count;
            // neighbours from the triangles
            var nb = new List<int>[n];
            for (int i = 0; i < n; i++) nb[i] = new List<int>(6);
            int[] tris = m.triangles;
            for (int t = 0; t + 2 < tris.Length; t += 3)
                for (int e = 0; e < 3; e++)
                {
                    int a = _fWeld[tris[t + e]], b = _fWeld[tris[t + (e + 1) % 3]];
                    if (a == b) continue;
                    if (!nb[a].Contains(b)) nb[a].Add(b);
                    if (!nb[b].Contains(a)) nb[b].Add(a);
                }
            _fNbStart = new int[n + 1];
            var flat = new List<int>(n * 6);
            for (int i = 0; i < n; i++) { _fNbStart[i] = flat.Count; flat.AddRange(nb[i]); }
            _fNbStart[n] = flat.Count;
            _fNb = flat.ToArray();
            // sort the corners
            _fKind = new byte[n];
            _fP = new int[n * FollowK];
            _fW = new float[n * FollowK];
            var idx = new int[FollowK];
            var dist = new float[FollowK];
            int follow = 0, fixedN = 0;
            for (int i = 0; i < n; i++)
            {
                Vector3 p = wv[reps[i]];
                for (int k = 0; k < FollowK; k++) _fP[i * FollowK + k] = -1;
                int c = w.NearestMovingK(p, s_FollowM, s_FollowM, idx, dist);
                if (c > 0)
                {
                    float sw = 0f;
                    for (int k = 0; k < c; k++) { float wk = 1f / Mathf.Max(0.0005f, dist[k]); _fP[i * FollowK + k] = idx[k]; _fW[i * FollowK + k] = wk; sw += wk; }
                    for (int k = 0; k < c; k++) _fW[i * FollowK + k] /= sw;
                    _fKind[i] = 1; follow++;
                }
            }
            // the sheet's RIM (OrganGive.RimOf: the corners whose neighbours lie to one side in the local plane) is joined to the moving organ
            // nearest it even past R (up to FollowRimR): a rim left loose stood as a free plank edge when the bowel moved away (user, slab run)
            var repW = new Vector3[n];
            for (int i = 0; i < n; i++) repW[i] = wv[reps[i]];
            bool[] rim = OrganGive.RimOf(repW);
            int rimJoined = 0;
            for (int i = 0; i < n; i++)
            {
                if (!rim[i] || _fKind[i] == 1) continue;
                int c = w.NearestMovingK(repW[i], s_FollowM, FollowRimR, idx, dist);
                if (c == 0) continue;
                float sw = 0f;
                for (int k = 0; k < c; k++) { float wk = 1f / Mathf.Max(0.0005f, dist[k]); _fP[i * FollowK + k] = idx[k]; _fW[i * FollowK + k] = wk; sw += wk; }
                for (int k = 0; k < c; k++) _fW[i * FollowK + k] /= sw;
                _fKind[i] = 1; follow++; rimJoined++;
            }
            // FIXED: farther than FollowFixedR * R along the sheet (shortest paths over its edges, from the following corners) or not reached
            // (a wide band, so the membrane between them stretches little: splats keep their size and part above about 1.4x, review of 00dc648c)
            var gd = new float[n];
            var inQ = new bool[n];
            var q = new Queue<int>();
            for (int i = 0; i < n; i++) { gd[i] = _fKind[i] == 1 ? 0f : float.MaxValue; if (_fKind[i] == 1) { q.Enqueue(i); inQ[i] = true; } }
            while (q.Count > 0)
            {
                int i = q.Dequeue(); inQ[i] = false;
                Vector3 pi = wv[reps[i]];
                for (int j = _fNbStart[i]; j < _fNbStart[i + 1]; j++)
                {
                    int o = _fNb[j];
                    float nd = gd[i] + (wv[reps[o]] - pi).magnitude;
                    if (nd < gd[o]) { gd[o] = nd; if (!inQ[o]) { q.Enqueue(o); inQ[o] = true; } }
                }
            }
            for (int i = 0; i < n; i++) if (_fKind[i] == 0 && gd[i] > FollowFixedR * s_FollowM) { _fKind[i] = 2; fixedN++; }
            if (follow == 0) { Debug.Log("[Surgeo] static-follow: '" + name + "' is a sheet (" + why + ") but no corner lies within " + (s_FollowM * 1e3f).ToString("0") + " mm of a movable world particle: it stays as it is."); return false; }
            _fU = new Vector3[n]; _fU2 = new Vector3[n]; _fLocal = new Vector3[lv.Length];
            _followDisp = new ComputeBuffer(lv.Length, 12);
            _followDisp.SetData(_fLocal);
            s_FollowBy[transform] = this;
            Debug.Log("[Surgeo] static-follow: '" + name + "' (" + why + "): " + n + " corners, " + follow + " follow the world (within " + (s_FollowM * 1e3f).ToString("0") +
                      " mm; " + rimJoined + " of them rim corners joined from up to " + (FollowRimR * 1e3f).ToString("0") + " mm), " + fixedN + " fixed (over " + (FollowFixedR * s_FollowM * 1e3f).ToString("0") + " mm along the sheet from them), " + (n - follow - fixedN) + " between them as a membrane.");
            return true;
        }

        /// <summary>-surgeo-static-follow-inside: true when at least the fraction s_FollowInside of the sampled corners have a movable world
        /// particle within FollowInsideR (the organ lies in or on world tissue nearly everywhere).</summary>
        static bool FollowInsideOf(DissectWorld w, Vector3[] wv, out string why)
        {
            why = null;
            if (wv.Length == 0) return false;
            int step = Mathf.Max(1, wv.Length / FollowInsideSample), tried = 0, near = 0;
            var idx = new int[1];
            var dist = new float[1];
            for (int i = 0; i < wv.Length; i += step)
            {
                tried++;
                if (w.NearestMovingK(wv[i], s_FollowM, FollowInsideR, idx, dist) > 0) near++;      // the hash cell stays the sheets' (the first call sets it)
                // give up early when the fraction can no longer be reached
                int left = (wv.Length - 1 - i) / step;
                if (near + left < s_FollowInside * (tried + left)) return false;
            }
            float f = tried > 0 ? (float)near / tried : 0f;
            if (f < s_FollowInside) return false;
            why = "not a sheet; " + near + " of " + tried + " sampled corners within " + (FollowInsideR * 1e3f).ToString("0") +
                  " mm of a movable world particle, -surgeo-static-follow-inside " + s_FollowInside.ToString("0.##");
            return true;
        }

        int _fQuiet;
        bool _fSettled;

        /// <summary>The new field: the following corners from the read-back positions, then the membrane; false (nothing uploaded) when they moved under 0.5 mm for a while.</summary>
        bool FollowSolve()
        {
            Vector3[] rest = DissectWorld.Instance != null ? DissectWorld.Instance.FollowRestCpu : null;
            if (rest == null) return false;
            int n = _fKind.Length;
            float most = 0f;
            for (int i = 0; i < n; i++)
            {
                if (_fKind[i] != 1) { if (_fKind[i] == 2) _fU[i] = Vector3.zero; continue; }
                Vector3 d = Vector3.zero;
                for (int k = 0; k < FollowK; k++)
                {
                    int a = _fP[i * FollowK + k];
                    if (a < 0 || a >= s_FX.Length || a >= s_FD.Length || a >= rest.Length) continue;
                    d += _fW[i * FollowK + k] * (s_FX[a] - rest[a] - s_FD[a]);
                }
                float L = d.magnitude;
                if (L > FollowCap) d *= FollowCap / L;
                Vector3 u = transform.InverseTransformVector(d);
                most = Mathf.Max(most, (u - _fU[i]).sqrMagnitude);
                _fU[i] = u;
            }
            float scale = Mathf.Max(1e-6f, transform.lossyScale.x);
            if (Mathf.Sqrt(most) * scale < 0.0005f) { if (++_fQuiet > 3 && _fSettled) return false; } else { _fQuiet = 0; _fSettled = false; }
            float sweep = 0f;      // the largest change in the last sweep: the membrane has settled when it is under 0.1 mm
            for (int it = 0; it < FollowIters; it++)
            {
                sweep = 0f;
                for (int i = 0; i < n; i++)
                {
                    if (_fKind[i] != 0) { _fU2[i] = _fU[i]; continue; }
                    int s0 = _fNbStart[i], s1 = _fNbStart[i + 1];
                    if (s1 <= s0) { _fU2[i] = _fU[i]; continue; }
                    Vector3 sum = Vector3.zero;
                    for (int j = s0; j < s1; j++) sum += _fU[_fNb[j]];
                    Vector3 nu = sum / (s1 - s0);
                    sweep = Mathf.Max(sweep, (nu - _fU[i]).sqrMagnitude);
                    _fU2[i] = nu;
                }
                var tmp = _fU; _fU = _fU2; _fU2 = tmp;
            }
            _fSettled = Mathf.Sqrt(sweep) * scale < 0.0001f;
            for (int v = 0; v < _fLocal.Length; v++) _fLocal[v] = _fU[_fWeld[v]];
            _followDisp.SetData(_fLocal);
            _fLocalVer++;
            return true;
        }

        void FollowParams(CommandBuffer cmd)
        {
            if (!_followOn) { cmd.SetComputeIntParam(_cs, "_FollowOn", 0); return; }
            cmd.SetComputeBufferParam(_cs, _kStatic, "_FollowDisp", _followDisp);
            cmd.SetComputeIntParam(_cs, "_FollowOn", 1);
        }

        // -surgeo-static-fill (StaticSplatRenderer.LevelSet.cs): the eye the interior splats face, found once a frame (the top active camera)
        static Vector3 s_FillEyeW;
        static bool s_FillEyeOk;
        Vector3 _fillEyeL = new Vector3(float.MaxValue, 0f, 0f);

        static void FillEyeGather()
        {
            s_FillEyeOk = false;
            if (!s_Fill && s_LiningM <= 0f) return;      // -surgeo-static-lining-mm fills the lining's slab on its own switch (review of 730c5303)
            Camera best = null; float top = float.NegativeInfinity;
            foreach (Camera c in Camera.allCameras) if (c.isActiveAndEnabled && c.depth > top) { top = c.depth; best = c; }
            if (best == null) return;
            s_FillEyeW = best.transform.position; s_FillEyeOk = true;
        }

        /// <summary>True when this organ has interior splats and the eye moved over 1 mm in its frame since they were last turned (the new eye is kept).</summary>
        bool FillEyeMoved()
        {
            if (_fillCount <= 0 || !s_FillEyeOk) return false;
            Vector3 e = transform.InverseTransformPoint(s_FillEyeW);
            float scale = Mathf.Max(1e-6f, transform.lossyScale.x);
            if ((e - _fillEyeL).sqrMagnitude * scale * scale < 1e-6f) return false;
            _fillEyeL = e;
            return true;
        }

        void FollowRelease()
        {
            if (_cs != null && s_FollowDummy != null) _cs.SetBuffer(_kStatic, "_FollowDisp", s_FollowDummy);      // the kernel never holds a released buffer
            _followDisp?.Release(); _followDisp = null; _followOn = false;
        }
    }
}
