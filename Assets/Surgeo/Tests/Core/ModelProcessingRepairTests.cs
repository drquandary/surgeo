using System.Collections.Generic;
using NUnit.Framework;
using Surgeo.Core;
using Surgeo.Core.Deformable;
using Surgeo.Core.Geometry;
using Surgeo.Core.Processing;

namespace Surgeo.Tests
{
    public class ModelProcessingRepairTests
    {
        private static BuildSettings Settings() => new BuildSettings();

        [Test]
        public void BrokenScanBecomesACleanClosedSphere()
        {
            var broken = ProceduralMeshes.BrokenScan();
            int sourceVerts = broken.VertexCount;
            var report = new BuildReport();
            var fixedMesh = SoftBodyMeshRepair.Repair(broken, Settings(), report);

            // The source is untouched.
            Assert.AreEqual(sourceVerts, broken.VertexCount);
            Assert.AreEqual(1284, broken.TriangleCount);

            ModelProcessingTestUtil.AssertIndicesValid(fixedMesh);
            ModelProcessingTestUtil.AssertFinite(fixedMesh);
            ModelProcessingTestUtil.AssertNoUnusedVertices(fixedMesh);
            Assert.AreEqual(0, ModelProcessingTestUtil.DegenerateTriangles(fixedMesh, Settings().MinTriangleQuality));
            Assert.Less(fixedMesh.VertexCount, sourceVerts, "duplicates and crack vertices were welded");
            Assert.GreaterOrEqual(report.WeldedVertices, 1);
            Assert.GreaterOrEqual(report.RemovedDegenerateTriangles, 3);
            Assert.LessOrEqual(report.NonManifoldEdges, 1, "the fin is removed");
            Assert.AreEqual(0, ModelProcessingTestUtil.NonManifoldEdges(fixedMesh));
            Assert.Greater(report.FlippedTriangles, 0);

            var after = SoftBodyMeshAnalyzer.Analyze(fixedMesh, Settings());
            Assert.AreEqual(0, after.WindingInconsistentEdges);
            Assert.Greater(after.SignedVolume, 0f);
            Assert.AreEqual(4.15e-3f, after.SignedVolume, 0.15e-3f, "close to the icosphere volume");
            Assert.IsTrue(after.IsClosed, "cracks zipped, fin removed, holes closed");
            Assert.AreEqual(2, ModelProcessingTestUtil.EulerCharacteristic(fixedMesh));
            Assert.IsTrue(report.Success, report.Summary());
        }

        [Test]
        public void UvSphereWeldsIntoClosedManifold()
        {
            var sphere = ProceduralMeshes.Sphere(0.1f, 12, 24);
            Assert.Greater(ModelProcessingTestUtil.BoundaryEdges(sphere), 0, "seam and poles are duplicated in the source");
            var report = new BuildReport();
            var fixedMesh = SoftBodyMeshRepair.Repair(sphere, Settings(), report);
            Assert.AreEqual(0, ModelProcessingTestUtil.BoundaryEdges(fixedMesh));
            Assert.AreEqual(0, ModelProcessingTestUtil.NonManifoldEdges(fixedMesh));
            Assert.IsTrue(report.IsClosed);
            Assert.IsTrue(report.IsManifold);
            Assert.AreEqual(59, report.WeldedVertices);
            Assert.AreEqual(266, fixedMesh.VertexCount, "11 rings x 24 segments + 2 poles");
            Assert.AreEqual(sphere.TriangleCount, fixedMesh.TriangleCount);
            Assert.AreEqual(2, ModelProcessingTestUtil.EulerCharacteristic(fixedMesh));
            Assert.IsTrue(fixedMesh.HasUVs, "UVs survive welding");
            Assert.Greater(report.EnclosedVolume, 0f);
        }

