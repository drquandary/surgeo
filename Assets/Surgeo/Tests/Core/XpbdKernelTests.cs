using System;
using NUnit.Framework;
using Surgeo.Core;
using Surgeo.Core.Deformable;
using Surgeo.Core.Processing;

namespace Surgeo.Tests
{
    /// <summary>Constraint kernel facts: exact projections with compliance 0, convergence, mass weighting, degenerate input.</summary>
    public class XpbdKernelTests
    {
        private const float InvH2 = 90f * 90f * 16f; // h = 1 / 360 s

        [Test]
        public void DistanceConstraintProjectsExactlyInOneSolve()
        {
            Vec3 p0 = new Vec3(0f, 0f, 0f), p1 = new Vec3(2f, 0f, 0f);
            float lambda = 0f;
            bool ok = ConstraintKernels.SolveDistance(ref p0, ref p1, 1f, 1f, 1f, 0f, InvH2, ref lambda, out float strain);
            Assert.IsTrue(ok);
            Assert.AreEqual(1f, strain, 1e-6f, "strain measured before the correction is |d| / rest - 1");
            Assert.AreEqual(1f, Vec3.Distance(p0, p1), 1e-6f);
            // Symmetric masses: both move by the same amount toward each other.
            Assert.AreEqual(0.5f, p0.x, 1e-6f);
            Assert.AreEqual(1.5f, p1.x, 1e-6f);
            Assert.Less(lambda, 0f, "a stretched constraint accumulates a negative multiplier");
        }

        [Test]
        public void DistanceConstraintOnlyMovesTheFreePoint()
        {
            Vec3 p0 = new Vec3(0f, 0f, 0f), p1 = new Vec3(0f, 2f, 0f);
            float lambda = 0f;
            ConstraintKernels.SolveDistance(ref p0, ref p1, 0f, 1f, 1f, 0f, InvH2, ref lambda, out _);
            Assert.AreEqual(Vec3.Zero, p0, "pinned point stays");
            Assert.AreEqual(1f, p1.y, 1e-6f);
            Assert.AreEqual(0f, p1.x, 1e-6f);
            // Compression works the same way in the other direction.
            Vec3 q0 = Vec3.Zero, q1 = new Vec3(0f, 0.25f, 0f);
            lambda = 0f;
            ConstraintKernels.SolveDistance(ref q0, ref q1, 0f, 1f, 1f, 0f, InvH2, ref lambda, out float strain);
            Assert.AreEqual(-0.75f, strain, 1e-6f);
            Assert.AreEqual(1f, q1.y, 1e-6f);
        }

        [Test]
        public void DistanceConstraintWithComplianceMovesPartWay()
        {
            Vec3 p0 = Vec3.Zero, p1 = new Vec3(2f, 0f, 0f);
            float lambda = 0f;
            // alphaTilde = compliance * invH2 equal to the weight sum (2): the first solve removes half the error.
            float compliance = 2f / InvH2;
            ConstraintKernels.SolveDistance(ref p0, ref p1, 1f, 1f, 1f, compliance, InvH2, ref lambda, out _);
            Assert.AreEqual(1.5f, Vec3.Distance(p0, p1), 1e-5f);
            // Repeated solves within the same substep stay at the compliant equilibrium C + alphaTilde * lambda = 0
            // (the spring balances the inertia term M (x - x~)), which is 1.5 here: XPBD does not creep toward C = 0.
            for (int i = 0; i < 40; i++) ConstraintKernels.SolveDistance(ref p0, ref p1, 1f, 1f, 1f, compliance, InvH2, ref lambda, out _);
            Assert.AreEqual(1.5f, Vec3.Distance(p0, p1), 1e-4f);
            Assert.AreEqual(-0.25f, lambda, 1e-5f, "lambda = -C_final / alphaTilde");
            // Compliance 0 reaches the rest length in one solve.
            Vec3 r0 = Vec3.Zero, r1 = new Vec3(2f, 0f, 0f);
            lambda = 0f;
            ConstraintKernels.SolveDistance(ref r0, ref r1, 1f, 1f, 1f, 0f, InvH2, ref lambda, out _);
            Assert.AreEqual(1f, Vec3.Distance(r0, r1), 1e-6f);
        }

