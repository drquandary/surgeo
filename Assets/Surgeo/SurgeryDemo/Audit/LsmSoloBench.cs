using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Text;
using Surgeo.Core;
using Surgeo.Core.Deformable;
using Surgeo.Core.Geometry;
using Surgeo.Runtime;
using UnityEngine;

namespace Surgeo.Demo
{
    /// <summary>
    /// One organ alone, no surgery (-surgeo-lsm-solo PATH.obj): a closed surface mesh (OBJ in mm, BodyParts3D frame, z up;
    /// -surgeo-lsm-solo-scale, default 0.001) made a volume body by the build pipeline (surface and interior particles,
    /// -surgeo-lsm-solo-particles, default 6000) and stepped by one backend while the scene draws: XPBD (Burst), or lattice
    /// shape matching on the CPU (-surgeo-lsm all) or the GPU (-surgeo-lsm all -surgeo-lsm-gpu). Same body, same loads:
    ///   rest: no gravity, no loads (the shape must hold: strain 0);
    ///   hang: gravity, the top 10 % of particles pinned;
    ///   poke: a 5 mm capsule pressed 15 mm into the front;
    ///   grasp: the 30 particles nearest the bottom held and lifted 20 mm;
    ///   release: the hold let go.
    /// Begin is in LateUpdate and Finish in the next Update, as with the step overlapped. Logs "[Surgeo] Solo bench PHASE"
    /// per phase (main thread ms, GPU ms, read back wait, read back in before Finish, strain on the body's own distance
    /// constraints, most move of a particle off rest, frame ms) and quits after the last phase with -surgeo-lsm-solo-quit.
    /// </summary>
    [DefaultExecutionOrder(31950)]
    public sealed class LsmSoloBench : MonoBehaviour
    {
        static readonly string[] PhaseNames = { "rest", "hang", "poke", "grasp", "release" };
        static readonly int[] PhaseFrames = { 90, 150, 150, 150, 90 };

        SoftBodyState _state;
        ISoftBodySolverBackend _solver;
        readonly SolverSettings _settings = new SolverSettings();
        readonly CollisionShape[] _shapes = new CollisionShape[1];
        int _shapeCount, _frame, _phase, _phaseStart;
        bool _begun, _done;
        readonly Stopwatch _frameWatch = new Stopwatch();
        readonly List<float> _main = new List<float>(), _gpu = new List<float>(), _wait = new List<float>(), _frameMs = new List<float>(), _p99 = new List<float>();
        int _ready, _steps;
        float _most, _moveMost;
        Vec3 _pokeAt, _graspFrom;
        readonly List<int> _grasp = new List<int>();
        float[] _strain = new float[0];
        string _label = "";

        [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.AfterSceneLoad)]
        static void Boot()
        {
            string path = SurgeoCommandLine.Value("-surgeo-lsm-solo");
            if (string.IsNullOrEmpty(path)) return;
            var go = new GameObject("Solo solver bench");
            DontDestroyOnLoad(go);
            go.AddComponent<LsmSoloBench>().Build(path);
        }

        static float ReadFloat(string flag, float fallback)
        {
            string v = SurgeoCommandLine.Value(flag);
            return v != null && float.TryParse(v, NumberStyles.Float, CultureInfo.InvariantCulture, out float f) ? f : fallback;
        }

