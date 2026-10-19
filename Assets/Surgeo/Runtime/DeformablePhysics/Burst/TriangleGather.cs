using System;
using System.Collections.Generic;
using System.Reflection;
using Unity.Burst;
using Unity.Collections;
using Unity.Jobs;
using Unity.Mathematics;
using UnityEngine;

namespace Surgeo.Runtime
{
    /// <summary>
    /// Burst work for the static fields' triangles, from the main thread: a mesh's chosen triangles at their corners' places
    /// now (world corners, unit fronts by side, vertex ids, triangle numbers), and the lining triangles that moved since
    /// they were kept. The same arithmetic as the C# loops it stands for; gathered in C# the lining's own rebuilds took
    /// 37.6 to 41.2 ms a time on the main thread, 25.4 ms of one of them in the moved triangles (p90, p91, step 17).
    /// </summary>
    public sealed class TriangleGather : IDisposable
    {
        NativeArray<Vector3> _verts;
        NativeArray<int> _outIds, _outTri, _count;
        NativeArray<bool> _in, _inOut;
        NativeArray<Vector3> _outCorners, _outFronts;
        NativeArray<Vector3> _cur, _prev;
        NativeArray<Box> _moved;
        int _prevCount = -1;
        Vector3[] _vbuf = Array.Empty<Vector3>();
        int[] _ibuf = Array.Empty<int>();
        sbyte[] _sbuf = Array.Empty<sbyte>();

        /// <summary>A mesh's chosen triangles (corners, sides, numbers) as native arrays, kept while the lists keep their counts.</summary>
        sealed class Kept { public NativeArray<int> Corners, Tri; public NativeArray<sbyte> Sides; public int CornerCount, SideCount, TriCount; }
        readonly Dictionary<List<int>, Kept> _kept = new Dictionary<List<int>, Kept>();

        /// <summary>Lets go of every mesh's kept arrays (its lists were made again).</summary>
        public void Forget()
        {
            foreach (Kept k in _kept.Values) { k.Corners.Dispose(); k.Tri.Dispose(); k.Sides.Dispose(); }
            _kept.Clear();
        }

        Kept Arrays(List<int> corners, List<sbyte> sides, List<int> tri)
        {
            if (_kept.TryGetValue(corners, out Kept k) && k.CornerCount == corners.Count && k.SideCount == sides.Count && k.TriCount == (tri?.Count ?? 0)) return k;
            if (k == null) { k = new Kept(); _kept[corners] = k; }
            Upload(corners, ref k.Corners, ref _ibuf);
            Upload(sides, ref k.Sides, ref _sbuf);
            if (tri != null) Upload(tri, ref k.Tri, ref _ibuf); else Ensure(ref k.Tri, 1);
            k.CornerCount = corners.Count; k.SideCount = sides.Count; k.TriCount = tri?.Count ?? 0;
            return k;
        }

        /// <summary>
        /// Appends a mesh's triangles: those with inBox set (all, when inBox is null), or, with select, those whose corners'
        /// box meets select (and writes that choice into selectOut). Degenerate ones are left out. The mesh's vertices are
        /// read as they are now.
        /// </summary>
        public void Gather(Mesh mesh, Matrix4x4 toWorld, List<int> corners, List<sbyte> sides, List<int> tri, int offset,
                           bool[] inBox, Bounds? select, bool[] selectOut,
                           List<Vector3> outCorners, List<Vector3> outFronts, List<int> outIds, List<int> outTri)
        {
            int n = sides.Count;
            if (n == 0) return;
            int vc = mesh.vertexCount;
            Ensure(ref _verts, Math.Max(1, vc));
            using (Mesh.MeshDataArray data = Mesh.AcquireReadOnlyMeshData(mesh)) data[0].GetVertices(_verts.GetSubArray(0, vc));
            Kept kept = Arrays(corners, sides, tri);
            bool tris = outTri != null && tri != null && tri.Count >= n;
            bool useIn = !select.HasValue && inBox != null && inBox.Length >= n;
            Ensure(ref _in, useIn ? n : 1);
            if (useIn) NativeArray<bool>.Copy(inBox, 0, _in, 0, n);
            bool writeSel = select.HasValue && selectOut != null && selectOut.Length >= n;
            Ensure(ref _inOut, writeSel ? n : 1);
            Ensure(ref _outCorners, 3 * n);
            Ensure(ref _outFronts, n);
            Ensure(ref _outIds, 3 * n);
            Ensure(ref _outTri, n);
            Ensure(ref _count, 1);
            Bounds sb = select ?? default;
            new GatherJob
            {
                Verts = _verts.Reinterpret<float3>(), Corners = kept.Corners, Sides = kept.Sides, Tri = kept.Tri, In = _in, InOut = _inOut,
                Count = n, Offset = offset, UseIn = useIn, Select = select.HasValue, WriteSelect = writeSel, Tris = tris,
                Lo = sb.min, Hi = sb.max, ToWorld = toWorld,
                OutCorners = _outCorners.Reinterpret<float3>(), OutFronts = _outFronts.Reinterpret<float3>(), OutIds = _outIds, OutTri = _outTri, Out = _count,
            }.Run();
            int m = _count[0];
            if (writeSel) NativeArray<bool>.Copy(_inOut, 0, selectOut, 0, n);
            ListAccess<Vector3>.Append(outCorners, _outCorners, 3 * m);
            ListAccess<Vector3>.Append(outFronts, _outFronts, m);
            ListAccess<int>.Append(outIds, _outIds, 3 * m);
            if (tris) ListAccess<int>.Append(outTri, _outTri, m);
        }

