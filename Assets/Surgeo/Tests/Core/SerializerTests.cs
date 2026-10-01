using System;
using NUnit.Framework;
using Surgeo.Core;
using Surgeo.Core.Deformable;
using Surgeo.Core.Geometry;

namespace Surgeo.Tests
{
    /// <summary>
    /// Round trips built assets through <see cref="SoftBodyAssetSerializer"/> and compares every array element for
    /// element. Three unrelated shapes: the blob (surface mode, closed, global volume constraint), the cube in volume
    /// mode (tets, voxel debug data, tetrahedron bindings) and the two material sphere (submeshes and roles).
    /// </summary>
    public class SerializerTests
    {
        private static SoftBodyAssetData Build(string shape, SimulationMode mode, MaterialPresetData material, BuildSettings settings = null)
        {
            var mesh = ProceduralMeshes.ValidationShape(shape);
            settings ??= BuildSettings.ForQuality(QualityPreset.QuestLow);
            settings.Mode = mode;
            var report = new BuildReport();
            var asset = SoftBodyBuildPipeline.Build(mesh, settings, material, report);
            Assert.IsTrue(report.Success, report.Summary());
            Assert.Greater(asset.ParticleCount, 0);
            return asset;
        }

        [Test]
        public void BlobSurfaceAssetRoundTripsExactly()
        {
            var asset = Build("blob", SimulationMode.Surface, MaterialPresetData.Liver());
            Assert.IsTrue(asset.GlobalVolume.Enabled, "closed blob gets a global volume constraint");
            byte[] blob = SoftBodyAssetSerializer.Serialize(asset);
            Assert.IsTrue(SoftBodyAssetSerializer.IsValidBlob(blob));
            TestContext.WriteLine("blob asset: " + asset.ParticleCount + " particles, " + asset.RenderMesh.VertexCount + " render vertices, blob " + blob.Length + " bytes");
            var copy = SoftBodyAssetSerializer.Deserialize(blob);
            AssertSameAsset(asset, copy);
            // The copy is usable: a state builds from it and steps without NaN.
            var state = SoftBodyState.FromAsset(copy, MaterialPresetData.Liver());
            var solver = new XPBDSolverCore();
            for (int i = 0; i < 10; i++) solver.Step(state, SolverSettings.QuestBalanced, 1f / 72f);
            for (int i = 0; i < state.ParticleCount; i++) Assert.IsTrue(state.Positions[i].IsFinite);
            // Re serializing the copy gives the identical blob (the format is canonical).
            byte[] again = SoftBodyAssetSerializer.Serialize(copy);
            Assert.AreEqual(blob.Length, again.Length);
            for (int i = 0; i < blob.Length; i++) if (blob[i] != again[i]) Assert.Fail("blob differs at byte " + i);
        }

        [Test]
        public void CubeVolumeAssetRoundTripsWithVoxelsAndTets()
        {
            var asset = Build("cube", SimulationMode.Volume, MaterialPresetData.Muscle());
            Assert.AreEqual(SimulationMode.Volume, asset.Mode);
            Assert.Greater(asset.VolumeConstraints.Length, 0, "volume mode has tets");
            Assert.Greater(asset.InteriorParticleCount, 0);
            var copy = SoftBodyAssetSerializer.Deserialize(SoftBodyAssetSerializer.Serialize(asset));
            AssertSameAsset(asset, copy);
            Assert.AreEqual(asset.VoxelOccupancy.Length, copy.VoxelOccupancy.Length);
        }

        [Test]
        public void TwoMaterialSphereKeepsSubMeshesAndRoles()
        {
            var settings = BuildSettings.ForQuality(QualityPreset.QuestLow);
            settings.SubMeshRoles = new[] { SubMeshRole.Deformable, SubMeshRole.Cuttable };
            var asset = Build("twoMaterials", SimulationMode.Surface, MaterialPresetData.Skin(), settings);
            Assert.GreaterOrEqual(asset.RenderMesh.SubMeshCount, 2, "two material sphere keeps two submeshes");
            var copy = SoftBodyAssetSerializer.Deserialize(SoftBodyAssetSerializer.Serialize(asset));
            AssertSameAsset(asset, copy);
            Assert.IsNotNull(copy.SettingsUsed.SubMeshRoles);
            Assert.AreEqual(SubMeshRole.Cuttable, copy.SettingsUsed.SubMeshRoles[1]);
        }

