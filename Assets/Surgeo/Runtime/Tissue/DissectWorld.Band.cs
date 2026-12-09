using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Text;
using UnityEngine;
using Debug = UnityEngine.Debug;

namespace Surgeo.Runtime
{
    // -surgeo-world-workset-band MM (default off; try 25; needs -surgeo-world-workset 1 and -surgeo-world-auto-add R): the middle way between the
    // workset (DissectWorld.Workset.cs: only the operation's tissues, the whole liver and their support pieces are particles; the stomach, colon,
    // duodenum, bowel and sheets are static scenery that cannot be pushed) and the full world. Run N1 (12-09): tool shafts sat 10-13 mm inside the
    // static colon and stomach (checks (s), (r)) and the world organs went into static ones ((g): duodenum 9 mm, gall bladder 3.7 mm). Here the
    // PARTS of the neighbouring organs near the work are particles again; the rest of each such organ stays static.
    //  * The band's reference points (BandBegin, at the auto-add's choice, world, at rest; geometry only, no names):
    //      tool paths: every working port's straight line to the plan's targets that the tool fits (the route rule's lines, LapSurgeonBase.Reach.cs,
    //      collected for the band too), the auto-add's own approach paths and work points, sampled every 2 mm from 40 mm in from the pivot;
    //      the data tissues' vertices and triangle centres; the support pieces' parts within R of the tool points (the world crop they get);
    //      a case move of a WORLD organ (the liver_lift of the main body): its vertices that move at least -surgeo-world-workset-band-move-mm
    //      (2 mm) at full, at 0, 1/3, 2/3 and the full move (the surface where the lifted liver moves).
    //  * A static tube or body (an auto-add candidate, OrganGive's) with at least -surgeo-world-workset-band-min (20) vertices within MM of those
    //    points is taken CROPPED to that part (unless it is a support piece: those keep the workset's rule). Thin ones (they would take the fine
    //    lattice) stay static. A SHEET only as a thin patch (the -surgeo-world-sheet-mm slab) cropped to MM of the TOOL PATHS alone, and only when
    //    that many of its vertices lie within MM of them; otherwise static. The auto-add's other tests still apply (behind the lining, from the
    //    nearest reference point; a big vessel a tool path goes through; the body limit; names).
    //  * The scope's view of the work: inside the cone from the camera port's pivot to the data tissues' centre (half angle
    //    -surgeo-world-workset-band-view-deg, 30) the crop reaches -surgeo-world-workset-band-view K (1.6) times MM, so the crop face lies at the
    //    edge of the view or farther back, not in front of the work. K 1 turns it off.
    //  * Budget: -surgeo-world-workset-band-budget (140000 particles: run N1's world was 307k), estimated as the whole organ's volume times the
    //    share of its vertices in the crop; taken nearest a tool path first; an organ that does not fit with the view's reach is tried without
    //    it, else left static. At the end of the build the world's total is held against -surgeo-world-workset-band-world-max (450000, a warning).
    //  * The seam. A cropped mesh is an open patch, and ray parity fails at its open face: (1) the particles' cells (the coarse Voxelize) and
    //    (2) the world level set's label (LevelSetBake's votes) are taken from the WHOLE closed mesh and then cut by the crop BY PLACE, so the
    //    world piece is exactly organ-inside-the-crop with a clean face; (3) the static remainder (StaticSplatRenderer.LevelSet.cs) leaves out its
    //    surface voxels and its interior fill that lie inside the crop BY PLACE (the same test, AddInside), so remainder and piece meet without
    //    overlap or gap; (4) the remainder takes the world's level-set N (StaticSplatRenderer.Workset.cs), the same splat size as the piece.
    //    The crop's boundary layer is held where it was cut by -surgeo-world-add-hold-edge 1 (pinned, rest plus the drive: the tilt moves it
    //    with the remainder through -surgeo-world-follow-moves 1's match by position); the static solid and the depth checks already take the
    //    remainder only (AddInside). Sheets keep the triangle crop of the auto-add (their slab is drawn from its triangles).
    //  * A coarse SUPPORT piece (the workset's rule: a duct or vessel or bowel part against a data tissue, cropped round the tool points; run N1's
    //    duodenum piece lay 6.3 mm inside its own static remainder) keeps its crop but takes the same cut by place (tag 50 below).
    //  * The crop radius is stored as MM + a tag (20: all points with the view's reach, 30: all points, 40: the tool paths only, 50: a support
    //    piece's R round the tool points, cut by place), which AutoDist / AddInside read (DissectWorld.AutoAdd.cs), as the route rule's ReachTag
    //    (10) is read.
    //  * Logs: "[Surgeo] world workset band:" the start (reference points), each candidate (kept, left static, why), each organ taken, at the end
    //    of the build one line per banded organ (particles, splats, why, the crop face's area) and the totals; the static remainder's lines.
    // Off: none of this runs (every hook returns at once); the workset and every other path are unchanged.
    public sealed partial class DissectWorld
    {
        static readonly float s_BandM = Arg("-surgeo-world-workset-band", 0f) * 1e-3f;
        /// <summary>-surgeo-world-workset-band MM with the workset and the auto-add on.</summary>
        public static bool BandWanted => s_BandM > 0f && WorksetOn && AutoAddWanted;
        static int BandBudget => Mathf.RoundToInt(Arg("-surgeo-world-workset-band-budget", 140000f));
        static int BandWorldMax => Mathf.RoundToInt(Arg("-surgeo-world-workset-band-world-max", 450000f));
        static float BandViewK => Mathf.Max(1f, Arg("-surgeo-world-workset-band-view", 1.6f));
        static float BandViewDeg => Mathf.Clamp(Arg("-surgeo-world-workset-band-view-deg", 30f), 1f, 89f);
        static int BandMin => Mathf.Max(1, Mathf.RoundToInt(Arg("-surgeo-world-workset-band-min", 20f)));
        static float BandMoveM => Arg("-surgeo-world-workset-band-move-mm", 2f) * 1e-3f;

        const float BandTagMin = 15f, BandTagView = 20f, BandTagAll = 30f, BandTagPath = 40f, BandTagSupport = 50f;
        static readonly string[] s_BandKindName = { "tool path", "data tissue", "support piece", "organ move" };

