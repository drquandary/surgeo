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
        /// <summary>
        /// Beyond the band, a cube takes the sign carried along the grid lines and a chamfer distance (true), or counts as
        /// gas, Band out (false: the lining's field, where the band reaches as far behind it as a particle is put out).
        /// </summary>
        public bool CarryInside = true;
        public float3 Origin;
        public int3 Dims;
        /// <summary>The field the solver reads; a build in the background fills another and they are swapped when it is done.</summary>
        public NativeArray<float> Dist;
        public bool Ready => Dist.IsCreated;
        public string Size => Dims.x + " x " + Dims.y + " x " + Dims.z;
        public Bounds Box { get; private set; }
        public int TriangleCount { get; private set; }
        public double BuildMilliseconds { get; private set; }
        /// <summary>Goes up with every finished build.</summary>
        public int Version { get; private set; }
        /// <summary>A build is running in the background (see <see cref="Finish"/>).</summary>
        public bool Busy { get; private set; }

        NativeArray<float> _next;
        NativeArray<long> _best;
        NativeArray<float3> _tri, _front;
        float3 _nextOrigin;
        int3 _nextDims;
        Bounds _nextBox;
        int _nextTris;
        long _started;
        JobHandle _job;

        public void Dispose()
        {
            if (Busy) { _job.Complete(); Busy = false; }
            if (Dist.IsCreated) Dist.Dispose();
            if (_next.IsCreated) _next.Dispose();
            if (_best.IsCreated) _best.Dispose();
            if (_tri.IsCreated) _tri.Dispose();
            if (_front.IsCreated) _front.Dispose();
        }

        static void Ensure<T>(ref NativeArray<T> a, int count) where T : struct
        {
            if (a.IsCreated && a.Length == count) return;
            if (a.IsCreated) a.Dispose();
            a = new NativeArray<T>(count, Allocator.Persistent, NativeArrayOptions.UninitializedMemory);
        }

        static void Grow<T>(ref NativeArray<T> a, int count) where T : struct
        {
            if (a.IsCreated && a.Length >= count) return;
            if (a.IsCreated) a.Dispose();
            a = new NativeArray<T>(Math.Max(16, count + count / 4), Allocator.Persistent, NativeArrayOptions.UninitializedMemory);
        }

        /// <summary>Builds the field in box from world triangles (three corners a triangle, each one's unit front toward the gas), waiting for it.</summary>
        public void Build(List<Vector3> corners, List<Vector3> fronts, Bounds box)
        {
            Schedule(corners, fronts, box);
            Finish(true);
        }

        /// <summary>
        /// Starts a build in the background (any running one is finished first); the field read until <see cref="Finish"/>
        /// swaps it in is the last one built. The triangles are copied, so the lists may change after.
        /// </summary>
        public void Schedule(List<Vector3> corners, List<Vector3> fronts, Bounds box)
        {
            if (Busy) Finish(true);
            _started = System.Diagnostics.Stopwatch.GetTimestamp();
            _nextBox = box;
            _nextOrigin = (float3)box.min;
            _nextDims = (int3)math.ceil((float3)box.size / Cell) + 1;
            int count = _nextDims.x * _nextDims.y * _nextDims.z;
            int tris = Math.Min(fronts.Count, corners.Count / 3);
            _nextTris = tris;
            Grow(ref _tri, Math.Max(3, tris * 3));
            Grow(ref _front, Math.Max(1, tris));
            for (int t = 0; t < tris; t++)
            {
                _tri[3 * t] = corners[3 * t]; _tri[3 * t + 1] = corners[3 * t + 1]; _tri[3 * t + 2] = corners[3 * t + 2];
                _front[t] = fronts[t];
            }
            Ensure(ref _best, count);
            Ensure(ref _next, count);
            JobHandle h = new FillLongJob { Values = _best, Value = long.MaxValue }.Schedule(count, 4096);
            h = new SplatJob { Tri = _tri, Best = _best, Origin = _nextOrigin, Dims = _nextDims, Cell = Cell, Band = Band }.Schedule(tris, 8, h);
            h = new SignJob { Tri = _tri, Front = _front, Best = _best, Dist = _next, Origin = _nextOrigin, Dims = _nextDims, Cell = Cell }.Schedule(count, 4096, h);
            if (CarryInside) h = new CarryJob { Dist = _next, Dims = _nextDims, Band = Band, Cell = Cell }.Schedule(h);
            else h = new GasBeyondJob { Dist = _next, Band = Band }.Schedule(count, 4096, h);
            _job = h;
            Busy = true;
            JobHandle.ScheduleBatchedJobs();
        }

        /// <summary>
        /// Swaps in a build done in the background (waiting for it when wait); true when one was swapped in. Call it only
        /// while no solver job reads <see cref="Dist"/> (they are all done by LateUpdate).
        /// </summary>
        public bool Finish(bool wait)
        {
            if (!Busy) return false;
            if (!wait && !_job.IsCompleted) return false;
            _job.Complete();
            Busy = false;
            (Dist, _next) = (_next, Dist);
            Origin = _nextOrigin; Dims = _nextDims; Box = _nextBox; TriangleCount = _nextTris;
            Version++;
            BuildMilliseconds = (System.Diagnostics.Stopwatch.GetTimestamp() - _started) * 1000.0 / System.Diagnostics.Stopwatch.Frequency;
            return true;
        }

        /// <summary>The field's value at a world point (from the main thread); false outside it or not built.</summary>
        public bool SampleAt(Vector3 w, out float d)
        {
            d = 0f;
            return Ready && Sample(Dist, Origin, Dims, Cell, w, out d);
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
        struct GasBeyondJob : IJobParallelFor
        {
            public NativeArray<float> Dist;
            public float Band;
            public void Execute(int i) { if (math.isnan(Dist[i])) Dist[i] = Band; }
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

        /// <summary>
        /// The cubes beyond the band: the sign of the last banded cube along x, then y, then z, each way (none: gas), and
        /// as size a chamfer distance (the nearest banded cube's size and a cube a step, two sweeps over the six
        /// neighbours). (Flat at the band, Band beyond it, the field had no gradient there: a particle more than the band
        /// deep was never moved out, the cystic artery stayed 9.5 mm behind the lining, p14.)
        /// </summary>
        [BurstCompile]
        struct CarryJob : IJob
        {
            public NativeArray<float> Dist;
            public int3 Dims;
            public float Band;
            public float Cell;

            const float Far = 1e3f;

            public void Execute()
            {
                int sx = 1, sy = Dims.x, sz = Dims.x * Dims.y;
                // A cube carries only a known sign (a banded cube's, or one carried in an earlier sweep); the unknown stay
                // NaN. A carried cube is marked Far with its sign (its size comes from the sweeps after).
                for (int z = 0; z < Dims.z; z++) for (int y = 0; y < Dims.y; y++) Line(y * sy + z * sz, sx, Dims.x);
                for (int z = 0; z < Dims.z; z++) for (int x = 0; x < Dims.x; x++) Line(x + z * sz, sy, Dims.y);
                for (int y = 0; y < Dims.y; y++) for (int x = 0; x < Dims.x; x++) Line(x + y * sy, sz, Dims.z);
                for (int i = 0; i < Dist.Length; i++) if (math.isnan(Dist[i])) Dist[i] = Far;
                for (int z = 0; z < Dims.z; z++)
                    for (int y = 0; y < Dims.y; y++)
                        for (int x = 0; x < Dims.x; x++)
                        {
                            int i = x + y * sy + z * sz;
                            float v = Dist[i];
                            if (math.abs(v) < Far) continue;
                            float m = Far;
                            if (x > 0) m = math.min(m, Size(Dist[i - sx]) + Cell);
                            if (y > 0) m = math.min(m, Size(Dist[i - sy]) + Cell);
                            if (z > 0) m = math.min(m, Size(Dist[i - sz]) + Cell);
                            if (m < Far) Dist[i] = v < 0f ? -m - Far : m + Far; // still marked (Far more) for the way back
                        }
                for (int z = Dims.z - 1; z >= 0; z--)
                    for (int y = Dims.y - 1; y >= 0; y--)
                        for (int x = Dims.x - 1; x >= 0; x--)
                        {
                            int i = x + y * sy + z * sz;
                            float v = Dist[i];
                            if (math.abs(v) < Far) continue;
                            float m = math.abs(v) - Far;
                            if (m <= 0f) m = Far;
                            if (x < Dims.x - 1) m = math.min(m, Size(Dist[i + sx]) + Cell);
                            if (y < Dims.y - 1) m = math.min(m, Size(Dist[i + sy]) + Cell);
                            if (z < Dims.z - 1) m = math.min(m, Size(Dist[i + sz]) + Cell);
                            m = math.max(m, Band);
                            Dist[i] = v < 0f ? -m : m;
                        }
            }

            /// <summary>A cube's size: banded or swept back, as it is; still marked, less the mark.</summary>
            static float Size(float v)
            {
                float a = math.abs(v);
                return a < Far ? a : (a - Far > 0f ? a - Far : Far);
            }

            void Line(int start, int stride, int length)
            {
                float carry = float.NaN;
                for (int k = 0; k < length; k++)
                {
                    int i = start + k * stride;
                    float v = Dist[i];
                    if (!math.isnan(v)) { carry = v < 0f ? -Far : Far; continue; }
                    if (!math.isnan(carry)) Dist[i] = carry;
                }
                carry = float.NaN;
                for (int k = length - 1; k >= 0; k--)
                {
                    int i = start + k * stride;
                    float v = Dist[i];
                    if (!math.isnan(v)) { carry = v < 0f ? -Far : Far; continue; }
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
        /// <summary>
        /// Each particle's depth in the field at its rest place, taken from the first field it meets and kept when the
        /// field is built again (built again after the organs moved, the depths there are of moved organs: suspected to
        /// have let particles be held in or pushed by them).
        /// </summary>
        public NativeArray<float> Base;
        int _count;
        public Matrix4x4 SimToWorld, WorldToSim;
        /// <summary>Particles moved out of the field in the last step (all substeps), and the most (m) one moved in a substep.</summary>
        public NativeArray<int> Stats;

        public bool Active => Enabled && Field != null && Field.Ready && Base.IsCreated && _count > 0;
        /// <summary>The particles with an as built depth.</summary>
        public int Count => _count;

        /// <summary>Takes the as built depths of the particles that have none yet (all, the first time; those added since, after).</summary>
        public void Refresh(SoftBodyState s, Matrix4x4 simToWorld, Matrix4x4 worldToSim)
        {
            SimToWorld = simToWorld; WorldToSim = worldToSim;
            if (!Stats.IsCreated) Stats = new NativeArray<int>(2, Allocator.Persistent);
            if (Field == null || !Field.Ready || s == null) return;
            int n = s.ParticleCount;
            if (n < _count) _count = n;
            if (_count == n && Base.IsCreated) return;
            if (!Base.IsCreated || Base.Length < n)
            {
                var grown = new NativeArray<float>(Math.Max(16, n + n / 4), Allocator.Persistent);
                if (Base.IsCreated) { NativeArray<float>.Copy(Base, 0, grown, 0, _count); Base.Dispose(); }
                Base = grown;
            }
            int from = _count, add = n - from;
            var rest = new NativeArray<Vec3>(add, Allocator.TempJob, NativeArrayOptions.UninitializedMemory);
            NativeArray<Vec3>.Copy(s.RestPositions, from, rest, 0, add);
            new BaseJob { Rest = rest, From = from, Base = Base, Dist = Field.Dist, Origin = Field.Origin, Dims = Field.Dims, Cell = Field.Cell, SimToWorld = simToWorld }.Schedule(add, 256).Complete();
            rest.Dispose();
            _count = n;
        }

        /// <summary>
        /// Puts a world place (a hold's target on particle i) out of the field to no deeper than the particle's as built
        /// depth less extra, along the gradient (up to 6 rounds); true when it moved it. From the main thread, no solver
        /// job running.
        /// </summary>
        public bool Place(int i, ref Vector3 world, float extra)
        {
            if (!Active || i < 0 || i >= _count) return false;
            float limit = -(Base[i] + Tolerance);
            float3 w = world;
            bool moved = false;
            for (int round = 0; round < 6; round++)
            {
                if (!StaticDistanceField.SampleGradient(Field.Dist, Field.Origin, Field.Dims, Field.Cell, w, out float d, out float3 g)) break;
                if (d >= limit) break;
                float gl = math.length(g);
                if (gl < 1e-4f) break;
                w += g / gl * (limit - d + extra);
                moved = true;
            }
            if (moved) world = w;
            return moved;
        }

        /// <summary>
        /// A look from the main thread (no solver job running): the particles deeper in the field than their as built
        /// depth and 3 mm, the most, and of them those with no mass the field leaves (pinned or kinematic).
        /// </summary>
        public (int deep, float most, int pinned) Look(SoftBodyState s) => Look(s, out _, out _);

        /// <summary>As Look, and the deepest particle in the field whatever its as built depth (m) and that depth.</summary>
        public (int deep, float most, int pinned) Look(SoftBodyState s, out float rawMost, out float rawBase)
        {
            rawMost = 0f; rawBase = 0f;
            if (!Active || s == null) return (0, 0f, 0);
            int n = Math.Min(s.ParticleCount, _count), deep = 0, pinned = 0;
            float most = 0f;
            for (int i = 0; i < n; i++)
            {
                Vec3 p = s.Positions[i];
                float3 w = math.transform((float4x4)SimToWorld, new float3(p.x, p.y, p.z));
                if (!StaticDistanceField.Sample(Field.Dist, Field.Origin, Field.Dims, Field.Cell, w, out float d)) continue;
                if (-d > rawMost) { rawMost = -d; rawBase = Base[i]; }
                float excess = -d - Base[i];
                if (excess <= 0.003f) continue;
                deep++;
                most = math.max(most, excess);
                if (s.InvMass[i] <= 0f) pinned++;
            }
            return (deep, most, pinned);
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
            public int From;
            [NativeDisableParallelForRestriction] public NativeArray<float> Base;
            [ReadOnly] public NativeArray<float> Dist;
            public float3 Origin;
            public int3 Dims;
            public float Cell;
            public float4x4 SimToWorld;

            public void Execute(int i)
            {
                Vec3 r = Rest[i];
                float3 w = math.transform(SimToWorld, new float3(r.x, r.y, r.z));
                Base[From + i] = StaticDistanceField.Sample(Dist, Origin, Dims, Cell, w, out float d) ? math.max(0f, -d) : 0f;
            }
        }
    }

    /// <summary>
    /// Many world places (the hold guard's targets, and their particles' places) put out of static fields at once in Burst,
    /// as <see cref="StaticFieldBinding.Place"/> does one: Begin, Set each, Place for each field, then read them back.
    /// </summary>
    public sealed class StaticFieldPlaces : IDisposable
    {
        NativeArray<int> _particle;
        NativeArray<float3> _target, _was, _here;
        NativeArray<byte> _targetMoved, _hereMoved;
        int _n;

        static void Grow<T>(ref NativeArray<T> a, int count) where T : struct
        {
            if (a.IsCreated && a.Length >= count) return;
            if (a.IsCreated) a.Dispose();
            a = new NativeArray<T>(Math.Max(64, count + count / 2), Allocator.Persistent, NativeArrayOptions.UninitializedMemory);
        }

        public void Begin(int n)
        {
            _n = n;
            Grow(ref _particle, n); Grow(ref _target, n); Grow(ref _was, n); Grow(ref _here, n); Grow(ref _targetMoved, n); Grow(ref _hereMoved, n);
        }

        public void Set(int i, int particle, Vector3 target, Vector3 here)
        {
            _particle[i] = particle; _target[i] = target; _was[i] = target; _here[i] = here; _targetMoved[i] = 0; _hereMoved[i] = 0;
        }

        /// <summary>Puts the targets (extra farther) and, when here, the particles' places (no extra) out of the binding's field.</summary>
        public void Place(StaticFieldBinding b, float extra, bool here)
        {
            if (b == null || !b.Active || _n == 0) return;
            var job = new PlaceJob { Particle = _particle, Points = _target, Moved = _targetMoved, Base = b.Base, Count = b.Count, Dist = b.Field.Dist, Origin = b.Field.Origin, Dims = b.Field.Dims, Cell = b.Field.Cell, Tolerance = b.Tolerance, Extra = extra };
            JobHandle h = job.Schedule(_n, 64);
            if (here)
            {
                job.Points = _here; job.Moved = _hereMoved; job.Extra = 0f;
                h = job.Schedule(_n, 64, h);
            }
            h.Complete();
        }

        public bool TargetMoved(int i, out Vector3 target, out Vector3 was)
        {
            target = _target[i]; was = _was[i];
            return _targetMoved[i] != 0;
        }

        public bool HereMoved(int i, out Vector3 here)
        {
            here = _here[i];
            return _hereMoved[i] != 0;
        }

        public void Dispose()
        {
            if (_particle.IsCreated) _particle.Dispose();
            if (_target.IsCreated) _target.Dispose();
            if (_was.IsCreated) _was.Dispose();
            if (_here.IsCreated) _here.Dispose();
            if (_targetMoved.IsCreated) _targetMoved.Dispose();
            if (_hereMoved.IsCreated) _hereMoved.Dispose();
        }

        [BurstCompile]
        struct PlaceJob : IJobParallelFor
        {
            [ReadOnly] public NativeArray<int> Particle;
            public NativeArray<float3> Points;
            public NativeArray<byte> Moved;
            [ReadOnly] public NativeArray<float> Base;
            [ReadOnly] public NativeArray<float> Dist;
            public int Count;
            public float3 Origin;
            public int3 Dims;
            public float Cell, Tolerance, Extra;

            public void Execute(int i)
            {
                int q = Particle[i];
                if (q < 0 || q >= Count) return;
                float limit = -(Base[q] + Tolerance);
                float3 w = Points[i];
                bool moved = false;
                for (int round = 0; round < 6; round++)
                {
                    if (!StaticDistanceField.SampleGradient(Dist, Origin, Dims, Cell, w, out float d, out float3 g)) break;
                    if (d >= limit) break;
                    float gl = math.length(g);
                    if (gl < 1e-4f) break;
                    w += g / gl * (limit - d + Extra);
                    moved = true;
                }
                if (moved) { Points[i] = w; Moved[i] = 1; }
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
