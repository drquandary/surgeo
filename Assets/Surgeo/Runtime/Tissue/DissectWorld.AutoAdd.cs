using System.Collections.Generic;
using UnityEngine;

namespace Surgeo.Runtime
{
    public sealed partial class DissectWorld : MonoBehaviour
    {
        // ---- -surgeo-world-auto-add R (mm; 0 = off): the world's extra organs chosen from where the instruments go.
        // A static organ never moves, so anything a tool works near must be particles. The plan side (LapSurgeonBase.AutoAdd.cs) gives the points
        // the plan aims at and each tool's straight approach to them (SetAutoAddPoints, from the case's own description and anatomy: no names).
        // Every static tissue mesh of the scene's OrganGive that is not a world organ already, is not the lining, and has a vertex within R of those
        // points joins the world as a -surgeo-world-add entry would, cropped to the part within R of the points (the entry's radius is stored
        // negative: AddInside then tests the points, not the main tissue's box; the static skin keeps the rest). Nearest first, within a particle
        // budget (-surgeo-world-auto-add-budget, default 600000, estimated from the crop's box or the whole sheet's area and the lattice spacing); what is left out is logged.
        // Union with -surgeo-world-add. With -surgeo-world-add-hold-edge the cropped piece is held where it was cut.
        static readonly float s_AutoR = Arg("-surgeo-world-auto-add", 0f) * 1e-3f;
        public static bool AutoAddWanted => s_AutoR > 0f;
        // -surgeo-world-auto-add-tube-r 1 (default 0): the "big vessel a tool path goes through is not added" rule measures a tube's radius as
        // 2 x volume / area (exactly the radius of a closed tube), not as a quarter of its two smaller extents, which for a curved or branching
        // tube is its spread, not its width. Run rootF1 (12-02): 'FJ3079 Common hepatic duct' read 9.5 mm by its extents (its level set: about
        // 2.2 mm), so it stayed static with four tool paths through it, and the hook, scissors, suction and clip applier went 4.75 to 6 mm into it
        // (checks (e) and (s)). Geometry only, no names.
        static readonly bool s_AutoTubeR = Arg("-surgeo-world-auto-add-tube-r", 0f) > 0.5f;
        // ---- -surgeo-world-auto-add-touch MM (default 0: off). A static SHEET that the world's organs lie against is a candidate too, though no
        // tool point is within reach: at least 20 of its vertices within MM of a vertex of a mesh already in the world (ClassOf > 0, the bowel the
        // -surgeo-dissect-world-more entries put in). Only sheets; taken whole (a crop round the tool points would hold none of it); left out, not
        // cropped, when the whole would pass the budget. Why: run H1 (12-03, -surgeo-selfcheck-static-who) found check (g)'s world organs inside the
        // static 'Mesentery of small intestine' (the transverse colon 754 particles, the jejunum, the transverse mesocolon, up to 3 mm): a static
        // sheet the world bowel lies on, dragged by -surgeo-static-follow-mm and the tilt, more than 40 mm from every tool point (run I1: reach 40
        // took in the superior mesenteric vessels and filled the budget, not the mesentery). RECOVERY_PLAN Phase 4 "sheets in". Geometry, no names.
        static readonly float s_AutoTouchM = Arg("-surgeo-world-auto-add-touch", 0f) * 1e-3f;
        static long TouchKey(Vector3 q, float c) => ((long)(Mathf.FloorToInt(q.x / c) & 0x1FFFFF) << 42) | ((long)(Mathf.FloorToInt(q.y / c) & 0x1FFFFF) << 21) | (long)(Mathf.FloorToInt(q.z / c) & 0x1FFFFF);
        static bool TouchNear(Dictionary<long, List<Vector3>> cells, Vector3 q, float c)
        {
            float c2 = c * c;
            for (int dx = -1; dx <= 1; dx++) for (int dy = -1; dy <= 1; dy++) for (int dz = -1; dz <= 1; dz++)
                if (cells.TryGetValue(TouchKey(q + new Vector3(dx * c, dy * c, dz * c), c), out List<Vector3> l))
                    foreach (Vector3 w in l) if ((w - q).sqrMagnitude <= c2) return true;
            return false;
        }
        static bool s_AutoDone, s_AutoResolving, s_AutoReady;
        /// <summary>Plain tissue meshes (not in OrganGive.Organs) the auto-add chose: the world builds them as it builds OrganGive's organs.</summary>
        static readonly List<MeshFilter> s_AutoExtra = new List<MeshFilter>();
        /// <summary>The cropped plain meshes: what is left of each outside the crop is drawn by the static level set, converted from the world's build (not from inside
        /// the static attach pass, whose pooled buffers a conversion would drop).</summary>
        static readonly List<MeshRenderer> s_AutoConvert = new List<MeshRenderer>();
        static void AutoConvertRun()
        {
            if (s_AutoConvert.Count == 0) return;
            var todo = new List<MeshRenderer>(s_AutoConvert); s_AutoConvert.Clear();
            foreach (MeshRenderer mr in todo)
            {
                if (mr == null) continue;
                bool ok = StaticSplatRenderer.ConvertNow(mr);
                Debug.Log("[Surgeo] world auto-add: remainder of '" + mr.name + "' (outside the crop) " + (ok ? "drawn by the static level set." : "NOT converted (see the static-levelset lines above): the part outside the crop is not drawn."));
            }
        }
        /// <summary>One tool's straight approach for one action (world, at rest), for the check that none goes through a big vessel.</summary>
        public sealed class AutoToolPath { public string Tool, Action; public List<Vector3> Points = new List<Vector3>(); }
        static List<AutoToolPath> s_AutoPaths = new List<AutoToolPath>();
        static List<Vector3> s_AutoPivots = new List<Vector3>();
        /// <summary>The trocar pivots (world): a mesh whose bounds contain all of them encloses the cavity (the skin, the wall) and is never taken.</summary>
        public static void SetAutoAddPivots(List<Vector3> pivots) { s_AutoPivots = pivots ?? new List<Vector3>(); }
        public static void SetAutoAddPaths(List<AutoToolPath> paths) { s_AutoPaths = paths ?? new List<AutoToolPath>(); }
        /// <summary>The meshes the world builds as static organs: OrganGive's, and the plain ones the auto-add took.</summary>
        static IEnumerable<MeshFilter> StaticOrganMeshes(OrganGive give)
        {
            foreach (MeshFilter f in give.Organs) yield return f;
            foreach (MeshFilter f in s_AutoExtra) if (f != null && !give.Organs.Contains(f)) yield return f;
        }
        static Dictionary<long, List<Vector3>> s_AutoCells;
        static readonly Dictionary<string, float> s_AutoNearest = new Dictionary<string, float>();
        // ---- -surgeo-world-sheet-mm T (mm; 0 = off, the default). DEVIATION D-S1: the paper has no thin tissue (every organ is a solid on one lattice).
        // A mesh the auto-add classes as a thin SHEET (the shape rule in AutoResolve) goes on the COARSE lattice, not the fine one (coupled one way: the
        // bowel pushed it and it could not hold the bowel, fast5_ls), as a slab: at the build every coarse cell still free after the other organs, the
        // body, the data tissues and the lining took theirs, whose centre lies within T/2 of the mesh's TRIANGLES (MarkNear: the distance to the
        // triangle, not to its vertices, so no holes where a triangle is larger than a cell) is its particle. T = 4 on the 2 mm lattice: two cells.
        static readonly float s_SheetSlabM = Arg("-surgeo-world-sheet-mm", 0f) * 1e-3f;
        static readonly Dictionary<string, float> s_AutoSlab = new Dictionary<string, float>();      // auto-add entry name -> the slab's reach (m)
        /// <summary>A sheet slab's reach (m): T/2, or half a closed sheet's own thickness when that is more (its inside lies within it); 0 when T is 0.</summary>
        static float SlabReachM(float sheetM, bool open, float thickness) => sheetM <= 0f ? 0f : Mathf.Max(0.5f * sheetM, open ? 0f : 0.5f * thickness);
        /// <summary>The slab reach (m) of a world organ the auto-add took as a sheet slab; 0 for any other organ, and always 0 with -surgeo-world-sheet-mm off.</summary>
        static float SheetSlabReach(Organ o)
        {
            if (s_SheetSlabM <= 0f || o == null || o.Group != 2 || o.Fine) return 0f;
            int i = AddIndex(o.Name);
            return i >= 0 && s_AddAuto != null && i < s_AddAuto.Length && s_AddAuto[i] && s_AutoSlab.TryGetValue(s_AddNames[i], out float r) ? r : 0f;
        }
        // ---- -surgeo-world-sheet-join 1 (T9b; default 0; nothing unless -surgeo-world-sheet-mm is over 0). DEVIATION D-S1 (join): before the particles'
        // classes are written, a sheet slab takes the class of the Group 2 world organ it shares the most coarse blocks with (at rest, by geometry), so
        // the blocks weld them as a class union ("A+B" in -surgeo-dissect-world-more) does by hand. Never class 1 and never a data tissue's: when the
        // best neighbour is one of those, no join. -surgeo-world-sheet-draw 1 (T9c): the slab drawn as its slab (DissectWorld.LevelSet.cs, the label).
        static readonly bool s_SheetJoin = Arg("-surgeo-world-sheet-join", 0f) > 0.5f, s_SheetDraw = Arg("-surgeo-world-sheet-draw", 0f) > 0.5f;
        /// <summary>Per organ index, the coarse blocks (origins even, 4 cells a side, as the build makes them) that hold a cell of organ slab and one of that organ.</summary>
        static int[] SlabShares(int[] owner, int nx, int ny, int nz, int slab, int organs)
        {
            var shares = new int[organs]; var stamp = new int[organs]; var seen = new HashSet<long>(); int st = 0;
            for (int c = 0; c < owner.Length; c++)
            {
                if (owner[c] != slab + 1) continue;
                int i = c % nx, j = (c / nx) % ny, k = c / (nx * ny);
                for (int q = 0; q < 8; q++)
                {
                    int bx = (i & ~1) - 2 * (q & 1), by = (j & ~1) - 2 * ((q >> 1) & 1), bz = (k & ~1) - 2 * ((q >> 2) & 1);
                    if (!seen.Add(((long)(bx + 4) << 42) | ((long)(by + 4) << 21) | (long)(bz + 4))) continue;
                    st++;
                    for (int d = 0; d < 64; d++)
                    {
                        int ii = bx + (d & 3), jj = by + ((d >> 2) & 3), kk = bz + (d >> 4);
                        if (ii < 0 || jj < 0 || kk < 0 || ii >= nx || jj >= ny || kk >= nz) continue;
                        int o = owner[ii + nx * (jj + ny * kk)] - 1;
                        if (o < 0 || o == slab || o >= organs || stamp[o] == st) continue;
                        stamp[o] = st; shares[o]++;
                    }
                }
            }
            return shares;
        }
        /// <summary>Of the organs that share blocks with a slab (skip: the lining, other slabs), the best and the runner-up (most blocks, then the lower
        /// index). The join is the best when it is a Group 2 organ of a class other than 1; -1 otherwise.</summary>
        static int SlabJoinPick(int[] shares, int[] group, int[] cls, bool[] skip, out int best, out int second)
        {
            best = -1; second = -1;
            for (int o = 0; o < shares.Length; o++)
            {
                if (shares[o] <= 0 || skip[o]) continue;
                if (best < 0 || shares[o] > shares[best]) { second = best; best = o; }
                else if (second < 0 || shares[o] > shares[second]) second = o;
            }
            return best >= 0 && group[best] == 2 && cls[best] != 1 ? best : -1;
        }
        /// <summary>T9b at the build (DissectWorld.cs, after the slab fill, before the classes go into _info): one log line a slab.</summary>
        bool[] _slabJoined;      // per organ index: a slab that joined a class at this build (null: none, or the join off)
        void SheetSlabJoin()
        {
            _slabJoined = null;
            if (!s_SheetJoin || s_SheetSlabM <= 0f) return;
            int no = _organs.Count;
            var group = new int[no]; var cls = new int[no]; var skip = new bool[no]; var slab = new bool[no];
            for (int oi = 0; oi < no; oi++) { group[oi] = _organs[oi].Group; cls[oi] = _organs[oi].Class; slab[oi] = SheetSlabReach(_organs[oi]) > 0f; skip[oi] = _organs[oi].Lining || slab[oi]; }
            for (int oi = 0; oi < no; oi++)
            {
                if (!slab[oi]) continue;
                int[] sh = SlabShares(_owner, _nx, _ny, _nz, oi, no);
                int to = SlabJoinPick(sh, group, cls, skip, out int best, out int second);
                string Who(int x) => x < 0 ? "none" : "'" + _organs[x].Name + "' (" + (group[x] == 1 ? "a data tissue or body" : "class " + cls[x]) + ", " + sh[x] + " shared blocks)";
                if (to >= 0) { _organs[oi].Class = cls[to]; (_slabJoined ??= new bool[no])[oi] = true; }
                Debug.Log("[Surgeo] world sheet-join: '" + _organs[oi].Name + "' " + (to >= 0 ? "joined class " + cls[to] + " of " + Who(to) : "joined to nothing (" + (best < 0 ? "it shares no block with another organ" : "its best neighbour " + Who(best) + (group[best] == 1 ? " is a data tissue" : " is class 1") + ")") + ")") + "; runner-up " + Who(second) + ".");
            }
        }
        /// <summary>T9b, for the anchors (DissectWorld.cs, the pin block): per particle (n), whether it is a joined slab's. Null with the join off or no slab
        /// joined: the pin code is then exactly the old one. With it, a joined slab leaves its class's pins as they are without it (see the pin block).</summary>
        bool[] SheetJoinedParticles(int count)
        {
            if (_slabJoined == null) return null;
            var p = new bool[count];
            for (int a = 0; a < count; a++) { int o = (_info[a] >> 16) & 0xFFF; p[a] = (_info[a] & 255) == 2 && o < _slabJoined.Length && _slabJoined[o]; }
            return p;
        }
        /// <summary>T9b: after the pins, one line a joined slab: how many of its particles the lining rule pinned (its only pins, but for -surgeo-world-sheet-root's).</summary>
        void SheetJoinPinLog(bool[] pin, bool[] slabP)
        {
            if (slabP == null) return;
            var all = new int[_slabJoined.Length]; var got = new int[_slabJoined.Length];
            for (int a = 0; a < slabP.Length; a++) if (slabP[a]) { int o = (_info[a] >> 16) & 0xFFF; all[o]++; if (pin[a]) got[o]++; }
            for (int o = 0; o < all.Length; o++)
                if (_slabJoined[o]) Debug.Log("[Surgeo] world sheet-join: '" + _organs[o].Name + "' (class " + _organs[o].Class + "): " + got[o] + " of " + all[o] + " particles pinned by the lining rule (free side behind the lining)" + (got[o] == 0 ? "; NONE: it hangs only from the organ it joined" + (s_SheetRoot ? " and its root pins (next line)" : "") : "") + "; its class's quota and fallback leave it out.");
        }
        // ---- -surgeo-world-sheet-root 1 (default 0; nothing unless -surgeo-world-sheet-mm is over 0; with or without the join). DEVIATION D-S1 (root):
        // after the pin block's rules, a sheet slab's particle that lies, as built, more than a margin deep in the anatomy that is not in the world (the
        // others field's depth, baseA, DissectWorld.cs ~2071) is pinned: the part of a sheet embedded in fixed anatomy is its root (geometry, no names).
        // It only adds pins (no quota counts it, no fallback removes it). A pinned particle is not moved by the fields (DissectWorld.compute NodeShapes:
        // "the fields do not move a pinned particle"), so pin and field do not fight.
        static readonly bool s_SheetRoot = Arg("-surgeo-world-sheet-root", 0f) > 0.5f;
        void SheetRootPins(bool[] pin, float[] depthA, float margin)
        {
            if (!s_SheetRoot || s_SheetSlabM <= 0f) return;
            int no = _organs.Count; var slab = new bool[no]; var all = new int[no]; var inside = new int[no]; var added = new int[no];
            for (int oi = 0; oi < no; oi++) slab[oi] = SheetSlabReach(_organs[oi]) > 0f;
            for (int a = 0; a < depthA.Length && a < pin.Length; a++)
            {
                int o = (_info[a] >> 16) & 0xFFF;
                if ((_info[a] & 255) != 2 || (_info[a] & FineBit) != 0 || o >= no || !slab[o]) continue;
                all[o]++;
                if (depthA[a] <= margin) continue;
                inside[o]++;
                if (!pin[a]) { pin[a] = true; added[o]++; }
            }
            for (int o = 0; o < no; o++)
                if (slab[o]) Debug.Log("[Surgeo] world sheet-root: '" + _organs[o].Name + "': " + added[o] + " of " + all[o] + " particles pinned as its root (more than " + (margin * 1e3f).ToString("0.0") + " mm deep, as built, in the anatomy not in the world: " + inside[o] + ", of which " + (inside[o] - added[o]) + " were pinned already).");
        }

