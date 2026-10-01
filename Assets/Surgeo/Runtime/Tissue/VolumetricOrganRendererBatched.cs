using System;
using Surgeo.Core;
using Surgeo.Core.Deformable;
using Surgeo.Core.Tissue;
using Unity.Collections;
using Unity.Jobs;
using UnityEngine;
using UnityEngine.Rendering;

namespace Surgeo.Runtime
{
    public sealed partial class VolumetricOrganRenderer
    {
        private static readonly VertexAttributeDescriptor[] BatchedLayout=
        {
            new VertexAttributeDescriptor(VertexAttribute.Position,VertexAttributeFormat.Float32,3,0),
            new VertexAttributeDescriptor(VertexAttribute.Normal,VertexAttributeFormat.Float32,3,0),
            new VertexAttributeDescriptor(VertexAttribute.TexCoord0,VertexAttributeFormat.Float32,2,1),
            new VertexAttributeDescriptor(VertexAttribute.TexCoord2,VertexAttributeFormat.Float32,3,1),
            new VertexAttributeDescriptor(VertexAttribute.TexCoord3,VertexAttributeFormat.Float32,3,1)
        };
        private NativeArray<VnCopy> _copyRecords;
        private NativeArray<int> _csrCounts,_csrSlots,_csrUsedCount,_meshIndices;
        private NativeArray<VolumetricOrganRenderJobs.DeformedVertex> _deformedVertices;
        private NativeArray<VolumetricOrganRenderJobs.StaticVertex> _staticVertices;
        private NativeArray<Vector3> _boundsMinMax;
        private int[] _indexScratch=Array.Empty<int>();
        private int _meshIndexCount;
        private Bounds _computedBounds;

        private void UploadBatchedJobData()
        {
            using var profile=CutProfiling.Measure(CutPhase.DrawJobData);
            int copies=_render.CopyCount,vertices=_render.VertexCount,particles=_organ.Body.State.ParticleCount;
            Grow(ref _copyRecords,copies); Grow(ref _copyParticles,4*copies);
            Grow(ref _dmInv,copies); Grow(ref _copyWeight,copies); Grow(ref _fInvT,copies);
            Grow(ref _csrCounts,particles); Grow(ref _csrSlots,particles); Grow(ref _csrUsedCount,1);
            Grow(ref _used,particles); Grow(ref _start,particles+1); Grow(ref _copyList,4*copies); Grow(ref _particleF,particles);
            NativeArray<VnCopy>.Copy(_render.CopyRef,0,_copyRecords,0,copies);
            NativeArray<int>.Copy(_render.CopyParticles,0,_copyParticles,0,4*copies);
            NativeArray<Mat3>.Copy(_render.CopyDmInv,0,_dmInv,0,copies);
            new VolumetricOrganRenderJobs.BuildCsrJob
            {
                Copies=_copyRecords,CopyCount=copies,ParticleCount=particles,CopyParticles=_copyParticles,CopyWeight=_copyWeight,
                Counts=_csrCounts,Slots=_csrSlots,Used=_used,Start=_start,CopyList=_copyList,UsedCount=_csrUsedCount
            }.Schedule().Complete();
            _usedCount=_csrUsedCount[0];
            Grow(ref _particles,4*vertices); Grow(ref _weights,4*vertices); Grow(ref _restNormalsSim,vertices);
            Grow(ref _vertexCopy,vertices); Grow(ref _deformedVertices,vertices);
            NativeArray<int>.Copy(_render.Particles,0,_particles,0,4*vertices);
            NativeArray<float>.Copy(_render.Weights,0,_weights,0,4*vertices);
            NativeArray<Vec3>.Copy(_render.RestNormals,0,_restNormalsSim,0,vertices);
            NativeArray<int>.Copy(_render.VertexCopy,0,_vertexCopy,0,vertices);
            _cutIndexCount=_render.CutTriangles.Count;
            _meshIndexCount=_render.OuterTriangles.Count+_cutIndexCount;
            if(_indexScratch.Length<_meshIndexCount) _indexScratch=new int[_meshIndexCount+_meshIndexCount/4+16];
            _render.OuterTriangles.CopyTo(0,_indexScratch,0,_render.OuterTriangles.Count);
            _render.CutTriangles.CopyTo(0,_indexScratch,_render.OuterTriangles.Count,_cutIndexCount);
            Grow(ref _cutTriangles,_cutIndexCount); Grow(ref _meshIndices,_meshIndexCount);
            NativeArray<int>.Copy(_indexScratch,0,_meshIndices,0,_meshIndexCount);
            NativeArray<int>.Copy(_indexScratch,_render.OuterTriangles.Count,_cutTriangles,0,_cutIndexCount);
        }

