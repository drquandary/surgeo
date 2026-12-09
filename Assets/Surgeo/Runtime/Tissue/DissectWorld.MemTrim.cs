using System;
using System.Collections;
using System.Collections.Generic;
using System.Diagnostics;
using System.Runtime.InteropServices;
using UnityEngine;
using UnityEngine.Rendering;
using Debug = UnityEngine.Debug;

namespace Surgeo.Runtime
{
    // -surgeo-mem-trim 1 (default off): the world build holds less memory. The particles, the splats, the physics and the checks are the
    // same; only where the build's working data lives, and for how long, changes. The whole build (TryBuild) runs in ONE frame, and a
    // released ComputeBuffer (and the upload or readback copy of a SetData or GetData) is freed only when that frame ends, so every
    // buffer made and released during the build is held at once at its end (StaticSplatRenderer.LevelSet.cs pools its own for that reason).
    //  (a) the level-set bake (DissectWorld.LevelSet.cs): the CPU work arrays (the sign votes, the label, the band mask: bytes a voxel; the
    //      distance: a float a voxel) and the redistance's two GPU buffers are pooled over the organs instead of made anew for each; the
    //      distance in and out share one array (SetData copies at the call, GetData fills it after). The same kernel, the same iterations,
    //      the same voxels: the same distances. The garbage is collected after a large grid.
    //  (b) each level-set organ's own splat lists (96 + 16 bytes a splat, kept for the whole run before) are emptied once LevelSetEmit has
    //      copied them into the world's lists; only their counts (Band, Pool) are read after that.
    //  (c) the world's splat list is made at its final size (a bound counted from the organs) instead of doubling from 262,144, and emptied
    //      once copied to the CPU array the cuts use (_splatsA); the GPU buffer is filled from that array (the same bytes).
    //  (d) the splat draw meshes (BuildDraw) of the organs that are never cut keep no CPU copy (Mesh.UploadMeshData(true)): 4 vertices of
    //      60 bytes and 6 indices of 4 bytes a splat, all zeros on the CPU (the compute shader writes the GPU vertex buffer every step, as
    //      before). Their vertex layout is read once before that and used by Step. A cut tissue's mesh (LevelSetCut calls SetSubMesh on it at
    //      run time) keeps its copy. The quad index list is one pooled array for all the meshes (the same indices).
    //  (e) the garbage collected where large arrays were dropped (GC.Collect changes no result).
    // -surgeo-mem-trim 2: the same "[Surgeo] mem-trim:" lines with nothing trimmed (a baseline to compare with).
    public sealed partial class DissectWorld
    {
        static int s_MtMode = -1;
        static int MtMode
        {
            get
            {
                if (s_MtMode < 0) { float v = Arg("-surgeo-mem-trim", 0f); s_MtMode = v > 1.5f ? 2 : (v > 0.5f ? 1 : 0); }
                return s_MtMode;
            }
        }
        /// <summary>-surgeo-mem-trim 1: trim.</summary>
        static bool MemTrim => MtMode == 1;
        /// <summary>-surgeo-mem-trim 1 or 2: the mem-trim log lines.</summary>
        static bool MemLog => MtMode >= 1;
        static bool s_MtAnnounced;

        byte[] _mtB0, _mtB1; float[] _mtF; int[] _mtIdx;
        ComputeBuffer _mtRdA, _mtRdB;
        long _mtCells, _mtCellsMax, _mtCellsSum, _mtGpuMade; int _mtBakes, _mtGrows, _mtBig;
        long _mtListBytes, _mtListEntries; int _mtListOrgans;
        long _mtMeshBytes, _mtMeshKeptBytes; int _mtMeshOrgans, _mtMeshKeptOrgans;
        long _mtSplatBound, _mtSplatOldCap, _mtSplatCount; int _mtSplatBoundMiss;
        int _mtCollects; double _mtGcMs;
        readonly Dictionary<Organ, int[]> _mtLayout = new Dictionary<Organ, int[]>();

        // ---------------------------------------------------------------- the build's hooks

