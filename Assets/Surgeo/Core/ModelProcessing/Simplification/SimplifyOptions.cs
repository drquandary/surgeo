using System;

namespace Surgeo.Core.Processing
{
    /// <summary>Knobs for <see cref="MeshSimplifier"/>. The defaults keep open boundaries and material borders in place.</summary>
    [Serializable]
    public sealed class SimplifyOptions
    {
        /// <summary>Stop when the alive triangle count reaches this value (0 = no triangle target).</summary>
        public int TargetTriangleCount = 4000;
        /// <summary>Stop when the alive vertex count reaches this value (0 = no vertex target). Used by the particle budget mode.</summary>
        public int TargetVertexCount = 0;
        /// <summary>Boundary and non manifold edges get a large planar penalty quadric and boundary vertices only move along the boundary.</summary>
        public bool PreserveBoundary = true;
        /// <summary>Edges between different submesh ids are treated like boundaries; vertices on them never leave the border curve.</summary>
        public bool PreserveSubMeshBoundaries = true;
        /// <summary>Collapses that would create a triangle below this quality (unless it was already worse) are rejected.</summary>
        public float MinTriangleQuality = 0.05f;
        /// <summary>Reject collapses that flip the normal of any surviving triangle.</summary>
        public bool PreventFlips = true;
        /// <summary>Weight of the boundary penalty planes relative to an average triangle plane.</summary>
        public float BoundaryWeight = 100f;
        /// <summary>Recompute smooth normals on the output (always done when the source had normals).</summary>
        public bool RecalculateNormals = true;
        /// <summary>How many times a rejected edge is re queued with a penalised cost before it is given up.</summary>
        public int MaxCollapseAttempts = 3;

        public SimplifyOptions Clone() => (SimplifyOptions)MemberwiseClone();

        public static SimplifyOptions ForTriangles(int target) => new SimplifyOptions { TargetTriangleCount = target };
    }
}
