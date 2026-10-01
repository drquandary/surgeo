using System;
using System.Collections.Generic;
using NUnit.Framework;
using Surgeo.Core;
using Surgeo.Core.Deformable;
using Surgeo.Core.Geometry;

namespace Surgeo.Tests
{
    /// <summary>
    /// Behaviour found by the stability benchmark (drop tests over every preset, shape and quality level) and kept
    /// fixed here: momentum and energy, tearing only under lasting strain, presets that differ, damping that keeps
    /// rigid motion, and shape matching clusters that follow cuts.
    /// </summary>
    public class PhysicsBehaviourTests
    {
        private const float Dt = 1f / 72f;

        private static SoftBodyState BuildState(MeshData mesh, MaterialPresetData material, QualityPreset quality, bool clusters = true)
        {
            var settings = BuildSettings.ForQuality(quality);
            if (!clusters) settings.ShapeMatchingClusterSize = 0;
            var report = new BuildReport();
            var asset = SoftBodyBuildPipeline.Build(mesh, settings, material, report);
            Assert.IsTrue(report.Success, report.Summary());
            return SoftBodyState.FromAsset(asset, material.Clone());
        }

        private static void Mass(SoftBodyState s, out double mass, out Vec3 centre)
        {
            mass = 0; centre = Vec3.Zero;
            for (int i = 0; i < s.ParticleCount; i++)
            {
                if (s.InvMass[i] <= 0f) continue;
                float m = 1f / s.InvMass[i];
                mass += m; centre += s.Positions[i] * m;
            }
            centre /= (float)mass;
        }

        private static Vec3 Momentum(SoftBodyState s)
        {
            Vec3 p = Vec3.Zero;
            for (int i = 0; i < s.ParticleCount; i++) if (s.InvMass[i] > 0f) p += s.Velocities[i] * (1f / s.InvMass[i]);
            return p;
        }

        /// <summary>Kinetic plus gravitational potential energy (elastic energy is not counted).</summary>
        private static double Energy(SoftBodyState s, float groundY)
        {
            double e = 0;
            for (int i = 0; i < s.ParticleCount; i++)
            {
                if (s.InvMass[i] <= 0f) continue;
                double m = 1.0 / s.InvMass[i];
                e += 0.5 * m * Vec3.Dot(s.Velocities[i], s.Velocities[i]) + m * 9.81 * (s.Positions[i].y - groundY);
            }
            return e;
        }

        private static void SetRigidVelocity(SoftBodyState s, Vec3 linear, Vec3 omega)
        {
            Mass(s, out _, out Vec3 c);
            for (int i = 0; i < s.ParticleCount; i++) s.Velocities[i] = linear + Vec3.Cross(omega, s.Positions[i] - c);
        }

        /// <summary>Connected pieces over distance constraints (union find).</summary>
        private static int[] ConstraintComponents(SoftBodyState s, out int count)
        {
            int n = s.ParticleCount;
            var parent = new int[n];
            for (int i = 0; i < n; i++) parent[i] = i;
            int Find(int i) { while (parent[i] != i) { parent[i] = parent[parent[i]]; i = parent[i]; } return i; }
            for (int k = 0; k < s.Distance.Count; k++)
            {
                int a = Find(s.Distance.Items[k].A), b = Find(s.Distance.Items[k].B);
                if (a != b) parent[a] = b;
            }
            var label = new int[n];
            var map = new Dictionary<int, int>();
            for (int i = 0; i < n; i++)
            {
                int r = Find(i);
                if (!map.TryGetValue(r, out int l)) { l = map.Count; map[r] = l; }
                label[i] = l;
            }
            count = map.Count;
            return label;
        }

