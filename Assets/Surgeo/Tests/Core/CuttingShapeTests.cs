using System;
using System.Collections.Generic;
using System.Diagnostics;
using NUnit.Framework;
using Surgeo.Core;
using Surgeo.Core.Deformable;
using Surgeo.Core.Geometry;
using Surgeo.Core.Processing;

namespace Surgeo.Tests
{
    /// <summary>Cutting closed shapes: sphere caps and great circles, torus tubes, random oblique sweeps, volume bodies, a real organ.</summary>
    public class CuttingShapeTests
    {
        [Test]
        public void IcosphereCapCutStaysOnePieceAndGreatCircleCutHalvesIt()
        {
            var state = CuttingTestUtil.SurfaceState(ProceduralMeshes.IcoSphere(0.1f, 3));
            Assert.IsTrue(state.GlobalVolume.Enabled, "closed surface with a pressure constraint");
            Assert.AreEqual(0, CuttingTestUtil.BoundaryEdges(state));
            var cutter = new SurfaceCutter();
            var settings = CuttingTestUtil.DefaultSettings();
            var result = new CutResult();
            // Partial: a short slit across the top cap.
            var cap = CuttingTestUtil.Sweep(new Vec3(-0.05f, 0.09f, 0.02f), new Vec3(0.05f, 0.09f, 0.02f), Vec3.UnitY, 0.04f);
            Assert.IsTrue(cutter.Cut(state, in cap, settings, result), result.Reason);
            TestContext.WriteLine("sphere cap: " + result);
            CuttingTestUtil.AssertConsistent(state, "cap cut");
            Assert.AreEqual(1, CuttingTestUtil.Components(state));
            int n = result.PathParticles.Count;
            Assert.GreaterOrEqual(n, 5);
            Assert.AreEqual(2 * (n - 1), CuttingTestUtil.BoundaryEdges(state), "two boundary edges per path segment");
            Assert.AreEqual(1, CuttingTestUtil.BoundaryLoops(state), "the slit is one loop");
            Assert.AreEqual(result.Boundaries[0].First, result.Boundaries[1].First);
            Assert.AreEqual(result.Boundaries[0].Last, result.Boundaries[1].Last);
            float v0 = state.ComputeSurfaceVolume();
            Assert.AreEqual(state.GlobalVolume.RestVolume, v0, state.GlobalVolume.RestVolume * 1e-4f, "a slit does not change the enclosed volume");

            // Full: a quad through the centre, larger than the sphere, cuts a closed loop.
            var fresh = CuttingTestUtil.SurfaceState(ProceduralMeshes.IcoSphere(0.1f, 3));
            float original = fresh.ComputeSurfaceVolume();
            var circle = CuttingTestUtil.Sweep(new Vec3(-0.15f, 0f, 0f), new Vec3(0.15f, 0f, 0f), Vec3.UnitY, 0.15f);
            var r2 = new CutResult();
            Assert.IsTrue(cutter.Cut(fresh, in circle, settings, r2), r2.Reason);
            TestContext.WriteLine("great circle: " + r2);
            CuttingTestUtil.AssertConsistent(fresh, "great circle");
            Assert.AreEqual(2, CuttingTestUtil.Components(fresh, out int[] labels), "two hemispheres");
            Assert.AreEqual(2, CuttingTestUtil.BoundaryLoops(fresh), "one rim per hemisphere");
            Assert.AreEqual(1, r2.Boundaries.Count / 2 * 1, "one closed chain");
            Assert.AreEqual(2, r2.Boundaries.Count);
            for (int k = 0; k < r2.Boundaries[0].Count; k++) Assert.AreNotEqual(r2.Boundaries[0].Particles[k], r2.Boundaries[1].Particles[k], "every vertex of a loop is split");
            // Volumes of the two open halves closed by the cut plane z = 0 (the origin lies in it, so the missing disc adds nothing).
            var triLabels = new int[fresh.Surface.TriangleSlotCount];
            fresh.Surface.TriangleComponents(triLabels);
            double[] vol = new double[2];
            for (int t = 0; t < triLabels.Length; t++)
            {
                if (triLabels[t] < 0) continue;
                fresh.Surface.GetTriangle(t, out int a, out int b, out int c);
                vol[triLabels[t]] += MathUtil.TetVolume(Vec3.Zero, fresh.Positions[a], fresh.Positions[b], fresh.Positions[c]);
            }
            TestContext.WriteLine("hemisphere volumes " + vol[0].ToString("0.#######") + " + " + vol[1].ToString("0.#######") + " vs " + original.ToString("0.#######"));
            Assert.Less(Math.Abs(vol[0] + vol[1] - original) / original, 0.05, "the halves add up");
            Assert.Less(Math.Abs(vol[0] - vol[1]) / original, 0.25, "roughly equal halves");
            foreach (int p in r2.NewParticles) Assert.AreEqual(ParticleFlags.Surface | ParticleFlags.CutGenerated | ParticleFlags.Boundary, fresh.Flags[p]);
        }

