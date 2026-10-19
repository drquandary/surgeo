using System;
using System.Collections.Generic;
using System.IO;
using Surgeo.Core;
using Surgeo.Core.Deformable;
using Surgeo.Core.Geometry;
using Unity.Burst;
using Unity.Collections;
using Unity.Collections.LowLevel.Unsafe;
using Unity.Jobs;
using Unity.Mathematics;
using UnityEngine;

namespace Surgeo.Runtime
{
    /// <summary>
    /// The anatomy's baked fields (<see cref="AnatomyField"/>, one per mesh in its own rest space, signed by winding
    /// number) and how each mesh is drawn now, as one shape: the best rigid move of its rest vertices to its drawn ones
    /// (<see cref="RigidFit"/>) and what is left over (the blends' bends, the gives, the dents) as a displacement grid in
    /// the fitted frame. A point is looked up by taking it back through the move and the displacement to the rest shape,
    /// and reading the baked field there. <see cref="Compose"/> writes a world grid for <see cref="StaticDistanceField"/>
    /// from it (the organs' as the least of them, or the lining's), so the solver's field job reads the same shape as is
    /// drawn, built in the background in a few tens of ms where the build from triangles took 0.7 s, and never with a
    /// sign taken from the nearest triangle's front. Nothing in it knows the procedure: any scene's anatomy meshes with
    /// baked fields work (-surgeo-anatomy-bake makes them).
    /// </summary>
    public sealed class BakedAnatomy : IDisposable
    {
        /// <summary>The leftover displacement grid's cube (m), for the organs and for the lining.</summary>
        public float ResidualCell = 0.004f, LiningResidualCell = 0.006f;
        /// <summary>How far round the rest shape the leftover grid reaches (m): the most a mesh is bent off its rigid move.</summary>
        public float ResidualReach = 0.03f, LiningResidualReach = 0.1f;
        /// <summary>Passes that carry the leftover displacement from the cubes the vertices fall in to their neighbours.</summary>
        public int FillPasses = 6;
        /// <summary>Vertices a fit uses (spread evenly over the mesh).</summary>
        public int FitVertices = 1500;
        /// <summary>How far round the drawn mesh a part's field is read (m): the bake's pad.</summary>
        public float FieldPad = 0.03f;
        const float Far = 0.3f;

        sealed class Part
        {
            public MeshFilter Filter;
            public bool Lining;
            public string Name;
            public Vec3[] Rest;
            public int[] Fit;
            public Vec3[] Drawn = Array.Empty<Vec3>();
            public readonly List<Vector3> Local = new List<Vector3>(4096);
            public Quat Turn = Quat.Identity;
            public Vec3 Centre, RestCentre;
            public int Seen = int.MinValue;
            public Matrix4x4 SeenMatrix;
            public float Leftover;
            public Info Info;
            public NativeArray<float3> Points;
            public bool Moved;
        }

        /// <summary>What the compose job knows of a part.</summary>
        struct Info
        {
            public float3 BoxLo, BoxHi;
            public float4x4 WorldToLocal;
            public float3x3 Back; // the fit's turn, undone
            public float3 Centre, RestCentre;
            public float Scale;
            public int FieldOffset; public float3 FieldOrigin; public int3 FieldDims; public float FieldCell;
            public int ResOffset; public float3 ResOrigin; public int3 ResDims; public float ResCell;
            public int Bent; // the leftover grid is used
        }

        readonly List<Part> _parts = new List<Part>();
        NativeArray<short> _values;
        NativeArray<float3> _residual;
        NativeArray<float> _weight;
        NativeArray<Info> _info;
        // The parts near each brick of the world grid (the organs' compose looks only at those).
        NativeArray<int> _brickStart, _brickParts;
        int3 _brickDims; float3 _brickOrigin; float _brickCell;
        public int Count => _parts.Count;
        public int Missing { get; private set; }
        public int Stale { get; private set; }
        public long Bytes => (long)_values.Length * 2 + (long)_residual.Length * 12;
        public float MostLeftover { get; private set; }
        public string MostLeftoverName { get; private set; } = "";
        public bool HasLining { get { foreach (Part p in _parts) if (p.Lining) return true; return false; } }

