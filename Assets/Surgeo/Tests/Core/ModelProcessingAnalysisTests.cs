using System.Diagnostics;
using NUnit.Framework;
using Surgeo.Core;
using Surgeo.Core.Deformable;
using Surgeo.Core.Geometry;
using Surgeo.Core.Processing;

namespace Surgeo.Tests
{
    public class ModelProcessingAnalysisTests
    {
        private static BuildSettings Settings() => new BuildSettings();

        [Test]
        public void PlaneIsOpenSurface()
        {
            var m = ProceduralMeshes.ValidationShape("plane");
            var r = SoftBodyMeshAnalyzer.Analyze(m, Settings());
            Assert.AreEqual(GeometryClass.OpenSurface, r.Classification);
            Assert.AreEqual(SimulationMode.Surface, r.RecommendedMode);
            Assert.AreEqual(48, r.BoundaryEdgeCount);
            Assert.AreEqual(1, r.BoundaryLoopCount);
            Assert.AreEqual(1, r.ComponentCount);
            Assert.IsFalse(r.IsClosed);
            Assert.IsTrue(r.IsManifold);
            Assert.AreEqual(0, r.EstimatedThickness);
            Assert.AreEqual(0.09f, r.SurfaceArea, 1e-5f);
            Assert.IsTrue(float.IsInfinity(r.AspectRatio), "a flat mesh has an infinite aspect ratio");
            Assert.IsTrue(r.HasUVs);
            Assert.IsTrue(r.HasNormals);
        }

        [Test]
        public void IcoSphereIsClosedSolid()
        {
            var m = ProceduralMeshes.IcoSphere(0.1f, 3);
            var r = SoftBodyMeshAnalyzer.Analyze(m, Settings());
            Assert.AreEqual(GeometryClass.ClosedSolid, r.Classification);
            Assert.AreEqual(SimulationMode.Volume, r.RecommendedMode);
            Assert.IsTrue(r.IsClosed);
            Assert.IsTrue(r.IsManifold);
            Assert.AreEqual(0, r.WindingInconsistentEdges);
            Assert.IsFalse(r.WindingLooksInverted);
            // Chords along the inward normal are close to the diameter.
            Assert.AreEqual(0.2f, r.EstimatedThickness, 0.01f);
            // Volume of the faceted sphere is a bit below 4/3 pi r^3.
            Assert.AreEqual(4.18879e-3f, r.SignedVolume, 0.1e-3f);
            Assert.Greater(r.SignedVolume, 0.0040f);
            Assert.AreEqual(2, r.VertexCount - r.EdgeCount + r.TriangleCount, "Euler characteristic of a sphere");
        }

        [Test]
        public void ThinScaledBoxIsThinClosedShell()
        {
            var cube = ProceduralMeshes.Cube(1f, 4);
            var thin = ProceduralMeshes.ScaledRotated(cube, new Vec3(1f, 0.02f, 1f), new Vec3(1f, 2f, 3f), 35f);
            var r = SoftBodyMeshAnalyzer.Analyze(thin, Settings());
            Assert.IsTrue(r.IsClosed);
            Assert.AreEqual(GeometryClass.ThinClosedShell, r.Classification);
            Assert.AreEqual(SimulationMode.Surface, r.RecommendedMode);
            // Area weighted median thickness is the slab thickness, not the width seen from the narrow sides.
            Assert.AreEqual(0.02f, r.EstimatedThickness, 0.002f);
            Assert.AreEqual(0.02f, r.SignedVolume, 1e-4f);
        }

        [Test]
        public void ThickBoxIsClosedSolid()
        {
            var cube = ProceduralMeshes.Cube(0.2f, 4);
            var r = SoftBodyMeshAnalyzer.Analyze(cube, Settings());
            Assert.AreEqual(GeometryClass.ClosedSolid, r.Classification);
            Assert.AreEqual(0.2f, r.EstimatedThickness, 1e-4f);
            Assert.AreEqual(0.008f, r.SignedVolume, 1e-6f);
        }

        [Test]
        public void TwoSpheresAreMultiComponent()
        {
            var m = ProceduralMeshes.TwoSpheres();
            var r = SoftBodyMeshAnalyzer.Analyze(m, Settings());
            Assert.AreEqual(GeometryClass.MultiComponent, r.Classification);
            Assert.AreEqual(2, r.ComponentCount);
            Assert.AreEqual(2, r.SignificantComponentCount);
            Assert.AreEqual(2, r.ComponentTriangleCounts.Length);
            Assert.AreEqual(r.ComponentTriangleCounts[0], r.ComponentTriangleCounts[1]);
            // Mode comes from the largest piece, a solid sphere.
            Assert.AreEqual(SimulationMode.Volume, r.RecommendedMode);
        }

        [Test]
        public void SphereWithHoleHasOneLoopAndIsNearlyClosed()
        {
            var m = ProceduralMeshes.SphereWithHole();
            var r = SoftBodyMeshAnalyzer.Analyze(m, Settings());
            Assert.AreEqual(1, r.BoundaryLoopCount);
            Assert.Greater(r.BoundaryEdgeCount, 0);
            Assert.Less(r.BoundaryEdgeFraction, Settings().OpenBoundaryFraction);
            Assert.AreEqual(GeometryClass.NearlyClosed, r.Classification);
            Assert.AreEqual(SimulationMode.Volume, r.RecommendedMode);
            Assert.IsFalse(r.IsClosed);
            Assert.Greater(r.EstimatedThickness, 0.15f, "rays that miss through the hole are ignored");
        }

