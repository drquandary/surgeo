using System;
using System.Collections.Generic;
using Unity.Collections;
using UnityEngine;
using UnityEngine.Rendering;
using Debug = UnityEngine.Debug;

namespace Surgeo.Runtime
{
    // Checks over the whole run, sampled every 10 steps (-surgeo-selfcheck 1; -surgeo-selfcheck-every N), reported per step:
    //   (f) lens: the scope lens's clearance from tissue (ClearanceAt plus the director's static field): FAIL under 2 mm or inside.
    //   (g) static: world particles more than 1 mm deeper inside a static organ than the clearance they had when first seen (the baseline of
    //       -surgeo-static-solid), per world organ: the count and the worst depth, on the GPU after the projection. FAIL when any.
    //   (h) organs: world organs inside each other, counted on the GPU in the collision pass (DissectWorld.compute Visit, _PairOn): the pairs of
    //       particles of two different organs closer than half a spacing (depth over 1 radius), per organ pair, with the worst depth, read back
    //       asynchronously every 10 steps. Organ ids over 127 are folded into 127. FAIL when a pair has over PairLimit such pairs of particles
    //       (contact noise of a few is normal; the limit is our own choice).
    public sealed partial class DissectWorld
    {
        // _Pairs: [0, N*N) counts of particle pairs of two organs closer than half a spacing, [N*N, 2*N*N) their worst depths (um) (h);
        // then, per organ of the particle, the count (g) and the worst depth (um) (g) of particles deeper in a static organ than their baseline
        const int PairN = 128, PairLimit = 25, PairWords = 2 * PairN * PairN + 2 * PairN;
        ComputeBuffer _gPairs, _gPairsDummy;      // the dummy: the kernels that name _Pairs need a buffer bound also without the self-check
        uint[] _zeroPairs;
        AsyncGPUReadbackRequest _pairRead; bool _pairReading;
        // -surgeo-record-meta 1 (with -surgeo-selfcheck): every sample also logged on its own ("MC sample", "MC lens") with the world's step it
        // was taken at, so Tools/Regress/flag.py can tell which organs were inside each other at a moment of the video, not only per step
        static readonly bool s_RecMeta = Arg("-surgeo-record-meta", 0f) > 0.5f;
        int _pairReadStep;

        // per step, since the last report
        float _mcLensWorst = float.MaxValue; string _mcLensOrgan; int _mcLensSamples, _mcLensUnder;
        int _mcLensSaturated;
        List<Trocar> _mcTrocars;
        readonly List<float> _mcLensAll = new List<float>();      // every sample of the step: the distribution (min, median) the lens check logs
        readonly Dictionary<string, (int particles, float worst, int samples)> _mcStatic = new Dictionary<string, (int, float, int)>();
        readonly Dictionary<(int, int), (int count, float worst, int samples)> _mcPairs = new Dictionary<(int, int), (int, float, int)>();
        int _mcStaticSamples, _mcPairSamples, _mcPhase;
        Endoscope _mcScope;

        void MotionChecksCreate()
        {
            if (!SelfCheck) return;
            _gPairs = new ComputeBuffer(PairWords, 4);
            _zeroPairs = new uint[PairWords];
            _gPairs.SetData(_zeroPairs);
        }

        /// <summary>Called as a step is recorded: the pair counts cleared for this step, the read back asked every 10th.</summary>
        void PairsClear(CommandBuffer cmd, ComputeShader cs)
        {
            cmd.SetComputeIntParam(cs, "_PairOn", _gPairs != null ? 1 : 0);
            if (_gPairs == null)
            {
                // without the self-check: a one word buffer, so that Collide and NodeShapes are not skipped for an unset resource
                if (_gPairsDummy == null) _gPairsDummy = new ComputeBuffer(1, 4);
                cmd.SetComputeBufferParam(cs, _kCollide, "_Pairs", _gPairsDummy);
                cmd.SetComputeBufferParam(cs, _kShapes, "_Pairs", _gPairsDummy);
                return;
            }
            cmd.SetBufferData(_gPairs, _zeroPairs);
            cmd.SetComputeBufferParam(cs, _kCollide, "_Pairs", _gPairs);
            cmd.SetComputeBufferParam(cs, _kShapes, "_Pairs", _gPairs);
        }

