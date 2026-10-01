using System;
using NUnit.Framework;
using Surgeo.Core;
using Surgeo.Core.Deformable;
using Surgeo.Core.Geometry;
using Surgeo.Core.Tissue;

namespace Surgeo.Tests
{
    public class CutSearchTests
    {
        private static VolumetricOrganModel Make(bool local)
        {
            var spec = VolumetricOrganSpec.Kidney();
            var model = VolumetricOrganModel.Build(ProceduralMeshes.IcoSphere(.016f, 2, "search parity"), spec, out var asset);
            model.Attach(SoftBodyState.FromAsset(asset, MaterialPresetData.ByName(spec.Preset)));
            model.Mesh.UseLocalSearch = local;
            return model;
        }
        private static int ExhaustiveSide(VirtualNodeMesh mesh, int p, Vec3 origin, Vec3 normal)
        {
            for (int t = 0; t < mesh.TetSlotCount; t++)
            {
                if (!mesh.IsAlive(t)) continue;
                foreach (var copy in mesh.Copies(t))
                {
                    if (copy.P[0] != p && copy.P[1] != p && copy.P[2] != p && copy.P[3] != p) continue;
                    Vec3 centre = Vec3.Zero; int count = 0;
                    for (int k = 0; k < 4; k++) if (copy.IsReal(k)) { centre += mesh.Rest[mesh.Node(t, k)]; count++; }
                    if (count > 0) return Vec3.Dot(centre * (1f / count) - origin, normal) >= 0 ? 1 : -1;
                }
            }
            return 0;
        }
        private static void CheckSides(VolumetricOrganModel model)
        {
            Vec3[] normals = { new Vec3(1,0,0), new Vec3(0,1,0), new Vec3(0,0,1), new Vec3(.4f,-.7f,.3f) };
            foreach (Vec3 normal in normals)
                for (int p = -1; p <= model.State.ParticleCount; p++)
                {
                    Vec3 origin = new Vec3(.001f,-.002f,.003f);
                    int expected = ExhaustiveSide(model.Mesh, p, origin, normal);
                    Assert.AreEqual(expected, model.SideOf(p, origin, normal), "particle " + p);
                    // Exercise a warm cache with a different plane, including zero normal.
                    Assert.AreEqual(ExhaustiveSide(model.Mesh, p, Vec3.Zero, Vec3.Zero), model.SideOf(p, Vec3.Zero, Vec3.Zero));
                }
        }
        private static Vec3 Pose(Vec3 p, int mode)
        {
            if (mode == 0) return p;
            // Translation, rotated/sheared tissue, and nonuniform retraction of cut copies.
            if (mode == 1) return new Vec3(p.z + .1f, p.y * .85f - .03f, -p.x + .04f);
            return new Vec3(p.x + .15f + .004f * MathF.Sin(p.y * 100), p.y + .04f, p.z * 1.2f - .02f);
        }
        private static void SetPose(VolumetricOrganModel model, int mode)
        {
            for (int p = 0; p < model.State.ParticleCount; p++)
            {
                Vec3 rest = model.State.RestPositions[p];
                Vec3 pos = Pose(rest, mode);
                if (mode == 2 && model.SideOf(p, Vec3.Zero, new Vec3(1,0,0)) > 0) pos.x += .003f;
                model.State.Positions[p] = pos;
            }
        }
        private static void Same(VolumetricOrganModel a, VolumetricOrganModel b)
        {
            Assert.IsNull(a.Validate()); Assert.IsNull(b.Validate());
            Assert.AreEqual(a.Mesh.TetSlotCount, b.Mesh.TetSlotCount);
            Assert.AreEqual(a.Mesh.CutEdgeCount, b.Mesh.CutEdgeCount);
            Assert.AreEqual(a.State.ParticleCount, b.State.ParticleCount);
            for (int t = 0; t < a.Mesh.TetSlotCount; t++)
            {
                Assert.AreEqual(a.Mesh.IsAlive(t), b.Mesh.IsAlive(t));
                if (!a.Mesh.IsAlive(t)) continue;
                var x = a.Mesh.Copies(t); var y = b.Mesh.Copies(t);
                Assert.AreEqual(x.Count, y.Count);
                for (int i = 0; i < x.Count; i++)
                {
                    Assert.AreEqual(x[i].Id, y[i].Id); Assert.AreEqual(x[i].Real, y[i].Real);
                    Assert.AreEqual(x[i].Frac, y[i].Frac);
                    for (int k = 0; k < 4; k++) Assert.AreEqual(x[i].P[k], y[i].P[k]);
                }
            }
            for (int p = 0; p < a.State.ParticleCount; p++)
            {
                Assert.AreEqual(a.State.Positions[p], b.State.Positions[p]);
                Assert.AreEqual(a.State.InvMass[p], b.State.InvMass[p]);
            }
        }

        [TestCase(false), TestCase(true)]
        public void LocalSearchAndSideIndexMatchReferenceAfterDeformedCrossingCuts(bool nativeGeometry)
        {
            var indexed = Make(true); var reference = Make(false);
            if (nativeGeometry) indexed.Mesh.GeometryKernels = CutGeometryKernels.Portable();
            var a = new VolumetricCutResult(); var b = new VolumetricCutResult();
            CheckSides(indexed);
            int accepted = 0;
            for (int stroke = 0; stroke < 3; stroke++)
            {
                SetPose(indexed, stroke); SetPose(reference, stroke);
                for (int i = 0; i < 26; i++)
                {
                    float s0 = -.02f + i * .0015f, s1 = s0 + .0015f;
                    Vec3 top0 = stroke == 2 ? new Vec3(0,.025f,s0) : new Vec3(s0,.025f,0);
                    Vec3 top1 = stroke == 2 ? new Vec3(0,.025f,s1) : new Vec3(s1,.025f,0);
                    Vec3 tip0 = new Vec3(top0.x, stroke == 0 ? .007f : -.025f, top0.z);
                    Vec3 tip1 = new Vec3(top1.x, stroke == 0 ? .007f : -.025f, top1.z);
                    var sweep = BladeSweep.FromSegments(Pose(top0,stroke), Pose(tip0,stroke), Pose(top1,stroke), Pose(tip1,stroke), 1f/60f);
                    bool expected = reference.Cut(sweep, b), actual = indexed.Cut(sweep, a);
                    Assert.AreEqual(expected, actual); if (actual) accepted++;
                    Same(reference, indexed);
                    if (i % 8 == 0) CheckSides(indexed);
                }
                reference.ResetBlade(); indexed.ResetBlade();
                Same(reference,indexed); CheckSides(indexed);
            }
            Assert.Greater(accepted, 10);
            Assert.AreEqual(reference.CountPieces(), indexed.CountPieces());
        }

        [Test]
        public void UnboundedRefinementAndEmptyCutKeepSideIndexValid()
        {
            var model = Make(true);
            CheckSides(model);
            Assert.IsFalse(model.Mesh.Cut(Array.Empty<Vec3>()));
            Assert.Greater(model.Mesh.Refine(t => true, .003f, 4), 0);
            // Mesh-only operation deliberately bypasses Model.Version, as supported by the core API.
            CheckSides(model);
        }
    }
}