        // the reference points: [0, s_BandPathCount) the tool paths, the rest the tissues, support pieces and moves
        static readonly List<Vector3> s_BandPtList = new List<Vector3>();
        static readonly List<int> s_BandSrcList = new List<int>();
        static Vector3[] s_BandPts; static int[] s_BandSrc; static int s_BandPathCount;
        static readonly List<string> s_BandSrcName = new List<string>();
        static readonly List<byte> s_BandSrcKind = new List<byte>();
        static readonly Dictionary<string, int> s_BandSrcIdx = new Dictionary<string, int>();
        // a grid of the nearest reference point (seed propagation), one for all points, one for the tool paths
        static int[] s_BandSeedAll, s_BandSeedPath;
        static Vector3 s_BandO; static float s_BandC; static int s_Bnx, s_Bny, s_Bnz; static Bounds s_BandBox; static bool s_BandGridOk;
        // the scope's view
        static bool s_BandViewOn, s_BandScopeOk, s_BandWarned; static Vector3 s_BandScope, s_BandAxis; static float s_BandCos;
        static List<ReachRoute> s_BandRoutes;

        sealed class BandCand
        {
            public string Name, Cls = "", Why = "", WhyPath = "";
            public int Verts, NView, NAll, NPath, InView, EView, EAll, Est;
            public bool[] NearView, NearPath;
            public Vector3 LoV, HiV, LoP, HiP;
            public float NearAll = float.MaxValue, NearPathD = float.MaxValue;
            public float Tag; public bool Taken;
        }
        static readonly Dictionary<MeshFilter, BandCand> s_BandMeasured = new Dictionary<MeshFilter, BandCand>();
        static readonly Dictionary<MeshFilter, BandCand> s_BandPick = new Dictionary<MeshFilter, BandCand>();
        static readonly Dictionary<string, BandCand> s_BandByName = new Dictionary<string, BandCand>();
        static readonly HashSet<MeshFilter> s_BandSupport = new HashSet<MeshFilter>();      // coarse support pieces: their crop cut by place
        static int s_BandUsed, s_BandBudgetLeft, s_BandStatic, s_BandTaken;
        static readonly StringBuilder s_BandStaticNames = new StringBuilder(), s_BandBudgetNames = new StringBuilder();
        readonly Dictionary<Organ, KeyValuePair<Vector3[], int[]>> _bandWhole = new Dictionary<Organ, KeyValuePair<Vector3[], int[]>>();

        // ---------------------------------------------------------------- the plan side

        /// <summary>The plan's tool routes (every working port the tool fits, to each target) and the camera port's pivot (world, at rest). Nothing when off.</summary>
        public static void BandSetPlan(List<ReachRoute> routes, Vector3 scopePivot, bool scopeOk)
        {
            if (!BandWanted)
            {
                if (s_BandM > 0f && !s_BandWarned)
                {
                    s_BandWarned = true;
                    Debug.LogWarning("[Surgeo] world workset band: -surgeo-world-workset-band " + (s_BandM * 1e3f).ToString("0") + " given but " + (!WorksetOn ? "-surgeo-world-workset 1 is not" : "-surgeo-world-auto-add is off") + ": nothing is banded.");
                }
                return;
            }
            s_BandRoutes = routes != null ? new List<ReachRoute>(routes) : new List<ReachRoute>();
            s_BandScopeOk = scopeOk; s_BandScope = scopePivot;
        }

        // ---------------------------------------------------------------- the reference points

        static int BandSource(byte kind, string name)
        {
            string key = kind + "|" + name;
            if (!s_BandSrcIdx.TryGetValue(key, out int i)) { i = s_BandSrcName.Count; s_BandSrcIdx[key] = i; s_BandSrcName.Add(name); s_BandSrcKind.Add(kind); }
            return i;
        }
        static void BandAdd(Vector3 p, int src) { s_BandPtList.Add(p); s_BandSrcList.Add(src); }
        static void BandAddSegment(Vector3 a, Vector3 b, float step, int src)
        {
            int n = Mathf.Max(1, Mathf.CeilToInt((b - a).magnitude / step));
            for (int i = 0; i <= n; i++) BandAdd(Vector3.Lerp(a, b, (float)i / n), src);
        }