        [Test]
        public void TorusTubeCutsKeepOnePieceThenSeparate()
        {
            var state = CuttingTestUtil.SurfaceState(ProceduralMeshes.Torus(0.1f, 0.035f, 32, 14));
            int v = state.ParticleCount, e = state.Surface.EdgeCount, f = state.Surface.AliveTriangleCount;
            Assert.AreEqual(0, v - e + f, "genus one");
            var cutter = new SurfaceCutter();
            var settings = CuttingTestUtil.DefaultSettings();
            var result = new CutResult();
            // Slice the tube at the ring point (0.1, 0, 0): the cutting plane is z = 0, x from 0.05 to 0.15.
            var slice = CuttingTestUtil.Sweep(new Vec3(0.05f, 0f, 0f), new Vec3(0.16f, 0f, 0f), Vec3.UnitY, 0.06f);
            Assert.IsTrue(cutter.Cut(state, in slice, settings, result), result.Reason);
            TestContext.WriteLine("torus slice: " + result);
            CuttingTestUtil.AssertConsistent(state, "one slice");
            Assert.AreEqual(1, CuttingTestUtil.Components(state), "a cut tube is still one piece");
            Assert.AreEqual(2, CuttingTestUtil.BoundaryLoops(state), "the tube now has two open ends");
            v = state.ParticleCount; e = state.Surface.EdgeCount; f = state.Surface.AliveTriangleCount;
            Assert.AreEqual(0, v - e + f, "a cylinder (annulus) has Euler characteristic 0");
            Assert.AreEqual(2, result.Boundaries.Count);
            Assert.GreaterOrEqual(result.Boundaries[0].Count, 10, "the loop around the tube");
            // The opposite side.
            var slice2 = CuttingTestUtil.Sweep(new Vec3(-0.05f, 0f, 0f), new Vec3(-0.16f, 0f, 0f), Vec3.UnitY, 0.06f);
            var r2 = new CutResult();
            Assert.IsTrue(cutter.Cut(state, in slice2, settings, r2), r2.Reason);
            CuttingTestUtil.AssertConsistent(state, "two slices");
            Assert.AreEqual(2, CuttingTestUtil.Components(state), "two half tubes");
            Assert.AreEqual(4, CuttingTestUtil.BoundaryLoops(state));
        }

        [TestCase("blob", 7)]
        [TestCase("organLike", 11)]
        public void RandomObliqueSweepsNeverBreakTheTopology(string shape, int seed)
        {
            var state = CuttingTestUtil.SurfaceState(ProceduralMeshes.ValidationShape(shape));
            var cutter = new SurfaceCutter();
            var settings = CuttingTestUtil.DefaultSettings();
            settings.MaxTrianglesPerCut = 512;
            var result = new CutResult();
            Bounds3 b = state.Bounds;
            float scale = b.Size.MaxComponent;
            int cuts = 0;
            for (int k = 0; k < 5; k++)
            {
                int s = seed * 100 + k * 7;
                Vec3 centre = b.Center + new Vec3(MathUtil.Hash01(s) - 0.5f, MathUtil.Hash01(s + 1) - 0.5f, MathUtil.Hash01(s + 2) - 0.5f) * (scale * 0.5f);
                Vec3 travel = new Vec3(MathUtil.Hash01(s + 3) - 0.5f, MathUtil.Hash01(s + 4) - 0.5f, MathUtil.Hash01(s + 5) - 0.5f).Normalized;
                Vec3 up = Vec3.Cross(travel, new Vec3(MathUtil.Hash01(s + 6) - 0.5f, MathUtil.Hash01(s + 7) - 0.5f, MathUtil.Hash01(s + 8) - 0.5f)).Normalized;
                if (up.LengthSq < 0.5f) up = Vec3.AnyPerpendicular(travel);
                float half = scale * 0.6f, depth = scale * 0.35f;
                var sweep = CuttingTestUtil.Sweep(centre - travel * half, centre + travel * half, up, depth);
                int particlesBefore = state.ParticleCount;
                bool did = cutter.Cut(state, in sweep, settings, result);
                TestContext.WriteLine(shape + " sweep " + k + ": " + result);
                CuttingTestUtil.AssertConsistent(state, shape + " sweep " + k);
                if (!did) continue;
                cuts++;
                Assert.LessOrEqual(state.ParticleCount - particlesBefore, 3 * result.IntersectedTriangles, "particle growth bounded by three per crossed triangle");
                Assert.Greater(result.CutPolyline.Count, 1);
                foreach (var pnt in result.CutPolyline) Assert.IsTrue(pnt.IsFinite);
            }
            Assert.GreaterOrEqual(cuts, 3, "most random sweeps hit the shape");
            TestContext.WriteLine(shape + ": " + cuts + " cuts, " + CuttingTestUtil.Components(state) + " components, " + CuttingTestUtil.BoundaryLoops(state) + " boundary loops, " + state.ParticleCount + " particles");
        }

