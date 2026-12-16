using System;
using System.Collections;
using System.Collections.Generic;
using UnityEngine;
using Surgeo.Core.Tissue;
using Surgeo.Runtime;

namespace Surgeo.Demo
{
    /// <summary>
    /// "-surgeo-lap-port-site-clear 1" (default off): the working port the clip applier, the scissors and the hook come
    /// in through is sited for a clear straight line to every clip and cut site, as a surgeon places it after looking in.
    /// In run K1 from every working port the straight line to the clip sites passed 15 to 66 mm of liver or gall bladder
    /// after the retraction (the wide port's own siting, PlanSitePort, minimised the mean over all the work's places, the
    /// gall bladder's bed included, and counted only the particles), so the clip applier stopped 16 to 115 mm short.
    /// With the switch on:
    ///  1. the wide port that waits for its first tool (PlanSitePort, -surgeo-agent-port-as-built off) is sited here, when
    ///     that tool first needs it (by then the graspers hold and have drawn: the tissue is measured as it lies after
    ///     the retraction, not predicted);
    ///  2. before each clip, tie or division, when no port the tool can use (it fits, no tool in it) has a clear line to
    ///     the action's sites, the free port that is in with the least tissue on its lines is sited again: taken out and
    ///     put in again at the new site (at most PortSiteMovesMost times a port; only when the new site's lines pass at
    ///     least PortSiteGain less tissue).
    /// The search: skin points on the abdominal wall within PortSiteReach (60 mm, -surgeo-lap-port-site-clear-mm) of the
    /// port's default site (the scene's), 10 mm apart and then 5 mm round the best, each brought onto the wall along the
    /// port's default axis at the default site's wall depth, at least PortSiteApart (50 mm) from every other port, every
    /// site within PortSiteEntry (50 deg, the siting's limit) of the wall's inward normal there and within the tool's reach,
    /// the cannula clear (when no candidate keeps every line within the entry limit, the best over it is taken, 2 mm of tissue
    /// a degree over, the builder's cost, and that is said). Each candidate scores the tissue on its straight shafts (the tool's radius, the last 10 mm not
    /// counted; the particles and, twice, the static organs; at most 4 mm on a line counts as clear) to the sites of the
    /// work still to come whose tools fit the port (the coming action's sites twice), then 0.02 mm a millimetre from the
    /// default site. With no candidate clear the least blocked is taken and that is said. Generic: the sites come from the
    /// description's verbs and the ports from their diameters, never from organ or step names.
    /// Logs start with "[Surgeo] Lap port site".
    /// </summary>
    public abstract partial class LapSurgeonBase
    {
        static readonly bool PortSiteClearOn = Arg1("-surgeo-lap-port-site-clear");
        static readonly float PortSiteReach = ArgN("-surgeo-lap-port-site-clear-mm") > 0f ? ArgN("-surgeo-lap-port-site-clear-mm") * 0.001f : 0.060f;
        const float PortSiteGrid = 0.010f;          // the candidates' spacing (m); then PortSiteFine round the best
        const float PortSiteFine = 0.005f;
        const float PortSiteApart = 0.050f;         // from every other port (m)
        const float PortSiteEntry = 50f;            // a line's most degrees off the wall's inward normal
        const float PortSiteGain = 0.005f;          // a port that is in moves only for this much less tissue (m, scored)
        const float PortSiteDistWeight = 0.02f;     // score per metre from the default site (m of tissue)
        const float PortSiteStaticWeight = 2f;      // static organs do not give way
        const int PortSiteMovesMost = 3;

        bool _portSiteAnnounced;
        int _portSiteAct = -1;
        readonly Dictionary<Trocar, (Vector3 pos, Vector3 axis)> _portSiteHome = new Dictionary<Trocar, (Vector3, Vector3)>();
        readonly Dictionary<Trocar, float> _portSiteWall = new Dictionary<Trocar, float>();
        readonly Dictionary<Trocar, int> _portSiteMoves = new Dictionary<Trocar, int>();

        struct PortSiteSite { public string Label; public Vector3 At; public LapInstrument Tool; public float Weight; public bool Contact; }

