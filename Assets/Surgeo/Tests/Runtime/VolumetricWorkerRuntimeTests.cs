using System.Collections;
using NUnit.Framework;
using Surgeo.Core;
using Surgeo.Core.Deformable;
using Surgeo.Core.Geometry;
using Surgeo.Core.Tissue;
using Surgeo.Runtime;
using UnityEngine;
using UnityEngine.TestTools;

namespace Surgeo.Tests
{
    public class VolumetricWorkerRuntimeTests
    {
        private GameObject _go;
        private Mesh _source;
        private GameObject _tool;
        [TearDown] public void Cleanup()
        {
            if(_go!=null) Object.Destroy(_go);
            if(_source!=null) Object.Destroy(_source);
            if(_tool!=null) Object.Destroy(_tool);
        }
        private VolumetricOrganBody Organ()
        {
            _go=new GameObject("worker runtime test"); _go.SetActive(false);
            _source=CoreConvert.ToUnityMesh(ProceduralMeshes.IcoSphere(.014f,2,"worker test"));
            _go.AddComponent<MeshFilter>(); _go.AddComponent<MeshRenderer>();
            var body=_go.AddComponent<SoftBodyObject>();
            body.SimulateWhenInvisible=false; body.CollisionLayers=0;
            var organ=_go.AddComponent<VolumetricOrganBody>();
            organ.SurfaceMesh=_source; organ.BuildOnStart=false; organ.BackgroundCutting=true;
            _go.SetActive(true); organ.Build(); return organ;
        }
        private static BladeSweep Sweep(float x) => BladeSweep.FromSegments(new Vec3(x,.02f,0),new Vec3(x,-.02f,0),new Vec3(x+.002f,.02f,0),new Vec3(x+.002f,-.02f,0),1f/60f);
        [UnityTest]
        public IEnumerator UncutOrganResetsToRestWithoutRebuildAndCutOrganDoesNot()
        {
            var organ=Organ(); yield return null;
            var model=organ.Model; var state=organ.Body.State;
            Assert.IsTrue(organ.IsUncut);
            state.Positions[0]=state.Positions[0]+new Vec3(.003f,0,0);
            Assert.IsTrue(organ.ResetUncut());
            Assert.AreSame(model,organ.Model); Assert.AreSame(state,organ.Body.State);
            Assert.Less(Vec3.Distance(state.Positions[0],state.RestPositions[0]),1e-6f);
            organ.Body.ApplyCut(Sweep(0f),out _);
            Assert.IsFalse(organ.IsUncut); Assert.IsFalse(organ.ResetUncut());
            int deadline=Time.frameCount+600;
            while(organ.CuttingPending) { Assert.Less(Time.frameCount,deadline); yield return null; }
            organ.Build();
            Assert.IsTrue(organ.IsUncut);
        }
        [UnityTest]
        public IEnumerator QueuedRequestsCompleteInOrderAndUploadPreparedSurface()
        {
            var organ=Organ(); int completed=0,acceptedCuts=0; long previous=0;
            organ.Body.CutCommitted+=(body,result)=>
            {
                Assert.Greater(result.RequestId,previous); previous=result.RequestId; completed++;
                Assert.IsFalse(result.Pending); if(result.DidCut) acceptedCuts++;
            };
            int before=organ.Body.State.ParticleCount;
            for(int i=0;i<14;i++)
            {
                var sweep=Sweep(-.014f+i*.002f);
                Assert.IsFalse(organ.Body.ApplyCut(sweep,out var result)); Assert.IsTrue(result.Pending);
                Assert.IsFalse(result.DidCut);
            }
            Assert.AreEqual(before,organ.Body.State.ParticleCount);
            int deadline=Time.frameCount+600;
            while(organ.CuttingPending)
            {
                Assert.IsFalse(organ.CutWorkerFailed); Assert.Less(Time.frameCount,deadline);
                yield return null;
            }
            yield return null;
            Assert.AreEqual(14,completed); Assert.Greater(acceptedCuts,3);
            Assert.Greater(organ.TissueRenderer.TriangleCount(1),0);
            Assert.AreEqual(organ.TissueRenderer.Render.VertexCount,organ.TissueRenderer.Mesh.vertexCount);
            Assert.IsNull(organ.Model.Validate());
            // Physics still uses this same live state and its new constraints.
            var state=organ.Body.State;
            organ.Body.SimulateWhenInvisible=true;
            for(int i=0;i<3;i++) { SoftBodyManager.Instance.StepManually(1f/60f); yield return null; }
            Assert.AreSame(state,organ.Body.State); Assert.IsNull(organ.Model.Validate());
        }
        [UnityTest]
        public IEnumerator PublicationBudgetCompletesFifoDuringContinuouslyBusyFrames()
        {
            var organ=Organ(); organ.BudgetCutPublication=true;
            var manager=SoftBodyManager.Instance;
            var frame=typeof(SoftBodyManager).GetProperty("LastSimulationFrame");
            Assert.IsNotNull(frame);
            int completed=0,accepted=0; long previous=0;
            organ.Body.CutCommitted+=(body,result)=>
            {
                Assert.Greater(result.RequestId,previous); previous=result.RequestId; completed++;
                Assert.IsFalse(result.Pending); if(result.DidCut) accepted++;
            };
            for(int i=0;i<14;i++)
            {
                var sweep=Sweep(-.014f+i*.002f);
                organ.Body.ApplyCut(sweep,out var result); Assert.IsTrue(result.Pending);
            }
            int deadline=Time.frameCount+600;
            while(organ.CuttingPending)
            {
                // Force a busy-frame marker without moving the organ, so every ready geometry result
                // exercises the deferral deadline while the expected cutting geometry stays comparable.
                frame.SetValue(manager,Time.frameCount);
                organ.PumpCutWorker(); organ.PumpCutWorker();
                Assert.IsFalse(organ.CutWorkerFailed); Assert.Less(Time.frameCount,deadline);
                yield return null;
            }
            yield return null;
            Assert.AreEqual(14,completed); Assert.Greater(accepted,3);
            Assert.Greater(organ.DeferredCutPublications,0);
            Assert.AreEqual(organ.TissueRenderer.Render.VertexCount,organ.TissueRenderer.Mesh.vertexCount);
            Assert.IsNull(organ.Model.Validate());
            organ.Build(); Assert.AreEqual(0,organ.DeferredCutPublications);
        }
        [UnityTest]
        public IEnumerator PhysicalToolAndCuttableReportCommittedIncisions()
        {
            var organ=Organ(); var cuttable=_go.AddComponent<CuttableObject>();
            _tool=new GameObject("worker test scalpel"); var tool=_tool.AddComponent<ScalpelTool>(); tool.RequireHeld=false;
            SoftBodyLookup.Invalidate();
            int toolEvents=0,tissueEvents=0;
            tool.Cut+=evt=> { Assert.Greater(evt.RequestId,0); Assert.AreEqual(tool.ToolId,evt.ToolId); Assert.AreEqual(5,evt.Force); toolEvents++; };
            cuttable.Cut+=evt=>tissueEvents++;
            for(int i=0;i<14;i++) { var sweep=Sweep(-.014f+i*.002f); Assert.AreEqual(0,tool.ApplySweep(sweep,5)); }
            Assert.AreEqual(0,tool.CutCount); Assert.AreEqual(0,cuttable.CutCount);
            int deadline=Time.frameCount+600;
            while(organ.CuttingPending) { Assert.IsFalse(organ.CutWorkerFailed); Assert.Less(Time.frameCount,deadline); yield return null; }
            Assert.Greater(organ.CutCount,3);
            Assert.AreEqual(organ.CutCount,toolEvents); Assert.AreEqual(toolEvents,tissueEvents);
            Assert.AreEqual(toolEvents,tool.CutCount); Assert.AreEqual(tissueEvents,cuttable.CutCount);
        }
        [UnityTest]
        public IEnumerator TravelOnlyBurstDoesNotConsumeOneFramePerRequest()
        {
            var organ=Organ();
            int deadline=Time.frameCount+600;
            while(organ.CuttingPending) { Assert.Less(Time.frameCount,deadline); yield return null; }
            int completed=0; organ.Body.CutCommitted+=(body,result)=>completed++;
            for(int i=0;i<100;i++)
            {
                float x=-.01f+i*.000001f;
                var sweep=BladeSweep.FromSegments(new Vec3(x,.02f,0),new Vec3(x,-.02f,0),new Vec3(x+.000001f,.02f,0),new Vec3(x+.000001f,-.02f,0),1f/60f);
                organ.Body.ApplyCut(sweep,out var result); Assert.IsTrue(result.Pending);
            }
            int enqueued=Time.frameCount;
            while(organ.CuttingPending) { Assert.Less(Time.frameCount-enqueued,3); yield return null; }
            Assert.AreEqual(100,completed); Assert.AreEqual(0,organ.CutCount);
        }
        [UnityTest]
        public IEnumerator RebuildCancelsPendingCommandsFromThePreviousModel()
        {
            var organ=Organ();
            for(int i=0;i<10;i++) { var sweep=Sweep(-.01f+i*.002f); organ.Body.ApplyCut(sweep,out _); }
            var previous=organ.Model;
            organ.Build(); var current=organ.Model;
            Assert.AreNotSame(previous,current);
            for(int i=0;i<6;i++) yield return null;
            Assert.AreEqual(0,organ.CutCount); Assert.IsNull(current.Validate());
            Assert.IsTrue(organ.BackgroundCuttingActive);
        }
    }
}
