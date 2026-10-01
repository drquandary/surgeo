using System.Collections.Generic;
using NUnit.Framework;
using Surgeo.Core;
using Surgeo.Core.Geometry;
using Surgeo.Core.Spatial;
using Surgeo.Core.Topology;

namespace Surgeo.Tests
{
    public class FoundationTests
    {
        [Test]
        public void IcoSphereIsClosedManifold()
        {
            var m = ProceduralMeshes.IcoSphere(0.1f, 3);
            var topo = TopologyMesh.Build(m);
            topo.CountEdgeTypes(out int boundary, out int manifold, out int nonManifold);
            Assert.AreEqual(0, boundary);
            Assert.AreEqual(0, nonManifold);
            // Euler: V - E + F = 2 for a sphere.
            Assert.AreEqual(2, m.VertexCount - topo.EdgeCount + m.TriangleCount);
            Assert.IsNull(topo.Validate());
            var labels = new int[m.VertexCount];
            Assert.AreEqual(1, topo.ConnectedComponents(labels));
        }

        [Test]
        public void TorusEulerCharacteristicIsZero()
        {
            var m = ProceduralMeshes.Torus(0.1f, 0.03f, 24, 12);
            var topo = TopologyMesh.Build(m);
            topo.CountEdgeTypes(out int boundary, out _, out int nonManifold);
            Assert.AreEqual(0, boundary);
            Assert.AreEqual(0, nonManifold);
            Assert.AreEqual(0, m.VertexCount - topo.EdgeCount + m.TriangleCount);
        }

        [Test]
        public void PlaneHasOneBoundaryLoop()
        {
            var m = ProceduralMeshes.Plane(1f, 1f, 4, 4);
            var topo = TopologyMesh.Build(m);
            topo.CountEdgeTypes(out int boundary, out _, out _);
            Assert.AreEqual(16, boundary);
            var loops = topo.BoundaryLoops();
            Assert.AreEqual(1, loops.Count);
            Assert.AreEqual(16, loops[0].Count);
        }

        [Test]
        public void TopologyEditsStayConsistent()
        {
            var m = ProceduralMeshes.Plane(1f, 1f, 3, 3);
            var topo = TopologyMesh.Build(m);
            int before = topo.AliveTriangleCount;
            topo.RemoveTriangle(0);
            Assert.AreEqual(before - 1, topo.AliveTriangleCount);
            int v = topo.AddVertex();
            topo.GetTriangle(1, out int a, out int b, out int c);
            topo.ReplaceCorner(1, a, v);
            Assert.IsTrue(topo.TriangleHasVertex(1, v));
            Assert.IsFalse(topo.TriangleHasVertex(1, a));
            Assert.IsNull(topo.Validate());
            var map = topo.Compact();
            Assert.AreEqual(-1, map[0]);
            Assert.IsNull(topo.Validate());
        }

        [Test]
        public void BvhClosestPointAndInside()
        {
            var m = ProceduralMeshes.IcoSphere(0.1f, 3);
            var bvh = new TriangleBVH(m);
            int tri = bvh.ClosestPoint(new Vec3(0.2f, 0f, 0f), out Vec3 closest, out _);
            Assert.GreaterOrEqual(tri, 0);
            Assert.AreEqual(0.1f, closest.Length, 0.003f);
            Assert.IsTrue(bvh.IsInside(Vec3.Zero));
            Assert.IsTrue(bvh.IsInside(new Vec3(0.05f, 0.02f, -0.03f)));
            Assert.IsFalse(bvh.IsInside(new Vec3(0.2f, 0f, 0f)));
            Assert.Less(bvh.SignedDistance(Vec3.Zero), 0f);
            int hit = bvh.Raycast(new Vec3(0f, 0f, -1f), Vec3.UnitZ, out float t);
            Assert.GreaterOrEqual(hit, 0);
            Assert.AreEqual(0.9f, t, 0.003f);
            var list = new List<int>();
            bvh.QueryBox(new Bounds3(new Vec3(0.09f, -0.01f, -0.01f), new Vec3(0.11f, 0.01f, 0.01f)), list);
            Assert.Greater(list.Count, 0);
        }

        [Test]
        public void SpatialHashFindsNeighbours()
        {
            var pts = new Vec3[1000];
            for (int i = 0; i < pts.Length; i++) pts[i] = new Vec3(MathUtil.Hash01(i), MathUtil.Hash01(i + 5000), MathUtil.Hash01(i + 9000));
            var hash = new SpatialHash(0.1f, pts.Length);
            hash.BuildPoints(pts);
            var result = new List<int>();
            Vec3 c = new Vec3(0.5f, 0.5f, 0.5f);
            hash.QuerySphere(c, 0.1f, result);
            int bruteForce = 0;
            for (int i = 0; i < pts.Length; i++) if (Vec3.Distance(pts[i], c) <= 0.1f) bruteForce++;
            int found = 0;
            foreach (int id in result) if (Vec3.Distance(pts[id], c) <= 0.1f) found++;
            Assert.AreEqual(bruteForce, found);
        }

        [Test]
        public void ObjRoundTrip()
        {
            var m = ProceduralMeshes.TwoMaterialSphere();
            string text = Surgeo.Core.IO.ObjIO.ToText(m);
            var back = Surgeo.Core.IO.ObjIO.ParseText(text);
            Assert.AreEqual(m.TriangleCount, back.TriangleCount);
            Assert.AreEqual(2, back.SubMeshCount);
        }

        [Test]
        public void PolarDecompositionRecoversRotation()
        {
            var r = Quat.AxisAngle(new Vec3(1, 2, 3), 0.7f).ToMat3();
            var s = Mat3.Scale(new Vec3(2f, 0.5f, 1.5f));
            var a = r * s;
            var rec = Mat3.PolarRotation(a);
            for (int i = 0; i < 3; i++)
                Assert.IsTrue(Vec3.ApproxEqual(rec.Column(i), r.Column(i), 1e-3f), "column " + i);
        }
    }
}
