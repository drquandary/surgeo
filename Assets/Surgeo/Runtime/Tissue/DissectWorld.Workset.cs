using System;
using System.Collections;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using System.Text;
using UnityEngine;
using Debug = UnityEngine.Debug;

namespace Surgeo.Runtime
{
    // -surgeo-world-workset 1 (default off): the particle world holds only what the operation works on; the rest of the abdomen is static
    // scenery (the paper's static surface: StaticSplatRenderer with -surgeo-static-levelset 1, still moved by its blends, the table tilt
    // and a case's moves, StaticSplatRenderer.Follow.cs / MeshBlend, and still solid to the tools: StaticSolid, -surgeo-static-solid 1).
    //  * Which organs: the case's own operative list. The case file's "WorldWorkset" (Tools/Harness/cases/CASE/case.json, organ names in
    //    data) holds world flags (for the cholecystectomy "-surgeo-dissect-world-more none": the stomach, duodenum, colon and bowel leave the
    //    world); regress_run.py merges them over the derived/case world flags when the run has -surgeo-world-workset 1. The data tissues, the
    //    main body's organs (-surgeo-dissect-world-organs: the whole liver) and the lining stay as before.
    //  * The auto-add (-surgeo-world-auto-add, DissectWorld.AutoAdd.cs) is restricted: the touch rule (-surgeo-world-auto-add-touch) and the
    //    route and contact rules (-surgeo-world-auto-add-route) are off; a SHEET is never taken (whole or cropped: a mesentery, a mesocolon,
    //    the diaphragm stay scenery); a tube or a body the radius rule finds is kept only as a SUPPORT piece: at least
    //    -surgeo-world-workset-join-min (3) of its vertices within -surgeo-world-workset-join-mm (4 mm) of a data tissue's vertices (the
    //    parent duct or vessel the joins and glue use; run K4's "joins as built"). Geometry only, no names.
    //  * The level set: the fine N (-surgeo-world-levelset) stays on the data tissues, the main body's organs and the support pieces; an
    //    organ a -surgeo-dissect-world-more entry still puts in takes -surgeo-world-workset-far-n (2).
    //  * The pre-bake estimate (also alone: -surgeo-world-levelset-preflight 1): before an organ's level-set grid is made, its splats are
    //    estimated from its mesh area (0.5 x area x N^3 / h^2, the static path's own estimate, StaticSplatRenderer.LevelSet.cs) times
    //    -surgeo-world-levelset-preflight-k (1); an organ whose estimate would pass -surgeo-world-levelset-max is not baked (the old surface,
    //    as when the budget test after the bake refused it: run K4 baked the diaphragm's 83.6 M voxels, then threw them away). The estimate
    //    and the kept count are logged side by side at the end of the build, to calibrate k.
    //  * StaticSolid follows moved organs faster (StaticSolid.Workset.cs): the round robin skips layers whose mesh did not change, one
    //    re-merge every 2 frames (was 10), each layer at most every 6 frames (was 20).
    //  * Logs: "[Surgeo] world workset" (the start line, each candidate kept or left static, the build's totals and memory at the end, 30
    //    and 900 frames after it: process private, its peak, the system's commit headroom).
    // Off: none of this runs; every path is the old one.
    public sealed partial class DissectWorld
    {
        static int s_WsMode = -1, s_PfMode = -1;
        /// <summary>-surgeo-world-workset 1.</summary>
        internal static bool WorksetOn
        {
            get { if (s_WsMode < 0) s_WsMode = SurgeoCommandLine.RawValue("-surgeo-world-workset") == "1" ? 1 : 0; return s_WsMode == 1; }
        }
        /// <summary>The pre-bake splat estimate: with the workset, or alone (-surgeo-world-levelset-preflight 1).</summary>
        static bool LsPreflightOn
        {
            get { if (s_PfMode < 0) s_PfMode = SurgeoCommandLine.RawValue("-surgeo-world-levelset-preflight") == "1" ? 1 : 0; return WorksetOn || s_PfMode == 1; }
        }
        static float WsJoinM => Arg("-surgeo-world-workset-join-mm", 4f) * 1e-3f;
        static int WsJoinMin => Mathf.Max(1, Mathf.RoundToInt(Arg("-surgeo-world-workset-join-min", 3f)));
        static int WsFarN => Mathf.Clamp(Mathf.RoundToInt(Arg("-surgeo-world-workset-far-n", 2f)), 1, 8);
        static float PfK => Arg("-surgeo-world-levelset-preflight-k", 1f);

