using System;
using System.Collections.Generic;
using UnityEngine;
using Debug = UnityEngine.Debug;

namespace Surgeo.Runtime
{
    // See-through check (o) (-surgeo-selfcheck-holes 1, with -surgeo-selfcheck 1 and -surgeo-census-depth 1; default 0). Run L1 (12-09)
    // passed every check while its stills showed white slits in the cavity's lining, veins behind it and wedges between organs: no check
    // ever looked at what the scope shows through a gap. Here, a few frames after each step's end, the scope's image is sampled on a grid
    // (-surgeo-selfcheck-holes-grid, default 48 x 48, the samples inside 90 % of the round field) and for each sample:
    //   * what the scope SHOWS: the depth buffer at that pixel, read by the census pass (CensusDepth.RequestRaw: a point on the sample's ray
    //     reads back the raw depth at its pixel; the row mapping and depth source the census self-test picked are used, so the census
    //     self-test must have passed). Nothing drawn there (depth 0) inside the round field is an OPENING: the clear colour.
    //   * OUTSIDE THE CAVITY: the shown point lies on the lining's far side (the wall's, the outside of the body) by StLiningBehind (6 mm,
    //     two of its 3 mm voxels) or more, from the scope clearance grid (ScopeClearance.BehindLiningSide, the side found from the lens).
    //     The lining has no kept depth grid (StaticSplatRenderer.Depth.cs: "The lining (Inward) is not kept"), so this is how a slit in it
    //     is seen: the renal and lumbar vessels behind the parietal lining in run L1. Not tested (lining=unknown) when the grid's gas is
    //     not known or is over 5 l (its side turned: check (v)). outside_cavity_on_world counts those where what is seen is a world organ's
    //     particles (a simulated organ the lining's mesh lies in front of: if that is the case's own anatomy, not a hole, this count says so).
    //   * what SHOULD cover it, nearer than that:
    //       - a static organ's drawn surface (StaticSplatRenderer.StaticFirstAlong on the kept depth grids, dents followed, the parts the
    //         world took left out): the cavity's lining, the static organs. Seen more than 3 mm past one: THROUGH A STATIC SURFACE (the
    //         lining's slits of run L1: what lies behind the parietal lining is outside the cavity).
    //       - the world's particles (the last positions read back), splatted to the same grid, nearest first; a cell counts only where it
    //         and its four neighbours are covered within 4 mm of each other (the inside of a surface, not a silhouette). Seen more than
    //         max(4 mm, two lattice spacings) past them: THROUGH WORLD TISSUE (a gap in a simulated organ's drawn surface, a ragged cut).
    //   * SEAMS (information unless -surgeo-selfcheck-holes-seams 1): a sample 8 mm or more deeper than the samples two cells away on both
    //     sides (across or up and down), where both sides show the same organ: a crack in one organ (a cropped world piece against its own
    //     static remainder). A crack between two different organs is a crevice and is only counted.
    // One line a step: "SELFCHECK see_through step='S' samples=N open=a outside_cavity=l lining=known|unknown through_static=b through_world=c
    // seams=d cracks=e bad=B limit=L bad_share=x% ... worst='...' PASS|FAIL"; FAIL when open + outside_cavity + through_static + through_world
    // (+ seams with the switch) reach
    // max(3, -surgeo-selfcheck-holes-limit % of the samples) (default 0.5 %), and FAIL when the depth could not be read (the census is off,
    // its self-test failed, or no answer came in 600 frames): a check not shown to work cannot pass. The worst places name the organ in front
    // and what is seen behind it, with the gap in mm and the place in the image (% across, % down).
    // Generic: no case, organ or step names in any decision (seams compare two names for equality only). Test-only readings; nothing in the
    // simulation or the drawing changes. Cost: one census request and one grid of rays at each step end (the line says how long it took).
    public sealed partial class DissectWorld
    {
        static readonly bool s_HolesFlag = SurgeoCommandLine.RawValue("-surgeo-selfcheck-holes") == "1";
        static bool HoleChecks => SelfCheck && s_HolesFlag;
        static readonly int StGrid = Mathf.Clamp((int)Arg("-surgeo-selfcheck-holes-grid", 48f), 8, 72);
        static readonly float StLimitShare = Arg("-surgeo-selfcheck-holes-limit", 0.5f) * 0.01f;
        static readonly bool s_StSeams = SurgeoCommandLine.RawValue("-surgeo-selfcheck-holes-seams") == "1";
        const float StTolStatic = 0.003f;      // seen this far past a static surface: through it
        const float StTolWorldMin = 0.004f;    // seen this far past the world's particle front (or two spacings, the more): through it
        const float StNear = 0.004f;           // the rays start this far off the lens
        const float StRange = 0.25f;           // an opening is tested for a cover this far
        const float StCrack = 0.008f;          // a seam is this much deeper than both sides
        const float StLiningBehind = 0.006f;   // a shown point this far behind the lining is outside the cavity
        ScopeClearance _stClear;
        const int StTimeout = 600;             // frames to wait for the depth read before the line reads unavailable

