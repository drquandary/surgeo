using System;
using Surgeo.Core;
using Unity.Burst;
using Unity.Collections;
using Unity.Jobs;
using Unity.Mathematics;
using UnityEngine;
using UnityEngine.Rendering;

namespace Surgeo.Runtime
{
    public sealed partial class VolumetricOrganRenderer
    {
        [Tooltip("Windows compute deformation. Physics and cutting remain on the CPU; rebuild the organ after changing this setting.")]
        public bool GpuDeformation;
        public bool GpuDeformationActive => _gpu;
        private bool _gpu;
        private ComputeShader _gpuShader;
        private int _gpuCopyKernel,_gpuParticleKernel,_gpuVertexKernel,_gpuNormalKernel;
        private GraphicsBuffer _gpuPositions,_gpuCopyParticles,_gpuDmInv,_gpuCopyWeight,_gpuCopyF;
        private GraphicsBuffer _gpuUsed,_gpuStart,_gpuCopyList,_gpuParticleF;
        private GraphicsBuffer _gpuParticles,_gpuWeights,_gpuRestNormals,_gpuVertexCopy;
        private GraphicsBuffer _gpuCutHead,_gpuCutNext,_gpuCutTriangles,_gpuMeshView;
        private NativeArray<int> _cutHeadNative,_cutNextNative;
        private NativeArray<Vec3> _gpuRestParticles;
        private NativeArray<Vector3> _gpuBindingBounds;
        private NativeArray<float> _gpuMaxWeight;
        private int _gpuRestParticleVersion=int.MinValue;

        private void ConfigureGpuDrawing()
        {
            DisposeGpuDrawing();
            bool windows=Application.platform==RuntimePlatform.WindowsPlayer || Application.platform==RuntimePlatform.WindowsEditor;
            bool requested=GpuDeformation || SurgeoCommandLine.Has("-surgeo-gpu-deformation");
            if(!_batched || !requested || !windows || !SystemInfo.supportsComputeShaders ||
                SurgeoCommandLine.Has("-surgeo-reference-deformation")) return;
            var source=Resources.Load<ComputeShader>("Surgeo/VolumetricDeform");
            if(source==null) { Debug.LogWarning("Surgeo: GPU deformation shader unavailable; using CPU drawing.",this); return; }
            _gpuShader=Instantiate(source);
            _gpuCopyKernel=_gpuShader.FindKernel("CopyMatrices");
            _gpuParticleKernel=_gpuShader.FindKernel("ParticleMatrices");
            _gpuVertexKernel=_gpuShader.FindKernel("DeformVertices");
            _gpuNormalKernel=_gpuShader.FindKernel("CutNormals");
            _gpu=true;
            _mesh.vertexBufferTarget|=GraphicsBuffer.Target.Raw;
            Debug.Log("Surgeo: GPU mesh deformation enabled for '"+name+"'; CPU physics retained.",this);
        }

        private static void GpuGrow(ref GraphicsBuffer buffer,int count,int stride)
        {
            count=Math.Max(16,count);
            if(buffer!=null && buffer.count>=count) return;
            buffer?.Dispose();
            buffer=new GraphicsBuffer(GraphicsBuffer.Target.Structured,Mathf.NextPowerOfTwo(count),stride);
        }
        private static void GpuUpload<T>(ref GraphicsBuffer buffer,NativeArray<T> data,int count,int stride) where T:struct
        {
            GpuGrow(ref buffer,count,stride);
            if(count>0) buffer.SetData(data,0,0,count);
        }

