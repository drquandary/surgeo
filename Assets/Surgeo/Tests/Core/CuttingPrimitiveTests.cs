using System;
using System.Collections.Generic;
using NUnit.Framework;
using Surgeo.Core;
using Surgeo.Core.Deformable;
using Surgeo.Core.Geometry;
using Surgeo.Core.Topology;

namespace Surgeo.Tests
{
    /// <summary>The building blocks: blade sweep geometry, the intersection detector, the local topology editor, boundaries, settings.</summary>
    public class CuttingPrimitiveTests
    {
        [Test]
        public void BladeSweepGeometryHelpers()
        {
            var s = new BladeSweep(new Vec3(0f, 1f, 0f), new Vec3(0f, -1f, 0f), new Vec3(2f, 1f, 0f), new Vec3(2f, -1f, 0f), Vec3.UnitZ, 1f, 3f, 5);
            s.Quad(out Vec3 a, out Vec3 b, out Vec3 c, out Vec3 d);
            Assert.AreEqual(s.Base0, a); Assert.AreEqual(s.Tip0, b); Assert.AreEqual(s.Tip1, c); Assert.AreEqual(s.Base1, d);
            Assert.AreEqual(4f, s.Area, 1e-6f, "2 by 2 quad");
            Assert.IsFalse(s.IsDegenerate);
            Assert.AreEqual(1f, MathF.Abs(s.PlaneNormal.z), 1e-6f, "quad in the XY plane");
            Assert.AreEqual(new Vec3(0f, -1f, 0f), s.Bounds.Min);
            Assert.AreEqual(new Vec3(2f, 1f, 0f), s.Bounds.Max);
            Assert.AreEqual(Vec3.UnitX, s.TravelDirection);
            Assert.AreEqual(2f, s.EdgeLength, 1e-6f);
            Assert.AreEqual(5, s.ToolId);
            Assert.IsTrue(new BladeSweep(Vec3.Zero, Vec3.UnitY, Vec3.Zero, Vec3.UnitY, Vec3.UnitZ, 1f).IsDegenerate, "no travel");
            Assert.IsTrue(new BladeSweep(Vec3.Zero, Vec3.Zero, Vec3.UnitX, Vec3.UnitX, Vec3.UnitZ, 1f).IsDegenerate, "no edge");
            Assert.IsTrue(new BladeSweep(new Vec3(float.NaN), Vec3.Zero, Vec3.UnitX, Vec3.UnitX, Vec3.UnitZ, 1f).IsDegenerate, "NaN");
            var f = BladeSweep.FromSegments(s.Base0, s.Tip0, s.Base1, s.Tip1, 0.5f, 2f, 1);
            Assert.AreEqual(4f, f.Speed, 1e-6f, "2 m in 0.5 s");
            Assert.AreEqual(1f, MathF.Abs(f.Normal.z), 1e-6f);
            var pose = new Pose3(new Vec3(10f, 0f, 0f), Quat.AxisAngle(Vec3.UnitY, MathUtil.PI * 0.5f));
            var moved = s.Transformed(pose);
            Assert.IsTrue(Vec3.ApproxEqual(moved.Base0, pose.TransformPoint(s.Base0), 1e-5f));
            Assert.AreEqual(s.Area, moved.Area, 1e-5f, "rigid motion keeps the area");
        }