        sealed class StPending { public string Step; public int Frame, Tries; }
        readonly Queue<StPending> _stQueue = new Queue<StPending>();
        StPending _stNow;
        bool _stStarted, _stWaiting, _stLiningNoted;
        Vector3 _stEye; Quaternion _stRot;
        Vector3[] _stPts = new Vector3[0];
        Vector3[] _stDir = new Vector3[0];
        int[] _stCell = new int[0];
        int _stN;

        /// <summary>At each step's end (SelfCheckReport): the step's sample is queued; it is taken when the census slot is free.</summary>
        void SeeThroughNoteStep(string step)
        {
            if (!HoleChecks) return;
            if (_stQueue.Count >= 4)
            {
                StPending old = _stQueue.Dequeue();
                Debug.Log("[Surgeo] SELFCHECK see_through step='" + old.Step + "' unavailable (four later steps ended before its sample could be taken) FAIL");
            }
            _stQueue.Enqueue(new StPending { Step = step, Frame = Time.frameCount });
        }

        /// <summary>Each step (SelfCheckTick): sends the next queued sample when the census pass is free (the census's own step lines first).</summary>
        void SeeThroughTick()
        {
            if (!HoleChecks) return;
            if (!_stStarted)
            {
                _stStarted = true;
                Debug.Log("[Surgeo] see-through check on (-surgeo-selfcheck-holes 1): at each step end, a " + StGrid + " x " + StGrid + " grid of the scope's image; fails at max(3, " +
                          (StLimitShare * 100f).ToString("0.##") + " % of the samples) seen through a static surface, through world tissue or into nothing" +
                          (s_StSeams ? ", seams included" : " (seams counted, not failed)") + (CensusDepth.On ? "." : "; -surgeo-census-depth is OFF: every line will read unavailable."));
            }
            if (_stWaiting)
            {
                if (_stNow != null && Time.frameCount - _stNow.Frame > StTimeout + 240 && !CensusDepth.Busy) { StUnavailable(_stNow, "the depth read never came back"); _stNow = null; _stWaiting = false; }
                return;
            }
            if (_stNow == null)
            {
                if (_stQueue.Count == 0) return;
                _stNow = _stQueue.Dequeue();
            }
            if (!CensusDepth.On) { StUnavailable(_stNow, "-surgeo-census-depth is off"); _stNow = null; return; }
            if (CensusDepth.Broken) { StUnavailable(_stNow, "the census depth dispatch did not run"); _stNow = null; return; }
            if (Time.frameCount - _stNow.Frame > StTimeout) { StUnavailable(_stNow, "no depth read in " + StTimeout + " frames (the scope out of view, the census busy, or its self-test not passed: self_test=" + (CensusDepth.Suspect ? "suspect" : (CensusDepth.SelfTestDone ? "ok" : "none")) + ")"); _stNow = null; return; }
            if (!CensusDepth.SelfTestDone || CensusDepth.Suspect || CensusDepth.Busy || _cdEnds.Count > 0) return;      // the census's step lines go first
            if (!CensusCamera(out Camera cam, out float mask)) return;
            if (!LensInAbdomen(cam))
            {
                Debug.Log("[Surgeo] SELFCHECK see_through step='" + _stNow.Step + "' the lens is not in the abdomen: nothing to test INFO");
                _stNow = null; return;
            }
            StBuildRays(cam, mask);
            if (_stN == 0) { Debug.Log("[Surgeo] SELFCHECK see_through step='" + _stNow.Step + "' no sample inside the round field INFO"); _stNow = null; return; }
            StPending req = _stNow;
            _stEye = cam.transform.position; _stRot = cam.transform.rotation;
            bool ok = CensusDepth.RequestRaw(cam, mask, _stPts, _stN, (res, count) => { _stWaiting = false; StDeliver(req, cam, res, count); },
                                             () => { _stWaiting = false; StUnavailable(req, "the depth read failed"); if (_stNow == req) _stNow = null; });
            if (ok) _stWaiting = true;
        }