        [Test]
        public void VolumeCutterRemovesInteriorConstraintsCrossingTheQuadOnly()
        {
            var settings = CuttingTestUtil.Settings();
            settings.VoxelResolution = 8;
            var state = CuttingTestUtil.VolumeState(ProceduralMeshes.IcoSphere(0.05f, 3), MaterialPresetData.Liver(), settings);
            Assert.Greater(state.Volume.Count, 20, "tets present");
            int interiorBefore = CuttingTestUtil.CountType(state, DistanceConstraintType.Lattice) + CuttingTestUtil.CountType(state, DistanceConstraintType.Shear) + CuttingTestUtil.CountType(state, DistanceConstraintType.SurfaceToInterior);
            Assert.Greater(interiorBefore, 20);
            var tetsBefore = state.Volume.ToArray();
            var distBefore = state.Distance.ToArray();
            float cell = state.Asset.VoxelSize;
            Assert.Greater(cell, 0f);
            // The plane x = 0 through the centre.
            var sweep = CuttingTestUtil.Sweep(new Vec3(0f, 0f, -0.08f), new Vec3(0f, 0f, 0.08f), Vec3.UnitY, 0.08f);
            var cutSettings = CuttingTestUtil.DefaultSettings();
            var surfaceResult = new CutResult();
            Assert.IsTrue(new SurfaceCutter().Cut(state, in sweep, cutSettings, surfaceResult), surfaceResult.Reason);
            int removed = VolumeCutter.CutInteriorConstraints(state, in sweep, cutSettings);
            TestContext.WriteLine("volume cut: surface " + surfaceResult + "; interior removed " + removed + " (tets " + tetsBefore.Length + " -> " + state.Volume.Count + ")");
            Assert.Greater(removed, 0);
            CuttingTestUtil.AssertConsistent(state, "volume cut");
            Assert.AreEqual(2, CuttingTestUtil.Components(state), "the surface is halved");
            float band = VolumeCutter.BandInSpacings * state.ParticleSpacing;
            // Every removed tet had an edge crossing the quad (independent check: segment against the plane x = 0 within the band), and
            // every tet with all four corners farther than two cells from the plane survived.
            var remaining = new HashSet<long>();
            for (int i = 0; i < state.Volume.Count; i++) remaining.Add(TetKey(state.Volume.Items[i]));
            int removedTets = 0, far = 0;
            foreach (var t in tetsBefore)
            {
                bool survived = remaining.Contains(TetKey(t));
                Vec3 a = state.Positions[t.A], b = state.Positions[t.B], c = state.Positions[t.C], d = state.Positions[t.D];
                float minAbsX = MathF.Min(MathF.Min(MathF.Abs(a.x), MathF.Abs(b.x)), MathF.Min(MathF.Abs(c.x), MathF.Abs(d.x)));
                float maxAbsX = MathF.Max(MathF.Max(MathF.Abs(a.x), MathF.Abs(b.x)), MathF.Max(MathF.Abs(c.x), MathF.Abs(d.x)));
                bool crossesPlane = a.x * b.x <= 0f || a.x * c.x <= 0f || a.x * d.x <= 0f || b.x * c.x <= 0f || b.x * d.x <= 0f || c.x * d.x <= 0f;
                if (!survived)
                {
                    removedTets++;
                    Assert.IsTrue(crossesPlane || minAbsX <= band, "removed tet must straddle or touch the cut plane (min |x| " + minAbsX + ")");
                }
                if (minAbsX > 2f * cell) { far++; Assert.IsTrue(survived, "tet far from the plane untouched"); }
            }
            Assert.Greater(removedTets, 0);
            Assert.Greater(far, 0, "some tets are far from the plane");
            // Same for the interior distance constraints: removed ones cross or touch the plane.
            var remainingDist = new HashSet<long>();
            for (int i = 0; i < state.Distance.Count; i++) remainingDist.Add(Surgeo.Core.Topology.TopologyMesh.EdgeKey(state.Distance.Items[i].A, state.Distance.Items[i].B));
            int removedInterior = 0;
            foreach (var c in distBefore)
            {
                if (c.Type != DistanceConstraintType.Lattice && c.Type != DistanceConstraintType.Shear && c.Type != DistanceConstraintType.SurfaceToInterior) continue;
                if (remainingDist.Contains(Surgeo.Core.Topology.TopologyMesh.EdgeKey(c.A, c.B))) continue;
                removedInterior++;
                float xa = state.Positions[c.A].x, xb = state.Positions[c.B].x;
                Assert.IsTrue(xa * xb <= 0f || MathF.Min(MathF.Abs(xa), MathF.Abs(xb)) <= band, "removed interior constraint crosses or touches the plane");
            }
            Assert.Greater(removedInterior, 0);
            Assert.Greater(state.Volume.Count, tetsBefore.Length / 2, "most tets survive");
            TestContext.WriteLine("removed tets " + removedTets + ", far tets " + far + ", removed interior distance constraints " + removedInterior);
        }

