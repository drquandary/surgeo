using System;

namespace Surgeo.Core
{
    /// <summary>Row major 3x3 matrix. Used for shape matching, quadrics and covariance analysis.</summary>
    [Serializable]
    public struct Mat3
    {
        public float m00, m01, m02;
        public float m10, m11, m12;
        public float m20, m21, m22;

        public Mat3(float a00, float a01, float a02, float a10, float a11, float a12, float a20, float a21, float a22)
        {
            m00 = a00; m01 = a01; m02 = a02; m10 = a10; m11 = a11; m12 = a12; m20 = a20; m21 = a21; m22 = a22;
        }

        public static Mat3 Identity => new Mat3(1, 0, 0, 0, 1, 0, 0, 0, 1);
        public static Mat3 Zero => new Mat3(0, 0, 0, 0, 0, 0, 0, 0, 0);

        public static Mat3 FromColumns(Vec3 c0, Vec3 c1, Vec3 c2) =>
            new Mat3(c0.x, c1.x, c2.x, c0.y, c1.y, c2.y, c0.z, c1.z, c2.z);

        public static Mat3 Scale(Vec3 s) => new Mat3(s.x, 0, 0, 0, s.y, 0, 0, 0, s.z);

        /// <summary>Outer product a * b^T.</summary>
        public static Mat3 Outer(Vec3 a, Vec3 b) =>
            new Mat3(a.x * b.x, a.x * b.y, a.x * b.z, a.y * b.x, a.y * b.y, a.y * b.z, a.z * b.x, a.z * b.y, a.z * b.z);

        public Vec3 Column(int i) => i == 0 ? new Vec3(m00, m10, m20) : (i == 1 ? new Vec3(m01, m11, m21) : new Vec3(m02, m12, m22));
        public Vec3 Row(int i) => i == 0 ? new Vec3(m00, m01, m02) : (i == 1 ? new Vec3(m10, m11, m12) : new Vec3(m20, m21, m22));

        public static Vec3 operator *(Mat3 m, Vec3 v) => new Vec3(
            m.m00 * v.x + m.m01 * v.y + m.m02 * v.z,
            m.m10 * v.x + m.m11 * v.y + m.m12 * v.z,
            m.m20 * v.x + m.m21 * v.y + m.m22 * v.z);

        public static Mat3 operator *(Mat3 a, Mat3 b) => new Mat3(
            a.m00 * b.m00 + a.m01 * b.m10 + a.m02 * b.m20, a.m00 * b.m01 + a.m01 * b.m11 + a.m02 * b.m21, a.m00 * b.m02 + a.m01 * b.m12 + a.m02 * b.m22,
            a.m10 * b.m00 + a.m11 * b.m10 + a.m12 * b.m20, a.m10 * b.m01 + a.m11 * b.m11 + a.m12 * b.m21, a.m10 * b.m02 + a.m11 * b.m12 + a.m12 * b.m22,
            a.m20 * b.m00 + a.m21 * b.m10 + a.m22 * b.m20, a.m20 * b.m01 + a.m21 * b.m11 + a.m22 * b.m21, a.m20 * b.m02 + a.m21 * b.m12 + a.m22 * b.m22);

        public static Mat3 operator +(Mat3 a, Mat3 b) => new Mat3(
            a.m00 + b.m00, a.m01 + b.m01, a.m02 + b.m02, a.m10 + b.m10, a.m11 + b.m11, a.m12 + b.m12, a.m20 + b.m20, a.m21 + b.m21, a.m22 + b.m22);

        public static Mat3 operator -(Mat3 a, Mat3 b) => new Mat3(
            a.m00 - b.m00, a.m01 - b.m01, a.m02 - b.m02, a.m10 - b.m10, a.m11 - b.m11, a.m12 - b.m12, a.m20 - b.m20, a.m21 - b.m21, a.m22 - b.m22);

        public static Mat3 operator *(Mat3 a, float s) => new Mat3(
            a.m00 * s, a.m01 * s, a.m02 * s, a.m10 * s, a.m11 * s, a.m12 * s, a.m20 * s, a.m21 * s, a.m22 * s);

        public Mat3 Transposed => new Mat3(m00, m10, m20, m01, m11, m21, m02, m12, m22);

        public float Determinant =>
            m00 * (m11 * m22 - m12 * m21) - m01 * (m10 * m22 - m12 * m20) + m02 * (m10 * m21 - m11 * m20);

        public float Trace => m00 + m11 + m22;

        public bool TryInverse(out Mat3 inv)
        {
            float det = Determinant;
            if (MathF.Abs(det) < 1e-12f) { inv = Identity; return false; }
            float id = 1f / det;
            inv = new Mat3(
                (m11 * m22 - m12 * m21) * id, (m02 * m21 - m01 * m22) * id, (m01 * m12 - m02 * m11) * id,
                (m12 * m20 - m10 * m22) * id, (m00 * m22 - m02 * m20) * id, (m02 * m10 - m00 * m12) * id,
                (m10 * m21 - m11 * m20) * id, (m01 * m20 - m00 * m21) * id, (m00 * m11 - m01 * m10) * id);
            return true;
        }