        void Build(string path)
        {
            var sw = Stopwatch.StartNew();
            float scale = ReadFloat("-surgeo-lsm-solo-scale", 0.001f);
            var pos = new List<Vec3>(); var tri = new List<int>();
            foreach (string line in File.ReadLines(path))
            {
                if (line.StartsWith("v "))
                {
                    string[] f = line.Split((char[])null, StringSplitOptions.RemoveEmptyEntries);
                    float x = float.Parse(f[1], CultureInfo.InvariantCulture), y = float.Parse(f[2], CultureInfo.InvariantCulture), z = float.Parse(f[3], CultureInfo.InvariantCulture);
                    pos.Add(new Vec3(x * scale, z * scale, -y * scale)); // z up to y up, a rotation
                }
                else if (line.StartsWith("f "))
                {
                    string[] f = line.Split((char[])null, StringSplitOptions.RemoveEmptyEntries);
                    int Idx(string s) { int slash = s.IndexOf('/'); int i = int.Parse(slash >= 0 ? s.Substring(0, slash) : s, CultureInfo.InvariantCulture); return i < 0 ? pos.Count + i : i - 1; }
                    for (int k = 2; k + 1 < f.Length; k++) { tri.Add(Idx(f[1])); tri.Add(Idx(f[k])); tri.Add(Idx(f[k + 1])); }
                }
            }
            // Centred at the world origin, below the scene (the body meets nothing but the bench's own shapes).
            Vec3 lo = pos[0], hi = pos[0];
            foreach (Vec3 p in pos) { lo = Vec3.Min(lo, p); hi = Vec3.Max(hi, p); }
            Vec3 mid = (lo + hi) * 0.5f;
            for (int i = 0; i < pos.Count; i++) pos[i] = pos[i] - mid + new Vec3(0f, -5f, 0f);

            var settings = new BuildSettings { Mode = Surgeo.Core.Deformable.SimulationMode.Volume, Resolution = ResolutionPreset.Custom, Quality = QualityPreset.Desktop };
            settings.MaxParticles = (int)ReadFloat("-surgeo-lsm-solo-particles", 6000);
            settings.TargetSurfaceTriangles = (int)ReadFloat("-surgeo-lsm-solo-triangles", 6000);
            var report = new BuildReport();
            SoftBodyAssetData asset = SoftBodyBuildPipeline.Build(new MeshData(pos.ToArray(), tri.ToArray(), Path.GetFileNameWithoutExtension(path)), settings, MaterialPresetData.Liver(), report);
            if (!asset.IsValid) { UnityEngine.Debug.LogError("[Surgeo] Solo bench: the build failed for " + path + ": " + report); _done = true; return; }
            _state = SoftBodyState.FromAsset(asset, MaterialPresetData.Liver());
            string name = "Solo " + Path.GetFileNameWithoutExtension(path);
            if (LsmSolverBackend.Wants(name)) _solver = new LsmSolverBackend(name);
            else { _solver = new BurstSolverBackend(); BurstSolverBackend.BenchStamps = true; }
            _label = _solver is LsmSolverBackend ? (LsmSolverBackend.Gpu ? "LSM GPU" : "LSM CPU") : "XPBD";

            // The top tenth pinned (inverse mass 0: kinematic in both solvers).
            int n = _state.ParticleCount;
            Vec3 slo = _state.Positions[0], shi = _state.Positions[0];
            for (int p = 0; p < n; p++) { slo = Vec3.Min(slo, _state.Positions[p]); shi = Vec3.Max(shi, _state.Positions[p]); }
            float cut = shi.y - 0.1f * (shi.y - slo.y);
            int pinned = 0;
            for (int p = 0; p < n; p++) if (_state.Positions[p].y >= cut) { _state.InvMass[p] = 0f; pinned++; }
            // Poke at the front middle, grasp at the bottom.
            Vec3 c = (slo + shi) * 0.5f;
            int front = 0, bottom = 0;
            for (int p = 0; p < n; p++)
            {
                Vec3 x = _state.Positions[p];
                float fs = x.z - 4f * (Math.Abs(x.x - c.x) + Math.Abs(x.y - c.y)), fb = -x.y;
                Vec3 xf = _state.Positions[front];
                if (fs > xf.z - 4f * (Math.Abs(xf.x - c.x) + Math.Abs(xf.y - c.y))) front = p;
                if (fb > -_state.Positions[bottom].y) bottom = p;
            }
            _pokeAt = _state.Positions[front];
            var byDist = new List<(float d, int p)>();
            for (int p = 0; p < n; p++) if (_state.InvMass[p] > 0f) byDist.Add(((_state.Positions[p] - _state.Positions[bottom]).Length, p));
            byDist.Sort((a, b) => a.d.CompareTo(b.d));
            for (int i = 0; i < Math.Min(30, byDist.Count); i++) _grasp.Add(byDist[i].p);
            _settings.Gravity = new Vec3(0f, 0f, 0f);
            UnityEngine.Debug.Log("[Surgeo] Solo bench: " + name + " (" + _label + "), " + n + " particles, " + _state.Distance.Count + " distance constraints, size " + F((shi.x - slo.x) * 1000f) + " x " + F((shi.y - slo.y) * 1000f) + " x " + F((shi.z - slo.z) * 1000f) +
                " mm, " + pinned + " pinned, substeps " + _settings.Substeps + ", iterations " + _settings.Iterations + "; built in " + sw.ElapsedMilliseconds + " ms.");
        }

