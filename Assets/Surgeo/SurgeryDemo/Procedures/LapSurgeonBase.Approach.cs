using System;
using System.Collections;
using System.Collections.Generic;
using System.Globalization;
using System.Text;
using UnityEngine;
using Surgeo.Core;
using Surgeo.Core.Tissue;
using Surgeo.Runtime;

namespace Surgeo.Demo
{
    /// <summary>
    /// Closed-loop exposure, a real approach check for each clip and cut site, and clips closed only in view. Three switches, all off by
    /// default; off, nothing here runs and every move and act is as before.
    /// Run K4 (12-09): every guard held (no tool in an organ, none crossing), but every clip, cut and seam stroke stopped 20 to 34 mm short
    /// and was honestly NOT DONE. Why, in the code:
    ///  * the exposure rounds (ExposeCheck, ExposeOpenWay) move each holder blind: ExposeDir is its old retract direction plus "away from the
    ///    line", 5 mm a round, whatever the last round did; the fundus grasper drew 0.0 of 5.0 mm in rounds 2 to 4 (it was against the
    ///    lining), the rounds went on, and nothing measured whether the blocked lines got any clearer;
    ///  * the clip case takes one port from Shares[0] and uses it for every share (PlanWorld clip case); nothing checks the approach to a
    ///    share before the applier moves; it moves until a guard stops it, then the clip is refused;
    ///  * (w) action_view is written only when a clip or cut is made (ClipOrgan, Cut), so with every clip refused there was no line at all
    ///    and (w) read "n/a"; and a clip whose jaws the scope could not see was still closed whenever the jaws were at the vessel.
    /// With the switches:
    /// "-surgeo-lap-expose-search 1" (with -surgeo-lap-expose 1): the exposure check and the tool-solid "open the way" call search instead
    ///    of drawing blind. Each holder tries a few generic directions (its last good one; away from the worst blocked line; cranial,
    ///    anterior, lateral either way and caudal, each taken square to that line; its retract direction), SearchStep (4 mm) each. After each
    ///    try: how far the jaws went and the held tissue followed, then the tissue on the blocked lines (WorldShaftIn and ExposeStaticIn, as
    ///    the port choice measures them) and whether a whole-tool pose is clear (the shaft-guard's ShaftMeasure and tool-solid's SolidPen).
    ///    A try that takes at least 1 mm off the blocked lines is kept; one that does not is backed out; a direction the jaws cannot move
    ///    in (under 1 mm) is dropped at once. A holder with no direction that helps is stopped (and left stopped while it and the sites stay
    ///    where they are). At most SearchRounds rounds and ExposeMaxExtra more travel per holder. "-surgeo-lap-expose-search-tries N" (5).
    /// "-surgeo-lap-approach 1": before each clip or tie share (and each tube division), before the tool moves, the whole tool's pose at the
    ///    site (the jaws 2 mm past it along the shaft) is checked from the ports it can use (its own; any other working port that is in, free
    ///    and wide enough) by the shaft-guard's own measures (particles in it or round it, static organs, the shaft and the working end, the
    ///    act's own tissue left out of the working end as during the act) and against the other shafts (tool-solid's SolidPen). The site may
    ///    shift along its structure, ApproachShift (6 mm, "-surgeo-lap-approach-shift-mm") either way in 1.5 mm steps, never past halfway
    ///    to the next clip or cut on it. None clear: the exposure search for that site (with -surgeo-lap-expose-search), then once more;
    ///    still none: NOT DONE with every port's reason, and the tool does not move into tissue. A clear pose from another port: the tool
    ///    changes port first. (-surgeo-agent's PivotPathPlanner was looked at for an alternative approach: it plans the way to a goal through
    ///    a fixed pivot, and returns Blocked at once when the goal's own pose is not clear (PivotPathPlanner.Plan), so a straight tool's
    ///    other approach directions are only other ports or other places on the structure, which is what this tries.)
    /// "-surgeo-lap-clip-seen 1": a clip or tie is closed only when the scope sees both the jaws' far end and the place it closes on
    ///    (DissectWorld.SeenNow: the self-check (w)'s own measure; the vessel itself left out of the line to its own centre). Not seen, with
    ///    -surgeo-lap-aim-jaws 1: up to ClipSeenTries other lens places at other distances (first screened by the same line test from the
    ///    lens place, then the scope is moved there and tested with its camera); still not seen: the clip is not closed, the jaws back off,
    ///    NOT DONE says why. Also: a clip or cut the plan gives up on is counted for (w) as '<action> not done' (with the tool checks on),
    ///    so (w) FAILs instead of reading n/a.
    /// Generic: no organ, case or step names in any decision; the guards are not relaxed. Logs: "[Surgeo] Lap expose search:",
    /// "[Surgeo] Lap approach:", "[Surgeo] Lap clip-seen:".
    /// </summary>
    public abstract partial class LapSurgeonBase
    {
        static readonly bool ExposeSearchOn = Arg1("-surgeo-lap-expose-search");
        static readonly bool ApproachOn = Arg1("-surgeo-lap-approach");
        static readonly bool ClipSeenOn = Arg1("-surgeo-lap-clip-seen");
        static readonly int SearchTries = ArgN("-surgeo-lap-expose-search-tries") >= 1f ? Mathf.Min(10, (int)ArgN("-surgeo-lap-expose-search-tries")) : 5;
        static readonly float ApproachShift = ArgN("-surgeo-lap-approach-shift-mm") > 0f ? ArgN("-surgeo-lap-approach-shift-mm") * 0.001f : 0.006f;
        const float SearchStep = 0.004f;        // each try's move (m)
        const float SearchGain = 0.001f;        // a try is kept when combined obstruction drops by at least this much tissue (m)
        const float SearchMoved = 0.001f;       // a try whose jaws moved less than this achieved nothing
        const int SearchRounds = 2;
        const float ApStep = 0.0015f;           // the site's shifts along its structure (m)
        const float ApTipPast = 0.002f;         // the jaws' tip past the site along the shaft, as the clip's last move puts it
        const int ClipSeenTries = 3;

