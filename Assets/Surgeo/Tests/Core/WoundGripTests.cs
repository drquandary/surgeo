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
    /// Wound edge grips of the layered tissue model as the full body appendectomy uses them: a field with a flat part in
    /// front of a retractor blade (every edge column within the blade's half width takes the whole displacement), and a
    /// skin grip that keeps the skin open while the wall under it is split.
    /// </summary>
    public class WoundGripTests
    {
        private const float Dt = 1f / 60f;

        private static LayeredTissueModel Make(out SoftBodyState s)
        {
            var spec = LayeredTissueSpec.AbdominalWall();
            MeshData mesh = TissuePatchMesh.Grid(0.10f, 0.08f, 0.004f, 0f);
            var model = LayeredTissueModel.Build(mesh, spec, out SoftBodyAssetData asset);
            s = SoftBodyState.FromAsset(asset, MaterialPresetData.ByName(spec.Layers[0].Preset));
            model.Attach(s);
            return model;
        }

        private static BladeSweep Stroke(float x0, float x1, float depth)
        {
            var up = new Vec3(0f, 1f, 0f);
            return BladeSweep.FromSegments(new Vec3(x0, 0f, 0f) + up * 0.02f, new Vec3(x0, 0f, 0f) - up * depth, new Vec3(x1, 0f, 0f) + up * 0.02f, new Vec3(x1, 0f, 0f) - up * depth, Dt);
        }

        private static void Cut(LayeredTissueModel model, SoftBodyState s, XPBDSolverCore solver, SolverSettings settings, float from, float to, float depth)
        {
            var result = new LayeredCutResult();
            for (float x = from; x < to; x += 0.00104f) { solver.Step(s, settings, Dt); model.Cut(Stroke(x, x + 0.00104f, depth), result); }
        }

        [Test]
        public void FlatFieldMovesTheWholeEdgeInFrontOfTheBlade()
        {
            var model = Make(out SoftBodyState s);
            var settings = new SolverSettings { Substeps = 6, Iterations = 1, EnableTearing = false };
            var solver = new XPBDSolverCore();
            Cut(model, s, solver, settings, -0.03f, 0.03f, 0.003f);
            IncisionRecord rec = model.Incisions.Incisions[0];
            var flat = new List<(int particle, float scale)>();
            var round = new List<(int particle, float scale)>();
            model.RetractionField(rec, 0, new Vec3(0f, 0f, 0f), 0.03f, flat, new Vec3(1f, 0f, 0f), 0.012f, null);
            model.RetractionField(rec, 0, new Vec3(0f, 0f, 0f), 0.03f, round);
            Assert.Greater(flat.Count, 20);
            // The edge columns (top particle on the incision line) within 10 mm of the centre along it.
            var flatScale = new Dictionary<int, float>();
            foreach (var (p, sc) in flat) flatScale[p] = sc;
            var roundScale = new Dictionary<int, float>();
            foreach (var (p, sc) in round) roundScale[p] = sc;
            int edge = 0;
            float worstFlat = 1f, worstRound = 1f;
            for (int i = 0; i < rec.Count; i++)
            {
                int top = model.Node(rec.SideA[i], 0);
                Vec3 at = model.TopPosition(rec.SideA[i]);
                if (Math.Abs(at.x) > 0.010f || !flatScale.ContainsKey(top)) continue;
                edge++;
                worstFlat = Math.Min(worstFlat, flatScale[top]);
                if (roundScale.TryGetValue(top, out float r)) worstRound = Math.Min(worstRound, r);
            }
            TestContext.WriteLine("edge columns within 10 mm: " + edge + ", smallest share with the flat part " + worstFlat.ToString("0.000") + ", without " + worstRound.ToString("0.000"));
            Assert.Greater(edge, 3);
            // The share is (1 - across / radius)^2 there: the edge columns sit up to a millimetre off the line.
            Assert.Greater(worstFlat, 0.9f, "every edge column in front of the blade takes (almost) the whole displacement");
            Assert.Less(worstRound, 0.8f, "without the flat part the field fades along the edge");
        }

        private static int ThroughBetween(LayeredTissueModel model, float from, float to)
        {
            int through = 0;
            IncisionRecord rec = model.Incisions.Incisions[0];
            for (int i = 0; i < rec.Count; i++)
            {
                float x = model.TopPosition(rec.SideA[i]).x;
                if (rec.IsOpen(i) && x > from && x < to && rec.Levels[i] >= model.LevelCount) through++;
            }
            return through;
        }

        [Test]
        public void StrokeAlongAWoundWithTurnedEdgesDeepensIt()
        {
            // Two walls cut through the skin alike. In the second the top of every wound edge column is pushed 5 mm down
            // (as a held open edge rolls: its surface turns to face the other edge). A stroke through the wall along the
            // wound must deepen both alike: the depth is taken along the wound's normal (both edges together), not along
            // one turned edge's normal.
            int[] through = new int[2];
            for (int k = 0; k < 2; k++)
            {
                var spec = LayeredTissueSpec.AbdominalWall();
                spec.AllowThroughCut = true;
                MeshData mesh = TissuePatchMesh.Grid(0.10f, 0.08f, 0.004f, 0f);
                var model = LayeredTissueModel.Build(mesh, spec, out SoftBodyAssetData asset);
                var s = SoftBodyState.FromAsset(asset, MaterialPresetData.ByName(spec.Layers[0].Preset));
                model.Attach(s);
                var settings = new SolverSettings { Substeps = 6, Iterations = 1, EnableTearing = false };
                var solver = new XPBDSolverCore();
                Cut(model, s, solver, settings, -0.03f, 0.03f, 0.003f);
                IncisionRecord rec = model.Incisions.Incisions[0];
                if (k == 1)
                {
                    var moved = new HashSet<int>();
                    for (int i = 0; i < rec.Count; i++)
                    {
                        if (!rec.IsOpen(i)) continue;
                        foreach (int col in new[] { rec.SideA[i], rec.SideB[i] })
                        {
                            int top = model.Node(col, 0);
                            if (moved.Add(top)) s.Positions[top] = s.Positions[top] - new Vec3(0f, 0.005f, 0f);
                        }
                    }
                }
                var result = new LayeredCutResult();
                // Deep enough below the lowered edges as well.
                float depth = spec.TotalThickness + 0.012f;
                for (float x = -0.024f; x < 0.024f; x += 0.00104f) model.Cut(Stroke(x, x + 0.00104f, depth), result);
                through[k] = ThroughBetween(model, -0.02f, 0.02f);
            }
            TestContext.WriteLine("points cut through the wall between -20 and 20 mm: edges as cut " + through[0] + ", edges turned " + through[1]);
            Assert.Greater(through[0], 25);
            // Before the fix the turned edges were not deepened at all (0); the two runs differ a little (the lowered
            // tops change where the blade meets the ends of the line).
            Assert.GreaterOrEqual(through[1], (int)(through[0] * 0.8f), "the turned edges are deepened nearly as far");
        }

        [Test]
        public void SkinGripHoldsWhileTheWallIsSplit()
        {
            var model = Make(out SoftBodyState s);
            var settings = new SolverSettings { Substeps = 6, Iterations = 1, EnableTearing = false };
            var solver = new XPBDSolverCore();
            for (int i = 0; i < 30; i++) solver.Step(s, settings, Dt);
            Cut(model, s, solver, settings, -0.03f, 0.03f, 0.003f);
            for (int i = 0; i < 30; i++) solver.Step(s, settings, Dt);
            IncisionRecord rec = model.Incisions.Incisions[0];
            int mid = rec.Count / 2;
            int plusZ = model.TopPosition(rec.SideA[mid]).z > model.TopPosition(rec.SideB[mid]).z ? 0 : 1;
            var field = new List<(int particle, float scale)>();
            var held = new List<(int particle, Vec3 start, float scale, float sign)>();
            for (int side = 0; side < 2; side++)
            {
                float sign = side == plusZ ? 1f : -1f;
                model.RetractionField(rec, side, new Vec3(0f, 0f, sign * 0.001f), 0.03f, field, new Vec3(1f, 0f, 0f), 0.012f, null);
                foreach (var (p, scale) in field) { s.AddAttachment(p, s.Positions[p], 0f, 1f, 10 + side); held.Add((p, s.Positions[p], scale, sign)); }
            }
            for (int i = 1; i <= 60; i++)
            {
                float u = i / 60f; u = u * u * (3f - 2f * u);
                for (int k = 0; k < s.Attachments.Count; k++) s.Attachments.Items[k].Target = held[k].start + new Vec3(0f, 0f, held[k].sign * 0.010f * u * held[k].scale);
                solver.Step(s, settings, Dt);
            }
            for (int i = 0; i < 30; i++) solver.Step(s, settings, Dt);
            float before = model.WoundSeparation(rec, out _);
            // The wall split along 80 % of the line, two strokes, as the scripted surgeon does it.
            Cut(model, s, solver, settings, -0.024f, 0.024f, 0.012f);
            Cut(model, s, solver, settings, -0.024f, 0.024f, 0.025f);
            for (int i = 0; i < 30; i++) solver.Step(s, settings, Dt);
            float after = model.WoundSeparation(model.Incisions.Incisions[0], out _);
            TestContext.WriteLine("skin gap " + (before * 1000f).ToString("0.0") + " mm before the split, " + (after * 1000f).ToString("0.0") + " mm after it");
            Assert.AreEqual(1, model.Incisions.Count);
            Assert.Greater(before, 0.012f, "the grips open the skin");
            Assert.Greater(after, before * 0.9f, "the skin stays open while the wall under it is split");
        }
    }
}