        void StUnavailable(StPending p, string why)
        {
            Debug.Log("[Surgeo] SELFCHECK see_through step='" + p.Step + "' unavailable (" + why + ") samples=0 FAIL");
        }

        /// <summary>The samples: grid cell centres inside 90 % of the round field; for each, the ray it is judged on (_stDir) and the point the pass
        /// projects (_stPts: on the same ray, or on the ray of the row-mirrored cell when the census self-test found the depth rows flipped).</summary>
        void StBuildRays(Camera cam, float mask)
        {
            int G = StGrid, max = G * G;
            if (_stPts.Length < max) { _stPts = new Vector3[max]; _stDir = new Vector3[max]; _stCell = new int[max]; }
            Vector3 eye = cam.transform.position;
            float w = cam.pixelWidth, h = cam.pixelHeight, rr = 0.9f * 0.5f * mask * h;
            _stN = 0;
            for (int j = 0; j < G; j++)
                for (int i = 0; i < G; i++)
                {
                    float u = (i + 0.5f) / G, v = (j + 0.5f) / G;
                    float dx = (u - 0.5f) * w, dy = (v - 0.5f) * h;
                    if (dx * dx + dy * dy > rr * rr) continue;
                    Vector3 d = (cam.ViewportToWorldPoint(new Vector3(u, v, 1f)) - eye).normalized;
                    float vp = CensusDepth.Flip == 1 ? 1f - v : v;
                    Vector3 dp = (cam.ViewportToWorldPoint(new Vector3(u, vp, 1f)) - eye).normalized;
                    _stDir[_stN] = d; _stPts[_stN] = eye + dp * 0.05f; _stCell[_stN] = i + G * j; _stN++;
                }
        }