        /// <summary>LevelSetBegin: the start of the splat part of the build.</summary>
        void MtBegin()
        {
            if (!MemLog) return;
            if (!s_MtAnnounced)
            {
                s_MtAnnounced = true;
                Debug.Log(MemTrim
                    ? "[Surgeo] mem-trim on (-surgeo-mem-trim 1): the world build pools the level-set work arrays and redistance GPU buffers over the organs, empties each level-set organ's splat lists after the copy, makes the splat list at its size and empties it after the copy, keeps no CPU copy of the never-cut organs' splat draw meshes, and collects the garbage where large arrays were dropped; the simulation is the same."
                    : "[Surgeo] mem-trim log only (-surgeo-mem-trim 2): the mem-trim lines, nothing trimmed.");
            }
            _mtCells = _mtCellsMax = _mtCellsSum = _mtGpuMade = 0; _mtBakes = _mtGrows = _mtBig = 0;
            _mtListBytes = _mtListEntries = 0; _mtListOrgans = 0;
            _mtMeshBytes = _mtMeshKeptBytes = 0; _mtMeshOrgans = _mtMeshKeptOrgans = 0;
            _mtSplatBound = _mtSplatOldCap = _mtSplatCount = 0; _mtSplatBoundMiss = 0;
            _mtCollects = 0; _mtGcMs = 0;
            MtPhase("before the level-set bakes");
        }

        /// <summary>LevelSetBake: the voxels of this organ's grid (logged and counted, trimmed or not).</summary>
        void MtNoteCells(long cells)
        {
            _mtCells = cells; _mtBakes++; _mtCellsSum += cells;
            if (cells > _mtCellsMax) _mtCellsMax = cells;
        }

        /// <summary>LevelSetBake (trim): the pooled vote array (cleared to the grid's size), with the label and distance pools made large enough.</summary>
        byte[] MtWork(long cells)
        {
            if (_mtB0 == null || _mtB0.LongLength < cells || _mtB1 == null || _mtB1.LongLength < cells || _mtF == null || _mtF.LongLength < cells)
            {
                long cap = Math.Max(cells, (_mtB0 != null ? _mtB0.LongLength : 0) * 3 / 2);
                _mtB0 = null; _mtB1 = null; _mtF = null;
                MtCollect();
                _mtB0 = new byte[cap]; _mtB1 = new byte[cap]; _mtF = new float[cap];
                _mtGrows++;
                return _mtB0;      // new: all zero
            }
            Array.Clear(_mtB0, 0, (int)cells);
            return _mtB0;
        }

        /// <summary>LevelSetBake (trim): a pooled byte array cleared over the grid (0: the votes, then the band mask; 1: the label).</summary>
        byte[] MtClear(int slot, long cells)
        {
            byte[] a = slot == 0 ? _mtB0 : _mtB1;
            Array.Clear(a, 0, (int)cells);
            return a;
        }

        /// <summary>LevelSetBake (trim): the pooled distance array (every voxel of the grid is written before it is read).</summary>
        float[] MtPhi() => _mtF;

        /// <summary>
        /// PaperRedistanceDist with pooled GPU buffers, in place: the same ping-pong of the PaperRedistance kernel over the same dims and
        /// iteration count (the largest side); the kernel reads _RdIn and writes _RdOut only inside the dims, so a larger buffer reads the same.
        /// </summary>
        float[] MtRedist(ComputeShader cs, float[] phi, int nx, int ny, int nz)
        {
            int count = nx * ny * nz;
            int gx = (nx + 7) / 8, gy = (ny + 7) / 8, gz = (nz + 7) / 8;
            if (gx > 65535 || gy > 65535 || gz > 65535) throw new ArgumentException("image too large for one dispatch");
            int iter = Mathf.Max(nx, Mathf.Max(ny, nz));
            int kIt = cs.FindKernel("PaperRedistance");
            MtBuf(ref _mtRdA, count); MtBuf(ref _mtRdB, count);
            ComputeBuffer a = _mtRdA, b = _mtRdB;
            a.SetData(phi, 0, 0, count);
            cs.SetInts("_RdDims", nx, ny, nz, 0);
            for (int i = 0; i < iter; i++)
            {
                cs.SetBuffer(kIt, "_RdIn", a); cs.SetBuffer(kIt, "_RdOut", b);
                cs.Dispatch(kIt, gx, gy, gz);
                var t = a; a = b; b = t;
            }
            a.GetData(phi, 0, 0, count);
            return phi;
        }

