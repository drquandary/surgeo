using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Text;

namespace Surgeo.Core.Deformable
{
    /// <summary>
    /// Everything the automatic physicalization pipeline needs to know. Presets set sensible values;
    /// Custom lets the user override every number.
    /// </summary>
    [Serializable]
    public class BuildSettings
    {
        public SimulationMode Mode = SimulationMode.Auto;
        public ResolutionPreset Resolution = ResolutionPreset.Medium;
        public QualityPreset Quality = QualityPreset.QuestBalanced;

        // ---- repair
        /// <summary>Vertices closer than this fraction of the bounds diagonal are welded.</summary>
        public float WeldToleranceRelative = 1e-5f;
        public bool RemoveDegenerateTriangles = true;
        /// <summary>Triangles with quality below this (0..1) are treated as degenerate. 0 keeps everything with non zero area.</summary>
        public float MinTriangleQuality = 0.005f;
        public bool FixWinding = true;
        public bool RecalculateNormals = true;
        /// <summary>Drop connected components whose triangle count is below this fraction of the largest component.</summary>
        public float DropTinyComponentsFraction = 0.002f;
        /// <summary>Try to close small holes (by fan triangulation) whose boundary loop has at most this many vertices.</summary>
        public int CloseHolesUpToVertices = 12;
        /// <summary>Rescale so the largest bounds dimension equals this many metres. 0 keeps the source scale.</summary>
        public float NormalizeLargestDimensionTo = 0f;

        // ---- simulation resolution
        /// <summary>Target triangle count of the simulation surface after simplification.</summary>
        public int TargetSurfaceTriangles = 4000;
        /// <summary>Hard cap on particles (surface + interior).</summary>
        public int MaxParticles = 6000;
        /// <summary>Voxel cells along the largest axis for volume mode.</summary>
        public int VoxelResolution = 12;
        /// <summary>Triangle count of the collision proxy (0 = use the simulation surface).</summary>
        public int CollisionProxyTriangles = 1000;

        // ---- constraints
        public BendingMode Bending = BendingMode.Distance;
        /// <summary>Add shear (diagonal) constraints across lattice faces in volume mode.</summary>
        public bool LatticeShearConstraints = true;
        /// <summary>Generate tetrahedral volume constraints from the voxel lattice (volume mode).</summary>
        public bool GenerateVolumeConstraints = true;
        /// <summary>Generate a single global volume (pressure) constraint for closed surfaces in surface mode.</summary>
        public bool GlobalVolumeConstraintForClosedSurfaces = true;
        /// <summary>
        /// Volume bodies: target particles per shape matching cluster (0 disables). Overlapping clusters pull each region
        /// toward its rotated rest shape. They keep solids from folding inside out when an impact crushes them faster
        /// than a few substeps can resist (without them a rubber ball dropped 20 cm exploded at 4 substeps).
        /// Their strength comes from the material (see MaterialPresetData.ShapeMatchingStiffness).
        /// </summary>
        public int ShapeMatchingClusterSize = 64;

        // ---- classification thresholds
        /// <summary>Closed meshes thinner than this fraction of their bounds diagonal are simulated as surfaces.</summary>
        public float ThinShellThicknessRatio = 0.03f;
        /// <summary>Boundary edge fraction above which a mesh is considered open even if it has a large volume.</summary>
        public float OpenBoundaryFraction = 0.02f;

        // ---- hybrid / submesh roles (index = submesh index)
        public SubMeshRole[] SubMeshRoles;

        // ---- misc
        public bool BuildDebugData = true;
        public bool BindRenderMesh = true;
        /// <summary>Interior particle spacing relative to surface particle spacing (volume mode).</summary>
        public float InteriorSpacingMultiplier = 1.0f;

        public BuildSettings Clone()
        {
            var c = (BuildSettings)MemberwiseClone();
            c.SubMeshRoles = SubMeshRoles == null ? null : (SubMeshRole[])SubMeshRoles.Clone();
            return c;
        }

        /// <summary>Applies the resolution preset numbers (leaves Custom untouched).</summary>
        public void ApplyResolutionPreset()
        {
            switch (Resolution)
            {
                case ResolutionPreset.Low: TargetSurfaceTriangles = 1500; MaxParticles = 2500; VoxelResolution = 8; CollisionProxyTriangles = 500; break;
                case ResolutionPreset.Medium: TargetSurfaceTriangles = 4000; MaxParticles = 6000; VoxelResolution = 12; CollisionProxyTriangles = 1000; break;
                case ResolutionPreset.High: TargetSurfaceTriangles = 8000; MaxParticles = 12000; VoxelResolution = 18; CollisionProxyTriangles = 2000; break;
            }
        }

        public static BuildSettings ForQuality(QualityPreset quality)
        {
            var s = new BuildSettings { Quality = quality };
            switch (quality)
            {
                case QualityPreset.QuestLow: s.Resolution = ResolutionPreset.Low; break;
                case QualityPreset.QuestBalanced: s.Resolution = ResolutionPreset.Medium; break;
                case QualityPreset.QuestHigh: s.Resolution = ResolutionPreset.High; break;
                case QualityPreset.Desktop: s.Resolution = ResolutionPreset.Custom; s.TargetSurfaceTriangles = 16000; s.MaxParticles = 30000; s.VoxelResolution = 28; s.CollisionProxyTriangles = 4000; s.Bending = BendingMode.Dihedral; break;
            }
            s.ApplyResolutionPreset();
            return s;
        }

        public SubMeshRole RoleOf(int subMesh)
        {
            if (SubMeshRoles == null || subMesh < 0 || subMesh >= SubMeshRoles.Length) return SubMeshRole.Deformable;
            return SubMeshRoles[subMesh];
        }
    }

