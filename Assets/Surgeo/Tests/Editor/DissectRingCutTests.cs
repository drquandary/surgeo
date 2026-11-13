using System.Collections.Generic;
using NUnit.Framework;
using UnityEngine;
using Surgeo.Runtime;

namespace Surgeo.Tests
{
    /// <summary>
    /// The peritoneal biopsy on the dissect world: in the lattice of particles, a closed ring of blade sweeps round the
    /// nodule's base parts the blocks all round and frees the middle (the layered cutter never joins incisions in a flat
    /// patch: BiopsyRingCutTests). The world's own cut rule (DissectWorld.LatticePieces).
    /// </summary>
    public class DissectRingCutTests
    {
        const float H = 0.0005f, Radius = 0.014f, Thick = 0.002f, Ring = 0.007f;

        /// <summary>A disc of lattice cells on the plane y = 0 (2 mm thick, the nodule's patch).</summary>
        static bool[,,] Disc(out Vector3 origin)
        {
            int n = Mathf.CeilToInt(2f * Radius / H) + 3, ny = Mathf.CeilToInt(Thick / H) + 1;
            origin = new Vector3(-(n - 1) * 0.5f * H, 0f, -(n - 1) * 0.5f * H);
            var f = new bool[n, ny, n];
            for (int i = 0; i < n; i++) for (int j = 0; j < ny; j++) for (int k = 0; k < n; k++)
            {
                Vector3 p = origin + new Vector3(i, j, k) * H;
                f[i, j, k] = new Vector2(p.x, p.z).magnitude <= Radius;
            }
            return f;
        }

        /// <summary>The ring as the surgeon cuts it: 24 sweeps, the blade 8 mm either side of the sheet, each 0.5 mm longer at both ends; one left out when gap.</summary>
        static List<(Vector3, Vector3, Vector3, Vector3)> RingSweeps(int points, int skip = -1)
        {
            var list = new List<(Vector3, Vector3, Vector3, Vector3)>();
            Vector3 up = Vector3.up * 0.008f, mid = Vector3.up * (0.5f * Thick);
            for (int k = 0; k < points; k++)
            {
                if (k == skip) continue;
                float a0 = 2f * Mathf.PI * k / points, a1 = 2f * Mathf.PI * (k + 1) / points;
                Vector3 p = mid + new Vector3(Mathf.Cos(a0), 0f, Mathf.Sin(a0)) * Ring, q = mid + new Vector3(Mathf.Cos(a1), 0f, Mathf.Sin(a1)) * Ring;
                Vector3 along = (q - p).normalized;
                p -= along * 0.0005f; q += along * 0.0005f;
                list.Add((p + up, p - up, q + up, q - up));
            }
            return list;
        }

        [Test]
        public void ClosedRingRoundTheBaseFreesTheNodule()
        {
            bool[,,] disc = Disc(out Vector3 origin);
            var sizes = new List<int>();
            int pieces = DissectWorld.LatticePieces(disc, origin, H, RingSweeps(24), sizes);
            Assert.AreEqual(2, pieces, "the ring parts the patch in two: " + string.Join(", ", sizes));
            // the inner piece is about the ring's share of the disc (7 mm of 14 mm: a quarter)
            float share = sizes[1] / (float)(sizes[0] + sizes[1]);
            Assert.That(share, Is.InRange(0.18f, 0.32f), "the free piece's share of the patch");
        }

        [Test]
        public void RingWithAGapLeavesThePatchWhole()
        {
            bool[,,] disc = Disc(out Vector3 origin);
            var sizes = new List<int>();
            Assert.AreEqual(1, DissectWorld.LatticePieces(disc, origin, H, RingSweeps(24, skip: 5), sizes));
        }
    }
}
