using System;
using System.Collections.Generic;
using NUnit.Framework;
using Surgeo.Core;
using Surgeo.Core.Tissue;

namespace Surgeo.Tests
{
    /// <summary>
    /// The planning of an instrument's work from the anatomy (PivotPathPlanner: the tip's way over every pose the port
    /// allows; AccessPlanner: which port and where on the tissue): a wall 2 cm thick under the pivot and organs in the
    /// cavity. The clearance the planners see has the tool's radius taken off, as in the sim; the checks here are of
    /// the shaft's axis against the tissue itself, every mm of the tip's way.
    /// </summary>
    public class SurgicalPlannerTests
    {
        const float Wall = 0.02f, Radius = 0.0025f;
        static readonly Vec3 Pivot = Vec3.Zero;

        static float Ball(Vec3 p) => Math.Min(p.z - Wall, (p - new Vec3(0f, 0f, 0.12f)).Length - 0.04f);

        /// <summary>A curtain across the turn from the start to the goal, from 1 cm under the wall down to 16 cm, open only past its side (y over 5 mm).</summary>
        static float Curtain(Vec3 p)
        {
            float dx = Math.Abs(p.x) - 0.005f, dz = p.z - 0.16f, dy = p.y - 0.005f, dt = 0.03f - p.z;
            float inside = Math.Max(Math.Max(dx, dt), Math.Max(dz, dy));
            float slab = inside <= 0f ? inside : new Vec3(Math.Max(dx, 0f), Math.Max(dy, 0f), Math.Max(Math.Max(dz, dt), 0f)).Length;
            return Math.Min(p.z - Wall, slab);
        }

        static float Behind(Vec3 p) => Math.Min(p.z - Wall, (p - new Vec3(0.03f, 0f, 0.08f)).Length - 0.02f);

        /// <summary>The least distance of the shaft's axis (past the wall, to spare short of the tip) from tissue over the way.</summary>
        static float WorstAlong(Vec3 from, List<Vec3> way, Func<Vec3, float> tissue, float tipSpare)
        {
            float total = 0f; Vec3 a = from;
            foreach (Vec3 b in way) { total += (b - a).Length; a = b; }
            float worst = float.MaxValue, done = 0f; a = from;
            foreach (Vec3 b in way)
            {
                float len = (b - a).Length; int n = Math.Max(1, (int)(len / 0.001f));
                for (int i = 0; i <= n; i++)
                {
                    float along = done + len * i / n, spare = Math.Max(0f, tipSpare - Math.Min(along, total - along));
                    Vec3 tip = Vec3.Lerp(a, b, (float)i / n), d = tip - Pivot;
                    float length = d.Length, end = length - spare;
                    for (float t = 0f; t <= end; t += 0.001f)
                    {
                        Vec3 q = Pivot + d * (t / length);
                        if (q.z < Wall + 0.003f) continue; // in the wall
                        worst = Math.Min(worst, tissue(q));
                    }
                }
                done += len; a = b;
            }
            return worst;
        }

        [Test]
        public void GoesRoundAnOrganClearOfIt()
        {
            var planner = new PivotPathPlanner();
            var way = new List<Vec3>();
            Vec3 from = new Vec3(-0.07f, 0f, 0.13f), to = new Vec3(0.07f, 0f, 0.13f);
            InstrumentPathKind kind = planner.Plan(Pivot, from, to, p => Ball(p) - Radius, way);
            Assert.AreEqual(InstrumentPathKind.Around, kind);
            Assert.That((way[way.Count - 1] - to).Length, Is.LessThan(1e-5f));
            Assert.That(WorstAlong(from, way, Ball, planner.Settings.Path.TipSpare), Is.GreaterThan(0f));
        }

        [Test]
        public void FindsTheWayRoundTheSideWhereOneTurnIsBlocked()
        {
            var planner = new PivotPathPlanner();
            var way = new List<Vec3>();
            Vec3 from = new Vec3(-0.05f, -0.01f, 0.11f), to = new Vec3(0.05f, -0.01f, 0.11f);
            Func<Vec3, float> tool = p => Curtain(p) - Radius;
            // The turn along the great circle is blocked at every depth the old planner tries.
            Assert.AreEqual(InstrumentPathKind.Blocked, InstrumentPath.Plan(Pivot, from, to, tool, planner.Settings.Path, new List<Vec3>()));
            Assert.AreEqual(InstrumentPathKind.Around, planner.Plan(Pivot, from, to, tool, way));
            Assert.That(WorstAlong(from, way, Curtain, planner.Settings.Path.TipSpare), Is.GreaterThan(0f));
        }

