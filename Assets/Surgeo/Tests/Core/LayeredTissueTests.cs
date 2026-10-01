using System;
using System.Collections.Generic;
using System.Diagnostics;
using NUnit.Framework;
using Surgeo.Core;
using Surgeo.Core.Deformable;
using Surgeo.Core.Geometry;
using Surgeo.Core.Tissue;

namespace Surgeo.Tests
{
    /// <summary>
    /// The layered tissue model (skin, fat, fascia, muscle as prisms of tetrahedra under a cuttable surface): build
    /// validity, exact incision paths, cuts that stop at a depth, continued strokes without bridges, deepening, wound
    /// walls, conservation of mass and volume, and a wound that gapes under the skin's pre tension.
    /// </summary>
    public class LayeredTissueTests
    {
        private const float Mm = 0.001f;

        private static LayeredTissueModel Make(float width, float length, float spacing, out SoftBodyState state, LayeredTissueSpec spec = null, float curvature = 0f)
        {
            spec ??= LayeredTissueSpec.AbdominalWall();
            MeshData mesh = TissuePatchMesh.Grid(width, length, spacing, curvature);
            var model = LayeredTissueModel.Build(mesh, spec, out SoftBodyAssetData asset);
            state = SoftBodyState.FromAsset(asset, MaterialPresetData.ByName(spec.Layers[0].Preset));
            model.Attach(state);
            return model;
        }

        /// <summary>A vertical blade (base 20 mm above the surface, tip depth below it) moved from (x0, z0) to (x1, z1) on the plane y = 0.</summary>
        private static BladeSweep Stroke(float x0, float z0, float x1, float z1, float depth)
        {
            var up = new Vec3(0f, 1f, 0f);
            var p0 = new Vec3(x0, 0f, z0);
            var p1 = new Vec3(x1, 0f, z1);
            return BladeSweep.FromSegments(p0 + up * 0.02f, p0 - up * depth, p1 + up * 0.02f, p1 - up * depth, 1f / 60f);
        }

        private static long FaceKey(int a, int b, int c)
        {
            if (a > b) (a, b) = (b, a);
            if (b > c) (b, c) = (c, b);
            if (a > b) (a, b) = (b, a);
            return ((long)a * 2000003L + b) * 2000003L + c;
        }

        /// <summary>Tetrahedron faces by particle set: count, and the opposite particle of the first tetrahedron.</summary>
        private static Dictionary<long, (int count, int opposite)> TetFaces(SoftBodyState s)
        {
            var faces = new Dictionary<long, (int, int)>();
            for (int i = 0; i < s.Volume.Count; i++)
            {
                var t = s.Volume.Items[i];
                int[] v = { t.A, t.B, t.C, t.D };
                for (int k = 0; k < 4; k++)
                {
                    int a = v[(k + 1) % 4], b = v[(k + 2) % 4], c = v[(k + 3) % 4];
                    long key = FaceKey(a, b, c);
                    faces[key] = faces.TryGetValue(key, out var e) ? (e.Item1 + 1, e.Item2) : (1, v[k]);
                }
            }
            return faces;
        }

        /// <summary>Connected components of the particles of one level, linked by distance constraints inside that level.</summary>
        private static int LevelComponents(LayeredTissueModel m, int level)
        {
            SoftBodyState s = m.State;
            var parent = new int[s.ParticleCount];
            for (int i = 0; i < parent.Length; i++) parent[i] = i;
            int Find(int x) { while (parent[x] != x) { parent[x] = parent[parent[x]]; x = parent[x]; } return x; }
            for (int i = 0; i < s.Distance.Count; i++)
            {
                var d = s.Distance.Items[i];
                if (m.NodeLevel(d.A) != level || m.NodeLevel(d.B) != level) continue;
                parent[Find(d.A)] = Find(d.B);
            }
            var roots = new HashSet<int>();
            for (int i = 0; i < s.ParticleCount; i++) if (m.NodeLevel(i) == level) roots.Add(Find(i));
            return roots.Count;
        }

        private static double ExpectedMass(LayeredTissueSpec spec, float area)
        {
            double m = 0;
            foreach (var l in spec.Layers) m += area * l.Thickness * MaterialPresetData.ByName(l.Preset).Density;
            return m;
        }

        private static void AssertConforming(SoftBodyState s)
        {
            foreach (var kv in TetFaces(s)) Assert.LessOrEqual(kv.Value.count, 2, "a triangle face is shared by more than two tetrahedra");
        }

        private static void AssertWoundDepth(LayeredTissueModel m, IncisionRecord rec)
        {
            for (int i = 0; i < rec.Count; i++)
            {
                if (!rec.IsOpen(i)) continue;
                int a = rec.SideA[i], b = rec.SideB[i], depth = rec.Levels[i];
                for (int l = 0; l < m.LevelCount; l++)
                {
                    if (l < depth) Assert.AreNotEqual(m.Node(a, l), m.Node(b, l), "level " + l + " above the cut depth " + depth + " must be split");
                    else Assert.AreEqual(m.Node(a, l), m.Node(b, l), "level " + l + " below the cut depth " + depth + " must stay shared");
                }
            }
        }

        private static void CountWalls(LayeredTissueModel m, out int[] cutWalls, out int[] rimWalls)
        {
            var tris = new List<int>(); var sub = new List<int>(); var cut = new List<bool>();
            m.BuildRenderTopology(tris, sub, cut);
            cutWalls = new int[m.SubMeshCount];
            rimWalls = new int[m.SubMeshCount];
            for (int t = 0; t < sub.Count; t++)
            {
                if (cut[t]) cutWalls[sub[t]]++;
                else rimWalls[sub[t]]++;
            }
        }

