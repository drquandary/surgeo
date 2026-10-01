using System;
using System.Diagnostics;
using System.Threading;
using Surgeo.Core.Geometry;
using Surgeo.Core.Deformable;

namespace Surgeo.Core.Tissue
{
    /// <summary>Isolated persistent producer. Submit and commit are main-thread operations; no blocking wait on completion.</summary>
    public sealed class VolumetricCutWorker : IDisposable
    {
        public sealed class Completion
        {
            public long RequestId;
            public bool Reset,GeometryChanged;
            public int ParticleCountBefore,ParticleCountAfter;
            public double CutMilliseconds,SurfaceMilliseconds,SnapshotMilliseconds,CommitMilliseconds;
            public double SurfaceSyncMilliseconds,SurfaceAssembleMilliseconds,SurfaceCaptureMilliseconds;
            public double AssembleFreeMilliseconds,AssemblePlaceMilliseconds,AssembleBindingMilliseconds,AssembleIndicesMilliseconds;
            public int AssembleFreeRanges,AssemblePlaced;
            public readonly double[] Phases=new double[(int)CutPhase.Count];
            public readonly long[] Counts=new long[(int)CutCounter.Count];
            public VolumetricCutResult Result;
        }
        private readonly VolumetricOrganModel _live,_worker;
        private readonly MeshData _detail;
        private readonly int _subdivision,_consumerThread;
        private readonly Thread _thread;
        private readonly AutoResetEvent _wake=new AutoResetEvent(false);
        private readonly CutWorkerPatch _patch=new CutWorkerPatch();
        private readonly Completion _completion=new Completion();
        private readonly Action<CutPhase,double> _sample;
        private readonly Action<CutCounter,long> _count;
        private VolumetricOrganRender _drawing;
        private VolumetricRenderFrame _spare=new VolumetricRenderFrame();
        private int _state=1; // initialization/work=1, idle=0, ready=2, failed=3
        private volatile bool _stopping;
        private Exception _failure;
        private BladeSweep _sweep;
        private bool _reset,_hasFrame,_travelPrepared;
        private float _dt;
        private long _revision;
        public bool IsIdle => !_stopping && Volatile.Read(ref _state)==0;
        public bool IsReady => !_stopping && Volatile.Read(ref _state)==2;
        // The ready-state acquire makes the immutable completed patch safe for the consumer to inspect.
        public bool ReadyChangesGeometry => IsReady && _patch.GeometryChanged;
        public bool IsFaulted => Volatile.Read(ref _state)==3;

