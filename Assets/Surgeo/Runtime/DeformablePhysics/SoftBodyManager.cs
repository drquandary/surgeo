using System;
using System.Collections.Generic;
using System.Diagnostics;
using Unity.Jobs;
using UnityEngine;
using UnityEngine.LowLevel;
using Surgeo.Core;

namespace Surgeo.Runtime
{
    /// <summary>
    /// Steps every registered <see cref="SoftBodyObject"/> once per FixedUpdate, in a deterministic order
    /// (SimulationOrder, then registration order). Two passes:
    ///   1. for each body: gather colliders, build the solver settings, Begin the solver (the Burst backend schedules its
    ///      job chain and returns; the managed backend steps synchronously on the main thread while earlier Burst
    ///      chains already run on the workers),
    ///   2. for each body: Finish (Complete the jobs, read back), rigidbody reactions, tearing, then the render mesh
    ///      upload (SoftBodyRenderer.Apply).
    /// The render upload happens at the end of FixedUpdate rather than in LateUpdate: it keeps every step self
    /// contained and the mesh always matches the state hands and tools query; at 72 Hz with a matching fixed step there
    /// is one upload per frame. When several fixed steps run in one frame the earlier uploads are wasted (documented cost).
    /// Execution order 1000 so hands, tools and grab constraints (default order) have moved their targets before the step.
    /// </summary>
    [DefaultExecutionOrder(1000)]
    [AddComponentMenu("")]
    public sealed class SoftBodyManager : MonoBehaviour
    {
        private static SoftBodyManager _instance;
        private static bool _quitting;

        public static bool HasInstance => _instance != null;

        /// <summary>The scene singleton, created on demand while playing.</summary>
        public static SoftBodyManager Instance
        {
            get
            {
                if (_instance != null) return _instance;
                if (_quitting || !Application.isPlaying) return null;
                var go = new GameObject("SoftBodyManager");
                go.hideFlags = HideFlags.DontSave;
                _instance = go.AddComponent<SoftBodyManager>();
                DontDestroyOnLoad(go);
                return _instance;
            }
        }

        [Tooltip("Stops stepping every body (state stays).")]
        public bool Paused;
        /// <summary>Milliseconds spent in the last FixedUpdate over all bodies (gather, solve, post process, render upload).</summary>
        public float LastStepMilliseconds { get; private set; }
        public int ActiveBodyCount { get; private set; }
        /// <summary>Rendered frame in which actual simulation work last completed.</summary>
        public int LastSimulationFrame { get; private set; } = -1;
        public IReadOnlyList<SoftBodyObject> Bodies => _bodies;

        private readonly List<SoftBodyObject> _bodies = new List<SoftBodyObject>(16);
        private Collider[] _colliderScratch = new Collider[64];
        private readonly Stopwatch _stopwatch = new Stopwatch();
        // Profiler markers (Unity Profiler, and the frame timing the cutting lab reports): the whole soft body step, and
        // its two passes (gather and schedule; complete, reactions, tears and render upload).
        private static readonly Unity.Profiling.ProfilerMarker s_Step = new Unity.Profiling.ProfilerMarker("Surgeo.SoftBodies.Step");
        private static readonly Unity.Profiling.ProfilerMarker s_Begin = new Unity.Profiling.ProfilerMarker("Surgeo.SoftBodies.Begin");
        private static readonly Unity.Profiling.ProfilerMarker s_Finish = new Unity.Profiling.ProfilerMarker("Surgeo.SoftBodies.Finish");
        private int _sequence;
        private static readonly Comparison<SoftBodyObject> Order = CompareBodies;

        private void Awake()
        {
            if (_instance != null && _instance != this) { Destroy(gameObject); return; }
            _instance = this;
            if (Overlap && !_overlapInstalled) InstallOverlap();
        }

        /// <summary>
        /// The step overlapped with the frame's drawing ("-surgeo-step-overlap"): the engine's FixedUpdate scripts system
        /// is moved to just after LateUpdate, so every script's FixedUpdate runs there once a frame and this manager begins
        /// the step there and returns; the step is finished at the start of the next frame's Update (before any script
        /// reads it), and then the scripts that act on the step's result (AddAfterStep, in their execution order) run.
        /// Between the begin and the finish only the drawing, the input and the engine's physics run, so the solver's
        /// workers run while the frame is drawn (the main thread waited 10 ms a frame for them, p56, step 12). The order
        /// of the scripts' work on the bodies is the same as with the step in FixedUpdate; the differences: one step a
        /// frame whatever the frame time (the fixed step's time accumulator is not used), and in FixedUpdate Time.time
        /// and Time.deltaTime are the frame's, not the fixed step's.
        /// </summary>
        /// On by default; "-surgeo-step-no-overlap" steps in FixedUpdate as before.
        public static readonly bool Overlap = !SurgeoCommandLine.Has("-surgeo-step-no-overlap");
        private static bool _overlapInstalled;
        private bool _inFlight;
        private float _inFlightDt;
        private double _beginMs;
        private static readonly List<(int order, Action act)> s_AfterStep = new List<(int, Action)>(16);
        private static Action[] s_AfterStepRun = new Action[0];
        private static bool s_AfterStepDirty;