        static bool s_WsAnnounced;
        static Dictionary<long, List<Vector3>> s_WsCells;
        static Bounds s_WsBox; static int s_WsTissueVerts = -1;
        static int s_WsSheets, s_WsKept, s_WsLeft;
        static readonly StringBuilder s_WsKeptNames = new StringBuilder(), s_WsLeftNames = new StringBuilder();

        static string WsList(string[][] more)
        {
            if (more.Length == 0) return "none";
            var sb = new StringBuilder();
            foreach (string[] e in more) sb.Append(sb.Length > 0 ? "; " : "").Append(string.Join("+", e));
            return sb.ToString();
        }

        /// <summary>The one start line (the first time the workset is consulted).</summary>
        static void WsAnnounce()
        {
            if (!WorksetOn || s_WsAnnounced) return;
            s_WsAnnounced = true;
            string[] organs = OrganParts();
            Debug.Log("[Surgeo] world workset on (-surgeo-world-workset 1): the world's other organs (-surgeo-dissect-world-more): " + WsList(MoreParts()) +
                      "; glued to the main body (-surgeo-dissect-world-organs): " + (organs.Length == 0 ? "none" : string.Join("; ", organs)) +
                      "; auto-add: the touch rule and the route and contact rules off, sheets left static, a tube or body kept only with at least " + WsJoinMin +
                      " vertices within " + (WsJoinM * 1e3f).ToString("0.0") + " mm of a data tissue (a support piece); level set: the fine N on the data tissues, the main body's organs and the support pieces, N " +
                      WsFarN + " on a -more organ; the pre-bake splat estimate on (k " + PfK.ToString("0.00") + "); the static-solid field follows moved organs every 2 frames. Everything else is static scenery (static level set, solid, moved by its blends).");
        }

        /// <summary>The data tissues' vertices (world, as now) in cells of the join distance; their box grown by it.</summary>
        static void WsTissueCells()
        {
            if (s_WsCells != null) return;
            float c = Mathf.Max(1e-3f, WsJoinM);
            s_WsCells = new Dictionary<long, List<Vector3>>(); s_WsTissueVerts = 0;
            bool any = false; int unread = 0;
            foreach (WorldTissue t in WorldTissue.All)
            {
                if (t == null) continue;
                MeshFilter mf = t.GetComponent<MeshFilter>();
                if (mf == null || mf.sharedMesh == null) continue;
                if (!mf.sharedMesh.isReadable) { unread++; continue; }
                Matrix4x4 l2w = mf.transform.localToWorldMatrix;
                foreach (Vector3 lv in mf.sharedMesh.vertices)
                {
                    Vector3 q = l2w.MultiplyPoint3x4(lv); long k = TouchKey(q, c);
                    if (!s_WsCells.TryGetValue(k, out List<Vector3> l)) s_WsCells[k] = l = new List<Vector3>();
                    l.Add(q); s_WsTissueVerts++;
                    if (!any) { s_WsBox = new Bounds(q, Vector3.zero); any = true; } else s_WsBox.Encapsulate(q);
                }
            }
            s_WsBox.Expand(2f * c);
            Debug.Log("[Surgeo] world workset: the join test reads " + s_WsTissueVerts + " vertices of the data tissues" + (unread > 0 ? " (" + unread + " tissue meshes not readable, left out)" : "") + ".");
        }