        [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.AfterSceneLoad)]
        static void ApproachAnnounce()
        {
            if (ExposeSearchOn)
                Debug.Log("[Surgeo] Lap expose search: on (-surgeo-lap-expose-search 1" + (ExposeOn ? "" : "; NOTHING RUNS without -surgeo-lap-expose 1") + "): the holders try up to " + SearchTries + " directions each, " + (SearchStep * 1000f).ToString("0") +
                          " mm a try, and keep a try only when combined obstruction drops by at least " + (SearchGain * 1000f).ToString("0") + " mm of tissue (else it is backed out; a direction the jaws cannot move in is dropped); at most " + SearchRounds + " rounds.");
            if (ApproachOn)
                Debug.Log("[Surgeo] Lap approach: on (-surgeo-lap-approach 1): each clip or tie share and each tube division is checked before the tool moves: the whole tool's pose at the site from each port it can use (the shaft-guard's measures and the other shafts), the site shifted up to " +
                          (ApproachShift * 1000f).ToString("0") + " mm along its structure; none clear: the exposure search, then NOT DONE without moving into tissue.");
            if (ClipSeenOn)
                Debug.Log("[Surgeo] Lap clip-seen: on (-surgeo-lap-clip-seen 1): a clip or tie is closed only when the scope sees the jaws and the place it closes on" + (AimJawsOn ? " (else up to " + ClipSeenTries + " other lens places)" : " (no re-aim without -surgeo-lap-aim-jaws 1)") +
                          "; clips and cuts not done are counted for the self-check (w).");
        }

        // ------------------------------------------------------------------ sites and the measures

        sealed class ApSite { public string Label; public Func<Vector3> At; public LapInstrument Tool; public int Organ = -1; public float TipPast = ApTipPast; }      // TipPast: -surgeo-lap-jaws-true's clip pose (Uncover.cs)

        readonly float[] _apM = new float[SgN];
        readonly string[] _apNames = new string[SgN];
        readonly List<SolidObstacle> _apObs = new List<SolidObstacle>(8);

        static int ApOrgan(PlanStructure s)
        {
            DissectWorld w = DissectWorld.Instance;
            return w != null && s != null && s.World != null ? w.OrganOf(s.World) : -1;
        }

        /// <summary>The work's sites (as ExposeSites, with the organ each works on).</summary>
        List<ApSite> ApSites(List<ProcedureAction> acts)
        {
            var sites = new List<ApSite>();
            foreach (ProcedureAction x in acts)
            {
                PlanStructure s = string.IsNullOrEmpty(x.Structure) ? null : PlanFindOf(x.Structure);
                LapInstrument tool = string.IsNullOrEmpty(x.Tool) ? null : PlanToolOf(x.Tool);
                if (s == null || tool == null) continue;
                int organ = ApOrgan(s);
                if ((x.Verb == "clip" || x.Verb == "ligate") && x.Shares != null)
                    foreach (float share in x.Shares) { float sh = share; sites.Add(new ApSite { Label = x.Structure + " " + x.Verb + " site at " + (sh * 100f).ToString("0") + " %", At = () => PlanNow(s, sh, out _), Tool = tool, Organ = organ, TipPast = ClipTipPast(tool, s) }); }
                else if (x.Verb == "divide")
                    sites.Add(new ApSite { Label = x.Structure + " divide site at " + (x.Share * 100f).ToString("0") + " %", At = () => PlanNow(s, x.Share, out _), Tool = tool, Organ = organ });
                else if (x.Verb == "divide_sheet" && s.Lines.TryGetValue(x.Line, out Vector3[] pts) && pts.Length > 0)
                {
                    int n = Mathf.Min(3, pts.Length);
                    for (int k = 0; k < n; k++)
                    {
                        Vector3 rest = W(pts[n > 1 ? k * (pts.Length - 1) / (n - 1) : 0]);
                        if (ActiveSeamOffset > 0f && s.World != null) { var rl = new Vector3[pts.Length]; for (int q = 0; q < rl.Length; q++) rl[q] = W(pts[q]); rest = SeamOffsetRest(s, x.Line, rl, n > 1 ? k * (pts.Length - 1) / (n - 1) : 0); }      // -surgeo-lap-seam-offset-mm (Uncover.cs)
                        Func<Vector3> at;
                        if (s.World != null) at = () => s.World.Now(rest, 0.004f);
                        else if (s.Soft != null) { SoftBodyObject body = s.Soft; at = () => CurrentNear(body, rest, 0.003f); }
                        else at = () => rest;
                        sites.Add(new ApSite { Label = x.Structure + " '" + x.Line + "' point " + (k + 1) + " of " + n, At = at, Tool = tool, Organ = organ, TipPast = HookTraceOn && tool.Tool == LapTool.Hook ? 0f : ApTipPast });
                    }
                }
            }
            return sites;
        }