        [Test]
        public void DetectorFindsEdgeCrossingsInteriorEndsAndMissesCleanly()
        {
            // Triangle in the XZ plane; the quad is vertical (in XY), crossing it along the line z = 0.3.
            Vec3 p = new Vec3(0f, 0f, 0f), q = new Vec3(1f, 0f, 0f), r = new Vec3(0f, 0f, 1f);
            var pts = new Vec3[16]; var edges = new int[16]; var ts = new float[16];
            var through = new BladeSweep(new Vec3(-1f, 0.5f, 0.3f), new Vec3(-1f, -0.5f, 0.3f), new Vec3(2f, 0.5f, 0.3f), new Vec3(2f, -0.5f, 0.3f), Vec3.UnitZ, 1f);
            Assert.IsTrue(BladeIntersectionDetector.IntersectTriangle(p, q, r, in through, out TriangleCut cut, pts, edges, ts));
            Assert.IsTrue(cut.Edge0 >= 0 && cut.Edge1 >= 0, "both ends on edges");
            Assert.AreNotEqual(cut.Edge0, cut.Edge1);
            Assert.AreEqual(0.7f, cut.Length, 1e-5f, "from x = 0 to x = 0.7 at z = 0.3");
            // One end inside the triangle: the quad starts at x = 0.2.
            var partial = new BladeSweep(new Vec3(0.2f, 0.5f, 0.3f), new Vec3(0.2f, -0.5f, 0.3f), new Vec3(2f, 0.5f, 0.3f), new Vec3(2f, -0.5f, 0.3f), Vec3.UnitZ, 1f);
            Assert.IsTrue(BladeIntersectionDetector.IntersectTriangle(p, q, r, in partial, out cut, pts, edges, ts));
            Assert.IsTrue(cut.Edge0 < 0 || cut.Edge1 < 0, "one interior end");
            Assert.AreEqual(0.5f, cut.Length, 1e-5f);
            Vec3 interior = cut.Edge0 < 0 ? cut.P0 : cut.P1;
            Assert.IsTrue(Vec3.ApproxEqual(interior, new Vec3(0.2f, 0f, 0.3f), 1e-5f));
            // Above the triangle: miss. Tiny quad far away: miss.
            var above = new BladeSweep(new Vec3(-1f, 0.5f, 0.3f), new Vec3(-1f, 0.1f, 0.3f), new Vec3(2f, 0.5f, 0.3f), new Vec3(2f, 0.1f, 0.3f), Vec3.UnitZ, 1f);
            Assert.IsFalse(BladeIntersectionDetector.IntersectTriangle(p, q, r, in above, out _, pts, edges, ts));
            // A corner exactly in the blade plane is a crossing point (ring of vertices under the cut).
            var throughCorner = new BladeSweep(new Vec3(-1f, 0.5f, 0f), new Vec3(-1f, -0.5f, 0f), new Vec3(2f, 0.5f, 0f), new Vec3(2f, -0.5f, 0f), Vec3.UnitZ, 1f);
            Assert.IsTrue(BladeIntersectionDetector.IntersectTriangle(p, q, r, in throughCorner, out cut, pts, edges, ts), "the edge p q lies in the plane");
            Assert.AreEqual(1f, cut.Length, 1e-5f);

            // Hash broad phase agrees with the brute force scan on a sphere.
            var state = CuttingTestUtil.SurfaceState(ProceduralMeshes.IcoSphere(0.1f, 3));
            var sweep = CuttingTestUtil.Sweep(new Vec3(-0.15f, 0.03f, 0.01f), new Vec3(0.15f, 0.03f, 0.01f), Vec3.UnitY, 0.15f);
            var detector = new BladeIntersectionDetector();
            var brute = new List<TriangleCut>();
            var hashed = new List<TriangleCut>();
            detector.Find(state, in sweep, null, brute);
            var hash = BladeIntersectionDetector.BuildTriangleHash(state);
            detector.Find(state, in sweep, hash, hashed);
            Assert.Greater(brute.Count, 40);
            Assert.AreEqual(brute.Count, hashed.Count, "same triangles with and without the hash");
            var slots = new HashSet<int>();
            foreach (var c in brute) slots.Add(c.Slot);
            foreach (var c in hashed) Assert.IsTrue(slots.Contains(c.Slot));
            foreach (var c in brute)
            {
                Assert.IsTrue(c.P0.IsFinite && c.P1.IsFinite);
                Assert.Greater(c.Length, 0f);
                Assert.IsTrue(c.T0 >= 0f && c.T0 <= 1f && c.T1 >= 0f && c.T1 <= 1f);
            }
        }