        /// <summary>
        /// Extracts the rotation part R of A = R S (polar decomposition) by iterative averaging with the inverse transpose.
        /// Robust enough for shape matching. Returns identity when A is singular.
        /// </summary>
        public static Mat3 PolarRotation(Mat3 a, int iterations = 12)
        {
            Mat3 r = a;
            if (MathF.Abs(r.Determinant) < 1e-12f) return Identity;
            for (int i = 0; i < iterations; i++)
            {
                if (!r.Transposed.TryInverse(out Mat3 rit)) return Identity;
                Mat3 next = (r + rit) * 0.5f;
                float diff = 0f;
                diff += MathF.Abs(next.m00 - r.m00) + MathF.Abs(next.m01 - r.m01) + MathF.Abs(next.m02 - r.m02);
                diff += MathF.Abs(next.m10 - r.m10) + MathF.Abs(next.m11 - r.m11) + MathF.Abs(next.m12 - r.m12);
                diff += MathF.Abs(next.m20 - r.m20) + MathF.Abs(next.m21 - r.m21) + MathF.Abs(next.m22 - r.m22);
                r = next;
                if (diff < 1e-7f) break;
            }
            // Reflection guard: a proper rotation has positive determinant.
            if (r.Determinant < 0f)
            {
                r.m02 = -r.m02; r.m12 = -r.m12; r.m22 = -r.m22;
            }
            return r;
        }

        /// <summary>
        /// Eigen decomposition of a symmetric matrix by cyclic Jacobi rotations. Returns eigenvalues and eigenvectors as columns.
        /// </summary>
        public static void SymmetricEigen(Mat3 a, out Vec3 eigenvalues, out Mat3 eigenvectors)
        {
            float[,] m = { { a.m00, a.m01, a.m02 }, { a.m10, a.m11, a.m12 }, { a.m20, a.m21, a.m22 } };
            float[,] v = { { 1, 0, 0 }, { 0, 1, 0 }, { 0, 0, 1 } };
            for (int sweep = 0; sweep < 32; sweep++)
            {
                float off = m[0, 1] * m[0, 1] + m[0, 2] * m[0, 2] + m[1, 2] * m[1, 2];
                if (off < 1e-14f) break;
                for (int p = 0; p < 2; p++)
                {
                    for (int q = p + 1; q < 3; q++)
                    {
                        if (MathF.Abs(m[p, q]) < 1e-20f) continue;
                        float theta = (m[q, q] - m[p, p]) / (2f * m[p, q]);
                        float t = MathF.Sign(theta) / (MathF.Abs(theta) + MathF.Sqrt(theta * theta + 1f));
                        if (theta == 0f) t = 1f;
                        float c = 1f / MathF.Sqrt(t * t + 1f);
                        float s = t * c;
                        for (int k = 0; k < 3; k++)
                        {
                            float mkp = m[k, p], mkq = m[k, q];
                            m[k, p] = c * mkp - s * mkq;
                            m[k, q] = s * mkp + c * mkq;
                        }
                        for (int k = 0; k < 3; k++)
                        {
                            float mpk = m[p, k], mqk = m[q, k];
                            m[p, k] = c * mpk - s * mqk;
                            m[q, k] = s * mpk + c * mqk;
                        }
                        for (int k = 0; k < 3; k++)
                        {
                            float vkp = v[k, p], vkq = v[k, q];
                            v[k, p] = c * vkp - s * vkq;
                            v[k, q] = s * vkp + c * vkq;
                        }
                    }
                }
            }
            eigenvalues = new Vec3(m[0, 0], m[1, 1], m[2, 2]);
            eigenvectors = new Mat3(v[0, 0], v[0, 1], v[0, 2], v[1, 0], v[1, 1], v[1, 2], v[2, 0], v[2, 1], v[2, 2]);
        }

        public override string ToString() =>
            "[" + m00 + " " + m01 + " " + m02 + "; " + m10 + " " + m11 + " " + m12 + "; " + m20 + " " + m21 + " " + m22 + "]";
    }

    /// <summary>Rigid transform (rotation quaternion + translation + uniform scale) with no engine dependency.</summary>
    [Serializable]
    public struct Quat
    {
        public float x, y, z, w;
        public Quat(float x, float y, float z, float w) { this.x = x; this.y = y; this.z = z; this.w = w; }
        public static Quat Identity => new Quat(0, 0, 0, 1);

        public static Quat AxisAngle(Vec3 axis, float radians)
        {
            axis = axis.Normalized;
            float h = radians * 0.5f;
            float s = MathF.Sin(h);
            return new Quat(axis.x * s, axis.y * s, axis.z * s, MathF.Cos(h));
        }

        public static Quat operator *(Quat a, Quat b) => new Quat(
            a.w * b.x + a.x * b.w + a.y * b.z - a.z * b.y,
            a.w * b.y - a.x * b.z + a.y * b.w + a.z * b.x,
            a.w * b.z + a.x * b.y - a.y * b.x + a.z * b.w,
            a.w * b.w - a.x * b.x - a.y * b.y - a.z * b.z);

