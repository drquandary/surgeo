using System;
using System.Collections.Generic;
using System.Diagnostics;
using NUnit.Framework;
using Surgeo.Core;
using Surgeo.Core.Deformable;
using Surgeo.Core.Geometry;
using Surgeo.Core.Processing;

namespace Surgeo.Tests
{
    /// <summary>
    /// Runtime edits and robustness: tearing, attachments that break, constraint lists that change size between
    /// steps, shape matching inside the step, self collision, step cost and bitwise determinism.
    /// </summary>
    public class XpbdRuntimeTests
    {
        [Test]
        public void PullingTheEdgesApartTearsStructuralConstraints()
        {
            var material = MaterialPresetData.Cloth();
            material.TearThreshold = 0.5f;
            var state = XpbdTestUtil.Cloth(0.3f, 10, material);
            int structural = XpbdTestUtil.CountType(state, DistanceConstraintType.Structural);
            int distanceBefore = state.Distance.Count;
            // Pin both x edges and drag them apart: the middle must give.
            XpbdTestUtil.PinWhere(state, 0, -0.15f, 1e-4f);
            XpbdTestUtil.PinWhere(state, 0, 0.15f, 1e-4f);
            var settings = SolverSettings.QuestBalanced;
            settings.Gravity = Vec3.Zero;
            var solver = new XPBDSolverCore();
            int torn = 0, firstTearStep = -1;
            var tornTypes = new HashSet<DistanceConstraintType>();
            for (int k = 0; k < 90; k++)
            {
                // 2 cm per step per side: the sheet doubles its width in about 8 steps.
                for (int i = 0; i < state.ParticleCount; i++)
                {
                    if (state.InvMass[i] > 0f) continue;
                    state.Positions[i].x += state.Positions[i].x > 0f ? 0.02f : -0.02f;
                    state.PrevPositions[i] = state.Positions[i];
                }
                solver.Step(state, settings, XpbdTestUtil.Dt);
                if (state.TornThisStep.Count > 0)
                {
                    if (firstTearStep < 0) firstTearStep = k;
                    torn += state.TornThisStep.Count;
                    Assert.AreEqual(state.TornThisStep.Count, solver.TornConstraintsThisStep.Count, "copies parallel to the index list");
                    foreach (var c in solver.TornConstraintsThisStep)
                    {
                        tornTypes.Add(c.Type);
                        Assert.Greater(Vec3.Distance(state.Positions[c.A], state.Positions[c.B]) / c.RestLength - 1f, 0.3f, "a torn constraint was really stretched");
                    }
                }
                if (k > firstTearStep + 20 && firstTearStep >= 0) break;
            }
            XpbdTestUtil.AssertFinite(state, "torn cloth");
            int structuralAfter = XpbdTestUtil.CountType(state, DistanceConstraintType.Structural);
            TestContext.WriteLine("tearing: first tear at step " + firstTearStep + ", " + torn + " constraints torn, structural " + structural + " -> " + structuralAfter + ", distance total " + distanceBefore + " -> " + state.Distance.Count);
            Assert.Greater(torn, 0, "something tore");
            Assert.AreEqual(distanceBefore - torn, state.Distance.Count, "torn constraints were removed");
            Assert.AreEqual(structural - torn, structuralAfter, "only structural constraints tear on a sheet");
            Assert.AreEqual(1, tornTypes.Count);
            Assert.IsTrue(tornTypes.Contains(DistanceConstraintType.Structural));
            Assert.Greater(state.ConstraintVersion, 1, "ConstraintVersion bumped");
            // With tearing disabled nothing is removed however far the edges go.
            var rigid = XpbdTestUtil.Cloth(0.3f, 10, material);
            XpbdTestUtil.PinWhere(rigid, 0, -0.15f, 1e-4f);
            XpbdTestUtil.PinWhere(rigid, 0, 0.15f, 1e-4f);
            var noTear = settings.Clone();
            noTear.EnableTearing = false;
            int countBefore = rigid.Distance.Count;
            for (int i = 0; i < rigid.ParticleCount; i++) if (rigid.InvMass[i] <= 0f) { rigid.Positions[i].x *= 3f; rigid.PrevPositions[i] = rigid.Positions[i]; }
            XpbdTestUtil.Run(new XPBDSolverCore(), rigid, noTear, 0.5f);
            Assert.AreEqual(countBefore, rigid.Distance.Count);
            Assert.Greater(XPBDSolverCore.MaxStrain(rigid), 0.5f, "stretched far beyond the threshold, yet intact");
        }