        /// <summary>A port the tool may come in through for the site: its own, or a working port that is in (or, measuring, not in yet), free of other tools and wide enough; null when it may, else why not.</summary>
        string ApUnusable(Trocar p, LapInstrument tool, Vector3 at, bool measuring = false)
        {
            if (p == null) return "none";
            if (p != tool.Port)
            {
                foreach (LapInstrument i in Tools) if (i != null && i != tool && i.Port == p) return HoldsAnything(i) ? "held by " + i.name : "taken by " + i.name;
                if (p.Insertion < 0.99f && !measuring) return "not in";      // measuring (the exposure search): a port not in yet is judged at its site, where it will go in
            }
            if (!PlanFits(tool, p)) return "too narrow";
            if (Vector3.Distance(p.transform.position, at) > tool.TipDistance - 0.02f) return "too far";
            return null;
        }

        /// <summary>
        /// The whole tool at the work pose for a site from a port (the jaws ApTipPast past the site along the shaft): null when clear by the
        /// shaft-guard's measures (the act's organ left out of the working end, as during the act) and tool-solid's (the other shafts, the
        /// static organs); else what is in the way. Unknown particle positions count as not clear.
        /// </summary>
        string ApPoseBlock(LapInstrument tool, Trocar p, Vector3 at, int organ, float tipPast, out float excess)
        {
            excess = 1f; // missing evidence cannot be scored as a clear path
            DissectWorld w = DissectWorld.Instance;
            if (w != null && !w.ClearanceKnown) return "no recent particle positions";
            Vector3 pivot = p.transform.position, dir = at - pivot;
            float d = dir.magnitude;
            if (d < 1e-4f) return "at the port";
            dir /= d;
            Vector3 tip = at + dir * tipPast;
            LapInstrument keepTool = _sgTargetTool; int keepOrgan = _sgTargetOrgan;
            _sgTargetTool = tool; _sgTargetOrgan = organ;
            try
            {
                ShaftAllowances(tool);
                ShaftMeasure(tool, pivot, p.Inside, tip, _apM, _apNames);
                if (!ShaftWithin(_apM, null))
                {
                    int wi = ShaftWorst(_apM, null);
                    excess = Mathf.Max(0f, _apM[wi] - _sgAllow[wi]);
                    return "its " + SgPart[wi] + " " + SgMm(_apM[wi]) + " mm into " + (_apNames[wi] ?? "tissue") + " (" + SgHow[wi] + ")";
                }
                SolidObstacles(tool, _apObs);
                float pen = SolidPen(tool, pivot, p.Inside, tip, !HoldsAnything(tool), _apObs, out string by, out Vector3 at2);
                excess = Mathf.Max(0f, pen - SolidEnter);
                if (pen > SolidEnter) return SgMm(pen) + " mm into " + SolidWhat(by, at2);
                return null;
            }
            finally { _sgTargetTool = keepTool; _sgTargetOrgan = keepOrgan; }
        }

        /// <summary>
        /// One site now: clear (a port whose whole-tool pose is clear: clearPort), and the least tissue on a usable port's straight line
        /// (ExposeLine, m; 1 mm floor plus excess penetration when blocked). per: each port's word.
        /// </summary>
        float ApSiteNow(ApSite site, out Trocar clearPort, out Vector3 lineA, out Vector3 lineB, StringBuilder per)
        {
            clearPort = null;
            Vector3 at = site.At();
            lineA = lineB = at;
            float best = float.MaxValue;
            foreach (Trocar p in WorkingPorts)
            {
                if (p == null) continue;
                string no = ApUnusable(p, site.Tool, at, true);
                if (no != null) { per?.Append(per.Length > 0 ? "; " : "").Append(p.Label).Append(": ").Append(no); continue; }
                float mm = ExposeLine(p, at, site.Tool.ShaftRadius, out string desc);
                string block = ApPoseBlock(site.Tool, p, at, site.Organ, site.TipPast, out float excess);
                per?.Append(per.Length > 0 ? "; " : "").Append(p.Label).Append(": line ").Append(desc).Append(", whole tool ").Append(block ?? "clear");
                if (block == null && clearPort == null) clearPort = p;
                // The centre line misses side contacts on the jaws. Keep the full
                // tool penalty even on a clear line, so a 4 mm obstruction is
                // distinguishable from a 1 mm obstruction.
                float score = block == null ? 0f : Mathf.Max(mm, 0.001f) + excess;
                if (score < best) { best = score; lineA = p.transform.position; lineB = at; }
            }
            return best == float.MaxValue ? 1f : best;
        }