        /// <summary>With the step overlapped: act runs after each step is finished, ordered by order (then by when it was added).</summary>
        public static void AddAfterStep(int order, Action act)
        {
            if (act == null) return;
            RemoveAfterStep(act);
            int at = s_AfterStep.Count;
            while (at > 0 && s_AfterStep[at - 1].order > order) at--;
            s_AfterStep.Insert(at, (order, act));
            s_AfterStepDirty = true;
        }

        public static void RemoveAfterStep(Action act)
        {
            if (act != null && s_AfterStep.RemoveAll(e => e.act == act) > 0) s_AfterStepDirty = true;
        }

        private struct StepOverlapFinish { }
        private struct StepOverlapScripts { }

        private static void InstallOverlap()
        {
            _overlapInstalled = true;
            PlayerLoopSystem root = PlayerLoop.GetCurrentPlayerLoop();
            if (root.subSystemList == null) return;
            PlayerLoopSystem scripts = default, delayed = default, physx = default;
            int fixedPhase = -1, scriptsAt = -1;
            bool hasDelayed = false, hasPhysx = false;
            for (int p = 0; p < root.subSystemList.Length && fixedPhase < 0; p++)
            {
                PlayerLoopSystem phase = root.subSystemList[p];
                if (phase.type != typeof(UnityEngine.PlayerLoop.FixedUpdate) || phase.subSystemList == null) continue;
                for (int i = 0; i < phase.subSystemList.Length; i++)
                    if (phase.subSystemList[i].type == typeof(UnityEngine.PlayerLoop.FixedUpdate.ScriptRunBehaviourFixedUpdate)) { fixedPhase = p; scriptsAt = i; break; }
            }
            if (fixedPhase < 0) { UnityEngine.Debug.LogWarning("[Surgeo] Step overlap: the FixedUpdate scripts system was not found; the step stays in FixedUpdate."); _overlapOff = true; return; }
            {
                PlayerLoopSystem phase = root.subSystemList[fixedPhase];
                var list = new List<PlayerLoopSystem>(phase.subSystemList);
                scripts = list[scriptsAt];
                list.RemoveAt(scriptsAt);
                // The coroutines that wait for the fixed step (WaitForFixedUpdate: the lap surgeon's cuts, SealCut) resume
                // after the step's finish and its after-step scripts, as they did after the step in the fixed loop; left in
                // the fixed loop they cut the bodies while the overlapped step ran (p62: Calot's peritoneum 32 mm behind
                // the lining from step 10).
                int d = list.FindIndex(x => x.type == typeof(UnityEngine.PlayerLoop.FixedUpdate.ScriptRunDelayedFixedFrameRate));
                if (d >= 0) { delayed = list[d]; list.RemoveAt(d); hasDelayed = true; }
                // PhysX's fixed update too: left at the frame's start it ran while the step was still on the workers and
                // took 7.8 ms in step 10 (0 without the overlap, p69 against p56; suspected wait for busy workers). After the
                // finish it keeps its place between one step and the next, as in the fixed loop.
                int x = list.FindIndex(y => y.type == typeof(UnityEngine.PlayerLoop.FixedUpdate.PhysicsFixedUpdate));
                if (x >= 0) { physx = list[x]; list.RemoveAt(x); hasPhysx = true; }
                phase.subSystemList = list.ToArray();
                root.subSystemList[fixedPhase] = phase;
            }
            bool placed = false, hooked = false;
            for (int p = 0; p < root.subSystemList.Length; p++)
            {
                PlayerLoopSystem phase = root.subSystemList[p];
                if (phase.subSystemList == null) continue;
                var list = new List<PlayerLoopSystem>(phase.subSystemList);
                if (phase.type == typeof(UnityEngine.PlayerLoop.PreUpdate))
                {
                    list.Insert(0, new PlayerLoopSystem { type = typeof(StepOverlapFinish), updateDelegate = FinishOverlapped });
                    int at = 1;
                    if (hasPhysx) list.Insert(at++, physx);
                    if (hasDelayed) list.Insert(at, delayed);
                    hooked = true;
                }
                else if (phase.type == typeof(UnityEngine.PlayerLoop.PreLateUpdate))
                {
                    int i = list.FindIndex(x => x.type == typeof(UnityEngine.PlayerLoop.PreLateUpdate.ScriptRunBehaviourLateUpdate));
                    i = i < 0 ? list.Count : i + 1;
                    long start = 0;
                    list.Insert(i, new PlayerLoopSystem { type = typeof(StepOverlapScripts), updateDelegate = () => start = Stopwatch.GetTimestamp() });
                    list.Insert(i + 1, scripts);
                    list.Insert(i + 2, new PlayerLoopSystem { type = typeof(StepOverlapScripts), updateDelegate = () => { if (start != 0) FrameCost.Add("Loop: FixedUpdate scripts after LateUpdate", (Stopwatch.GetTimestamp() - start) * 1000.0 / Stopwatch.Frequency); } });
                    placed = true;
                }
                else continue;
                phase.subSystemList = list.ToArray();
                root.subSystemList[p] = phase;
            }
            PlayerLoop.SetPlayerLoop(root);
            UnityEngine.Debug.Log("[Surgeo] Step overlap: on (-surgeo-step-overlap): FixedUpdate scripts after LateUpdate " + placed + ", the step finished before Update " + hooked + ", PhysX fixed update after the finish " + hasPhysx + ", WaitForFixedUpdate coroutines after the finish " + hasDelayed + "; one step a frame, the solver runs while the frame is drawn.");
        }

