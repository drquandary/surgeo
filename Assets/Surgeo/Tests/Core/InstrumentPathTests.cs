using System;
using System.Collections.Generic;
using NUnit.Framework;
using Surgeo.Core;
using Surgeo.Core.Geometry;
using Surgeo.Core.Processing;
using Surgeo.Core.Tissue;

namespace Surgeo.Tests
{
    /// <summary>
    /// The way a laparoscopic instrument goes inside the abdomen (InstrumentPath) and the cavity the clearance knows
    /// (GapFill.FloodFrom): a wall 2 cm thick under the pivot and a round organ 8 cm across in the cavity.
    /// </summary>
    public class InstrumentPathTests
    {
        static readonly Vec3 Pivot = Vec3.Zero;
        static readonly Vec3 Organ = new Vec3(0f, 0f, 0.12f);
        const float OrganRadius = 0.04f, Wall = 0.02f;

        /// <summary>Distance to the nearest tissue: the wall (z below 2 cm) or the organ; 0 or less inside them.</summary>
        static float Clearance(Vec3 p) => Math.Min(p.z - Wall, (p - Organ).Length - OrganRadius);

        /// <summary>The least clearance of the shaft (from where it leaves the wall to the tip) along a chain of tip points.</summary>
        static float WorstAlong(Vec3 from, List<Vec3> waypoints, float spare)
        {
            float worst = float.MaxValue;
            Vec3 a = from;
            foreach (Vec3 b in waypoints)
            {
                int n = Math.Max(1, (int)Math.Ceiling((b - a).Length / 0.001f));
                for (int i = 0; i <= n; i++)
                {
                    Vec3 tip = Vec3.Lerp(a, b, (float)i / n);
                    Vec3 dir = (tip - Pivot).Normalized;
                    float length = (tip - Pivot).Length;
                    for (float t = 0.025f; t <= length - spare; t += 0.001f) worst = Math.Min(worst, Clearance(Pivot + dir * t));
                }
                a = b;
            }
            return worst;
        }

        [Test]
        public void AMoveAcrossAnOrganGoesRoundIt()
        {
            var s = new InstrumentPathSettings();
            var path = new List<Vec3>();
            // Clear: in front of the organ.
            Vec3 a = new Vec3(-0.03f, 0f, 0.05f), b = new Vec3(0.03f, 0f, 0.055f);
            Assert.AreEqual(InstrumentPathKind.Straight, InstrumentPath.Plan(Pivot, a, b, Clearance, s, path));
            Assert.AreEqual(1, path.Count);
            Assert.Greater(WorstAlong(a, path, 0f), 0f);

            // Across the organ: from its left side to its right side (the straight move puts the shaft through it).
            a = new Vec3(-0.07f, 0f, 0.12f);
            b = new Vec3(0.07f, 0.01f, 0.12f);
            Assert.Less(WorstAlong(a, new List<Vec3> { b }, 0f), -0.01f, "the straight move goes through the organ");
            Assert.IsFalse(InstrumentPath.SegmentClear(Pivot, a, b, Clearance, s, out _));
            Assert.AreEqual(InstrumentPathKind.Around, InstrumentPath.Plan(Pivot, a, b, Clearance, s, path));
            Assert.Greater(path.Count, 3);
            Assert.AreEqual(0f, (path[path.Count - 1] - b).Length, 1e-6f, "it ends at the goal");
            // The tips near the start and the goal touch nothing here, so the whole shaft is checked to the tip.
            Assert.Greater(WorstAlong(a, path, 0f), 0f, "no point of the shaft in tissue on the way");
            float least = float.MaxValue;
            foreach (Vec3 p in path) least = Math.Min(least, (p - Pivot).Length);
            Assert.GreaterOrEqual(least, s.MinDepth - 1e-5f, "drawn back no further than the least depth");
            Assert.Less(least, 0.08f, "drawn back in front of the organ");
        }

        [Test]
        public void AGoalBehindAnOrganIsBlockedAndAShaftInTheWallIsNotClear()
        {
            var s = new InstrumentPathSettings();
            var path = new List<Vec3>();
            // Straight behind the organ: the goal's own shaft goes through it.
            Assert.AreEqual(InstrumentPathKind.Blocked, InstrumentPath.Plan(Pivot, new Vec3(-0.05f, 0f, 0.06f), new Vec3(0f, 0.005f, 0.2f), Clearance, s, path));
            Assert.AreEqual(1, path.Count);
            // The first 2 cm of the shaft are in the wall (not counted); a shaft along the wall, in it, is not clear.
            Assert.IsTrue(InstrumentPath.PoseClear(Pivot, new Vec3(0f, 0f, 0.05f), Clearance, s, 0f, out _));
            Assert.IsFalse(InstrumentPath.PoseClear(Pivot, new Vec3(0.12f, 0f, 0.012f), Clearance, s, 0f, out Vec3 at));
            Assert.Less(at.z, Wall, "blocked in the wall");
            // The jaws on the organ: the goal on its surface is clear with the tip's spare, not without it.
            Vec3 onOrgan = Organ - new Vec3(0f, 0f, OrganRadius - 0.004f);
            Assert.IsTrue(InstrumentPath.PoseClear(Pivot, onOrgan, Clearance, s, s.TipSpare, out _));
            Assert.IsFalse(InstrumentPath.PoseClear(Pivot, onOrgan, Clearance, s, 0f, out _));
        }

