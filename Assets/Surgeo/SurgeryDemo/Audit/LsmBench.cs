using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.Text;
using Surgeo.Core;
using Surgeo.Core.Deformable;
using Surgeo.Runtime;
using Unity.Mathematics;
using UnityEngine;

namespace Surgeo.Demo
{
    /// <summary>
    /// The solver bench (-surgeo-lsm-bench [part of a body's name], default "gall"): the same four numbers for one body
    /// whichever solver steps it (XPBD, or lattice shape matching with -surgeo-lsm), per lap step:
    ///   physics: the body's job chain, Begin to the last job done (LsmSolverBackend.LastChainMs, BurstSolverBackend.LastChainMs);
    ///   contact penetration: each surface particle's depth in the organ field and in the lining field past its as built
    ///     depth (the depth the solver allows, StaticFieldBinding.Base), most and mean of the frame's most, particle
    ///     frames over 1 mm;
    ///   strain: each distance constraint of the body's own mesh, length over rest length less one (most stretch, the
    ///     frame's 99th percentile, most compression), every third frame;
    ///   frame: wall time from one LateUpdate to the next (median, p95, over 33.3 ms);
    ///   with -surgeo-lsm-gpu: the GPU kernels' time, the main thread's Begin, the wait for the read back in Finish.
    /// Logs "[Surgeo] Solver bench step ..." at each step's end and "Solver bench total" at the end.
    /// </summary>
    [DefaultExecutionOrder(31900)]
    public sealed class LsmBench : MonoBehaviour
    {
        string _match = "gall";
        SoftBodyObject _body;
        readonly Stopwatch _frame = new Stopwatch();
        readonly Dictionary<int, Tally> _steps = new Dictionary<int, Tally>();
        readonly Tally _total = new Tally { Name = "all" };
        int _lastStep = int.MinValue;
        float[] _stretch = new float[0];
        int _frames;
        readonly FrameTiming[] _timing = new FrameTiming[1];

        sealed class Tally
        {
            public string Name = "";
            public readonly List<float> Chain = new List<float>(1024), BodyMs = new List<float>(1024), FrameMs = new List<float>(1024), P99 = new List<float>(512);
            public readonly List<float> GpuFrame = new List<float>(1024), Lag = new List<float>(1024), Wait = new List<float>(1024), BeginMs = new List<float>(1024);
            public int Ready;
            public float PenOrgan, PenLining, Stretch, Compress = 0f;
            public double PenOrganSum, PenLiningSum; public int PenFrames;
            public long OrganOver1, LiningOver1;
            public void Add(Tally t)
            {
                Chain.AddRange(t.Chain); BodyMs.AddRange(t.BodyMs); FrameMs.AddRange(t.FrameMs); P99.AddRange(t.P99);
                GpuFrame.AddRange(t.GpuFrame); Lag.AddRange(t.Lag); Wait.AddRange(t.Wait); BeginMs.AddRange(t.BeginMs); Ready += t.Ready;
                PenOrgan = Math.Max(PenOrgan, t.PenOrgan); PenLining = Math.Max(PenLining, t.PenLining);
                Stretch = Math.Max(Stretch, t.Stretch); Compress = Math.Min(Compress, t.Compress);
                PenOrganSum += t.PenOrganSum; PenLiningSum += t.PenLiningSum; PenFrames += t.PenFrames;
                OrganOver1 += t.OrganOver1; LiningOver1 += t.LiningOver1;
            }
        }

        [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.AfterSceneLoad)]
        static void Boot()
        {
            if (!SurgeoCommandLine.Has("-surgeo-lsm-bench")) return;
            var go = new GameObject("Solver bench");
            DontDestroyOnLoad(go);
            var b = go.AddComponent<LsmBench>();
            string v = SurgeoCommandLine.Value("-surgeo-lsm-bench");
            if (!string.IsNullOrEmpty(v) && !v.StartsWith("-")) b._match = v;
            BurstSolverBackend.BenchStamps = true;
            UnityEngine.Debug.Log("[Surgeo] Solver bench: on, body \"" + b._match + "\"" + (string.IsNullOrEmpty(LsmSolverBackend.Bodies) ? ", XPBD" : ", lattice shape matching for \"" + LsmSolverBackend.Bodies + "\"") + ".");
        }