        [Test]
        public void BuildMakesConformingPositiveTetsWithExactVolumeAndMass()
        {
            var spec = LayeredTissueSpec.AbdominalWall();
            var model = Make(0.030f, 0.021f, 0.003f, out SoftBodyState s, spec);
            Assert.IsNull(model.Validate());
            Assert.AreEqual(6, model.LevelCount, "skin 1, fat 2, fascia 1, muscle 1 element layers");
            int intervals = model.LevelCount - 1;
            Assert.AreEqual(11 * 8, model.ColumnCount);
            Assert.AreEqual(11 * 8 * 6, s.ParticleCount);
            int tris = 10 * 7 * 2;
            Assert.AreEqual(tris * intervals * 3, s.Volume.Count);
            Assert.AreEqual(spec.TotalThickness * 0.030 * 0.021, model.TotalRestVolume(), 1e-4 * model.TotalRestVolume());
            Assert.AreEqual(ExpectedMass(spec, 0.030f * 0.021f), model.TotalMass(), 1e-4 * model.TotalMass());

            // Every face is shared by at most two tetrahedra, and the open faces are exactly the top, the bottom and the rim.
            var faces = TetFaces(s);
            int boundary = 0;
            foreach (var kv in faces)
            {
                Assert.LessOrEqual(kv.Value.count, 2);
                if (kv.Value.count == 1) boundary++;
            }
            int rimEdges = 2 * (10 + 7);
            Assert.AreEqual(2 * tris + 2 * rimEdges * intervals, boundary);

            // No duplicate distance constraints; layer indices and materials are per layer.
            var edges = new HashSet<long>();
            for (int i = 0; i < s.Distance.Count; i++)
            {
                var d = s.Distance.Items[i];
                Assert.IsTrue(edges.Add(Math.Min(d.A, d.B) * 100000L + Math.Max(d.A, d.B)), "duplicate distance constraint");
                Assert.That(d.Layer, Is.InRange(0, 3));
                Assert.Greater(d.Compliance, 0f);
            }
            // Each tetrahedron takes the bulk modulus of its own layer (compliance 36 V / K): the fat's is about 92 times
            // the skin's (skin 0.5 MPa, nu 0.45; fat 3.25 kPa, nu 0.47).
            float skinC = 0f, fatC = 0f;
            for (int i = 0; i < s.Volume.Count; i++)
            {
                var t = s.Volume.Items[i];
                float perVolume = t.Compliance / t.RestVolume;
                if (t.Layer == 0) skinC = perVolume;
                if (t.Layer == 1) fatC = perVolume;
            }
            float expected = MaterialPresetData.Skin().BulkModulus / MaterialPresetData.Fat().BulkModulus;
            Assert.AreEqual(expected, fatC / skinC, expected * 1e-3f);
            Assert.Greater(expected, 50f);

            // The render topology covers the top, the bottom and the rim walls of every layer, and no cut walls yet.
            CountWalls(model, out int[] cutWalls, out int[] rimWalls);
            Assert.AreEqual(tris, rimWalls[0]);
            Assert.AreEqual(tris, rimWalls[model.BottomSubMesh]);
            Assert.AreEqual(2 * rimEdges * 1, rimWalls[1], "skin rim walls");
            Assert.AreEqual(2 * rimEdges * 2, rimWalls[2], "fat rim walls");
            foreach (int c in cutWalls) Assert.AreEqual(0, c);
        }

        [Test]
        public void AttachRestoresLayersAfterTheAssetWasSerialized()
        {
            var spec = LayeredTissueSpec.AbdominalWall();
            var model = LayeredTissueModel.Build(TissuePatchMesh.Grid(0.03f, 0.02f, 0.004f), spec, out SoftBodyAssetData asset);
            SoftBodyAssetData copy = SoftBodyAssetSerializer.Deserialize(SoftBodyAssetSerializer.Serialize(asset));
            var state = SoftBodyState.FromAsset(copy, MaterialPresetData.Skin());
            model.Attach(state);
            Assert.IsNull(model.Validate());
            for (int i = 0; i < state.Volume.Count; i++)
            {
                Assert.AreEqual(asset.VolumeConstraints[i].Layer, state.Volume.Items[i].Layer);
                MaterialPresetData m = state.MaterialForLayer(state.Volume.Items[i].Layer);
                Assert.AreEqual(state.ComplianceForTet(state.Volume.Items[i].RestVolume, m), state.Volume.Items[i].Compliance, 1e-6f * state.Volume.Items[i].Compliance);
            }
            for (int i = 0; i < state.Distance.Count; i++) Assert.AreEqual(asset.DistanceConstraints[i].Layer, state.Distance.Items[i].Layer);
        }

