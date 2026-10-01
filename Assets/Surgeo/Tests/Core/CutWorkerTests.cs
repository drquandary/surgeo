using System;
using System.Diagnostics;
using System.Threading;
using NUnit.Framework;
using Surgeo.Core;
using Surgeo.Core.Deformable;
using Surgeo.Core.Geometry;
using Surgeo.Core.Tissue;

namespace Surgeo.Tests
{
#if !UNITY_5_3_OR_NEWER
    [NonParallelizable]
#endif
    public class CutWorkerTests
    {
        private static VolumetricOrganModel Make()
        {
            var spec=VolumetricOrganSpec.Kidney();
            var m=VolumetricOrganModel.Build(ProceduralMeshes.IcoSphere(.014f,2,"worker parity"),spec,out var asset);
            m.Attach(SoftBodyState.FromAsset(asset,MaterialPresetData.ByName(spec.Preset)));
            return m;
        }
        private static VolumetricOrganRender Render(VolumetricOrganModel m)
        { var r=new VolumetricOrganRender(m); r.RebuildAll(); r.Assemble(); return r; }
        private static void Until(Func<bool> condition)
        {
            var clock=Stopwatch.StartNew();
            while(!condition()) { if(clock.Elapsed.TotalSeconds>15) Assert.Fail("Cut worker timeout"); Thread.Sleep(1); }
        }
        private static void Same(VolumetricOrganModel expected,VolumetricOrganModel actual)
        {
            Assert.IsNull(actual.Validate()); Assert.AreEqual(expected.Mesh.CheckConformity(),actual.Mesh.CheckConformity());
            Assert.AreEqual(expected.Mesh.TetSlotCount,actual.Mesh.TetSlotCount);
            Assert.AreEqual(expected.Mesh.CutEdgeCount,actual.Mesh.CutEdgeCount);
            Assert.AreEqual(expected.State.ParticleCount,actual.State.ParticleCount);
            for(int t=0;t<expected.Mesh.TetSlotCount;t++)
            {
                Assert.AreEqual(expected.Mesh.IsAlive(t),actual.Mesh.IsAlive(t));
                for(int k=0;k<4;k++) Assert.AreEqual(expected.Mesh.Node(t,k),actual.Mesh.Node(t,k));
                if(!expected.Mesh.IsAlive(t)) continue;
                var x=expected.Mesh.Copies(t); var y=actual.Mesh.Copies(t);
                Assert.AreEqual(x.Count,y.Count);
                for(int i=0;i<x.Count;i++)
                {
                    Assert.AreEqual(x[i].Id,y[i].Id); Assert.AreEqual(x[i].Real,y[i].Real); Assert.AreEqual(x[i].Frac,y[i].Frac);
                    for(int k=0;k<4;k++) Assert.AreEqual(x[i].P[k],y[i].P[k]);
                }
            }
            for(int p=0;p<expected.State.ParticleCount;p++)
            {
                Assert.AreEqual(expected.State.Positions[p],actual.State.Positions[p],"position "+p);
                Assert.AreEqual(expected.State.Velocities[p],actual.State.Velocities[p],"velocity "+p);
                Assert.AreEqual(expected.State.InvMass[p],actual.State.InvMass[p],"mass "+p);
                Assert.AreEqual(expected.SideOf(p,Vec3.Zero,new Vec3(1,0,0)),actual.SideOf(p,Vec3.Zero,new Vec3(1,0,0)));
            }
            Assert.AreEqual(expected.State.Distance.Count,actual.State.Distance.Count);
            for(int i=0;i<expected.State.Distance.Count;i++) Assert.AreEqual(expected.State.Distance.Items[i],actual.State.Distance.Items[i]);
            Assert.AreEqual(expected.State.Volume.Count,actual.State.Volume.Count);
            for(int i=0;i<expected.State.Volume.Count;i++) Assert.AreEqual(expected.State.Volume.Items[i],actual.State.Volume.Items[i]);
        }