        [Test]
        public void TorusKeepsEulerCharacteristicZeroAfterRepair()
        {
            var torus = ProceduralMeshes.ValidationShape("torus");
            var report = new BuildReport();
            var fixedMesh = SoftBodyMeshRepair.Repair(torus, Settings(), report);
            Assert.AreEqual(0, ModelProcessingTestUtil.EulerCharacteristic(fixedMesh));
            Assert.AreEqual(torus.TriangleCount, fixedMesh.TriangleCount);
            Assert.AreEqual(torus.VertexCount, fixedMesh.VertexCount);
            Assert.AreEqual(0, report.FlippedTriangles);
            Assert.IsTrue(report.IsClosed);
            Assert.AreEqual(torus.SignedVolume(), report.EnclosedVolume, 1e-9f);
        }

        [Test]
        public void CloseSmallHolesFillsAMissingTriangle()
        {
            var ico = ProceduralMeshes.IcoSphere(0.1f, 3);
            var keep = new List<int>();
            for (int t = 1; t < ico.TriangleCount; t++) keep.Add(t);
            var holed = ico.ExtractTriangles(keep);
            Assert.AreEqual(3, ModelProcessingTestUtil.BoundaryEdges(holed));

            var closed = SoftBodyMeshRepair.CloseSmallHoles(holed, 12, out int holes);
            Assert.AreEqual(1, holes);
            Assert.AreEqual(ico.TriangleCount, closed.TriangleCount);
            Assert.AreEqual(holed.VertexCount, closed.VertexCount, "a 3 vertex loop needs no centroid");
            Assert.AreEqual(0, ModelProcessingTestUtil.BoundaryEdges(closed));
            var r = SoftBodyMeshAnalyzer.Analyze(closed, Settings());
            Assert.AreEqual(0, r.WindingInconsistentEdges, "the patch follows the surrounding orientation");
            Assert.AreEqual(ico.SignedVolume(), r.SignedVolume, 1e-9f);
        }

        [Test]
        public void CloseSmallHolesUsesACentroidForLargerLoopsAndSkipsBigOnes()
        {
            var holed = ProceduralMeshes.SphereWithHole(0.1f, 12f);
            int loopSize = ModelProcessingTestUtil.BoundaryEdges(holed);
            Assert.Greater(loopSize, 3);
            Assert.LessOrEqual(loopSize, 12);
            var closed = SoftBodyMeshRepair.CloseSmallHoles(holed, 12, out int holes);
            Assert.AreEqual(1, holes);
            Assert.AreEqual(holed.VertexCount + 1, closed.VertexCount);
            Assert.AreEqual(holed.TriangleCount + loopSize, closed.TriangleCount);
            Assert.AreEqual(0, ModelProcessingTestUtil.BoundaryEdges(closed));
            Assert.AreEqual(2, ModelProcessingTestUtil.EulerCharacteristic(closed));

            // Loops above the limit stay open, and the outer rim of a small flat patch is never capped into a fold.
            var stillOpen = SoftBodyMeshRepair.CloseSmallHoles(holed, loopSize - 1, out int none);
            Assert.AreEqual(0, none);
            Assert.AreEqual(holed.TriangleCount, stillOpen.TriangleCount);
            var patch = ProceduralMeshes.Plane(0.1f, 0.1f, 2, 2);
            var capped = SoftBodyMeshRepair.CloseSmallHoles(patch, 12, out int folds);
            Assert.AreEqual(0, folds);
            Assert.AreEqual(patch.TriangleCount, capped.TriangleCount);
        }

