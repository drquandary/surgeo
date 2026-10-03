using System;
using System.Collections.Generic;
using NUnit.Framework;
using Surgeo.Core;
using Surgeo.Core.Tissue;

namespace Surgeo.Tests
{
    /// <summary>
    /// BloodFilm (the blood drawn on cut tissue): sources bleed and then ooze, blood runs downhill and collects at the
    /// lowest points, a film stays on slopes, wet blood spreads on the flat, a low point on the open boundary drips, and
    /// blood is only made by sources and only lost by drips.
    /// </summary>
    public class BloodFilmTests
    {
        private static readonly Vec3 Up = new Vec3(0f, 1f, 0f);

        /// <summary>A grid of nx by nz particles (spacing s) on a plane tilted by slope along x (height falls with x).</summary>
        private static Vec3[] Grid(int nx, int nz, float s, float slope, List<int> tris)
        {
            var p = new Vec3[nx * nz];
            for (int x = 0; x < nx; x++)
                for (int z = 0; z < nz; z++)
                    p[x * nz + z] = new Vec3(x * s, -slope * x * s, z * s);
            for (int x = 0; x + 1 < nx; x++)
                for (int z = 0; z + 1 < nz; z++)
                {
                    int a = x * nz + z, b = (x + 1) * nz + z, c = (x + 1) * nz + z + 1, d = x * nz + z + 1;
                    tris.AddRange(new[] { a, b, c, a, c, d });
                }
            return p;
        }

        private static void Run(BloodFilm film, Vec3[] p, float seconds)
        {
            for (float t = 0f; t < seconds; t += 1f / 60f) film.Step(1f / 60f, p, Up);
        }

        [Test]
        public void BloodRunsDownhillAndPoolsAtTheBottom()
        {
            var tris = new List<int>();
            Vec3[] p = Grid(20, 3, 0.002f, 1f, tris); // 45 degree slope, 38 mm long
            var film = new BloodFilm { DripLimit = 10f };
            film.SetTopology(p.Length, tris);
            for (int z = 0; z < 3; z++) film.SetSource(0 * 3 + z, 0.5f); // the top row bleeds
            Run(film, p, 8f);
            float Row(int x, bool max) { float v = max ? 0f : 0f; for (int z = 0; z < 3; z++) v = max ? Math.Max(v, film.Amount[x * 3 + z]) : v + film.Amount[x * 3 + z]; return v; }
            double total = film.Total();
            float middle = Row(10, true), bottom = Row(19, false);
            TestContext.WriteLine("middle row most " + middle.ToString("0.000") + ", bottom row " + bottom.ToString("0.000") + ", total " + total.ToString("0.000"));
            Assert.Greater(bottom, 0.4 * total, "the bottom row holds the largest share (the rest is the film on the way down)");
            for (int x = 1; x < 19; x++) Assert.Less(Row(x, false), bottom, "no row on the slope holds as much as the bottom");
            Assert.Greater(middle, 0.03f, "a film stays on the slope on the way down");
            Assert.Less(middle, 0.5f, "the slope holds no pool");
            Assert.AreEqual(film.Bled - film.Dripped, film.Total(), 1e-3, "blood is only made by sources and only lost by drips");
        }

        [Test]
        public void FlatPoolSpreadsButDoesNotRun()
        {
            var tris = new List<int>();
            Vec3[] p = Grid(15, 15, 0.002f, 0f, tris);
            var film = new BloodFilm();
            film.SetTopology(p.Length, tris);
            int centre = 7 * 15 + 7;
            film.Add(centre, 1.5f);
            double before = film.Total();
            Run(film, p, 5f);
            int wet = 0;
            for (int i = 0; i < p.Length; i++) if (film.Amount[i] > 0.05f) wet++;
            TestContext.WriteLine("wet particles " + wet + ", centre " + film.Amount[centre].ToString("0.000") + ", corner " + film.Amount[0].ToString("0.0000"));
            Assert.Greater(wet, 4, "the pool widens");
            Assert.Less(film.Amount[0], 0.01f, "it does not run across the flat to the corner");
            Assert.AreEqual(before, film.Total(), 1e-4, "spreading only moves blood");
        }

        [Test]
        public void LowPointOnTheOpenEdgeDrips()
        {
            var tris = new List<int>();
            Vec3[] p = Grid(10, 2, 0.002f, 2f, tris); // steep strip; its lowest row is an open edge
            var film = new BloodFilm();
            film.SetTopology(p.Length, tris);
            film.SetSource(0, 2f);
            film.SetSource(1, 2f);
            Run(film, p, 10f);
            float bottom = Math.Max(film.Amount[9 * 2], film.Amount[9 * 2 + 1]);
            TestContext.WriteLine("bottom " + bottom.ToString("0.000") + ", dripped " + film.Dripped.ToString("0.000") + ", bled " + film.Bled.ToString("0.000"));
            Assert.LessOrEqual(bottom, film.DripLimit + 1e-4f);
            Assert.Greater(film.Dripped, 0.5, "the rest dripped off");
            Assert.AreEqual(film.Bled - film.Dripped, film.Total(), 1e-3);
        }