        [Test]
        public void DihedralKernelRestoresAFlatSheetBentBy30Degrees()
        {
            // Shared edge A B along X; C and D on opposite sides. Rest = flat (pi in the documented convention).
            Vec3 a = new Vec3(0f, 0f, 0f), b = new Vec3(1f, 0f, 0f);
            Vec3 c = new Vec3(0.5f, 0f, 1f);
            float restAngle = SimulationMeshGenerator.DihedralRestAngle(a, b, c, new Vec3(0.5f, 0f, -1f));
            Assert.AreEqual(MathUtil.PI, restAngle, 1e-5f, "flat rest angle is pi");
            // Fold D up by 30 degrees around the edge.
            float fold = 30f * MathUtil.Deg2Rad;
            Vec3 d = new Vec3(0.5f, MathF.Sin(fold), -MathF.Cos(fold));
            float before = ConstraintKernels.DihedralAngle(a, b, c, d) * MathUtil.Rad2Deg;
            Assert.AreEqual(150f, before, 0.01f, "folded by 30 degrees means an angle of 150 degrees");
            float lambda = 0f;
            for (int i = 0; i < 20; i++)
                ConstraintKernels.SolveBendingDihedral(ref a, ref b, ref c, ref d, 1f, 1f, 1f, 1f, restAngle, 0f, InvH2, ref lambda);
            float after = ConstraintKernels.DihedralAngle(a, b, c, d) * MathUtil.Rad2Deg;
            TestContext.WriteLine("dihedral: " + before.ToString("0.00") + " -> " + after.ToString("0.000") + " degrees");
            Assert.AreEqual(180f, after, 1f);
            Assert.IsTrue(a.IsFinite && b.IsFinite && c.IsFinite && d.IsFinite);
            // A single solve already moves toward flat, never away from it.
            Vec3 a2 = new Vec3(0f, 0f, 0f), b2 = new Vec3(1f, 0f, 0f), c2 = new Vec3(0.5f, 0f, 1f), d2 = new Vec3(0.5f, MathF.Sin(fold), -MathF.Cos(fold));
            lambda = 0f;
            ConstraintKernels.SolveBendingDihedral(ref a2, ref b2, ref c2, ref d2, 1f, 1f, 1f, 1f, restAngle, 0f, InvH2, ref lambda);
            Assert.Greater(ConstraintKernels.DihedralAngle(a2, b2, c2, d2) * MathUtil.Rad2Deg, before + 5f, "one solve opens the fold");
        }

        [Test]
        public void DihedralKernelKeepsANonFlatRestAngle()
        {
            // Rest configuration folded by 60 degrees; start folded by 90 and check it returns to 60.
            Vec3 a = new Vec3(0f, 0f, 0f), b = new Vec3(1f, 0f, 0f), c = new Vec3(0.5f, 0f, 1f);
            float rest = 60f * MathUtil.Deg2Rad;
            float restAngle = SimulationMeshGenerator.DihedralRestAngle(a, b, c, new Vec3(0.5f, MathF.Sin(rest), -MathF.Cos(rest)));
            Vec3 d = new Vec3(0.5f, 1f, 0f);
            float lambda = 0f;
            for (int i = 0; i < 30; i++)
                ConstraintKernels.SolveBendingDihedral(ref a, ref b, ref c, ref d, 1f, 1f, 1f, 0f, restAngle, 0f, InvH2, ref lambda);
            Assert.AreEqual(new Vec3(0.5f, 1f, 0f), d, "d has inverse mass 0 and never moves");
            Assert.AreNotEqual(Vec3.Zero, a, "the free corners carry the correction");
            float after = ConstraintKernels.DihedralAngle(a, b, c, d);
            Assert.AreEqual(restAngle, after, 1f * MathUtil.Deg2Rad);
        }

