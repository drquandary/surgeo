using System;
using System.Collections.Generic;
using NUnit.Framework;
using Surgeo.Core;
using Surgeo.Core.Deformable;
using Surgeo.Core.Geometry;
using Surgeo.Core.Tissue;

namespace Surgeo.Tests
{
    /// <summary>
    /// Solid organs (<see cref="SolidTissueModel"/>): the wrapped organ surface, the internal links, cuts that stop in
    /// the organ, cuts through it that take a piece off (kidney pole, sphere halves), the surface staying closed and
    /// consistently wound through every blade step, and a stable body after the cut.
    /// </summary>
    public class SolidOrganTests
    {
        private static MeshData _kidney;

        /// <summary>The BodyParts3D right kidney, wrapped (4 mm triangles), long axis vertical (y), centred.</summary>
        private static MeshData Kidney()
        {
            if (_kidney != null) return _kidney;
            MeshData src = ModelProcessingTestUtil.LoadSampleOrIgnore("BodyParts3D/right_kidney_FJ3147.obj");
            var pos = new Vec3[src.VertexCount];
            Vec3 c = Vec3.Zero;
            for (int i = 0; i < pos.Length; i++) { Vec3 p = src.Positions[i]; pos[i] = new Vec3(p.x, p.z, -p.y) * 0.001f; c += pos[i]; }
            c *= 1f / pos.Length;
            for (int i = 0; i < pos.Length; i++) pos[i] -= c;
            _kidney = OrganSurface.ShrinkWrap(new MeshData(pos, src.Triangles, "kidney"), 0.004f);
            return _kidney;
        }

        private static SolidTissueModel Make(MeshData surface, out SoftBodyState state)
        {
            var spec = SolidTissueSpec.Kidney();
            var m = SolidTissueModel.Build(surface, spec, out SoftBodyAssetData asset);
            state = SoftBodyState.FromAsset(asset, MaterialPresetData.ByName(spec.Preset));
            m.Attach(state);
            return m;
        }

        private static void AssertValid(SolidTissueModel m)
        {
            string v = m.Validate();
            Assert.IsNull(v, v);
        }

        /// <summary>Cuts with a blade from (base, tip) at a to b, in steps of step metres, checking the model after every step.</summary>
        private static int CutInSteps(SolidTissueModel m, Vec3 baseA, Vec3 tipA, Vec3 baseB, Vec3 tipB, float step)
        {
            var r = new SolidCutResult();
            float len = Vec3.Distance(baseA, baseB);
            int n = Math.Max(1, (int)Math.Ceiling(len / step)), cuts = 0;
            for (int i = 0; i < n; i++)
            {
                float f0 = (float)i / n, f1 = (float)(i + 1) / n;
                var sweep = BladeSweep.FromSegments(Vec3.Lerp(baseA, baseB, f0), Vec3.Lerp(tipA, tipB, f0), Vec3.Lerp(baseA, baseB, f1), Vec3.Lerp(tipA, tipB, f1), 1f / 60f);
                if (m.Cut(sweep, r)) cuts++;
                AssertValid(m);
            }
            m.ResetBlade();
            return cuts;
        }

        [Test]
        public void KidneyWrapFollowsTheSource()
        {
            MeshData src = ModelProcessingTestUtil.LoadSampleOrIgnore("BodyParts3D/right_kidney_FJ3147.obj");
            MeshData wrap = Kidney();
            Assert.AreEqual(0, ModelProcessingTestUtil.BoundaryEdges(wrap));
            Assert.AreEqual(0, ModelProcessingTestUtil.NonManifoldEdges(wrap));
            // The source (metres, the same frame) against the wrap.
            var pos = new Vec3[src.VertexCount];
            Vec3 c = Vec3.Zero;
            for (int i = 0; i < pos.Length; i++) { Vec3 p = src.Positions[i]; pos[i] = new Vec3(p.x, p.z, -p.y) * 0.001f; c += pos[i]; }
            c *= 1f / pos.Length;
            for (int i = 0; i < pos.Length; i++) pos[i] -= c;
            OrganSurface.Distance(wrap, new MeshData(pos, src.Triangles, "src"), out float mean1, out float max1, out float mean2, out float max2);
            TestContext.WriteLine("wrap to source mean " + mean1 * 1000f + " max " + max1 * 1000f + " mm; source to wrap mean " + mean2 * 1000f + " max " + max2 * 1000f + " mm");
            Assert.Less(mean1, 0.0002f);
            Assert.Less(mean2, 0.0006f);
            Assert.Less(max2, 0.0025f);
            Assert.Greater(OrganSurface.MinQuality(wrap, out _), 0.3f);
        }

