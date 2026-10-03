using System;

namespace Surgeo.Core.Deformable
{
    /// <summary>Distance (stretch) constraint between two particles. Blittable, Burst friendly.</summary>
    [Serializable]
    public struct DistanceConstraintData
    {
        public int A, B;
        public float RestLength;
        /// <summary>Per constraint compliance (m/N). Filled from the material at state creation.</summary>
        public float Compliance;
        public DistanceConstraintType Type;
        /// <summary>
        /// Runtime only (not serialized): how long, in seconds, the constraint has been stretched beyond the material
        /// tear threshold without a break. Tearing needs this to reach SolverSettings.TearPersistence, so the short strain
        /// spikes of an impact do not tear tissue but a sustained pull does. Moves with the constraint on swap removal.
        /// </summary>
        public float OverStrainTime;
        /// <summary>
        /// Runtime only (not serialized): index into SoftBodyState.LayerMaterials for bodies made of several tissue
        /// layers (LayeredTissueModel). 0 for every ordinary body, which uses its single material.
        /// </summary>
        public int Layer;

        public DistanceConstraintData(int a, int b, float restLength, float compliance, DistanceConstraintType type)
        {
            A = a; B = b; RestLength = restLength; Compliance = compliance; Type = type; OverStrainTime = 0f; Layer = 0;
        }

        public bool Touches(int particle) => A == particle || B == particle;
    }

    /// <summary>
    /// Dihedral bending constraint over two triangles (A,B,C) and (B,A,D) sharing edge (A,B).
    /// RestAngle is the dihedral angle in radians at rest, in the convention of Muller et al. 2007
    /// (Position Based Dynamics, section 4.3) with p1 = A, p2 = B, p3 = C, p4 = D:
    ///   n1 = normalize(cross(B - A, C - A)), n2 = normalize(cross(B - A, D - A)), RestAngle = acos(dot(n1, n2)).
    /// Both normals use the same edge direction, so a flat sheet has RestAngle = pi and a fold gives less than pi.
    /// The solver evaluates C = acos(dot(n1, n2)) - RestAngle with exactly these normals; the generator fills
    /// RestAngle with the same formula (see SimulationMeshGenerator.DihedralRestAngle).
    /// </summary>
    [Serializable]
    public struct BendingConstraintData
    {
        public int A, B, C, D;
        public float RestAngle;
        public float Compliance;

        public BendingConstraintData(int a, int b, int c, int d, float restAngle, float compliance)
        {
            A = a; B = b; C = c; D = d; RestAngle = restAngle; Compliance = compliance;
        }

        public bool Touches(int particle) => A == particle || B == particle || C == particle || D == particle;
    }

    /// <summary>Tetrahedral volume constraint. RestVolume is signed (kept consistent by the generator).</summary>
    [Serializable]
    public struct VolumeConstraintData
    {
        public int A, B, C, D;
        public float RestVolume;
        public float Compliance;
        /// <summary>Runtime only (not serialized): index into SoftBodyState.LayerMaterials (see DistanceConstraintData.Layer).</summary>
        public int Layer;

        public VolumeConstraintData(int a, int b, int c, int d, float restVolume, float compliance)
        {
            A = a; B = b; C = c; D = d; RestVolume = restVolume; Compliance = compliance; Layer = 0;
        }

        public bool Touches(int particle) => A == particle || B == particle || C == particle || D == particle;
    }

    /// <summary>
    /// Pulls a particle toward a target point. Created at runtime by grabbing (hands, forceps) and by
    /// hybrid skinning (animation pose targets). Owner groups constraints so a release removes them all.
    /// See <see cref="AttachmentMode"/> for the plane kinds (an instrument face, a bed the tissue slides on).
    /// </summary>
    [Serializable]
    public struct AttachmentConstraintData
    {
        public int Particle;
        public Vec3 Target;
        public float Compliance;
        /// <summary>0..1 weight; multiplies the correction (used for soft, distance weighted grasps).</summary>
        public float Weight;
        public int Owner;
        /// <summary>Maximum force (N) before the attachment breaks (slips). 0 = unbreakable.</summary>
        public float BreakForce;
        /// <summary>Unit normal of the plane for <see cref="AttachmentMode.PlaneContact"/> and <see cref="AttachmentMode.PlaneHold"/>.</summary>
        public Vec3 Normal;
        /// <summary>What the attachment does (see <see cref="AttachmentMode"/>).</summary>
        public AttachmentMode Mode;

        public AttachmentConstraintData(int particle, Vec3 target, float compliance, float weight, int owner, float breakForce = 0f)
        {
            Particle = particle; Target = target; Compliance = compliance; Weight = weight; Owner = owner; BreakForce = breakForce; Normal = default; Mode = AttachmentMode.Point;
        }

        /// <summary>True for a one sided plane contact (see <see cref="AttachmentMode.PlaneContact"/>).</summary>
        public bool IsPlaneContact => Mode == AttachmentMode.PlaneContact;
    }

    /// <summary>What an <see cref="AttachmentConstraintData"/> does.</summary>
    public enum AttachmentMode : byte
    {
        /// <summary>Pulls the particle towards Target, C = |p - Target|.</summary>
        Point = 0,
        /// <summary>
        /// One sided plane contact: the particle is kept on the side of the plane through Target that Normal points to,
        /// C = dot(p - Target, Normal) &gt;= 0. It only pushes, never pulls, and acts along Normal only (no friction).
        /// The solver solves these after every other attachment, so a soft attachment on the same particle (a rest
        /// support) cannot pull it back through the plane.
        /// </summary>
        PlaneContact = 1,
        /// <summary>
        /// Holds the particle on the plane through Target with normal Normal, both ways, C = dot(p - Target, Normal);
        /// it is free to move in the plane (a tissue that slides on its bed but is carried by it).
        /// </summary>
        PlaneHold = 2
    }

    /// <summary>Shape matching cluster: a group of particles pulled toward their rigidly transformed rest shape.</summary>
    [Serializable]
    public struct ShapeMatchClusterData
    {
        /// <summary>Start into the flattened cluster index list.</summary>
        public int Start;
        public int Count;
        /// <summary>
        /// 0 disables the cluster. With MassCompliance 0 it is the fixed fraction of the way to the goal applied per
        /// substep (0..1). With MassCompliance above 0 it only switches the cluster on.
        /// </summary>
        public float Stiffness;
        /// <summary>
        /// Runtime only (not serialized): the XPBD compliance (m/N) of each member's spring to its goal times the
        /// cluster's mean particle mass (so s^2). Written by SoftBodyState.ApplyMaterialCompliance from the material's
        /// shear modulus. The fraction moved per substep is then 1 / (1 + MassCompliance / h^2). 0 means use Stiffness.
        /// </summary>
        public float MassCompliance;
    }

    /// <summary>Global (closed surface) volume constraint, a cheap "pressure" for balloon like objects.</summary>
    [Serializable]
    public struct GlobalVolumeConstraintData
    {
        public float RestVolume;
        public float Compliance;
        /// <summary>Pressure multiplier: 1 keeps rest volume, >1 inflates.</summary>
        public float Pressure;
        public bool Enabled;
    }
}