        [Test]
        public void DripsAreRecordedWhereTheBloodLeaves()
        {
            var tris = new List<int>();
            Vec3[] p = Grid(10, 2, 0.002f, 2f, tris);
            var film = new BloodFilm { RecordDrips = true };
            film.SetTopology(p.Length, tris);
            film.SetSource(0, 2f);
            film.SetSource(1, 2f);
            double recorded = 0;
            var where = new HashSet<int>();
            for (float t = 0f; t < 10f; t += 1f / 60f)
            {
                film.Step(1f / 60f, p, Up);
                foreach (var (particle, amount) in film.Drips) { recorded += amount; where.Add(particle); Assert.Greater(amount, 0f); }
            }
            TestContext.WriteLine("dripped " + film.Dripped.ToString("0.000") + ", recorded " + recorded.ToString("0.000") + " at particles " + string.Join(",", where));
            Assert.Greater(film.Dripped, 0.5);
            Assert.AreEqual(film.Dripped, recorded, 1e-4, "every drip is recorded with its amount");
            foreach (int i in where) Assert.GreaterOrEqual(i, 9 * 2, "only the lowest row drips");
            film.RecordDrips = false;
            film.Step(1f / 60f, p, Up);
            Assert.AreEqual(0, film.Drips.Count, "nothing recorded when off");
        }

        [Test]
        public void TakeSoaksBloodUpAndKeepsTheBooks()
        {
            var tris = new List<int>();
            Vec3[] p = Grid(4, 4, 0.002f, 0f, tris);
            var film = new BloodFilm();
            film.SetTopology(p.Length, tris);
            film.Add(5, 1f);
            Assert.AreEqual(0.4f, film.Take(5, 0.4f), 1e-6f);
            Assert.AreEqual(0.6f, film.Take(5, 5f), 1e-6f, "no more than there is");
            Assert.AreEqual(0f, film.Take(5, 1f), 1e-6f);
            Assert.AreEqual(0f, film.Take(99, 1f), 1e-6f, "no such particle");
            film.SetSource(0, 1f);
            Run(film, p, 2f);
            film.Take(0, 0.3f);
            Assert.AreEqual(1.0 + 0.3, film.Taken, 1e-5);
            Assert.AreEqual(film.Bled + 1.0 - film.Dripped - film.Taken, film.Total(), 1e-4, "made (and added) minus dripped minus taken");
        }

        [Test]
        public void NormalAtFollowsTheWindingAndTheSlope()
        {
            var tris = new List<int>();
            Vec3[] p = Grid(4, 4, 0.002f, 1f, tris); // 45 degrees, falling along x
            var film = new BloodFilm();
            film.SetTopology(p.Length, tris);
            Vec3 n = film.NormalAt(5, p);
            // Perpendicular to the slope; which side follows the triangles' winding (this grid's faces down).
            Vec3 expected = new Vec3(-1f, -1f, 0f).Normalized;
            TestContext.WriteLine("normal " + n);
            Assert.AreEqual(1f, n.Length, 1e-4f);
            Assert.AreEqual(0f, Vec3.Distance(n, expected), 1e-3f);
            Assert.AreEqual(0f, film.NormalAt(999, p).Length, 1e-6f, "no such particle");
        }