        [Test]
        public void BuildsClosedWithInternalLinks()
        {
            var m = Make(Kidney(), out SoftBodyState s);
            AssertValid(m);
            Assert.Greater(m.CountLinks(), s.ParticleCount / 3);
            Assert.AreEqual(1, m.CountPieces());
            Assert.AreEqual(m.RestVolume, m.Volume(true), 1e-3 * m.RestVolume);
        }

        [TestCase(0.006f)]
        [TestCase(0.015f)]
        public void CutIntoTheKidneyStopsInside(float depth)
        {
            var m = Make(Kidney(), out SoftBodyState s);
            Bounds3 b = Bounds3.FromPoints(s.RestPositions, s.ParticleCount);
            double v0 = m.Volume(true);
            float top = b.Max.y + 0.02f, tip = b.Max.y - depth;
            int cuts = CutInSteps(m, new Vec3(-0.015f, top, 0.001f), new Vec3(-0.015f, tip, 0.001f), new Vec3(0.015f, top, 0.001f), new Vec3(0.015f, tip, 0.001f), 0.001f);
            Assert.Greater(cuts, 5);
            Assert.AreEqual(1, m.Incisions.Count);
            Assert.AreEqual(1, m.CountPieces());
            Assert.Greater(m.Incisions[0].OpeningA.Count, 3);
            Assert.AreEqual(v0, m.Volume(true), 1e-6 * v0, "the cut surface encloses no volume at rest");
        }

        [TestCase(0.035f, 0.001f)]
        [TestCase(0.035f, 0.0025f)]
        [TestCase(0.030f, 0.001f)]
        [TestCase(0.030f, 0.0025f)]
        [TestCase(-0.035f, 0.001f)]
        [TestCase(-0.035f, 0.0025f)]
        public void KidneyPoleComesOff(float y, float step)
        {
            var m = Make(Kidney(), out SoftBodyState s);
            Bounds3 b = Bounds3.FromPoints(s.RestPositions, s.ParticleCount);
            double v0 = m.Volume(true);
            // A horizontal blade (along z, reaching beyond the kidney on both sides) moving along x in the plane y.
            CutInSteps(m, new Vec3(b.Min.x - 0.01f, y, b.Max.z + 0.01f), new Vec3(b.Min.x - 0.01f, y, b.Min.z - 0.01f),
                new Vec3(b.Max.x + 0.01f, y, b.Max.z + 0.01f), new Vec3(b.Max.x + 0.01f, y, b.Min.z - 0.01f), step);
            var piece = new List<int>();
            Assert.AreEqual(2, m.CountPieces(piece));
            // Each piece is closed: every particle of the pole piece lies beyond the cut plane (rest shape, snap tolerance).
            int pole = -1;
            for (int i = 0; i < s.ParticleCount && pole < 0; i++)
                if (piece[i] >= 0 && Math.Sign(s.RestPositions[i].y - y) == Math.Sign(y) && Math.Abs(s.RestPositions[i].y - y) > 0.005f) pole = piece[i];
            for (int i = 0; i < s.ParticleCount; i++)
                if (piece[i] == pole) Assert.GreaterOrEqual((s.RestPositions[i].y - y) * Math.Sign(y), -0.0015f, "particle " + i + " of the pole lies beyond the cut");
            Assert.AreEqual(v0, m.Volume(true), 1e-6 * v0);
        }

        [TestCase(0.001f)]
        [TestCase(0.003f)]
        public void SphereCutInHalf(float step)
        {
            var m = Make(ProceduralMeshes.IcoSphere(0.02f, 4, "ball"), out SoftBodyState s);
            // A vertical blade through the whole sphere, travelling across it.
            CutInSteps(m, new Vec3(-0.03f, 0.05f, 0.0007f), new Vec3(-0.03f, -0.03f, 0.0007f), new Vec3(0.03f, 0.05f, 0.0007f), new Vec3(0.03f, -0.03f, 0.0007f), step);
            Assert.AreEqual(2, m.CountPieces());
        }

