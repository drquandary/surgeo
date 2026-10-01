using System;
using NUnit.Framework;
using Surgeo.Core;
using Surgeo.Core.Deformable;
using Surgeo.Core.Geometry;
using Surgeo.Core.Tissue;

namespace Surgeo.Tests
{
    public class VolumetricAllocationTests
    {
        [Test]
        public void RepeatedSmallHullsReuseStorageWithoutAllocating()
        {
            if (!VolumetricOrganModel.AllocationCounterAvailable) Assert.Ignore("Runtime GC allocation counter is unavailable; run this assertion on .NET.");
            var cube = new[] {
                new Vec3(0,0,0), new Vec3(1,0,0), new Vec3(0,1,0), new Vec3(1,1,0),
                new Vec3(0,0,1), new Vec3(1,0,1), new Vec3(0,1,1), new Vec3(1,1,1) };
            var hull = new SmallHull();
            for (int i = 0; i < 8; i++) Assert.IsTrue(hull.Build(cube, 1e-5f));
            long started = GC.GetAllocatedBytesForCurrentThread();
            for (int i = 0; i < 100; i++) hull.Build(cube, 1e-5f);
            long allocated = GC.GetAllocatedBytesForCurrentThread() - started;
            Assert.AreEqual(0, allocated, "hull scratch work must not create per-cut garbage");
            Assert.AreEqual(6, hull.Faces.Count);
            Assert.AreEqual(1.0, hull.Volume, 1e-6);
        }

        [Test]
        public void BladeOutsideTheOrganDoesNotAllocateAfterWarmup()
        {
            if (!VolumetricOrganModel.AllocationCounterAvailable) Assert.Ignore("Runtime GC allocation counter is unavailable; run this assertion on .NET.");
            var spec = VolumetricOrganSpec.Kidney();
            var model = VolumetricOrganModel.Build(ProceduralMeshes.IcoSphere(.012f, 2, "allocation test"), spec, out var asset);
            model.Attach(SoftBodyState.FromAsset(asset, MaterialPresetData.ByName(spec.Preset)));
            var result = new VolumetricCutResult();
            var sweep = BladeSweep.FromSegments(new Vec3(1,1,1), new Vec3(1,0,1), new Vec3(1.001f,1,1), new Vec3(1.001f,0,1), 1f/60f);
            for (int i = 0; i < 8; i++) model.Cut(sweep, result);
            long started = GC.GetAllocatedBytesForCurrentThread();
            for (int i = 0; i < 100; i++) model.Cut(sweep, result);
            long allocated = GC.GetAllocatedBytesForCurrentThread() - started;
            Assert.AreEqual(0, allocated, "a blade miss must not allocate temporary sets, closures or timers");
            Assert.IsFalse(result.Cut);
            Assert.IsNull(model.Validate());
        }
    }
}
