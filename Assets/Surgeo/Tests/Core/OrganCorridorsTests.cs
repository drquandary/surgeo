using NUnit.Framework;
using Surgeo.Core;
using Surgeo.Core.Tissue;

namespace Surgeo.Tests
{
    /// <summary>The ways from the ports kept clear of the organs the tilt moves (OrganCorridors).</summary>
    public class OrganCorridorsTests
    {
        static OrganCorridors Way() => new OrganCorridors { Radius = 0.015f, Spread = 4, Ways = { (new Vec3(0f, 0f, 0f), new Vec3(0f, 0f, 0.1f)) } };

        [Test]
        public void APointNearTheWayMovesOutSquareToIt()
        {
            Vec3 n = Way().Need(new Vec3(0.005f, 0f, 0.05f));
            Assert.AreEqual(0.010f, n.x, 1e-5f, "out to the radius");
            Assert.AreEqual(0f, n.z, 1e-6f, "square to the way");
            Assert.AreEqual(0f, Way().Need(new Vec3(0.02f, 0f, 0.05f)).Length, 1e-6f, "clear: no move");
        }

        [Test]
        public void TheMoveSpreadsOverTheMesh()
        {
            // A strip of triangles across the way at z = 5 cm: its vertices on the way move out, their neighbours with them.
            int n = 8;
            var v = new Vec3[2 * n];
            for (int i = 0; i < n; i++) { v[i] = new Vec3(0.004f + 0.006f * i, 0f, 0.05f); v[n + i] = new Vec3(0.004f + 0.006f * i, 0.006f, 0.05f); }
            var tris = new System.Collections.Generic.List<int>();
            for (int i = 0; i + 1 < n; i++) { tris.Add(i); tris.Add(i + 1); tris.Add(n + i); tris.Add(i + 1); tris.Add(n + i + 1); tris.Add(n + i); }
            Vec3 farBefore = v[3];
            int moved = Way().Clear(v, tris.ToArray(), out float most);
            Assert.Greater(moved, 4);
            Assert.Greater(v[3].x, farBefore.x, "a vertex beyond the radius moves with its neighbours");
            for (int i = 0; i < 2 * n; i++)
            {
                float d = new Vec3(v[i].x, v[i].y, 0f).Length;
                Assert.GreaterOrEqual(d, 0.015f - 1e-4f, "vertex " + i + " out of the way");
            }
        }
            [Test]
        public void ATubeAcrossTheWayIsPushedAsideNotOpenedRoundIt()
        {
            // Bowel across the way (along x, its middle 3 mm to +y of the way's line): moved to +y as a whole, so the way
            // runs beside it, not through its inside.
            int rings = 11, round = 12;
            var v = new Vec3[rings * round];
            for (int k = 0; k < rings; k++)
                for (int j = 0; j < round; j++)
                {
                    double ang = j * 2.0 * System.Math.PI / round;
                    v[k * round + j] = new Vec3(-0.03f + 0.006f * k, 0.003f + 0.008f * (float)System.Math.Cos(ang), 0.05f + 0.008f * (float)System.Math.Sin(ang));
                }
            var tris = new System.Collections.Generic.List<int>();
            for (int k = 0; k + 1 < rings; k++)
                for (int j = 0; j < round; j++)
                {
                    int a = k * round + j, b = k * round + (j + 1) % round, c = a + round, d = b + round;
                    tris.Add(a); tris.Add(b); tris.Add(c); tris.Add(b); tris.Add(d); tris.Add(c);
                }
            Way().Clear(v, tris.ToArray(), out _);
            for (int i = 0; i < v.Length; i++)
            {
                if (System.Math.Abs(v[i].x) >= 0.015f) continue;
                Assert.Greater(v[i].y, 0f, "vertex " + i + " on the far side of the way: the tube is opened round it");
                Assert.GreaterOrEqual(new Vec3(v[i].x, v[i].y, 0f).Length, 0.015f - 1e-4f, "vertex " + i + " out of the way");
            }
        }
    }
}
