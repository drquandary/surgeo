using System;
using System.Collections.Generic;
using NUnit.Framework;
using Surgeo.Core;
using Surgeo.Core.Geometry;

namespace Surgeo.Tests
{
    /// <summary>
    /// AnatomyField (the baked per-part field): negative inside and positive outside a sphere whichever way its
    /// triangles face, its size the distance to the surface within the band and still growing beyond it, the lining's
    /// gas counted as outside, and the bytes read back as written.
    /// </summary>
    public class AnatomyFieldTests
    {
        static (Vec3[] v, int[] t) Sphere(float r, int rings, int segments, bool flip = false, int keepRings = -1)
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
            for (int i = 0; i < (keepRings < 0 ? rings : keepRings); i++)
                for (int j = 0; j < segments; j++)
                {
                    int a = i * segments + j, b = i * segments + (j + 1) % segments, c = (i + 1) * segments + j, d = (i + 1) * segments + (j + 1) % segments;
                    if (flip) { t.Add(a); t.Add(c); t.Add(b); t.Add(b); t.Add(c); t.Add(d); }
                    else { t.Add(a); t.Add(b); t.Add(c); t.Add(b); t.Add(d); t.Add(c); }
                }
            return (v.ToArray(), t.ToArray());
        }

        [Test]
        public void SphereFieldIsSignedAndSizedEitherFacing()
        {
            foreach (bool flip in new[] { false, true })
            {
                var m = Sphere(0.04f, 24, 32, flip);
                AnatomyField f = AnatomyField.Bake("sphere", m.v, m.t, 0.002f, 0.03f, 0.008f, 0f);
                Assert.IsTrue(f.Sample(Vec3.Zero, out float centre));
                Assert.That(centre, Is.LessThan(-0.02f), "the centre (flip " + flip + ")");
                Assert.IsTrue(f.Sample(new Vec3(0.045f, 0f, 0f), out float near));
                Assert.That(near, Is.EqualTo(0.005f).Within(0.0015f), "5 mm out (flip " + flip + ")");
                Assert.IsTrue(f.Sample(new Vec3(0f, -0.036f, 0f), out float under));
                Assert.That(under, Is.EqualTo(-0.004f).Within(0.0015f), "4 mm in (flip " + flip + ")");
                Assert.IsTrue(f.Sample(new Vec3(0f, 0f, 0.065f), out float far));
                Assert.That(far, Is.GreaterThan(0.02f), "25 mm out, past the band (flip " + flip + ")");
                Assert.IsFalse(f.Sample(new Vec3(0.2f, 0f, 0f), out _));
                Assert.That(f.FrontDisagree, Is.LessThan(f.BandCount / 100 + 1), "a clean sphere's fronts agree with its winding");
            }
        }

        [Test]
        public void OpenSheetHasNoInside()
        {
            // The top half of a sphere: an open sheet, not a volume. Its field is the distance from it less the shell.
            var half = Sphere(0.04f, 24, 32, false, 12);
            AnatomyField f = AnatomyField.Bake("sheet", half.v, half.t, 0.002f, 0.02f, 0.008f, 0f);
            Assert.IsTrue(f.Sheet, "open edges over root area " + f.OpenEdges);
            Assert.IsTrue(f.Sample(new Vec3(0f, 0.02f, 0f), out float under));
            Assert.That(under, Is.EqualTo(0.02f - AnatomyField.Shell).Within(0.002f), "20 mm under the dome is not inside it");
            Assert.IsTrue(f.Sample(new Vec3(0f, 0.04f, 0f), out float on));
            Assert.That(on, Is.LessThan(0f), "on the sheet is in its shell");
            // A sphere with a small cap cut away stays a volume.
            var holed = Sphere(0.04f, 24, 32, false, 22);
            AnatomyField g = AnatomyField.Bake("holed", holed.v, holed.t, 0.003f, 0.01f, 0.008f, 0f);
            Assert.IsFalse(g.Sheet, "open edges over root area " + g.OpenEdges);
        }

        [Test]
        public void LiningGasIsOutside()
        {
            // A sphere as a cavity: the gas is inside it (where the winding is +1 for outward triangles).
            var m = Sphere(0.04f, 24, 32);
            AnatomyField f = AnatomyField.Bake("lining", m.v, m.t, 0.002f, 0.02f, 0.008f, 1f);
            Assert.IsTrue(f.Lining);
            Assert.IsTrue(f.Sample(Vec3.Zero, out float gas));
            Assert.That(gas, Is.GreaterThan(0.02f));
            Assert.IsTrue(f.Sample(new Vec3(0.045f, 0f, 0f), out float wall));
            Assert.That(wall, Is.EqualTo(-0.005f).Within(0.0015f));
        }

        [Test]
        public void BytesRoundTrip()
        {
            var m = Sphere(0.03f, 12, 16);
            AnatomyField f = AnatomyField.Bake("round", m.v, m.t, 0.003f, 0.01f, 0.006f, 0f);
            AnatomyField g = AnatomyField.FromBytes(f.ToBytes());
            Assert.AreEqual(f.Name, g.Name);
            Assert.AreEqual(f.MeshHash, g.MeshHash);
            Assert.AreEqual(f.Nx, g.Nx); Assert.AreEqual(f.Ny, g.Ny); Assert.AreEqual(f.Nz, g.Nz);
            CollectionAssert.AreEqual(f.Values, g.Values);
            Assert.AreEqual(AnatomyField.Hash(m.v, m.t), g.MeshHash);
        }
    }
}
