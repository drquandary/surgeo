using System;
using System.Collections.Generic;
using NUnit.Framework;
using Surgeo.Core;
using Surgeo.Core.Deformable;
using Surgeo.Core.Geometry;
using Surgeo.Core.Topology;

namespace Surgeo.Tests
{
    /// <summary>Surface cutting on the open 0.3 m plane: full cuts, partial cuts, consecutive and crossing sweeps.</summary>
    public class CuttingPlaneTests
    {
        private static SoftBodyState Plane() => CuttingTestUtil.SurfaceState(ProceduralMeshes.ValidationShape("plane"));

        [Test]
        public void StraightSweepAcrossTheWholePlaneSplitsItInTwo()
        {
            var state = Plane();
            int particlesBefore = state.ParticleCount;
            float massBefore = CuttingTestUtil.TotalMass(state);
            int boundaryBefore = CuttingTestUtil.BoundaryEdges(state);
            Assert.AreEqual(1, CuttingTestUtil.Components(state));
            var cutter = new SurfaceCutter();
            var result = new CutResult();
            // Start and end outside the rim, slightly off the vertex rows so no crossing lands on a vertex.
            var sweep = CuttingTestUtil.Sweep(new Vec3(-0.2f, 0f, 0.013f), new Vec3(0.2f, 0f, 0.013f), Vec3.UnitY, 0.02f);
            bool did = cutter.Cut(state, in sweep, CuttingTestUtil.DefaultSettings(), result);
            TestContext.WriteLine("plane full cut: " + result);
            Assert.IsTrue(did, result.Reason);
            Assert.IsTrue(result.DidCut);
            CuttingTestUtil.AssertConsistent(state, "after the full cut");
            Assert.AreEqual(2, CuttingTestUtil.Components(state, out int[] labels), "two pieces");

            // Growth = new path vertices (edge crossings) + one duplicate per path vertex (every one is split on a full cut).
            int newPathVertices = 0;
            foreach (int p in result.PathParticles) if (p >= particlesBefore) newPathVertices++;
            Assert.AreEqual(newPathVertices + result.PathParticles.Count, state.ParticleCount - particlesBefore, "particle growth");
            Assert.AreEqual(state.ParticleCount - particlesBefore, result.NewParticles.Count);
            Assert.GreaterOrEqual(result.CutPolyline.Count, 12, "at least twelve crossings across twelve columns");
            Assert.AreEqual(2, result.Boundaries.Count);
            Assert.AreEqual(result.Boundaries[0].Count, result.Boundaries[1].Count, "both sides have one particle per path point");
            Assert.AreEqual(result.CutPolyline.Count, result.Boundaries[0].Count);
            for (int k = 0; k < result.Boundaries[0].Count; k++)
            {
                int a = result.Boundaries[0].Particles[k], b = result.Boundaries[1].Particles[k];
                Assert.AreNotEqual(a, b, "every path vertex is split on a full cut");
                Assert.AreEqual(state.Positions[a], state.Positions[b], "the duplicate sits on its source");
                Assert.AreNotEqual(labels[a], labels[b], "the two sides belong to different pieces");
                Assert.IsTrue((state.Flags[a] & ParticleFlags.Boundary) != 0 && (state.Flags[b] & ParticleFlags.Boundary) != 0, "boundary flags on the path");
            }
            foreach (int p in result.NewParticles)
            {
                Assert.AreEqual(ParticleFlags.Surface | ParticleFlags.CutGenerated, state.Flags[p] & (ParticleFlags.Surface | ParticleFlags.CutGenerated | ParticleFlags.Interior), "new particle " + p + " flags");
                Assert.IsTrue((state.Flags[p] & ParticleFlags.Boundary) != 0, "new particle " + p + " lies on the incision");
            }
            float massAfter = CuttingTestUtil.TotalMass(state);
            Assert.AreEqual(massBefore, massAfter, massBefore * 1e-6f, "mass conserved");
            Assert.Greater(CuttingTestUtil.BoundaryEdges(state), boundaryBefore + 2 * (result.PathParticles.Count - 1) - 1, "the incision adds two boundary edges per path segment");
            Assert.AreEqual(result.Boundaries[0].Length, result.Boundaries[1].Length, 1e-6f);
            Assert.AreEqual(result.PolylineLength, result.Boundaries[0].Length, 1e-6f);
            Assert.Greater(result.PolylineLength, 0.29f, "the incision spans the plane");
            Assert.Greater(state.TopologyVersion, 0);
            // Both pieces have about half the triangles.
            var triLabels = new int[state.Surface.TriangleSlotCount];
            Assert.AreEqual(2, state.Surface.TriangleComponents(triLabels));
            int c0 = 0, c1 = 0;
            for (int t = 0; t < triLabels.Length; t++) { if (triLabels[t] == 0) c0++; else if (triLabels[t] == 1) c1++; }
            Assert.Greater(Math.Min(c0, c1), state.Surface.AliveTriangleCount / 3);
            // The two sides move independently: pull side 1 along its side direction and no constraint resists.
            var side = result.SideDirections[result.SideDirections.Count / 2];
            for (int i = 0; i < state.ParticleCount; i++) if (labels[i] == labels[result.Boundaries[1].Particles[0]]) state.Positions[i] += side * 0.05f;
            for (int i = 0; i < state.Distance.Count; i++)
            {
                var c = state.Distance.Items[i];
                float len = Vec3.Distance(state.Positions[c.A], state.Positions[c.B]);
                Assert.Less(MathF.Abs(len - c.RestLength), 1e-4f, "constraint " + i + " keeps its length when one piece translates");
            }
        }