        // ---- -surgeo-world-add-root 1 (default 0). DEVIATION D-A1 (root): after every pin rule, a piece of the world-add organs (Group 2, chosen
        // by -surgeo-world-add or the auto-add) that the blocks join to no pinned particle would float free from the first step (check (u), runs
        // repB1 to repB4: four short vessel and duct parts by the liver, 4120 particles). Such a piece is held where it runs on into the anatomy
        // that is not in the world, as the paper holds a tissue where it goes on into the patient: its particles more than a quarter spacing deep,
        // as built, in that anatomy (the others field's depth, baseA) are pinned. A piece with none so deep has its particles within one spacing
        // of its nearest approach to that anatomy pinned. Pieces joined to a pin are not touched. Geometry only, no names. Only adds pins.
        static readonly bool s_AddRoot = Arg("-surgeo-world-add-root", 0f) > 0.5f;
        void AddRootPins(int n, bool[] pin, int[] nodeReg, int[] regNodes, int[] regAlt, float[] depthA)
        {
            if (!s_AddRoot) return;
            var seen = new int[n]; var regStamp = new int[_regions]; var queue = new List<int>(4096);
            int stamp = 0, pieces = 0, rooted = 0, pinsAdded = 0, unrooted = 0;
            for (int s = 0; s < n; s++)
            {
                if (seen[s] != 0 || (_info[s] & (PinBit | Loose)) != 0) continue;
                int so = (_info[s] >> 16) & 0xFFF;
                if (so >= _organs.Count || _organs[so].Group != 2) continue;
                queue.Clear();
                int pm = 0;
                FloodCore(s, regNodes, nodeReg, _regOn, regAlt, _info, NR, seen, 1, regStamp, ++stamp, null, false, queue, ref pm, out bool held);
                if (held) continue;
                pieces++;
                // the root: as built, deeper than a quarter spacing in the anatomy not in the world
                var names = new SortedSet<string>();
                int got = 0;
                foreach (int a in queue)
                {
                    int o = (_info[a] >> 16) & 0xFFF; if (o < _organs.Count) names.Add(_organs[o].Name);
                    float sp = (_info[a] & FineBit) != 0 && _fine != null ? _fine.H : _h;
                    if (a < depthA.Length && depthA[a] > 0.25f * sp) { pin[a] = true; _info[a] |= PinBit; got++; }
                }
                string how = "more than a quarter spacing deep, as built, in the anatomy not in the world";
                if (got == 0 && _others.Ready)
                {
                    // none so deep: its nearest approach to that anatomy
                    var d = new float[queue.Count]; float best = float.MaxValue;
                    for (int q = 0; q < queue.Count; q++)
                    {
                        d[q] = StaticDistanceField.Sample(_others.Dist, _others.Origin, _others.Dims, _others.Cell, _rest[queue[q]], out float dq) ? dq : float.MaxValue;
                        best = Mathf.Min(best, d[q]);
                    }
                    if (best < float.MaxValue)
                        for (int q = 0; q < queue.Count; q++)
                        {
                            int a = queue[q];
                            float sp = (_info[a] & FineBit) != 0 && _fine != null ? _fine.H : _h;
                            if (d[q] <= best + sp) { pin[a] = true; _info[a] |= PinBit; got++; }
                        }
                    how = "within one spacing of its nearest approach (" + (best * 1e3f).ToString("0.0") + " mm) to the anatomy not in the world";
                }
                if (got > 0) { rooted++; pinsAdded += got; } else unrooted++;
                Debug.Log("[Surgeo] world add-root: a piece of " + queue.Count + " particles joined to no pin ('" + string.Join("', '", names) + "'): " + got + " pinned, " + how + ".");
            }
            Debug.Log("[Surgeo] world add-root: " + pieces + " world-add pieces joined to no pin; " + rooted + " held at their root (" + pinsAdded + " pins), " + unrooted + " left free (no anatomy not in the world found).");
        }

