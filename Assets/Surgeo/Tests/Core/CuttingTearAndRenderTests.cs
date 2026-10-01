using System;
using System.Collections.Generic;
using System.Diagnostics;
using NUnit.Framework;
using Surgeo.Core;
using Surgeo.Core.Deformable;
using Surgeo.Core.Geometry;
using Surgeo.Core.Processing;
using Surgeo.Core.Topology;

namespace Surgeo.Tests
{
    /// <summary>Tearing torn constraints into topology, and cutting a bound high resolution render mesh along with its simulation surface.</summary>
    public class CuttingTearAndRenderTests
    {
        [Test]
        public void TearingARowOfEdgesOpensThePlaneAndFinallySplitsIt()
        {
            var state = CuttingTestUtil.SurfaceState(ProceduralMeshes.ValidationShape("plane"));
            // Row z = 0 of the 13 x 13 vertex grid: vertices 78 .. 90, horizontal edges (78 + x, 79 + x).
            const int row = 6 * 13;
            for (int x = 0; x < 12; x++) Assert.IsTrue(state.Surface.HasEdge(row + x, row + x + 1), "row edge " + x);
            int boundaryBefore = CuttingTestUtil.BoundaryEdges(state);
            int particlesBefore = state.ParticleCount;
            float massBefore = CuttingTestUtil.TotalMass(state);
            var result = new CutResult();
            // Three interior edges in the middle of the row, as the solver would tear them.
            var torn = new List<int> { row + 4, row + 5, row + 5, row + 6, row + 6, row + 7 };
            int opened = TearProcessor.ProcessTears(state, torn, result);
            TestContext.WriteLine("tear 3: opened " + opened + ", " + result);
            Assert.AreEqual(3, opened);
            CuttingTestUtil.AssertConsistent(state, "three tears");
            Assert.AreEqual(1, CuttingTestUtil.Components(state));
            Assert.Greater(CuttingTestUtil.BoundaryEdges(state), boundaryBefore, "boundary edges grow");
            // The first tear had closed fans on both ends, so it peeled a triangle (four boundary edges); the next two found an open fan (two each).
            Assert.AreEqual(boundaryBefore + 4 + 2 + 2, CuttingTestUtil.BoundaryEdges(state), "boundary edges of the slit");
            Assert.Greater(state.ParticleCount, particlesBefore, "duplicates were created");
            Assert.AreEqual(massBefore, CuttingTestUtil.TotalMass(state), massBefore * 1e-6f, "mass conserved");
            for (int x = 4; x <= 7; x++) Assert.IsTrue((state.Flags[row + x] & ParticleFlags.Boundary) != 0, "torn vertex " + x + " flagged");
            Assert.AreEqual(2, CuttingTestUtil.BoundaryLoops(state), "the rim and the slit");
            for (int i = 0; i < state.Distance.Count; i++)
            {
                var c = state.Distance.Items[i];
                // The three torn edges must not be bridged by a structural constraint between originals across the slit.
                for (int x = 4; x < 7; x++)
                    Assert.IsFalse(c.Type == DistanceConstraintType.Structural && ((c.A == row + x && c.B == row + x + 1) || (c.B == row + x && c.A == row + x + 1)) && state.Surface.EdgeTriangleCount(c.A, c.B) == 2, "torn edge " + x + " still has two triangles");
            }

            // The whole row, rim to rim: two pieces.
            var whole = new List<int>();
            for (int x = 0; x < 12; x++) { whole.Add(row + x); whole.Add(row + x + 1); }
            var r2 = new CutResult();
            int opened2 = TearProcessor.ProcessTears(state, whole, r2);
            TestContext.WriteLine("tear row: opened " + opened2 + ", " + r2);
            Assert.AreEqual(9, opened2, "the three already torn edges are skipped");
            CuttingTestUtil.AssertConsistent(state, "row torn");
            Assert.AreEqual(2, CuttingTestUtil.Components(state, out int[] labels), "torn in two");
            Assert.AreEqual(massBefore, CuttingTestUtil.TotalMass(state), massBefore * 1e-6f);
            // Vertices above and below the row are in different pieces.
            Assert.AreNotEqual(labels[row - 13 + 6], labels[row + 13 + 6]);
            // Ignoring pairs that are not edges, boundary edges or already torn edges.
            Assert.AreEqual(0, TearProcessor.ProcessTears(state, new List<int> { 0, 1, 0, 5, row + 3, row + 4 }, new CutResult()));
        }