        private void UploadGpuTopology()
        {
            int copies=_render.CopyCount,vertices=_render.VertexCount,particles=_organ.Body.State.ParticleCount;
            GpuGrow(ref _gpuPositions,particles,12);
            GpuUpload(ref _gpuCopyParticles,_copyParticles,4*copies,4);
            GpuUpload(ref _gpuDmInv,_dmInv,copies,36);
            GpuUpload(ref _gpuCopyWeight,_copyWeight,copies,4);
            GpuGrow(ref _gpuCopyF,copies,36);
            GpuUpload(ref _gpuUsed,_used,_usedCount,4);
            GpuUpload(ref _gpuStart,_start,_usedCount+1,4);
            GpuUpload(ref _gpuCopyList,_copyList,4*copies,4);
            GpuGrow(ref _gpuParticleF,particles,36);
            GpuUpload(ref _gpuParticles,_particles,4*vertices,4);
            GpuUpload(ref _gpuWeights,_weights,4*vertices,4);
            GpuUpload(ref _gpuRestNormals,_restNormalsSim,vertices,12);
            GpuUpload(ref _gpuVertexCopy,_vertexCopy,vertices,4);
            Grow(ref _cutHeadNative,vertices); Grow(ref _cutNextNative,_cutIndexCount);
            for(int v=0;v<vertices;v++) _cutHeadNative[v]=-1;
            for(int entry=0;entry<_cutIndexCount;entry++)
            {
                int v=_cutTriangles[entry];
                _cutNextNative[entry]=_cutHeadNative[v]; _cutHeadNative[v]=entry;
            }
            GpuUpload(ref _gpuCutHead,_cutHeadNative,vertices,4);
            GpuUpload(ref _gpuCutNext,_cutNextNative,_cutIndexCount,4);
            GpuUpload(ref _gpuCutTriangles,_cutTriangles,_cutIndexCount,4);
            UploadGpuRestParticles();
            Grow(ref _gpuBindingBounds,2); Grow(ref _gpuMaxWeight,3);
            new GpuBindingBoundsJob { RestParticles=_gpuRestParticles,Particles=_particles,Weights=_weights,
                VertexCount=vertices,Bounds=_gpuBindingBounds,MaxWeight=_gpuMaxWeight }.Schedule().Complete();
            SetGpuBounds();

            void Bind(int kernel,string name,GraphicsBuffer buffer)=>_gpuShader.SetBuffer(kernel,name,buffer);
            Bind(_gpuCopyKernel,"_Positions",_gpuPositions); Bind(_gpuCopyKernel,"_CopyParticles",_gpuCopyParticles);
            Bind(_gpuCopyKernel,"_DmInv",_gpuDmInv); Bind(_gpuCopyKernel,"_CopyWeight",_gpuCopyWeight); Bind(_gpuCopyKernel,"_CopyF",_gpuCopyF);
            Bind(_gpuParticleKernel,"_Used",_gpuUsed); Bind(_gpuParticleKernel,"_Start",_gpuStart); Bind(_gpuParticleKernel,"_CopyList",_gpuCopyList);
            Bind(_gpuParticleKernel,"_CopyWeight",_gpuCopyWeight); Bind(_gpuParticleKernel,"_CopyF",_gpuCopyF); Bind(_gpuParticleKernel,"_ParticleF",_gpuParticleF);
            Bind(_gpuVertexKernel,"_Positions",_gpuPositions); Bind(_gpuVertexKernel,"_Particles",_gpuParticles); Bind(_gpuVertexKernel,"_Weights",_gpuWeights);
            Bind(_gpuVertexKernel,"_RestNormals",_gpuRestNormals); Bind(_gpuVertexKernel,"_VertexCopy",_gpuVertexCopy);
            Bind(_gpuVertexKernel,"_CopyF",_gpuCopyF); Bind(_gpuVertexKernel,"_ParticleF",_gpuParticleF);
            Bind(_gpuNormalKernel,"_CutHead",_gpuCutHead); Bind(_gpuNormalKernel,"_CutNext",_gpuCutNext); Bind(_gpuNormalKernel,"_CutTriangles",_gpuCutTriangles);
            _gpuShader.SetInt("_CopyCount",copies); _gpuShader.SetInt("_UsedCount",_usedCount); _gpuShader.SetInt("_VertexCount",vertices);
        }