        void MtBuf(ref ComputeBuffer b, int count)
        {
            if (b != null && b.count >= count) return;
            int cap = Mathf.Max(count, b != null ? b.count + b.count / 2 : 0);
            b?.Release();
            b = new ComputeBuffer(cap, 4);
            _mtGpuMade += 4L * cap;
        }

        /// <summary>LevelSetPrepare, after the bake: a line for a large grid, and (trim) its garbage collected.</summary>
        void MtAfterBake(string organ)
        {
            long cells = _mtCells; _mtCells = 0;      // an organ whose grid was refused (over 100M) never set it: 0
            if (!MemLog || cells < 16_000_000L) return;
            _mtBig++;
            // the old path's arrays for this grid: votes, label and mask (a byte each), the distance in and out (a float each); on the GPU two floats
            Debug.Log("[Surgeo] mem-trim: level-set grid of '" + organ + "': " + (cells / 1e6).ToString("0.0") + " M voxels (the old path makes " + Gb(11L * cells) +
                      " GB of CPU arrays and " + Gb(8L * cells) + " GB of GPU buffers for it, held to the end of the frame)" + (MemTrim ? "; pooled, garbage collected" : "") + "; " + MtNow() + ".");
            if (MemTrim) MtCollect();
        }

        /// <summary>LevelSetEmit, after the copy: the organ's own lists (trim: emptied; their counts Band and Pool stay).</summary>
        void MtEmitted(LsOrgan lo)
        {
            if (!MemLog) return;
            _mtListOrgans++; _mtListEntries += lo.S.Count;
            _mtListBytes += 96L * lo.S.Capacity + 16L * lo.L.Capacity;
            if (!MemTrim) return;
            lo.S.Clear(); lo.S.TrimExcess(); lo.L.Clear(); lo.L.TrimExcess();
        }

        /// <summary>
        /// Before the splat loop: a bound on the splats it adds, organ by organ as the loop goes (a level-set organ: its band and pool; else its
        /// surface, the fill at most per^3 a particle, and a tissue's spares). Trim: the list (and the level-set list) made at that size.
        /// </summary>
        void MtPresize(List<WSplat> splats, List<int>[] nodesOf, int fillPer)
        {
            if (!MemLog) return;
            long bound = 0, lsBound = 0;
            for (int i = 0; i < _organs.Count; i++)
            {
                Organ o = _organs[i];
                if (_ls.TryGetValue(o, out LsOrgan lo)) { long k = lo.S.Count + (lo.Cuttable ? lo.Pool : 0); bound += k; lsBound += k; continue; }
                bound += o.SplatAt.Count;
                if (fillPer > 0 && !o.Lining && nodesOf != null && i < nodesOf.Length && nodesOf[i] != null) { long per = o.IsTissue ? fillPer : 1; bound += per * per * per * nodesOf[i].Count; }
                if (o.IsTissue) bound += o.Data != null ? Mathf.Clamp(2 * o.SplatAt.Count, 4096, 32768) : 4096;
            }
            _mtSplatBound = bound;
            if (!MemTrim || bound > 200_000_000L) return;
            if (bound > splats.Capacity) splats.Capacity = (int)bound;
            if (lsBound > _lsAll.Capacity) _lsAll.Capacity = (int)lsBound;
        }

        /// <summary>After the splat loop, before the GPU part: (trim) the garbage collected first, then a line.</summary>
        void MtGathered(List<WSplat> splats)
        {
            if (!MemLog) return;
            _mtSplatCount = splats.Count;
            long cap = 1 << 18; while (cap < splats.Count) cap *= 2;
            _mtSplatOldCap = cap;
            if (splats.Count > _mtSplatBound) _mtSplatBoundMiss = 1;
            if (MemTrim) MtCollect();
            MtPhase("splats gathered (" + splats.Count + ", list room " + splats.Capacity + ")");
        }

        /// <summary>After _splatsA = splats.ToArray() (trim): the list emptied; the count is _splatsA.Length from here on.</summary>
        void MtDropList(List<WSplat> splats)
        {
            if (!MemTrim) return;
            splats.Clear(); splats.TrimExcess();
        }

        /// <summary>BuildDraw (trim): the quad index list, pooled (the same indices for every mesh; the caller writes the first 6 x count).</summary>
        int[] MtQuadIndex(int need)
        {
            if (_mtIdx == null || _mtIdx.Length < need) { _mtIdx = null; _mtIdx = new int[need]; }
            return _mtIdx;
        }

