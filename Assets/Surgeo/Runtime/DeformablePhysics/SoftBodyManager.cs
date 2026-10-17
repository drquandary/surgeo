using System;
using System.Collections.Generic;
using System.Diagnostics;
using Unity.Jobs;
using UnityEngine;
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
        }

        private void OnApplicationQuit()
        {
            _quitting = true;
        }

        private void OnDestroy()
        {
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
                using var profile = CutProfiling.Measure(CutPhase.PhysicsStep);
                CutProfiling.Count(CutCounter.FixedSteps);
                float dt = Time.fixedDeltaTime;
                using var step = s_Step.Auto();
                _stopwatch.Restart();
                int active = 0;
                s_Begin.Begin();
                var beginProfile = CutProfiling.Measure(CutPhase.PhysicsBegin);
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
            for (int i = 0; i < _bodies.Count; i++) _bodies[i]?.BeginStep(dt, _colliderScratch);
            JobHandle.ScheduleBatchedJobs();
            bool stepped=false;
            for (int i = 0; i < _bodies.Count; i++) if (_bodies[i] != null && _bodies[i].SteppedThisFrame)
            { _bodies[i].FinishStep(dt); stepped=true; }
            if(stepped) LastSimulationFrame=Time.frameCount;
        }
    }
}
