using System;
using System.Collections.Generic;
using NUnit.Framework;
using Surgeo.Core;
using Surgeo.Core.Deformable;
using Surgeo.Core.Geometry;
using Surgeo.Core.Tissue;

namespace Surgeo.Tests
{
    public class NativeCutGeometryTests
    {
        [Test]
        public void DrawingIndexCacheHandlesLateEnableAndBackendChanges()
        {
            VolumetricOrganModel Make()
            {
                var spec=VolumetricOrganSpec.Kidney();
                var model=VolumetricOrganModel.Build(ProceduralMeshes.IcoSphere(.014f,1,"late cache"),spec,out var asset);
                model.Attach(SoftBodyState.FromAsset(asset,MaterialPresetData.ByName(spec.Preset)));
                return model;
            }
            var reference=Make(); var candidate=Make();
            var a=new VolumetricOrganRender(reference); var b=new VolumetricOrganRender(candidate);
            var kernels=CutGeometryKernels.Portable(); var nativeIndices=kernels.Indices;
            a.RebuildAll(); b.RebuildAll(); a.Assemble(); b.Assemble();
            for(int step=0;step<12;step++)
            {
                candidate.Mesh.GeometryKernels=kernels;
                kernels.CacheDrawingIndices=step<4 || step>=8;
                kernels.Indices=step>=6 && step<8 ? null : nativeIndices;
                float x=-.014f+step*.0025f;
                var sweep=BladeSweep.FromSegments(new Vec3(x,.02f,0),new Vec3(x,-.02f,0),new Vec3(x+.0025f,.02f,0),new Vec3(x+.0025f,-.02f,0),1f/60f);
                Assert.AreEqual(reference.Cut(sweep,new VolumetricCutResult()),candidate.Cut(sweep,new VolumetricCutResult()));
                if(a.Sync()) a.Assemble(); if(b.Sync()) b.Assemble();
                Assert.AreEqual(a.VertexCount,b.VertexCount);
                CollectionAssert.AreEqual(a.OuterTriangles,b.OuterTriangles);
                CollectionAssert.AreEqual(a.CutTriangles,b.CutTriangles);
            }
            Assert.IsNull(reference.Validate()); Assert.IsNull(candidate.Validate());
        }
        [Test]
        public void RangeAllocatorPreservesSequentialFirstFitAndSurvivingRangeOrder()
        {
            VerifyRangeAllocation(CutGeometryKernels.Portable());
        }
        public static void VerifyRangeAllocation(CutGeometryKernels kernels)
        {
            var random=new Random(72311);
            for(int sample=0;sample<240;sample++)
            {
                int count=random.Next(0,80),requests=random.Next(0,160),position=0,allocated=0;
                var ranges=new NativeCutGeometry.AllocationRange[count];
                var expected=new List<(int start,int count)>();
                var sizes=new int[requests]; var actualStarts=new int[requests]; var expectedStarts=new int[requests];
                for(int i=0;i<count;i++)
                {
                    int size=random.Next(1,90);
                    ranges[i]=new NativeCutGeometry.AllocationRange { Start=position,Count=size };
                    expected.Add((position,size)); position+=size+random.Next(1,5);
                }
                for(int p=0;p<requests;p++)
                {
                    int size=sizes[p]=random.Next(1,100); expectedStarts[p]=-1;
                    for(int i=0;i<expected.Count;i++) if(expected[i].count>=size)
                    {
                        var range=expected[i]; expectedStarts[p]=range.start; allocated+=size;
                        if(range.count==size) expected.RemoveAt(i); else expected[i]=(range.start+size,range.count-size);
                        break;
                    }
                }
                Assert.AreEqual(allocated,kernels.Allocate(ranges,count,sizes,actualStarts,requests));
                CollectionAssert.AreEqual(expectedStarts,actualStarts);
                var surviving=new List<(int start,int count)>();
                foreach(var range in ranges) if(range.Count>0) surviving.Add((range.Start,range.Count));
                CollectionAssert.AreEqual(expected,surviving);
            }
            Assert.Throws<ArgumentException>(()=>kernels.Allocate(new NativeCutGeometry.AllocationRange[0],0,new[]{0},new int[1],1));
        }
        [Test]
        public void DisplacementBoundsPreserveUsedParticlesAndNonfiniteFallback()
        {
            VerifyDisplacementBounds(CutGeometryKernels.Portable());
        }
        public static void VerifyDisplacementBounds(CutGeometryKernels kernels)
        {
            var random=new Random(7783);
            for(int sample=0;sample<180;sample++)
            {
                int n=random.Next(4,240);
                var rest=new Vec3[n]; var posed=new Vec3[n]; var nodes=new int[n]; var uses=new int[n];
                for(int p=0;p<n;p++) rest[p]=new Vec3((float)random.NextDouble(),(float)random.NextDouble(),(float)random.NextDouble());
                for(int p=0;p<n;p++)
                {
                    nodes[p]=random.Next(n); uses[p]=random.Next(0,4);
                    posed[p]=rest[nodes[p]]+new Vec3((float)random.NextDouble()-.5f,(float)random.NextDouble()-.5f,(float)random.NextDouble()-.5f);
                }
                if(sample%3==0) posed[0]=new Vec3(float.NaN);
                if(sample%3==1) posed[0]=new Vec3(float.PositiveInfinity);
                Vec3 low=Vec3.PositiveInfinity,high=Vec3.NegativeInfinity; bool finite=true;
                for(int p=0;p<n;p++)
                {
                    if(uses[p]==0) continue;
                    Vec3 d=posed[p]-rest[nodes[p]];
                    if(!float.IsFinite(d.x+d.y+d.z)) { finite=false; break; }
                    low=Vec3.Min(low,d); high=Vec3.Max(high,d);
                }
                Assert.AreEqual(finite,kernels.Bounds(posed,rest,n,nodes,uses,n,out Vec3 actualLow,out Vec3 actualHigh));
                Assert.AreEqual(low,actualLow); Assert.AreEqual(high,actualHigh);
            }
        }
        [Test]
        public void NativeHullMatchesReferenceFacesWindingAndVolumeAcrossScales()
        {
            var random=new Random(19037);
            var native=new SmallHull(); var reference=new SmallHull();
            var kernels=CutGeometryKernels.Portable();
            foreach(float scale in new[]{.0001f,.001f,.05f,1f,20f})
            for(int sample=0;sample<100;sample++)
            {
                var points=new List<Vec3>();
                int count=4+sample%9;
                for(int i=0;i<count;i++) points.Add(new Vec3((float)random.NextDouble(),(float)random.NextDouble(),(float)random.NextDouble())*scale);
                if(sample%3==0) points.Add(points[0]);
                float tolerance=scale*1e-5f;
                Assert.AreEqual(reference.Build(points,tolerance),native.Build(points,tolerance,kernels.Hull));
                CollectionAssert.AreEqual(reference.Points,native.Points);
                Assert.AreEqual(reference.Faces.Count,native.Faces.Count);
                for(int i=0;i<reference.Faces.Count;i++)
                {
                    CollectionAssert.AreEqual(reference.Faces[i],native.Faces[i]);
                    Assert.AreEqual(reference.Normals[i],native.Normals[i]);
                    Assert.AreEqual(reference.Offsets[i],native.Offsets[i]);
                }
                Assert.AreEqual(reference.Volume,native.Volume);
            }
        }
        [Test]
        public void NativeHullHandlesCoplanarDuplicateAndOversizeInputs()
        {
            var kernels=CutGeometryKernels.Portable();
            var a=new SmallHull(); var b=new SmallHull();
            foreach(var points in new[]{new[]{Vec3.Zero,Vec3.UnitX,Vec3.UnitY,Vec3.UnitX+Vec3.UnitY},
                new[]{Vec3.Zero,Vec3.Zero,Vec3.Zero,Vec3.Zero},
                new[]{Vec3.Zero,Vec3.UnitX,Vec3.UnitY,Vec3.UnitZ,Vec3.UnitX+Vec3.UnitY,Vec3.UnitX+Vec3.UnitZ,Vec3.UnitY+Vec3.UnitZ,Vec3.One}})
            {
                Assert.AreEqual(a.Build(points,1e-5f),b.Build(points,1e-5f,kernels.Hull));
                Assert.AreEqual(a.Volume,b.Volume);
                for(int i=0;i<a.Faces.Count;i++) CollectionAssert.AreEqual(a.Faces[i],b.Faces[i]);
            }
            var large=new List<Vec3>(); for(int i=0;i<20;i++) large.Add(new Vec3(i%2,(i/2)%2,(i/4)%2));
            Assert.AreEqual(a.Build(large,1e-5f),b.Build(large,1e-5f,kernels.Hull));
            Assert.AreEqual(a.Volume,b.Volume);
        }
    }
}
