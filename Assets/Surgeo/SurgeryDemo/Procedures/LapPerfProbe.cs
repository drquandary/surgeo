using System.Collections;
using System.Collections.Generic;
using System.Text;
using Surgeo.Runtime;
using UnityEngine;

namespace Surgeo.Demo
{
    /// <summary>
    /// Frame-cost ablation (player flag -surgeo-perf-probe): where do the milliseconds of a frame go? Once the world has built
    /// and before the surgeon's first action, it holds the surgeon at rest and measures six phases of 300 frames (after 60
    /// settle frames each): as is; world step skipped; world splat draw off; both off; OrganGive and WallDent disabled; world
    /// substeps halved. It logs median and p95 frame ms (unscaled), and the FrameTimingManager's GPU and CPU frame times where
    /// the player has them (Player Settings, Frame Timing Stats; else "n/a"), then restores everything and releases the surgeon.
    /// Without the flag nothing is added and nothing runs.
    /// </summary>
    public sealed class LapPerfProbe : MonoBehaviour
    {
        /// <summary>True while the probe holds the surgeon (LapSurgeonBase.Play waits on it).</summary>
        public static bool Holding;

        const int Settle = 60, Measure = 300;
        const float BuildTimeout = 300f;

        sealed class Result { public string Name; public float Median, P95, Gpu = -1f, Cpu = -1f, StepsPerFrame; }

        [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.AfterSceneLoad)]
        static void Bootstrap()
        {
            if (!SurgeoCommandLine.Has("-surgeo-perf-probe")) return;
            if (!DissectWorld.On) { Debug.LogWarning("[Surgeo] Perf probe: no -surgeo-dissect-world, nothing to measure; the surgeon is not held."); return; }
            Holding = true;
            new GameObject("LapPerfProbe").AddComponent<LapPerfProbe>();
            Debug.Log("[Surgeo] Perf probe on: the surgeon is held until the world is built and six phases are measured.");
        }

        IEnumerator Start()
        {
            DontDestroyOnLoad(gameObject);
            float t0 = Time.realtimeSinceStartup;
            DissectWorld world = null;
            while (world == null || !world.Built)
            {
                if (world != null && world.ProbeFailed)
                {
                    Debug.LogWarning("[Surgeo] Perf probe: the world's build failed; surgeon released, nothing measured.");
                    Holding = false; Destroy(gameObject); yield break;
                }
                if (Time.realtimeSinceStartup - t0 > BuildTimeout)
                {
                    Debug.LogWarning("[Surgeo] Perf probe: no built world after " + BuildTimeout.ToString("0") + " s; surgeon released, nothing measured.");
                    Holding = false; Destroy(gameObject); yield break;
                }
                world = DissectWorld.Instance != null ? DissectWorld.Instance : FindAnyObjectByType<DissectWorld>();
                yield return null;
            }
            for (int i = 0; i < 60; i++) yield return null;   // the build's own hitches

            int subs = world.ProbeSubsteps;
            int vsync = QualitySettings.vSyncCount;
            QualitySettings.vSyncCount = 0;
            bool ok = false;
            var results = new List<Result>();
            var disabled = new List<Behaviour>();
            try
            {
                results.Add(Phase("as is"));
                { var e = RunPhase(results[results.Count - 1], world); while (e.MoveNext()) yield return e.Current; }

                DissectWorld.ProbeSkipStep = true;
                results.Add(Phase("world step off"));
                { var e = RunPhase(results[results.Count - 1], world); while (e.MoveNext()) yield return e.Current; }

                DissectWorld.ProbeSkipStep = false; DissectWorld.ProbeHideDraw = true;
                results.Add(Phase("draw off"));
                { var e = RunPhase(results[results.Count - 1], world); while (e.MoveNext()) yield return e.Current; }

                DissectWorld.ProbeSkipStep = true;
                results.Add(Phase("both off"));
                { var e = RunPhase(results[results.Count - 1], world); while (e.MoveNext()) yield return e.Current; }

                DissectWorld.ProbeSkipStep = false; DissectWorld.ProbeHideDraw = false;
                foreach (OrganGive g in FindObjectsByType<OrganGive>(FindObjectsInactive.Include, FindObjectsSortMode.None)) if (g.enabled) { disabled.Add(g); g.enabled = false; }
                foreach (WallDent d in FindObjectsByType<WallDent>(FindObjectsInactive.Include, FindObjectsSortMode.None)) if (d.enabled) { disabled.Add(d); d.enabled = false; }
                results.Add(Phase("OrganGive+WallDent off"));
                { var e = RunPhase(results[results.Count - 1], world); while (e.MoveNext()) yield return e.Current; }
                foreach (Behaviour b in disabled) if (b != null) b.enabled = true;
                disabled.Clear();

                world.ProbeSubsteps = Mathf.Max(1, subs / 2);
                results.Add(Phase("substeps " + subs + "->" + world.ProbeSubsteps));
                { var e = RunPhase(results[results.Count - 1], world); while (e.MoveNext()) yield return e.Current; }
                ok = true;
            }
            finally
            {
                Holding = false;
                // -surgeo-vsync 0 asks for no vertical sync for the whole run (SurgeoPlayerAutomation applies it a little
                // after start): never restore a vsync read before that
                QualitySettings.vSyncCount = SurgeoCommandLine.Value("-surgeo-vsync") == "0" ? 0 : vsync;
                if (!ok) Debug.Log("[Surgeo] Perf probe: failed: stopped after " + results.Count + " of 6 phases (see the exception); everything restored, surgeon released.");
                DissectWorld.ProbeSkipStep = false; DissectWorld.ProbeHideDraw = false;
                foreach (Behaviour b in disabled) if (b != null) b.enabled = true;
                if (world != null) world.ProbeSubsteps = subs;
            }
            Log(results, vsync);
            Destroy(gameObject);
        }

