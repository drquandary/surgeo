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
    /// Retractor blades in a wound of the layered tissue: the one sided plane contact and the plane hold kernels and
    /// their place in the solver, the blade's contact shape, the spread of a blade's push into the tissue behind it (a
    /// lens along the incision), the cut level limit, and the scripted surgeon's retraction on a wall like the full body
    /// patient's: skin opened, the wall split under it, then every layer opened. An explicit test keeps the evidence
    /// that contact alone crushes the tissue next to the blade in this solver.
    /// </summary>
    public class WoundBladeContactTests
    {
        private const float InvH2 = 90f * 90f * 16f;
        private const float Dt = 0.02f; // the project's fixed step (50 Hz)

        [Test]
        public void PlaneContactPushesOnlyWhenBehindThePlane()
        {
            var n = new Vec3(0f, 0f, 1f);
            Vec3 p = new Vec3(0.3f, -0.2f, -0.004f);
            float lambda = 0f;
            ConstraintKernels.SolvePlaneContact(ref p, 2f, new Vec3(5f, 5f, 0f), n, 0f, 1f, InvH2, ref lambda);
            Assert.AreEqual(0f, p.z, 1e-7f, "behind the plane: onto it");
            Assert.AreEqual(0.3f, p.x, 1e-7f, "along the normal only");
            Assert.AreEqual(-0.2f, p.y, 1e-7f);
            Assert.Greater(lambda, 0f);
            Vec3 q = new Vec3(0f, 0f, 0.002f);
            lambda = 0f;
            ConstraintKernels.SolvePlaneContact(ref q, 2f, Vec3.Zero, n, 0f, 1f, InvH2, ref lambda);
            Assert.AreEqual(new Vec3(0f, 0f, 0.002f), q, "in front of it: untouched");
            Assert.AreEqual(0f, lambda);
            Vec3 r = new Vec3(0f, 0f, -0.002f);
            lambda = 0f;
            ConstraintKernels.SolvePlaneContact(ref r, 1f, Vec3.Zero, n, 0f, 0.5f, InvH2, ref lambda);
            Assert.AreEqual(-0.001f, r.z, 1e-7f, "weight scales the push");
            Vec3 pinned = new Vec3(0f, 0f, -0.002f);
            ConstraintKernels.SolvePlaneContact(ref pinned, 0f, Vec3.Zero, n, 0f, 1f, InvH2, ref lambda);
            Assert.AreEqual(-0.002f, pinned.z, "a pinned particle stays");
            Vec3 nan = new Vec3(0f, 0f, -0.002f);
            ConstraintKernels.SolvePlaneContact(ref nan, 1f, new Vec3(float.NaN, 0f, 0f), n, 0f, 1f, InvH2, ref lambda);
            Assert.IsTrue(nan.IsFinite, "a target that is not finite is ignored");
        }

        [Test]
        public void PlaneHoldMovesAlongTheNormalOnly()
        {
            var n = new Vec3(0f, 1f, 0f);
            foreach (float y in new[] { 0.004f, -0.004f })
            {
                Vec3 p = new Vec3(0.01f, y, 0.02f);
                float lambda = 0f;
                ConstraintKernels.SolvePlaneHold(ref p, 1f, Vec3.Zero, n, 0f, 1f, InvH2, ref lambda);
                Assert.AreEqual(0f, p.y, 1e-7f, "back onto the plane from either side");
                Assert.AreEqual(0.01f, p.x, 1e-7f, "free in the plane");
                Assert.AreEqual(0.02f, p.z, 1e-7f);
            }
        }

        private static SoftBodyState OneParticle(Vec3 at)
        {
            var asset = new SoftBodyAssetData
            {
                RestPositions = new[] { at },
                InverseMass = new[] { 1000f },
                Flags = new[] { ParticleFlags.Surface },
                ParticleSpacing = 0.004f,
                ParticleRadius = 0.002f,
                DistanceConstraints = Array.Empty<DistanceConstraintData>(),
                VolumeConstraints = Array.Empty<VolumeConstraintData>()
            };
            return SoftBodyState.FromAsset(asset, MaterialPresetData.ByName("Skin"));
        }

        [Test]
        public void PlaneContactsAreSolvedAfterPointAttachments()
        {
            // A particle held by a stiff point attachment behind a plane contact: whatever the order in the list, the
            // contact is solved last and the particle ends on the plane, not where the attachment pulls it.
            for (int order = 0; order < 2; order++)
            {
                SoftBodyState s = OneParticle(new Vec3(0f, 0f, 0.01f));
                void Contact()
                {
                    int i = s.AddAttachment(0, new Vec3(0f, 0f, 0.005f), 0f, 1f, 2);
                    s.Attachments.Items[i].Normal = new Vec3(0f, 0f, 1f);
                    s.Attachments.Items[i].Mode = AttachmentMode.PlaneContact;
                }
                if (order == 1) Contact();
                s.AddAttachment(0, new Vec3(0f, 0f, -0.01f), 0f, 1f, 1);
                if (order == 0) Contact();
                var solver = new XPBDSolverCore();
                var settings = new SolverSettings { Substeps = 6, Iterations = 1, EnableTearing = false, Gravity = Vec3.Zero };
                for (int k = 0; k < 10; k++) solver.Step(s, settings, Dt);
                Assert.AreEqual(0.005f, s.Positions[0].z, 1e-6f, "order " + order);
            }
        }

        private static BladeShape Blade(Vec3 centre, float bevel = 0.0012f) => new BladeShape
        {
            Centre = centre, Along = new Vec3(1f, 0f, 0f), Up = new Vec3(0f, 1f, 0f), Out = new Vec3(0f, 0f, 1f),
            HalfWidth = 0.010f, HalfHeight = 0.0125f, HalfThickness = 0.001f, Gap = 0.0005f, Bevel = bevel, Inside = 0.0015f
        };

        [Test]
        public void BladeShapeHasAFaceABevelAndEnds()
        {
            BladeShape b = Blade(Vec3.Zero);
            float bottom = -0.0125f;
            Assert.IsTrue(b.Plane(new Vec3(0f, 0f, 0f), out Vec3 point, out Vec3 normal, out bool push));
            Assert.AreEqual(new Vec3(0f, 0f, 1f), normal);
            Assert.AreEqual(0.0015f, point.z, 1e-7f, "the face 0.5 mm in front of the plate");
            Assert.IsTrue(push);
            Assert.IsTrue(b.Plane(new Vec3(0.002f, 0.004f, 0.003f), out _, out _, out push));
            Assert.IsFalse(push, "in front of the face: a live plane, no push");
            Assert.IsTrue(b.Plane(new Vec3(0f, bottom + 0.0006f, -0.001f), out point, out _, out _));
            Assert.AreEqual(-0.001f + 0.0025f * 0.5f, point.z, 1e-6f, "the bevel half way up");
            Assert.AreEqual(-0.001f, b.FaceAt(0f), 1e-7f);
            Assert.AreEqual(0.0015f, b.FaceAt(0.005f), 1e-7f);
            Assert.IsFalse(b.Plane(new Vec3(0f, bottom - 0.0001f, 0f), out _, out _, out _), "under the lower edge");
            Assert.IsFalse(b.Plane(new Vec3(0.0106f, 0f, 0f), out _, out _, out _), "beyond an end");
            Assert.IsFalse(b.Plane(new Vec3(0f, 0.0131f, 0f), out _, out _, out _), "above the top");
            Assert.IsFalse(b.Plane(new Vec3(0f, 0f, -0.0026f), out _, out _, out _), "far behind the plate");
            Assert.IsTrue(b.Plane(new Vec3(0f, 0f, -0.0024f), out _, out normal, out push), "just behind it (a closed cut): out to the face");
            Assert.AreEqual(new Vec3(0f, 0f, 1f), normal);
            Assert.IsTrue(push);
            Assert.IsTrue(b.Plane(new Vec3(0.0098f, 0f, 0f), out point, out normal, out _), "inside near an end: out through that end");
            Assert.AreEqual(new Vec3(1f, 0f, 0f), normal);
            Assert.AreEqual(0.0105f, point.x, 1e-7f);
            Assert.IsTrue(b.Plane(new Vec3(-0.0102f, 0f, 0.0005f), out _, out normal, out _));
            Assert.AreEqual(new Vec3(-1f, 0f, 0f), normal);
            BladeShape flat = Blade(Vec3.Zero, 0f);
            Assert.AreEqual(0.0015f, flat.FaceAt(0f), 1e-7f, "no bevel: the face down to the lower edge");
            // EndReach: past an end the face's plane carries on (tissue past the end goes with the edge).
            BladeShape reach = Blade(Vec3.Zero);
            reach.EndReach = 0.003f;
            Assert.IsTrue(reach.Plane(new Vec3(0.0106f, 0f, 0f), out point, out normal, out push), "past an end, within EndReach");
            Assert.AreEqual(new Vec3(0f, 0f, 1f), normal);
            Assert.AreEqual(0.0015f, point.z, 1e-7f, "the face's plane");
            Assert.IsTrue(push);
            Assert.IsTrue(reach.Plane(new Vec3(-0.0125f, 0f, 0.002f), out _, out normal, out push));
            Assert.AreEqual(new Vec3(0f, 0f, 1f), normal);
            Assert.IsFalse(push, "in front of the plane past the end: no push");
            Assert.IsFalse(reach.Plane(new Vec3(0.0136f, 0f, 0f), out _, out _, out _), "past EndReach");
            Assert.IsFalse(reach.Plane(new Vec3(0.0106f, 0f, -0.0026f), out _, out _, out _), "far behind, past an end");
            Assert.IsTrue(reach.Plane(new Vec3(0.0098f, 0f, 0f), out point, out normal, out _), "inside near an end: still out through that end");
            Assert.AreEqual(new Vec3(1f, 0f, 0f), normal);
        }

        // ------------------------------------------------------------------ a wall like the full body patient's

        private sealed class Wall
        {
            public LayeredTissueModel Model;
            public SoftBodyState S;
            public XPBDSolverCore Solver = new XPBDSolverCore();
            public SolverSettings Settings = new SolverSettings { Substeps = 6, Iterations = 1, EnableTearing = false };
            public const int SupportOwner = 900;
            public readonly HashSet<int> Released = new HashSet<int>();

            public void Step(int n = 1) { for (int i = 0; i < n; i++) Solver.Step(S, Settings, Dt); }

            /// <summary>As SoftBodyRestSupport: every particle held softly at rest, five times softer within 20 mm of a cut particle; released particles not held.</summary>
            public void Support()
            {
                S.RemoveAttachmentsOfOwner(SupportOwner);
                var cut = new List<Vec3>();
                for (int i = 0; i < S.ParticleCount; i++) if ((S.Flags[i] & ParticleFlags.CutGenerated) != 0) cut.Add(S.Positions[i]);
                for (int i = 0; i < S.ParticleCount; i++)
                {
                    if (S.InvMass[i] <= 0f || Released.Contains(i)) continue;
                    bool soft = false;
                    foreach (Vec3 c in cut) if (Vec3.DistanceSq(c, S.Positions[i]) < 0.02f * 0.02f) { soft = true; break; }
                    S.AddAttachment(i, S.RestPositions[i], soft ? 0.5f : 0.1f, 1f, SupportOwner);
                }
            }

            public void Release(WoundSpread spread)
            {
                foreach (var h in spread.Held) Released.Add(h.particle);
                Support();
            }
        }

        private static Wall MakeWall()
        {
            var spec = LayeredTissueSpec.AbdominalWall();
            spec.PinRim = true;
            spec.PinBottom = false;
            spec.AllowThroughCut = true;
            MeshData mesh = TissuePatchMesh.Grid(0.12f, 0.10f, 0.0045f, 0f);
            var scale = new float[mesh.VertexCount];
            for (int i = 0; i < scale.Length; i++) scale[i] = 0.55f; // about 17 mm: the patient's wall under the incision
            var w = new Wall();
            w.Model = LayeredTissueModel.Build(mesh, spec, out SoftBodyAssetData asset, scale);
            w.S = SoftBodyState.FromAsset(asset, MaterialPresetData.ByName(spec.Layers[0].Preset));
            w.Model.Attach(w.S);
            w.Support();
            w.Step(30);
            return w;
        }

        private static void Stroke(Wall w, float from, float to, float depth, Action eachStep = null)
        {
            var result = new LayeredCutResult();
            var up = new Vec3(0f, 1f, 0f);
            for (float x = from; x < to; x += 0.0015f)
            {
                eachStep?.Invoke();
                w.Step();
                float x1 = Math.Min(to, x + 0.0015f);
                w.Model.Cut(BladeSweep.FromSegments(new Vec3(x, 0f, 0f) + up * 0.02f, new Vec3(x, 0f, 0f) - up * depth, new Vec3(x1, 0f, 0f) + up * 0.02f, new Vec3(x1, 0f, 0f) - up * depth, Dt), result);
            }
            w.Support();
        }

        private static float Smooth(float t) => t * t * (3f - 2f * t);

        private static void Place(WoundBladeContact c, float half, float tip, float side)
        {
            BladeShape s = c.Shape;
            s.Centre = new Vec3(0f, tip + s.HalfHeight, side * half);
            c.Shape = s;
        }

        private static WoundBladeContact Contact(int owner, float side, float bevel)
        {
            var c = new WoundBladeContact(owner);
            BladeShape s = Blade(Vec3.Zero, bevel);
            s.Out = new Vec3(0f, 0f, side);
            s.EndReach = 0.0015f; // as the scripted surgeon's blades
            c.Shape = s;
            return c;
        }

        /// <summary>Blade surface points (1 mm apart, both faces) inside a tetrahedron of the wall, and particles inside a plate.</summary>
        /// <summary>Where the last Clipping call found blade points in tissue: near an end, at the lower edge, on the face, on the back.</summary>
        private static string ClipWhere = "";

        private static (int pointsInTissue, int particlesInPlate) Clipping(Wall w, params BladeShape[] blades)
        {
            int inTissue = 0, inPlate = 0, ends = 0, lower = 0, faceSide = 0, back = 0;
            var vol = w.S.Volume;
            Vec3[] p = w.S.Positions;
            foreach (BladeShape b in blades)
            {
                var points = new List<Vec3>();
                for (float a = -b.HalfWidth; a <= b.HalfWidth + 1e-6f; a += 0.001f)
                    for (float h = 0f; h <= 2f * b.HalfHeight + 1e-6f; h += 0.001f)
                        foreach (float t in new[] { -b.HalfThickness, b.HalfThickness })
                            points.Add(b.Centre + b.Along * a + b.Up * (h - b.HalfHeight) + b.Out * t);
                Bounds3 box = new Bounds3(points[0], points[0]);
                foreach (Vec3 q in points) box.Encapsulate(q);
                for (int i = 0; i < vol.Count; i++)
                {
                    ref var t = ref vol.Items[i];
                    Vec3 t0 = p[t.A], t1 = p[t.B], t2 = p[t.C], t3 = p[t.D];
                    var tb = new Bounds3(Vec3.Min(Vec3.Min(t0, t1), Vec3.Min(t2, t3)), Vec3.Max(Vec3.Max(t0, t1), Vec3.Max(t2, t3)));
                    if (!tb.Intersects(box)) continue;
                    foreach (Vec3 q in points)
                    {
                        if (!tb.Contains(q) || !InTet(q, t0, t1, t2, t3)) continue;
                        inTissue++;
                        Vec3 dq = q - b.Centre;
                        if (Math.Abs(Vec3.Dot(dq, b.Along)) > b.HalfWidth - 0.0015f) ends++;
                        else if (Vec3.Dot(dq, b.Up) + b.HalfHeight < 0.0015f) lower++;
                        else if (Vec3.Dot(dq, b.Out) > 0f) faceSide++;
                        else back++;
                    }
                }
                for (int i = 0; i < w.S.ParticleCount; i++)
                {
                    Vec3 d = p[i] - b.Centre;
                    if (Math.Abs(Vec3.Dot(d, b.Along)) < b.HalfWidth && Math.Abs(Vec3.Dot(d, b.Up)) < b.HalfHeight && Math.Abs(Vec3.Dot(d, b.Out)) < b.HalfThickness) inPlate++;
                }
            }
            ClipWhere = "ends " + ends + ", lower edge " + lower + ", face " + faceSide + ", back " + back;
            return (inTissue, inPlate);
        }

        private static bool InTet(Vec3 q, Vec3 a, Vec3 b, Vec3 c, Vec3 d)
        {
            float v = MathUtil.TetVolume(a, b, c, d);
            if (Math.Abs(v) < 1e-18f) return false;
            float s0 = MathUtil.TetVolume(q, b, c, d) / v, s1 = MathUtil.TetVolume(a, q, c, d) / v, s2 = MathUtil.TetVolume(a, b, q, d) / v, s3 = MathUtil.TetVolume(a, b, c, q) / v;
            const float e = 1e-4f;
            return s0 > e && s1 > e && s2 > e && s3 > e;
        }

        /// <summary>Mean z of a side's wound wall particles at a level, at the open points within 8 mm of the centre along the incision.</summary>
        private static float EdgeZ(Wall w, IncisionRecord rec, int side, int level = 0)
        {
            double sum = 0; int n = 0;
            for (int i = 0; i < rec.Count; i++)
            {
                if (!rec.IsOpen(i) || rec.Levels[i] <= level) continue;
                Vec3 at = w.S.Positions[w.Model.Node(side == 0 ? rec.SideA[i] : rec.SideB[i], level)];
                if (Math.Abs(at.x) > 0.008f) continue;
                sum += at.z; n++;
            }
            return n > 0 ? (float)(sum / n) : float.NaN;
        }

        /// <summary>The distance between the two wound edges (top particles) at the open point nearest to x.</summary>
        private static float GapAt(Wall w, IncisionRecord rec, float x)
        {
            int best = -1; float bd = float.MaxValue;
            for (int i = 0; i < rec.Count; i++)
            {
                if (!rec.IsOpen(i)) continue;
                float d = Math.Abs(w.S.RestPositions[w.Model.Node(rec.SideA[i], 0)].x - x);
                if (d < bd) { bd = d; best = i; }
            }
            return best < 0 ? 0f : Vec3.Distance(w.Model.TopPosition(rec.SideA[best]), w.Model.TopPosition(rec.SideB[best]));
        }

        private static string Gaps(Wall w, IncisionRecord rec)
        {
            var sb = new System.Text.StringBuilder();
            foreach (float x in new[] { -0.024f, -0.018f, -0.012f, 0f, 0.012f, 0.018f, 0.024f })
                sb.Append(' ').Append((x * 1000f).ToString("0")).Append(':').Append(Mm(GapAt(w, rec, x)));
            return sb.ToString();
        }

        private static string Mm(float v) => (v * 1000f).ToString("0.0");

        /// <summary>Level 0 particles near x = 0 on side +z: rest z -> z now (mm), the nearest to x = 0 for each rest z.</summary>
        private static string Profile(Wall w)
        {
            var best = new SortedDictionary<int, (float d, float z)>();
            for (int i = 0; i < w.S.ParticleCount; i++)
            {
                if (w.Model.NodeLevel(i) != 0) continue;
                Vec3 r = w.S.RestPositions[i];
                if (Math.Abs(r.x) > 0.003f || r.z < -0.0001f || (r.z < 0.0001f && w.S.Positions[i].z < 0f)) continue;
                int key = (int)Math.Round(r.z * 10000f);
                if (!best.TryGetValue(key, out var cur) || Math.Abs(r.x) < cur.d) best[key] = (Math.Abs(r.x), w.S.Positions[i].z);
            }
            var sb = new System.Text.StringBuilder();
            foreach (var kv in best) sb.Append(' ').Append((kv.Key / 10f).ToString("0.0")).Append("->").Append(Mm(kv.Value.z));
            return sb.ToString();
        }

        // ------------------------------------------------------------------ the spread field and the cut level limit

        [Test]
        public void SpreadFieldIsALensAlongTheIncisionAndEvenAcross()
        {
            Wall w = MakeWall();
            LayeredTissueModel m = w.Model;
            m.CutLevelLimit = 2;
            Stroke(w, -0.028f, 0.028f, 0.012f);
            m.CutLevelLimit = -1;
            IncisionRecord rec = m.Incisions.Incisions[0];
            var field = new List<(int particle, float scale)>();
            m.WoundSpreadField(rec, 0, Vec3.Zero, new Vec3(1f, 0f, 0f), 0.012f, 0.045f, field);
            Assert.Greater(field.Count, 100);
            var share = new Dictionary<int, float>();
            foreach (var (p, sc) in field) share[p] = sc;
            // The wound wall (top particles of side A's open points): 1 in front of the blade, then down to 0 at the
            // ends of the incision, linearly.
            float endX = 0f;
            for (int i = 0; i < rec.Count; i++) if (rec.IsOpen(i)) endX = Math.Max(endX, Math.Abs(w.S.RestPositions[m.Node(rec.SideA[i], 0)].x));
            int checkedEdge = 0;
            for (int i = 0; i < rec.Count; i++)
            {
                if (!rec.IsOpen(i)) continue;
                int top = m.Node(rec.SideA[i], 0);
                float x = Math.Abs(w.S.RestPositions[top].x);
                if (!share.TryGetValue(top, out float sc)) continue;
                float expected = x <= 0.012f ? 1f : Math.Max(0f, 1f - (x - 0.012f) / (endX - 0.012f));
                Assert.AreEqual(expected, sc, 0.06f, "wall share at " + Mm(x) + " mm along");
                checkedEdge++;
            }
            Assert.Greater(checkedEdge, 15);
            // Across: 1 - distance / radius, and every level the cut separated (0 and 1), not the level under it.
            int across = 0;
            foreach (var (p, sc) in field)
            {
                Vec3 r = w.S.RestPositions[p];
                if (Math.Abs(r.x) > 0.012f) continue;
                Assert.AreEqual(Math.Max(0f, 1f - Math.Abs(r.z) / 0.045f), sc, 0.03f);
                Assert.Less(m.NodeLevel(p), 2, "only the levels the incision separated");
                across++;
            }
            Assert.Greater(across, 30);
        }

        [Test]
        public void CutLevelLimitStopsTheCutAtALevel()
        {
            Wall w = MakeWall();
            LayeredTissueModel m = w.Model;
            m.CutLevelLimit = 2;
            Stroke(w, -0.02f, 0.02f, 0.015f); // deep enough to reach level 4 without the limit
            m.CutLevelLimit = -1;
            IncisionRecord rec = m.Incisions.Incisions[0];
            int deepest = 0, open = 0;
            for (int i = 0; i < rec.Count; i++) if (rec.IsOpen(i)) { open++; deepest = Math.Max(deepest, rec.Levels[i]); }
            Assert.Greater(open, 10);
            Assert.AreEqual(2, deepest, "the cut stops at level 2: the skin's two levels are separated, the fat under them joined");
            Assert.IsNull(m.Validate());
        }

        // ------------------------------------------------------------------ the scripted surgeon's retraction

        /// <summary>
        /// The scripted surgeon's retraction on a wall like the full body patient's (17 mm thick, rest supported, rim
        /// pinned): the incision through the skin into the fat (cut to level 2), two blades back to back down into it,
        /// out to 12 mm; the wall split under the open skin; the blades back to the line, the deeper layers taken too,
        /// down under the wall and out to 22.5 mm. Each blade carries a WoundSpread per set (the skin, then the deeper
        /// layers) and a WoundBladeContact; the rest support lets go of what the spreads hold.
        /// </summary>
        [TestCase(0.0015f)]
        [TestCase(0.003f)]
        public void BladesOpenTheSkinThenEveryLayer(float openLead)
        {
            Wall w = MakeWall();
            LayeredTissueModel m = w.Model;
            const float scale = 0.55f;
            float thickness = m.LevelDepth[m.LevelCount - 1] * scale;
            m.CutLevelLimit = 2;
            Stroke(w, -0.028f, 0.028f, thickness * 0.8f);
            m.CutLevelLimit = -1;
            w.Step(25);
            IncisionRecord rec = m.Incisions.Incisions[0];
            int plusZ = m.TopPosition(rec.SideA[rec.Count / 2]).z >= m.TopPosition(rec.SideB[rec.Count / 2]).z ? 0 : 1;
            float gape = GapAt(w, rec, 0f);
            var a = Contact(10, 1f, 0f);
            var b = Contact(11, -1f, 0f);
            const float entry = 0.00105f, above = 0.012f, face = 0.0015f;
            float tip = -(m.LevelDepth[1] * scale - 0.0002f);
            Place(a, entry, above, 1f); Place(b, entry, above, -1f);
            var along = new Vec3(1f, 0f, 0f);
            var skinA = new WoundSpread(20); var skinB = new WoundSpread(21);
            var deepA = new WoundSpread(22); var deepB = new WoundSpread(23);
            var spreads = new[] { skinA, skinB, deepA, deepB };
            foreach (var sp in spreads) sp.OpenLead = openLead;
            bool HeldByAny(int q) { foreach (var s in spreads) if (s.Holds(q)) return true; return false; }
            void Take(WoundSpread sa, WoundSpread sb)
            {
                sa.Take(m, w.S, rec, plusZ, Vec3.Zero, along, new Vec3(0f, 0f, 1f), 0.012f, 0.045f, HeldByAny);
                sb.Take(m, w.S, rec, 1 - plusZ, Vec3.Zero, along, new Vec3(0f, 0f, -1f), 0.012f, 0.045f, HeldByAny);
                w.Release(sa); w.Release(sb);
                a.Engage(m, w.S, rec, plusZ, Vec3.Zero, 0.04f);
                b.Engage(m, w.S, rec, 1 - plusZ, Vec3.Zero, 0.04f);
            }
            void StepAll(float half, float t)
            {
                Place(a, half, t, 1f); Place(b, half, t, -1f);
                foreach (var s in spreads)
                {
                    WoundBladeContact blade = s == skinA || s == deepA ? a : b;
                    s.Drive(w.S, half + face, blade.Shape.Centre - blade.Shape.Up * blade.Shape.HalfHeight, blade.Shape.Up);
                }
                a.Update(w.S); b.Update(w.S);
                w.Step();
            }
            int worstDuring = 0;
            string worstWhere = "";
            void Move(float half0, float half1, float tip0, float tip1, float seconds)
            {
                int steps = Math.Max(1, (int)(seconds / Dt));
                for (int k = 1; k <= steps; k++)
                {
                    float u = Smooth(k / (float)steps);
                    StepAll(half0 + (half1 - half0) * u, tip0 + (tip1 - tip0) * u);
                    if (k % 4 != 0) continue;
                    var c = Clipping(w, a.Shape, b.Shape);
                    if (c.pointsInTissue + c.particlesInPlate > worstDuring)
                    {
                        worstDuring = c.pointsInTissue + c.particlesInPlate;
                        worstWhere = "half " + Mm(half0 + (half1 - half0) * u) + " tip " + Mm(tip0 + (tip1 - tip0) * u) + ": points " + c.pointsInTissue + " (" + ClipWhere + "), particles " + c.particlesInPlate;
                    }
                }
            }
            Take(skinA, skinB);
            Move(entry, entry, above, tip, 0.8f);
            var clip = Clipping(w, a.Shape, b.Shape);
            TestContext.WriteLine("blades in: edges at " + Mm(EdgeZ(w, rec, plusZ)) + " and " + Mm(EdgeZ(w, rec, 1 - plusZ)) + " mm (gape " + Mm(gape) + " mm); inverted " + m.CountInvertedTets() + ", blade points in tissue " + clip.pointsInTissue + ", particles in plates " + clip.particlesInPlate);
            Assert.AreEqual(0, clip.particlesInPlate);
            float skinHalf = 0.012f - face;
            Move(entry, skinHalf, tip, tip, 1.4f);
            for (int k = 0; k < 20; k++) StepAll(skinHalf, tip);
            clip = Clipping(w, a.Shape, b.Shape);
            int skinInverted = m.CountInvertedTets();
            float gap0 = GapAt(w, rec, 0f), gap12 = GapAt(w, rec, 0.012f), gap24 = GapAt(w, rec, 0.024f);
            TestContext.WriteLine("skin open: edges at " + Mm(EdgeZ(w, rec, plusZ)) + " and " + Mm(EdgeZ(w, rec, 1 - plusZ)) + " mm (skin bottom " + Mm(EdgeZ(w, rec, plusZ, 1)) + "); gaps" + Gaps(w, rec) + "; inverted " + skinInverted + ", blade points in tissue " + clip.pointsInTissue + ", particles in plates " + clip.particlesInPlate);
            TestContext.WriteLine("profile across (rest z -> z):" + Profile(w));
            Assert.AreEqual(0.012f, EdgeZ(w, rec, plusZ), 0.0005f, "the skin edge at the blade face");
            Assert.AreEqual(0.012f, EdgeZ(w, rec, plusZ, 1), 0.0008f, "the whole skin, its bottom too");
            Assert.AreEqual(0, clip.particlesInPlate);
            Assert.LessOrEqual(clip.pointsInTissue, 5);
            Assert.Greater(gap12, gap0 * 0.85f, "straight on past the blade's end");
            Assert.Less(gap24, gap0 * 0.35f, "and closed towards the ends: a lens");
            Assert.Less(skinInverted, 150);

            // 3. The wall split under the open skin, two strokes along 80 %; the spreads keep the skin open.
            Action keep = () => StepAll(skinHalf, tip);
            Stroke(w, -0.022f, 0.022f, thickness * 0.6f, keep);
            Stroke(w, -0.022f, 0.022f, thickness + 0.005f, keep);
            for (int k = 0; k < 20; k++) StepAll(skinHalf, tip);
            rec = m.Incisions.Incisions[0];
            TestContext.WriteLine("split: " + m.Incisions.Count + " incision(s), skin at " + Mm(EdgeZ(w, rec, plusZ)) + " and " + Mm(EdgeZ(w, rec, 1 - plusZ)) + " mm; inverted " + m.CountInvertedTets());
            Assert.AreEqual(1, m.Incisions.Count);
            Assert.AreEqual(0.012f, EdgeZ(w, rec, plusZ), 0.0008f, "the skin stays open while the wall is split");
            // Back to the line (the skin comes with the blades), the deeper layers taken too, down under the wall, out.
            Move(skinHalf, entry, tip, tip, 0.9f);
            Take(deepA, deepB);
            for (int k = 0; k < 20; k++) StepAll(entry, tip);
            float deepTip = -(thickness + 0.0015f);
            Move(entry, entry, tip, deepTip, 1.2f);
            clip = Clipping(w, a.Shape, b.Shape);
            TestContext.WriteLine("blades down: inverted " + m.CountInvertedTets() + ", blade points in tissue " + clip.pointsInTissue + ", particles in plates " + clip.particlesInPlate);
            float woundHalf = 0.0225f - face;
            Move(entry, woundHalf, deepTip, deepTip, 1.6f);
            for (int k = 0; k < 20; k++) StepAll(woundHalf, deepTip);
            clip = Clipping(w, a.Shape, b.Shape);
            int inverted = m.CountInvertedTets();
            var levels = new System.Text.StringBuilder();
            for (int l = 0; l < m.LevelCount - 1; l++) levels.Append(' ').Append(l).Append(':').Append(Mm(EdgeZ(w, rec, plusZ, l))).Append('/').Append(Mm(EdgeZ(w, rec, 1 - plusZ, l)));
            TestContext.WriteLine("wound open: edges per level" + levels + " mm; gaps" + Gaps(w, rec) + "; inverted " + inverted + ", blade points in tissue " + clip.pointsInTissue + ", particles in plates " + clip.particlesInPlate);
            for (int l = 0; l < m.LevelCount - 1; l++)
            {
                Assert.AreEqual(0.0225f, EdgeZ(w, rec, plusZ, l), 0.0012f, "level " + l + " at the blade face");
                Assert.AreEqual(-0.0225f, EdgeZ(w, rec, 1 - plusZ, l), 0.0012f, "level " + l + " at the other blade's face");
            }
            TestContext.WriteLine("worst check while the blades moved: " + worstDuring + " (" + worstWhere + ")");
            Assert.AreEqual(0, clip.particlesInPlate, "no tissue inside the steel");
            Assert.LessOrEqual(clip.pointsInTissue, 5);
            Assert.Less(inverted, 150);
            Assert.Less(GapAt(w, rec, 0.024f), GapAt(w, rec, 0f) * 0.35f, "a lens");
        }

        /// <summary>
        /// Evidence (run by hand): the same wall with contact alone, no spread. The tissue next to each blade is crushed
        /// flat against its face: several millimetres of the edge collapse onto the steel and hundreds of tetrahedra
        /// turn inside out, while the tissue behind barely moves. More solver passes, a sliding rest support, a soft
        /// layer under the fat, friction, shape matching clusters and volume weighted link stiffness did not change
        /// that (October 2026).
        /// </summary>
        [Test, Explicit("evidence for the docs; about 10 s")]
        public void ContactAloneCrushesTheTissueNextToTheBlade()
        {
            Wall w = MakeWall();
            LayeredTissueModel m = w.Model;
            float thickness = m.LevelDepth[m.LevelCount - 1] * 0.55f;
            m.CutLevelLimit = 2;
            Stroke(w, -0.028f, 0.028f, thickness * 0.8f);
            m.CutLevelLimit = -1;
            w.Step(25);
            IncisionRecord rec = m.Incisions.Incisions[0];
            int plusZ = m.TopPosition(rec.SideA[rec.Count / 2]).z >= m.TopPosition(rec.SideB[rec.Count / 2]).z ? 0 : 1;
            var a = Contact(10, 1f, 0.0005f);
            var b = Contact(11, -1f, 0.0005f);
            float tip = -(m.LevelDepth[1] * 0.55f + 0.0006f);
            Place(a, 0.00105f, 0.012f, 1f); Place(b, 0.00105f, 0.012f, -1f);
            a.Engage(m, w.S, rec, plusZ, Vec3.Zero, 0.04f);
            b.Engage(m, w.S, rec, 1 - plusZ, Vec3.Zero, 0.04f);
            void Move(float half0, float half1, float tip0, float tip1, float seconds)
            {
                int steps = (int)(seconds / Dt);
                for (int k = 1; k <= steps; k++)
                {
                    float u = Smooth(k / (float)steps);
                    float half = half0 + (half1 - half0) * u, t = tip0 + (tip1 - tip0) * u;
                    Place(a, half, t, 1f); Place(b, half, t, -1f);
                    a.Update(w.S); b.Update(w.S);
                    w.Step();
                }
            }
            Move(0.00105f, 0.00105f, 0.012f, tip, 0.8f);
            Move(0.00105f, 0.0105f, tip, tip, 1.4f);
            for (int k = 0; k < 20; k++) { a.Update(w.S); b.Update(w.S); w.Step(); }
            int inverted = m.CountInvertedTets();
            TestContext.WriteLine("contact alone: edges at " + Mm(EdgeZ(w, rec, plusZ)) + " mm; gaps" + Gaps(w, rec) + "; inverted " + inverted);
            TestContext.WriteLine("profile across (rest z -> z):" + Profile(w));
            Assert.Greater(inverted, 200, "the tissue next to the blades collapses");
        }
    }
}
