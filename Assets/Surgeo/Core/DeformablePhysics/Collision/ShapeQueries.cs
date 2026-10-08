using System;

namespace Surgeo.Core.Deformable
{
    /// <summary>
    /// Point (with radius) against <see cref="CollisionShape"/> queries. Burst compatible: structs, floats and out
    /// parameters only. Normals point from the shape toward the particle; depth > 0 means the particle sphere of
    /// the given radius overlaps the shape. Triangles are two sided slabs of thickness Radius. A point exactly on a
    /// surface (or at a sphere centre) gets a fallback normal instead of NaN.
    /// </summary>
    public static class ShapeQueries
    {
        private const float Tiny = 1e-9f;

        /// <summary>Penetration test of a sphere (p, radius). depth = radius - signedDistance(p) when positive.</summary>
        public static bool Penetrates(in CollisionShape s, Vec3 p, float radius, out Vec3 normal, out float depth)
        {
            float signed = ClosestFeature(in s, p, out normal, out _);
            depth = radius - signed;
            return depth > 0f;
        }

        /// <summary>Signed distance from the shape surface (negative inside).</summary>
        public static float SignedDistance(in CollisionShape s, Vec3 p)
        {
            return ClosestFeature(in s, p, out _, out _);
        }

        /// <summary>Closest point on the shape surface to p and the outward normal there.</summary>
        public static Vec3 ClosestPoint(in CollisionShape s, Vec3 p, out Vec3 normal)
        {
            ClosestFeature(in s, p, out normal, out Vec3 point);
            return point;
        }

        /// <summary>Signed distance, outward normal at the closest surface point and that point, for every shape type.</summary>
        public static float ClosestFeature(in CollisionShape s, Vec3 p, out Vec3 normal, out Vec3 point)
        {
            switch (s.Type)
            {
                case CollisionShapeType.Sphere:
                    return SphereLike(s.Center, s.Radius, p, out normal, out point);
                case CollisionShapeType.Capsule:
                    {
                        Vec3 onAxis = MathUtil.ClosestPointOnSegment(p, s.Center, s.P1, out _);
                        return SphereLike(onAxis, s.Radius, p, out normal, out point);
                    }
                case CollisionShapeType.Box:
                    return BoxDistance(in s, p, out normal, out point);
                case CollisionShapeType.Plane:
                    {
                        normal = s.Axis;
                        float d = Vec3.Dot(p - s.Center, s.Axis);
                        point = p - normal * d;
                        return d;
                    }
                case CollisionShapeType.Triangle:
                    return TriangleDistance(in s, p, out normal, out point);
                case CollisionShapeType.TriangleFront:
                    return TriangleFrontDistance(in s, p, out normal, out point);
                default:
                    normal = Vec3.UnitY;
                    point = p;
                    return float.MaxValue;
            }
        }

        private static float SphereLike(Vec3 center, float radius, Vec3 p, out Vec3 normal, out Vec3 point)
        {
            Vec3 d = p - center;
            float len = d.Length;
            normal = len > Tiny ? d * (1f / len) : Vec3.UnitY;
            point = center + normal * radius;
            return len - radius;
        }

        private static float BoxDistance(in CollisionShape s, Vec3 p, out Vec3 normal, out Vec3 point)
        {
            Quat inv = s.Rotation.Conjugate;
            Vec3 local = inv.Rotate(p - s.Center);
            Vec3 he = s.HalfExtents;
            float qx = MathF.Abs(local.x) - he.x, qy = MathF.Abs(local.y) - he.y, qz = MathF.Abs(local.z) - he.z;
            if (qx <= 0f && qy <= 0f && qz <= 0f)
            {
                // Inside: leave through the nearest face.
                Vec3 nLocal;
                float signed;
                if (qx >= qy && qx >= qz) { nLocal = new Vec3(local.x >= 0f ? 1f : -1f, 0f, 0f); signed = qx; }
                else if (qy >= qz) { nLocal = new Vec3(0f, local.y >= 0f ? 1f : -1f, 0f); signed = qy; }
                else { nLocal = new Vec3(0f, 0f, local.z >= 0f ? 1f : -1f); signed = qz; }
                Vec3 pLocal = local - nLocal * signed;
                normal = s.Rotation.Rotate(nLocal);
                point = s.Rotation.Rotate(pLocal) + s.Center;
                return signed;
            }
            Vec3 clamped = Vec3.Clamp(local, -he, he);
            Vec3 d = local - clamped;
            float len = d.Length;
            Vec3 nl = len > Tiny ? d * (1f / len) : Vec3.UnitY;
            normal = s.Rotation.Rotate(nl);
            point = s.Rotation.Rotate(clamped) + s.Center;
            return len;
        }

        private static float TriangleDistance(in CollisionShape s, Vec3 p, out Vec3 normal, out Vec3 point)
        {
            Vec3 closest = MathUtil.ClosestPointOnTriangle(p, s.Center, s.P1, s.P2, out _);
            Vec3 d = p - closest;
            float len = d.Length;
            if (len > Tiny) normal = d * (1f / len);
            else
            {
                // On the triangle plane: use the face normal (either side is as good; the particle is pushed off the slab).
                normal = MathUtil.TriangleNormal(s.Center, s.P1, s.P2);
                if (normal.LengthSq < 0.5f) normal = Vec3.UnitY;
            }
            point = closest + normal * s.Radius;
            return len - s.Radius;
        }

        /// <summary>One sided triangle (see <see cref="CollisionShapeType.TriangleFront"/>): float.MaxValue behind it where it does not apply.</summary>
        private static float TriangleFrontDistance(in CollisionShape s, Vec3 p, out Vec3 normal, out Vec3 point)
        {
            Vec3 closest = MathUtil.ClosestPointOnTriangle(p, s.Center, s.P1, s.P2, out _);
            Vec3 d = p - closest;
            float h = Vec3.Dot(p - s.Center, s.Axis);
            if (h >= 0f)
            {
                float len = d.Length;
                normal = len > Tiny ? d * (1f / len) : s.Axis;
                point = closest + normal * s.Radius;
                return len - s.Radius;
            }
            Vec3 lateral = d - s.Axis * Vec3.Dot(d, s.Axis);
            normal = s.Axis;
            // Beside the face by up to 30 % of the depth still counts (behind a curved surface the faces' prisms leave
            // gaps between them; a particle in one went on in).
            if (-h > s.HalfExtents.x || lateral.LengthSq > 0.09f * h * h + 1e-14f) { point = closest; return float.MaxValue; }
            point = closest + s.Axis * s.Radius;
            return h - s.Radius;
        }
    }
}
