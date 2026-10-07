using System;

namespace Surgeo.Core.Deformable
{
    public enum CollisionShapeType : byte
    {
        Sphere = 0,
        /// <summary>Segment (P0,P1) with Radius.</summary>
        Capsule = 1,
        /// <summary>Oriented box: Center, Rotation, HalfExtents.</summary>
        Box = 2,
        /// <summary>Infinite plane: Center = point on plane, Axis = unit normal.</summary>
        Plane = 3,
        /// <summary>Triangle (P0,P1,P2) with Radius thickness. Used for mesh colliders (per triangle) and rigid submeshes.</summary>
        Triangle = 4,
        /// <summary>
        /// One sided triangle (P0,P1,P2) of a closed surface or a lining: Axis is its front (unit), Radius the thickness in
        /// front. A point behind it, straight behind the face (its projection falls on it) and at most HalfExtents.x deep,
        /// is pushed out to the front; behind it elsewhere it is left alone (another face of the surface is nearer).
        /// </summary>
        TriangleFront = 5
    }

    /// <summary>
    /// Engine independent collider description, in the soft body's simulation space. The Unity bridge
    /// converts Unity colliders (hands, tools, scene) into these once per step. Blittable for Burst.
    /// </summary>
    [Serializable]
    public struct CollisionShape
    {
        public CollisionShapeType Type;
        /// <summary>Sphere/box centre, plane point, capsule/triangle first point.</summary>
        public Vec3 Center;
        /// <summary>Capsule second point, triangle second point.</summary>
        public Vec3 P1;
        /// <summary>Triangle third point.</summary>
        public Vec3 P2;
        /// <summary>Plane normal (unit).</summary>
        public Vec3 Axis;
        /// <summary>Box half extents.</summary>
        public Vec3 HalfExtents;
        /// <summary>Box orientation.</summary>
        public Quat Rotation;
        public float Radius;
        public float Friction;
        /// <summary>Velocity of the shape at Center (for friction relative to moving hands/tools).</summary>
        public Vec3 Velocity;
        public Vec3 AngularVelocity;
        /// <summary>Owner id (for example hand finger id or tool id). Reported in contacts.</summary>
        public int Id;
        /// <summary>Bit mask for filtering (which particle groups collide).</summary>
        public int Layer;

        public static CollisionShape Sphere(Vec3 c, float r, float friction = 0.5f, int id = 0) =>
            new CollisionShape { Type = CollisionShapeType.Sphere, Center = c, Radius = r, Friction = friction, Id = id, Rotation = Quat.Identity, Layer = ~0 };

        public static CollisionShape Capsule(Vec3 p0, Vec3 p1, float r, float friction = 0.5f, int id = 0) =>
            new CollisionShape { Type = CollisionShapeType.Capsule, Center = p0, P1 = p1, Radius = r, Friction = friction, Id = id, Rotation = Quat.Identity, Layer = ~0 };

        public static CollisionShape Box(Vec3 c, Quat rot, Vec3 halfExtents, float friction = 0.5f, int id = 0) =>
            new CollisionShape { Type = CollisionShapeType.Box, Center = c, Rotation = rot, HalfExtents = halfExtents, Friction = friction, Id = id, Layer = ~0 };

        public static CollisionShape Plane(Vec3 point, Vec3 normal, float friction = 0.5f, int id = 0) =>
            new CollisionShape { Type = CollisionShapeType.Plane, Center = point, Axis = normal.Normalized, Friction = friction, Id = id, Rotation = Quat.Identity, Layer = ~0 };

        public static CollisionShape Triangle(Vec3 a, Vec3 b, Vec3 c, float thickness, float friction = 0.5f, int id = 0) =>
            new CollisionShape { Type = CollisionShapeType.Triangle, Center = a, P1 = b, P2 = c, Radius = thickness, Friction = friction, Id = id, Rotation = Quat.Identity, Layer = ~0 };

        public static CollisionShape TriangleFront(Vec3 a, Vec3 b, Vec3 c, Vec3 front, float thickness, float backReach, float friction = 0.5f, int id = 0) =>
            new CollisionShape { Type = CollisionShapeType.TriangleFront, Center = a, P1 = b, P2 = c, Axis = front.Normalized, Radius = thickness, HalfExtents = new Vec3(backReach, 0f, 0f), Friction = friction, Id = id, Rotation = Quat.Identity, Layer = ~0 };

        /// <summary>Conservative world bounds of the shape (planes return an infinite box).</summary>
        public Bounds3 GetBounds()
        {
            switch (Type)
            {
                case CollisionShapeType.Sphere:
                    return new Bounds3(Center - new Vec3(Radius), Center + new Vec3(Radius));
                case CollisionShapeType.Capsule:
                    {
                        var b = new Bounds3(Vec3.Min(Center, P1), Vec3.Max(Center, P1));
                        b.Expand(Radius);
                        return b;
                    }
                case CollisionShapeType.Box:
                    {
                        Mat3 r = Rotation.ToMat3();
                        Vec3 ex = Vec3.Abs(r.Column(0)) * HalfExtents.x + Vec3.Abs(r.Column(1)) * HalfExtents.y + Vec3.Abs(r.Column(2)) * HalfExtents.z;
                        return new Bounds3(Center - ex, Center + ex);
                    }
                case CollisionShapeType.Triangle:
                    {
                        var b = Bounds3.FromTriangle(Center, P1, P2);
                        b.Expand(Radius);
                        return b;
                    }
                case CollisionShapeType.TriangleFront:
                    {
                        var b = Bounds3.FromTriangle(Center, P1, P2);
                        b.Expand(MathF.Max(Radius, HalfExtents.x));
                        return b;
                    }
                default:
                    return new Bounds3(Vec3.NegativeInfinity, Vec3.PositiveInfinity);
            }
        }

        /// <summary>Velocity of the shape surface at world point p (rigid motion).</summary>
        public Vec3 VelocityAt(Vec3 p) => Velocity + Vec3.Cross(AngularVelocity, p - Center);
    }

    /// <summary>One particle vs shape contact produced by the collision solver. Consumed by grasp detection, cutting and logging.</summary>
    [Serializable]
    public struct ContactRecord
    {
        public int Particle;
        public int ShapeIndex;
        public int ShapeId;
        public Vec3 Normal;
        /// <summary>Penetration depth resolved this step (metres, positive).</summary>
        public float Depth;
        public Vec3 Point;
    }
}
