using System;
using System.Globalization;
using System.IO;
using System.Text;
using Surgeo.Core;
using Surgeo.Core.Deformable;
using Surgeo.Core.Tissue;
using UnityEngine;

namespace Surgeo.Runtime
{
    public sealed partial class VolumetricOrganBody
    {
        [Tooltip("Allow a completed geometry result to wait one rendered frame when physics already ran. Experimental frame pacing; never skips cuts or simulation steps.")]
        public bool BudgetCutPublication;
        public int DeferredCutPublications { get; private set; }
        private int _deferredReadyFrame=int.MinValue;
        private const int CommandCapacity=256,TraceCapacity=8192;
        private struct Command
        {
            public BladeSweep Sweep;
            public long Id,Enqueued;
            public int Frame;
            public bool Reset,Gathered;
            public string Reason;
            public BladeTravelAccumulator Travel;
        }
        private struct TraceRow
        {
            public long Id;
            public int EnqueueFrame,DispatchFrame,CommitFrame,VisibleFrame,QueueDepth;
            public bool Reset,Cut,Geometry;
            public double QueueMs,SnapshotMs,CutMs,SurfaceMs,CommitMs,CommitLatencyMs,VisibleLatencyMs;
            public double SurfaceSyncMs,SurfaceAssembleMs,SurfaceCaptureMs,RefineSearchMs,RefineBisectMs,RefineRecomputeMs,CutScanMs,CutRecomputeMs,ConstraintUpdateMs,SearchIndexMs;
            public double AssembleFreeMs,AssemblePlaceMs,AssembleBindingMs,AssembleIndicesMs;
            public int AssembleFreeRanges,AssemblePlaced;
            public long EnqueuedTicks;
        }
        private readonly Command[] _commands=new Command[CommandCapacity];
        private TraceRow[] _workerTrace=Array.Empty<TraceRow>();
        private int _commandHead,_commandCount,_workerTraceCount,_pendingVisible=-1;
        private long _requestId;
        private Command _activeCommand;
        private int _dispatchFrame,_dispatchDepth;
        private double _dispatchQueueMs;
        private VolumetricCutWorker _cutWorker;
        private BladeTravelAccumulator _queuedTravel;
        private readonly CutResult _completedCut=new CutResult();
        public bool BackgroundCuttingActive => _cutWorker!=null;
        public bool CuttingPending => _cutWorker!=null && (_commandCount>0 || !_cutWorker.IsIdle);
        public bool CutWorkerFailed { get; private set; }
        public bool WorkerTraceOverflow { get; private set; }
        public int MaximumCutQueueDepth { get; private set; }
        public double MaxCommitMilliseconds { get; private set; }
        public double MaxWorkerSurfaceMilliseconds { get; private set; }
        public event Action<VolumetricOrganBody> CutGeometryCommitted;
        private static long NowTicks => System.Diagnostics.Stopwatch.GetTimestamp();
        private static double Milliseconds(long delta) => delta*1000.0/System.Diagnostics.Stopwatch.Frequency;