        /// <summary>The auto-add (AutoResolve), before its candidates: the band's reference points and their grids. Nothing when off.</summary>
        static void BandBegin(List<MeshFilter> allC, OrganGive give, HashSet<MeshFilter> caseMoved, float R)
        {
            if (!BandWanted) return;
            var watch = Stopwatch.StartNew();
            WsAnnounce();
            s_BandPtList.Clear(); s_BandSrcList.Clear(); s_BandSrcName.Clear(); s_BandSrcKind.Clear(); s_BandSrcIdx.Clear();
            s_BandMeasured.Clear(); s_BandPick.Clear(); s_BandByName.Clear(); s_BandSupport.Clear(); s_BandStaticNames.Clear(); s_BandBudgetNames.Clear();
            s_BandUsed = 0; s_BandBudgetLeft = 0; s_BandStatic = 0; s_BandTaken = 0; s_BandGridOk = false; s_BandViewOn = false;
            const float step = 0.002f;
            // (a) the tool paths: the routes (every working port the tool fits), the auto-add's approach paths (5 mm apart: joined where they are), the work points
            int routes = 0, paths = 0;
            if (s_BandRoutes != null)
                foreach (ReachRoute r in s_BandRoutes)
                {
                    Vector3 d = r.To - r.From; float len = d.magnitude;
                    if (len <= ReachSkipM) continue;
                    BandAddSegment(r.From + d * (ReachSkipM / len), r.To, step, BandSource(0, r.What)); routes++;
                }
            foreach (AutoToolPath ap in s_AutoPaths)
            {
                if (ap == null || ap.Points.Count == 0) continue;
                int src = BandSource(0, ap.Tool + ", " + ap.Action); paths++;
                for (int i = 0; i < ap.Points.Count; i++)
                {
                    if (i + 1 < ap.Points.Count && (ap.Points[i + 1] - ap.Points[i]).magnitude <= 0.006f) BandAddSegment(ap.Points[i], ap.Points[i + 1], step, src);
                    else BandAdd(ap.Points[i], src);
                }
            }
            int work = 0;
            if (s_AutoCells != null) { int src = BandSource(0, "the plan's work points"); foreach (var kv in s_AutoCells) foreach (Vector3 q in kv.Value) { BandAdd(q, src); work++; } }
            s_BandPathCount = s_BandPtList.Count;
            // (b) the data tissues (their centre is the view's aim)
            int tissueN = 0; Vector3 centre = Vector3.zero;
            foreach (WorldTissue t in WorldTissue.All)
            {
                if (t == null) continue;
                MeshFilter mf = t.GetComponent<MeshFilter>();
                if (mf == null || mf.sharedMesh == null || !mf.sharedMesh.isReadable) continue;
                int src = BandSource(1, t.name);
                Matrix4x4 l2w = mf.transform.localToWorldMatrix;
                Vector3[] v = mf.sharedMesh.vertices; int[] tr = mf.sharedMesh.triangles;
                foreach (Vector3 lv in v) { Vector3 q = l2w.MultiplyPoint3x4(lv); BandAdd(q, src); centre += q; tissueN++; }
                for (int k = 0; k + 2 < tr.Length; k += 3) BandAdd(l2w.MultiplyPoint3x4((v[tr[k]] + v[tr[k + 1]] + v[tr[k + 2]]) / 3f), src);
            }
            // (c) the support pieces' crops (the workset's join test, then the part within R of the tool points the world takes)
            WsTissueCells();
            int supportN = 0, supportPieces = 0;
            foreach (MeshFilter f in allC)
            {
                if (f == null || f.sharedMesh == null || !f.sharedMesh.isReadable || (give != null && f == give.Lining) || ClassOf(f.name) > 0 || (caseMoved != null && caseMoved.Contains(f))) continue;
                MeshRenderer mr = f.GetComponent<MeshRenderer>();
                if (mr != null && s_WsTissueVerts > 0 && !s_WsBox.Intersects(mr.bounds)) continue;
                Vector3[] v = f.sharedMesh.vertices; Matrix4x4 l2w = f.transform.localToWorldMatrix;
                var w3 = new Vector3[v.Length];
                for (int i = 0; i < v.Length; i++) w3[i] = l2w.MultiplyPoint3x4(v[i]);
                if (WsSupportCount(w3, out _) < WsJoinMin) continue;
                int src = BandSource(2, f.name), got = 0;
                foreach (Vector3 q in w3) if (AutoNear(q, R)) { BandAdd(q, src); got++; }
                if (got > 0) { supportPieces++; supportN += got; }
            }
            // (d) a case move of a world organ: where its surface moves
            int moveN = 0; var moveNote = new StringBuilder();
            foreach (MeshBlend bl in FindObjectsByType<MeshBlend>(FindObjectsSortMode.None))
            {
                if (!FollowIsCaseMove(bl)) continue;
                foreach (MeshBlend.Entry e in bl.Entries)
                {
                    if (e.Filter == null || e.From == null || e.To == null || !e.From.isReadable || !e.To.isReadable) continue;
                    if (ClassOf(e.Filter.name) <= 0 && e.Filter.GetComponent<WorldTissue>() == null) continue;      // a static organ's move: it moves as scenery
                    Vector3[] a = e.From.vertices, b = e.To.vertices;
                    if (a.Length != b.Length) continue;
                    Matrix4x4 l2w = e.Filter.transform.localToWorldMatrix;
                    int src = BandSource(3, "'" + bl.Label + "' of '" + e.Filter.name + "'"), got = 0;
                    for (int i = 0; i < a.Length; i++)
                    {
                        Vector3 off = l2w.MultiplyVector(b[i] - a[i]);
                        if (off.magnitude < BandMoveM) continue;
                        Vector3 p0 = l2w.MultiplyPoint3x4(a[i]);
                        for (int k = 0; k <= 3; k++) BandAdd(p0 + off * (k / 3f), src);
                        got++;
                    }
                    if (got > 0) { moveN += got; moveNote.Append(" '").Append(bl.Label).Append("' of '").Append(e.Filter.name).Append("' ").Append(got).Append(" vertices;"); }
                }
            }
            s_BandPts = s_BandPtList.ToArray(); s_BandSrc = s_BandSrcList.ToArray();
            if (s_BandPts.Length == 0) { Debug.LogWarning("[Surgeo] world workset band: no reference points (no tool paths, data tissues or moves): nothing is banded."); return; }
            // the scope's view of the work
            if (s_BandScopeOk && tissueN > 0 && BandViewK > 1.0001f)
            {
                Vector3 ax = centre / tissueN - s_BandScope;
                if (ax.sqrMagnitude > 1e-6f) { s_BandAxis = ax.normalized; s_BandCos = Mathf.Cos(BandViewDeg * Mathf.Deg2Rad); s_BandViewOn = true; }
            }
            // the grids
            float rmax = s_BandM * (s_BandViewOn ? BandViewK : 1f);
            Bounds box = new Bounds(s_BandPts[0], Vector3.zero);
            foreach (Vector3 p in s_BandPts) box.Encapsulate(p);
            box.Expand(2f * (rmax + 0.005f));
            float c = Mathf.Max(0.002f, s_BandM / 10f);
            long cells;
            while (true)
            {
                s_Bnx = Mathf.CeilToInt(box.size.x / c) + 1; s_Bny = Mathf.CeilToInt(box.size.y / c) + 1; s_Bnz = Mathf.CeilToInt(box.size.z / c) + 1;
                cells = (long)s_Bnx * s_Bny * s_Bnz;
                if (cells <= 12_000_000L) break;
                c *= 1.25f;
            }
            s_BandO = box.min; s_BandC = c; s_BandBox = box;
            s_BandSeedAll = BandSeeds(0, s_BandPts.Length, rmax);
            s_BandSeedPath = BandSeeds(0, s_BandPathCount, rmax);
            s_BandGridOk = true;
            Debug.Log("[Surgeo] world workset band on (-surgeo-world-workset-band " + (s_BandM * 1e3f).ToString("0") + "): static tubes and bodies within " + (s_BandM * 1e3f).ToString("0") + " mm" +
                      (s_BandViewOn ? " (" + (rmax * 1e3f).ToString("0") + " mm inside the scope's view: a " + BandViewDeg.ToString("0") + " degree cone from the camera port to the data tissues' centre)" : " (no view extension: " + (s_BandScopeOk ? "-surgeo-world-workset-band-view 1" : "no camera port known") + ")") +
                      " of the reference points are taken cropped to that part, sheets on a tool path as thin patches; budget " + BandBudget + " particles. Reference points: tool paths " + s_BandPathCount + " (" + routes + " port-to-target routes, " + paths + " approach paths, " + work + " work points); data tissues " + tissueN +
                      " vertices; support pieces " + supportN + " vertices of " + supportPieces + "; organ moves " + moveN + " vertices" + (moveNote.Length > 0 ? " (" + moveNote.ToString().Trim() + ")" : "") + "; grid " + s_Bnx + " x " + s_Bny + " x " + s_Bnz + " at " + (c * 1e3f).ToString("0.0") + " mm, " + watch.ElapsedMilliseconds + " ms." +
                      (Arg("-surgeo-world-add-hold-edge", 0f) > 0.5f ? "" : " WARNING: -surgeo-world-add-hold-edge 1 is off: the crop faces are not held, the pieces can part from their static remainders.") +
                      (FollowMovesOn ? "" : " WARNING: -surgeo-world-follow-moves 1 is off: a cropped piece is not moved by the tilt's slides (its copy has other vertices than the blend's mesh), its static remainder is."));
        }