        void Update()
        {
            if (_done || _state == null || !_begun) return;
            var t = Stopwatch.StartNew();
            _solver.Finish(_state);
            _main.Add(_beginMs + (float)t.Elapsed.TotalMilliseconds);
            _begun = false;
            _steps++;
            if (_solver is LsmSolverBackend lsm)
            {
                if (lsm.UsesGpu) { _wait.Add((float)lsm.LastWaitMs); _lag.Add(lsm.LastLag); if (lsm.LastReady) _ready++; }
                else _gpu.Add((float)lsm.LastChainMs);
            }
            else if (_solver is BurstSolverBackend burst) _gpu.Add((float)burst.LastChainMs);
            Measure();
        }

        float _beginMs;
        readonly FrameTiming[] _timing = new FrameTiming[1];
        readonly List<float> _gpuFrame = new List<float>(), _lag = new List<float>();

        void LateUpdate()
        {
            if (_done || _state == null) return;
            if (_frameWatch.IsRunning) _frameMs.Add((float)_frameWatch.Elapsed.TotalMilliseconds);
            FrameTimingManager.CaptureFrameTimings();
            if (FrameTimingManager.GetLatestTimings(1, _timing) > 0 && _timing[0].gpuFrameTime > 0) _gpuFrame.Add((float)_timing[0].gpuFrameTime);
            _frameWatch.Restart();
            int local = _frame - _phaseStart;
            if (local >= PhaseFrames[_phase])
            {
                Log(PhaseNames[_phase]);
                _phase++; _phaseStart = _frame; local = 0;
                if (_phase >= PhaseNames.Length)
                {
                    _done = true;
                    if (_begun) { _solver.Finish(_state); _begun = false; }
                    _solver.Dispose();
                    if (SurgeoCommandLine.Has("-surgeo-lsm-solo-quit")) Application.Quit();
                    return;
                }
                if (_phase == 1) _settings.Gravity = new Vec3(0f, -9.81f, 0f);
                if (_phase == 3) _graspFrom = _state.Positions[_grasp[0]];
            }
            Loads(local);
            _frame++;
            var t = Stopwatch.StartNew();
            _solver.Begin(_state, _settings, 1f / 30f, _shapes, _shapeCount);
            _beginMs = (float)t.Elapsed.TotalMilliseconds;
            _begun = true;
        }

        void Loads(int local)
        {
            _shapeCount = 0;
            _state.Attachments.Clear();
            string ph = PhaseNames[_phase];
            if (ph == "poke")
            {
                float depth = Math.Min(1f, local / 90f) * 0.015f;
                Vec3 tip = _pokeAt + new Vec3(0f, 0f, 0.005f + 0.005f - depth);
                _shapes[0] = CollisionShape.Capsule(tip, tip + new Vec3(0f, 0f, 0.1f), 0.005f);
                _shapeCount = 1;
            }
            else if (ph == "grasp")
            {
                float lift = Math.Min(1f, local / 90f) * 0.02f;
                for (int i = 0; i < _grasp.Count; i++)
                {
                    int p = _grasp[i];
                    _state.Attachments.Add(new AttachmentConstraintData(p, _state.RestPositions[p] + (_graspFrom - _state.RestPositions[_grasp[0]]) + new Vec3(0f, lift, 0f), 0f, 1f, 1));
                }
            }
        }