        [TestCase(false)]
        [TestCase(true)]
        public void WorkerMatchesSynchronousGeometryConstraintsAndSurfaceThroughResets(bool nativeGeometry)
        {
            var reference=Make(); var live=Make();
            // Starting a worker on an already-cut body must retain its accumulated masses and constraint owners.
            for(int i=0;i<3;i++)
            {
                float x=-.012f+i*.003f;
                var seed=BladeSweep.FromSegments(new Vec3(x,.02f,.005f),new Vec3(x,.005f,.005f),new Vec3(x+.003f,.02f,.005f),new Vec3(x+.003f,.005f,.005f),1f/60f);
                reference.Cut(seed,new VolumetricCutResult()); live.Cut(seed,new VolumetricCutResult());
            }
            var a=Render(reference); var b=Render(live);
            using(var worker=new VolumetricCutWorker(live,kernels:nativeGeometry ? CutGeometryKernels.Portable() : null))
            {
                Until(()=>worker.IsIdle||worker.IsFaulted);
                var result=new VolumetricCutResult();
                for(int stroke=0;stroke<3;stroke++)
                {
                    for(int step=0;step<18;step++)
                    {
                        float x=-.018f+step*.002f;
                        Vec3 b0=stroke==2 ? new Vec3(0,.02f,x) : new Vec3(x,.02f,0);
                        Vec3 b1=stroke==2 ? new Vec3(0,.02f,x+.002f) : new Vec3(x+.002f,.02f,0);
                        float tip=stroke==0 ? .005f : -.02f;
                        var sweep=BladeSweep.FromSegments(b0,new Vec3(b0.x,tip,b0.z),b1,new Vec3(b1.x,tip,b1.z),1f/60f);
                        int before=live.State.ParticleCount;
                        bool expected=reference.Cut(sweep,result);
                        Assert.IsTrue(worker.TrySubmit(step+stroke*100,sweep));
                        Assert.IsFalse(worker.TrySubmit(999,sweep),"must not advance uncommitted IDs");
                        Until(()=>worker.IsReady||worker.IsFaulted);
                        Assert.AreEqual(before,live.State.ParticleCount,"worker modified live state before commit");
                        Assert.IsTrue(worker.TryCommit(b,out var completion));
                        Assert.AreEqual(expected,completion.Result.Cut);
                        Assert.GreaterOrEqual(completion.SurfaceSyncMilliseconds,0);
                        Assert.GreaterOrEqual(completion.SurfaceAssembleMilliseconds,0);
                        Assert.GreaterOrEqual(completion.SurfaceCaptureMilliseconds,0);
                        Assert.That(completion.SurfaceMilliseconds,Is.EqualTo(completion.SurfaceSyncMilliseconds+completion.SurfaceAssembleMilliseconds+completion.SurfaceCaptureMilliseconds).Within(1e-8));
                        if(a.Sync()) a.Assemble();
                        Same(reference,live);
                        Assert.AreEqual(a.VertexCount,b.VertexCount); Assert.AreEqual(a.CopyCount,b.CopyCount);
                        CollectionAssert.AreEqual(a.OuterTriangles,b.OuterTriangles); CollectionAssert.AreEqual(a.CutTriangles,b.CutTriangles);
                        Assert.AreEqual(a.CheckPieces(),b.CheckPieces());
                        for(int v=0;v<a.VertexCount;v++) Assert.AreEqual(a.RestPositions[v],b.RestPositions[v]);
                        for(int v=0;v<a.VertexCount*4;v++)
                        { Assert.AreEqual(a.Weights[v],b.Weights[v],"binding weight "+v); Assert.AreEqual(a.Particles[v],b.Particles[v]); }
                        for(int slot=0;slot<a.CopyCount;slot++) if(a.CopyRef[slot].IsValid)
                            Assert.AreEqual(a.CopyDmInv[slot],b.CopyDmInv[slot],"rest inverse "+slot);
                    }
                    reference.ResetBlade();
                    Assert.IsTrue(worker.TrySubmit(99+stroke*100,default,true));
                    Until(()=>worker.IsReady||worker.IsFaulted); Assert.IsTrue(worker.TryCommit(b,out _));
                    if(a.Sync()) a.Assemble(); Same(reference,live);
                }
            }
            // Releasing the worker restores derived indices for the synchronous path.
            reference.ResetBlade(); live.ResetBlade(); Same(reference,live);
            a.RebuildAll(); a.Assemble(); if(b.Sync()) b.Assemble();
            Assert.AreEqual(a.CheckPieces(),b.CheckPieces());
            StringAssert.Contains("boundary copies without a piece 0",b.CheckPieces());
            StringAssert.Contains("stale pieces 0",b.CheckPieces());
        }