        struct PortSiteEval
        {
            public float Score, Tissue;     // Score: weighted (static twice, the coming action twice); Tissue: plain mm on the lines (m)
            public int Blocked;
            public string Worst;            // the most blocked line: its site and what blocks it
            public char Why;                // ' ' allowed, else w (not on the wall), p (another port near), a (entry angle), r (reach), c (cannula in tissue)
            public float Over;              // the degrees the lines come in over PortSiteEntry, summed (Why 'a': scored all the same, for the fallback)
            public Vector3 Aim;
        }

        /// <summary>The default site and axis of a working port (the scene's, as first seen with the switch on).</summary>
        (Vector3 pos, Vector3 axis) PortSiteHomeOf(Trocar p)
        {
            if (!_portSiteHome.TryGetValue(p, out var h)) { h = (p.transform.position, p.transform.forward); _portSiteHome[p] = h; }
            return h;
        }

        /// <summary>Before each action of the description (RunPlan): the switch's line once; before a clip, tie or division, the re-siting of a free port that is in when no usable port has a clear line.</summary>
        IEnumerator PortSiteBefore(ProcedureAction x)
        {
            if (!_portSiteAnnounced)
            {
                _portSiteAnnounced = true;
                foreach (Trocar p in WorkingPorts) if (p != null) PortSiteHomeOf(p);
                Debug.Log("[Surgeo] Lap port site: on (-surgeo-lap-port-site-clear 1): the wide port is sited when its first tool needs it, and before each clip, tie or division a free port that is in is sited again when no usable port has a clear line; candidates on the wall within "
                          + (PortSiteReach * 1000f).ToString("0") + " mm of the default site, " + (PortSiteGrid * 1000f).ToString("0") + " then " + (PortSiteFine * 1000f).ToString("0") + " mm apart, " + (PortSiteApart * 1000f).ToString("0")
                          + " mm from the other ports, every line within " + PortSiteEntry.ToString("0") + " deg of the wall's normal; scored by the tissue on the straight lines to the clip and cut sites (particles, static organs twice, at most "
                          + (PortSiteClear * 1000f).ToString("0") + " mm counts as clear), then the distance from the default site.");
            }
            _portSiteAct = _planFlat.IndexOf(x);
            if (!PortSiteWork(x) || string.IsNullOrEmpty(x.Tool)) yield break;
            LapInstrument tool = PlanToolOf(x.Tool);
            if (tool == null || tool.Port != null) yield break;      // a tool already in a port: that port has a tool in it
            Trocar pick = null;
            float pickScore = float.MaxValue;
            var words = new System.Text.StringBuilder();
            foreach (Trocar p in WorkingPorts)
            {
                if (p == null || !PlanFits(tool, p)) continue;
                LapInstrument inIt = null;
                foreach (LapInstrument i in Tools) if (i != null && i.Port == p) { inIt = i; break; }
                if (inIt != null) { words.Append(p.Label).Append(": ").Append(inIt.name).Append(" in it; "); continue; }
                if (p.Insertion <= 0f) continue;                     // a port not in yet: it is sited when it goes in (PlanSitePort); the other ports are still looked at
                if (p.Insertion < 0.999f) continue;
                List<PortSiteSite> own = PortSiteSites(p, _portSiteAct, true);
                if (own.Count == 0) continue;
                PortSiteEval now = PortSiteScore(p, p.transform.position, Vector3.zero, own, false);
                words.Append(p.Label).Append(": ").Append(now.Blocked == 0 ? "clear" : (now.Tissue * 1000f).ToString("0") + " mm on " + now.Blocked + " of " + own.Count + " lines (worst " + now.Worst + ")").Append("; ");
                if (now.Blocked == 0) yield break;                   // a usable port is clear: nothing to move
                if (now.Score < pickScore) { pickScore = now.Score; pick = p; }
            }
            if (pick == null) yield break;
            _portSiteMoves.TryGetValue(pick, out int moves);
            if (moves >= PortSiteMovesMost)
            {
                Debug.Log("[Surgeo] Lap port site: before " + x.Verb + " on " + x.Structure + " no usable port is clear (" + words.ToString().Trim() + "); " + pick.Label + " has been sited again " + moves + " times already, it stays.");
                yield break;
            }
            int index = Array.IndexOf(WorkingPorts, pick);
            if (!PortSiteSearch(pick, "before " + x.Verb + " on " + x.Structure + " (no usable port clear: " + words.ToString().Trim() + ")", true, out Vector3 to, out Vector3 aim)) yield break;
            _portSiteMoves[pick] = moves + 1;
            Vector3 aim0 = _aimGoal;
            float dist0 = _distGoal;
            Scope(pick.transform.position + pick.transform.forward * 0.03f, 0.08f);
            yield return Wait(0.8f);
            yield return RemovePort(pick, DentOf(index + 1), 1.4f);
            float moved = Vector3.Distance(pick.transform.position, to);
            PortSiteMoveTo(pick, index, to, aim);
            yield return PlaceWorkingPort(index, 2.4f, null);
            Scope(aim0, dist0);
            yield return Wait(0.8f);
            Debug.Log("[Surgeo] Lap port site: " + pick.Label + " taken out and put in again " + (moved * 1000f).ToString("0") + " mm away, before " + x.Verb + " on " + x.Structure + " (" + (moves + 1) + " of at most " + PortSiteMovesMost + ").");
        }