        [Test]
        public void FixWindingRestoresConsistencyWhenEveryThirdTriangleIsFlipped()
        {
            var ico = ProceduralMeshes.IcoSphere(0.1f, 3);
            var flipped = ico.Clone();
            int count = 0;
            for (int t = 0; t < flipped.TriangleCount; t += 3)
            {
                int tmp = flipped.Triangles[t * 3 + 1]; flipped.Triangles[t * 3 + 1] = flipped.Triangles[t * 3 + 2]; flipped.Triangles[t * 3 + 2] = tmp;
                count++;
            }
            Assert.Greater(SoftBodyMeshAnalyzer.Analyze(flipped, Settings()).WindingInconsistentEdges, 0);

            var fixedMesh = SoftBodyMeshRepair.FixWinding(flipped, out int flips);
            Assert.AreEqual(count, flips, "only the flipped third is touched (majority rule)");
            var r = SoftBodyMeshAnalyzer.Analyze(fixedMesh, Settings());
            Assert.AreEqual(0, r.WindingInconsistentEdges);
            Assert.Greater(r.SignedVolume, 0f);
            Assert.AreEqual(ico.SignedVolume(), r.SignedVolume, 1e-9f);

            // A fully inverted closed shell is turned outward by the signed volume rule.
            var inverted = ico.Clone();
            inverted.FlipWinding();
            var outward = SoftBodyMeshRepair.FixWinding(inverted, out int all);
            Assert.AreEqual(ico.TriangleCount, all);
            Assert.Greater(outward.SignedVolume(), 0f);
        }

        [Test]
        public void DropTinyComponentsKeepsEqualPiecesAndDropsFragments()
        {
            var two = ProceduralMeshes.TwoSpheres();
            var kept = SoftBodyMeshRepair.DropTinyComponents(two, 0.002f, out int dropped);
            Assert.AreEqual(0, dropped);
            Assert.AreEqual(two.TriangleCount, kept.TriangleCount);

            var big = ProceduralMeshes.IcoSphere(0.1f, 3);
            var speck = ProceduralMeshes.IcoSphere(0.001f, 0);
            var merged = ProceduralMeshes.Merge(new[] { big, speck }, new[] { Vec3.Zero, new Vec3(0.5f, 0f, 0f) });
            Assert.AreEqual(2, ModelProcessingTestUtil.ComponentCount(merged));
            var cleaned = SoftBodyMeshRepair.DropTinyComponents(merged, 0.05f, out int droppedSpeck);
            Assert.AreEqual(1, droppedSpeck);
            Assert.AreEqual(big.TriangleCount, cleaned.TriangleCount);
            Assert.AreEqual(1, ModelProcessingTestUtil.ComponentCount(cleaned));
            // Submesh ids follow the surviving triangles.
            for (int t = 0; t < cleaned.TriangleCount; t++) Assert.AreEqual(0, cleaned.TriangleSubMeshIds[t]);
        }

        [Test]
        public void NormalizeScaleRescalesUniformlyAndReportsIt()
        {
            var m = ModelProcessingTestUtil.LoadSampleOrIgnore("BodyParts3D/stomach_FJ2564.obj");
            var s = Settings();
            s.NormalizeLargestDimensionTo = 0.25f;
            var report = new BuildReport();
            var fixedMesh = SoftBodyMeshRepair.Repair(m, s, report);
            Assert.AreEqual(0.25f, fixedMesh.ComputeBounds().MaxDimension, 1e-4f);
            float expectedScale = 0.25f / m.ComputeBounds().MaxDimension;
            Assert.AreEqual(expectedScale, report.ScaleApplied, 1e-6f);
            var single = SoftBodyMeshRepair.NormalizeScale(m, s, out Transform3 xf);
            Assert.AreEqual(expectedScale, xf.UniformScale, 1e-5f);
            Assert.AreEqual(0.25f, single.ComputeBounds().MaxDimension, 1e-4f);
            // Identity when nothing changes.
            s.NormalizeLargestDimensionTo = 0f;
            SoftBodyMeshRepair.NormalizeScale(m, s, out Transform3 id);
            Assert.AreEqual(1f, id.UniformScale, 1e-6f);
        }