        [Test]
        public void TearAlongASphereRidgeKeepsTheTopologyValid()
        {
            var state = CuttingTestUtil.SurfaceState(ProceduralMeshes.IcoSphere(0.05f, 2));
            // Walk a chain of edges from vertex 0 outward by always taking the neighbour with the largest x.
            var chain = new List<int>();
            var neighbours = new List<int>();
            int cur = 0;
            var used = new HashSet<int> { 0 };
            for (int k = 0; k < 8; k++)
            {
                state.Surface.GetVertexNeighbours(cur, neighbours);
                int best = -1;
                float bestX = float.MinValue;
                foreach (int nb in neighbours) if (!used.Contains(nb) && state.Positions[nb].x > bestX) { bestX = state.Positions[nb].x; best = nb; }
                if (best < 0) break;
                chain.Add(cur); chain.Add(best);
                used.Add(best);
                cur = best;
            }
            var result = new CutResult();
            int opened = TearProcessor.ProcessTears(state, chain, result);
            TestContext.WriteLine("sphere tear: " + opened + " edges opened, " + result);
            Assert.AreEqual(chain.Count / 2, opened);
            CuttingTestUtil.AssertConsistent(state, "sphere tear");
            Assert.AreEqual(1, CuttingTestUtil.Components(state));
            Assert.AreEqual(2 * opened + 2, CuttingTestUtil.BoundaryEdges(state), "a peel for the first edge, an open fan split for the rest");
        }