        /// <summary>BuildDraw, after the mesh is made: (trim) a never-cut organ's mesh drops its CPU copy; its vertex layout kept for Step.</summary>
        void MtMeshUpload(Organ o)
        {
            if (!MemLog || o.Mesh == null) return;
            long bytes = (long)o.Mesh.vertexCount * o.Mesh.GetVertexBufferStride(0) + 4L * 6 * o.SplatCount;
            if (o.IsTissue || !MemTrim) { _mtMeshKeptOrgans++; _mtMeshKeptBytes += bytes; return; }      // a cut tissue: LevelSetCut calls SetSubMesh on it at run time
            Mesh m = o.Mesh;
            _mtLayout[o] = new[]
            {
                m.GetVertexBufferStride(0), m.GetVertexAttributeOffset(VertexAttribute.Normal), m.GetVertexAttributeOffset(VertexAttribute.Color),
                m.GetVertexAttributeOffset(VertexAttribute.TexCoord0), m.GetVertexAttributeOffset(VertexAttribute.TexCoord1),
                m.GetVertexAttributeOffset(VertexAttribute.TexCoord2), m.GetVertexAttributeOffset(VertexAttribute.TexCoord3)
            };
            m.UploadMeshData(true);
            _mtMeshOrgans++; _mtMeshBytes += bytes;
        }

        // Step: the vertex layout (cached for a mesh with no CPU copy; else asked of the mesh, as before)
        int MtStride(Organ o) => _mtLayout.TryGetValue(o, out int[] l) ? l[0] : o.Mesh.GetVertexBufferStride(0);
        int MtOff(Organ o, VertexAttribute a, int slot) => _mtLayout.TryGetValue(o, out int[] l) ? l[slot] : o.Mesh.GetVertexAttributeOffset(a);

        /// <summary>The end of a build: the pools dropped, (trim) the garbage collected, the summary line; two more lines once the frame's frees are done.</summary>
        void MtBuildEnd()
        {
            if (!MemLog) return;
            long poolCpu = (_mtB0?.LongLength ?? 0) + (_mtB1?.LongLength ?? 0) + 4L * (_mtF?.LongLength ?? 0) + 4L * (_mtIdx?.LongLength ?? 0);
            long poolGpu = 4L * ((_mtRdA?.count ?? 0) + (_mtRdB?.count ?? 0));
            MtDropPools();
            if (MemTrim) MtCollect();
            var sb = new System.Text.StringBuilder("[Surgeo] mem-trim: build done: ");
            sb.Append("level-set bakes ").Append(_mtBakes).Append(", largest grid ").Append((_mtCellsMax / 1e6).ToString("0.0")).Append(" M voxels, ")
              .Append((_mtCellsSum / 1e6).ToString("0.0")).Append(" M in all (the old path: ").Append(Gb(11L * _mtCellsSum)).Append(" GB of CPU arrays made and dropped, ")
              .Append(Gb(8L * _mtCellsSum)).Append(" GB of GPU buffers held to the end of the frame)");
            if (MemTrim) sb.Append("; pooled: ").Append(Gb(poolCpu)).Append(" GB CPU, ").Append(Gb(poolGpu)).Append(" GB GPU at the end (").Append(Gb(_mtGpuMade)).Append(" GB of GPU buffers made, grown ").Append(_mtGrows).Append(" times), dropped now");
            sb.Append("; level-set organs' own splat lists: ").Append(_mtListOrgans).Append(" organs, ").Append(_mtListEntries).Append(" splats, ").Append(Gb(_mtListBytes)).Append(" GB").Append(MemTrim ? " emptied after the copy" : " kept (the old path)");
            sb.Append("; world splats ").Append(_mtSplatCount).Append(", bound ").Append(_mtSplatBound).Append(_mtSplatBoundMiss > 0 ? " (PASSED: the list grew past it)" : "")
              .Append(MemTrim ? ", the list made at the bound (" + Gb(96L * Math.Max(_mtSplatBound, _mtSplatCount)) + " GB) and emptied after the copy" : ", the list doubled to " + _mtSplatOldCap + " (" + Gb(96L * _mtSplatOldCap) + " GB) and kept to the end of the build");
            sb.Append("; draw meshes: ").Append(MemTrim ? "CPU copy dropped for " + _mtMeshOrgans + " never-cut organs (" + Gb(_mtMeshBytes) + " GB), kept for " : "CPU copy kept for ")
              .Append(_mtMeshKeptOrgans).Append(" (").Append(Gb(_mtMeshKeptBytes)).Append(" GB)");
            if (MemTrim) sb.Append("; garbage collected ").Append(_mtCollects).Append(" times (").Append(_mtGcMs.ToString("0")).Append(" ms)");
            sb.Append("; now ").Append(MtNow()).Append('.');
            Debug.Log(sb.ToString());
            if (isActiveAndEnabled) StartCoroutine(MtLater());
        }

