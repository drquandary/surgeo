using System;
using System.Collections;
using System.Collections.Generic;
using NUnit.Framework;
using Surgeo.Core;
using Surgeo.Core.Deformable;
using Surgeo.Core.Geometry;
using Surgeo.Core.Tissue;
using Surgeo.Runtime;
using UnityEngine;
using UnityEngine.Rendering;
using UnityEngine.TestTools;
using Object=UnityEngine.Object;

namespace Surgeo.Tests
{
    public class BatchedCutGeometryRuntimeTests
    {
        private readonly List<GameObject> _objects=new List<GameObject>();
        private Mesh _source;
        private Mesh _detail;
        [TearDown] public void Cleanup()
        { foreach(var obj in _objects) if(obj!=null) Object.Destroy(obj); _objects.Clear(); if(_source!=null) Object.Destroy(_source); if(_detail!=null) Object.Destroy(_detail); }
        private VolumetricOrganBody Organ(bool batched,bool gpu=false,bool detail=false)
        {
            if(_source==null) _source=CoreConvert.ToUnityMesh(ProceduralMeshes.IcoSphere(.014f,2,"batch parity"));
            var go=new GameObject("batch parity "+batched); go.SetActive(false); _objects.Add(go);
            go.AddComponent<MeshFilter>(); go.AddComponent<MeshRenderer>();
            var body=go.AddComponent<SoftBodyObject>(); body.SimulateWhenInvisible=false; body.CollisionLayers=0;
            var renderer=go.AddComponent<VolumetricOrganRenderer>(); renderer.BatchedMeshUpload=batched; renderer.GpuDeformation=gpu;
            var organ=go.AddComponent<VolumetricOrganBody>(); organ.SurfaceMesh=_source; organ.BuildOnStart=false;
            if(detail)
            {
                if(_detail==null) _detail=CoreConvert.ToUnityMesh(ProceduralMeshes.IcoSphere(.019f,2,"GPU detail extrapolation"));
                organ.DetailMesh=_detail;
            }
            go.SetActive(true); organ.Build(); body.enabled=false;
            return organ;
        }
        [UnityTest]
        public IEnumerator GpuDeformationPreservesCutPositionsNormalsIndicesUvsAndCulling()
        { return CompareGpuThroughCuts(false); }

        [UnityTest]
        public IEnumerator GpuDeformationBoundsCoverNegativeDetailBindings()
        { return CompareGpuThroughCuts(true); }

