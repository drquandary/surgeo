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
    /// Volumetric solid organs (<see cref="VolumetricOrganModel"/>): the tetrahedral mesh from isosurface stuffing, and
    /// cuts by the virtual node algorithm that stop inside, go deeper along an earlier cut, cross earlier cuts, pass the
    /// organ more than once on one blade line, and take pieces off. After every blade step the model must be consistent;
    /// the drawn surface (<see cref="VolumetricOrganRender"/>) must be closed at rest and with a piece moved away.
    /// </summary>
    public class VolumetricOrganTests
    {
        private static MeshData _kidney, _kidneyRaw;

        /// <summary>The BodyParts3D right kidney, wrapped (3 mm triangles), long axis vertical (y), centred.</summary>
        private static MeshData Kidney()
        {
            if (_kidney != null) return _kidney;
            MeshData src = ModelProcessingTestUtil.LoadSampleOrIgnore("BodyParts3D/right_kidney_FJ3147.obj");
            var pos = new Vec3[src.VertexCount];
            Vec3 c = Vec3.Zero;
            for (int i = 0; i < pos.Length; i++) { Vec3 p = src.Positions[i]; pos[i] = new Vec3(p.x, p.z, -p.y) * 0.001f; c += pos[i]; }
            c *= 1f / pos.Length;
            for (int i = 0; i < pos.Length; i++) pos[i] -= c;
            _kidneyRaw = new MeshData(pos, src.Triangles, "kidney source");
            _kidney = OrganSurface.ShrinkWrap(_kidneyRaw, 0.003f);
            return _kidney;
        }

        private static double SignedVolume(MeshData m)
        {
            double v = 0;
            for (int i = 0; i < m.Triangles.Length; i += 3)
            {
                Vec3 a = m.Positions[m.Triangles[i]], b = m.Positions[m.Triangles[i + 1]], c = m.Positions[m.Triangles[i + 2]];
                v += Vec3.Dot(a, Vec3.Cross(b, c)) / 6.0;
            }
            return v;
        }

        private static MeshData Ball() => ProceduralMeshes.IcoSphere(0.025f, 4, "ball");

        private static VolumetricOrganModel Make(MeshData surface, out SoftBodyState state)
        {
            VolumetricOrganSpec spec = VolumetricOrganSpec.Kidney();
            VolumetricOrganModel m = VolumetricOrganModel.Build(surface, spec, out SoftBodyAssetData asset);
            state = SoftBodyState.FromAsset(asset, MaterialPresetData.ByName(spec.Preset));
            m.Attach(state);
            return m;
        }

        private static void AssertValid(VolumetricOrganModel m)
        {
            string v = m.Validate();
            Assert.IsNull(v, v);
        }

        private static void AssertConforming(VolumetricOrganModel m)
        {
            string c = m.Mesh.CheckConformity();
            StringAssert.Contains("non positive 0, faces over 2 0, boundary edges open 0 non manifold 0", c, c);
        }

        /// <summary>
        /// A stroke: a vertical blade (tilted by up) from base height top down by depth below the organ's top, moved from
        /// a to b (x, z) in steps of step metres, checking the model after every step. Returns the steps that cut.
        /// </summary>
        private static int Stroke(VolumetricOrganModel m, Vec3 a, Vec3 b, float top, float tipY, float step)
        {
            var r = new VolumetricCutResult();
            float len = Vec3.Distance(new Vec3(a.x, 0, a.z), new Vec3(b.x, 0, b.z));
            int n = Math.Max(1, (int)Math.Ceiling(len / step)), cuts = 0;
            for (int i = 0; i < n; i++)
            {
                Vec3 p0 = Vec3.Lerp(a, b, (float)i / n), p1 = Vec3.Lerp(a, b, (float)(i + 1) / n);
                var sweep = BladeSweep.FromSegments(new Vec3(p0.x, top, p0.z), new Vec3(p0.x, tipY, p0.z), new Vec3(p1.x, top, p1.z), new Vec3(p1.x, tipY, p1.z), 1f / 60f);
                if (m.Cut(sweep, r)) cuts++;
                AssertValid(m);
            }
            m.ResetBlade();
            AssertValid(m);
            AssertConforming(m);
            return cuts;
        }

        /// <summary>Real gap edges of the drawn surface with the particles at positions (0: closed).</summary>
        private static int Gaps(VolumetricOrganRender r, Vec3[] positions)
        {
            var pos = new Vec3[r.VertexCount];
            var nrm = new Vec3[r.VertexCount];
            var scratch = new Mat3[r.CopyCount + 8];
            r.Evaluate(positions, pos, nrm, scratch);
            r.OpenEdges(pos, 1e-5f);
            return r.LastGapEdges;
        }

        // ------------------------------------------------------------------ the tetrahedral mesh

        [Test]
        public void StuffingFillsTheBallWithGoodTetrahedra()
        {
            MeshData ball = Ball();
            TetMeshData t = IsoStuffing.Build(ball, 0.006f);
            double v = t.Volume();
            double sphere = 4.0 / 3.0 * Math.PI * Math.Pow(0.025, 3);
            t.DihedralRange(out float dmin, out float dmax);
            TestContext.WriteLine(t.NodeCount + " nodes, " + t.TetCount + " tetrahedra, volume " + (v / sphere * 100).ToString("0.0") + " % of the sphere, dihedral angles " + dmin.ToString("0.0") + " to " + dmax.ToString("0.0") + " degrees");
            Assert.Greater(t.TetCount, 200);
            Assert.AreEqual(1.0, v / sphere, 0.04, "volume");
            // Isosurface stuffing bounds: 10.7 to 164.8 degrees for the lattice used here (Labelle and Shewchuk 2007).
            Assert.Greater(dmin, 10.7f - 0.5f);
            Assert.Less(dmax, 164.8f + 0.5f);
            for (int k = 0; k < t.TetCount; k++)
            {
                Vec3 a = t.Nodes[t.Tets[4 * k]], b = t.Nodes[t.Tets[4 * k + 1]], c = t.Nodes[t.Tets[4 * k + 2]], d = t.Nodes[t.Tets[4 * k + 3]];
                Assert.Greater(Vec3.Dot(Vec3.Cross(b - a, c - a), d - a), 0f, "tetrahedron " + k + " is not positive");
            }
        }

        [Test]
        public void StuffedKidneyHasAClosedBoundary()
        {
            TetMeshData t = IsoStuffing.Build(Kidney(), 0.006f);
            int[] faces = t.BoundaryFaces();
            var edges = new Dictionary<long, int>();
            for (int i = 0; i < faces.Length; i += 3)
                for (int k = 0; k < 3; k++)
                {
                    long key = VirtualNodeMesh.EdgeKey(faces[i + k], faces[i + (k + 1) % 3]);
                    edges[key] = edges.TryGetValue(key, out int n) ? n + 1 : 1;
                }
            int open = 0;
            foreach (var kv in edges) if (kv.Value != 2) open++;
            double vt = t.Volume(), vs = Math.Abs(SignedVolume(Kidney()));
            TestContext.WriteLine(t.TetCount + " tetrahedra, " + faces.Length / 3 + " boundary faces, volume " + (vt / vs * 100).ToString("0.0") + " % of the surface");
            Assert.AreEqual(0, open, "boundary edges not on two boundary faces");
            Assert.AreEqual(1.0, vt / vs, 0.04, "volume");
        }

        // ------------------------------------------------------------------ cutting

        [Test]
        public void IncisionStopsInsideAndDeepens()
        {
            MeshData k = Kidney();
            Bounds3 b = Bounds3.FromPoints(k.Positions, k.VertexCount);
            VolumetricOrganModel m = Make(k, out _);
            float top = b.Max.y + 0.02f;
            Vec3 a = new Vec3(b.Center.x - 0.015f, 0, b.Center.z), e = new Vec3(b.Center.x + 0.015f, 0, b.Center.z);
            int c1 = Stroke(m, a, e, top, b.Max.y - 0.004f, 0.001f);
            Assert.Greater(c1, 10);
            Assert.AreEqual(1, m.CountPieces(), "a 4 mm incision must not take a piece off");
            // Deeper along the same line: the model takes the new cut into the old one.
            int c2 = Stroke(m, a, e, top, b.Max.y - 0.012f, 0.001f);
            Assert.Greater(c2, 10);
            Assert.AreEqual(1, m.CountPieces(), "a 12 mm incision must not take a piece off");
        }

        [Test]
        public void ThroughCutTakesThePoleOffAndItFalls()
        {
            MeshData k = Kidney();
            Bounds3 b = Bounds3.FromPoints(k.Positions, k.VertexCount);
            VolumetricOrganModel m = Make(k, out SoftBodyState s);
            float x = b.Min.x + 0.22f * b.Size.x;
            Stroke(m, new Vec3(x, 0, b.Min.z - 0.008f), new Vec3(x, 0, b.Max.z + 0.008f), b.Max.y + 0.03f, b.Min.y - 0.03f, 0.001f);
            Assert.AreEqual(2, m.CountPieces(), "the pole is off");
            // Pin the main piece's particles; the pole falls freely under gravity.
            var labels = new List<int>();
            m.PieceLabels(labels);
            int poleLabel = -1;
            for (int p = 0; p < labels.Count && p < s.ParticleCount; p++)
                if (labels[p] >= 0 && s.RestPositions[p].x < x - 0.004f) { poleLabel = labels[p]; break; }
            Assert.GreaterOrEqual(poleLabel, 0, "pole piece found");
            // The main piece: the label with the most particles (particles of slivers under minFrac get labels of their own
            // and stay free, as the solver treats them).
            var count = new Dictionary<int, int>();
            foreach (int l in labels) if (l >= 0) count[l] = count.TryGetValue(l, out int c) ? c + 1 : 1;
            int mainLabel = -1;
            foreach (var kv in count) if (mainLabel < 0 || kv.Value > count[mainLabel]) mainLabel = kv.Key;
            Assert.AreNotEqual(mainLabel, poleLabel);
            float poleY0 = 0f, n0 = 0;
            for (int p = 0; p < s.ParticleCount && p < labels.Count; p++)
            {
                if (labels[p] == poleLabel) { poleY0 += s.Positions[p].y; n0++; }
                else if (labels[p] == mainLabel) s.InvMass[p] = 0f;
            }
            poleY0 /= n0;
            var settings = new SolverSettings { Substeps = 6, Iterations = 1, EnableTearing = false, Gravity = new Vec3(0, -9.81f, 0) };
            var solver = new XPBDSolverCore();
            int steps = 30;
            for (int i = 0; i < steps; i++) solver.Step(s, settings, 1f / 60f);
            float poleY1 = 0f;
            for (int p = 0; p < s.ParticleCount && p < labels.Count; p++) if (labels[p] == poleLabel) poleY1 += s.Positions[p].y;
            poleY1 /= n0;
            float fall = poleY0 - poleY1, free = 0.5f * 9.81f * (steps / 60f) * (steps / 60f);
            TestContext.WriteLine("pole fell " + (fall * 1000).ToString("0.0") + " mm in " + steps + " steps (free fall " + (free * 1000).ToString("0.0") + " mm)");
            Assert.Greater(fall, 0.8f * free, "the pole must fall freely: nothing may hold it to the main piece");
        }

        [Test]
        public void DeepeningAWoundThatSaggedFollowsIt()
        {
            // As in the organ cutting lab: the kidney on its side (wrapped at 2.5 mm), held softly, under gravity, cut in
            // 0.33 mm blade steps with a physics step between them and the blade tip following the top of the organ. The
            // wound sags a little, and the deepening pass along the same line follows it (SheetSnap) instead of shaving
            // slivers off its wall.
            MeshData src = ModelProcessingTestUtil.LoadSampleOrIgnore("BodyParts3D/right_kidney_FJ3147.obj");
            var pos = new Vec3[src.VertexCount];
            Vec3 centre = Vec3.Zero;
            for (int i = 0; i < pos.Length; i++) { Vec3 q = src.Positions[i]; pos[i] = new Vec3(q.z, q.y, -q.x) * 0.001f; centre += pos[i]; }
            centre *= 1f / pos.Length;
            for (int i = 0; i < pos.Length; i++) pos[i] -= centre;
            MeshData k = OrganSurface.ShrinkWrap(new MeshData(pos, src.Triangles, "kidney on its side"), 0.0025f);
            VolumetricOrganModel m = Make(k, out SoftBodyState s);
            for (int i = 0; i < s.ParticleCount; i++) s.AddAttachment(i, s.Positions[i], 0.05f, 1f, 1);
            var settings = new SolverSettings { Substeps = 6, Iterations = 1, EnableTearing = false, Gravity = new Vec3(0, -9.81f, 0) };
            var solver = new XPBDSolverCore();
            Bounds3 b = Bounds3.FromPoints(s.RestPositions, s.ParticleCount);
            for (int i = 0; i < 30; i++) solver.Step(s, settings, 1f / 60f);
            var r = new VolumetricCutResult();
            float z = b.Center.z - 0.125f * b.Size.z;
            float TopAt(float x)
            {
                float top = float.NegativeInfinity;
                for (int i = 0; i < s.ParticleCount; i++) { Vec3 p = s.Positions[i]; if (Math.Abs(p.x - x) < 0.002f && Math.Abs(p.z - z) < 0.002f) top = Math.Max(top, p.y); }
                return top;
            }
            void Stroke(float depth)
            {
                // The tip line: depth under the top, sampled at 31 points and smoothed.
                var path = new List<Vec3>();
                for (int k2 = 0; k2 <= 30; k2++)
                {
                    float x = b.Center.x - 0.015f + 0.03f * k2 / 30f, top = TopAt(x);
                    path.Add(new Vec3(x, float.IsNegativeInfinity(top) ? b.Max.y + 0.01f : top - depth, z));
                }
                for (int k2 = 1; k2 < path.Count - 1; k2++) path[k2] = new Vec3(path[k2].x, (path[k2 - 1].y + 2f * path[k2].y + path[k2 + 1].y) * 0.25f, z);
                float step = 0.02f / 60f;
                Vec3 prev = path[0];
                for (float travel = step; ; travel += step)
                {
                    float u = Math.Min(1f, travel / 0.03f) * 30f;
                    int seg = Math.Min(29, (int)u);
                    Vec3 p = Vec3.Lerp(path[seg], path[seg + 1], u - seg);
                    float reach = b.Size.y + 0.04f;
                    m.Cut(BladeSweep.FromSegments(prev + new Vec3(0, reach, 0), prev, p + new Vec3(0, reach, 0), p, 1f / 60f), r);
                    AssertValid(m);
                    solver.Step(s, settings, 1f / 60f);
                    prev = p;
                    if (travel >= 0.03f) break;
                }
                m.ResetBlade();
                AssertValid(m);
                for (int i = 0; i < 30; i++) solver.Step(s, settings, 1f / 60f);
            }
            Stroke(0.004f);
            Assert.AreEqual(1, m.CountPieces(), "after the incision");
            Stroke(0.012f);
            int pieces = m.CountPieces();
            TestContext.WriteLine("tetrahedra " + m.Mesh.AliveTetCount + ", pieces " + pieces + ", inverted copies " + m.InvertedCopies());
            Assert.AreEqual(1, pieces, "after deepening: no loose slivers");
            for (int p = 0; p < s.ParticleCount; p++) Assert.IsTrue(float.IsFinite(s.Positions[p].x) && float.IsFinite(s.Positions[p].y) && float.IsFinite(s.Positions[p].z), "particle " + p);
        }

        [Test]
        public void CrossingThroughCutsMakeFourPieces()
        {
            MeshData ball = Ball();
            VolumetricOrganModel m = Make(ball, out _);
            float top = 0.05f, tip = -0.05f;
            Stroke(m, new Vec3(-0.035f, 0, 0.002f), new Vec3(0.035f, 0, 0.002f), top, tip, 0.0015f);
            Assert.AreEqual(2, m.CountPieces(), "one cut through: halves");
            Stroke(m, new Vec3(0.003f, 0, -0.035f), new Vec3(0.003f, 0, 0.035f), top, tip, 0.0015f);
            Assert.AreEqual(4, m.CountPieces(), "a second cut through across the first: quarters");
        }

        [Test]
        public void CutJoinsAnEarlierCut()
        {
            MeshData ball = Ball();
            VolumetricOrganModel m = Make(ball, out _);
            float top = 0.05f, tip = -0.05f;
            // A cut through from the left edge to the middle, then one from the front edge that runs into it: the corner
            // between them comes off only when the second cut meets the first.
            Stroke(m, new Vec3(-0.035f, 0, 0.001f), new Vec3(0.004f, 0, 0.001f), top, tip, 0.0015f);
            Assert.AreEqual(1, m.CountPieces(), "a cut to the middle takes nothing off");
            Stroke(m, new Vec3(0.002f, 0, -0.035f), new Vec3(0.002f, 0, 0.0f), top, tip, 0.0015f);
            Assert.AreEqual(1, m.CountPieces(), "the second cut stops short of the first");
            Stroke(m, new Vec3(0.002f, 0, -0.001f), new Vec3(0.002f, 0, 0.004f), top, tip, 0.0015f);
            Assert.AreEqual(2, m.CountPieces(), "the second cut meets the first: the quarter comes off");
        }

        [Test]
        public void OneBladeLinePassesTheOrganTwice()
        {
            // Two balls side by side as one organ surface: the blade line goes in, out and in again in each step.
            MeshData a = ProceduralMeshes.IcoSphere(0.012f, 3, "a"), c = ProceduralMeshes.IcoSphere(0.012f, 3, "c");
            var pos = new Vec3[a.VertexCount + c.VertexCount];
            var tri = new int[a.Triangles.Length + c.Triangles.Length];
            for (int i = 0; i < a.VertexCount; i++) pos[i] = a.Positions[i] + new Vec3(-0.015f, 0, 0);
            for (int i = 0; i < c.VertexCount; i++) pos[a.VertexCount + i] = c.Positions[i] + new Vec3(0.015f, 0, 0);
            Array.Copy(a.Triangles, tri, a.Triangles.Length);
            for (int i = 0; i < c.Triangles.Length; i++) tri[a.Triangles.Length + i] = c.Triangles[i] + a.VertexCount;
            var two = new MeshData(pos, tri, "two");
            VolumetricOrganModel m = Make(two, out _);
            int before = m.CountPieces();
            Assert.AreEqual(2, before, "two balls");
            // A blade along x, through both balls in every step, moved across z.
            var r = new VolumetricCutResult();
            for (int i = 0; i < 40; i++)
            {
                float z0 = -0.02f + 0.001f * i, z1 = z0 + 0.001f;
                var sweep = BladeSweep.FromSegments(new Vec3(-0.035f, 0.001f, z0), new Vec3(0.035f, 0.001f, z0), new Vec3(-0.035f, 0.001f, z1), new Vec3(0.035f, 0.001f, z1), 1f / 60f);
                m.Cut(sweep, r);
                AssertValid(m);
            }
            m.ResetBlade();
            AssertValid(m);
            AssertConforming(m);
            Assert.AreEqual(4, m.CountPieces(), "both balls cut in halves by one blade line");
        }

        [Test]
        public void RandomStrokesKeepTheModelValid()
        {
            MeshData k = Kidney(), ball = Ball();
            var rnd = new Random(7);
            for (int caseNo = 0; caseNo < 6; caseNo++)
            {
                MeshData surface = caseNo % 2 == 0 ? k : ball;
                Bounds3 b = Bounds3.FromPoints(surface.Positions, surface.VertexCount);
                VolumetricOrganModel m = Make(surface, out SoftBodyState s);
                var settings = new SolverSettings { Substeps = 6, Iterations = 1, EnableTearing = false, Gravity = Vec3.Zero };
                var solver = new XPBDSolverCore();
                int strokes = 1 + rnd.Next(3);
                for (int si = 0; si < strokes; si++)
                {
                    double tr = rnd.NextDouble() * Math.PI * 2;
                    var dir = new Vec3((float)Math.Cos(tr), 0, (float)Math.Sin(tr));
                    float len = (float)(0.01 + rnd.NextDouble() * 0.08);
                    var mid = new Vec3((float)(b.Min.x + rnd.NextDouble() * b.Size.x), 0, (float)(b.Min.z + rnd.NextDouble() * b.Size.z));
                    float depth = (float)(rnd.NextDouble() * 1.3 * b.Size.y + 0.003);
                    Stroke(m, mid - dir * (len / 2), mid + dir * (len / 2), b.Max.y + 0.02f, b.Max.y - depth, 0.0015f);
                }
                // The drawn surface is closed at rest.
                var render = new VolumetricOrganRender(m);
                render.RebuildAll();
                render.Assemble();
                int gaps = Gaps(render, s.RestPositions);
                TestContext.WriteLine("case " + caseNo + ": " + m.Mesh.AliveTetCount + " tetrahedra, " + m.CountPieces() + " pieces, render gap edges " + gaps);
                Assert.LessOrEqual(gaps, 1, "drawn surface gaps");
                // Stable after the cuts.
                for (int i = 0; i < 60; i++) solver.Step(s, settings, 1f / 60f);
                float maxMove = 0f;
                for (int p = 0; p < s.ParticleCount; p++)
                {
                    if (!(s.InvMass[p] > 0f)) continue;
                    float d = Vec3.Distance(s.Positions[p], s.RestPositions[p]);
                    Assert.IsTrue(d < 1f, "particle " + p + " is not finite");
                    maxMove = Math.Max(maxMove, d);
                }
                Assert.Less(maxMove, 0.003f, "the cut organ must stay at rest without gravity");
            }
        }

        // ------------------------------------------------------------------ drawing

        [Test]
        public void SkinIsDrawnOntoTheOriginalSurface()
        {
            // Built from the wrap, drawn onto the BodyParts3D surface itself: every outer vertex lies on it, and the
            // drawing stays closed.
            MeshData k = Kidney();
            VolumetricOrganModel m = Make(k, out SoftBodyState s);
            var render = new VolumetricOrganRender(m, _kidneyRaw);
            render.RebuildAll();
            render.Assemble();
            var pos = new Vec3[render.VertexCount];
            render.Evaluate(s.RestPositions, pos, new Vec3[render.VertexCount], new Mat3[render.CopyCount + 8]);
            Assert.AreEqual(0, render.OpenEdges(pos, 1e-5f), "closed");
            float max = render.MaxDistanceToSource(out float mean);
            TestContext.WriteLine("outer vertices to the original surface: mean " + (mean * 1000).ToString("0.0000") + " max " + (max * 1000).ToString("0.0000") + " mm");
            Assert.Less(max, 0.0001f);
        }

        [Test]
        public void DrawnSurfaceIsClosedBeforeAndAfterCuts()
        {
            MeshData k = Kidney();
            Bounds3 b = Bounds3.FromPoints(k.Positions, k.VertexCount);
            VolumetricOrganModel m = Make(k, out SoftBodyState s);
            var render = new VolumetricOrganRender(m);
            render.RebuildAll();
            render.Assemble();
            var pos = new Vec3[render.VertexCount];
            var nrm = new Vec3[render.VertexCount];
            render.Evaluate(s.RestPositions, pos, nrm, new Mat3[render.CopyCount + 8]);
            Assert.AreEqual(0, render.OpenEdges(pos, 1e-5f), "uncut: every edge on two triangles");
            float max = render.MaxDistanceToSource(out float mean);
            TestContext.WriteLine("uncut: " + render.VertexCount + " vertices; to the source surface mean " + (mean * 1000).ToString("0.000") + " max " + (max * 1000).ToString("0.000") + " mm");
            Assert.Less(mean, 0.0002f, "the drawn surface lies on the source surface");
            // An incision, then the pole off.
            float top = b.Max.y + 0.02f;
            Stroke(m, new Vec3(b.Center.x - 0.015f, 0, b.Center.z), new Vec3(b.Center.x + 0.015f, 0, b.Center.z), top, b.Max.y - 0.006f, 0.001f);
            render.Sync();
            render.Assemble();
            Assert.AreEqual(0, Gaps(render, s.Positions), "gaps after the incision");
            Assert.Greater(render.CutTriangles.Count, 0, "the incision's walls are drawn");
            float x = b.Min.x + 0.22f * b.Size.x;
            Stroke(m, new Vec3(x, 0, b.Min.z - 0.008f), new Vec3(x, 0, b.Max.z + 0.008f), b.Max.y + 0.03f, b.Min.y - 0.03f, 0.001f);
            render.Sync();
            render.Assemble();
            Assert.AreEqual(0, Gaps(render, s.Positions), "gaps after the pole cut");
            // Move the pole 3 cm away: both pieces stay closed (the cut faces close each piece). The pole: every copy
            // with a real corner on the pole's side (all of its particles move with it).
            var moved = (Vec3[])s.Positions.Clone();
            VirtualNodeMesh mesh = m.Mesh;
            for (int t = 0; t < mesh.TetSlotCount; t++)
            {
                if (!mesh.IsAlive(t)) continue;
                foreach (VnCopy c in mesh.Copies(t))
                {
                    bool pole = false;
                    for (int q = 0; q < 4; q++) if (c.IsReal(q) && mesh.Rest[mesh.Node(t, q)].x < x) pole = true;
                    if (pole) for (int q = 0; q < 4; q++) moved[c.P[q]] = s.Positions[c.P[q]] - new Vec3(0.03f, 0, 0);
                }
            }
            Assert.AreEqual(0, Gaps(render, moved), "gaps with the pole moved away");
        }
    }
}