        [Test]
        public void CutOrganStaysStable()
        {
            var m = Make(Kidney(), out SoftBodyState s);
            Bounds3 b = Bounds3.FromPoints(s.RestPositions, s.ParticleCount);
            CutInSteps(m, new Vec3(-0.02f, b.Max.y + 0.02f, 0.001f), new Vec3(-0.02f, b.Max.y - 0.012f, 0.001f), new Vec3(0.02f, b.Max.y + 0.02f, 0.001f), new Vec3(0.02f, b.Max.y - 0.012f, 0.001f), 0.001f);
            var settings = new SolverSettings { Substeps = 6, Iterations = 1, EnableTearing = false, Gravity = new Vec3(0f, 0f, 0f) };
            var solver = new XPBDSolverCore();
            for (int i = 0; i < 120; i++) solver.Step(s, settings, 1f / 60f);
            float moved = 0f;
            for (int i = 0; i < s.ParticleCount; i++)
            {
                if (m.Mesh.VertexValence(i) == 0) continue;
                float d = Vec3.Distance(s.Positions[i], s.RestPositions[i]);
                Assert.IsTrue(d < 1f, "finite");
                moved = Math.Max(moved, d);
            }
            TestContext.WriteLine("largest move " + moved * 1000f + " mm");
            Assert.Less(moved, 0.002f, "without gravity the cut organ rests");
            AssertValid(m);
        }

        [Test]
        public void RandomStrokesKeepTheSurfaceClosed()
        {
            MeshData kidney = Kidney(), sphere = ProceduralMeshes.IcoSphere(0.025f, 4, "ball");
            int cuts = 0, separated = 0;
            for (int k = 0; k < 30; k++)
            {
                var rnd = new Random(9100 + k);
                MeshData mesh = rnd.NextDouble() < 0.5 ? kidney : sphere;
                var m = Make(mesh, out SoftBodyState s);
                Bounds3 b = Bounds3.FromPoints(mesh.Positions, mesh.VertexCount);
                int strokes = 1 + rnd.Next(2);
                for (int j = 0; j < strokes; j++)
                {
                    double tilt = rnd.NextDouble() * 40 * Math.PI / 180, az = rnd.NextDouble() * 2 * Math.PI, tr = rnd.NextDouble() * Math.PI * 2;
                    var up = new Vec3((float)(Math.Sin(tilt) * Math.Cos(az)), (float)Math.Cos(tilt), (float)(Math.Sin(tilt) * Math.Sin(az)));
                    var dir = new Vec3((float)Math.Cos(tr), 0f, (float)Math.Sin(tr));
                    float len = (float)(0.01 + rnd.NextDouble() * 0.09);
                    var mid = new Vec3((float)(b.Min.x + rnd.NextDouble() * (b.Max.x - b.Min.x)), 0f, (float)(b.Min.z + rnd.NextDouble() * (b.Max.z - b.Min.z)));
                    float top = b.Max.y + 0.02f, depth = (float)(rnd.NextDouble() * 1.3 * (b.Max.y - b.Min.y) + 0.003);
                    float down = (top - b.Max.y + depth) / up.y;
                    Vec3 a = mid - dir * (len / 2), c = mid + dir * (len / 2);
                    Vec3 ba = new Vec3(a.x, top, a.z), bc = new Vec3(c.x, top, c.z);
                    cuts += CutInSteps(m, ba, ba - up * down, bc, bc - up * down, (float)(0.0008 + rnd.NextDouble() * 0.0025));
                }
                if (m.CountPieces() > 1) separated++;
                var settings = new SolverSettings { Substeps = 6, Iterations = 1, EnableTearing = false, Gravity = new Vec3(0f, 0f, 0f) };
                var solver = new XPBDSolverCore();
                for (int i = 0; i < 20; i++) solver.Step(s, settings, 1f / 60f);
                for (int i = 0; i < s.ParticleCount; i++)
                    if (m.Mesh.VertexValence(i) > 0) Assert.Less(Vec3.Distance(s.Positions[i], s.RestPositions[i]), 0.005f, "case " + k + " particle " + i);
            }
            TestContext.WriteLine("cuts " + cuts + ", cases cut through " + separated);
            Assert.Greater(cuts, 100);
            Assert.Greater(separated, 0);
        }
    }
}
