using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Threading.Tasks;
using Unity.Mathematics;
using UnityEngine;
using UnityEngine.Rendering;
using Debug = UnityEngine.Debug;

namespace Surgeo.Runtime
{
    // Level-set splats for the world's organs (-surgeo-world-levelset N, -surgeo-world-levelset-organs A+B, -surgeo-world-levelset-max M).
    // The paper draws an organ's surface from its particle volume: every splat has a signed distance to the surface (positive inside),
    // a gradient normal, and is drawn only near the zero level (xpbd_3d_quad_splat_ms.glsl 459-460), pushed onto it (259) as a quad
    // of 0.35 particle radii (262-282). Here, for each chosen organ: an occupancy at (lattice spacing / N) (inside the organ's mesh by
    // two ray-parity votes of three, and in a lattice cell holding one of the organ's particles: the label volume cut into particle
    // cells), its signed distance (the paper's image_redist_3d_cs: zero level half a voxel out), N^3 splats a lattice cell, those with
    // distance in [-0.05, +0.55] spacings kept (dissectible_image_builder_cs.glsl 639-668: dist 0.25 sdf, normal minus the gradient),
    // each bound to the lattice particles by Bind. The organ then has no BakeShell skin and no fill, and no contact cull.
    // SkinLevelSet (the compute shader) writes the quads. Off unless the switch is given.
    public sealed partial class DissectWorld
    {
        sealed class LsOrgan
        {
            public List<WSplat> S = new List<WSplat>(); public List<Vector4> L = new List<Vector4>(); public int Base;
            public bool Cuttable; public int Band, Pool; public float Rad;      // a cut tissue: its band splats, the spare pool after them
            public int N;                                                      // splats a particle side (the fine lattice takes -surgeo-world-levelset-fine-n)
            public Dictionary<long, float> Dmin;                               // a cut tissue: the least distance (spacings) of each sub-cell with no stored splat
            public Dictionary<long, int> Map;                                  // particle * N^3 + sub-cell -> splat (local index in the organ range)
        }

        int _lsN, _lsFineN;
        string[] _lsNames;
        long _lsBudget, _lsTotal;
        readonly Dictionary<Organ, LsOrgan> _ls = new Dictionary<Organ, LsOrgan>();
        readonly List<Vector4> _lsAll = new List<Vector4>();
        ComputeBuffer _gSplatLs;
        int _kLs = -1;
        long _lsUnbound, _lsExcluded, _lsCarved;
        bool _lsCutOn;
        int _lsCutLogs;
        readonly HashSet<int> _lsDirty = new HashSet<int>();
        readonly Dictionary<string, long> _lsWho = new Dictionary<string, long>();

        void LevelSetBegin()
        {
            _ls.Clear(); _lsAll.Clear(); _lsTotal = 0; _lsUnbound = 0; _lsExcluded = 0; _lsCarved = 0; _lsWho.Clear();
            _lsDirty.Clear(); _lsCutLogs = 0;
            _lsCutOn = Arg("-surgeo-world-levelset-cut", 0f) > 0.5f;
            _lsN = Mathf.Clamp(Mathf.RoundToInt(Arg("-surgeo-world-levelset", 0f)), 0, 8);
            _lsFineN = Mathf.Clamp(Mathf.RoundToInt(Arg("-surgeo-world-levelset-fine-n", 2f)), 1, 8);
            _lsBudget = (long)Arg("-surgeo-world-levelset-max", 3000000f);
            _lsNames = null;
            if (_lsN <= 0) return;
            string s = SurgeoCommandLine.RawValue("-surgeo-world-levelset-organs");
            if (string.IsNullOrEmpty(s) || s.StartsWith("-")) { Debug.LogWarning("[Surgeo] levelset: N=" + _lsN + " but no -surgeo-world-levelset-organs given: nothing changed."); _lsN = 0; return; }
            _lsNames = s.ToLowerInvariant().Split('+');
        }

        bool LevelSetNamed(Organ o)
        {
            string a = o.Name.ToLowerInvariant(), b = a.Replace('_', ' ');
            foreach (string n in _lsNames)
            {
                string m = n.Trim();
                if (m.Length == 0) continue;
                if (a.Contains(m) || b.Contains(m.Replace('_', ' '))) return true;
            }
            return false;
        }