        public void Dispose()
        {
            foreach (Part p in _parts) if (p.Points.IsCreated) p.Points.Dispose();
            if (_values.IsCreated) _values.Dispose();
            if (_residual.IsCreated) _residual.Dispose();
            if (_weight.IsCreated) _weight.Dispose();
            if (_info.IsCreated) _info.Dispose();
            if (_brickStart.IsCreated) _brickStart.Dispose();
            if (_brickParts.IsCreated) _brickParts.Dispose();
        }

        static string Safe(string s) { foreach (char c in Path.GetInvalidFileNameChars()) s = s.Replace(c, '_'); return s; }

        /// <summary>
        /// Loads folder/name.bytes for each mesh (names as the bake gave them: a repeated name gets _2, _3...). restOf
        /// gives a mesh as built (null: what it shows now). A field whose mesh hash differs is left out (Stale), as is a
        /// mesh with none (Missing). Returns how many were loaded.
        /// </summary>
        public int Load(string folder, List<(MeshFilter filter, bool lining)> meshes, Func<MeshFilter, Mesh> restOf)
        {
            var fields = new List<AnatomyField>();
            var names = new HashSet<string>();
            var points = new List<Vector3>();
            foreach (var (filter, lining) in meshes)
            {
                if (filter == null) continue;
                string name = filter.name;
                for (int k = 2; !names.Add(name); k++) name = filter.name + "_" + k;
                string path = Path.Combine(folder, Safe(name) + ".bytes");
                if (!File.Exists(path)) { Missing++; continue; }
                Mesh mesh = restOf != null ? restOf(filter) : null;
                if (mesh == null) mesh = filter.sharedMesh;
                if (mesh == null || !mesh.isReadable) { Missing++; continue; }
                mesh.GetVertices(points);
                var rest = new Vec3[points.Count];
                for (int i = 0; i < rest.Length; i++) rest[i] = new Vec3(points[i].x, points[i].y, points[i].z);
                AnatomyField f = AnatomyField.FromBytes(File.ReadAllBytes(path));
                if (f.MeshHash != AnatomyField.Hash(rest, mesh.triangles)) { Stale++; Debug.LogWarning("[Surgeo] Baked anatomy: " + name + "'s field is of another mesh; bake again."); continue; }
                int step = Math.Max(1, rest.Length / Math.Max(3, FitVertices));
                var fit = new List<int>();
                for (int i = 0; i < rest.Length; i += step) fit.Add(i);
                var part = new Part { Filter = filter, Lining = lining, Name = name, Rest = rest, Fit = fit.ToArray() };
                part.Points = new NativeArray<float3>(rest.Length, Allocator.Persistent);
                _parts.Add(part);
                fields.Add(f);
            }
            // One array for all the fields and one for all the leftover grids, each part's offset in them.
            long values = 0, cubes = 0;
            var info = new Info[_parts.Count];
            for (int i = 0; i < _parts.Count; i++)
            {
                AnatomyField f = fields[i];
                Part p = _parts[i];
                Vec3 lo = p.Rest.Length > 0 ? p.Rest[0] : Vec3.Zero, hi = lo;
                foreach (Vec3 v in p.Rest) { lo = new Vec3(MathF.Min(lo.x, v.x), MathF.Min(lo.y, v.y), MathF.Min(lo.z, v.z)); hi = new Vec3(MathF.Max(hi.x, v.x), MathF.Max(hi.y, v.y), MathF.Max(hi.z, v.z)); }
                float reach = p.Lining ? LiningResidualReach : ResidualReach, cell = p.Lining ? LiningResidualCell : ResidualCell;
                float3 rlo = new float3(lo.x, lo.y, lo.z) - reach, rhi = new float3(hi.x, hi.y, hi.z) + reach;
                int3 rd = (int3)math.ceil((rhi - rlo) / cell) + 1;
                info[i] = new Info
                {
                    FieldOffset = (int)values, FieldOrigin = new float3(f.Origin.x, f.Origin.y, f.Origin.z), FieldDims = new int3(f.Nx, f.Ny, f.Nz), FieldCell = f.Cell,
                    ResOffset = (int)cubes, ResOrigin = rlo, ResDims = rd, ResCell = cell, Back = float3x3.identity, Scale = 1f, WorldToLocal = float4x4.identity,
                };
                values += f.Values.Length;
                cubes += (long)rd.x * rd.y * rd.z;
            }
            _values = new NativeArray<short>((int)Math.Max(1, values), Allocator.Persistent);
            for (int i = 0; i < _parts.Count; i++) NativeArray<short>.Copy(fields[i].Values, 0, _values, info[i].FieldOffset, fields[i].Values.Length);
            _residual = new NativeArray<float3>((int)Math.Max(1, cubes), Allocator.Persistent);
            _weight = new NativeArray<float>((int)Math.Max(1, cubes), Allocator.Persistent);
            _info = new NativeArray<Info>(Math.Max(1, _parts.Count), Allocator.Persistent);
            for (int i = 0; i < _parts.Count; i++) _parts[i].Info = info[i];
            return _parts.Count;
        }

