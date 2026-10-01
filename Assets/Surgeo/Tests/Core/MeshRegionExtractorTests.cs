using System.Collections.Generic;
using NUnit.Framework;
using Surgeo.Core;
using Surgeo.Core.Geometry;

namespace Surgeo.Tests
{
    /// <summary>
    /// MeshRegionExtractor: only triangles whose centroid lies inside the box survive, the result is compact and keeps
    /// attributes, an empty box gives an empty mesh, the band box helper keeps the requested slab and half, and the
    /// abdomen band of the BodyParts3D skin (when the sample folder is present) is a real open patch of a few thousand
    /// triangles rather than the whole body.
    /// </summary>
    public class MeshRegionExtractorTests
    {
        [Test]
        public void KeepsOnlyTrianglesWithCentroidInsideTheBox()
        {
            MeshData plane = ProceduralMeshes.Plane(1f, 1f, 10, 10, "plane");
            // Right half of the sheet (x > 0), full extent in y and z.
            var box = new Bounds3(new Vec3(0f, -1f, -1f), new Vec3(1f, 1f, 1f));
            MeshData region = MeshRegionExtractor.ExtractByBounds(plane, box, "right");

            Assert.Greater(region.TriangleCount, 0);
            Assert.Less(region.TriangleCount, plane.TriangleCount);
            for (int t = 0; t < region.TriangleCount; t++)
            {
                Assert.IsTrue(box.Contains(region.TriangleCentroid(t)), "triangle " + t + " centroid is inside the box");
            }
            // Every source triangle inside the box is present: counts match a direct scan.
            int expected = 0;
            for (int t = 0; t < plane.TriangleCount; t++) if (box.Contains(plane.TriangleCentroid(t))) expected++;
            Assert.AreEqual(expected, region.TriangleCount);
            // Compact: no unused vertices, attributes carried over.
            var used = new HashSet<int>(region.Triangles);
            Assert.AreEqual(region.VertexCount, used.Count, "no dangling vertices");
            Assert.IsTrue(region.HasNormals);
            Assert.IsTrue(region.HasUVs);
            Assert.AreEqual("right", region.Name);
            Assert.IsTrue(region.ValidateIndices(out string error), error);
            // Source untouched.
            Assert.AreEqual(200, plane.TriangleCount);
        }

        [Test]
        public void CollectReportsIndicesInOrderAndEmptyBoxGivesEmptyMesh()
        {
            MeshData cube = ProceduralMeshes.Cube(1f, 2, "cube");
            var top = new Bounds3(new Vec3(-1f, 0.4f, -1f), new Vec3(1f, 1f, 1f));
            var list = new List<int>();
            int n = MeshRegionExtractor.CollectTrianglesInBounds(cube, top, list);
            Assert.AreEqual(n, list.Count);
            Assert.AreEqual(8, n, "the +Y face of a 2 segment cube is 8 triangles");
            for (int i = 1; i < list.Count; i++) Assert.Greater(list[i], list[i - 1], "ascending triangle order");

            var far = new Bounds3(new Vec3(10f, 10f, 10f), new Vec3(11f, 11f, 11f));
            MeshData empty = MeshRegionExtractor.ExtractByBounds(cube, far);
            Assert.IsNotNull(empty);
            Assert.AreEqual(0, empty.TriangleCount);
            Assert.AreEqual(0, empty.VertexCount);
            Assert.AreEqual(0, MeshRegionExtractor.CollectTrianglesInBounds(cube, Bounds3.Empty, new List<int>()), "an invalid box keeps nothing");
        }

        [Test]
        public void SubMeshIdsSurviveAndRangesAreRebuilt()
        {
            MeshData two = ProceduralMeshes.TwoMaterialSphere(0.1f);
            Assert.AreEqual(2, two.SubMeshCount);
            var box = new Bounds3(new Vec3(-1f, -1f, -1f), new Vec3(1f, 0.02f, 1f)); // lower part: both materials present
            MeshData region = MeshRegionExtractor.ExtractByBounds(two, box);
            Assert.AreEqual(2, region.SubMeshCount);
            Assert.IsNotNull(region.TriangleSubMeshIds);
            int covered = 0;
            for (int s = 0; s < region.SubMeshCount; s++) covered += region.SubMeshes[s].IndexCount;
            Assert.AreEqual(region.Triangles.Length, covered, "ranges cover every triangle");
            Assert.Greater(region.SubMeshes[0].TriangleCount, 0);
            Assert.Greater(region.SubMeshes[1].TriangleCount, 0);
            for (int t = 0; t < region.TriangleCount; t++) Assert.LessOrEqual(region.TriangleCentroid(t).y, 0.02f);
        }

        [Test]
        public void BandBoxKeepsSlabAndHalf()
        {
            var full = new Bounds3(new Vec3(-2f, -3f, 0f), new Vec3(2f, 3f, 10f));
            Bounds3 band = MeshRegionExtractor.BandBox(full, 2, 6f, 3f, 1, -1f);
            Assert.AreEqual(4.5f, band.Min.z, 1e-6f);
            Assert.AreEqual(7.5f, band.Max.z, 1e-6f);
            Assert.AreEqual(-3f, band.Min.y, 1e-6f);
            Assert.AreEqual(0f, band.Max.y, 1e-6f, "negative half keeps y below the middle");
            Assert.AreEqual(-2f, band.Min.x, 1e-6f);
            Assert.AreEqual(2f, band.Max.x, 1e-6f);
            // The band is clamped to the full extent.
            Bounds3 clamped = MeshRegionExtractor.BandBox(full, 2, 0f, 100f, 0, 0f);
            Assert.AreEqual(0f, clamped.Min.z, 1e-6f);
            Assert.AreEqual(10f, clamped.Max.z, 1e-6f);
        }

        [Test]
        public void BodyParts3DSkinAbdomenBandIsAnOpenPatch()
        {
            MeshData skin = ModelProcessingTestUtil.LoadSampleOrIgnore("BodyParts3D/skin_FJ2810.obj");
            MeshData liver = ModelProcessingTestUtil.LoadSampleOrIgnore("BodyParts3D/liver_segment_FJ2824.obj");
            Bounds3 skinBounds = skin.ComputeBounds();
            Bounds3 liverBounds = liver.ComputeBounds();
            // BodyParts3D: z is the vertical body axis (largest extent), y the depth axis (smallest extent), millimetres.
            Bounds3 box = MeshRegionExtractor.BandBox(skinBounds, 2, liverBounds.Center.z, 300f, 1, liverBounds.Center.y < skinBounds.Center.y ? -1f : 1f);
            MeshData patch = MeshRegionExtractor.ExtractByBounds(skin, box, "abdomen");
            Assert.Greater(patch.TriangleCount, 1000, "a patch, not a sliver");
            Assert.Less(patch.TriangleCount, skin.TriangleCount / 4, "a patch, not the whole body");
            // Whole triangles are kept, so the rim may overshoot the box by up to one edge length; the centroids never do.
            for (int t = 0; t < patch.TriangleCount; t++) Assert.IsTrue(box.Contains(patch.TriangleCentroid(t)), "centroid " + t + " inside the band");
            Assert.Less(patch.ComputeBounds().Size.z, 400f, "about a 300 mm band");
            Assert.Greater(ModelProcessingTestUtil.BoundaryEdges(patch), 0, "the cut out region has an open rim");
            ModelProcessingTestUtil.AssertFinite(patch);
        }
    }
}