        [Test]
        public void ShortSweepInTheMiddleOpensAnIncisionWithSharedEnds()
        {
            var state = Plane();
            int boundaryBefore = CuttingTestUtil.BoundaryEdges(state);
            int particlesBefore = state.ParticleCount;
            var cutter = new SurfaceCutter();
            var result = new CutResult();
            var sweep = CuttingTestUtil.Sweep(new Vec3(-0.07f, 0f, 0.006f), new Vec3(0.07f, 0f, 0.006f), Vec3.UnitY, 0.02f);
            Assert.IsTrue(cutter.Cut(state, in sweep, CuttingTestUtil.DefaultSettings(), result), result.Reason);
            TestContext.WriteLine("plane partial cut: " + result);
            CuttingTestUtil.AssertConsistent(state, "after the partial cut");
            Assert.AreEqual(1, CuttingTestUtil.Components(state), "still one piece");
            int n = result.PathParticles.Count;
            Assert.GreaterOrEqual(n, 6);
            var side0 = result.Boundaries[0];
            var side1 = result.Boundaries[1];
            Assert.AreEqual(side0.First, side1.First, "shared start");
            Assert.AreEqual(side0.Last, side1.Last, "shared end");
            for (int k = 1; k < n - 1; k++) Assert.AreNotEqual(side0.Particles[k], side1.Particles[k], "interior path vertex " + k + " is split");
            // Two boundary edges per path segment.
            Assert.AreEqual(boundaryBefore + 2 * (n - 1), CuttingTestUtil.BoundaryEdges(state), "boundary edges");
            Assert.AreEqual(2, CuttingTestUtil.BoundaryLoops(state), "the rim plus the incision loop");
            // Growth: new path vertices plus one duplicate per interior path vertex.
            int newPath = 0;
            foreach (int p in result.PathParticles) if (p >= particlesBefore) newPath++;
            Assert.AreEqual(newPath + (n - 2), state.ParticleCount - particlesBefore);
            // No constraint joins a side 0 boundary particle to a side 1 one (apart from the shared ends).
            var s0 = new HashSet<int>(side0.Particles);
            var s1 = new HashSet<int>(side1.Particles);
            s0.Remove(side0.First); s0.Remove(side0.Last);
            s1.Remove(side1.First); s1.Remove(side1.Last);
            for (int i = 0; i < state.Distance.Count; i++)
            {
                var c = state.Distance.Items[i];
                Assert.IsFalse((s0.Contains(c.A) && s1.Contains(c.B)) || (s0.Contains(c.B) && s1.Contains(c.A)), "distance constraint " + i + " (" + c.Type + ") bridges the incision");
            }
            for (int i = 0; i < state.Bending.Count; i++)
            {
                var c = state.Bending.Items[i];
                bool a0 = s0.Contains(c.A) || s0.Contains(c.B) || s0.Contains(c.C) || s0.Contains(c.D);
                bool a1 = s1.Contains(c.A) || s1.Contains(c.B) || s1.Contains(c.C) || s1.Contains(c.D);
                Assert.IsFalse(a0 && a1, "bending constraint " + i + " bridges the incision");
            }
            // Pulling the sides apart by 1 cm stretches nothing except constraints that end on a shared end vertex.
            Vec3 dir = result.SideDirections[n / 2];
            foreach (int p in s0) state.Positions[p] -= dir * 0.01f;
            foreach (int p in s1) state.Positions[p] += dir * 0.01f;
            int stretched = 0;
            for (int i = 0; i < state.Distance.Count; i++)
            {
                var c = state.Distance.Items[i];
                bool touchesEnd = c.A == side0.First || c.B == side0.First || c.A == side0.Last || c.B == side0.Last;
                bool touchesPath = s0.Contains(c.A) || s0.Contains(c.B) || s1.Contains(c.A) || s1.Contains(c.B);
                if (!touchesPath || touchesEnd) continue;
                float len = Vec3.Distance(state.Positions[c.A], state.Positions[c.B]);
                if (MathF.Abs(len - c.RestLength) > 0.011f) stretched++;
            }
            Assert.AreEqual(0, stretched, "no constraint across the gap");
        }