        /// <summary>Makes the organ's level-set splats if it is chosen; false (the old surface) when it is not chosen or the budget would be passed.</summary>
        bool LevelSetPrepare(Organ o, int organIndex)
        {
            if (_lsN <= 0 || _lsNames == null || o.Lining || !LevelSetNamed(o)) return false;
            if (o.IsTissue && !_lsCutOn) { Debug.LogWarning("[Surgeo] levelset: " + o.Name + " is a cut tissue and -surgeo-world-levelset-cut is off: old surface kept."); return false; }
            int[] tris = o.Tris != null && o.Tris.Length > 0 ? o.Tris : o.AllTris;
            if (o.V == null || o.V.Length == 0 || tris == null || tris.Length < 3) return false;
            var watch = Stopwatch.StartNew();
            var lo = new LsOrgan { N = o.Fine && _fine != null ? _lsFineN : _lsN };
            if (o.IsTissue)
            {
                // a cut tissue: a map from each particle's sub-cells to its splats, and a pool of spares after them for the particles a cut reaches
                lo.Cuttable = true; lo.Map = new Dictionary<long, int>(); lo.Dmin = new Dictionary<long, float>();
                int nodes = 0;
                for (int q = 0; q < _info.Length; q++) if (((_info[q] >> 16) & 0xFFF) == organIndex) nodes++;
                lo.Pool = Mathf.Clamp(lo.N * lo.N * lo.N * nodes, 4096, 300000);
            }
            long kept = LevelSetBake(o, tris, organIndex, lo);
            if (kept < 0) return false;      // the grid was too large: warned in LevelSetBake
            if (kept == 0) { Debug.LogWarning("[Surgeo] levelset: " + o.Name + " kept no splats (an open mesh, or no particles of its own): old surface kept."); return false; }
            if (_lsTotal + lo.S.Count > _lsBudget)
            {
                Debug.LogWarning("[Surgeo] levelset: " + o.Name + " would pass the budget (at least " + (_lsTotal + lo.S.Count) + " > " + _lsBudget + " splats): old surface kept.");
                return false;
            }
            _lsTotal += lo.S.Count;
            lo.Band = lo.S.Count;
            _ls[o] = lo;
            Debug.Log("[Surgeo] levelset: " + o.Name + ": " + lo.S.Count + " splats (" + (lo.S.Count * 352L / 1048576f).ToString("0") + " MB) in " + watch.ElapsedMilliseconds + " ms" + (lo.Cuttable ? "; cut tissue: pool of " + lo.Pool + " spare splats (" + (lo.Pool * 352L / 1048576f).ToString("0") + " MB)" : "") + ".");
            return true;
        }

        /// <summary>Called in the splat loop: a chosen organ's splats go in the list in one range of the first submesh; true when it was one.</summary>
        bool LevelSetEmit(Organ o, List<WSplat> splats)
        {
            if (!_ls.TryGetValue(o, out LsOrgan lo)) return false;
            o.SplatFirst = splats.Count;
            lo.Base = _lsAll.Count;
            if (lo.Cuttable)
            {
                // the spares: hidden (distance below zero) until a cut gives one a place
                o.SpareFirst = o.SplatFirst + lo.S.Count; o.SpareCount = lo.Pool; o.SpareUsed = 0; o.SpareWarned = false;
                var empty = new WSplat { Rest = o.V[0], N = Vector3.up, N0 = new int4(-1, -1, -1, -1), N1 = new int4(-1, -1, -1, -1) };
                for (int e = 0; e < lo.Pool; e++) { lo.S.Add(empty); lo.L.Add(new Vector4(-1f, lo.Rad, 0f, 0f)); }
            }
            splats.AddRange(lo.S); _lsAll.AddRange(lo.L);
            o.SplatCount = lo.S.Count;
            var starts = new int[o.SubCount + 1];
            for (int sm = 1; sm <= o.SubCount; sm++) starts[sm] = o.SplatCount;
            _subStarts[o] = starts;
            return true;
        }

        void LevelSetUpload()
        {
            if (_ls.Count == 0) return;
            _gSplatLs?.Release();
            _gSplatLs = new ComputeBuffer(Mathf.Max(1, _lsAll.Count), 16);
            if (_lsAll.Count > 0) _gSplatLs.SetData(_lsAll);
            _kLs = _cs.FindKernel("SkinLevelSet");
            var names = new System.Text.StringBuilder();
            foreach (var kv in _ls) names.Append(names.Length > 0 ? "; " : "").Append(kv.Key.Name).Append(": ").Append(kv.Value.Band > 0 ? kv.Value.Band : kv.Value.S.Count).Append(" splats (").Append(((kv.Value.Band > 0 ? kv.Value.Band : kv.Value.S.Count) * 352L / 1048576f).ToString("0")).Append(" MB)");
            Debug.Log("[Surgeo] levelset: N=" + _lsN + ", organs " + names + "; total " + _lsTotal + " splats (" + (_lsTotal * 352L / 1048576f).ToString("0") + " MB: 96 B splat, 16 B level set, 240 B vertices); " + _lsUnbound + " candidates unbound, " + _lsExcluded + " sub-voxels inside the mesh left out because a neighbour owns their cell (" + _lsCarved + " voxel distances carved by a neighbour mesh distance); unbound candidates by cell owner: " + WhoText() + "; skin and fill skipped.");
        }

