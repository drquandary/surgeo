using System;
using System.Collections.Generic;
using System.Threading;
using Surgeo.Core;
using Surgeo.Core.Deformable;
using Unity.Burst;
using Unity.Collections;
using Unity.Collections.LowLevel.Unsafe;
using Unity.Jobs;
using Unity.Mathematics;
using UnityEngine;

namespace Surgeo.Runtime
{
    /// <summary>
    /// A signed distance field of the static anatomy (the organs and the lining as drawn when it is built), on a grid of
    /// cubes of Cell (world metres): negative in tissue, positive in the gas. Within Band of a surface it is the distance
    /// to the nearest triangle (signed by that triangle's front, which faces the gas); beyond, Band with the sign carried
    /// along the grid lines from the nearest banded cube. A soft body bound to it (<see cref="StaticFieldBinding"/>) has
    /// its particles kept no deeper in it than they lay as built, in every substep of the Burst solver
    /// (<see cref="FieldConstraintJob"/>), in place of a look after each step.
    /// </summary>
    public sealed class StaticDistanceField : IDisposable
    {
        public float Cell = 0.002f;
        public float Band = 0.008f;
        public float3 Origin;
        public int3 Dims;
        public NativeArray<float> Dist;
        public bool Ready => Dist.IsCreated;
        /// <summary>The grid's size in cubes, as text (x by y by z).</summary>
        public string Size => Dims.x + " x " + Dims.y + " x " + Dims.z;
        public Bounds Box { get; private set; }
        public int TriangleCount { get; private set; }
        public double BuildMilliseconds { get; private set; }
        /// <summary>Goes up with every build (a binding then takes its particles' as built depths again).</summary>
        public int Version { get; private set; }

        public void Dispose()
        {
            if (Dist.IsCreated) Dist.Dispose();
        }

        /// <summary>
        /// Builds the field in box from world triangles: corners (three a triangle) and each one's unit front (toward the gas).
        /// </summary>
        public void Build(List<Vector3> corners, List<Vector3> fronts, Bounds box)
        {
            long t0 = System.Diagnostics.Stopwatch.GetTimestamp();
            Dispose();
            Box = box;
            Origin = (float3)box.min;
            Dims = (int3)math.ceil((float3)box.size / Cell) + 1;
            int count = Dims.x * Dims.y * Dims.z;
            int tris = Math.Min(fronts.Count, corners.Count / 3);
            TriangleCount = tris;
            var tri = new NativeArray<float3>(Math.Max(3, tris * 3), Allocator.TempJob, NativeArrayOptions.UninitializedMemory);
            var front = new NativeArray<float3>(Math.Max(1, tris), Allocator.TempJob, NativeArrayOptions.UninitializedMemory);
            for (int t = 0; t < tris; t++)
            {
                tri[3 * t] = corners[3 * t]; tri[3 * t + 1] = corners[3 * t + 1]; tri[3 * t + 2] = corners[3 * t + 2];
                front[t] = fronts[t];
            }
            var best = new NativeArray<long>(count, Allocator.TempJob, NativeArrayOptions.UninitializedMemory);
            Dist = new NativeArray<float>(count, Allocator.Persistent, NativeArrayOptions.UninitializedMemory);
            JobHandle h = new FillLongJob { Values = best, Value = long.MaxValue }.Schedule(count, 4096);
            h = new SplatJob { Tri = tri, Best = best, Origin = Origin, Dims = Dims, Cell = Cell, Band = Band }.Schedule(tris, 8, h);
            h = new SignJob { Tri = tri, Front = front, Best = best, Dist = Dist, Origin = Origin, Dims = Dims, Cell = Cell }.Schedule(count, 4096, h);
            h = new CarryJob { Dist = Dist, Dims = Dims, Band = Band }.Schedule(h);
            h.Complete();
            tri.Dispose(); front.Dispose(); best.Dispose();
            Version++;
            BuildMilliseconds = (System.Diagnostics.Stopwatch.GetTimestamp() - t0) * 1000.0 / System.Diagnostics.Stopwatch.Frequency;
        }