        [Test]
        public void NullOptionalFieldsSurvive()
        {
            var asset = new SoftBodyAssetData
            {
                SourceName = null,
                RestPositions = new[] { new Vec3(1f, 2f, 3f) },
                InverseMass = new[] { 0.5f },
                Flags = new[] { ParticleFlags.Surface | ParticleFlags.Pinned },
                RenderMesh = new MeshData(new[] { new Vec3(0f, 0f, 0f), new Vec3(1f, 0f, 0f), new Vec3(0f, 1f, 0f) }, new[] { 0, 1, 2 }) { Normals = null, UVs = null, TriangleSubMeshIds = null },
                Binding = null,
                Report = null,
                SettingsUsed = null
            };
            var copy = SoftBodyAssetSerializer.Deserialize(SoftBodyAssetSerializer.Serialize(asset));
            Assert.IsNull(copy.SourceName);
            Assert.IsNull(copy.RenderMesh.Normals);
            Assert.IsNull(copy.RenderMesh.UVs);
            Assert.IsNull(copy.RenderMesh.TriangleSubMeshIds);
            Assert.IsNull(copy.Binding);
            Assert.IsNull(copy.Report);
            Assert.IsNull(copy.SettingsUsed);
            Assert.AreEqual(ParticleFlags.Surface | ParticleFlags.Pinned, copy.Flags[0]);
            Assert.AreEqual(new Vec3(1f, 2f, 3f), copy.RestPositions[0]);
        }

        [Test]
        public void BadBlobsAreRejected()
        {
            Assert.IsFalse(SoftBodyAssetSerializer.IsValidBlob(null));
            Assert.IsFalse(SoftBodyAssetSerializer.IsValidBlob(new byte[3]));
            Assert.IsFalse(SoftBodyAssetSerializer.IsValidBlob(new byte[] { 1, 2, 3, 4, 5, 6, 7, 8 }));
            Assert.Throws<System.IO.InvalidDataException>(() => SoftBodyAssetSerializer.Deserialize(new byte[] { (byte)'X', (byte)'B', (byte)'A', (byte)'1', 1, 0, 0, 0 }));
        }

        // ------------------------------------------------------------------ comparison