        [Test]
        public void SpreadOverFramesGivesTheSameWay()
        {
            var planner = new PivotPathPlanner();
            var whole = new List<Vec3>(); var sliced = new List<Vec3>();
            Vec3 from = new Vec3(-0.05f, -0.01f, 0.11f), to = new Vec3(0.05f, -0.01f, 0.11f);
            Func<Vec3, float> tool = p => Curtain(p) - Radius;
            InstrumentPathKind kind = planner.Plan(Pivot, from, to, tool, whole);
            int frames = 0;
            if (!planner.Begin(Pivot, from, to, tool, sliced))
                while (!planner.Step(500)) { frames++; Assert.That(frames, Is.LessThan(1000)); }
            Assert.AreEqual(kind, planner.Kind);
            Assert.That(frames, Is.GreaterThan(1));
            Assert.AreEqual(whole.Count, sliced.Count);
            for (int i = 0; i < whole.Count; i++) Assert.That((whole[i] - sliced[i]).Length, Is.LessThan(1e-6f));
        }

        [Test]
        public void SaysBlockedWhenTheGoalsOwnLinePassesAnOrgan()
        {
            var planner = new PivotPathPlanner();
            Assert.AreEqual(InstrumentPathKind.Blocked, planner.Plan(Pivot, new Vec3(-0.05f, 0f, 0.1f), new Vec3(0.06f, 0f, 0.16f), p => Behind(p) - Radius, new List<Vec3>()));
        }

        static AccessPort[] Ports() => new[]
        {
            new AccessPort { Name = "A", Pivot = Vec3.Zero, Diameter = 0.005f, Wall = Wall },
            new AccessPort { Name = "B", Pivot = new Vec3(0.1f, 0f, 0f), Diameter = 0.005f, Wall = Wall },
            new AccessPort { Name = "C", Pivot = new Vec3(0.02f, 0.01f, 0f), Diameter = 0.005f, Wall = Wall },
        };

        [Test]
        public void RanksThePortWithTheClearLineFirst()
        {
            AccessPort[] ports = Ports();
            List<AccessOption> rank = AccessPlanner.Rank(ports, new AccessTask { Name = "t", Goal = new Vec3(0.06f, 0f, 0.16f) }, p => Behind(p) - Radius, new AccessSettings());
            Assert.IsTrue(rank[0].Clear);
            Assert.AreEqual("B", ports[rank[0].Port].Name);
            Assert.IsFalse(rank[rank.Count - 1].Clear);
            Assert.That(rank[rank.Count - 1].Blocked, Is.GreaterThan(0.01f));
        }

        [Test]
        public void AnInstrumentThatHoldsKeepsItsPort()
        {
            AccessPort[] ports = Ports();
            var tasks = new[]
            {
                new AccessTask { Name = "hold", Goal = new Vec3(0.06f, 0f, 0.16f), HoldsUntil = "cut" },
                new AccessTask { Name = "cut", Goal = new Vec3(0.07f, 0.01f, 0.15f) },
                new AccessTask { Name = "after", Goal = new Vec3(0.06f, 0f, 0.16f) },
            };
            AccessOption[] got = AccessPlanner.Assign(ports, tasks, p => Behind(p) - Radius, new AccessSettings(), out _);
            Assert.AreEqual("B", ports[got[0].Port].Name);
            Assert.AreNotEqual(got[0].Port, got[1].Port);
            // Freed once the cut is done: the best port again.
            Assert.AreEqual("B", ports[got[2].Port].Name);
        }

        [Test]
        public void ChoosesSitesThatReachEveryTaskClear()
        {
            var candidates = new List<AccessPort>();
            for (float x = -0.12f; x <= 0.121f; x += 0.03f)
                for (float y = -0.06f; y <= 0.061f; y += 0.03f)
                    candidates.Add(new AccessPort { Name = x + "," + y, Pivot = new Vec3(x, y, 0f), Diameter = 0.005f, Wall = Wall });
            var tasks = new[]
            {
                new AccessTask { Name = "hold", Goal = new Vec3(0.06f, 0f, 0.16f), HoldsUntil = "END" },
                new AccessTask { Name = "cut", Goal = new Vec3(0.065f, 0.005f, 0.155f) },
            };
            var a = new AccessSettings();
            int[] sites = AccessPlanner.ChooseSites(candidates, new AccessPort[0], tasks, 2, p => Behind(p) - Radius, a, out _);
            Assert.AreEqual(2, sites.Length);
            Assert.That((candidates[sites[0]].Pivot - candidates[sites[1]].Pivot).Length, Is.GreaterThanOrEqualTo(a.PortGap));
            var ports = new List<AccessPort> { candidates[sites[0]], candidates[sites[1]] };
            foreach (AccessOption o in AccessPlanner.Assign(ports, tasks, p => Behind(p) - Radius, a, out _)) Assert.IsTrue(o.Clear);
        }

        [Test]
        public void AShaftThatStaysInTheWallIsNotAWayIn()
        {
            // The goal lies just under the wall far to the side: the line to it never leaves the wall short of the jaws.
            var port = new AccessPort { Name = "A", Pivot = Vec3.Zero, Diameter = 0.005f, Wall = Wall };
            AccessOption o = AccessPlanner.From(port, 0, new AccessTask { Name = "t", Goal = new Vec3(0.2f, 0f, 0.024f) }, p => p.z - Wall - Radius, new AccessSettings());
            Assert.IsFalse(o.Clear);
        }
    }
}
