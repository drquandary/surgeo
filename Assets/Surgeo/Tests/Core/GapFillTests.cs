using System;
using NUnit.Framework;
using Surgeo.Core;
using Surgeo.Core.Geometry;
using Surgeo.Core.Processing;

namespace Surgeo.Tests
{
    /// <summary>
    /// GapFill (tissue between the organs): an exact distance transform, a closing that fills narrow gaps between parts
    /// and not wide ones, small pieces removed, and a closed surface around a filled set.
    /// </summary>
    public class GapFillTests
    {
        [Test]
        public void DistanceTransformIsExact()
        {
            int n = 21;
            var set = new bool[n * n * n];
            set[GapFill.Index(10, 10, 10, n, n)] = true;
            set[GapFill.Index(2, 3, 4, n, n)] = true;
            float[] d = GapFill.DistanceSquared(set, n, n, n);
            var rnd = new Random(3);
            for (int k = 0; k < 500; k++)
            {
                int x = rnd.Next(n), y = rnd.Next(n), z = rnd.Next(n);
                float a = (x - 10) * (x - 10) + (y - 10) * (y - 10) + (z - 10) * (z - 10);
                float b = (x - 2) * (x - 2) + (y - 3) * (y - 3) + (z - 4) * (z - 4);
                Assert.AreEqual(Math.Min(a, b), d[GapFill.Index(x, y, z, n, n)], 1e-3f, "at " + x + "," + y + "," + z);
            }
            float[] none = GapFill.DistanceSquared(new bool[8], 2, 2, 2);
            Assert.AreEqual(float.MaxValue, none[0], "nothing set: no distance");
        }

        /// <summary>Two slabs a gap apart: the closing fills a narrow gap and leaves a wide one open.</summary>
        [TestCase(4, true)]
        [TestCase(14, false)]
        public void ClosingFillsNarrowGapsOnly(int gap, bool filled)
        {
            int nx = 40, ny = 20, nz = 20;
            var set = new bool[nx * ny * nz];
            for (int x = 0; x < nx; x++)
                for (int y = 2; y < ny - 2; y++)
                    for (int z = 2; z < nz - 2; z++)
                    {
                        bool left = x >= 4 && x < 14, right = x >= 14 + gap && x < 24 + gap;
                        if (left || right) set[GapFill.Index(x, y, z, ny, nz)] = true;
                    }
            bool[] closed = GapFill.Closing(set, nx, ny, nz, 4f);
            int mid = 14 + gap / 2;
            Assert.AreEqual(filled, closed[GapFill.Index(mid, 10, 10, ny, nz)], "the middle of the gap");
            Assert.IsFalse(closed[GapFill.Index(1, 10, 10, ny, nz)], "outside the parts stays empty");
            for (int i = 0; i < set.Length; i++) if (set[i]) Assert.IsTrue(closed[i], "the parts are kept");
        }

        [Test]
        public void SmallPiecesAreRemoved()
        {
            int n = 12;
            var set = new bool[n * n * n];
            set[GapFill.Index(1, 1, 1, n, n)] = true;
            for (int x = 4; x < 8; x++) for (int y = 4; y < 8; y++) for (int z = 4; z < 8; z++) set[GapFill.Index(x, y, z, n, n)] = true;
            Assert.AreEqual(1, GapFill.RemoveSmall(set, n, n, n, 8));
            Assert.IsFalse(set[GapFill.Index(1, 1, 1, n, n)]);
            Assert.IsTrue(set[GapFill.Index(5, 5, 5, n, n)]);
        }

        [Test]
        public void SurfaceNetsCloseAroundABallFacingOut()
        {
            int n = 24;
            var set = new bool[n * n * n];
            for (int x = 0; x < n; x++)
                for (int y = 0; y < n; y++)
                    for (int z = 0; z < n; z++)
                    {
                        float dx = x - 11.5f, dy = y - 11.5f, dz = z - 11.5f;
                        if (dx * dx + dy * dy + dz * dz <= 64f) set[GapFill.Index(x, y, z, n, n)] = true;
                    }
            float[] field = GapFill.Blur(set, n, n, n, 1);
            MeshData m = GapFill.SurfaceNets(field, n, n, n, 0.5f, Vec3.Zero, 0.001f, 2);
            Assert.Greater(m.TriangleCount, 200);
            // Closed: every edge in exactly two triangles, in opposite directions.
            var edges = new System.Collections.Generic.Dictionary<long, int>();
            for (int t = 0; t < m.TriangleCount; t++)
                for (int e = 0; e < 3; e++)
                {
                    int a = m.Triangles[t * 3 + e], b = m.Triangles[t * 3 + (e + 1) % 3];
                    long k = ((long)a << 32) | (uint)b;
                    edges[k] = edges.TryGetValue(k, out int c) ? c + 1 : 1;
                }
            foreach (var kv in edges)
            {
                Assert.AreEqual(1, kv.Value, "each directed edge once");
                long back = ((kv.Key & 0xffffffffL) << 32) | (kv.Key >> 32);
                Assert.IsTrue(edges.ContainsKey(back), "and its opposite once: closed and consistently wound");
            }
            float volume = m.SignedVolume();
            float r = 8f * 0.001f;
            TestContext.WriteLine("triangles " + m.TriangleCount + ", volume " + volume + " (ball " + (4f / 3f * MathF.PI * r * r * r) + ")");
            Assert.Greater(volume, 0f, "facing out");
            Assert.AreEqual(4f / 3f * MathF.PI * r * r * r, volume, 0.35f * (4f / 3f * MathF.PI * r * r * r));
        }
    }
}
