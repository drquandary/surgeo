using System;
using Surgeo.Core.Geometry;
using Surgeo.Core.Processing;

namespace Surgeo.Core.Deformable
{
    /// <summary>
    /// The automatic physicalization pipeline. One call turns an arbitrary mesh into a simulation asset:
    ///
    ///   source mesh -> analyze -> repair (weld, degenerate, winding, islands, holes, scale)
    ///               -> classify (surface / volume / rigid) -> simplify to the simulation budget
    ///               -> particles + constraints (surface or voxel volume) -> collision proxy
    ///               -> render mesh binding -> asset
    ///
    /// The same code runs in the Unity editor (SoftBodyBuilder), at runtime (RuntimeMeshLoader) and in the
    /// command line tool. Nothing here knows about anatomy: behaviour comes from geometry, the material
    /// preset and the settings only.
    /// </summary>
    public static class SoftBodyBuildPipeline
    {
        public const string Stage = "pipeline";

        /// <summary>Runs the full pipeline. Never throws on bad geometry: check <c>report.Success</c> and the messages.</summary>
        public static SoftBodyAssetData Build(MeshData source, BuildSettings settings, MaterialPresetData material, BuildReport report = null)
        {
            settings = settings?.Clone() ?? new BuildSettings();
            material ??= MaterialPresetData.GenericSoft();
            report ??= new BuildReport();
            var asset = new SoftBodyAssetData
            {
                SourceName = source?.Name ?? "mesh",
                MaterialPresetName = material.Name,
                Report = report,
                SettingsUsed = settings
            };

            try
            {
                if (source == null || source.Positions == null || source.Triangles == null || source.TriangleCount == 0)
                {
                    report.Error(Stage, "Source mesh has no triangles.");
                    return asset;
                }
                if (settings.Resolution != ResolutionPreset.Custom) settings.ApplyResolutionPreset();

                // 1. Preserve the source: everything below works on copies.
                report.BeginStage("analyze");
                report.SourceVertices = source.VertexCount;
                report.SourceTriangles = source.TriangleCount;
                report.SourceSubMeshes = Math.Max(1, source.SubMeshCount);
                report.SourceBounds = source.ComputeBounds();
                var analysis = SoftBodyMeshAnalyzer.Analyze(source, settings);
                report.Info("analyze", analysis.Summary());
                if (analysis.Classification == GeometryClass.Invalid)
                {
                    report.Error("analyze", "Mesh is invalid (no usable triangles). Nothing generated.");
                    return asset;
                }

                // 2. Repair into the render mesh (full detail, simulation space).
                report.BeginStage("repair");
                MeshData renderMesh = SoftBodyMeshRepair.Repair(source, settings, report);
                if (renderMesh.TriangleCount == 0)
                {
                    report.Error("repair", "Nothing survived repair.");
                    return asset;
                }
                float scale = report.ScaleApplied > 0f ? report.ScaleApplied : 1f;
                asset.SourceToSimulation = MathF.Abs(scale - 1f) > 1e-6f ? new Transform3(Mat3.Scale(new Vec3(scale)), Vec3.Zero) : Transform3.Identity;
                asset.RenderMesh = renderMesh;

                // 3. Classify the repaired geometry and pick the mode.
                report.BeginStage("classify");
                var repairedAnalysis = SoftBodyMeshAnalyzer.Analyze(renderMesh, settings);
                report.Classification = repairedAnalysis.Classification;
                asset.Classification = repairedAnalysis.Classification;
                SimulationMode mode = ChooseMode(settings, repairedAnalysis, report);
                report.ChosenMode = mode;
                asset.Mode = mode;
                if (mode == SimulationMode.Rigid)
                {
                    report.Info(Stage, "Rigid mode: no particles generated. The Unity layer uses a MeshCollider on the render mesh.");
                    report.EndStage();
                    return asset;
                }

                // 4. Simulation surface: simplify to the budget.
                report.BeginStage("simplify");
                MeshData simSurface = BuildSimulationSurface(renderMesh, settings, report);
                report.SimulationTriangles = simSurface.TriangleCount;

                // 5. Particles and constraints.
                report.BeginStage("generate");
                if (mode == SimulationMode.Volume)
                    VolumeGenerator.GenerateVolume(simSurface, material, settings, asset, report);
                else
                    SimulationMeshGenerator.GenerateSurface(simSurface, material, settings, asset, report);
                asset.Mode = asset.Mode == SimulationMode.Auto ? mode : asset.Mode;
                if (settings.Mode == SimulationMode.Hybrid) asset.Mode = SimulationMode.Hybrid;
                if (asset.ParticleCount == 0)
                {
                    report.Error("generate", "No particles were generated.");
                    return asset;
                }

                // 6. Collision proxy, and shape matching clusters for solids.
                report.BeginStage("collision");
                CollisionProxyGenerator.Generate(asset, settings, report);
                if (asset.Mode == SimulationMode.Volume || asset.InteriorParticleCount > 0) ShapeMatchClusterGenerator.Generate(asset, settings, report);

                // 7. Render binding.
                if (settings.BindRenderMesh)
                {
                    report.BeginStage("bind");
                    RenderMeshBinder.Bind(renderMesh, asset, settings, report);
                }
                report.EndStage();

                // 8. Final checks.
                Validate(asset, report);
                report.TotalParticles = asset.ParticleCount;
                report.SurfaceParticles = asset.SurfaceParticleCount;
                report.InteriorParticles = asset.InteriorParticleCount;
                report.DistanceConstraints = asset.DistanceConstraints.Length;
                int bendDistance = 0;
                for (int i = 0; i < asset.DistanceConstraints.Length; i++) if (asset.DistanceConstraints[i].Type == DistanceConstraintType.Bend) bendDistance++;
                report.BendingConstraints = asset.BendingConstraints.Length + bendDistance;
                report.VolumeConstraints = asset.VolumeConstraints.Length;
                report.ShapeClusters = asset.ShapeMatchClusters.Length;
                report.ParticleSpacing = asset.ParticleSpacing;
                report.Info(Stage, "Estimated Quest cost " + report.EstimatedQuestCostMs().ToString("0.00") + " ms per frame (4 substeps, 1 iteration).");
            }
            catch (Exception ex)
            {
                report.EndStage();
                report.Error(Stage, "Pipeline failed: " + ex.GetType().Name + ": " + ex.Message);
            }
            return asset;
        }

