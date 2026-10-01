using System;
using System.Collections.Generic;
using NUnit.Framework;
using Surgeo.Core;
using Surgeo.Core.Deformable;
using Surgeo.Core.Geometry;
using Surgeo.Core.Processing;
using Surgeo.Core.Spatial;

namespace Surgeo.Tests
{
    public class GenerationVolumeTests
    {
        [Test]
        public void VoxelizerMeasuresTheSphere()
        {
            var sphere = ProceduralMeshes.IcoSphere(0.1f, 3);
            var bvh = new TriangleBVH(sphere);
            var grid = Voxelizer.Voxelize(sphere, bvh, 12, out var notes);
            Assert.AreEqual(0, notes.Count, string.Join("; ", notes));
            Assert.AreEqual(new Vec3i(14, 14, 14), grid.Dims, "12 cells plus one padding cell per side");
            Assert.AreEqual(0.2f / 12f, grid.CellSize, 1e-6f);
            Assert.AreEqual(grid.CellCount, grid.Occupancy.Length);
            Assert.AreEqual(grid.CellCount, grid.SurfaceMask.Length);
            float expected = GenerationTestUtil.SphereVolume(0.1f);
            Assert.AreEqual(expected, grid.InsideVolume, expected * 0.12f, "voxel volume within 12 percent at 12 cells across");
            Assert.Greater(grid.SurfaceCount, 0);
            // Padding shell is outside, every inside centre is inside the sphere and every outside centre outside (within a cell).
            for (int z = 0; z < grid.Dims.z; z++)
                for (int y = 0; y < grid.Dims.y; y++)
                    for (int x = 0; x < grid.Dims.x; x++)
                    {
                        bool padding = x == 0 || y == 0 || z == 0 || x == grid.Dims.x - 1 || y == grid.Dims.y - 1 || z == grid.Dims.z - 1;
                        float r = grid.CellCenter(x, y, z).Length;
                        if (padding) Assert.IsFalse(grid.IsInside(x, y, z), "padding cell inside");
                        if (r < 0.1f - grid.CellSize * 0.5f) Assert.IsTrue(grid.IsInside(x, y, z), "cell clearly inside at r=" + r);
                        if (r > 0.1f + grid.CellSize * 0.5f) Assert.IsFalse(grid.IsInside(x, y, z), "cell clearly outside at r=" + r);
                        if (grid.IsSurface(x, y, z)) Assert.Less(MathF.Abs(r - 0.1f), grid.CellSize * 1.5f, "surface cells hug the sphere");
                    }
            var cellOf = grid.CellOf(grid.CellCenter(3, 4, 5));
            Assert.AreEqual(new Vec3i(3, 4, 5), cellOf);
        }

        [Test]
        public void VoxelizerCapsTheCellCount()
        {
            // Layout planning is what applies the cap (a full 2 million cell fill is too slow for a unit test).
            var bounds = new Bounds3(new Vec3(-0.1f), new Vec3(0.1f));
            var notes = new List<string>();
            Vec3i dims = Voxelizer.PlanGrid(bounds, 0.2f / 300f, out float cell, notes);
            Assert.AreEqual(1, notes.Count, "one note about the cap");
            long cells = (long)dims.x * dims.y * dims.z;
            Assert.LessOrEqual(cells, Voxelizer.MaxCells);
            Assert.Greater(cells, Voxelizer.MaxCells / 2, "the cap is used, not wildly undershot");
            Assert.Greater(cell, 0.2f / 300f);
            Vec3i small = Voxelizer.PlanGrid(bounds, 0.2f / 12f, out float unchanged, notes);
            Assert.AreEqual(1, notes.Count, "no note below the cap");
            Assert.AreEqual(0.2f / 12f, unchanged, 1e-9f);
            Assert.AreEqual(new Vec3i(14, 14, 14), small);
            // A moderately large fill still stays exact enough on a coarse sphere.
            var sphere = ProceduralMeshes.IcoSphere(0.1f, 1);
            var bvh = new TriangleBVH(sphere);
            var sw = System.Diagnostics.Stopwatch.StartNew();
            var grid = Voxelizer.Voxelize(sphere, bvh, 40, out notes);
            sw.Stop();
            Assert.AreEqual(0, notes.Count);
            Assert.AreEqual(new Vec3i(42, 42, 42), grid.Dims);
            float expected = MathF.Abs(sphere.SignedVolume());
            Assert.AreEqual(expected, grid.InsideVolume, expected * 0.03f);
            TestContext.WriteLine("voxelization " + grid.Dims + " in " + sw.ElapsedMilliseconds + " ms");
        }

