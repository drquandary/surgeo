using System;
using NUnit.Framework;
using Surgeo.Core;
using Surgeo.Core.Deformable;
using Surgeo.Core.Geometry;
using Surgeo.Core.Processing;
using Surgeo.Core.Topology;

namespace Surgeo.Tests
{
    /// <summary>Shared helpers for the generation and binding tests.</summary>
    internal static class GenerationTestUtil
    {
        public static MaterialPresetData Material() => MaterialPresetData.GenericSoft();

        public static BuildSettings Settings()
        {
            var s = new BuildSettings();
            s.ApplyResolutionPreset();
            return s;
        }

        public static SoftBodyAssetData Surface(MeshData mesh, BuildSettings settings, out BuildReport report, MaterialPresetData material = null)
        {
            var asset = new SoftBodyAssetData();
            report = new BuildReport();
            SimulationMeshGenerator.GenerateSurface(mesh, material ?? Material(), settings, asset, report);
            return asset;
        }

        public static SoftBodyAssetData Volume(MeshData mesh, BuildSettings settings, out BuildReport report, MaterialPresetData material = null)
        {
            var asset = new SoftBodyAssetData();
            report = new BuildReport();
            VolumeGenerator.GenerateVolume(mesh, material ?? Material(), settings, asset, report);
            return asset;
        }

        public static float SphereVolume(float r) => 4f / 3f * MathUtil.PI * r * r * r;

        public static int CountType(SoftBodyAssetData asset, DistanceConstraintType type)
        {
            int n = 0;
            for (int i = 0; i < asset.DistanceConstraints.Length; i++) if (asset.DistanceConstraints[i].Type == type) n++;
            return n;
        }

        public static int CountKind(RenderBindingData binding, BindingKind kind)
        {
            int n = 0;
            for (int i = 0; i < binding.Entries.Length; i++) if (binding.Entries[i].Kind == kind) n++;
            return n;
        }

        public static bool HasWarningContaining(BuildReport report, string text)
        {
            foreach (var m in report.Messages)
                if (m.Level == MessageLevel.Warning && m.Text.IndexOf(text, StringComparison.OrdinalIgnoreCase) >= 0) return true;
            return false;
        }

        /// <summary>Every index in range, every number finite, masses non negative, rest lengths and volumes finite.</summary>
        public static void AssertAssetConsistent(SoftBodyAssetData asset)
        {
            int n = asset.ParticleCount;
            Assert.Greater(n, 0, "particles");
            Assert.AreEqual(n, asset.InverseMass.Length, "inverse mass length");
            Assert.AreEqual(n, asset.Flags.Length, "flags length");
            Assert.LessOrEqual(asset.SurfaceParticleCount, n);
            for (int i = 0; i < n; i++)
            {
                Assert.IsTrue(asset.RestPositions[i].IsFinite, "rest position " + i);
                Assert.IsFalse(float.IsNaN(asset.InverseMass[i]) || float.IsInfinity(asset.InverseMass[i]), "inverse mass " + i);
                Assert.GreaterOrEqual(asset.InverseMass[i], 0f, "inverse mass " + i);
                bool surface = (asset.Flags[i] & ParticleFlags.Surface) != 0, interior = (asset.Flags[i] & ParticleFlags.Interior) != 0;
                Assert.AreEqual(i < asset.SurfaceParticleCount, surface, "surface flag of particle " + i);
                Assert.AreEqual(i >= asset.SurfaceParticleCount, interior, "interior flag of particle " + i);
            }
            for (int i = 0; i < asset.SurfaceTriangles.Length; i++)
                Assert.IsTrue(asset.SurfaceTriangles[i] >= 0 && asset.SurfaceTriangles[i] < asset.SurfaceParticleCount, "surface triangle index " + i);
            Assert.AreEqual(asset.SurfaceTriangleCount, asset.SurfaceTriangleSubMesh.Length, "submesh ids per triangle");
            foreach (var c in asset.DistanceConstraints)
            {
                Assert.IsTrue(c.A >= 0 && c.A < n && c.B >= 0 && c.B < n && c.A != c.B, "distance constraint indices");
                Assert.IsFalse(float.IsNaN(c.RestLength) || float.IsInfinity(c.RestLength), "rest length");
                Assert.GreaterOrEqual(c.Compliance, 0f);
            }
            foreach (var c in asset.BendingConstraints)
            {
                Assert.IsTrue(c.A >= 0 && c.A < n && c.B >= 0 && c.B < n && c.C >= 0 && c.C < n && c.D >= 0 && c.D < n, "bending indices");
                Assert.IsFalse(float.IsNaN(c.RestAngle), "rest angle");
            }
            foreach (var c in asset.VolumeConstraints)
            {
                Assert.IsTrue(c.A >= 0 && c.A < n && c.B >= 0 && c.B < n && c.C >= 0 && c.C < n && c.D >= 0 && c.D < n, "tet indices");
                Assert.IsFalse(float.IsNaN(c.RestVolume) || float.IsInfinity(c.RestVolume), "rest volume");
            }
            for (int i = 0; i < asset.CollisionProxyTriangles.Length; i++)
                Assert.IsTrue(asset.CollisionProxyTriangles[i] >= 0 && asset.CollisionProxyTriangles[i] < asset.SurfaceParticleCount, "proxy index " + i);
            Assert.Greater(asset.ParticleSpacing, 0f);
            Assert.Greater(asset.ParticleRadius, 0f);
        }

        /// <summary>
        /// Inside test by majority over the point and four samples displaced by a few percent of a cell. TriangleBVH.IsInside
        /// uses fixed ray directions (two share equal x and z components) that graze shared edges of symmetric meshes when the
        /// query point sits exactly on a lattice; the displaced samples are inside too when the point is at least half a cell
        /// from the surface, so they vote out that degeneracy.
        /// </summary>
        public static bool RobustInside(Surgeo.Core.Spatial.TriangleBVH bvh, Vec3 p, float cell)
        {
            int votes = bvh.IsInside(p) ? 1 : 0;
            for (int k = 1; k <= 4; k++) if (bvh.IsInside(Voxelizer.JitteredSample(p, cell, k * 7919))) votes++;
            return votes >= 3;
        }

        public static TopologyMesh SurfaceTopology(SoftBodyAssetData asset) => TopologyMesh.Build(asset.SurfaceParticleCount, asset.SurfaceTriangles);

        /// <summary>The kidney sample, repaired and rescaled to 0.12 m, plus its simplified simulation surface (about 1500 triangles).</summary>
        public static MeshData KidneyRenderAndSim(out MeshData sim, out BuildSettings settings)
        {
            var src = ModelProcessingTestUtil.LoadSampleOrIgnore("BodyParts3D/right_kidney_FJ3147.obj");
            settings = Settings();
            settings.NormalizeLargestDimensionTo = 0.12f;
            var report = new BuildReport();
            var render = SoftBodyMeshRepair.Repair(src, settings, report);
            Assert.IsTrue(report.IsClosed, "kidney should be closed after repair");
            sim = MeshSimplifier.Simplify(render, SimplifyOptions.ForTriangles(1500));
            Assert.LessOrEqual(sim.TriangleCount, 1500);
            return render;
        }
    }
}