        IEnumerator MtLater()
        {
            for (int f = 0; f < 30; f++) yield return null;
            MtPhase("30 frames after the build (the frame's GPU frees done)");
            for (int f = 0; f < 870; f++) yield return null;
            MtPhase("900 frames after the build");
        }

        /// <summary>Release(): the pools and the layouts.</summary>
        void MtRelease()
        {
            MtDropPools();
            _mtLayout.Clear();
        }

        void MtDropPools()
        {
            _mtB0 = null; _mtB1 = null; _mtF = null; _mtIdx = null;
            _mtRdA?.Release(); _mtRdA = null; _mtRdB?.Release(); _mtRdB = null;
        }

        void MtCollect()
        {
            var w = Stopwatch.StartNew();
            GC.Collect();
            _mtGcMs += w.Elapsed.TotalMilliseconds; _mtCollects++;
        }

        // ---------------------------------------------------------------- measuring

        void MtPhase(string what)
        {
            if (!MemLog) return;
            Debug.Log("[Surgeo] mem-trim: " + what + ": " + MtNow() + ".");
        }

        static string Gb(long bytes) => (bytes / 1073741824.0).ToString("0.00");

        static string MtNow()
        {
            long priv = -1, ws = -1;
            try
            {
                var c = new ProcessMemoryCountersEx { cb = (uint)Marshal.SizeOf(typeof(ProcessMemoryCountersEx)) };
                if (K32GetProcessMemoryInfo(GetCurrentProcess(), ref c, c.cb)) { priv = (long)c.PrivateUsage.ToUInt64(); ws = (long)c.WorkingSetSize.ToUInt64(); }
            }
            catch (Exception) { }
            if (priv < 0)
            {
                try { using (var p = Process.GetCurrentProcess()) { priv = p.PrivateMemorySize64; ws = p.WorkingSet64; } }
                catch (Exception) { }
            }
            var sb = new System.Text.StringBuilder();
            sb.Append("process private ").Append(priv >= 0 ? Gb(priv) : "n/a").Append(" GB, working set ").Append(ws >= 0 ? Gb(ws) : "n/a").Append(" GB, managed heap ")
              .Append(Gb(UnityEngine.Profiling.Profiler.GetMonoHeapSizeLong())).Append(" GB (in use ").Append(Gb(UnityEngine.Profiling.Profiler.GetMonoUsedSizeLong()))
              .Append(" GB, live estimate ").Append(Gb(GC.GetTotalMemory(false))).Append(" GB), Unity native ").Append(Gb(UnityEngine.Profiling.Profiler.GetTotalAllocatedMemoryLong()))
              .Append(" GB allocated, ").Append(Gb(UnityEngine.Profiling.Profiler.GetTotalReservedMemoryLong())).Append(" GB reserved");
            long gfx = UnityEngine.Profiling.Profiler.GetAllocatedMemoryForGraphicsDriver();
            if (gfx > 0) sb.Append(", graphics driver ").Append(Gb(gfx)).Append(" GB");
            return sb.ToString();
        }

        [StructLayout(LayoutKind.Sequential)]
        struct ProcessMemoryCountersEx
        {
            public uint cb, PageFaultCount;
            public UIntPtr PeakWorkingSetSize, WorkingSetSize, QuotaPeakPagedPoolUsage, QuotaPagedPoolUsage, QuotaPeakNonPagedPoolUsage, QuotaNonPagedPoolUsage, PagefileUsage, PeakPagefileUsage, PrivateUsage;
        }
        [DllImport("kernel32.dll")] static extern IntPtr GetCurrentProcess();
        [DllImport("kernel32.dll")] static extern bool K32GetProcessMemoryInfo(IntPtr process, ref ProcessMemoryCountersEx counters, uint size);
    }
}