        private void UploadGpuRestParticles()
        {
            var state=_organ.Body.State;
            Grow(ref _gpuRestParticles,state.ParticleCount);
            NativeArray<Vec3>.Copy(state.RestPositions,0,_gpuRestParticles,0,state.ParticleCount);
            _gpuRestParticleVersion=state.ParticleVersion;
        }
        private void SetGpuBounds()
        {
            // A vertex is sum(w_i * position_i). Signed displacement intervals retain translations; their radius
            // times sum(abs(w_i)) also bounds negative barycentric weights. No GPU readback is needed.
            var state=_organ.Body.State; Vector3 deltaLo=Vector3.zero,deltaHi=Vector3.zero;
            for(int p=0;p<state.ParticleCount;p++)
            {
                Vec3 delta=state.Positions[p]-_gpuRestParticles[p];
                Vector3 value=new Vector3(delta.x,delta.y,delta.z);
                if(p==0) deltaLo=deltaHi=value;
                else { deltaLo=Vector3.Min(deltaLo,value); deltaHi=Vector3.Max(deltaHi,value); }
            }
            Vector3 lo=_gpuBindingBounds[0],hi=_gpuBindingBounds[1];
            Vector3 mid=(deltaLo+deltaHi)*.5f,radius=(deltaHi-deltaLo)*.5f;
            float guard=1e-5f*(1f+Math.Max(lo.magnitude,hi.magnitude)+Math.Max(deltaLo.magnitude,deltaHi.magnitude)*_gpuMaxWeight[0]);
            Vector3 pad=radius*_gpuMaxWeight[0]+Vector3.one*guard;
            Vector3 shiftA=mid*_gpuMaxWeight[1],shiftB=mid*_gpuMaxWeight[2];
            lo+=Vector3.Min(shiftA,shiftB)-pad; hi+=Vector3.Max(shiftA,shiftB)+pad;
            Vector3 center=(lo+hi)*.5f,extents=(hi-lo)*.5f;
            Matrix4x4 m=SimToLocal;
            Vector3 transformedExtents=new Vector3(
                Math.Abs(m.m00)*extents.x+Math.Abs(m.m01)*extents.y+Math.Abs(m.m02)*extents.z,
                Math.Abs(m.m10)*extents.x+Math.Abs(m.m11)*extents.y+Math.Abs(m.m12)*extents.z,
                Math.Abs(m.m20)*extents.x+Math.Abs(m.m21)*extents.y+Math.Abs(m.m22)*extents.z);
            _computedBounds=new Bounds(m.MultiplyPoint3x4(center),2f*transformedExtents);
        }

        private void AcquireGpuMeshView()
        {
            _gpuMeshView?.Dispose(); _gpuMeshView=null;
            if(_render.VertexCount==0) return;
            if(_mesh.GetVertexBufferStride(0)!=24 || _mesh.GetVertexAttributeOffset(VertexAttribute.Normal)!=12)
                throw new InvalidOperationException("Surgeo GPU deformation requires a 24-byte position/normal stream.");
            _gpuMeshView=_mesh.GetVertexBuffer(0);
            _gpuShader.SetBuffer(_gpuVertexKernel,"_Vertices",_gpuMeshView);
            _gpuShader.SetBuffer(_gpuNormalKernel,"_Vertices",_gpuMeshView);
        }
        private void RunGpuDrawing()
        {
            using var profile=CutProfiling.Measure(CutPhase.DrawDeform);
            var state=_organ.Body.State;
            Grow(ref _positions,state.ParticleCount);
            NativeArray<Vec3>.Copy(state.Positions,0,_positions,0,state.ParticleCount);
            bool grow=_gpuPositions==null || _gpuPositions.count<state.ParticleCount;
            GpuUpload(ref _gpuPositions,_positions,state.ParticleCount,12);
            if(grow)
            {
                _gpuShader.SetBuffer(_gpuCopyKernel,"_Positions",_gpuPositions);
                _gpuShader.SetBuffer(_gpuVertexKernel,"_Positions",_gpuPositions);
            }
            if(state.ParticleVersion!=_gpuRestParticleVersion) UploadGpuRestParticles();
            SetGpuBounds();
            using(CutProfiling.Measure(CutPhase.DrawBounds)) _mesh.bounds=_computedBounds;
            Matrix4x4 m=SimToLocal,n=m.inverse.transpose;
            _gpuShader.SetVector("_ToLocal0",m.GetRow(0)); _gpuShader.SetVector("_ToLocal1",m.GetRow(1)); _gpuShader.SetVector("_ToLocal2",m.GetRow(2));
            _gpuShader.SetVector("_Normal0",n.GetRow(0)); _gpuShader.SetVector("_Normal1",n.GetRow(1)); _gpuShader.SetVector("_Normal2",n.GetRow(2));
            if(_render.CopyCount>0) _gpuShader.Dispatch(_gpuCopyKernel,(_render.CopyCount+127)/128,1,1);
            if(_usedCount>0) _gpuShader.Dispatch(_gpuParticleKernel,(_usedCount+127)/128,1,1);
            if(_render.VertexCount>0)
            {
                int groups=(_render.VertexCount+127)/128;
                _gpuShader.Dispatch(_gpuVertexKernel,groups,1,1);
                if(_cutIndexCount>0) _gpuShader.Dispatch(_gpuNormalKernel,groups,1,1);
            }
            CutProfiling.Count(CutCounter.EstimatedMeshBytes,12L*state.ParticleCount);
        }

