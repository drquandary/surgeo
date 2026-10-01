using System;
using System.Diagnostics;

namespace Surgeo.Core
{
    // Optional main-thread instrumentation. No Unity dependency, allocations or timers when disabled.
    // Spans are inclusive; consumers must not sum parents and children.
    public enum CutPhase
    {
        CutRequest, BladeReset, RefineSearch, RefineBisect, RefineRecompute,
        CutScan, CutRecompute, ConstraintUpdate, SideQuery, PieceQuery, LabSupport, LabChecks, LabDiagnostics,
        DrawSync, DrawAssemble, DrawTopology, DrawUpdate, DrawJobData, DrawRestJob,
        DrawDeform, DrawMeshWrite, DrawBounds,
        PhysicsStep, PhysicsBegin, PhysicsFinish, CollisionGather, SolverBegin,
        SolverUpload, SolverColoring, SolverComplete, SolverReadback, BodyPostprocess,
        SearchIndex, CutSnapshot, CutCommit, WorkerCut, WorkerSurface, CutLatency, Count
    }

    public enum CutCounter
    {
        CutCalls, AcceptedCuts, BladeResets, SideQueries, CutSlotsVisited, CutCopiesVisited, CutBoxesPassed,
        RefineSlotsVisited, RefineCandidates, Bisections, FixedSteps, TopologyUploads,
        EstimatedMeshBytes, QueuedCuts, CompletedCuts, WorkerQueueDepth, WorkerQueueOverflow, Count
    }

    public static class CutProfiling
    {
        public static bool Enabled;
        public static Action<CutPhase, double> OnSample;
        public static Action<CutCounter, long> OnCount;
        [ThreadStatic] private static Action<CutPhase,double> _workerSample;
        [ThreadStatic] private static Action<CutCounter,long> _workerCount;
        public static bool IsEnabled => Enabled || _workerSample!=null;
        internal static void SetWorkerCapture(Action<CutPhase,double> sample,Action<CutCounter,long> count)
        { _workerSample=sample; _workerCount=count; }

        public static Span Measure(CutPhase phase) => new Span(phase, IsEnabled);

        public static void Count(CutCounter counter, long value = 1)
        {
            if(_workerCount!=null) _workerCount(counter,value);
            else if (Enabled) OnCount?.Invoke(counter, value);
        }

        public readonly struct Span : IDisposable
        {
            private readonly CutPhase _phase;
            private readonly long _start;
            private readonly bool _enabled;
            internal Span(CutPhase phase, bool enabled)
            {
                _phase = phase; _enabled = enabled;
                _start = enabled ? Stopwatch.GetTimestamp() : 0;
            }
            public void Dispose()
            {
                if (_enabled && IsEnabled)
                {
                    double ms=(Stopwatch.GetTimestamp() - _start) * 1000.0 / Stopwatch.Frequency;
                    if(_workerSample!=null) _workerSample(_phase,ms); else OnSample?.Invoke(_phase,ms);
                }
            }
        }
    }
}