        [Test]
        public void TopologyEditorSplitsEdgesTrianglesAndFansKeepingValidity()
        {
            // Three triangles around edge (0, 1): a non manifold fin plus a manifold pair.
            var topo = new TopologyMesh(6, 8);
            int t0 = topo.AddTriangle(0, 1, 2), t1 = topo.AddTriangle(1, 0, 3), t2 = topo.AddTriangle(0, 1, 4);
            var attrs = new DynamicArray<int>(8);
            attrs.Add(7); attrs.Add(8); attrs.Add(9);
            var editor = new LocalTopologyEditor(topo, attrs);
            var derived = new List<(int, int)>();
            editor.OnSlotDerived = (parent, child) => derived.Add((parent, child));
            int v = editor.SplitEdge(0, 1, 0.5f, () => topo.AddVertex());
            Assert.AreEqual(6, v);
            Assert.IsNull(topo.Validate());
            Assert.AreEqual(6, topo.AliveTriangleCount, "three triangles became six");
            Assert.AreEqual(3, editor.RemovedSlots.Count);
            Assert.AreEqual(6, editor.AddedSlots.Count);
            Assert.AreEqual(6, derived.Count);
            Assert.IsFalse(topo.HasEdge(0, 1), "the split edge is gone");
            Assert.AreEqual(3, topo.EdgeTriangleCount(0, v));
            Assert.AreEqual(3, topo.EdgeTriangleCount(v, 1));
            Assert.AreEqual(2, topo.EdgeTriangleCount(v, 2), "v to the opposite corner");
            // Winding preserved: the child of (0,1,2) traverses 0 -> v -> 2 and v -> 1 -> 2.
            var tris = new List<int>();
            topo.GetEdgeTriangles(v, 2, tris);
            foreach (int t in tris)
            {
                topo.GetTriangle(t, out int a, out int b, out int c);
                Assert.IsTrue((a == 0 && b == v && c == 2) || (a == v && b == 1 && c == 2), "child (" + a + "," + b + "," + c + ")");
            }
            foreach (var (parent, child) in derived) Assert.AreEqual(attrs[parent], attrs[child], "attribute copied");
            Assert.AreEqual(9, attrs.Count);

            // Interior split of one child.
            int slot = editor.AddedSlots[0];
            topo.GetTriangle(slot, out int sa, out int sb, out int sc);
            int w = editor.SplitTriangleInterior(slot, () => topo.AddVertex());
            Assert.IsNull(topo.Validate());
            Assert.AreEqual(8, topo.AliveTriangleCount);
            Assert.AreEqual(3, topo.VertexValence(w));
            Assert.IsTrue(topo.HasEdge(w, sa) && topo.HasEdge(w, sb) && topo.HasEdge(w, sc));
            Assert.IsTrue(editor.HasTriangle(sa, sb, w) && editor.HasTriangle(sb, sc, w) && editor.HasTriangle(sc, sa, w));
            Assert.IsFalse(editor.HasTriangle(sa, sc, w), "wrong winding is not the same triangle");

            // Vertex split on a grid: the middle vertex of a 3 x 3 patch, path along the middle row.
            var plane = ProceduralMeshes.Plane(1f, 1f, 2, 2);
            var grid = TopologyMesh.Build(plane);
            var positions = new List<Vec3>(plane.Positions);
            var ed = new LocalTopologyEditor(grid);
            var path = new List<int> { 3, 4, 5 };
            var dirs = new List<Vec3> { Vec3.UnitZ, Vec3.UnitZ, Vec3.UnitZ };
            var dups = new List<int>();
            int valenceBefore = grid.VertexValence(4);
            ed.SplitVertexAlongPath(path, dirs, i => positions[i], src => { int d = grid.AddVertex(); positions.Add(positions[src]); return d; }, true, true, dups);
            Assert.IsNull(grid.Validate());
            Assert.AreEqual(3, dups.Count);
            Assert.IsTrue(dups[0] >= 0 && dups[1] >= 0 && dups[2] >= 0, "rim ends and the middle are split");
            Assert.AreEqual(valenceBefore, grid.VertexValence(4) + grid.VertexValence(dups[1]), "the fan is partitioned");
            var labels = new int[grid.VertexCount];
            Assert.AreEqual(2, grid.ConnectedComponents(labels), "the row split separates the patch");
            // Side 1 (the duplicates) lies along +Z: every triangle of the duplicate has a centroid with z > 0.
            foreach (int t in grid.GetVertexTriangles(dups[1]))
            {
                grid.GetTriangle(t, out int a, out int b, out int c);
                Assert.Greater((positions[a] + positions[b] + positions[c]).z, 0f);
            }
            // A closed fan around a single path edge cannot be walked, so the geometric rule applies.
            var plane2 = TopologyMesh.Build(ProceduralMeshes.Plane(1f, 1f, 2, 2));
            var pos2 = new List<Vec3>(ProceduralMeshes.Plane(1f, 1f, 2, 2).Positions);
            var ed2 = new LocalTopologyEditor(plane2);
            int d4 = ed2.SplitVertex(4, -1, 5, Vec3.UnitZ, i => pos2[i], src => { int d = plane2.AddVertex(); pos2.Add(pos2[src]); return d; });
            Assert.GreaterOrEqual(d4, 0);
            Assert.IsNull(plane2.Validate());
            Assert.Greater(ed2.LastSide1Triangles.Count, 0);
            Assert.Less(ed2.LastSide1Triangles.Count, 6);
        }