        /// <summary>PlanSitePort with the switch on: the port (not in yet) sited now, for the organs as they lie.</summary>
        void PortSiteAtEntry(int index)
        {
            Trocar port = WorkingPorts[index];
            if (PortSiteSearch(port, "as it goes in for its first tool, in '" + Phase + "'", false, out Vector3 to, out Vector3 aim))
                PortSiteMoveTo(port, index, to, aim);
        }

        /// <summary>The port's pivot to a new site, its axis to aim; the port's skin mark with it (as PlanSitePort moves it).</summary>
        void PortSiteMoveTo(Trocar port, int index, Vector3 to, Vector3 aim)
        {
            Vector3 delta = to - port.transform.position;
            if (aim.sqrMagnitude > 1e-8f) port.transform.rotation = Quaternion.FromToRotation(port.transform.forward, aim.normalized) * port.transform.rotation;
            port.transform.position = to;
            Vector3 local = Patient != null ? Patient.InverseTransformVector(delta) : delta;
            if (index + 1 < IncisionRest.Length) IncisionRest[index + 1] += local;
            if (index + 1 < IncisionDomed.Length) IncisionDomed[index + 1] += local;
        }

        /// <summary>The work port siting plans for: the clips, ties and cuts (ExposeWork) and freeing an organ from its bed (dissect_off).</summary>
        static bool PortSiteWork(ProcedureAction x) => ExposeWork(x) || (x != null && x.Verb == "dissect_off");

        // Rank virtual pivots with the same full shaft and bent wire as SolidGate.
        // The old straight-line score leaves the distal working region out.
        // This is only a ranking cost. All site and execution gates still apply.
        float ContactSiteCost(Trocar port, Vector3 pivot, PortSiteSite site)
        {
            float saved = _wireRoll;
            float best = float.PositiveInfinity;
            Vector3 back = (pivot - site.At).normalized * (0.5f * ShaftReachTol);
            SolidObstacles(site.Tool, _solidGateObs);
            try
            {
                for (int i = 0; i < 8; i++)
                {
                    _wireRoll = saved + 45f * i;
                    for (int j = 0; j < 2; j++)
                    {
                        Vector3 tip = site.At + j * back;
                        float pen = SolidPen(site.Tool, pivot, port.Inside, tip, true, _solidGateObs, out _, out _);
                        if (pen <= SolidEnter) return 0f;
                        best = Mathf.Min(best, pen - SolidEnter);
                    }
                }
                return best;
            }
            finally { _wireRoll = saved; }
        }

        /// <summary>At most this much tissue (m) on a line counts as clear: PlanPort's 4 mm, or the shaft-guard's allowance when that is on (a port called clear is then one the guard lets through).</summary>
        static float PortSiteClear => ShaftGuardOn ? Mathf.Min(ExposeClearMm, ShaftAllow) : ExposeClearMm;

