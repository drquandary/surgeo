using NUnit.Framework;
using Surgeo.Core;
using Surgeo.Core.Geometry;
using Surgeo.Core.Tissue;

namespace Surgeo.Tests.Core
{
    public class BiliaryTreeTests
    {
        static Vec3[] GallbladderLine(out float[] radii)
        {
            // Neck at (0, 0, 0) to the fundus 6 cm along -y, radius 4 mm at the neck to 12 mm.
            var pts = new Vec3[7];
            radii = new float[7];
            for (int i = 0; i < 7; i++) { pts[i] = new Vec3(0f, -0.01f * i, 0f); radii[i] = 0.004f + 0.008f * i / 6f; }
            return pts;
        }

        [Test]
        public void LineRunsFromTheJunctionThroughTheDuctToTheFundus()
        {
            Vec3[] gb = GallbladderLine(out float[] r);
            var junction = new Vec3(0.02f, 0.01f, 0f);
            BiliaryTree.Line line = BiliaryTree.Build(junction, gb, r, 0.0016f, 0.008f, new Vec3(0f, 0f, -1f), 0.004f, 0.002f);
            Assert.AreEqual(junction.x, line.Points[0].x, 1e-6f, "starts at the junction");
            Assert.AreEqual(gb[6].y, line.Points[line.Points.Length - 1].y, 1e-6f, "ends at the fundus");
            Assert.AreEqual(gb[0].x, line.Points[line.Neck].x, 1e-6f, "the neck index is the gall bladder's first point");
            Assert.AreEqual(line.Points.Length, line.Radii.Length);
            for (int i = 0; i < line.Neck; i++) Assert.AreEqual(0.0016f, line.Radii[i], 1e-7f, "the duct keeps its radius");
            Assert.AreEqual(0.0016f, line.Radii[line.Neck], 1e-6f, "the neck starts at the duct's radius");
            Assert.AreEqual(r[6], line.Radii[line.Radii.Length - 1], 1e-6f, "the fundus has the gall bladder's radius");
            for (int i = line.Neck + 1; i < line.Radii.Length; i++) Assert.GreaterOrEqual(line.Radii[i] + 1e-7f, line.Radii[i - 1], "widening into the gall bladder");
            // The duct bows towards -z (in front) and is longer than the straight distance.
            float minZ = 0f;
            for (int i = 0; i < line.Neck; i++) minZ = System.Math.Min(minZ, line.Points[i].z);
            Assert.Less(minZ, -0.001f, "bowed in front");
            Assert.Greater(line.DuctLength, Vec3.Distance(junction, gb[0]));
            // Even steps along the duct.
            for (int i = 1; i <= line.Neck; i++) Assert.Less(Vec3.Distance(line.Points[i - 1], line.Points[i]), 0.004f);
        }

        [Test]
        public void AtAndShareAgreeOnAStraightLine()
        {
            var pts = new[] { new Vec3(0f, 0f, 0f), new Vec3(0.01f, 0f, 0f), new Vec3(0.03f, 0f, 0f) };
            Assert.AreEqual(0.015f, BiliaryTree.At(pts, 0.5f).x, 1e-6f);
            Assert.AreEqual(0f, BiliaryTree.At(pts, 0f).x, 1e-6f);
            Assert.AreEqual(0.03f, BiliaryTree.At(pts, 1f).x, 1e-6f);
            Assert.AreEqual(1f / 3f, BiliaryTree.ShareOf(pts, 1), 1e-5f);
        }

        [Test]
        public void VesselIsAGentleCurveBetweenItsEnds()
        {
            var a = new Vec3(0f, 0f, 0f);
            var b = new Vec3(0.02f, 0f, 0f);
            Vec3[] v = BiliaryTree.Vessel(a, b, new Vec3(0f, 1f, 0f), 0.003f, 0.002f);
            Assert.AreEqual(0f, Vec3.Distance(v[0], a), 1e-6f);
            Assert.AreEqual(0f, Vec3.Distance(v[v.Length - 1], b), 1e-6f);
            float maxY = 0f;
            foreach (Vec3 p in v) maxY = System.Math.Max(maxY, p.y);
            Assert.AreEqual(0.0015f, maxY, 2e-4f, "a quadratic curve reaches half its control point's offset");
        }
    }
}