        /// <summary>
        /// Fits the parts whose drawn mesh was written (MeshBlend's count) or moved since the last fit, and makes their
        /// leftover grids again (waited for, on the job workers). Call it only when no compose job is running. Returns
        /// whether an organ and whether the lining changed.
        /// </summary>
        public (bool organs, bool lining) Refit(bool all = false)
        {
            bool organs = false, lining = false;
            var jobs = new NativeList<JobHandle>(_parts.Count, Allocator.Temp);
            MostLeftover = 0f;
            for (int k = 0; k < _parts.Count; k++)
            {
                Part p = _parts[k];
                p.Moved = false;
                if (p.Filter == null) continue;
                Mesh m = p.Filter.sharedMesh;
                if (m == null || !m.isReadable) continue;
                int version = m.GetInstanceID() * 7919 + MeshBlend.VersionOf(m);
                Matrix4x4 toWorld = p.Filter.transform.localToWorldMatrix;
                if (!all && version == p.Seen && toWorld == p.SeenMatrix) { if (p.Leftover > MostLeftover) { MostLeftover = p.Leftover; MostLeftoverName = p.Name; } continue; }
                p.Seen = version; p.SeenMatrix = toWorld;
                m.GetVertices(p.Local);
                if (p.Local.Count != p.Rest.Length) continue;
                if (p.Drawn.Length != p.Rest.Length) p.Drawn = new Vec3[p.Rest.Length];
                for (int i = 0; i < p.Drawn.Length; i++) p.Drawn[i] = new Vec3(p.Local[i].x, p.Local[i].y, p.Local[i].z);
                RigidFit.Fit(p.Drawn, p.Rest, p.Fit, p.Drawn.Length, ref p.Turn, out p.Centre, out p.RestCentre);
                // The drawn vertices in the fitted frame (the rest shape's place): where the leftover is splatted.
                Quat back = p.Turn.Conjugate;
                float most = 0f;
                for (int i = 0; i < p.Drawn.Length; i++)
                {
                    Vec3 y = p.RestCentre + back.Rotate(p.Drawn[i] - p.Centre);
                    p.Points[i] = new float3(y.x, y.y, y.z);
                    float l = (y - p.Rest[i]).Length;
                    if (l > most) most = l;
                }
                p.Leftover = most;
                if (most > MostLeftover) { MostLeftover = most; MostLeftoverName = p.Name; }
                Vec3 ax = back.Rotate(new Vec3(1, 0, 0)), ay = back.Rotate(new Vec3(0, 1, 0)), az = back.Rotate(new Vec3(0, 0, 1));
                Info info = p.Info;
                info.Back = new float3x3(new float3(ax.x, ax.y, ax.z), new float3(ay.x, ay.y, ay.z), new float3(az.x, az.y, az.z));
                info.Centre = new float3(p.Centre.x, p.Centre.y, p.Centre.z);
                info.RestCentre = new float3(p.RestCentre.x, p.RestCentre.y, p.RestCentre.z);
                info.WorldToLocal = toWorld.inverse;
                info.Scale = toWorld.lossyScale.x;
                info.Bent = most > 0.0002f ? 1 : 0;
                // Its box in the world: the field's grid round the drawn mesh.
                Bounds b = m.bounds;
                b.Expand(2f * FieldPad);
                Bounds w = GeometryUtility.CalculateBounds(new[] { b.min, b.max, new Vector3(b.min.x, b.min.y, b.max.z), new Vector3(b.min.x, b.max.y, b.min.z), new Vector3(b.max.x, b.min.y, b.min.z), new Vector3(b.max.x, b.max.y, b.min.z), new Vector3(b.max.x, b.min.y, b.max.z), new Vector3(b.min.x, b.max.y, b.max.z) }, toWorld);
                info.BoxLo = w.min; info.BoxHi = w.max;
                p.Info = info;
                p.Moved = true;
                if (p.Lining) lining = true; else organs = true;
                if (info.Bent != 0)
                    jobs.Add(new LeftoverJob { Points = p.Points, Rest = RestOf(p), Residual = _residual, Weight = _weight, P = info, Passes = FillPasses }.Schedule());
            }
            for (int k = 0; k < _parts.Count; k++) _info[k] = _parts[k].Info;
            JobHandle.CompleteAll(jobs.AsArray());
            jobs.Dispose();
            DisposeRests();
            return (organs, lining);
        }