        [Test]
        public void AttachmentsHoldAParticleAndBreakAboveTheirForce()
        {
            var settings = SolverSettings.QuestBalanced;
            // 1. Unbreakable attachment drags a free cloth corner to its target against gravity.
            var state = XpbdTestUtil.Cloth(0.2f, 8);
            int corner = 0;
            Assert.AreEqual(new Vec3(-0.1f, 0f, -0.1f), state.Positions[corner]);
            Vec3 target = new Vec3(-0.1f, 0.05f, -0.1f);
            int owner = 11;
            state.AddAttachment(corner, target, 0f, 1f, owner);
            var solver = new XPBDSolverCore();
            XpbdTestUtil.Run(solver, state, settings, 1f);
            XpbdTestUtil.AssertFinite(state, "attached cloth");
            float err = Vec3.Distance(state.Positions[corner], target);
            TestContext.WriteLine("attachment: corner to target error " + err.ToString("0.#####") + " m, mean y " + XpbdTestUtil.MeanY(state).ToString("0.###"));
            Assert.Less(err, 2e-3f, "the corner sits at the target");
            Assert.AreEqual(1, state.Attachments.Count);
            Assert.AreEqual(0, solver.BrokenAttachmentOwners.Count);
            Assert.Less(XpbdTestUtil.MeanY(state), -0.05f, "the rest of the sheet hangs from that corner");
            // Moving the target moves the particle with it.
            state.MoveAttachments(owner, t => t + new Vec3(0.03f, 0f, 0f));
            XpbdTestUtil.Run(solver, state, settings, 0.5f);
            Assert.Less(Vec3.Distance(state.Positions[corner], target + new Vec3(0.03f, 0f, 0f)), 2e-3f);
            // Releasing drops the sheet.
            Assert.AreEqual(1, state.RemoveAttachmentsOfOwner(owner));
            float yBefore = state.Positions[corner].y;
            XpbdTestUtil.Run(solver, state, settings, 0.5f);
            Assert.Less(state.Positions[corner].y, yBefore - 0.5f, "free fall for half a second");

            // 2. A weak attachment on a heavy pinned edge cloth breaks and reports its owner.
            var heavy = XpbdTestUtil.Cloth(0.3f, 10, MaterialPresetData.Rubber());
            XpbdTestUtil.PinWhere(heavy, 2, -0.15f, 1e-4f);
            int far = -1;
            for (int i = 0; i < heavy.ParticleCount; i++)
                if (Vec3.ApproxEqual(heavy.Positions[i], new Vec3(0f, 0f, 0.15f), 1e-4f)) far = i;
            Assert.GreaterOrEqual(far, 0);
            float mass = 1f / heavy.InvMass[far];
            // Holding the far edge up against the weight of the whole hanging sheet needs far more than one particle weight.
            float breakForce = mass * 9.81f * 2f;
            heavy.AddAttachment(far, heavy.Positions[far], 0f, 1f, 5, breakForce);
            var solver2 = new XPBDSolverCore();
            int brokeAtStep = -1;
            for (int k = 0; k < 90 && brokeAtStep < 0; k++)
            {
                solver2.Step(heavy, settings, XpbdTestUtil.Dt);
                if (solver2.BrokenAttachmentOwners.Count > 0) brokeAtStep = k;
            }
            TestContext.WriteLine("break force " + breakForce.ToString("0.####") + " N (particle mass " + mass.ToString("0.#####") + " kg) broke at step " + brokeAtStep);
            Assert.GreaterOrEqual(brokeAtStep, 0, "the attachment broke within a second");
            Assert.AreEqual(1, solver2.BrokenAttachmentOwners.Count);
            Assert.AreEqual(5, solver2.BrokenAttachmentOwners[0]);
            Assert.AreEqual(0, heavy.Attachments.Count, "the broken attachment is gone");
            // The list is cleared on the next step.
            solver2.Step(heavy, settings, XpbdTestUtil.Dt);
            Assert.AreEqual(0, solver2.BrokenAttachmentOwners.Count);
            // The same setup with an unbreakable attachment holds for the whole second.
            var held = XpbdTestUtil.Cloth(0.3f, 10, MaterialPresetData.Rubber());
            XpbdTestUtil.PinWhere(held, 2, -0.15f, 1e-4f);
            held.AddAttachment(far, held.Positions[far], 0f, 1f, 6, 0f);
            var solver3 = new XPBDSolverCore();
            XpbdTestUtil.Run(solver3, held, settings, 1f);
            Assert.AreEqual(1, held.Attachments.Count);
            Assert.Less(Vec3.Distance(held.Positions[far], new Vec3(0f, 0f, 0.15f)), 5e-3f, "unbreakable attachment holds the far corner");
        }