        private static void AssertSameAsset(SoftBodyAssetData a, SoftBodyAssetData b)
        {
            Assert.AreEqual(a.SourceName, b.SourceName);
            Assert.AreEqual(a.Version, b.Version);
            Assert.AreEqual(a.Mode, b.Mode);
            Assert.AreEqual(a.Classification, b.Classification);
            Assert.AreEqual(a.MaterialPresetName, b.MaterialPresetName);
            AssertVec3Array(a.RestPositions, b.RestPositions, "RestPositions");
            AssertFloatArray(a.InverseMass, b.InverseMass, "InverseMass");
            Assert.AreEqual(a.Flags.Length, b.Flags.Length, "Flags length");
            for (int i = 0; i < a.Flags.Length; i++) Assert.AreEqual(a.Flags[i], b.Flags[i], "Flags[" + i + "]");
            Assert.AreEqual(a.SurfaceParticleCount, b.SurfaceParticleCount);
            Assert.AreEqual(a.ParticleSpacing, b.ParticleSpacing);
            AssertIntArray(a.SurfaceTriangles, b.SurfaceTriangles, "SurfaceTriangles");
            AssertIntArray(a.SurfaceTriangleSubMesh, b.SurfaceTriangleSubMesh, "SurfaceTriangleSubMesh");

            Assert.AreEqual(a.DistanceConstraints.Length, b.DistanceConstraints.Length, "distance count");
            for (int i = 0; i < a.DistanceConstraints.Length; i++)
            {
                var x = a.DistanceConstraints[i]; var y = b.DistanceConstraints[i];
                Assert.IsTrue(x.A == y.A && x.B == y.B && x.RestLength == y.RestLength && x.Compliance == y.Compliance && x.Type == y.Type, "distance " + i);
            }
            Assert.AreEqual(a.BendingConstraints.Length, b.BendingConstraints.Length, "bending count");
            for (int i = 0; i < a.BendingConstraints.Length; i++)
            {
                var x = a.BendingConstraints[i]; var y = b.BendingConstraints[i];
                Assert.IsTrue(x.A == y.A && x.B == y.B && x.C == y.C && x.D == y.D && x.RestAngle == y.RestAngle && x.Compliance == y.Compliance, "bending " + i);
            }
            Assert.AreEqual(a.VolumeConstraints.Length, b.VolumeConstraints.Length, "volume count");
            for (int i = 0; i < a.VolumeConstraints.Length; i++)
            {
                var x = a.VolumeConstraints[i]; var y = b.VolumeConstraints[i];
                Assert.IsTrue(x.A == y.A && x.B == y.B && x.C == y.C && x.D == y.D && x.RestVolume == y.RestVolume && x.Compliance == y.Compliance, "volume " + i);
            }
            AssertIntArray(a.ShapeMatchIndices, b.ShapeMatchIndices, "ShapeMatchIndices");
            Assert.AreEqual(a.ShapeMatchClusters.Length, b.ShapeMatchClusters.Length);
            for (int i = 0; i < a.ShapeMatchClusters.Length; i++)
            {
                var x = a.ShapeMatchClusters[i]; var y = b.ShapeMatchClusters[i];
                Assert.IsTrue(x.Start == y.Start && x.Count == y.Count && x.Stiffness == y.Stiffness, "cluster " + i);
            }
            Assert.AreEqual(a.GlobalVolume.RestVolume, b.GlobalVolume.RestVolume);
            Assert.AreEqual(a.GlobalVolume.Compliance, b.GlobalVolume.Compliance);
            Assert.AreEqual(a.GlobalVolume.Pressure, b.GlobalVolume.Pressure);
            Assert.AreEqual(a.GlobalVolume.Enabled, b.GlobalVolume.Enabled);

            AssertIntArray(a.CollisionProxyTriangles, b.CollisionProxyTriangles, "CollisionProxyTriangles");
            Assert.AreEqual(a.ParticleRadius, b.ParticleRadius);

            Assert.AreEqual(a.VoxelDimensions, b.VoxelDimensions);
            Assert.AreEqual(a.VoxelOrigin, b.VoxelOrigin);
            Assert.AreEqual(a.VoxelSize, b.VoxelSize);
            Assert.AreEqual(a.VoxelOccupancy.Length, b.VoxelOccupancy.Length, "voxel occupancy length");
            for (int i = 0; i < a.VoxelOccupancy.Length; i++) if (a.VoxelOccupancy[i] != b.VoxelOccupancy[i]) Assert.Fail("VoxelOccupancy[" + i + "]");

            AssertSameMesh(a.RenderMesh, b.RenderMesh);
            AssertSameBinding(a.Binding, b.Binding);
            AssertSameMat3(a.SourceToSimulation.Linear, b.SourceToSimulation.Linear);
            Assert.AreEqual(a.SourceToSimulation.Translation, b.SourceToSimulation.Translation);

            AssertSameReport(a.Report, b.Report);
            AssertSameSettings(a.SettingsUsed, b.SettingsUsed);
        }

        private static void AssertSameMesh(MeshData a, MeshData b)
        {
            if (a == null) { Assert.IsNull(b); return; }
            Assert.IsNotNull(b);
            Assert.AreEqual(a.Name, b.Name);
            AssertVec3Array(a.Positions, b.Positions, "mesh positions");
            if (a.Normals == null) Assert.IsNull(b.Normals); else AssertVec3Array(a.Normals, b.Normals, "mesh normals");
            if (a.UVs == null) Assert.IsNull(b.UVs);
            else
            {
                Assert.AreEqual(a.UVs.Length, b.UVs.Length);
                for (int i = 0; i < a.UVs.Length; i++) Assert.AreEqual(a.UVs[i], b.UVs[i], "uv " + i);
            }
            AssertIntArray(a.Triangles, b.Triangles, "mesh triangles");
            if (a.SubMeshes == null) Assert.IsNull(b.SubMeshes);
            else
            {
                Assert.AreEqual(a.SubMeshes.Length, b.SubMeshes.Length, "submesh count");
                for (int i = 0; i < a.SubMeshes.Length; i++)
                {
                    Assert.AreEqual(a.SubMeshes[i].IndexStart, b.SubMeshes[i].IndexStart);
                    Assert.AreEqual(a.SubMeshes[i].IndexCount, b.SubMeshes[i].IndexCount);
                    Assert.AreEqual(a.SubMeshes[i].MaterialIndex, b.SubMeshes[i].MaterialIndex);
                }
            }
            if (a.TriangleSubMeshIds == null) Assert.IsNull(b.TriangleSubMeshIds); else AssertIntArray(a.TriangleSubMeshIds, b.TriangleSubMeshIds, "TriangleSubMeshIds");
        }