        /// <summary>Trilinear value at a world point; false outside the grid.</summary>
        public static bool Sample(in NativeArray<float> dist, float3 origin, int3 dims, float cell, float3 w, out float d)
        {
            float3 g = (w - origin) / cell;
            int3 i0 = (int3)math.floor(g);
            d = 0f;
            if (math.any(i0 < 0) || math.any(i0 >= dims - 1)) return false;
            float3 f = g - i0;
            int sx = 1, sy = dims.x, sz = dims.x * dims.y;
            int b = i0.x + i0.y * sy + i0.z * sz;
            float c000 = dist[b], c100 = dist[b + sx], c010 = dist[b + sy], c110 = dist[b + sx + sy];
            float c001 = dist[b + sz], c101 = dist[b + sx + sz], c011 = dist[b + sy + sz], c111 = dist[b + sx + sy + sz];
            float c00 = math.lerp(c000, c100, f.x), c10 = math.lerp(c010, c110, f.x), c01 = math.lerp(c001, c101, f.x), c11 = math.lerp(c011, c111, f.x);
            d = math.lerp(math.lerp(c00, c10, f.y), math.lerp(c01, c11, f.y), f.z);
            return true;
        }

        /// <summary>Value and gradient (central differences half a cube either side) at a world point; false outside the grid.</summary>
        public static bool SampleGradient(in NativeArray<float> dist, float3 origin, int3 dims, float cell, float3 w, out float d, out float3 grad)
        {
            grad = 0f;
            if (!Sample(dist, origin, dims, cell, w, out d)) return false;
            float e = 0.5f * cell;
            Sample(dist, origin, dims, cell, w + new float3(e, 0f, 0f), out float xp); Sample(dist, origin, dims, cell, w - new float3(e, 0f, 0f), out float xm);
            Sample(dist, origin, dims, cell, w + new float3(0f, e, 0f), out float yp); Sample(dist, origin, dims, cell, w - new float3(0f, e, 0f), out float ym);
            Sample(dist, origin, dims, cell, w + new float3(0f, 0f, e), out float zp); Sample(dist, origin, dims, cell, w - new float3(0f, 0f, e), out float zm);
            grad = new float3(xp - xm, yp - ym, zp - zm) / (2f * e);
            return true;
        }

        public static float3 ClosestOnTriangle(float3 p, float3 a, float3 b, float3 c)
        {
            // Ericson, Real-Time Collision Detection 5.1.5.
            float3 ab = b - a, ac = c - a, ap = p - a;
            float d1 = math.dot(ab, ap), d2 = math.dot(ac, ap);
            if (d1 <= 0f && d2 <= 0f) return a;
            float3 bp = p - b;
            float d3 = math.dot(ab, bp), d4 = math.dot(ac, bp);
            if (d3 >= 0f && d4 <= d3) return b;
            float vc = d1 * d4 - d3 * d2;
            if (vc <= 0f && d1 >= 0f && d3 <= 0f) return a + ab * (d1 / (d1 - d3));
            float3 cp = p - c;
            float d5 = math.dot(ab, cp), d6 = math.dot(ac, cp);
            if (d6 >= 0f && d5 <= d6) return c;
            float vb = d5 * d2 - d1 * d6;
            if (vb <= 0f && d2 >= 0f && d6 <= 0f) return a + ac * (d2 / (d2 - d6));
            float va = d3 * d6 - d5 * d4;
            if (va <= 0f && (d4 - d3) >= 0f && (d5 - d6) >= 0f) return b + (c - b) * ((d4 - d3) / ((d4 - d3) + (d5 - d6)));
            float denom = 1f / (va + vb + vc);
            return a + ab * (vb * denom) + ac * (vc * denom);
        }

        [BurstCompile]
        struct FillLongJob : IJobParallelFor
        {
            public NativeArray<long> Values;
            public long Value;
            public void Execute(int i) => Values[i] = Value;
        }

        /// <summary>Each triangle into the cubes within Band of it: the nearest (distance in 0.01 mm, triangle) kept by an atomic minimum.</summary>
        [BurstCompile]
        unsafe struct SplatJob : IJobParallelFor
        {
            [ReadOnly] public NativeArray<float3> Tri;
            [NativeDisableParallelForRestriction] public NativeArray<long> Best;
            public float3 Origin;
            public int3 Dims;
            public float Cell, Band;

