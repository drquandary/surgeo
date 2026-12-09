using System.Collections.Generic;
using System.Text;
using UnityEngine;

namespace Surgeo.Runtime
{
    // -surgeo-world-follow-moves 1 (default off): a case's organ move (a MeshBlend other than the gas's and the table tilt's: a data case's
    // Moves, e.g. the cholecystectomy's liver_lift) reaches the world's SIMULATED organs too, as the static blend reaches the static meshes.
    //  * Build: the move may carry an organ of the main body (class 1: the liver the gall bladder is glued on), which the tilt's drive never
    //    took; and an organ whose world copy has other vertices than the blend's mesh (cropped round the tool paths) is matched to the
    //    blend's mesh by POSITION (each particle takes the offset of the blend's vertex nearest its rest place, in the world frame), where
    //    the old path matched by vertex number and left it unmoved ("has other vertices than its mesh; not moved by it").
    //  * Play: from the moment the move's weight first leaves 0, each particle it carries by at least -surgeo-world-follow-moves-pin-mm
    //    (default 1 mm) at full is held on the move: pinned, its place its rest place plus the move at the blend's weight (the solver's
    //    existing pinned rule, X = rest + drive, DissectWorld.compute Predict), so the anchors move smoothly with the blend over the effect's
    //    seconds and the lattice's shape matching carries the rest of the body (the glued gall bladder with the liver's bed). The paper's
    //    position constraint on the particles, moved with the blend; the rest shape is not changed. A particle already over 2 mm from its
    //    rest place then (a tool holds or pushed it) is left free (no jump); the shape matching takes it along.
    //    DEVIATION (marked): the held particles do not give to the organs round them (kinematic, as the legacy case's static liver mesh was);
    //    the organs round them collide with them and give. They stay SEEN by the tool checks, the planner's clearances and the self-checks
    //    (pinned particles are otherwise left out of those as anchors behind the lining).
    //  * A case move adds no "fall" (the tilt-as-gravity acceleration, -surgeo-dissect-world-tilt-gravity): it places, it does not push.
    //  * Logs: one line at the build per move (particles, organs, held, largest offset), one when it starts, and on request the achieved
    //    displacement (FollowMoveMeasure; LapSurgeonBase.FollowMoves.cs asks after each effect).
    // Off: none of this runs; the drive is built and stepped as before.
    public sealed partial class DissectWorld
    {
        public static readonly bool FollowMovesOn = SurgeoCommandLine.RawValue("-surgeo-world-follow-moves") == "1";
        static readonly float FollowPinM = Arg("-surgeo-world-follow-moves-pin-mm", 1f) * 1e-3f;
        const float FollowFreeM = 0.002f;      // a particle this far from its rest place when the move starts is left free (no jump to its place)

        sealed class FollowMove
        {
            public MeshBlend Blend; public int B;
            public int[] Idx;                 // the particles it carries (nonzero offset at full)
            public float MaxD;
            public int PinCandidates, Held, LeftFree, Organs;
            public bool Started;
            public string OrganNote = "";
        }
        readonly List<FollowMove> _followMoves = new List<FollowMove>();
        bool[] _followHeld;                   // held on a move (pinned, but seen by the checks)
        bool[] _followDefer512;               // a main-body particle a move carries: marked as driven (512) when its move starts
        bool[] _followCaseB;                  // per drive blend: a case move (no fall)
        Dictionary<MeshFilter, int> _followOrganOf;
        int _followPosMatched, _followMainBody;
        readonly StringBuilder _followBuildNote = new StringBuilder();

        /// <summary>Before the drive's build: what a build before left is cleared. Off: nothing.</summary>
        void FollowMovesBegin()
        {
            if (!FollowMovesOn) return;
            _followOrganOf = null; _followDefer512 = null; _followHeld = null; _followCaseB = null;
            _followPosMatched = 0; _followMainBody = 0; _followBuildNote.Clear(); _followMoves.Clear();
        }

        /// <summary>A case's organ move: a blend other than the gas's ("Insufflation") and the table tilt's ("Table tilt"), as AutoAdd tells them.</summary>
        static bool FollowIsCaseMove(MeshBlend bl) => bl != null && bl.Label != "Insufflation" && bl.Label != "Table tilt";

        /// <summary>Pinned but held on a move: seen by the tool checks and the self-checks (PositionsUpkeep).</summary>
        bool FollowSeen(int a) => _followHeld != null && a < _followHeld.Length && _followHeld[a];

        /// <summary>The drive blend b adds no fall (a case move, with the switch on).</summary>
        bool FollowNoFall(int b) => _followCaseB != null && b >= 0 && b < _followCaseB.Length && _followCaseB[b];

