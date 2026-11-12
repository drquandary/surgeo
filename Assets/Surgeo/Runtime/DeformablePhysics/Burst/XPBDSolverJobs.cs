using System;
using System.Collections.Generic;
using Surgeo.Core;
using Surgeo.Core.Deformable;
using Unity.Burst;
using Unity.Collections;
using Unity.Jobs;
using Unity.Mathematics;

namespace Surgeo.Runtime
{
    /// <summary>
    /// Burst compatible copies of the Core constraint and collision kernels.
    ///
    /// Why copies: Burst provides intrinsics for System.Math but not for System.MathF (Burst 1.8 manual, "C#/.NET
    /// System namespace support", lists System.Math only; MathF calls fail to compile). The Core kernels and Vec3.Length,
    /// Vec3.Normalized, Vec3.Min/Max/Abs all use MathF, so every kernel that touches them is duplicated here with
    /// Unity.Mathematics (math.sqrt, math.abs, math.acos, math.max) and the same operation order, which keeps the
    /// results identical to the managed backend up to the last ulp of acos. Core methods that only use Vec3 operators,
    /// Dot, Cross and LengthSq (AccumulateGlobalVolume, GlobalVolumeDeltaLambda,
    /// MathUtil.ClosestPointOnSegment, Quat.Rotate, Bounds3.Contains, CollisionShape.VelocityAt) are called directly.
    /// Static readonly fields (Vec3.Zero, Vec3.UnitY) are avoided on purpose; literals are used instead. The methods
    /// are plain static callees of the [BurstCompile] jobs below (no function pointers, no direct call attribute needed).
    /// </summary>
    public static class BurstKernels
    {
        private const float MinDenominator = ConstraintKernels.MinDenominator;
        private const float MinLength = ConstraintKernels.MinLength;
        private const float SmallEpsilon = MathUtil.SmallEpsilon;
        private const float Tiny = 1e-9f;

        // ------------------------------------------------------------------ constraints

        /// <summary>Copy of ConstraintKernels.SolveVolume (its move cap takes a root).</summary>
        public static void SolveVolume(ref Vec3 p0, ref Vec3 p1, ref Vec3 p2, ref Vec3 p3, float w0, float w1, float w2, float w3,
            float restVolume, float compliance, float invH2, ref float lambda)
        {
            float wsum = w0 + w1 + w2 + w3;
            if (wsum < MinDenominator) return;
            Vec3 e1 = p1 - p0, e2 = p2 - p0, e3 = p3 - p0;
            Vec3 g1 = Vec3.Cross(e2, e3);
            Vec3 g2 = Vec3.Cross(e3, e1);
            Vec3 g3 = Vec3.Cross(e1, e2);
            Vec3 g0 = -(g1 + g2 + g3);
            float c = Vec3.Dot(e1, g1) - 6f * restVolume;
            float gradSum = w0 * g0.LengthSq + w1 * g1.LengthSq + w2 * g2.LengthSq + w3 * g3.LengthSq;
            if (gradSum < MinDenominator) return;
            float alpha = compliance * invH2;
            float dLambda = (-c - alpha * lambda) / (gradSum + alpha);
            float moveSq = dLambda * dLambda * math.max(math.max(w0 * w0 * g0.LengthSq, w1 * w1 * g1.LengthSq), math.max(w2 * w2 * g2.LengthSq, w3 * w3 * g3.LengthSq));
            float capCubed = ConstraintKernels.MaxVolumeMove * ConstraintKernels.MaxVolumeMove * ConstraintKernels.MaxVolumeMove * 8.485281f * math.abs(restVolume);
            if (moveSq * math.sqrt(moveSq) > capCubed && capCubed > 0f)
                dLambda *= math.pow(capCubed, 1f / 3f) / math.sqrt(moveSq);
            lambda += dLambda;
            p0 += g0 * (dLambda * w0);
            p1 += g1 * (dLambda * w1);
            p2 += g2 * (dLambda * w2);
            p3 += g3 * (dLambda * w3);
        }

        /// <summary>Copy of ConstraintKernels.SolveDistance.</summary>
        public static bool SolveDistance(ref Vec3 p0, ref Vec3 p1, float w0, float w1, float rest, float compliance, float invH2, ref float lambda, out float strain)
        {
            float dx = p1.x - p0.x, dy = p1.y - p0.y, dz = p1.z - p0.z;
            float len = math.sqrt(dx * dx + dy * dy + dz * dz);
            strain = rest > MinLength ? len / rest - 1f : 0f;
            float wsum = w0 + w1;
            if (len < MinLength || wsum < MinDenominator) return false;
            float alpha = compliance * invH2;
            float c = len - rest;
            float dLambda = (-c - alpha * lambda) / (wsum + alpha);
            lambda += dLambda;
            float s = dLambda / len;
            float cx = dx * s, cy = dy * s, cz = dz * s;
            p0.x -= cx * w0; p0.y -= cy * w0; p0.z -= cz * w0;
            p1.x += cx * w1; p1.y += cy * w1; p1.z += cz * w1;
            return true;
        }

        /// <summary>Copy of ConstraintKernels.SolveBendingDihedral.</summary>
        public static void SolveBendingDihedral(ref Vec3 p1, ref Vec3 p2, ref Vec3 p3, ref Vec3 p4, float w1, float w2, float w3, float w4,
            float restAngle, float compliance, float invH2, ref float lambda)
        {
            float wsum = w1 + w2 + w3 + w4;
            if (wsum < MinDenominator) return;
            Vec3 e2 = p2 - p1, e3 = p3 - p1, e4 = p4 - p1;
            Vec3 c23 = Vec3.Cross(e2, e3);
            Vec3 c24 = Vec3.Cross(e2, e4);
            float l23 = math.sqrt(c23.LengthSq), l24 = math.sqrt(c24.LengthSq);
            if (l23 < MinLength || l24 < MinLength) return;
            float inv23 = 1f / l23, inv24 = 1f / l24;
            Vec3 n1 = c23 * inv23, n2 = c24 * inv24;
            float d = Vec3.Dot(n1, n2);
            if (d < -1f) d = -1f; else if (d > 1f) d = 1f;
            float sinTheta = math.sqrt(math.max(0f, 1f - d * d));
            if (sinTheta < 1e-4f) return;

            Vec3 q3 = (Vec3.Cross(e2, n2) + Vec3.Cross(n1, e2) * d) * inv23;
            Vec3 q4 = (Vec3.Cross(e2, n1) + Vec3.Cross(n2, e2) * d) * inv24;
            Vec3 q2 = -(Vec3.Cross(e3, n2) + Vec3.Cross(n1, e3) * d) * inv23 - (Vec3.Cross(e4, n1) + Vec3.Cross(n2, e4) * d) * inv24;
            Vec3 q1 = -q2 - q3 - q4;

            float invSin = 1f / sinTheta;
            float gradSum = (w1 * q1.LengthSq + w2 * q2.LengthSq + w3 * q3.LengthSq + w4 * q4.LengthSq) * invSin * invSin;
            if (gradSum < MinDenominator) return;
            float c = math.acos(d) - restAngle;
            float alpha = compliance * invH2;
            float dLambda = (-c - alpha * lambda) / (gradSum + alpha);
            lambda += dLambda;
            float s = dLambda * invSin;
            p1 += q1 * (s * w1);
            p2 += q2 * (s * w2);
            p3 += q3 * (s * w3);
            p4 += q4 * (s * w4);
        }

        /// <summary>Copy of ConstraintKernels.SolveAttachment.</summary>
        public static void SolveAttachment(ref Vec3 p, float w, Vec3 target, float compliance, float weight, float invH2, ref float lambda, out float force)
        {
            force = math.abs(lambda) * invH2;
            if (w < MinDenominator || weight <= 0f) return;
            float dx = p.x - target.x, dy = p.y - target.y, dz = p.z - target.z;
            float c = math.sqrt(dx * dx + dy * dy + dz * dz);
            if (!math.isfinite(c) || c < MinLength) return; // a target that is not finite is ignored
            float alpha = compliance * invH2;
            float dLambda = (-c - alpha * lambda) / (w + alpha);
            lambda += dLambda;
            float s = dLambda * w * weight / c;
            p.x += dx * s; p.y += dy * s; p.z += dz * s;
            force = math.abs(lambda) * invH2;
        }

        /// <summary>Copy of ConstraintKernels.SolvePlaneHold.</summary>
        public static void SolvePlaneHold(ref Vec3 p, float w, Vec3 target, Vec3 normal, float compliance, float weight, float invH2, ref float lambda)
        {
            if (w < MinDenominator || weight <= 0f) return;
            float c = (p.x - target.x) * normal.x + (p.y - target.y) * normal.y + (p.z - target.z) * normal.z;
            if (!math.isfinite(c)) return;
            float alpha = compliance * invH2;
            float dLambda = (-c - alpha * lambda) / (w + alpha);
            lambda += dLambda;
            float s = dLambda * w * weight;
            p.x += normal.x * s; p.y += normal.y * s; p.z += normal.z * s;
        }

        /// <summary>Copy of ConstraintKernels.SolvePlaneContact.</summary>
        public static void SolvePlaneContact(ref Vec3 p, float w, Vec3 target, Vec3 normal, float compliance, float weight, float invH2, ref float lambda)
        {
            if (w < MinDenominator || weight <= 0f) return;
            float c = (p.x - target.x) * normal.x + (p.y - target.y) * normal.y + (p.z - target.z) * normal.z;
            if (!(c < 0f)) return; // in front of the plane (or not finite): no contact
            float alpha = compliance * invH2;
            float dLambda = (-c - alpha * lambda) / (w + alpha);
            if (lambda + dLambda < 0f) dLambda = -lambda; // a contact cannot pull
            lambda += dLambda;
            float s = dLambda * w * weight;
            p.x += normal.x * s; p.y += normal.y * s; p.z += normal.z * s;
        }

        // ------------------------------------------------------------------ collision queries (copies of ShapeQueries)