        [Test]
        public void VolumeKernelRestoresACompressedTet()
        {
            Vec3 p0 = new Vec3(0f, 0f, 0f), p1 = new Vec3(0.1f, 0f, 0f), p2 = new Vec3(0f, 0.1f, 0f), p3 = new Vec3(0f, 0f, 0.1f);
            float rest = MathUtil.TetVolume(p0, p1, p2, p3);
            Assert.Greater(rest, 0f);
            // Compress along Z to 50 percent volume.
            p3.z *= 0.5f;
            Assert.AreEqual(0.5f * rest, MathUtil.TetVolume(p0, p1, p2, p3), rest * 1e-6f);
            float lambda = 0f;
            for (int i = 0; i < 20; i++)
                ConstraintKernels.SolveVolume(ref p0, ref p1, ref p2, ref p3, 1f, 1f, 1f, 1f, rest, 0f, InvH2, ref lambda);
            float after = MathUtil.TetVolume(p0, p1, p2, p3);
            TestContext.WriteLine("tet volume " + (0.5f * rest).ToString("0.###e0") + " -> " + after.ToString("0.###e0") + " (rest " + rest.ToString("0.###e0") + ")");
            Assert.AreEqual(rest, after, rest * 0.01f);
            Assert.IsTrue(p0.IsFinite && p1.IsFinite && p2.IsFinite && p3.IsFinite);
        }

        [Test]
        public void VolumeKernelMovesACrushedTetAtMostATenthOfItsEdge()
        {
            Vec3 p0 = new Vec3(0f, 0f, 0f), p1 = new Vec3(0.01f, 0f, 0f), p2 = new Vec3(0f, 0.01f, 0f), p3 = new Vec3(0f, 0f, 0.01f);
            float rest = MathUtil.TetVolume(p0, p1, p2, p3);
            float edge = MathF.Pow(8.485281f * rest, 1f / 3f);
            // Crushed to 1 % of its height, then inverted to -50 %: each solve moves no corner more than a tenth of the edge.
            foreach (float h in new[] { 0.0001f, -0.005f })
            {
                Vec3 a = p0, b = p1, c = p2, d = new Vec3(0f, 0f, h);
                Vec3[] before = { a, b, c, d };
                float lambda = 0f;
                ConstraintKernels.SolveVolume(ref a, ref b, ref c, ref d, 1f, 1f, 1f, 1f, rest, 0f, InvH2, ref lambda);
                Vec3[] after = { a, b, c, d };
                for (int i = 0; i < 4; i++) Assert.LessOrEqual((after[i] - before[i]).Length, ConstraintKernels.MaxVolumeMove * edge * 1.001f);
                Assert.Greater(MathUtil.TetVolume(a, b, c, d), MathUtil.TetVolume(before[0], before[1], before[2], before[3]));
                // And back to its rest volume over solves.
                for (int i = 0; i < 60; i++) ConstraintKernels.SolveVolume(ref a, ref b, ref c, ref d, 1f, 1f, 1f, 1f, rest, 0f, InvH2, ref lambda);
                Assert.AreEqual(rest, MathUtil.TetVolume(a, b, c, d), rest * 0.02f);
            }
        }

        [Test]
        public void AttachmentPullsOntoTheTargetInOneSolve()
        {
            Vec3 p = new Vec3(1f, 2f, 3f);
            Vec3 target = new Vec3(-1f, 0.5f, 2f);
            float lambda = 0f;
            ConstraintKernels.SolveAttachment(ref p, 2f, target, 0f, 1f, InvH2, ref lambda, out float force);
            Assert.IsTrue(Vec3.ApproxEqual(p, target, 1e-5f));
            Assert.Greater(force, 0f);
            // Force estimate = |lambda| / h^2 = |C| / w / h^2 = mass * displacement / h^2.
            float expected = Vec3.Distance(new Vec3(1f, 2f, 3f), target) / 2f * InvH2;
            Assert.AreEqual(expected, force, expected * 1e-5f);
            // Weight scales the correction.
            Vec3 q = new Vec3(1f, 0f, 0f);
            lambda = 0f;
            ConstraintKernels.SolveAttachment(ref q, 1f, Vec3.Zero, 0f, 0.5f, InvH2, ref lambda, out _);
            Assert.AreEqual(0.5f, q.x, 1e-6f);
            // Pinned particle: untouched.
            Vec3 r = new Vec3(1f, 0f, 0f);
            lambda = 0f;
            ConstraintKernels.SolveAttachment(ref r, 0f, Vec3.Zero, 0f, 1f, InvH2, ref lambda, out force);
            Assert.AreEqual(1f, r.x);
            Assert.AreEqual(0f, force);
        }