        void OnDestroy() { Holding = false; DissectWorld.ProbeSkipStep = false; DissectWorld.ProbeHideDraw = false; }

        static Result Phase(string name) { return new Result { Name = name }; }

        IEnumerator RunPhase(Result r, DissectWorld world)
        {
            for (int i = 0; i < Settle; i++) { FrameTimingManager.CaptureFrameTimings(); yield return null; }
            var ms = new List<float>(Measure);
            double gpu = 0, cpu = 0; int gn = 0, cn = 0;
            var ft = new FrameTiming[1];
            int steps0 = world.ProbeSteps;
            for (int i = 0; i < Measure; i++)
            {
                yield return null;
                ms.Add(Time.unscaledDeltaTime * 1000f);
                FrameTimingManager.CaptureFrameTimings();
                if (FrameTimingManager.GetLatestTimings(1, ft) > 0)
                {
                    if (ft[0].gpuFrameTime > 0) { gpu += ft[0].gpuFrameTime; gn++; }
                    if (ft[0].cpuFrameTime > 0) { cpu += ft[0].cpuFrameTime; cn++; }
                }
            }
            r.StepsPerFrame = (world.ProbeSteps - steps0) / (float)Measure;
            ms.Sort();
            r.Median = ms[ms.Count / 2];
            r.P95 = ms[Mathf.Min(ms.Count - 1, (int)(ms.Count * 0.95f))];
            r.Gpu = gn > 0 ? (float)(gpu / gn) : -1f;
            r.Cpu = cn > 0 ? (float)(cpu / cn) : -1f;
            Debug.Log("[Surgeo] Perf probe phase '" + r.Name + "': median " + r.Median.ToString("0.0") + " ms, p95 " + r.P95.ToString("0.0") + " ms, GPU " + F(r.Gpu) + ", CPU " + F(r.Cpu) + ", " + r.StepsPerFrame.ToString("0.00") + " world steps a frame.");
        }

        static string F(float v) { return v < 0f ? "n/a" : v.ToString("0.0"); }

        static void Log(List<Result> r, int vsync)
        {
            float asIs = r[0].Median, stepOff = r[1].Median, drawOff = r[2].Median, both = r[3].Median;
            var b = new StringBuilder("[Surgeo] Perf probe: ");
            b.Append("as is ").Append(asIs.ToString("0.0")).Append(" (p95 ").Append(r[0].P95.ToString("0.0")).Append(") ms; ");
            b.Append("world step off ").Append(stepOff.ToString("0.0")).Append("; draw off ").Append(drawOff.ToString("0.0")).Append("; both off ").Append(both.ToString("0.0"));
            b.Append("; OrganGive+WallDent off ").Append(r[4].Median.ToString("0.0")).Append("; ").Append(r[5].Name).Append(" ").Append(r[5].Median.ToString("0.0"));
            b.Append("; GPU ms per phase ");
            for (int i = 0; i < r.Count; i++) b.Append(i > 0 ? ", " : "").Append(F(r[i].Gpu));
            b.Append("; CPU ms per phase ");
            for (int i = 0; i < r.Count; i++) b.Append(i > 0 ? ", " : "").Append(F(r[i].Cpu));
            b.Append("; world steps a frame ");
            for (int i = 0; i < r.Count; i++) b.Append(i > 0 ? ", " : "").Append(r[i].StepsPerFrame.ToString("0.00"));
            b.Append("; vSync was ").Append(vsync).Append(" (forced 0 for the probe), targetFrameRate ").Append(Application.targetFrameRate).Append(", captureFramerate ").Append(Time.captureFramerate).Append(", fixedDeltaTime ").Append(Time.fixedDeltaTime.ToString("0.0000"));
            b.Append("; world step ~").Append((asIs - stepOff).ToString("0.0")).Append(" ms, draw ~").Append((asIs - drawOff).ToString("0.0")).Append(" ms, floor ").Append(both.ToString("0.0")).Append(" ms (probe frames are in this run's totals: not a timing baseline).");
            Debug.Log(b.ToString());
        }
    }
}