        [Test]
        public void ThroughCutFollowsTheBladeAndStopsAtTheDepth()
        {
            var model = Make(0.040f, 0.030f, 0.003f, out SoftBodyState s);
            double mass0 = model.TotalMass(), vol0 = model.TotalRestVolume();
            const float z = 0.7f * Mm;
            var result = new LayeredCutResult();
            // 10 mm deep: through the skin (2.5 mm) and the upper fat element layer (to 11.5 mm; a level counts as reached
            // two thirds of the way through its element layer, here at 8.35 mm).
            Assert.IsTrue(model.Cut(Stroke(-0.025f, z, 0.025f, z, 0.010f), result), result.ToString());
            TestContext.WriteLine(result.ToString());

            Assert.AreEqual(1, model.Incisions.Count);
            IncisionRecord rec = model.Incisions.Incisions[0];
            Assert.GreaterOrEqual(rec.Count, 20, "the path is refined to about 2 mm");
            Assert.AreEqual(2, result.DeepestLevel);
            for (int i = 0; i < rec.Count; i++)
            {
                Assert.IsTrue(rec.IsOpen(i), "a through cut is open at every point, point " + i);
                Assert.AreEqual(2, rec.Levels[i]);
                // The path lies exactly on the blade plane z = 0.7 mm. The two ends are pinned rim columns, which never move:
                // there the path may use a rim column within the snap distance.
                float tol = i == 0 || i == rec.Count - 1 ? model.Spec.SnapFraction * model.Spec.RefineEdgeLength : 1e-6f;
                Assert.AreEqual(z, s.RestPositions[model.Node(rec.SideA[i], 0)].z, tol, "point " + i);
                Assert.AreEqual(z, s.RestPositions[model.Node(rec.SideB[i], 0)].z, tol, "point " + i);
                if (i > 0)
                {
                    float step = Vec3.Distance(s.RestPositions[model.Node(rec.SideA[i - 1], 0)], s.RestPositions[model.Node(rec.SideA[i], 0)]);
                    Assert.LessOrEqual(step, 2.5f * Mm, "path spacing");
                }
            }
            Assert.AreEqual(0.040f, rec.RestLength, 0.5f * Mm);
            AssertWoundDepth(model, rec);
            Assert.IsNull(model.Validate());
            AssertConforming(s);
            Assert.AreEqual(mass0, model.TotalMass(), 1e-5 * mass0, "mass is conserved");
            Assert.AreEqual(vol0, model.TotalRestVolume(), 1e-5 * vol0, "volume is conserved");

            // The top and the first fat level are two pieces; the wound bottom (level 2) and below stay one.
            Assert.AreEqual(2, LevelComponents(model, 0));
            Assert.AreEqual(2, LevelComponents(model, 1));
            Assert.AreEqual(1, LevelComponents(model, 2));
            Assert.AreEqual(1, LevelComponents(model, model.LevelCount - 1));

            // Walls: skin (1 element layer) and the first fat element layer, both wound edges, two triangles per quad.
            CountWalls(model, out int[] cutWalls, out _);
            int segments = rec.Count - 1;
            Assert.AreEqual(4 * segments, cutWalls[1], "skin wound walls");
            Assert.AreEqual(4 * segments, cutWalls[2], "fat wound walls");
            Assert.AreEqual(0, cutWalls[3], "fascia is not cut");
            Assert.AreEqual(0, cutWalls[4], "muscle is not cut");

            // Every rendered triangle is an open face of a tetrahedron, wound outward.
            var faces = TetFaces(s);
            var tris = new List<int>(); var sub = new List<int>();
            model.BuildRenderTopology(tris, sub, null);
            for (int t = 0; t < tris.Count; t += 3)
            {
                int a = tris[t], b = tris[t + 1], c = tris[t + 2];
                Assert.IsTrue(faces.TryGetValue(FaceKey(a, b, c), out var f), "render triangle is not a tetrahedron face");
                Assert.AreEqual(1, f.count, "render triangle is inside the tissue");
                Vec3 pa = s.RestPositions[a];
                float side = Vec3.Dot(Vec3.Cross(s.RestPositions[b] - pa, s.RestPositions[c] - pa), s.RestPositions[f.opposite] - pa);
                Assert.Less(side, 0f, "render triangle faces into the tissue");
            }
        }

        [Test]
        public void ClosedCutKeepsBothEndsAndTheSurfaceInOnePiece()
        {
            var model = Make(0.040f, 0.030f, 0.003f, out SoftBodyState s);
            double mass0 = model.TotalMass();
            var result = new LayeredCutResult();
            Assert.IsTrue(model.Cut(Stroke(-0.010f, 0.0013f, 0.010f, 0.0013f, 0.010f), result), result.ToString());
            IncisionRecord rec = model.Incisions.Incisions[0];
            Assert.IsFalse(rec.IsOpen(0), "start is closed");
            Assert.IsFalse(rec.IsOpen(rec.Count - 1), "end is closed");
            for (int i = 1; i < rec.Count - 1; i++) Assert.IsTrue(rec.IsOpen(i), "point " + i + " is open");
            Assert.AreEqual(rec.SideA[rec.Count - 1], rec.Tip);
            // The ends are closed columns: each can stop up to the snap distance before or after the blade's end point.
            Assert.AreEqual(0.020f, rec.RestLength, 2f * model.Spec.SnapFraction * model.Spec.RefineEdgeLength);
            Assert.AreEqual(1, LevelComponents(model, 0));
            AssertWoundDepth(model, rec);
            Assert.IsNull(model.Validate());
            AssertConforming(s);
            Assert.AreEqual(mass0, model.TotalMass(), 1e-5 * mass0);
            CountWalls(model, out int[] cutWalls, out _);
            Assert.Greater(cutWalls[1], 0);
            Assert.Greater(cutWalls[2], 0);
        }

        [Test]
        public void SmallStrokesContinueOneIncisionWithoutBridges()
        {
            var model = Make(0.040f, 0.030f, 0.003f, out SoftBodyState s);
            double mass0 = model.TotalMass();
            var result = new LayeredCutResult();
            const float z = -2.2f * Mm;
            int cuts = 0;
            double worst = 0;
            for (int k = 0; k < 20; k++)
            {
                float x0 = -0.010f + k * Mm, x1 = x0 + Mm;
                if (model.Cut(Stroke(x0, z, x1, z, 0.008f), result)) cuts++;
                worst = Math.Max(worst, result.Milliseconds);
            }
            TestContext.WriteLine("strokes that cut: " + cuts + ", worst stroke " + worst.ToString("0.00") + " ms");
            Assert.AreEqual(1, model.Incisions.Count, "one incision, not one per stroke");
            IncisionRecord rec = model.Incisions.Incisions[0];
            Assert.GreaterOrEqual(rec.Strokes, 10);
            Assert.IsFalse(rec.IsOpen(0));
            for (int i = 1; i < rec.Count - 1; i++) Assert.IsTrue(rec.IsOpen(i), "bridge of tissue at point " + i + " of " + rec.Count);
            Assert.AreEqual(0.020f, rec.RestLength, 1.5f * Mm);
            for (int i = 0; i < rec.Count; i++)
                Assert.AreEqual(z, s.RestPositions[model.Node(rec.SideA[i], 0)].z, 0.2f * model.Spec.SnapFraction * model.Spec.RefineEdgeLength, "the path stays on the stroke line");
            AssertWoundDepth(model, rec);
            Assert.IsNull(model.Validate());
            AssertConforming(s);
            Assert.AreEqual(mass0, model.TotalMass(), 1e-5 * mass0);
        }