        [Test]
        public void ConstraintListsMayChangeSizeBetweenSteps()
        {
            var state = XpbdTestUtil.Cloth(0.3f, 10);
            XpbdTestUtil.PinWhere(state, 2, -0.15f, 1e-4f);
            var settings = SolverSettings.QuestBalanced;
            // The random long constraints below yank the sheet around; this test is about list sizes, not tearing.
            settings.EnableTearing = false;
            var solver = new XPBDSolverCore();
            XpbdTestUtil.Run(solver, state, settings, 0.2f);
            int n = state.ParticleCount;
            // Grow every list well past the solver's initial capacity.
            int distBefore = state.Distance.Count;
            for (int k = 0; k < 400; k++)
            {
                int a = (k * 7) % n, b = (k * 13 + 5) % n;
                if (a != b) state.AddDistanceConstraint(a, b, DistanceConstraintType.Shear);
            }
            for (int k = 0; k < 40; k++)
            {
                int a = (k * 3) % n, b = (k * 3 + 1) % n, c = (k * 3 + 2) % n, d = (k * 5 + 7) % n;
                if (a != b && b != c && a != c && d != a && d != b && d != c)
                {
                    state.Bending.Add(new BendingConstraintData(a, b, c, d, MathUtil.PI, state.Material.BendingCompliance));
                    state.Volume.Add(new VolumeConstraintData(a, b, c, d, MathUtil.TetVolume(state.Positions[a], state.Positions[b], state.Positions[c], state.Positions[d]), state.Material.VolumeCompliance));
                }
            }
            for (int k = 0; k < 30; k++) state.AddAttachment(k, state.Positions[k], 0f, 0.5f, k);
            Assert.Greater(state.Distance.Count, distBefore + 300);
            XpbdTestUtil.Run(solver, state, settings, 0.2f);
            XpbdTestUtil.AssertFinite(state, "after growing the lists");
            // Shrink them again (remove most) and add particles.
            state.Distance.RemoveAll(c => c.Type == DistanceConstraintType.Shear);
            state.Bending.Clear();
            state.Volume.Clear();
            state.Attachments.Clear();
            state.ConstraintVersion++;
            Assert.AreEqual(distBefore, state.Distance.Count);
            int added = state.AddParticle(new Vec3(0f, 0.2f, 0f), new Vec3(0f, 0.2f, 0f), Vec3.Zero, new Vec3(0f, 0.2f, 0f), 100f, ParticleFlags.Surface | ParticleFlags.CutGenerated);
            state.AddDistanceConstraint(added, 0, DistanceConstraintType.Structural);
            XpbdTestUtil.Run(solver, state, settings, 0.2f);
            XpbdTestUtil.AssertFinite(state, "after shrinking the lists");
            Assert.Less(state.Positions[added].y, 0.2f, "the new particle falls and is constrained to particle 0");
            Assert.Less(Vec3.Distance(state.Positions[added], state.Positions[0]), 0.25f * 1.2f);
            // Growing the particle arrays past their capacity is handled too.
            int cap = state.ParticleCapacity;
            for (int k = state.ParticleCount; k <= cap; k++) state.AddParticle(new Vec3(0f, 0.3f, 0f), new Vec3(0f, 0.3f, 0f), Vec3.Zero, Vec3.Zero, 100f, ParticleFlags.Surface);
            Assert.Greater(state.ParticleCapacity, cap);
            XpbdTestUtil.Run(solver, state, settings, 0.1f);
            XpbdTestUtil.AssertFinite(state, "after growing the particle arrays");
        }

