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
    /// The peritoneal biopsy of the diagnostic laparoscopy: a thin two layer patch (the nodule on the lining) cut across
    /// its base comes free; cut round a ring it does not (the reason the biopsy is cut across).
    /// </summary>
    public class BiopsyRingCutTests
    {
        const float Radius = 0.014f, Ring = 0.0095f, Spacing = 0.0016f;

        static LayeredTissueSpec Spec(bool shell)
        {
            var s = new LayeredTissueSpec { Shell = shell, PinRim = true, PinBottom = false, AllowThroughCut = true, RefineEdgeLength = 0.0012f, RefineRadius = 0.0012f, ContinueRadius = 0.003f, MinCutAdvance = 0.0006f };
            s.Layers.Add(new TissueLayerSpec("Peritoneum", 0.0005f, 1, "Tendon", "Fascia"));
            s.Layers.Add(new TissueLayerSpec("Nodule", 0.0015f, 1, "Fat", "Fat"));
            return s;
        }

        /// <summary>A disc of triangular lattice points on the plane y = 0, normal +y.</summary>
        static MeshData Disc()
        {
            var index = new Dictionary<(int, int), int>();
            var pos = new List<Vec3>();
            int span = (int)Math.Ceiling(Radius / Spacing) + 2;
            float s3 = (float)Math.Sqrt(3.0) * 0.5f;
            for (int j = -span; j <= span; j++)
                for (int i = -span * 2; i <= span * 2; i++)
                {
                    float x = (i + 0.5f * j) * Spacing, z = j * s3 * Spacing;
                    if (Math.Sqrt(x * x + z * z) > Radius + 1e-6f) continue;
                    index[(i, j)] = pos.Count;
                    pos.Add(new Vec3(x, 0f, z));
                }
            var tri = new List<int>();
            foreach (var kv in index)
            {
                var (i, j) = kv.Key;
                // Wound so the normal is +y: (x, z) with x across and z along, cross(a, b) of the lattice is -y, so swap.
                if (index.TryGetValue((i + 1, j), out int b) && index.TryGetValue((i, j + 1), out int c)) { tri.Add(kv.Value); tri.Add(c); tri.Add(b); }
                if (index.TryGetValue((i + 1, j), out int b2) && index.TryGetValue((i + 1, j + 1), out int d2) && index.TryGetValue((i, j + 1), out int c2)) { tri.Add(b2); tri.Add(c2); tri.Add(d2); }
            }
            return new MeshData(pos.ToArray(), tri.ToArray(), "disc");
        }

        static LayeredTissueModel Make(bool shell, out SoftBodyState state)
        {
            LayeredTissueSpec spec = Spec(shell);
            var model = LayeredTissueModel.Build(Disc(), spec, out SoftBodyAssetData asset);
            state = SoftBodyState.FromAsset(asset, MaterialPresetData.ByName(spec.Layers[0].Preset));
            model.Attach(state);
            return model;
        }

        static Vec3 At(float share, float r) { double a = share * Math.PI * 2.0; return new Vec3((float)Math.Cos(a) * r, 0f, (float)Math.Sin(a) * r); }

        static BladeSweep Sweep(Vec3 a, Vec3 b) { var up = new Vec3(0f, 1f, 0f); return BladeSweep.FromSegments(a + up * 0.008f, a - up * 0.008f, b + up * 0.008f, b - up * 0.008f, 1f / 30f); }

        static (int pieces, int incisions, int largestFree) Result(LayeredTissueModel m, SoftBodyState s)
        {
            var piece = new List<int>();
            int n = m.CountPieces(piece);
            var sizes = new int[n];
            var held = new bool[n];
            for (int i = 0; i < piece.Count; i++) { sizes[piece[i]]++; if ((s.Flags[i] & ParticleFlags.Pinned) != 0 || (s.InvMass != null && s.InvMass[i] <= 0f)) held[piece[i]] = true; }
            int free = 0;
            for (int k = 0; k < n; k++) if (!held[k]) free = Math.Max(free, sizes[k]);
            return (n, m.Incisions.Count, free);
        }

        /// <summary>
        /// The nodule's patch is held at its lower edge only; one straight cut across its base, from beyond the rim to
        /// beyond the rim, leaves it in two pieces, the nodule the larger.
        /// </summary>
        [Test]
        public void CutAcrossTheBaseFreesTheNodule()
        {
            LayeredTissueSpec spec = Spec(false);
            spec.PinRim = false;
            var m = LayeredTissueModel.Build(Disc(), spec, out SoftBodyAssetData asset);
            var s = SoftBodyState.FromAsset(asset, MaterialPresetData.ByName(spec.Layers[0].Preset));
            m.Attach(s);
            var r = new LayeredCutResult();
            for (int i = 0; i < 24; i++)
            {
                float x0 = -0.017f + 0.034f * i / 24f, x1 = -0.017f + 0.034f * (i + 1) / 24f;
                m.Cut(Sweep(new Vec3(x0, 0f, -0.005f), new Vec3(x1, 0f, -0.005f)), r);
            }
            var piece = new List<int>();
            Assert.AreEqual(2, m.CountPieces(piece));
            var sizes = new int[2];
            foreach (int p in piece) sizes[p]++;
            Assert.Greater(Math.Max(sizes[0], sizes[1]), s.ParticleCount / 2, "the nodule side is the larger piece");
            Assert.IsNull(m.Validate());
        }

        /// <summary>
        /// Why the patch is not cut round: one blade going once round a ring leaves it whole (the incision does not join
        /// its own start in a patch). If this starts to fail, the cutter joins incisions and the biopsy could be cut round.
        /// </summary>
        [Test]
        public void OneStrokeRoundARingLeavesThePatchWhole()
        {
            var m = Make(false, out SoftBodyState s);
            var r = new LayeredCutResult();
            for (int i = 0; i < 96; i++) m.Cut(Sweep(At(i / 96f, Ring), At((i + 1) / 96f, Ring)), r);
            Assert.AreEqual(1, m.Incisions.Count);
            Assert.AreEqual(1, m.CountPieces());
        }
    }
}