        private static bool _overlapOff;
        private static bool Overlapped => Overlap && !_overlapOff;

        /// <summary>The step begun after the last LateUpdate finished, then the scripts that act on its result.</summary>
        private static string[] s_AfterStepNames;
        private static Action[] s_AfterStepNamed;

        private static void FinishOverlapped()
        {
            SoftBodyManager m = _instance;
            if (m == null || !m._inFlight) return;
            m.FinishInFlight(true);
        }

        private void FinishInFlight(bool afterStep)
        {
            _inFlight = false;
            long fcStart = Surgeo.Runtime.FrameCost.Begin();
            _stopwatch.Restart();
            var finishProfile = CutProfiling.Measure(CutPhase.PhysicsFinish);
            FinishAll(_inFlightDt);
            finishProfile.Dispose();
            _stopwatch.Stop();
            LastStepMilliseconds = (float)(_beginMs + _stopwatch.Elapsed.TotalMilliseconds);
            FrameCost.Add("Soft body physics (all bodies)", LastStepMilliseconds);
            Surgeo.Runtime.FrameCost.End("Soft body finish (overlapped)", fcStart);
            if (!afterStep) return;
            if (s_AfterStepDirty) { s_AfterStepRun = new Action[s_AfterStep.Count]; for (int i = 0; i < s_AfterStep.Count; i++) s_AfterStepRun[i] = s_AfterStep[i].act; s_AfterStepDirty = false; }
            Action[] run = s_AfterStepRun;
            // Each after-step script's cost under its name: they ran before the PreUpdate phase's first mark, in no label
            // (frames of 1.6 s with 16 ms of measured costs at the start of step 14, runs p36 to p39).
            if (s_AfterStepNames == null || s_AfterStepNames.Length != run.Length || !ReferenceEquals(s_AfterStepNamed, run))
            {
                s_AfterStepNames = new string[run.Length];
                for (int i = 0; i < run.Length; i++) s_AfterStepNames[i] = "After step: " + (run[i].Method.DeclaringType != null ? run[i].Method.DeclaringType.Name : "?") + "." + run[i].Method.Name;
                s_AfterStepNamed = run;
            }
            for (int i = 0; i < run.Length; i++)
            {
                long as0 = Surgeo.Runtime.FrameCost.Begin();
                try { run[i](); }
                catch (Exception e) { UnityEngine.Debug.LogException(e); }
                Surgeo.Runtime.FrameCost.End(s_AfterStepNames[i], as0);
            }
        }

        private void FinishAll(float dt)
        {
            s_Finish.Begin();
            for (int i = 0; i < _bodies.Count; i++)
            {
                SoftBodyObject body = _bodies[i];
                if (body == null || !body.SteppedThisFrame) continue;
                body.FinishStep(dt);
            }
            s_Finish.End();
            for (int i = _bodies.Count - 1; i >= 0; i--) if (_bodies[i] == null) _bodies.RemoveAt(i);
            if (ActiveBodyCount > 0) LastSimulationFrame = Time.frameCount;
        }

        private void OnApplicationQuit()
        {
            _quitting = true;
        }

        private void OnDestroy()
        {
            if (_inFlight) FinishInFlight(false);
            SoftContactWorld.Dispose();
            if (_instance == this) _instance = null;
            _bodies.Clear();
        }