        /// <summary>A blade edge leaning back lean degrees from vertical, its entry point at (x, 0, z), moving along +x.</summary>
        private static void LeaningBlade(float x, float z, float depth, float lean, out Vec3 edgeBase, out Vec3 edgeTip)
        {
            float r = lean * (float)Math.PI / 180f;
            edgeTip = new Vec3(x + depth * (float)Math.Tan(r), -depth, z);
            edgeBase = edgeTip + new Vec3(-(float)Math.Sin(r), (float)Math.Cos(r), 0f) * 0.033f;
        }

        /// <summary>
        /// The stroke of the cutting lab: the blade moves 25 mm/s, the solver runs between the cuts (so the wound gapes
        /// and its tip moves while the blade travels) and a cut is made per millimetre of travel. Vertical and leaning
        /// blades must give one incision without bridges, cut to the same level all along.
        /// </summary>
        [Test]
        public void StrokeWhileTheWoundGapesStaysOneIncision([Values(0f, 35f)] float lean)
        {
            var model = Make(0.060f, 0.040f, 0.004f, out SoftBodyState s);
            var settings = new SolverSettings { Substeps = 6, Iterations = 1, EnableTearing = false };
            var solver = new XPBDSolverCore();
            const float dt = 1f / 60f;
            for (int i = 0; i < 30; i++) solver.Step(s, settings, dt);
            var result = new LayeredCutResult();
            const float depth = 0.010f, step = 0.025f * dt;
            float x = -0.020f;
            LeaningBlade(x, 0f, depth, lean, out Vec3 b0, out Vec3 t0);
            int cuts = 0, k = 0;
            while (x < 0.020f)
            {
                x = Math.Min(0.020f, x + step);
                solver.Step(s, settings, dt);
                if (++k % 3 != 0 && x < 0.020f) continue;
                LeaningBlade(x, 0f, depth, lean, out Vec3 b1, out Vec3 t1);
                if (model.Cut(BladeSweep.FromSegments(b0, t0, b1, t1, dt), result)) cuts++;
                b0 = b1; t0 = t1;
            }
            TestContext.WriteLine("lean " + lean + ": " + cuts + " cuts, " + model.Incisions.Count + " incisions");
            Assert.AreEqual(1, model.Incisions.Count, "one incision");
            IncisionRecord rec = model.Incisions.Incisions[0];
            for (int i = 1; i < rec.Count - 1; i++) Assert.IsTrue(rec.IsOpen(i), "bridge of tissue at point " + i + " of " + rec.Count);
            int shallow = 0;
            for (int i = 1; i < rec.Count - 1; i++) if (rec.Levels[i] < 2) shallow++;
            Assert.LessOrEqual(shallow, 1, "10 mm reaches level 2 (through the skin into the fat) all along");
            Assert.Greater(rec.RestLength, 0.035f);
            Assert.IsNull(model.Validate());
            AssertConforming(s);
            Assert.AreEqual(0, model.CountInvertedTets());
        }

