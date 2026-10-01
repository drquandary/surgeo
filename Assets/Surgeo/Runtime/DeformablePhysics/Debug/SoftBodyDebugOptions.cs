using System;
using UnityEngine;

namespace Surgeo.Runtime
{
    /// <summary>
    /// Per body debug drawing toggles (SoftBodyObject.DebugOptions). Read by <see cref="SoftBodyDebugDrawer"/> (Gizmos in the editor, GL lines in
    /// builds when <see cref="DrawInPlayer"/> is on). Every toggle is off by default so shipping scenes draw nothing.
    /// </summary>
    [Serializable]
    public class SoftBodyDebugOptions
    {
        [Tooltip("Particle positions coloured by flag: surface, interior, boundary, cut generated, pinned.")]
        public bool Particles;
        [Tooltip("Distance constraints coloured by type (structural, shear, bend, lattice, surface to interior).")]
        public bool Constraints;
        [Tooltip("Tetrahedral volume cells (volume mode).")]
        public bool VolumeCells;
        [Tooltip("Collision proxy triangles.")]
        public bool CollisionProxy;
        [Tooltip("Cells of the particle spatial hash used by FindParticlesNear.")]
        public bool SpatialHash;
        [Tooltip("Cut polyline of the last cut.")]
        public bool CutIntersections;
        [Tooltip("New boundary edges (both sides) created by the last cut.")]
        public bool BoundaryEdges;
        [Tooltip("Constraints torn during the last step.")]
        public bool BrokenConstraints;
        [Tooltip("Render vertex to simulation element lines (every Nth vertex).")]
        public bool Binding;
        [Tooltip("Contact points and normals of the last step.")]
        public bool Contacts;
        [Tooltip("Attachment targets and the particles they pull.")]
        public bool Attachments;
        [Tooltip("Axis aligned world bounds of the body.")]
        public bool Bounds;

        [Header("Appearance")]
        [Range(1, 64)] public int BindingSampleEvery = 8;
        [Tooltip("Particle marker radius as a fraction of the particle spacing.")]
        [Range(0.05f, 1f)] public float ParticleMarkerScale = 0.25f;
        [Tooltip("Contact normal length in metres.")]
        public float ContactNormalLength = 0.01f;
        [Tooltip("Also draw in player builds and Game view through the GL line drawer.")]
        public bool DrawInPlayer;

        public bool AnyEnabled => Particles || Constraints || VolumeCells || CollisionProxy || SpatialHash || CutIntersections || BoundaryEdges || BrokenConstraints || Binding || Contacts || Attachments || Bounds;

        public static readonly Color SurfaceColor = new Color(0.2f, 0.8f, 1f);
        public static readonly Color InteriorColor = new Color(1f, 0.6f, 0.2f);
        public static readonly Color BoundaryColor = new Color(1f, 1f, 0.2f);
        public static readonly Color CutGeneratedColor = new Color(1f, 0.2f, 0.4f);
        public static readonly Color PinnedColor = new Color(0.6f, 0.6f, 0.6f);
        public static readonly Color StructuralColor = new Color(0.3f, 0.9f, 0.3f);
        public static readonly Color ShearColor = new Color(0.9f, 0.9f, 0.3f);
        public static readonly Color BendColor = new Color(0.4f, 0.4f, 1f);
        public static readonly Color LatticeColor = new Color(1f, 0.5f, 0.1f);
        public static readonly Color LinkColor = new Color(0.9f, 0.3f, 0.9f);
        public static readonly Color TetColor = new Color(1f, 0.7f, 0.3f, 0.5f);
        public static readonly Color ProxyColor = new Color(0.2f, 1f, 0.7f, 0.6f);
        public static readonly Color HashColor = new Color(0.5f, 0.5f, 0.5f, 0.35f);
        public static readonly Color CutColor = new Color(1f, 0.1f, 0.1f);
        public static readonly Color BoundaryEdgeColor0 = new Color(1f, 0.4f, 0.1f);
        public static readonly Color BoundaryEdgeColor1 = new Color(0.1f, 0.6f, 1f);
        public static readonly Color BrokenColor = new Color(1f, 0f, 1f);
        public static readonly Color BindingColor = new Color(0.7f, 0.7f, 1f, 0.6f);
        public static readonly Color ContactColor = new Color(1f, 0.9f, 0.1f);
        public static readonly Color AttachmentColor = new Color(0.1f, 1f, 0.1f);
        public static readonly Color BoundsColor = new Color(1f, 1f, 1f, 0.5f);
    }
}