        /// <summary>
        /// The drive's build, one blend entry: handled here (true) when the switch is on and the entry is one the old path leaves out: a
        /// static organ of the main body (class 1) in a case move, or a world organ whose copy has other vertices than the blend's mesh.
        /// Everything else (false) goes the old way, unchanged.
        /// </summary>
        bool FollowEntry(MeshBlend bl, MeshBlend.Entry e, ref Vector3[] d, int n, float h, ref int driven)
        {
            if (!FollowMovesOn || bl == null || e.Filter == null || e.From == null || e.To == null || !e.From.isReadable || !e.To.isReadable) return false;
            if (_followOrganOf == null)
            {
                _followOrganOf = new Dictionary<MeshFilter, int>();
                for (int oi = _bodyCount; oi < _organs.Count; oi++)
                {
                    Organ og = _organs[oi];
                    if (og.Filter == null || og.Lining || og.IsTissue || og.Group != 2) continue;
                    _followOrganOf[og.Filter] = oi;
                }
            }
            if (!_followOrganOf.TryGetValue(e.Filter, out int o)) return false;
            Organ org = _organs[o];
            bool mainBody = org.Class <= 1;
            if (mainBody && !FollowIsCaseMove(bl)) return false;          // the gas and the tilt never take the main body
            Vector3[] from = e.From.vertices, to = e.To.vertices;
            if (from.Length != to.Length || from.Length == 0) return false;
            if (!mainBody && org.V != null && from.Length == org.V.Length) return false;     // the old path matches it by vertex number, as before

            // the blend's mesh in the world frame, in cells of two spacings
            Matrix4x4 l2w = e.Filter.transform.localToWorldMatrix;
            var fw = new Vector3[from.Length];
            for (int v = 0; v < from.Length; v++) fw[v] = l2w.MultiplyPoint3x4(from[v]);
            float cell = 2f * h;
            var grid = new Dictionary<long, List<int>>();
            for (int v = 0; v < fw.Length; v++)
            {
                Vector3 g = (fw[v] - _origin) / cell;
                long key = ((long)(Mathf.FloorToInt(g.x) + 1024) << 42) | ((long)(Mathf.FloorToInt(g.y) + 1024) << 21) | (long)(Mathf.FloorToInt(g.z) + 1024);
                if (!grid.TryGetValue(key, out List<int> l)) { l = new List<int>(4); grid[key] = l; }
                l.Add(v);
            }
            if (d == null) d = new Vector3[n];
            if (mainBody && _followDefer512 == null) _followDefer512 = new bool[n];
            int got = 0, far = 0; float farthest = 0f;
            for (int a = 0; a < n; a++)
            {
                if (((_info[a] >> 16) & 0xFFF) != o) continue;
                Vector3 g = (_rest[a] - _origin) / cell;
                int gi = Mathf.FloorToInt(g.x), gj = Mathf.FloorToInt(g.y), gk = Mathf.FloorToInt(g.z);
                int best = -1; float bd = float.MaxValue;
                for (int ring = 1; ring <= 6 && best < 0; ring++)
                    for (int kk = gk - ring; kk <= gk + ring; kk++) for (int jj = gj - ring; jj <= gj + ring; jj++) for (int ii = gi - ring; ii <= gi + ring; ii++)
                    {
                        long key = ((long)(ii + 1024) << 42) | ((long)(jj + 1024) << 21) | (long)(kk + 1024);
                        if (!grid.TryGetValue(key, out List<int> l)) continue;
                        foreach (int v in l) { float dd = (fw[v] - _rest[a]).sqrMagnitude; if (dd < bd) { bd = dd; best = v; } }
                    }
                if (best < 0) for (int v = 0; v < fw.Length; v++) { float dd = (fw[v] - _rest[a]).sqrMagnitude; if (dd < bd) { bd = dd; best = v; } }
                if (best < 0) continue;
                Vector3 off = l2w.MultiplyVector(to[best] - from[best]);
                if (off.sqrMagnitude <= 0f) continue;
                d[a] = off;
                got++;
                float dist = Mathf.Sqrt(bd);
                if (dist > 6f * h) far++;
                farthest = Mathf.Max(farthest, dist);
                if (mainBody) _followDefer512[a] = true;      // marked when its move starts (the pull of -surgeo-dissect-world-tilt-gravity 0 and the lining's rule)
                else if ((_info[a] & 512) == 0) { _info[a] |= 512; driven++; }
            }
            if (mainBody) _followMainBody++; else _followPosMatched++;
            _followBuildNote.Append(" '").Append(org.Name).Append("' in '").Append(bl.Label).Append("' ").Append(got).Append(" particles (")
                .Append(mainBody ? "the main body" : "by position: its copy has " + (org.V != null ? org.V.Length : 0) + " vertices, the blend's mesh " + from.Length)
                .Append("; nearest blend vertex up to ").Append((farthest * 1e3f).ToString("0.0")).Append(" mm, ").Append(far).Append(" past 6 spacings);");
            return true;
        }

