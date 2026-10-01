using System.Collections.Generic;
using Surgeo.Core.Deformable;

namespace Surgeo.Core.Tissue
{
    // One producer and one consumer. The producer freezes this reusable packet until commit/acknowledgment.
    public sealed class CutWorkerPatch
    {
        public struct TetEdit
        {
            public int Id, Parent, CopyStart, CopyCount, BladeStart, BladeCount;
            public ParticleQuad Nodes;
            public bool Alive;
        }
        public struct EdgeEdit { public long Key; public float Fraction; public bool Exists; }
        public struct ParticleEdit
        {
            public bool Birth, HasParents;
            public int Particle;
            public ParticleQuad Parents;
            public Vec3 Rest;
            public float W0, W1, W2, W3;
        }
        public struct ConstraintEdit
        {
            public int Kind, CopyId; // 0 remove distance, 1 add distance, 2 remove volume, 3 add volume
            public long Key;
            public DistanceConstraintData Distance;
            public VolumeConstraintData Volume;
        }
        public struct MassEdit { public int Particle; public float Mass; }
        public int BaseNodes, BaseTets, BaseParticles, BaseDistanceVersion, BaseVolumeVersion, BaseTopologyVersion;
        public int NextCopyId, ModelVersion;
        public long BaseRevision, RequestId;
        public bool HasAnchor, HasFront, Reset;
        public Vec3 AnchorBase, AnchorTip, FrontBase, FrontTip;
        public float Dt;
        public readonly List<Vec3> NewNodes = new List<Vec3>();
        public readonly List<TetEdit> Tets = new List<TetEdit>();
        public readonly List<VnCopy> Copies = new List<VnCopy>();
        public readonly List<VirtualNodeMesh.Tri> Blades = new List<VirtualNodeMesh.Tri>();
        public readonly List<EdgeEdit> Edges = new List<EdgeEdit>();
        public readonly List<ParticleEdit> Particles = new List<ParticleEdit>();
        public readonly List<ConstraintEdit> Constraints = new List<ConstraintEdit>();
        public readonly List<MassEdit> Masses = new List<MassEdit>();
        public readonly VolumetricCutResult Result = new VolumetricCutResult();
        public bool GeometryChanged => NewNodes.Count != 0 || Constraints.Count != 0;
        public void Clear()
        {
            NewNodes.Clear(); Tets.Clear(); Copies.Clear(); Blades.Clear(); Edges.Clear();
            Particles.Clear(); Constraints.Clear(); Masses.Clear(); Result.Clear();
        }
    }

    internal interface IVnMappedParticles : IVnParticles
    {
        int AddMapped(Vec3 rest, Vec3 position, Vec3 velocity, ParticleQuad parents, float w0, float w1, float w2, float w3);
    }
}