        [Test]
        public void ShapeMatchingClusterPullsABlobBackToItsShape()
        {
            var material = MaterialPresetData.Foam();
            material.ShapeMatchingStiffness = 0.5f;
            var state = XpbdTestUtil.SurfaceState(ProceduralMeshes.IcoSphere(0.05f, 2), material);
            // One cluster over every particle, as the generator would produce for very soft blobs.
            int n = state.ParticleCount;
            for (int i = 0; i < n; i++) state.ShapeMatchIndices.Add(i);
            state.ShapeClusters.Add(new ShapeMatchClusterData { Start = 0, Count = n, Stiffness = material.ShapeMatchingStiffness });
            state.GlobalVolume.Enabled = false;
            // Only the cluster acts: with the physical membrane and bending of the preset a shell recovers by itself,
            // which would hide whether the cluster does anything.
            state.Distance.Clear();
            state.Bending.Clear();
            // Squash the ball flat (30 percent height) and let it recover without gravity.
            for (int i = 0; i < n; i++) { state.Positions[i].y *= 0.3f; state.PrevPositions[i] = state.Positions[i]; }
            var settings = SolverSettings.QuestBalanced;
            settings.Gravity = Vec3.Zero;
            settings.DampingOverride = 2f;
            float RadiusError(SoftBodyState s)
            {
                Vec3 c = XpbdTestUtil.Centroid(s);
                float err = 0f;
                for (int i = 0; i < s.ParticleCount; i++) err = MathF.Max(err, MathF.Abs(Vec3.Distance(s.Positions[i], c) - 0.05f));
                return err;
            }
            float before = RadiusError(state);
            XpbdTestUtil.Run(new XPBDSolverCore(), state, settings, 1f);
            XpbdTestUtil.AssertFinite(state, "shape matched ball");
            float after = RadiusError(state);
            // The same squash with no cluster (and no other constraint) does not recover at all.
            var plain = XpbdTestUtil.SurfaceState(ProceduralMeshes.IcoSphere(0.05f, 2), material);
            plain.GlobalVolume.Enabled = false;
            plain.Distance.Clear();
            plain.Bending.Clear();
            for (int i = 0; i < plain.ParticleCount; i++) { plain.Positions[i].y *= 0.3f; plain.PrevPositions[i] = plain.Positions[i]; }
            XpbdTestUtil.Run(new XPBDSolverCore(), plain, settings, 1f);
            float plainAfter = RadiusError(plain);
            TestContext.WriteLine("shape matching: max radius error " + before.ToString("0.####") + " -> " + after.ToString("0.#####") + " with the cluster, " + plainAfter.ToString("0.####") + " without");
            Assert.Greater(before, 0.03f);
            Assert.Less(after, 0.002f, "the cluster restores the sphere to within 2 mm");
            Assert.Greater(plainAfter, 0.03f, "without the cluster the shell stays squashed");
            Bounds3 b = XpbdTestUtil.FreeBounds(state);
            Assert.AreEqual(0.1f, b.Max.y - b.Min.y, 0.004f, "full height again");
        }

        [Test]
        public void SelfCollisionKeepsTwoSheetsApart()
        {
            // Two cloth sheets stacked 1.5 spacings apart, both pinned along one edge, the upper one heavier material.
            SoftBodyState Stack(bool selfCollision, out XPBDSolverCore solver, out SolverSettings settings)
            {
                var lower = ProceduralMeshes.Plane(0.2f, 0.2f, 8, 8, "lower");
                var upper = ProceduralMeshes.Plane(0.2f, 0.2f, 8, 8, "upper");
                var mesh = ProceduralMeshes.Merge(new[] { lower, upper }, new[] { Vec3.Zero, new Vec3(0f, 0.012f, 0f) });
                var state = XpbdTestUtil.SurfaceState(mesh, MaterialPresetData.Cloth());
                Assert.AreEqual(162, state.ParticleCount);
                XpbdTestUtil.PinWhere(state, 2, -0.1f, 1e-4f);
                settings = SolverSettings.QuestBalanced;
                settings.SelfCollision = selfCollision;
                settings.DampingOverride = 2f;
                solver = new XPBDSolverCore();
                return state;
            }
            float MinGap(SoftBodyState state)
            {
                // Closest free lower/upper particle pair (upper particles are the second 81). The pinned rows sit
                // 12 mm above each other by construction and never move, so they are left out.
                float min = float.MaxValue;
                for (int i = 0; i < 81; i++)
                {
                    if (state.InvMass[i] <= 0f) continue;
                    for (int j = 81; j < 162; j++)
                    {
                        if (state.InvMass[j] <= 0f) continue;
                        min = MathF.Min(min, Vec3.Distance(state.Positions[i], state.Positions[j]));
                    }
                }
                return min;
            }
            var with = Stack(true, out var solverWith, out var settingsWith);
            float diameter = 2f * SelfCollision.ContactRadius(with);
            Assert.Less(0.012f, diameter, "the sheets start closer than the contact diameter");
            XpbdTestUtil.Run(solverWith, with, settingsWith, 1.5f);
            XpbdTestUtil.AssertFinite(with, "self colliding sheets");
            float gapWith = MinGap(with);
            var without = Stack(false, out var solverWithout, out var settingsWithout);
            XpbdTestUtil.Run(solverWithout, without, settingsWithout, 1.5f);
            float gapWithout = MinGap(without);
            TestContext.WriteLine("self collision: contact diameter " + diameter.ToString("0.####") + ", min gap with " + gapWith.ToString("0.####") + " (pairs last step " + solverWith.Self.LastPairCount + "), without " + gapWithout.ToString("0.####"));
            Assert.GreaterOrEqual(gapWith, diameter * 0.85f, "self collision keeps the sheets at least most of a contact diameter apart");
            Assert.Less(gapWithout, diameter * 0.5f, "without it the hanging sheets pass through each other");
            Assert.Greater(solverWith.Self.LastPairCount, 0);
        }

