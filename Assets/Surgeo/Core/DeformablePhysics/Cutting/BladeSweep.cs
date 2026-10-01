using System;

namespace Surgeo.Core.Deformable
{
    /// <summary>
    /// The cutting edge of a blade over one step, in the soft body's simulation space: the segment Base to Tip at the
    /// previous step (Base0, Tip0) and at the current step (Base1, Tip1). The area swept by the edge is the quad
    /// (Base0, Tip0, Tip1, Base1), triangulated as (Base0, Tip0, Tip1) and (Base0, Tip1, Base1); every surface
    /// triangle it passes through gets cut. The Unity layer fills it from the scalpel transform each FixedUpdate.
    /// </summary>
    [Serializable]
    public struct BladeSweep
    {
        public Vec3 Base0, Tip0;
        public Vec3 Base1, Tip1;
        /// <summary>Unit normal of the blade plane (the flat side of the blade), used by the caller for orientation checks.</summary>
        public Vec3 Normal;
        /// <summary>Speed of the tip (m/s). Below CutSettings.MinSpeed the blade only touches.</summary>
        public float Speed;
        /// <summary>Contact force estimate (N). 0 when unknown.</summary>
        public float Force;
        public int ToolId;

        /// <summary>Sweeps whose quad area is below this (square metres, 0.1 mm by 0.1 mm) are ignored.</summary>
        public const float DegenerateArea = 1e-8f;

        public BladeSweep(Vec3 base0, Vec3 tip0, Vec3 base1, Vec3 tip1, Vec3 normal, float speed, float force = 0f, int toolId = 0)
        {
            Base0 = base0; Tip0 = tip0; Base1 = base1; Tip1 = tip1;
            Normal = normal; Speed = speed; Force = force; ToolId = toolId;
        }

        /// <summary>Sweep from the previous to the current blade segment; Speed is measured from the tip travel over dt.</summary>
        public static BladeSweep FromSegments(Vec3 base0, Vec3 tip0, Vec3 base1, Vec3 tip1, float dt, float force = 0f, int toolId = 0)
        {
            Vec3 edge = (tip1 - base1).Normalized;
            Vec3 travel = tip1 - tip0;
            Vec3 n = Vec3.Cross(edge, travel).Normalized;
            if (n.LengthSq < 0.5f) n = Vec3.AnyPerpendicular(edge);
            float speed = dt > 0f ? travel.Length / dt : 0f;
            return new BladeSweep(base0, tip0, base1, tip1, n, speed, force, toolId);
        }

        /// <summary>The swept quad as two triangles: (a, b, c) = (Base0, Tip0, Tip1) and (a, c, d) = (Base0, Tip1, Base1).</summary>
        public void Quad(out Vec3 a, out Vec3 b, out Vec3 c, out Vec3 d)
        {
            a = Base0; b = Tip0; c = Tip1; d = Base1;
        }

        public Bounds3 Bounds
        {
            get
            {
                var b = Bounds3.FromTriangle(Base0, Tip0, Tip1);
                b.Encapsulate(Base1);
                return b;
            }
        }

        /// <summary>Area of the swept quad (sum of its two triangles).</summary>
        public float Area => MathUtil.TriangleArea(Base0, Tip0, Tip1) + MathUtil.TriangleArea(Base0, Tip1, Base1);

        public bool IsDegenerate => !(Area >= DegenerateArea) || !Base0.IsFinite || !Tip0.IsFinite || !Base1.IsFinite || !Tip1.IsFinite;

        /// <summary>
        /// Unit normal of the swept quad (area weighted average of its two triangle normals). Differs from Normal when the
        /// blade moved along its own plane normal (a slicing motion) or twisted during the step.
        /// </summary>
        public Vec3 PlaneNormal
        {
            get
            {
                Vec3 n = MathUtil.TriangleNormalRaw(Base0, Tip0, Tip1) + MathUtil.TriangleNormalRaw(Base0, Tip1, Base1);
                return n.Normalized;
            }
        }

        /// <summary>Direction of travel of the blade (mid point of the edge now minus mid point before), unit or zero.</summary>
        public Vec3 TravelDirection => ((Base1 + Tip1) * 0.5f - (Base0 + Tip0) * 0.5f).Normalized;

        /// <summary>Blade edge length now.</summary>
        public float EdgeLength => Vec3.Distance(Base1, Tip1);

        /// <summary>Applies a rigid pose to every point (for example world to object space).</summary>
        public BladeSweep Transformed(Pose3 pose)
        {
            return new BladeSweep(pose.TransformPoint(Base0), pose.TransformPoint(Tip0), pose.TransformPoint(Base1), pose.TransformPoint(Tip1),
                pose.TransformDirection(Normal), Speed, Force, ToolId);
        }

        public override string ToString() => "Sweep[" + Base0 + "->" + Tip0 + " to " + Base1 + "->" + Tip1 + ", speed " + Speed.ToString("0.###") + "]";
    }
}