        private static void AssertSameBinding(RenderBindingData a, RenderBindingData b)
        {
            if (a == null) { Assert.IsNull(b); return; }
            Assert.IsNotNull(b);
            Assert.AreEqual(a.Entries.Length, b.Entries.Length, "binding entries");
            for (int i = 0; i < a.Entries.Length; i++)
            {
                var x = a.Entries[i]; var y = b.Entries[i];
                Assert.IsTrue(x.Kind == y.Kind && x.Element == y.Element && x.Element2 == y.Element2 && x.Element3 == y.Element3
                    && x.Weights == y.Weights && x.W4 == y.W4 && x.Offset == y.Offset, "binding entry " + i);
            }
            AssertIntArray(a.BindingTets, b.BindingTets, "BindingTets");
        }

        private static void AssertSameReport(BuildReport a, BuildReport b)
        {
            if (a == null) { Assert.IsNull(b); return; }
            Assert.IsNotNull(b);
            Assert.AreEqual(a.Success, b.Success);
            Assert.AreEqual(a.Classification, b.Classification);
            Assert.AreEqual(a.ChosenMode, b.ChosenMode);
            Assert.AreEqual(a.SourceVertices, b.SourceVertices);
            Assert.AreEqual(a.SourceTriangles, b.SourceTriangles);
            Assert.AreEqual(a.SourceSubMeshes, b.SourceSubMeshes);
            Assert.AreEqual(a.SourceBounds.Min, b.SourceBounds.Min);
            Assert.AreEqual(a.SourceBounds.Max, b.SourceBounds.Max);
            Assert.AreEqual(a.WeldedVertices, b.WeldedVertices);
            Assert.AreEqual(a.RemovedDegenerateTriangles, b.RemovedDegenerateTriangles);
            Assert.AreEqual(a.FlippedTriangles, b.FlippedTriangles);
            Assert.AreEqual(a.DroppedComponents, b.DroppedComponents);
            Assert.AreEqual(a.ClosedHoles, b.ClosedHoles);
            Assert.AreEqual(a.ComponentCount, b.ComponentCount);
            Assert.AreEqual(a.BoundaryEdges, b.BoundaryEdges);
            Assert.AreEqual(a.NonManifoldEdges, b.NonManifoldEdges);
            Assert.AreEqual(a.BoundaryLoops, b.BoundaryLoops);
            Assert.AreEqual(a.IsClosed, b.IsClosed);
            Assert.AreEqual(a.IsManifold, b.IsManifold);
            Assert.AreEqual(a.EstimatedThickness, b.EstimatedThickness);
            Assert.AreEqual(a.SurfaceArea, b.SurfaceArea);
            Assert.AreEqual(a.EnclosedVolume, b.EnclosedVolume);
            Assert.AreEqual(a.SimulationTriangles, b.SimulationTriangles);
            Assert.AreEqual(a.SurfaceParticles, b.SurfaceParticles);
            Assert.AreEqual(a.InteriorParticles, b.InteriorParticles);
            Assert.AreEqual(a.TotalParticles, b.TotalParticles);
            Assert.AreEqual(a.DistanceConstraints, b.DistanceConstraints);
            Assert.AreEqual(a.BendingConstraints, b.BendingConstraints);
            Assert.AreEqual(a.VolumeConstraints, b.VolumeConstraints);
            Assert.AreEqual(a.ShapeClusters, b.ShapeClusters);
            Assert.AreEqual(a.CollisionProxyTriangles, b.CollisionProxyTriangles);
            Assert.AreEqual(a.RenderVertices, b.RenderVertices);
            Assert.AreEqual(a.BoundRenderVertices, b.BoundRenderVertices);
            Assert.AreEqual(a.ParticleSpacing, b.ParticleSpacing);
            Assert.AreEqual(a.ScaleApplied, b.ScaleApplied);
            Assert.AreEqual(a.TotalMilliseconds, b.TotalMilliseconds);
            Assert.AreEqual(a.Messages.Count, b.Messages.Count, "message count");
            for (int i = 0; i < a.Messages.Count; i++)
            {
                Assert.AreEqual(a.Messages[i].Level, b.Messages[i].Level);
                Assert.AreEqual(a.Messages[i].Stage, b.Messages[i].Stage);
                Assert.AreEqual(a.Messages[i].Text, b.Messages[i].Text);
            }
            // The summary text is regenerated from the counters and messages, so it must match the original.
            Assert.AreEqual(a.Summary(), b.Summary());
        }

