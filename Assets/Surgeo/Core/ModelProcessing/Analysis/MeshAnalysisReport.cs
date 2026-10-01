using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text;
using Surgeo.Core.Deformable;

namespace Surgeo.Core.Processing
{
    /// <summary>
    /// What <see cref="SoftBodyMeshAnalyzer"/> found out about a mesh. Topology statistics are computed on the
    /// position welded connectivity (the state the repair stage produces), so a UV sphere with a duplicated seam
    /// still reads as closed. Degenerate and duplicate counts describe the source as given.
    /// </summary>
    [Serializable]
    public sealed class MeshAnalysisReport
    {
        // ---- source
        public int VertexCount;
        public int TriangleCount;
        public int SubMeshCount;
        public Bounds3 Bounds;
        public float BoundsDiagonal;
        /// <summary>Largest bounds dimension divided by the smallest. Infinite for perfectly flat meshes.</summary>
        public float AspectRatio;
        public bool HasNormals;
        public bool HasUVs;

        // ---- defects
        /// <summary>Vertices within the weld tolerance of an earlier vertex.</summary>
        public int DuplicateVertexCount;
        /// <summary>Vertices with a NaN or infinite coordinate.</summary>
        public int NaNVertexCount;
        /// <summary>Triangles with an index outside the vertex range or referencing a non finite vertex.</summary>
        public int OutOfRangeTriangleCount;
        /// <summary>Repeated index (after welding), zero area, or quality below settings.MinTriangleQuality.</summary>
        public int DegenerateTriangleCount;
        /// <summary>Not degenerate but quality below <see cref="ProcessingUtil.ThinTriangleQuality"/>.</summary>
        public int ThinTriangleCount;

        // ---- topology (welded connectivity, structurally valid triangles only)
        public int ValidTriangleCount;
        public int EdgeCount;
        public int BoundaryEdgeCount;
        public int ManifoldEdgeCount;
        public int NonManifoldEdgeCount;
        public int BoundaryLoopCount;
        public int ComponentCount;
        /// <summary>Components with at least settings.DropTinyComponentsFraction of the largest component's triangles.</summary>
        public int SignificantComponentCount;
        /// <summary>Triangle count per component, sorted descending.</summary>
        public int[] ComponentTriangleCounts = Array.Empty<int>();
        public bool IsClosed;
        public bool IsManifold;
        /// <summary>Manifold edges whose two triangles traverse it in the same direction.</summary>
        public int WindingInconsistentEdges;
        /// <summary>Closed mesh whose signed volume is negative (normals point inward).</summary>
        public bool WindingLooksInverted;

        // ---- geometry
        public float SurfaceArea;
        public float SignedVolume;
        /// <summary>Median inward ray distance to the opposite surface. 0 for open surfaces.</summary>
        public float EstimatedThickness;
        public float AverageEdgeLength;
        public float MinEdgeLength;
        public float MaxEdgeLength;

        // ---- verdict
        public GeometryClass Classification = GeometryClass.Unknown;
        public SimulationMode RecommendedMode = SimulationMode.Surface;
        public int EstimatedSimulationTriangles;
        public int EstimatedSurfaceParticles;
        public int EstimatedInteriorParticles;
        public int EstimatedParticles;
        public int EstimatedDistanceConstraints;
        public int EstimatedBendingConstraints;
        public int EstimatedVolumeConstraints;
        public List<string> Notes = new List<string>();
        public double AnalysisMilliseconds;

        public float BoundaryEdgeFraction => EdgeCount > 0 ? (float)BoundaryEdgeCount / EdgeCount : 0f;
        public float NonManifoldEdgeFraction => EdgeCount > 0 ? (float)NonManifoldEdgeCount / EdgeCount : 0f;
        public float ThicknessRatio => BoundsDiagonal > 0f ? EstimatedThickness / BoundsDiagonal : 0f;