        /// <summary>After the step's commands: asks for the pair counts of this step every 10th step, and takes a finished one.</summary>
        void PairsReadback()
        {
            if (_gPairs == null) return;
            if (_pairReading && _pairRead.done)
            {
                _pairReading = false;
                if (!_pairRead.hasError)
                {
                    NativeArray<uint> d = _pairRead.GetData<uint>();
                    _mcPairSamples++; _mcStaticSamples++;
                    if (s_RecMeta) LogSample(d);
                    for (int o = 0; o < PairN; o++)
                    {
                        uint cnt = d[2 * PairN * PairN + o];
                        if (cnt == 0) continue;
                        string on = OrganName(o) ?? ("organ " + o);
                        float wd = d[2 * PairN * PairN + PairN + o] * 1e-6f;
                        _mcStatic.TryGetValue(on, out var ws);
                        _mcStatic[on] = (Mathf.Max(ws.particles, (int)cnt), Mathf.Max(ws.worst, wd), ws.samples + 1);
                    }
                    for (int a = 0; a < PairN; a++) for (int b = a + 1; b < PairN; b++)
                    {
                        uint n = d[a * PairN + b];
                        if (n == 0) continue;
                        float worst = d[PairN * PairN + a * PairN + b] * 1e-6f;
                        _mcPairs.TryGetValue((a, b), out var was);
                        _mcPairs[(a, b)] = (Mathf.Max(was.count, (int)n), Mathf.Max(was.worst, worst), was.samples + 1);
                    }
                }
            }
            if (!_pairReading && _step % SelfCheckEvery == 0)
            {
                _pairRead = AsyncGPUReadback.Request(_gPairs); _pairReading = true; _pairReadStep = _step;
            }
        }

        /// <summary>-surgeo-record-meta: one sample's organ pairs inside each other (the 6 with the most particle pairs) and the world organs
        /// deeper in static organs than their baseline, on one log line with the step the sample was asked at.</summary>
        void LogSample(NativeArray<uint> d)
        {
            var top = new List<(int a, int b, uint n, float mm)>();
            for (int a = 0; a < PairN; a++) for (int b = a + 1; b < PairN; b++)
            {
                uint n = d[a * PairN + b];
                if (n > 0) top.Add((a, b, n, d[PairN * PairN + a * PairN + b] * 1e-3f));
            }
            top.Sort((p, q) => q.n.CompareTo(p.n));
            var sb = new System.Text.StringBuilder("[Surgeo] MC sample world_step=").Append(_pairReadStep).Append(" pairs=");
            for (int i = 0; i < top.Count && i < 6; i++)
                sb.Append(i > 0 ? "; " : "").Append(OrganName(top[i].a) ?? ("organ " + top[i].a)).Append(" | ").Append(OrganName(top[i].b) ?? ("organ " + top[i].b))
                  .Append(" n=").Append(top[i].n).Append(" mm=").Append(top[i].mm.ToString("0.00"));
            if (top.Count == 0) sb.Append("none");
            sb.Append(" static=");
            int ns = 0;
            for (int o = 0; o < PairN; o++)
            {
                uint cnt = d[2 * PairN * PairN + o];
                if (cnt == 0) continue;
                sb.Append(ns++ > 0 ? "; " : "").Append(OrganName(o) ?? ("organ " + o)).Append(" n=").Append(cnt).Append(" mm=").Append((d[2 * PairN * PairN + PairN + o] * 1e-3f).ToString("0.00"));
            }
            if (ns == 0) sb.Append("none");
            Debug.Log(sb.ToString());
        }