        string WhoText()
        {
            if (_lsWho.Count == 0) return "none";
            var sb = new System.Text.StringBuilder();
            foreach (var kv in _lsWho) sb.Append(sb.Length > 0 ? ", " : "").Append(kv.Key).Append(' ').Append(kv.Value);
            return sb.ToString();
        }

        /// <summary>The changed level-set entries to the GPU (with FlushCut's other uploads), in runs.</summary>
        void LevelSetFlush()
        {
            if (_lsDirty.Count == 0 || _gSplatLs == null) { _lsDirty.Clear(); return; }
            var idx = new List<int>(_lsDirty); idx.Sort();
            int start = idx[0], len = 1;
            for (int q = 1; q <= idx.Count; q++)
            {
                if (q < idx.Count && idx[q] == start + len) { len++; continue; }
                _gSplatLs.SetData(_lsAll, start, start, len);
                if (q < idx.Count) { start = idx[q]; len = 1; }
            }
            _lsDirty.Clear();
        }

        /// <summary>
        /// A sweep through a level-set tissue (xpbd_3d_lsm_region_cut_cs.glsl 211-265, cut_splats; xpbd_3d_lsm_set_cut_dist_cs.glsl 323-348):
        /// each particle near the cut's plane takes its N^3 splats (the stored ones, or spares from the pool for the deep ones, which
        /// have rest distance beyond the drawn band) and each splat's distance becomes min(distance, cut distance), the cut distance
        /// positive on the particle's own side of the cut (side A: cut_dist, side B: -cut_dist), in spacings, and its normal the cut's
        /// where the cut wins by 0.25 spacings. Returns false for an organ that is not a level-set tissue (the old path runs).
        /// </summary>
        bool LevelSetCut(Organ fo, int organIndex, Vector3[] x, Vector3 c, Vector3 nAvg, Sweep w, List<int> cutNodes, float nl)
        {
            if (!_ls.TryGetValue(fo, out LsOrgan lo) || !lo.Cuttable) return false;
            if (_fCut == null || nl <= 1e-12f || cutNodes == null) return true;
            int N = lo.N, N3 = N * N * N, touched = 0, hit = 0, alloc = 0;
            foreach (int a in cutNodes)
            {
                if (_nearStamp[a] != _stamp || ((_info[a] >> 16) & 0xFFF) != organIndex || (_info[a] & Loose) != 0) continue;
                float spc = (_info[a] & FineBit) != 0 && _fine != null ? _fine.H : _h;
                float dp = Vector3.Dot(x[a] - c, nAvg);
                if (Mathf.Abs(dp) > 1.25f * spc) continue;
                touched++;
                float side = dp >= 0f ? 1f : -1f;
                float3x3 F = _fCut[a];
                float det = math.determinant(F);
                if (!(math.abs(det) > 1e-3f) || !(math.abs(det) < 1e3f)) F = float3x3.identity;
                Vector3 nw = -side * nAvg;      // the cut face of this side looks across the cut
                float3 nr = math.normalizesafe(math.mul(math.transpose(F), (float3)nw), (float3)nw);
                for (int sub = 0; sub < N3; sub++)
                {
                    long key = (long)a * N3 + sub;
                    bool have = lo.Map.TryGetValue(key, out int li);
                    float cur;      // the splat distance now (spacings): only ever lowered, negatives kept (xpbd_3d_lsm_region_cut_cs.glsl:211)
                    if (have) cur = _lsAll[lo.Base + li].x;
                    else if (!lo.Dmin.TryGetValue(key, out cur)) continue;
                    if (cur < 0f && !have) continue;      // outside the mesh or cut away: never drawn again
                    Vector3 rest;
                    if (have) rest = _splatsA[fo.SplatFirst + li].Rest;
                    else
                    {
                        int ix = sub % N, iy = (sub / N) % N, iz = sub / (N * N);
                        rest = _rest[a] + new Vector3((ix + 0.5f) / N - 0.5f, (iy + 0.5f) / N - 0.5f, (iz + 0.5f) / N - 0.5f) * spc;
                    }
                    Vector3 pos = x[a] + (Vector3)math.mul(F, (float3)(rest - _rest[a]));
                    float dpl = Vector3.Dot(pos - c, nAvg);
                    float cd = side * dpl / spc;      // positive on this particle side
                    if (cd >= cur) continue;
                    Vector3 foot = pos - nAvg * dpl;
                    if (!Crosses(foot - nAvg * (0.5f * spc), foot + nAvg * (0.5f * spc), in w)) continue;      // within the cut quad
                    if (!have)
                    {
                        float nm = Mathf.Min(cur, cd);
                        lo.Dmin[key] = nm;
                        if (nm < 0f || nm >= 0.55f) continue;      // not drawn: only the distance is kept
                        if (fo.SpareUsed >= fo.SpareCount)
                        {
                            if (!fo.SpareWarned) { fo.SpareWarned = true; Debug.LogWarning("[Surgeo] levelset cut: " + fo.Name + " has used all " + fo.SpareCount + " spare splats; later cut faces are not drawn."); }
                            continue;
                        }
                        li = fo.SpareFirst - fo.SplatFirst + fo.SpareUsed++;
                        int gi = fo.SplatFirst + li;
                        _splatsA[gi] = new WSplat { Rest = rest, N = nr, N0 = new int4(a, -1, -1, -1), N1 = new int4(-1, -1, -1, -1), W0 = new float4(1f, 0f, 0f, 0f) };
                        _splatNode0[gi] = a; _dirtySplats.Add(gi);
                        lo.Map[key] = li;
                        _lsAll[lo.Base + li] = new Vector4(nm, lo.Rad, 0f, 0f);
                        _lsDirty.Add(lo.Base + li);
                        alloc++;
                        continue;
                    }
                    Vector4 e = _lsAll[lo.Base + li];
                    if (cd < e.x - 0.25f)
                    {
                        WSplat sp = _splatsA[fo.SplatFirst + li]; sp.N = nr; _splatsA[fo.SplatFirst + li] = sp; _dirtySplats.Add(fo.SplatFirst + li);
                    }
                    e.x = Mathf.Min(e.x, cd);
                    _lsAll[lo.Base + li] = e; _lsDirty.Add(lo.Base + li);
                    hit++;
                }
            }
            _splatEdits++;
            if (_lsCutLogs++ < 40 || _lsCutLogs % 20 == 0)
                Debug.Log("[Surgeo] levelset cut: " + fo.Name + ": " + touched + " particles touched, " + hit + " splats took the cut distance, " + alloc + " spares allocated, pool left " + (fo.SpareCount - fo.SpareUsed) + " of " + fo.SpareCount + ".");
            return true;
        }