        public VolumetricCutWorker(VolumetricOrganModel live,MeshData detail=null,int subdivision=2,CutGeometryKernels kernels=null)
        {
            _consumerThread=Thread.CurrentThread.ManagedThreadId;
            _live=live??throw new ArgumentNullException(nameof(live));
            if(live.WorkerMirror) throw new InvalidOperationException("Model already has a cut worker");
            _worker=live.ForkForWorker(); _worker.Mesh.GeometryKernels=kernels; _detail=detail; _subdivision=subdivision;
            _live.WorkerMirror=true;
            _sample=(phase,ms)=>_completion.Phases[(int)phase]+=ms;
            _count=(counter,n)=>_completion.Counts[(int)counter]+=n;
            _completion.Result=_patch.Result;
            _thread=new Thread(Run) { IsBackground=true,Name="Surgeo cut and surface" };
            _thread.Start();
        }
        private void CheckConsumer()
        {
            if(Thread.CurrentThread.ManagedThreadId!=_consumerThread) throw new InvalidOperationException("Cut handoff must use its owning thread");
            if(_stopping) throw new ObjectDisposedException(nameof(VolumetricCutWorker));
            if(IsFaulted) throw new InvalidOperationException("Cut worker failed",_failure);
        }
        /// <summary>Captures committed pose. False means the previous request has not been acknowledged yet.</summary>
        public bool TrySubmit(long requestId,in BladeSweep sweep,bool reset=false,float dt=1f/60f,bool travelPrepared=false)
        {
            CheckConsumer();
            if(!IsIdle) return false;
            long started=Stopwatch.GetTimestamp();
            using(var profile=CutProfiling.Measure(CutPhase.CutSnapshot)) _worker.State.CaptureCutPose(_live.State);
            _patch.Clear();
            _patch.BaseRevision=_revision; _patch.RequestId=requestId; _patch.Reset=reset;
            _patch.BaseParticles=_live.State.ParticleCount; _patch.BaseDistanceVersion=_live.State.Distance.Version;
            _patch.BaseVolumeVersion=_live.State.Volume.Version; _patch.BaseTopologyVersion=_live.State.TopologyVersion;
            _completion.RequestId=requestId; _completion.Reset=reset;
            _completion.SnapshotMilliseconds=(Stopwatch.GetTimestamp()-started)*1000.0/Stopwatch.Frequency;
            _completion.CommitMilliseconds=0; _completion.CutMilliseconds=0; _completion.SurfaceMilliseconds=0;
            _completion.SurfaceSyncMilliseconds=0; _completion.SurfaceAssembleMilliseconds=0; _completion.SurfaceCaptureMilliseconds=0;
            _completion.AssembleFreeMilliseconds=0; _completion.AssemblePlaceMilliseconds=0; _completion.AssembleBindingMilliseconds=0; _completion.AssembleIndicesMilliseconds=0;
            _completion.AssembleFreeRanges=0; _completion.AssemblePlaced=0;
            Array.Clear(_completion.Phases,0,_completion.Phases.Length); Array.Clear(_completion.Counts,0,_completion.Counts.Length);
            _sweep=sweep; _reset=reset; _dt=dt; _hasFrame=false; _travelPrepared=travelPrepared;
            Volatile.Write(ref _state,1); _wake.Set();
            return true;
        }
        /// <summary>Applies a finished transaction and swaps prepared drawing buffers. Completion lives until the next Submit.</summary>
        public bool TryCommit(VolumetricOrganRender drawing,out Completion completion)
        {
            CheckConsumer(); completion=null;
            if(!IsReady) return false;
            if(_patch.BaseRevision!=_revision || !_live.CanCommit(_patch))
            {
                _failure=new InvalidOperationException("Stale cut result: simulation topology changed while the worker was running");
                Volatile.Write(ref _state,3);
                throw _failure;
            }
            long started=Stopwatch.GetTimestamp();
            using(var profile=CutProfiling.Measure(CutPhase.CutCommit))
            {
                _live.CommitWorkerPatch(_patch);
                if(_hasFrame) _spare=drawing.ExchangePreparedFrame(_spare);
            }
            _completion.CommitMilliseconds=(Stopwatch.GetTimestamp()-started)*1000.0/Stopwatch.Frequency;
            _completion.GeometryChanged=_patch.GeometryChanged;
            _completion.ParticleCountBefore=_patch.BaseParticles; _completion.ParticleCountAfter=_live.State.ParticleCount;
            _revision++; completion=_completion;
            Volatile.Write(ref _state,0);
            return true;
        }
        private void Run()
        {
            try
            {
                // Initialization is also isolated; input can remain queued while this is prepared.
                CutProfiling.SetWorkerCapture(_sample,_count);
                _drawing=new VolumetricOrganRender(_worker,_detail) { SubdivisionLevel=_subdivision };
                _drawing.RebuildAll(); _drawing.Assemble();
                CutProfiling.SetWorkerCapture(null,null);
                Volatile.Write(ref _state,0);
                while(true)
                {
                    _wake.WaitOne(); if(_stopping) return;
                    CutProfiling.SetWorkerCapture(_sample,_count);
                    try
                    {
                        long started=Stopwatch.GetTimestamp();
                        _worker.ExecuteWorkerCut(_patch,_sweep,_reset,_dt,_travelPrepared);
                        _completion.CutMilliseconds=(Stopwatch.GetTimestamp()-started)*1000.0/Stopwatch.Frequency;
                        started=Stopwatch.GetTimestamp();
                        _hasFrame=_drawing.Sync();
                        long synced=Stopwatch.GetTimestamp(),assembled=synced,captured=synced;
                        if(_hasFrame)
                        {
                            _drawing.Assemble(); assembled=Stopwatch.GetTimestamp();
                            _completion.AssembleFreeMilliseconds=_drawing.AssembleFreeMilliseconds;
                            _completion.AssemblePlaceMilliseconds=_drawing.AssemblePlaceMilliseconds;
                            _completion.AssembleBindingMilliseconds=_drawing.AssembleBindingMilliseconds;
                            _completion.AssembleIndicesMilliseconds=_drawing.AssembleIndicesMilliseconds;
                            _completion.AssembleFreeRanges=_drawing.AssembleFreeRangeCount; _completion.AssemblePlaced=_drawing.AssemblePlacedCount;
                            _spare.Capture(_drawing); captured=Stopwatch.GetTimestamp();
                        }
                        _completion.SurfaceSyncMilliseconds=(synced-started)*1000.0/Stopwatch.Frequency;
                        _completion.SurfaceAssembleMilliseconds=(assembled-synced)*1000.0/Stopwatch.Frequency;
                        _completion.SurfaceCaptureMilliseconds=(captured-assembled)*1000.0/Stopwatch.Frequency;
                        _completion.SurfaceMilliseconds=(captured-started)*1000.0/Stopwatch.Frequency;
                        if(_stopping) return;
                        Volatile.Write(ref _state,2);
                    }
                    finally { CutProfiling.SetWorkerCapture(null,null); }
                }
            }
            catch(Exception e) { _failure=e; Volatile.Write(ref _state,3); }
            finally { CutProfiling.SetWorkerCapture(null,null); _wake.Dispose(); }
        }
        public void Dispose()
        {
            if(_stopping) return;
            if(Thread.CurrentThread.ManagedThreadId!=_consumerThread) throw new InvalidOperationException("Dispose the cut worker on its owning thread");
            _stopping=true;
            try { _wake.Set(); } catch(ObjectDisposedException) { }
            // Never wait for an old scene's geometry calculation. Its storage is isolated and its result cannot commit.
            _live.ReleaseWorkerMirror();
        }
    }
}