        private IEnumerator CompareGpuThroughCuts(bool detail)
        {
            Assert.IsTrue(SystemInfo.supportsComputeShaders,"requires a real compute device");
            Assert.IsTrue(SystemInfo.supportsAsyncGPUReadback,"requires GPU readback for test validation only");
            var cpu=Organ(true,false,detail); var gpu=Organ(true,detail,detail);
            if(!detail)
            {
                Assert.IsFalse(gpu.TissueRenderer.GpuDeformationActive);
                gpu.TissueRenderer.GpuDeformation=true; gpu.Build();
            }
            Assert.IsFalse(cpu.TissueRenderer.GpuDeformationActive);
            Assert.IsTrue(gpu.TissueRenderer.GpuDeformationActive,"must exercise GPU drawing rather than silently falling back");
            cpu.Model.Mesh.GeometryKernels=gpu.Model.Mesh.GeometryKernels=BurstCutGeometry.Kernels;
            yield return null;
            bool negative=false; int cuts=0;
            for(int step=0;step<16;step++)
            {
                float x=-.014f+step*.002f;
                var sweep=BladeSweep.FromSegments(new Vec3(x,.02f,0),new Vec3(x,-.02f,0),new Vec3(x+.002f,.02f,0),new Vec3(x+.002f,-.02f,0),1f/60f);
                bool cut=cpu.Model.Cut(sweep,new VolumetricCutResult());
                Assert.AreEqual(cut,gpu.Model.Cut(sweep,new VolumetricCutResult())); if(cut) cuts++;
                for(int p=0;p<cpu.Body.State.ParticleCount;p++)
                {
                    Vec3 rest=cpu.Body.State.RestPositions[p];
                    Vec3 pose=new Vec3(rest.x*(1.03f+step*.0001f)+rest.y*.07f+.006f,rest.y*.94f-.004f,rest.z*1.02f+.003f);
                    cpu.Body.State.Positions[p]=gpu.Body.State.Positions[p]=pose;
                }
                cpu.transform.rotation=gpu.transform.rotation=Quaternion.Euler(11+step,17,6);
                cpu.transform.localScale=gpu.transform.localScale=new Vector3(1.1f,.9f,1.05f);
                cpu.TissueRenderer.Refresh(); gpu.TissueRenderer.Refresh();
                var a=cpu.TissueRenderer.Mesh; var b=gpu.TissueRenderer.Mesh;
                Assert.AreEqual(a.vertexCount,b.vertexCount);
                var drawn=new HashSet<int>();
                for(int sub=0;sub<2;sub++)
                {
                    int[] indices=a.GetTriangles(sub); CollectionAssert.AreEqual(indices,b.GetTriangles(sub));
                    foreach(int v in indices) drawn.Add(v);
                }
                foreach(int channel in new[]{0,2,3})
                {
                    var ua=new List<Vector4>(); var ub=new List<Vector4>(); a.GetUVs(channel,ua); b.GetUVs(channel,ub);
                    Assert.AreEqual(ua.Count,ub.Count);
                    for(int i=0;i<ua.Count;i++) Assert.That(Vector4.Distance(ua[i],ub[i]),Is.LessThan(1e-5f));
                }
                // The CPU copy of a GPU-owned stream contains rest attributes. Validate the actual GPU buffer,
                // rather than comparing Mesh.vertices and inadvertently certifying the wrong data.
                using(var view=b.GetVertexBuffer(0))
                {
                    var request=AsyncGPUReadback.Request(view,24*b.vertexCount,0);
                    double until=Time.realtimeSinceStartupAsDouble+10;
                    while(!request.done && Time.realtimeSinceStartupAsDouble<until) yield return null;
                    Assert.IsTrue(request.done,"GPU readback timed out"); Assert.IsFalse(request.hasError);
                    var output=request.GetData<VolumetricOrganRenderJobs.DeformedVertex>();
                    var positions=a.vertices; var normals=a.normals; float maxPosition=0,maxNormal=0;
                    for(int v=0;v<positions.Length;v++)
                    {
                        maxPosition=Math.Max(maxPosition,Vector3.Distance(positions[v],output[v].Position));
                        Assert.That(Vector3.Distance(positions[v],output[v].Position),Is.LessThan(1e-6f),"GPU position "+step+"/"+v+" expected "+positions[v].ToString("R")+" actual "+output[v].Position.ToString("R"));
                        Assert.IsTrue(b.bounds.Contains(output[v].Position),"GPU culling bound "+step+"/"+v);
                        if(drawn.Contains(v)) maxNormal=Math.Max(maxNormal,Vector3.Distance(normals[v],output[v].Normal));
                    }
                    Debug.Log("Surgeo GPU parity: position "+maxPosition.ToString("R")+", drawn normal "+maxNormal.ToString("R"));
                    Assert.That(maxNormal,Is.LessThan(1e-4f),"GPU drawn normal "+step);
                }
                foreach(float weight in gpu.TissueRenderer.Render.Weights) if(weight < -1e-6f) negative=true;
            }
            Assert.Greater(cuts,3,"exercise actual topology changes and buffer reuse");
            Assert.IsNull(cpu.Model.Validate()); Assert.IsNull(gpu.Model.Validate());
            if(detail) Assert.IsTrue(negative,"detail fixture must exercise negative barycentric weights");
        }
        [Test]
        public void CompiledDisplacementBoundsPreserveUsedParticlesAndNonfiniteFallback()
        {
            NativeCutGeometryTests.VerifyDisplacementBounds(BurstCutGeometry.Kernels);
        }
        [Test]
        public void CompiledRangeAllocatorPreservesFirstFitAndFreeRangeOrder()
        {
            NativeCutGeometryTests.VerifyRangeAllocation(BurstCutGeometry.Kernels);
        }
        [Test]
        public void CompiledHullMatchesReferenceGeometryAcrossScales()
        {
            var kernels=BurstCutGeometry.Kernels; var a=new SmallHull(); var b=new SmallHull();
            var random=new System.Random(9182);
            foreach(float scale in new[]{.0001f,.01f,1f}) for(int sample=0;sample<24;sample++)
            {
                var points=new List<Vec3>();
                for(int i=0;i<4+sample%7;i++) points.Add(new Vec3((float)random.NextDouble(),(float)random.NextDouble(),(float)random.NextDouble())*scale);
                Assert.AreEqual(a.Build(points,scale*1e-5f),b.Build(points,scale*1e-5f,kernels.Hull));
                Assert.That(b.Volume,Is.EqualTo(a.Volume).Within(Math.Max(1e-20,Math.Abs(a.Volume)*1e-6)));
                Assert.AreEqual(a.Faces.Count,b.Faces.Count);
                for(int i=0;i<a.Faces.Count;i++) CollectionAssert.AreEqual(a.Faces[i],b.Faces[i]);
            }
        }
        [UnityTest]
        public IEnumerator BatchedUploadPreservesSurfaceNormalsUvsIndicesAndBoundsThroughCuts()
        {
            var a=Organ(false); var b=Organ(true);
            b.Model.Mesh.GeometryKernels=BurstCutGeometry.Kernels;
            for(int step=0;step<16;step++)
            {
                if(step==4)
                {
                    var native=BurstCutGeometry.Kernels;
                    b.Model.Mesh.GeometryKernels=new CutGeometryKernels { Hull=native.Hull,Bindings=native.Bindings,Indices=native.Indices,
                        Allocation=native.Allocation,Displacement=native.Displacement,CacheDrawingIndices=false };
                }
                if(step==8) b.Model.Mesh.GeometryKernels=BurstCutGeometry.Kernels;
                float x=-.014f+step*.002f;
                var sweep=BladeSweep.FromSegments(new Vec3(x,.02f,0),new Vec3(x,-.02f,0),new Vec3(x+.002f,.02f,0),new Vec3(x+.002f,-.02f,0),1f/60f);
                Assert.AreEqual(a.Model.Cut(sweep,new VolumetricCutResult()),b.Model.Cut(sweep,new VolumetricCutResult()));
                // Includes ordinary updates, deformation, and a nonidentity renderer transform.
                for(int p=0;p<a.Body.State.ParticleCount;p++)
                {
                    Vec3 rest=a.Body.State.RestPositions[p];
                    Vec3 pose=new Vec3(rest.x*1.03f+rest.y*.07f,rest.y*.94f,rest.z*1.02f);
                    a.Body.State.Positions[p]=pose; b.Body.State.Positions[p]=pose;
                }
                a.transform.rotation=b.transform.rotation=Quaternion.Euler(11,17,6);
                a.transform.localScale=b.transform.localScale=new Vector3(1.1f,.9f,1.05f);
                a.TissueRenderer.Refresh(); b.TissueRenderer.Refresh();
                Compare(a.TissueRenderer.Mesh,b.TissueRenderer.Mesh);
                a.TissueRenderer.Refresh(); b.TissueRenderer.Refresh();
                Compare(a.TissueRenderer.Mesh,b.TissueRenderer.Mesh);
                yield return null;
            }
            Assert.IsNull(a.Model.Validate()); Assert.IsNull(b.Model.Validate());
        }
        private static void Compare(Mesh a,Mesh b)
        {
            Assert.AreEqual(a.vertexCount,b.vertexCount);
            var pa=a.vertices; var pb=b.vertices; var na=a.normals; var nb=b.normals;
            float maximumPosition=0,maximumNormal=0;
            for(int i=0;i<pa.Length;i++)
            {
                maximumPosition=Math.Max(maximumPosition,Vector3.Distance(pa[i],pb[i]));
                maximumNormal=Math.Max(maximumNormal,Vector3.Distance(na[i],nb[i]));
                Assert.That(Vector3.Distance(pa[i],pb[i]),Is.LessThan(1e-6f),"position "+i);
                Vector3 min=b.bounds.min-Vector3.one*1e-6f,max=b.bounds.max+Vector3.one*1e-6f;
                Assert.IsTrue(pb[i].x>=min.x && pb[i].y>=min.y && pb[i].z>=min.z && pb[i].x<=max.x && pb[i].y<=max.y && pb[i].z<=max.z,"bounds "+i);
            }
            // Native division can shift a bound position by an ULP. Flat normals on tiny cut triangles amplify it.
            // Keep a physical one-micrometre position bound and a normal-angle bound below 0.006 degrees.
            Debug.Log("Surgeo batch parity: maximum position "+maximumPosition.ToString("R")+", maximum normal vector difference "+maximumNormal.ToString("R"));
            Assert.That(maximumNormal,Is.LessThan(1e-4f));
            for(int sub=0;sub<2;sub++) CollectionAssert.AreEqual(a.GetTriangles(sub),b.GetTriangles(sub));
            foreach(int channel in new[]{0,2,3})
            {
                var ua=new List<Vector4>(); var ub=new List<Vector4>(); a.GetUVs(channel,ua); b.GetUVs(channel,ub);
                Assert.AreEqual(ua.Count,ub.Count);
                for(int i=0;i<ua.Count;i++) Assert.That(Vector4.Distance(ua[i],ub[i]),Is.LessThan(1e-5f),"UV "+channel+" "+i);
            }
        }
    }
}
