using System;
using System.Collections.Generic;
using NUnit.Framework;
using Surgeo.Core;
using Surgeo.Core.Geometry;

namespace Surgeo.Tests
{
    /// <summary>
    /// MeshInsideTest (the clip audit's inside test, and the sign of the baked fields to come): the winding number of a
    /// closed mesh is 1 inside and 0 outside whichever way the triangles face (the absolute value), it stays sound with
    /// a hole cut in the mesh away from the hole, and the far field's dipoles agree with the exact sum.
    /// </summary>
    public class MeshInsideTestTests
    {
        /// <summary>A UV sphere of radius r (outward facing), its triangles in a list.</summary>
        static (Vec3[] v, int[] t) Sphere(float r, int rings, int segments, bool flip = false, Func<Vec3, bool> drop = null)
        {
            var v = new List<Vec3>();
            for (int i = 0; i <= rings; i++)
            {
                float th = MathF.PI * i / rings;
                for (int j = 0; j < segments; j++)
                {
                    float ph = 2f * MathF.PI * j / segments;
                    v.Add(new Vec3(r * MathF.Sin(th) * MathF.Cos(ph), r * MathF.Cos(th), r * MathF.Sin(th) * MathF.Sin(ph)));
                }
            }
            var t = new List<int>();
            for (int i = 0; i < rings; i++)
                for (int j = 0; j < segments; j++)
                {
                    int a = i * segments + j, b = i * segments + (j + 1) % segments, c = (i + 1) * segments + j, d = (i + 1) * segments + (j + 1) % segments;
                    void Tri(int x, int y, int z)
                    {
                        Vec3 m = (v[x] + v[y] + v[z]) * (1f / 3f);
                        if (drop != null && drop(m)) return;
                        if (flip) { t.Add(x); t.Add(z); t.Add(y); } else { t.Add(x); t.Add(y); t.Add(z); }
                    }
                    Tri(a, b, c); Tri(b, d, c);
                }
            return (v.ToArray(), t.ToArray());
        }

        static MeshInsideTest Make((Vec3[] v, int[] t) m, float cell)
        {
            var test = new MeshInsideTest { Cell = cell };
            test.Build(m.v, m.v.Length, m.t, m.t.Length);
            return test;
        }

        [Test]
        public void ClosedSphereIsOneInsideAndZeroOutsideEitherFacing()
        {
            foreach (bool flip in new[] { false, true })
            {
                MeshInsideTest t = Make(Sphere(0.05f, 24, 32, flip), 0.01f);
                var rng = new Random(3);
                int wrong = 0;
                for (int k = 0; k < 2000; k++)
                {
                    var p = new Vec3((float)rng.NextDouble() * 0.2f - 0.1f, (float)rng.NextDouble() * 0.2f - 0.1f, (float)rng.NextDouble() * 0.2f - 0.1f);
                    float d = p.Length;
                    if (MathF.Abs(d - 0.05f) < 0.002f) continue; // the faceted surface
                    if (t.Inside(p) != (d < 0.05f)) wrong++;
                }
                Assert.AreEqual(0, wrong, "points on the wrong side (flip " + flip + ")");
                Assert.That(MathF.Abs(t.Winding(Vec3.Zero)), Is.EqualTo(1f).Within(0.02f));
                Assert.That(t.Winding(new Vec3(0.3f, 0f, 0f)), Is.EqualTo(0f).Within(0.02f));
            }
        }

        [Test]
        public void SphereWithAHoleStaysSoundAwayFromIt()
        {
            // A cap cut off the top (y over 0.045): about 10 % of the surface.
            MeshInsideTest t = Make(Sphere(0.05f, 24, 32, false, m => m.y > 0.045f), 0.01f);
            Assert.That(t.Winding(new Vec3(0f, -0.02f, 0f)), Is.GreaterThan(0.8f));
            Assert.That(t.Winding(new Vec3(0f, -0.08f, 0f)), Is.LessThan(0.2f));
            Assert.IsTrue(t.Inside(new Vec3(0.02f, -0.03f, 0f)));
            Assert.IsFalse(t.Inside(new Vec3(0.07f, 0f, 0f)));
        }

        [Test]
        public void FarFieldAgreesWithTheExactSum()
        {
            var m = Sphere(0.05f, 24, 32);
            MeshInsideTest coarse = Make(m, 0.01f);
            var rng = new Random(5);
            for (int k = 0; k < 200; k++)
            {
                var p = new Vec3((float)rng.NextDouble() * 0.3f - 0.15f, (float)rng.NextDouble() * 0.3f - 0.15f, (float)rng.NextDouble() * 0.3f - 0.15f);
                double exact = 0;
                for (int i = 0; i < m.t.Length; i += 3) exact += MeshInsideTest.SolidAngle(m.v[m.t[i]] - p, m.v[m.t[i + 1]] - p, m.v[m.t[i + 2]] - p);
                exact /= 4.0 * Math.PI;
                Assert.That(coarse.Winding(p), Is.EqualTo((float)exact).Within(0.03f), "at " + p.x + ", " + p.y + ", " + p.z);
            }
        }

        [Test]
        public void NearestAndSegmentDistances()
        {
            MeshInsideTest t = Make(Sphere(0.05f, 24, 32), 0.01f);
            float d = t.Nearest(new Vec3(0.06f, 0f, 0f), 0.02f, out _, out int tri);
            Assert.That(tri, Is.GreaterThanOrEqualTo(0));
            Assert.That(d, Is.EqualTo(0.01f).Within(0.001f));
            Assert.AreEqual(float.MaxValue, t.Nearest(new Vec3(0.2f, 0f, 0f), 0.02f, out _, out _));
            // A segment through the sphere's wall touches it; one beside it is 10 mm off.
            Assert.That(t.NearestToSegment(new Vec3(0.04f, 0f, 0f), new Vec3(0.07f, 0f, 0f), 0.01f, out _), Is.EqualTo(0f).Within(1e-5f));
            Assert.That(t.NearestToSegment(new Vec3(0.06f, -0.01f, 0f), new Vec3(0.06f, 0.01f, 0f), 0.02f, out _), Is.EqualTo(0.01f).Within(0.0015f));
        }
    }
}