        /// <summary>
        /// The script of the cutting lab on its patch (100 x 80 mm): a 60 mm incision 10 mm deep, a deepening pass to
        /// 19 mm that starts and ends inside the wound, and a curved stroke 3 mm deep (x = 22 mm sin a, bow 11 mm
        /// (1 - cos a), a from -50 to 50 degrees: 35 mm long) with the blade turning along it; the solver runs between the cuts, so the wounds gape while the blade
        /// travels. Vertical and leaning blades must give exactly two incisions without bridges. At the start of every
        /// continued cut the blade edge passes exactly through the incision tip, where triangle crossings are fragile.
        /// The cases after the first two are variants (blade lean, stroke offset, speed, mesh spacing, cut rate) of the
        /// kind that broke an incision in two in a randomised search before the fixes described in
        /// Docs/LayeredTissueCutting.md (Strokes). The outcome is sensitive to rounding, so a variant is coverage, not an
        /// exact replay (on the cutter before those fixes, one of these five fails).
        /// </summary>
        [TestCase(0f, 0f, 1f, 0.004f, 3)]
        [TestCase(35f, 0f, 1f, 0.004f, 3)]
        [TestCase(20f, 0.0013f, 1f, 0.004f, 3)]
        [TestCase(0f, 0.0013f, 1.3f, 0.004f, 3)]
        [TestCase(46.361332f, -0.0013273164f, 1.20728f, 0.005f, 2)]
        public void CuttingLabScriptGivesTwoCleanIncisions(float lean, float offset, float speedScale, float spacing, int cutEvery)
        {
            var model = Make(0.100f, 0.080f, spacing, out SoftBodyState s);
            var settings = new SolverSettings { Substeps = 6, Iterations = 1, EnableTearing = false };
            var solver = new XPBDSolverCore();
            const float dt = 1f / 60f;
            float speed = 0.025f * speedScale;
            var result = new LayeredCutResult();
            float r = lean * (float)Math.PI / 180f;
            void Pose(Vec3 p, Vec3 dir, float depth, out Vec3 edgeBase, out Vec3 edgeTip)
            {
                edgeTip = p + dir * (depth * (float)Math.Tan(r)) - new Vec3(0f, depth, 0f);
                edgeBase = edgeTip + dir * (-(float)Math.Sin(r) * 0.033f) + new Vec3(0f, (float)Math.Cos(r) * 0.033f, 0f);
            }
            // Blade entry point along a polyline on y = 0, one cut per cutEvery steps (3: about 1.25 mm), then 21 steps to settle.
            void Stroke(List<Vec3> path, float depth, float v)
            {
                float total = 0f;
                for (int i = 1; i < path.Count; i++) total += Vec3.Distance(path[i - 1], path[i]);
                Vec3 At(float d, out Vec3 dir)
                {
                    for (int i = 1; i < path.Count; i++)
                    {
                        float seg = Vec3.Distance(path[i - 1], path[i]);
                        dir = (path[i] - path[i - 1]) * (1f / seg);
                        if (d <= seg || i == path.Count - 1) return path[i - 1] + dir * Math.Min(d, seg);
                        d -= seg;
                    }
                    dir = new Vec3(1f, 0f, 0f);
                    return path[path.Count - 1];
                }
                Pose(At(0f, out Vec3 d0), d0, depth, out Vec3 b0, out Vec3 t0);
                float travelled = 0f;
                int k = 0;
                while (travelled < total)
                {
                    travelled = Math.Min(total, travelled + v * dt);
                    solver.Step(s, settings, dt);
                    if (++k % cutEvery != 0 && travelled < total) continue;
                    Pose(At(travelled, out Vec3 d1), d1, depth, out Vec3 b1, out Vec3 t1);
                    model.Cut(BladeSweep.FromSegments(b0, t0, b1, t1, dt), result);
                    b0 = b1; t0 = t1;
                }
                for (int i = 0; i < 21; i++) solver.Step(s, settings, dt);
            }
            for (int i = 0; i < 60; i++) solver.Step(s, settings, dt);
            Stroke(new List<Vec3> { new Vec3(-0.034f, 0f, offset), new Vec3(0.030f, 0f, offset) }, 0.010f, speed);
            Assert.AreEqual(1, model.Incisions.Count, "the straight stroke is one incision");
            for (int i = 0; i < 90; i++) solver.Step(s, settings, dt);
            Stroke(new List<Vec3> { new Vec3(-0.028f, 0f, offset), new Vec3(0.028f, 0f, offset) }, 0.019f, speed * 0.8f);
            Assert.AreEqual(1, model.Incisions.Count, "deepening makes no new incision");
            var arc = new List<Vec3>();
            for (int i = 0; i <= 24; i++)
            {
                float a = (-50f + 100f * i / 24f) * (float)Math.PI / 180f;
                arc.Add(new Vec3(0.022f * (float)Math.Sin(a), 0f, offset + 0.033f - 0.011f * (float)Math.Cos(a)));
            }
            Vec3 lead = (arc[1] - arc[0]).Normalized;
            arc.Insert(0, arc[0] - lead * 0.004f);
            for (int i = 0; i < 60; i++) solver.Step(s, settings, dt);
            Stroke(arc, 0.003f, speed);

            TestContext.WriteLine("lean " + lean + ": " + model.Incisions.Count + " incisions, " + model.CountInvertedTets() + " inverted of " + s.Volume.Count);
            Assert.AreEqual(2, model.Incisions.Count, "the curved stroke is one more incision");
            foreach (IncisionRecord rec in model.Incisions.Incisions)
                for (int i = 1; i < rec.Count - 1; i++) Assert.IsTrue(rec.IsOpen(i), "bridge of tissue at point " + i + " of " + rec.Count + " (incision " + rec.Id + ")");
            IncisionRecord first = model.Incisions.Incisions[0], curved = model.Incisions.Incisions[1];
            Assert.Greater(first.RestLength, 0.060f);
            Assert.Greater(curved.RestLength, 0.036f, "the curve with its run up is 39 mm long");
            int shallow = 0;
            for (int i = 0; i < first.Count; i++)
                if (Math.Abs(s.RestPositions[model.Node(first.SideA[i], 0)].x) < 0.026f && first.Levels[i] < 3) shallow++;
            Assert.AreEqual(0, shallow, "the deepening pass (x from -28 to 28 mm) reaches level 3 (under the fat) along the wound");
            Assert.IsNull(model.Validate());
            AssertConforming(s);
            Assert.LessOrEqual(model.CountInvertedTets(), s.Volume.Count / 1000, "at most 0.1 % inverted tetrahedra");
        }

        [Test]
        public void AStrokeFromTheStartExtendsTheIncisionBackwards()
        {
            var model = Make(0.040f, 0.030f, 0.003f, out SoftBodyState s);
            var result = new LayeredCutResult();
            for (int k = 0; k < 8; k++) model.Cut(Stroke(k * Mm, 0.0011f, (k + 1) * Mm, 0.0011f, 0.010f), result);
            Assert.AreEqual(1, model.Incisions.Count);
            // Now from the start (x = 0) the other way.
            for (int k = 0; k < 8; k++) model.Cut(Stroke(-k * Mm, 0.0011f, -(k + 1) * Mm, 0.0011f, 0.010f), result);
            Assert.AreEqual(1, model.Incisions.Count, "the second stroke continues the incision at its start");
            IncisionRecord rec = model.Incisions.Incisions[0];
            Assert.IsFalse(rec.IsOpen(0));
            Assert.IsFalse(rec.IsOpen(rec.Count - 1));
            for (int i = 1; i < rec.Count - 1; i++) Assert.IsTrue(rec.IsOpen(i), "bridge at point " + i + " of " + rec.Count);
            Assert.AreEqual(0.016f, rec.RestLength, 2f * model.Spec.SnapFraction * model.Spec.RefineEdgeLength);
            // Straight: every point on the stroke line (z = 1.1 mm), within a fifth of the snap distance.
            for (int i = 0; i < rec.Count; i++)
                Assert.AreEqual(0.0011f, s.RestPositions[model.Node(rec.SideA[i], 0)].z, 0.2f * model.Spec.SnapFraction * model.Spec.RefineEdgeLength, "point " + i);
            AssertWoundDepth(model, rec);
            Assert.IsNull(model.Validate());
            AssertConforming(s);
        }

