using System;
using System.Collections.Generic;
using Surgeo.Core.Deformable;

namespace Surgeo.Core.Tissue
{
    public sealed partial class VolumetricOrganModel
    {
        private CutWorkerPatch _cutPatch;
        private readonly HashSet<int> _patchMasses = new HashSet<int>();
        internal bool WorkerMirror;
        private bool _travelPrepared;

        public void CommitGatheredBladeTravel(in BladeTravelAccumulator travel,float dt)
        {
            if(!WorkerMirror) throw new InvalidOperationException("Travel acknowledgment requires an active worker");
            _hasAnchor=travel.HasAnchor; _anchorBase=travel.Base; _anchorTip=travel.Tip; _lastDt=Math.Max(1e-4f,dt);
        }

        internal VolumetricOrganModel ForkForWorker()
        {
            var spec=new VolumetricOrganSpec { Preset=Spec.Preset,Spacing=Spec.Spacing,CutResolution=Spec.CutResolution,
                RefineRadius=Spec.RefineRadius,MinCutAdvance=Spec.MinCutAdvance,StepLength=Spec.StepLength,
                MaxBisectionsPerStep=Spec.MaxBisectionsPerStep,SheetSnap=Spec.SheetSnap };
            var m=new VolumetricOrganModel(spec) { Mesh=Mesh.Fork(),Material=Material.Clone(),SourceSurface=SourceSurface,RestVolume=RestVolume,Timing=Timing };
            m.Attach(State.ForkForCutting());
            // Preserve accumulated mass rounding and the exact owner-to-slot mapping after earlier cuts.
            // Reconstructing owners from particle tuples can be ambiguous for coincident copy constraints.
            m._mass.Clear(); m._mass.AddRange(_mass);
            m._distIndex.Clear(); foreach(var entry in _distIndex) m._distIndex.Add(entry.Key,entry.Value);
            m._distOwner.Clear(); m._distOwner.AddRange(_distOwner);
            m._volIndex.Clear(); foreach(var entry in _volIndex) m._volIndex.Add(entry.Key,entry.Value);
            m._volOwner.Clear(); m._volOwner.AddRange(_volOwner);
            m._retiredSet.UnionWith(_retiredSet);
            m.Version=Version; m._hasAnchor=_hasAnchor; m._anchorBase=_anchorBase; m._anchorTip=_anchorTip;
            m._hasFront=_hasFront; m._frontBase=_frontBase; m._frontTip=_frontTip; m._lastDt=_lastDt;
            return m;
        }
        private void RecordBirth(int particle,Vec3 rest)
        {
            _cutPatch?.Particles.Add(new CutWorkerPatch.ParticleEdit { Birth=true,Particle=particle,Rest=rest });
        }
        private void RecordOrigin(ParticleQuad parents,float w0,float w1,float w2,float w3)
        {
            if(_cutPatch==null) return;
            int last=_cutPatch.Particles.Count-1;
            var e=_cutPatch.Particles[last];
            e.HasParents=true; e.Parents=parents; e.W0=w0; e.W1=w1; e.W2=w2; e.W3=w3;
            _cutPatch.Particles[last]=e;
        }
        internal void ExecuteWorkerCut(CutWorkerPatch patch,in BladeSweep sweep,bool reset,float dt,bool travelPrepared=false)
        {
            _cutPatch=patch; _travelPrepared=travelPrepared; _patchMasses.Clear(); Mesh.BeginWorkerPatch(patch);
            try
            {
                if(reset)
                {
                    ResetBlade();
                    if(LastFinish!=null) CopyResult(LastFinish,patch.Result);
                }
                else Cut(sweep,patch.Result,dt);
                foreach(int p in _patchMasses) patch.Masses.Add(new CutWorkerPatch.MassEdit { Particle=p,Mass=_mass[p] });
                patch.ModelVersion=Version; patch.Dt=_lastDt;
                patch.HasAnchor=_hasAnchor; patch.AnchorBase=_anchorBase; patch.AnchorTip=_anchorTip;
                patch.HasFront=_hasFront; patch.FrontBase=_frontBase; patch.FrontTip=_frontTip;
                Mesh.FinishWorkerPatch();
            }
            finally { _cutPatch=null; _travelPrepared=false; }
        }
        public static void CopyResult(VolumetricCutResult a,VolumetricCutResult b)
        {
            b.Cut=a.Cut; b.Reason=a.Reason; b.Steps=a.Steps; b.Bisections=a.Bisections;
            b.CopiesAdded=a.CopiesAdded; b.CopiesRemoved=a.CopiesRemoved; b.NewParticles=a.NewParticles; b.RetiredParticles=a.RetiredParticles;
            b.Milliseconds=a.Milliseconds; b.RefineMilliseconds=a.RefineMilliseconds; b.CutMilliseconds=a.CutMilliseconds;
            b.UpdateMilliseconds=a.UpdateMilliseconds; b.AllocatedBytes=a.AllocatedBytes;
        }
        internal bool CanCommit(CutWorkerPatch p)
        {
            return State.ParticleCount==p.BaseParticles && Mesh.NodeCount==p.BaseNodes && Mesh.TetSlotCount==p.BaseTets &&
                State.Distance.Version==p.BaseDistanceVersion && State.Volume.Version==p.BaseVolumeVersion && State.TopologyVersion==p.BaseTopologyVersion;
        }
        internal void CommitWorkerPatch(CutWorkerPatch p)
        {
            if(!CanCommit(p)) throw new InvalidOperationException("Cut result no longer matches committed topology");
            int count=State.ParticleCount;
            // Validate all lineage before any live mutation. New parents must precede their children.
            foreach(var e in p.Particles)
            {
                if(e.Birth)
                {
                    if(e.Particle!=count) throw new InvalidOperationException("Cut particle IDs are not contiguous");
                    if(e.HasParents) for(int k=0;k<4;k++) if(e.Parents[k]<0 || e.Parents[k]>=count) throw new InvalidOperationException("Invalid cut parent");
                    count++;
                }
                else if(e.Particle<0 || e.Particle>=count) throw new InvalidOperationException("Invalid retired particle");
            }
            foreach(var e in p.Particles)
            {
                if(!e.Birth) { State.InvMass[e.Particle]=0; State.Velocities[e.Particle]=Vec3.Zero; _retiredSet.Add(e.Particle); continue; }
                Vec3 pos=e.Rest,vel=Vec3.Zero;
                if(e.HasParents)
                {
                    pos=State.Positions[e.Parents[0]]*e.W0+State.Positions[e.Parents[1]]*e.W1+State.Positions[e.Parents[2]]*e.W2+State.Positions[e.Parents[3]]*e.W3;
                    vel=State.Velocities[e.Parents[0]]*e.W0+State.Velocities[e.Parents[1]]*e.W1+State.Velocities[e.Parents[2]]*e.W2+State.Velocities[e.Parents[3]]*e.W3;
                }
                State.AddParticle(pos,pos-vel*p.Dt,vel,e.Rest,0,ParticleFlags.Interior|ParticleFlags.CutGenerated);
                _mass.Add(0);
            }
            Mesh.ApplyWorkerPatch(p);
            foreach(var e in p.Constraints)
            {
                if(e.Kind==0) RemoveDistance(e.Key);
                else if(e.Kind==2) RemoveVolume(e.CopyId);
                else if(e.Kind==1)
                {
                    var c=e.Distance;
                    c.Compliance=State.ComplianceForDistance(c.Type,c.RestLength,State.MaterialForLayer(c.Layer));
                    _distIndex[e.Key]=State.Distance.Count; _distOwner.Add(e.Key); State.Distance.Add(c);
                }
                else
                {
                    var c=e.Volume; c.Compliance=State.ComplianceForTet(c.RestVolume,State.MaterialForLayer(c.Layer));
                    _volIndex[e.CopyId]=State.Volume.Count; _volOwner.Add(e.CopyId); State.Volume.Add(c);
                }
            }
            foreach(var e in p.Masses)
            {
                _mass[e.Particle]=e.Mass;
                State.InvMass[e.Particle]=(State.Flags[e.Particle]&ParticleFlags.Pinned)!=0 || _retiredSet.Contains(e.Particle) || e.Mass<=1e-12f ? 0 : 1f/e.Mass;
            }
            _hasAnchor=p.HasAnchor; _anchorBase=p.AnchorBase; _anchorTip=p.AnchorTip;
            _hasFront=p.HasFront; _frontBase=p.FrontBase; _frontTip=p.FrontTip; _lastDt=p.Dt; Version=p.ModelVersion;
            if(p.Reset) { LastFinish ??= new VolumetricCutResult(); CopyResult(p.Result,LastFinish); }
            if(p.GeometryChanged) { _surfaceStale=true; State.ConstraintVersion++; State.ParticleVersion++; }
        }
        internal void ReleaseWorkerMirror()
        {
            WorkerMirror=false;
            _pairCopies.Clear(); _pairNodes.Clear();
            for(int t=0;t<Mesh.TetSlotCount;t++) if(Mesh.IsAlive(t)) foreach(var c in Mesh.Copies(t)) IndexPairs(c,true);
            RebuildConstraintIndex();
        }
    }
}