        /// <summary>Keeps the corners' places as the ones the next <see cref="Moved"/> compares with.</summary>
        public void Keep(List<Vector3> corners)
        {
            Upload(corners, ref _prev, ref _vbuf);
            _prevCount = corners.Count;
        }

        /// <summary>
        /// The triangles with a corner that moved more than step since kept: a box round their old and new places each
        /// into moved, and their new places kept. False with the count changed (then nothing is put into moved).
        /// </summary>
        public bool Moved(List<Vector3> corners, float step, List<Bounds> moved, out bool countChanged)
        {
            countChanged = corners.Count != _prevCount || !_prev.IsCreated;
            if (countChanged) return false;
            int n = corners.Count / 3;
            Upload(corners, ref _cur, ref _vbuf);
            Ensure(ref _moved, Math.Max(1, n));
            Ensure(ref _count, 1);
            new MovedJob { Cur = _cur.Reinterpret<float3>(), Prev = _prev.Reinterpret<float3>(), Tris = n, Step2 = step * step, Moved = _moved, Out = _count }.Run();
            int m = _count[0];
            ListAccess<Bounds>.Append(moved, _moved.Reinterpret<Bounds>(), m);
            return m > 0;
        }

        public void Dispose()
        {
            if (_verts.IsCreated) _verts.Dispose();
            Forget();
            if (_outIds.IsCreated) _outIds.Dispose();
            if (_outTri.IsCreated) _outTri.Dispose();
            if (_count.IsCreated) _count.Dispose();
            if (_in.IsCreated) _in.Dispose();
            if (_inOut.IsCreated) _inOut.Dispose();
            if (_outCorners.IsCreated) _outCorners.Dispose();
            if (_outFronts.IsCreated) _outFronts.Dispose();
            if (_cur.IsCreated) _cur.Dispose();
            if (_prev.IsCreated) _prev.Dispose();
            if (_moved.IsCreated) _moved.Dispose();
        }

        static void Ensure<T>(ref NativeArray<T> a, int count) where T : struct
        {
            if (a.IsCreated && a.Length >= count) return;
            if (a.IsCreated) a.Dispose();
            a = new NativeArray<T>(Math.Max(16, count + count / 4), Allocator.Persistent, NativeArrayOptions.UninitializedMemory);
        }

        /// <summary>A list's items into a native array (as blocks, through a kept managed buffer).</summary>
        static void Upload<T>(List<T> list, ref NativeArray<T> a, ref T[] buf) where T : struct
        {
            int n = list.Count;
            Ensure(ref a, Math.Max(1, n));
            if (buf.Length < n) buf = new T[n + n / 4];
            list.CopyTo(0, buf, 0, n);
            NativeArray<T>.Copy(buf, 0, a, 0, n);
        }

        [BurstCompile]
        struct GatherJob : IJob
        {
            [ReadOnly] public NativeArray<float3> Verts;
            [ReadOnly] public NativeArray<int> Corners, Tri;
            [ReadOnly] public NativeArray<sbyte> Sides;
            [ReadOnly] public NativeArray<bool> In;
            public NativeArray<bool> InOut;
            public int Count, Offset;
            public bool UseIn, Select, WriteSelect, Tris;
            public float3 Lo, Hi;
            public float4x4 ToWorld;
            public NativeArray<float3> OutCorners, OutFronts;
            public NativeArray<int> OutIds, OutTri, Out;