        /// <summary>
        /// The auto-add's candidate test (AutoResolve, after the candidate's shape class): true leaves it static. A sheet always; a tube or a body
        /// unless at least WsJoinMin of its vertices lie within WsJoinM of a data tissue's vertices. False with the switch off.
        /// </summary>
        static bool WorksetSkip(MeshFilter f, string cls, Vector3[] w3)
        {
            if (!WorksetOn || f == null) return false;
            WsAnnounce();
            if (cls != "sheet" && WsWholeSkip(f, cls)) return true;      // -surgeo-world-workset-whole 1 (DissectWorld.WorksetWhole.cs); off: false
            if (cls == "sheet")
            {
                s_WsSheets++; s_WsLeft++; if (s_WsLeftNames.Length < 1200) s_WsLeftNames.Append(' ').Append(f.name).Append(" (sheet);");
                Debug.Log("[Surgeo] world workset: '" + f.name + "' is a sheet: left static (scenery: the static level set draws it, its blends move it, it is solid to the tools).");
                return true;
            }
            WsTissueCells();
            if (s_WsTissueVerts <= 0) { Debug.LogWarning("[Surgeo] world workset: no data tissue vertices to test '" + f.name + "' against: kept (the old rule)."); return false; }
            float c = Mathf.Max(1e-3f, WsJoinM);
            int need = WsJoinMin, near = WsSupportCount(w3, out float best);
            string nearest = best < float.MaxValue ? (Mathf.Sqrt(best) * 1e3f).ToString("0.0") + " mm" : "over " + (c * 1e3f).ToString("0.0") + " mm";
            if (near >= need)
            {
                s_WsKept++; if (s_WsKeptNames.Length < 1200) s_WsKeptNames.Append(' ').Append(f.name).Append(';');
                Debug.Log("[Surgeo] world workset: '" + f.name + "' (" + cls + "): at least " + need + " vertices within " + (c * 1e3f).ToString("0.0") + " mm of the data tissues (nearest " + nearest + "): kept, a support piece.");
                return false;
            }
            s_WsLeft++; if (s_WsLeftNames.Length < 1200) s_WsLeftNames.Append(' ').Append(f.name).Append(" (").Append(cls).Append(");");
            Debug.Log("[Surgeo] world workset: '" + f.name + "' (" + cls + "): " + near + " vertices within " + (c * 1e3f).ToString("0.0") + " mm of the data tissues (nearest " + nearest + "): left static (scenery, solid to the tools).");
            return true;
        }

        /// <summary>The support test's count: vertices of w3 within the join distance of a data tissue's vertices (it stops at the join minimum); best: the
        /// nearest squared distance seen. WsTissueCells must have run.</summary>
        static int WsSupportCount(Vector3[] w3, out float best)
        {
            float c = Mathf.Max(1e-3f, WsJoinM), c2 = c * c;
            best = float.MaxValue;
            int near = 0, need = WsJoinMin;
            if (s_WsCells == null) return 0;
            for (int i = 0; i < w3.Length && near < need; i++)
            {
                Vector3 q = w3[i];
                if (!s_WsBox.Contains(q)) continue;
                bool hit = false;
                for (int dx = -1; dx <= 1; dx++) for (int dy = -1; dy <= 1; dy++) for (int dz = -1; dz <= 1; dz++)
                    if (s_WsCells.TryGetValue(TouchKey(q + new Vector3(dx * c, dy * c, dz * c), c), out List<Vector3> l))
                        foreach (Vector3 w in l) { float d = (w - q).sqrMagnitude; if (d < best) best = d; if (d <= c2) hit = true; }
                if (hit) near++;
            }
            return near;
        }

        // ---------------------------------------------------------------- the level set

