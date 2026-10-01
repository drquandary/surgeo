using System;
using System.Diagnostics;
using NUnit.Framework;
using Surgeo.Core;
using Surgeo.Core.Deformable;
using Surgeo.Core.Geometry;

namespace Surgeo.Tests
{
    /// <summary>
    /// Whole solver behaviour on procedural bodies: hanging cloth, ground contact and friction, dropped volume body,
    /// global volume pressure and sphere contacts. Every test asserts measured geometry (heights, strains, volumes,
    /// contact normals), not just that the step ran.
    /// </summary>
    public class XpbdSolverTests
    {
        [Test]
        public void ClothHangsFromAPinnedEdgeAndSettles()
        {
            var state = XpbdTestUtil.Cloth(0.4f, 16);
            // Pin the row at z = -0.2 (one edge); the rest falls under gravity.
            int pinned = XpbdTestUtil.PinWhere(state, 2, -0.2f, 1e-4f);
            Assert.AreEqual(17, pinned);
            var pinnedBefore = new Vec3[state.ParticleCount];
            Array.Copy(state.Positions, pinnedBefore, state.ParticleCount);
            var solver = new XPBDSolverCore();
            var settings = SolverSettings.QuestBalanced;
            // Cloth damping (0.02 per second) lets the sheet swing like a pendulum for many seconds; a settle test wants
            // it to come to rest, so damp harder here.
            settings.DampingOverride = 3f;
            XpbdTestUtil.Run(solver, state, settings, 4f);
            XpbdTestUtil.AssertFinite(state, "after 4 s");

            float meanY = XpbdTestUtil.MeanY(state);
            Bounds3 free = XpbdTestUtil.FreeBounds(state);
            float maxStrain = XPBDSolverCore.MaxStrain(state);
            XPBDSolverCore.ComputeStatistics(state, out float kinetic, out float maxSpeed, out float meanStrain);
            TestContext.WriteLine("cloth hang: mean y " + meanY.ToString("0.####") + ", lowest " + free.Min.y.ToString("0.####") + ", max strain " + maxStrain.ToString("0.####") + ", mean strain " + meanStrain.ToString("0.#####") + ", max speed " + maxSpeed.ToString("0.####") + ", kinetic " + kinetic.ToString("0.######"));
            // The far edge is 0.4 m from the pinned row, so the sheet hangs down to about y = -0.4.
            Assert.Less(meanY, -0.15f, "free particles hang below the pinned row");
            Assert.Less(free.Min.y, -0.35f, "the far edge reaches nearly the sheet length below");
            Assert.Greater(free.Min.y, -0.41f, "cloth does not stretch beyond its length");
            // The Cloth preset is a physical membrane (10 MPa over 2 mm). At 4 substeps x 1 iteration the solver leaves about
            // 6 percent stretch at the pinned corners, where the whole sheet hangs from one particle row (mean strain under 1 percent).
            Assert.Less(maxStrain, 0.07f, "structural strain stays small");
            Assert.Less(maxSpeed, 0.05f, "the cloth has settled");
            for (int i = 0; i < state.ParticleCount; i++)
                if (state.InvMass[i] <= 0f) Assert.AreEqual(pinnedBefore[i], state.Positions[i], "pinned particle " + i + " never moves");
            Assert.AreEqual(0, state.Contacts.Count, "no shapes, no contacts");
        }