        /// <summary>Same empirical formula as BuildReport.EstimatedQuestCostMs, fed with the estimated counts.</summary>
        public float EstimatedQuestCostMs(int substeps = 2, int iterations = 4)
        {
            double perIter = EstimatedDistanceConstraints * 40e-6 + EstimatedBendingConstraints * 60e-6 + EstimatedVolumeConstraints * 120e-6;
            double perSub = EstimatedParticles * 30e-6 + perIter * iterations;
            return (float)(perSub * substeps);
        }

        public string Summary()
        {
            var inv = CultureInfo.InvariantCulture;
            var sb = new StringBuilder();
            sb.Append("Classification: ").Append(Classification).Append("  recommended mode: ").Append(RecommendedMode).Append('\n');
            sb.Append("Source: ").Append(VertexCount).Append(" verts, ").Append(TriangleCount).Append(" tris, ").Append(SubMeshCount)
              .Append(" submeshes, bounds ").Append(Bounds.Size).Append(", diagonal ").Append(BoundsDiagonal.ToString("0.####", inv))
              .Append(", aspect ").Append(float.IsInfinity(AspectRatio) ? "inf" : AspectRatio.ToString("0.#", inv))
              .Append(", normals=").Append(HasNormals).Append(", uvs=").Append(HasUVs).Append('\n');
            sb.Append("Defects: duplicates ").Append(DuplicateVertexCount).Append(", NaN verts ").Append(NaNVertexCount)
              .Append(", out of range tris ").Append(OutOfRangeTriangleCount).Append(", degenerate ").Append(DegenerateTriangleCount)
              .Append(", thin ").Append(ThinTriangleCount).Append('\n');
            sb.Append("Topology: edges ").Append(EdgeCount).Append(" (boundary ").Append(BoundaryEdgeCount).Append(", manifold ").Append(ManifoldEdgeCount)
              .Append(", non manifold ").Append(NonManifoldEdgeCount).Append("), loops ").Append(BoundaryLoopCount)
              .Append(", components ").Append(ComponentCount).Append(" (significant ").Append(SignificantComponentCount).Append(")")
              .Append(", closed=").Append(IsClosed).Append(", manifold=").Append(IsManifold)
              .Append(", winding inconsistent edges ").Append(WindingInconsistentEdges).Append(", inverted=").Append(WindingLooksInverted).Append('\n');
            sb.Append("Geometry: area ").Append(SurfaceArea.ToString("0.######", inv)).Append(", signed volume ").Append(SignedVolume.ToString("0.########", inv))
              .Append(", thickness ").Append(EstimatedThickness.ToString("0.#####", inv)).Append(" (ratio ").Append(ThicknessRatio.ToString("0.####", inv)).Append(")")
              .Append(", edge length avg ").Append(AverageEdgeLength.ToString("0.#####", inv)).Append(" min ").Append(MinEdgeLength.ToString("0.#####", inv))
              .Append(" max ").Append(MaxEdgeLength.ToString("0.#####", inv)).Append('\n');
            sb.Append("Estimate: ").Append(EstimatedSimulationTriangles).Append(" sim tris, ").Append(EstimatedParticles).Append(" particles (surface ")
              .Append(EstimatedSurfaceParticles).Append(", interior ").Append(EstimatedInteriorParticles).Append("), constraints d/b/v ")
              .Append(EstimatedDistanceConstraints).Append('/').Append(EstimatedBendingConstraints).Append('/').Append(EstimatedVolumeConstraints)
              .Append(", Quest cost ").Append(EstimatedQuestCostMs().ToString("0.00", inv)).Append(" ms, analysis ").Append(AnalysisMilliseconds.ToString("0", inv)).Append(" ms\n");
            for (int i = 0; i < Notes.Count; i++) sb.Append("  - ").Append(Notes[i]).Append('\n');
            return sb.ToString();
        }

        public override string ToString() => Summary();
    }
}