        readonly Dictionary<Organ, long> _pfEstimate = new Dictionary<Organ, long>();
        int _pfRejected, _wsFarOrgans; long _pfRejectedSplats;

        /// <summary>LevelSetBegin: the start line, the counts cleared. Nothing when both switches are off.</summary>
        void WorksetLsBegin()
        {
            if (!LsPreflightOn) return;
            WsAnnounce();
            _pfEstimate.Clear(); _pfRejected = 0; _pfRejectedSplats = 0; _wsFarOrgans = 0;
        }

        /// <summary>The N of an organ's level set: the far N for an organ a -surgeo-dissect-world-more entry put in (workset only); else n.</summary>
        int WorksetLsN(Organ o, int n)
        {
            if (!WorksetOn || o == null || o.IsTissue || o.Fine || o.Lining || o.Group != 2) return n;
            int more = MoreParts().Length;
            if (o.Class < 2 || o.Class >= more + 2) return n;
            int far = Mathf.Min(n, WsFarN);
            if (far != n) { _wsFarOrgans++; Debug.Log("[Surgeo] world workset: level set of '" + o.Name + "' (a -more organ, body " + o.Class + ") at N " + far + ", not " + n + "."); }
            return far;
        }

        /// <summary>True: the organ's estimated splats would pass the level-set budget, so its grid is never made (the old surface is kept).</summary>
        bool LsPreflightRejects(Organ o, int[] tris, LsOrgan lo)
        {
            if (!LsPreflightOn || o == null || o.V == null || tris == null) return false;
            double area = 0;
            for (int t = 0; t + 2 < tris.Length; t += 3)
            {
                int a = tris[t], b = tris[t + 1], c = tris[t + 2];
                if (a >= o.V.Length || b >= o.V.Length || c >= o.V.Length) continue;
                area += 0.5 * Vector3.Cross(o.V[b] - o.V[a], o.V[c] - o.V[a]).magnitude;
            }
            float h = o.Fine && _fine != null ? _fine.H : _coarse.H;
            double est = PfK * 0.5 * area * lo.N * lo.N * lo.N / ((double)h * h);
            _pfEstimate[o] = (long)est;
            if (_lsTotal + est <= _lsBudget) return false;
            _pfRejected++; _pfRejectedSplats += (long)est;
            Debug.LogWarning("[Surgeo] levelset preflight: " + o.Name + ": about " + (long)est + " splats (mesh area " + (area * 1e4).ToString("0") + " cm2, N " + lo.N + ", spacing " + (h * 1e3f).ToString("0.###") +
                             " mm) would pass the budget (" + _lsTotal + " used of " + _lsBudget + "): not baked, old surface kept.");
            return true;
        }

        // ---------------------------------------------------------------- the end of the build