        public Vec3 Rotate(Vec3 v)
        {
            Vec3 u = new Vec3(x, y, z);
            float s = w;
            return u * (2f * Vec3.Dot(u, v)) + v * (s * s - Vec3.Dot(u, u)) + Vec3.Cross(u, v) * (2f * s);
        }

        public Quat Conjugate => new Quat(-x, -y, -z, w);

        public Quat Normalized
        {
            get
            {
                float l = MathF.Sqrt(x * x + y * y + z * z + w * w);
                return l > 1e-12f ? new Quat(x / l, y / l, z / l, w / l) : Identity;
            }
        }

        public Mat3 ToMat3()
        {
            float xx = x * x, yy = y * y, zz = z * z, xy = x * y, xz = x * z, yz = y * z, wx = w * x, wy = w * y, wz = w * z;
            return new Mat3(
                1 - 2 * (yy + zz), 2 * (xy - wz), 2 * (xz + wy),
                2 * (xy + wz), 1 - 2 * (xx + zz), 2 * (yz - wx),
                2 * (xz - wy), 2 * (yz + wx), 1 - 2 * (xx + yy));
        }

        public static Quat FromMat3(Mat3 m)
        {
            float trace = m.m00 + m.m11 + m.m22;
            Quat q;
            if (trace > 0f)
            {
                float s = MathF.Sqrt(trace + 1f) * 2f;
                q = new Quat((m.m21 - m.m12) / s, (m.m02 - m.m20) / s, (m.m10 - m.m01) / s, 0.25f * s);
            }
            else if (m.m00 > m.m11 && m.m00 > m.m22)
            {
                float s = MathF.Sqrt(1f + m.m00 - m.m11 - m.m22) * 2f;
                q = new Quat(0.25f * s, (m.m01 + m.m10) / s, (m.m02 + m.m20) / s, (m.m21 - m.m12) / s);
            }
            else if (m.m11 > m.m22)
            {
                float s = MathF.Sqrt(1f + m.m11 - m.m00 - m.m22) * 2f;
                q = new Quat((m.m01 + m.m10) / s, 0.25f * s, (m.m12 + m.m21) / s, (m.m02 - m.m20) / s);
            }
            else
            {
                float s = MathF.Sqrt(1f + m.m22 - m.m00 - m.m11) * 2f;
                q = new Quat((m.m02 + m.m20) / s, (m.m12 + m.m21) / s, 0.25f * s, (m.m10 - m.m01) / s);
            }
            return q.Normalized;
        }
    }

    /// <summary>Rigid pose: position and rotation. Used to move collision shapes and blades into object space.</summary>
    [Serializable]
    public struct Pose3
    {
        public Vec3 Position;
        public Quat Rotation;
        public Pose3(Vec3 p, Quat r) { Position = p; Rotation = r; }
        public static Pose3 Identity => new Pose3(Vec3.Zero, Quat.Identity);
        public Vec3 TransformPoint(Vec3 p) => Rotation.Rotate(p) + Position;
        public Vec3 TransformDirection(Vec3 d) => Rotation.Rotate(d);
        public Vec3 InverseTransformPoint(Vec3 p) => Rotation.Conjugate.Rotate(p - Position);
        public Vec3 InverseTransformDirection(Vec3 d) => Rotation.Conjugate.Rotate(d);
    }

    /// <summary>
    /// Affine transform stored as 3x4 (rotation/scale matrix + translation). Used to map between object and world space.
    /// </summary>
    [Serializable]
    public struct Transform3
    {
        public Mat3 Linear;
        public Vec3 Translation;

        public Transform3(Mat3 linear, Vec3 translation) { Linear = linear; Translation = translation; }
        public static Transform3 Identity => new Transform3(Mat3.Identity, Vec3.Zero);

        public static Transform3 TRS(Vec3 t, Quat r, Vec3 s) => new Transform3(r.ToMat3() * Mat3.Scale(s), t);

        public Vec3 TransformPoint(Vec3 p) => Linear * p + Translation;
        public Vec3 TransformVector(Vec3 v) => Linear * v;

        /// <summary>Transforms a direction and renormalizes (safe under non uniform scale for directions, not normals).</summary>
        public Vec3 TransformDirection(Vec3 v) => (Linear * v).Normalized;

        public bool TryInverse(out Transform3 inv)
        {
            if (!Linear.TryInverse(out Mat3 li)) { inv = Identity; return false; }
            inv = new Transform3(li, -(li * Translation));
            return true;
        }

        public Transform3 Inverse { get { TryInverse(out var i); return i; } }

        public static Transform3 operator *(Transform3 a, Transform3 b) =>
            new Transform3(a.Linear * b.Linear, a.Linear * b.Translation + a.Translation);

        /// <summary>Approximate uniform scale factor (cube root of |det|).</summary>
        public float UniformScale => MathF.Pow(MathF.Abs(Linear.Determinant), 1f / 3f);
    }
}