        [Test]
        public void ConsecutiveSweepsContinueOneIncisionAndACrossingSweepWorks()
        {
            var state = Plane();
            var cutter = new SurfaceCutter();
            var settings = CuttingTestUtil.DefaultSettings();
            var first = new CutResult();
            var second = new CutResult();
            var third = new CutResult();
            float z = 0.006f;
            var s1 = CuttingTestUtil.Sweep(new Vec3(-0.2f, 0f, z), new Vec3(0f, 0f, z), Vec3.UnitY, 0.02f);
            Assert.IsTrue(cutter.Cut(state, in s1, settings, first), first.Reason);
            CuttingTestUtil.AssertConsistent(state, "first");
            Assert.AreEqual(1, CuttingTestUtil.Components(state));
            int endParticle = first.Boundaries[0].Last;
            Assert.AreEqual(endParticle, first.Boundaries[1].Last, "the first cut ends at a shared vertex");
            Assert.IsTrue(state.Surface.IsBoundaryVertex(endParticle));
            int loopsAfterFirst = CuttingTestUtil.BoundaryLoops(state);
            Assert.AreEqual(1, loopsAfterFirst, "the incision opens the rim: still one boundary loop");

            var s2 = CuttingTestUtil.Sweep(new Vec3(0f, 0f, z), new Vec3(0.2f, 0f, z), Vec3.UnitY, 0.02f);
            Assert.IsTrue(cutter.Cut(state, in s2, settings, second), second.Reason);
            TestContext.WriteLine("consecutive: first " + first + " | second " + second);
            CuttingTestUtil.AssertConsistent(state, "second");
            Assert.AreEqual(2, CuttingTestUtil.Components(state, out int[] labels), "the two sweeps together split the plane");
            Assert.AreEqual(endParticle, second.Boundaries[0].First, "the second cut starts at the end of the first (side 0 keeps the vertex)");
            int dupOfEnd = second.Boundaries[1].First;
            Assert.AreNotEqual(endParticle, dupOfEnd, "the shared end is now split");
            Assert.AreEqual(state.Positions[endParticle], state.Positions[dupOfEnd]);
            // Side continuity: side 0 of both cuts lies in one piece, side 1 in the other.
            int label0 = labels[first.Boundaries[0].Particles[1]];
            int label1 = labels[first.Boundaries[1].Particles[1]];
            Assert.AreNotEqual(label0, label1);
            for (int k = 0; k < second.Boundaries[0].Count; k++)
            {
                Assert.AreEqual(label0, labels[second.Boundaries[0].Particles[k]], "second cut side 0 continues the first side 0");
                Assert.AreEqual(label1, labels[second.Boundaries[1].Particles[k]], "second cut side 1 continues the first side 1");
            }
            for (int k = 0; k < first.Boundaries[0].Count - 1; k++)
            {
                Assert.AreEqual(label0, labels[first.Boundaries[0].Particles[k]]);
                Assert.AreEqual(label1, labels[first.Boundaries[1].Particles[k]]);
            }
            Assert.AreEqual(label0, labels[endParticle]);
            Assert.AreEqual(label1, labels[dupOfEnd]);

            // A third sweep at 90 degrees crossing the first incision: cuts both pieces.
            var s3 = CuttingTestUtil.Sweep(new Vec3(-0.08f, 0f, -0.2f), new Vec3(-0.08f, 0f, 0.2f), Vec3.UnitY, 0.02f);
            Assert.IsTrue(cutter.Cut(state, in s3, settings, third), third.Reason);
            TestContext.WriteLine("crossing: " + third);
            CuttingTestUtil.AssertConsistent(state, "third");
            Assert.AreEqual(4, CuttingTestUtil.Components(state), "four quadrants");
            Assert.GreaterOrEqual(third.Boundaries.Count, 4, "one chain per side of the existing incision");
        }

