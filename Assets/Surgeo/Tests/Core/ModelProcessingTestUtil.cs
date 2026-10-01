using System.IO;
using NUnit.Framework;
using Surgeo.Core.Geometry;
using Surgeo.Core.IO;
using Surgeo.Core.Topology;

namespace Surgeo.Tests
{
    /// <summary>Shared helpers for the model processing tests (sample model lookup, topology facts).</summary>
    internal static class ModelProcessingTestUtil
    {
        /// <summary>Walks up from the test directory until a SampleModels folder is found. Null when absent.</summary>
        public static string FindSampleModelsRoot()
        {
            string dir = TestContext.CurrentContext.TestDirectory;
            for (int i = 0; i < 12 && dir != null; i++)
            {
                string candidate = Path.Combine(dir, "SampleModels");
                if (Directory.Exists(candidate)) return candidate;
                dir = Path.GetDirectoryName(dir);
            }
            return null;
        }

        /// <summary>Loads SampleModels/relativePath or ignores the test when the folder is not available.</summary>
        public static MeshData LoadSampleOrIgnore(string relativePath)
        {
            string root = FindSampleModelsRoot();
            if (root == null) Assert.Ignore("SampleModels folder not found; skipping model based test.");
            string path = Path.Combine(root, relativePath);
            if (!File.Exists(path)) Assert.Ignore("Sample model missing: " + path);
            return ObjIO.Load(path);
        }

        public static int BoundaryEdges(MeshData m)
        {
            var topo = TopologyMesh.Build(m);
            topo.CountEdgeTypes(out int boundary, out _, out _);
            return boundary;
        }

        public static int NonManifoldEdges(MeshData m)
        {
            var topo = TopologyMesh.Build(m);
            topo.CountEdgeTypes(out _, out _, out int nonManifold);
            return nonManifold;
        }

        public static int EulerCharacteristic(MeshData m)
        {
            var topo = TopologyMesh.Build(m);
            return m.VertexCount - topo.EdgeCount + m.TriangleCount;
        }

        public static int ComponentCount(MeshData m)
        {
            var topo = TopologyMesh.Build(m);
            var labels = new int[topo.TriangleSlotCount];
            return topo.TriangleComponents(labels);
        }

        /// <summary>Counts triangles with repeated indices, zero area or quality below minQuality.</summary>
        public static int DegenerateTriangles(MeshData m, float minQuality)
        {
            int n = 0;
            for (int t = 0; t < m.TriangleCount; t++)
            {
                m.GetTriangle(t, out int a, out int b, out int c);
                if (a == b || b == c || a == c) { n++; continue; }
                var q = Surgeo.Core.MathUtil.TriangleQuality(m.Positions[a], m.Positions[b], m.Positions[c]);
                if (!(m.TriangleArea(t) > 0f) || q < minQuality) n++;
            }
            return n;
        }

        public static void AssertFinite(MeshData m)
        {
            for (int i = 0; i < m.Positions.Length; i++) Assert.IsTrue(m.Positions[i].IsFinite, "vertex " + i + " not finite");
            if (m.HasNormals) for (int i = 0; i < m.Normals.Length; i++) Assert.IsTrue(m.Normals[i].IsFinite, "normal " + i + " not finite");
        }

        public static void AssertIndicesValid(MeshData m)
        {
            Assert.IsTrue(m.ValidateIndices(out string error), error);
            Assert.AreEqual(m.TriangleCount, m.TriangleSubMeshIds == null ? m.TriangleCount : m.TriangleSubMeshIds.Length, "TriangleSubMeshIds length");
            int covered = 0;
            for (int s = 0; s < m.SubMeshCount; s++) covered += m.SubMeshes[s].IndexCount;
            Assert.AreEqual(m.Triangles.Length, covered, "submesh ranges must cover all triangles");
        }

        public static void AssertNoUnusedVertices(MeshData m)
        {
            var used = new bool[m.VertexCount];
            for (int i = 0; i < m.Triangles.Length; i++) used[m.Triangles[i]] = true;
            for (int i = 0; i < used.Length; i++) Assert.IsTrue(used[i], "vertex " + i + " is unused");
        }
    }
}
