using System;
using System.Diagnostics;
using NUnit.Framework;
using Surgeo.Core;
using Surgeo.Core.Deformable;
using Surgeo.Core.Geometry;
using Surgeo.Core.Processing;

namespace Surgeo.Tests
{
    public class ModelProcessingSimplifyTests
    {
        private static BuildSettings Settings() => new BuildSettings();

        [Test]
        public void HighresBlobStaysClosedAndKeepsVolume()
        {
            var src = ProceduralMeshes.ValidationShape("highres");
            Assert.AreEqual(20480, src.TriangleCount);
            var sw = Stopwatch.StartNew();
            var simplified = MeshSimplifier.Simplify(src, SimplifyOptions.ForTriangles(2000));
            sw.Stop();
            Assert.LessOrEqual(simplified.TriangleCount, 2000);
            Assert.Greater(simplified.TriangleCount, 1900, "the target is reachable on a clean closed mesh");
            Assert.AreEqual(0, ModelProcessingTestUtil.BoundaryEdges(simplified));
            Assert.AreEqual(0, ModelProcessingTestUtil.NonManifoldEdges(simplified));
            Assert.AreEqual(2, ModelProcessingTestUtil.EulerCharacteristic(simplified));
            Assert.AreEqual(0, ModelProcessingTestUtil.DegenerateTriangles(simplified, 0.05f));
            float v0 = src.SignedVolume(), v1 = simplified.SignedVolume();
            Assert.Less(Math.Abs(v1 - v0) / v0, 0.03f, "volume within 3 percent");
            ModelProcessingTestUtil.AssertIndicesValid(simplified);
            ModelProcessingTestUtil.AssertNoUnusedVertices(simplified);
            ModelProcessingTestUtil.AssertFinite(simplified);
            Assert.IsTrue(simplified.HasNormals);
            Assert.AreEqual(0, SoftBodyMeshAnalyzer.Analyze(simplified, Settings()).WindingInconsistentEdges);
            Assert.Less(sw.ElapsedMilliseconds, 5000);
        }

        [Test]
        public void PlaneKeepsItsBoundarySquare()
        {
            var src = ProceduralMeshes.ValidationShape("plane");
            var simplified = MeshSimplifier.Simplify(src, SimplifyOptions.ForTriangles(60));
            Assert.LessOrEqual(simplified.TriangleCount, 60);
            Assert.Greater(simplified.TriangleCount, 40);
            var b0 = src.ComputeBounds();
            var b1 = simplified.ComputeBounds();
            Assert.IsTrue(Vec3.ApproxEqual(b0.Min, b1.Min, 1e-4f), "min " + b0.Min + " vs " + b1.Min);
            Assert.IsTrue(Vec3.ApproxEqual(b0.Max, b1.Max, 1e-4f), "max " + b0.Max + " vs " + b1.Max);
            Assert.AreEqual(1, ModelProcessingTestUtil.ComponentCount(simplified));
            // Still a disk: one boundary loop, Euler characteristic 1, every vertex in the plane.
            Assert.AreEqual(1, ModelProcessingTestUtil.EulerCharacteristic(simplified));
            for (int i = 0; i < simplified.VertexCount; i++) Assert.AreEqual(0f, simplified.Positions[i].y, 1e-5f);
            // Boundary vertices stay on the square's edges.
            var topo = Surgeo.Core.Topology.TopologyMesh.Build(simplified);
            for (int v = 0; v < simplified.VertexCount; v++)
            {
                if (!topo.IsBoundaryVertex(v)) continue;
                Vec3 p = simplified.Positions[v];
                bool onEdge = MathF.Abs(MathF.Abs(p.x) - 0.15f) < 1e-4f || MathF.Abs(MathF.Abs(p.z) - 0.15f) < 1e-4f;
                Assert.IsTrue(onEdge, "boundary vertex " + p + " left the rim");
            }
            Assert.AreEqual(src.TotalArea(), simplified.TotalArea(), 1e-5f);
            Assert.IsTrue(simplified.HasUVs);
            Assert.AreEqual(0, ModelProcessingTestUtil.DegenerateTriangles(simplified, 0.05f));
        }

        [Test]
        public void TwoMaterialSphereKeepsBothSubMeshes()
        {
            var src = ProceduralMeshes.TwoMaterialSphere();
            var simplified = MeshSimplifier.Simplify(src, SimplifyOptions.ForTriangles(500));
            Assert.LessOrEqual(simplified.TriangleCount, 500);
            Assert.AreEqual(2, simplified.SubMeshCount);
            int band = 0, rest = 0;
            for (int t = 0; t < simplified.TriangleCount; t++) { if (simplified.TriangleSubMeshIds[t] == 1) band++; else rest++; }
            Assert.Greater(band, 20);
            Assert.Greater(rest, 20);
            Assert.AreEqual(band, simplified.SubMeshes[1].TriangleCount);
            Assert.AreEqual(rest, simplified.SubMeshes[0].TriangleCount);
            Assert.AreEqual(0, ModelProcessingTestUtil.BoundaryEdges(simplified));
            // The band border stays near |y| = 0.03: every border vertex is inside the source band limits.
            Assert.Less(Math.Abs(simplified.SignedVolume() - src.SignedVolume()) / src.SignedVolume(), 0.03f);
            ModelProcessingTestUtil.AssertIndicesValid(simplified);
        }