        /// <summary>The blocked sites now: the tissue on their best lines summed (m), how many are blocked, and the worst's line.</summary>
        float ApMeasure(List<ApSite> sites, out int blocked, out Vector3 la, out Vector3 lb, out string worst)
        {
            float sum = 0f, most = -1f;
            blocked = 0; la = lb = Vector3.zero; worst = null;
            foreach (ApSite s in sites)
            {
                var audit = PoseAudit && _replayTrial > 0 ? new System.Text.StringBuilder() : null;
                float m = ApSiteNow(s, out Trocar cp, out Vector3 a, out Vector3 b, audit);
                if (audit != null) Debug.Log("[Surgeo] Replay site trial=" + _replayTrial + " site=" + s.Label +
                    " blocked=" + (cp == null) + " score_mm=" + SnapF(m * 1000f) + " " + audit);
                if (cp != null) continue;
                blocked++;
                sum += m;
                if (m > most) { most = m; la = a; lb = b; worst = s.Label + " (" + (m * 1000f).ToString("0") + " mm)"; }
            }
            return sum;
        }

        /// <summary>Fresh particle positions (asked and waited for, 1.5 s at most), without touching the clip code's own copy.</summary>
        IEnumerator ApFresh()
        {
            DissectWorld w = DissectWorld.Instance;
            if (w == null) yield break;
            w.TryPositions(out _, out _, out int v0);
            for (int k = 0; k < 15; k++)
            {
                yield return Tween(0.1f, u => { });
                if (w.TryPositions(out _, out _, out int v) && v > v0 + 1 && w.ClearanceKnown) yield break;
            }
        }

        // ------------------------------------------------------------------ (1) the exposure search

        readonly Dictionary<LapInstrument, Vector3> _searchLastDir = new Dictionary<LapInstrument, Vector3>();
        readonly Dictionary<LapInstrument, (Vector3 tip, Vector3 sites)> _searchStuck = new Dictionary<LapInstrument, (Vector3, Vector3)>();
        bool _searchClear;

        /// <summary>The directions a holder tries: its last good one, away from the blocked line a-b, the patient's ways taken square to that line, its retract direction (unit, apart).</summary>
        List<(Vector3 d, string name)> SearchDirs(LapInstrument h, Vector3 a, Vector3 b)
        {
            var raw = new List<(Vector3, string)>();
            Vector3 ab = b - a, line = ab.sqrMagnitude > 1e-10f ? ab.normalized : Vector3.zero;
            Vector3 Square(Vector3 v) => line.sqrMagnitude > 0.5f ? Vector3.ProjectOnPlane(v, line) : v;
            if (_searchLastDir.TryGetValue(h, out Vector3 last)) raw.Add((last, "the way that helped last"));
            Vector3 tip = h.Tip.position, away = Vector3.zero;
            if (ab.sqrMagnitude > 1e-10f)
            {
                float u = Mathf.Clamp01(Vector3.Dot(tip - a, ab) / ab.sqrMagnitude);
                away = Vector3.ProjectOnPlane(tip - (a + ab * u), line);
            }
            if (away.sqrMagnitude > 1e-10f) raw.Add((away, "away from the blocked line"));
            raw.Add((Square(Cranial), "cranial"));
            raw.Add((Square(Anterior), "anterior"));
            if (away.sqrMagnitude > 1e-10f) raw.Add((away.normalized + Square(Anterior).normalized, "away from the line and anterior"));
            raw.Add((Square(PatientLeft), "to the patient's left"));
            raw.Add((Square(-PatientLeft), "to the patient's right"));
            raw.Add((Square(-Cranial), "caudal"));
            if (_exposeDir.TryGetValue(h, out Vector3 r)) raw.Add((r, "its retract direction"));
            var dirs = new List<(Vector3, string)>();
            foreach (var (v, n) in raw)
            {
                if (v.sqrMagnitude < 1e-8f) continue;
                Vector3 d = v.normalized;
                bool apart = true;
                foreach (var (e, _) in dirs) if (Vector3.Dot(e, d) > 0.85f) { apart = false; break; }
                if (apart) dirs.Add((d, n));
                if (dirs.Count >= SearchTries) break;
            }
            return dirs;
        }

        static string SearchWords(Vector3 d, Vector3 cranial, Vector3 left, Vector3 anterior) =>
            (Vector3.Dot(d, cranial) * 100f).ToString("0") + " % cranial, " + (Vector3.Dot(d, left) * 100f).ToString("0") + " % to the patient's left, " + (Vector3.Dot(d, anterior) * 100f).ToString("0") + " % anterior";