        private void UploadBatchedTopology()
        {
            using var profile=CutProfiling.Measure(CutPhase.DrawTopology);
            CutProfiling.Count(CutCounter.TopologyUploads);
            int count=_render.VertexCount;
            UploadBatchedJobData();
            using(CutProfiling.Measure(CutPhase.DrawRestJob))
            {
                Grow(ref _restPos,count); Grow(ref _staticVertices,count);
                NativeArray<Vec3>.Copy(_render.RestPositions,0,_restPos,0,count);
                Matrix4x4 m=SimToLocal,mn=m.inverse.transpose;
                var rest=new VolumetricOrganRenderJobs.PackedRestJob
                {
                    RestPositions=_restPos,RestNormals=_restNormalsSim,ToLocal=Linear(m),ToLocalOffset=Offset(m),
                    NormalToLocal=Linear(mn),Output=_staticVertices
                };
                if(_gpu) new VolumetricOrganRenderJobs.GpuInitialRestJob { Rest=rest,Initial=_deformedVertices }.Schedule(count,512).Complete();
                else rest.Schedule(count,512).Complete();
            }
            if(_gpu) { _gpuMeshView?.Dispose(); _gpuMeshView=null; UploadGpuTopology(); }
            else RunBatchedJobs();
            using(CutProfiling.Measure(CutPhase.DrawMeshWrite))
            {
                _mesh.Clear();
                _mesh.SetVertexBufferParams(count,BatchedLayout);
                _mesh.SetVertexBufferData(_deformedVertices,0,0,count,0,Flags);
                _mesh.SetVertexBufferData(_staticVertices,0,0,count,1,Flags);
                _mesh.SetIndexBufferParams(_meshIndexCount,IndexFormat.UInt32);
                _mesh.SetIndexBufferData(_meshIndices,0,0,_meshIndexCount,Flags);
                _mesh.subMeshCount=2;
                _mesh.SetSubMesh(0,new SubMeshDescriptor(0,_render.OuterTriangles.Count,MeshTopology.Triangles)
                { firstVertex=0,vertexCount=count,bounds=_computedBounds },Flags);
                _mesh.SetSubMesh(1,new SubMeshDescriptor(_render.OuterTriangles.Count,_cutIndexCount,MeshTopology.Triangles)
                { firstVertex=0,vertexCount=count,bounds=_computedBounds },Flags);
            }
            if(_gpu) { _mesh.bounds=_computedBounds; _mesh.UploadMeshData(false); AcquireGpuMeshView(); RunGpuDrawing(); }
            CutProfiling.Count(CutCounter.EstimatedMeshBytes,56L*count+4L*_meshIndexCount);
            if(!_gpu) using(CutProfiling.Measure(CutPhase.DrawBounds)) _mesh.bounds=_computedBounds;
            _renderVersion=_render.Version;
            _organ.PreparedSurfaceUploaded();
        }
        private static Mat3 Linear(Matrix4x4 m)=>new Mat3(m.m00,m.m01,m.m02,m.m10,m.m11,m.m12,m.m20,m.m21,m.m22);
        private static Vec3 Offset(Matrix4x4 m)=>new Vec3(m.m03,m.m13,m.m23);

        private void RunBatchedJobs()
        {
            using var profile=CutProfiling.Measure(CutPhase.DrawDeform);
            SoftBodyState state=_organ.Body.State;
            Grow(ref _positions,state.ParticleCount); Grow(ref _boundsMinMax,2);
            NativeArray<Vec3>.Copy(state.Positions,0,_positions,0,state.ParticleCount);
            Matrix4x4 m=SimToLocal,mn=m.inverse.transpose;
            JobHandle handle=new VolumetricOrganRenderJobs.CopyJob
            { Positions=_positions,CopyParticles=_copyParticles,DmInv=_dmInv,CopyWeight=_copyWeight,FInvT=_fInvT }.Schedule(_render.CopyCount,256);
            handle=new VolumetricOrganRenderJobs.ParticleJob
            { Used=_used,Start=_start,CopyList=_copyList,CopyWeight=_copyWeight,FInvT=_fInvT,ParticleF=_particleF }.Schedule(_usedCount,256,handle);
            handle=new VolumetricOrganRenderJobs.PackedVertexJob
            {
                Positions=_positions,Particles=_particles,Weights=_weights,RestNormals=_restNormalsSim,VertexCopy=_vertexCopy,
                FInvT=_fInvT,ParticleF=_particleF,ToLocal=Linear(m),ToLocalOffset=Offset(m),NormalToLocal=Linear(mn),Output=_deformedVertices
            }.Schedule(_render.VertexCount,512,handle);
            handle=new VolumetricOrganRenderJobs.PackedCutNormalJob
            { CutTriangles=_cutTriangles,CutIndexCount=_cutIndexCount,Vertices=_deformedVertices }.Schedule(handle);
            handle=new VolumetricOrganRenderJobs.BoundsJob
            { Vertices=_deformedVertices,Count=_render.VertexCount,MinMax=_boundsMinMax }.Schedule(handle);
            handle.Complete();
            _computedBounds=new Bounds(); _computedBounds.SetMinMax(_boundsMinMax[0],_boundsMinMax[1]);
        }
        private void DisposeBatchedData()
        {
            void Dispose<T>(ref NativeArray<T> array) where T:struct { if(array.IsCreated) array.Dispose(); array=default; }
            Dispose(ref _copyRecords); Dispose(ref _csrCounts); Dispose(ref _csrSlots); Dispose(ref _csrUsedCount);
            Dispose(ref _meshIndices); Dispose(ref _deformedVertices); Dispose(ref _staticVertices); Dispose(ref _boundsMinMax);
        }
    }
}