        /// <summary>With the new positions (SelfCheckTick): the lens, and the particles in static organs.</summary>
        void MotionChecksSample(Vector3[] x, int[] og)
        {
            // (f) the lens
            if (_mcScope == null) _mcScope = UnityEngine.Object.FindFirstObjectByType<Endoscope>();
            if (_mcScope != null && _mcScope.InScope && _mcScope.Tip != null)
            {
                Vector3 lens = _mcScope.Tip.position;
                bool inCannula = s_LensCannula && LensInCannula(lens);
                float c = ClearanceAt(lens, out string organ, TractExclusion(lens), inCannula);
                if (s_LensCannula && c < 0.002f) Debug.Log("[Surgeo] SELFCHECK lens sample: world_step=" + _step + " mm=" + (c * 1000f).ToString("0.0") + " organ='" + (organ ?? "none") + "' in_cannula=" + (inCannula ? 1 : 0) + " INFO");
                _mcLensSamples++; _mcLensAll.Add(c);
                if (c >= ClearanceCap - 1e-4f) _mcLensSaturated++;
                if (c < 0.002f) _mcLensUnder++;
                if (c < _mcLensWorst) { _mcLensWorst = c; _mcLensOrgan = organ; }
                if (s_RecMeta) Debug.Log("[Surgeo] MC lens world_step=" + _step + " mm=" + (c * 1000f).ToString("0.0") + " organ='" + (organ ?? "none") + "'");
            }
        }

        /// <summary>
        /// The organs left out of the lens check while the lens sits in the tract of a port (within 10 mm of the cannula's axis, from its outer end to
        /// 10 mm past its inner end): those the cannula pierces (the wall's layers, the lining): the organs found within 3 mm of the axis. Null elsewhere.
        /// Decided by the geometry of the port, not by names.
        /// </summary>
        HashSet<string> TractExclusion(Vector3 lens)
        {
            if (_mcTrocars == null || Time.frameCount % 600 == 0) _mcTrocars = new List<Trocar>(UnityEngine.Object.FindObjectsByType<Trocar>(FindObjectsSortMode.None));
            foreach (Trocar t in _mcTrocars)
            {
                if (t == null || !t.isActiveAndEnabled) continue;
                Vector3 ax = t.transform.forward, outer = t.transform.position - ax * (t.PivotDepth + 0.005f), inner = t.transform.position + ax * (t.Inside + 0.01f);
                Vector3 seg = inner - outer; float sl = Mathf.Max(1e-8f, seg.sqrMagnitude);
                float u = Mathf.Clamp01(Vector3.Dot(lens - outer, seg) / sl);
                if ((lens - (outer + seg * u)).magnitude > 0.010f) continue;
                var set = new HashSet<string>();
                for (float d = 0f; d <= 1.0001f; d += 0.05f)
                {
                    ClearanceAt(Vector3.Lerp(outer, inner, d), out string o, null);
                    if (o != null && ClearanceAt(Vector3.Lerp(outer, inner, d), out _, null) < 0.003f) set.Add(o);
                }
                return set;
            }
            return null;
        }