        public void Register(SoftBodyObject body)
        {
            if (body == null || _bodies.Contains(body)) return;
            body.RegistrationSequence = _sequence++;
            _bodies.Add(body);
            _bodies.Sort(Order);
        }

        public void Unregister(SoftBodyObject body)
        {
            if (body == null) return;
            if (_inFlight) FinishInFlight(false);
            _bodies.Remove(body);
        }

        private static int CompareBodies(SoftBodyObject a, SoftBodyObject b)
        {
            int c = a.SimulationOrder.CompareTo(b.SimulationOrder);
            return c != 0 ? c : a.RegistrationSequence.CompareTo(b.RegistrationSequence);
        }

        private void FixedUpdate()
        {
            long fcStart = Surgeo.Runtime.FrameCost.Begin();
            try
            {
                if (Paused || _bodies.Count == 0) { ActiveBodyCount = 0; return; }
                if (Overlapped)
                {
                    if (_inFlight) FinishInFlight(true);
                    using var overlapProfile = CutProfiling.Measure(CutPhase.PhysicsStep);
                    CutProfiling.Count(CutCounter.FixedSteps);
                    _stopwatch.Restart();
                    float stepDt = Time.fixedDeltaTime;
                    int begun = 0;
                    s_Begin.Begin();
                    if (SoftContactWorld.On) SoftContactWorld.Build(_bodies);
                    for (int i = 0; i < _bodies.Count; i++)
                    {
                        SoftBodyObject body = _bodies[i];
                        if (body == null) continue;
                        body.BeginStep(stepDt, _colliderScratch);
                        if (body.SteppedThisFrame) begun++;
                    }
                    JobHandle.ScheduleBatchedJobs();
                    s_Begin.End();
                    _stopwatch.Stop();
                    _beginMs = _stopwatch.Elapsed.TotalMilliseconds;
                    ActiveBodyCount = begun;
                    _inFlightDt = stepDt;
                    _inFlight = true;
                    return;
                }
                using var profile = CutProfiling.Measure(CutPhase.PhysicsStep);
                CutProfiling.Count(CutCounter.FixedSteps);
                float dt = Time.fixedDeltaTime;
                using var step = s_Step.Auto();
                _stopwatch.Restart();
                int active = 0;
                s_Begin.Begin();
                var beginProfile = CutProfiling.Measure(CutPhase.PhysicsBegin);
                if (SoftContactWorld.On) SoftContactWorld.Build(_bodies);
                // Pass 1: gather and begin (Burst bodies schedule, managed bodies step now).
                for (int i = 0; i < _bodies.Count; i++)
                {
                    SoftBodyObject body = _bodies[i];
                    if (body == null) continue;
                    body.BeginStep(dt, _colliderScratch);
                    if (body.SteppedThisFrame) active++;
                }
                JobHandle.ScheduleBatchedJobs();
                s_Begin.End();
                beginProfile.Dispose();
                s_Finish.Begin();
                var finishProfile = CutProfiling.Measure(CutPhase.PhysicsFinish);
                // Pass 2: complete, reactions, tears, render upload.
                for (int i = 0; i < _bodies.Count; i++)
                {
                    SoftBodyObject body = _bodies[i];
                    if (body == null || !body.SteppedThisFrame) continue;
                    body.FinishStep(dt);
                }
                s_Finish.End();
                finishProfile.Dispose();
                // Destroyed bodies leave nulls behind only when Unregister was skipped (editor edge cases); drop them here.
                for (int i = _bodies.Count - 1; i >= 0; i--) if (_bodies[i] == null) _bodies.RemoveAt(i);
                _stopwatch.Stop();
                LastStepMilliseconds = (float)_stopwatch.Elapsed.TotalMilliseconds;
                FrameCost.Add("Soft body physics (all bodies)", LastStepMilliseconds);
                ActiveBodyCount = active;
                if(active>0) LastSimulationFrame=Time.frameCount;
            }
            finally { Surgeo.Runtime.FrameCost.End("Script SoftBodyManager FixedUpdate", fcStart); }
        }

        /// <summary>Steps every body once outside FixedUpdate (tests and tools). dt must be positive.</summary>
        public void StepManually(float dt)
        {
            if (dt <= 0f) return;
            if (SoftContactWorld.On) SoftContactWorld.Build(_bodies);
            for (int i = 0; i < _bodies.Count; i++) _bodies[i]?.BeginStep(dt, _colliderScratch);
            JobHandle.ScheduleBatchedJobs();
            bool stepped=false;
            for (int i = 0; i < _bodies.Count; i++) if (_bodies[i] != null && _bodies[i].SteppedThisFrame)
            { _bodies[i].FinishStep(dt); stepped=true; }
            if(stepped) LastSimulationFrame=Time.frameCount;
        }
    }
}