        [Test]
        public void FloodFromFindsTheCavityAndItsLeaks()
        {
            int n = 24;
            var wall = new bool[n * n * n];
            // A shell of radius 8 voxels round the middle.
            for (int x = 0; x < n; x++)
                for (int y = 0; y < n; y++)
                    for (int z = 0; z < n; z++)
                    {
                        float r = (float)Math.Sqrt((x - 12) * (x - 12) + (y - 12) * (y - 12) + (z - 12) * (z - 12));
                        if (Math.Abs(r - 8f) < 0.9f) wall[GapFill.Index(x, y, z, n, n)] = true;
                    }
            bool[] inside = GapFill.FloodFrom(wall, n, n, n, GapFill.Index(12, 12, 12, n, n), out bool edge, out int count);
            Assert.IsFalse(edge, "the closed shell holds the cavity");
            Assert.Greater(count, 1300, "about the ball of radius 7.1 voxels (1,500 voxels)");
            Assert.Less(count, 2400, "no more than the ball of radius 8.3");
            Assert.IsTrue(inside[GapFill.Index(12, 12, 16, n, n)]);
            Assert.IsFalse(inside[GapFill.Index(1, 1, 1, n, n)]);
            GapFill.FloodFrom(wall, n, n, n, GapFill.Index(1, 1, 1, n, n), out edge, out _);
            Assert.IsTrue(edge, "from outside it reaches the edge");
            Assert.IsNull(GapFill.FloodFrom(wall, n, n, n, GapFill.Index(12, 12, 20, n, n), out _, out _), "a seed in the wall");
            // A hole in the shell: the cavity leaks out.
            for (int z = 18; z < n; z++) wall[GapFill.Index(12, 12, z, n, n)] = false;
            GapFill.FloodFrom(wall, n, n, n, GapFill.Index(12, 12, 12, n, n), out edge, out _);
            Assert.IsTrue(edge, "through the hole to the edge");
        }

        /// <summary>A box lining 20 cm across, open at the back (+z), faces into the box; flip: faced out.</summary>
        static (Vec3[] pos, int[] tris) OpenBox(bool flip)
        {
            var pos = new List<Vec3>();
            var tris = new List<int>();
            void Quad(Vec3 p0, Vec3 u, Vec3 v)
            {
                int b = pos.Count;
                pos.Add(p0); pos.Add(p0 + u); pos.Add(p0 + v); pos.Add(p0 + u + v);
                if (!flip) tris.AddRange(new[] { b, b + 1, b + 2, b + 1, b + 3, b + 2 });
                else tris.AddRange(new[] { b, b + 2, b + 1, b + 1, b + 2, b + 3 });
            }
            Quad(new Vec3(-0.1f, -0.1f, -0.1f), new Vec3(0.2f, 0f, 0f), new Vec3(0f, 0.2f, 0f));   // front, normal +z
            Quad(new Vec3(-0.1f, -0.1f, -0.1f), new Vec3(0f, 0.2f, 0f), new Vec3(0f, 0f, 0.2f));   // left, +x
            Quad(new Vec3(0.1f, -0.1f, -0.1f), new Vec3(0f, 0f, 0.2f), new Vec3(0f, 0.2f, 0f));    // right, -x
            Quad(new Vec3(-0.1f, -0.1f, -0.1f), new Vec3(0f, 0f, 0.2f), new Vec3(0.2f, 0f, 0f));   // bottom, +y
            Quad(new Vec3(-0.1f, 0.1f, -0.1f), new Vec3(0.2f, 0f, 0f), new Vec3(0f, 0f, 0.2f));    // top, -y
            return (pos.ToArray(), tris.ToArray());
        }

        static (Vec3[] pos, int[] tris) Moved(MeshData m, Vec3 by)
        {
            var p = new Vec3[m.Positions.Length];
            for (int i = 0; i < p.Length; i++) p[i] = m.Positions[i] + by;
            return (p, m.Triangles);
        }

