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
        public float ResidualCell = 0.006f, LiningResidualCell = 0.008f;
        /// <summary>How far round the rest shape the leftover grid reaches (m): the most a mesh is bent off its rigid move.</summary>
        public float ResidualReach = 0.06f, LiningResidualReach = 0.12f;
        /// <summary>Passes that carry the leftover displacement from the cubes the vertices fall in to their neighbours.</summary>
        public int FillPasses = 12;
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
            public NativeArray<float3> RestN, Points;
            public NativeArray<int> Fit;
            public int Seen = int.MinValue;
            public Matrix4x4 SeenMatrix;
            /// <summary>Its box in the world at the last fit done (read on the main thread for the bricks).</summary>
            public Bounds Box;
            public Info Info;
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
            public float Leftover; // the most a drawn vertex is off the rigid move (m)
        }

        readonly List<Part> _parts = new List<Part>();
        NativeArray<short> _values;
        NativeArray<float3> _residual;
        NativeArray<float> _weight;
        NativeArray<Info> _info;
        NativeArray<quaternion> _turns;
        // The fits and leftover grids running (the composes come after them), and the meshes they read.
        JobHandle _refit;
        Mesh.MeshDataArray _meshData;
        bool _meshDataHeld;
        // The parts near each brick of the world grid (a compose looks only at those), one set for the organs and one for
        // the lining: with one set, the lining's compose, scheduled right after the organs', rewrote the lists the
        // organs' job then read, so the organ field was the lining's (run oc3: every body's as built depths the same in both).
        sealed class BrickSet
        {
            public NativeArray<int> Start, Parts;
            public int3 Dims; public float3 Origin; public float Cell;
            public JobHandle Compose;
            public void Dispose() { Compose.Complete(); if (Start.IsCreated) Start.Dispose(); if (Parts.IsCreated) Parts.Dispose(); }
        }
        readonly BrickSet[] _bricks = { new BrickSet(), new BrickSet() };
        public int Count => _parts.Count;
        public int Missing { get; private set; }
        public int Stale { get; private set; }
        public long Bytes => (long)_values.Length * 2 + (long)_residual.Length * 12;
        /// <summary>The most a drawn vertex is off its part's rigid move, at the last fits (waits for them).</summary>
        public float MostLeftover { get { Leftovers(); return _most; } }
        public string MostLeftoverName { get { Leftovers(); return _mostName; } }
        float _most; string _mostName = "";
        void Leftovers()
        {
            _refit.Complete();
            _most = 0f;
            for (int k = 0; k < _parts.Count; k++) if (_parts[k].Seen != int.MinValue && _info[k].Leftover > _most) { _most = _info[k].Leftover; _mostName = _parts[k].Name; }
        }
        public bool HasLining { get { foreach (Part p in _parts) if (p.Lining) return true; return false; } }

        public void Dispose()
        {
            _refit.Complete();
            if (_meshDataHeld) { _meshData.Dispose(); _meshDataHeld = false; }
            foreach (Part p in _parts) { if (p.Points.IsCreated) p.Points.Dispose(); if (p.RestN.IsCreated) p.RestN.Dispose(); if (p.Fit.IsCreated) p.Fit.Dispose(); }
            if (_turns.IsCreated) _turns.Dispose();
            if (_values.IsCreated) _values.Dispose();
            if (_residual.IsCreated) _residual.Dispose();
            if (_weight.IsCreated) _weight.Dispose();
            if (_info.IsCreated) _info.Dispose();
            foreach (BrickSet set in _bricks) set.Dispose();
        }

        static string Safe(string s) { foreach (char c in Path.GetInvalidFileNameChars()) s = s.Replace(c, '_'); return s; }

        /// <summary>
        /// Loads folder/name.bytes for each mesh (names as the bake gave them: a repeated name gets _2, _3...), the rest
        /// shape the one stored with it. A field whose topology differs from the drawn mesh's is left out (Stale), as is a
        /// mesh with none (Missing). restOf is not used (kept for callers). Returns how many were loaded.
        /// </summary>
        public int Load(string folder, List<(MeshFilter filter, bool lining)> meshes, Func<MeshFilter, Mesh> restOf)
        {
            var fields = new List<AnatomyField>();
            var names = new HashSet<string>();
            foreach (var (filter, lining) in meshes)
            {
                if (filter == null) continue;
                string name = filter.name;
                for (int k = 2; !names.Add(name); k++) name = filter.name + "_" + k;
                string path = Path.Combine(folder, Safe(name) + ".bytes");
                if (!File.Exists(path)) { Missing++; continue; }
                Mesh mesh = filter.sharedMesh;
                if (mesh == null || !mesh.isReadable) { Missing++; continue; }
                AnatomyField f = AnatomyField.FromBytes(File.ReadAllBytes(path));
                // The rest shape is the one baked (the drawn mesh may be bent by now); the drawn mesh must be of its topology.
                if (f.TopologyHash != AnatomyField.Topology(mesh.vertexCount, mesh.triangles)) { Stale++; Debug.LogWarning("[Surgeo] Baked anatomy: " + name + "'s field is of another mesh; bake again."); continue; }
                Vec3[] rest = f.Rest;
                int step = Math.Max(1, rest.Length / Math.Max(3, FitVertices));
                var fit = new List<int>();
                for (int i = 0; i < rest.Length; i += step) fit.Add(i);
                var part = new Part { Filter = filter, Lining = lining, Name = name, Rest = rest, Fit = new NativeArray<int>(fit.ToArray(), Allocator.Persistent) };
                part.Points = new NativeArray<float3>(rest.Length, Allocator.Persistent);
                part.RestN = new NativeArray<float3>(rest.Length, Allocator.Persistent);
                for (int i = 0; i < rest.Length; i++) part.RestN[i] = new float3(rest[i].x, rest[i].y, rest[i].z);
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
            _turns = new NativeArray<quaternion>(Math.Max(1, _parts.Count), Allocator.Persistent);
            for (int i = 0; i < _parts.Count; i++) { _parts[i].Info = info[i]; _info[i] = info[i]; _turns[i] = quaternion.identity; }
            return _parts.Count;
        }

        /// <summary>
        /// Starts the fits of the parts whose drawn mesh was written (MeshBlend's count) or moved since the last fit, and
        /// their leftover grids, on the job workers (the composes scheduled after wait for them; nothing waits on the main
        /// thread: all at once, the fits took up to 144 ms of it, run bk2). Call it only when no compose job is running.
        /// Returns whether an organ and whether the lining changed.
        /// </summary>
        public (bool organs, bool lining) Refit(bool all = false)
        {
            _refit.Complete();
            if (_meshDataHeld) { _meshData.Dispose(); _meshDataHeld = false; }
            bool organs = false, lining = false;
            var changed = new List<int>();
            var meshes = new List<Mesh>();
            for (int k = 0; k < _parts.Count; k++)
            {
                Part p = _parts[k];
                Info last = _info[k];
                p.Info = last;
                if (p.Seen != int.MinValue) p.Box.SetMinMax(last.BoxLo, last.BoxHi);
                if (p.Filter == null) continue;
                Mesh m = p.Filter.sharedMesh;
                if (m == null || !m.isReadable || m.vertexCount != p.Rest.Length) continue;
                int version = m.GetInstanceID() * 7919 + MeshBlend.VersionOf(m);
                Matrix4x4 toWorld = p.Filter.transform.localToWorldMatrix;
                if (!all && version == p.Seen && toWorld == p.SeenMatrix) continue;
                // Its box till the fit is done: the last one and where the renderer says it is drawn, the bake's pad round.
                Renderer r = p.Filter.GetComponent<Renderer>();
                Bounds now = r != null ? r.bounds : p.Box;
                now.Expand(2f * FieldPad);
                if (p.Seen != int.MinValue) now.Encapsulate(p.Box);
                p.Box = now;
                p.Seen = version; p.SeenMatrix = toWorld;
                changed.Add(k);
                meshes.Add(m);
                if (p.Lining) lining = true; else organs = true;
            }
            if (changed.Count == 0) return (false, false);
            _meshData = Mesh.AcquireReadOnlyMeshData(meshes);
            _meshDataHeld = true;
            var jobs = new NativeArray<JobHandle>(changed.Count, Allocator.Temp);
            for (int j = 0; j < changed.Count; j++)
            {
                int k = changed[j];
                Part p = _parts[k];
                Matrix4x4 toWorld = p.SeenMatrix;
                JobHandle h = new FitJob
                {
                    Data = _meshData, MeshIndex = j, Rest = p.RestN, Fit = p.Fit, Points = p.Points, Infos = _info, Turns = _turns, Part = k,
                    LocalToWorld = toWorld, WorldToLocal = toWorld.inverse, Scale = toWorld.lossyScale.x, Pad = FieldPad,
                }.Schedule();
                jobs[j] = new LeftoverJob { Points = p.Points, Rest = p.RestN, Residual = _residual, Weight = _weight, Infos = _info, Part = k, Passes = FillPasses }.Schedule(h);
            }
            _refit = JobHandle.CombineDependencies(jobs);
            jobs.Dispose();
            JobHandle.ScheduleBatchedJobs();
            return (organs, lining);
        }

        /// <summary>
        /// A part's rigid fit (the rotation by Mueller et al.'s iteration from the last one, as <see cref="RigidFit"/>),
        /// its drawn vertices taken back to the fitted frame (Points, for the leftover grid), and its box in the world.
        /// </summary>
        [BurstCompile]
        struct FitJob : IJob
        {
            [ReadOnly] public UnityEngine.Mesh.MeshDataArray Data;
            public int MeshIndex;
            [ReadOnly] public NativeArray<float3> Rest;
            [ReadOnly] public NativeArray<int> Fit;
            [NativeDisableContainerSafetyRestriction] public NativeArray<float3> Points;
            [NativeDisableContainerSafetyRestriction] public NativeArray<Info> Infos;
            [NativeDisableContainerSafetyRestriction] public NativeArray<quaternion> Turns;
            public int Part;
            public float4x4 LocalToWorld, WorldToLocal;
            public float Scale, Pad;

            public void Execute()
            {
                UnityEngine.Mesh.MeshData md = Data[MeshIndex];
                var v = new NativeArray<Vector3>(md.vertexCount, Allocator.Temp, NativeArrayOptions.UninitializedMemory);
                md.GetVertices(v);
                if (v.Length != Rest.Length || Fit.Length < 3) { v.Dispose(); return; }
                float3 c = 0f, c0 = 0f;
                for (int i = 0; i < Fit.Length; i++) { c += (float3)v[Fit[i]]; c0 += Rest[Fit[i]]; }
                c /= Fit.Length; c0 /= Fit.Length;
                float3x3 a = float3x3.zero;
                for (int i = 0; i < Fit.Length; i++)
                {
                    float3 x = (float3)v[Fit[i]] - c, r = Rest[Fit[i]] - c0;
                    a.c0 += x * r.x; a.c1 += x * r.y; a.c2 += x * r.z;
                }
                quaternion q = Turns[Part];
                for (int it = 0; it < 20; it++)
                {
                    float3x3 rm = new float3x3(q);
                    float3 omega = math.cross(rm.c0, a.c0) + math.cross(rm.c1, a.c1) + math.cross(rm.c2, a.c2);
                    omega *= 1f / (math.abs(math.dot(rm.c0, a.c0) + math.dot(rm.c1, a.c1) + math.dot(rm.c2, a.c2)) + 1e-9f);
                    float w = math.length(omega);
                    if (w < 1e-7f) break;
                    q = math.normalize(math.mul(quaternion.AxisAngle(omega / w, w), q));
                }
                float3x3 back = math.transpose(new float3x3(q));
                float most = 0f;
                float3 lo = v.Length > 0 ? (float3)v[0] : 0f, hi = lo;
                for (int i = 0; i < v.Length; i++)
                {
                    float3 x = v[i];
                    lo = math.min(lo, x); hi = math.max(hi, x);
                    float3 y = c0 + math.mul(back, x - c);
                    Points[i] = y;
                    most = math.max(most, math.length(y - Rest[i]));
                }
                v.Dispose();
                lo -= Pad; hi += Pad;
                float3 wlo = new float3(float.MaxValue), whi = new float3(float.MinValue);
                for (int k = 0; k < 8; k++)
                {
                    float3 corner = new float3((k & 1) != 0 ? hi.x : lo.x, (k & 2) != 0 ? hi.y : lo.y, (k & 4) != 0 ? hi.z : lo.z);
                    float3 w = math.transform(LocalToWorld, corner);
                    wlo = math.min(wlo, w); whi = math.max(whi, w);
                }
                Info info = Infos[Part];
                info.Back = back; info.Centre = c; info.RestCentre = c0; info.WorldToLocal = WorldToLocal; info.Scale = Scale;
                info.Bent = most > 0.0002f ? 1 : 0; info.Leftover = most; info.BoxLo = wlo; info.BoxHi = whi;
                Infos[Part] = info;
                Turns[Part] = q;
            }
        }

        /// <summary>
        /// Schedules the world grid (origin, dims, cell) of the organs (lining false: the least over them, Far where
        /// none is) or of the lining, into dist. workers: at most that many job workers (0: as the work allows).
        /// </summary>
        public JobHandle Compose(bool lining, NativeArray<float> dist, float3 origin, int3 dims, float cell, int workers, JobHandle after = default)
        {
            after = JobHandle.CombineDependencies(after, _refit);
            BrickSet set = _bricks[lining ? 1 : 0];
            set.Compose.Complete();
            Bricks(set, origin, dims, cell, lining);
            int n = dims.x * dims.y * dims.z;
            int batch = workers > 0 ? Math.Max(2048, (n + workers - 1) / workers) : 2048;
            after = new ComposeJob
            {
                Dist = dist, Origin = origin, Dims = dims, Cell = cell, Values = _values, Residual = _residual, Weight = _weight, Parts = _info,
                BrickStart = set.Start, BrickParts = set.Parts, BrickDims = set.Dims, BrickOrigin = set.Origin, BrickCell = set.Cell,
            }.Schedule(n, batch, after);
            set.Compose = after;
            return after;
        }

        /// <summary>Starts field's build in the background round box, composed from the organs (lining false) or the lining.</summary>
        public void ScheduleInto(StaticDistanceField field, Bounds box, bool lining)
            => field.ScheduleWith(box, (d, o, dims, c, w) => Compose(lining, d, o, dims, c, w));

        /// <summary>Which parts (organs, or the lining) are near each brick of 16 cubes of the grid.</summary>
        void Bricks(BrickSet set, float3 origin, int3 dims, float cell, bool lining)
        {
            set.Cell = cell * 16f;
            set.Origin = origin;
            set.Dims = (int3)math.ceil((float3)dims / 16f);
            int bricks = set.Dims.x * set.Dims.y * set.Dims.z;
            var lists = new List<int>[bricks];
            int total = 0;
            for (int k = 0; k < _parts.Count; k++)
            {
                Part p = _parts[k];
                if (p.Lining != lining || p.Filter == null || p.Seen == int.MinValue) continue;
                int3 lo = math.max((int3)math.floor(((float3)p.Box.min - origin) / set.Cell), 0);
                int3 hi = math.min((int3)math.floor(((float3)p.Box.max - origin) / set.Cell), set.Dims - 1);
                for (int z = lo.z; z <= hi.z; z++)
                    for (int y = lo.y; y <= hi.y; y++)
                        for (int x = lo.x; x <= hi.x; x++)
                        {
                            int b = x + set.Dims.x * (y + set.Dims.y * z);
                            (lists[b] ??= new List<int>(4)).Add(k);
                            total++;
                        }
            }
            if (set.Start.IsCreated && set.Start.Length != bricks + 1) set.Start.Dispose();
            if (!set.Start.IsCreated) set.Start = new NativeArray<int>(bricks + 1, Allocator.Persistent);
            if (set.Parts.IsCreated && set.Parts.Length < total) set.Parts.Dispose();
            if (!set.Parts.IsCreated) set.Parts = new NativeArray<int>(Math.Max(16, total + total / 4), Allocator.Persistent);
            int at = 0;
            for (int b = 0; b < bricks; b++)
            {
                set.Start[b] = at;
                if (lists[b] != null) foreach (int k in lists[b]) set.Parts[at++] = k;
            }
            set.Start[bricks] = at;
        }

        /// <summary>The value at a world point from the parts (organs or lining), from the main thread; false where none is.</summary>
        public bool SampleAt(Vector3 world, bool lining, out float d)
        {
            _refit.Complete();
            d = Far;
            bool any = false;
            for (int k = 0; k < _parts.Count; k++)
            {
                if (_parts[k].Lining != lining || _parts[k].Seen == int.MinValue) continue;
                if (ComposeJob.PartValue(_info[k], _values, _residual, _weight, world, out float v)) { d = math.min(d, v); any = true; }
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
            [NativeDisableContainerSafetyRestriction] public NativeArray<Info> Infos;
            public int Part;
            public int Passes;

            public void Execute()
            {
                Info P = Infos[Part];
                if (P.Bent == 0) return;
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
                // Out to the empty cubes, a layer at a time from the filled ones (a list of the last layer, so each cube is
                // looked at once: passes over the whole grid cost the lining's 0.5 million cubes 12 times a fit, run bk5):
                // each takes the mean of its neighbours filled in the layers before. Weight 0 is not known.
                var front = new NativeList<int>(1024, Allocator.Temp);
                var next = new NativeList<int>(1024, Allocator.Temp);
                for (int i = 0; i < n; i++)
                {
                    float w = Weight[o + i];
                    if (w > 1e-6f) { Residual[o + i] /= w; Weight[o + i] = 1f; front.Add(i); } else Weight[o + i] = 0f;
                }
                int sx = 1, sy = d.x, sz = d.x * d.y;
                for (int layer = 2; layer < Passes + 2 && front.Length > 0; layer++)
                {
                    next.Clear();
                    for (int f = 0; f < front.Length; f++)
                    {
                        int c = front[f];
                        int x = c % d.x, y = (c / d.x) % d.y, z = c / sz;
                        if (x > 0) Claim(o, c - sx, layer, ref next);
                        if (x < d.x - 1) Claim(o, c + sx, layer, ref next);
                        if (y > 0) Claim(o, c - sy, layer, ref next);
                        if (y < d.y - 1) Claim(o, c + sy, layer, ref next);
                        if (z > 0) Claim(o, c - sz, layer, ref next);
                        if (z < d.z - 1) Claim(o, c + sz, layer, ref next);
                    }
                    // The new layer's values from the layers before it.
                    for (int f = 0; f < next.Length; f++)
                    {
                        int c = next[f];
                        int x = c % d.x, y = (c / d.x) % d.y, z = c / sz;
                        float3 sum = 0f; int k = 0;
                        if (x > 0) Take(o, c - sx, layer, ref sum, ref k);
                        if (x < d.x - 1) Take(o, c + sx, layer, ref sum, ref k);
                        if (y > 0) Take(o, c - sy, layer, ref sum, ref k);
                        if (y < d.y - 1) Take(o, c + sy, layer, ref sum, ref k);
                        if (z > 0) Take(o, c - sz, layer, ref sum, ref k);
                        if (z < d.z - 1) Take(o, c + sz, layer, ref sum, ref k);
                        Residual[o + c] = k > 0 ? sum / k : 0f;
                    }
                    var t = front; front = next; next = t;
                }
                front.Dispose();
                next.Dispose();
            }

            /// <summary>An empty cube next to the last layer joins this one (its weight is the layer).</summary>
            void Claim(int o, int c, int layer, ref NativeList<int> into)
            {
                int i = o + c;
                if (Weight[i] != 0f) return;
                Weight[i] = layer;
                into.Add(c);
            }

            void Take(int o, int c, int layer, ref float3 sum, ref int k)
            {
                float w = Weight[o + c];
                if (w == 0f || w >= layer) return;
                sum += Residual[o + c];
                k++;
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
            [ReadOnly] public NativeArray<float> Weight;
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
                    if (PartValue(p, Values, Residual, Weight, w, out float v)) d = math.min(d, v);
                }
                Dist[i] = d;
            }

            /// <summary>A part's value at a world point: back through its fit and leftover to its rest shape, read there.</summary>
            public static bool PartValue(in Info p, in NativeArray<short> values, in NativeArray<float3> residual, in NativeArray<float> weight, float3 w, out float v)
            {
                v = 0f;
                float3 local = math.transform(p.WorldToLocal, w);
                float3 y = p.RestCentre + math.mul(p.Back, local - p.Centre);
                float3 rest = y;
                // The leftover is kept where it is drawn (in the fitted frame), so it is read at the point itself.
                // Where the leftover is not known (off its grid, or no drawn vertex near enough to carry it there) a bent part
                // says nothing: read at the rest shape it put a ghost of the organ where it lay before it was moved (the
                // mesentery is drawn 40 mm off its rigid move, the leftover grid had reached 30 mm, run bk3).
                if (p.Bent != 0)
                {
                    if (!Trilinear3(residual, weight, p.ResOffset, p.ResOrigin, p.ResDims, p.ResCell, y, out float3 r)) return false;
                    rest = y - r;
                }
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

            static bool Trilinear3(in NativeArray<float3> a, in NativeArray<float> known, int o, float3 origin, int3 d, float cell, float3 p, out float3 v)
            {
                v = 0f;
                float3 g = (p - origin) / cell;
                int3 i0 = (int3)math.floor(g);
                if (math.any(i0 < 0) || math.any(i0 >= d - 1)) return false;
                float3 f = g - i0;
                int sy = d.x, sz = d.x * d.y, b = o + i0.x + i0.y * sy + i0.z * sz;
                if (known[b] == 0f || known[b + 1] == 0f || known[b + sy] == 0f || known[b + 1 + sy] == 0f || known[b + sz] == 0f || known[b + 1 + sz] == 0f || known[b + sy + sz] == 0f || known[b + 1 + sy + sz] == 0f) return false;
                float3 c00 = math.lerp(a[b], a[b + 1], f.x), c10 = math.lerp(a[b + sy], a[b + 1 + sy], f.x);
                float3 c01 = math.lerp(a[b + sz], a[b + 1 + sz], f.x), c11 = math.lerp(a[b + sy + sz], a[b + 1 + sy + sz], f.x);
                v = math.lerp(math.lerp(c00, c10, f.y), math.lerp(c01, c11, f.y), f.z);
                return true;
            }
        }
    }
}