        /// <summary>
        /// The exposure search for the sites (see the class): each holder tries directions and keeps a try only when the blocked lines lose
        /// tissue. _searchClear: every site has a clear whole-tool pose at the end. Logs each try.
        /// </summary>
        IEnumerator ExposeSearch(List<ApSite> sites, string when)
        {
            _searchClear = false;
            if (sites == null || sites.Count == 0) { _searchClear = true; yield break; }
            yield return ApFresh();
            float base0 = ApMeasure(sites, out int blocked, out Vector3 la, out Vector3 lb, out string worst);
            // A missing path or unreadable pose contributes a one-metre sentinel.
            if (!(base0 < 1f)) { Debug.LogWarning("[Surgeo] Lap expose search: no measurable path for " + when); yield break; }
            if (blocked == 0) { _searchClear = true; Debug.Log("[Surgeo] Lap expose search: " + when + ": every site has a clear whole-tool pose; nothing to do."); yield break; }
            Vector3 centroid = Vector3.zero;
            foreach (ApSite s in sites) centroid += s.At();
            centroid /= sites.Count;
            List<LapInstrument> holders = ExposeHolders();
            holders.RemoveAll(h => sites.Exists(s => s.Tool == h));      // the tool that is to work is not moved to open its own way
            Debug.Log("[Surgeo] Lap expose search: " + when + ": " + blocked + " of " + sites.Count + " sites blocked, " + (base0 * 1000f).ToString("0") + " mm combined obstruction on their best paths (worst " + worst + "); holders: " +
                      (holders.Count > 0 ? string.Join(", ", holders.ConvertAll(h => h.name)) : "none") + ".");
            float baseNow = base0;
            for (int round = 0; round < SearchRounds && holders.Count > 0; round++)
            {
                bool gained = false;
                foreach (LapInstrument h in holders)
                {
                    if (h == null || h.Port == null || h.Tip == null) continue;
                    if (_searchStuck.TryGetValue(h, out var st) && Vector3.Distance(st.tip, h.Tip.position) < 0.002f && Vector3.Distance(st.sites, centroid) < 0.010f)
                    { if (round == 0) Debug.Log("[Surgeo] Lap expose search: " + h.name + " is left where it is: no direction helped these sites from here before."); continue; }
                    _exposeExtra.TryGetValue(h, out float extra);
                    float budget = ExposeMaxExtra - extra;
                    if (budget < SearchMoved) { if (round == 0) Debug.Log("[Surgeo] Lap expose search: " + h.name + " has drawn its " + (ExposeMaxExtra * 1000f).ToString("0") + " mm more already; left where it is."); continue; }
                    bool movedAny = false, kept = false;
                    var dirs = SearchDirs(h, la, lb);
                    for (int k = 0; k < dirs.Count && !kept; k++)
                    {
                        var (d, name) = dirs[k];
                        float step = Mathf.Min(SearchStep, budget);
                        Vector3 t0 = h.Tip.position;
                        Vector3 g0 = ExposeGripCentre(h, out int pts);
                        yield return ExposeMove(h, h.Port, t0 + d * step, 0.6f, "exposure search, " + name);
                        float got = Vector3.Distance(h.Tip.position, t0);
                        if (got < SearchMoved)
                        {
                            Debug.Log("[Surgeo] Lap expose search: " + h.name + " try " + (k + 1) + " (" + name + ": " + SearchWords(d, Cranial, PatientLeft, Anterior) + "): the jaws went " + (got * 1000f).ToString("0.0") + " of " + (step * 1000f).ToString("0.0") + " mm; it cannot move that way, dropped.");
                            if (got > 0.0002f) yield return ExposeMove(h, h.Port, t0, 0.4f, "exposure search, back");
                            continue;
                        }
                        movedAny = true;
                        yield return Wait(0.3f);
                        yield return ApFresh();
                        Vector3 tipMove = h.Tip.position - t0;
                        float followed = pts > 0 ? Vector3.Dot(ExposeGripCentre(h, out _) - g0, tipMove.normalized) : float.NaN;
                        float now = ApMeasure(sites, out int bNow, out Vector3 na, out Vector3 nb, out string nWorst);
                        // Never increase the number of blocked sites for a shorter line.
                        bool keep = bNow == 0 || (bNow <= blocked && now <= baseNow - SearchGain);
                        Debug.Log("[Surgeo] Lap expose search: " + h.name + " try " + (k + 1) + " (" + name + ": " + SearchWords(d, Cranial, PatientLeft, Anterior) + "): the jaws went " + (got * 1000f).ToString("0.0") + " of " + (step * 1000f).ToString("0.0") + " mm" +
                                  (float.IsNaN(followed) ? "" : ", the held tissue followed " + (followed * 1000f).ToString("0.0") + " mm") + "; blocked sites " + bNow + ", combined obstruction " + (baseNow * 1000f).ToString("0") + " -> " + (now * 1000f).ToString("0") + " mm" +
                                  (nWorst != null ? " (worst " + nWorst + ")" : "") + ": " + (keep ? "KEPT." : "no better, backed out."));
                        if (keep)
                        {
                            kept = gained = true;
                            _exposeExtra[h] = extra + got;
                            _exposeTravel.TryGetValue(h, out float tr);
                            _exposeTravel[h] = tr + got;
                            _searchLastDir[h] = d;
                            baseNow = now; blocked = bNow; la = na; lb = nb;
                            if (bNow == 0) { _searchClear = true; Debug.Log("[Surgeo] Lap expose search: " + when + ": every site clear after " + ExposeTravelWords() + "."); yield break; }
                        }
                        else
                        {
                            yield return ExposeMove(h, h.Port, t0, 0.6f, "exposure search, back");
                            if (_searchLastDir.TryGetValue(h, out Vector3 ld) && Vector3.Dot(ld, d) > 0.85f) _searchLastDir.Remove(h);
                        }
                    }
                    if (!kept)
                    {
                        _searchStuck[h] = (h.Tip.position, centroid);
                        Debug.Log("[Surgeo] Lap expose search: " + h.name + (movedAny ? ": no direction tried made the lines clearer; stopped." : ": it could not move in any direction tried; stopped."));
                    }
                }
                if (!gained) break;
            }
            float end = ApMeasure(sites, out int bEnd, out _, out _, out string eWorst);
            _searchClear = bEnd == 0;
            Debug.Log("[Surgeo] Lap expose search: " + when + ": " + (bEnd == 0 ? "every site clear" : bEnd + " of " + sites.Count + " sites still blocked (worst " + eWorst + ")") + "; tissue on the blocked lines " + (base0 * 1000f).ToString("0") + " -> " + (end * 1000f).ToString("0") + " mm after " + ExposeTravelWords() + ".");
            if (bEnd > 0)
                foreach (ApSite s in sites)
                {
                    var per = new StringBuilder();
                    ApSiteNow(s, out Trocar cp, out _, out _, per);
                    if (cp == null) Debug.LogWarning("[Surgeo] Lap expose search: still blocked " + when + ": " + s.Label + " (" + s.Tool.name + "): " + per + ".");
                }
        }