        [Test]
        public void IcosphereVolumeLatticeIsSoundAndMeasured()
        {
            var sphere = ProceduralMeshes.IcoSphere(0.1f, 3);
            var settings = GenerationTestUtil.Settings();
            settings.VoxelResolution = 12;
            var material = GenerationTestUtil.Material();
            var asset = GenerationTestUtil.Volume(sphere, settings, out var report, material);
            GenerationTestUtil.AssertAssetConsistent(asset);
            Assert.IsTrue(report.Success, report.Summary());
            Assert.AreEqual(SimulationMode.Volume, asset.Mode);
            Assert.IsFalse(asset.GlobalVolume.Enabled, "tets replace the pressure constraint");
            Assert.AreEqual(sphere.VertexCount, asset.SurfaceParticleCount);
            int interior = asset.InteriorParticleCount;
            Assert.Greater(interior, 50, "interior particles");
            Assert.AreEqual(interior, report.InteriorParticles);
            Assert.AreEqual(asset.ParticleCount, report.TotalParticles);
            Assert.LessOrEqual(asset.ParticleCount, settings.MaxParticles);
            float cell = asset.VoxelSize;
            Assert.AreEqual(0.2f / 12f, cell, 1e-6f);

            var bvh = new TriangleBVH(asset.RestPositions, asset.SurfaceTriangles);
            for (int i = asset.SurfaceParticleCount; i < asset.ParticleCount; i++)
            {
                Assert.IsTrue(bvh.IsInside(asset.RestPositions[i]), "interior particle " + i + " inside");
                Assert.Less(asset.RestPositions[i].Length, 0.1f - cell * 0.4f, "interior particle clearly below the sphere surface");
                Assert.AreEqual(ParticleFlags.Interior, asset.Flags[i]);
                Assert.AreEqual(1f / (material.Density * cell * cell * cell), asset.InverseMass[i], 1e-3f / (material.Density * cell * cell * cell), "interior mass is density * cell^3");
            }

            // Lattice edges join axis neighbours, shear edges join face diagonals.
            int lattice = 0, shear = 0, links = 0;
            var linked = new bool[asset.SurfaceParticleCount];
            foreach (var c in asset.DistanceConstraints)
            {
                float d = Vec3.Distance(asset.RestPositions[c.A], asset.RestPositions[c.B]);
                Assert.AreEqual(d, c.RestLength, 1e-6f);
                switch (c.Type)
                {
                    case DistanceConstraintType.Lattice:
                        Assert.IsTrue(c.A >= asset.SurfaceParticleCount && c.B >= asset.SurfaceParticleCount, "lattice edges are interior only");
                        Assert.AreEqual(cell, d, 1e-4f, "lattice neighbours sit one cell apart");
                        lattice++;
                        break;
                    case DistanceConstraintType.Shear:
                        Assert.IsTrue(c.A >= asset.SurfaceParticleCount && c.B >= asset.SurfaceParticleCount);
                        Assert.AreEqual(cell * MathF.Sqrt(2f), d, 1e-4f, "shear edges are face diagonals");
                        shear++;
                        break;
                    case DistanceConstraintType.SurfaceToInterior:
                        Assert.IsTrue(c.A < asset.SurfaceParticleCount && c.B >= asset.SurfaceParticleCount, "link goes surface to interior");
                        linked[c.A] = true;
                        links++;
                        break;
                }
            }
            Assert.Greater(lattice, interior, "at least one lattice edge per interior particle on a compact shape");
            Assert.Greater(shear, lattice, "two diagonals per face give more shear than lattice edges");
            for (int i = 0; i < asset.SurfaceParticleCount; i++) Assert.IsTrue(linked[i], "surface particle " + i + " has a link to the interior");
            Assert.LessOrEqual(links, asset.SurfaceParticleCount * VolumeGenerator.SurfaceLinksPerParticle);

            // Tets: all positive, sum a sizeable fraction of the sphere.
            Assert.Greater(asset.VolumeConstraints.Length, 0);
            Assert.AreEqual(asset.VolumeConstraints.Length, report.VolumeConstraints);
            double tetSum = 0.0;
            foreach (var t in asset.VolumeConstraints)
            {
                Assert.Greater(t.RestVolume, 0f);
                float v = MathUtil.TetVolume(asset.RestPositions[t.A], asset.RestPositions[t.B], asset.RestPositions[t.C], asset.RestPositions[t.D]);
                Assert.AreEqual(v, t.RestVolume, MathF.Abs(v) * 1e-5f, "stored rest volume is the signed volume of the stored ordering");
                Assert.AreEqual(material.VolumeCompliance, t.Compliance, 1e-12f);
                tetSum += t.RestVolume;
            }
            float sphereVolume = GenerationTestUtil.SphereVolume(0.1f);
            float fraction = (float)(tetSum / sphereVolume);
            TestContext.WriteLine("icosphere r=0.1 res 12: interior " + interior + ", lattice " + lattice + ", shear " + shear + ", links " + links + ", tets " + asset.VolumeConstraints.Length + ", tet volume fraction " + fraction.ToString("0.###") + ", mass " + asset.TotalMass().ToString("0.####") + " kg");
            Assert.Greater(fraction, 0.4f, "tets cover at least 40 percent of the sphere");
            Assert.Less(fraction, 1.1f, "tets do not exceed 110 percent of the sphere");

            float expectedMass = material.Density * sphereVolume;
            Assert.AreEqual(expectedMass, asset.TotalMass(), expectedMass * 0.1f, "total mass within 10 percent of density * volume");
            Assert.AreEqual(asset.VoxelDimensions.x * asset.VoxelDimensions.y * asset.VoxelDimensions.z, asset.VoxelOccupancy.Length, "debug occupancy stored");
        }