        [Test]
        public void AttachmentIgnoresATargetThatIsNotFinite()
        {
            // A NaN target (a script that took the root of a slightly negative number) must not make the particle NaN,
            // which the Gauss-Seidel sweep would spread through the whole body in one step.
            Vec3 p = new Vec3(1f, 2f, 3f);
            float lambda = 0f;
            ConstraintKernels.SolveAttachment(ref p, 1f, new Vec3(float.NaN, 0f, 0f), 1e-6f, 1f, InvH2, ref lambda, out _);
            Assert.IsTrue(p.IsFinite);
            Assert.AreEqual(new Vec3(1f, 2f, 3f), p);
            ConstraintKernels.SolveAttachment(ref p, 1f, new Vec3(float.PositiveInfinity, 0f, 0f), 1e-6f, 1f, InvH2, ref lambda, out _);
            Assert.IsTrue(p.IsFinite);
        }

        [Test]
        public void GlobalVolumeKernelInflatesAClosedSurfaceBackToRest()
        {
            var sphere = Surgeo.Core.Geometry.ProceduralMeshes.IcoSphere(0.1f, 2);
            var state = XpbdTestUtil.SurfaceState(sphere, MaterialPresetData.Rubber());
            Assert.IsTrue(state.GlobalVolume.Enabled, "closed surface gets the pressure constraint");
            float rest = state.GlobalVolume.RestVolume;
            Assert.AreEqual(state.ComputeSurfaceVolume(), rest, rest * 1e-4f);
            for (int i = 0; i < state.ParticleCount; i++) state.Positions[i] *= 0.8f;
            Assert.AreEqual(rest * 0.512f, state.ComputeSurfaceVolume(), rest * 1e-3f);
            var scratch = new Vec3[state.ParticleCount];
            float lambda = 0f;
            for (int k = 0; k < 10; k++)
                ConstraintKernels.SolveGlobalVolume(state.Positions, state.InvMass, state.ParticleCount, state.Surface.RawTriangles, state.Surface.TriangleSlotCount, rest, 1f, 0f, InvH2, ref lambda, scratch);
            float after = state.ComputeSurfaceVolume();
            Assert.AreEqual(rest, after, rest * 0.01f);
            XpbdTestUtil.AssertFinite(state);
        }