        [Test]
        public void RenderMeshFollowsTheSimulationCut()
        {
            var render = ProceduralMeshes.Blob(0.1f, 4, 0.3f, 3, "blob4");
            Assert.AreEqual(5120, render.TriangleCount);
            var sim = MeshSimplifier.Simplify(render, SimplifyOptions.ForTriangles(800));
            var settings = CuttingTestUtil.Settings();
            var asset = new SoftBodyAssetData();
            var report = new BuildReport();
            SimulationMeshGenerator.GenerateSurface(sim, MaterialPresetData.Liver(), settings, asset, report);
            RenderMeshBinder.Bind(render, asset, settings, report);
            Assert.AreEqual(render.VertexCount, report.BoundRenderVertices);
            var state = SoftBodyState.FromAsset(asset, MaterialPresetData.Liver());
            var renderState = RenderMeshState.FromMesh(render, asset.Binding);
            Assert.AreEqual(render.VertexCount, renderState.VertexCount);
            Assert.IsNull(renderState.Topology.Validate());
            float diag = render.ComputeBounds().Size.Length;
            float spacing = state.ParticleSpacing;

            // A plane through the centre, larger than the blob.
            var sweep = CuttingTestUtil.Sweep(new Vec3(-0.2f, 0f, 0.003f), new Vec3(0.2f, 0f, 0.003f), Vec3.UnitY, 0.2f);
            var cutSettings = CuttingTestUtil.DefaultSettings();
            cutSettings.MaxTrianglesPerCut = 2048;
            var simResult = new CutResult();
            Assert.IsTrue(new SurfaceCutter().Cut(state, in sweep, cutSettings, simResult), simResult.Reason);
            CuttingTestUtil.AssertConsistent(state, "sim");
            Assert.AreEqual(2, CuttingTestUtil.Components(state, out int[] simLabels));
            var renderCutter = new RenderMeshCutter();
            var sw = Stopwatch.StartNew();
            Assert.IsTrue(renderCutter.Cut(renderState, state, in sweep, cutSettings, simResult), renderCutter.LastResult.Reason);
            sw.Stop();
            var rr = renderCutter.LastResult;
            TestContext.WriteLine("render cut: " + rr + " (" + sw.Elapsed.TotalMilliseconds.ToString("0.##") + " ms: detect " + renderCutter.LastDetectMilliseconds.ToString("0.##") + ", topology " + renderCutter.LastTopologyMilliseconds.ToString("0.##") + ", rebind " + renderCutter.LastRebindMilliseconds.ToString("0.##") + " for " + renderCutter.LastReboundVertices + " vertices); sim " + simResult);
            Assert.IsNull(renderState.Topology.Validate());
            var renderLabels = new int[renderState.VertexCount];
            Assert.AreEqual(2, renderState.Topology.ConnectedComponents(renderLabels), "render mesh split like the simulation surface");
            Assert.AreEqual(renderState.VertexCount, renderState.Binding.Entries.Length, "binding trimmed to the vertex count");
            Assert.Less(sw.Elapsed.TotalMilliseconds, 500.0, "render cut in well under half a second (typically a few ms)");
            Assert.AreEqual(renderState.Topology.TriangleSlotCount, renderState.TriangleSubMesh.Count);
            for (int v = 0; v < renderState.VertexCount; v++)
            {
                var e = renderState.Binding.Entries[v];
                Assert.AreNotEqual(BindingKind.Unbound, e.Kind, "render vertex " + v + " bound");
                Assert.IsTrue(state.Surface.IsAlive(e.Element), "render vertex " + v + " bound to an alive slot");
            }
            // Apply at rest reproduces the render positions: exactly away from the cut, within a few percent of the diagonal near it.
            var outPos = new Vec3[renderState.VertexCount];
            RenderMeshBinder.Apply(renderState.Binding, state.Positions, state.Surface.RawTriangles, outPos);
            float maxFar = 0f, maxNear = 0f;
            int nearCount = 0;
            for (int v = 0; v < renderState.VertexCount; v++)
            {
                float d = DistanceToPolyline(renderState.Positions[v], simResult.CutPolyline);
                float err = Vec3.Distance(outPos[v], renderState.Positions[v]);
                if (d > 2f * spacing) maxFar = MathF.Max(maxFar, err); else { maxNear = MathF.Max(maxNear, err); nearCount++; }
            }
            TestContext.WriteLine("rest error: far " + maxFar.ToString("0.#######") + ", near (" + nearCount + " vertices) " + maxNear.ToString("0.#######") + ", diag " + diag.ToString("0.###"));
            Assert.Less(maxFar, 1e-3f * diag);
            Assert.Less(maxNear, 0.05f * diag);
            Assert.Greater(nearCount, 100);

            // Each render piece follows its own simulation piece when the halves move apart.
            int sideLabel1 = simLabels[simResult.Boundaries[1].Particles[0]];
            Vec3 shift = simResult.SideDirections[0] * 0.05f;
            for (int i = 0; i < state.ParticleCount; i++) if (simLabels[i] == sideLabel1) state.Positions[i] += shift;
            var moved = new Vec3[renderState.VertexCount];
            RenderMeshBinder.Apply(renderState.Binding, state.Positions, state.Surface.RawTriangles, moved);
            var sum = new Vec3[2];
            var count = new int[2];
            var mismatched = 0;
            for (int v = 0; v < renderState.VertexCount; v++)
            {
                Vec3 delta = moved[v] - outPos[v];
                int l = renderLabels[v];
                if (l < 0) continue;
                sum[l] += delta; count[l]++;
                // A vertex must move either by the shift or not at all.
                bool stayed = delta.Length < 1e-4f, shifted = Vec3.Distance(delta, shift) < 1e-4f;
                if (!stayed && !shifted) mismatched++;
            }
            Vec3 c0 = sum[0] / Math.Max(1, count[0]), c1 = sum[1] / Math.Max(1, count[1]);
            TestContext.WriteLine("piece displacements " + c0 + " and " + c1 + " for a shift of " + shift + ", mismatched vertices " + mismatched);
            bool zeroFirst = c0.Length < c1.Length;
            Vec3 stayCentroid = zeroFirst ? c0 : c1, moveCentroid = zeroFirst ? c1 : c0;
            Assert.Less(stayCentroid.Length, 0.01f, "the untouched piece stays");
            Assert.Less(Vec3.Distance(moveCentroid, shift), 0.01f, "the moved piece follows its simulation half");
            Assert.AreEqual(0, mismatched, "no render vertex is bound across the cut");
            // Export keeps every alive triangle and the submesh bookkeeping.
            var exported = renderState.ToMesh();
            Assert.AreEqual(renderState.Topology.AliveTriangleCount, exported.TriangleCount);
            Assert.AreEqual(renderState.VertexCount, exported.VertexCount);
            Assert.IsTrue(exported.ValidateIndices(out string indexError), indexError);
            Assert.AreEqual(exported.TriangleCount, exported.TriangleSubMeshIds.Length);
            Assert.AreEqual(2, ModelProcessingTestUtil.ComponentCount(exported));
        }

        private static float DistanceToPolyline(Vec3 p, List<Vec3> polyline)
        {
            float best = float.MaxValue;
            for (int i = 1; i < polyline.Count; i++)
            {
                Vec3 c = MathUtil.ClosestPointOnSegment(p, polyline[i - 1], polyline[i], out _);
                best = MathF.Min(best, Vec3.Distance(p, c));
            }
            return best;
        }
    }
}