        [Test]
        public void CubeTetsFillTheLatticeCubesExactly()
        {
            // A box with a fine lattice: the five tets of every full cube sum to exactly one cell volume.
            var cube = ProceduralMeshes.Cube(0.2f, 4);
            var settings = GenerationTestUtil.Settings();
            settings.VoxelResolution = 8;
            var asset = GenerationTestUtil.Volume(cube, settings, out _);
            float cell = asset.VoxelSize;
            int interior = asset.InteriorParticleCount;
            Assert.Greater(interior, 100);
            // Count tets made purely of interior particles and compare with the number of full cubes.
            int interiorTets = 0;
            double interiorTetVolume = 0.0;
            foreach (var t in asset.VolumeConstraints)
            {
                if (t.A < asset.SurfaceParticleCount || t.B < asset.SurfaceParticleCount || t.C < asset.SurfaceParticleCount || t.D < asset.SurfaceParticleCount) continue;
                interiorTets++;
                interiorTetVolume += t.RestVolume;
            }
            Assert.AreEqual(0, interiorTets % 5, "five tets per cube");
            double cubesVolume = interiorTets / 5 * (double)cell * cell * cell;
            Assert.AreEqual(cubesVolume, interiorTetVolume, cubesVolume * 1e-5, "the split fills each cube");
            // Interior lattice of a box is a full grid: n^3 particles with n = interior particles per axis.
            int n = (int)MathF.Round(MathF.Pow(interior, 1f / 3f));
            Assert.AreEqual(n * n * n, interior, "full cubic lattice inside a box");
            Assert.AreEqual((n - 1) * (n - 1) * (n - 1) * 5, interiorTets);
            Assert.AreEqual(3 * n * n * (n - 1), GenerationTestUtil.CountType(asset, DistanceConstraintType.Lattice), "axis edges of an n^3 lattice");
            Assert.AreEqual(3 * n * (n - 1) * (n - 1) * 2, GenerationTestUtil.CountType(asset, DistanceConstraintType.Shear), "two diagonals per lattice face");
        }