        [Test]
        public void ThroughCutFlagCutsTheWholeWall()
        {
            // The abdominal wall over the peritoneal cavity: no floor, a deep enough blade cuts every level.
            LayeredTissueSpec spec = LayeredTissueSpec.AbdominalWall();
            spec.AllowThroughCut = true;
            spec.PinBottom = false;
            var model = Make(0.040f, 0.030f, 0.003f, out SoftBodyState s, spec);
            double mass0 = model.TotalMass();
            var result = new LayeredCutResult();
            Assert.IsTrue(model.Cut(Stroke(-0.010f, 0.0004f, 0.010f, 0.0004f, spec.TotalThickness + 0.01f), result), result.ToString());
            IncisionRecord rec = model.Incisions.Incisions[0];
            int open = 0;
            for (int i = 0; i < rec.Count; i++) if (rec.IsOpen(i)) { open++; Assert.AreEqual(model.LevelCount, rec.Levels[i], "cut through, bottom level included"); }
            Assert.Greater(open, 3);
            Assert.IsNull(model.Validate());
            AssertConforming(s);
            Assert.AreEqual(mass0, model.TotalMass(), 1e-5 * mass0);
            Assert.AreEqual(1, model.CountPieces(), "a slit that ends inside the wall keeps it in one piece");

            // Without the flag the same blade stops one level above the bottom.
            var floor = Make(0.040f, 0.030f, 0.003f, out _, LayeredTissueSpec.AbdominalWall());
            Assert.IsTrue(floor.Cut(Stroke(-0.010f, 0.0004f, 0.010f, 0.0004f, spec.TotalThickness + 0.01f), result), result.ToString());
            IncisionRecord rec2 = floor.Incisions.Incisions[0];
            for (int i = 0; i < rec2.Count; i++) if (rec2.IsOpen(i)) Assert.Less(rec2.Levels[i], floor.LevelCount);
        }

        [Test]
        public void ColumnThicknessScaleSetsTheCutDepth()
        {
            // A wall built at half thickness: a blade at half the depth reaches the same level as on a full wall.
            LayeredTissueSpec spec = LayeredTissueSpec.AbdominalWall();
            MeshData mesh = TissuePatchMesh.Grid(0.040f, 0.030f, 0.003f, 0f);
            var half = new float[mesh.VertexCount];
            for (int i = 0; i < half.Length; i++) half[i] = 0.5f;
            var thin = LayeredTissueModel.Build(mesh, spec, out SoftBodyAssetData asset, half);
            thin.Attach(SoftBodyState.FromAsset(asset, MaterialPresetData.ByName(spec.Layers[0].Preset)));
            var full = Make(0.040f, 0.030f, 0.003f, out _, LayeredTissueSpec.AbdominalWall());
            var r = new LayeredCutResult();
            Assert.IsTrue(full.Cut(Stroke(-0.010f, 0.0004f, 0.010f, 0.0004f, 0.012f), r), r.ToString());
            Assert.IsTrue(thin.Cut(Stroke(-0.010f, 0.0004f, 0.010f, 0.0004f, 0.006f), r), r.ToString());
            IncisionRecord a = full.Incisions.Incisions[0], b = thin.Incisions.Incisions[0];
            int la = -1, lb = -1;
            for (int i = 0; i < a.Count; i++) if (a.IsOpen(i)) la = Math.Max(la, a.Levels[i]);
            for (int i = 0; i < b.Count; i++) if (b.IsOpen(i)) lb = Math.Max(lb, b.Levels[i]);
            Assert.Greater(la, 1);
            Assert.AreEqual(la, lb, "the levels follow the column's thickness");
            Assert.IsNull(thin.Validate());
        }

        [Test]
        public void SecondPassDeepensTheWound()
        {
            var model = Make(0.040f, 0.030f, 0.003f, out SoftBodyState s);
            double mass0 = model.TotalMass();
            var result = new LayeredCutResult();
            Assert.IsTrue(model.Cut(Stroke(-0.010f, 0.0004f, 0.010f, 0.0004f, 0.003f), result), result.ToString());
            IncisionRecord rec = model.Incisions.Incisions[0];
            for (int i = 0; i < rec.Count; i++) if (rec.IsOpen(i)) Assert.AreEqual(1, rec.Levels[i], "skin only");
            CountWalls(model, out int[] walls1, out _);
            Assert.Greater(walls1[1], 0);
            Assert.AreEqual(0, walls1[2], "the fat is not cut yet");

            Assert.IsTrue(model.Cut(Stroke(-0.010f, 0.0004f, 0.010f, 0.0004f, 0.019f), result), result.ToString());
            TestContext.WriteLine(result.ToString());
            Assert.AreEqual(1, model.Incisions.Count, "the same incision");
            Assert.Greater(result.DeepenedColumns, 0);
            for (int i = 0; i < rec.Count; i++) if (rec.IsOpen(i)) Assert.AreEqual(3, rec.Levels[i], "deepened through the fat to the fascia");
            AssertWoundDepth(model, rec);
            Assert.IsNull(model.Validate());
            AssertConforming(s);
            Assert.AreEqual(mass0, model.TotalMass(), 1e-5 * mass0);
            CountWalls(model, out int[] walls2, out _);
            Assert.Greater(walls2[2], 0, "fat walls now");
            Assert.AreEqual(0, walls2[3], "fascia still whole");
        }

        [Test]
        public void CutOnACurvedPatchFollowsTheSurface()
        {
            const float r = 0.15f;
            var model = Make(0.040f, 0.030f, 0.003f, out SoftBodyState s, null, r);
            // Stroke across the curve (along X): the blade tip follows the surface 10 mm below it.
            var result = new LayeredCutResult();
            int cuts = 0;
            for (int k = 0; k < 30; k++)
            {
                float x0 = -0.015f + k * Mm, x1 = x0 + Mm;
                Vec3 p0 = TissuePatchMesh.Bend(x0, 0.0009f, r), p1 = TissuePatchMesh.Bend(x1, 0.0009f, r);
                Vec3 n0 = new Vec3(MathF.Sin(x0 / r), MathF.Cos(x0 / r), 0f), n1 = new Vec3(MathF.Sin(x1 / r), MathF.Cos(x1 / r), 0f);
                var sweep = BladeSweep.FromSegments(p0 + n0 * 0.02f, p0 - n0 * 0.010f, p1 + n1 * 0.02f, p1 - n1 * 0.010f, 1f / 60f);
                if (model.Cut(sweep, result)) cuts++;
            }
            Assert.AreEqual(1, model.Incisions.Count);
            IncisionRecord rec = model.Incisions.Incisions[0];
            for (int i = 1; i < rec.Count - 1; i++)
            {
                Assert.IsTrue(rec.IsOpen(i), "bridge at point " + i);
                Assert.AreEqual(2, rec.Levels[i], "same depth below the curved surface");
            }
            // Every blade plane holds the line z = 0.9 mm, so the path does too: exactly where a snapped column could move
            // onto it, else within a fifth of the snap distance (a column that could not move without spoiling its triangles).
            float halfSnap = 0.2f * model.Spec.SnapFraction * model.Spec.RefineEdgeLength;
            int exact = 0;
            float worst = 0f;
            for (int i = 0; i < rec.Count; i++)
            {
                float err = Math.Abs(s.RestPositions[model.Node(rec.SideA[i], 0)].z - 0.0009f);
                Assert.LessOrEqual(err, halfSnap, "point " + i);
                if (err < 1e-6f) exact++;
                worst = Math.Max(worst, err);
            }
            TestContext.WriteLine("curved path: " + exact + " of " + rec.Count + " points exact, worst " + (worst * 1000f).ToString("0.000") + " mm");
            Assert.GreaterOrEqual(exact, rec.Count * 9 / 10, "most points exact");
            Assert.AreEqual(0.030f, rec.RestLength, 1.5f * Mm);
            AssertWoundDepth(model, rec);
            Assert.IsNull(model.Validate());
            AssertConforming(s);
        }