        static long AutoKey(int x, int y, int z) => ((long)(x + 1048576) << 42) ^ ((long)(y + 1048576) << 21) ^ (long)(z + 1048576);

        /// <summary>The plan's tool points (world, at rest): where the instruments work and the straight paths in to there.</summary>
        public static void SetAutoAddPoints(List<Vector3> points, string how)
        {
            s_AutoCells = new Dictionary<long, List<Vector3>>();
            float c = Mathf.Max(1e-3f, s_AutoR);
            foreach (Vector3 p in points)
            {
                long k = AutoKey(Mathf.FloorToInt(p.x / c), Mathf.FloorToInt(p.y / c), Mathf.FloorToInt(p.z / c));
                if (!s_AutoCells.TryGetValue(k, out List<Vector3> l)) s_AutoCells[k] = l = new List<Vector3>();
                l.Add(p);
            }
            s_AutoReady = true; s_AutoDone = false;
            Debug.Log("[Surgeo] world auto-add: " + points.Count + " tool points (" + how + "), radius " + (s_AutoR * 1e3f).ToString("0") + " mm.");
        }

        /// <summary>The distance (m) from a point to the nearest tool point within r, or r + 1 when none.</summary>
        static float AutoDist(Vector3 p, float r)
        {
            if (r > BandTagMin) return BandAutoDist(p, r);      // -surgeo-world-workset-band: a crop round the band's reference points (DissectWorld.Band.cs); never when off
            if (r > ReachTag) return ReachDist(p, r - ReachTag) + ReachTag;      // -surgeo-world-auto-add-route: a crop round the reach points (DissectWorld.Reach.cs)
            if (s_AutoCells == null) return r + 1f;
            float c = Mathf.Max(1e-3f, s_AutoR);
            int cx = Mathf.FloorToInt(p.x / c), cy = Mathf.FloorToInt(p.y / c), cz = Mathf.FloorToInt(p.z / c);
            int reach = Mathf.Max(1, Mathf.CeilToInt(r / c));
            float best = float.MaxValue;
            for (int x = -reach; x <= reach; x++) for (int y = -reach; y <= reach; y++) for (int z = -reach; z <= reach; z++)
            {
                if (!s_AutoCells.TryGetValue(AutoKey(cx + x, cy + y, cz + z), out List<Vector3> l)) continue;
                foreach (Vector3 q in l) { float d = (q - p).sqrMagnitude; if (d < best) best = d; }
            }
            return best == float.MaxValue ? r + 1f : Mathf.Sqrt(best);
        }