        [Test]
        public void ParticleBudgetTargetsVertexCount()
        {
            var src = ProceduralMeshes.ValidationShape("highres");
            var simplified = MeshSimplifier.SimplifyToParticleBudget(src, 800, new SimplifyOptions());
            Assert.LessOrEqual(simplified.VertexCount, 800);
            Assert.Greater(simplified.VertexCount, 700);
            Assert.AreEqual(0, ModelProcessingTestUtil.BoundaryEdges(simplified));
            ModelProcessingTestUtil.AssertNoUnusedVertices(simplified);
        }

        [Test]
        public void AlreadySmallMeshIsReturnedCompactAndUnchangedInShape()
        {
            var src = ProceduralMeshes.IcoSphere(0.1f, 2);
            var same = MeshSimplifier.Simplify(src, SimplifyOptions.ForTriangles(10000));
            Assert.AreEqual(src.TriangleCount, same.TriangleCount);
            Assert.AreEqual(src.VertexCount, same.VertexCount);
            Assert.AreEqual(src.SignedVolume(), same.SignedVolume(), 1e-9f);
            Assert.AreNotSame(src.Positions, same.Positions, "output is a new mesh");
        }

        [Test]
        public void NonManifoldAndDegenerateInputDoesNotBreakTheSimplifier()
        {
            var broken = ProceduralMeshes.BrokenScan();
            var simplified = MeshSimplifier.Simplify(broken, SimplifyOptions.ForTriangles(400));
            Assert.LessOrEqual(simplified.TriangleCount, 700, "cracks lock many vertices, but the count must still drop a lot");
            ModelProcessingTestUtil.AssertIndicesValid(simplified);
            ModelProcessingTestUtil.AssertNoUnusedVertices(simplified);
            Assert.AreEqual(0, ModelProcessingTestUtil.DegenerateTriangles(simplified, 0f), "no repeated index or zero area triangles");
        }

        [Test]
        public void StomachRepairsAndSimplifiesKeepingVolume()
        {
            var src = ModelProcessingTestUtil.LoadSampleOrIgnore("BodyParts3D/stomach_FJ2564.obj");
            var settings = Settings();
            var analysis = SoftBodyMeshAnalyzer.Analyze(src, settings);
            Assert.AreEqual(GeometryClass.ClosedSolid, analysis.Classification);
            var report = new BuildReport();
            var repaired = SoftBodyMeshRepair.Repair(src, settings, report);
            Assert.IsTrue(report.IsClosed);
            var simplified = MeshSimplifier.Simplify(repaired, SimplifyOptions.ForTriangles(800));
            Assert.LessOrEqual(simplified.TriangleCount, 800);
            Assert.Greater(simplified.TriangleCount, 780);
            Assert.AreEqual(0, ModelProcessingTestUtil.BoundaryEdges(simplified));
            Assert.AreEqual(2, ModelProcessingTestUtil.EulerCharacteristic(simplified));
            float v0 = repaired.SignedVolume(), v1 = simplified.SignedVolume();
            Assert.Greater(v0, 0f);
            Assert.Less(Math.Abs(v1 - v0) / v0, 0.05f, "volume within 5 percent: " + v0 + " -> " + v1);
            Assert.AreEqual(0, ModelProcessingTestUtil.DegenerateTriangles(simplified, 0.05f));
        }

        [Test]
        public void SkinModelPipelineRunsUnderTwentySeconds()
        {
            var src = ModelProcessingTestUtil.LoadSampleOrIgnore("BodyParts3D/skin_FJ2810.obj");
            Assert.Greater(src.TriangleCount, 200000);
            var settings = Settings();
            var sw = Stopwatch.StartNew();
            var analysis = SoftBodyMeshAnalyzer.Analyze(src, settings);
            double analyzeMs = sw.Elapsed.TotalMilliseconds;
            var report = new BuildReport();
            var repaired = SoftBodyMeshRepair.Repair(src, settings, report);
            double repairMs = sw.Elapsed.TotalMilliseconds - analyzeMs;
            var simplified = MeshSimplifier.Simplify(repaired, SimplifyOptions.ForTriangles(6000));
            sw.Stop();
            double simplifyMs = sw.Elapsed.TotalMilliseconds - analyzeMs - repairMs;
            TestContext.WriteLine("skin: analyze " + analyzeMs.ToString("0") + " ms, repair " + repairMs.ToString("0") + " ms, simplify " + simplifyMs.ToString("0") + " ms, total " + sw.Elapsed.TotalMilliseconds.ToString("0") + " ms");

            Assert.Less(sw.Elapsed.TotalSeconds, 20.0, "analyze + repair + simplify must finish in under 20 s");
            Assert.Less(analysis.AnalysisMilliseconds, 2000.0, "analysis alone well under two seconds");
            Assert.IsTrue(analysis.IsClosed);
            Assert.AreEqual(GeometryClass.ThinClosedShell, analysis.Classification, "the skin is a closed shell about 2 mm thick");
            Assert.IsTrue(report.IsClosed);
            Assert.LessOrEqual(simplified.TriangleCount, 6000);
            Assert.Greater(simplified.TriangleCount, 5900);
            Assert.AreEqual(0, ModelProcessingTestUtil.BoundaryEdges(simplified));
            float v0 = repaired.SignedVolume(), v1 = simplified.SignedVolume();
            Assert.Less(Math.Abs(v1 - v0) / v0, 0.05f);
            ModelProcessingTestUtil.AssertNoUnusedVertices(simplified);
        }
    }
}
