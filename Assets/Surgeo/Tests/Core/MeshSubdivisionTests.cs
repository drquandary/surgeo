using System;
using System.Collections.Generic;
using NUnit.Framework;
using Surgeo.Core;
using Surgeo.Core.Geometry;
using Surgeo.Core.Topology;

namespace Surgeo.Tests
{
    /// <summary>
    /// MeshSubdivision.Midpoint keeps the surface where it was (area, border, winding), shares edge midpoints between
    /// neighbouring triangles, interpolates normals and UVs, and scales the submesh ranges; MeshRegionExtractor.Split
    /// divides a mesh into a window and the rest whose borders coincide vertex for vertex.
    /// </summary>
    public class MeshSubdivisionTests
    {
        [Test]
        public void MidpointMultipliesTrianglesByFourPerLevelAndKeepsTheSurface()
        {
            MeshData plane = ProceduralMeshes.Plane(1f, 0.6f, 4, 3, "plane");
            MeshData one = MeshSubdivision.Midpoint(plane, 1);
            MeshData two = MeshSubdivision.Midpoint(plane, 2, "fine");

            Assert.AreEqual(plane.TriangleCount * 4, one.TriangleCount);
            Assert.AreEqual(plane.TriangleCount * 16, two.TriangleCount);
            Assert.AreEqual("fine", two.Name);
            Assert.IsTrue(two.ValidateIndices(out string error), error);
            Assert.AreEqual(plane.TotalArea(), two.TotalArea(), 1e-4f, "flat subdivision keeps the area");
            // Euler: a grid of (a+1)(b+1) vertices subdivided once has (2a+1)(2b+1) vertices when midpoints are shared.
            Assert.AreEqual((2 * 4 + 1) * (2 * 3 + 1), one.VertexCount, "edge midpoints are shared, not duplicated");
            // Winding: every sub triangle faces the way its parent faced.
            for (int t = 0; t < two.TriangleCount; t++)
                Assert.Greater(Vec3.Dot(two.TriangleNormal(t), plane.TriangleNormal(t / 16)), 0.99f, "triangle " + t + " keeps the winding");
            // Normals and UVs survive and normals stay unit length.
            Assert.IsTrue(two.HasNormals && two.HasUVs);
            for (int i = 0; i < two.VertexCount; i++) Assert.AreEqual(1f, two.Normals[i].Length, 1e-4f);
            // The source is not modified.
            Assert.AreEqual(4 * 3 * 2, plane.TriangleCount);
        }

        [Test]
        public void MidpointBorderStaysOnTheSourceBorder()
        {
            MeshData plane = ProceduralMeshes.Plane(1f, 1f, 3, 3, "plane");
            MeshData fine = MeshSubdivision.Midpoint(plane, 2);
            TopologyMesh topo = TopologyMesh.Build(fine);
            Bounds3 b = plane.ComputeBounds();
            int border = 0;
            for (int v = 0; v < fine.VertexCount; v++)
            {
                if (!topo.IsBoundaryVertex(v)) continue;
                border++;
                Vec3 p = fine.Positions[v];
                bool onEdge = MathF.Abs(p.x - b.Min.x) < 1e-5f || MathF.Abs(p.x - b.Max.x) < 1e-5f || MathF.Abs(p.z - b.Min.z) < 1e-5f || MathF.Abs(p.z - b.Max.z) < 1e-5f;
                Assert.IsTrue(onEdge, "border vertex " + v + " " + p + " lies on the source border");
            }
            Assert.AreEqual(4 * 12, border, "3 segments per side, 4x after two levels: 12 border edges per side");
        }

        [Test]
        public void MidpointInterpolatesNormalsAndScalesSubmeshes()
        {
            // Two triangles in two submeshes with different vertex normals.
            var positions = new[] { new Vec3(0f, 0f, 0f), new Vec3(1f, 0f, 0f), new Vec3(0f, 0f, 1f), new Vec3(1f, 0f, 1f) };
            var mesh = new MeshData(positions, new[] { 0, 2, 1, 1, 2, 3 }, "quad")
            {
                Normals = new[] { new Vec3(0f, 1f, 0f), new Vec3(1f, 1f, 0f).Normalized, new Vec3(0f, 1f, 1f).Normalized, new Vec3(0f, 1f, 0f) },
                SubMeshes = new[] { new SubMeshRange(0, 3, 0), new SubMeshRange(3, 3, 1) }
            };
            MeshData fine = MeshSubdivision.Midpoint(mesh, 1);
            Assert.AreEqual(2, fine.SubMeshCount);
            Assert.AreEqual(0, fine.SubMeshes[0].IndexStart);
            Assert.AreEqual(12, fine.SubMeshes[0].IndexCount);
            Assert.AreEqual(12, fine.SubMeshes[1].IndexStart);
            Assert.AreEqual(12, fine.SubMeshes[1].IndexCount);
            Assert.AreEqual(1, fine.SubMeshes[1].MaterialIndex);
            // The midpoint of edge (0,1) has the normalized mean of both normals.
            int mid = -1;
            for (int i = 4; i < fine.VertexCount; i++) if (Vec3.Distance(fine.Positions[i], new Vec3(0.5f, 0f, 0f)) < 1e-6f) mid = i;
            Assert.GreaterOrEqual(mid, 0, "midpoint of edge 0-1 exists");
            Vec3 expected = (mesh.Normals[0] + mesh.Normals[1]).Normalized;
            Assert.Less(Vec3.Distance(fine.Normals[mid], expected), 1e-5f);
        }

        [Test]
        public void SplitGivesWindowAndRestWithMatchingBorders()
        {
            MeshData plane = ProceduralMeshes.Plane(1f, 1f, 10, 10, "skin");
            int n = MeshRegionExtractor.Split(plane, c => MathF.Abs(c.x) < 0.2f && MathF.Abs(c.z) < 0.2f, out MeshData window, out MeshData rest, "window", "rest");

            Assert.AreEqual(n, window.TriangleCount);
            Assert.Greater(n, 0);
            Assert.AreEqual(plane.TriangleCount, window.TriangleCount + rest.TriangleCount, "every triangle goes to one side");
            Assert.AreEqual("window", window.Name);
            Assert.AreEqual("rest", rest.Name);
            Assert.IsTrue(window.ValidateIndices(out string e1), e1);
            Assert.IsTrue(rest.ValidateIndices(out string e2), e2);
            Assert.AreEqual(1, window.SubMeshCount);
            Assert.AreEqual(window.Triangles.Length, window.SubMeshes[0].IndexCount);
            // Every border vertex of the window is also a vertex of the rest (same position): no gap at the seam.
            TopologyMesh topo = TopologyMesh.Build(window);
            var restPositions = new HashSet<(float, float, float)>();
            foreach (Vec3 p in rest.Positions) restPositions.Add((p.x, p.y, p.z));
            int border = 0;
            for (int v = 0; v < window.VertexCount; v++)
            {
                if (!topo.IsBoundaryVertex(v)) continue;
                border++;
                Vec3 p = window.Positions[v];
                Assert.IsTrue(restPositions.Contains((p.x, p.y, p.z)), "window border vertex " + p + " exists in the rest");
            }
            Assert.Greater(border, 8);
            Assert.AreEqual(plane.TotalArea(), window.TotalArea() + rest.TotalArea(), 1e-4f);
        }
    }
}