        // ---- -surgeo-selfcheck-lens-cannula 1 (default 0): while the lens is inside a port's cannula (between the cannula's outer end and
        // its inner tip as now inserted, within the cannula's radius plus 2 mm of its axis) the static anatomy's own field (ExtraClearance,
        // the wall and lining the cannula goes through) is left out of the lens check: the cannula holds the lens off it. The tract
        // exclusion above leaves out the organs the cannula pierces by name, but that field has no organ name and was never left out:
        // runs F1-F3, G1-G3 and the sheet runs (12-02) all failed (f) on one sample, 0.0 mm from 'static anatomy', at 'Laparoscope in',
        // and passed every other step. Past the cannula's tip everything is checked as before. Decided by the port's geometry, not names.
        static readonly bool s_LensCannula = SurgeoCommandLine.RawValue("-surgeo-selfcheck-lens-cannula") == "1";
        bool LensInCannula(Vector3 lens)
        {
            if (_mcTrocars == null || Time.frameCount % 600 == 0) _mcTrocars = new List<Trocar>(UnityEngine.Object.FindObjectsByType<Trocar>(FindObjectsSortMode.None));
            foreach (Trocar t in _mcTrocars)
            {
                if (t == null || !t.isActiveAndEnabled) continue;
                Vector3 f = t.transform.forward, v = lens - t.transform.position;
                float along = Vector3.Dot(v, f), tip = t.Inside - (1f - t.Insertion) * t.Travel;
                if (along < -(t.PivotDepth + 0.005f) || along > tip) continue;
                if ((v - along * f).magnitude <= 0.5f * t.Diameter + 0.002f) return true;
            }
            return false;
        }

        // ---- -surgeo-selfcheck-static-who 1 (default 0), information only: for each world organ (g) fails, which static organs its particles lie in
        // now (the latest readback; StaticSolid's field for the depth, the kept depth grids for the name), counted over particles more than 1 mm in,
        // with the deepest. (g) names only the world organ; runs F and G (12-02) failed it in every run, and the static-solid log shows the static
        // organs the tilt and the pushes move (the superior mesenteric vein re-placed 19 times, up to 8.8 mm at a time, during the tilt that starts
        // the failures). This tells which one each world organ is in, so the fix can be aimed. Includes overlap present at rest (no baseline here).
        static readonly bool s_ScStaticWho = SurgeoCommandLine.RawValue("-surgeo-selfcheck-static-who") == "1";
        void StaticOverlapWho(string head, string step)
        {
            Vector3[] x = _posVersion > 0 ? _posX[_posVersion & 1] : null; int[] og = _posVersion > 0 ? _posOrgan[_posVersion & 1] : null;
            if (x == null || og == null) return;
            var want = new Dictionary<int, Dictionary<string, (int n, float worst)>>();
            for (int o = 0; o < _organs.Count; o++) if (_mcStatic.ContainsKey(OrganName(o) ?? ("organ " + o))) want[o] = new Dictionary<string, (int, float)>();
            if (want.Count == 0) return;
            for (int a = 0; a < _nodes && a < x.Length; a++)
            {
                if (og[a] < 0 || !want.TryGetValue(og[a], out var tally)) continue;
                if (!StaticSolid.Distance(x[a], out _, out float sd) || sd > -0.001f) continue;
                float dep = StaticSplatRenderer.StaticDepthAt(x[a], out string so);
                string key = so ?? "a static organ with no kept depth grid";
                tally.TryGetValue(key, out var t);
                tally[key] = (t.n + 1, Mathf.Max(t.worst, Mathf.Max(-sd, dep)));
            }
            foreach (var kv in want)
            {
                var list = new List<KeyValuePair<string, (int n, float worst)>>(kv.Value);
                list.Sort((p, q) => q.Value.n.CompareTo(p.Value.n));
                var sb = new System.Text.StringBuilder();
                for (int i = 0; i < list.Count && i < 4; i++)
                    sb.Append(i > 0 ? "; " : "").Append(list[i].Key).Append(" n=").Append(list[i].Value.n).Append(" deepest_mm=").Append((list[i].Value.worst * 1000f).ToString("0.0"));
                Debug.Log(head + "static_overlap_who step='" + step + "' world_organ='" + (OrganName(kv.Key) ?? ("organ " + kv.Key)) + "' in=[" + (list.Count > 0 ? sb.ToString() : "none over 1 mm now") + "] INFO");
            }
        }

        static float Median(List<float> v)
        {
            if (v.Count == 0) return 0f;
            var c = new List<float>(v); c.Sort();
            return c[c.Count / 2];
        }