            public void Execute()
            {
                int m = 0;
                for (int i = 0; i < Count; i++)
                {
                    if (UseIn && !In[i]) continue;
                    int ia = Corners[3 * i], ib = Corners[3 * i + 1], ic = Corners[3 * i + 2];
                    float3 a = math.transform(ToWorld, Verts[ia]), b = math.transform(ToWorld, Verts[ib]), c = math.transform(ToWorld, Verts[ic]);
                    if (Select)
                    {
                        float3 lo = math.min(a, math.min(b, c)), hi = math.max(a, math.max(b, c));
                        bool inside = !(hi.x < Lo.x || lo.x > Hi.x || hi.y < Lo.y || lo.y > Hi.y || hi.z < Lo.z || lo.z > Hi.z);
                        if (WriteSelect) InOut[i] = inside;
                        if (!inside) continue;
                    }
                    float3 n = math.cross(b - a, c - a);
                    float l2 = math.lengthsq(n);
                    if (l2 < 1e-20f) continue;
                    n /= math.sqrt(l2);
                    OutCorners[3 * m] = a; OutCorners[3 * m + 1] = b; OutCorners[3 * m + 2] = c;
                    OutFronts[m] = n * Sides[i];
                    OutIds[3 * m] = Offset + ia; OutIds[3 * m + 1] = Offset + ib; OutIds[3 * m + 2] = Offset + ic;
                    if (Tris) OutTri[m] = Tri[i];
                    m++;
                }
                Out[0] = m;
            }
        }

        /// <summary>Laid out as UnityEngine.Bounds (centre, then extents).</summary>
        struct Box { public float3 Center, Extents; }

        [BurstCompile]
        struct MovedJob : IJob
        {
            [ReadOnly] public NativeArray<float3> Cur;
            public NativeArray<float3> Prev;
            public int Tris;
            public float Step2;
            public NativeArray<Box> Moved;
            public NativeArray<int> Out;

            public void Execute()
            {
                int m = 0;
                for (int t = 0; t < Tris; t++)
                {
                    int k = 3 * t;
                    float3 a = Cur[k], b = Cur[k + 1], c = Cur[k + 2], pa = Prev[k], pb = Prev[k + 1], pc = Prev[k + 2];
                    if (math.lengthsq(a - pa) <= Step2 && math.lengthsq(b - pb) <= Step2 && math.lengthsq(c - pc) <= Step2) continue;
                    float3 lo = math.min(math.min(math.min(a, b), math.min(c, pa)), math.min(pb, pc));
                    float3 hi = math.max(math.max(math.max(a, b), math.max(c, pa)), math.max(pb, pc));
                    Moved[m++] = new Box { Center = (lo + hi) * 0.5f, Extents = (hi - lo) * 0.5f };
                    Prev[k] = a; Prev[k + 1] = b; Prev[k + 2] = c;
                }
                Out[0] = m;
            }
        }
    }

    /// <summary>
    /// Appends a native array's items to a List as one block copy, through the list's own array (found once by reflection);
    /// item by item when that is not found.
    /// </summary>
    static class ListAccess<T> where T : struct
    {
        static readonly FieldInfo Items = typeof(List<T>).GetField("_items", BindingFlags.NonPublic | BindingFlags.Instance);
        static readonly FieldInfo Size = typeof(List<T>).GetField("_size", BindingFlags.NonPublic | BindingFlags.Instance);
        static readonly FieldInfo Version = typeof(List<T>).GetField("_version", BindingFlags.NonPublic | BindingFlags.Instance);
        static bool _told;

        public static void Append(List<T> list, NativeArray<T> src, int count)
        {
            if (count <= 0) return;
            int at = list.Count;
            if (Items != null && Size != null && Items.FieldType == typeof(T[]) && Size.FieldType == typeof(int))
            {
                if (list.Capacity < at + count) list.Capacity = Math.Max(at + count, 2 * list.Capacity);
                var items = (T[])Items.GetValue(list);
                NativeArray<T>.Copy(src, 0, items, at, count);
                Size.SetValue(list, at + count);
                if (Version != null && Version.FieldType == typeof(int)) Version.SetValue(list, (int)Version.GetValue(list) + 1);
                return;
            }
            if (!_told) { _told = true; Debug.Log("[Surgeo] Triangle gather: List<" + typeof(T).Name + "> internals not found, items appended one by one."); }
            for (int i = 0; i < count; i++) list.Add(src[i]);
        }
    }
}