        void Measure()
        {
            SoftBodyState s = _state;
            int n = s.ParticleCount;
            float move = 0f;
            for (int p = 0; p < n; p++) move = Math.Max(move, (s.Positions[p] - s.RestPositions[p]).Length);
            _moveMost = Math.Max(_moveMost, move);
            if (_steps % 3 != 0) return;
            int nd = s.Distance.Count;
            if (_strain.Length < nd) _strain = new float[nd];
            int c = 0;
            for (int i = 0; i < nd; i++)
            {
                DistanceConstraintData d = s.Distance.Items[i];
                if (d.RestLength <= 1e-9f || d.A >= n || d.B >= n) continue;
                float e = (s.Positions[d.A] - s.Positions[d.B]).Length / d.RestLength - 1f;
                _strain[c++] = e;
                _most = Math.Max(_most, Math.Abs(e));
            }
            if (c == 0) return;
            for (int i = 0; i < c; i++) _strain[i] = Math.Abs(_strain[i]);
            Array.Sort(_strain, 0, c);
            _p99.Add(_strain[Math.Min(c - 1, (int)(c * 0.99f))]);
        }

        static string F(double v) => v.ToString("0.00", CultureInfo.InvariantCulture);
        static float Pct(List<float> l, float q) { if (l.Count == 0) return -1f; var s = new List<float>(l); s.Sort(); return s[Math.Min(s.Count - 1, (int)(s.Count * q))]; }

        void Log(string phase)
        {
            var sb = new StringBuilder("[Surgeo] Solo bench " + phase + ": " + _label);
            if (_solver is LsmSolverBackend lsm) sb.Append(" (" + lsm.NodeCount + " nodes, " + lsm.RegionCount + " regions, spacing " + F(lsm.Spacing * 1000f) + " mm)");
            sb.Append("; ").Append(_steps).Append(" steps; main thread median ").Append(F(Pct(_main, 0.5f))).Append(" ms, p95 ").Append(F(Pct(_main, 0.95f)));
            sb.Append(" ms; CPU job chain median ").Append(F(Pct(_gpu, 0.5f))).Append(" ms, p95 ").Append(F(Pct(_gpu, 0.95f))).Append(" ms");
            sb.Append("; GPU frame time median ").Append(F(Pct(_gpuFrame, 0.5f))).Append(" ms, p95 ").Append(F(Pct(_gpuFrame, 0.95f))).Append(" ms");
            if (_wait.Count > 0) sb.Append("; state lag median ").Append(F(Pct(_lag, 0.5f))).Append(" steps; read back wait median ").Append(F(Pct(_wait, 0.5f))).Append(" ms, p95 ").Append(F(Pct(_wait, 0.95f))).Append(" ms, in before Finish ").Append(_ready).Append(" of ").Append(_wait.Count);
            sb.Append("; strain (|length/rest - 1|) median frame p99 ").Append(F(Pct(_p99, 0.5f) * 100f)).Append(" %, worst frame p99 ").Append(F(Pct(_p99, 1f) * 100f)).Append(" %, most ").Append(F(_most * 100f)).Append(" %");
            sb.Append("; most move off rest ").Append(F(_moveMost * 1000f)).Append(" mm; frame median ").Append(F(Pct(_frameMs, 0.5f))).Append(" ms, p95 ").Append(F(Pct(_frameMs, 0.95f))).Append(" ms.");
            UnityEngine.Debug.Log(sb.ToString());
            _main.Clear(); _gpu.Clear(); _wait.Clear(); _frameMs.Clear(); _p99.Clear(); _gpuFrame.Clear(); _lag.Clear(); _ready = 0; _steps = 0; _most = 0f; _moveMost = 0f;
        }
    }
}
