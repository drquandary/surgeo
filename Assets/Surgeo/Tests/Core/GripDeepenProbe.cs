using System;
using System.Collections.Generic;
using NUnit.Framework;
using Surgeo.Core;
using Surgeo.Core.Deformable;
using Surgeo.Core.Geometry;
using Surgeo.Core.Tissue;

namespace Surgeo.Tests
{
    public class GripDeepenProbe
    {
        [Test]
        public void SkinGripSurvivesDeepening()
        {
            var spec = LayeredTissueSpec.AbdominalWall();
            MeshData mesh = TissuePatchMesh.Grid(0.10f, 0.08f, 0.004f, 0f);
            var model = LayeredTissueModel.Build(mesh, spec, out SoftBodyAssetData asset);
            var s = SoftBodyState.FromAsset(asset, MaterialPresetData.ByName(spec.Layers[0].Preset));
            model.Attach(s);
            var settings = new SolverSettings { Substeps = 6, Iterations = 1, EnableTearing = false };
            var solver = new XPBDSolverCore();
            const float dt = 1f / 60f;
            var up = new Vec3(0f, 1f, 0f);
            BladeSweep Stroke(float x0, float x1, float depth) => BladeSweep.FromSegments(new Vec3(x0, 0f, 0f) + up * 0.02f, new Vec3(x0, 0f, 0f) - up * depth, new Vec3(x1, 0f, 0f) + up * 0.02f, new Vec3(x1, 0f, 0f) - up * depth, dt);
            for (int i = 0; i < 30; i++) solver.Step(s, settings, dt);
            var result = new LayeredCutResult();
            for (float x = -0.03f; x < 0.03f; x += 0.00104f) { solver.Step(s, settings, dt); model.Cut(Stroke(x, x + 0.00104f, 0.003f), result); }
            for (int i = 0; i < 30; i++) solver.Step(s, settings, dt);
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
                solver.Step(s, settings, dt);
            }
            for (int i = 0; i < 30; i++) solver.Step(s, settings, dt);
            float before = model.WoundSeparation(rec, out float beforeMax);
            int attBefore = s.Attachments.Count, particlesBefore = s.ParticleCount;
            TestContext.WriteLine("after the skin retraction: separation median " + (before * 1000f).ToString("0.0") + " mm, max " + (beforeMax * 1000f).ToString("0.0") + ", attachments " + attBefore + ", particles " + particlesBefore);
            // Deepen along 80 % of the line (two strokes, like the scripted split).
            foreach (float depth in new[] { 0.012f, 0.025f })
                for (float x = -0.024f; x < 0.024f; x += 0.00104f) { solver.Step(s, settings, dt); model.Cut(Stroke(x, x + 0.00104f, depth), result); }
            for (int i = 0; i < 30; i++) solver.Step(s, settings, dt);
            IncisionRecord rec2 = model.Incisions.Incisions[0];
            float after = model.WoundSeparation(rec2, out float afterMax);
            // Which top particles of the open points are held?
            var heldSet = new HashSet<int>();
            for (int k = 0; k < s.Attachments.Count; k++) heldSet.Add(s.Attachments.Items[k].Particle);
            int open = 0, topHeldA = 0, topHeldB = 0;
            for (int i = 0; i < rec2.Count; i++)
            {
                if (!rec2.IsOpen(i)) continue;
                open++;
                if (heldSet.Contains(model.Node(rec2.SideA[i], 0))) topHeldA++;
                if (heldSet.Contains(model.Node(rec2.SideB[i], 0))) topHeldB++;
            }
            TestContext.WriteLine("after deepening: incisions " + model.Incisions.Count + ", same record " + ReferenceEquals(rec, rec2) + ", separation median " + (after * 1000f).ToString("0.0") + " mm, max " + (afterMax * 1000f).ToString("0.0") +
                                  ", attachments " + s.Attachments.Count + ", particles " + s.ParticleCount + ", open points " + open + ", top particles held A " + topHeldA + " B " + topHeldB);
            Assert.Greater(after, before * 0.8f, "the skin stays open while the wall is split");
        }
    }
}