        [TestCase("torus")]
        [TestCase("organLike")]
        [TestCase("blob")]
        [TestCase("cylinder")]
        public void ClosedShapesGetSoundVolumeAssets(string name)
        {
            var mesh = ProceduralMeshes.ValidationShape(name);
            var settings = GenerationTestUtil.Settings();
            var asset = GenerationTestUtil.Volume(mesh, settings, out var report);
            GenerationTestUtil.AssertAssetConsistent(asset);
            Assert.IsTrue(report.Success, report.Summary());
            Assert.AreEqual(SimulationMode.Volume, asset.Mode, report.Summary());
            Assert.Greater(asset.InteriorParticleCount, 20, name + " interior particles");
            Assert.LessOrEqual(asset.ParticleCount, settings.MaxParticles);
            var bvh = new TriangleBVH(asset.RestPositions, asset.SurfaceTriangles);
            for (int i = asset.SurfaceParticleCount; i < asset.ParticleCount; i++)
                Assert.IsTrue(GenerationTestUtil.RobustInside(bvh, asset.RestPositions[i], asset.VoxelSize), name + " interior particle " + i + " inside");
            if (name == "torus")
            {
                // Analytic check: (sqrt(x^2 + z^2) - R)^2 + y^2 < r^2 with a margin of half a cell.
                for (int i = asset.SurfaceParticleCount; i < asset.ParticleCount; i++)
                {
                    Vec3 p = asset.RestPositions[i];
                    float ring = MathF.Sqrt(p.x * p.x + p.z * p.z) - 0.1f;
                    Assert.Less(MathF.Sqrt(ring * ring + p.y * p.y), 0.035f - asset.VoxelSize * 0.4f, "torus interior particle " + i + " inside the tube");
                }
            }
            Assert.Greater(asset.VolumeConstraints.Length, 0);
            foreach (var t in asset.VolumeConstraints) Assert.Greater(t.RestVolume, 0f);
            var linked = new bool[asset.SurfaceParticleCount];
            foreach (var c in asset.DistanceConstraints) if (c.Type == DistanceConstraintType.SurfaceToInterior) linked[c.A] = true;
            for (int i = 0; i < linked.Length; i++) Assert.IsTrue(linked[i], name + " surface particle " + i + " linked");
            float volume = MathF.Abs(mesh.SignedVolume());
            float mass = asset.TotalMass();
            float expected = GenerationTestUtil.Material().Density * volume;
            TestContext.WriteLine(name + ": " + asset.SurfaceParticleCount + " surface + " + asset.InteriorParticleCount + " interior particles, " + asset.VolumeConstraints.Length + " tets, mass " + mass.ToString("0.####") + " kg (expected " + expected.ToString("0.####") + ")");
            Assert.AreEqual(expected, mass, expected * 0.1f, name + " mass");
        }

        [Test]
        public void NearlyClosedSphereStillGetsAnInterior()
        {
            // A sphere with a 25 degree hole: no enclosed volume by the divergence theorem, but the parity vote still fills it.
            var holed = ProceduralMeshes.SphereWithHole(0.1f, 25f);
            Assert.Greater(ModelProcessingTestUtil.BoundaryEdges(holed), 0);
            var settings = GenerationTestUtil.Settings();
            var material = GenerationTestUtil.Material();
            var asset = GenerationTestUtil.Volume(holed, settings, out var report, material);
            GenerationTestUtil.AssertAssetConsistent(asset);
            Assert.AreEqual(SimulationMode.Volume, asset.Mode, report.Summary());
            Assert.IsFalse(asset.GlobalVolume.Enabled);
            Assert.AreEqual(0f, asset.GlobalVolume.RestVolume, "open surfaces have no pressure rest volume");
            Assert.Greater(asset.InteriorParticleCount, 300, "most of the sphere interior is found: " + asset.InteriorParticleCount);
            var bvh = new TriangleBVH(asset.RestPositions, asset.SurfaceTriangles);
            for (int i = asset.SurfaceParticleCount; i < asset.ParticleCount; i++)
                Assert.Less(asset.RestPositions[i].Length, 0.1f - asset.VoxelSize * 0.4f, "interior particle " + i + " inside the sphere");
            float expectedMass = material.Density * GenerationTestUtil.SphereVolume(0.1f);
            Assert.AreEqual(expectedMass, asset.TotalMass(), expectedMass * 0.15f, "mass from the voxel volume within 15 percent");
            foreach (var t in asset.VolumeConstraints) Assert.Greater(t.RestVolume, 0f);
            TestContext.WriteLine("sphere with hole: " + asset.SurfaceParticleCount + " surface + " + asset.InteriorParticleCount + " interior, mass " + asset.TotalMass().ToString("0.####") + " kg (closed sphere " + expectedMass.ToString("0.####") + ")");
        }