        void MotionChecksReport(string head, string step)
        {
            // (f)
            if (_mcLensSamples > 0)
                Debug.Log(head + "lens step='" + step + "' worst_mm=" + (_mcLensWorst * 1000f).ToString("0.0") + " median_mm=" + (Median(_mcLensAll) * 1000f).ToString("0.0") + (Median(_mcLensAll) >= ClearanceCap - 1e-4f ? " median_saturated=1" : "") + " samples_30mm_or_more=" + _mcLensSaturated + " samples_under_15mm=" + _mcLensAll.FindAll(v => v < 0.015f).Count + " share_under_15mm=" + (100f * _mcLensAll.FindAll(v => v < 0.015f).Count / Mathf.Max(1, _mcLensAll.Count)).ToString("0") + "% (info)" + " organ='" + (_mcLensOrgan ?? "none") + "' samples_under_2mm=" + _mcLensUnder + " of " + _mcLensSamples +
                          " (one sample each " + SelfCheckEvery + " steps) " + (_mcLensWorst >= 0.002f ? "PASS" : "FAIL"));
            else Debug.Log(head + "lens step='" + step + "' no sample (the scope was not in view) INFO");
            _mcLensWorst = float.MaxValue; _mcLensOrgan = null; _mcLensSamples = 0; _mcLensUnder = 0; _mcLensAll.Clear(); _mcLensSaturated = 0;
            // (g)
            // The particles of a world organ more than 1 mm deeper in a static organ than the clearance they had when first seen (the baseline of
            // -surgeo-static-solid, a CT mesh overlap at rest is not counted), measured on the GPU in the solid step after the projection (NodeShapes).
            // Not the solid step's own projected-particle count (Stats slot 11, the "static-solid" line of the world's log): this is what is left inside.
            if (s_Solid && StaticSolid.Active && _gPairs != null)
            {
                string src = "solid_baseline";
                if (_mcStatic.Count == 0) Debug.Log(head + "static_overlap step='" + step + "' source=" + src + " particles_over=0 of " + _mcStaticSamples + " samples PASS");
                foreach (var kv in _mcStatic)
                    Debug.Log(head + "static_overlap step='" + step + "' source=" + src + " world_organ='" + kv.Key + "' worst_depth_mm=" + (kv.Value.worst * 1000f).ToString("0.00") + " particles_over_1mm=" + kv.Value.particles + " samples_over=" + kv.Value.samples + " of " + _mcStaticSamples + " FAIL");
            }
            else Debug.Log(head + "static_overlap step='" + step + "' needs -surgeo-static-solid (its baseline: CT meshes overlap at rest) INFO");
            if (s_ScStaticWho && _mcStatic.Count > 0) StaticOverlapWho(head, step);
            _mcStatic.Clear(); _mcStaticSamples = 0;
            // (h)
            if (_gPairs != null)
            {
                int shown = 0;
                var list = new List<KeyValuePair<(int, int), (int count, float worst, int samples)>>(_mcPairs);
                list.Sort((p, q) => q.Value.count.CompareTo(p.Value.count));
                foreach (var kv in list)
                {
                    if (shown++ >= 8) break;
                    string na = OrganName(kv.Key.Item1) ?? ("organ " + kv.Key.Item1), nb = OrganName(kv.Key.Item2) ?? ("organ " + kv.Key.Item2);
                    Debug.Log(head + "organ_pair step='" + step + "' pair='" + na + " | " + nb + "' worst_pairs=" + kv.Value.count + " worst_depth_mm=" + (kv.Value.worst * 1000f).ToString("0.00") + " samples_over=" + kv.Value.samples + " of " + _mcPairSamples + " " + (kv.Value.count <= PairLimit ? "PASS" : "FAIL"));
                }
                if (list.Count == 0) Debug.Log(head + "organ_pair step='" + step + "' none closer than half a spacing, " + _mcPairSamples + " samples PASS");
                _mcPairs.Clear(); _mcPairSamples = 0;
            }
        }
    }
}