        void StDeliver(StPending req, Camera cam, uint[] res, int count)
        {
            if (_stNow == req) _stNow = null;
            if (cam == null) { StUnavailable(req, "the scope camera is gone"); return; }
            bool moved = (cam.transform.position - _stEye).magnitude > 0.001f || Quaternion.Angle(cam.transform.rotation, _stRot) > 0.5f;
            if (moved && req.Tries < 4)
            {
                req.Tries++;
                _stNow = req;      // the scope moved between the request and the read: taken again (up to 4 times)
                return;
            }
            var sw = System.Diagnostics.Stopwatch.StartNew();
            int G = StGrid, n = Mathf.Min(_stN, count);
            Vector3 eye = _stEye, fwd = _stRot * Vector3.forward;
            var D = new float[G * G];      // the distance along each sample's ray to what is shown; NaN: no sample, +inf: nothing drawn
            for (int c = 0; c < D.Length; c++) D[c] = float.NaN;
            int samples = 0, open = 0, thrStatic = 0, thrWorld = 0, thrLining = 0, thrLiningWorld = 0, seams = 0, cracks = 0, unread = 0;
            for (int i = 0; i < n; i++)
            {
                if (CensusDepth.RawPixelX(res, count, i) < 0f) { unread++; continue; }
                float z = CensusDepth.RawDepth(res, count, i);
                if (float.IsNaN(z) || z < 0f) { unread++; continue; }
                float lin = CensusDepth.LinearEyeDepth(z);
                float cosA = Mathf.Max(0.05f, Vector3.Dot(_stDir[i], fwd));
                D[_stCell[i]] = float.IsInfinity(lin) ? float.PositiveInfinity : lin / cosA;
                samples++;
            }
            if (samples == 0) { StUnavailable(req, "no sample read back (" + unread + " unread)"); return; }
            // the world's particle front on the same grid
            var front = StWorldFront(cam, eye, G, out int[] frontOrgan, out float tolWorld);
            // the lining's side, from the scope clearance grid: only with a cavity of a believable size (check (v): over 5 l, its side turned)
            if (_stClear == null) _stClear = UnityEngine.Object.FindFirstObjectByType<ScopeClearance>();
            string liningNote = "unknown (no scope clearance grid)";
            bool liningOk = false;
            if (_stClear != null)
            {
                bool known = _stClear.GasKnown;
                float litres = _stClear.GasVoxels * _stClear.Voxel * _stClear.Voxel * _stClear.Voxel * 1000f;
                liningOk = known && litres > 0.05f && litres <= 5f;
                liningNote = !known ? "unknown (the lining's side not found)" : (liningOk ? "known" : "unknown (gas " + litres.ToString("0.00") + " l: the side turned)");
            }
            bool[] nearLining = null;
            Vector3[] shown = null;
            if (liningOk)
            {
                shown = new Vector3[n]; nearLining = new bool[n];
                for (int i = 0; i < n; i++) { float d = D[_stCell[i]]; shown[i] = float.IsNaN(d) || float.IsInfinity(d) ? eye : eye + _stDir[i] * d; }
                _stClear.BehindLining(shown, StLiningBehind, nearLining);      // behind and within 6 mm: on the lining itself, not past it
            }
            var worst = new List<(float gap, string what, int cell)>();
            for (int i = 0; i < n; i++)
            {
                int c = _stCell[i];
                float d = D[c];
                if (float.IsNaN(d)) continue;
                Vector3 dir = _stDir[i];
                bool isOpen = float.IsPositiveInfinity(d);
                float reach = isOpen ? StRange : d - StTolStatic;
                string cover = null; float coverAt = 0f;
                if (reach > StNear && StaticSplatRenderer.StaticDepthOrgans > 0 &&
                    StaticSplatRenderer.StaticFirstAlong(eye + dir * StNear, eye + dir * reach, 0.00075f, 0.00025f, null, out string so, out Vector3 sat))
                { cover = "static " + CleanName(so); coverAt = (sat - eye).magnitude; }
                if (isOpen)
                {
                    open++;
                    worst.Add((1f, "nothing drawn (the clear colour)" + (cover != null ? " where " + cover + " lies " + (coverAt * 1000f).ToString("0") + " mm from the lens" : ""), c));
                    continue;
                }
                if (liningOk && !nearLining[i] && _stClear.BehindLiningSide(shown[i]))
                {
                    thrLining++;
                    if (front != null && !float.IsInfinity(front[c]) && Mathf.Abs(d - front[c]) <= tolWorld) thrLiningWorld++;      // what is seen there is world tissue
                    worst.Add((0.5f + d, "outside the cavity: seen past the lining (6 mm or more behind it), " + (d * 1000f).ToString("0") + " mm from the lens", c));
                    continue;
                }
                if (cover != null)
                {
                    thrStatic++;
                    worst.Add((d - coverAt, cover + " at " + (coverAt * 1000f).ToString("0") + " mm, seen " + ((d - coverAt) * 1000f).ToString("0") + " mm past it", c));
                    continue;
                }
                if (front != null && StFrontInside(front, G, c) && d > front[c] + tolWorld)
                {
                    thrWorld++;
                    worst.Add((d - front[c], "world " + CleanName(OrganName(frontOrgan[c])) + " at " + (front[c] * 1000f).ToString("0") + " mm, seen " + ((d - front[c]) * 1000f).ToString("0") + " mm past it", c));
                }
            }
            // seams: a sample deeper than the samples two cells away on both sides, both sides the same organ
            var crackCells = new List<(int c, int a, int b)>();
            for (int c = 0; c < D.Length && crackCells.Count < 16; c++)
            {
                float d = D[c];
                if (float.IsNaN(d) || float.IsInfinity(d)) continue;
                int ci = c % G, cj = c / G;
                for (int axis = 0; axis < 2; axis++)
                {
                    int a = axis == 0 ? (ci >= 2 ? c - 2 : -1) : (cj >= 2 ? c - 2 * G : -1);
                    int b = axis == 0 ? (ci + 2 < G ? c + 2 : -1) : (cj + 2 < G ? c + 2 * G : -1);
                    if (a < 0 || b < 0 || float.IsNaN(D[a]) || float.IsNaN(D[b]) || float.IsInfinity(D[a]) || float.IsInfinity(D[b])) continue;
                    if (d > Mathf.Max(D[a], D[b]) + StCrack) { crackCells.Add((c, a, b)); break; }
                }
            }
            cracks = crackCells.Count;
            if (cracks > 0)
            {
                var cellDir = new Dictionary<int, Vector3>();
                for (int i = 0; i < n; i++) cellDir[_stCell[i]] = _stDir[i];
                foreach (var cc in crackCells)
                {
                    if (!cellDir.TryGetValue(cc.a, out Vector3 da) || !cellDir.TryGetValue(cc.b, out Vector3 db)) continue;
                    string sa = StSeenAt(eye + da * D[cc.a]), sb = StSeenAt(eye + db * D[cc.b]);
                    if (sa == null || sa != sb) continue;
                    seams++;
                    if (s_StSeams) worst.Add((D[cc.c] - Mathf.Max(D[cc.a], D[cc.b]), "a seam in " + sa + ", " + ((D[cc.c] - Mathf.Max(D[cc.a], D[cc.b])) * 1000f).ToString("0") + " mm deep", cc.c));
                }
            }
            int bad = open + thrLining + thrStatic + thrWorld + (s_StSeams ? seams : 0);
            int limit = Mathf.Max(3, Mathf.CeilToInt(StLimitShare * samples));
            worst.Sort((p, q) => q.gap.CompareTo(p.gap));
            var sb2 = new System.Text.StringBuilder();
            for (int k = 0; k < worst.Count && k < 3; k++)
            {
                int c = worst[k].cell;
                string seen = "";
                if (!float.IsInfinity(D[c]) && worst[k].what.IndexOf("seam", StringComparison.Ordinal) < 0)
                {
                    int i = Array.IndexOf(_stCell, c, 0, n);
                    if (i >= 0) seen = "; behind it " + (StSeenAt(eye + _stDir[i] * D[c]) ?? "nothing on the paper surface or in the world (a plain mesh or an instrument)");
                }
                sb2.Append(sb2.Length > 0 ? " | " : "").Append("at ").Append(((c % G + 0.5f) * 100f / G).ToString("0")).Append(" % across, ").Append(((1f - (c / G + 0.5f) / G) * 100f).ToString("0")).Append(" % down: ").Append(worst[k].what).Append(seen);
            }
            sw.Stop();
            if (!liningOk && !_stLiningNoted) { _stLiningNoted = true; Debug.Log("[Surgeo] see-through check: the lining's side is " + liningNote + "; outside_cavity is not tested while it is (lining=unknown on the lines)."); }
            Debug.Log("[Surgeo] SELFCHECK see_through step='" + req.Step + "' samples=" + samples + " open=" + open + " outside_cavity=" + thrLining + " outside_cavity_on_world=" + thrLiningWorld + " lining=" + (liningOk ? "known" : "unknown") + " through_static=" + thrStatic + " through_world=" + thrWorld +
                      " seams=" + seams + " cracks=" + cracks + " bad=" + bad + " limit=" + limit + " bad_share=" + (100f * bad / samples).ToString("0.00") + "%" +
                      " unread=" + unread + " moving=" + (moved ? 1 : 0) + " positions_age_steps=" + (_posVersion > 0 ? (_step - _posStep).ToString() : "none") + " cost_ms=" + sw.ElapsedMilliseconds +
                      (sb2.Length > 0 ? " worst='" + sb2.ToString().Replace("'", "") + "'" : "") + " " + (bad < limit ? "PASS" : "FAIL"));
        }