        [Test]
        public void ClothRestsOnAGroundPlaneAndFrictionStopsASlide()
        {
            var settings = SolverSettings.QuestBalanced;
            var plane = new[] { CollisionShape.Plane(Vec3.Zero, Vec3.UnitY, 0.8f, 7) };
            // Drop from 5 cm.
            var dropped = XpbdTestUtil.Cloth(0.3f, 12);
            XpbdTestUtil.Translate(dropped, new Vec3(0f, 0.05f, 0f));
            var solver = new XPBDSolverCore();
            XpbdTestUtil.Run(solver, dropped, settings, 2f, plane);
            XpbdTestUtil.AssertFinite(dropped, "dropped cloth");
            float restHeight = dropped.ParticleRadius + settings.CollisionMargin;
            Bounds3 b = XpbdTestUtil.FreeBounds(dropped);
            TestContext.WriteLine("ground: min y " + b.Min.y.ToString("0.#####") + ", max y " + b.Max.y.ToString("0.#####") + ", rest height " + restHeight.ToString("0.#####") + ", contacts " + dropped.Contacts.Count);
            Assert.GreaterOrEqual(b.Min.y, restHeight - 1e-4f, "no particle below the contact height");
            Assert.Less(b.Max.y, restHeight + 0.005f, "the whole sheet lies flat on the plane");
            Assert.AreEqual(dropped.ParticleCount, dropped.Contacts.Count, "every particle touches the plane");
            foreach (var c in dropped.Contacts)
            {
                Assert.AreEqual(7, c.ShapeId);
                Assert.AreEqual(0, c.ShapeIndex);
                Assert.IsTrue(Vec3.ApproxEqual(c.Normal, Vec3.UnitY));
                Assert.AreEqual(0f, c.Point.y, 1e-4f, "contact point on the plane");
            }

            // Sliding: same sheet with a horizontal velocity. With friction it stops, without it keeps going.
            float SlideDistance(float shapeFriction, float materialFriction)
            {
                var s = XpbdTestUtil.Cloth(0.3f, 12);
                s.Material.Friction = materialFriction;
                XpbdTestUtil.Translate(s, new Vec3(0f, restHeight, 0f));
                for (int i = 0; i < s.ParticleCount; i++) s.Velocities[i] = new Vec3(1f, 0f, 0f);
                var shapes = new[] { CollisionShape.Plane(Vec3.Zero, Vec3.UnitY, shapeFriction) };
                var sv = new XPBDSolverCore();
                Vec3 start = XpbdTestUtil.Centroid(s);
                XpbdTestUtil.Run(sv, s, settings, 1f, shapes);
                XpbdTestUtil.AssertFinite(s, "sliding cloth");
                return XpbdTestUtil.Centroid(s).x - start.x;
            }
            float withFriction = SlideDistance(0.8f, 0.7f);
            float frictionless = SlideDistance(0f, 0f);
            TestContext.WriteLine("slide 1 m/s for 1 s: friction " + withFriction.ToString("0.####") + " m, frictionless " + frictionless.ToString("0.####") + " m");
            // mu = sqrt(0.56) = 0.75: deceleration 7.3 m/s2 stops 1 m/s in 0.14 s after about 7 cm.
            Assert.Less(withFriction, 0.15f, "friction stops the slide");
            Assert.Greater(withFriction, 0.02f, "but not instantly");
            Assert.Greater(frictionless, 0.8f, "without friction the sheet keeps sliding (damping only)");
        }