        /// <summary>After the drive's build: the case moves' particles, their held candidates, one line each.</summary>
        void FollowMovesBuilt()
        {
            if (!FollowMovesOn) return;
            _followMoves.Clear();
            _followCaseB = new bool[_driveBlends.Length];
            if (_followHeld == null || _followHeld.Length != _nodes) _followHeld = new bool[_nodes];
            Debug.Log("[Surgeo] World follow-moves on (-surgeo-world-follow-moves 1): a case's organ move carries the world's particles of the organs in it (the main body's too, " +
                      "cropped copies by position); each particle it carries " + (FollowPinM * 1e3f).ToString("0.0") + " mm or more is held on the move from its start (pinned to its rest place plus the move); no fall for a case move.");
            if (_followBuildNote.Length > 0) Debug.Log("[Surgeo] World follow-moves: entries taken by the new rule:" + _followBuildNote + " (" + _followMainBody + " of the main body, " + _followPosMatched + " by position).");
            for (int b = 0; b < _driveBlends.Length; b++)
            {
                MeshBlend bl = _driveBlends[b];
                if (!FollowIsCaseMove(bl)) continue;
                _followCaseB[b] = true;
                Vector3[] d = _driveD[b];
                var idx = new List<int>(); var perOrgan = new Dictionary<int, int>();
                float max = 0f; int pins = 0;
                for (int a = 0; a < d.Length && a < _nodes; a++)
                {
                    float m = d[a].magnitude;
                    if (m <= 0f) continue;
                    idx.Add(a);
                    max = Mathf.Max(max, m);
                    if (m >= FollowPinM) pins++;
                    int oi = (_info[a] >> 16) & 0xFFF;
                    perOrgan.TryGetValue(oi, out int c); perOrgan[oi] = c + 1;
                }
                var sb = new StringBuilder();
                foreach (var kv in perOrgan) sb.Append(' ').Append(kv.Key < _organs.Count ? _organs[kv.Key].Name : "?").Append(' ').Append(kv.Value).Append(';');
                var fm = new FollowMove { Blend = bl, B = b, Idx = idx.ToArray(), MaxD = max, PinCandidates = pins, Organs = perOrgan.Count, OrganNote = sb.ToString() };
                _followMoves.Add(fm);
                Debug.Log("[Surgeo] World follow-moves: move '" + bl.Label + "': " + idx.Count + " particles of " + perOrgan.Count + " world organs (" + sb.ToString().Trim() + ") up to " +
                          (max * 1e3f).ToString("0.0") + " mm at full; " + pins + " to be held on the move; static parts in its blend " + bl.Entries.Count + ".");
            }
            foreach (MeshBlend bl in FindObjectsByType<MeshBlend>(FindObjectsSortMode.None))
                if (FollowIsCaseMove(bl) && System.Array.IndexOf(_driveBlends, bl) < 0)
                    Debug.LogWarning("[Surgeo] World follow-moves: move '" + bl.Label + "' (" + bl.Entries.Count + " static parts) carries NO world particles: none of its parts is a world organ; only its static meshes move.");
            if (DriveGpu && _driveD.Length > 4)
                Debug.LogWarning("[Surgeo] World follow-moves: " + _driveD.Length + " drive blends: over the GPU's 4, the drive is summed on the CPU.");
        }

        /// <summary>Each step before the drive is summed: a case move whose weight has left 0 starts (its particles held on it).</summary>
        void FollowMovesTick()
        {
            if (!FollowMovesOn || _followMoves.Count == 0) return;
            foreach (FollowMove fm in _followMoves)
            {
                if (fm.Started || fm.Blend == null || fm.Blend.Weight <= 1e-5f) continue;
                fm.Started = true;
                Vector3[] x = _posVersion > 0 ? _posX[_posVersion & 1] : null;
                Vector3[] d = _driveD[fm.B];
                var changed = new List<int>();
                foreach (int a in fm.Idx)
                {
                    int f = _info[a];
                    if ((f & (Loose | BagBit)) != 0) continue;
                    bool ch = false;
                    if (_followDefer512 != null && _followDefer512[a] && (f & 512) == 0) { _info[a] |= 512; ch = true; }
                    if (d[a].magnitude >= FollowPinM && (f & PinBit) == 0)
                    {
                        if (x != null && a < x.Length && (x[a] - _rest[a]).magnitude > FollowFreeM) fm.LeftFree++;
                        else { _info[a] |= PinBit; _followHeld[a] = true; fm.Held++; ch = true; }
                    }
                    if (ch) changed.Add(a);
                }
                if (_gInfo != null) Runs(changed, (s, c) => _gInfo.SetData(_info, s, s, c));
                Debug.Log("[Surgeo] World follow-moves: move '" + fm.Blend.Label + "' started at step " + _step + " (weight " + fm.Blend.Weight.ToString("0.000") + "): " + fm.Held + " particles held on the move, " +
                          fm.LeftFree + " left free (over " + (FollowFreeM * 1e3f).ToString("0") + " mm from their rest place" + (x == null ? "; no position readback yet: none checked" : "") + "), " +
                          (fm.Idx.Length - fm.Held - fm.LeftFree) + " carried by the shape only (under " + (FollowPinM * 1e3f).ToString("0.0") + " mm at full, or pinned already).");
            }
        }

