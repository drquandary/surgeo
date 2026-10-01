using System;

namespace Surgeo.Core.Deformable
{
    /// <summary>
    /// Knobs for <see cref="SurfaceCutter"/>, <see cref="VolumeCutter"/> and <see cref="RenderMeshCutter"/>.
    /// A sweep cuts when Enabled, its quad is not degenerate, Speed is at least MinSpeed and the force gate passes:
    /// Force is at least MinForce (0 disables the gate) and at least CutResistance * ReferenceForce (0 disables it).
    /// </summary>
    [Serializable]
    public class CutSettings
    {
        public bool Enabled = true;
        /// <summary>Tip speed (m/s) below which the blade only touches the surface.</summary>
        public float MinSpeed = 0.05f;
        /// <summary>Contact force (N) below which no cut happens. 0 ignores the force.</summary>
        public float MinForce = 0f;
        /// <summary>Material resistance (0..1, from MaterialPresetData.CutResistance). The cut needs Force >= CutResistance * ReferenceForce. 0 ignores it.</summary>
        public float CutResistance = 0f;
        /// <summary>Force (N) that a resistance of 1 demands.</summary>
        public float ReferenceForce = 5f;
        /// <summary>Guard against sweeps that would cut more triangles than this in one step (a blade dragged through a whole organ in one frame).</summary>
        public int MaxTrianglesPerCut = 64;
        /// <summary>Crossings closer than this fraction of the edge length to an endpoint reuse that vertex instead of creating a sliver.</summary>
        public float MinEdgeSplitFraction = 0.08f;
        /// <summary>Consecutive cut points closer than MinEdgeSplitFraction * ParticleSpacing are merged into one.</summary>
        public bool MergeCloseCutPoints = true;
        /// <summary>Also cut the bound high resolution render mesh (RenderMeshCutter).</summary>
        public bool CutRenderMesh = true;
        /// <summary>
        /// True: a cut end that lies inside the surface stays a shared vertex, so the incision is closed at its ends like a real
        /// scalpel cut (ends on the rim always open). False: interior ends are split too, so the two sides are fully independent
        /// and the last fan around each end is opened along the cut direction.
        /// </summary>
        public bool KeepCutEndsShared = true;
        /// <summary>Bending formulation of the asset. Distance: new interior edges get Bend distance constraints. Dihedral: stale dihedral constraints are removed, none re created.</summary>
        public BendingMode Bending = BendingMode.Distance;

        public CutSettings Clone() => (CutSettings)MemberwiseClone();

        /// <summary>Settings for a material: resistance and bending mode from the asset's build settings.</summary>
        public static CutSettings ForMaterial(MaterialPresetData material, BuildSettings build = null)
        {
            var s = new CutSettings();
            if (material != null) s.CutResistance = material.CutResistance;
            if (build != null) s.Bending = build.Bending;
            return s;
        }

        /// <summary>Force gate: true when the sweep pushes hard enough (or no force information is required).</summary>
        public bool ForceAllows(float force)
        {
            if (MinForce > 0f && force < MinForce) return false;
            if (CutResistance > 0f && MinForce > 0f && force < CutResistance * ReferenceForce) return false;
            return true;
        }
    }
}
