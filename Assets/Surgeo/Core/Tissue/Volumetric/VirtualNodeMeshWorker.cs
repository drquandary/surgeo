using System;
using System.Collections.Generic;
using Surgeo.Core.Topology;

namespace Surgeo.Core.Tissue
{
    public sealed partial class VirtualNodeMesh
    {
        private CutWorkerPatch _workerPatch;
        private readonly HashSet<int> _patchTets = new HashSet<int>();
        private readonly HashSet<long> _patchEdges = new HashSet<long>(EdgeKeyComparer.Instance);
        private readonly List<int> _patchOrder = new List<int>();

        internal VirtualNodeMesh Fork()
        {
            var m = new VirtualNodeMesh { SheetSnap = SheetSnap, UseLocalSearch = UseLocalSearch, _nextCopyId = _nextCopyId };
            m.Rest.AddRange(Rest);
            for (int n = 0; n < Rest.Count; n++) m._nodeTets.Add(new List<int>(_nodeTets[n]));
            m._tets.AddRange(_tets); m._alive.AddRange(_alive); m._parent.AddRange(_parent); m._restVolume.AddRange(_restVolume);
            for (int t = 0; t < _alive.Count; t++)
            {
                m._copies.Add(new List<VnCopy>(_copies[t]));
                m._blade.Add(_blade[t] == null ? null : new List<Tri>(_blade[t]));
                var box = Bounds3.Empty;
                for (int k = 0; k < 4; k++) box.Encapsulate(Rest[Node(t,k)]);
                m._restIndex.Add(box);
                if (_alive[t]) foreach (var c in _copies[t]) m.IndexCopy(c,1);
            }
            foreach (var e in _edgeCut) m._edgeCut.Add(e.Key,e.Value);
            m._restIndex.SealInitial();
            return m;
        }
        internal void BeginWorkerPatch(CutWorkerPatch patch)
        {
            _workerPatch = patch; _patchTets.Clear(); _patchEdges.Clear();
            patch.BaseNodes = Rest.Count; patch.BaseTets = _alive.Count;
        }
        private void TouchTet(int t) { if (_workerPatch != null) _patchTets.Add(t); }
        private void SetEdge(long key, float fraction)
        {
            _edgeCut[key] = fraction;
            if (_workerPatch != null) _patchEdges.Add(key);
        }
        private void RemoveEdge(long key)
        {
            _edgeCut.Remove(key);
            if (_workerPatch != null) _patchEdges.Add(key);
        }
        internal void FinishWorkerPatch()
        {
            var p = _workerPatch;
            for (int n = p.BaseNodes; n < Rest.Count; n++) p.NewNodes.Add(Rest[n]);
            _patchOrder.Clear(); _patchOrder.AddRange(_patchTets); _patchOrder.Sort();
            foreach (int t in _patchOrder)
            {
                var e = new CutWorkerPatch.TetEdit { Id=t, Parent=_parent[t], Alive=_alive[t],
                    CopyStart=p.Copies.Count, CopyCount=_copies[t].Count, BladeStart=p.Blades.Count, BladeCount=_blade[t]?.Count ?? 0 };
                for (int k=0;k<4;k++) e.Nodes[k]=Node(t,k);
                p.Copies.AddRange(_copies[t]);
                if (_blade[t]!=null) p.Blades.AddRange(_blade[t]);
                p.Tets.Add(e);
            }
            foreach (long key in _patchEdges)
            {
                bool exists = _edgeCut.TryGetValue(key,out float f);
                p.Edges.Add(new CutWorkerPatch.EdgeEdit { Key=key, Fraction=f, Exists=exists });
            }
            p.NextCopyId=_nextCopyId;
            _workerPatch=null;
        }
        internal void ApplyWorkerPatch(CutWorkerPatch p)
        {
            if (Rest.Count!=p.BaseNodes || _alive.Count!=p.BaseTets) throw new InvalidOperationException("Stale mesh patch");
            foreach (Vec3 rest in p.NewNodes) { Rest.Add(rest); _nodeTets.Add(new List<int>(24)); }
            foreach (var e in p.Tets)
            {
                bool appended=e.Id>=_alive.Count;
                if (appended)
                {
                    if (e.Id!=_alive.Count) throw new InvalidOperationException("Non-contiguous tet patch");
                    AddTet(e.Nodes[0],e.Nodes[1],e.Nodes[2],e.Nodes[3],e.Parent);
                }
                else if (_alive[e.Id]) foreach (var c in _copies[e.Id]) IndexCopy(c,-1);
                if (_alive[e.Id] && !e.Alive)
                    for (int k=0;k<4;k++) _nodeTets[Node(e.Id,k)].Remove(e.Id);
                _alive[e.Id]=e.Alive;
                var copies=_copies[e.Id]; copies.Clear();
                for (int i=0;i<e.CopyCount;i++)
                {
                    var c=p.Copies[e.CopyStart+i]; copies.Add(c);
                    if (e.Alive) IndexCopy(c,1);
                }
                var blades=_blade[e.Id];
                if (e.BladeCount>0 && blades==null) _blade[e.Id]=blades=new List<Tri>(e.BladeCount);
                blades?.Clear();
                for(int i=0;i<e.BladeCount;i++) blades.Add(p.Blades[e.BladeStart+i]);
            }
            foreach(var e in p.Edges) { if(e.Exists) _edgeCut[e.Key]=e.Fraction; else _edgeCut.Remove(e.Key); }
            _nextCopyId=p.NextCopyId;
            Removed.Clear(); Added.Clear(); Retired.Clear(); ChangedTets.Clear();
        }
        private int AddThrough(VnCopy c,int t,Vec3 r)
        {
            MathUtil.TetBarycentric(r,Rest[Node(t,0)],Rest[Node(t,1)],Rest[Node(t,2)],Rest[Node(t,3)],out float w0,out float w1,out float w2,out float w3);
            MapThrough(c,t,r,out Vec3 pos,out Vec3 vel);
            return Particles is IVnMappedParticles mapped ? mapped.AddMapped(r,pos,vel,c.P,w0,w1,w2,w3) : Particles.Add(r,pos,vel);
        }
        private int AddLike(int n,int like)
        {
            var parents=new ParticleQuad(); for(int k=0;k<4;k++) parents[k]=like;
            return Particles is IVnMappedParticles mapped ? mapped.AddMapped(Rest[n],Particles.Position(like),Particles.Velocity(like),parents,1,0,0,0)
                : Particles.Add(Rest[n],Particles.Position(like),Particles.Velocity(like));
        }
    }
}