        [Test]
        public void PreTensionedSkinMakesTheWoundGape()
        {
            var model = Make(0.060f, 0.040f, 0.003f, out SoftBodyState s);
            var settings = SolverSettings.QuestBalanced;
            settings.Gravity = Vec3.Zero;
            settings.EnableTearing = false;
            var solver = new XPBDSolverCore();
            const float dt = 1f / 60f;
            for (int i = 0; i < 60; i++) solver.Step(s, settings, dt);
            Assert.AreEqual(0, model.CountInvertedTets(), "settled without inverted tetrahedra");

            var result = new LayeredCutResult();
            Assert.IsTrue(model.Cut(Stroke(-0.015f, 0.0007f, 0.015f, 0.0007f, 0.008f), result), result.ToString());
            IncisionRecord rec = model.Incisions.Incisions[0];
            float gapNow = model.WoundSeparation(rec, out _);
            Assert.Less(gapNow, 1e-5f, "the wound edges start together");
            for (int i = 0; i < 120; i++) solver.Step(s, settings, dt);
            float gap = model.WoundSeparation(rec, out float maxGap);
            TestContext.WriteLine("gape after 2 s: median " + (gap * 1000f).ToString("0.00") + " mm, max " + (maxGap * 1000f).ToString("0.00") + " mm");
            for (int i = 0; i < s.ParticleCount; i++) Assert.IsTrue(s.Positions[i].IsFinite, "particle " + i + " is not finite");
            Assert.AreEqual(0, model.CountInvertedTets(), "no inverted tetrahedra");
            Assert.Greater(gap, 1.0f * Mm, "the pre tensioned skin pulls the wound open");
            Assert.Less(maxGap, 15f * Mm, "the wound opens, it does not explode");

            // Without pre tension the same cut stays nearly closed.
            var spec = LayeredTissueSpec.AbdominalWall();
            spec.Layers[0].InPlanePrestretch = 1f;
            var flat = Make(0.060f, 0.040f, 0.003f, out SoftBodyState s2, spec);
            for (int i = 0; i < 60; i++) solver.Step(s2, settings, dt);
            Assert.IsTrue(flat.Cut(Stroke(-0.015f, 0.0007f, 0.015f, 0.0007f, 0.008f), result));
            for (int i = 0; i < 120; i++) solver.Step(s2, settings, dt);
            float gap2 = flat.WoundSeparation(flat.Incisions.Incisions[0], out _);
            TestContext.WriteLine("without pre tension: median " + (gap2 * 1000f).ToString("0.00") + " mm");
            Assert.Less(gap2, gap * 0.5f);
        }

        private static float MinRestEdge(SoftBodyState s)
        {
            float min = float.MaxValue;
            for (int i = 0; i < s.Distance.Count; i++)
            {
                var d = s.Distance.Items[i];
                min = Math.Min(min, Vec3.Distance(s.RestPositions[d.A], s.RestPositions[d.B]));
            }
            return min;
        }

        /// <summary>
        /// Random wandering strokes (turning paths, varying depth and step length, new incisions that cross old ones): the
        /// model must stay consistent, conforming and mass conserving after every stroke, with no degenerate edges.
        /// </summary>
        [Test]
        public void RandomStrokesKeepTheModelConsistent([Values(1, 2, 3, 4, 5)] int seed)
        {
            var rng = new Random(seed);
            var model = Make(0.050f, 0.040f, 0.003f, out SoftBodyState s);
            double mass0 = model.TotalMass();
            var result = new LayeredCutResult();
            int cuts = 0, strokes = 0;
            for (int incision = 0; incision < 4; incision++)
            {
                float x = (float)(rng.NextDouble() - 0.5) * 0.030f, z = (float)(rng.NextDouble() - 0.5) * 0.024f;
                float heading = (float)(rng.NextDouble() * Math.PI * 2.0);
                float depth = 0.002f + (float)rng.NextDouble() * 0.018f;
                int n = 8 + rng.Next(18);
                for (int k = 0; k < n; k++)
                {
                    heading += (float)(rng.NextDouble() - 0.5) * 0.6f;
                    float step = 0.0005f + (float)rng.NextDouble() * 0.0020f;
                    float x1 = x + MathF.Cos(heading) * step, z1 = z + MathF.Sin(heading) * step;
                    depth = Math.Max(0.001f, depth + (float)(rng.NextDouble() - 0.5) * 0.004f);
                    if (model.Cut(Stroke(x, z, x1, z1, depth), result)) cuts++;
                    strokes++;
                    x = x1; z = z1;
                    string err = model.Validate();
                    Assert.IsNull(err, "seed " + seed + " stroke " + strokes + ": " + err);
                }
                AssertConforming(s);
                foreach (IncisionRecord rec in model.Incisions.Incisions) AssertWoundDepth(model, rec);
            }
            float minEdge = MinRestEdge(s);
            TestContext.WriteLine("seed " + seed + ": " + strokes + " strokes, " + cuts + " cut, " + model.Incisions.Count + " incisions, " +
                                  s.ParticleCount + " particles, shortest edge " + (minEdge * 1000f).ToString("0.000") + " mm");
            Assert.Greater(cuts, strokes / 3);
            Assert.AreEqual(mass0, model.TotalMass(), 1e-5 * mass0, "mass is conserved");
            Assert.Greater(minEdge, 0.08f * Mm, "no slivers: the shortest edge stays near half the snap distance (0.12 mm)");
            var settings = SolverSettings.QuestBalanced;
            settings.Gravity = Vec3.Zero;
            settings.EnableTearing = false;
            var solver = new XPBDSolverCore();
            for (int i = 0; i < 60; i++) solver.Step(s, settings, 1f / 60f);
            for (int i = 0; i < s.ParticleCount; i++) Assert.IsTrue(s.Positions[i].IsFinite, "particle " + i + " is not finite");
            int inverted = model.CountInvertedTets();
            TestContext.WriteLine("inverted tetrahedra after 1 s: " + inverted + " of " + s.Volume.Count);
            Assert.LessOrEqual(inverted, s.Volume.Count / 1000, "at most 0.1 % inverted tetrahedra");
        }