        [Test]
        public void SnappingReusesNearbyVerticesAndAvoidsSlivers()
        {
            var state = Plane();
            var cutter = new SurfaceCutter();
            var settings = CuttingTestUtil.DefaultSettings();
            var result = new CutResult();
            // Vertex rows lie at z = -0.15 + k * 0.025; a sweep 2 percent of a cell (0.5 mm) off a row passes within
            // MinEdgeSplitFraction of every vertex on it and must reuse them.
            float z = 0.025f * 0.02f;
            var sweep = CuttingTestUtil.Sweep(new Vec3(-0.2f, 0f, z), new Vec3(0.2f, 0f, z), Vec3.UnitY, 0.02f);
            int before = state.ParticleCount;
            Assert.IsTrue(cutter.Cut(state, in sweep, settings, result), result.Reason);
            CuttingTestUtil.AssertConsistent(state, "snapped cut");
            Assert.AreEqual(2, CuttingTestUtil.Components(state));
            int reused = 0;
            foreach (int p in result.PathParticles) if (p < before) reused++;
            TestContext.WriteLine("snap: " + result + ", reused " + reused + " of " + result.PathParticles.Count + " path vertices");
            Assert.GreaterOrEqual(reused, 11, "the row vertices are reused instead of split");
            // Snapping also keeps triangle quality up: with MinEdgeSplitFraction 0.08 the thinnest new triangle has a
            // quality of roughly 0.08 * 0.5 (an 8 percent sliver of a right triangle); assert above a third of that.
            float minQ = CuttingTestUtil.MinTriangleQuality(state, result.NewTriangleSlots);
            TestContext.WriteLine("min new triangle quality " + minQ.ToString("0.####"));
            Assert.Greater(minQ, settings.MinEdgeSplitFraction * 0.15f);
            // Without snapping the same sweep creates slivers.
            var noSnap = Plane();
            var loose = CuttingTestUtil.DefaultSettings();
            loose.MinEdgeSplitFraction = 0f;
            var r2 = new CutResult();
            Assert.IsTrue(new SurfaceCutter().Cut(noSnap, in sweep, loose, r2), r2.Reason);
            CuttingTestUtil.AssertConsistent(noSnap, "unsnapped cut");
            float minQ2 = CuttingTestUtil.MinTriangleQuality(noSnap, r2.NewTriangleSlots);
            TestContext.WriteLine("without snapping: min quality " + minQ2.ToString("0.####") + ", " + r2);
            Assert.Less(minQ2, 0.02f, "slivers without snapping");
            Assert.Greater(r2.NewParticles.Count, result.NewParticles.Count);
        }