        /// <summary>The nearest drawn world particle's distance along each cell's ray (its centre less the particle's radius), from the last
        /// positions read back; null when none. tol: how far past it a sample must be seen to count as through it.</summary>
        float[] StWorldFront(Camera cam, Vector3 eye, int G, out int[] organOf, out float tol)
        {
            organOf = null; tol = StTolWorldMin;
            if (_posVersion <= 0 || _coarse == null) return null;
            Vector3[] x = _posX[_posVersion & 1]; int[] og = _posOrgan[_posVersion & 1];
            if (x == null || og == null) return null;
            tol = Mathf.Max(StTolWorldMin, 2f * _coarse.H);
            var drawn = new bool[_organs.Count];
            for (int oi = 0; oi < _organs.Count; oi++)
            {
                Organ o = _organs[oi];
                bool shown = o.Renderer == null || (o.Renderer.enabled && o.Renderer.gameObject.activeInHierarchy);
                drawn[oi] = !o.Lining && shown && (_ls.ContainsKey(o) || (o.Draw != null && o.Draw.activeInHierarchy));
            }
            var front = new float[G * G]; organOf = new int[G * G];
            for (int c = 0; c < front.Length; c++) { front[c] = float.PositiveInfinity; organOf[c] = -1; }
            // the camera as it was at the request (the depth was read with it): Unity's view space looks down -z
            Matrix4x4 vpm = cam.projectionMatrix * (Matrix4x4.Scale(new Vector3(1f, 1f, -1f)) * Matrix4x4.TRS(eye, _stRot, Vector3.one).inverse);
            float tanY = Mathf.Tan(0.5f * cam.fieldOfView * Mathf.Deg2Rad), tanX = tanY * cam.aspect;
            int n = Mathf.Min(_nodes, Mathf.Min(x.Length, og.Length));
            for (int a = 0; a < n; a++)
            {
                int oi = og[a];
                if (oi < 0 || oi >= drawn.Length || !drawn[oi]) continue;
                Vector3 p = x[a];
                Vector4 cl = vpm * new Vector4(p.x, p.y, p.z, 1f);
                if (cl.w <= 0.003f || cl.w > StRange) continue;
                float u = 0.5f + 0.5f * cl.x / cl.w, v = 0.5f + 0.5f * cl.y / cl.w;
                float pr = (_info[a] & FineBit) != 0 && _fine != null ? 0.5f * _fine.H : _radius;
                float ru = pr / (cl.w * 2f * tanX), rv = pr / (cl.w * 2f * tanY);      // the particle's radius in viewport units
                if (u + ru < 0f || u - ru > 1f || v + rv < 0f || v - rv > 1f) continue;
                float t = (p - eye).magnitude - pr;
                int i0 = Mathf.Max(0, Mathf.FloorToInt((u - ru) * G - 0.5f) + 1), i1 = Mathf.Min(G - 1, Mathf.FloorToInt((u + ru) * G - 0.5f));
                int j0 = Mathf.Max(0, Mathf.FloorToInt((v - rv) * G - 0.5f) + 1), j1 = Mathf.Min(G - 1, Mathf.FloorToInt((v + rv) * G - 0.5f));
                if (i1 < i0 || j1 < j0)
                {
                    // smaller than a cell: the cell its centre falls in
                    i0 = i1 = Mathf.Clamp((int)(u * G), 0, G - 1); j0 = j1 = Mathf.Clamp((int)(v * G), 0, G - 1);
                }
                for (int j = j0; j <= j1; j++)
                    for (int i = i0; i <= i1; i++)
                    {
                        int c = i + G * j;
                        if (t < front[c]) { front[c] = t; organOf[c] = oi; }
                    }
            }
            return front;
        }