        [Test]
        public void VolumeSphereDropsOntoThePlaneAndKeepsItsVolume()
        {
            var settings = XpbdTestUtil.Settings();
            settings.VoxelResolution = 8;
            var state = XpbdTestUtil.VolumeState(ProceduralMeshes.IcoSphere(0.05f, 3), MaterialPresetData.Liver(), settings);
            Assert.Greater(state.Volume.Count, 0, "tets present");
            float v0 = state.ComputeSurfaceVolume();
            Assert.Greater(v0, 0f);
            XpbdTestUtil.Translate(state, new Vec3(0f, 0.15f, 0f));
            var shapes = new[] { CollisionShape.Plane(Vec3.Zero, Vec3.UnitY, 0.5f) };
            var solver = new XPBDSolverCore();
            var solverSettings = SolverSettings.QuestHigh;
            solverSettings.DampingOverride = 2f;
            XpbdTestUtil.Run(solver, state, solverSettings, 4f, shapes);
            XpbdTestUtil.AssertFinite(state, "dropped sphere");
            float v1 = state.ComputeSurfaceVolume();
            Bounds3 b = XpbdTestUtil.FreeBounds(state);
            float restHeight = state.ParticleRadius + solverSettings.CollisionMargin;
            XPBDSolverCore.ComputeStatistics(state, out _, out float maxSpeed, out float meanStrain);
            TestContext.WriteLine("volume drop: volume " + v0.ToString("0.#######") + " -> " + v1.ToString("0.#######") + " (" + (100f * (v1 / v0 - 1f)).ToString("0.##") + " percent), min y " + b.Min.y.ToString("0.####") + ", height " + (b.Max.y - b.Min.y).ToString("0.####") + ", mean strain " + meanStrain.ToString("0.####") + ", max speed " + maxSpeed.ToString("0.####") + ", contacts " + state.Contacts.Count);
            Assert.GreaterOrEqual(b.Min.y, restHeight - 1e-3f, "rests on the plane");
            Assert.Less(b.Min.y, restHeight + 0.01f, "actually touches the plane");
            Assert.Less(MathF.Abs(v1 / v0 - 1f), 0.10f, "volume preserved within 10 percent");
            Assert.Greater(b.Max.y - b.Min.y, 0.07f, "the ball stays a ball (diameter 0.1 minus some flattening)");
            Assert.Less(maxSpeed, 0.05f, "settled");
            Assert.Greater(state.Contacts.Count, 3, "a patch of particles touches the ground");
        }

        [Test]
        public void GlobalVolumeConstraintResistsSquashing()
        {
            float SquashedVolumeRatio(bool pressure)
            {
                var state = XpbdTestUtil.SurfaceState(ProceduralMeshes.IcoSphere(0.05f, 3), MaterialPresetData.Rubber());
                Assert.IsTrue(state.GlobalVolume.Enabled, "closed surface gets a global volume constraint");
                Assert.AreEqual(state.ComputeSurfaceVolume(), state.GlobalVolume.RestVolume, 1e-7f);
                state.GlobalVolume.Enabled = pressure;
                float v0 = state.GlobalVolume.RestVolume;
                // Two planes squeeze the ball to 60 percent of its diameter; no gravity so the result is symmetric.
                var shapes = new[]
                {
                    CollisionShape.Plane(new Vec3(0f, -0.03f, 0f), Vec3.UnitY, 0f),
                    CollisionShape.Plane(new Vec3(0f, 0.03f, 0f), -Vec3.UnitY, 0f)
                };
                var solver = new XPBDSolverCore();
                var settings = SolverSettings.QuestHigh;
                settings.Gravity = Vec3.Zero;
                XpbdTestUtil.Run(solver, state, settings, 1.5f, shapes);
                XpbdTestUtil.AssertFinite(state, "squashed ball");
                Bounds3 b = XpbdTestUtil.FreeBounds(state);
                float v1 = state.ComputeSurfaceVolume();
                TestContext.WriteLine("squash pressure=" + pressure + ": volume ratio " + (v1 / v0).ToString("0.####") + ", height " + (b.Max.y - b.Min.y).ToString("0.####") + ", width " + (b.Max.x - b.Min.x).ToString("0.####") + ", measured " + solver.LastEnclosedVolume.ToString("0.#######"));
                Assert.Less(b.Max.y - b.Min.y, 0.062f, "held between the planes");
                if (pressure) Assert.AreEqual(v1, solver.LastEnclosedVolume, v0 * 0.02f, "solver measures the same enclosed volume");
                return v1 / v0;
            }
            float withPressure = SquashedVolumeRatio(true);
            float without = SquashedVolumeRatio(false);
            Assert.Greater(withPressure, 0.9f, "the pressure constraint keeps at least 90 percent of the volume");
            Assert.Less(without, withPressure - 0.05f, "without pressure the squashed shell loses noticeably more volume");
        }

