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
        /// <summary>
        /// A build in the background splits its parallel jobs into at most this many parts (0: as many as the work allows),
        /// so it keeps at most this many job workers (with all of them, the rigid physics waited 80 to 680 ms a frame and
        /// the soft body chains 30 to 45 ms, p87 and p88, steps 15 and 17; suspected: their jobs queued behind the build's).
        /// A build waited for (Build) uses them all.
        /// </summary>
        public int BackgroundWorkers;
        int _limit;
        int Batch(int n, int batch) => _limit > 0 ? Math.Max(batch, (n + _limit - 1) / _limit) : batch;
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
        public bool Busy { get => _busy; private set { if (value != _busy) Building += value ? 1 : -1; _busy = value; } }
        bool _busy;
        /// <summary>How many fields are building in the background now (for the long frame log: suspected to keep the job workers from PhysX).</summary>
        public static int Building { get; private set; }

        NativeArray<float> _next;
        NativeArray<long> _best;
        NativeArray<float3> _tri, _front, _vertexNormal;
        NativeArray<int> _ids;
        int _nextVertices;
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
            if (_vertexNormal.IsCreated) _vertexNormal.Dispose();
            if (_ids.IsCreated) _ids.Dispose();
            if (_mask.IsCreated) _mask.Dispose();
            if (_blocks.IsCreated) _blocks.Dispose();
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
        public void Build(List<Vector3> corners, List<Vector3> fronts, Bounds box, List<int> ids = null, int vertices = 0)
        {
            int keep = BackgroundWorkers;
            BackgroundWorkers = 0;
            try { Schedule(corners, fronts, box, ids, vertices); }
            finally { BackgroundWorkers = keep; }
            Finish(true);
        }

        /// <summary>
        /// Starts a build in the background (any running one is finished first); the field read until <see cref="Finish"/>
        /// swaps it in is the last one built. The triangles are copied, so the lists may change after.
        /// </summary>
        /// <remarks>
        /// With ids (each corner's vertex, numbered over the meshes, vertices of them in all), a cube whose nearest point is
        /// on a triangle's edge or corner takes its sign from the normals there (each vertex's: its triangles' fronts by
        /// their angles, as Baerentzen's pseudo normal): by the one triangle's front alone, a point beside a fold's edge
        /// read on the wrong side (the lining field read 6.9 mm in front where the probe, which sums the normals there,
        /// read 6.9 mm behind: the cystic artery, p19 and p20, step 8; suspected the cause).
        /// </remarks>
        public void Schedule(List<Vector3> corners, List<Vector3> fronts, Bounds box, List<int> ids = null, int vertices = 0)
        {
            if (Busy) Finish(true);
            _started = System.Diagnostics.Stopwatch.GetTimestamp();
            _nextBox = box;
            _nextOrigin = (float3)box.min;
            _nextDims = (int3)math.ceil((float3)box.size / Cell) + 1;
            int count = _nextDims.x * _nextDims.y * _nextDims.z;
            bool normals = LoadTriangles(corners, fronts, ids, vertices, out int tris);
            Ensure(ref _best, count);
            Ensure(ref _next, count);
            _limit = BackgroundWorkers;
            JobHandle h = new FillLongJob { Values = _best, Value = long.MaxValue }.Schedule(count, Batch(count, 4096));
            if (!_blocks.IsCreated) Grow(ref _blocks, 1);
            if (!_mask.IsCreated) Ensure(ref _mask, 1);
            var all = new Cells { Dims = _nextDims, Blocks = _blocks, UseBlocks = false };
            h = new SplatJob { Tri = _tri, Best = _best, Origin = _nextOrigin, Dims = _nextDims, Cell = Cell, Band = Band, RLo = 0, RHi = _nextDims - 1, Mask = _mask, UseMask = false }.Schedule(tris, Batch(tris, 8), h);
            if (normals) h = new NormalJob { Tri = _tri, Front = _front, Ids = _ids, Normal = _vertexNormal, Tris = tris, Vertices = vertices }.Schedule(h);
            h = new SignJob { Tri = _tri, Front = _front, Best = _best, Dist = _next, Origin = _nextOrigin, Dims = _nextDims, Cell = Cell, Ids = _ids, Normal = _vertexNormal, Normals = normals, At = all }.Schedule(count, Batch(count, 4096), h);
            if (CarryInside) h = new CarryJob { Dist = _next, Dims = _nextDims, Band = Band, Cell = Cell }.Schedule(h);
            else h = new GasBeyondJob { Dist = _next, Band = Band, At = all }.Schedule(count, Batch(count, 4096), h);
            _job = h;
            _scheduledFrame = Time.frameCount;
            Busy = true;
            JobHandle.ScheduleBatchedJobs();
        }

        /// <summary>
        /// Starts a build in the background of the grid round box whose cubes another job fills (schedule gets the array
        /// to fill, the grid's origin, size and cube, and the most job workers to use, and returns its job): the baked
        /// anatomy's (<see cref="BakedAnatomy.Compose"/>), in place of the triangles'. Swapped in by <see cref="Finish"/>.
        /// </summary>
        public void ScheduleWith(Bounds box, Func<NativeArray<float>, float3, int3, float, int, JobHandle> schedule)
        {
            if (Busy) Finish(true);
            _started = System.Diagnostics.Stopwatch.GetTimestamp();
            _nextBox = box;
            _nextOrigin = (float3)box.min;
            _nextDims = (int3)math.ceil((float3)box.size / Cell) + 1;
            Ensure(ref _next, _nextDims.x * _nextDims.y * _nextDims.z);
            _nextTris = 0;
            _job = schedule(_next, _nextOrigin, _nextDims, Cell, BackgroundWorkers);
            _scheduledFrame = Time.frameCount;
            Busy = true;
            JobHandle.ScheduleBatchedJobs();
        }

        /// <summary>
        /// Builds again only the blocks of Block cubes within Band of the boxes (world: the moved triangles' old and new
        /// places), on the same grid, from the triangles as they are now; the rest is copied from the field read now. For
        /// a mesh whose changes are small and few (the lining's dents). A whole build when the grid is not made yet, or for
        /// a field that carries its sign inside (the organs').
        /// </summary>
        /// <remarks>
        /// The whole lining field built again as its dents changed took about 185 ms of the job threads a time and the
        /// frames 25 ms more (p26, steps 10 and 12); one box round every moved triangle was still 340,299 of 727,090 cubes
        /// (p27, step 10).
        /// </remarks>
        public void ScheduleBlocks(List<Vector3> corners, List<Vector3> fronts, List<Bounds> moved, List<int> ids = null, int vertices = 0)
        {
            if (Busy) Finish(true);
            if (!Ready || CarryInside || Dist.Length != Dims.x * Dims.y * Dims.z) { Schedule(corners, fronts, Box, ids, vertices); return; }
            _started = System.Diagnostics.Stopwatch.GetTimestamp();
            _nextBox = Box; _nextOrigin = Origin; _nextDims = Dims;
            int count = Dims.x * Dims.y * Dims.z;
            int3 bd = (Dims + Block - 1) / Block;
            int bcount = bd.x * bd.y * bd.z;
            Ensure(ref _mask, bcount);
            unsafe { UnsafeUtility.MemClear(_mask.GetUnsafePtr(), bcount); }
            _blockList.Clear();
            float reach = Band + Cell;
            foreach (Bounds b in moved)
            {
                int3 lo = math.max((int3)math.floor(((float3)b.min - reach - Origin) / Cell) / Block, 0);
                int3 hi = math.min((int3)math.floor(((float3)b.max + reach - Origin) / Cell) / Block, bd - 1);
                for (int z = lo.z; z <= hi.z; z++)
                    for (int y = lo.y; y <= hi.y; y++)
                        for (int x = lo.x; x <= hi.x; x++)
                        {
                            int i = x + y * bd.x + z * bd.x * bd.y;
                            if (_mask[i] != 0) continue;
                            _mask[i] = 1;
                            _blockList.Add(new int3(x, y, z) * Block);
                        }
            }
            if (_blockList.Count == 0) return;
            Grow(ref _blocks, _blockList.Count);
            for (int k = 0; k < _blockList.Count; k++) _blocks[k] = _blockList[k];
            int rcount = _blockList.Count * Block * Block * Block;
            bool normals = LoadTriangles(corners, fronts, ids, vertices, out int tris);
            Ensure(ref _best, count);
            Ensure(ref _next, count);
            var cells = new Cells { Dims = Dims, Blocks = _blocks, UseBlocks = true };
            _limit = BackgroundWorkers;
            JobHandle h = new CopyJob { From = Dist, To = _next }.Schedule(count, Batch(count, 16384));
            h = JobHandle.CombineDependencies(h, new FillRegionJob { Values = _best, Value = long.MaxValue, At = cells }.Schedule(rcount, Batch(rcount, 4096)));
            h = new SplatJob { Tri = _tri, Best = _best, Origin = Origin, Dims = Dims, Cell = Cell, Band = Band, RLo = 0, RHi = Dims - 1, Mask = _mask, BDims = bd, UseMask = true }.Schedule(tris, Batch(tris, 64), h);
            if (normals) h = new NormalJob { Tri = _tri, Front = _front, Ids = _ids, Normal = _vertexNormal, Tris = tris, Vertices = vertices }.Schedule(h);
            h = new SignJob { Tri = _tri, Front = _front, Best = _best, Dist = _next, Origin = Origin, Dims = Dims, Cell = Cell, Ids = _ids, Normal = _vertexNormal, Normals = normals, At = cells }.Schedule(rcount, Batch(rcount, 4096), h);
            h = new GasBeyondJob { Dist = _next, Band = Band, At = cells }.Schedule(rcount, Batch(rcount, 4096), h);
            _job = h;
            _scheduledFrame = Time.frameCount;
            Busy = true;
            RegionCubes = rcount;
            JobHandle.ScheduleBatchedJobs();
        }

        public const int Block = 8;
        NativeArray<byte> _mask;
        NativeArray<int3> _blocks;
        readonly List<int3> _blockList = new List<int3>();
        Vector3[] _cornerBuf = new Vector3[0], _frontBuf = new Vector3[0];
        int[] _idBuf = new int[0];

        /// <summary>The triangles (and their corners' vertex ids) copied in; true when vertex normals are to be made.</summary>
        bool LoadTriangles(List<Vector3> corners, List<Vector3> fronts, List<int> ids, int vertices, out int tris)
        {
            tris = Math.Min(fronts.Count, corners.Count / 3);
            _nextTris = tris;
            Grow(ref _tri, Math.Max(3, tris * 3));
            Grow(ref _front, Math.Max(1, tris));
            // Copied as blocks (one by one through the arrays' indexers the lining's copy was most of 15.8 ms a build on the
            // main thread, p27, step 10).
            if (_cornerBuf.Length < 3 * tris) _cornerBuf = new Vector3[3 * tris + 3 * tris / 4];
            if (_frontBuf.Length < tris) _frontBuf = new Vector3[tris + tris / 4];
            corners.CopyTo(0, _cornerBuf, 0, 3 * tris);
            fronts.CopyTo(0, _frontBuf, 0, tris);
            NativeArray<Vector3>.Copy(_cornerBuf, 0, _tri.Reinterpret<Vector3>(), 0, 3 * tris);
            NativeArray<Vector3>.Copy(_frontBuf, 0, _front.Reinterpret<Vector3>(), 0, tris);
            bool normals = ids != null && ids.Count >= 3 * tris && vertices > 0;
            _nextVertices = normals ? vertices : 0;
            if (normals)
            {
                Grow(ref _ids, Math.Max(3, tris * 3));
                Grow(ref _vertexNormal, vertices);
                if (_idBuf.Length < 3 * tris) _idBuf = new int[3 * tris + 3 * tris / 4];
                ids.CopyTo(0, _idBuf, 0, 3 * tris);
                NativeArray<int>.Copy(_idBuf, 0, _ids, 0, 3 * tris);
            }
            else { Grow(ref _ids, 3); Grow(ref _vertexNormal, 1); }
            return normals;
        }

        /// <summary>The cubes a job looks at: every one of the grid, or Block cubes a side from each of Blocks.</summary>
        public struct Cells
        {
            public int3 Dims;
            [ReadOnly] public NativeArray<int3> Blocks;
            public bool UseBlocks;

            /// <summary>The grid index of the job's k-th cube, or -1 past the grid's edge.</summary>
            public int Index(int k)
            {
                if (!UseBlocks) return k;
                int3 c = Blocks[k / (Block * Block * Block)];
                int l = k % (Block * Block * Block);
                c += new int3(l % Block, (l / Block) % Block, l / (Block * Block));
                if (math.any(c >= Dims)) return -1;
                return c.x + c.y * Dims.x + c.z * Dims.x * Dims.y;
            }
        }

        /// <summary>The cubes the last region build looked at.</summary>
        public int RegionCubes { get; private set; }

        /// <summary>Frames after it began that a build in the background is swapped in (0: as soon as it is done).</summary>
        public int FinishFrames;
        int _scheduledFrame;

        /// <summary>
        /// Swaps in a build done in the background (waiting for it when wait); true when one was swapped in. Call it only
        /// while no solver job reads <see cref="Dist"/> (they are all done by LateUpdate).
        /// </summary>
        public bool Finish(bool wait)
        {
            if (!Busy) return false;
            // With FinishFrames a build in the background is swapped in that many frames after it began, waited for then
            // if not done, and not before (the frame it is used from no longer depends on the job threads' timing).
            if (!wait && FinishFrames > 0)
            {
                if (Time.frameCount - _scheduledFrame < FinishFrames) return false;
                wait = true;
            }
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
            => SampleGradient(dist, origin, dims, cell, w, out d, out grad, out _);

        /// <summary>
        /// As above; where the gradient is over SeamGradient long the cubes round the point change sign with no surface
        /// between them (a sign seam: two parts of a surface that disagree on its side, or the gas set beyond the lining's
        /// band next to a cube behind it), and the value and the way out are taken from the unsigned distance instead, with
        /// the sign of the nearest cube (seam true). At a seam the signed gradient pointed along it or deeper: the gall
        /// bladder lay 12 to 14 mm behind the lining, the lining field's gradient 2.5 to 7.3 long there, and was not moved
        /// out (p36, steps 9 to 12).
        /// </summary>
        public static bool SampleGradient(in NativeArray<float> dist, float3 origin, int3 dims, float cell, float3 w, out float d, out float3 grad, out bool seam)
        {
            grad = 0f;
            seam = false;
            if (!Sample(dist, origin, dims, cell, w, out d)) return false;
            float e = 0.5f * cell;
            Sample(dist, origin, dims, cell, w + new float3(e, 0f, 0f), out float xp); Sample(dist, origin, dims, cell, w - new float3(e, 0f, 0f), out float xm);
            Sample(dist, origin, dims, cell, w + new float3(0f, e, 0f), out float yp); Sample(dist, origin, dims, cell, w - new float3(0f, e, 0f), out float ym);
            Sample(dist, origin, dims, cell, w + new float3(0f, 0f, e), out float zp); Sample(dist, origin, dims, cell, w - new float3(0f, 0f, e), out float zm);
            grad = new float3(xp - xm, yp - ym, zp - zm) / (2f * e);
            if (math.lengthsq(grad) <= SeamGradient * SeamGradient) return true;
            // The sign of the cube nearest the point, the size from the unsigned distance (continuous across a seam).
            float3 g = (w - origin) / cell;
            int3 near = math.clamp((int3)math.round(g), 0, dims - 1);
            float s = dist[near.x + near.y * dims.x + near.z * dims.x * dims.y] < 0f ? -1f : 1f;
            if (!SampleUnsigned(dist, origin, dims, cell, w, out float u)) return true;
            SampleUnsigned(dist, origin, dims, cell, w + new float3(e, 0f, 0f), out xp); SampleUnsigned(dist, origin, dims, cell, w - new float3(e, 0f, 0f), out xm);
            SampleUnsigned(dist, origin, dims, cell, w + new float3(0f, e, 0f), out yp); SampleUnsigned(dist, origin, dims, cell, w - new float3(0f, e, 0f), out ym);
            SampleUnsigned(dist, origin, dims, cell, w + new float3(0f, 0f, e), out zp); SampleUnsigned(dist, origin, dims, cell, w - new float3(0f, 0f, e), out zm);
            d = s * u;
            grad = s * new float3(xp - xm, yp - ym, zp - zm) / (2f * e);
            seam = true;
            return true;
        }

        /// <summary>A gradient longer than this (a distance field's is 1) is taken for a sign seam.</summary>
        public const float SeamGradient = 1.5f;

        /// <summary>Trilinear value of the cubes' unsigned distances at a world point; false outside the grid.</summary>
        public static bool SampleUnsigned(in NativeArray<float> dist, float3 origin, int3 dims, float cell, float3 w, out float d)
        {
            float3 g = (w - origin) / cell;
            int3 i0 = (int3)math.floor(g);
            d = 0f;
            if (math.any(i0 < 0) || math.any(i0 >= dims - 1)) return false;
            float3 f = g - i0;
            int sx = 1, sy = dims.x, sz = dims.x * dims.y;
            int b = i0.x + i0.y * sy + i0.z * sz;
            float c000 = math.abs(dist[b]), c100 = math.abs(dist[b + sx]), c010 = math.abs(dist[b + sy]), c110 = math.abs(dist[b + sx + sy]);
            float c001 = math.abs(dist[b + sz]), c101 = math.abs(dist[b + sx + sz]), c011 = math.abs(dist[b + sy + sz]), c111 = math.abs(dist[b + sx + sy + sz]);
            float c00 = math.lerp(c000, c100, f.x), c10 = math.lerp(c010, c110, f.x), c01 = math.lerp(c001, c101, f.x), c11 = math.lerp(c011, c111, f.x);
            d = math.lerp(math.lerp(c00, c10, f.y), math.lerp(c01, c11, f.y), f.z);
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
            [NativeDisableParallelForRestriction] public NativeArray<float> Dist;
            public float Band;
            public Cells At;
            public void Execute(int k)
            {
                int i = At.Index(k);
                if (i >= 0 && math.isnan(Dist[i])) Dist[i] = Band;
            }
        }

        [BurstCompile]
        struct FillRegionJob : IJobParallelFor
        {
            [NativeDisableParallelForRestriction] public NativeArray<long> Values;
            public long Value;
            public Cells At;
            public void Execute(int k)
            {
                int i = At.Index(k);
                if (i >= 0) Values[i] = Value;
            }
        }

        [BurstCompile]
        struct CopyJob : IJobParallelFor
        {
            [ReadOnly] public NativeArray<float> From;
            [WriteOnly] public NativeArray<float> To;
            public void Execute(int i) => To[i] = From[i];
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
            // Only the cubes from RLo to RHi, and with UseMask only those in blocks marked in Mask (BDims blocks of Block).
            public int3 RLo, RHi, BDims;
            [ReadOnly] public NativeArray<byte> Mask;
            public bool UseMask;

            public void Execute(int t)
            {
                float3 a = Tri[3 * t], b = Tri[3 * t + 1], c = Tri[3 * t + 2];
                float3 lo = math.min(a, math.min(b, c)) - Band, hi = math.max(a, math.max(b, c)) + Band;
                int3 i0 = math.max((int3)math.floor((lo - Origin) / Cell), RLo);
                int3 i1 = math.min((int3)math.ceil((hi - Origin) / Cell), RHi);
                if (math.any(i1 < i0)) return;
                if (UseMask)
                {
                    int3 b0 = i0 / Block, b1 = i1 / Block;
                    bool any = false;
                    for (int z = b0.z; z <= b1.z && !any; z++)
                        for (int y = b0.y; y <= b1.y && !any; y++)
                            for (int x = b0.x; x <= b1.x && !any; x++)
                                if (Mask[x + y * BDims.x + z * BDims.x * BDims.y] != 0) any = true;
                    if (!any) return;
                }
                long* best = (long*)Best.GetUnsafePtr();
                float band2 = Band * Band;
                for (int z = i0.z; z <= i1.z; z++)
                    for (int y = i0.y; y <= i1.y; y++)
                        for (int x = i0.x; x <= i1.x; x++)
                        {
                            if (UseMask && Mask[x / Block + (y / Block) * BDims.x + (z / Block) * BDims.x * BDims.y] == 0) continue;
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

        /// <summary>Each vertex's normal: the fronts of its triangles, each by its angle there.</summary>
        [BurstCompile]
        struct NormalJob : IJob
        {
            [ReadOnly] public NativeArray<float3> Tri;
            [ReadOnly] public NativeArray<float3> Front;
            [ReadOnly] public NativeArray<int> Ids;
            public NativeArray<float3> Normal;
            public int Tris, Vertices;

            public void Execute()
            {
                for (int v = 0; v < Vertices; v++) Normal[v] = 0f;
                for (int t = 0; t < Tris; t++)
                {
                    float3 a = Tri[3 * t], b = Tri[3 * t + 1], c = Tri[3 * t + 2], f = Front[t];
                    Normal[Ids[3 * t]] += f * Angle(b - a, c - a);
                    Normal[Ids[3 * t + 1]] += f * Angle(a - b, c - b);
                    Normal[Ids[3 * t + 2]] += f * Angle(a - c, b - c);
                }
            }

            static float Angle(float3 u, float3 v)
            {
                float l = math.length(u) * math.length(v);
                return l > 1e-20f ? math.acos(math.clamp(math.dot(u, v) / l, -1f, 1f)) : 0f;
            }
        }

        /// <summary>
        /// A banded cube: its distance signed by its nearest triangle's front, or where the nearest point is on an edge or a
        /// corner (with normals) by the vertex normals there; any other: NaN (filled by CarryJob).
        /// </summary>
        [BurstCompile]
        struct SignJob : IJobParallelFor
        {
            [ReadOnly] public NativeArray<float3> Tri;
            [ReadOnly] public NativeArray<float3> Front;
            [ReadOnly] public NativeArray<long> Best;
            [ReadOnly] public NativeArray<int> Ids;
            [ReadOnly] public NativeArray<float3> Normal;
            [NativeDisableParallelForRestriction] public NativeArray<float> Dist;
            public float3 Origin;
            public int3 Dims;
            public float Cell;
            public bool Normals;
            // The cubes looked at (the whole grid, or blocks built again).
            public Cells At;

            public void Execute(int k)
            {
                int i = At.Index(k);
                if (i < 0) return;
                int x = i % Dims.x, y = (i / Dims.x) % Dims.y, z = i / (Dims.x * Dims.y);
                long packed = Best[i];
                if (packed == long.MaxValue) { Dist[i] = float.NaN; return; }
                int t = (int)(packed & 0xFFFFFFFF);
                float3 p = Origin + new float3(x, y, z) * Cell;
                float3 a = Tri[3 * t], b = Tri[3 * t + 1], c = Tri[3 * t + 2];
                float3 q = ClosestOnTriangle(p, a, b, c);
                float d = math.length(p - q);
                float3 n = Front[t];
                if (Normals)
                {
                    // q's barycentric weights: on an edge or a corner (a weight about 0), the vertex normals there, weighted.
                    float3 v0 = b - a, v1 = c - a, v2 = q - a;
                    float d00 = math.dot(v0, v0), d01 = math.dot(v0, v1), d11 = math.dot(v1, v1), d20 = math.dot(v2, v0), d21 = math.dot(v2, v1);
                    float den = d00 * d11 - d01 * d01;
                    if (den > 1e-30f)
                    {
                        float wb = (d11 * d20 - d01 * d21) / den, wc = (d00 * d21 - d01 * d20) / den, wa = 1f - wb - wc;
                        const float edge = 1e-3f;
                        if (wa < edge || wb < edge || wc < edge)
                        {
                            float3 m = Normal[Ids[3 * t]] * math.max(wa, 0f) + Normal[Ids[3 * t + 1]] * math.max(wb, 0f) + Normal[Ids[3 * t + 2]] * math.max(wc, 0f);
                            if (math.lengthsq(m) > 1e-20f) n = m;
                        }
                    }
                }
                Dist[i] = math.dot(p - q, n) < 0f ? -d : d;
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

        /// <summary>The particle deepest in the field past its as built depth (-1 when none) and by how much (m); from the main thread.</summary>
        public int Deepest(SoftBodyState s, out float excess)
        {
            excess = 0f;
            if (!Active || s == null) return -1;
            int n = Math.Min(s.ParticleCount, _count), best = -1;
            for (int i = 0; i < n; i++)
            {
                Vec3 p = s.Positions[i];
                float3 w = math.transform((float4x4)SimToWorld, new float3(p.x, p.y, p.z));
                if (!StaticDistanceField.Sample(Field.Dist, Field.Origin, Field.Dims, Field.Cell, w, out float d)) continue;
                float e = -d - Base[i];
                if (e > excess) { excess = e; best = i; }
            }
            return best;
        }

        /// <summary>The field's value (m, negative inside) and gradient at a world point; false outside its grid.</summary>
        public bool At(Vector3 world, out float d, out Vector3 gradient)
        {
            d = 0f; gradient = Vector3.zero;
            if (Field == null || !Field.Ready) return false;
            if (!StaticDistanceField.SampleGradient(Field.Dist, Field.Origin, Field.Dims, Field.Cell, world, out d, out float3 g)) return false;
            gradient = g;
            return true;
        }

        /// <summary>Particle i's as built depth (m), 0 when it has none.</summary>
        public float BaseOf(int i) => Base.IsCreated && i >= 0 && i < _count ? Base[i] : 0f;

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
    /// Before the substeps (-surgeo-hold-project): every point hold's target that lies deeper in the static fields than its
    /// particle lay as built (and Tolerance) is put out of both, Extra farther, in a few rounds over the two fields, so no
    /// hold asks for a place the field jobs forbid. A target that had to go out farther than Far (an organ pushed over a
    /// bed, jaws closed into the liver) goes over to where its particle is, put out, fully at twice Far: the tissue slips
    /// instead of being sent far along the surface. Works on the solver's copy of the attachments, so the holds' owners
    /// keep the targets they set. In place of LapHoldGuard and its Restore, for every body bound to the fields. Holds of
    /// SkipOwners (a joined end's ties into its organ, a loop or clip) are left.
    /// Stats: [0] targets put out, [1] of them gone over to their particle, [2] left as asked, squeezed between the fields.
    /// </summary>
    [BurstCompile]
    public struct HoldTargetJob : IJobParallelFor
    {
        public NativeArray<AttachmentConstraintData> Attachments;
        [ReadOnly] public NativeArray<Vec3> Positions;
        [ReadOnly] public NativeArray<float> InvMass;
        [ReadOnly] public NativeArray<float> BaseA, DistA, BaseB, DistB;
        [NativeDisableParallelForRestriction] public NativeArray<int> Stats;
        public bool HasA, HasB;
        public float3 OriginA, OriginB;
        public int3 DimsA, DimsB;
        public float CellA, CellB, ToleranceA, ToleranceB, Extra, Far;
        public int Count;
        /// <summary>Holds of these owners (the first SkipCount) are left: they tie particles into the anatomy on purpose.</summary>
        [ReadOnly] public NativeArray<int> SkipOwners;
        public int SkipCount;
        /// <summary>Only holds at this compliance or stiffer are put out.</summary>
        public float StiffCompliance;
        public float4x4 SimToWorld, WorldToSim;

        public unsafe void Execute(int k)
        {
            AttachmentConstraintData a = Attachments[k];
            if (a.Mode != AttachmentMode.Point || a.Compliance > StiffCompliance) return;
            for (int t = 0; t < SkipCount; t++) if (SkipOwners[t] == a.Owner) return;
            int q = a.Particle;
            if (q < 0 || q >= Count || InvMass[q] <= 0f) return;
            float3 w = math.transform(SimToWorld, new float3(a.Target.x, a.Target.y, a.Target.z)), was = w;
            if (!Out(q, Extra, ref w)) return;
            // Still in one field after the rounds: squeezed between two whose ways out disagree (the ileocecal junction
            // between the colon and the lining). Put out of one, the target lands in the other and where it ends changes
            // from step to step; it is left as asked, and the field jobs keep the particle out.
            if (Inside(q, w))
            {
                Interlocked.Increment(ref UnsafeUtility.ArrayElementAsRef<int>(Stats.GetUnsafePtr(), 2));
                return;
            }
            float d = math.distance(w, was);
            if (Far > 0f && d > Far)
            {
                Vec3 p = Positions[q];
                float3 here = math.transform(SimToWorld, new float3(p.x, p.y, p.z));
                Out(q, 0f, ref here);
                w = math.lerp(w, here, math.saturate((d - Far) / Far));
                Interlocked.Increment(ref UnsafeUtility.ArrayElementAsRef<int>(Stats.GetUnsafePtr(), 1));
            }
            float3 s = math.transform(WorldToSim, w);
            a.Target = new Vec3(s.x, s.y, s.z);
            Attachments[k] = a;
            Interlocked.Increment(ref UnsafeUtility.ArrayElementAsRef<int>(Stats.GetUnsafePtr(), 0));
        }

        bool Out(int q, float extra, ref float3 w)
        {
            bool moved = false;
            for (int round = 0; round < 6; round++)
            {
                bool any = false;
                if (HasA && q < BaseA.Length && Push(DistA, OriginA, DimsA, CellA, -(BaseA[q] + ToleranceA), extra, ref w)) any = true;
                if (HasB && q < BaseB.Length && Push(DistB, OriginB, DimsB, CellB, -(BaseB[q] + ToleranceB), extra, ref w)) any = true;
                if (!any) break;
                moved = true;
            }
            return moved;
        }

        bool Inside(int q, float3 w)
        {
            float d;
            if (HasA && q < BaseA.Length && StaticDistanceField.Sample(DistA, OriginA, DimsA, CellA, w, out d) && d < -(BaseA[q] + ToleranceA) - 0.0005f) return true;
            if (HasB && q < BaseB.Length && StaticDistanceField.Sample(DistB, OriginB, DimsB, CellB, w, out d) && d < -(BaseB[q] + ToleranceB) - 0.0005f) return true;
            return false;
        }

        static bool Push(in NativeArray<float> dist, float3 origin, int3 dims, float cell, float limit, float extra, ref float3 w)
        {
            if (!StaticDistanceField.SampleGradient(dist, origin, dims, cell, w, out float d, out float3 g)) return false;
            if (d >= limit) return false;
            float gl = math.length(g);
            if (gl < 1e-4f) return false;
            w += g / gl * (limit - d + extra);
            return true;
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
            if (!StaticDistanceField.SampleGradient(Dist, Origin, Dims, Cell, w, out float d, out float3 g, out bool seam)) return;
            float limit = -(Base[i] + Tolerance);
            if (d >= limit) return;
            if (seam) Interlocked.Increment(ref UnsafeUtility.ArrayElementAsRef<int>(Stats.GetUnsafePtr(), 1));
            float gl = math.length(g);
            if (gl < 1e-4f) return;
            float move = math.min(limit - d, MaxStep);
            w += g / gl * move;
            float3 s = math.transform(WorldToSim, w);
            Positions[i] = new Vec3(s.x, s.y, s.z);
            Interlocked.Increment(ref UnsafeUtility.ArrayElementAsRef<int>(Stats.GetUnsafePtr(), 0));
        }
    }

    /// <summary>
    /// The two field jobs in one (-surgeo-lap-field-pair): where a particle is past its as built depth in both fields
    /// (the gall bladder's bed particles held between the liver and the lining, their ways out 105 to 114 degrees apart,
    /// p99 steps 9 to 13), the separate jobs each moved it at most MaxStep and the second undid much of the first, so it
    /// stayed 2.4 mm in the liver and 4.2 mm behind the lining; suspected to be why the gall bladder showed in segment V.
    /// Here it is moved out of one and then the other again, up to Rounds times, each move at most MaxStep. Both
    /// bindings are of the same body, so A's transforms serve both.
    /// </summary>
    [BurstCompile]
    public struct FieldPairJob : IJobParallelFor
    {
        public NativeArray<Vec3> Positions;
        [ReadOnly] public NativeArray<float> InvMass;
        [ReadOnly] public NativeArray<float> BaseA, DistA, BaseB, DistB;
        [NativeDisableParallelForRestriction] public NativeArray<int> StatsA, StatsB;
        public float3 OriginA, OriginB;
        public int3 DimsA, DimsB;
        public float CellA, CellB, ToleranceA, ToleranceB, MaxStepA, MaxStepB;
        public int Rounds;
        public float4x4 SimToWorld, WorldToSim;

        public unsafe void Execute(int i)
        {
            if (InvMass[i] <= 0f) return;
            bool inA = i < BaseA.Length, inB = i < BaseB.Length;
            if (!inA && !inB) return;
            Vec3 p = Positions[i];
            float3 w = math.transform(SimToWorld, new float3(p.x, p.y, p.z));
            bool moved = false, seamA = false, seamB = false, movedA = false, movedB = false;
            for (int round = 0; round < Rounds; round++)
            {
                bool any = false;
                if (inA && Push(DistA, OriginA, DimsA, CellA, -(BaseA[i] + ToleranceA), MaxStepA, ref w, ref seamA)) { any = true; movedA = true; }
                if (inB && Push(DistB, OriginB, DimsB, CellB, -(BaseB[i] + ToleranceB), MaxStepB, ref w, ref seamB)) { any = true; movedB = true; }
                if (!any) break;
                moved = true;
                // One field alone gets one round (as the separate jobs, MaxStep a substep); more only once both have moved it.
                if (!(movedA && movedB)) break;
                if (!(inA && Past(DistA, OriginA, DimsA, CellA, -(BaseA[i] + ToleranceA), w)) && !(inB && Past(DistB, OriginB, DimsB, CellB, -(BaseB[i] + ToleranceB), w))) break;
            }
            if (!moved) return;
            float3 s = math.transform(WorldToSim, w);
            Positions[i] = new Vec3(s.x, s.y, s.z);
            if (movedA) Interlocked.Increment(ref UnsafeUtility.ArrayElementAsRef<int>(StatsA.GetUnsafePtr(), 0));
            if (movedB) Interlocked.Increment(ref UnsafeUtility.ArrayElementAsRef<int>(StatsB.GetUnsafePtr(), 0));
            if (seamA) Interlocked.Increment(ref UnsafeUtility.ArrayElementAsRef<int>(StatsA.GetUnsafePtr(), 1));
            if (seamB) Interlocked.Increment(ref UnsafeUtility.ArrayElementAsRef<int>(StatsB.GetUnsafePtr(), 1));
        }

        static bool Push(in NativeArray<float> dist, float3 origin, int3 dims, float cell, float limit, float maxStep, ref float3 w, ref bool seamOut)
        {
            if (!StaticDistanceField.SampleGradient(dist, origin, dims, cell, w, out float d, out float3 g, out bool seam)) return false;
            if (d >= limit) return false;
            if (seam) seamOut = true;
            float gl = math.length(g);
            if (gl < 1e-4f) return false;
            w += g / gl * math.min(limit - d, maxStep);
            return true;
        }

        static bool Past(in NativeArray<float> dist, float3 origin, int3 dims, float cell, float limit, float3 w)
            => StaticDistanceField.Sample(dist, origin, dims, cell, w, out float d) && d < limit;
    }
    /// <summary>
    /// A last push out of both static fields after the soft body step and its strain limit (-surgeo-lap-field-last): the
    /// strain limit runs after the solver's field jobs and moved gall bladder particles 1.75 million times in step 10
    /// (p101), and nothing after it keeps the bodies out of the anatomy with the static boundary off; suspected to be what
    /// held bed particles 2.8 mm in the liver and 3.7 mm behind the lining from step 10 on. FieldPairJob on a copy of the
    /// body's positions, written back only when it moved one. From the main thread, no solver job running.
    /// </summary>
    public sealed class FieldLastWord : IDisposable
    {
        NativeArray<Vec3> _pos;
        NativeArray<float> _inv;
        NativeArray<int> _statsA, _statsB;
        public int Rounds = 4;
        public float MaxStep = 0.002f;
        /// <summary>Particle moves out of each field and passes run since the caller last cleared them.</summary>
        public int MovedA, MovedB, SeamsA, SeamsB, Passes;

        public void Apply(SoftBodyState s, StaticFieldBinding a, StaticFieldBinding b)
        {
            if (s == null || a == null || b == null || !a.Active || !b.Active) return;
            int n = Math.Min(s.ParticleCount, Math.Min(a.Count, b.Count));
            if (n <= 0) return;
            if (!_pos.IsCreated || _pos.Length < n)
            {
                Dispose();
                _pos = new NativeArray<Vec3>(n + n / 4, Allocator.Persistent);
                _inv = new NativeArray<float>(n + n / 4, Allocator.Persistent);
                _statsA = new NativeArray<int>(2, Allocator.Persistent);
                _statsB = new NativeArray<int>(2, Allocator.Persistent);
            }
            NativeArray<Vec3>.Copy(s.Positions, 0, _pos, 0, n);
            NativeArray<float>.Copy(s.InvMass, 0, _inv, 0, n);
            _statsA[0] = 0; _statsA[1] = 0; _statsB[0] = 0; _statsB[1] = 0;
            new FieldPairJob
            {
                Positions = _pos.GetSubArray(0, n), InvMass = _inv.GetSubArray(0, n), Rounds = Rounds, SimToWorld = a.SimToWorld, WorldToSim = a.WorldToSim,
                BaseA = a.Base, DistA = a.Field.Dist, StatsA = _statsA, OriginA = a.Field.Origin, DimsA = a.Field.Dims, CellA = a.Field.Cell, ToleranceA = a.Tolerance, MaxStepA = MaxStep,
                BaseB = b.Base, DistB = b.Field.Dist, StatsB = _statsB, OriginB = b.Field.Origin, DimsB = b.Field.Dims, CellB = b.Field.Cell, ToleranceB = b.Tolerance, MaxStepB = MaxStep
            }.Schedule(n, 256).Complete();
            Passes++;
            MovedA += _statsA[0]; MovedB += _statsB[0]; SeamsA += _statsA[1]; SeamsB += _statsB[1];
            if (_statsA[0] + _statsB[0] > 0) NativeArray<Vec3>.Copy(_pos, 0, s.Positions, 0, n);
        }

        public void Dispose()
        {
            if (_pos.IsCreated) _pos.Dispose();
            if (_inv.IsCreated) _inv.Dispose();
            if (_statsA.IsCreated) _statsA.Dispose();
            if (_statsB.IsCreated) _statsB.Dispose();
        }
    }
}