        [Test]
        public void StainsGatherWhatLandsAndGrowWithIt()
        {
            var f = new BloodStainField { FilmArea = 4e-5f, ClothArea = 1e-4f, JoinDistance = 0.004f, WickTime = 10f };
            var up = new Vec3(0f, 1f, 0f);
            int a = f.Land(new Vec3(0f, 0f, 0f), up, 1, BloodStainField.Kind.Film, 1f);
            float r1 = f.Stains[a].Radius;
            Assert.AreEqual(MathF.Sqrt(4e-5f / MathF.PI), r1, 1e-5f, "area = amount x area per unit");
            int b = f.Land(new Vec3(0.004f, 0f, 0f), up, 1, BloodStainField.Kind.Film, 3f);
            Assert.AreEqual(a, b, "a landing near the edge joins the stain");
            Assert.AreEqual(2f * r1, f.Stains[a].Radius, 1e-5f, "four times the blood, twice the radius");
            Assert.AreEqual(0.003f, f.Stains[a].Centre.x, 1e-6f, "the centre moves towards the landing by amount");
            int c = f.Land(new Vec3(0.004f, 0f, 0f), up, 2, BloodStainField.Kind.Film, 1f);
            Assert.AreNotEqual(a, c, "another surface: its own stain");
            int d = f.Land(new Vec3(0.05f, 0f, 0f), up, 1, BloodStainField.Kind.Film, 1f);
            Assert.AreNotEqual(a, d, "far away: a new stain");
            int e = f.Land(new Vec3(0f, 0f, 0f), up, 1, BloodStainField.Kind.Cloth, 1f);
            Assert.AreNotEqual(a, e, "cloth and film stains stay apart");
            float wet = f.Stains[e].Radius;
            int version = f.Version;
            f.Step(30f);
            Assert.Greater(f.Stains[e].Radius, wet * 1.3f, "cloth wicks out (to twice the area)");
            Assert.AreEqual(MathF.Sqrt(1e-4f * (1f - 0.5f * MathF.Exp(-3f)) / MathF.PI), f.Stains[e].Radius, 1e-5f);
            Assert.AreEqual(2f * r1, f.Stains[a].Radius, 1e-5f, "a film does not wick");
            Assert.Less(f.Stains[a].Wetness(60f), 0.65f, "drying");
            Assert.AreEqual(version, f.Version, "ageing alone does not change the version");
            Assert.AreEqual(f.Landed, f.Total(), 1e-6, "stains only gather blood");
        }

        [Test]
        public void StainsPastTheLimitJoinTheNearestOrReplaceTheSmallest()
        {
            var f = new BloodStainField { MaxStains = 3, JoinDistance = 0.001f };
            var up = new Vec3(0f, 1f, 0f);
            f.Land(new Vec3(0f, 0f, 0f), up, 1, BloodStainField.Kind.Film, 1f);
            f.Land(new Vec3(0.1f, 0f, 0f), up, 1, BloodStainField.Kind.Film, 2f);
            f.Land(new Vec3(0.2f, 0f, 0f), up, 2, BloodStainField.Kind.Film, 0.5f);
            int i = f.Land(new Vec3(0.09f, 0f, 0f), up, 1, BloodStainField.Kind.Film, 1f);
            Assert.AreEqual(3, f.Count);
            Assert.AreEqual(3f, f.Stains[i].Amount, 1e-6f, "full: joins the nearest stain of its surface");
            int j = f.Land(new Vec3(0.3f, 0f, 0f), up, 3, BloodStainField.Kind.Film, 1f);
            Assert.AreEqual(3, f.Count);
            Assert.AreEqual(2, j, "a new surface replaces the smallest stain");
            Assert.AreEqual(0.5, f.Lost, 1e-6);
            Assert.AreEqual(f.Landed - f.Lost, f.Total(), 1e-6);
        }

        [Test]
        public void SourceBleedsThenOozes()
        {
            var tris = new List<int>();
            Vec3[] p = Grid(2, 2, 0.002f, 0f, tris);
            var film = new BloodFilm { SpreadRate = 0f, MaxAmount = 1000f, DripLimit = 1000f, FadeTime = 5f, Ooze = 0.2f };
            film.SetTopology(p.Length, tris);
            film.SetSource(0, 1f);
            Run(film, p, 1f);
            double first = film.Total();
            Run(film, p, 29f);
            double before = film.Total();
            Run(film, p, 1f);
            double late = film.Total() - before;
            TestContext.WriteLine("first second " + first.ToString("0.000") + ", a second after 30 s " + late.ToString("0.000"));
            Assert.Greater(first, 0.85, "a fresh cut bleeds at almost the full rate");
            Assert.AreEqual(0.2, late, 0.02, "later it oozes at Ooze of the rate");
        }

        [Test]
        public void TopologyChangeKeepsTheBlood()
        {
            var tris = new List<int>();
            Vec3[] p = Grid(4, 4, 0.002f, 0f, tris);
            var film = new BloodFilm();
            film.SetTopology(p.Length, tris);
            film.Add(5, 0.7f);
            film.SetSource(6, 0.3f);
            // A cut adds particles at the end and changes the triangles: the amounts and sources stay.
            var more = new Vec3[p.Length + 3];
            Array.Copy(p, more, p.Length);
            film.SetTopology(more.Length, tris);
            Assert.AreEqual(0.7f, film.Amount[5], 1e-6f);
            Assert.AreEqual(0.3f, film.Rate(6), 1e-6f);
            Assert.AreEqual(0f, film.Amount[p.Length + 1], 1e-6f, "new particles start dry");
        }