        readonly List<NativeArray<float3>> _rests = new List<NativeArray<float3>>();
        NativeArray<float3> RestOf(Part p)
        {
            var a = new NativeArray<float3>(p.Rest.Length, Allocator.TempJob, NativeArrayOptions.UninitializedMemory);
            for (int i = 0; i < p.Rest.Length; i++) a[i] = new float3(p.Rest[i].x, p.Rest[i].y, p.Rest[i].z);
            _rests.Add(a);
            return a;
        }
        void DisposeRests() { foreach (var a in _rests) a.Dispose(); _rests.Clear(); }

        /// <summary>
        /// Schedules the world grid (origin, dims, cell) of the organs (lining false: the least over them, Far where
        /// none is) or of the lining, into dist. workers: at most that many job workers (0: as the work allows).
        /// </summary>
        public JobHandle Compose(bool lining, NativeArray<float> dist, float3 origin, int3 dims, float cell, int workers, JobHandle after = default)
        {
            Bricks(origin, dims, cell, lining);
            int n = dims.x * dims.y * dims.z;
            int batch = workers > 0 ? Math.Max(2048, (n + workers - 1) / workers) : 2048;
            return new ComposeJob
            {
                Dist = dist, Origin = origin, Dims = dims, Cell = cell, Values = _values, Residual = _residual, Parts = _info,
                BrickStart = _brickStart, BrickParts = _brickParts, BrickDims = _brickDims, BrickOrigin = _brickOrigin, BrickCell = _brickCell,
            }.Schedule(n, batch, after);
        }

        /// <summary>Starts field's build in the background round box, composed from the organs (lining false) or the lining.</summary>
        public void ScheduleInto(StaticDistanceField field, Bounds box, bool lining)
            => field.ScheduleWith(box, (d, o, dims, c, w) => Compose(lining, d, o, dims, c, w));

        /// <summary>Which parts (organs, or the lining) are near each brick of 16 cubes of the grid.</summary>
        void Bricks(float3 origin, int3 dims, float cell, bool lining)
        {
            _brickCell = cell * 16f;
            _brickOrigin = origin;
            _brickDims = (int3)math.ceil((float3)dims / 16f);
            int bricks = _brickDims.x * _brickDims.y * _brickDims.z;
            var lists = new List<int>[bricks];
            int total = 0;
            for (int k = 0; k < _parts.Count; k++)
            {
                Part p = _parts[k];
                if (p.Lining != lining || p.Filter == null || p.Seen == int.MinValue) continue;
                int3 lo = math.max((int3)math.floor((p.Info.BoxLo - origin) / _brickCell), 0);
                int3 hi = math.min((int3)math.floor((p.Info.BoxHi - origin) / _brickCell), _brickDims - 1);
                for (int z = lo.z; z <= hi.z; z++)
                    for (int y = lo.y; y <= hi.y; y++)
                        for (int x = lo.x; x <= hi.x; x++)
                        {
                            int b = x + _brickDims.x * (y + _brickDims.y * z);
                            (lists[b] ??= new List<int>(4)).Add(k);
                            total++;
                        }
            }
            if (_brickStart.IsCreated && _brickStart.Length != bricks + 1) _brickStart.Dispose();
            if (!_brickStart.IsCreated) _brickStart = new NativeArray<int>(bricks + 1, Allocator.Persistent);
            if (_brickParts.IsCreated && _brickParts.Length < total) _brickParts.Dispose();
            if (!_brickParts.IsCreated) _brickParts = new NativeArray<int>(Math.Max(16, total + total / 4), Allocator.Persistent);
            int at = 0;
            for (int b = 0; b < bricks; b++)
            {
                _brickStart[b] = at;
                if (lists[b] != null) foreach (int k in lists[b]) _brickParts[at++] = k;
            }
            _brickStart[bricks] = at;
        }