        static bool AutoNear(Vector3 p, float r) => AutoDist(p, r) <= r;

        /// <summary>Backface queries restored and the lining probe gone at once (its collider off first: it must not stay live for the rest of the frame).</summary>
        static void AutoProbeCleanup(ref GameObject probe, MeshCollider col, bool oldBack)
        {
            Physics.queriesHitBackfaces = oldBack;
            if (probe == null) return;
            if (col != null) col.enabled = false;
            foreach (MeshCollider mc in probe.GetComponents<MeshCollider>()) mc.enabled = false;
            Object.DestroyImmediate(probe); probe = null;
        }

        /// <summary>The nearest tool point within r of a point; false when none.</summary>
        static bool AutoNearest(Vector3 p, float r, out Vector3 q)
        {
            q = p;
            if (s_AutoCells == null) return false;
            float c = Mathf.Max(1e-3f, s_AutoR);
            int cx = Mathf.FloorToInt(p.x / c), cy = Mathf.FloorToInt(p.y / c), cz = Mathf.FloorToInt(p.z / c);
            int reach = Mathf.Max(1, Mathf.CeilToInt(r / c));
            float best = r * r + 1e-12f; bool any = false;
            for (int x = -reach; x <= reach; x++) for (int y = -reach; y <= reach; y++) for (int z = -reach; z <= reach; z++)
            {
                if (!s_AutoCells.TryGetValue(AutoKey(cx + x, cy + y, cz + z), out List<Vector3> l)) continue;
                foreach (Vector3 t in l) { float d = (t - p).sqrMagnitude; if (d <= best) { best = d; q = t; any = true; } }
            }
            return any;
        }