        [Test]
        public void BrokenScanShowsItsDefects()
        {
            var m = ProceduralMeshes.BrokenScan();
            var r = SoftBodyMeshAnalyzer.Analyze(m, Settings());
            Assert.GreaterOrEqual(r.DuplicateVertexCount, 1, "exact duplicate copies of vertex 4");
            Assert.GreaterOrEqual(r.DegenerateTriangleCount, 3, "repeated index and zero area triangles");
            Assert.GreaterOrEqual(r.NonManifoldEdgeCount, 1, "the fin edge");
            Assert.Greater(r.WindingInconsistentEdges, 0, "every 13th triangle is flipped");
            Assert.IsFalse(r.IsManifold);
            Assert.Greater(r.Notes.Count, 0);
            StringAssert.Contains("non manifold", r.Summary());
        }

        [Test]
        public void UvSphereReadsAsClosedThroughWelding()
        {
            // The seam and poles are duplicated; topology is computed on the welded connectivity.
            var m = ProceduralMeshes.Sphere(0.1f, 12, 24);
            var r = SoftBodyMeshAnalyzer.Analyze(m, Settings());
            Assert.Greater(r.DuplicateVertexCount, 0);
            Assert.IsTrue(r.IsClosed);
            Assert.AreEqual(GeometryClass.ClosedSolid, r.Classification);
        }

        [Test]
        public void TorusHasEulerCharacteristicZero()
        {
            var m = ProceduralMeshes.ValidationShape("torus");
            var r = SoftBodyMeshAnalyzer.Analyze(m, Settings());
            Assert.AreEqual(0, r.VertexCount - r.EdgeCount + r.TriangleCount);
            Assert.IsTrue(r.IsClosed);
            Assert.AreEqual(GeometryClass.ClosedSolid, r.Classification);
            Assert.AreEqual(0.07f, r.EstimatedThickness, 0.005f, "tube diameter");
        }

        [Test]
        public void InvertedSphereIsDetected()
        {
            var m = ProceduralMeshes.IcoSphere(0.1f, 2);
            m.FlipWinding();
            var r = SoftBodyMeshAnalyzer.Analyze(m, Settings());
            Assert.IsTrue(r.IsClosed);
            Assert.Less(r.SignedVolume, 0f);
            Assert.IsTrue(r.WindingLooksInverted);
            Assert.AreEqual(0, r.WindingInconsistentEdges, "consistently inverted is still consistent");
        }

        [Test]
        public void EmptyAndGarbageMeshesAreInvalidNotExceptions()
        {
            var empty = new MeshData();
            var r = SoftBodyMeshAnalyzer.Analyze(empty, Settings());
            Assert.AreEqual(GeometryClass.Invalid, r.Classification);
            var garbage = new MeshData(new[] { new Vec3(float.NaN, 0, 0), new Vec3(1, 0, 0), new Vec3(0, 1, 0) }, new[] { 0, 1, 2, 5, 1, 2, 1, 1, 1 }, "garbage");
            var g = SoftBodyMeshAnalyzer.Analyze(garbage, Settings());
            Assert.AreEqual(1, g.NaNVertexCount);
            Assert.AreEqual(2, g.OutOfRangeTriangleCount);
            Assert.AreEqual(1, g.DegenerateTriangleCount);
            Assert.AreEqual(GeometryClass.Invalid, g.Classification);
            Assert.AreEqual(GeometryClass.Invalid, SoftBodyMeshAnalyzer.Analyze(null, Settings()).Classification);
        }

        [Test]
        public void EstimatesFollowTheTriangleTarget()
        {
            var m = ProceduralMeshes.ValidationShape("highres");
            var s = Settings();
            s.TargetSurfaceTriangles = 2000;
            var r = SoftBodyMeshAnalyzer.Analyze(m, s);
            Assert.AreEqual(2000, r.EstimatedSimulationTriangles);
            Assert.Greater(r.EstimatedParticles, 1000);
            Assert.LessOrEqual(r.EstimatedParticles, s.MaxParticles);
            Assert.Greater(r.EstimatedQuestCostMs(), 0f);
        }

        [Test]
        public void AnalysisOfLargeMeshIsFast()
        {
            // 20480 triangles here; the skin model test covers 200k. Both must stay linear.
            var m = ProceduralMeshes.ValidationShape("highres");
            var sw = Stopwatch.StartNew();
            var r = SoftBodyMeshAnalyzer.Analyze(m, Settings());
            sw.Stop();
            Assert.AreEqual(GeometryClass.ClosedSolid, r.Classification);
            Assert.Less(sw.ElapsedMilliseconds, 2000);
        }

        [Test]
        public void StomachModelIsAClosedSolidInMillimetres()
        {
            var m = ModelProcessingTestUtil.LoadSampleOrIgnore("BodyParts3D/stomach_FJ2564.obj");
            var r = SoftBodyMeshAnalyzer.Analyze(m, Settings());
            Assert.AreEqual(GeometryClass.ClosedSolid, r.Classification);
            Assert.AreEqual(SimulationMode.Volume, r.RecommendedMode);
            Assert.IsTrue(r.IsClosed);
            Assert.Greater(r.SignedVolume, 1e5f, "stomach volume in cubic millimetres");
            Assert.Greater(r.BoundsDiagonal, 100f);
        }
    }
}