        /// <summary>Analysis only (the Analyze Mesh button).</summary>
        public static MeshAnalysisReport Analyze(MeshData source, BuildSettings settings) =>
            SoftBodyMeshAnalyzer.Analyze(source, settings ?? new BuildSettings());

        /// <summary>Validation only (the Validate button and the validator window).</summary>
        public static ValidationResult ValidateSource(MeshData source, BuildSettings settings) =>
            MeshValidator.Validate(source, settings ?? new BuildSettings());

        public static SimulationMode ChooseMode(BuildSettings settings, MeshAnalysisReport analysis, BuildReport report)
        {
            SimulationMode mode = settings.Mode;
            if (mode == SimulationMode.Auto || mode == SimulationMode.Hybrid)
            {
                mode = analysis.RecommendedMode;
                if (mode == SimulationMode.Auto) mode = SimulationMode.Surface;
                report.Info("classify", "Auto mode chose " + mode + " (" + analysis.Classification + ").");
            }
            if (mode == SimulationMode.Volume && !analysis.IsClosed && analysis.Classification != GeometryClass.NearlyClosed)
            {
                report.Warn("classify", "Volume mode requested but the mesh is open (" + analysis.BoundaryEdgeCount + " boundary edges). Falling back to Surface mode.");
                mode = SimulationMode.Surface;
            }
            return mode;
        }