        /// <summary>Adds the entries (called from AddParse with the named entries read): true when resolved. False while the plan's points or the organs are not there yet.</summary>
        delegate long Func_Cells(Vector3 a, Vector3 b);
        static void AutoResolve(List<string> names, List<int> fine, List<float> rad)
        {
            if (!s_AutoReady) return;
            OrganGive give = null;
            foreach (OrganGive g in FindObjectsByType<OrganGive>(FindObjectsSortMode.None)) { give = g; break; }
            if (give == null || give.Organs == null || give.Organs.Count == 0) return;
            s_AutoResolving = true;
            GameObject liningGo = null; bool oldBack = Physics.queriesHitBackfaces;
            try
            {
                float R = s_AutoR;
                float hCoarse = Arg("-surgeo-dissect-world", 3f) * 1e-3f; int fineDiv = (int)Arg("-surgeo-dissect-world-fine", 0f); if (fineDiv < 2) fineDiv = 0;
                int budget = (int)Arg("-surgeo-world-auto-add-budget", 600000f);
                var found = new List<KeyValuePair<float, int>>(); var cands = new List<MeshFilter>(); var est = new List<int>(); var inside = new List<int>(); var thinOf = new List<bool>(); var thick = new List<float>(); var isOpen = new List<bool>(); var clsOf = new List<string>(); var whyOf = new List<string>(); var wholeEst = new List<int>(); var reachOf = new List<string>(); var fullLo = new List<Vector3>(); var fullHi = new List<Vector3>(); var cropLo = new List<Vector3>(); var cropHi = new List<Vector3>();
                // a box round all the tool points, to skip organs far from every one at once
                Bounds pb = new Bounds(); bool pbOk = false;
                foreach (var kv in s_AutoCells) foreach (Vector3 q in kv.Value) { if (!pbOk) { pb = new Bounds(q, Vector3.zero); pbOk = true; } else pb.Encapsulate(q); }
                pb.Expand(2f * R);
                // names that occur more than once among the organs cannot be told apart by an entry (it matches by exact full name)
                var allC = new List<MeshFilter>(); var inGive = new HashSet<MeshFilter>(); var plainSet = new HashSet<MeshFilter>();
                foreach (MeshFilter f in give.Organs) if (f != null && inGive.Add(f)) allC.Add(f);
                // every plain tissue mesh too (StaticSplatRenderer's census rule, any material): the tools can work near an organ OrganGive does not list
                bool plainOn = Arg("-surgeo-world-auto-add-plain", 0f) > 0.5f;      // default off: OrganGive's organs only
                // -surgeo-world-auto-add-route MM: the plain meshes are looked at too, but only by the route and contact rules (reachOnly) unless -plain is on
                bool reachOn = ReachWanted; var reachOnly = new HashSet<MeshFilter>();
                foreach (MeshRenderer r in FindObjectsByType<MeshRenderer>(FindObjectsSortMode.None))
                {
                    if (!(plainOn || reachOn) || !StaticSplatRenderer.IsPlainTissueMesh(r, false, false, !plainOn)) continue;      // route only: the census's size floor (small vessels have under 200 vertices)
                    MeshFilter mf = r.GetComponent<MeshFilter>();
                    if (mf == null || inGive.Contains(mf) || mf == give.Lining || mf.GetComponent<StaticSplatRenderer>() != null) continue;
                    allC.Add(mf); plainSet.Add(mf);
                    if (!plainOn) reachOnly.Add(mf);
                }
                // a cropped plain mesh has its remainder drawn by the static level set (StaticSplatRenderer.ConvertNow, called from the world's build): needs -surgeo-static-levelset 1
                bool everyOn = SurgeoCommandLine.RawValue("-surgeo-static-levelset") == "1";
                var nameCount = new Dictionary<string, int>();
                var nameAll = new Dictionary<string, int>();      // -surgeo-world-auto-add-route: with the plain meshes only it looks at, for its own candidates
                foreach (MeshFilter f in allC)
                {
                    string k = f.name.Replace('_', ' ').Trim().ToLowerInvariant();
                    nameAll.TryGetValue(k, out int c1); nameAll[k] = c1 + 1;
                    if (reachOnly.Contains(f)) continue;
                    nameCount.TryGetValue(k, out int c0); nameCount[k] = c0 + 1;
                }
                var warned = new HashSet<string>();
                // The lining as a temporary mesh collider (backfaces on): a candidate must be reachable from a tool point without crossing it, so
                // the body wall's muscles and vessels behind it are not taken, and retroperitoneal organs beside a retroperitoneal target are.
                MeshCollider liningCol = null;
                if (give.Lining != null && give.Lining.sharedMesh != null && give.Lining.sharedMesh.isReadable)
                {
                    liningGo = new GameObject("auto-add lining probe") { hideFlags = HideFlags.HideAndDontSave };
                    liningGo.transform.SetPositionAndRotation(give.Lining.transform.position, give.Lining.transform.rotation);
                    liningGo.transform.localScale = give.Lining.transform.lossyScale;
                    liningCol = liningGo.AddComponent<MeshCollider>(); liningCol.sharedMesh = give.Lining.sharedMesh;
                    Physics.SyncTransforms();
                }
                Physics.queriesHitBackfaces = true;
                var behind = new System.Text.StringBuilder();
                // -surgeo-data-moves 1: a mesh a case's organ move carries (a blend other than the gas and the table tilt) is left static: its blend moves
                // it, and a copy the world cropped round the tool paths has other vertices than the blend's meshes, so the world would hold it where it was
                // built (view2_adrenal: the freed pancreatic tail stayed in front of the gland while its static remainder rolled away)
                var caseMoved = new HashSet<MeshFilter>();
                // -surgeo-world-auto-add-touch: the vertices of the meshes already in the world, in cells of MM
                Dictionary<long, List<Vector3>> touchCells = null; var touchSet = new HashSet<MeshFilter>();
                if (s_AutoTouchM > 0f && !WorksetOn)      // -surgeo-world-workset 1: the touch rule off (DissectWorld.Workset.cs)
                {
                    touchCells = new Dictionary<long, List<Vector3>>(); int tv = 0, tm = 0;
                    foreach (MeshFilter wf in allC)
                    {
                        if (wf == null || wf.sharedMesh == null || !wf.sharedMesh.isReadable || ClassOf(wf.name) <= 0) continue;
                        Matrix4x4 wl = wf.transform.localToWorldMatrix; tm++;
                        foreach (Vector3 lv in wf.sharedMesh.vertices)
                        {
                            Vector3 q = wl.MultiplyPoint3x4(lv); long k = TouchKey(q, s_AutoTouchM);
                            if (!touchCells.TryGetValue(k, out List<Vector3> lst)) touchCells[k] = lst = new List<Vector3>();
                            lst.Add(q); tv++;
                        }
                    }
                    Debug.Log("[Surgeo] world auto-add touch: " + tv + " vertices of " + tm + " meshes in the world; static sheets within " + (s_AutoTouchM * 1e3f).ToString("0.0") + " mm of them are candidates.");
                }
                if (SurgeoCommandLine.RawValue("-surgeo-data-moves") == "1")
                    foreach (MeshBlend bl in FindObjectsByType<MeshBlend>(FindObjectsSortMode.None))
                        if (bl != null && bl.Label != "Insufflation" && bl.Label != "Table tilt")
                            foreach (MeshBlend.Entry e in bl.Entries) if (e.Filter != null) caseMoved.Add(e.Filter);
                BandBegin(allC, give, caseMoved, R);      // -surgeo-world-workset-band: the band's reference points (DissectWorld.Band.cs); nothing when off
                ReachWorld reachW = reachOn ? ReachWorldBuild(allC) : null;
                var reachC = new List<ReachHit>(); int reachRefused = 0;
                foreach (MeshFilter f in allC)
                {
                    if (f == null || f.sharedMesh == null || f == give.Lining || ClassOf(f.name) > 0) continue;
                    if (caseMoved.Contains(f)) { Debug.Log("[Surgeo] world auto-add: '" + f.name + "' is carried by a case's organ move: left static, its blend moves it (-surgeo-data-moves)."); continue; }
                    Mesh m = f.sharedMesh;
                    if (!m.isReadable) continue;
                    MeshRenderer mr = f.GetComponent<MeshRenderer>();
                    if (mr != null && !pb.Intersects(mr.bounds) && touchCells == null && !(reachOn && ReachBoundsNear(mr.bounds, reachW)) && !BandBoundsNear(mr.bounds)) continue;
                    bool reachOnlyF = reachOnly.Contains(f);
                    Vector3[] v = m.vertices; Matrix4x4 l2w = f.transform.localToWorldMatrix;
                    float nearest = float.MaxValue; int n = 0; Vector3 lo = Vector3.positiveInfinity, hi = Vector3.negativeInfinity;
                    var w3 = new Vector3[v.Length]; var near3 = new bool[v.Length];
                    for (int i = 0; i < v.Length; i++)
                    {
                        w3[i] = l2w.MultiplyPoint3x4(v[i]);
                        float dd = reachOnlyF ? R + 1f : AutoDist(w3[i], R);
                        if (dd > R) continue;
                        near3[i] = true; n++; nearest = Mathf.Min(nearest, dd); lo = Vector3.Min(lo, w3[i]); hi = Vector3.Max(hi, w3[i]);
                    }
                    bool touchOnly = false;
                    if (n == 0 && touchCells != null && !reachOnlyF)
                    {
                        int touching = 0;
                        for (int i = 0; i < w3.Length; i++)
                            if (TouchNear(touchCells, w3[i], s_AutoTouchM)) { near3[i] = true; touching++; lo = Vector3.Min(lo, w3[i]); hi = Vector3.Max(hi, w3[i]); }
                        if (touching >= 20) { n = touching; nearest = R; touchOnly = true; }
                    }
                    ReachHit rh = null;      // -surgeo-world-auto-add-route: the route and contact rules, only for an organ no other rule made a candidate
                    if (n == 0 && reachOn && mr != null && ReachBoundsNear(mr.bounds, reachW))
                    {
                        rh = ReachTest(w3, near3, R, reachW);
                        if (rh != null && rh.CropN > 0) { n = rh.CropN; nearest = R + rh.Gap; lo = rh.Lo; hi = rh.Hi; } else rh = null;
                    }
                    if (n == 0 && !BandReaches(f, w3)) continue;      // BandReaches: false when -surgeo-world-workset-band is off
                    // already drawn whole as a static skin (the surgeon's Start came late): the world must not build it too
                    if (f.GetComponent<StaticSplatRenderer>() != null || f.GetComponent<CtSplatOrgan>() != null)
                    { Debug.LogWarning("[Surgeo] world auto-add: '" + f.name + "' is near the tool paths but already has a static skin; left as it is."); continue; }
                    // a mesh that encloses the cavity or the ports (its bounds contain every trocar pivot: the skin, the wall) is never taken
                    if (s_AutoPivots.Count > 0 && mr != null)
                    {
                        Bounds eb = mr.bounds; bool all = true;
                        foreach (Vector3 pv in s_AutoPivots) if (!eb.Contains(pv)) { all = false; break; }
                        if (all) { Debug.LogWarning("[Surgeo] world auto-add: '" + f.name + "' encloses the cavity and the ports (its bounds contain all " + s_AutoPivots.Count + " trocar pivots); never taken."); continue; }
                    }
                    if ((rh != null ? nameAll : nameCount)[f.name.Replace('_', ' ').Trim().ToLowerInvariant()] > 1)
                    { Debug.LogWarning("[Surgeo] world auto-add: '" + f.name + "' is near the tool paths but its name is not unique among the organs; left out."); continue; }
                    // thin or not, by geometry, of the WHOLE mesh (a crop of a closed organ is an open patch, whose volume depends on the origin):
                    // 2 x volume / area is a sheet's thickness (a tube's radius, a ball's two thirds of it); under two coarse spacings the coarse lattice
                    // holds fewer than about two particles across it, so the organ takes the fine lattice. A mesh with over 1 % of its edges used by
                    // one triangle only (welded by position) is open, a sheet with no inside: thin.
                    string reachNote = "";
                    int[] tr = m.triangles; double vol = 0, area = 0;
                    var weld = new Dictionary<Vector3, int>(v.Length); var wid = new int[v.Length];
                    for (int i = 0; i < v.Length; i++) { if (!weld.TryGetValue(v[i], out int wi)) { wi = weld.Count; weld[v[i]] = wi; } wid[i] = wi; }
                    var edgeUse = new Dictionary<long, int>(tr.Length);
                    for (int t0 = 0; t0 + 2 < tr.Length; t0 += 3)
                    {
                        Vector3 a = w3[tr[t0]], b = w3[tr[t0 + 1]], c = w3[tr[t0 + 2]];
                        vol += Vector3.Dot(a, Vector3.Cross(b, c)) / 6.0;
                        area += 0.5 * Vector3.Cross(b - a, c - a).magnitude;
                        for (int e0 = 0; e0 < 3; e0++)
                        {
                            int i0 = wid[tr[t0 + e0]], i1 = wid[tr[t0 + (e0 + 1) % 3]];
                            long key = i0 < i1 ? ((long)i0 << 32) | (uint)i1 : ((long)i1 << 32) | (uint)i0;
                            edgeUse.TryGetValue(key, out int u0); edgeUse[key] = u0 + 1;
                        }
                    }
                    int boundary = 0; foreach (var ev in edgeUse) if (ev.Value == 1) boundary++;
                    bool open = edgeUse.Count > 0 && boundary > 0.01 * edgeUse.Count;
                    float thickness = area > 1e-9 ? (float)(2.0 * System.Math.Abs(vol) / area) : 0f;
                    bool thin = open || thickness < 2f * hCoarse;
                    isOpen.Add(open);
                    // particles the crop would hold: its box (the vertices inside, a spacing out) over the lattice spacing, thinner things less full
                    float sp = thin && fineDiv > 0 ? hCoarse / fineDiv : hCoarse;
                    Vector3 ext = hi - lo + Vector3.one * (2f * sp);
                    float fill = thin ? 0.15f : 0.4f;
                    int e = (int)Mathf.Min(2e9f, ext.x * ext.y * ext.z * fill / (sp * sp * sp));
                    // the shape of the whole organ: a SHEET (open, or closed with two large axes and a thickness much smaller than them), a TUBE (one long
                    // axis) or a BODY. A sheet is taken whole: a crop leaves a piece whose held edge hangs in mid-air and parts from its static remainder.
                    Extents3(w3, out float ex1, out float ex2, out float ex3);
                    string ext3 = (ex1 * 1e3f).ToString("0") + " x " + (ex2 * 1e3f).ToString("0") + " x " + (ex3 * 1e3f).ToString("0") + " mm";
                    string cls, why;
                    // a sheet must also COVER its principal plane: its area over the plane's box (both faces of a closed mesh count) is a share of it; a branching
                    // vessel tree spreads over two axes too, but its area is a small part of the plane's. Under 0.5 it is a tube (cropped).
                    float areaFill = (float)(area / ((open ? 1.0 : 2.0) * System.Math.Max(1e-9, (double)ex1 * ex2)));
                    string fillNote = ", area fill " + areaFill.ToString("0.00");
                    if (open && areaFill >= 0.5f) { cls = "sheet"; why = "open mesh, " + boundary + " of " + edgeUse.Count + " edges single-use, extents " + ext3 + fillNote; }
                    else if (open) { cls = "tube"; why = "open mesh but a tree, not a sheet: extents " + ext3 + fillNote; }
                    else if (ex2 >= 0.3f * ex1 && thickness <= 0.1f * ex2 && areaFill >= 0.5f) { cls = "sheet"; why = "closed, extents " + ext3 + ", thickness " + (thickness * 1e3f).ToString("0.0") + " mm" + fillNote; }
                    else if (ex2 >= 0.3f * ex1 && thickness <= 0.1f * ex2) { cls = "tube"; why = "two large axes and thin but covers only " + areaFill.ToString("0.00") + " of its plane (a branching tree): extents " + ext3; }
                    else if (ex1 >= 3f * ex2) { cls = "tube"; why = "one long axis, extents " + ext3; }
                    else { cls = "body"; why = "extents " + ext3 + ", thickness " + (thickness * 1e3f).ToString("0.0") + " mm"; }
                    if (WorksetSkip(f, cls, w3, thin, vol, sp, near3, ref n, ref nearest, ref lo, ref hi, ref e)) continue;      // -surgeo-world-workset 1: sheets and pieces that support no data tissue stay static (with -surgeo-world-workset-band: the band's crop, DissectWorld.Band.cs); nothing when off
                    // -surgeo-world-sheet-mm T: a thin sheet is a slab of coarse particles, not a fine sheet (DEVIATION D-S1, at s_SheetSlabM): from here on not thin
                    bool slab = s_SheetSlabM > 0f && cls == "sheet" && thin;
                    if (touchOnly)
                    {
                        if (cls != "sheet") continue;      // -surgeo-world-auto-add-touch: sheets only
                        touchSet.Add(f);
                        why += "; no tool point within reach, taken for touching the world's organs (" + n + " vertices within " + (s_AutoTouchM * 1e3f).ToString("0.0") + " mm, -surgeo-world-auto-add-touch)";
                    }
                    if (rh != null)
                    {
                        string no = ReachRefuse(rh, f, cls, reachW);
                        if (no != null) { reachRefused++; Debug.Log("[Surgeo] world auto-add route: '" + f.name + "' (" + cls + "; " + rh.Why + "): left out, " + no + "."); continue; }
                        why += "; " + rh.Why;
                    }
                    if (slab) { s_AutoSlab[f.name.Replace('_', ' ').Trim()] = SlabReachM(s_SheetSlabM, open, thickness); thin = false; why += "; a coarse slab: the cells within " + (SlabReachM(s_SheetSlabM, open, thickness) * 1e3f).ToString("0.0") + " mm of its triangles (-surgeo-world-sheet-mm, deviation D-S1)"; }
                    // reachable from a tool point without crossing the lining: of the vertices within R (at most 300, evenly spread), the share whose
                    // segment from the nearest tool point does not meet it; at least 20 % keeps the candidate
                    if (liningCol != null && rh != null)
                    {
                        if (!ReachLiningOk(liningCol, rh, out reachNote))
                        {
                            reachRefused++;
                            Debug.Log("[Surgeo] world auto-add route: '" + f.name + "' is behind the lining: " + reachNote + " (" + rh.Why + "); left out.");
                            if (behind.Length < 800) behind.Append(' ').Append(f.name).Append(';');
                            continue;
                        }
                    }
                    else if (liningCol != null)
                    {
                        int tested = 0, reachable = 0, stride = Mathf.Max(1, n / 300), seenNear = 0;
                        for (int i = 0; i < w3.Length; i++)
                        {
                            if (!near3[i]) continue;
                            if ((seenNear++ % stride) != 0) continue;
                            Vector3 tp;
                            if (!(BandIs(f) ? BandNearestRef(f, w3[i], out tp) : AutoNearest(w3[i], R, out tp))) continue;      // a band crop: from its nearest reference point
                            tested++;
                            Vector3 dir = w3[i] - tp; float len = dir.magnitude;
                            if (len < 1e-4f || !liningCol.Raycast(new Ray(tp, dir / len), out _, len)) reachable++;
                        }
                        if (tested > 0 && reachable < 0.2f * tested)
                        {
                            Debug.Log("[Surgeo] world auto-add: '" + f.name + "' is behind the lining: " + reachable + " of " + tested + " vertices within " + (R * 1e3f).ToString("0") + " mm are reachable from a tool point; left out.");
                            if (behind.Length < 800) behind.Append(' ').Append(f.name).Append(';');
                            continue;
                        }
                        reachNote = reachable + " of " + tested + " vertices reachable";
                    }
                    // a big vessel a tool path goes through is not added (pushing it is not what a tool does): the path is logged, for the approach to be routed around it
                    if (cls == "tube")
                    {
                        Extents3(w3, out _, out _, out _, out Vector3 tMean, out Vector3 tAxis);
                        float tr0 = s_AutoTubeR && !open && thickness > 0f ? thickness : 0.25f * (ex2 + ex3);      // -surgeo-world-auto-add-tube-r 1: the tube's own radius
                        if (tr0 >= 1.5f * hCoarse)
                        {
                            int crossings = 0;
                            foreach (AutoToolPath path in s_AutoPaths)
                            {
                                float deepest = 0f;
                                foreach (Vector3 pp in path.Points)
                                {
                                    Vector3 dd2 = pp - tMean; float u2 = Vector3.Dot(dd2, tAxis);
                                    if (Mathf.Abs(u2) > 0.5f * ex1) continue;
                                    float perp = (dd2 - u2 * tAxis).magnitude;
                                    if (perp < 0.8f * tr0) deepest = Mathf.Max(deepest, 0.8f * tr0 - perp);
                                }
                                if (deepest > 0f && warned.Add(f.name + "|" + path.Tool + "|" + path.Action))
                                { Debug.LogWarning("[Surgeo] world auto-add: tool path through " + f.name + ": " + path.Tool + ", " + path.Action + ", depth " + (deepest * 1e3f).ToString("0.0") + " mm (a vessel of radius " + (tr0 * 1e3f).ToString("0.0") + " mm; not added)."); crossings++; }
                            }
                            if (crossings > 0) continue;
                        }
                    }
                    // -surgeo-world-auto-add-sheets 0: a sheet stays a static organ (no crop either); default 1: sheets are taken whole
                    if (cls == "sheet" && !slab && SurgeoCommandLine.RawValue("-surgeo-world-auto-add-sheets") == "0")      // a slab is taken (-surgeo-world-sheet-mm asks for it)
                    { Debug.Log("[Surgeo] world auto-add: '" + f.name + "' is a sheet (" + why + ") and -surgeo-world-auto-add-sheets 0: stays static."); continue; }
                    if (plainSet.Contains(f) && !everyOn && cls != "sheet")
                    { Debug.LogWarning("[Surgeo] world auto-add: '" + f.name + "' (a plain mesh, " + cls + ") is near the tool paths but a crop needs -surgeo-static-levelset 1 to draw what is left of it; left out."); continue; }
                    // particles the whole organ would hold: its volume, or for a sheet its area at least three spacings thick, over the lattice cell
                    int eWhole = (int)Mathf.Min(2e9f, (float)System.Math.Max(System.Math.Abs(vol), area * System.Math.Max(thickness, 3f * sp)) * (cls == "sheet" ? 0.6f : 1f) / (sp * sp * sp));
                    // a slab: its mid-surface area (a closed mesh's area counts both faces) times its thickness (2 x reach, plus a closed sheet's own) over the coarse cell; a crop its share of the vertices
                    if (slab) { double mid = open ? area : 0.5 * area; eWhole = (int)System.Math.Min(2e9, mid * (2.0 * SlabReachM(s_SheetSlabM, open, thickness) + (open ? 0.0 : thickness)) / ((double)hCoarse * hCoarse * hCoarse)); e = (int)((long)eWhole * n / System.Math.Max(1, v.Length)); }
                    reachC.Add(rh);
                    found.Add(new KeyValuePair<float, int>(nearest, cands.Count)); cands.Add(f); est.Add(e); inside.Add(n); thinOf.Add(thin); thick.Add(thickness);
                    clsOf.Add(cls); whyOf.Add(why); wholeEst.Add(eWhole); reachOf.Add(reachNote.Length > 0 ? reachNote + ", " : "");
                    { Vector3 flo = Vector3.positiveInfinity, fhi = Vector3.negativeInfinity; foreach (Vector3 q in w3) { flo = Vector3.Min(flo, q); fhi = Vector3.Max(fhi, q); } fullLo.Add(flo); fullHi.Add(fhi); cropLo.Add(lo); cropHi.Add(hi); }
                }
                AutoProbeCleanup(ref liningGo, liningCol, oldBack);
                if (behind.Length > 0) Debug.Log("[Surgeo] world auto-add: behind the lining, left out:" + behind);
                found.Sort((a, b) => a.Key.CompareTo(b.Key));
                // The fine lattice's box (the build's check: 20 million cells with a margin of 10 each way) as far as it is known now: the case's own
                // fine tissue (data tissues, and static organs the named entries put on the fine lattice). A whole fine sheet that would pass it goes
                // to the COARSE lattice at the build, which leaves holes in a thin sheet: so it is cropped on the fine lattice here instead.
                float hfa = fineDiv > 0 ? hCoarse / fineDiv : hCoarse;
                Vector3 fbLo = Vector3.positiveInfinity, fbHi = Vector3.negativeInfinity;
                foreach (WorldTissue wtf in WorldTissue.All)
                { if (wtf == null || !wtf.Fine) continue; MeshRenderer wr = wtf.GetComponent<MeshRenderer>(); if (wr == null) continue; fbLo = Vector3.Min(fbLo, wr.bounds.min); fbHi = Vector3.Max(fbHi, wr.bounds.max); }
                foreach (MeshFilter sf in allC)
                { if (sf == null || ClassOf(sf.name) <= 0 || !FineStatic(sf.name)) continue; MeshRenderer sr = sf.GetComponent<MeshRenderer>(); if (sr == null) continue; fbLo = Vector3.Min(fbLo, sr.bounds.min); fbHi = Vector3.Max(fbHi, sr.bounds.max); }
                Func_Cells cells = (a, b) => { Vector3 e0 = b - a; return (long)(Mathf.CeilToInt(e0.x / hfa) + 10) * (Mathf.CeilToInt(e0.y / hfa) + 10) * (Mathf.CeilToInt(e0.z / hfa) + 10); };
                int used = 0, taken = 0, left = 0, reachTaken = 0, reachRoute = 0, reachUsed = 0, reachLeft = 0;
                var leftOut = new System.Text.StringBuilder();
                foreach (var kv in found)
                {
                    MeshFilter f = cands[kv.Value]; int e = est[kv.Value];
                    bool whole = clsOf[kv.Value] == "sheet" && !BandIs(f);      // a band sheet is a cropped patch (DissectWorld.Band.cs)
                    if (!whole && reachC[kv.Value] != null && plainSet.Contains(f) && f.sharedMesh.vertexCount < 200) whole = true;      // route: a small plain mesh is taken whole (its remainder could not be drawn: ConvertNow's 200-vertex floor)
                    if (whole && thinOf[kv.Value] && fineDiv > 0)
                    {
                        Vector3 ulo = Vector3.Min(fbLo, fullLo[kv.Value]), uhi = Vector3.Max(fbHi, fullHi[kv.Value]);
                        long ac = cells(ulo, uhi);
                        if (ac > FineBoxMax)
                        {
                            whole = false;
                            Debug.LogWarning("[Surgeo] world auto-add: '" + f.name + "': the whole sheet would grow the fine lattice box to " + ac + " cells (limit " + FineBoxMax + "), which would put it on the coarse lattice (holes in a thin sheet): cropped on the fine lattice instead.");
                            if (plainSet.Contains(f) && !everyOn) { left++; if (leftOut.Length < 600) leftOut.Append(' ').Append(f.name).Append(" (whole sheet over the fine box limit, and a plain mesh cannot be cropped without -surgeo-static-levelset 1);"); continue; }
                        }
                    }
                    if (whole)
                    {
                        // a sheet whole: all of it. Past the budget it falls back to the crop, and says so
                        if (used + wholeEst[kv.Value] <= budget) e = wholeEst[kv.Value];
                        else if (plainSet.Contains(f) && !everyOn) { left++; if (leftOut.Length < 600) leftOut.Append(' ').Append(f.name).Append(" (whole sheet ~").Append(wholeEst[kv.Value]).Append(", cannot be cropped without -surgeo-static-levelset 1);"); continue; }
                        else { whole = false; Debug.LogWarning("[Surgeo] world auto-add: '" + f.name + "': the whole sheet (about " + wholeEst[kv.Value] + " particles) would pass the budget (" + used + " used of " + budget + "): cropped instead."); }
                    }
                    if (!whole && touchSet.Contains(f))
                    { left++; if (leftOut.Length < 600) leftOut.Append(' ').Append(f.name).Append(" (a touching sheet is taken whole or not at all);"); continue; }
                    if (BandBudgetRefuses(f, ref e, leftOut)) { left++; continue; }      // -surgeo-world-workset-band: the band's own budget; nothing when off
                    if (MoreParts().Length + 2 + names.Count > 63 || used + e > budget)
                    {
                        left++; if (reachC[kv.Value] != null) reachLeft++; if (leftOut.Length < 600) leftOut.Append(' ').Append(f.name).Append(" (").Append((kv.Key * 1e3f).ToString("0")).Append(" mm, ~").Append(e).Append(");");
                        continue;
                    }
                    string nm = f.name.Replace('_', ' ').Trim();
                    if (plainSet.Contains(f)) { s_AutoExtra.Add(f); if (!whole) { MeshRenderer cr = f.GetComponent<MeshRenderer>(); if (cr != null) s_AutoConvert.Add(cr); } }
                    if (thinOf[kv.Value] && fineDiv > 0)
                    {
                        Vector3 blo = whole ? fullLo[kv.Value] : cropLo[kv.Value], bhi = whole ? fullHi[kv.Value] : cropHi[kv.Value];
                        Vector3 ulo = Vector3.Min(fbLo, blo), uhi = Vector3.Max(fbHi, bhi);
                        if (!whole && cells(ulo, uhi) > FineBoxMax)
                        { left++; if (leftOut.Length < 600) leftOut.Append(' ').Append(f.name).Append(" (even the crop would pass the fine box limit);"); continue; }
                        fbLo = ulo; fbHi = uhi;
                    }
                    ReachHit rc = reachC[kv.Value];
                    if (rc != null) { reachTaken++; if (rc.ByRoute) reachRoute++; reachUsed += e; if (!whole) ReachAddPoints(rc.Pts); s_ReachNames.Add(nm); }
                    names.Add(nm); fine.Add(thinOf[kv.Value] ? 1 : -1); rad.Add(whole ? 0f : (rc != null ? R + ReachTag : BandRadius(f, R, e))); used += e; taken++;
                    s_AutoNearest[nm] = kv.Key;
                    Debug.Log("[Surgeo] world auto-add: '" + f.name + "': " + (plainSet.Contains(f) ? "plain mesh, " : "") + reachOf[kv.Value] + clsOf[kv.Value] + " (" + whyOf[kv.Value] + "); nearest tool point " + (kv.Key * 1e3f).ToString("0.0") + " mm, " + inside[kv.Value] + " vertices within " + (R * 1e3f).ToString("0") + " mm; " + (whole ? "taken whole, no crop" : "cropped to " + (R * 1e3f).ToString("0") + " mm of the " + (rc != null ? "route or contact points (-surgeo-world-auto-add-route)" : "tool points")) + "; whole-mesh thickness " + (thick[kv.Value] * 1e3f).ToString("0.0") + " mm, " + (isOpen[kv.Value] ? "open" : "closed") + " mesh, " + (thinOf[kv.Value] ? "fine" : "coarse") + " lattice, about " + e + " particles.");
                }
                Debug.Log("[Surgeo] world auto-add: " + taken + " organs added (about " + used + " particles, budget " + budget + ")" + (left > 0 ? "; " + left + " left out for the budget or the body limit:" + leftOut : "") + ".");
                if (reachOn) Debug.Log("[Surgeo] world auto-add route: " + reachTaken + " organs added by the route and contact rules (" + reachRoute + " for a tool's route, " + (reachTaken - reachRoute) + " for lying against the world's organs near the work; about " + reachUsed + " particles of the " + used + " used, budget " + budget + "); " + reachRefused + " refused by their own tests, " + reachLeft + " left out for the budget or the body limit.");
                int baseCount = s_AddNames.Length;
                s_AddNames = names.ToArray(); s_AddFine = fine.ToArray(); s_AddRadius = rad.ToArray();
                s_AddAuto = new bool[names.Count];
                for (int i = baseCount; i < names.Count; i++) s_AddAuto[i] = true;
                s_AutoDone = true;
            }
            finally { AutoProbeCleanup(ref liningGo, null, oldBack); s_AutoResolving = false; }
        }