        void LevelSetBind(CommandBuffer cmd, ComputeShader cs)
        {
            if (_kLs < 0 || _gSplatLs == null) return;
            cmd.SetComputeBufferParam(cs, _kLs, "_Splats", _gSplats); cmd.SetComputeBufferParam(cs, _kLs, "_SplatLs", _gSplatLs);
            cmd.SetComputeBufferParam(cs, _kLs, "_Info", _gInfo); cmd.SetComputeBufferParam(cs, _kLs, "_X", _gX);
            cmd.SetComputeBufferParam(cs, _kLs, "_Rest", _gRest); cmd.SetComputeBufferParam(cs, _kLs, "_NodeFRead", _gNodeF); cmd.SetComputeBufferParam(cs, _kLs, "_NodeAffRead", _gNodeAff);
            if (_gSplatCol != null) cmd.SetComputeBufferParam(cs, _kLs, "_SplatCol", _gSplatCol);
        }

        /// <summary>Draws the organ with SkinLevelSet when it is a level-set organ (the caller's other parameters are set already).</summary>
        bool LevelSetDispatch(CommandBuffer cmd, ComputeShader cs, Organ o)
        {
            if (_kLs < 0 || !_ls.TryGetValue(o, out LsOrgan lo)) return false;
            cmd.SetComputeIntParam(cs, "_LsBase", lo.Base); cmd.SetComputeIntParam(cs, "_LsN", lo.N);
            cmd.SetComputeBufferParam(cs, _kLs, "_Vertices", o.Vb);
            cmd.DispatchCompute(cs, _kLs, (o.SplatCount + 63) / 64, 1, 1);
            return true;
        }

        void LevelSetRelease()
        {
            _gSplatLs?.Release(); _gSplatLs = null; _kLs = -1;
        }

        // ------------------------------------------------------------------ the distance field