        private static void AssertSameSettings(BuildSettings a, BuildSettings b)
        {
            if (a == null) { Assert.IsNull(b); return; }
            Assert.IsNotNull(b);
            Assert.AreEqual(a.Mode, b.Mode);
            Assert.AreEqual(a.Resolution, b.Resolution);
            Assert.AreEqual(a.Quality, b.Quality);
            Assert.AreEqual(a.WeldToleranceRelative, b.WeldToleranceRelative);
            Assert.AreEqual(a.RemoveDegenerateTriangles, b.RemoveDegenerateTriangles);
            Assert.AreEqual(a.MinTriangleQuality, b.MinTriangleQuality);
            Assert.AreEqual(a.FixWinding, b.FixWinding);
            Assert.AreEqual(a.RecalculateNormals, b.RecalculateNormals);
            Assert.AreEqual(a.DropTinyComponentsFraction, b.DropTinyComponentsFraction);
            Assert.AreEqual(a.CloseHolesUpToVertices, b.CloseHolesUpToVertices);
            Assert.AreEqual(a.NormalizeLargestDimensionTo, b.NormalizeLargestDimensionTo);
            Assert.AreEqual(a.TargetSurfaceTriangles, b.TargetSurfaceTriangles);
            Assert.AreEqual(a.MaxParticles, b.MaxParticles);
            Assert.AreEqual(a.VoxelResolution, b.VoxelResolution);
            Assert.AreEqual(a.CollisionProxyTriangles, b.CollisionProxyTriangles);
            Assert.AreEqual(a.Bending, b.Bending);
            Assert.AreEqual(a.LatticeShearConstraints, b.LatticeShearConstraints);
            Assert.AreEqual(a.GenerateVolumeConstraints, b.GenerateVolumeConstraints);
            Assert.AreEqual(a.GlobalVolumeConstraintForClosedSurfaces, b.GlobalVolumeConstraintForClosedSurfaces);
            Assert.AreEqual(a.ShapeMatchingClusterSize, b.ShapeMatchingClusterSize);
            Assert.AreEqual(a.ThinShellThicknessRatio, b.ThinShellThicknessRatio);
            Assert.AreEqual(a.OpenBoundaryFraction, b.OpenBoundaryFraction);
            if (a.SubMeshRoles == null) Assert.IsNull(b.SubMeshRoles);
            else
            {
                Assert.AreEqual(a.SubMeshRoles.Length, b.SubMeshRoles.Length);
                for (int i = 0; i < a.SubMeshRoles.Length; i++) Assert.AreEqual(a.SubMeshRoles[i], b.SubMeshRoles[i]);
            }
            Assert.AreEqual(a.BuildDebugData, b.BuildDebugData);
            Assert.AreEqual(a.BindRenderMesh, b.BindRenderMesh);
            Assert.AreEqual(a.InteriorSpacingMultiplier, b.InteriorSpacingMultiplier);
        }

        private static void AssertSameMat3(Mat3 a, Mat3 b)
        {
            Assert.IsTrue(a.m00 == b.m00 && a.m01 == b.m01 && a.m02 == b.m02 && a.m10 == b.m10 && a.m11 == b.m11 && a.m12 == b.m12 && a.m20 == b.m20 && a.m21 == b.m21 && a.m22 == b.m22, "Mat3");
        }

        private static void AssertVec3Array(Vec3[] a, Vec3[] b, string what)
        {
            Assert.IsNotNull(b, what);
            Assert.AreEqual(a.Length, b.Length, what + " length");
            for (int i = 0; i < a.Length; i++) if (a[i] != b[i]) Assert.Fail(what + "[" + i + "] " + a[i] + " != " + b[i]);
        }

        private static void AssertFloatArray(float[] a, float[] b, string what)
        {
            Assert.IsNotNull(b, what);
            Assert.AreEqual(a.Length, b.Length, what + " length");
            for (int i = 0; i < a.Length; i++) if (a[i] != b[i]) Assert.Fail(what + "[" + i + "] " + a[i] + " != " + b[i]);
        }

        private static void AssertIntArray(int[] a, int[] b, string what)
        {
            Assert.IsNotNull(b, what);
            Assert.AreEqual(a.Length, b.Length, what + " length");
            for (int i = 0; i < a.Length; i++) if (a[i] != b[i]) Assert.Fail(what + "[" + i + "] " + a[i] + " != " + b[i]);
        }
    }
}