        /// <summary>The extents (m) of a point set along its principal axes, largest first (power iteration on the covariance, then in the plane across).</summary>
        internal static void Extents3(Vector3[] pts, out float e1, out float e2, out float e3) { Extents3(pts, out e1, out e2, out e3, out _, out _); }
        internal static void Extents3(Vector3[] pts, out float e1, out float e2, out float e3, out Vector3 meanOut, out Vector3 axisOut)
        {
            Vector3 mean = Vector3.zero; foreach (Vector3 p in pts) mean += p; mean /= Mathf.Max(1, pts.Length);
            double xx = 0, xy = 0, xz = 0, yy = 0, yz = 0, zz = 0;
            foreach (Vector3 p in pts) { Vector3 d = p - mean; xx += d.x * d.x; xy += d.x * d.y; xz += d.x * d.z; yy += d.y * d.y; yz += d.y * d.z; zz += d.z * d.z; }
            Vector3 Mul(Vector3 v) => new Vector3((float)(xx * v.x + xy * v.y + xz * v.z), (float)(xy * v.x + yy * v.y + yz * v.z), (float)(xz * v.x + yz * v.y + zz * v.z));
            Vector3 a1 = (Vector3.right + Vector3.up * 0.3f + Vector3.forward * 0.1f).normalized;
            for (int i = 0; i < 30; i++) { Vector3 n = Mul(a1); if (n.sqrMagnitude < 1e-30f) break; a1 = n.normalized; }
            Vector3 a2 = Vector3.Cross(a1, Mathf.Abs(a1.y) < 0.9f ? Vector3.up : Vector3.right).normalized;
            for (int i = 0; i < 30; i++) { Vector3 n = Mul(a2); n -= Vector3.Dot(n, a1) * a1; if (n.sqrMagnitude < 1e-30f) break; a2 = n.normalized; }
            Vector3 a3 = Vector3.Cross(a1, a2).normalized;
            float lo1 = float.MaxValue, hi1 = float.MinValue, lo2 = float.MaxValue, hi2 = float.MinValue, lo3 = float.MaxValue, hi3 = float.MinValue;
            foreach (Vector3 p in pts)
            {
                Vector3 d = p - mean; float u = Vector3.Dot(d, a1), v = Vector3.Dot(d, a2), w = Vector3.Dot(d, a3);
                lo1 = Mathf.Min(lo1, u); hi1 = Mathf.Max(hi1, u); lo2 = Mathf.Min(lo2, v); hi2 = Mathf.Max(hi2, v); lo3 = Mathf.Min(lo3, w); hi3 = Mathf.Max(hi3, w);
            }
            e1 = hi1 - lo1; e2 = hi2 - lo2; e3 = hi3 - lo3; meanOut = mean; axisOut = a1;
            if (e2 < e3) { float t = e2; e2 = e3; e3 = t; }
        }