        /// <summary>The clip, tie and cut sites (as the tissue lies now) of the description's work from action from on whose tools fit the port; the first such action's sites weigh twice (firstOnly: only its sites).</summary>
        List<PortSiteSite> PortSiteSites(Trocar port, int from, bool firstOnly)
        {
            var list = new List<PortSiteSite>();
            bool first = true;
            for (int j = Mathf.Max(0, from); j < _planFlat.Count; j++)
            {
                ProcedureAction y = _planFlat[j];
                if (!PortSiteWork(y) || string.IsNullOrEmpty(y.Tool)) continue;
                LapInstrument tool = PlanToolOf(y.Tool);
                if (tool == null || !PlanFits(tool, port)) continue;
                var one = new List<ProcedureAction> { y };
                foreach (var (label, at, t) in ExposeSites(one)) list.Add(new PortSiteSite { Label = label, At = at(), Tool = t, Weight = first ? 2f : 1f, Contact = ContactSites && SolidOn && ShaftGuardOn && y.Verb == "divide_sheet" && t != null && t.WireHook });
                if (firstOnly) break;
                first = false;
            }
            return list;
        }

        /// <summary>
        /// A candidate pivot's lines to the sites: the tissue on each (WorldShaftIn and ExposeStaticIn, the last ExposeSpare not
        /// counted, at most ExposeClearMm counts as clear). limits: the candidate's checks (normal: the wall's inward normal there).
        /// </summary>
        PortSiteEval PortSiteScore(Trocar port, Vector3 q, Vector3 normal, List<PortSiteSite> sites, bool limits)
        {
            var e = new PortSiteEval { Why = ' ', Worst = "" };
            Vector3 centre = Vector3.zero;
            foreach (PortSiteSite s in sites) centre += s.At / sites.Count;
            e.Aim = (centre - q).normalized;
            if (limits)
            {
                foreach (Trocar t in AllPorts()) if (t != null && t != port && Vector3.Distance(t.transform.position, q) < PortSiteApart) { e.Why = 'p'; return e; }
                foreach (PortSiteSite s in sites)
                {
                    if (Vector3.Distance(q, s.At) > s.Tool.TipDistance - 0.02f) { e.Why = 'r'; return e; }
                    if (normal.sqrMagnitude > 0.5f) e.Over += Mathf.Max(0f, Vector3.Angle(s.At - q, normal) - PortSiteEntry);
                }
                if (WorldShaftIn(q, q + e.Aim * 0.06f, 0f, port.Diameter * 0.5f, out _) > PortSiteClear || ExposeStaticIn(q, q + e.Aim * 0.06f, 0f, out _) > PortSiteClear) { e.Why = 'c'; return e; }
            }
            float worst = 0f;
            foreach (PortSiteSite s in sites)
            {
                if (s.Contact) e.Score += s.Weight * PortSiteStaticWeight * ContactSiteCost(port, q, s);
                float inM = WorldShaftIn(q, s.At, ExposeSpare, s.Tool.ShaftRadius, out string organ);
                float st = ExposeStaticIn(q, s.At, ExposeSpare, out string stOrgan);
                float a = inM > PortSiteClear ? inM : 0f, b = st > PortSiteClear ? st : 0f;
                if (a + b <= 0f) continue;
                e.Blocked++;
                e.Tissue += a + b;
                e.Score += s.Weight * (a + PortSiteStaticWeight * b);
                if (a + b > worst)
                {
                    worst = a + b;
                    e.Worst = s.Label + ": " + (a > 0f ? (a * 1000f).ToString("0") + " mm of " + (organ.Length > 0 ? organ : "particle tissue") : "") + (a > 0f && b > 0f ? " and " : "") + (b > 0f ? (b * 1000f).ToString("0") + " mm of static " + stOrgan : "");
                }
            }
            if (e.Over > 0f) e.Why = 'a';
            return e;
        }

        /// <summary>A point on the wall: from flat along the axis, where the wall (no organ) has the default site's depth under it (within 4 mm).</summary>
        static bool PortSiteOnWall(ScopeClearance clear, Vector3 flat, Vector3 axis, float wall0, out Vector3 q)
        {
            q = flat;
            float miss = float.MaxValue;
            for (float s = -0.06f; s <= 0.0601f; s += 0.0025f)
            {
                Vector3 r = flat + axis * s;
                if (clear.Where(r) != 2 || clear.OrganAt(r).Length > 0) continue;
                float d = Mathf.Abs(WallEnd(clear, r, axis) - wall0);
                if (d < miss) { miss = d; q = r; }
            }
            return miss <= 0.004f;
        }