        public static bool Penetrates(in CollisionShape s, Vec3 p, float radius, out Vec3 normal, out float depth)
        {
            float signed = ClosestFeature(in s, p, out normal, out _);
            depth = radius - signed;
            return depth > 0f;
        }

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
                    normal = new Vec3(0f, 1f, 0f);
                    point = p;
                    return float.MaxValue;
            }
        }

        private static float SphereLike(Vec3 center, float radius, Vec3 p, out Vec3 normal, out Vec3 point)
        {
            Vec3 d = p - center;
            float len = math.sqrt(d.LengthSq);
            normal = len > Tiny ? d * (1f / len) : new Vec3(0f, 1f, 0f);
            point = center + normal * radius;
            return len - radius;
        }

        private static float BoxDistance(in CollisionShape s, Vec3 p, out Vec3 normal, out Vec3 point)
        {
            Quat inv = s.Rotation.Conjugate;
            Vec3 local = inv.Rotate(p - s.Center);
            Vec3 he = s.HalfExtents;
            float qx = math.abs(local.x) - he.x, qy = math.abs(local.y) - he.y, qz = math.abs(local.z) - he.z;
            if (qx <= 0f && qy <= 0f && qz <= 0f)
            {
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
            Vec3 clamped = new Vec3(math.max(-he.x, math.min(he.x, local.x)), math.max(-he.y, math.min(he.y, local.y)), math.max(-he.z, math.min(he.z, local.z)));
            Vec3 d = local - clamped;
            float len = math.sqrt(d.LengthSq);
            Vec3 nl = len > Tiny ? d * (1f / len) : new Vec3(0f, 1f, 0f);
            normal = s.Rotation.Rotate(nl);
            point = s.Rotation.Rotate(clamped) + s.Center;
            return len;
        }

        private static float TriangleDistance(in CollisionShape s, Vec3 p, out Vec3 normal, out Vec3 point)
        {
            Vec3 closest = ClosestPointOnTriangle(p, s.Center, s.P1, s.P2);
            Vec3 d = p - closest;
            float len = math.sqrt(d.LengthSq);
            if (len > Tiny) normal = d * (1f / len);
            else
            {
                Vec3 n = Vec3.Cross(s.P1 - s.Center, s.P2 - s.Center);
                float nl = math.sqrt(n.LengthSq);
                normal = nl > MathUtil.Epsilon ? n * (1f / nl) : new Vec3(0f, 0f, 0f);
                if (normal.LengthSq < 0.5f) normal = new Vec3(0f, 1f, 0f);
            }
            point = closest + normal * s.Radius;
            return len - s.Radius;
        }

        private static float TriangleFrontDistance(in CollisionShape s, Vec3 p, out Vec3 normal, out Vec3 point)
        {
            Vec3 closest = ClosestPointOnTriangle(p, s.Center, s.P1, s.P2);
            Vec3 d = p - closest;
            float h = Vec3.Dot(p - s.Center, s.Axis);
            if (h >= 0f)
            {
                float len = math.sqrt(d.LengthSq);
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

        /// <summary>Copy of MathUtil.ClosestPointOnTriangle without the barycentric output (Ericson 5.1.5).</summary>
        /// <summary>Copy of Mat3.TryInverse with math.abs.</summary>
        public static bool TryInverse(Mat3 m, out Mat3 inv)
        {
            float det = m.Determinant;
            if (math.abs(det) < 1e-12f) { inv = Mat3.Identity; return false; }
            float id = 1f / det;
            inv = new Mat3(
                (m.m11 * m.m22 - m.m12 * m.m21) * id, (m.m02 * m.m21 - m.m01 * m.m22) * id, (m.m01 * m.m12 - m.m02 * m.m11) * id,
                (m.m12 * m.m20 - m.m10 * m.m22) * id, (m.m00 * m.m22 - m.m02 * m.m20) * id, (m.m02 * m.m10 - m.m00 * m.m12) * id,
                (m.m10 * m.m21 - m.m11 * m.m20) * id, (m.m01 * m.m20 - m.m00 * m.m21) * id, (m.m00 * m.m11 - m.m01 * m.m10) * id);
            return true;
        }

        /// <summary>Copy of Mat3.PolarRotation with math.abs.</summary>
        public static Mat3 PolarRotation(Mat3 a)
        {
            Mat3 r = a;
            if (math.abs(r.Determinant) < 1e-12f) return Mat3.Identity;
            for (int i = 0; i < 12; i++)
            {
                if (!TryInverse(r.Transposed, out Mat3 rit)) return Mat3.Identity;
                Mat3 next = (r + rit) * 0.5f;
                float diff = 0f;
                diff += math.abs(next.m00 - r.m00) + math.abs(next.m01 - r.m01) + math.abs(next.m02 - r.m02);
                diff += math.abs(next.m10 - r.m10) + math.abs(next.m11 - r.m11) + math.abs(next.m12 - r.m12);
                diff += math.abs(next.m20 - r.m20) + math.abs(next.m21 - r.m21) + math.abs(next.m22 - r.m22);
                r = next;
                if (diff < 1e-7f) break;
            }
            if (r.Determinant < 0f)
            {
                r.m02 = -r.m02; r.m12 = -r.m12; r.m22 = -r.m22;
            }
            return r;
        }

        /// <summary>Copy of ShapeMatching.SolveCluster over NativeArrays.</summary>
        public static bool SolveCluster(NativeArray<Vec3> positions, NativeArray<Vec3> restPositions, NativeArray<float> invMass, int particleCount,
            NativeArray<int> clusterIndices, int start, int end, float stiffness, float massAlphaTilde, int iterations)
        {
            // Reference member: every offset below is relative to it.
            int first = -1;
            for (int i = start; i < end; i++)
            {
                int p = clusterIndices[i];
                if (p < 0 || p >= particleCount || invMass[p] <= 0f) continue;
                first = p;
                break;
            }
            if (first < 0) return false;
            Vec3 pRef = positions[first], qRef = restPositions[first];

            // Centres of mass, relative to the reference member.
            Vec3 c = new Vec3(0f, 0f, 0f), c0 = new Vec3(0f, 0f, 0f);
            float mass = 0f;
            for (int i = start; i < end; i++)
            {
                int p = clusterIndices[i];
                if (p < 0 || p >= particleCount) continue;
                float w = invMass[p];
                if (w <= 0f) continue;
                float m = 1f / w;
                c += (positions[p] - pRef) * m;
                c0 += (restPositions[p] - qRef) * m;
                mass += m;
            }
            if (mass <= 0f) return false;
            float invMassSum = 1f / mass;
            c *= invMassSum;
            c0 *= invMassSum;
            if (massAlphaTilde > 0f)
            {
                float fraction = 1f / (1f + massAlphaTilde);
                stiffness = iterations > 1 ? 1f - math.pow(1f - fraction, 1f / iterations) : fraction;
            }

            // Covariance A = sum m (p - c)(q - c0)^T, accumulated as nine floats.
            float a00 = 0f, a01 = 0f, a02 = 0f, a10 = 0f, a11 = 0f, a12 = 0f, a20 = 0f, a21 = 0f, a22 = 0f;
            for (int i = start; i < end; i++)
            {
                int p = clusterIndices[i];
                if (p < 0 || p >= particleCount) continue;
                float w = invMass[p];
                if (w <= 0f) continue;
                float m = 1f / w;
                Vec3 u = (positions[p] - pRef) - c;
                Vec3 q = (restPositions[p] - qRef) - c0;
                a00 += m * u.x * q.x; a01 += m * u.x * q.y; a02 += m * u.x * q.z;
                a10 += m * u.y * q.x; a11 += m * u.y * q.y; a12 += m * u.y * q.z;
                a20 += m * u.z * q.x; a21 += m * u.z * q.y; a22 += m * u.z * q.z;
            }
            float scale = math.max(math.abs(a00), math.max(math.abs(a01), math.abs(a02)));
            scale = math.max(scale, math.max(math.abs(a10), math.max(math.abs(a11), math.abs(a12))));
            scale = math.max(scale, math.max(math.abs(a20), math.max(math.abs(a21), math.abs(a22))));
            if (scale < 1e-30f) return false;
            float inv = 1f / scale;
            var a = new Mat3(a00 * inv, a01 * inv, a02 * inv, a10 * inv, a11 * inv, a12 * inv, a20 * inv, a21 * inv, a22 * inv);
            if (math.abs(a.Determinant) < 1e-9f) return false;
            Mat3 r = PolarRotation(a);

            // Correction d = goal - p = R (q - c0) - (p - c). Its mass weighted mean is removed so the cluster adds no momentum.
            Vec3 mean = new Vec3(0f, 0f, 0f);
            for (int i = start; i < end; i++)
            {
                int p = clusterIndices[i];
                if (p < 0 || p >= particleCount) continue;
                float w = invMass[p];
                if (w <= 0f) continue;
                Vec3 d = r * ((restPositions[p] - qRef) - c0) - ((positions[p] - pRef) - c);
                mean += d * (1f / w);
            }
            mean *= invMassSum;

            for (int i = start; i < end; i++)
            {
                int p = clusterIndices[i];
                if (p < 0 || p >= particleCount) continue;
                if (invMass[p] <= 0f) continue;
                Vec3 d = r * ((restPositions[p] - qRef) - c0) - ((positions[p] - pRef) - c);
                Vec3 cur = positions[p];
                positions[p] = cur + (d - mean) * stiffness;
            }
            return true;
        }

        public static Vec3 ClosestPointOnTriangle(Vec3 p, Vec3 a, Vec3 b, Vec3 c)
        {
            Vec3 ab = b - a, ac = c - a, ap = p - a;
            float d1 = Vec3.Dot(ab, ap), d2 = Vec3.Dot(ac, ap);
            if (d1 <= 0f && d2 <= 0f) return a;

            Vec3 bp = p - b;
            float d3 = Vec3.Dot(ab, bp), d4 = Vec3.Dot(ac, bp);
            if (d3 >= 0f && d4 <= d3) return b;

            float vc = d1 * d4 - d3 * d2;
            if (vc <= 0f && d1 >= 0f && d3 <= 0f)
            {
                float denom = d1 - d3;
                float v = denom > SmallEpsilon ? d1 / denom : 0f;
                return a + ab * v;
            }

            Vec3 cp = p - c;
            float d5 = Vec3.Dot(ab, cp), d6 = Vec3.Dot(ac, cp);
            if (d6 >= 0f && d5 <= d6) return c;

            float vb = d5 * d2 - d1 * d6;
            if (vb <= 0f && d2 >= 0f && d6 <= 0f)
            {
                float denom = d2 - d6;
                float w = denom > SmallEpsilon ? d2 / denom : 0f;
                return a + ac * w;
            }

            float va = d3 * d6 - d5 * d4;
            if (va <= 0f && (d4 - d3) >= 0f && (d5 - d6) >= 0f)
            {
                float denom = (d4 - d3) + (d5 - d6);
                float w = denom > SmallEpsilon ? (d4 - d3) / denom : 0f;
                return b + (c - b) * w;
            }

            float den = va + vb + vc;
            if (math.abs(den) < SmallEpsilon) return a;
            float inv = 1f / den;
            float vv = vb * inv, ww = vc * inv;
            return a + ab * vv + ac * ww;
        }
    }

    // ---------------------------------------------------------------------- jobs

    /// <summary>
    /// Substep 1b: inverse masses for the constraint passes, with particles the previous collision pass found resting on
    /// a collider scaled by SolverSettings.ContactMassScale (same as XPBDSolverCore).
    /// </summary>
    [BurstCompile]
    public struct ContactMassJob : IJobParallelFor
    {
        [ReadOnly] public NativeArray<float> InvMass;
        [ReadOnly] public NativeArray<byte> Supported;
        public NativeArray<float> SolveInvMass;
        public float Scale;

        public void Execute(int i)
        {
            SolveInvMass[i] = Supported[i] != 0 ? InvMass[i] * Scale : InvMass[i];
        }
    }

    /// <summary>Substep 1: x_prev = x, v += g h, x += v h (pinned particles stay).</summary>
    [BurstCompile]
    public struct PredictJob : IJobParallelFor
    {
        public NativeArray<Vec3> Positions;
        public NativeArray<Vec3> PrevPositions;
        public NativeArray<Vec3> Velocities;
        [ReadOnly] public NativeArray<float> InvMass;
        public Vec3 GravityH;
        public float H;

        public void Execute(int i)
        {
            Vec3 p = Positions[i];
            PrevPositions[i] = p;
            if (InvMass[i] <= 0f) return;
            Vec3 v = Velocities[i] + GravityH;
            Velocities[i] = v;
            Positions[i] = p + v * H;
        }
    }

    /// <summary>
    /// Substep 2 to 4 in one single threaded job (Gauss Seidel needs sequential access): reset multipliers, run the
    /// iterations over distance, dihedral bending, tetrahedral volume, global volume and attachments, then break
    /// attachments over their force limit (weight set to 0, flag raised for the main thread to remove them) and, on the
    /// last substep, collect the indices of Structural and Lattice constraints whose strain exceeds the tear threshold
    /// (removed on the main thread with the same descending swap back order as the managed solver).
    /// </summary>
    [BurstCompile]
    public struct SolveConstraintsJob : IJob
    {
        public NativeArray<Vec3> Positions;
        /// <summary>True inverse masses (used by shape matching and attachments).</summary>
        [ReadOnly] public NativeArray<float> InvMass;
        /// <summary>Inverse masses for every other constraint: InvMass with supported contacts scaled (ContactMassScale).</summary>
        [ReadOnly] public NativeArray<float> SolveInvMass;
        public int ParticleCount;

        [ReadOnly] public NativeArray<DistanceConstraintData> Distance;
        public int DistanceCount;
        public NativeArray<float> LambdaDistance;
        [ReadOnly] public NativeArray<BendingConstraintData> Bending;
        public int BendingCount;
        public NativeArray<float> LambdaBending;
        [ReadOnly] public NativeArray<VolumeConstraintData> Volume;
        public int VolumeCount;
        public NativeArray<float> LambdaVolume;
        public NativeArray<AttachmentConstraintData> Attachments;
        public int AttachmentCount;
        public NativeArray<float> LambdaAttachment;
        public NativeArray<byte> BrokenFlags;

        [ReadOnly] public NativeArray<int> RawTriangles;
        public int TriangleSlotCount;
        public GlobalVolumeConstraintData GlobalVolume;
        [ReadOnly] public NativeArray<Vec3> RestPositions;
        [ReadOnly] public NativeArray<int> ClusterIndices;
        [ReadOnly] public NativeArray<ShapeMatchClusterData> Clusters;
        public int ClusterCount;
        public int ClusterIndexCount;
        public NativeArray<Vec3> GradScratch;
        public NativeArray<float> Stats;

        public float InvH2;
        public int Iterations;
        public bool Tear;
        public float TearThreshold;
        public NativeList<int> TornIndices;

        public void Execute()
        {
            for (int i = 0; i < DistanceCount; i++) LambdaDistance[i] = 0f;
            for (int i = 0; i < BendingCount; i++) LambdaBending[i] = 0f;
            for (int i = 0; i < VolumeCount; i++) LambdaVolume[i] = 0f;
            for (int i = 0; i < AttachmentCount; i++) LambdaAttachment[i] = 0f;
            float lambdaGlobal = 0f;

            for (int it = 0; it < Iterations; it++) Solve(ref lambdaGlobal);

            // Attachment breaking: |lambda| / h^2 is the force the attachment carried this substep.
            for (int i = 0; i < AttachmentCount; i++)
            {
                AttachmentConstraintData a = Attachments[i];
                if (a.BreakForce <= 0f || a.Weight <= 0f) continue;
                float force = math.abs(LambdaAttachment[i]) * InvH2;
                if (force <= a.BreakForce) continue;
                a.Weight = 0f;
                Attachments[i] = a;
                BrokenFlags[i] = 1;
            }

            if (Tear && TearThreshold > 0f)
            {
                for (int i = 0; i < DistanceCount; i++)
                {
                    DistanceConstraintData c = Distance[i];
                    if (c.Type != DistanceConstraintType.Structural && c.Type != DistanceConstraintType.Lattice) continue;
                    if (c.RestLength <= ConstraintKernels.MinLength) continue;
                    Vec3 d = Positions[c.A] - Positions[c.B];
                    float strain = math.sqrt(d.LengthSq) / c.RestLength - 1f;
                    if (strain > TearThreshold) TornIndices.Add(i);
                }
            }
        }

        private void Solve(ref float lambdaGlobal)
        {
            for (int i = 0; i < DistanceCount; i++)
            {
                DistanceConstraintData c = Distance[i];
                Vec3 pa = Positions[c.A], pb = Positions[c.B];
                float lam = LambdaDistance[i];
                if (BurstKernels.SolveDistance(ref pa, ref pb, SolveInvMass[c.A], SolveInvMass[c.B], c.RestLength, c.Compliance, InvH2, ref lam, out _))
                {
                    Positions[c.A] = pa;
                    Positions[c.B] = pb;
                    LambdaDistance[i] = lam;
                }
            }

            for (int i = 0; i < BendingCount; i++)
            {
                BendingConstraintData c = Bending[i];
                Vec3 pa = Positions[c.A], pb = Positions[c.B], pc = Positions[c.C], pd = Positions[c.D];
                float lam = LambdaBending[i];
                BurstKernels.SolveBendingDihedral(ref pa, ref pb, ref pc, ref pd, SolveInvMass[c.A], SolveInvMass[c.B], SolveInvMass[c.C], SolveInvMass[c.D], c.RestAngle, c.Compliance, InvH2, ref lam);
                Positions[c.A] = pa; Positions[c.B] = pb; Positions[c.C] = pc; Positions[c.D] = pd;
                LambdaBending[i] = lam;
            }

            for (int i = 0; i < VolumeCount; i++)
            {
                VolumeConstraintData c = Volume[i];
                Vec3 pa = Positions[c.A], pb = Positions[c.B], pc = Positions[c.C], pd = Positions[c.D];
                float lam = LambdaVolume[i];
                BurstKernels.SolveVolume(ref pa, ref pb, ref pc, ref pd, SolveInvMass[c.A], SolveInvMass[c.B], SolveInvMass[c.C], SolveInvMass[c.D], c.RestVolume, c.Compliance, InvH2, ref lam);
                Positions[c.A] = pa; Positions[c.B] = pb; Positions[c.C] = pc; Positions[c.D] = pd;
                LambdaVolume[i] = lam;
            }

            if (GlobalVolume.Enabled && GlobalVolume.RestVolume > 0f) SolveGlobalVolume(ref lambdaGlobal);

            // Same loop as ShapeMatching.SolveClusters.
            for (int k = 0; k < ClusterCount; k++)
            {
                ShapeMatchClusterData cl = Clusters[k];
                if (cl.Stiffness <= 0f || cl.Count < 2) continue;
                int end = cl.Start + cl.Count;
                if (cl.Start < 0 || end > ClusterIndexCount) continue;
                BurstKernels.SolveCluster(Positions, RestPositions, InvMass, ParticleCount, ClusterIndices, cl.Start, end, cl.Stiffness, cl.MassCompliance * InvH2, Iterations);
            }

            bool contacts = false;
            for (int i = 0; i < AttachmentCount; i++)
            {
                AttachmentConstraintData a = Attachments[i];
                if (a.Mode == AttachmentMode.PlaneContact) { contacts = true; continue; }
                Vec3 p = Positions[a.Particle];
                float lam = LambdaAttachment[i];
                if (a.Mode == AttachmentMode.PlaneHold) BurstKernels.SolvePlaneHold(ref p, InvMass[a.Particle], a.Target, a.Normal, a.Compliance, a.Weight, InvH2, ref lam);
                else BurstKernels.SolveAttachment(ref p, InvMass[a.Particle], a.Target, a.Compliance, a.Weight, InvH2, ref lam, out _);
                Positions[a.Particle] = p;
                LambdaAttachment[i] = lam;
            }
            // One sided plane contacts last (as XPBDSolverCore).
            if (contacts)
                for (int i = 0; i < AttachmentCount; i++)
                {
                    AttachmentConstraintData a = Attachments[i];
                    if (!a.IsPlaneContact) continue;
                    Vec3 p = Positions[a.Particle];
                    float lam = LambdaAttachment[i];
                    BurstKernels.SolvePlaneContact(ref p, InvMass[a.Particle], a.Target, a.Normal, a.Compliance, a.Weight, InvH2, ref lam);
                    Positions[a.Particle] = p;
                    LambdaAttachment[i] = lam;
                }
        }

        /// <summary>Same passes as ConstraintKernels.SolveGlobalVolume, built from its two element kernels.</summary>
        private void SolveGlobalVolume(ref float lambda)
        {
            int n = ParticleCount;
            var zero = new Vec3(0f, 0f, 0f);
            for (int i = 0; i < n; i++) GradScratch[i] = zero;
            float volume = 0f;
            int end = TriangleSlotCount * 3;
            for (int i = 0; i + 2 < end; i += 3)
            {
                int a = RawTriangles[i];
                if (a < 0) continue;
                int b = RawTriangles[i + 1], c = RawTriangles[i + 2];
                Vec3 ga = GradScratch[a], gb = GradScratch[b], gc = GradScratch[c];
                ConstraintKernels.AccumulateGlobalVolume(Positions[a], Positions[b], Positions[c], ref ga, ref gb, ref gc, ref volume);
                GradScratch[a] = ga; GradScratch[b] = gb; GradScratch[c] = gc;
            }
            float gradSum = 0f;
            for (int i = 0; i < n; i++) gradSum += SolveInvMass[i] * GradScratch[i].LengthSq;
            float dLambda = ConstraintKernels.GlobalVolumeDeltaLambda(volume, GlobalVolume.RestVolume, GlobalVolume.Pressure, GlobalVolume.Compliance, InvH2, gradSum, ref lambda);
            if (dLambda != 0f)
            {
                for (int i = 0; i < n; i++)
                {
                    float w = SolveInvMass[i];
                    if (w > 0f) Positions[i] += GradScratch[i] * (dLambda * w);
                }
            }
            Stats[0] = volume;
        }
    }

    /// <summary>
    /// ParallelConstraints: one colour of distance constraints (no two share a particle), in parallel. Same kernel and
    /// order of operations per constraint as SolveConstraintsJob.
    /// </summary>
    [BurstCompile]
    public struct SolveDistanceColorJob : IJobParallelFor
    {
        [NativeDisableParallelForRestriction] public NativeArray<Vec3> Positions;
        [ReadOnly] public NativeArray<float> SolveInvMass;
        [ReadOnly] public NativeArray<DistanceConstraintData> Distance;
        [NativeDisableParallelForRestriction] public NativeArray<float> LambdaDistance;
        public int Start;
        public float InvH2;

        public void Execute(int k)
        {
            int i = Start + k;
            DistanceConstraintData c = Distance[i];
            Vec3 pa = Positions[c.A], pb = Positions[c.B];
            float lam = LambdaDistance[i];
            if (BurstKernels.SolveDistance(ref pa, ref pb, SolveInvMass[c.A], SolveInvMass[c.B], c.RestLength, c.Compliance, InvH2, ref lam, out _))
            {
                Positions[c.A] = pa;
                Positions[c.B] = pb;
                LambdaDistance[i] = lam;
            }
        }
    }

    /// <summary>ParallelConstraints: one colour of tetrahedral volume constraints, in parallel.</summary>
    [BurstCompile]
    public struct SolveVolumeColorJob : IJobParallelFor
    {
        [NativeDisableParallelForRestriction] public NativeArray<Vec3> Positions;
        [ReadOnly] public NativeArray<float> SolveInvMass;
        [ReadOnly] public NativeArray<VolumeConstraintData> Volume;
        [NativeDisableParallelForRestriction] public NativeArray<float> LambdaVolume;
        public int Start;
        public float InvH2;

        public void Execute(int k)
        {
            int i = Start + k;
            VolumeConstraintData c = Volume[i];
            Vec3 pa = Positions[c.A], pb = Positions[c.B], pc = Positions[c.C], pd = Positions[c.D];
            float lam = LambdaVolume[i];
            BurstKernels.SolveVolume(ref pa, ref pb, ref pc, ref pd, SolveInvMass[c.A], SolveInvMass[c.B], SolveInvMass[c.C], SolveInvMass[c.D], c.RestVolume, c.Compliance, InvH2, ref lam);
            Positions[c.A] = pa; Positions[c.B] = pb; Positions[c.C] = pc; Positions[c.D] = pd;
            LambdaVolume[i] = lam;
        }
    }

    /// <summary>
    /// ParallelConstraints: a run of consecutive small colours of distance constraints [Start, End) in one serial job, in
    /// the stored order. Within a colour no two constraints share a particle and the colours run one after the other
    /// either way, so the result is the same as one parallel job per colour, without a job (and a wait) per colour.
    /// </summary>
    [BurstCompile]
    public struct SolveDistanceRangeJob : IJob
    {
        public NativeArray<Vec3> Positions;
        [ReadOnly] public NativeArray<float> SolveInvMass;
        [ReadOnly] public NativeArray<DistanceConstraintData> Distance;
        public NativeArray<float> LambdaDistance;
        public int Start, End;
        public float InvH2;

        public void Execute()
        {
            for (int i = Start; i < End; i++)
            {
                DistanceConstraintData c = Distance[i];
                Vec3 pa = Positions[c.A], pb = Positions[c.B];
                float lam = LambdaDistance[i];
                if (BurstKernels.SolveDistance(ref pa, ref pb, SolveInvMass[c.A], SolveInvMass[c.B], c.RestLength, c.Compliance, InvH2, ref lam, out _))
                {
                    Positions[c.A] = pa;
                    Positions[c.B] = pb;
                    LambdaDistance[i] = lam;
                }
            }
        }
    }

    /// <summary>ParallelConstraints: a run of consecutive small colours of volume constraints in one serial job.</summary>
    [BurstCompile]
    public struct SolveVolumeRangeJob : IJob
    {
        public NativeArray<Vec3> Positions;
        [ReadOnly] public NativeArray<float> SolveInvMass;
        [ReadOnly] public NativeArray<VolumeConstraintData> Volume;
        public NativeArray<float> LambdaVolume;
        public int Start, End;
        public float InvH2;

        public void Execute()
        {
            for (int i = Start; i < End; i++)
            {
                VolumeConstraintData c = Volume[i];
                Vec3 pa = Positions[c.A], pb = Positions[c.B], pc = Positions[c.C], pd = Positions[c.D];
                float lam = LambdaVolume[i];
                BurstKernels.SolveVolume(ref pa, ref pb, ref pc, ref pd, SolveInvMass[c.A], SolveInvMass[c.B], SolveInvMass[c.C], SolveInvMass[c.D], c.RestVolume, c.Compliance, InvH2, ref lam);
                Positions[c.A] = pa; Positions[c.B] = pb; Positions[c.C] = pc; Positions[c.D] = pd;
                LambdaVolume[i] = lam;
            }
        }
    }

    /// <summary>ParallelConstraints: zeroes the distance and volume multipliers at the start of a substep.</summary>
    [BurstCompile]
    public struct ClearLambdasJob : IJobParallelFor
    {
        public NativeArray<float> LambdaDistance;
        public NativeArray<float> LambdaVolume;
        public int DistanceCount, VolumeCount;

        public void Execute(int i)
        {
            if (i < DistanceCount) LambdaDistance[i] = 0f;
            if (i < VolumeCount) LambdaVolume[i] = 0f;
        }
    }

    /// <summary>
    /// Substep 5: every free particle against every shape whose expanded bounds contain it, shapes in index order (the
    /// same order as the managed solver, so the result is identical). Contacts and contact normals are recorded on the
    /// last substep only; the queue is drained and sorted by (particle, shape) on the main thread.
    /// </summary>
    [BurstCompile]
    public struct CollideJob : IJobParallelFor
    {
        public NativeArray<Vec3> Positions;
        [ReadOnly] public NativeArray<Vec3> PrevPositions;
        [ReadOnly] public NativeArray<float> InvMass;
        [ReadOnly] public NativeArray<CollisionShape> Shapes;
        [ReadOnly] public NativeArray<Bounds3> ShapeBounds;
        [ReadOnly] public NativeArray<float> ShapeMu;
        public int ShapeCount;
        public float ContactRadius;
        public float H;
        public bool Record;
        public NativeArray<Vec3> ContactNormals;
        public NativeQueue<ContactRecord>.ParallelWriter Contacts;
        /// <summary>Written for every particle: 1 when pushed out along a normal within 60 degrees of Up.</summary>
        public NativeArray<byte> Supported;
        public Vec3 Up;
        // Shape grid (NativeSoftBodyBuffers.UseGrid): the particle's cell list merged with the shapes every particle
        // tests, both ascending, so the shapes come in the same order as in the full loop.
        public bool UseGrid;
        public Vec3 GridMin;
        public float GridInvCell;
        public int GridNx, GridNy, GridNz;
        [ReadOnly] public NativeArray<int> GridStart;
        [ReadOnly] public NativeArray<int> GridItems;
        [ReadOnly] public NativeArray<int> GridAlways;
        public int GridAlwaysCount;

        public void Execute(int i)
        {
            Vec3 lastNormal = new Vec3(0f, 0f, 0f);
            byte supported = 0;
            if (InvMass[i] > 0f)
            {
                Vec3 p = Positions[i];
                Vec3 prev = PrevPositions[i];
                bool moved = false;
                if (!UseGrid)
                {
                    for (int s = 0; s < ShapeCount; s++) Touch(i, s, ref p, prev, ref moved, ref supported, ref lastNormal);
                }
                else
                {
                    int x = (int)math.floor((p.x - GridMin.x) * GridInvCell), y = (int)math.floor((p.y - GridMin.y) * GridInvCell), z = (int)math.floor((p.z - GridMin.z) * GridInvCell);
                    int c0 = 0, c1 = 0;
                    if (x >= 0 && y >= 0 && z >= 0 && x < GridNx && y < GridNy && z < GridNz)
                    {
                        int cell = (x * GridNy + y) * GridNz + z;
                        c0 = GridStart[cell]; c1 = GridStart[cell + 1];
                    }
                    int a = 0;
                    while (a < GridAlwaysCount || c0 < c1)
                    {
                        int s;
                        if (c0 >= c1 || (a < GridAlwaysCount && GridAlways[a] < GridItems[c0])) s = GridAlways[a++];
                        else s = GridItems[c0++];
                        Touch(i, s, ref p, prev, ref moved, ref supported, ref lastNormal);
                    }
                }
                if (moved) Positions[i] = p;
            }
            Supported[i] = supported;
            if (Record) ContactNormals[i] = lastNormal;
        }

        private void Touch(int i, int s, ref Vec3 p, Vec3 prev, ref bool moved, ref byte supported, ref Vec3 lastNormal)
        {
            Bounds3 b = ShapeBounds[s];
            if (!b.Contains(p)) return;
            CollisionShape shape = Shapes[s];
            if (!BurstKernels.Penetrates(in shape, p, ContactRadius, out Vec3 normal, out float depth)) return;
            if (Vec3.Dot(normal, Up) > 0.5f) supported = 1;
            p += normal * depth;
            float mu = ShapeMu[s];
            if (mu > 0f)
            {
                Vec3 disp = (p - prev) - shape.VelocityAt(p) * H;
                Vec3 tangential = disp - normal * Vec3.Dot(disp, normal);
                float tLen = math.sqrt(tangential.LengthSq);
                if (tLen > 1e-12f)
                {
                    float limit = mu * depth;
                    if (tLen <= limit) p -= tangential;
                    else p -= tangential * (limit / tLen);
                }
            }
            moved = true;
            if (Record)
            {
                lastNormal = normal;
                Contacts.Enqueue(new ContactRecord
                {
                    Particle = i,
                    ShapeIndex = s,
                    ShapeId = shape.Id,
                    Normal = normal,
                    Depth = depth,
                    Point = p - normal * ContactRadius
                });
            }
        }
    }

    /// <summary>Substep 6: v = (x - x_prev) / h, damping, speed clamp.</summary>
    [BurstCompile]
    public struct UpdateVelocitiesJob : IJobParallelFor
    {
        [ReadOnly] public NativeArray<Vec3> Positions;
        [ReadOnly] public NativeArray<Vec3> PrevPositions;
        [ReadOnly] public NativeArray<float> InvMass;
        public NativeArray<Vec3> Velocities;
        public float InvH;
        public float DampFactor;
        public float MaxV;
        public float MaxV2;

        public void Execute(int i)
        {
            if (InvMass[i] <= 0f) return;
            Vec3 v = (Positions[i] - PrevPositions[i]) * InvH;
            v *= DampFactor;
            float v2 = v.LengthSq;
            if (v2 > MaxV2 && v2 > 0f) v *= MaxV / math.sqrt(v2);
            Velocities[i] = v;
        }
    }

    /// <summary>
    /// One substep's start and constraint colours of a body in one job that a few threads run together (its length is
    /// the number of threads): Predict, ContactMass, the multipliers zeroed, then the colours in order, the phases the
    /// separate jobs ran one after the other (about 50 a substep for the gall bladder, each a hand-off between threads).
    /// Each phase is cut in chunks the threads take in turn; a thread with no chunk left waits until every chunk of the
    /// phase is done, then starts the next. A thread waits only on chunks another thread has taken and is working on, so
    /// none waits for work that never runs (a thread that starts late finds the phases done and goes through them). The
    /// work on each element is that of the separate jobs (per particle; per constraint of a colour, where no two share a
    /// particle; a serial run in its order), so the result is theirs.
    /// </summary>
    [BurstCompile]
    public unsafe struct SubstepSweepJob : IJobParallelFor
    {
        public const int KindPredict = 0, KindContactMass = 1, KindClear = 2, KindDistanceColor = 3, KindVolumeColor = 4, KindDistanceRun = 5, KindVolumeRun = 6;

        [NativeDisableParallelForRestriction] public NativeArray<Vec3> Positions;
        [NativeDisableParallelForRestriction] public NativeArray<Vec3> PrevPositions;
        [NativeDisableParallelForRestriction] public NativeArray<Vec3> Velocities;
        [ReadOnly] public NativeArray<float> InvMass;
        [ReadOnly] public NativeArray<byte> Supported;
        /// <summary>Written by the ContactMass phase and read by the colours when UseSolveInvMass (else InvMass is read).</summary>
        [NativeDisableParallelForRestriction] public NativeArray<float> SolveInvMass;
        [ReadOnly] public NativeArray<DistanceConstraintData> Distance;
        [ReadOnly] public NativeArray<VolumeConstraintData> Volume;
        [NativeDisableParallelForRestriction] public NativeArray<float> LambdaDistance;
        [NativeDisableParallelForRestriction] public NativeArray<float> LambdaVolume;
        /// <summary>Per phase: kind, first element, element count, chunk size.</summary>
        [ReadOnly] public NativeArray<int4> Phases;
        public int PhaseCount;
        /// <summary>Per phase two counters (chunks taken, chunks done), from CounterBase; zero before the job.</summary>
        [NativeDisableParallelForRestriction] public NativeArray<int> Counters;
        public int CounterBase;
        public bool UseSolveInvMass;
        public int DistanceCount, VolumeCount;
        public float Scale, H, InvH2;
        public Vec3 GravityH;

        public void Execute(int thread)
        {
            int* counters = (int*)Unity.Collections.LowLevel.Unsafe.NativeArrayUnsafeUtility.GetUnsafePtr(Counters) + CounterBase;
            for (int p = 0; p < PhaseCount; p++)
            {
                int4 ph = Phases[p];
                int chunk = math.max(1, ph.w), chunks = (ph.z + chunk - 1) / chunk;
                int* taken = counters + 2 * p, done = taken + 1;
                while (true)
                {
                    int c = System.Threading.Interlocked.Increment(ref *taken) - 1;
                    if (c >= chunks) break;
                    int from = ph.y + c * chunk, to = math.min(ph.y + ph.z, from + chunk);
                    Run(ph.x, from, to);
                    System.Threading.Interlocked.Increment(ref *done);
                }
                while (System.Threading.Interlocked.Add(ref *done, 0) < chunks) Unity.Burst.Intrinsics.Common.Pause();
            }
        }

        void Run(int kind, int from, int to)
        {
            switch (kind)
            {
                case KindPredict:
                    for (int i = from; i < to; i++)
                    {
                        Vec3 p = Positions[i];
                        PrevPositions[i] = p;
                        if (InvMass[i] <= 0f) continue;
                        Vec3 v = Velocities[i] + GravityH;
                        Velocities[i] = v;
                        Positions[i] = p + v * H;
                    }
                    break;
                case KindContactMass:
                    for (int i = from; i < to; i++) SolveInvMass[i] = Supported[i] != 0 ? InvMass[i] * Scale : InvMass[i];
                    break;
                case KindClear:
                    for (int i = from; i < to; i++)
                    {
                        if (i < DistanceCount) LambdaDistance[i] = 0f;
                        if (i < VolumeCount) LambdaVolume[i] = 0f;
                    }
                    break;
                case KindDistanceColor:
                case KindDistanceRun:
                    for (int i = from; i < to; i++)
                    {
                        DistanceConstraintData c = Distance[i];
                        Vec3 pa = Positions[c.A], pb = Positions[c.B];
                        float lam = LambdaDistance[i];
                        float wa = UseSolveInvMass ? SolveInvMass[c.A] : InvMass[c.A], wb = UseSolveInvMass ? SolveInvMass[c.B] : InvMass[c.B];
                        if (BurstKernels.SolveDistance(ref pa, ref pb, wa, wb, c.RestLength, c.Compliance, InvH2, ref lam, out _))
                        {
                            Positions[c.A] = pa;
                            Positions[c.B] = pb;
                            LambdaDistance[i] = lam;
                        }
                    }
                    break;
                case KindVolumeColor:
                case KindVolumeRun:
                    for (int i = from; i < to; i++)
                    {
                        VolumeConstraintData c = Volume[i];
                        Vec3 pa = Positions[c.A], pb = Positions[c.B], pc = Positions[c.C], pd = Positions[c.D];
                        float lam = LambdaVolume[i];
                        float wa, wb, wc, wd;
                        if (UseSolveInvMass) { wa = SolveInvMass[c.A]; wb = SolveInvMass[c.B]; wc = SolveInvMass[c.C]; wd = SolveInvMass[c.D]; }
                        else { wa = InvMass[c.A]; wb = InvMass[c.B]; wc = InvMass[c.C]; wd = InvMass[c.D]; }
                        BurstKernels.SolveVolume(ref pa, ref pb, ref pc, ref pd, wa, wb, wc, wd, c.RestVolume, c.Compliance, InvH2, ref lam);
                        Positions[c.A] = pa; Positions[c.B] = pb; Positions[c.C] = pc; Positions[c.D] = pd;
                        LambdaVolume[i] = lam;
                    }
                    break;
            }
        }
    }

    // ---------------------------------------------------------------------- driver

    /// <summary>
    /// Job based XPBD backend. One step schedules, per substep, Predict (parallel), SolveConstraints (single job),
    /// Collide (parallel, when shapes exist) and UpdateVelocities (parallel), chained on one JobHandle per body so
    /// several bodies run concurrently on the worker threads. Finish completes the chain, copies the particle arrays
    /// back into the managed state and applies the deferred list edits (broken attachments, torn constraints) in the
    /// same order the managed solver would have. Shape matching clusters and contact mass scaling run in the jobs.
    /// Self collision is managed only: a body with it steps through the managed backend (same result, no parallelism).
    /// Sleeping follows the managed solver's rules (see <see cref="SleepTracker"/>).
    /// </summary>
    /// <summary>
    /// After the substeps: no particle that moves moves more than Move (sim units) in the step, all substeps together, nor
    /// does its move differ by more than Change from its move in the step before (when that is known); a move cut back
    /// leaves the particle where the cut move takes it at the speed of that move. The step caps a lap chole script (LapSpeedLimit) once made
    /// after the step for the lap chole's tissue (run j16v, step 4: support particles 3.5 mm out and back in two steps;
    /// j17v, step 4: a target flipping drew its particle 3.4 mm off its motion under a 1 mm cap).
    /// </summary>
    [BurstCompile]
    public struct StepCapJob : IJobParallelFor
    {
        public NativeArray<Vec3> Positions;
        public NativeArray<Vec3> Velocities;
        [ReadOnly] public NativeArray<float> InvMass;
        [ReadOnly] public NativeArray<Vec3> Was;
        [ReadOnly] public NativeArray<Vec3> Last;
        [NativeDisableParallelForRestriction] public NativeArray<int> Stats;
        public bool LastKnown;
        public float Move, Change, InvDt;

        public unsafe void Execute(int i)
        {
            if (InvMass[i] <= 0f) return;
            Vec3 was = Was[i];
            Vec3 d = Positions[i] - was;
            bool cut = false;
            if (Change > 0f && LastKnown)
            {
                Vec3 had = was - Last[i];
                Vec3 dd = d - had;
                float c2 = dd.LengthSq;
                if (c2 > Change * Change)
                {
                    d = had + dd * (Change / math.sqrt(c2));
                    cut = true;
                    System.Threading.Interlocked.Increment(ref Unity.Collections.LowLevel.Unsafe.UnsafeUtility.ArrayElementAsRef<int>(Unity.Collections.LowLevel.Unsafe.NativeArrayUnsafeUtility.GetUnsafePtr(Stats), 1));
                }
            }
            float d2 = d.LengthSq;
            if (d2 > Move * Move) { d = d * (Move / math.sqrt(d2)); cut = true; }
            if (!cut) return;
            Positions[i] = was + d;
            Velocities[i] = d * InvDt;
            System.Threading.Interlocked.Increment(ref Unity.Collections.LowLevel.Unsafe.UnsafeUtility.ArrayElementAsRef<int>(Unity.Collections.LowLevel.Unsafe.NativeArrayUnsafeUtility.GetUnsafePtr(Stats), 0));
        }
    }

    public sealed class BurstSolverBackend : ISoftBodySolverBackend
    {
        public const int BatchSize = 64;

        /// <summary>
        /// A colour with fewer constraints than this is solved with its small neighbours in one serial job
        /// (SolveDistanceRangeJob, SolveVolumeRangeJob); 0: every colour its own parallel job. Solving every colour
        /// serially cost more (lap chole run p44: 6.1 to 10.2 ms a step), so only the small colours, where a job's wait
        /// is suspected to cost more than its work. "-surgeo-small-colors N" sets it.
        /// </summary>
        public static int SmallColor = ReadSmallColor();

        private static int ReadSmallColor()
        {
            string v = SurgeoCommandLine.Value("-surgeo-small-colors");
            return v != null && int.TryParse(v, System.Globalization.NumberStyles.Integer, System.Globalization.CultureInfo.InvariantCulture, out int n) ? n : 384;
        }

        private static readonly HashSet<int> s_ColorsLogged = new HashSet<int>();

        /// <summary>
        /// "-surgeo-solver-sweep": each substep's start and colours in one SubstepSweepJob (SweepThreads threads for a body
        /// of SweepMinParticles or more, else one) in place of a job per phase. "-surgeo-sweep-threads N" sets the threads;
        /// "-surgeo-sweep-verify" steps each body's first sweep both ways from the same start and logs any difference.
        /// </summary>
        public static readonly bool Sweep = SurgeoCommandLine.Has("-surgeo-solver-sweep");
        public static readonly bool SweepVerify = SurgeoCommandLine.Has("-surgeo-sweep-verify");
        public static int SweepThreads = ReadInt("-surgeo-sweep-threads", 4);
        public static int SweepMinParticles = ReadInt("-surgeo-sweep-min-particles", 2000);
        /// <summary>Rounds of FieldPairJob where both static fields moved a particle (-surgeo-lap-field-pair N; 0: the two field jobs one after the other).</summary>
        public static int FieldPairRounds = ReadInt("-surgeo-lap-field-pair", 0);
        /// <summary>"-surgeo-hold-project": before the substeps, every point hold's target is put out of the bound static fields (HoldTargetJob).</summary>
        public static readonly bool HoldProject = SurgeoCommandLine.Has("-surgeo-hold-project");
        /// <summary>A hold's target put out farther than this (m) goes over to its particle, put out (HoldTargetJob.Far).</summary>
        public static float HoldFar = ReadFloat("-surgeo-hold-far", 0.004f);
        /// <summary>A hold's target goes this far (m) past the field's limit (HoldTargetJob.Extra; the hold guard's Extra).</summary>
        public static float HoldExtra = 0.0015f;
        /// <summary>Only holds at this compliance (m/N) or stiffer have their targets put out ("-surgeo-hold-stiff"; softer ones, the rest supports, lose to the field jobs in the substep without a fight).</summary>
        public static float HoldStiff = ReadFloat("-surgeo-hold-stiff", float.MaxValue);

        private static float ReadFloat(string flag, float fallback)
        {
            string v = SurgeoCommandLine.Value(flag);
            return v != null && float.TryParse(v, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out float f) ? f : fallback;
        }
        private NativeArray<int> _holdStats;
        /// <summary>The strain and inversion limit in the last substep (none: not used); StrainScale is the body's world to sim scale.</summary>
        public SolverStrainLimit Strain;
        public float StrainScale = 1f;
        /// <summary>Owners of holds that tie particles into the anatomy on purpose; HoldTargetJob leaves them (the first 8).</summary>
        public List<int> TieOwners;
        /// <summary>This body's hold targets are put out of its static fields before the substeps (HoldTargetJob), with or without -surgeo-hold-project.</summary>
        public bool ProjectHolds;
        /// <summary>The step caps (sim units; 0: off): StepCapJob after the substeps (SoftBodyObject.StepMoveCap, StepChangeCap).</summary>
        public float CapMove, CapChange;
        private NativeArray<Vec3> _capWas, _capLast;
        private NativeArray<int> _capStats;
        private int _capCount = -1, _capVersion, _capStep = -1;
        private bool _capOn;
        /// <summary>Particle moves the step caps cut, and of them by the change, since these were last read.</summary>
        public int CapCut, CapChanged;
        /// <summary>
        /// After the substeps and before the step caps: Rounds of FieldPairJob out of both static fields, each move at most
        /// MaxStep (world m), positions only (the field last word, once a managed push after the step: SoftBodyObject.LastWordInStep).
        /// </summary>
        /// <summary>Soft against soft after the substeps, before the field last word (SoftContactWorld; none: off) and the body it is for.</summary>
        public SoftContactBinding Contact;
        public SoftBodyObject ContactBody;
        public bool LastWord;
        public int LastWordRounds = 4;
        public float LastWordMaxStep = 0.002f;
        private NativeArray<int> _lastA, _lastB;
        private bool _lastOn;
        /// <summary>Particle moves out of the organs' and the lining's fields by the last word since these were last read.</summary>
        public int LastWordMovedA, LastWordMovedB;
        private NativeArray<int> _tieOwners;
        private NativeArray<float> _strainW, _strainVolW, _strainLambda;
        private NativeArray<StrainLimitJobs.StretchEdge> _strainEdges;
        private NativeArray<int> _strainMoved, _strainLooked, _strainOut;
        private NativeArray<byte> _strainState;
        private int _strainRounds;

        private static void Grow<T>(ref NativeArray<T> a, int count) where T : struct
        {
            if (a.IsCreated && a.Length >= count) return;
            if (a.IsCreated) a.Dispose();
            a = new NativeArray<T>(Math.Max(16, count + count / 4), Allocator.Persistent, NativeArrayOptions.UninitializedMemory);
        }

        /// <summary>The strain limit's masses: grasped particles fixed in both projections, bed ones in the volume correction.</summary>
        [BurstCompile]
        private struct StrainWeightsJob : IJob
        {
            [ReadOnly] public NativeArray<float> InvMass;
            [ReadOnly] public NativeArray<AttachmentConstraintData> Attachments;
            public NativeArray<float> W, VolW;
            public int N, AttachmentCount;
            public float Grasp, Bed;

            public void Execute()
            {
                for (int i = 0; i < N; i++) { W[i] = InvMass[i]; VolW[i] = InvMass[i]; }
                for (int k = 0; k < AttachmentCount; k++)
                {
                    AttachmentConstraintData a = Attachments[k];
                    if (a.Mode != AttachmentMode.Point || a.Particle < 0 || a.Particle >= N) continue;
                    if (a.Compliance <= Grasp) { W[a.Particle] = 0f; VolW[a.Particle] = 0f; }
                    else if (a.Compliance <= Bed) VolW[a.Particle] = 0f;
                }
            }
        }
        private int _holdSteps, _holdMoved, _holdFar, _holdSqueezed;

        private static int ReadInt(string flag, int fallback)
        {
            string v = SurgeoCommandLine.Value(flag);
            return v != null && int.TryParse(v, System.Globalization.NumberStyles.Integer, System.Globalization.CultureInfo.InvariantCulture, out int n) ? n : fallback;
        }

        private NativeArray<int4> _phases;
        private NativeArray<int> _counters;
        private readonly List<int4> _phaseList = new List<int4>(128);
        private bool _verified;
        /// <summary>"-surgeo-solver-timeline": per body, how long its step's jobs took from scheduling to the last one done, and how long the main thread waited for them (logged every 300 steps).</summary>
        public static readonly bool Timeline = SurgeoCommandLine.Has("-surgeo-solver-timeline");
        /// <summary>The solver bench (LsmBench) reads LastChainMs: Begin to the last job done.</summary>
        public static bool BenchStamps;
        public double LastChainMs { get; private set; }
        private long _tBegin;
        private NativeArray<long> _stamp;
        private long _tScheduled;
        private int _tParticles, _tSteps;
        private double _tChain, _tWait, _tLate;

        /// <summary>Writes the time it runs (not Burst compiled: the stopwatch).</summary>
        private struct StampJob : IJob
        {
            public NativeArray<long> Out;
            public void Execute() { Out[0] = System.Diagnostics.Stopwatch.GetTimestamp(); }
        }

        private void TimelineAdd(long waitStart, long waitEnd)
        {
            double f = 1000.0 / System.Diagnostics.Stopwatch.Frequency;
            long done = _stamp[0];
            _tChain += (done - _tScheduled) * f;
            _tWait += (waitEnd - waitStart) * f;
            _tLate += Math.Max(0, done - waitStart) * f;
            if (++_tSteps < 300) return;
            UnityEngine.Debug.Log("[Surgeo] Solver timeline, " + _tParticles + " particles, mean of 300 steps: jobs scheduled to the last done " + (_tChain / 300).ToString("0.00") + " ms, the main thread waited " + (_tWait / 300).ToString("0.00") + " ms, the last job done after the wait began " + (_tLate / 300).ToString("0.00") + " ms.");
            _tSteps = 0; _tChain = _tWait = _tLate = 0;
        }

        public static readonly bool SolverProfile = SurgeoCommandLine.Has("-surgeo-solver-profile");
        private int _profSteps, _profCount;
        private readonly long[] _prof = new long[13];

        private readonly NativeSoftBodyBuffers _buffers = new NativeSoftBodyBuffers();
        private readonly ManagedSolverBackend _fallback = new ManagedSolverBackend();
        private readonly SleepTracker _sleep = new SleepTracker();
        private readonly List<int> _brokenOwners = new List<int>(8);
        private readonly List<DistanceConstraintData> _torn = new List<DistanceConstraintData>(16);
        private static readonly Comparison<ContactRecord> ContactOrder = CompareContacts;

        private JobHandle _handle;
        private bool _scheduled;
        /// <summary>The static anatomy as a distance field the particles are kept out of in every substep (none: not used).</summary>
        public StaticFieldBinding Field;
        /// <summary>A second field kept out of the same way (the lining's, apart from the organs': in one field the organs packed behind the lining set the sign there, p15).</summary>
        public StaticFieldBinding Field2;
        /// <summary>The body's splat contact points, kept out of both fields with the particles (none: not used).</summary>
        public SplatFieldContact SplatContact;
        private SplatFieldContact _splatUsed, _splatOn;
        private int _splatPasses;
        private bool _usedFallback;
        private bool _skipped;
        private SolverSettings _settings;
        private CollisionShape[] _shapes;
        private int _shapeCount;
        private float _lastVolume;
        private float _dt;
        private int _supportParticleVersion = int.MinValue;
        private readonly List<int> _tearScratch = new List<int>(64);
        private readonly DeformationDamping _deformationDamping = new DeformationDamping();

        public string Name => _usedFallback ? "Burst (managed step: self collision)" : "Burst";
        public bool IsSleeping => _usedFallback ? _fallback.IsSleeping : _sleep.IsSleeping;
        public IReadOnlyList<int> BrokenAttachmentOwners => _usedFallback ? _fallback.BrokenAttachmentOwners : _brokenOwners;
        public IReadOnlyList<DistanceConstraintData> TornConstraintsThisStep => _usedFallback ? _fallback.TornConstraintsThisStep : _torn;
        public float LastEnclosedVolume => _usedFallback ? _fallback.LastEnclosedVolume : _lastVolume;
        public bool UsedManagedFallbackLastStep => _usedFallback;

        public void Begin(SoftBodyState state, SolverSettings settings, float dt, CollisionShape[] shapes, int shapeCount)
        {
            if (_scheduled) { _handle.Complete(); _scheduled = false; }
            _tBegin = System.Diagnostics.Stopwatch.GetTimestamp();
            _brokenOwners.Clear();
            _torn.Clear();
            _skipped = false;
            if (state == null || settings == null) { _skipped = true; return; }
            if (settings.SelfCollision)
            {
                _usedFallback = true;
                _fallback.Begin(state, settings, dt, shapes, shapeCount);
                return;
            }
            _usedFallback = false;
            if (shapes == null) shapeCount = 0;
            else if (shapeCount > shapes.Length) shapeCount = shapes.Length;
            if (!(dt > 0f)) { _skipped = true; return; }
            _settings = settings;
            _shapes = shapes;
            _shapeCount = shapeCount;
            _dt = dt;

            if (_sleep.IsSleeping)
            {
                if (!_sleep.ShouldWake(state, settings, shapes, shapeCount))
                {
                    state.StepCount++;
                    _skipped = true;
                    return;
                }
                _sleep.Wake();
            }

            state.Contacts.Clear();
            state.TornThisStep.Clear();

            int n = state.ParticleCount;
            int substeps = Math.Max(1, settings.Substeps);
            int iterations = Math.Max(1, settings.Iterations);
            float h = dt / substeps;
            float invH = 1f / h;
            float invH2 = invH * invH;
            float damping = settings.DampingOverride >= 0f ? settings.DampingOverride : state.Material.Damping;
            float dampFactor = MathF.Max(0f, 1f - damping * h);
            float maxV = settings.MaxVelocity;
            float contactRadius = state.ParticleRadius + settings.CollisionMargin;

            using (CutProfiling.Measure(CutPhase.SolverUpload))
                _buffers.SyncFromState(state, settings, shapes, shapeCount, contactRadius);
            var b = _buffers;

            // Contact mass scaling, same rules as XPBDSolverCore.
            if (shapeCount <= 0 || state.ParticleVersion != _supportParticleVersion)
            {
                b.ClearSupport(n);
                _supportParticleVersion = state.ParticleVersion;
            }
            bool contactMass = shapeCount > 0 && settings.ContactMassScale < 1f && settings.Gravity.LengthSq > 0f;
            float contactScale = MathF.Max(1e-4f, settings.ContactMassScale);
            Vec3 up = settings.Gravity.LengthSq > 0f ? -settings.Gravity.Normalized : Vec3.Zero;

            bool field = Field != null && Field.Active;
            if (field) { Field.Stats[0] = 0; Field.Stats[1] = 0; }
            bool field2 = Field2 != null && Field2.Active;
            if (field2) { Field2.Stats[0] = 0; Field2.Stats[1] = 0; }
            if (_splatUsed != null && _splatUsed != SplatContact && _splatUsed.Retired) { _splatUsed.Dispose(); _splatUsed = null; }
            SplatFieldContact splat = SplatContact != null && (field || field2) && SplatContact.Ready(n, state.TopologyVersion) ? SplatContact : null;
            if (splat != null)
            {
                splat.EnsureBase(field ? Field : null, field2 ? Field2 : null);
                if (!splat.HasBase(field ? Field : null, field2 ? Field2 : null)) splat = null;
                else { splat.Used = true; _splatUsed = splat; }
            }
            _splatOn = splat;
            _splatPasses = splat == null || !SplatFieldContact.Apply ? 0 : (SplatFieldContact.LastOnly ? 1 : substeps) + (LastWord ? 1 : 0);
            StaticFieldBinding splatA = field ? Field : null, splatB = field2 ? Field2 : null;
            _capOn = CapMove > 0f;
            bool known = false;
            if (_capOn)
            {
                // Where each particle starts the step, and where it started the step before (its move then: the step and
                // whatever moved it between the steps); not known after a sleep, a cut or a change of particles.
                (_capWas, _capLast) = (_capLast, _capWas);
                Grow(ref _capWas, n); Grow(ref _capLast, n);
                if (!_capStats.IsCreated) _capStats = new NativeArray<int>(2, Allocator.Persistent);
                known = _capCount == n && _capVersion == state.ParticleVersion && _capStep == state.StepCount - 1 && _capLast.Length >= n;
                NativeArray<Vec3>.Copy(b.Positions, _capWas, n);
                _capCount = n; _capVersion = state.ParticleVersion; _capStep = state.StepCount;
            }
            bool sweep = Sweep && b.Colored;
            if (sweep && SweepVerify && !_verified)
            {
                _verified = true;
                VerifySweep(n, () => ScheduleSubsteps(false), () => ScheduleSubsteps(true));
            }
            JobHandle stepHandle = ScheduleSubsteps(sweep);
            if (Contact != null && ContactBody != null)
                stepHandle = SoftContactWorld.Schedule(ContactBody, Contact, b.Positions, b.Velocities, b.InvMass, n, 1f / dt, stepHandle);
            int lastN = field && field2 ? Math.Min(n, Math.Min(Field.Count, Field2.Count)) : 0;
            _lastOn = LastWord && lastN > 0;
            if (_lastOn)
            {
                if (!_lastA.IsCreated) { _lastA = new NativeArray<int>(2, Allocator.Persistent); _lastB = new NativeArray<int>(2, Allocator.Persistent); }
                stepHandle = new FieldPairJob
                {
                    Positions = b.Positions.GetSubArray(0, lastN), InvMass = b.InvMass.GetSubArray(0, lastN), Rounds = LastWordRounds, SimToWorld = Field.SimToWorld, WorldToSim = Field.WorldToSim,
                    BaseA = Field.Base, DistA = Field.Field.Dist, StatsA = _lastA, OriginA = Field.Field.Origin, DimsA = Field.Field.Dims, CellA = Field.Field.Cell, ToleranceA = Field.Tolerance, MaxStepA = LastWordMaxStep,
                    BaseB = Field2.Base, DistB = Field2.Field.Dist, StatsB = _lastB, OriginB = Field2.Field.Origin, DimsB = Field2.Field.Dims, CellB = Field2.Field.Cell, ToleranceB = Field2.Tolerance, MaxStepB = LastWordMaxStep
                }.Schedule(lastN, 256, stepHandle);
                if (splat != null && SplatFieldContact.Apply)
                    stepHandle = splat.Schedule(b.Positions, b.InvMass, n, splatA, splatB, true, false, stepHandle);
            }
            if (_capOn)
            {
                stepHandle = new StepCapJob
                {
                    Positions = b.Positions, Velocities = b.Velocities, InvMass = b.InvMass, Was = _capWas, Last = _capLast, Stats = _capStats,
                    LastKnown = known, Move = CapMove, Change = CapChange, InvDt = 1f / dt
                }.Schedule(n, BatchSize, stepHandle);
            }
            // Where the splat points end the step (what is drawn), in both modes (measure only: the control).
            if (splat != null)
                stepHandle = splat.Schedule(b.Positions, b.InvMass, n, splatA, splatB, false, true, stepHandle);

            JobHandle ScheduleSubsteps(bool useSweep)
            {
            JobHandle handle = default;
            SolverStrainLimit strain = Strain != null && Strain.Active ? Strain : null;
            if (strain != null)
            {
                _strainRounds = Math.Max(1, Math.Min(8, strain.Rounds));
                Grow(ref _strainW, n); Grow(ref _strainVolW, n); Grow(ref _strainMoved, n);
                Grow(ref _strainLambda, b.DistanceCount); Grow(ref _strainEdges, b.DistanceCount);
                Grow(ref _strainLooked, b.VolumeCount); Grow(ref _strainState, b.VolumeCount); Grow(ref _strainOut, 2 * _strainRounds);
                for (int i = 0; i < 2 * _strainRounds; i++) _strainOut[i] = 0;
            }
            if ((HoldProject || ProjectHolds) && (field || field2) && b.AttachmentCount > 0)
            {
                if (!_holdStats.IsCreated) _holdStats = new NativeArray<int>(3, Allocator.Persistent);
                if (!_tieOwners.IsCreated) _tieOwners = new NativeArray<int>(8, Allocator.Persistent);
                int ties = TieOwners != null ? Math.Min(8, TieOwners.Count) : 0;
                for (int i = 0; i < ties; i++) _tieOwners[i] = TieOwners[i];
                StaticFieldBinding fa = field ? Field : Field2, fb = field2 ? Field2 : Field;
                handle = new HoldTargetJob
                {
                    Attachments = b.Attachments, Positions = b.Positions, InvMass = b.InvMass, Stats = _holdStats, Count = n,
                    HasA = field, HasB = field2, Extra = HoldExtra, Far = HoldFar, SkipOwners = _tieOwners, SkipCount = ties, StiffCompliance = HoldStiff,
                    SimToWorld = fa.SimToWorld, WorldToSim = fa.WorldToSim,
                    BaseA = fa.Base, DistA = fa.Field.Dist, OriginA = fa.Field.Origin, DimsA = fa.Field.Dims, CellA = fa.Field.Cell, ToleranceA = fa.Tolerance,
                    BaseB = fb.Base, DistB = fb.Field.Dist, OriginB = fb.Field.Origin, DimsB = fb.Field.Dims, CellB = fb.Field.Cell, ToleranceB = fb.Tolerance
                }.Schedule(b.AttachmentCount, 64, handle);
            }
            if (splat != null && SplatFieldContact.Apply && b.AttachmentCount > 0)
                handle = splat.ScheduleHolds(b.Positions, b.InvMass, n, splatA, splatB, b.Attachments, b.AttachmentCount, TieOwners, HoldStiff, handle);
            _sweepContactMass = contactMass;
            if (useSweep) BuildSweepPhases(b, n, iterations, substeps, n >= SweepMinParticles ? Math.Max(1, SweepThreads) : 1);
            int threads = n >= SweepMinParticles ? Math.Max(1, SweepThreads) : 1;
            bool prof = SolverProfile && n >= SweepMinParticles && _profSteps++ % 30 == 0;
            long lapAt = prof ? System.Diagnostics.Stopwatch.GetTimestamp() : 0;
            void Lap(int kind)
            {
                if (!prof) return;
                handle.Complete();
                long t = System.Diagnostics.Stopwatch.GetTimestamp();
                _prof[kind] += t - lapAt;
                lapAt = t;
            }
            if (strain != null)
                handle = new StrainWeightsJob
                {
                    InvMass = b.InvMass, Attachments = b.Attachments, W = _strainW, VolW = _strainVolW, N = n, AttachmentCount = b.AttachmentCount,
                    Grasp = strain.GraspCompliance, Bed = strain.BedCompliance
                }.Schedule(handle);
            for (int s = 0; s < substeps; s++)
            {
                bool last = s == substeps - 1;
                NativeArray<float> solveInvMass = contactMass ? b.SolveInvMass : b.InvMass;
                bool colored = b.Colored;
                if (useSweep)
                {
                    handle = new SubstepSweepJob
                    {
                        Positions = b.Positions, PrevPositions = b.PrevPositions, Velocities = b.Velocities, InvMass = b.InvMass, Supported = b.Supported,
                        SolveInvMass = b.SolveInvMass, UseSolveInvMass = contactMass, Distance = b.Distance, Volume = b.Volume,
                        LambdaDistance = b.LambdaDistance, LambdaVolume = b.LambdaVolume, Phases = _phases, PhaseCount = _phaseList.Count,
                        Counters = _counters, CounterBase = s * 2 * _phaseList.Count, DistanceCount = b.DistanceCount, VolumeCount = b.VolumeCount,
                        Scale = contactScale, H = h, InvH2 = invH2, GravityH = settings.Gravity * h
                    }.Schedule(threads, 1, handle); Lap(7);
                    colored = false;
                    goto afterColors;
                }
                handle = new PredictJob
                {
                    Positions = b.Positions, PrevPositions = b.PrevPositions, Velocities = b.Velocities, InvMass = b.InvMass,
                    GravityH = settings.Gravity * h, H = h
                }.Schedule(n, BatchSize, handle); Lap(0);

                if (contactMass)
                {
                    handle = new ContactMassJob
                    {
                        InvMass = b.InvMass, Supported = b.Supported, SolveInvMass = b.SolveInvMass, Scale = contactScale
                    }.Schedule(n, BatchSize, handle); Lap(1);
                }

                if (colored)
                {
                    // Distance then volume constraints, one colour after the other, each colour in parallel; the rest
                    // (bending, global volume, clusters, attachments) in the serial job below.
                    int clear = Math.Max(b.DistanceCount, b.VolumeCount);
                    if (clear > 0)
                        handle = new ClearLambdasJob { LambdaDistance = b.LambdaDistance, LambdaVolume = b.LambdaVolume, DistanceCount = b.DistanceCount, VolumeCount = b.VolumeCount }
                            .Schedule(clear, 256, handle); Lap(2);
                    if (s == 0 && s_ColorsLogged.Count < 64 && s_ColorsLogged.Add(n * 7919 + b.DistanceCount * 31 + b.VolumeCount))
                    {
                        var colorText = new System.Text.StringBuilder();
                        int parallelColors = 0;
                        for (int c = 0; c + 1 < b.DistanceColorStart.Count; c++) { int size = b.DistanceColorStart[c + 1] - b.DistanceColorStart[c]; if (size > 0) { colorText.Append(size).Append(' '); if (c != 64 && size >= SmallColor) parallelColors++; } }
                        colorText.Append("| ");
                        for (int c = 0; c + 1 < b.VolumeColorStart.Count; c++) { int size = b.VolumeColorStart[c + 1] - b.VolumeColorStart[c]; if (size > 0) { colorText.Append(size).Append(' '); if (c != 64 && size >= SmallColor) parallelColors++; } }
                        UnityEngine.Debug.Log("[Surgeo] Solver colours, " + n + " particles, " + b.DistanceCount + " distance and " + b.VolumeCount + " volume constraints, " + substeps + " substeps x " + iterations + " iterations; sizes (distance | volume): " + colorText + "; colours in parallel " + parallelColors + " (small colours under " + SmallColor + " in serial runs).");
                    }
                    for (int it = 0; it < iterations; it++)
                    {
                        int runStart = -1, runEnd = -1;
                        for (int c = 0; c + 1 < b.DistanceColorStart.Count; c++)
                        {
                            int start = b.DistanceColorStart[c], count = b.DistanceColorStart[c + 1] - start;
                            if (count <= 0) continue;
                            // Small colours (and the overflow group 64, which may share particles and so always ran on
                            // one thread) join a serial run; a large colour first ends the run, then runs in parallel.
                            if (c == 64 || count < SmallColor)
                            {
                                if (runStart < 0) runStart = start;
                                runEnd = start + count;
                                continue;
                            }
                            if (runStart >= 0)
                            {
                                handle = new SolveDistanceRangeJob { Positions = b.Positions, SolveInvMass = solveInvMass, Distance = b.Distance, LambdaDistance = b.LambdaDistance, Start = runStart, End = runEnd, InvH2 = invH2 }.Schedule(handle); Lap(4);
                                runStart = -1;
                            }
                            handle = new SolveDistanceColorJob { Positions = b.Positions, SolveInvMass = solveInvMass, Distance = b.Distance, LambdaDistance = b.LambdaDistance, Start = start, InvH2 = invH2 }
                                .Schedule(count, BatchSize, handle); Lap(3);
                        }
                        if (runStart >= 0)
                            handle = new SolveDistanceRangeJob { Positions = b.Positions, SolveInvMass = solveInvMass, Distance = b.Distance, LambdaDistance = b.LambdaDistance, Start = runStart, End = runEnd, InvH2 = invH2 }.Schedule(handle); Lap(4);
                        runStart = -1;
                        for (int c = 0; c + 1 < b.VolumeColorStart.Count; c++)
                        {
                            int start = b.VolumeColorStart[c], count = b.VolumeColorStart[c + 1] - start;
                            if (count <= 0) continue;
                            if (c == 64 || count < SmallColor)
                            {
                                if (runStart < 0) runStart = start;
                                runEnd = start + count;
                                continue;
                            }
                            if (runStart >= 0)
                            {
                                handle = new SolveVolumeRangeJob { Positions = b.Positions, SolveInvMass = solveInvMass, Volume = b.Volume, LambdaVolume = b.LambdaVolume, Start = runStart, End = runEnd, InvH2 = invH2 }.Schedule(handle); Lap(6);
                                runStart = -1;
                            }
                            handle = new SolveVolumeColorJob { Positions = b.Positions, SolveInvMass = solveInvMass, Volume = b.Volume, LambdaVolume = b.LambdaVolume, Start = start, InvH2 = invH2 }
                                .Schedule(count, BatchSize, handle); Lap(5);
                        }
                        if (runStart >= 0)
                            handle = new SolveVolumeRangeJob { Positions = b.Positions, SolveInvMass = solveInvMass, Volume = b.Volume, LambdaVolume = b.LambdaVolume, Start = runStart, End = runEnd, InvH2 = invH2 }.Schedule(handle); Lap(6);
                    }
                }

                afterColors:
                handle = new SolveConstraintsJob
                {
                    Positions = b.Positions, InvMass = b.InvMass, SolveInvMass = solveInvMass, ParticleCount = n,
                    Distance = b.Distance, DistanceCount = b.Colored ? 0 : b.DistanceCount, LambdaDistance = b.LambdaDistance,
                    Bending = b.Bending, BendingCount = b.BendingCount, LambdaBending = b.LambdaBending,
                    Volume = b.Volume, VolumeCount = b.Colored ? 0 : b.VolumeCount, LambdaVolume = b.LambdaVolume,
                    Attachments = b.Attachments, AttachmentCount = b.AttachmentCount, LambdaAttachment = b.LambdaAttachment, BrokenFlags = b.BrokenFlags,
                    RawTriangles = b.RawTriangles, TriangleSlotCount = b.TriangleSlotCount, GlobalVolume = state.GlobalVolume,
                    RestPositions = b.RestPositions, ClusterIndices = b.ClusterIndices, Clusters = b.Clusters, ClusterCount = b.ClusterCount, ClusterIndexCount = b.ClusterIndexCount,
                    GradScratch = b.GradScratch, Stats = b.Stats,
                    InvH2 = invH2, Iterations = iterations,
                    // Tearing runs after Finish on the managed state (TearDetector), identical to the managed backend.
                    Tear = false, TearThreshold = state.Material.TearThreshold, TornIndices = b.TornIndices
                }.Schedule(handle); Lap(8);

                // The strain and inversion limit, in turns, the volume correction last, before the
                // shapes and the static fields so collision has the last word.
                if (strain != null && last)
                {
                    int rounds = _strainRounds;
                    int sp = Math.Max(1, Math.Min(64, strain.Passes) / rounds), vp = Math.Max(1, Math.Min(32, strain.VolumePasses) / rounds);
                    for (int r = 0; r < rounds; r++)
                    {
                        if (strain.MaximumStrain >= 0f && b.DistanceCount > 0)
                            handle = new StrainLimitJobs.MaximumDistancesJob
                            {
                                Pos = b.Positions, W = _strainW, Items = b.Distance, Lambda = _strainLambda, Edges = _strainEdges,
                                Count = b.DistanceCount, Strain = strain.MaximumStrain, Passes = sp
                            }.Schedule(handle);
                        if (strain.MinVolumeShare >= 0f && b.VolumeCount > 0)
                            handle = new StrainLimitJobs.UninvertJob
                            {
                                Pos = b.Positions, W = _strainVolW, Items = b.Volume, Count = b.VolumeCount, MinShare = strain.MinVolumeShare,
                                MaxMove = strain.VolumeMaxMove * StrainScale, Passes = vp, Out = _strainOut.GetSubArray(2 * r, 2),
                                Moved = _strainMoved, Looked = _strainLooked, State = _strainState, N = n
                            }.Schedule(handle);
                    }
                }

                if (shapeCount > 0)
                {
                    handle = new CollideJob
                    {
                        Positions = b.Positions, PrevPositions = b.PrevPositions, InvMass = b.InvMass,
                        Shapes = b.Shapes, ShapeBounds = b.ShapeBounds, ShapeMu = b.ShapeMu, ShapeCount = shapeCount,
                        ContactRadius = contactRadius, H = h, Record = last,
                        ContactNormals = b.ContactNormals, Contacts = b.Contacts.AsParallelWriter(),
                        Supported = b.Supported, Up = up,
                        UseGrid = b.UseGrid, GridMin = b.GridMin, GridInvCell = b.GridInvCell, GridNx = b.GridNx, GridNy = b.GridNy, GridNz = b.GridNz,
                        GridStart = b.GridStart, GridItems = b.GridItems, GridAlways = b.GridAlways, GridAlwaysCount = b.GridAlwaysCount
                    }.Schedule(n, BatchSize, handle); Lap(9);
                }

                if (field && field2 && FieldPairRounds > 0)
                {
                    handle = new FieldPairJob
                    {
                        Positions = b.Positions, InvMass = b.InvMass, Rounds = FieldPairRounds, SimToWorld = Field.SimToWorld, WorldToSim = Field.WorldToSim,
                        BaseA = Field.Base, DistA = Field.Field.Dist, StatsA = Field.Stats, OriginA = Field.Field.Origin, DimsA = Field.Field.Dims, CellA = Field.Field.Cell, ToleranceA = Field.Tolerance, MaxStepA = Field.MaxStep,
                        BaseB = Field2.Base, DistB = Field2.Field.Dist, StatsB = Field2.Stats, OriginB = Field2.Field.Origin, DimsB = Field2.Field.Dims, CellB = Field2.Field.Cell, ToleranceB = Field2.Tolerance, MaxStepB = Field2.MaxStep
                    }.Schedule(n, BatchSize, handle); Lap(10);
                }
                else
                {
                    if (field)
                    {
                        handle = new FieldConstraintJob
                        {
                            Positions = b.Positions, InvMass = b.InvMass, Base = Field.Base, Dist = Field.Field.Dist, Stats = Field.Stats,
                            Origin = Field.Field.Origin, Dims = Field.Field.Dims, Cell = Field.Field.Cell, Tolerance = Field.Tolerance, MaxStep = Field.MaxStep,
                            SimToWorld = Field.SimToWorld, WorldToSim = Field.WorldToSim
                        }.Schedule(n, BatchSize, handle); Lap(10);
                    }
                    if (field2)
                    {
                        handle = new FieldConstraintJob
                        {
                            Positions = b.Positions, InvMass = b.InvMass, Base = Field2.Base, Dist = Field2.Field.Dist, Stats = Field2.Stats,
                            Origin = Field2.Field.Origin, Dims = Field2.Field.Dims, Cell = Field2.Field.Cell, Tolerance = Field2.Tolerance, MaxStep = Field2.MaxStep,
                            SimToWorld = Field2.SimToWorld, WorldToSim = Field2.WorldToSim
                        }.Schedule(n, BatchSize, handle); Lap(11);
                    }
                }

                // The splat contact points, after the particles: the surface between them out of both fields too.
                if (splat != null && SplatFieldContact.Apply && (last || !SplatFieldContact.LastOnly))
                    handle = splat.Schedule(b.Positions, b.InvMass, n, splatA, splatB, true, false, handle);

                handle = new UpdateVelocitiesJob
                {
                    Positions = b.Positions, PrevPositions = b.PrevPositions, InvMass = b.InvMass, Velocities = b.Velocities,
                    InvH = invH, DampFactor = dampFactor, MaxV = maxV, MaxV2 = maxV * maxV
                }.Schedule(n, BatchSize, handle); Lap(12);
            }
            if (prof && ++_profCount % 20 == 0)
            {
                var text = new System.Text.StringBuilder("[Surgeo] Solver profile, " + n + " particles, " + substeps + " substeps, " + (useSweep ? "sweep" : "separate jobs") + ", each job completed in turn, ms a step (mean of 20): ");
                string[] names = { "predict", "contact mass", "clear", "distance colours", "distance runs", "volume colours", "volume runs", "sweep", "serial constraints", "collide", "field", "lining field", "velocities" };
                double total = 0;
                for (int k = 0; k < _prof.Length; k++) { double ms = _prof[k] * 1000.0 / System.Diagnostics.Stopwatch.Frequency / 20.0; total += ms; if (ms > 0) text.Append(names[k]).Append(' ').Append(ms.ToString("0.00")).Append("; "); _prof[k] = 0; }
                UnityEngine.Debug.Log(text.Append("total ").Append(total.ToString("0.00")).Append('.').ToString());
            }
            return handle;
            }
            if (Timeline || BenchStamps)
            {
                if (!_stamp.IsCreated) _stamp = new NativeArray<long>(1, Allocator.Persistent);
                stepHandle = new StampJob { Out = _stamp }.Schedule(stepHandle);
                _tScheduled = System.Diagnostics.Stopwatch.GetTimestamp();
                _tParticles = n;
            }
            _handle = stepHandle;
            _scheduled = true;
            JobHandle.ScheduleBatchedJobs();
        }

        /// <summary>
        /// The phases of one substep for SubstepSweepJob (the order the separate jobs run them in) and zeroed counters for
        /// every substep. Small colours (and group 64) join a serial run, as with the separate jobs.
        /// </summary>
        private void BuildSweepPhases(NativeSoftBodyBuffers b, int n, int iterations, int substeps, int threads)
        {
            _phaseList.Clear();
            int particleChunk = Math.Max(256, (n + threads * 4 - 1) / (threads * 4));
            _phaseList.Add(new int4(SubstepSweepJob.KindPredict, 0, n, particleChunk));
            // ContactMass only when used (UseSolveInvMass), Clear always: as the separate jobs.
            _phaseList.Add(new int4(SubstepSweepJob.KindContactMass, 0, _sweepContactMass ? n : 0, particleChunk));
            int clear = Math.Max(b.DistanceCount, b.VolumeCount);
            _phaseList.Add(new int4(SubstepSweepJob.KindClear, 0, clear, Math.Max(256, (clear + threads * 4 - 1) / (threads * 4))));
            for (int it = 0; it < iterations; it++)
            {
                AddColorPhases(b.DistanceColorStart, SubstepSweepJob.KindDistanceColor, SubstepSweepJob.KindDistanceRun, threads);
                AddColorPhases(b.VolumeColorStart, SubstepSweepJob.KindVolumeColor, SubstepSweepJob.KindVolumeRun, threads);
            }
            int phases = _phaseList.Count;
            if (!_phases.IsCreated || _phases.Length < phases)
            {
                if (_phases.IsCreated) _phases.Dispose();
                _phases = new NativeArray<int4>(phases + 32, Allocator.Persistent);
            }
            for (int i = 0; i < phases; i++) _phases[i] = _phaseList[i];
            int counters = 2 * phases * substeps;
            if (!_counters.IsCreated || _counters.Length < counters)
            {
                if (_counters.IsCreated) _counters.Dispose();
                _counters = new NativeArray<int>(counters + 256, Allocator.Persistent);
            }
            unsafe { Unity.Collections.LowLevel.Unsafe.UnsafeUtility.MemClear(Unity.Collections.LowLevel.Unsafe.NativeArrayUnsafeUtility.GetUnsafePtr(_counters), (long)counters * sizeof(int)); }
        }

        private bool _sweepContactMass;

        private void AddColorPhases(List<int> colorStart, int colorKind, int runKind, int threads)
        {
            int runStart = -1, runEnd = -1;
            for (int c = 0; c + 1 < colorStart.Count; c++)
            {
                int start = colorStart[c], count = colorStart[c + 1] - start;
                if (count <= 0) continue;
                if (c == 64 || count < SmallColor)
                {
                    if (runStart < 0) runStart = start;
                    runEnd = start + count;
                    continue;
                }
                if (runStart >= 0) { _phaseList.Add(new int4(runKind, runStart, runEnd - runStart, runEnd - runStart)); runStart = -1; }
                _phaseList.Add(new int4(colorKind, start, count, Math.Max(64, (count + threads * 2 - 1) / (threads * 2))));
            }
            if (runStart >= 0) _phaseList.Add(new int4(runKind, runStart, runEnd - runStart, runEnd - runStart));
        }

        /// <summary>
        /// The step both ways from the same start (the separate jobs, then the sweep), each completed here; logs whether
        /// the particles' places and velocities came out the same, bit for bit. The sweep's result stays.
        /// </summary>
        private void VerifySweep(int n, Func<JobHandle> separate, Func<JobHandle> sweep)
        {
            var b = _buffers;
            int na = b.AttachmentCount;
            var pos = new NativeArray<Vec3>(n, Allocator.Temp); var prev = new NativeArray<Vec3>(n, Allocator.Temp); var vel = new NativeArray<Vec3>(n, Allocator.Temp);
            var sup = new NativeArray<byte>(n, Allocator.Temp);
            var att = new NativeArray<AttachmentConstraintData>(Math.Max(1, na), Allocator.Temp); var brk = new NativeArray<byte>(Math.Max(1, na), Allocator.Temp);
            NativeArray<Vec3>.Copy(b.Positions, pos, n); NativeArray<Vec3>.Copy(b.PrevPositions, prev, n); NativeArray<Vec3>.Copy(b.Velocities, vel, n);
            NativeArray<byte>.Copy(b.Supported, sup, n);
            if (na > 0) { NativeArray<AttachmentConstraintData>.Copy(b.Attachments, att, na); NativeArray<byte>.Copy(b.BrokenFlags, brk, na); }
            separate().Complete();
            var pos1 = new NativeArray<Vec3>(n, Allocator.Temp); var vel1 = new NativeArray<Vec3>(n, Allocator.Temp);
            NativeArray<Vec3>.Copy(b.Positions, pos1, n); NativeArray<Vec3>.Copy(b.Velocities, vel1, n);
            int contacts1 = b.Contacts.Count;
            b.Contacts.Clear();
            NativeArray<Vec3>.Copy(pos, b.Positions, n); NativeArray<Vec3>.Copy(prev, b.PrevPositions, n); NativeArray<Vec3>.Copy(vel, b.Velocities, n);
            NativeArray<byte>.Copy(sup, b.Supported, n);
            if (na > 0) { NativeArray<AttachmentConstraintData>.Copy(att, b.Attachments, na); NativeArray<byte>.Copy(brk, b.BrokenFlags, na); }
            sweep().Complete();
            int diffs = 0;
            float most = 0f;
            for (int i = 0; i < n; i++)
            {
                Vec3 a = pos1[i], c = b.Positions[i], va = vel1[i], vc = b.Velocities[i];
                if (a.x != c.x || a.y != c.y || a.z != c.z || va.x != vc.x || va.y != vc.y || va.z != vc.z) { diffs++; most = Math.Max(most, (float)Math.Sqrt((a - c).LengthSq)); }
            }
            UnityEngine.Debug.Log("[Surgeo] Solver sweep verify, " + n + " particles, " + _phaseList.Count + " phases a substep: particles different from the separate jobs " + diffs + " (the most " + most + " sim units); contacts " + contacts1 + " and " + b.Contacts.Count + ".");
            pos.Dispose(); prev.Dispose(); vel.Dispose(); sup.Dispose(); att.Dispose(); brk.Dispose(); pos1.Dispose(); vel1.Dispose();
        }

        public void Finish(SoftBodyState state)
        {
            if (_usedFallback) { _fallback.Finish(state); return; }
            if (_skipped || !_scheduled) return;
            using (CutProfiling.Measure(CutPhase.SolverComplete))
            {
                long tWait = Timeline ? System.Diagnostics.Stopwatch.GetTimestamp() : 0;
                _handle.Complete();
                if (Timeline && _stamp.IsCreated) TimelineAdd(tWait, System.Diagnostics.Stopwatch.GetTimestamp());
                if (BenchStamps && _stamp.IsCreated) LastChainMs = (_stamp[0] - _tBegin) * 1000.0 / System.Diagnostics.Stopwatch.Frequency;
            }
            _scheduled = false;
            var b = _buffers;

            using (CutProfiling.Measure(CutPhase.SolverReadback))
                b.SyncToState(state, _shapeCount > 0);
            _lastVolume = b.Stats[0];

            // Contacts: the queue order depends on thread scheduling; sort by (particle, shape) so the managed and Burst
            // backends report the same list in the same order.
            var contacts = state.Contacts;
            contacts.Clear();
            while (b.Contacts.TryDequeue(out ContactRecord c)) contacts.Add(c);
            if (contacts.Count > 1) contacts.Sort(ContactOrder);

            // Broken attachments: remove flagged entries (descending, swap back) and remember their owners.
            var att = state.Attachments;
            bool removed = false;
            int flagged = Math.Min(b.AttachmentCount, att.Count);
            for (int i = flagged - 1; i >= 0; i--)
            {
                if (b.BrokenFlags[i] == 0) continue;
                int owner = att.Items[i].Owner;
                if (!_brokenOwners.Contains(owner)) _brokenOwners.Add(owner);
                att.RemoveAtSwapBack(i);
                removed = true;
            }
            if (removed) state.ConstraintVersion++;

            if (Strain != null && Strain.Active && _strainOut.IsCreated)
            {
                Strain.Turned += _strainOut[0];
                Strain.Left = Math.Max(Strain.Left, _strainOut[2 * _strainRounds - 1]);
                Strain.Steps++;
            }

            if (_lastOn && _lastA.IsCreated)
            {
                LastWordMovedA += _lastA[0]; LastWordMovedB += _lastB[0]; _lastA[0] = 0; _lastA[1] = 0; _lastB[0] = 0; _lastB[1] = 0;
            }
            Contact?.Collect();
            if (_splatOn != null && _splatOn.Tet.IsCreated)
                _splatOn.Collect(b.Positions, b.InvMass, state.ParticleCount, Field != null && Field.Active ? Field : null, Field2 != null && Field2.Active ? Field2 : null, _splatPasses, b.Attachments, b.AttachmentCount);
            if (_capOn && _capStats.IsCreated)
            {
                CapCut += _capStats[0]; CapChanged += _capStats[1]; _capStats[0] = 0; _capStats[1] = 0;
            }

            if (_holdStats.IsCreated)
            {
                _holdMoved += _holdStats[0]; _holdFar += _holdStats[1]; _holdSqueezed += _holdStats[2]; _holdStats[0] = 0; _holdStats[1] = 0; _holdStats[2] = 0;
                if (++_holdSteps >= 300)
                {
                    if (_holdMoved > 0) UnityEngine.Debug.Log("[Surgeo] Hold targets, " + state.ParticleCount + " particles, last 300 steps: put out of the static fields " + _holdMoved + " times, gone over to their particle (more than " + (HoldFar * 1000f).ToString("0.0") + " mm out) " + _holdFar + "; left as asked, squeezed between the fields, " + _holdSqueezed + ".");
                    _holdSteps = 0; _holdMoved = 0; _holdFar = 0; _holdSqueezed = 0;
                }
            }

            // Deformation damping and tearing: the shared end of step code, on the particles just copied back.
            _deformationDamping.Apply(state, _dt);
            TearDetector.Update(state, _settings, _dt, _torn, _tearScratch);

            state.UpdateBounds();
            state.StepCount++;
            _sleep.Update(state, _settings, _shapes, _shapeCount);
        }

        public void Wake()
        {
            _sleep.Wake();
            _fallback.Wake();
        }

        public void Dispose()
        {
            if (_scheduled) { _handle.Complete(); _scheduled = false; }
            if (_phases.IsCreated) _phases.Dispose();
            if (_counters.IsCreated) _counters.Dispose();
            if (_stamp.IsCreated) _stamp.Dispose();
            if (_holdStats.IsCreated) _holdStats.Dispose();
            if (_capWas.IsCreated) _capWas.Dispose();
            if (_capLast.IsCreated) _capLast.Dispose();
            if (_capStats.IsCreated) _capStats.Dispose();
            if (_lastA.IsCreated) _lastA.Dispose();
            if (_lastB.IsCreated) _lastB.Dispose();
            if (_tieOwners.IsCreated) _tieOwners.Dispose();
            if (_strainW.IsCreated) _strainW.Dispose();
            if (_strainVolW.IsCreated) _strainVolW.Dispose();
            if (_strainLambda.IsCreated) _strainLambda.Dispose();
            if (_strainEdges.IsCreated) _strainEdges.Dispose();
            if (_strainMoved.IsCreated) _strainMoved.Dispose();
            if (_strainLooked.IsCreated) _strainLooked.Dispose();
            if (_strainOut.IsCreated) _strainOut.Dispose();
            if (_strainState.IsCreated) _strainState.Dispose();
            _buffers.Dispose();
            _fallback.Dispose();
        }

        private static int CompareContacts(ContactRecord a, ContactRecord b)
        {
            int c = a.Particle.CompareTo(b.Particle);
            return c != 0 ? c : a.ShapeIndex.CompareTo(b.ShapeIndex);
        }
    }

    /// <summary>Same sleep rules as XPBDSolverCore: every particle slower than SleepVelocity for 60 consecutive steps sleeps the body; it wakes on constraint, topology or particle changes, on attachments, or when a moved shape's bounds touch the body.</summary>
    public sealed class SleepTracker
    {
        private bool _sleeping;
        private int _counter;
        private int _constraintVersion, _topologyVersion, _particleVersion;
        private CollisionShape[] _shapes = new CollisionShape[8];
        private int _shapeCount;

        public bool IsSleeping => _sleeping;

        public void Wake()
        {
            _sleeping = false;
            _counter = 0;
        }

        public void Update(SoftBodyState state, SolverSettings settings, CollisionShape[] shapes, int shapeCount)
        {
            if (settings == null || settings.SleepVelocity <= 0f || state.Attachments.Count > 0) { _counter = 0; return; }
            float threshold2 = settings.SleepVelocity * settings.SleepVelocity;
            int n = state.ParticleCount;
            Vec3[] vel = state.Velocities;
            for (int i = 0; i < n; i++)
            {
                if (vel[i].LengthSq > threshold2) { _counter = 0; return; }
            }
            if (++_counter < XPBDSolverCore.SleepSteps) return;
            _sleeping = true;
            for (int i = 0; i < n; i++) if (state.InvMass[i] > 0f) vel[i] = Vec3.Zero;
            _constraintVersion = state.ConstraintVersion;
            _topologyVersion = state.TopologyVersion;
            _particleVersion = state.ParticleVersion;
            if (_shapes.Length < shapeCount) _shapes = new CollisionShape[Math.Max(shapeCount, _shapes.Length * 2)];
            for (int s = 0; s < shapeCount; s++) _shapes[s] = shapes[s];
            _shapeCount = shapeCount;
        }

        public bool ShouldWake(SoftBodyState state, SolverSettings settings, CollisionShape[] shapes, int shapeCount)
        {
            if (settings.SleepVelocity <= 0f) return true;
            if (state.Attachments.Count > 0) return true;
            if (state.ConstraintVersion != _constraintVersion || state.TopologyVersion != _topologyVersion || state.ParticleVersion != _particleVersion) return true;
            if (shapeCount != _shapeCount) return true;
            Bounds3 body = state.Bounds;
            body.Expand(state.ParticleRadius + settings.CollisionMargin);
            for (int s = 0; s < shapeCount; s++)
            {
                if (!ShapeMoved(in shapes[s], in _shapes[s])) continue;
                Bounds3 b = shapes[s].GetBounds();
                b.Expand(state.ParticleRadius + settings.CollisionMargin);
                if (b.Intersects(body)) return true;
            }
            return false;
        }

        private static bool ShapeMoved(in CollisionShape a, in CollisionShape b)
        {
            if (a.Type != b.Type || a.Radius != b.Radius) return true;
            if (a.Center != b.Center || a.P1 != b.P1 || a.P2 != b.P2 || a.Axis != b.Axis || a.HalfExtents != b.HalfExtents) return true;
            return a.Rotation.x != b.Rotation.x || a.Rotation.y != b.Rotation.y || a.Rotation.z != b.Rotation.z || a.Rotation.w != b.Rotation.w;
        }
    }
}