        /// <summary>After the build: the auto-added organs' real particle counts, and the total extra.</summary>
        void AutoAddReport(int worldTotal)
        {
            if (!AutoAddWanted || s_AddAuto == null) return;
            int extra = 0, count = 0, reachCount = 0, reachExtra = 0;
            foreach (Organ o in _organs)
            {
                if (o.Group != 2) continue;
                int i = AddIndex(o.Name);
                if (i < 0 || i >= s_AddAuto.Length || !s_AddAuto[i]) continue;
                extra += o.Nodes; count++;
                s_AutoNearest.TryGetValue(s_AddNames[i], out float nd);
                if (s_ReachNames.Contains(s_AddNames[i])) { reachCount++; reachExtra += o.Nodes; Debug.Log("[Surgeo] world auto-add route: '" + o.Name + "' built: " + o.Nodes + " particles (" + (s_AddRadius[i] > ReachTag ? "crop radius " + ((s_AddRadius[i] - ReachTag) * 1e3f).ToString("0") + " mm round its route or contact points" : "taken whole") + ")."); continue; }
                Debug.Log("[Surgeo] world auto-add: '" + o.Name + "' built: " + o.Nodes + " particles (nearest tool point " + (nd * 1e3f).ToString("0.0") + " mm, crop radius " + (s_AddRadius[i] * 1e3f).ToString("0") + " mm).");
            }
            Debug.Log("[Surgeo] world auto-add: " + count + " organs, " + extra + " extra particles in a world of " + worldTotal + ".");
            if (ReachWanted) Debug.Log("[Surgeo] world auto-add route: " + reachCount + " of them by the route and contact rules, " + reachExtra + " particles (the total above includes them; world " + worldTotal + ").");
        }
    }
}