        [Test]
        public void TravelOnlyRequestsCanBeAcknowledgedWithoutWorkerRoundTrips()
        {
            var reference=Make(); var live=Make(); var drawing=Render(live); var travel=live.CaptureBladeTravel();
            var result=new VolumetricCutResult(); int gathered=0;
            using(var worker=new VolumetricCutWorker(live))
            {
                Until(()=>worker.IsIdle||worker.IsFaulted);
                for(int i=0;i<150;i++)
                {
                    // Small steps, a discontinuous jump, then a reset exercise exactly the original gate.
                    if(i==100) { reference.ResetBlade(); travel.HasAnchor=false; worker.TrySubmit(i,default,true); Until(()=>worker.IsReady||worker.IsFaulted); worker.TryCommit(drawing,out _); }
                    float x=i<75 ? -.012f+i*.00012f : -.012f+(i-75)*.00012f;
                    var sweep=BladeSweep.FromSegments(new Vec3(x,.02f,0),new Vec3(x,-.02f,0),new Vec3(x+.00012f,.02f,0),new Vec3(x+.00012f,-.02f,0),1f/60f);
                    bool expected=reference.Cut(sweep,result);
                    if(travel.Prepare(sweep,live.Spec.MinCutAdvance,out var prepared,out _))
                    {
                        Assert.IsTrue(worker.TrySubmit(i,prepared,travelPrepared:true));
                        Until(()=>worker.IsReady||worker.IsFaulted); Assert.IsTrue(worker.TryCommit(drawing,out var done));
                        Assert.AreEqual(expected,done.Result.Cut);
                    }
                    else { gathered++; Assert.IsFalse(expected); live.CommitGatheredBladeTravel(travel,1f/60f); }
                    Same(reference,live);
                }
            }
            Assert.Greater(gathered,100);
        }

        [Test]
        public void CommitUsesCurrentParentsAndPreservesAttachmentsAndPinning()
        {
            var live=Make(); var drawing=Render(live);
            using(var worker=new VolumetricCutWorker(live))
            {
                Until(()=>worker.IsIdle||worker.IsFaulted);
                int before=live.State.ParticleCount;
                var sweep=BladeSweep.FromSegments(new Vec3(-.012f,.02f,0),new Vec3(-.012f,.006f,0),new Vec3(.012f,.02f,0),new Vec3(.012f,.006f,0),1f/60f);
                Assert.IsTrue(worker.TrySubmit(1,sweep));
                Until(()=>worker.IsReady||worker.IsFaulted);
                Vec3 shift=new Vec3(.12f,.03f,-.07f),velocity=new Vec3(.2f,-.1f,.05f);
                for(int p=0;p<before;p++) { live.State.Positions[p]+=shift; live.State.Velocities[p]=velocity; }
                live.State.Flags[0]|=ParticleFlags.Pinned; live.State.InvMass[0]=0;
                live.State.AddAttachment(1,live.State.Positions[1],.001f,1,123);
                Assert.IsTrue(worker.TryCommit(drawing,out _));
                Assert.Greater(live.State.ParticleCount,before);
                Assert.AreEqual(1,live.State.Attachments.Count); Assert.AreEqual(123,live.State.Attachments.Items[0].Owner);
                Assert.AreEqual(0,live.State.InvMass[0]); Assert.IsNull(live.Validate());
                for(int p=0;p<live.State.ParticleCount;p++)
                {
                    Assert.Less(Vec3.Distance(live.State.Positions[p],live.State.RestPositions[p]+shift),1e-6f,"stale pose overwrote moving tissue");
                    if(live.State.InvMass[p]>0) Assert.Less(Vec3.Distance(live.State.Velocities[p],velocity),1e-5f);
                }
            }
        }

        [Test]
        public void StaleTopologyIsRejectedBeforeLiveMutationAndDisposeDropsOldResult()
        {
            var live=Make(); var drawing=Render(live);
            var sweep=BladeSweep.FromSegments(new Vec3(-.005f,.02f,0),new Vec3(-.005f,-.02f,0),new Vec3(.005f,.02f,0),new Vec3(.005f,-.02f,0),1f/60f);
            using(var worker=new VolumetricCutWorker(live))
            {
                Until(()=>worker.IsIdle||worker.IsFaulted); Assert.IsTrue(worker.TrySubmit(1,sweep));
                Until(()=>worker.IsReady||worker.IsFaulted);
                int particles=live.State.ParticleCount,tets=live.Mesh.TetSlotCount;
                live.State.Distance.Add(live.State.Distance.Items[0]);
                Assert.Throws<InvalidOperationException>(()=>worker.TryCommit(drawing,out _));
                Assert.AreEqual(particles,live.State.ParticleCount); Assert.AreEqual(tets,live.Mesh.TetSlotCount);
            }
            live=Make(); drawing=Render(live);
            var discarded=new VolumetricCutWorker(live);
            Until(()=>discarded.IsIdle||discarded.IsFaulted); discarded.TrySubmit(2,sweep); discarded.Dispose();
            Assert.Throws<ObjectDisposedException>(()=>discarded.TryCommit(drawing,out _));
            Assert.IsNull(live.Validate());
        }
    }
}
