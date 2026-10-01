using System;
using System.Collections.Generic;
using NUnit.Framework;
using Surgeo.Core;
using Surgeo.Core.Deformable;
using Surgeo.Core.Geometry;
using Surgeo.Core.Processing;

namespace Surgeo.Tests
{
    public class GenerationProxyAndMassTests
    {
        [TestCase("closedSurface", 200)]
        [TestCase("blob", 150)]
        [TestCase("torus", 120)]
        [TestCase("organLike", 400)]
        [TestCase("cloth", 100)]
        public void ProxyIsAValidCoarseCoverOfTheSurface(string name, int target)
        {
            var mesh = ProceduralMeshes.ValidationShape(name);
            var settings = GenerationTestUtil.Settings();
            settings.CollisionProxyTriangles = target;
            var asset = GenerationTestUtil.Surface(mesh, settings, out var report);
            CollisionProxyGenerator.Generate(asset, settings, report);
            int[] proxy = asset.CollisionProxyTriangles;
            int count = proxy.Length / 3;
            Assert.AreEqual(0, proxy.Length % 3);
            Assert.AreEqual(count, report.CollisionProxyTriangles);
            Assert.LessOrEqual(count, target * 1.5f, name + " proxy count " + count + " for target " + target);
            Assert.GreaterOrEqual(count, target / 3, name + " proxy is not degenerate: " + count);
            Assert.Less(count, asset.SurfaceTriangleCount);
            var surfaceTris = new HashSet<long>();
            for (int t = 0; t < asset.SurfaceTriangleCount; t++) surfaceTris.Add(TriangleKey(asset.SurfaceTriangles, t));
            var seen = new HashSet<long>();
            for (int t = 0; t < count; t++)
            {
                for (int j = 0; j < 3; j++) Assert.IsTrue(proxy[t * 3 + j] >= 0 && proxy[t * 3 + j] < asset.SurfaceParticleCount, "proxy index");
                long key = TriangleKey(proxy, t);
                Assert.IsTrue(surfaceTris.Contains(key), "proxy triangle is a surface triangle");
                Assert.IsTrue(seen.Add(key), "no duplicate proxy triangles");
            }
            var surfaceBounds = Bounds3.FromPoints(asset.RestPositions, asset.SurfaceParticleCount);
            var proxyBounds = Bounds3.Empty;
            for (int i = 0; i < proxy.Length; i++) proxyBounds.Encapsulate(asset.RestPositions[proxy[i]]);
            Vec3 tolerance = surfaceBounds.Size * 0.05f;
            for (int axis = 0; axis < 3; axis++)
            {
                Assert.LessOrEqual(MathF.Abs(proxyBounds.Min[axis] - surfaceBounds.Min[axis]), tolerance[axis] + 1e-6f, name + " min bound axis " + axis);
                Assert.LessOrEqual(MathF.Abs(proxyBounds.Max[axis] - surfaceBounds.Max[axis]), tolerance[axis] + 1e-6f, name + " max bound axis " + axis);
            }
            TestContext.WriteLine(name + ": proxy " + count + " of " + asset.SurfaceTriangleCount + " triangles (target " + target + ")");
        }

        [Test]
        public void ProxyCopiesTheSurfaceWhenTargetIsZeroOrLarge()
        {
            var mesh = ProceduralMeshes.IcoSphere(0.1f, 2);
            var settings = GenerationTestUtil.Settings();
            var asset = GenerationTestUtil.Surface(mesh, settings, out var report);
            settings.CollisionProxyTriangles = 0;
            CollisionProxyGenerator.Generate(asset, settings, report);
            CollectionAssert.AreEqual(asset.SurfaceTriangles, asset.CollisionProxyTriangles);
            Assert.AreNotSame(asset.SurfaceTriangles, asset.CollisionProxyTriangles, "a copy, so cutting edits do not alias");
            settings.CollisionProxyTriangles = 100000;
            CollisionProxyGenerator.Generate(asset, settings, report);
            CollectionAssert.AreEqual(asset.SurfaceTriangles, asset.CollisionProxyTriangles);
            Assert.AreEqual(mesh.TriangleCount, report.CollisionProxyTriangles);
        }

        [Test]
        public void KidneyProxyCoversTheOrgan()
        {
            var render = GenerationTestUtil.KidneyRenderAndSim(out var sim, out var settings);
            settings.CollisionProxyTriangles = 300;
            var asset = GenerationTestUtil.Volume(sim, settings, out var report);
            CollisionProxyGenerator.Generate(asset, settings, report);
            int count = asset.CollisionProxyTriangles.Length / 3;
            Assert.LessOrEqual(count, 450);
            Assert.GreaterOrEqual(count, 100);
            var surfaceBounds = Bounds3.FromPoints(asset.RestPositions, asset.SurfaceParticleCount);
            var proxyBounds = Bounds3.Empty;
            foreach (int i in asset.CollisionProxyTriangles)
            {
                Assert.Less(i, asset.SurfaceParticleCount, "proxy only references surface particles");
                proxyBounds.Encapsulate(asset.RestPositions[i]);
            }
            Assert.Less(Vec3.Distance(proxyBounds.Min, surfaceBounds.Min), surfaceBounds.Size.Length * 0.05f);
            Assert.Less(Vec3.Distance(proxyBounds.Max, surfaceBounds.Max), surfaceBounds.Size.Length * 0.05f);
        }