        [Test]
        public void ShapeMatchingAddsNoMomentumToASpinningBody()
        {
            // Before the fix float rounding in the cluster centres pushed every call the same way: this ball, spinning
            // in empty space, reached 9 percent of its rim speed as drift in 1.5 s.
            var material = MaterialPresetData.Tendon();
            material.DeformationDamping = 0f; material.Damping = 0f;
            var state = BuildState(ProceduralMeshes.IcoSphere(0.06f, 3), material, QualityPreset.QuestHigh);
            Assert.Greater(state.ShapeClusters.Count, 10, "volume body has clusters");
            Mass(state, out double mass, out _);
            const float spin = 8f, radius = 0.06f;
            SetRigidVelocity(state, Vec3.Zero, new Vec3(0f, 0f, -spin));
            var settings = SolverSettings.QuestHigh;
            settings.Gravity = Vec3.Zero;
            settings.SleepVelocity = 0f;
            var solver = new XPBDSolverCore();
            for (int i = 0; i < 108; i++) solver.Step(state, settings, Dt, null, 0);
            XpbdTestUtil.AssertFinite(state, "spinning ball");
            float drift = Momentum(state).Length / (float)mass;
            TestContext.WriteLine("spinning ball: centre of mass drift " + drift.ToString("0.000000") + " m/s after 1.5 s (rim speed " + (spin * radius) + " m/s)");
            Assert.Less(drift, 1e-3f * spin * radius, "shape matching must not create momentum");
        }

        [Test]
        public void RollingBallDoesNotGainEnergy()
        {
            // Before the fix this stiff ball rolled faster and faster (energy +30 percent in 5 s, and up to MaxVelocity
            // with more substeps). Rolling with friction and no damping may keep or lose energy, never gain it.
            var material = MaterialPresetData.Tendon();
            material.DeformationDamping = 0f; material.Damping = 0f;
            var state = BuildState(ProceduralMeshes.IcoSphere(0.06f, 3), material, QualityPreset.QuestHigh);
            var settings = SolverSettings.QuestHigh;
            settings.SleepVelocity = 0f;
            Bounds3 b = state.Asset.ComputeBounds();
            float groundY = b.Min.y - state.ParticleRadius - settings.CollisionMargin;
            var floor = new[] { CollisionShape.Plane(new Vec3(0f, groundY, 0f), Vec3.UnitY, 0.5f, 1) };
            Mass(state, out _, out Vec3 c);
            float r = c.y - groundY;
            SetRigidVelocity(state, new Vec3(0.5f, 0f, 0f), new Vec3(0f, 0f, -0.5f / r));
            var solver = new XPBDSolverCore();
            double eAt1 = 0;
            for (int i = 0; i < 5 * 72; i++)
            {
                solver.Step(state, settings, Dt, floor, 1);
                if (i == 71) eAt1 = Energy(state, groundY);
            }
            XpbdTestUtil.AssertFinite(state, "rolling ball");
            double eAt5 = Energy(state, groundY);
            TestContext.WriteLine("rolling ball: energy " + (eAt1 * 1000).ToString("0.0") + " mJ at 1 s, " + (eAt5 * 1000).ToString("0.0") + " mJ at 5 s");
            Assert.LessOrEqual(eAt5, eAt1 * 1.02, "a rolling ball must not speed up");
        }

        [Test]
        public void TearNeedsStrainThatLasts()
        {
            var material = MaterialPresetData.Cloth();
            var state = XpbdTestUtil.Cloth(0.1f, 2, material);
            var settings = SolverSettings.QuestBalanced;
            settings.EnableTearing = true;
            settings.TearPersistence = 0.25f;
            int ci = -1;
            for (int i = 0; i < state.Distance.Count; i++) if (state.Distance.Items[i].Type == DistanceConstraintType.Structural) { ci = i; break; }
            Assert.GreaterOrEqual(ci, 0);
            var c = state.Distance.Items[ci];
            Vec3 restB = state.Positions[c.B];
            Vec3 dir = (state.Positions[c.B] - state.Positions[c.A]).Normalized;
            Vec3 stretched = state.Positions[c.A] + dir * (c.RestLength * (1f + material.TearThreshold * 2f));
            var torn = new List<DistanceConstraintData>();
            var scratch = new List<int>();
            int before = state.Distance.Count;

            // A short spike (0.2 s, below the 0.25 s persistence) then relief: nothing tears and the timer resets.
            state.Positions[c.B] = stretched;
            Assert.AreEqual(0, TearDetector.Update(state, settings, 0.1f, torn, scratch));
            Assert.AreEqual(0, TearDetector.Update(state, settings, 0.1f, torn, scratch));
            state.Positions[c.B] = restB;
            Assert.AreEqual(0, TearDetector.Update(state, settings, 0.1f, torn, scratch));
            Assert.AreEqual(before, state.Distance.Count, "a short spike does not tear");

            // Lasting strain tears once the persistence time is reached, not before.
            state.Positions[c.B] = stretched;
            Assert.AreEqual(0, TearDetector.Update(state, settings, 0.1f, torn, scratch));
            Assert.AreEqual(0, TearDetector.Update(state, settings, 0.1f, torn, scratch), "timer was reset by the relief");
            int n = TearDetector.Update(state, settings, 0.1f, torn, scratch);
            Assert.Greater(n, 0, "0.3 s of strain tears");
            Assert.AreEqual(before - n, state.Distance.Count);
            Assert.AreEqual(n, torn.Count);
            Assert.IsTrue(torn.Exists(t => (t.A == c.A && t.B == c.B) || (t.A == c.B && t.B == c.A)), "the stretched link is among the torn ones");
        }