        [Test]
        public void StepCostOnFourThousandParticlesIsBounded()
        {
            var settings = XpbdTestUtil.Settings();
            settings.TargetSurfaceTriangles = 8000;
            var mesh = ProceduralMeshes.Blob(0.1f, 5, 0.2f, 11, "highres");
            var sim = MeshSimplifier.Simplify(mesh, SimplifyOptions.ForTriangles(8000));
            var state = XpbdTestUtil.SurfaceState(sim, MaterialPresetData.Liver(), settings);
            Assert.GreaterOrEqual(state.ParticleCount, 3900, "about 4000 particles");
            var shapes = new[] { CollisionShape.Plane(new Vec3(0f, -0.12f, 0f), Vec3.UnitY, 0.5f), CollisionShape.Sphere(new Vec3(0.2f, 0f, 0f), 0.05f, 0.5f) };
            var solver = new XPBDSolverCore();
            var solverSettings = SolverSettings.QuestBalanced;
            // Warm up until the body rests on the plane (the contact list grows while the patch spreads), then time.
            XpbdTestUtil.Run(solver, state, solverSettings, 1f, shapes);
            long allocBefore = GC.GetAllocatedBytesForCurrentThread();
            var sw = Stopwatch.StartNew();
            int steps = 90;
            for (int k = 0; k < steps; k++) solver.Step(state, solverSettings, XpbdTestUtil.Dt, shapes, shapes.Length);
            sw.Stop();
            long allocated = GC.GetAllocatedBytesForCurrentThread() - allocBefore;
            double perStep = sw.Elapsed.TotalMilliseconds / steps;
            TestContext.WriteLine("performance: " + state.ParticleCount + " particles, " + state.Distance.Count + " distance constraints, " + solverSettings.Substeps + " substeps: " + perStep.ToString("0.###") + " ms per step, " + allocated + " bytes allocated over " + steps + " steps");
            XpbdTestUtil.AssertFinite(state, "performance body");
            Assert.Less(perStep, 25.0, "under 25 ms per step on the desktop test machine (Quest budget is a few ms with Burst)");
            Assert.Less(allocated, 64 * 1024, "no per step allocations after warm up");
        }

        [Test]
        public void TwoIdenticalRunsAreBitwiseIdentical()
        {
            SoftBodyState Run()
            {
                var settings = XpbdTestUtil.Settings();
                settings.VoxelResolution = 6;
                var state = XpbdTestUtil.VolumeState(ProceduralMeshes.Blob(0.06f, 2, 0.25f, 3), MaterialPresetData.Fat(), settings);
                XpbdTestUtil.Translate(state, new Vec3(0f, 0.05f, 0f));
                state.AddAttachment(0, state.Positions[0] + new Vec3(0.02f, 0.02f, 0f), 1e-4f, 1f, 1, 0f);
                var shapes = new[] { CollisionShape.Plane(Vec3.Zero, Vec3.UnitY, 0.6f), CollisionShape.Box(new Vec3(0.03f, 0.01f, 0f), Quat.AxisAngle(Vec3.UnitZ, 0.3f), new Vec3(0.02f, 0.01f, 0.05f), 0.4f) };
                var solverSettings = SolverSettings.QuestHigh;
                solverSettings.SelfCollision = true;
                XpbdTestUtil.Run(new XPBDSolverCore(), state, solverSettings, 1f, shapes);
                return state;
            }
            var a = Run();
            var b = Run();
            XpbdTestUtil.AssertFinite(a, "run a");
            Assert.AreEqual(a.ParticleCount, b.ParticleCount);
            Assert.AreEqual(a.Distance.Count, b.Distance.Count);
            Assert.AreEqual(a.Contacts.Count, b.Contacts.Count);
            int moved = 0;
            for (int i = 0; i < a.ParticleCount; i++)
            {
                Assert.AreEqual(a.Positions[i], b.Positions[i], "position " + i);
                Assert.AreEqual(a.Velocities[i], b.Velocities[i], "velocity " + i);
                if (Vec3.DistanceSq(a.Positions[i], a.RestPositions[i] + new Vec3(0f, 0.05f, 0f)) > 1e-6f) moved++;
            }
            Assert.Greater(moved, a.ParticleCount / 2, "the body actually moved during the run");
        }
    }
}