        void LateUpdate()
        {
            float frameMs = _frame.IsRunning ? (float)_frame.Elapsed.TotalMilliseconds : -1f;
            _frame.Restart();
            if (_body == null)
            {
                foreach (SoftBodyObject candidate in FindObjectsByType<SoftBodyObject>(FindObjectsSortMode.None))
                    if (candidate.name.ToLowerInvariant().Contains(_match) && candidate.State != null && candidate.State.ParticleCount > 0) { _body = candidate; break; }
                if (_body == null) return;
                UnityEngine.Debug.Log("[Surgeo] Solver bench: body " + _body.name + ", " + _body.State.ParticleCount + " particles, backend " + _body.BackendName + ".");
            }
            (int index, string name, bool active, bool finished) phase = ClipAudit.Phase != null ? ClipAudit.Phase() : (0, "run", true, false);
            if (phase.index != _lastStep)
            {
                if (_lastStep != int.MinValue && _steps.TryGetValue(_lastStep, out Tally done)) Log("step " + _lastStep, done);
                _lastStep = phase.index;
            }
            if (!_steps.TryGetValue(phase.index, out Tally t)) _steps[phase.index] = t = new Tally { Name = phase.name };
            if (frameMs > 0f) t.FrameMs.Add(frameMs);

            ISoftBodySolverBackend solver = _body.Solver;
            double chain = solver is LsmSolverBackend lsm ? lsm.LastChainMs : solver is BurstSolverBackend burst ? burst.LastChainMs : -1;
            if (chain >= 0) t.Chain.Add((float)chain);
            if (FrameTimingManager.GetLatestTimings(1, _timing) > 0 && _timing[0].gpuFrameTime > 0) t.GpuFrame.Add((float)_timing[0].gpuFrameTime);
            if (solver is LsmSolverBackend gpu && gpu.UsesGpu)
            {
                t.BeginMs.Add((float)gpu.LastBeginMs); t.Wait.Add((float)gpu.LastWaitMs);
                t.Lag.Add(gpu.LastLag);
                if (gpu.LastReady) t.Ready++;
            }
            t.BodyMs.Add(_body.LastStepMilliseconds);

            SoftBodyState s = _body.State;
            if (s == null) return;
            Matrix4x4 m = _body.SimToWorld;
            float organ = Depth(_body.StaticField, s, m, out long o1), lining = Depth(_body.StaticLiningField, s, m, out long l1);
            t.PenOrgan = Math.Max(t.PenOrgan, organ); t.PenLining = Math.Max(t.PenLining, lining);
            t.PenOrganSum += organ; t.PenLiningSum += lining; t.PenFrames++;
            t.OrganOver1 += o1; t.LiningOver1 += l1;

            if (_frames++ % 3 == 0)
            {
                int nd = s.Distance.Count;
                if (_stretch.Length < nd) _stretch = new float[nd + nd / 4];
                int c = 0;
                float most = 0f, least = 0f;
                for (int i = 0; i < nd; i++)
                {
                    DistanceConstraintData d = s.Distance.Items[i];
                    if (d.RestLength <= 1e-9f || d.A >= s.ParticleCount || d.B >= s.ParticleCount) continue;
                    Vec3 a = s.Positions[d.A], b = s.Positions[d.B];
                    float e = Mathf.Sqrt((a.x - b.x) * (a.x - b.x) + (a.y - b.y) * (a.y - b.y) + (a.z - b.z) * (a.z - b.z)) / d.RestLength - 1f;
                    _stretch[c++] = e;
                    if (e > most) most = e;
                    if (e < least) least = e;
                }
                if (c > 0)
                {
                    Array.Sort(_stretch, 0, c);
                    t.P99.Add(_stretch[Math.Min(c - 1, (int)(c * 0.99f))]);
                    t.Stretch = Math.Max(t.Stretch, most); t.Compress = Math.Min(t.Compress, least);
                }
            }
        }

