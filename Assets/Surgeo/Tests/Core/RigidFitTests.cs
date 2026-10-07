using System;
using System.Collections.Generic;
using NUnit.Framework;
using Surgeo.Core;
using Surgeo.Core.Deformable;
using Surgeo.Core.Geometry;

namespace Surgeo.Tests
{
    /// <summary>
    /// RigidFit (the best rigid move of a set of particles from rest) and what SoftBodyRestSupport.FollowShape does with
    /// it: held places that move with the body's fit let a grasped hollow organ be carried whole, where held places at
    /// rest keep it where it lay and no hold lets it sag out of shape.
    /// </summary>
    public class RigidFitTests
    {
        private static Quat Turn(Vec3 axis, float degrees) => Quat.AxisAngle(axis, degrees * MathF.PI / 180f);

        private static float FitError(Vec3[] rest, Vec3[] moved, int[] all, Quat start)
        {
            Quat turn = start;
            Assert.IsTrue(RigidFit.Fit(moved, rest, all, rest.Length, ref turn, out Vec3 c, out Vec3 c0, 40));
            float worst = 0f;
            for (int i = 0; i < rest.Length; i++) worst = MathF.Max(worst, (RigidFit.Place(rest[i], turn, c, c0) - moved[i]).Length);
            return worst;
        }

        [Test]
        public void FitFindsTheTurnAndShiftOfAFlatSheetAndABlob()
        {
            var shapes = new[] { ProceduralMeshes.Plane(0.2f, 0.1f, 8, 4, "flat"), ProceduralMeshes.Blob(0.03f, 2, 0.25f, 3, "blob") };
            var turns = new[] { Turn(new Vec3(0.3f, 1f, -0.2f), 35f), Turn(new Vec3(-1f, 0.2f, 0.5f), 150f), Turn(new Vec3(0f, 0f, 1f), 179f) };
            foreach (MeshData mesh in shapes)
            {
                Vec3[] rest = mesh.Positions;
                var all = new int[rest.Length];
                for (int i = 0; i < all.Length; i++) all[i] = i;
                foreach (Quat q in turns)
                {
                    var moved = new Vec3[rest.Length];
                    for (int i = 0; i < rest.Length; i++) moved[i] = q.Rotate(rest[i]) + new Vec3(0.05f, -0.3f, 0.12f);
                    // From no turn (the first fit) and from the last fit a little off (every later one).
                    Assert.Less(FitError(rest, moved, all, Quat.Identity), 1e-5f, mesh.Name + ": from no turn");
                    Assert.Less(FitError(rest, moved, all, (Turn(new Vec3(1f, 1f, 0f), 10f) * q).Normalized), 1e-5f, mesh.Name + ": from near the answer");
                }
            }
            Quat none = Quat.Identity;
            Assert.IsFalse(RigidFit.Fit(new[] { Vec3.Zero, Vec3.One }, new[] { Vec3.Zero, Vec3.One }, new[] { 0, 1 }, 2, ref none, out _, out _), "two particles give no turn");
        }

        private enum Hold { AtRest, None, FollowFit }

        /// <summary>
        /// A hollow body 4 cm across (a gall bladder) gripped at one side, the grip carried 4 cm sideways and 2 cm up in a
        /// second and held for a second. Returns how far its far half came and how far it is out of its rest shape (the
        /// root mean square distance from the best rigid fit of its rest shape).
        /// </summary>
        private static (float came, float outOfShape) Carry(Hold hold)
        {
            SoftBodyState s = XpbdTestUtil.SurfaceState(ProceduralMeshes.Sphere(0.02f, 10, 20, "gall bladder"), MaterialPresetData.Muscle());
            var settings = new SolverSettings { Substeps = 4, Iterations = 2, EnableTearing = false };
            const int SupportOwner = 900, GripOwner = 901;
            int n = s.ParticleCount;
            var all = new List<int>();
            var far = new List<int>();
            for (int i = 0; i < n; i++)
            {
                all.Add(i);
                if (s.RestPositions[i].x < 0f) far.Add(i);
                if (s.RestPositions[i].x > 0.0165f) s.AddAttachment(i, s.Positions[i], 0f, 1f, GripOwner);
                if (hold != Hold.None) s.AddAttachment(i, s.RestPositions[i], 0.05f, 1f, SupportOwner);
            }
            Vec3 farStart = Mean(s.Positions, far);
            Quat turn = Quat.Identity;
            var carry = new Vec3(0.04f, 0.02f, 0f);
            int steps = (int)(2f * XpbdTestUtil.Rate), moveSteps = (int)XpbdTestUtil.Rate;
            Vec3 last = Vec3.Zero;
            for (int k = 0; k < steps; k++)
            {
                float t = MathF.Min(1f, (k + 1f) / moveSteps);
                Vec3 now = carry * (t * t * (3f - 2f * t));
                Vec3 d = now - last;
                last = now;
                s.MoveAttachments(GripOwner, p => p + d);
                if (hold == Hold.FollowFit && RigidFit.Fit(s.Positions, s.RestPositions, all, n, ref turn, out Vec3 c, out Vec3 c0))
                {
                    var items = s.Attachments.Items;
                    for (int a = 0; a < s.Attachments.Count; a++)
                        if (items[a].Owner == SupportOwner) items[a].Target = RigidFit.Place(s.RestPositions[items[a].Particle], turn, c, c0);
                }
                new XPBDSolverCore().Step(s, settings, XpbdTestUtil.Dt);
            }
            XpbdTestUtil.AssertFinite(s, hold.ToString());
            Quat fit = Quat.Identity;
            Assert.IsTrue(RigidFit.Fit(s.Positions, s.RestPositions, all, n, ref fit, out Vec3 cf, out Vec3 cf0, 40));
            double sq = 0;
            for (int i = 0; i < n; i++) sq += (RigidFit.Place(s.RestPositions[i], fit, cf, cf0) - s.Positions[i]).LengthSq;
            float came = Vec3.Dot(Mean(s.Positions, far) - farStart, carry.Normalized);
            return (came, (float)Math.Sqrt(sq / n));
        }

        private static Vec3 Mean(Vec3[] p, List<int> idx)
        {
            Vec3 sum = Vec3.Zero;
            foreach (int i in idx) sum += p[i];
            return sum / idx.Count;
        }

        [Test]
        public void HeldPlacesThatFollowTheFitCarryAHollowBodyWhole()
        {
            var atRest = Carry(Hold.AtRest);
            var none = Carry(Hold.None);
            var follow = Carry(Hold.FollowFit);
            TestContext.WriteLine($"carried 44.7 mm: at rest came {atRest.came * 1000f:F1} mm, out of shape {atRest.outOfShape * 1000f:F2} mm; no hold {none.came * 1000f:F1} / {none.outOfShape * 1000f:F2}; follow {follow.came * 1000f:F1} / {follow.outOfShape * 1000f:F2}");
            Assert.Greater(follow.came, 0.035f, "the far side comes with the grip");
            Assert.Less(follow.outOfShape, 0.002f, "and the body keeps its shape");
            Assert.Less(atRest.came, follow.came * 0.5f, "held at rest it stays where it lay");
            Assert.Greater(atRest.outOfShape, follow.outOfShape * 2f, "and is pulled out of shape");
            Assert.Greater(none.outOfShape, follow.outOfShape * 2f, "with no hold it sags out of shape");
        }
    }
}
