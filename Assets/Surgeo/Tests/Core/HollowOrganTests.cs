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
    /// The layered model as the wall of a hollow organ (LayeredTissueSpec.Shell, a tube of bowel): wall thickness per
    /// point, cuts that stop in the wall, cut through one wall or through both, a transection all the way round in one
    /// stroke or two, cuts that meet, and a stable body after the cut.
    /// </summary>
    public class HollowOrganTests
    {
        private const float Mm = 0.001f;

        private static LayeredTissueModel Tube(out SoftBodyState state, float radius = 4f * Mm, bool closedEnd = false)
        {
            var spec = LayeredTissueSpec.BowelWall();
            MeshData mesh = TissuePatchMesh.Tube(radius, 30f * Mm, 1.5f * Mm, closedEnd);
            float[] scale = LayeredTissueModel.ShellThicknessScale(mesh, spec.TotalThickness);
            var model = LayeredTissueModel.Build(mesh, spec, out SoftBodyAssetData asset, scale);
            state = SoftBodyState.FromAsset(asset, MaterialPresetData.ByName(spec.Layers[0].Preset));
            model.Attach(state);
            return model;
        }

        /// <summary>A vertical blade (base 20 mm above the plane y = 0, tip at height tipY) moved from (x0, z0) to (x1, z1).</summary>
        private static BladeSweep Stroke(float x0, float z0, float x1, float z1, float tipY)
        {
            var up = new Vec3(0f, 1f, 0f);
            var p0 = new Vec3(x0, 0f, z0);
            var p1 = new Vec3(x1, 0f, z1);
            return BladeSweep.FromSegments(p0 + up * 0.02f, new Vec3(x0, tipY, z0), p1 + up * 0.02f, new Vec3(x1, tipY, z1), 1f / 60f);
        }

        private static void AssertValid(LayeredTissueModel m)
        {
            string v = m.Validate();
            Assert.IsNull(v, v);
            Assert.AreEqual(0, m.CountInvertedTets(), "inverted tetrahedra");
        }

        private static int ThroughPoints(LayeredTissueModel m, IncisionRecord rec)
        {
            int n = 0;
            for (int i = 0; i < rec.Count; i++) if (rec.IsOpen(i) && rec.Levels[i] >= m.LevelCount) n++;
            return n;
        }

        /// <summary>
        /// A 12 mm cut through the wall: most of its open points reach through (the points near the ends, where the blade
        /// meets the curved wall at a slant, may not). The exact count depends on float rounding (8 in Unity's Mono runtime, more in
        /// .NET 8 for the same stroke), so the test asks for a share, not a number.
        /// </summary>
        private static void AssertMostlyThrough(LayeredTissueModel m, IncisionRecord rec)
        {
            int open = 0;
            for (int i = 0; i < rec.Count; i++) if (rec.IsOpen(i)) open++;
            int through = ThroughPoints(m, rec);
            Assert.GreaterOrEqual(open, 7, "open points");
            Assert.GreaterOrEqual(through, (int)Math.Ceiling(0.6 * open), "points through the wall of " + open + " open");
        }

        [Test]
        public void TubeWallBuildsValid([Values(false, true)] bool closedEnd)
        {
            var m = Tube(out SoftBodyState s, 4f * Mm, closedEnd);
            AssertValid(m);
            Assert.AreEqual(1, m.CountPieces());
            Assert.AreEqual(4, m.LevelCount);
            // The wall is 2.2 mm thick everywhere on a 4 mm tube (the lumen is wide enough).
            float wall = LayeredTissueSpec.BowelWall().TotalThickness;
            Assert.AreEqual(2.2f * Mm, wall, 1e-6f);
            for (int c = 0; c < m.ColumnCount; c++) Assert.AreEqual(wall, m.ColumnThickness(c), 1e-5f);
            // The inner surface (mucosa) lies inside the outer one: every bottom particle is one wall closer to the axis.
            for (int c = 0; c < m.ColumnCount; c++)
            {
                Vec3 top = s.RestPositions[m.Node(c, 0)], bottom = s.RestPositions[m.Node(c, m.LevelCount - 1)];
                if (top.x > 15f * Mm - 1e-6f) continue; // the closed end is a hemisphere, not a cylinder
                float rt = MathF.Sqrt(top.y * top.y + top.z * top.z), rb = MathF.Sqrt(bottom.y * bottom.y + bottom.z * bottom.z);
                Assert.AreEqual(rt - wall, rb, 2e-5f);
            }
        }

        [Test]
        public void ThinTubeGetsAThinnerWall()
        {
            // A 2 mm tube cannot hold two 2 mm walls: the scale keeps each wall to 40 % of the 4 mm across (1.6 mm, scale
            // 0.8; a little less where the ray meets the middle of an edge of the 13 sided tube).
            MeshData mesh = TissuePatchMesh.Tube(2f * Mm, 30f * Mm, 1f * Mm);
            float[] scale = LayeredTissueModel.ShellThicknessScale(mesh, 2f * Mm);
            float min = 1f, max = 0f;
            foreach (float f in scale) { min = Math.Min(min, f); max = Math.Max(max, f); }
            Assert.AreEqual(0.79f, max, 0.015f);
            Assert.Greater(min, 0.75f);
            var m = LayeredTissueModel.Build(mesh, LayeredTissueSpec.BowelWall(), out SoftBodyAssetData asset, scale);
            m.Attach(SoftBodyState.FromAsset(asset, MaterialPresetData.ByName("Muscle")));
            AssertValid(m);
        }

        [Test]
        public void ShallowCutStopsInTheWall()
        {
            var m = Tube(out _);
            double v0 = m.TotalRestVolume(), m0 = m.TotalMass();
            var r = new LayeredCutResult();
            // 1.2 mm into the 2 mm wall along the tube: through the serosa and the circular muscle, not the mucosa.
            Assert.IsTrue(m.Cut(Stroke(-6f * Mm, 0.3f * Mm, 6f * Mm, 0.3f * Mm, 4f * Mm - 1.2f * Mm), r), r.ToString());
            AssertValid(m);
            Assert.AreEqual(1, m.Incisions.Count);
            Assert.AreEqual(2, r.DeepestLevel);
            Assert.AreEqual(0, ThroughPoints(m, m.Incisions.Incisions[0]));
            Assert.AreEqual(1, m.CountPieces());
            Assert.Greater(m.Incisions.Incisions[0].RestLength, 10f * Mm);
            // Moving columns onto the path on a curved wall changes the rest volume slightly (the fan is not flat).
            Assert.Less(Math.Abs(m.TotalRestVolume() - v0) / v0, 1e-3);
            Assert.Less(Math.Abs(m.TotalMass() - m0) / m0, 1e-3);
        }

        [Test]
        public void DeepCutOpensTheLumenThroughOneWall()
        {
            var m = Tube(out _);
            var r = new LayeredCutResult();
            // Tip 1 mm above the axis: through the top wall (inner surface at 2 mm), the bottom wall untouched.
            Assert.IsTrue(m.Cut(Stroke(-6f * Mm, 0.3f * Mm, 6f * Mm, 0.3f * Mm, 1f * Mm), r), r.ToString());
            AssertValid(m);
            Assert.AreEqual(1, m.Incisions.Count);
            Assert.AreEqual(m.LevelCount, r.DeepestLevel);
            AssertMostlyThrough(m, m.Incisions.Incisions[0]);
            Assert.AreEqual(1, m.CountPieces());
        }

        [Test]
        public void BladeThroughBothWallsMakesTwoIncisions()
        {
            var m = Tube(out _);
            var r = new LayeredCutResult();
            Assert.IsTrue(m.Cut(Stroke(-6f * Mm, 0.3f * Mm, 6f * Mm, 0.3f * Mm, -6f * Mm), r), r.ToString());
            AssertValid(m);
            Assert.AreEqual(2, r.Incisions);
            Assert.AreEqual(2, m.Incisions.Count);
            foreach (IncisionRecord rec in m.Incisions.Incisions) AssertMostlyThrough(m, rec);
            Assert.AreEqual(1, m.CountPieces(), "a slit along both walls leaves the tube in one piece");
        }

        [TestCase(0.3f, 0f)]
        [TestCase(0f, 0f)]
        [TestCase(0.1f, 0f)]
        [TestCase(0.75f, 0f)]
        [TestCase(3.3f, 0f)]
        [TestCase(0f, 30f)]
        public void TransectionInOneStrokeMakesTwoPieces(float xMm, float tiltDeg)
        {
            var m = Tube(out _);
            double v0 = m.TotalRestVolume(), m0 = m.TotalMass();
            var r = new LayeredCutResult();
            BladeSweep sweep;
            if (tiltDeg == 0f) sweep = Stroke(xMm * Mm, -7f * Mm, xMm * Mm, 7f * Mm, -7f * Mm);
            else
            {
                // Tilted blade travelling at an angle to the tube.
                float t = tiltDeg * MathF.PI / 180f;
                var up = new Vec3(MathF.Sin(t), MathF.Cos(t), 0f);
                var a = new Vec3(xMm * Mm - 2f * Mm, 0f, -7f * Mm);
                var b = new Vec3(xMm * Mm + 2f * Mm, 0f, 7f * Mm);
                sweep = BladeSweep.FromSegments(a + up * 0.02f, a - up * 0.009f, b + up * 0.02f, b - up * 0.009f, 1f / 60f);
            }
            Assert.IsTrue(m.Cut(sweep, r), r.ToString());
            AssertValid(m);
            Assert.AreEqual(1, r.Loops, r.ToString());
            Assert.AreEqual(1, m.Incisions.Count);
            IncisionRecord rec = m.Incisions.Incisions[0];
            Assert.IsTrue(rec.Closed);
            Assert.AreEqual(-1, rec.Tip);
            Assert.AreEqual(rec.SideA[0], rec.SideA[rec.Count - 1]);
            for (int i = 0; i < rec.Count; i++) Assert.IsTrue(rec.IsOpen(i), "point " + i + " open");
            Assert.AreEqual(2, m.CountPieces());
            // The circumference of the tube (2 pi 4 mm = 25.1 mm) or more for the oblique cut.
            Assert.Greater(rec.RestLength, 24f * Mm);
            Assert.Less(Math.Abs(m.TotalRestVolume() - v0) / v0, 1e-3);
            Assert.Less(Math.Abs(m.TotalMass() - m0) / m0, 1e-3);
        }

        /// <summary>
        /// The transection as a tool makes it: one blade step per physics step (about a millimetre each), not one sweep.
        /// Every step cuts the front and the back wall a little further; the steps continue both ends of the incision,
        /// the flank is cut through as the blade travels along it, and the last step closes the ring.
        /// </summary>
        [TestCase(1.0f, 0.3f)]
        [TestCase(1.0f, 0f)]
        [TestCase(0.7f, 0.3f)]
        [TestCase(0.7f, 0f)]
        [TestCase(1.3f, 0.75f)]
        [TestCase(0.7f, 2.1f)]
        public void TransectionInSmallStepsMakesTwoPieces(float stepMm, float xMm)
        {
            var m = Tube(out _);
            var r = new LayeredCutResult();
            float z = -7f * Mm;
            while (z < 7f * Mm)
            {
                float z1 = Math.Min(7f * Mm, z + stepMm * Mm);
                m.Cut(Stroke(xMm * Mm, z, xMm * Mm, z1, -7f * Mm), r);
                AssertValid(m);
                z = z1;
            }
            Assert.AreEqual(1, m.Incisions.Count);
            Assert.IsTrue(m.Incisions.Incisions[0].Closed, "one closed ring");
            Assert.AreEqual(2, m.CountPieces());
        }

        /// <summary>
        /// The blade of a stroke across a vertical tube (radius 5 mm, closed tip at 80 mm), edge horizontal and 40 mm
        /// long, moved in x from -12 to +12 mm at height y in n steps. Steps are gathered to MinCutAdvance and a step that
        /// is too short to cut keeps its start, as LayeredTissueBody does; at the end the stroke's gaps are closed.
        /// </summary>
        /// <summary>One more stepped stroke across the tube of <see cref="CrossStroke"/>, then the gap closing.</summary>
        private static int CrossStrokeOn(LayeredTissueModel m, float y, int n, float fromX, float toX)
        {
            var r = new LayeredCutResult();
            Vec3 ab = new Vec3(fromX, y, 0.02f), at = new Vec3(fromX, y, -0.02f);
            for (int k = 1; k <= n; k++)
            {
                float x = fromX + (toX - fromX) * k / n;
                Vec3 b = new Vec3(x, y, 0.02f), t = new Vec3(x, y, -0.02f);
                if (Vec3.Distance((ab + at) * 0.5f, (b + t) * 0.5f) < m.Spec.MinCutAdvance) continue;
                bool did = m.Cut(BladeSweep.FromSegments(ab, at, b, t, 1f / 60f), r);
                AssertValid(m);
                if (did || !r.PathTooShort) { ab = b; at = t; }
            }
            int gaps = m.CloseStrokeGaps(0.006f, 0.0015f, new LayeredCutResult());
            AssertValid(m);
            return gaps;
        }

        private static LayeredTissueModel CrossStroke(float y, int n, float fromX, float toX, out int gaps)
        {
            var line = new List<Vec3>();
            var radii = new List<float>();
            for (int k = 0; k <= 8; k++) { line.Add(new Vec3(0f, 0.01f * k, 0f)); radii.Add(0.005f); }
            MeshData tube = HollowOrganMesh.Sweep(line, radii, 0.0015f, true, "tube");
            var spec = LayeredTissueSpec.BowelWall();
            var m = LayeredTissueModel.Build(tube, spec, out SoftBodyAssetData asset, LayeredTissueModel.ShellThicknessScale(tube, spec.TotalThickness));
            m.Attach(SoftBodyState.FromAsset(asset, MaterialPresetData.ByName(spec.Layers[0].Preset)));
            var r = new LayeredCutResult();
            Vec3 ab = new Vec3(fromX, y, 0.02f), at = new Vec3(fromX, y, -0.02f);
            for (int k = 1; k <= n; k++)
            {
                float x = fromX + (toX - fromX) * k / n;
                Vec3 b = new Vec3(x, y, 0.02f), t = new Vec3(x, y, -0.02f);
                if (Vec3.Distance((ab + at) * 0.5f, (b + t) * 0.5f) < spec.MinCutAdvance) continue;
                bool did = m.Cut(BladeSweep.FromSegments(ab, at, b, t, 1f / 60f), r);
                AssertValid(m);
                if (did || !r.PathTooShort) { ab = b; at = t; }
            }
            gaps = m.CloseStrokeGaps(0.006f, 0.0015f, new LayeredCutResult());
            AssertValid(m);
            return m;
        }

        [Test]
        public void CoarseStepsAcrossATubeStillDivideIt([Values(0.015f, 0.025f, 0.045f)] float y, [Values(24, 40, 56, 80, 140)] int steps)
        {
            // As the scripted surgeon divides the appendix: one stroke, and while the tube still holds, up to two more
            // strokes 1 mm to either side. A single stroke leaves the tube joined in a few cases (a blade plane on a ring
            // of columns, see Docs/OrganCutting.md); the result also depends on float rounding (Unity's Mono and .NET 8
            // differ in which cases need the second stroke).
            LayeredTissueModel m = CrossStroke(y, steps, -0.012f, 0.012f, out int gaps);
            int strokes = 1;
            foreach (float dy in new[] { 0.001f, -0.001f })
            {
                if (m.CountPieces() >= 2) break;
                CrossStrokeOn(m, y + dy, steps, -0.012f, 0.012f);
                strokes++;
            }
            TestContext.WriteLine("gaps closed " + gaps + ", incisions " + m.Incisions.Count + ", strokes " + strokes);
            Assert.AreEqual(2, m.CountPieces(), "the strokes divide the tube");
        }

        [Test]
        public void HeldBackStepStaysInTheStroke()
        {
            // At this height and step size a step is held back (too short to cut) and the next step starts behind the
            // last blade position, on the stroke's line. It must stay part of the stroke, so the columns cut early are
            // deepened through the wall later (before the fix two points stayed at level 1 and the tube held).
            LayeredTissueModel m = CrossStroke(0.01495f, 80, -0.012f, 0.012f, out _);
            Assert.AreEqual(2, m.CountPieces(), "the stroke divides the tube");
        }

        [Test]
        public void GapsOutsideTheStrokeStayClosed()
        {
            // The blade passes the middle of the tube only (x from -2 to +2 mm): front and back wall are cut, but their
            // ends are 9 mm apart round the flanks, which the blade never reached. Nothing is closed, the tube holds.
            LayeredTissueModel m = CrossStroke(0.025f, 20, -0.002f, 0.002f, out int gaps);
            Assert.AreEqual(0, gaps);
            Assert.AreEqual(1, m.CountPieces());
            Assert.GreaterOrEqual(m.Incisions.Count, 1);
        }

        [Test]
        public void LongitudinalCutInSmallStepsIsOneIncision()
        {
            var m = Tube(out _);
            var r = new LayeredCutResult();
            // Along the top, 1.2 mm deep (in the wall), then again 2.8 mm deep (into the lumen), in 1 mm steps.
            foreach (float tipY in new[] { 4f * Mm - 1.2f * Mm, 4f * Mm - 2.8f * Mm })
            {
                float x = -6f * Mm;
                while (x < 6f * Mm)
                {
                    float x1 = Math.Min(6f * Mm, x + 1f * Mm);
                    m.Cut(Stroke(x, 0.3f * Mm, x1, 0.3f * Mm, tipY), r);
                    AssertValid(m);
                    x = x1;
                }
                Assert.AreEqual(1, m.Incisions.Count, "one incision");
            }
            IncisionRecord rec = m.Incisions.Incisions[0];
            Assert.Greater(rec.RestLength, 10f * Mm);
            AssertMostlyThrough(m, rec);
            Assert.AreEqual(1, m.CountPieces());
        }

        [Test]
        public void TwoHalfStrokesCloseTheRing()
        {
            var m = Tube(out _);
            var r = new LayeredCutResult();
            Assert.IsTrue(m.Cut(Stroke(0.3f * Mm, -7f * Mm, 0.3f * Mm, 0f, -7f * Mm), r), r.ToString());
            AssertValid(m);
            Assert.AreEqual(1, m.CountPieces());
            Assert.IsTrue(m.Cut(Stroke(0.3f * Mm, 0f, 0.3f * Mm, 7f * Mm, -7f * Mm), r), r.ToString());
            AssertValid(m);
            Assert.IsTrue(r.Continued);
            Assert.AreEqual(1, m.Incisions.Count, "the second stroke continues the first and closes it");
            Assert.IsTrue(m.Incisions.Incisions[0].Closed);
            Assert.AreEqual(2, m.CountPieces());
        }

        [Test]
        public void CutRunningIntoAWoundOpensIntoIt()
        {
            var m = Tube(out _);
            var r = new LayeredCutResult();
            Assert.IsTrue(m.Cut(Stroke(0.3f * Mm, -7f * Mm, 0.3f * Mm, 7f * Mm, 1f * Mm), r), r.ToString());
            // Along the tube, ending in the middle of the first wound (a T).
            Assert.IsTrue(m.Cut(Stroke(-8f * Mm, 0.2f * Mm, 0.3f * Mm, 0.2f * Mm, 1f * Mm), r), r.ToString());
            AssertValid(m);
            // The first incision is split at the join into two records; the new one ends open (no bridge of tissue).
            Assert.AreEqual(3, m.Incisions.Count);
            IncisionRecord t = m.Incisions.Find(r.IncisionId);
            Assert.IsNotNull(t);
            Assert.IsTrue(t.IsOpen(t.Count - 1), "the end at the old wound is open");
            Assert.AreEqual(-1, t.Tip);
            Assert.AreEqual(1, m.CountPieces());
        }

        [Test]
        public void AppendixTipComesOffFree()
        {
            var m = Tube(out SoftBodyState s, 3.5f * Mm, true);
            var r = new LayeredCutResult();
            // Transect 5 mm before the start of the blind tip (the hemisphere begins at x = 15 mm).
            Assert.IsTrue(m.Cut(Stroke(10f * Mm, -7f * Mm, 10f * Mm, 7f * Mm, -7f * Mm), r), r.ToString());
            AssertValid(m);
            var piece = new List<int>();
            Assert.AreEqual(2, m.CountPieces(piece));
            // The tip piece holds no pinned particle (only the open base is pinned), so it is free to be lifted away.
            var pinnedPieces = new HashSet<int>();
            int tipPiece = piece[m.Node(0, 0)] == piece[FarthestAlongX(s)] ? -1 : piece[FarthestAlongX(s)];
            for (int i = 0; i < s.ParticleCount; i++) if ((s.Flags[i] & ParticleFlags.Pinned) != 0) pinnedPieces.Add(piece[i]);
            Assert.GreaterOrEqual(tipPiece, 0);
            Assert.IsFalse(pinnedPieces.Contains(tipPiece));
        }

        private static int FarthestAlongX(SoftBodyState s)
        {
            int best = 0;
            for (int i = 1; i < s.ParticleCount; i++) if (s.RestPositions[i].x > s.RestPositions[best].x) best = i;
            return best;
        }

        [Test]
        public void TransectedTubeStaysStableAndTheEndsPartUnderGravity()
        {
            var m = Tube(out SoftBodyState s);
            var r = new LayeredCutResult();
            Assert.IsTrue(m.Cut(Stroke(0.3f * Mm, -7f * Mm, 0.3f * Mm, 7f * Mm, -7f * Mm), r), r.ToString());
            var settings = new SolverSettings { Substeps = 6, Iterations = 1, EnableTearing = false, Gravity = new Vec3(0f, 0f, 0f) };
            var solver = new XPBDSolverCore();
            // Without gravity the cut body rests: nothing moves apart or turns over.
            for (int i = 0; i < 60; i++) solver.Step(s, settings, 1f / 60f);
            Assert.AreEqual(0, m.CountInvertedTets());
            float gap0 = m.WoundSeparation(m.Incisions.Incisions[0], out _);
            Assert.Less(gap0, 0.2f * Mm);
            // Under gravity each half hangs from its pinned end and the cut ends part.
            settings.Gravity = new Vec3(0f, -9.81f, 0f);
            for (int i = 0; i < 120; i++) solver.Step(s, settings, 1f / 60f);
            float gap1 = m.WoundSeparation(m.Incisions.Incisions[0], out float max);
            Assert.Greater(max, 1f * Mm, "the cut ends move apart");
            for (int i = 0; i < s.ParticleCount; i++) Assert.IsTrue(Math.Abs(s.Positions[i].y) < 0.1f, "finite positions");
            Assert.IsNull(m.Validate());
            TestContext.WriteLine("median gap " + gap1 * 1000f + " mm, max " + max * 1000f + " mm");
        }

        [Test]
        public void AppendixFromBodyParts3DIsTransectedAtItsBase()
        {
            MeshData src = ModelProcessingTestUtil.LoadSampleOrIgnore("BodyParts3D/appendix_FJ2565.obj");
            var pos = new Vec3[src.VertexCount];
            for (int i = 0; i < pos.Length; i++) pos[i] = src.Positions[i] * 0.001f; // millimetres to metres
            var source = new MeshData(pos, src.Triangles, "appendix");
            // The base (where it joins the caecum) is the end with the smallest x, as in the full body scene.
            Vec3 baseEnd = pos[0];
            foreach (Vec3 p in pos) if (p.x < baseEnd.x) baseEnd = p;
            HollowOrganMesh.Centreline(source, baseEnd, 24, 3, out Vec3[] line, out float[] radii);
            float length = 0f;
            for (int i = 1; i < line.Length; i++) length += Vec3.Distance(line[i - 1], line[i]);
            TestContext.WriteLine("centre line " + line.Length + " points, " + length * 1000f + " mm");
            Assert.That(length, Is.InRange(0.065f, 0.085f));
            foreach (float r in radii) Assert.That(r, Is.InRange(0.003f, 0.0055f));
            Assert.Less(Vec3.Distance(line[0], baseEnd), 0.01f, "the line starts at the base");

            MeshData wall = HollowOrganMesh.Sweep(line, radii, 1.5f * Mm, true, "AppendixWall");
            Assert.AreEqual(0, ModelProcessingTestUtil.NonManifoldEdges(wall));
            var spec = LayeredTissueSpec.BowelWall();
            var m = LayeredTissueModel.Build(wall, spec, out SoftBodyAssetData asset, LayeredTissueModel.ShellThicknessScale(wall, spec.TotalThickness));
            var s = SoftBodyState.FromAsset(asset, MaterialPresetData.ByName("Muscle"));
            m.Attach(s);
            AssertValid(m);

            // Transect 10 mm from the base, across the local axis, through the whole organ.
            float along = 0f;
            int k = 1;
            for (; k < line.Length; k++) { along += Vec3.Distance(line[k - 1], line[k]); if (along >= 0.010f) break; }
            Vec3 c = line[k], t = (line[k + 1] - line[k - 1]).Normalized;
            Vec3 u = Vec3.Cross(t, Math.Abs(t.y) < 0.9f ? new Vec3(0f, 1f, 0f) : new Vec3(1f, 0f, 0f)).Normalized;
            Vec3 w = Vec3.Cross(t, u);
            var sweep = BladeSweep.FromSegments(c + u * 0.015f - w * 0.01f, c - u * 0.015f - w * 0.01f, c + u * 0.015f + w * 0.01f, c - u * 0.015f + w * 0.01f, 1f / 60f);
            var r2 = new LayeredCutResult();
            Assert.IsTrue(m.Cut(sweep, r2), r2.ToString());
            AssertValid(m);
            Assert.AreEqual(1, r2.Loops, r2.ToString());
            var piece = new List<int>();
            Assert.AreEqual(2, m.CountPieces(piece));
            var pinnedPieces = new HashSet<int>();
            for (int i = 0; i < s.ParticleCount; i++) if ((s.Flags[i] & ParticleFlags.Pinned) != 0) pinnedPieces.Add(piece[i]);
            Assert.AreEqual(1, pinnedPieces.Count, "only the base piece is held (its open rim)");
        }

        [Test]
        public void RandomStrokesKeepTheWallConsistent()
        {
            int loops = 0, multi = 0, cuts = 0;
            for (int k = 0; k < 40; k++)
            {
                var rnd = new Random(7000 + k);
                var m = Tube(out SoftBodyState s, (float)(2.5 + rnd.NextDouble() * 3) * Mm, rnd.NextDouble() < 0.3);
                float radius = MathF.Sqrt(s.RestPositions[m.Node(0, 0)].y * s.RestPositions[m.Node(0, 0)].y + s.RestPositions[m.Node(0, 0)].z * s.RestPositions[m.Node(0, 0)].z);
                var r = new LayeredCutResult();
                int strokes = 1 + rnd.Next(3);
                for (int j = 0; j < strokes; j++)
                {
                    double tilt = rnd.NextDouble() * 35 * Math.PI / 180, az = rnd.NextDouble() * 2 * Math.PI, tr = rnd.NextDouble() * Math.PI;
                    var up = new Vec3((float)(Math.Sin(tilt) * Math.Cos(az)), (float)Math.Cos(tilt), (float)(Math.Sin(tilt) * Math.Sin(az)));
                    var dir = new Vec3((float)Math.Cos(tr), 0f, (float)Math.Sin(tr));
                    float len = (float)(4 + rnd.NextDouble() * 12) * Mm;
                    var c = new Vec3((float)(rnd.NextDouble() * 20 - 10) * Mm, radius, (float)(rnd.NextDouble() * 4 - 2) * Mm);
                    float depth = (float)(rnd.NextDouble() * 2.6) * radius;
                    Vec3 a = c - dir * (len * 0.5f) + up * (0.02f / up.y), b = c + dir * (len * 0.5f) + up * (0.02f / up.y);
                    float down = (0.02f + depth) / up.y;
                    if (m.Cut(BladeSweep.FromSegments(a, a - up * down, b, b - up * down, 1f / 60f), r)) cuts++;
                    loops += r.Loops;
                    if (r.Incisions > 1) multi++;
                    string v = m.Validate();
                    Assert.IsNull(v, "case " + k + " stroke " + j + ": " + v);
                    Assert.AreEqual(0, m.CountInvertedTets(), "case " + k + " stroke " + j);
                }
                var settings = new SolverSettings { Substeps = 6, Iterations = 1, EnableTearing = false, Gravity = new Vec3(0f, 0f, 0f) };
                var solver = new XPBDSolverCore();
                for (int i = 0; i < 20; i++) solver.Step(s, settings, 1f / 60f);
                Assert.AreEqual(0, m.CountInvertedTets(), "case " + k + " after 20 steps");
            }
            TestContext.WriteLine("cuts " + cuts + ", strokes that cut in several places " + multi + ", loops " + loops);
            Assert.Greater(cuts, 40);
            Assert.Greater(multi, 5);
            Assert.Greater(loops, 0);
        }
        [Test]
        public void SteppedStrokesKeepRecordsAndVolume()
        {
            // Strokes in 0.5 to 1 mm blade steps (as a hand moves the scalpel): the incision records stay consistent
            // without repair, and the tissue keeps its rest volume (columns moved onto the blade path are shifted along
            // the column so a curved wall does not lose the corner).
            int repairs = 0, cuts = 0;
            double maxChange = 0;
            for (int k = 0; k < 30; k++)
            {
                var rnd = new Random(9100 + k);
                var m = Tube(out SoftBodyState s, (float)(2.5 + rnd.NextDouble() * 3) * Mm, rnd.NextDouble() < 0.3);
                float radius = MathF.Sqrt(s.RestPositions[m.Node(0, 0)].y * s.RestPositions[m.Node(0, 0)].y + s.RestPositions[m.Node(0, 0)].z * s.RestPositions[m.Node(0, 0)].z);
                double v0 = m.TotalRestVolume();
                var r = new LayeredCutResult();
                int strokes = 1 + rnd.Next(3);
                float step = (k % 2 == 0 ? 0.5f : 1f) * Mm;
                for (int j = 0; j < strokes; j++)
                {
                    double tilt = rnd.NextDouble() * 35 * Math.PI / 180, az = rnd.NextDouble() * 2 * Math.PI, tr = rnd.NextDouble() * Math.PI;
                    var up = new Vec3((float)(Math.Sin(tilt) * Math.Cos(az)), (float)Math.Cos(tilt), (float)(Math.Sin(tilt) * Math.Sin(az)));
                    var dir = new Vec3((float)Math.Cos(tr), 0f, (float)Math.Sin(tr));
                    float len = (float)(4 + rnd.NextDouble() * 12) * Mm;
                    var c = new Vec3((float)(rnd.NextDouble() * 20 - 10) * Mm, radius, (float)(rnd.NextDouble() * 4 - 2) * Mm);
                    float depth = (float)(rnd.NextDouble() * 2.6) * radius;
                    Vec3 a = c - dir * (len * 0.5f) + up * (0.02f / up.y), b = c + dir * (len * 0.5f) + up * (0.02f / up.y);
                    float down = (0.02f + depth) / up.y;
                    int n = Math.Max(1, (int)Math.Ceiling(len / step));
                    for (int q = 0; q < n; q++)
                    {
                        Vec3 p0 = Vec3.Lerp(a, b, (float)q / n), p1 = Vec3.Lerp(a, b, (float)(q + 1) / n);
                        if (m.Cut(BladeSweep.FromSegments(p0, p0 - up * down, p1, p1 - up * down, 1f / 60f), r)) cuts++;
                        string v = m.Validate();
                        Assert.IsNull(v, "case " + k + " stroke " + j + " step " + q + ": " + v);
                    }
                    Assert.AreEqual(0, m.CountInvertedTets(), "case " + k + " stroke " + j);
                }
                repairs += m.RecordRepairs;
                maxChange = Math.Max(maxChange, Math.Abs(m.TotalRestVolume() - v0) / v0);
            }
            TestContext.WriteLine("cutting steps " + cuts + ", record repairs " + repairs + ", largest rest volume change " + (maxChange * 100).ToString("0.000") + " %");
            Assert.Greater(cuts, 100);
            Assert.AreEqual(0, repairs, "records needed repair");
            Assert.Less(maxChange, 0.001, "rest volume change");
        }
    }
}