        /// <summary>The world's step now (for FollowMoveMeasure's "after").</summary>
        public int FollowStepNow => _step;

        /// <summary>
        /// The world's side of a move, measured: false while no position readback newer than step afterStep is in (it is asked for). Otherwise
        /// the line: the particles the blend drives, held, the offset asked (its weight now times its offset at full) and the displacement
        /// from the rest place achieved, mean and largest (mm), and along the asked way; the organs with most. Reading only.
        /// </summary>
        public bool FollowMoveMeasure(MeshBlend bl, int afterStep, out string line)
        {
            line = "";
            if (!_built || bl == null) { line = "no world"; return true; }
            int b = System.Array.IndexOf(_driveBlends, bl);
            if (b < 0) { line = "no world particles (none of its parts is a world organ" + (FollowMovesOn ? "" : ", or -surgeo-world-follow-moves is off") + ")"; return true; }
            _posAsked = Time.unscaledTime;
            if (_posVersion <= 0 || _posStep < afterStep) return false;
            Vector3[] x = _posX[_posVersion & 1];
            if (x == null) return false;
            Vector3[] d = _driveD[b];
            float w = bl.Weight;
            int cnt = 0, held = 0, pinnedOld = 0; double sumAsk = 0, sumGot = 0, sumAlong = 0; float maxAsk = 0f, maxGot = 0f;
            var perO = new Dictionary<int, (int n, double got)>();
            int nn = Mathf.Min(_nodes, Mathf.Min(d.Length, x.Length));
            for (int a = 0; a < nn; a++)
            {
                if (d[a].x == 0f && d[a].y == 0f && d[a].z == 0f) continue;
                if ((_info[a] & (Loose | BagBit)) != 0) continue;
                Vector3 ask = w * d[a], got = x[a] - _rest[a];
                float am = ask.magnitude, gm = got.magnitude;
                cnt++;
                if (FollowSeen(a)) held++; else if ((_info[a] & PinBit) != 0) pinnedOld++;
                sumAsk += am; sumGot += gm; maxAsk = Mathf.Max(maxAsk, am); maxGot = Mathf.Max(maxGot, gm);
                if (am > 1e-6f) sumAlong += Vector3.Dot(got, ask / am);
                int oi = (_info[a] >> 16) & 0xFFF;
                perO.TryGetValue(oi, out var po); perO[oi] = (po.n + 1, po.got + gm);
            }
            var top = new List<KeyValuePair<int, (int n, double got)>>(perO);
            top.Sort((p, q) => q.Value.n.CompareTo(p.Value.n));
            var sb = new StringBuilder();
            for (int i = 0; i < top.Count && i < 4; i++)
                sb.Append(i == 0 ? "" : ", ").Append(top[i].Key < _organs.Count ? _organs[top[i].Key].Name : "?").Append(' ').Append(top[i].Value.n).Append(" (mean ").Append((top[i].Value.got / System.Math.Max(1, top[i].Value.n) * 1e3).ToString("0.0")).Append(" mm)");
            double m = System.Math.Max(1, cnt);
            line = cnt + " world particles (" + held + " held on the move, " + pinnedOld + " pinned anchors) of " + perO.Count + " organs, weight " + w.ToString("0.000") +
                   "; asked mean " + (sumAsk / m * 1e3).ToString("0.0") + " max " + (maxAsk * 1e3f).ToString("0.0") + " mm; achieved from rest mean " + (sumGot / m * 1e3).ToString("0.0") +
                   " max " + (maxGot * 1e3f).ToString("0.0") + " mm, along the asked way mean " + (sumAlong / m * 1e3).ToString("0.0") + " mm (positions of step " + _posStep + "); most: " + sb;
            return true;
        }
    }
}