        [Test]
        public void CutBoundaryQueriesAndSettings()
        {
            var state = CuttingTestUtil.SurfaceState(ProceduralMeshes.ValidationShape("plane"));
            var cutter = new SurfaceCutter();
            var result = new CutResult();
            var sweep = CuttingTestUtil.Sweep(new Vec3(-0.07f, 0f, 0.006f), new Vec3(0.07f, 0f, 0.006f), Vec3.UnitY, 0.02f);
            Assert.IsTrue(cutter.Cut(state, in sweep, CuttingTestUtil.DefaultSettings(), result), result.Reason);
            var near = new List<int>();
            int n = CutBoundary.ParticlesNear(new Vec3(0f, 0f, 0.006f), 0.03f, state.Positions, state.Flags, state.ParticleCount, near);
            Assert.Greater(n, 2, "wound edge particles within 3 cm of the middle");
            for (int i = 1; i < near.Count; i++) Assert.LessOrEqual(Vec3.DistanceSq(state.Positions[near[i - 1]], new Vec3(0f, 0f, 0.006f)), Vec3.DistanceSq(state.Positions[near[i]], new Vec3(0f, 0f, 0.006f)), "closest first");
            foreach (int p in near) Assert.IsTrue((state.Flags[p] & ParticleFlags.Boundary) != 0);
            var side0 = new List<int>();
            result.Boundaries[0].ParticlesNear(new Vec3(0f, 0f, 0.006f), 0.03f, state.Positions, side0);
            Assert.Greater(side0.Count, 0);
            foreach (int p in side0) Assert.IsTrue(result.Boundaries[0].Particles.Contains(p));
            var rimOnly = new List<int>();
            CutBoundary.ParticlesNear(new Vec3(0.15f, 0f, 0.15f), 0.001f, state.Positions, state.Flags, state.ParticleCount, rimOnly);
            Assert.AreEqual(1, rimOnly.Count, "the corner vertex of the rim");
            Assert.AreEqual(2, CutBoundary.FindBoundaryLoops(state.Surface).Count);

            var settings = CutSettings.ForMaterial(MaterialPresetData.Skin(), new BuildSettings { Bending = BendingMode.Dihedral });
            Assert.AreEqual(0.25f, settings.CutResistance);
            Assert.AreEqual(BendingMode.Dihedral, settings.Bending);
            Assert.IsTrue(settings.ForceAllows(0f), "MinForce 0 ignores the force");
            settings.MinForce = 1f;
            Assert.IsFalse(settings.ForceAllows(0.5f));
            Assert.IsFalse(settings.ForceAllows(1.1f), "1.1 N is below 0.25 * 5 N");
            Assert.IsTrue(settings.ForceAllows(1.3f));
            var clone = settings.Clone();
            clone.MinForce = 0f;
            Assert.AreEqual(1f, settings.MinForce);
            var r = new CutResult();
            Assert.AreEqual("No cut: unknown", r.ToString());
            result.Clear();
            Assert.AreEqual(0, result.Boundaries.Count + result.NewParticles.Count + result.CutPolyline.Count);
        }