        private void StartCutWorker()
        {
            if(!BackgroundCutting || Model==null || !isActiveAndEnabled || _cutWorker!=null) return;
            var kernels=SurgeoCommandLine.Has("-surgeo-managed-cut-kernels") ? null : BurstCutGeometry.Kernels;
            if(kernels!=null && SurgeoCommandLine.Has("-surgeo-reference-range-allocation"))
                kernels=new CutGeometryKernels { Hull=kernels.Hull,Bindings=kernels.Bindings,Indices=kernels.Indices,Displacement=kernels.Displacement,CacheDrawingIndices=kernels.CacheDrawingIndices };
            if(kernels!=null && SurgeoCommandLine.Has("-surgeo-reference-index-cache"))
                kernels=new CutGeometryKernels { Hull=kernels.Hull,Bindings=kernels.Bindings,Indices=kernels.Indices,Allocation=kernels.Allocation,Displacement=kernels.Displacement,CacheDrawingIndices=false };
            if(kernels!=null && SurgeoCommandLine.Has("-surgeo-reference-displacement-bounds"))
                kernels=new CutGeometryKernels { Hull=kernels.Hull,Bindings=kernels.Bindings,Indices=kernels.Indices,Allocation=kernels.Allocation,CacheDrawingIndices=kernels.CacheDrawingIndices };
            Debug.Log("Surgeo: background cut geometry on '"+name+"': "+(kernels==null ? "managed reference" : Unity.Burst.BurstCompiler.IsEnabled ? "Burst kernels" : "portable kernels (Burst disabled)"),this);
            if(BudgetCutPublication || SurgeoCommandLine.Has("-surgeo-budget-cut-publication"))
                Debug.Log("Surgeo: one-frame cut publication budget enabled for '"+name+"'.",this);
            _cutWorker=new VolumetricCutWorker(Model,DetailMesh!=null ? CoreConvert.ToMeshData(DetailMesh,DetailMesh.name) : null,TissueRenderer.SubdivisionLevel,kernels);
            _queuedTravel=Model.CaptureBladeTravel();
            _requestId=0; _workerTraceCount=0; _pendingVisible=-1;
            _deferredReadyFrame=int.MinValue; DeferredCutPublications=0;
            _workerTrace=string.IsNullOrEmpty(SurgeoCommandLine.RawValue("-surgeo-cut-profile")) ? Array.Empty<TraceRow>() : new TraceRow[TraceCapacity];
            WorkerTraceOverflow=false;
            CutWorkerFailed=false; MaximumCutQueueDepth=0; MaxCommitMilliseconds=0; MaxWorkerSurfaceMilliseconds=0;
        }
        private void StopCutWorker()
        {
            _cutWorker?.Dispose(); _cutWorker=null; _commandCount=0; _commandHead=0; _pendingVisible=-1;
            _deferredReadyFrame=int.MinValue;
        }
        private void OnDisable() => StopCutWorker();
        private void OnDestroy() => StopCutWorker();
        private void OnEnable() { if(Model!=null) StartCutWorker(); }
        private bool Enqueue(in BladeSweep sweep,bool reset,out long id)
        {
            id=0;
            if(CutWorkerFailed) return false;
            if(_commandCount==CommandCapacity)
            {
                CutProfiling.Count(CutCounter.WorkerQueueOverflow);
                Debug.LogError("Surgeo: cut command queue is full on '"+name+"'; request was not accepted.",this);
                return false;
            }
            id=++_requestId;
            bool gathered=false; string reason=null; var prepared=sweep;
            if(reset) _queuedTravel.HasAnchor=false;
            else gathered=!_queuedTravel.Prepare(sweep,Model.Spec.MinCutAdvance,out prepared,out reason);
            _commands[(_commandHead+_commandCount)%CommandCapacity]=new Command { Sweep=prepared,Reset=reset,Gathered=gathered,Reason=reason,Travel=_queuedTravel,Id=id,Enqueued=NowTicks,Frame=Time.frameCount };
            _commandCount++;
            MaximumCutQueueDepth=Math.Max(MaximumCutQueueDepth,_commandCount);
            if(reset) CutProfiling.Count(CutCounter.BladeResets);
            else { CutProfiling.Count(CutCounter.CutCalls); CutProfiling.Count(CutCounter.QueuedCuts); }
            return true;
        }
        private bool QueueSweep(in BladeSweep sweep,CutResult result)
        {
            result.Pending=Enqueue(sweep,false,out long id); result.RequestId=id;
            result.Reason=result.Pending ? "queued cut request" : "cut worker unavailable or queue full";
            return false; // A request is not a completed incision.
        }
        private void QueueReset()
        {
            if(!Enqueue(default,true,out _)) throw new InvalidOperationException("Blade reset could not be queued");
        }
        private void LateUpdate()
        {
            long fcStart = Surgeo.Runtime.FrameCost.Begin();
            try { PumpCutWorker(); }
            finally { Surgeo.Runtime.FrameCost.End("Script VolumetricOrganWorker LateUpdate", fcStart); }
        }
        /// <summary>Only on the Unity thread, after simulation jobs have completed. Never waits for the producer.</summary>
        public void PumpCutWorker()
        {
            if(_cutWorker==null || CutWorkerFailed) return;
            try
            {
                bool budget=BudgetCutPublication || SurgeoCommandLine.Has("-surgeo-budget-cut-publication");
                if(budget && _cutWorker.ReadyChangesGeometry && SoftBodyManager.HasInstance &&
                    SoftBodyManager.Instance.LastSimulationFrame==Time.frameCount)
                {
                    if(_deferredReadyFrame==int.MinValue)
                    { _deferredReadyFrame=Time.frameCount; DeferredCutPublications++; }
                    if(_deferredReadyFrame==Time.frameCount)
                    {
                        // Retain the ready transaction and FIFO until the next rendered frame. Even if that
                        // frame also runs physics, commit then: a continuously busy scene cannot starve a cut.
                        CutProfiling.Count(CutCounter.WorkerQueueDepth,_commandCount+1);
                        return;
                    }
                }
                if(_cutWorker.TryCommit(TissueRenderer.Render,out var c))
                {
                    _deferredReadyFrame=int.MinValue;
                    VolumetricOrganModel.CopyResult(c.Result,LastCut);
                    _completedCut.Clear(); _completedCut.RequestId=c.RequestId; _completedCut.DidCut=c.Result.Cut;
                    _completedCut.Milliseconds=c.CutMilliseconds; _completedCut.Reason=c.Result.Reason;
                    for(int p=c.ParticleCountBefore;p<c.ParticleCountAfter;p++) _completedCut.NewParticles.Add(p);
                    if(c.GeometryChanged)
                    {
                        TissueRenderer.PreparedSurfaceCommitted();
                        CutGeometryCommitted?.Invoke(this);
                    }
                    Body.NotifyCutCommitted(_completedCut,c.GeometryChanged);
                    if(c.Result.Cut)
                    {
                        CutCount++; CutProfiling.Count(CutCounter.AcceptedCuts);
                        MaxCutMilliseconds=Math.Max(MaxCutMilliseconds,c.Result.Milliseconds); TotalCutMilliseconds+=c.Result.Milliseconds;
                        TotalRefineMilliseconds+=c.Result.RefineMilliseconds; TotalCutPartMilliseconds+=c.Result.CutMilliseconds; TotalUpdateMilliseconds+=c.Result.UpdateMilliseconds;
                        if(c.Result.AllocatedBytes>=0) { TotalCutAllocatedBytes+=c.Result.AllocatedBytes; MaxCutAllocatedBytes=Math.Max(MaxCutAllocatedBytes,c.Result.AllocatedBytes); }
                        Incised?.Invoke(this,LastCut);
                    }
                    if(!c.Reset) CutProfiling.Count(CutCounter.CompletedCuts);
                    MaxCommitMilliseconds=Math.Max(MaxCommitMilliseconds,c.CommitMilliseconds);
                    MaxWorkerSurfaceMilliseconds=Math.Max(MaxWorkerSurfaceMilliseconds,c.SurfaceMilliseconds);
                    if(_workerTraceCount<_workerTrace.Length)
                    {
                        int row=_workerTraceCount++;
                        _workerTrace[row]=new TraceRow { Id=c.RequestId,Reset=c.Reset,Cut=c.Result.Cut,Geometry=c.GeometryChanged,
                            EnqueueFrame=_activeCommand.Frame,DispatchFrame=_dispatchFrame,CommitFrame=Time.frameCount,VisibleFrame=c.GeometryChanged ? -1 : Time.frameCount,
                            QueueDepth=_dispatchDepth,QueueMs=_dispatchQueueMs,SnapshotMs=c.SnapshotMilliseconds,CutMs=c.CutMilliseconds,SurfaceMs=c.SurfaceMilliseconds,
                            SurfaceSyncMs=c.SurfaceSyncMilliseconds,SurfaceAssembleMs=c.SurfaceAssembleMilliseconds,SurfaceCaptureMs=c.SurfaceCaptureMilliseconds,
                            RefineSearchMs=c.Phases[(int)CutPhase.RefineSearch],RefineBisectMs=c.Phases[(int)CutPhase.RefineBisect],RefineRecomputeMs=c.Phases[(int)CutPhase.RefineRecompute],
                            CutScanMs=c.Phases[(int)CutPhase.CutScan],CutRecomputeMs=c.Phases[(int)CutPhase.CutRecompute],ConstraintUpdateMs=c.Phases[(int)CutPhase.ConstraintUpdate],SearchIndexMs=c.Phases[(int)CutPhase.SearchIndex],
                            AssembleFreeMs=c.AssembleFreeMilliseconds,AssemblePlaceMs=c.AssemblePlaceMilliseconds,AssembleBindingMs=c.AssembleBindingMilliseconds,AssembleIndicesMs=c.AssembleIndicesMilliseconds,
                            AssembleFreeRanges=c.AssembleFreeRanges,AssemblePlaced=c.AssemblePlaced,
                            CommitMs=c.CommitMilliseconds,CommitLatencyMs=Milliseconds(NowTicks-_activeCommand.Enqueued),VisibleLatencyMs=c.GeometryChanged ? -1 : Milliseconds(NowTicks-_activeCommand.Enqueued),EnqueuedTicks=_activeCommand.Enqueued };
                        if(c.GeometryChanged) _pendingVisible=row;
                    }
                    else if(_workerTrace.Length>0) WorkerTraceOverflow=true;
                }
                // Travel-only requests have no topology work. Acknowledge them in FIFO order without
                // spending a worker round trip or a rendered frame on each one. No cutting sweep is dropped.
                while(_commandCount>0 && _cutWorker.IsIdle)
                {
                    var command=_commands[_commandHead];
                    if(command.Gathered)
                    {
                        _commandHead=(_commandHead+1)%CommandCapacity; _commandCount--;
                        Model.CommitGatheredBladeTravel(command.Travel,Time.fixedDeltaTime);
                        _completedCut.Clear(); _completedCut.RequestId=command.Id; _completedCut.Reason=command.Reason;
                        Body.NotifyCutCommitted(_completedCut,false); CutProfiling.Count(CutCounter.CompletedCuts);
                        if(_workerTraceCount<_workerTrace.Length)
                        {
                            _workerTrace[_workerTraceCount++]=new TraceRow { Id=command.Id,EnqueueFrame=command.Frame,DispatchFrame=Time.frameCount,
                                CommitFrame=Time.frameCount,VisibleFrame=Time.frameCount,QueueDepth=_commandCount+1,QueueMs=Milliseconds(NowTicks-command.Enqueued),
                                CommitLatencyMs=Milliseconds(NowTicks-command.Enqueued),VisibleLatencyMs=Milliseconds(NowTicks-command.Enqueued) };
                        }
                        else if(_workerTrace.Length>0) WorkerTraceOverflow=true;
                        continue;
                    }
                    long dispatchStarted=NowTicks;
                    if(_cutWorker.TrySubmit(command.Id,command.Sweep,command.Reset,Time.fixedDeltaTime,travelPrepared:!command.Reset))
                    {
                        _activeCommand=command; _dispatchFrame=Time.frameCount; _dispatchDepth=_commandCount;
                        _dispatchQueueMs=Milliseconds(dispatchStarted-command.Enqueued);
                        _commandHead=(_commandHead+1)%CommandCapacity; _commandCount--;
                    }
                    break;
                }
                CutProfiling.Count(CutCounter.WorkerQueueDepth,_commandCount+(_cutWorker.IsIdle ? 0 : 1));
            }
            catch(Exception e) { CutWorkerFailed=true; Debug.LogError("Surgeo: background cutting halted on '"+name+"': "+e,this); }
        }
        internal void PreparedSurfaceUploaded()
        {
            if(_pendingVisible<0) return;
            _workerTrace[_pendingVisible].VisibleFrame=Time.frameCount;
            _workerTrace[_pendingVisible].VisibleLatencyMs=Milliseconds(NowTicks-_workerTrace[_pendingVisible].EnqueuedTicks);
            _pendingVisible=-1;
        }
        public void WriteCutWorkerTrace(string prefix)
        {
            if(_cutWorker==null || string.IsNullOrEmpty(prefix)) return;
            string tag=""; foreach(char c in name) tag+=char.IsLetterOrDigit(c) ? c : '_';
            string path=prefix+"."+tag+".worker.csv";
            var output=new StringBuilder("request,reset,cut,geometry,enqueue_frame,dispatch_frame,commit_frame,visible_frame,queue_depth,queue_ms,snapshot_ms,worker_cut_ms,worker_surface_ms,commit_ms,commit_latency_ms,visible_latency_ms,worker_surface_sync_ms,worker_surface_assemble_ms,worker_surface_capture_ms,worker_refine_search_ms,worker_refine_bisect_ms,worker_refine_recompute_ms,worker_cut_scan_ms,worker_cut_recompute_ms,worker_constraint_update_ms,worker_search_index_ms,worker_assemble_free_ms,worker_assemble_place_ms,worker_assemble_binding_ms,worker_assemble_indices_ms,assemble_free_ranges,assemble_placed\n");
            for(int i=0;i<_workerTraceCount;i++)
            {
                var r=_workerTrace[i];
                output.AppendFormat(CultureInfo.InvariantCulture,"{0},{1},{2},{3},{4},{5},{6},{7},{8},{9:F4},{10:F4},{11:F4},{12:F4},{13:F4},{14:F4},{15:F4}",
                    r.Id,r.Reset?1:0,r.Cut?1:0,r.Geometry?1:0,r.EnqueueFrame,r.DispatchFrame,r.CommitFrame,r.VisibleFrame,r.QueueDepth,
                    r.QueueMs,r.SnapshotMs,r.CutMs,r.SurfaceMs,r.CommitMs,r.CommitLatencyMs,r.VisibleLatencyMs);
                output.AppendFormat(CultureInfo.InvariantCulture,",{0:F4},{1:F4},{2:F4},{3:F4},{4:F4},{5:F4},{6:F4},{7:F4},{8:F4},{9:F4}",
                    r.SurfaceSyncMs,r.SurfaceAssembleMs,r.SurfaceCaptureMs,r.RefineSearchMs,r.RefineBisectMs,r.RefineRecomputeMs,r.CutScanMs,r.CutRecomputeMs,r.ConstraintUpdateMs,r.SearchIndexMs);
                output.AppendFormat(CultureInfo.InvariantCulture,",{0:F4},{1:F4},{2:F4},{3:F4},{4},{5}\n",
                    r.AssembleFreeMs,r.AssemblePlaceMs,r.AssembleBindingMs,r.AssembleIndicesMs,r.AssembleFreeRanges,r.AssemblePlaced);
            }
            Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(path))); File.WriteAllText(path,output.ToString());
            File.WriteAllText(path+".meta.txt","trace_overflow="+WorkerTraceOverflow+"\nqueue_max="+MaximumCutQueueDepth+"\nworker_failed="+CutWorkerFailed+"\npublication_deferrals="+DeferredCutPublications+
                "\npublication_budget_enabled="+(BudgetCutPublication || SurgeoCommandLine.Has("-surgeo-budget-cut-publication"))+"\n");
        }
    }
}