        /// <summary>The deepest surface particle past its as built depth in the field (m, world), and how many past 1 mm.</summary>
        static float Depth(StaticFieldBinding f, SoftBodyState s, Matrix4x4 simToWorld, out long over1)
        {
            over1 = 0;
            if (f == null || !f.Active) return 0f;
            float most = 0f;
            int n = Math.Min(s.ParticleCount, f.Count);
            for (int p = 0; p < n; p++)
            {
                if ((s.Flags[p] & ParticleFlags.Surface) == 0) continue;
                Vec3 x = s.Positions[p];
                Vector3 w = simToWorld.MultiplyPoint3x4(new Vector3(x.x, x.y, x.z));
                if (!StaticDistanceField.Sample(f.Field.Dist, f.Field.Origin, f.Field.Dims, f.Field.Cell, new float3(w.x, w.y, w.z), out float d)) continue;
                float past = -d - f.Base[p];
                if (past <= 0f) continue;
                if (past > most) most = past;
                if (past > 0.001f) over1++;
            }
            return most;
        }

        static string F(double v) => v.ToString("0.00", CultureInfo.InvariantCulture);
        static float Pct(List<float> l, float q) { if (l.Count == 0) return 0f; var s = new List<float>(l); s.Sort(); return s[Math.Min(s.Count - 1, (int)(s.Count * q))]; }

        void Log(string what, Tally t)
        {
            int over33 = 0; foreach (float f in t.FrameMs) if (f > 33.34f) over33++;
            var sb = new StringBuilder("[Surgeo] Solver bench " + what + " " + t.Name + ": " + (_body != null ? _body.name + ", " + _body.BackendName : "no body"));
            if (_body != null && _body.Solver is LsmSolverBackend lsm) sb.Append(" (" + lsm.NodeCount + " nodes, " + lsm.RegionCount + " regions, spacing " + F(lsm.Spacing * _body.SimToWorldScale * 1000f) + " mm)");
            else if (_body != null && _body.State != null) sb.Append(" (" + _body.State.ParticleCount + " particles)");
            sb.Append("; ").Append(t.FrameMs.Count).Append(" frames");
            sb.Append("; physics chain median ").Append(F(Pct(t.Chain, 0.5f))).Append(" ms, p95 ").Append(F(Pct(t.Chain, 0.95f))).Append(" ms; body step median ").Append(F(Pct(t.BodyMs, 0.5f))).Append(" ms");
            if (t.Wait.Count > 0)
                sb.Append("; GPU state lag median ").Append(F(Pct(t.Lag, 0.5f))).Append(" steps, p95 ").Append(F(Pct(t.Lag, 0.95f))).Append("; main thread Begin median ").Append(F(Pct(t.BeginMs, 0.5f)))
                  .Append(" ms, read back wait median ").Append(F(Pct(t.Wait, 0.5f))).Append(" ms, p95 ").Append(F(Pct(t.Wait, 0.95f))).Append(" ms, in before Finish ").Append(t.Ready).Append(" of ").Append(t.Wait.Count);
            sb.Append("; penetration past as built, organs most ").Append(F(t.PenOrgan * 1000f)).Append(" mm, mean frame most ").Append(F(t.PenFrames > 0 ? t.PenOrganSum / t.PenFrames * 1000.0 : 0)).Append(" mm, particle frames over 1 mm ").Append(t.OrganOver1);
            sb.Append("; lining most ").Append(F(t.PenLining * 1000f)).Append(" mm, mean frame most ").Append(F(t.PenFrames > 0 ? t.PenLiningSum / t.PenFrames * 1000.0 : 0)).Append(" mm, over 1 mm ").Append(t.LiningOver1);
            sb.Append("; strain most stretch ").Append(F(t.Stretch * 100f)).Append(" %, median frame p99 ").Append(F(Pct(t.P99, 0.5f) * 100f)).Append(" %, worst frame p99 ").Append(F(Pct(t.P99, 1f) * 100f)).Append(" %, most compression ").Append(F(t.Compress * 100f)).Append(" %");
            sb.Append("; GPU frame time median ").Append(F(Pct(t.GpuFrame, 0.5f))).Append(" ms, p95 ").Append(F(Pct(t.GpuFrame, 0.95f))).Append(" ms");
            sb.Append("; frame median ").Append(F(Pct(t.FrameMs, 0.5f))).Append(" ms, p95 ").Append(F(Pct(t.FrameMs, 0.95f))).Append(" ms, over 33.3 ms ").Append(over33).Append('.');
            UnityEngine.Debug.Log(sb.ToString());
        }

        void OnApplicationQuit()
        {
            if (_lastStep != int.MinValue && _steps.TryGetValue(_lastStep, out Tally last)) Log("step " + _lastStep, last);
            foreach (var kv in _steps) _total.Add(kv.Value);
            Log("total", _total);
        }
    }
}