        /// <summary>The build's end (after MtBuildEnd): what the world holds, the estimates against the kept counts, memory now and later.</summary>
        void WorksetBuildEnd()
        {
            if (LsPreflightOn && _pfEstimate.Count > 0)
            {
                var sb = new StringBuilder("[Surgeo] levelset preflight: estimate / kept splats:");
                foreach (var kv in _pfEstimate)
                {
                    long kept = _ls.TryGetValue(kv.Key, out LsOrgan lo) ? lo.Band : -1;
                    sb.Append(' ').Append(kv.Key.Name).Append(' ').Append(kv.Value).Append(" / ").Append(kept >= 0 ? kept.ToString() : "not baked").Append(';');
                }
                sb.Append(" refused before the bake: ").Append(_pfRejected).Append(" organs (about ").Append(_pfRejectedSplats).Append(" splats).");
                Debug.Log(sb.ToString());
            }
            if (!WorksetOn) return;
            int tissues = 0, tissueN = 0, body = 0, bodyN = 0, more = 0, moreN = 0, added = 0, addedN = 0, lining = 0, liningN = 0; long splats = 0;
            int moreCount = MoreParts().Length;
            var names = new StringBuilder();
            foreach (Organ o in _organs)
            {
                splats += o.SplatCount;
                if (o.Lining) { lining++; liningN += o.Nodes; continue; }
                if (o.IsTissue || o.Group == 1) { tissues++; tissueN += o.Nodes; continue; }
                if (o.Class == 1) { body++; bodyN += o.Nodes; }
                else if (o.Class >= 2 && o.Class < moreCount + 2) { more++; moreN += o.Nodes; }
                else { added++; addedN += o.Nodes; }
                if (names.Length < 1500) names.Append(' ').Append(o.Name).Append(' ').Append(o.Nodes).Append(';');
            }
            int total = 0; foreach (Organ o in _organs) total += o.Nodes;
            Debug.Log("[Surgeo] world workset: built: " + _organs.Count + " organs, " + total + " particles, " + splats + " splats (level set " + _lsTotal + " of " + _lsBudget + "): data tissues and bodies " + tissues + " (" + tissueN +
                      " particles); the main body's organs " + body + " (" + bodyN + "); -more organs " + more + " (" + moreN + ", " + _wsFarOrgans + " at the far N); auto-add support pieces " + added + " (" + addedN + "); lining " + lining +
                      " (" + liningN + "). World organs other than the data tissues and the lining:" + (names.Length > 0 ? names.ToString() : " none") +" Auto-add: " + s_WsKept + " kept, " + s_WsLeft + " left static (" + s_WsSheets + " sheets):" + (s_WsLeftNames.Length > 0 ? s_WsLeftNames.ToString() : " none") + ".");
            BandBuildEnd();      // -surgeo-world-workset-band (DissectWorld.Band.cs): nothing when off
            WsMemLine("build done");
            if (isActiveAndEnabled) StartCoroutine(WsMemLater());
        }

        IEnumerator WsMemLater()
        {
            for (int f = 0; f < 30; f++) yield return null;
            WsMemLine("30 frames after the build");
            for (int f = 0; f < 870; f++) yield return null;
            WsMemLine("900 frames after the build (steady)");
        }

        static void WsMemLine(string when)
        {
            long peak = -1;
            try
            {
                var c = new ProcessMemoryCountersEx { cb = (uint)Marshal.SizeOf(typeof(ProcessMemoryCountersEx)) };
                if (K32GetProcessMemoryInfo(GetCurrentProcess(), ref c, c.cb)) peak = (long)c.PeakPagefileUsage.ToUInt64();
            }
            catch (Exception) { }
            string commit = "n/a";
            try
            {
                var m = new MemoryStatusEx { dwLength = (uint)Marshal.SizeOf(typeof(MemoryStatusEx)) };
                if (GlobalMemoryStatusEx(ref m))
                    commit = Gb((long)(m.ullTotalPageFile - m.ullAvailPageFile)) + " of " + Gb((long)m.ullTotalPageFile) + " GB used, " + Gb((long)m.ullAvailPageFile) + " GB free; physical " + Gb((long)m.ullAvailPhys) + " of " + Gb((long)m.ullTotalPhys) + " GB free";
            }
            catch (Exception) { }
            Debug.Log("[Surgeo] world workset: memory " + when + " (" + Time.realtimeSinceStartup.ToString("0") + " s since start): " + MtNow() + "; peak private " + (peak >= 0 ? Gb(peak) : "n/a") + " GB; system commit " + commit + ".");
        }

        [StructLayout(LayoutKind.Sequential)]
        struct MemoryStatusEx
        {
            public uint dwLength, dwMemoryLoad;
            public ulong ullTotalPhys, ullAvailPhys, ullTotalPageFile, ullAvailPageFile, ullTotalVirtual, ullAvailVirtual, ullAvailExtendedVirtual;
        }
        [DllImport("kernel32.dll")] static extern bool GlobalMemoryStatusEx(ref MemoryStatusEx m);
    }
}
