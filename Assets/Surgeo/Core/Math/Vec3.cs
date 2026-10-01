using System;
using System.Runtime.CompilerServices;

namespace Surgeo.Core
{
    /// <summary>
    /// Plain 3 component float vector. Blittable, no engine dependency, Burst compatible.
    /// Same memory layout as UnityEngine.Vector3 and Unity.Mathematics.float3.
    /// </summary>
    [Serializable]
    public struct Vec3 : IEquatable<Vec3>
    {
        public float x, y, z;

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public Vec3(float x, float y, float z) { this.x = x; this.y = y; this.z = z; }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public Vec3(float v) { x = v; y = v; z = v; }

        public static readonly Vec3 Zero = new Vec3(0f, 0f, 0f);
        public static readonly Vec3 One = new Vec3(1f, 1f, 1f);
        public static readonly Vec3 UnitX = new Vec3(1f, 0f, 0f);
        public static readonly Vec3 UnitY = new Vec3(0f, 1f, 0f);
        public static readonly Vec3 UnitZ = new Vec3(0f, 0f, 1f);
        public static readonly Vec3 PositiveInfinity = new Vec3(float.PositiveInfinity);
        public static readonly Vec3 NegativeInfinity = new Vec3(float.NegativeInfinity);

        public float this[int i]
        {
            get { return i == 0 ? x : (i == 1 ? y : z); }
            set { if (i == 0) x = value; else if (i == 1) y = value; else z = value; }
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static Vec3 operator +(Vec3 a, Vec3 b) => new Vec3(a.x + b.x, a.y + b.y, a.z + b.z);
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static Vec3 operator -(Vec3 a, Vec3 b) => new Vec3(a.x - b.x, a.y - b.y, a.z - b.z);
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static Vec3 operator -(Vec3 a) => new Vec3(-a.x, -a.y, -a.z);
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static Vec3 operator *(Vec3 a, float s) => new Vec3(a.x * s, a.y * s, a.z * s);
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static Vec3 operator *(float s, Vec3 a) => new Vec3(a.x * s, a.y * s, a.z * s);
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static Vec3 operator *(Vec3 a, Vec3 b) => new Vec3(a.x * b.x, a.y * b.y, a.z * b.z);
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static Vec3 operator /(Vec3 a, float s) { float inv = 1f / s; return new Vec3(a.x * inv, a.y * inv, a.z * inv); }
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static Vec3 operator /(Vec3 a, Vec3 b) => new Vec3(a.x / b.x, a.y / b.y, a.z / b.z);

        public static bool operator ==(Vec3 a, Vec3 b) => a.x == b.x && a.y == b.y && a.z == b.z;
        public static bool operator !=(Vec3 a, Vec3 b) => !(a == b);

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static float Dot(Vec3 a, Vec3 b) => a.x * b.x + a.y * b.y + a.z * b.z;

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static Vec3 Cross(Vec3 a, Vec3 b) =>
            new Vec3(a.y * b.z - a.z * b.y, a.z * b.x - a.x * b.z, a.x * b.y - a.y * b.x);

        public float Length { [MethodImpl(MethodImplOptions.AggressiveInlining)] get { return MathF.Sqrt(x * x + y * y + z * z); } }
        public float LengthSq { [MethodImpl(MethodImplOptions.AggressiveInlining)] get { return x * x + y * y + z * z; } }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static float Distance(Vec3 a, Vec3 b) => (a - b).Length;
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static float DistanceSq(Vec3 a, Vec3 b) => (a - b).LengthSq;

        /// <summary>Returns the unit vector, or zero when the length is below epsilon.</summary>
        public Vec3 Normalized
        {
            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            get
            {
                float l = Length;
                return l > MathUtil.Epsilon ? this * (1f / l) : Zero;
            }
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static Vec3 Normalize(Vec3 v) => v.Normalized;

        /// <summary>Normalizes in place and returns the original length.</summary>
        public float NormalizeInPlace()
        {
            float l = Length;
            if (l > MathUtil.Epsilon) { float inv = 1f / l; x *= inv; y *= inv; z *= inv; }
            else { x = 0f; y = 0f; z = 0f; }
            return l;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static Vec3 Lerp(Vec3 a, Vec3 b, float t) => a + (b - a) * t;

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static Vec3 Min(Vec3 a, Vec3 b) => new Vec3(MathF.Min(a.x, b.x), MathF.Min(a.y, b.y), MathF.Min(a.z, b.z));
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static Vec3 Max(Vec3 a, Vec3 b) => new Vec3(MathF.Max(a.x, b.x), MathF.Max(a.y, b.y), MathF.Max(a.z, b.z));
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static Vec3 Abs(Vec3 a) => new Vec3(MathF.Abs(a.x), MathF.Abs(a.y), MathF.Abs(a.z));
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static Vec3 Clamp(Vec3 v, Vec3 lo, Vec3 hi) => Max(lo, Min(hi, v));

        public float MaxComponent => MathF.Max(x, MathF.Max(y, z));
        public float MinComponent => MathF.Min(x, MathF.Min(y, z));
        public int MaxAxis => (x >= y && x >= z) ? 0 : (y >= z ? 1 : 2);

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static Vec3 Project(Vec3 v, Vec3 onUnit) => onUnit * Dot(v, onUnit);

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static Vec3 Reflect(Vec3 v, Vec3 n) => v - n * (2f * Dot(v, n));

        /// <summary>Any unit vector perpendicular to v (v must be non zero).</summary>
        public static Vec3 AnyPerpendicular(Vec3 v)
        {
            Vec3 a = MathF.Abs(v.x) < 0.9f ? UnitX : UnitY;
            return Cross(v, a).Normalized;
        }

        public bool IsFinite => !(float.IsNaN(x) || float.IsNaN(y) || float.IsNaN(z) || float.IsInfinity(x) || float.IsInfinity(y) || float.IsInfinity(z));

        public bool Equals(Vec3 other) => x == other.x && y == other.y && z == other.z;
        public override bool Equals(object obj) => obj is Vec3 v && Equals(v);
        public override int GetHashCode() => unchecked(x.GetHashCode() * 397 ^ y.GetHashCode() * 31 ^ z.GetHashCode());
        public override string ToString() => string.Format(System.Globalization.CultureInfo.InvariantCulture, "({0:0.####}, {1:0.####}, {2:0.####})", x, y, z);

        public static bool ApproxEqual(Vec3 a, Vec3 b, float eps = 1e-5f) => DistanceSq(a, b) <= eps * eps;
    }

    /// <summary>Plain 2 component float vector (UVs).</summary>
    [Serializable]
    public struct Vec2 : IEquatable<Vec2>
    {
        public float x, y;
        public Vec2(float x, float y) { this.x = x; this.y = y; }
        public static readonly Vec2 Zero = new Vec2(0f, 0f);
        public static Vec2 operator +(Vec2 a, Vec2 b) => new Vec2(a.x + b.x, a.y + b.y);
        public static Vec2 operator -(Vec2 a, Vec2 b) => new Vec2(a.x - b.x, a.y - b.y);
        public static Vec2 operator *(Vec2 a, float s) => new Vec2(a.x * s, a.y * s);
        public static Vec2 Lerp(Vec2 a, Vec2 b, float t) => a + (b - a) * t;
        public bool Equals(Vec2 other) => x == other.x && y == other.y;
        public override bool Equals(object obj) => obj is Vec2 v && Equals(v);
        public override int GetHashCode() => unchecked(x.GetHashCode() * 397 ^ y.GetHashCode());
        public override string ToString() => string.Format(System.Globalization.CultureInfo.InvariantCulture, "({0:0.####}, {1:0.####})", x, y);
    }

    /// <summary>Plain 3 component integer vector (voxel coordinates, index triples).</summary>
    [Serializable]
    public struct Vec3i : IEquatable<Vec3i>
    {
        public int x, y, z;
        public Vec3i(int x, int y, int z) { this.x = x; this.y = y; this.z = z; }
        public static readonly Vec3i Zero = new Vec3i(0, 0, 0);
        public static readonly Vec3i One = new Vec3i(1, 1, 1);
        public int this[int i]
        {
            get { return i == 0 ? x : (i == 1 ? y : z); }
            set { if (i == 0) x = value; else if (i == 1) y = value; else z = value; }
        }
        public static Vec3i operator +(Vec3i a, Vec3i b) => new Vec3i(a.x + b.x, a.y + b.y, a.z + b.z);
        public static Vec3i operator -(Vec3i a, Vec3i b) => new Vec3i(a.x - b.x, a.y - b.y, a.z - b.z);
        public static Vec3i operator *(Vec3i a, int s) => new Vec3i(a.x * s, a.y * s, a.z * s);
        public static bool operator ==(Vec3i a, Vec3i b) => a.x == b.x && a.y == b.y && a.z == b.z;
        public static bool operator !=(Vec3i a, Vec3i b) => !(a == b);
        public static Vec3i Min(Vec3i a, Vec3i b) => new Vec3i(Math.Min(a.x, b.x), Math.Min(a.y, b.y), Math.Min(a.z, b.z));
        public static Vec3i Max(Vec3i a, Vec3i b) => new Vec3i(Math.Max(a.x, b.x), Math.Max(a.y, b.y), Math.Max(a.z, b.z));
        public Vec3 ToVec3() => new Vec3(x, y, z);
        public bool Equals(Vec3i other) => x == other.x && y == other.y && z == other.z;
        public override bool Equals(object obj) => obj is Vec3i v && Equals(v);
        public override int GetHashCode() => unchecked((x * 73856093) ^ (y * 19349663) ^ (z * 83492791));
        public override string ToString() => "(" + x + ", " + y + ", " + z + ")";
    }

    /// <summary>Axis aligned bounding box.</summary>
    [Serializable]
    public struct Bounds3
    {
        public Vec3 Min;
        public Vec3 Max;

        public Bounds3(Vec3 min, Vec3 max) { Min = min; Max = max; }

        public static Bounds3 Empty => new Bounds3(Vec3.PositiveInfinity, Vec3.NegativeInfinity);
        public bool IsValid => Min.x <= Max.x && Min.y <= Max.y && Min.z <= Max.z;
        public Vec3 Center => (Min + Max) * 0.5f;
        public Vec3 Size => Max - Min;
        public Vec3 Extents => (Max - Min) * 0.5f;
        public float MaxDimension => Size.MaxComponent;
        public float Volume { get { Vec3 s = Size; return s.x * s.y * s.z; } }
        public float SurfaceArea { get { Vec3 s = Size; return 2f * (s.x * s.y + s.y * s.z + s.z * s.x); } }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public void Encapsulate(Vec3 p) { Min = Vec3.Min(Min, p); Max = Vec3.Max(Max, p); }
        public void Encapsulate(Bounds3 b) { Min = Vec3.Min(Min, b.Min); Max = Vec3.Max(Max, b.Max); }
        public void Expand(float amount) { Min -= new Vec3(amount); Max += new Vec3(amount); }
        public Bounds3 Expanded(float amount) { var b = this; b.Expand(amount); return b; }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public bool Contains(Vec3 p) =>
            p.x >= Min.x && p.x <= Max.x && p.y >= Min.y && p.y <= Max.y && p.z >= Min.z && p.z <= Max.z;

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public bool Intersects(Bounds3 o) =>
            Min.x <= o.Max.x && Max.x >= o.Min.x && Min.y <= o.Max.y && Max.y >= o.Min.y && Min.z <= o.Max.z && Max.z >= o.Min.z;

        public float DistanceSqToPoint(Vec3 p)
        {
            Vec3 c = Vec3.Clamp(p, Min, Max);
            return Vec3.DistanceSq(c, p);
        }

        public static Bounds3 FromPoints(Vec3[] pts, int count = -1)
        {
            var b = Empty;
            int n = count < 0 ? pts.Length : count;
            for (int i = 0; i < n; i++) b.Encapsulate(pts[i]);
            return b;
        }

        public static Bounds3 FromTriangle(Vec3 a, Vec3 b, Vec3 c)
        {
            return new Bounds3(Vec3.Min(a, Vec3.Min(b, c)), Vec3.Max(a, Vec3.Max(b, c)));
        }

        public override string ToString() => "Bounds[" + Min + " .. " + Max + "]";
    }
}