        [Test]
        public void SofterPresetSagsMoreUnderItsOwnWeight()
        {
            float Height(MaterialPresetData material)
            {
                var state = BuildState(ProceduralMeshes.IcoSphere(0.05f, 2), material, QualityPreset.QuestBalanced);
                var settings = SolverSettings.QuestBalanced;
                Bounds3 b0 = state.Asset.ComputeBounds();
                var floor = new[] { CollisionShape.Plane(new Vec3(0f, b0.Min.y - state.ParticleRadius - settings.CollisionMargin, 0f), Vec3.UnitY, 0.8f, 1) };
                var solver = new XPBDSolverCore();
                for (int i = 0; i < 2 * 72; i++) solver.Step(state, settings, Dt, floor, 1);
                XpbdTestUtil.AssertFinite(state, material.Name);
                return XpbdTestUtil.FreeBounds(state).Size.y / b0.Size.y;
            }
            float brain = Height(MaterialPresetData.Brain());
            float liver = Height(MaterialPresetData.Liver());
            float tendon = Height(MaterialPresetData.Tendon());
            TestContext.WriteLine("height after 2 s on a floor: brain " + brain.ToString("0.000") + ", liver " + liver.ToString("0.000") + ", tendon " + tendon.ToString("0.000"));
            Assert.Less(brain, liver, "brain (1.6 kPa) sags more than liver (4.8 kPa)");
            Assert.Less(liver, tendon - 0.02f, "liver sags clearly more than tendon (1 GPa)");
            Assert.Greater(tendon, 0.92f, "tendon sags little (the rest is contact and solver error at 4 substeps)");
        }

        [Test]
        public void DeformationDampingKeepsRigidMotionAndDampsTheRest()
        {
            var material = MaterialPresetData.Liver();
            material.DeformationDamping = 5f;
            var state = XpbdTestUtil.VolumeState(ProceduralMeshes.IcoSphere(0.05f, 2), material);
            var damping = new DeformationDamping();

            // Rigid motion (move and spin) is untouched.
            Vec3 lin = new Vec3(0.3f, -0.2f, 0.1f), omega = new Vec3(1f, 2f, -3f);
            SetRigidVelocity(state, lin, omega);
            var rigid = (Vec3[])state.Velocities.Clone();
            damping.Apply(state, Dt);
            float worst = 0f;
            for (int i = 0; i < state.ParticleCount; i++) worst = MathF.Max(worst, (state.Velocities[i] - rigid[i]).Length);
            Assert.Less(worst, 1e-5f, "rigid motion kept");
            Assert.AreEqual(1, damping.ComponentCount);

            // Pure breathing (radial) motion has no rigid part and decays by exp(-rate dt).
            Mass(state, out _, out Vec3 c);
            for (int i = 0; i < state.ParticleCount; i++) state.Velocities[i] = (state.Positions[i] - c) * 2f;
            var radial = (Vec3[])state.Velocities.Clone();
            damping.Apply(state, Dt);
            float expected = MathF.Exp(-5f * Dt);
            for (int i = 0; i < state.ParticleCount; i++)
            {
                if (radial[i].Length < 1e-4f) continue;
                Assert.AreEqual(expected, state.Velocities[i].Length / radial[i].Length, 2e-3f, "particle " + i);
            }
        }