        [Test]
        public void SphereColliderPushesIntoAClothAndReportsContacts()
        {
            var state = XpbdTestUtil.Cloth(0.4f, 16);
            // Pin the whole rim so the sheet is a drum.
            int pinned = 0;
            for (int i = 0; i < state.ParticleCount; i++)
            {
                Vec3 p = state.Positions[i];
                if (MathF.Abs(MathF.Abs(p.x) - 0.2f) < 1e-4f || MathF.Abs(MathF.Abs(p.z) - 0.2f) < 1e-4f)
                {
                    state.InvMass[i] = 0f;
                    state.Flags[i] |= ParticleFlags.Pinned;
                    pinned++;
                }
            }
            Assert.AreEqual(64, pinned);
            var settings = SolverSettings.QuestBalanced;
            settings.Gravity = Vec3.Zero;
            var solver = new XPBDSolverCore();
            float radius = 0.05f;
            // The sphere descends through the sheet plane by 3 cm over half a second, then holds.
            var shapes = new CollisionShape[1];
            int steps = (int)(XpbdTestUtil.Rate * 1.0f);
            for (int k = 0; k < steps; k++)
            {
                float t = k / XpbdTestUtil.Rate;
                float y = radius - MathF.Min(t, 0.5f) * 0.06f;
                shapes[0] = CollisionShape.Sphere(new Vec3(0f, y, 0f), radius, 0.5f, 42);
                shapes[0].Velocity = t < 0.5f ? new Vec3(0f, -0.06f, 0f) : Vec3.Zero;
                solver.Step(state, settings, XpbdTestUtil.Dt, shapes, 1);
            }
            XpbdTestUtil.AssertFinite(state, "pushed cloth");
            float contactRadius = state.ParticleRadius + settings.CollisionMargin;
            Vec3 center = shapes[0].Center;
            int touching = 0;
            float minY = float.MaxValue;
            for (int i = 0; i < state.ParticleCount; i++)
            {
                if (state.InvMass[i] <= 0f) continue;
                float d = Vec3.Distance(state.Positions[i], center);
                Assert.GreaterOrEqual(d, radius + contactRadius - 2e-4f, "particle " + i + " outside the sphere");
                if (d < radius + contactRadius + 1e-3f) touching++;
                minY = MathF.Min(minY, state.Positions[i].y);
            }
            TestContext.WriteLine("sphere push: " + state.Contacts.Count + " contacts, " + touching + " touching particles, lowest point " + minY.ToString("0.####") + ", sphere bottom " + (center.y - radius).ToString("0.####"));
            Assert.Greater(state.Contacts.Count, 4, "several particles are in contact");
            Assert.AreEqual(touching, state.Contacts.Count, "contact records match the particles at contact distance");
            Assert.Less(minY, -0.02f, "the sheet is pushed down with the sphere");
            foreach (var c in state.Contacts)
            {
                Assert.AreEqual(42, c.ShapeId);
                Vec3 away = (state.Positions[c.Particle] - center).Normalized;
                Assert.Greater(Vec3.Dot(c.Normal, away), 0.99f, "contact normal points from the sphere to the particle");
                Assert.AreEqual(radius, Vec3.Distance(c.Point, center), 2e-3f, "contact point on the sphere surface");
                Assert.IsTrue(Vec3.ApproxEqual(state.ContactNormals[c.Particle], c.Normal), "ContactNormals mirrors the record");
                Assert.GreaterOrEqual(c.Depth, 0f);
            }
            for (int i = 0; i < state.ParticleCount; i++)
            {
                bool hasContact = false;
                foreach (var c in state.Contacts) if (c.Particle == i) { hasContact = true; break; }
                if (!hasContact) Assert.AreEqual(Vec3.Zero, state.ContactNormals[i], "no contact normal for untouched particle " + i);
            }
        }
    }
}