        /// <summary>The value at a world point from the parts (organs or lining), from the main thread; false where none is.</summary>
        public bool SampleAt(Vector3 world, bool lining, out float d)
        {
            d = Far;
            bool any = false;
            for (int k = 0; k < _parts.Count; k++)
            {
                if (_parts[k].Lining != lining || _parts[k].Seen == int.MinValue) continue;
                if (ComposeJob.PartValue(_info[k], _values, _residual, world, out float v)) { d = math.min(d, v); any = true; }
            }
            return any;
        }

        /// <summary>
        /// A part's leftover displacement (drawn less rest, in the fitted frame) at the cubes round its drawn vertices,
        /// splatted with trilinear weights, then carried out to the empty cubes next to filled ones, Passes times.
        /// </summary>
        [BurstCompile]
        struct LeftoverJob : IJob
        {
            [ReadOnly] public NativeArray<float3> Points, Rest;
            [NativeDisableContainerSafetyRestriction] public NativeArray<float3> Residual;
            [NativeDisableContainerSafetyRestriction] public NativeArray<float> Weight;
            public Info P;
            public int Passes;

            public void Execute()
            {
                int3 d = P.ResDims;
                int n = d.x * d.y * d.z, o = P.ResOffset;
                for (int i = 0; i < n; i++) { Residual[o + i] = 0f; Weight[o + i] = 0f; }
                for (int v = 0; v < Points.Length; v++)
                {
                    float3 y = Points[v];
                    float3 r = y - Rest[v];
                    float3 g = (y - P.ResOrigin) / P.ResCell;
                    int3 i0 = (int3)math.floor(g);
                    if (math.any(i0 < 0) || math.any(i0 >= d - 1)) continue;
                    float3 f = g - i0;
                    for (int c = 0; c < 8; c++)
                    {
                        int3 a = new int3(c & 1, (c >> 1) & 1, (c >> 2) & 1);
                        float w = (a.x == 1 ? f.x : 1f - f.x) * (a.y == 1 ? f.y : 1f - f.y) * (a.z == 1 ? f.z : 1f - f.z);
                        int k = o + (i0.x + a.x) + d.x * ((i0.y + a.y) + d.y * (i0.z + a.z));
                        Residual[k] += r * w;
                        Weight[k] += w;
                    }
                }
                for (int i = 0; i < n; i++) { float w = Weight[o + i]; if (w > 1e-6f) { Residual[o + i] /= w; Weight[o + i] = 1f; } else Weight[o + i] = 0f; }
                // Out to the empty cubes: each takes the mean of its filled neighbours (marked 2 in a pass, filled after it).
                for (int pass = 0; pass < Passes; pass++)
                {
                    bool any = false;
                    for (int z = 0; z < d.z; z++)
                        for (int y = 0; y < d.y; y++)
                            for (int x = 0; x < d.x; x++)
                            {
                                int i = o + x + d.x * (y + d.y * z);
                                if (Weight[i] != 0f) continue;
                                float3 sum = 0f; int c = 0;
                                if (x > 0 && Weight[i - 1] == 1f) { sum += Residual[i - 1]; c++; }
                                if (x < d.x - 1 && Weight[i + 1] == 1f) { sum += Residual[i + 1]; c++; }
                                if (y > 0 && Weight[i - d.x] == 1f) { sum += Residual[i - d.x]; c++; }
                                if (y < d.y - 1 && Weight[i + d.x] == 1f) { sum += Residual[i + d.x]; c++; }
                                if (z > 0 && Weight[i - d.x * d.y] == 1f) { sum += Residual[i - d.x * d.y]; c++; }
                                if (z < d.z - 1 && Weight[i + d.x * d.y] == 1f) { sum += Residual[i + d.x * d.y]; c++; }
                                if (c == 0) continue;
                                Residual[i] = sum / c;
                                Weight[i] = 2f;
                                any = true;
                            }
                    for (int i = 0; i < n; i++) if (Weight[o + i] == 2f) Weight[o + i] = 1f;
                    if (!any) break;
                }
            }
        }