        static readonly int[] s_BandBack = BandOffsets(true), s_BandFwd = BandOffsets(false);
        static int[] BandOffsets(bool back)
        {
            var l = new List<int>();
            for (int dz = -1; dz <= 1; dz++) for (int dy = -1; dy <= 1; dy++) for (int dx = -1; dx <= 1; dx++)
            {
                bool before = dz < 0 || (dz == 0 && (dy < 0 || (dy == 0 && dx < 0)));
                if (before) { if (back) { l.Add(dx); l.Add(dy); l.Add(dz); } else { l.Add(-dx); l.Add(-dy); l.Add(-dz); } }
            }
            return l.ToArray();
        }

        /// <summary>Per grid cell, the reference point (of [from, to)) nearest its centre, within rmax and two cells: a forward and a backward sweep.</summary>
        static int[] BandSeeds(int from, int to, float rmax)
        {
            int nx = s_Bnx, ny = s_Bny, nz = s_Bnz, nxy = nx * ny; float c = s_BandC;
            var seed = new int[nxy * nz]; var sd = new float[seed.Length];
            for (int q = 0; q < seed.Length; q++) { seed[q] = -1; sd[q] = float.MaxValue; }
            for (int p = from; p < to; p++)
            {
                Vector3 g = (s_BandPts[p] - s_BandO) / c;
                int i = Mathf.FloorToInt(g.x), j = Mathf.FloorToInt(g.y), k = Mathf.FloorToInt(g.z);
                if (i < 0 || j < 0 || k < 0 || i >= nx || j >= ny || k >= nz) continue;
                int idx = i + nx * j + nxy * k;
                float d = (s_BandPts[p] - (s_BandO + new Vector3(i + 0.5f, j + 0.5f, k + 0.5f) * c)).sqrMagnitude;
                if (d < sd[idx]) { sd[idx] = d; seed[idx] = p; }
            }
            float lim = (rmax + 2f * c) * (rmax + 2f * c);
            for (int pass = 0; pass < 2; pass++)
            {
                int[] off = pass == 0 ? s_BandBack : s_BandFwd;
                for (int kk = 0; kk < nz; kk++) for (int jj = 0; jj < ny; jj++) for (int ii = 0; ii < nx; ii++)
                {
                    int i = pass == 0 ? ii : nx - 1 - ii, j = pass == 0 ? jj : ny - 1 - jj, k = pass == 0 ? kk : nz - 1 - kk;
                    int idx = i + nx * j + nxy * k;
                    int best = seed[idx]; float bd = sd[idx];
                    Vector3 ctr = s_BandO + new Vector3(i + 0.5f, j + 0.5f, k + 0.5f) * c;
                    for (int o = 0; o < off.Length; o += 3)
                    {
                        int a = i + off[o], b = j + off[o + 1], e = k + off[o + 2];
                        if (a < 0 || b < 0 || e < 0 || a >= nx || b >= ny || e >= nz) continue;
                        int s = seed[a + nx * b + nxy * e];
                        if (s < 0 || s == best) continue;
                        float d = (s_BandPts[s] - ctr).sqrMagnitude;
                        if (d < bd) { bd = d; best = s; }
                    }
                    if (best >= 0 && bd <= lim) { seed[idx] = best; sd[idx] = bd; }
                }
            }
            return seed;
        }

        /// <summary>The distance (m) to the nearest reference point (all, or the tool paths only) and its index; MaxValue when none is near.</summary>
        static float BandDistRaw(Vector3 p, bool pathOnly, out int pt)
        {
            pt = -1;
            if (!s_BandGridOk) return float.MaxValue;
            int[] seed = pathOnly ? s_BandSeedPath : s_BandSeedAll;
            int nx = s_Bnx, ny = s_Bny, nz = s_Bnz, nxy = nx * ny;
            Vector3 g = (p - s_BandO) / s_BandC;
            int i = Mathf.FloorToInt(g.x), j = Mathf.FloorToInt(g.y), k = Mathf.FloorToInt(g.z);
            if (i < -1 || j < -1 || k < -1 || i > nx || j > ny || k > nz) return float.MaxValue;
            // the own cell's seed first: it is within 1.8 cells of the nearest point's distance (the seed is nearest the cell's centre), so deep
            // inside the band (under MM / 2) or past its reach the answer is the same for every test; only the shell between looks at 27 cells
            if (i >= 0 && j >= 0 && k >= 0 && i < nx && j < ny && k < nz)
            {
                int s0 = seed[i + nx * j + nxy * k];
                if (s0 < 0) return float.MaxValue;
                float d0 = (s_BandPts[s0] - p).magnitude;
                if (d0 < 0.5f * s_BandM || d0 - 1.8f * s_BandC > s_BandM * BandViewK) { pt = s0; return d0; }
            }
            float bd = float.MaxValue;
            for (int dz = -1; dz <= 1; dz++) for (int dy = -1; dy <= 1; dy++) for (int dx = -1; dx <= 1; dx++)
            {
                int a = i + dx, b = j + dy, e = k + dz;
                if (a < 0 || b < 0 || e < 0 || a >= nx || b >= ny || e >= nz) continue;
                int s = seed[a + nx * b + nxy * e];
                if (s < 0) continue;
                float d = (s_BandPts[s] - p).sqrMagnitude;
                if (d < bd) { bd = d; pt = s; }
            }
            return pt >= 0 ? Mathf.Sqrt(bd) : float.MaxValue;
        }