        [Test]
        public void KernelsStayFiniteOnDegenerateInput()
        {
            Vec3 z = Vec3.Zero;
            Vec3 a = z, b = z, c = z, d = z;
            float lambda = 0f;
            Assert.IsFalse(ConstraintKernels.SolveDistance(ref a, ref b, 1f, 1f, 1f, 0f, InvH2, ref lambda, out float strain));
            Assert.IsTrue(a.IsFinite && b.IsFinite && !float.IsNaN(strain) && !float.IsNaN(lambda));
            lambda = 0f;
            ConstraintKernels.SolveBendingDihedral(ref a, ref b, ref c, ref d, 1f, 1f, 1f, 1f, MathUtil.PI, 0f, InvH2, ref lambda);
            Assert.IsTrue(a.IsFinite && b.IsFinite && c.IsFinite && d.IsFinite && !float.IsNaN(lambda));
            // Collinear bending triangles.
            a = z; b = new Vec3(1f, 0f, 0f); c = new Vec3(2f, 0f, 0f); d = new Vec3(3f, 0f, 0f);
            lambda = 0f;
            ConstraintKernels.SolveBendingDihedral(ref a, ref b, ref c, ref d, 1f, 1f, 1f, 1f, MathUtil.PI, 0f, InvH2, ref lambda);
            Assert.IsTrue(a.IsFinite && b.IsFinite && c.IsFinite && d.IsFinite);
            // Exactly flat bending configuration (sqrt(1 - d^2) = 0) is skipped, not NaN.
            a = z; b = new Vec3(1f, 0f, 0f); c = new Vec3(0.5f, 0f, 1f); d = new Vec3(0.5f, 0f, -1f);
            lambda = 0f;
            ConstraintKernels.SolveBendingDihedral(ref a, ref b, ref c, ref d, 1f, 1f, 1f, 1f, MathUtil.PI, 0f, InvH2, ref lambda);
            Assert.AreEqual(new Vec3(0.5f, 0f, -1f), d);
            // Flat tet.
            a = z; b = new Vec3(1f, 0f, 0f); c = new Vec3(0f, 1f, 0f); d = new Vec3(1f, 1f, 0f);
            lambda = 0f;
            ConstraintKernels.SolveVolume(ref a, ref b, ref c, ref d, 1f, 1f, 1f, 1f, 0.01f, 0f, InvH2, ref lambda);
            Assert.IsTrue(a.IsFinite && b.IsFinite && c.IsFinite && d.IsFinite && !float.IsNaN(lambda));
            // Attachment already on target and coincident tet.
            a = new Vec3(1f, 1f, 1f);
            lambda = 0f;
            ConstraintKernels.SolveAttachment(ref a, 1f, new Vec3(1f, 1f, 1f), 0f, 1f, InvH2, ref lambda, out float force);
            Assert.IsTrue(a.IsFinite && force == 0f);
            a = b = c = d = z;
            lambda = 0f;
            ConstraintKernels.SolveVolume(ref a, ref b, ref c, ref d, 1f, 1f, 1f, 1f, 0.01f, 0f, InvH2, ref lambda);
            Assert.IsTrue(a.IsFinite && b.IsFinite && c.IsFinite && d.IsFinite);
            // All pinned.
            a = z; b = new Vec3(2f, 0f, 0f);
            lambda = 0f;
            Assert.IsFalse(ConstraintKernels.SolveDistance(ref a, ref b, 0f, 0f, 1f, 0f, InvH2, ref lambda, out _));
            Assert.AreEqual(new Vec3(2f, 0f, 0f), b);
        }

        [Test]
        public void ShapeMatchingRestoresARigidlyMovedCluster()
        {
            var sphere = Surgeo.Core.Geometry.ProceduralMeshes.IcoSphere(0.1f, 2);
            int n = sphere.VertexCount;
            var rest = (Vec3[])sphere.Positions.Clone();
            var pos = new Vec3[n];
            var invMass = new float[n];
            var indices = new int[n];
            var rot = Quat.AxisAngle(new Vec3(1f, 2f, 3f), 40f * MathUtil.Deg2Rad);
            Vec3 shift = new Vec3(0.3f, -0.2f, 0.1f);
            for (int i = 0; i < n; i++)
            {
                indices[i] = i;
                invMass[i] = 1000f;
                // Rigid motion plus a squash: stiffness 1 must return the exact rigid pose.
                Vec3 p = rot.Rotate(rest[i]) + shift;
                p.y = shift.y + (p.y - shift.y) * 0.6f;
                pos[i] = p;
            }
            var clusters = new[] { new ShapeMatchClusterData { Start = 0, Count = n, Stiffness = 1f } };
            int solved = ShapeMatching.SolveClusters(pos, rest, invMass, n, indices, n, clusters, 1);
            Assert.AreEqual(1, solved);
            // Result is rest shape rigidly transformed: all pairwise distances match the rest distances.
            for (int i = 0; i < n; i += 37)
                for (int j = i + 1; j < n; j += 41)
                    Assert.AreEqual(Vec3.Distance(rest[i], rest[j]), Vec3.Distance(pos[i], pos[j]), 1e-4f, "pair " + i + "," + j);
            // Centre of mass preserved.
            Vec3 c = Vec3.Zero;
            for (int i = 0; i < n; i++) c += pos[i];
            c /= n;
            Vec3 expected = Vec3.Zero;
            for (int i = 0; i < n; i++) { Vec3 p = rot.Rotate(rest[i]) + shift; p.y = shift.y + (p.y - shift.y) * 0.6f; expected += p; }
            expected /= n;
            Assert.IsTrue(Vec3.ApproxEqual(c, expected, 1e-4f), "centre of mass " + c + " vs " + expected);
        }
    }
}