        /// <summary>ExposeCheck with the search on: the sites of the acts searched for.</summary>
        IEnumerator ExposeSearchActs(List<ProcedureAction> acts, string when)
        {
            yield return ExposeSearch(ApSites(acts), when);
        }

        /// <summary>ExposeOpenWay with the search on: the way from the tool's port to its goal.</summary>
        IEnumerator ExposeSearchWay(LapInstrument inst, Vector3 to)
        {
            int organ = -1;
            if (_sgTargetTool == inst) organ = _sgTargetOrgan;
            var site = new ApSite { Label = inst.name + "'s goal", At = () => to, Tool = inst, Organ = organ, TipPast = HookTraceOn && inst.Tool == LapTool.Hook ? 0f : ApTipPast };
            yield return ExposeSearch(new List<ApSite> { site }, "to open the way for " + inst.name);
        }

        // ------------------------------------------------------------------ (2) the approach to each site

        bool _apOk;
        float _apShare;
        Trocar _apPort;
        string _apWhy = "";

        /// <summary>
        /// Before a clip or tie share (shift true) or a division (shift false) at share of s: a clear whole-tool pose from a port the tool can
        /// use, the site shifted along s within its neighbours' midpoints; the exposure search when there is none, then once more. _apOk,
        /// _apShare, _apPort (the tool moved to it when it changed), _apWhy (for NOT DONE).
        /// </summary>
        IEnumerator ApproachSite(ProcedureAction x, PlanStructure s, LapInstrument tool, Trocar port, float share, bool shift)
        {
            _apOk = false; _apShare = share; _apPort = port; _apWhy = "";
            int organ = ApOrgan(s);
            float tipPast = shift ? ClipTipPast(tool, s) : ApTipPast;      // -surgeo-lap-jaws-true: a clip or tie share's pose as WorldClip takes it (Uncover.cs)
            float lo = share, hi = share, step = 0f;
            if (shift && s.Line != null && s.Line.Length >= 2)
            {
                WorldClipBounds(s, share, out lo, out hi);
                float lineLen = Mathf.Max(1e-4f, Length(s.Line)), span = Mathf.Max(1e-3f, Mathf.Abs(s.To - s.From));
                step = ApStep / (lineLen * span);
            }
            int shifts = step > 0f ? Mathf.FloorToInt(ApproachShift / ApStep + 1e-3f) : 0;
            string label = s.Name + " " + x.Verb + " site at " + (share * 100f).ToString("0") + " %";
            for (int pass = 0; pass < 2; pass++)
            {
                yield return ApFresh();
                string first = null;
                int tried = 0;
                for (int k = 0; k <= shifts && !_apOk; k++)
                    for (int sg = (k == 0 ? 1 : -1); sg <= 1 && !_apOk; sg += 2)
                    {
                        float c = share + sg * k * step;
                        if (c < lo - 1e-5f || c > hi + 1e-5f || c < 0f || c > 1f) continue;
                        Vector3 at = WorldPlanNow(s, c, out _);
                        // its own port (the one chosen) first, then the others it can use
                        var order = new List<Trocar>();
                        if (port != null) order.Add(port);
                        foreach (Trocar p in WorkingPorts) if (p != null && p != port) order.Add(p);
                        var per = k == 0 ? new StringBuilder() : null;
                        foreach (Trocar p in order)
                        {
                            string no = ApUnusable(p, tool, at);
                            if (no != null) { per?.Append(per.Length > 0 ? "; " : "").Append(p.Label).Append(": ").Append(no); continue; }
                            tried++;
                            string block = ApPoseBlock(tool, p, at, organ, tipPast, out _);
                            per?.Append(per.Length > 0 ? "; " : "").Append(p.Label).Append(": ").Append(block ?? "clear");
                            if (block != null) continue;
                            _apOk = true; _apShare = c; _apPort = p;
                            Debug.Log("[Surgeo] Lap approach: " + label + " (" + tool.name + "): a clear whole-tool pose from " + p.Label + (k > 0 ? " with the site moved " + (k * ApStep * 1000f).ToString("0.0") + " mm along " + s.Name + " (to " + (c * 100f).ToString("0") + " %)" : "") +
                                      (pass > 0 ? ", after the exposure search" : "") + (p != port ? "; the tool changes port" : "") + ".");
                            break;
                        }
                        if (per != null) first = per.ToString();
                    }
                if (_apOk) break;
                string why = "no clear whole-tool pose from any port at the site or within " + (ApproachShift * 1000f).ToString("0") + " mm along it (" + tried + " poses tried); at the site: " + (first ?? "no port");
                if (pass == 0 && ExposeSearchOn && ExposeOn && ExposeHolders().Count > 0)
                {
                    Debug.Log("[Surgeo] Lap approach: " + label + " (" + tool.name + "): " + why + "; the exposure search for it.");
                    float sh0 = share;
                    yield return ExposeSearch(new List<ApSite> { new ApSite { Label = label, At = () => WorldPlanNow(s, sh0, out _), Tool = tool, Organ = organ, TipPast = tipPast } }, "before the " + x.Verb + " at " + (share * 100f).ToString("0") + " % on " + s.Name);
                    continue;
                }
                _apWhy = "no clear approach to the " + x.Verb + " site at " + (share * 100f).ToString("0") + " %" + (pass > 0 ? " after the exposure search" : "") + ": " + why;
                Debug.LogWarning("[Surgeo] Lap approach: " + label + " (" + tool.name + "): " + why + (pass > 0 ? ", after the exposure search" : "") + "; NOT DONE, the tool does not move into tissue.");
                yield break;
            }
            if (_apOk && _apPort != null && tool.Port != _apPort)
            {
                if (tool.Port != null) yield return Withdraw(tool, 1.4f);
                yield return PlanPortIn(_apPort);
                yield return InsertInto(tool, _apPort, 0.05f, 2.2f);
            }
        }