        static bool BandInView(Vector3 p)
        {
            if (!s_BandViewOn) return false;
            Vector3 d = p - s_BandScope; float l = d.magnitude;
            return l > 1e-6f && Vector3.Dot(d, s_BandAxis) >= s_BandCos * l;
        }

        /// <summary>The distance as the crop of this tag reads it: inside the scope's view (tag 20) divided by the view's factor.</summary>
        static float BandDistEff(Vector3 p, float tag, out int pt)
        {
            float d = BandDistRaw(p, tag >= BandTagPath, out pt);
            if (d < float.MaxValue && tag < BandTagAll && BandInView(p)) d /= BandViewK;
            return d;
        }

        static float BandTagOf(float r) => r >= BandTagSupport ? BandTagSupport : r >= BandTagPath ? BandTagPath : r >= BandTagAll ? BandTagAll : BandTagView;

        /// <summary>AutoDist for a band crop (radius r = MM + tag): the distance plus the tag, r + 1 when no reference point is near.</summary>
        static float BandAutoDist(Vector3 p, float r)
        {
            float tag = BandTagOf(r);
            if (tag >= BandTagSupport) return AutoDist(p, r - tag) + tag;      // a support piece: round the tool points, as before
            float d = BandDistEff(p, tag, out _);
            return d == float.MaxValue ? r + 1f : d + tag;
        }

        static bool BandBoundsNear(Bounds b) => BandWanted && s_BandGridOk && s_BandBox.Intersects(b);

        // ---------------------------------------------------------------- the candidates

        static string BandWhy(Dictionary<int, int> tally, int total)
        {
            if (total <= 0 || tally.Count == 0) return "none";
            var l = new List<KeyValuePair<int, int>>(tally);
            l.Sort((a, b) => b.Value.CompareTo(a.Value));
            var sb = new StringBuilder();
            for (int q = 0; q < l.Count && q < 3; q++)
                sb.Append(q > 0 ? ", " : "").Append(s_BandKindName[s_BandSrcKind[l[q].Key]]).Append(" '").Append(s_BandSrcName[l[q].Key]).Append("' ").Append((100f * l[q].Value / total).ToString("0")).Append(" %");
            if (l.Count > 3) sb.Append(", ").Append(l.Count - 3).Append(" more");
            return sb.ToString();
        }

        static BandCand BandMeasure(MeshFilter f, Vector3[] w3)
        {
            if (s_BandMeasured.TryGetValue(f, out BandCand bc)) return bc;
            bc = new BandCand { Name = f.name, Verts = w3.Length, NearView = new bool[w3.Length], NearPath = new bool[w3.Length] };
            bc.LoV = bc.LoP = Vector3.positiveInfinity; bc.HiV = bc.HiP = Vector3.negativeInfinity;
            var tv = new Dictionary<int, int>(); var tp = new Dictionary<int, int>();
            float m = s_BandM;
            for (int i = 0; i < w3.Length; i++)
            {
                Vector3 q = w3[i];
                float raw = BandDistRaw(q, false, out int pa);
                if (raw == float.MaxValue) continue;
                bc.NearAll = Mathf.Min(bc.NearAll, raw);
                if (raw <= m) bc.NAll++;
                bool view = BandInView(q);
                if ((view ? raw / BandViewK : raw) <= m)
                {
                    bc.NView++; bc.NearView[i] = true; if (view) bc.InView++;
                    bc.LoV = Vector3.Min(bc.LoV, q); bc.HiV = Vector3.Max(bc.HiV, q);
                    int s = s_BandSrc[pa]; tv.TryGetValue(s, out int cv); tv[s] = cv + 1;
                }
                float rp = BandDistRaw(q, true, out int pp);
                if (rp == float.MaxValue) continue;
                bc.NearPathD = Mathf.Min(bc.NearPathD, rp);
                if (rp <= m)
                {
                    bc.NPath++; bc.NearPath[i] = true;
                    bc.LoP = Vector3.Min(bc.LoP, q); bc.HiP = Vector3.Max(bc.HiP, q);
                    int s = s_BandSrc[pp]; tp.TryGetValue(s, out int cp); tp[s] = cp + 1;
                }
            }
            bc.Why = BandWhy(tv, bc.NView); bc.WhyPath = BandWhy(tp, bc.NPath);
            s_BandMeasured[f] = bc;
            return bc;
        }

        /// <summary>The auto-add's candidate loop: an organ no tool point reaches is still a candidate when the band reaches it. False when off.</summary>
        static bool BandReaches(MeshFilter f, Vector3[] w3) => BandWanted && s_BandGridOk && f != null && BandMeasure(f, w3).NView >= BandMin;

        /// <summary>A band candidate of this resolve (its crop and lining test are the band's).</summary>
        static bool BandIs(MeshFilter f) => BandWanted && f != null && s_BandPick.ContainsKey(f);

        /// <summary>The lining test's start for a band candidate: its nearest reference point (the tool paths only for a sheet).</summary>
        static bool BandNearestRef(MeshFilter f, Vector3 p, out Vector3 tp)
        {
            tp = p;
            if (!s_BandPick.TryGetValue(f, out BandCand bc)) return false;
            float d = BandDistRaw(p, bc.Tag >= BandTagPath, out int pt);
            if (pt < 0 || d > s_BandM * (s_BandViewOn ? BandViewK : 1f)) return false;
            tp = s_BandPts[pt];
            return true;
        }

        static void BandLeaveStatic(MeshFilter f, string cls, string why)
        {
            s_BandStatic++; s_WsLeft++; if (cls == "sheet") s_WsSheets++;
            if (s_WsLeftNames.Length < 1200) s_WsLeftNames.Append(' ').Append(f.name).Append(" (").Append(cls).Append(");");
            if (s_BandStaticNames.Length < 1200) s_BandStaticNames.Append(' ').Append(f.name).Append(';');
            Debug.Log("[Surgeo] world workset band: '" + f.name + "' (" + cls + "): " + why + ": left static (scenery, solid to the tools).");
        }