        [Test]
        public void ShapeMatchingClustersAreBuiltAndSplitByACut()
        {
            var material = MaterialPresetData.Liver();
            var state = BuildState(ProceduralMeshes.IcoSphere(0.05f, 3), material, QualityPreset.QuestBalanced);
            Assert.AreEqual(SimulationMode.Volume, state.Asset.Mode);
            Assert.Greater(state.ShapeClusters.Count, 4, "volume bodies get clusters");
            // Default material: physically based clusters (switched on, stiffness from the shear modulus).
            Assert.Less(material.ShapeMatchingStiffness, 0f);
            Assert.AreEqual(1f, state.ShapeClusters.Items[0].Stiffness);
            Assert.Greater(state.ShapeClusters.Items[0].MassCompliance, 0f);
            // A cluster "straddles" when it holds particles of both groups; before the cut the groups are the sides
            // of the plane x = 0 (particles on the plane itself ignored), after it the two pieces.
            bool Straddles(Func<int, int> group)
            {
                for (int k = 0; k < state.ShapeClusters.Count; k++)
                {
                    var cl = state.ShapeClusters.Items[k];
                    int seen = -1;
                    for (int i = cl.Start; i < cl.Start + cl.Count; i++)
                    {
                        int g = group(state.ShapeMatchIndices.Items[i]);
                        if (g < 0) continue;
                        if (seen < 0) seen = g; else if (g != seen) return true;
                    }
                }
                return false;
            }
            Assert.IsTrue(Straddles(p => state.Positions[p].x < -1e-4f ? 0 : state.Positions[p].x > 1e-4f ? 1 : -1), "before the cut some cluster spans the plane x = 0");
            // Cut the whole ball along x = 0.
            var sweep = CuttingTestUtil.Sweep(new Vec3(0f, 0f, -0.08f), new Vec3(0f, 0f, 0.08f), Vec3.UnitY, 0.08f);
            var cutSettings = new CutSettings { MaxTrianglesPerCut = 100000 };
            var result = new CutResult();
            Assert.IsTrue(new SurfaceCutter().Cut(state, in sweep, cutSettings, result), result.Reason);
            VolumeCutter.CutInteriorConstraints(state, in sweep, cutSettings);
            int[] label = ConstraintComponents(state, out int pieces);
            Assert.AreEqual(2, pieces, "two pieces joined by no constraint");
            Assert.IsFalse(Straddles(p => label[p]), "after the cut no cluster holds particles from both pieces");
            for (int k = 0; k < state.ShapeClusters.Count; k++) Assert.Greater(state.ShapeClusters.Items[k].MassCompliance, 0f, "split clusters get their own stiffness");
            // Pushed apart, the halves separate instead of being pulled back together.
            var sumX = new double[2]; var count = new int[2];
            for (int i = 0; i < state.ParticleCount; i++) { sumX[label[i]] += state.Positions[i].x; count[label[i]]++; }
            int leftPiece = sumX[0] / count[0] < sumX[1] / count[1] ? 0 : 1;
            for (int i = 0; i < state.ParticleCount; i++) state.Velocities[i] = new Vec3(label[i] == leftPiece ? -0.2f : 0.2f, 0f, 0f);
            var settings = SolverSettings.QuestBalanced;
            settings.Gravity = Vec3.Zero;
            var solver = new XPBDSolverCore();
            for (int i = 0; i < 36; i++) solver.Step(state, settings, Dt, null, 0);
            XpbdTestUtil.AssertFinite(state, "after the cut");
            float maxLeft = float.MinValue, minRight = float.MaxValue;
            for (int i = 0; i < state.ParticleCount; i++)
            {
                float x = state.Positions[i].x;
                if (label[i] == leftPiece) maxLeft = MathF.Max(maxLeft, x); else minRight = MathF.Min(minRight, x);
            }
            float minGap = minRight - maxLeft;
            TestContext.WriteLine("cut ball: gap between halves after 0.5 s " + minGap.ToString("0.0000") + " m");
            Assert.Greater(minGap, 0.02f, "the halves drift apart");
        }
    }
}