            public void Execute(int t)
            {
                float3 a = Tri[3 * t], b = Tri[3 * t + 1], c = Tri[3 * t + 2];
                float3 lo = math.min(a, math.min(b, c)) - Band, hi = math.max(a, math.max(b, c)) + Band;
                int3 i0 = math.max((int3)math.floor((lo - Origin) / Cell), 0);
                int3 i1 = math.min((int3)math.ceil((hi - Origin) / Cell), Dims - 1);
                long* best = (long*)Best.GetUnsafePtr();
                float band2 = Band * Band;
                for (int z = i0.z; z <= i1.z; z++)
                    for (int y = i0.y; y <= i1.y; y++)
                        for (int x = i0.x; x <= i1.x; x++)
                        {
                            float3 p = Origin + new float3(x, y, z) * Cell;
                            float3 q = ClosestOnTriangle(p, a, b, c);
                            float d2 = math.lengthsq(p - q);
                            if (d2 > band2) continue;
                            long packed = ((long)(math.sqrt(d2) * 100000f) << 32) | (uint)t;
                            long* at = best + (x + y * Dims.x + z * Dims.x * Dims.y);
                            long seen = *at;
                            while (packed < seen)
                            {
                                long was = Interlocked.CompareExchange(ref *at, packed, seen);
                                if (was == seen) break;
                                seen = was;
                            }
                        }
            }
        }

        /// <summary>A banded cube: its distance signed by its nearest triangle's front; any other: NaN (filled by CarryJob).</summary>
        [BurstCompile]
        struct SignJob : IJobParallelFor
        {
            [ReadOnly] public NativeArray<float3> Tri;
            [ReadOnly] public NativeArray<float3> Front;
            [ReadOnly] public NativeArray<long> Best;
            public NativeArray<float> Dist;
            public float3 Origin;
            public int3 Dims;
            public float Cell;

            public void Execute(int i)
            {
                long packed = Best[i];
                if (packed == long.MaxValue) { Dist[i] = float.NaN; return; }
                int t = (int)(packed & 0xFFFFFFFF);
                int x = i % Dims.x, y = (i / Dims.x) % Dims.y, z = i / (Dims.x * Dims.y);
                float3 p = Origin + new float3(x, y, z) * Cell;
                float3 q = ClosestOnTriangle(p, Tri[3 * t], Tri[3 * t + 1], Tri[3 * t + 2]);
                float d = math.length(p - q);
                Dist[i] = math.dot(p - q, Front[t]) < 0f ? -d : d;
            }
        }

        /// <summary>The cubes beyond the band: Band with the sign of the last banded cube along x, then y, then z, each way (none: gas).</summary>
        [BurstCompile]
        struct CarryJob : IJob
        {
            public NativeArray<float> Dist;
            public int3 Dims;
            public float Band;

            public void Execute()
            {
                int sx = 1, sy = Dims.x, sz = Dims.x * Dims.y;
                // A cube carries only a known sign (a banded cube's, or one carried in an earlier sweep); the unknown stay NaN.
                for (int z = 0; z < Dims.z; z++) for (int y = 0; y < Dims.y; y++) Line(y * sy + z * sz, sx, Dims.x);
                for (int z = 0; z < Dims.z; z++) for (int x = 0; x < Dims.x; x++) Line(x + z * sz, sy, Dims.y);
                for (int y = 0; y < Dims.y; y++) for (int x = 0; x < Dims.x; x++) Line(x + y * sy, sz, Dims.z);
                for (int i = 0; i < Dist.Length; i++) if (math.isnan(Dist[i])) Dist[i] = Band;
            }

            void Line(int start, int stride, int length)
            {
                float carry = float.NaN;
                for (int k = 0; k < length; k++)
                {
                    int i = start + k * stride;
                    float v = Dist[i];
                    if (!math.isnan(v)) { carry = v < 0f ? -Band : Band; continue; }
                    if (!math.isnan(carry)) Dist[i] = carry;
                }
                carry = float.NaN;
                for (int k = length - 1; k >= 0; k--)
                {
                    int i = start + k * stride;
                    float v = Dist[i];
                    if (!math.isnan(v)) { carry = v < 0f ? -Band : Band; continue; }
                    if (!math.isnan(carry)) Dist[i] = carry;
                }
            }
        }
    }

    /// <summary>
    /// A soft body's tie to a <see cref="StaticDistanceField"/>: each particle's depth in the field where it lies as built
    /// (its rest place, taken when the field is built), and how much deeper it may go (Tolerance) and how far it is moved
    /// out in one substep at most (MaxStep).
    /// </summary>
    public sealed class StaticFieldBinding : IDisposable
    {
        public StaticDistanceField Field;
        public float Tolerance = 0.001f;
        public float MaxStep = 0.001f;
        public bool Enabled = true;
        public NativeArray<float> Base;
        int _fieldVersion = -1, _particleVersion = int.MinValue, _count = -1;
        public Matrix4x4 SimToWorld, WorldToSim;
        /// <summary>Particles moved out of the field in the last step (all substeps), and the most (m) one moved in a substep.</summary>
        public NativeArray<int> Stats;