        [Test]
        public void LumpedAreaMassesMatchTheGrid()
        {
            var plane = ProceduralMeshes.Plane(1f, 1f, 4, 4);
            float[] masses = MassCalculator.LumpedAreaMasses(plane.Positions, plane.Triangles, plane.VertexCount, 2f, 0.5f, out float area);
            Assert.AreEqual(1f, area, 1e-6f);
            Assert.AreEqual(2f * 0.5f * 1f, MassCalculator.Total(masses), 1e-5f, "sum is density * thickness * area");
            // Every interior vertex of the alternating grid touches six triangles of area 1/32: mass = 6 * (1/32) / 3 * 1.
            var topo = Surgeo.Core.Topology.TopologyMesh.Build(plane);
            for (int v = 0; v < plane.VertexCount; v++)
            {
                float expected = topo.VertexValence(v) * (1f / 32f) / 3f * 1f;
                Assert.AreEqual(expected, masses[v], 1e-6f, "vertex " + v + " with valence " + topo.VertexValence(v));
            }
            float[] areas = MassCalculator.VertexAreas(plane.Positions, plane.Triangles, plane.VertexCount, out float total);
            Assert.AreEqual(1f, total, 1e-6f);
            for (int v = 0; v < plane.VertexCount; v++) Assert.AreEqual(masses[v], areas[v] * 1f, 1e-6f);
        }

        [Test]
        public void MassHelpersClampPinAndDistribute()
        {
            var masses = new[] { 0f, 1e-9f, 2f, 4f };
            var flags = new[] { ParticleFlags.Surface, ParticleFlags.Surface, ParticleFlags.Surface | ParticleFlags.Pinned, ParticleFlags.Interior };
            var inv = new float[4];
            MassCalculator.ToInverseMass(masses, flags, inv);
            Assert.AreEqual(1f / MassCalculator.MinMass, inv[0], 1e-3f, "zero mass is clamped, never infinite");
            Assert.AreEqual(1f / MassCalculator.MinMass, inv[1], 1e-3f);
            Assert.AreEqual(0f, inv[2], "pinned");
            Assert.AreEqual(0.25f, inv[3], 1e-7f);
            Assert.AreEqual(1000f * 0.001f, MassCalculator.CellMass(1000f, 0.1f), 1e-6f);
            Assert.AreEqual(MassCalculator.MinMass, MassCalculator.CellMass(1000f, 0f));
            Assert.AreEqual(500f, MassCalculator.VolumeMass(1000f, 0.5f));
            Assert.AreEqual(0f, MassCalculator.VolumeMass(1000f, -1f));
            var m = new[] { 1f, 1f, 1f };
            MassCalculator.DistributeProportionally(m, new[] { 1f, 3f, 0f }, 3, 8f);
            Assert.AreEqual(3f, m[0], 1e-6f);
            Assert.AreEqual(7f, m[1], 1e-6f);
            Assert.AreEqual(1f, m[2], 1e-6f, "zero weight gets nothing");
            MassCalculator.DistributeProportionally(m, new[] { 1f, 3f, 0f }, 3, -5f);
            Assert.AreEqual(3f, m[0], 1e-6f, "negative extra mass is ignored");
            // Degenerate and out of range triangles do not contribute.
            var pos = new[] { Vec3.Zero, Vec3.UnitX, Vec3.UnitY };
            float[] bad = MassCalculator.LumpedAreaMasses(pos, new[] { 0, 1, 2, 0, 0, 1, 0, 1, 7 }, 3, 1000f, 0.01f, out float badArea);
            Assert.AreEqual(0.5f, badArea, 1e-6f);
            Assert.AreEqual(1000f * 0.01f * 0.5f, MassCalculator.Total(bad), 1e-5f);
        }

        [Test]
        public void SurfaceMassIsIndependentOfTriangulationDensity()
        {
            var material = GenerationTestUtil.Material();
            var coarse = GenerationTestUtil.Surface(ProceduralMeshes.Plane(0.3f, 0.3f, 4, 4), GenerationTestUtil.Settings(), out _, material);
            var fine = GenerationTestUtil.Surface(ProceduralMeshes.Plane(0.3f, 0.3f, 20, 20), GenerationTestUtil.Settings(), out _, material);
            float expected = material.Density * material.Thickness * 0.09f;
            Assert.AreEqual(expected, coarse.TotalMass(), expected * 1e-4f);
            Assert.AreEqual(expected, fine.TotalMass(), expected * 1e-4f);
        }

        private static long TriangleKey(int[] tris, int t)
        {
            int a = tris[t * 3], b = tris[t * 3 + 1], c = tris[t * 3 + 2];
            // Sort so rotation does not matter (proxy triangles keep the surface winding anyway).
            if (a > b) { int x = a; a = b; b = x; }
            if (b > c) { int x = b; b = c; c = x; }
            if (a > b) { int x = a; a = b; b = x; }
            return ((long)a << 42) ^ ((long)b << 21) ^ c;
        }
    }
}