        [Test]
        public void RetractorsOpenADeepWoundWithoutCrushingIt()
        {
            var model = Make(0.10f, 0.08f, 0.004f, out SoftBodyState s);
            var settings = new SolverSettings { Substeps = 6, Iterations = 1, EnableTearing = false };
            var solver = new XPBDSolverCore();
            const float dt = 1f / 60f;
            for (int i = 0; i < 60; i++) solver.Step(s, settings, dt);
            var result = new LayeredCutResult();
            // Incision 9 mm deep at 25 mm/s (a cut every 1.04 mm), then a deepening pass 19 mm deep down to the fascia.
            for (float x = -0.03f; x < 0.03f; x += 0.00104f) { solver.Step(s, settings, dt); solver.Step(s, settings, dt); model.Cut(Stroke(x, 0f, x + 0.00104f, 0f, 0.009f), result); }
            for (int i = 0; i < 90; i++) solver.Step(s, settings, dt);
            for (float x = -0.028f; x < 0.028f; x += 0.00104f) { solver.Step(s, settings, dt); solver.Step(s, settings, dt); model.Cut(Stroke(x, 0f, x + 0.00104f, 0f, 0.019f), result); }
            for (int i = 0; i < 60; i++) solver.Step(s, settings, dt);
            Assert.AreEqual(1, model.Incisions.Count);
            IncisionRecord rec = model.Incisions.Incisions[0];
            Assert.AreEqual(0, model.CountInvertedTets(), "the open wound has no inverted tetrahedra");
            model.WoundSeparation(rec, out float before);

            // Each edge gripped by a field of 20 mm radius and pulled 8 mm outward over 1.5 s.
            int mid = rec.Count / 2;
            int plusZ = model.TopPosition(rec.SideA[mid]).z > model.TopPosition(rec.SideB[mid]).z ? 0 : 1;
            var field = new List<(int particle, float scale)>();
            var held = new List<(int particle, Vec3 start, float scale, float sign)>();
            for (int side = 0; side < 2; side++)
            {
                float sign = side == plusZ ? 1f : -1f;
                model.RetractionField(rec, side, new Vec3(0f, 0f, sign * 0.001f), 0.02f, field);
                Assert.Greater(field.Count, 50);
                foreach (var (p, scale) in field)
                {
                    s.AddAttachment(p, s.Positions[p], 0f, 1f, 10 + side);
                    held.Add((p, s.Positions[p], scale, sign));
                }
            }
            for (int i = 1; i <= 90; i++)
            {
                float u = i / 90f;
                u = u * u * (3f - 2f * u);
                for (int k = 0; k < s.Attachments.Count; k++)
                    s.Attachments.Items[k].Target = held[k].start + new Vec3(0f, 0f, held[k].sign * 0.008f * u * held[k].scale);
                solver.Step(s, settings, dt);
            }
            for (int i = 0; i < 60; i++) solver.Step(s, settings, dt);
            model.WoundSeparation(rec, out float after);
            int inverted = model.CountInvertedTets();
            TestContext.WriteLine("retraction: widest gap " + (before * 1000f).ToString("0.0") + " -> " + (after * 1000f).ToString("0.0") + " mm, inverted " + inverted + " of " + s.Volume.Count);
            Assert.Greater(after, before + 0.012f, "the retractors open the wound by about 16 mm at the middle");
            Assert.LessOrEqual(inverted, s.Volume.Count / 1000, "at most 0.1 % inverted tetrahedra");
            for (int i = 0; i < s.ParticleCount; i++) Assert.IsTrue(s.Positions[i].IsFinite);
        }

        [Test]
        public void CutCostOnADemoSizedPatch()
        {
            var sw = Stopwatch.StartNew();
            var model = Make(0.120f, 0.100f, 0.003f, out SoftBodyState s);
            double buildMs = sw.Elapsed.TotalMilliseconds;
            var result = new LayeredCutResult();
            double worst = 0, total = 0;
            int strokes = 0;
            for (int k = 0; k < 60; k++)
            {
                float x0 = -0.030f + k * Mm, x1 = x0 + Mm;
                model.Cut(Stroke(x0, 0.0011f, x1, 0.0011f, 0.010f), result);
                worst = Math.Max(worst, result.Milliseconds);
                total += result.Milliseconds;
                strokes++;
            }
            TestContext.WriteLine("patch " + model.ColumnCount + " columns, " + s.ParticleCount + " particles, " + s.Distance.Count + " links, " + s.Volume.Count +
                                  " tets; build " + buildMs.ToString("0.0") + " ms; 60 mm incision in 1 mm strokes: mean " + (total / strokes).ToString("0.00") +
                                  " ms, worst " + worst.ToString("0.00") + " ms");
            Assert.AreEqual(1, model.Incisions.Count);
            Assert.IsNull(model.Validate());
            Assert.Less(worst, 50.0, "a stroke must stay well under a frame on a desktop CPU");
        }
    }
}