        /// <summary>
        /// The workset's candidate test with the band (DissectWorld.AutoAdd.cs, after the shape class): true leaves the organ static. Off (or no
        /// reference grid): exactly the workset's own test. On: a sheet only as a slab patch on a tool path; a support piece by the workset's rule;
        /// else a coarse tube or body with enough vertices in the band, its crop the band's (near3, n, nearest, the box and the estimate are set to it).
        /// </summary>
        static bool WorksetSkip(MeshFilter f, string cls, Vector3[] w3, bool thin, double vol, float sp, bool[] near3, ref int n, ref float nearest, ref Vector3 lo, ref Vector3 hi, ref int e)
        {
            if (!BandWanted || !s_BandGridOk || f == null) return WorksetSkip(f, cls, w3);
            WsAnnounce();
            BandCand bc = BandMeasure(f, w3);
            string mm = (s_BandM * 1e3f).ToString("0");
            if (cls == "sheet")
            {
                if (bc.NPath < BandMin) { BandLeaveStatic(f, cls, "a sheet with " + bc.NPath + " vertices within " + mm + " mm of a tool path (under " + BandMin + ")"); return true; }
                if (!(s_SheetSlabM > 0f && thin)) { BandLeaveStatic(f, cls, "a sheet on a tool path (" + bc.NPath + " vertices, " + bc.WhyPath + "), but a band sheet is a thin slab patch: " + (s_SheetSlabM > 0f ? "it is not thin" : "-surgeo-world-sheet-mm is off")); return true; }
                bc.Cls = cls; bc.Tag = BandTagPath;
                for (int i = 0; i < near3.Length && i < bc.NearPath.Length; i++) near3[i] = bc.NearPath[i];
                n = bc.NPath; nearest = bc.NearPathD; lo = bc.LoP; hi = bc.HiP;
                s_BandPick[f] = bc; s_BandByName[f.name] = bc;
                Debug.Log("[Surgeo] world workset band: '" + f.name + "' (sheet): " + bc.NPath + " of " + bc.Verts + " vertices within " + mm + " mm of a tool path (" + bc.WhyPath + "): a candidate, a thin slab patch cropped to the tool paths.");
                return false;
            }
            if (n > 0)
            {
                WsTissueCells();
                if (s_WsTissueVerts > 0 && WsSupportCount(w3, out _) >= WsJoinMin)
                {
                    if (!thin) s_BandSupport.Add(f);      // coarse: its crop is cut by place (BandRadius)
                    return WorksetSkip(f, cls, w3);      // a support piece: the workset's rule, as without the band
                }
            }
            if (thin) { BandLeaveStatic(f, cls, "thin (it would take the fine lattice; band pieces are coarse), " + bc.NView + " vertices in the band"); return true; }
            if (bc.NView < BandMin) { BandLeaveStatic(f, cls, bc.NView + " vertices within " + mm + " mm of the band's points (under " + BandMin + "; nearest " + (bc.NearAll < float.MaxValue ? (bc.NearAll * 1e3f).ToString("0.0") + " mm" : "none near") + ")"); return true; }
            bc.Cls = cls; bc.Tag = BandTagView;
            double cell = (double)sp * sp * sp, whole = Math.Abs(vol) / Math.Max(1e-15, cell);
            bc.EView = (int)Math.Min(2e9, whole * bc.NView / Math.Max(1, w3.Length));
            bc.EAll = (int)Math.Min(2e9, whole * bc.NAll / Math.Max(1, w3.Length));
            for (int i = 0; i < near3.Length && i < bc.NearView.Length; i++) near3[i] = bc.NearView[i];
            n = bc.NView; nearest = bc.NearPathD < float.MaxValue ? bc.NearPathD : 1f; lo = bc.LoV; hi = bc.HiV; e = bc.EView;      // nearest a tool path first
            s_BandPick[f] = bc; s_BandByName[f.name] = bc;
            Debug.Log("[Surgeo] world workset band: '" + f.name + "' (" + cls + "): " + bc.NView + " of " + bc.Verts + " vertices in the band (" + bc.InView + " of them in the scope's view; " + bc.NAll + " within " + mm + " mm), " +
                      (bc.NearPathD < float.MaxValue ? "nearest tool path " + (bc.NearPathD * 1e3f).ToString("0.0") + " mm" : "no tool path near") + "; why: " + bc.Why + "; about " + bc.EView + " particles (" + bc.EAll + " without the view's reach): a candidate.");
            return false;
        }

        /// <summary>The auto-add's taking loop: true leaves a band candidate out for the band's budget (it stays static). With the view's reach if it fits,
        /// else without it, else out. e is set to the variant's estimate. False for any other organ, and always when off.</summary>
        static bool BandBudgetRefuses(MeshFilter f, ref int e, StringBuilder leftOut)
        {
            if (!BandWanted || f == null || !s_BandPick.TryGetValue(f, out BandCand bc)) return false;
            int budget = BandBudget;
            if (bc.Tag >= BandTagPath) { if (s_BandUsed + e <= budget) { bc.Est = e; return false; } }
            else if (s_BandUsed + bc.EView <= budget) { bc.Tag = BandTagView; e = bc.EView; bc.Est = e; return false; }
            else if (s_BandUsed + bc.EAll <= budget)
            {
                bc.Tag = BandTagAll; e = bc.EAll; bc.Est = e;
                Debug.Log("[Surgeo] world workset band: '" + f.name + "': with the view's reach (about " + bc.EView + " particles) it would pass the band budget (" + s_BandUsed + " used of " + budget + "): cropped without it (about " + bc.EAll + ").");
                return false;
            }
            s_BandBudgetLeft++;
            if (s_BandBudgetNames.Length < 800) s_BandBudgetNames.Append(' ').Append(f.name).Append(" (~").Append(bc.Tag >= BandTagPath ? e : bc.EAll).Append(");");
            if (leftOut != null && leftOut.Length < 600) leftOut.Append(' ').Append(f.name).Append(" (band budget);");
            Debug.LogWarning("[Surgeo] world workset band: '" + f.name + "' (" + bc.Cls + ", about " + (bc.Tag >= BandTagPath ? e : bc.EAll) + " particles) would pass the band budget (" + s_BandUsed + " used of " + budget + ", -surgeo-world-workset-band-budget): left static.");
            return true;
        }