    [Serializable]
    public struct BuildMessage
    {
        public MessageLevel Level;
        public string Stage;
        public string Text;
        public override string ToString() => "[" + Level + "] " + Stage + ": " + Text;
    }

    /// <summary>
    /// What the pipeline did and found. Shown in the inspector and the validator window and returned by the CLI.
    /// </summary>
    [Serializable]
    public class BuildReport
    {
        public List<BuildMessage> Messages = new List<BuildMessage>();
        public bool Success = true;
        public GeometryClass Classification;
        public SimulationMode ChosenMode;

        // Source
        public int SourceVertices, SourceTriangles, SourceSubMeshes;
        public Bounds3 SourceBounds;
        // After repair
        public int WeldedVertices, RemovedDegenerateTriangles, FlippedTriangles, DroppedComponents, ClosedHoles;
        public int ComponentCount, BoundaryEdges, NonManifoldEdges, BoundaryLoops;
        public bool IsClosed, IsManifold;
        public float EstimatedThickness, SurfaceArea, EnclosedVolume;
        // Simulation
        public int SimulationTriangles, SurfaceParticles, InteriorParticles, TotalParticles;
        public int DistanceConstraints, BendingConstraints, VolumeConstraints, ShapeClusters;
        public int CollisionProxyTriangles;
        public int RenderVertices, BoundRenderVertices;
        public float ParticleSpacing;
        public float ScaleApplied = 1f;
        public double TotalMilliseconds;
        public Dictionary<string, double> StageMilliseconds = new Dictionary<string, double>();

        private readonly Stopwatch _stopwatch = new Stopwatch();
        private string _currentStage;

        public void Info(string stage, string text) => Messages.Add(new BuildMessage { Level = MessageLevel.Info, Stage = stage, Text = text });
        public void Warn(string stage, string text) => Messages.Add(new BuildMessage { Level = MessageLevel.Warning, Stage = stage, Text = text });
        public void Error(string stage, string text) { Messages.Add(new BuildMessage { Level = MessageLevel.Error, Stage = stage, Text = text }); Success = false; }

        public int WarningCount { get { int n = 0; foreach (var m in Messages) if (m.Level == MessageLevel.Warning) n++; return n; } }
        public int ErrorCount { get { int n = 0; foreach (var m in Messages) if (m.Level == MessageLevel.Error) n++; return n; } }

        public void BeginStage(string stage)
        {
            EndStage();
            _currentStage = stage;
            _stopwatch.Restart();
        }

        public void EndStage()
        {
            if (_currentStage == null) return;
            _stopwatch.Stop();
            double ms = _stopwatch.Elapsed.TotalMilliseconds;
            StageMilliseconds[_currentStage] = ms;
            TotalMilliseconds += ms;
            _currentStage = null;
        }

        /// <summary>Rough Quest cost estimate: 1.0 means about one millisecond of solver time per substep on a Quest 3 class CPU.</summary>
        public float EstimatedQuestCostMs(int substeps = 2, int iterations = 4)
        {
            // Empirical constants: ~40 ns per distance constraint iteration, ~120 ns per volume constraint, ~30 ns per particle predict/collide.
            double perIter = DistanceConstraints * 40e-6 + BendingConstraints * 60e-6 + VolumeConstraints * 120e-6;
            double perSub = TotalParticles * 30e-6 + perIter * iterations;
            return (float)(perSub * substeps);
        }

        public string Summary()
        {
            var sb = new StringBuilder();
            sb.Append("Result: ").Append(Success ? "OK" : "FAILED").Append("  class=").Append(Classification).Append("  mode=").Append(ChosenMode).Append('\n');
            sb.Append("Source: ").Append(SourceVertices).Append(" verts, ").Append(SourceTriangles).Append(" tris, ").Append(SourceSubMeshes).Append(" submeshes, bounds ").Append(SourceBounds.Size).Append('\n');
            sb.Append("Repair: welded ").Append(WeldedVertices).Append(", degenerate removed ").Append(RemovedDegenerateTriangles).Append(", flipped ").Append(FlippedTriangles).Append(", dropped components ").Append(DroppedComponents).Append(", closed holes ").Append(ClosedHoles).Append('\n');
            sb.Append("Topology: components ").Append(ComponentCount).Append(", boundary edges ").Append(BoundaryEdges).Append(", non manifold edges ").Append(NonManifoldEdges).Append(", closed=").Append(IsClosed).Append(", manifold=").Append(IsManifold).Append(", thickness ").Append(EstimatedThickness.ToString("0.####")).Append('\n');
            sb.Append("Simulation: ").Append(SimulationTriangles).Append(" tris, particles ").Append(TotalParticles).Append(" (surface ").Append(SurfaceParticles).Append(", interior ").Append(InteriorParticles).Append("), spacing ").Append(ParticleSpacing.ToString("0.####")).Append('\n');
            sb.Append("Constraints: distance ").Append(DistanceConstraints).Append(", bending ").Append(BendingConstraints).Append(", volume ").Append(VolumeConstraints).Append(", clusters ").Append(ShapeClusters).Append('\n');
            sb.Append("Collision proxy: ").Append(CollisionProxyTriangles).Append(" tris. Render binding: ").Append(BoundRenderVertices).Append('/').Append(RenderVertices).Append('\n');
            sb.Append("Estimated Quest cost: ").Append(EstimatedQuestCostMs().ToString("0.00")).Append(" ms/frame. Build time ").Append(TotalMilliseconds.ToString("0")).Append(" ms\n");
            foreach (var m in Messages) if (m.Level != MessageLevel.Info) sb.Append(m).Append('\n');
            return sb.ToString();
        }
    }
}