        /// <summary>Simplifies the render mesh down to the simulation budget (triangles, then particles).</summary>
        public static MeshData BuildSimulationSurface(MeshData renderMesh, BuildSettings settings, BuildReport report)
        {
            MeshData sim = renderMesh;
            int target = Math.Max(4, settings.TargetSurfaceTriangles);
            if (renderMesh.TriangleCount > target)
            {
                var options = SimplifyOptions.ForTriangles(target);
                options.PreserveSubMeshBoundaries = renderMesh.SubMeshCount > 1;
                sim = MeshSimplifier.Simplify(renderMesh, options);
                report.Info("simplify", "Simplified " + renderMesh.TriangleCount + " -> " + sim.TriangleCount + " triangles for simulation.");
            }
            else
            {
                sim = renderMesh.Clone();
                report.Info("simplify", "Render mesh is already within the simulation budget (" + renderMesh.TriangleCount + " triangles).");
            }
            // Volume mode adds interior particles, so leave head room for them.
            int surfaceBudget = settings.Mode == SimulationMode.Volume ? settings.MaxParticles * 2 / 3 : settings.MaxParticles;
            if (sim.VertexCount > surfaceBudget)
            {
                var options = new SimplifyOptions { TargetTriangleCount = 0, PreserveSubMeshBoundaries = renderMesh.SubMeshCount > 1 };
                var smaller = MeshSimplifier.SimplifyToParticleBudget(sim, surfaceBudget, options);
                report.Warn("simplify", "Surface vertex count " + sim.VertexCount + " exceeded the particle budget " + surfaceBudget + "; reduced to " + smaller.VertexCount + ".");
                sim = smaller;
            }
            if (sim.TriangleSubMeshIds == null || sim.TriangleSubMeshIds.Length != sim.TriangleCount) sim.ComputeTriangleSubMeshIds();
            sim.Name = renderMesh.Name + "_sim";
            return sim;
        }

        /// <summary>Checks the generated asset for NaN, bad indices and empty constraint sets.</summary>
        public static bool Validate(SoftBodyAssetData asset, BuildReport report)
        {
            bool ok = true;
            int n = asset.ParticleCount;
            for (int i = 0; i < n; i++)
            {
                if (!asset.RestPositions[i].IsFinite) { report.Error("validate", "Particle " + i + " has a non finite rest position."); ok = false; break; }
                if (float.IsNaN(asset.InverseMass[i]) || asset.InverseMass[i] < 0f) { report.Error("validate", "Particle " + i + " has an invalid inverse mass."); ok = false; break; }
            }
            for (int i = 0; i < asset.SurfaceTriangles.Length; i++)
            {
                if (asset.SurfaceTriangles[i] < 0 || asset.SurfaceTriangles[i] >= n) { report.Error("validate", "Surface triangle index out of range."); ok = false; break; }
            }
            for (int i = 0; i < asset.DistanceConstraints.Length; i++)
            {
                var c = asset.DistanceConstraints[i];
                if (c.A < 0 || c.A >= n || c.B < 0 || c.B >= n || c.A == c.B || !(c.RestLength > 0f)) { report.Error("validate", "Distance constraint " + i + " is invalid."); ok = false; break; }
            }
            for (int i = 0; i < asset.VolumeConstraints.Length; i++)
            {
                var c = asset.VolumeConstraints[i];
                if (c.A >= n || c.B >= n || c.C >= n || c.D >= n || !(MathF.Abs(c.RestVolume) > 0f)) { report.Error("validate", "Volume constraint " + i + " is invalid."); ok = false; break; }
            }
            if (asset.DistanceConstraints.Length == 0) { report.Error("validate", "No distance constraints were generated."); ok = false; }
            if (asset.Binding != null && asset.RenderMesh != null && asset.Binding.Count > 0 && asset.Binding.Count != asset.RenderMesh.VertexCount)
            {
                report.Error("validate", "Binding count does not match the render mesh vertex count."); ok = false;
            }
            return ok;
        }
    }
}
