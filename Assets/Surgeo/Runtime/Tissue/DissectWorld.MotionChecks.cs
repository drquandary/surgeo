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
    //   (g) static: world particles inside a static organ on the paper surface (its depth grid, StaticSplatRenderer.Depth.cs): per organ the
    //       particles deeper than 1 mm and the worst depth. FAIL when any. One particle in four a sample (rotating), not all.
    //   (h) organs: world organs inside each other, counted on the GPU in the collision pass (DissectWorld.compute Visit, _PairOn): the pairs of
    //       particles of two different organs closer than half a spacing (depth over 1 radius), per organ pair, with the worst depth, read back
    //       asynchronously every 10 steps. Organ ids over 127 are folded into 127. FAIL when a pair has over PairLimit such pairs of particles
    //       (contact noise of a few is normal; the limit is our own choice).
    public sealed partial class DissectWorld
    {
        const int PairN = 128, PairLimit = 25;
        ComputeBuffer _gPairs;
        uint[] _zeroPairs;
        AsyncGPUReadbackRequest _pairRead; bool _pairReading;

        // per step, since the last report
        float _mcLensWorst = float.MaxValue; string _mcLensOrgan; int _mcLensSamples, _mcLensUnder;
        readonly Dictionary<string, (int particles, float worst, int samples)> _mcStatic = new Dictionary<string, (int, float, int)>();
        readonly Dictionary<(int, int), (int count, float worst, int samples)> _mcPairs = new Dictionary<(int, int), (int, float, int)>();
        int _mcStaticSamples, _mcPairSamples, _mcPhase;
        Endoscope _mcScope;

        void MotionChecksCreate()
        {
            if (!SelfCheck) return;
            _gPairs = new ComputeBuffer(2 * PairN * PairN, 4);
            _zeroPairs = new uint[2 * PairN * PairN];
            _gPairs.SetData(_zeroPairs);
        }

        /// <summary>Called as a step is recorded: the pair counts cleared for this step, the read back asked every 10th.</summary>
        void PairsClear(CommandBuffer cmd, ComputeShader cs)
        {
            cmd.SetComputeIntParam(cs, "_PairOn", _gPairs != null ? 1 : 0);
            if (_gPairs == null) return;
            cmd.SetBufferData(_gPairs, _zeroPairs);
            cmd.SetComputeBufferParam(cs, _kCollide, "_Pairs", _gPairs);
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
                    _mcPairSamples++;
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
                _pairRead = AsyncGPUReadback.Request(_gPairs); _pairReading = true;
            }
        }

        /// <summary>With the new positions (SelfCheckTick): the lens, and the particles in static organs.</summary>
        void MotionChecksSample(Vector3[] x, int[] og)
        {
            // (f) the lens
            if (_mcScope == null) _mcScope = UnityEngine.Object.FindFirstObjectByType<Endoscope>();
            if (_mcScope != null && _mcScope.InScope && _mcScope.Tip != null)
            {
                Vector3 lens = _mcScope.Tip.position;
                float c = ClearanceAt(lens, out string organ);
                _mcLensSamples++;
                if (c < 0.002f) _mcLensUnder++;
                if (c < _mcLensWorst) { _mcLensWorst = c; _mcLensOrgan = organ; }
            }
            // (g) particles in static organs, one in four, a different quarter each time
            if (StaticSolid.Active)
            {
                // the solid field when there is one (no organ name in it): static_overlap source=solid_field
                _mcStaticSamples++;
                int n = 0; float worstD = 0f;
                for (int a = _mcPhase & 3; a < _nodes; a += 4)
                {
                    if (og[a] < 0) continue;
                    if (StaticSolid.Distance(x[a], out _, out float sd) && sd < -0.001f) { n++; worstD = Mathf.Max(worstD, -sd); }
                }
                _mcPhase++;
                if (n > 0) { _mcStatic.TryGetValue("(solid field)", out var was); _mcStatic["(solid field)"] = (Mathf.Max(was.particles, n * 4), Mathf.Max(was.worst, worstD), was.samples + 1); }
            }
            else if (StaticSplatRenderer.StaticDepthOrgans > 0)
            {
                _mcStaticSamples++;
                var counts = new Dictionary<string, (int n, float worst)>();
                for (int a = _mcPhase & 3; a < _nodes; a += 4)
                {
                    if (og[a] < 0) continue;
                    float depth = StaticSplatRenderer.StaticDepthAt(x[a], out string so);
                    if (so == null || depth <= 0.001f) continue;
                    counts.TryGetValue(so, out var cw);
                    counts[so] = (cw.n + 1, Mathf.Max(cw.worst, depth));
                }
                _mcPhase++;
                foreach (var kv in counts)
                {
                    _mcStatic.TryGetValue(kv.Key, out var was);
                    _mcStatic[kv.Key] = (Mathf.Max(was.particles, kv.Value.n * 4), Mathf.Max(was.worst, kv.Value.worst), was.samples + 1);
                }
            }
        }

        void MotionChecksReport(string head, string step)
        {
            // (f)
            if (_mcLensSamples > 0)
                Debug.Log(head + "lens step='" + step + "' worst_mm=" + (_mcLensWorst * 1000f).ToString("0.0") + " organ='" + (_mcLensOrgan ?? "none") + "' samples_under_2mm=" + _mcLensUnder + " of " + _mcLensSamples +
                          " (one sample each " + SelfCheckEvery + " steps) " + (_mcLensWorst >= 0.002f ? "PASS" : "FAIL"));
            else Debug.Log(head + "lens step='" + step + "' no sample (the scope was not in view) INFO");
            _mcLensWorst = float.MaxValue; _mcLensOrgan = null; _mcLensSamples = 0; _mcLensUnder = 0;
            // (g)
            if (StaticSolid.Active || StaticSplatRenderer.StaticDepthOrgans > 0)
            {
                string src = StaticSolid.Active ? "solid_field" : "depth_grids";      // (the solid field's own projection count is the line \"static-solid\" in the world's log)
                if (_mcStatic.Count == 0) Debug.Log(head + "static_overlap step='" + step + "' source=" + src + " particles_over=0 of " + _mcStaticSamples + " samples PASS");
                foreach (var kv in _mcStatic)
                    Debug.Log(head + "static_overlap step='" + step + "' source=" + src + " organ='" + kv.Key + "' worst_depth_mm=" + (kv.Value.worst * 1000f).ToString("0.00") + " particles_over_1mm=" + kv.Value.particles + " samples_over=" + kv.Value.samples + " of " + _mcStaticSamples + " FAIL");
            }
            else Debug.Log(head + "static_overlap step='" + step + "' no static organ kept a depth grid INFO");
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