        private static long TetKey(VolumeConstraintData t) => ((long)t.A << 48) ^ ((long)t.B << 32) ^ ((long)t.C << 16) ^ (long)t.D;

        [Test]
        public void GallbladderFullCutSplitsItQuickly()
        {
            var src = ModelProcessingTestUtil.LoadSampleOrIgnore("BodyParts3D/gallbladder_FJ2817.obj");
            var settings = CuttingTestUtil.Settings();
            settings.NormalizeLargestDimensionTo = 0.1f;
            var report = new BuildReport();
            var repaired = SoftBodyMeshRepair.Repair(src, settings, report);
            Assert.IsTrue(report.IsClosed, "gallbladder closed after repair");
            var sim = MeshSimplifier.Simplify(repaired, SimplifyOptions.ForTriangles(1200));
            Assert.LessOrEqual(sim.TriangleCount, 1200);
            var state = CuttingTestUtil.SurfaceState(sim, MaterialPresetData.Liver());
            Bounds3 b = state.Bounds;
            int axis = b.Size.MaxAxis;
            // Cut perpendicular to the longest axis through the centre, with a quad larger than the organ.
            Vec3 across = axis == 0 ? Vec3.UnitZ : Vec3.UnitX;
            Vec3 up = axis == 1 ? Vec3.UnitZ : Vec3.UnitY;
            float extent = b.Size.MaxComponent;
            Vec3 centre = b.Center;
            var sweep = CuttingTestUtil.Sweep(centre - across * extent, centre + across * extent, up, extent);
            var cutSettings = CuttingTestUtil.DefaultSettings();
            cutSettings.MaxTrianglesPerCut = 512;
            var cutter = new SurfaceCutter();
            var result = new CutResult();
            // Warm up the scratch buffers on a throwaway copy so the timing measures the cut, not allocations.
            var warm = CuttingTestUtil.SurfaceState(sim, MaterialPresetData.Liver());
            cutter.Cut(warm, in sweep, cutSettings, result);
            var sw = Stopwatch.StartNew();
            bool did = cutter.Cut(state, in sweep, cutSettings, result);
            sw.Stop();
            TestContext.WriteLine("gallbladder (" + sim.TriangleCount + " tris): " + result + ", stopwatch " + sw.Elapsed.TotalMilliseconds.ToString("0.##") + " ms");
            Assert.IsTrue(did, result.Reason);
            CuttingTestUtil.AssertConsistent(state, "gallbladder");
            Assert.AreEqual(2, CuttingTestUtil.Components(state), "two pieces");
            Assert.Less(sw.Elapsed.TotalMilliseconds, 500.0, "cut under half a second (typically a few ms)");
        }
    }
}