        [BurstCompile]
        struct ComposeJob : IJobParallelFor
        {
            [NativeDisableParallelForRestriction] public NativeArray<float> Dist;
            public float3 Origin;
            public int3 Dims;
            public float Cell;
            [ReadOnly] public NativeArray<short> Values;
            [ReadOnly] public NativeArray<float3> Residual;
            [ReadOnly] public NativeArray<Info> Parts;
            [ReadOnly] public NativeArray<int> BrickStart, BrickParts;
            public int3 BrickDims;
            public float3 BrickOrigin;
            public float BrickCell;

            public void Execute(int i)
            {
                int x = i % Dims.x, y = (i / Dims.x) % Dims.y, z = i / (Dims.x * Dims.y);
                float3 w = Origin + new float3(x, y, z) * Cell;
                int b = (x >> 4) + BrickDims.x * ((y >> 4) + BrickDims.y * (z >> 4));
                float d = Far;
                for (int k = BrickStart[b]; k < BrickStart[b + 1]; k++)
                {
                    Info p = Parts[BrickParts[k]];
                    if (math.any(w < p.BoxLo) || math.any(w > p.BoxHi)) continue;
                    if (PartValue(p, Values, Residual, w, out float v)) d = math.min(d, v);
                }
                Dist[i] = d;
            }

            /// <summary>A part's value at a world point: back through its fit and leftover to its rest shape, read there.</summary>
            public static bool PartValue(in Info p, in NativeArray<short> values, in NativeArray<float3> residual, float3 w, out float v)
            {
                v = 0f;
                float3 local = math.transform(p.WorldToLocal, w);
                float3 y = p.RestCentre + math.mul(p.Back, local - p.Centre);
                float3 rest = y;
                // The leftover is kept where it is drawn (in the fitted frame), so it is read at the point itself.
                if (p.Bent != 0 && Trilinear3(residual, p.ResOffset, p.ResOrigin, p.ResDims, p.ResCell, y, out float3 r)) rest = y - r;
                if (!Trilinear(values, p.FieldOffset, p.FieldOrigin, p.FieldDims, p.FieldCell, rest, out float f)) return false;
                v = f * AnatomyField.Unit * p.Scale;
                return true;
            }

            static bool Trilinear(in NativeArray<short> a, int o, float3 origin, int3 d, float cell, float3 p, out float v)
            {
                v = 0f;
                float3 g = (p - origin) / cell;
                int3 i0 = (int3)math.floor(g);
                if (math.any(i0 < 0) || math.any(i0 >= d - 1)) return false;
                float3 f = g - i0;
                int sy = d.x, sz = d.x * d.y, b = o + i0.x + i0.y * sy + i0.z * sz;
                float c00 = math.lerp(a[b], a[b + 1], f.x), c10 = math.lerp(a[b + sy], a[b + 1 + sy], f.x);
                float c01 = math.lerp(a[b + sz], a[b + 1 + sz], f.x), c11 = math.lerp(a[b + sy + sz], a[b + 1 + sy + sz], f.x);
                v = math.lerp(math.lerp(c00, c10, f.y), math.lerp(c01, c11, f.y), f.z);
                return true;
            }

            static bool Trilinear3(in NativeArray<float3> a, int o, float3 origin, int3 d, float cell, float3 p, out float3 v)
            {
                v = 0f;
                float3 g = (p - origin) / cell;
                int3 i0 = (int3)math.floor(g);
                if (math.any(i0 < 0) || math.any(i0 >= d - 1)) return false;
                float3 f = g - i0;
                int sy = d.x, sz = d.x * d.y, b = o + i0.x + i0.y * sy + i0.z * sz;
                float3 c00 = math.lerp(a[b], a[b + 1], f.x), c10 = math.lerp(a[b + sy], a[b + 1 + sy], f.x);
                float3 c01 = math.lerp(a[b + sz], a[b + 1 + sz], f.x), c11 = math.lerp(a[b + sy + sz], a[b + 1 + sy + sz], f.x);
                v = math.lerp(math.lerp(c00, c10, f.y), math.lerp(c01, c11, f.y), f.z);
                return true;
            }
        }
    }
}