        /// <summary>The cell and its four neighbours are covered by particles within 4 mm of each other: the inside of a surface, not its silhouette.</summary>
        static bool StFrontInside(float[] f, int G, int c)
        {
            float d = f[c];
            if (float.IsInfinity(d)) return false;
            int i = c % G, j = c / G;
            if (i == 0 || j == 0 || i == G - 1 || j == G - 1) return false;
            foreach (int k in new[] { c - 1, c + 1, c - G, c + G })
                if (float.IsInfinity(f[k]) || Mathf.Abs(f[k] - d) > 0.004f) return false;
            return true;
        }

        /// <summary>What is at a point the scope shows: a static organ whose drawn surface is within 2 mm, else the world organ of the nearest
        /// particle within 4 mm (the last positions read back); null when neither.</summary>
        string StSeenAt(Vector3 p)
        {
            if (StaticSplatRenderer.StaticDepthOrgans > 0 && StaticSplatRenderer.StaticDepthAt(p, out string so) > -0.002f && so != null) return "static " + CleanName(so);
            if (_posVersion <= 0) return null;
            Vector3[] x = _posX[_posVersion & 1]; int[] og = _posOrgan[_posVersion & 1];
            if (x == null || og == null) return null;
            int n = Mathf.Min(_nodes, Mathf.Min(x.Length, og.Length)), best = -1;
            float bd = 0.004f * 0.004f;
            for (int a = 0; a < n; a++)
            {
                if (og[a] < 0) continue;
                Vector3 q = x[a];
                float dx = q.x - p.x; if (dx * dx >= bd) continue;
                float dy = q.y - p.y; if (dy * dy >= bd) continue;
                float dz = q.z - p.z, d2 = dx * dx + dy * dy + dz * dz;
                if (d2 < bd) { bd = d2; best = og[a]; }
            }
            return best >= 0 ? "world " + CleanName(OrganName(best)) : null;
        }
    }
}