        [Test]
        public void CavityGridTellsTheGasFromTheOrgansAndTheWall()
        {
            foreach (bool flip in new[] { false, true })
            {
                var g = new CavityGrid(new Vec3(-0.16f, -0.16f, -0.16f), 0.003f, 107, 107, 107);
                var box = OpenBox(flip);
                g.AddLining(box.pos, box.tris);
                // Two organs lying against each other at the back, and an open one (a hole in it).
                var a = Moved(ProceduralMeshes.IcoSphere(0.03f, 3), new Vec3(-0.025f, 0f, 0.05f));
                var b = Moved(ProceduralMeshes.IcoSphere(0.03f, 3), new Vec3(0.03f, 0f, 0.05f));
                var open = Moved(ProceduralMeshes.SphereWithHole(0.02f, 40f), new Vec3(0f, 0.06f, 0f));
                g.AddOrgan(a.pos, a.tris);
                g.AddOrgan(b.pos, b.tris);
                g.AddOrgan(open.pos, open.tris);
                g.Finish();
                Assert.AreEqual(CavityGrid.Unknown, g.Where(Vec3.Zero), "not known before the lining's side");
                Vec3 lens = new Vec3(0f, 0f, -0.06f);
                Assert.IsTrue(g.Orient(lens), flip ? "faced out" : "faced in");
                Assert.AreEqual(CavityGrid.Gas, g.Where(lens));
                Assert.AreEqual(CavityGrid.Gas, g.Where(new Vec3(0.06f, -0.06f, -0.02f)), "in the cavity");
                Assert.AreEqual(CavityGrid.Tissue, g.Where(new Vec3(-0.025f, 0f, 0.05f)), "inside an organ");
                // Inside organ a, nearer organ b's surface than its own: still inside.
                Assert.AreEqual(CavityGrid.Tissue, g.Where(new Vec3(-0.005f, 0f, 0.05f)), "inside an organ next to another");
                Assert.AreEqual(CavityGrid.Tissue, g.Where(new Vec3(0f, 0f, -0.13f)), "in front of the lining: the wall, the outside");
                Assert.AreEqual(CavityGrid.Tissue, g.Where(new Vec3(-0.13f, 0.02f, 0f)), "beside it");
                Assert.AreEqual(CavityGrid.OnSurface, g.Where(new Vec3(-0.025f, 0f, 0.0205f)), "on an organ's surface");
                Assert.AreEqual(2, g.ClosedOrgans, "the open organ has no inside");
                Assert.AreEqual(1, g.OrganAt(new Vec3(-0.025f, 0f, 0.05f)), "inside the first organ");
                Assert.AreEqual(2, g.OrganAt(new Vec3(0.035f, 0f, 0.05f)), "inside the second");
                Assert.AreEqual(0, g.OrganAt(lens));
                Assert.AreEqual(3, g.Organs);
                // The lining's side alone (what lies behind it moves with it when it gives way): the wall in front of the
                // box, a point 5 mm behind its front face, is behind; the cavity and an organ's inside are not.
                Assert.IsTrue(g.BehindLining(new Vec3(0f, 0f, -0.13f)), "the wall");
                Assert.IsTrue(g.BehindLining(new Vec3(0.02f, -0.03f, -0.105f)), "5 mm behind the front face");
                Assert.IsFalse(g.BehindLining(new Vec3(0.02f, -0.03f, -0.095f)), "5 mm in front of it, in the cavity");
                Assert.IsFalse(g.BehindLining(new Vec3(-0.025f, 0f, 0.05f)), "an organ's inside is in front of the lining");
                Assert.AreEqual(0.03f, g.LiningDistance(new Vec3(0.02f, -0.03f, -0.13f)), 0.003f, "3 cm in front of the front face");
                // The gas: the box less the organs (and what lies behind its open back, as behind the organs in the
                // abdomen); none in front of it or beside it.
                int inBox = 0, inFront = 0;
                for (int i = 0; i < g.Surface.Length; i++)
                {
                    if (g.WhereIndex(i) != CavityGrid.Gas) continue;
                    Vec3 c = g.Centre(i);
                    if (Math.Abs(c.x) < 0.097f && Math.Abs(c.y) < 0.097f && c.z > -0.097f && c.z < 0.097f) inBox++;
                    else if (c.z < -0.103f || (Math.Abs(c.x) > 0.103f && c.z < 0.097f) || (Math.Abs(c.y) > 0.103f && c.z < 0.097f)) inFront++;
                }
                float litres = inBox * 0.003f * 0.003f * 0.003f * 1000f;
                Assert.Greater(litres, 7.0f, "the 7.5 litres inside the box less the organs (0.25 l)");
                Assert.Less(litres, 7.5f);
                Assert.AreEqual(0, inFront, "no gas in front of the lining or beside it");
            }
        }

        [Test]
        public void ABlockedGoalMovesToTheNearestClearOne()
        {
            var s = new InstrumentPathSettings();
            // On the organ's far side, just past its rim seen from the pivot: its own shaft grazes the organ.
            Vec3 goal = new Vec3(0.042f, 0f, 0.13f);
            Assert.IsFalse(InstrumentPath.PoseClear(Pivot, goal, Clearance, s, s.TipSpare, out _));
            Assert.IsTrue(InstrumentPath.ClearGoal(Pivot, goal, Clearance, s, s.MaxGoalShift, out Vec3 found));
            Assert.IsTrue(InstrumentPath.PoseClear(Pivot, found, Clearance, s, s.TipSpare, out _));
            Assert.LessOrEqual((found - goal).Length, s.MaxGoalShift + 1e-5f);
            Assert.Greater(Clearance(found), 0f, "not in the organ");
            // Straight behind the organ's middle: nothing within reach is clear.
            Assert.IsFalse(InstrumentPath.ClearGoal(Pivot, new Vec3(0f, 0.005f, 0.2f), Clearance, s, s.MaxGoalShift, out _));
        }
    }
}