        /// <summary>The crop radius the auto-add stores for an organ it takes (a band crop: MM + its tag; else r), with the band's line for it.</summary>
        static float BandRadius(MeshFilter f, float r, int e)
        {
            if (BandWanted && f != null && s_BandSupport.Contains(f))
            {
                Debug.Log("[Surgeo] world workset band: '" + f.name + "' (a coarse support piece) taken, cropped round the tool points as the workset does (" + (r * 1e3f).ToString("0") + " mm), its crop cut by place (whole-mesh cells and label, the remainder cut the same way).");
                return r + BandTagSupport;
            }
            if (!BandWanted || f == null || !s_BandPick.TryGetValue(f, out BandCand bc)) return r;
            bc.Taken = true; bc.Est = e; s_BandUsed += e; s_BandTaken++;
            string mm = (s_BandM * 1e3f).ToString("0");
            string how = bc.Tag >= BandTagPath ? "within " + mm + " mm of the tool paths (a slab patch)" : bc.Tag >= BandTagAll ? "within " + mm + " mm of the band's points (without the view's reach)" :
                         "within " + mm + " mm of the band's points" + (s_BandViewOn ? ", " + (s_BandM * BandViewK * 1e3f).ToString("0") + " mm inside the scope's view" : "");
            Debug.Log("[Surgeo] world workset band: '" + f.name + "' (" + bc.Cls + ") taken, cropped " + how + "; about " + e + " particles; band budget " + s_BandUsed + " used of " + BandBudget + ".");
            return s_BandM + bc.Tag;
        }

        // ---------------------------------------------------------------- the static side and the build

        /// <summary>The crop radius (negative, as AddClipped gives it) of a band crop cut by place (a tube or body, not a sheet's slab patch); 0 otherwise and when off.</summary>
        public static float BandStaticClip(string name)
        {
            if (!BandWanted || !AddClipped(name, out float r) || -r <= BandTagMin || BandTagOf(-r) >= BandTagPath) return 0f;
            return r;
        }

        /// <summary>An organ the band crops (any kind). False when off.</summary>
        public static bool BandEntry(string name) => BandWanted && AddClipped(name, out float r) && -r > BandTagMin;

        /// <summary>StaticSplatRenderer.LevelSet.cs: what the static remainder of a band crop left to the world piece and kept.</summary>
        public static void BandStaticLog(string name, int skipped, int kept, int filled)
        {
            Debug.Log("[Surgeo] world workset band: static remainder of '" + name + "': " + skipped + " surface voxels inside the crop left to the world piece (cut by place, as the piece is), " + kept + " splats kept (" + filled + " interior fill, none inside the crop).");
        }

        bool BandWholeMesh(Organ o, out Vector3[] wv, out int[] wt)
        {
            wv = null; wt = null;
            if (_bandWhole.TryGetValue(o, out var got)) { wv = got.Key; wt = got.Value; return true; }
            Mesh m = o.Filter != null ? o.Filter.sharedMesh : null;
            if (m == null || !m.isReadable) { Debug.LogWarning("[Surgeo] world workset band: '" + o.Name + "': its whole mesh is not readable now: the open crop is voxelized (the face may be ragged)."); return false; }
            Vector3[] v = m.vertices; Matrix4x4 l2w = o.Filter.transform.localToWorldMatrix;
            wv = new Vector3[v.Length];
            for (int i = 0; i < v.Length; i++) wv[i] = l2w.MultiplyPoint3x4(v[i]);
            var tl = new List<int>();
            for (int sm = 0; sm < m.subMeshCount; sm++) if (m.GetTopology(sm) == MeshTopology.Triangles) tl.AddRange(m.GetTriangles(sm));
            wt = tl.ToArray();
            if (wt.Length < 3) return false;
            _bandWhole[o] = new KeyValuePair<Vector3[], int[]>(wv, wt);
            return true;
        }

        /// <summary>The coarse lattice's cells of a band crop: its WHOLE mesh voxelized (closed: parity holds), then the cells outside the crop dropped by place.
        /// False (the old voxelize of the cropped patch) for any other organ, and always when off.</summary>
        bool BandVoxelize(Organ o, byte[] votes)
        {
            if (!BandWanted || o == null || o.Group != 2 || o.Fine || o.Lining || o.Filter == null) return false;
            float r = BandStaticClip(o.Name);
            if (r == 0f || !BandWholeMesh(o, out Vector3[] wv, out int[] wt)) return false;
            Voxelize(wv, wt, votes);
            int inside = 0, cut = 0, nxy = _nx * _ny;
            for (int c = 0; c < votes.Length; c++)
            {
                if (votes[c] < 2) continue;
                int k = c / nxy, j = (c - k * nxy) / _nx, i = c - k * nxy - j * _nx;
                if (AddInside(_origin + new Vector3(i, j, k) * _lh, r)) inside++; else { votes[c] = 0; cut++; }
            }
            Debug.Log("[Surgeo] world workset band: '" + o.Name + "': its particles' cells from the whole closed mesh (" + wt.Length / 3 + " triangles, not the " + (o.Tris != null ? o.Tris.Length / 3 : 0) + " of the open crop), cut by the crop by place: " + inside + " cells inside, " + cut + " outside left to the static remainder.");
            return true;
        }

        /// <summary>LevelSetBake's votes for a band crop: its whole closed mesh (in the bake's sample units). False for any other organ, and always when off.</summary>
        bool BandLsVotes(Organ o, Vector3 O, float s, int nx, int ny, int nz, byte[] votes)
        {
            if (!BandWanted || o == null || o.Group != 2 || o.Lining) return false;
            if (BandStaticClip(o.Name) == 0f || !BandWholeMesh(o, out Vector3[] wv, out int[] wt)) return false;
            var vc = new Vector3[wv.Length];
            for (int i = 0; i < wv.Length; i++) vc[i] = (wv[i] - O) / s;
            BandParityVotes(vc, wt, nx, ny, nz, votes);
            return true;
        }

        /// <summary>The ray-parity votes along the three axes (LevelSetBake's own, for a given mesh): a sample inside on the lines between pairs of crossings.</summary>
        static void BandParityVotes(Vector3[] vc, int[] tris, int nx, int ny, int nz, byte[] votes)
        {
            int nxy = nx * ny;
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
                        float pb = ib + 0.00037f, pc = ic + 0.00061f;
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
        }