        [Test]
        public void TopologyFindsTheOpenEdgeQuickly()
        {
            var tris = new List<int>();
            Vec3[] p = Grid(5, 4, 0.002f, 0f, tris);
            var film = new BloodFilm();
            film.SetTopology(p.Length, tris);
            for (int x = 0; x < 5; x++)
                for (int z = 0; z < 4; z++)
                {
                    bool edge = x == 0 || x == 4 || z == 0 || z == 3;
                    Assert.AreEqual(edge, film.IsBoundary(x * 4 + z), "particle " + x + "," + z);
                    Assert.IsTrue(film.IsSurface(x * 4 + z));
                }

            // 80 000 triangles (a large wall): the build is linear, a few milliseconds.
            var big = new List<int>();
            Vec3[] q = Grid(201, 201, 0.001f, 0f, big);
            var film2 = new BloodFilm();
            film2.SetTopology(q.Length, big); // warm up
            var clock = System.Diagnostics.Stopwatch.StartNew();
            film2.SetTopology(q.Length, big);
            double ms = clock.Elapsed.TotalMilliseconds;
            clock.Restart();
            film2.SetSource(100 * 201 + 100, 1f);
            film2.Step(1f / 60f, q, Up);
            double stepMs = clock.Elapsed.TotalMilliseconds;
            TestContext.WriteLine("topology of " + big.Count / 3 + " triangles " + ms.ToString("0.0") + " ms, one step of " + q.Length + " particles " + stepMs.ToString("0.00") + " ms");
            Assert.Less(ms, 60.0, "linear topology build");
        }

        [Test]
        public void FlowGoesMostlyDownTheSteepestWay()
        {
            // A point with two lower neighbours, slopes 0.707 and 0.447, and a third at its own height (flat).
            var p = new[] { new Vec3(0f, 0f, 0f), new Vec3(0.002f, -0.002f, 0f), new Vec3(0f, -0.001f, 0.002f), new Vec3(-0.002f, 0f, 0f) };
            var tris = new List<int> { 0, 1, 3, 0, 3, 2 };
            double Ratio(float power)
            {
                var film = new BloodFilm { FlowPower = power, SpreadRate = 0f, DripLimit = 100f };
                film.SetTopology(p.Length, tris);
                film.Add(0, 1f);
                film.Step(1f / 60f, p, Up);
                Assert.AreEqual(0f, film.Amount[3], 1e-7f, "nothing runs to the flat neighbour");
                return film.Amount[1] / film.Amount[2];
            }
            double r1 = Ratio(1f), r3 = Ratio(3f);
            TestContext.WriteLine("steep / gentle share: power 1 " + r1.ToString("0.00") + ", power 3 " + r3.ToString("0.00"));
            Assert.AreEqual(0.7071 / 0.4472, r1, 0.02, "power 1: in proportion to the slope");
            Assert.AreEqual(Math.Pow(0.7071 / 0.4472, 3), r3, 0.05, "power 3: the steepest way takes most");
        }

        [Test]
        public void PerParticleHoldKeepsMoreFilm()
        {
            var tris = new List<int>();
            Vec3[] p = Grid(10, 3, 0.002f, 1f, tris);
            var film = new BloodFilm { DripLimit = 100f, SpreadRate = 0f };
            film.SetTopology(p.Length, tris);
            for (int z = 0; z < 3; z++) { film.SetSource(z, 1f); film.SetHold(5 * 3 + z, 0.4f); }
            Run(film, p, 3f);
            float held = film.Amount[5 * 3 + 1], plain = film.Amount[4 * 3 + 1];
            TestContext.WriteLine("row 5 (hold 0.4) " + held.ToString("0.000") + ", row 4 (hold " + film.Hold + ") " + plain.ToString("0.000"));
            Assert.AreEqual(0.4f, film.HoldOf(5 * 3 + 1), 1e-6f);
            Assert.Greater(held, 0.35f, "the particle keeps its own hold");
            Assert.Less(plain, 0.35f);
            film.SetHold(5 * 3 + 1, -1f);
            Assert.AreEqual(film.Hold, film.HoldOf(5 * 3 + 1), 1e-6f, "negative goes back to Hold");
        }

        [Test]
        public void ClearStartsDry()
        {
            var tris = new List<int>();
            Vec3[] p = Grid(4, 4, 0.002f, 0.5f, tris);
            var film = new BloodFilm();
            film.SetTopology(p.Length, tris);
            film.SetSource(0, 1f);
            Run(film, p, 1f);
            Assert.Greater(film.Max(), 0f);
            film.Clear();
            film.SetTopology(p.Length, tris);
            Run(film, p, 1f);
            Assert.AreEqual(0.0, film.Total(), 1e-9, "no blood and no sources after Clear");
            Assert.AreEqual(0.0, film.Bled, 1e-9);
            Assert.AreEqual(0f, film.Rate(0), 1e-9f);
        }
    }
}