        /// <summary>
        /// The search (see the class): every candidate in a map, the choice and its lines in words. True with the new site
        /// (to) and axis (aim) when the port should move: the best candidate's score is below the port's site now (a port
        /// that is in: by PortSiteGain or more).
        /// </summary>
        bool PortSiteSearch(Trocar port, string when, bool inserted, out Vector3 to, out Vector3 aim)
        {
            to = port.transform.position; aim = port.transform.forward;
            ScopeClearance clear = Director != null ? Director.Clearance : null;
            if (clear == null || !clear.GasKnown || Director.World == null)
            {
                Debug.Log("[Surgeo] Lap port site: " + port.Label + " " + when + ": the cavity or the world's tissue is not known; the site is kept.");
                return false;
            }
            List<PortSiteSite> sites = PortSiteSites(port, _portSiteAct, false);
            if (sites.Count == 0)
            {
                Debug.Log("[Surgeo] Lap port site: " + port.Label + " " + when + ": no clip or cut site to come for a tool that fits it; the site is kept.");
                return false;
            }
            long t0 = System.Diagnostics.Stopwatch.GetTimestamp();
            var (home, axis) = PortSiteHomeOf(port);
            if (!_portSiteWall.TryGetValue(port, out float wall0)) { wall0 = WallEnd(clear, home, axis); _portSiteWall[port] = wall0; }
            Vector3 u = Vector3.ProjectOnPlane(-Cranial, axis);
            if (u.sqrMagnitude < 1e-6f) u = Vector3.ProjectOnPlane(Anterior, axis);
            u.Normalize();
            Vector3 v = Vector3.Cross(axis, u).normalized;
            bool vLeft = Vector3.Dot(v, PatientLeft) >= 0f;
            int n = Mathf.Max(1, Mathf.FloorToInt(PortSiteReach / PortSiteGrid + 1e-4f));
            int size = 2 * n + 1;
            var wall = new Vector3[size, size];
            var on = new bool[size, size];
            for (int iu = -n; iu <= n; iu++)
                for (int iv = -n; iv <= n; iv++)
                {
                    if (PortSiteGrid * Mathf.Sqrt(iu * iu + iv * iv) > PortSiteReach + 1e-4f) continue;
                    on[iu + n, iv + n] = PortSiteOnWall(clear, home + u * (PortSiteGrid * iu) + v * (PortSiteGrid * iv), axis, wall0, out wall[iu + n, iv + n]);
                }
            Vector3 NormalAt(int a, int b)
            {
                Vector3 c = wall[a, b];
                Vector3 du = (a + 1 < size && on[a + 1, b] ? wall[a + 1, b] : c) - (a - 1 >= 0 && on[a - 1, b] ? wall[a - 1, b] : c);
                Vector3 dv = (b + 1 < size && on[a, b + 1] ? wall[a, b + 1] : c) - (b - 1 >= 0 && on[a, b - 1] ? wall[a, b - 1] : c);
                Vector3 nn = Vector3.Cross(du, dv);
                if (nn.sqrMagnitude < 1e-12f) return axis;
                nn.Normalize();
                return Vector3.Dot(nn, axis) < 0f ? -nn : nn;
            }
            // the site now (no limits: it is where it is) and the candidates
            Vector3 cur = port.transform.position;
            PortSiteEval now = PortSiteScore(port, cur, Vector3.zero, sites, false);
            float nowScore = now.Score + PortSiteDistWeight * Vector3.Distance(cur, home);
            bool found = false, foundOver = false;
            PortSiteEval best = default, bestOver = default;
            float bestOverScore = float.MaxValue;
            Vector3 bestOverAt = cur, bestOverNormal = axis;
            float bestScore = float.MaxValue;
            Vector3 bestAt = cur, bestNormal = axis;
            int tried = 0, allowed = 0, clearCount = 0;
            var map = new System.Text.StringBuilder();
            for (int iu = -n; iu <= n; iu++)
            {
                map.Append("\n  ").Append((iu * PortSiteGrid * 1000f).ToString("+000;-000")).Append(" mm caudal:");
                for (int iv = -n; iv <= n; iv++)
                {
                    int a = iu + n, b = iv + n;
                    if (PortSiteGrid * Mathf.Sqrt(iu * iu + iv * iv) > PortSiteReach + 1e-4f) { map.Append("    ."); continue; }
                    tried++;
                    if (!on[a, b]) { map.Append("    w"); continue; }
                    Vector3 nrm = NormalAt(a, b);
                    PortSiteEval e = PortSiteScore(port, wall[a, b], nrm, sites, true);
                    if (e.Why == 'a')
                    {
                        // over the entry limit: kept aside, the builder's 2 mm a degree over, for when no candidate is within it
                        float so = e.Score + 0.002f * e.Over + PortSiteDistWeight * Vector3.Distance(wall[a, b], home);
                        if (so < bestOverScore) { bestOverScore = so; bestOver = e; bestOverAt = wall[a, b]; bestOverNormal = nrm; foundOver = true; }
                    }
                    if (e.Why != ' ') { map.Append("    ").Append(e.Why); continue; }
                    allowed++;
                    if (e.Blocked == 0) clearCount++;
                    string cell = (e.Tissue * 1000f).ToString("0") + (e.Blocked == 0 ? "*" : "");
                    map.Append(iu == 0 && iv == 0 ? (" [" + cell + "]").PadLeft(5) : (" " + cell).PadLeft(5));
                    float sc = e.Score + PortSiteDistWeight * Vector3.Distance(wall[a, b], home);
                    if (sc < bestScore) { bestScore = sc; best = e; bestAt = wall[a, b]; bestNormal = nrm; found = true; }
                }
            }
            // then 5 mm round the best
            var fine = new System.Text.StringBuilder();
            if (found)
            {
                Vector3 c0 = bestAt, n0 = bestNormal;
                for (int du = -1; du <= 1; du++)
                    for (int dv = -1; dv <= 1; dv++)
                    {
                        if (du == 0 && dv == 0) continue;
                        Vector3 flat = c0 + u * (PortSiteFine * du) + v * (PortSiteFine * dv);
                        string tag = (du * PortSiteFine * 1000f).ToString("+0;-0") + "/" + (dv * PortSiteFine * 1000f).ToString("+0;-0");
                        tried++;
                        if (!PortSiteOnWall(clear, flat, axis, wall0, out Vector3 q) || Vector3.Distance(q, home) > PortSiteReach + 0.002f) { fine.Append(' ').Append(tag).Append(" w;"); continue; }
                        PortSiteEval e = PortSiteScore(port, q, n0, sites, true);
                        if (e.Why != ' ') { fine.Append(' ').Append(tag).Append(' ').Append(e.Why).Append(';'); continue; }
                        allowed++;
                        if (e.Blocked == 0) clearCount++;
                        fine.Append(' ').Append(tag).Append(' ').Append((e.Tissue * 1000f).ToString("0")).Append(e.Blocked == 0 ? "*" : "").Append(';');
                        float sc = e.Score + PortSiteDistWeight * Vector3.Distance(q, home);
                        if (sc < bestScore) { bestScore = sc; best = e; bestAt = q; bestNormal = n0; }
                    }
            }
            double ms = (System.Diagnostics.Stopwatch.GetTimestamp() - t0) * 1000.0 / System.Diagnostics.Stopwatch.Frequency;
            var siteNames = new List<string>();
            foreach (PortSiteSite s in sites) siteNames.Add(s.Label + (s.Weight > 1.5f ? " (x2)" : ""));
            Debug.Log("[Surgeo] Lap port site: candidates for " + port.Label + " " + when + ": " + sites.Count + " sites (" + string.Join(", ", siteNames) + "); " + tried + " candidates, " + allowed + " allowed, " + clearCount
                      + " clear to every site, " + ms.ToString("0") + " ms. Map (" + (PortSiteGrid * 1000f).ToString("0") + " mm apart round the default site [ ], columns " + (-n * PortSiteGrid * 1000f).ToString("0") + " to +" + (n * PortSiteGrid * 1000f).ToString("0")
                      + " mm along " + (vLeft ? "the patient's left" : "the patient's right") + "; mm of tissue on all the lines, * clear to every site; w not on the wall, p within " + (PortSiteApart * 1000f).ToString("0") + " mm of another port, a a line over "
                      + PortSiteEntry.ToString("0") + " deg off the wall's normal, r out of the tool's reach, c the cannula in tissue):" + map
                      + (found ? "\n  then " + (PortSiteFine * 1000f).ToString("0") + " mm round the best (caudal/" + (vLeft ? "left" : "right") + " mm):" + fine : ""));
            string nowWords = now.Blocked == 0 ? "clear to all " + sites.Count + " sites" : (now.Tissue * 1000f).ToString("0") + " mm of tissue on " + now.Blocked + " of " + sites.Count + " lines (worst " + now.Worst + ")";
            string overNote = "";
            if (!found && foundOver)
            {
                found = true; best = bestOver; bestAt = bestOverAt; bestNormal = bestOverNormal; bestScore = bestOverScore;
                overNote = " (NO CANDIDATE WITHIN THE ENTRY LIMIT " + PortSiteEntry.ToString("0") + " deg: the best over it taken, its lines " + best.Over.ToString("0") + " deg over in all, scored 2 mm a degree)";
            }
            if (!found)
            {
                Debug.LogWarning("[Surgeo] Lap port site: " + port.Label + " kept " + when + ": no candidate allowed within " + (PortSiteReach * 1000f).ToString("0") + " mm of its default site; from where it is: " + nowWords + ".");
                return false;
            }
            bool move = inserted ? bestScore <= nowScore - PortSiteGain : bestScore < nowScore - 1e-5f;
            Vector3 d = bestAt - cur, fromHome = bestAt - home;
            string bestWords = best.Blocked == 0 ? "clear to all " + sites.Count + " sites" : (best.Tissue * 1000f).ToString("0") + " mm of tissue on " + best.Blocked + " of " + sites.Count + " lines (worst " + best.Worst + ")";
            if (!move)
            {
                Debug.Log("[Surgeo] Lap port site: " + port.Label + " kept " + when + ": from where it is " + nowWords + "; the best candidate (" + (fromHome.magnitude * 1000f).ToString("0") + " mm from the default site" + overNote + ") " + bestWords
                          + (inserted ? " is not " + (PortSiteGain * 1000f).ToString("0") + " mm better." : " is no better.")
                          + (now.Blocked > 0 ? " NO CLEAR SITE: the best line stays blocked by " + now.Worst + "." : ""));
                return false;
            }
            to = bestAt;
            aim = best.Aim;
            var per = new System.Text.StringBuilder();
            foreach (PortSiteSite s in sites)
            {
                float inM = WorldShaftIn(bestAt, s.At, ExposeSpare, s.Tool.ShaftRadius, out string organ);
                float st = ExposeStaticIn(bestAt, s.At, ExposeSpare, out string stOrgan);
                per.Append(per.Length > 0 ? "; " : "").Append(s.Label).Append(" (").Append(s.Tool.name).Append(", ").Append((Vector3.Distance(bestAt, s.At) * 1000f).ToString("0")).Append(" mm, ")
                   .Append(Vector3.Angle(s.At - bestAt, bestNormal).ToString("0")).Append(" deg off the wall's normal): ")
                   .Append(inM <= PortSiteClear && st <= PortSiteClear ? "clear" : (inM > PortSiteClear ? (inM * 1000f).ToString("0") + " mm of " + (organ.Length > 0 ? organ : "particle tissue") : "") + (inM > PortSiteClear && st > PortSiteClear ? " and " : "") + (st > PortSiteClear ? (st * 1000f).ToString("0") + " mm of static " + stOrgan : ""));
            }
            string msg = "[Surgeo] Lap port site: " + port.Label + " " + when + ": moved " + (d.magnitude * 1000f).ToString("0") + " mm (" + (Vector3.Dot(d, -Cranial) * 1000f).ToString("0") + " mm caudal, " + (Vector3.Dot(d, PatientLeft) * 1000f).ToString("0") + " mm to the patient's left, "
                         + (Vector3.Dot(d, Anterior) * 1000f).ToString("0") + " mm anterior; " + (fromHome.magnitude * 1000f).ToString("0") + " mm from its default site)" + overNote + "; from where it was " + nowWords + "; now " + bestWords + ". Each line: " + per + ".";
            if (best.Blocked > 0) Debug.LogWarning(msg + " NO CANDIDATE IS CLEAR: the least blocked taken; its worst line is blocked by " + best.Worst + ".");
            else Debug.Log(msg);
            return true;
        }
    }
}