        [BurstCompile]
        private struct GpuBindingBoundsJob:IJob
        {
            [ReadOnly] public NativeArray<Vec3> RestParticles;
            [ReadOnly] public NativeArray<int> Particles;
            [ReadOnly] public NativeArray<float> Weights;
            public int VertexCount;
            public NativeArray<Vector3> Bounds;
            public NativeArray<float> MaxWeight;
            public void Execute()
            {
                float3 lo=0,hi=0; float maximum=0,minSum=0,maxSum=0;
                for(int v=0;v<VertexCount;v++)
                {
                    int b=4*v; float w0=Weights[b],w1=Weights[b+1],w2=Weights[b+2],w3=Weights[b+3];
                    Vec3 a=RestParticles[Particles[b]],c=RestParticles[Particles[b+1]],d=RestParticles[Particles[b+2]],e=RestParticles[Particles[b+3]];
                    float3 value=new float3(a.x*w0+c.x*w1+d.x*w2+e.x*w3,a.y*w0+c.y*w1+d.y*w2+e.y*w3,a.z*w0+c.z*w1+d.z*w2+e.z*w3);
                    float sum=w0+w1+w2+w3;
                    if(v==0) { lo=hi=value; minSum=maxSum=sum; }
                    else { lo=math.min(lo,value); hi=math.max(hi,value); minSum=math.min(minSum,sum); maxSum=math.max(maxSum,sum); }
                    maximum=math.max(maximum,math.abs(w0)+math.abs(w1)+math.abs(w2)+math.abs(w3));
                }
                Bounds[0]=new Vector3(lo.x,lo.y,lo.z); Bounds[1]=new Vector3(hi.x,hi.y,hi.z);
                MaxWeight[0]=maximum; MaxWeight[1]=minSum; MaxWeight[2]=maxSum;
            }
        }

        private void DisposeGpuDrawing()
        {
            void Release(ref GraphicsBuffer buffer) { buffer?.Dispose(); buffer=null; }
            Release(ref _gpuMeshView); Release(ref _gpuPositions); Release(ref _gpuCopyParticles); Release(ref _gpuDmInv);
            Release(ref _gpuCopyWeight); Release(ref _gpuCopyF); Release(ref _gpuUsed); Release(ref _gpuStart); Release(ref _gpuCopyList);
            Release(ref _gpuParticleF); Release(ref _gpuParticles); Release(ref _gpuWeights); Release(ref _gpuRestNormals); Release(ref _gpuVertexCopy);
            Release(ref _gpuCutHead); Release(ref _gpuCutNext); Release(ref _gpuCutTriangles);
            void Dispose<T>(ref NativeArray<T> array) where T:struct { if(array.IsCreated) array.Dispose(); array=default; }
            Dispose(ref _cutHeadNative); Dispose(ref _cutNextNative); Dispose(ref _gpuRestParticles); Dispose(ref _gpuBindingBounds); Dispose(ref _gpuMaxWeight);
            if(_gpuShader!=null) { if(Application.isPlaying) Destroy(_gpuShader); else DestroyImmediate(_gpuShader); _gpuShader=null; }
            _gpu=false; _gpuRestParticleVersion=int.MinValue;
        }
    }
}