        /// <summary>LevelSetBake: a band crop's label cut by the crop by place (the samples outside it are not this organ). Nothing for any other organ.</summary>
        void BandLsMask(Organ o, byte[] occ, Vector3 O, float s, int nx, int ny, int nz)
        {
            float r = BandStaticClip(o.Name);
            if (r == 0f) return;
            int nxy = nx * ny; long kept = 0, cut = 0;
            for (int k = 0; k < nz; k++) for (int j = 0; j < ny; j++) for (int i = 0; i < nx; i++)
            {
                int c = i + nx * j + nxy * k;
                if (occ[c] == 0) continue;
                if (AddInside(O + new Vector3(i, j, k) * s, r)) kept++; else { occ[c] = 0; cut++; }
            }
            Debug.Log("[Surgeo] world workset band: level set of '" + o.Name + "': label from the whole closed mesh, cut by the crop by place: " + kept + " samples kept, " + cut + " outside left to the static remainder.");
        }

        /// <summary>The build's end (WorksetBuildEnd): one line per banded organ and the totals. Nothing when off.</summary>
        void BandBuildEnd()
        {
            if (!BandWanted) return;
            _bandWhole.Clear();
            if (!s_BandGridOk) { Debug.LogWarning("[Surgeo] world workset band: no reference grid: nothing was banded."); return; }
            int no = _organs.Count;
            var tag = new float[no]; var rad = new float[no]; var layer = new int[no]; var held = new int[no]; var area = new double[no];
            bool any = false;
            for (int oi = 0; oi < no; oi++)
            {
                Organ o = _organs[oi];
                if (o.Group != 2 || o.Lining || o.IsTissue || !AddClipped(o.Name, out float r) || -r <= BandTagMin) continue;
                tag[oi] = BandTagOf(-r); rad[oi] = -r - tag[oi]; any = true;
            }
            int organs = 0, parts = 0, supports = 0, supportParts = 0; long splats = 0;
            if (any && _info != null && _rest != null)
            {
                for (int a = 0; a < _nodes && a < _info.Length; a++)
                {
                    int oi = (_info[a] >> 16) & 0xFFF;
                    if (oi >= no || tag[oi] <= 0f) continue;
                    float sp = (_info[a] & FineBit) != 0 && _fineDiv > 0 ? _h / _fineDiv : _h;
                    float raw, k = 1f;
                    if (tag[oi] >= BandTagSupport) { raw = AutoDist(_rest[a], rad[oi]); if (raw > rad[oi]) continue; }
                    else
                    {
                        raw = BandDistRaw(_rest[a], tag[oi] >= BandTagPath, out _);
                        if (raw == float.MaxValue) continue;
                        if (tag[oi] < BandTagAll && BandInView(_rest[a])) k = BandViewK;
                    }
                    float depth = rad[oi] * k - raw;      // inside the crop face, m
                    if (depth < 0f || depth >= sp * k) continue;
                    layer[oi]++; area[oi] += (double)sp * sp / k;
                    if ((_info[a] & PinBit) != 0) held[oi]++;
                }
            }
            var names = new StringBuilder();
            for (int oi = 0; oi < no; oi++)
            {
                if (tag[oi] <= 0f) continue;
                Organ o = _organs[oi];
                long ls = _ls.TryGetValue(o, out LsOrgan lo) ? lo.Band : 0;
                string face = "crop face about " + (area[oi] * 1e4).ToString("0.0") + " cm2 (" + layer[oi] + " particles within a spacing of it, " + held[oi] + " held there" + (held[oi] == 0 && layer[oi] > 0 ? ": NOT HELD, -surgeo-world-add-hold-edge 1 is needed" : "") + ")";
                if (tag[oi] >= BandTagSupport)
                {
                    supports++; supportParts += o.Nodes;
                    Debug.Log("[Surgeo] world workset band: '" + o.Name + "' (a coarse support piece, cut by place): " + o.Nodes + " particles, " + o.SplatCount + " splats" + (ls > 0 ? " + " + ls + " level-set splats" : "") + "; crop within " + (rad[oi] * 1e3f).ToString("0") + " mm of the tool points; " + face + ".");
                    continue;
                }
                organs++; parts += o.Nodes; splats += o.SplatCount + ls;
                s_BandByName.TryGetValue(o.Name, out BandCand bc);
                string mm = (s_BandM * 1e3f).ToString("0");
                string crop = tag[oi] >= BandTagPath ? "within " + mm + " mm of the tool paths" : tag[oi] >= BandTagAll ? "within " + mm + " mm of the band's points" : "within " + mm + " mm of the band's points" + (s_BandViewOn ? " (" + (s_BandM * BandViewK * 1e3f).ToString("0") + " in the scope's view)" : "");
                Debug.Log("[Surgeo] world workset band: '" + o.Name + "' banded (" + (bc != null ? bc.Cls : "?") + "): " + o.Nodes + " particles (estimate " + (bc != null ? bc.Est : 0) + "), " + o.SplatCount + " splats" + (ls > 0 ? " + " + ls + " level-set splats" : "") +
                          "; crop " + crop + "; why: " + (bc == null ? "?" : tag[oi] >= BandTagPath ? bc.WhyPath : bc.Why) + "; " + face + ".");
                if (names.Length < 1200) names.Append(' ').Append(o.Name).Append(' ').Append(o.Nodes).Append(';');
            }
            int max = BandWorldMax;
            Debug.Log("[Surgeo] world workset band: totals: " + organs + " organs banded, " + parts + " particles, " + splats + " splats; " + supports + " coarse support pieces cut by place (" + supportParts + " particles, not counted in the band budget) (estimate " + s_BandUsed + " of the band budget " + BandBudget + "); the world " + _nodes + " particles (" +
                      (_nodes <= max ? "under" : "OVER") + " -surgeo-world-workset-band-world-max " + max + "); taken:" + (names.Length > 0 ? names.ToString() : " none") + " Left static by the band's tests: " + s_BandStatic +
                      (s_BandStaticNames.Length > 0 ? " (" + s_BandStaticNames.ToString().Trim() + ")" : "") + "; left static for the budget: " + s_BandBudgetLeft + (s_BandBudgetNames.Length > 0 ? " (" + s_BandBudgetNames.ToString().Trim() + ")" : "") + ".");
            if (_nodes > max) Debug.LogWarning("[Surgeo] world workset band: the world has " + _nodes + " particles, over " + max + ": lower -surgeo-world-workset-band or -surgeo-world-workset-band-budget.");
        }
    }
}