        [Test]
        public void ThinSlabFallsBackToSurfaceMode()
        {
            var slab = ProceduralMeshes.ScaledRotated(ProceduralMeshes.Cube(1f, 4), new Vec3(1f, 0.01f, 1f), Vec3.UnitY, 0f);
            var settings = GenerationTestUtil.Settings();
            var asset = GenerationTestUtil.Volume(slab, settings, out var report);
            GenerationTestUtil.AssertAssetConsistent(asset);
            Assert.AreEqual(SimulationMode.Surface, asset.Mode);
            Assert.AreEqual(0, asset.InteriorParticleCount);
            Assert.AreEqual(0, asset.VolumeConstraints.Length);
            Assert.IsTrue(asset.GlobalVolume.Enabled, "the pressure constraint returns in the fallback");
            Assert.AreEqual(MathF.Abs(slab.SignedVolume()), asset.GlobalVolume.RestVolume, 1e-6f);
            Assert.IsTrue(GenerationTestUtil.HasWarningContaining(report, "too thin"), report.Summary());
            Assert.AreEqual(asset.SurfaceParticleCount, report.TotalParticles);
            Assert.AreEqual(0, GenerationTestUtil.CountType(asset, DistanceConstraintType.SurfaceToInterior));
        }

        [Test]
        public void MaxParticlesCapCoarsensTheLattice()
        {
            var highres = ProceduralMeshes.ValidationShape("highres");
            var sim = MeshSimplifier.Simplify(highres, SimplifyOptions.ForTriangles(400));
            var settings = GenerationTestUtil.Settings();
            settings.MaxParticles = 300;
            settings.VoxelResolution = 24;
            var asset = GenerationTestUtil.Volume(sim, settings, out var report);
            GenerationTestUtil.AssertAssetConsistent(asset);
            Assert.Less(sim.VertexCount, 300, "the surface alone fits the budget");
            Assert.LessOrEqual(asset.ParticleCount, 300, "particle cap respected: " + asset.ParticleCount);
            Assert.AreEqual(SimulationMode.Volume, asset.Mode, report.Summary());
            Assert.Greater(asset.InteriorParticleCount, 0, "coarsening keeps an interior lattice");
            Assert.Greater(asset.VoxelSize, sim.ComputeBounds().MaxDimension / 24f, "cell size grew");
            Assert.IsTrue(GenerationTestUtil.HasWarningContaining(report, "coarsened"), report.Summary());
            TestContext.WriteLine("cap 300: " + asset.SurfaceParticleCount + " surface + " + asset.InteriorParticleCount + " interior, cell " + asset.VoxelSize.ToString("0.####"));
        }

        [Test]
        public void SurfaceBudgetExhaustedFallsBackWithWarning()
        {
            var sphere = ProceduralMeshes.IcoSphere(0.1f, 3);
            var settings = GenerationTestUtil.Settings();
            settings.MaxParticles = sphere.VertexCount;
            var asset = GenerationTestUtil.Volume(sphere, settings, out var report);
            Assert.AreEqual(SimulationMode.Surface, asset.Mode);
            Assert.AreEqual(sphere.VertexCount, asset.ParticleCount);
            Assert.IsTrue(asset.GlobalVolume.Enabled);
            Assert.IsTrue(GenerationTestUtil.HasWarningContaining(report, "MaxParticles"));
        }

        [Test]
        public void VolumeConstraintsCanBeSwitchedOff()
        {
            var settings = GenerationTestUtil.Settings();
            settings.GenerateVolumeConstraints = false;
            settings.LatticeShearConstraints = false;
            var asset = GenerationTestUtil.Volume(ProceduralMeshes.IcoSphere(0.1f, 3), settings, out _);
            Assert.AreEqual(SimulationMode.Volume, asset.Mode);
            Assert.Greater(asset.InteriorParticleCount, 50);
            Assert.AreEqual(0, asset.VolumeConstraints.Length);
            Assert.AreEqual(0, GenerationTestUtil.CountType(asset, DistanceConstraintType.Shear));
            Assert.Greater(GenerationTestUtil.CountType(asset, DistanceConstraintType.Lattice), 0);
        }

        [Test]
        public void InteriorSpacingMultiplierCoarsensTheLattice()
        {
            var sphere = ProceduralMeshes.IcoSphere(0.1f, 3);
            var fine = GenerationTestUtil.Volume(sphere, GenerationTestUtil.Settings(), out _);
            var settings = GenerationTestUtil.Settings();
            settings.InteriorSpacingMultiplier = 2f;
            var coarse = GenerationTestUtil.Volume(sphere, settings, out _);
            Assert.AreEqual(fine.VoxelSize * 2f, coarse.VoxelSize, 1e-6f);
            Assert.Less(coarse.InteriorParticleCount, fine.InteriorParticleCount / 4);
            Assert.Greater(coarse.InteriorParticleCount, 0);
        }
    }
}