        [Test]
        public void RejectedSweepsLeaveTheStateUntouched()
        {
            var state = Plane();
            var cutter = new SurfaceCutter();
            var result = new CutResult();
            int particles = state.ParticleCount, distance = state.Distance.Count, bending = state.Bending.Count, topo = state.TopologyVersion, slots = state.Surface.TriangleSlotCount;
            int constraintVersion = state.ConstraintVersion;
            void AssertUntouched(string what)
            {
                Assert.IsFalse(result.DidCut, what);
                Assert.IsNotNull(result.Reason, what);
                Assert.AreEqual(particles, state.ParticleCount, what + " particles");
                Assert.AreEqual(distance, state.Distance.Count, what + " distance constraints");
                Assert.AreEqual(bending, state.Bending.Count, what + " bending constraints");
                Assert.AreEqual(topo, state.TopologyVersion, what + " topology version");
                Assert.AreEqual(slots, state.Surface.TriangleSlotCount, what + " slots");
                Assert.AreEqual(constraintVersion, state.ConstraintVersion, what + " constraint version");
                TestContext.WriteLine(what + ": " + result.Reason);
            }
            var settings = CuttingTestUtil.DefaultSettings();
            var slow = CuttingTestUtil.Sweep(new Vec3(-0.2f, 0f, 0.01f), new Vec3(0.2f, 0f, 0.01f), Vec3.UnitY, 0.02f, 0.01f);
            Assert.IsFalse(cutter.Cut(state, in slow, settings, result));
            AssertUntouched("slow");
            StringAssert.Contains("MinSpeed", result.Reason);

            var miss = CuttingTestUtil.Sweep(new Vec3(-0.2f, 0.1f, 0.01f), new Vec3(0.2f, 0.1f, 0.01f), Vec3.UnitY, 0.02f);
            Assert.IsFalse(cutter.Cut(state, in miss, settings, result));
            AssertUntouched("miss");
            StringAssert.Contains("miss", result.Reason);

            var degenerate = new BladeSweep(Vec3.Zero, Vec3.Zero, Vec3.Zero, Vec3.Zero, Vec3.UnitY, 1f);
            Assert.IsTrue(degenerate.IsDegenerate);
            Assert.IsFalse(cutter.Cut(state, in degenerate, settings, result));
            AssertUntouched("degenerate");

            var limited = CuttingTestUtil.DefaultSettings();
            limited.MaxTrianglesPerCut = 4;
            var big = CuttingTestUtil.Sweep(new Vec3(-0.2f, 0f, 0.01f), new Vec3(0.2f, 0f, 0.01f), Vec3.UnitY, 0.02f);
            Assert.IsFalse(cutter.Cut(state, in big, limited, result));
            AssertUntouched("too many triangles");
            StringAssert.Contains("MaxTrianglesPerCut", result.Reason);
            Assert.Greater(result.IntersectedTriangles, 4);

            var disabled = CuttingTestUtil.DefaultSettings();
            disabled.Enabled = false;
            Assert.IsFalse(cutter.Cut(state, in big, disabled, result));
            AssertUntouched("disabled");

            var forceGated = CuttingTestUtil.DefaultSettings();
            forceGated.MinForce = 1f;
            forceGated.CutResistance = 0.5f;
            var weak = CuttingTestUtil.Sweep(new Vec3(-0.2f, 0f, 0.01f), new Vec3(0.2f, 0f, 0.01f), Vec3.UnitY, 0.02f, 0.5f, 2f);
            Assert.IsFalse(cutter.Cut(state, in weak, forceGated, result), "2 N is below 0.5 * 5 N");
            AssertUntouched("weak");
            var strong = CuttingTestUtil.Sweep(new Vec3(-0.2f, 0f, 0.01f), new Vec3(0.2f, 0f, 0.01f), Vec3.UnitY, 0.02f, 0.5f, 3f);
            Assert.IsTrue(cutter.Cut(state, in strong, forceGated, result), result.Reason);
            Assert.IsTrue(result.DidCut);
        }
    }
}