        public bool Active => Enabled && Field != null && Field.Ready && Base.IsCreated;

        /// <summary>Takes the particles' as built depths again when the field was built again or particles were added.</summary>
        public void Refresh(SoftBodyState s, Matrix4x4 simToWorld, Matrix4x4 worldToSim)
        {
            SimToWorld = simToWorld; WorldToSim = worldToSim;
            if (!Stats.IsCreated) Stats = new NativeArray<int>(2, Allocator.Persistent);
            if (Field == null || !Field.Ready || s == null) return;
            int n = s.ParticleCount;
            if (_fieldVersion == Field.Version && _particleVersion == s.ParticleVersion && _count == n && Base.IsCreated) return;
            if (Base.IsCreated && Base.Length < n) Base.Dispose();
            if (!Base.IsCreated) Base = new NativeArray<float>(Math.Max(16, n + n / 4), Allocator.Persistent);
            var rest = new NativeArray<Vec3>(n, Allocator.TempJob, NativeArrayOptions.UninitializedMemory);
            NativeArray<Vec3>.Copy(s.RestPositions, 0, rest, 0, n);
            new BaseJob { Rest = rest, Base = Base, Dist = Field.Dist, Origin = Field.Origin, Dims = Field.Dims, Cell = Field.Cell, SimToWorld = simToWorld }.Schedule(n, 256).Complete();
            rest.Dispose();
            _fieldVersion = Field.Version; _particleVersion = s.ParticleVersion; _count = n;
        }

        public void Dispose()
        {
            if (Base.IsCreated) Base.Dispose();
            if (Stats.IsCreated) Stats.Dispose();
        }

        [BurstCompile]
        struct BaseJob : IJobParallelFor
        {
            [ReadOnly] public NativeArray<Vec3> Rest;
            public NativeArray<float> Base;
            [ReadOnly] public NativeArray<float> Dist;
            public float3 Origin;
            public int3 Dims;
            public float Cell;
            public float4x4 SimToWorld;

            public void Execute(int i)
            {
                Vec3 r = Rest[i];
                float3 w = math.transform(SimToWorld, new float3(r.x, r.y, r.z));
                Base[i] = StaticDistanceField.Sample(Dist, Origin, Dims, Cell, w, out float d) ? math.max(0f, -d) : 0f;
            }
        }
    }

    /// <summary>
    /// Substep, after the collision with the shapes: every free particle deeper in the static field than it lay as built
    /// (and Tolerance) is moved out along the field's gradient, at most MaxStep (the velocity update after takes the move).
    /// </summary>
    [BurstCompile]
    public struct FieldConstraintJob : IJobParallelFor
    {
        public NativeArray<Vec3> Positions;
        [ReadOnly] public NativeArray<float> InvMass;
        [ReadOnly] public NativeArray<float> Base;
        [ReadOnly] public NativeArray<float> Dist;
        [NativeDisableParallelForRestriction] public NativeArray<int> Stats;
        public float3 Origin;
        public int3 Dims;
        public float Cell, Tolerance, MaxStep;
        public float4x4 SimToWorld, WorldToSim;

        public unsafe void Execute(int i)
        {
            if (InvMass[i] <= 0f || i >= Base.Length) return;
            Vec3 p = Positions[i];
            float3 w = math.transform(SimToWorld, new float3(p.x, p.y, p.z));
            if (!StaticDistanceField.SampleGradient(Dist, Origin, Dims, Cell, w, out float d, out float3 g)) return;
            float limit = -(Base[i] + Tolerance);
            if (d >= limit) return;
            float gl = math.length(g);
            if (gl < 1e-4f) return;
            float move = math.min(limit - d, MaxStep);
            w += g / gl * move;
            float3 s = math.transform(WorldToSim, w);
            Positions[i] = new Vec3(s.x, s.y, s.z);
            Interlocked.Increment(ref UnsafeUtility.ArrayElementAsRef<int>(Stats.GetUnsafePtr(), 0));
        }
    }
}