        [Test]
        public void SubMeshesAndUVsSurviveRepair()
        {
            var m = ProceduralMeshes.TwoMaterialSphere();
            // Give it UVs and a broken triangle so the removal path runs.
            m.UVs = new Vec2[m.VertexCount];
            for (int i = 0; i < m.UVs.Length; i++) m.UVs[i] = new Vec2(m.Positions[i].x, m.Positions[i].y);
            var tris = new List<int>(m.Triangles) { 0, 0, 1 };
            m.Triangles = tris.ToArray();
            m.TriangleSubMeshIds = null;
            m.EnsureSubMeshes();
            var report = new BuildReport();
            var fixedMesh = SoftBodyMeshRepair.Repair(m, Settings(), report);
            Assert.AreEqual(2, fixedMesh.SubMeshCount);
            Assert.AreEqual(1280, fixedMesh.TriangleCount);
            Assert.IsTrue(fixedMesh.HasUVs);
            int band = 0;
            for (int t = 0; t < fixedMesh.TriangleCount; t++) if (fixedMesh.TriangleSubMeshIds[t] == 1) band++;
            Assert.Greater(band, 0);
            Assert.AreEqual(band, fixedMesh.SubMeshes[1].TriangleCount);
            ModelProcessingTestUtil.AssertIndicesValid(fixedMesh);
        }

        [Test]
        public void GarbageInputNeverThrows()
        {
            var settings = Settings();
            var garbage = new MeshData(
                new[] { new Vec3(float.NaN, 0, 0), new Vec3(1, 0, 0), new Vec3(0, 1, 0), new Vec3(0, 0, 1), new Vec3(float.PositiveInfinity, 1, 1) },
                new[] { 0, 1, 2, 1, 2, 3, 7, 1, 2, 1, 1, 1, 4, 2, 3, 2 }, "garbage");
            var report = new BuildReport();
            var result = SoftBodyMeshRepair.Repair(garbage, settings, report);
            Assert.IsNotNull(result);
            ModelProcessingTestUtil.AssertIndicesValid(result);
            ModelProcessingTestUtil.AssertFinite(result);
            Assert.AreEqual(1, result.TriangleCount, "only (1,2,3) is usable");
            Assert.Greater(report.WarningCount, 0);

            var empty = SoftBodyMeshRepair.Repair(new MeshData(), settings, new BuildReport());
            Assert.AreEqual(0, empty.TriangleCount);
            var nullReport = new BuildReport();
            SoftBodyMeshRepair.Repair(null, settings, nullReport);
            Assert.IsFalse(nullReport.Success);

            // Each single step also survives the garbage.
            SoftBodyMeshRepair.ValidateIndices(garbage, out _);
            SoftBodyMeshRepair.WeldVertices(garbage, 0.01f);
            SoftBodyMeshRepair.RemoveDegenerateTriangles(garbage, 0.01f);
            SoftBodyMeshRepair.RemoveDanglingFins(garbage, out _);
            SoftBodyMeshRepair.FixWinding(garbage);
            SoftBodyMeshRepair.DropTinyComponents(garbage, 0.1f);
            SoftBodyMeshRepair.CloseSmallHoles(garbage, 12);
            SoftBodyMeshRepair.RemoveUnusedVertices(garbage, out _);
            SoftBodyMeshRepair.RecalculateNormals(garbage);
            SoftBodyMeshRepair.NormalizeScale(garbage, settings, out _);
        }

        [Test]
        public void CleanShapesPassThroughUnchanged()
        {
            foreach (var name in new[] { "cube", "cylinder", "blob", "organLike", "closedSurface" })
            {
                var m = ProceduralMeshes.ValidationShape(name);
                var report = new BuildReport();
                var fixedMesh = SoftBodyMeshRepair.Repair(m, Settings(), report);
                Assert.AreEqual(m.VertexCount, fixedMesh.VertexCount, name);
                Assert.AreEqual(m.TriangleCount, fixedMesh.TriangleCount, name);
                Assert.AreEqual(0, report.FlippedTriangles, name);
                Assert.IsTrue(report.IsClosed, name);
                Assert.IsTrue(report.IsManifold, name);
                Assert.AreEqual(m.SignedVolume(), report.EnclosedVolume, 1e-9f, name);
                Assert.AreEqual(m.TotalArea(), report.SurfaceArea, 1e-6f, name);
            }
        }
    }
}
