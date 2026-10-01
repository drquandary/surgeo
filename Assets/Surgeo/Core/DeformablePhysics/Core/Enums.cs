using System;

namespace Surgeo.Core.Deformable
{
    /// <summary>How an object is simulated. Auto lets the analyzer decide from the geometry.</summary>
    public enum SimulationMode
    {
        Auto = 0,
        /// <summary>Thin things: skin, cloth, membranes, open surfaces. Particles on the surface only.</summary>
        Surface = 1,
        /// <summary>Soft solids: organs, fruit, blobs. Surface plus generated interior particles and volume constraints.</summary>
        Volume = 2,
        /// <summary>Hard things: bone, tools. Ordinary rigid body physics, no particles.</summary>
        Rigid = 3,
        /// <summary>Several regions with different modes (per submesh).</summary>
        Hybrid = 4
    }

    public enum ResolutionPreset { Low = 0, Medium = 1, High = 2, Custom = 3 }

    public enum QualityPreset { QuestLow = 0, QuestBalanced = 1, QuestHigh = 2, Desktop = 3 }

    /// <summary>What the analyzer thinks the geometry is.</summary>
    public enum GeometryClass
    {
        Unknown = 0,
        /// <summary>Has boundary edges, no enclosed volume (cloth, skin patch, plane).</summary>
        OpenSurface = 1,
        /// <summary>Closed and thin relative to its size (a balloon, a hollow shell).</summary>
        ThinClosedShell = 2,
        /// <summary>Closed and thick: a solid object.</summary>
        ClosedSolid = 3,
        /// <summary>Mostly closed but with small holes or a few non manifold edges. Treated as solid after repair.</summary>
        NearlyClosed = 4,
        /// <summary>Several disconnected pieces.</summary>
        MultiComponent = 5,
        /// <summary>Too broken to simulate (for example zero area, all degenerate).</summary>
        Invalid = 6
    }

    /// <summary>Which bending formulation to use.</summary>
    public enum BendingMode
    {
        /// <summary>Distance constraint between the two vertices opposite a shared edge. Cheapest. Default on Quest.</summary>
        Distance = 0,
        /// <summary>Dihedral angle constraint (Muller 2007). More accurate, more expensive.</summary>
        Dihedral = 1,
        None = 2
    }

    /// <summary>Per particle flags.</summary>
    [Flags]
    public enum ParticleFlags : byte
    {
        None = 0,
        Surface = 1,
        Interior = 2,
        /// <summary>Lies on an open boundary of the surface (original or created by a cut).</summary>
        Boundary = 4,
        /// <summary>Pinned by the author (infinite mass).</summary>
        Pinned = 8,
        /// <summary>Created by a cut (duplicated or inserted).</summary>
        CutGenerated = 16
    }

    /// <summary>Category of a distance constraint. Affects compliance lookup and cut handling.</summary>
    public enum DistanceConstraintType : byte
    {
        /// <summary>Surface triangle edge.</summary>
        Structural = 0,
        /// <summary>Diagonal across a quad or lattice cell face.</summary>
        Shear = 1,
        /// <summary>Distance based bending (opposite vertices across an edge).</summary>
        Bend = 2,
        /// <summary>Interior lattice edge (volume mode).</summary>
        Lattice = 3,
        /// <summary>Link between a surface particle and an interior particle.</summary>
        SurfaceToInterior = 4
    }

    /// <summary>Per submesh (material slot) behaviour choice for hybrid models.</summary>
    public enum SubMeshRole
    {
        Deformable = 0,
        Cuttable = 1,
        Rigid = 2,
        Ignored = 3
    }

    public enum MessageLevel { Info = 0, Warning = 1, Error = 2 }
}