        /// <summary>
        /// Fills lo with the organ's kept splats (rest place, outward normal, binding; level set: x distance in particle spacings
        /// positive inside, y particle radius). Returns the count, or -1 when the grid would be too large.
        /// </summary>
        long LevelSetBake(Organ o, int[] tris, int organIndex, LsOrgan lo)
        {
            int N = lo.N;
            lo.Rad = 0.5f * (o.Fine && _fine != null ? _fine.H : _coarse.H);
            Lat L = o.Fine && _fine != null ? _fine : _coarse;
            Vector3 _origin = L.Origin;
            float h = L.H, s = h / N;
            // kept: the distance the shader draws, [0, 0.5) spacings, and a small margin
            const float inLo = -0.05f, inHi = 0.55f;
            float band = (inHi * h) + 3f * s;
            Vector3 vmin = o.V[0], vmax = o.V[0];
            foreach (Vector3 v in o.V) { vmin = Vector3.Min(vmin, v); vmax = Vector3.Max(vmax, v); }
            float margin = band + h;
            // sample m (an integer per axis) lies at _origin + (m + 0.5 - 0.5 N) s: the sub-cell centres of the lattice cells (a node at the cell's middle)
            var m0 = new int[3]; var dim = new int[3];
            for (int a = 0; a < 3; a++)
            {
                m0[a] = Mathf.FloorToInt((vmin[a] - margin - _origin[a]) / s - 0.5f + 0.5f * N);
                int m1 = Mathf.CeilToInt((vmax[a] + margin - _origin[a]) / s - 0.5f + 0.5f * N);
                dim[a] = m1 - m0[a] + 1;
            }
            long cells = (long)dim[0] * dim[1] * dim[2];
            if (cells > 120_000_000L) { Debug.LogWarning("[Surgeo] levelset: " + o.Name + " needs a " + dim[0] + " x " + dim[1] + " x " + dim[2] + " grid: old surface kept."); return -1; }
            int nx = dim[0], ny = dim[1], nz = dim[2], nxy = nx * ny;
            Vector3 O = _origin + (new Vector3(m0[0], m0[1], m0[2]) + Vector3.one * (0.5f - 0.5f * N)) * s;     // sample (0,0,0)
            // the triangles in sample units
            var vc = new Vector3[o.V.Length];
            for (int i = 0; i < vc.Length; i++) vc[i] = (o.V[i] - O) / s;
            // the sign: ray parity along each axis, a point inside with two votes of three (the surface need not be closed)
            var votes = new byte[cells];
            int[] dims = { nx, ny, nz };
            for (int axis = 0; axis < 3; axis++)
            {
                int b = (axis + 1) % 3, cc = (axis + 2) % 3;
                int nb = dims[b], nc = dims[cc], na = dims[axis];
                var lines = new List<float>[nb * nc];
                for (int t = 0; t + 2 < tris.Length; t += 3)
                {
                    Vector3 A = vc[tris[t]], B = vc[tris[t + 1]], C = vc[tris[t + 2]];
                    float ab0 = A[b], ac0 = A[cc], bb0 = B[b], bc0 = B[cc], cb0 = C[b], cc0 = C[cc];
                    float det = (bb0 - ab0) * (cc0 - ac0) - (cb0 - ab0) * (bc0 - ac0);
                    if (Mathf.Abs(det) < 1e-12f) continue;
                    int ib0 = Mathf.Max(0, Mathf.CeilToInt(Mathf.Min(ab0, Mathf.Min(bb0, cb0)) - 1f)), ib1 = Mathf.Min(nb - 1, Mathf.FloorToInt(Mathf.Max(ab0, Mathf.Max(bb0, cb0))));
                    int ic0 = Mathf.Max(0, Mathf.CeilToInt(Mathf.Min(ac0, Mathf.Min(bc0, cc0)) - 1f)), ic1 = Mathf.Min(nc - 1, Mathf.FloorToInt(Mathf.Max(ac0, Mathf.Max(bc0, cc0))));
                    for (int ic = ic0; ic <= ic1; ic++) for (int ib = ib0; ib <= ib1; ib++)
                    {
                        float pb = ib + 0.00037f, pc = ic + 0.00061f;      // a hair off the sample lines, clear of vertices and edges
                        float u = ((pb - ab0) * (cc0 - ac0) - (cb0 - ab0) * (pc - ac0)) / det;
                        float w = ((bb0 - ab0) * (pc - ac0) - (pb - ab0) * (bc0 - ac0)) / det;
                        if (u < 0f || w < 0f || u + w > 1f) continue;
                        (lines[ib + nb * ic] ??= new List<float>(4)).Add(A[axis] + u * (B[axis] - A[axis]) + w * (C[axis] - A[axis]));
                    }
                }
                for (int ic = 0; ic < nc; ic++) for (int ib = 0; ib < nb; ib++)
                {
                    List<float> l = lines[ib + nb * ic];
                    if (l == null || l.Count < 2) continue;
                    l.Sort();
                    for (int e = 0; e + 1 < l.Count; e += 2)
                    {
                        int a0 = Mathf.Max(0, Mathf.CeilToInt(l[e])), a1 = Mathf.Min(na - 1, Mathf.FloorToInt(l[e + 1]));
                        for (int ia = a0; ia <= a1; ia++)
                        {
                            int i = axis == 0 ? ia : (b == 0 ? ib : ic), j = axis == 1 ? ia : (b == 1 ? ib : ic), k = axis == 2 ? ia : (b == 2 ? ib : ic);
                            votes[i + nx * j + nxy * k]++;
                        }
                    }
                }
            }
            // The occupancy (the paper's label volume cut into particle cells): a sub-voxel is inside when the mesh's votes say so AND its
            // lattice cell holds one of this organ's particles. Where a neighbour owns the cell (the CT meshes overlap) it is outside, so
            // the surface follows the ownership boundary and no hole opens there.
            int[][] cellOf = new int[3][];
            for (int a = 0; a < 3; a++)
            {
                cellOf[a] = new int[dim[a]];
                for (int q = 0; q < dim[a]; q++) { int m = m0[a] + q; cellOf[a][q] = m >= 0 ? m / N : -((-m + N - 1) / N); }
            }
            var occ = new byte[cells];
            long inMesh = 0, excluded = 0;
            for (int k = 0; k < nz; k++) for (int j = 0; j < ny; j++) for (int i = 0; i < nx; i++)
            {
                int c = i + nx * j + nxy * k;
                if (votes[c] < 2) continue;
                inMesh++;
                int li = cellOf[0][i], lj = cellOf[1][j], lk = cellOf[2][k];
                int na2 = li >= 0 && lj >= 0 && lk >= 0 && li < L.Nx && lj < L.Ny && lk < L.Nz ? L.NodeAt[li + L.Nx * (lj + L.Ny * lk)] : -1;
                if (na2 >= 0 && ((_info[na2] >> 16) & 0xFFF) == organIndex) occ[c] = 1; else { occ[c] = 2; excluded++; }      // 2: in the mesh, not in this organ cells
            }
            votes = null;      // occ: 0 outside the mesh (parity failed), 1 inside and owned, 2 inside the mesh but another organ cell (or no one)
            // Distance to the occupancy's boundary (image_redist_3d_cs.glsl: +1 inside, -1 outside, the level set re-initialised to a
            // distance, zero level half a voxel from a centre): here the exact fixed point, the distance from each voxel centre to the
            // nearest face between an inside and an outside voxel, in a window of R voxels round every such face.
            int R = Mathf.CeilToInt(band / s);
            var dist = new float[cells];
            for (long c = 0; c < cells; c++) dist[c] = float.MaxValue;
            for (int k = 0; k < nz; k++) for (int j = 0; j < ny; j++) for (int i = 0; i < nx; i++)
            {
                int c = i + nx * j + nxy * k;
                for (int ax = 0; ax < 3; ax++)
                {
                    int i2 = i + (ax == 0 ? 1 : 0), j2 = j + (ax == 1 ? 1 : 0), k2 = k + (ax == 2 ? 1 : 0);
                    if (i2 >= nx || j2 >= ny || k2 >= nz || (occ[c] == 1) == (occ[i2 + nx * j2 + nxy * k2] == 1)) continue;
                    float mx = 0.5f * (i + i2), my = 0.5f * (j + j2), mz = 0.5f * (k + k2);
                    int x0 = Mathf.Max(0, Mathf.CeilToInt(mx - R)), x1 = Mathf.Min(nx - 1, Mathf.FloorToInt(mx + R));
                    int y0 = Mathf.Max(0, Mathf.CeilToInt(my - R)), y1 = Mathf.Min(ny - 1, Mathf.FloorToInt(my + R));
                    int z0 = Mathf.Max(0, Mathf.CeilToInt(mz - R)), z1 = Mathf.Min(nz - 1, Mathf.FloorToInt(mz + R));
                    for (int zz = z0; zz <= z1; zz++) for (int yy = y0; yy <= y1; yy++) for (int xx = x0; xx <= x1; xx++)
                    {
                        float dx = xx - mx, dy = yy - my, dz = zz - mz, d2 = dx * dx + dy * dy + dz * dz;
                        int cc2 = xx + nx * yy + nxy * zz;
                        if (d2 < dist[cc2]) dist[cc2] = d2;
                    }
                }
            }
            // signed, in metres, positive inside; voxels past the window stay "far"
            const float far = 1e9f;
            for (long c = 0; c < cells; c++)
            {
                float d2 = dist[c];
                if (d2 >= float.MaxValue) { dist[c] = occ[c] == 1 ? far : -far; continue; }
                float d = Mathf.Sqrt(d2) * s;
                dist[c] = occ[c] == 1 ? d : -d;
            }
            _lsExcluded += excluded;
            Func<int, int, int, int> ownerAt = (ci, cj, ck) =>
            {
                int li = cellOf[0][ci], lj = cellOf[1][cj], lk = cellOf[2][ck];
                int a2 = li >= 0 && lj >= 0 && lk >= 0 && li < L.Nx && lj < L.Ny && lk < L.Nz ? L.NodeAt[li + L.Nx * (lj + L.Ny * lk)] : -1;
                return a2 >= 0 ? (_info[a2] >> 16) & 0xFFF : -1;
            };
            // Pit walls the paper way (xpbd_3d_lsm_delaminate_regions_cs.glsl 175-180: dist = min(dist, -clusterDist)): where another
            // world organ owns cells inside this organ mesh, its smooth mesh distance carves the wall instead of the blocky cell
            // boundary. Ownership still decides the particles; the neighbour distance (positive in its own cells, negative out of
            // them) is taken only in a window of R voxels round the cells it owns here.
            var byOwner = new Dictionary<int, List<int>>();
            for (int k = 0; k < nz; k++) for (int j = 0; j < ny; j++) for (int i = 0; i < nx; i++)
            {
                int c = i + nx * j + nxy * k;
                if (occ[c] != 2) continue;
                int ow = ownerAt(i, j, k);
                if (ow < 0 || ow == organIndex || ow >= _organs.Count || _organs[ow].Lining) continue;
                if (!byOwner.TryGetValue(ow, out List<int> bl0)) byOwner[ow] = bl0 = new List<int>();
                bl0.Add(c);
            }
            if (byOwner.Count > 0)
            {
                var stamp = new int[cells]; int stampNo = 0; long carved = 0;
                const int Cb = 8;
                float bandC = band / s, bandC2 = bandC * bandC;
                foreach (var kv in byOwner)
                {
                    Organ nbO = _organs[kv.Key];
                    int[] nt = nbO.Tris != null && nbO.Tris.Length > 0 ? nbO.Tris : nbO.AllTris;
                    if (nbO.V == null || nt == null || nt.Length < 3) continue;
                    stampNo++;
                    var nv = new Vector3[nbO.V.Length];
                    for (int q = 0; q < nv.Length; q++) nv[q] = (nbO.V[q] - O) / s;
                    int bx = (nx + Cb - 1) / Cb, by = (ny + Cb - 1) / Cb, bz = (nz + Cb - 1) / Cb;
                    var bins = new List<int>[bx * by * bz];
                    for (int t = 0; t + 2 < nt.Length; t += 3)
                    {
                        Vector3 A = nv[nt[t]], B = nv[nt[t + 1]], C = nv[nt[t + 2]];
                        Vector3 tlo = Vector3.Min(A, Vector3.Min(B, C)) - Vector3.one * bandC, thi = Vector3.Max(A, Vector3.Max(B, C)) + Vector3.one * bandC;
                        if (thi.x < 0 || thi.y < 0 || thi.z < 0 || tlo.x >= nx || tlo.y >= ny || tlo.z >= nz) continue;
                        int x0 = Mathf.Max(0, Mathf.FloorToInt(tlo.x)) / Cb, x1 = Mathf.Min(nx - 1, Mathf.FloorToInt(thi.x)) / Cb;
                        int y0 = Mathf.Max(0, Mathf.FloorToInt(tlo.y)) / Cb, y1 = Mathf.Min(ny - 1, Mathf.FloorToInt(thi.y)) / Cb;
                        int z0 = Mathf.Max(0, Mathf.FloorToInt(tlo.z)) / Cb, z1 = Mathf.Min(nz - 1, Mathf.FloorToInt(thi.z)) / Cb;
                        for (int zz = z0; zz <= z1; zz++) for (int yy = y0; yy <= y1; yy++) for (int xx = x0; xx <= x1; xx++)
                            (bins[xx + bx * (yy + by * zz)] ??= new List<int>()).Add(t);
                    }
                    foreach (int ec in kv.Value)
                    {
                        int ei = ec % nx, ej = (ec / nx) % ny, ek = ec / nxy;
                        for (int zz = Mathf.Max(0, ek - R); zz <= Mathf.Min(nz - 1, ek + R); zz++)
                        for (int yy = Mathf.Max(0, ej - R); yy <= Mathf.Min(ny - 1, ej + R); yy++)
                        for (int xx = Mathf.Max(0, ei - R); xx <= Mathf.Min(nx - 1, ei + R); xx++)
                        {
                            int cc2 = xx + nx * yy + nxy * zz;
                            if (stamp[cc2] == stampNo) continue;
                            stamp[cc2] = stampNo;
                            List<int> bl = bins[xx / Cb + bx * (yy / Cb + by * (zz / Cb))];
                            if (bl == null) continue;
                            var pt = new Vector3(xx, yy, zz);
                            float best = float.MaxValue;
                            foreach (int t in bl)
                            {
                                float d2 = (ClosestOnTriangle(pt, nv[nt[t]], nv[nt[t + 1]], nv[nt[t + 2]]) - pt).sqrMagnitude;
                                if (d2 < best) best = d2;
                            }
                            if (best > bandC2) continue;
                            float nd = Mathf.Max(Mathf.Sqrt(best) * s, 0.5f * s);
                            if (ownerAt(xx, yy, zz) != kv.Key) nd = -nd;      // positive in the neighbour own cells
                            if (-nd < dist[cc2]) { dist[cc2] = -nd; carved++; }
                        }
                    }
                }
                _lsCarved += carved;
            }
            float Sd(int i, int j, int k) => dist[Mathf.Clamp(i, 0, nx - 1) + nx * Mathf.Clamp(j, 0, ny - 1) + nxy * Mathf.Clamp(k, 0, nz - 1)];
            // the candidates: the N^3 sub-cell centres of each lattice cell; kept by rest distance, bound to the particles
            var nb8 = new int[8]; var w8 = new float[8];
            float dMin = inLo * h, dMax = inHi * h;
            long count = 0, unbound = 0;
            for (int k = 0; k < nz; k++) for (int j = 0; j < ny; j++) for (int i = 0; i < nx; i++)
            {
                float d = dist[i + nx * j + nxy * k];
                if (lo.Dmin != null && ownerAt(i, j, k) == organIndex)
                {
                    // every sub-cell of this organ particles, stored or not: its distance at the bake (negative outside the mesh), which a cut only lowers
                    int ci0 = cellOf[0][i], cj0 = cellOf[1][j], ck0 = cellOf[2][k];
                    int node0 = L.NodeAt[ci0 + L.Nx * (cj0 + L.Ny * ck0)];
                    int sub0 = (m0[0] + i - ci0 * N) + N * ((m0[1] + j - cj0 * N) + N * (m0[2] + k - ck0 * N));
                    lo.Dmin[(long)node0 * N * N * N + sub0] = Mathf.Clamp(d / h, -1000f, 1000f);
                }
                if (d < dMin || d > dMax) continue;
                // outward normal: minus the gradient of the (inside positive) distance
                var g = new Vector3(Sd(i + 1, j, k) - Sd(i - 1, j, k), Sd(i, j + 1, k) - Sd(i, j - 1, k), Sd(i, j, k + 1) - Sd(i, j, k - 1));
                if (Mathf.Abs(g.x) > 1e8f || Mathf.Abs(g.y) > 1e8f || Mathf.Abs(g.z) > 1e8f) continue;      // a neighbour past the band
                float gl = g.magnitude;
                if (gl < 1e-6f) continue;
                Vector3 n = -g / gl;
                Vector3 at = O + new Vector3(i, j, k) * s;
                if (!Bind(at, o.Group, nb8, w8, 0, o.Class, o.Fine, organIndex, 0f))
                {
                    unbound++;
                    int oc = occ[i + nx * j + nxy * k];
                    int ow = ownerAt(i, j, k);
                    string who = oc == 0 ? "parity failed" : (ow < 0 ? "unowned" : (ow == organIndex ? "own cell, no particle bound" : (ow < _organs.Count ? _organs[ow].Name : "organ " + ow)));
                    _lsWho[who] = (_lsWho.TryGetValue(who, out long wc) ? wc : 0) + 1;
                    continue;
                }
                lo.S.Add(new WSplat
                {
                    Rest = at, Sub = 0, N = n,
                    N0 = new int4(nb8[0], nb8[1], nb8[2], nb8[3]), N1 = new int4(nb8[4], nb8[5], nb8[6], nb8[7]),
                    W0 = new float4(w8[0], w8[1], w8[2], w8[3]), W1 = new float4(w8[4], w8[5], w8[6], w8[7])
                });
                lo.L.Add(new Vector4(d / h, 0.5f * h, 0f, 0f));
                lo.Rad = 0.5f * h;
                if (lo.Map != null && occ[i + nx * j + nxy * k] == 1)
                {
                    int ci = cellOf[0][i], cj = cellOf[1][j], ck = cellOf[2][k];
                    int node = ci >= 0 && cj >= 0 && ck >= 0 && ci < L.Nx && cj < L.Ny && ck < L.Nz ? L.NodeAt[ci + L.Nx * (cj + L.Ny * ck)] : -1;
                    if (node >= 0)
                    {
                        int sub = (m0[0] + i - ci * N) + N * ((m0[1] + j - cj * N) + N * (m0[2] + k - ck * N));
                        lo.Map[(long)node * N * N * N + sub] = lo.S.Count - 1;
                    }
                }
                count++;
                if (_lsTotal + count > _lsBudget) { _lsUnbound += unbound; return count; }      // over the budget: no need to go on
            }
            _lsUnbound += unbound;
            occ = null;
            return count;
        }
    }
}
