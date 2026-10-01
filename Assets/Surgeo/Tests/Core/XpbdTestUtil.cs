using System;
using NUnit.Framework;
using Surgeo.Core;
using Surgeo.Core.Deformable;
using Surgeo.Core.Geometry;
using Surgeo.Core.Processing;

namespace Surgeo.Tests
{
    /// <summary>Shared helpers for the XPBD solver and collision tests.</summary>
    internal static class XpbdTestUtil
    {
        public const float Rate = 90f;
        public const float Dt = 1f / Rate;

        public static BuildSettings Settings(BendingMode bending = BendingMode.Distance)
        {
            var s = new BuildSettings();
            s.ApplyResolutionPreset();
            s.Bending = bending;
            return s;
        }

        public static SoftBodyState SurfaceState(MeshData mesh, MaterialPresetData material, BuildSettings settings = null)
        {
            settings ??= Settings();
            var asset = new SoftBodyAssetData();
            var report = new BuildReport();
            SimulationMeshGenerator.GenerateSurface(mesh, material, settings, asset, report);
            Assert.IsTrue(report.Success, report.Summary());
            return SoftBodyState.FromAsset(asset, material);
        }

        public static SoftBodyState VolumeState(MeshData mesh, MaterialPresetData material, BuildSettings settings = null)
        {
            settings ??= Settings();
            var asset = new SoftBodyAssetData();
            var report = new BuildReport();
            VolumeGenerator.GenerateVolume(mesh, material, settings, asset, report);
            Assert.IsTrue(report.Success, report.Summary());
            Assert.AreEqual(SimulationMode.Volume, asset.Mode, "expected a volume asset: " + report.Summary());
            return SoftBodyState.FromAsset(asset, material);
        }

        /// <summary>Cloth sheet state: ClothSheet(size, segments) lies in the XZ plane at y = 0 with normal +Y.</summary>
        public static SoftBodyState Cloth(float size = 0.4f, int segments = 16, MaterialPresetData material = null, BendingMode bending = BendingMode.Distance)
        {
            return SurfaceState(ProceduralMeshes.ClothSheet(size, segments), material ?? MaterialPresetData.Cloth(), Settings(bending));
        }

        /// <summary>Moves every particle (positions, previous positions and rest positions) by an offset.</summary>
        public static void Translate(SoftBodyState s, Vec3 offset, bool rest = false)
        {
            for (int i = 0; i < s.ParticleCount; i++)
            {
                s.Positions[i] += offset;
                s.PrevPositions[i] += offset;
                if (rest) s.RestPositions[i] += offset;
            }
            s.UpdateBounds();
        }

        /// <summary>Pins (inverse mass 0) every particle whose coordinate along axis is within tol of value.</summary>
        public static int PinWhere(SoftBodyState s, int axis, float value, float tol)
        {
            int n = 0;
            for (int i = 0; i < s.ParticleCount; i++)
            {
                if (MathF.Abs(s.Positions[i][axis] - value) <= tol)
                {
                    s.InvMass[i] = 0f;
                    s.Flags[i] |= ParticleFlags.Pinned;
                    s.Velocities[i] = Vec3.Zero;
                    n++;
                }
            }
            return n;
        }

        public static void AssertFinite(SoftBodyState s, string context = "")
        {
            for (int i = 0; i < s.ParticleCount; i++)
            {
                Assert.IsTrue(s.Positions[i].IsFinite, "position " + i + " not finite " + context);
                Assert.IsTrue(s.Velocities[i].IsFinite, "velocity " + i + " not finite " + context);
            }
        }

        public static Bounds3 FreeBounds(SoftBodyState s)
        {
            var b = Bounds3.Empty;
            for (int i = 0; i < s.ParticleCount; i++) if (s.InvMass[i] > 0f) b.Encapsulate(s.Positions[i]);
            return b;
        }

        public static float MeanY(SoftBodyState s, bool freeOnly = true)
        {
            double sum = 0; int n = 0;
            for (int i = 0; i < s.ParticleCount; i++)
            {
                if (freeOnly && s.InvMass[i] <= 0f) continue;
                sum += s.Positions[i].y; n++;
            }
            return n > 0 ? (float)(sum / n) : 0f;
        }

        public static Vec3 Centroid(SoftBodyState s, bool freeOnly = true)
        {
            Vec3 sum = Vec3.Zero; int n = 0;
            for (int i = 0; i < s.ParticleCount; i++)
            {
                if (freeOnly && s.InvMass[i] <= 0f) continue;
                sum += s.Positions[i]; n++;
            }
            return n > 0 ? sum / n : Vec3.Zero;
        }

        public static int CountType(SoftBodyState s, DistanceConstraintType type)
        {
            int n = 0;
            for (int i = 0; i < s.Distance.Count; i++) if (s.Distance.Items[i].Type == type) n++;
            return n;
        }

        public static void Run(XPBDSolverCore solver, SoftBodyState state, SolverSettings settings, float seconds, CollisionShape[] shapes = null)
        {
            int steps = (int)MathF.Round(seconds * Rate);
            for (int k = 0; k < steps; k++) solver.Step(state, settings, Dt, shapes, shapes?.Length ?? 0);
        }
    }
}