        [Test]
        public void DihedralBendingConstraintsAreRemovedAcrossTheCut()
        {
            var state = CuttingTestUtil.SurfaceState(ProceduralMeshes.ValidationShape("plane"), MaterialPresetData.Skin(), BendingMode.Dihedral);
            Assert.Greater(state.Bending.Count, 100, "dihedral constraints present");
            Assert.AreEqual(0, CuttingTestUtil.CountType(state, DistanceConstraintType.Bend));
            int bendingBefore = state.Bending.Count;
            var cutter = new SurfaceCutter();
            var settings = CuttingTestUtil.DefaultSettings();
            settings.Bending = BendingMode.Dihedral;
            var result = new CutResult();
            var sweep = CuttingTestUtil.Sweep(new Vec3(-0.2f, 0f, 0.013f), new Vec3(0.2f, 0f, 0.013f), Vec3.UnitY, 0.02f);
            Assert.IsTrue(cutter.Cut(state, in sweep, settings, result), result.Reason);
            CuttingTestUtil.AssertConsistent(state, "dihedral");
            Assert.AreEqual(2, CuttingTestUtil.Components(state));
            Assert.AreEqual(0, CuttingTestUtil.CountType(state, DistanceConstraintType.Bend), "no Bend distance constraints are invented for a dihedral asset");
            Assert.Less(state.Bending.Count, bendingBefore, "constraints over split triangles are gone");
            var editor = new LocalTopologyEditor(state.Surface);
            for (int i = 0; i < state.Bending.Count; i++)
            {
                var c = state.Bending.Items[i];
                Assert.IsTrue(state.Surface.EdgeTriangleCount(c.A, c.B) == 2, "bending edge (" + c.A + "," + c.B + ") is an interior edge");
                Assert.IsTrue(editor.HasTriangle(c.A, c.B, c.C), "triangle (A,B,C) of bending " + i + " exists");
                Assert.IsTrue(editor.HasTriangle(c.B, c.A, c.D), "triangle (B,A,D) of bending " + i + " exists");
            }
            TestContext.WriteLine("dihedral: " + bendingBefore + " -> " + state.Bending.Count + " bending constraints, " + result);
        }

        [Test]
        public void OpenEndsSplitTheInteriorEndsToo()
        {
            var state = CuttingTestUtil.SurfaceState(ProceduralMeshes.ValidationShape("plane"));
            var cutter = new SurfaceCutter();
            var settings = CuttingTestUtil.DefaultSettings();
            settings.KeepCutEndsShared = false;
            var result = new CutResult();
            var sweep = CuttingTestUtil.Sweep(new Vec3(-0.07f, 0f, 0.006f), new Vec3(0.07f, 0f, 0.006f), Vec3.UnitY, 0.02f);
            Assert.IsTrue(cutter.Cut(state, in sweep, settings, result), result.Reason);
            CuttingTestUtil.AssertConsistent(state, "open ends");
            Assert.AreEqual(1, CuttingTestUtil.Components(state));
            Assert.AreNotEqual(result.Boundaries[0].First, result.Boundaries[1].First, "start split");
            Assert.AreNotEqual(result.Boundaries[0].Last, result.Boundaries[1].Last, "end split");
            // The two sides share no particle at all.
            foreach (int p in result.Boundaries[0].Particles) Assert.IsFalse(result.Boundaries[1].Particles.Contains(p));
            TestContext.WriteLine("open ends: " + result);
        }
    }
}