        // ------------------------------------------------------------------ (3) the clip closes only in view

        bool _clipSeen = true;
        string _clipSeenWhy = "";
        bool _clipSeenNote;

        /// <summary>" (not seen by the scope: ...)" for the plan's NOT DONE line after a clip was refused here; "" otherwise and when off.</summary>
        string ClipSeenTakeNote()
        {
            if (!ClipSeenOn || !_clipSeenNote) return "";
            _clipSeenNote = false;
            return " (not seen by the scope: " + _clipSeenWhy + ")";
        }

        /// <summary>The jaws' far end and the place the clip closes on, from the scope now: null when both are seen, else why not.</summary>
        string ClipSeenTest(LapInstrument applier, Vector3 centre, int organ)
        {
            DissectWorld w = DissectWorld.Instance;
            if (w == null) return "no world";
            if (!w.SeenNow(applier, w.SeenJawEnd(applier), -1, 0.003f, out string j)) return "the jaws: " + j;
            if (!w.SeenNow(applier, centre, organ, 0.003f, out string t)) return "the place it closes on: " + t;
            return null;
        }

        /// <summary>Other lens places for the jaws at the point (as JawsPick: the camera port's reach, the oblique view), whose lines to the jaws and to the place are clear by the same test; up to max, apart.</summary>
        List<Vector3> ClipSeenLenses(LapInstrument applier, Vector3 jaws, Vector3 centre, int organ, int max)
        {
            var got = new List<Vector3>();
            DissectWorld w = DissectWorld.Instance;
            if (w == null || Director == null || CameraPort == null || Director.Endoscope == null || Director.Endoscope.Tip == null) return got;
            Vector3 pivot = CameraPort.transform.position, inward = Director.Inward(Director.CameraPortSite), cur = Director.Endoscope.Tip.position;
            float viewAngle = Director.Endoscope.ViewAngle;
            Vector3 jawEnd = w.SeenJawEnd(applier);
            Vector3 a1 = Vector3.Cross(inward, Mathf.Abs(inward.y) < 0.9f ? Vector3.up : Vector3.right).normalized, a2 = Vector3.Cross(inward, a1);
            var cands = new List<(Vector3 l, float score, float d)>();
            for (float tilt = 0f; tilt <= Director.MaxShaftAngle + 1e-3f; tilt += 5f)
            {
                int az = tilt < 1f ? 1 : 24;
                for (int k = 0; k < az; k++)
                {
                    float ang = k * 2f * Mathf.PI / az;
                    Vector3 dir = (inward * Mathf.Cos(tilt * Mathf.Deg2Rad) + (a1 * Mathf.Cos(ang) + a2 * Mathf.Sin(ang)) * Mathf.Sin(tilt * Mathf.Deg2Rad)).normalized;
                    for (float ins = JawsMinInside(dir, inward); ins <= Director.MaxInside + 1e-4f; ins += 0.004f)
                    {
                        Vector3 l = pivot + dir * ins, to = jaws - l;
                        float d = to.magnitude;
                        if (d < JawsMin || d > JawsBack || (l - cur).magnitude < 0.006f) continue;
                        float th = Vector3.Angle(dir, to);
                        if (Mathf.Abs(th - viewAngle) > 22f) continue;
                        float score = (d >= JawsNear && d <= JawsFar ? 0f : 1f + (d < JawsNear ? JawsNear - d : d - JawsFar) / 0.01f) + 0.05f * Mathf.Abs(th - viewAngle) + 0.25f * (l - cur).magnitude / 0.02f;
                        cands.Add((l, score, d));
                    }
                }
            }
            cands.Sort((p, q) => p.score.CompareTo(q.score));
            int screened = 0, deep = 0;
            foreach (var c in cands)
            {
                if (got.Count >= max || screened >= 200 || deep >= 12) break;
                bool apart = true;
                foreach (Vector3 g in got) if ((g - c.l).magnitude < 0.008f) { apart = false; break; }
                if (!apart) continue;
                screened++;
                if (JawsLensClear(c.l) < JawsLensMin) continue;
                if (JawsSight(c.l, jaws, true, out _, out _) >= 0f) continue;      // the fast line test first (the director's own reading)
                deep++;
                if (!w.SeenFrom(c.l, jawEnd, applier, -1, 0.003f, out _) || !w.SeenFrom(c.l, centre, applier, organ, 0.003f, out _)) continue;
                got.Add(c.l);
            }
            return got;
        }

        /// <summary>
        /// Before a clip closes (the jaws at the vessel): both seen? Else, with the jaws window open (-surgeo-lap-aim-jaws), up to ClipSeenTries
        /// other lens places, the scope moved to each and tested with its camera. _clipSeen, _clipSeenWhy.
        /// </summary>
        IEnumerator ClipSeenGate(LapInstrument applier, Vector3 centre, ITissue tissue, string what)
        {
            _clipSeen = true; _clipSeenWhy = "";
            DissectWorld w = DissectWorld.Instance;
            if (w == null || applier == null || applier.Tip == null) yield break;
            int organ = w.OrganOf(tissue);
            yield return ApFresh();
            string why = ClipSeenTest(applier, centre, organ);
            if (why == null) { Debug.Log("[Surgeo] Lap clip-seen: " + what + ": the jaws and the place are seen by the scope; the clip closes."); yield break; }
            Debug.Log("[Surgeo] Lap clip-seen: " + what + ": not seen (" + why + ")" + (AimJawsOn && _jawsOn ? "; other lens places are looked for." : "."));
            if (AimJawsOn && _jawsOn && Director != null)
            {
                Vector3 jaws = applier.Tip.position;
                List<Vector3> lenses = ClipSeenLenses(applier, jaws, centre, organ, ClipSeenTries);
                if (lenses.Count == 0) Debug.Log("[Surgeo] Lap clip-seen: " + what + ": no other lens place the camera port reaches has clear lines to the jaws and the place.");
                for (int i = 0; i < lenses.Count; i++)
                {
                    Vector3 l = lenses[i];
                    _jawsLens = l;
                    Director.ForceLens(l);
                    Scope(jaws, Mathf.Max(0.02f, (l - jaws).magnitude));
                    yield return JawsSettle(2f);
                    yield return ApFresh();
                    why = ClipSeenTest(applier, centre, organ);
                    Debug.Log("[Surgeo] Lap clip-seen: " + what + ": lens place " + (i + 1) + " of " + lenses.Count + ", " + ((l - jaws).magnitude * 1000f).ToString("0") + " mm from the jaws (the lens " +
                              ((Director.Endoscope.Tip.position - l).magnitude * 1000f).ToString("0") + " mm from it): " + (why == null ? "seen." : "not seen (" + why + ")."));
                    if (why == null) break;
                }
            }
            _clipSeen = why == null;
            _clipSeenWhy = why ?? "";
            if (!_clipSeen)
            {
                _clipSeenNote = true;
                Debug.LogWarning("[Surgeo] Lap clip-seen: " + what + ": NOT closed: the scope does not see " + why + ".");
            }
        }

        /// <summary>The plan gave up on an action (PlanFail): a clip or cut is counted for the self-check (w) as not done (with the tool checks on).</summary>
        void ClipSeenNoteFail(ProcedureAction x, string why)
        {
            if (!ClipSeenOn || x == null) return;
            string action = x.Verb == "clip" || x.Verb == "ligate" ? "clip" : x.Verb == "divide" || x.Verb == "divide_sheet" ? "cut" : null;
            if (action == null) return;
            DissectWorld w = DissectWorld.Instance;
            if (w == null) return;
            PlanStructure s = string.IsNullOrEmpty(x.Structure) ? null : PlanFindOf(x.Structure);
            LapInstrument tool = string.IsNullOrEmpty(x.Tool) ? null : PlanToolOf(x.Tool);
            Vector3 at = Vector3.zero;
            if (s != null && s.Line != null && s.Line.Length >= 2 && (s.World != null || s.Soft != null)) at =PlanNow(s, x.Shares != null && x.Shares.Length > 0 ? x.Shares[0] : x.Share, out _);
            w.NoteActionNotDone(action, at, ApOrgan(s), tool != null ? tool.name : null, why);
        }
    }
}
