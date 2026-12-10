using System;
using System.Collections;
using System.Collections.Generic;
using UnityEngine;
using Surgeo.Core;
using Surgeo.Core.Tissue;
using Surgeo.Runtime;

namespace Surgeo.Demo
{
    /// <summary>
    /// "-surgeo-lap-expose 1" (default off): the graspers expose the field before the work, as a surgeon does.
    /// In run I5 the fundus grasper stopped 24 of the 37 mm asked (its jaws met the static anatomy that is not particles:
    /// with the world on HeldMarch stops jaws that would enter it, and the slide along it is only tried below 60 % of the
    /// move), the pouch grasper took hold wherever it closed (the world's pick of particles within 4 mm of the tip is not
    /// read back, so "holds" was logged with no check that anything was taken), and the clip applier, the hook and the
    /// scissors came in through 24 to 33 mm of gall bladder or liver from the one port left to them.
    /// With the switch on:
    ///  1. a holding grasper's move (the description's retract, and the rounds below) slides along the static anatomy that
    ///     stops it, up to 4 times, instead of stopping (HeldMarch is the same test; the stop is only turned into a slide);
    ///  2. a grasp on a tissue the world holds picks, among its surface points near the asked place, those whose straight
    ///     shaft from the port passes least tissue, closes there, counts the tissue's surface points within the grasp's
    ///     reach of the jaws and tries the next point when there are too few (at most 4 tries);
    ///  3. after the last retract before the closures (for the clip and tie sites), and before each clip, tie or division
    ///     (for its own sites), the straight shafts from the working ports the tool can use to the sites (their last 10 mm
    ///     not counted) are measured against the particles (as the port choice does) and the static organs; while every
    ///     usable port is blocked, each holding grasper draws 5 mm more (its own retract direction and away from the
    ///     blocked line), at most 4 rounds a check and ExposeMaxExtra (25 mm, -surgeo-lap-expose-max-mm) each in all.
    /// Generic: roles come from the description (its grasps, retracts and work verbs), never from organ or step names.
    /// Logs start with "[Surgeo] Lap expose".
    /// </summary>
    public abstract partial class LapSurgeonBase
    {
        static readonly bool ExposeOn = Arg1("-surgeo-lap-expose");
        static readonly float ExposeMaxExtra = ArgN("-surgeo-lap-expose-max-mm") > 0f ? ArgN("-surgeo-lap-expose-max-mm") * 0.001f : 0.025f;
        const float ExposeStep = 0.005f;        // each round's extra draw (m)
        const int ExposeRounds = 4;             // rounds per check
        const float ExposeClearMm = 0.004f;     // a line is clear with at most this much tissue on it (PlanPort's limit)
        const float ExposeSpare = 0.010f;       // the line's last part not counted (the work's own tissue round the site)
        const int ExposeGripMin = 3;            // surface points within the grasp's reach for a real grip
        const int ExposeSlides = 4;

        bool _exposeAnnounced;
        readonly Dictionary<LapInstrument, Vector3> _exposeDir = new Dictionary<LapInstrument, Vector3>();
        readonly Dictionary<LapInstrument, float> _exposeTravel = new Dictionary<LapInstrument, float>();
        readonly Dictionary<LapInstrument, float> _exposeExtra = new Dictionary<LapInstrument, float>();
        readonly Dictionary<LapInstrument, (ITissue t, List<int> idx)> _exposeGrip = new Dictionary<LapInstrument, (ITissue, List<int>)>();
        readonly List<(Vector3 p, float need)> _exposeLookBase = new List<(Vector3, float)>(256);

        static bool ExposeClosure(ProcedureAction x) => x != null && (x.Verb == "clip" || x.Verb == "ligate");
        static bool ExposeWork(ProcedureAction x) => x != null && (x.Verb == "clip" || x.Verb == "ligate" || x.Verb == "divide" || x.Verb == "divide_sheet");

        static float ExposeGraspReach(float grab)
        {
            string v = SurgeoCommandLine.RawValue("-surgeo-dissect-world-grasp");
            float max = !string.IsNullOrEmpty(v) && !v.StartsWith("-") && float.TryParse(v, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out float f) && f > 0f ? f * 0.001f : 0.004f;
            return Mathf.Min(grab, max);
        }

        // ------------------------------------------------------------------ hooks (RunPlan, the retract verb, the world's grasp)

        /// <summary>Before an action of the description: the switch's line once; before work, the exposure check for its sites.</summary>
        IEnumerator ExposeBefore(ProcedureAction x)
        {
            if (!_exposeAnnounced)
            {
                _exposeAnnounced = true;
                Debug.Log("[Surgeo] Lap expose: on (-surgeo-lap-expose 1): holding graspers slide along the static anatomy instead of stopping; world grasps pick a point their port reaches clear and check the grip (at least " + ExposeGripMin
                          + " surface points within the grasp's reach); after the last retract before the clips and before each clip, tie or division the lines from the working ports to its sites are measured and the holders draw "
                          + (ExposeStep * 1000f).ToString("0") + " mm more a round (at most " + ExposeRounds + " rounds, " + (ExposeMaxExtra * 1000f).ToString("0") + " mm more each in all).");
            }
            // With -surgeo-lap-tool-solid too: a tool held back for want of a clear way asks the holders to open it.
            if (SolidOpenWay == null) SolidOpenWay = ExposeOpenWay;
            if (!ExposeWork(x) || ExposeHolders().Count == 0) yield break;
            yield return ExposeCheck(new List<ProcedureAction> { x }, "before " + x.Verb + " on " + x.Structure);
        }

        /// <summary>
        /// SolidOpenWay (-surgeo-lap-tool-solid with -surgeo-lap-expose): a tool waiting for a clear way from its port to
        /// a goal; each holder (not the tool itself) draws one ExposeStep more, away from that line, within ExposeMaxExtra.
        /// </summary>
        IEnumerator ExposeOpenWay(LapInstrument inst, Vector3 to)
        {
            if (inst == null || inst.Port == null) yield break;
            if (ExposeSearchOn) { yield return ExposeSearchWay(inst, to); yield break; }      // -surgeo-lap-expose-search 1 (LapSurgeonBase.Approach.cs)
            Vector3 a = inst.Port.transform.position;
            foreach (LapInstrument h in ExposeHolders())
            {
                if (h == null || h == inst || h.Port == null) continue;
                _exposeExtra.TryGetValue(h, out float e);
                float step = Mathf.Min(ExposeStep, ExposeMaxExtra - e);
                if (step < 0.001f) continue;
                Vector3 d = ExposeDir(h, a, to);
                if (d.sqrMagnitude < 0.5f) continue;
                Vector3 t0 = h.Tip.position;
                yield return ExposeMove(h, h.Port, t0 + d * step, 0.8f, "opening the way for " + inst.name);
                float got = Vector3.Distance(h.Tip.position, t0);
                _exposeExtra[h] = e + got;
                _exposeTravel.TryGetValue(h, out float tr);
                _exposeTravel[h] = tr + got;
                Debug.Log("[Surgeo] Lap expose: " + h.name + " drew " + (got * 1000f).ToString("0.0") + " of " + (step * 1000f).ToString("0.0") + " mm more to open the way for " + inst.name + " (tool-solid wait).");
            }
        }

        /// <summary>After an action: after the last retract before the closures (no grasp or retract between), the exposure check for the closures' sites (clips, ties) while the holders hold.</summary>
        IEnumerator ExposeAfter(ProcedureAction x)
        {
            if (x == null || x.Verb != "retract") yield break;
            int i = _planFlat.IndexOf(x);
            if (i < 0) yield break;
            int first = -1;
            for (int j = i + 1; j < _planFlat.Count; j++)
            {
                ProcedureAction y = _planFlat[j];
                if (y.Verb == "grasp" || y.Verb == "retract") yield break;
                if (ExposeClosure(y)) { first = j; break; }
            }
            if (first < 0) yield break;
            List<LapInstrument> holders = ExposeHolders();
            var acts = new List<ProcedureAction>();
            for (int j = first; j < _planFlat.Count; j++)
            {
                ProcedureAction y = _planFlat[j];
                if (y.Verb == "bag") break;
                if (y.Verb == "release") { LapInstrument r = PlanToolOf(y.Tool); if (r != null && holders.Contains(r)) break; }
                if (ExposeClosure(y)) acts.Add(y);
            }
            yield return ExposeCheck(acts, "after the retraction in '" + Phase + "'");
        }

        /// <summary>The retract verb's move (switch on): the holder slides along the static anatomy; its direction and travel are kept for the rounds; how far the tissue it holds followed is logged.</summary>
        IEnumerator ExposeRetract(LapInstrument tool, Vector3 move, float seconds)
        {
            if (tool == null || tool.Port == null) yield break;
            Vector3 tip0 = tool.Tip.position;
            if (move.sqrMagnitude > 1e-10f) _exposeDir[tool] = move.normalized;
            Vector3 held0 = ExposeGripCentre(tool, out int pts);
            yield return ExposeMove(tool, tool.Port, tip0 + move, seconds, "the description's retract");
            float went = Vector3.Distance(tool.Tip.position, tip0);
            _exposeTravel.TryGetValue(tool, out float tr);
            _exposeTravel[tool] = tr + went;
            if (pts > 0)
            {
                yield return Wait(0.3f);
                Vector3 held1 = ExposeGripCentre(tool, out _);
                Vector3 tipMove = tool.Tip.position - tip0;
                float along = tipMove.sqrMagnitude > 1e-10f ? Vector3.Dot(held1 - held0, tipMove.normalized) : 0f;
                Debug.Log("[Surgeo] Lap expose: " + tool.name + "'s held tissue (" + pts + " surface points by the jaws at the grasp) followed " + (along * 1000f).ToString("0.0") + " of the jaws' " + (tipMove.magnitude * 1000f).ToString("0.0") + " mm"
                          + (tipMove.magnitude > 0.003f && along < 0.5f * tipMove.magnitude ? ": a POOR GRIP (the tissue stayed behind)." : "."));
            }
        }

        /// <summary>The mean place now of the surface points the instrument's grasp had within reach (0 points: none recorded).</summary>
        Vector3 ExposeGripCentre(LapInstrument tool, out int count)
        {
            count = 0;
            if (!WorldHolding(tool) || !_exposeGrip.TryGetValue(tool, out var g) || g.t == null || g.idx == null || g.idx.Count == 0) return Vector3.zero;
            Vector3 sum = Vector3.zero;
            foreach (int i in g.idx) if (i >= 0 && i < g.t.PointCount) { sum += g.t.PointNow(i); count++; }
            return count > 0 ? sum / count : Vector3.zero;
        }

        /// <summary>
        /// The world's grasp (switch on): candidate surface points of the tissue within 12 mm of the asked place (20 mm when
        /// none there has a clear shaft), best first by the tissue and static organ on their straight shaft and their
        /// distance from the asked place; the jaws close on one, the tissue's surface points within the grasp's reach are
        /// counted, and with too few the jaws open, back off and try the next (at most 4, 5 mm apart).
        /// </summary>
        IEnumerator ExposeWorldGrasp(ProcedureAction x, PlanStructure s, LapInstrument tool, Trocar port, Vector3 c)
        {
            ITissue t = s.World;
            Vector3 pivot = port.transform.position;
            float reach = ExposeGraspReach(s.GrabRadius);
            var cands = new List<(Vector3 p, float score, float inMm, string organ, float statMm, string statOrgan)>();
            foreach (float radius in new[] { 0.012f, 0.020f })
            {
                cands.Clear();
                int near = 0;
                for (int i = 0; i < t.PointCount; i++) if ((t.PointNow(i) - c).sqrMagnitude <= radius * radius) near++;
                int stride = Mathf.Max(1, Mathf.CeilToInt(near / 80f)), seen = 0;
                for (int i = 0; i < t.PointCount; i++)
                {
                    Vector3 p = t.PointNow(i);
                    if ((p - c).sqrMagnitude > radius * radius) continue;
                    if (seen++ % stride != 0) continue;
                    Vector3 toPort = (pivot - p).normalized;
                    float inM = WorldShaftIn(pivot, p + toPort * 0.002f, 0.003f, tool.ShaftRadius, out string organ);
                    float st = ExposeStaticIn(pivot, p, 0.004f, out string stOrgan);
                    cands.Add((p, inM + 2f * st + 0.25f * Vector3.Distance(p, c), inM, organ, st, stOrgan));
                }
                bool anyClear = false;
                foreach (var k in cands) if (k.inMm <= ExposeClearMm && k.statMm <= ExposeClearMm) { anyClear = true; break; }
                if (anyClear) break;
            }
            cands.Sort((a, b) => a.score.CompareTo(b.score));
            var tries = new List<(Vector3 p, float score, float inMm, string organ, float statMm, string statOrgan)>();
            foreach (var k in cands)
            {
                bool apart = true;
                foreach (var q in tries) if ((q.p - k.p).sqrMagnitude < 0.005f * 0.005f) { apart = false; break; }
                if (apart) tries.Add(k);
                if (tries.Count >= 4) break;
            }
            if (tries.Count == 0) tries.Add((c, 0f, 0f, "", 0f, ""));
            Debug.Log("[Surgeo] Lap expose: " + tool.name + " grasp on " + s.Name + " from " + port.Label + ": " + cands.Count + " surface points looked at near the asked place; tries: " + string.Join("; ", tries.ConvertAll(k =>
                (Vector3.Distance(k.p, c) * 1000f).ToString("0") + " mm off, shaft " + (k.inMm > ExposeClearMm ? (k.inMm * 1000f).ToString("0") + " mm in " + k.organ : "clear of particles") + (k.statMm > ExposeClearMm ? ", " + (k.statMm * 1000f).ToString("0") + " mm in " + k.statOrgan : ""))) + ".");
            bool held = false;
            for (int k = 0; k < tries.Count; k++)
            {
                Vector3 p = tries[k].p;
                Vector3 toPort = (pivot - p).normalized;
                yield return Jaws(tool, 1f, 0.3f);
                yield return MoveTip(tool, port, p + toPort * 0.004f, 1.6f);
                // the place again, as the tissue lies now (it moves while the jaws come in): the surface point nearest the first
                p = ExposeNearestPoint(t, p, 0.006f, p);
                yield return MoveTip(tool, port, p - toPort * 0.001f, 0.8f);
                yield return Jaws(tool, 0.15f, 0.3f);
                Vector3 tip = tool.Tip.position;
                var idx = new List<int>();
                float gap = float.MaxValue;
                for (int i = 0; i < t.PointCount; i++)
                {
                    float d = Vector3.Distance(t.PointNow(i), tip);
                    gap = Mathf.Min(gap, d);
                    if (d <= reach) idx.Add(i);
                }
                bool last = k == tries.Count - 1;
                bool good = idx.Count >= ExposeGripMin;
                Debug.Log("[Surgeo] Lap expose: " + tool.name + " grasp try " + (k + 1) + " of " + tries.Count + " on " + s.Name + ": the jaws closed " + (gap * 1000f).ToString("0.0") + " mm from its surface, " + idx.Count + " surface points within the grasp's reach "
                          + (reach * 1000f).ToString("0.0") + " mm" + (good ? ": taken." : last ? ": too few, the last try, taken all the same." : ": too few, the next point."));
                if (good || last)
                {
                    // -surgeo-lap-grasp-verify 1 (LapSurgeonBase.GraspVerify.cs): the last try is not taken "all the same"
                    if (GraspVerifyOn && GraspVerifyRefuses(x, s, tool, idx.Count, gap, reach, Mathf.Max(GraspVerifyPoints, ExposeGripMin), "try " + (k + 1) + " of " + tries.Count)) { yield return GraspVerifyLetGo(tool); yield break; }
                    held = t.Grasp(tip, s.GrabRadius, PlanOwner(tool), tool.Tip);
                    if (held) { _worldHeld[tool] = s; _exposeGrip[tool] = (t, idx); }
                    if (GraspVerifyOn) { yield return GraspVerifyHeld(x, s, tool, idx, reach); if (!_gvOk) yield break; }
                    break;
                }
                yield return Jaws(tool, 1f, 0.2f);
                yield return MoveTip(tool, port, p + toPort * 0.006f, 0.6f);
            }
            Debug.Log("[Surgeo] Plan (world): " + tool.name + (held ? " holds " : " could not hold ") + s.Name + " within " + (s.GrabRadius * 1000f).ToString("0.0") + " mm of its tip.");
            yield return Wait(0.3f);
        }

        static Vector3 ExposeNearestPoint(ITissue t, Vector3 at, float within, Vector3 fallback)
        {
            float best = within * within;
            Vector3 got = fallback;
            for (int i = 0; i < t.PointCount; i++) { Vector3 p = t.PointNow(i); float d = (p - at).sqrMagnitude; if (d < best) { best = d; got = p; } }
            return got;
        }

        // ------------------------------------------------------------------ the holders' moves: slide along the static anatomy

        /// <summary>The instrument's tip to the point: one holding tissue slides along the static anatomy that stops it (ExposeSlideWay); one that holds nothing moves as MoveTip.</summary>
        IEnumerator ExposeMove(LapInstrument inst, Trocar port, Vector3 to, float seconds, string what)
        {
            if (inst == null || port == null || inst.Tip == null) yield break;
            if (!HoldsAnything(inst)) { yield return MoveTip(inst, port, to, seconds); yield break; }
            Vector3 from = inst.Tip.position;
            List<Vector3> way = ExposeSlideWay(inst, from, OutOfStatic(inst, port, to), what);
            if (way.Count == 0) yield break;
            way[way.Count - 1] = SoftClearGoal(inst, port, way[way.Count - 1]);
            Func<Vector3, Vector3> guard = SoftGuard(inst, port, from);
            yield return Tween(way.Count > 1 ? seconds * 1.15f : seconds, u => Through(inst, port, guard(Along(from, way, u)), 0f));
        }

        /// <summary>
        /// The way (points after from) of jaws that hold tissue from from towards to: HeldMarch's test (the jaws and the held
        /// points into the static anatomy that is not particles); where it stops them, the rest of the move goes on along
        /// that surface (its part into it taken out, as long as the rest was, 1 mm off it), at most ExposeSlides times, and
        /// only while it still goes the way asked. Empty when the jaws cannot move at all.
        /// </summary>
        List<Vector3> ExposeSlideWay(LapInstrument inst, Vector3 from, Vector3 to, string what)
        {
            var way = new List<Vector3>();
            ScopeClearance clear = Director != null ? Director.Clearance : null;
            Vector3 total = to - from;
            float asked = total.magnitude;
            if (clear == null || !clear.GasKnown || asked < 1e-4f) { way.Add(to); return way; }
            float need = Mathf.Min(JawsClearance, clear.ToolClearance(from, 0.03f, false));
            HeldPoints(inst, _heldPts);
            int stride = Mathf.Max(1, Mathf.CeilToInt(_heldPts.Count / 200f));
            _exposeLookBase.Clear();
            for (int j = 0; j < _heldPts.Count; j += stride)
            {
                Vector3 p = _heldPts[j];
                if (clear.Where(p) == 2) continue;
                _exposeLookBase.Add((p, Mathf.Min(HeldTissueClearance, clear.ToolClearance(p, 0.03f, false))));
            }
            Vector3 cur = from, remaining = total;
            float firstStop = -1f, along = 0f;
            int slides = 0;
            string stopWhy = null, stopWhat = null;
            for (int seg = 0; seg <= ExposeSlides && remaining.sqrMagnitude > 1e-6f; seg++)
            {
                _heldLook.Clear();
                foreach (var (p, n) in _exposeLookBase) _heldLook.Add((p + (cur - from), n));
                Vector3 goal = cur + remaining;
                Vector3 stop = HeldMarch(clear, cur, goal, need, out string why, out Vector3 blockedAt);
                if (why == null) { way.Add(goal); cur = goal; break; }
                if (firstStop < 0f) firstStop = Vector3.Dot(stop - from, total / asked);
                if (stopWhy == null) { stopWhy = why; string o = clear.OrganAt(blockedAt); stopWhat = o.Length > 0 ? o : "the lining (the wall behind it)"; }
                if ((stop - cur).sqrMagnitude > 1e-6f) way.Add(stop);
                cur = stop;
                if (seg == ExposeSlides) break;
                Vector3 rest = goal - stop;
                Vector3 nrm = StaticNormal(clear, blockedAt);
                if (nrm.sqrMagnitude < 0.5f) break;
                float into = Vector3.Dot(rest, nrm);
                Vector3 slide = into < 0f ? rest - nrm * into : rest;
                if (slide.sqrMagnitude < 1e-6f || Vector3.Dot(slide, total) <= 0f) break;
                remaining = slide.normalized * rest.magnitude + nrm * 0.001f;
                slides++;
            }
            along = Vector3.Dot(cur - from, total / asked);
            if (stopWhy != null)
                Debug.Log("[Surgeo] Lap expose: " + inst.name + " (" + what + ", " + (asked * 1000f).ToString("0") + " mm asked) met " + stopWhat + " after " + (Mathf.Max(0f, firstStop) * 1000f).ToString("0") + " mm (" + stopWhy + "); "
                          + (slides > 0 ? "slid along it " + slides + " time" + (slides > 1 ? "s" : "") + ": " : "no way along it: ") + (along * 1000f).ToString("0") + " mm the way asked, " + (Vector3.Distance(cur, from) * 1000f).ToString("0") + " mm in all.");
            if (way.Count == 0) way.Add(from);
            return way;
        }

        // ------------------------------------------------------------------ the exposure check

        /// <summary>The instruments in a port that hold tissue now.</summary>
        List<LapInstrument> ExposeHolders()
        {
            var list = new List<LapInstrument>();
            foreach (LapInstrument i in Tools) if (i != null && i.Port != null && i.Tip != null && HoldsAnything(i)) list.Add(i);
            return list;
        }

        /// <summary>The work's sites (where the tissue lies now, re-read each round) with the tool that works there.</summary>
        List<(string label, Func<Vector3> at, LapInstrument tool)> ExposeSites(List<ProcedureAction> acts)
        {
            var sites = new List<(string, Func<Vector3>, LapInstrument)>();
            foreach (ProcedureAction x in acts)
            {
                PlanStructure s = string.IsNullOrEmpty(x.Structure) ? null : PlanFindOf(x.Structure);
                LapInstrument tool = string.IsNullOrEmpty(x.Tool) ? null : PlanToolOf(x.Tool);
                if (s == null || tool == null) continue;
                if ((x.Verb == "clip" || x.Verb == "ligate") && x.Shares != null)
                    foreach (float share in x.Shares) { float sh = share; sites.Add((x.Structure + " " + x.Verb + " site at " + (sh * 100f).ToString("0") + " %", () => PlanNow(s, sh, out _), tool)); }
                else if (x.Verb == "divide")
                    sites.Add((x.Structure + " divide site at " + (x.Share * 100f).ToString("0") + " %", () => PlanNow(s, x.Share, out _), tool));
                else if (x.Verb == "dissect_off" && s.Line != null && s.Line.Length > 0)      // only port siting asks for these (PortSiteWork); as PlanWorkPlaces: its start and 4 points on to ShareTo
                    for (int k = 0; k <= 4; k++) { float sh = Mathf.Lerp(x.Share, x.ShareTo, k / 4f); sites.Add((x.Structure + " bed point at " + (sh * 100f).ToString("0") + " %", () => PlanNow(s, sh, out _), tool)); }
                else if (x.Verb == "divide_sheet" && s.Lines.TryGetValue(x.Line, out Vector3[] pts) && pts.Length > 0)
                {
                    int n = Mathf.Min(3, pts.Length);
                    for (int k = 0; k < n; k++)
                    {
                        Vector3 rest = W(pts[n > 1 ? k * (pts.Length - 1) / (n - 1) : 0]);
                        SoftBodyObject body = s.Soft;
                        Func<Vector3> at;
                        if (s.World != null) at = () => s.World.Now(rest, 0.004f);
                        else if (body != null) at = () => CurrentNear(body, rest, 0.003f);
                        else at = () => rest;
                        sites.Add((x.Structure + " '" + x.Line + "' point " + (k + 1) + " of " + n, at, tool));
                    }
                }
            }
            return sites;
        }

        /// <summary>Null when the tool can come in through the port to the place; else why not (a holder in it, too narrow, too far).</summary>
        string ExposeUnusable(Trocar p, LapInstrument tool, Vector3 at)
        {
            foreach (LapInstrument i in Tools) if (i != null && i != tool && i.Port == p && HoldsAnything(i)) return "held by " + i.name;
            if (!PlanFits(tool, p)) return "too narrow";
            if (Vector3.Distance(p.transform.position, at) > tool.TipDistance - 0.02f) return "too far";
            return null;
        }

        /// <summary>
        /// The tissue (m) on the straight shaft from the port's pivot to the place, its last ExposeSpare not counted: the
        /// particles (WorldShaftIn, the shaft's radius, as the port choice counts them) and the static organs that are not
        /// particles (the clearance field). desc says what and how much.
        /// </summary>
        float ExposeLine(Trocar p, Vector3 at, float radius, out string desc)
        {
            Vector3 pivot = p.transform.position;
            float inM = WorldShaftIn(pivot, at, ExposeSpare, radius, out string organ);
            float st = ExposeStaticIn(pivot, at, ExposeSpare, out string stOrgan);
            if (inM <= ExposeClearMm && st <= ExposeClearMm) desc = "clear";
            else desc = (inM > ExposeClearMm ? (inM * 1000f).ToString("0") + " mm of " + (organ.Length > 0 ? organ : "particle tissue") : "")
                        + (inM > ExposeClearMm && st > ExposeClearMm ? " and " : "") + (st > ExposeClearMm ? (st * 1000f).ToString("0") + " mm of static " + stOrgan : "");
            return (inM > ExposeClearMm ? inM : 0f) + (st > ExposeClearMm ? st : 0f);
        }

        /// <summary>The length (m) of a straight shaft from a pivot to a place (its last spare not counted) inside static organs that are not particles, past its first point in the gas, and the organ most of it is in.</summary>
        float ExposeStaticIn(Vector3 pivot, Vector3 at, float spare, out string organ)
        {
            organ = "";
            ScopeClearance clear = Director != null ? Director.Clearance : null;
            if (clear == null || !clear.GasKnown) return 0f;
            Vector3 dir = at - pivot;
            float len = dir.magnitude - spare;
            if (len <= 0f) return 0f;
            dir.Normalize();
            bool inGas = false;
            float inside = 0f;
            int most = 0;
            var counts = new Dictionary<string, int>();
            for (float s = 0f; s < len; s += 0.002f)
            {
                Vector3 q = pivot + dir * s;
                int w = clear.Where(q);
                if (!inGas) { if (w == 0) inGas = true; continue; }
                if (w != 2) continue;
                string o = clear.OrganAt(q);
                if (o.Length == 0 || GhostAt(clear, q)) continue;
                inside += 0.002f;
                counts.TryGetValue(o, out int k);
                counts[o] = ++k;
                if (k > most) { most = k; organ = o; }
            }
            return inside;
        }

        /// <summary>Which way a holder draws to open a blocked line: its retract's direction and away from the line (each a unit), together.</summary>
        Vector3 ExposeDir(LapInstrument h, Vector3 a, Vector3 b)
        {
            Vector3 tip = h.Tip.position, ab = b - a;
            Vector3 away = Vector3.zero;
            if (ab.sqrMagnitude > 1e-10f)
            {
                float u = Mathf.Clamp01(Vector3.Dot(tip - a, ab) / ab.sqrMagnitude);
                away = Vector3.ProjectOnPlane(tip - (a + ab * u), ab.normalized);
                away = away.sqrMagnitude > 1e-10f ? away.normalized : Vector3.zero;
            }
            Vector3 r = _exposeDir.TryGetValue(h, out Vector3 r0) ? r0 : Vector3.zero;
            Vector3 d = r + away;
            if (d.sqrMagnitude < 0.09f) d = r.sqrMagnitude > 0.5f ? r : away;
            return d.sqrMagnitude > 1e-10f ? d.normalized : Vector3.zero;
        }

        /// <summary>"N mm lift / M mm pull": the holders' travel (the description's retracts and the rounds), the one drawn most cranially the lift.</summary>
        string ExposeTravelWords()
        {
            List<LapInstrument> holders = ExposeHolders();
            if (holders.Count == 0) return "no holder";
            LapInstrument lift = null;
            float up = float.MinValue;
            foreach (LapInstrument h in holders)
            {
                float c = _exposeDir.TryGetValue(h, out Vector3 d) ? Vector3.Dot(d, Cranial) : -1f;
                if (c > up) { up = c; lift = h; }
            }
            float liftMm = _exposeTravel.TryGetValue(lift, out float lt) ? lt : 0f, pullMm = 0f;
            var pulls = new List<string>();
            foreach (LapInstrument h in holders) if (h != lift) { pullMm += _exposeTravel.TryGetValue(h, out float pt) ? pt : 0f; pulls.Add(h.name); }
            _exposeExtra.TryGetValue(lift, out float le);
            float pe = 0f;
            foreach (LapInstrument h in holders) if (h != lift && _exposeExtra.TryGetValue(h, out float e)) pe += e;
            return (liftMm * 1000f).ToString("0") + " mm lift (" + lift.name + ", " + (le * 1000f).ToString("0") + " added) / " + (pullMm * 1000f).ToString("0") + " mm pull ("
                   + (pulls.Count > 0 ? string.Join(", ", pulls) : "none") + ", " + (pe * 1000f).ToString("0") + " added)";
        }

        /// <summary>
        /// The exposure check: each site's line from each working port its tool can use; while a site has no clear line, a
        /// round: each holder draws ExposeStep more (ExposeDir against the worst site's best line), at most ExposeMaxExtra
        /// in all; at most ExposeRounds rounds. Each site logged once clear, or still blocked at the end with every port's line.
        /// </summary>
        IEnumerator ExposeCheck(List<ProcedureAction> acts, string when)
        {
            if (ExposeSearchOn) { yield return ExposeSearchActs(acts, when); yield break; }      // -surgeo-lap-expose-search 1 (LapSurgeonBase.Approach.cs)
            var sites = ExposeSites(acts);
            if (sites.Count == 0) yield break;
            var cleared = new HashSet<int>();
            for (int round = 0; ; round++)
            {
                int blocked = 0;
                float worst = 0f;
                Vector3 worstA = Vector3.zero, worstB = Vector3.zero;
                string worstWhat = null;
                var still = new List<string>();
                for (int k = 0; k < sites.Count; k++)
                {
                    var (label, atF, tool) = sites[k];
                    Vector3 at = atF();
                    Trocar best = null;
                    float bestMm = float.MaxValue;
                    string bestDesc = null;
                    var per = new System.Text.StringBuilder();
                    foreach (Trocar p in WorkingPorts)
                    {
                        if (p == null) continue;
                        string no = ExposeUnusable(p, tool, at);
                        float mm = ExposeLine(p, at, tool.ShaftRadius, out string desc);
                        per.Append(per.Length > 0 ? "; " : "").Append(p.Label).Append(": ").Append(no != null ? no + ", " : "").Append(desc);
                        if (no != null) continue;
                        if (mm < bestMm) { bestMm = mm; best = p; bestDesc = desc; }
                    }
                    if (best != null && bestMm <= 1e-6f)
                    {
                        if (cleared.Add(k)) Debug.Log("[Surgeo] Lap expose: " + label + " clear from " + best.Label + " after " + ExposeTravelWords() + " (" + when + ", round " + round + ").");
                        continue;
                    }
                    blocked++;
                    still.Add(label + " (" + tool.name + "): " + (best == null ? "no port it can use; " : "best " + best.Label + " by " + bestDesc + "; ") + per);
                    if (best != null && bestMm > worst) { worst = bestMm; worstA = best.transform.position; worstB = at; worstWhat = label + " from " + best.Label + " (" + bestDesc + ")"; }
                }
                if (blocked == 0) yield break;
                List<LapInstrument> holders = ExposeHolders();
                bool canMove = false;
                foreach (LapInstrument h in holders) { _exposeExtra.TryGetValue(h, out float e); if (ExposeMaxExtra - e >= 0.001f) canMove = true; }
                if (round >= ExposeRounds || !canMove || worstWhat == null)
                {
                    foreach (string s in still) Debug.LogWarning("[Surgeo] Lap expose: still blocked " + when + " after " + ExposeTravelWords() + ", " + round + " rounds: " + s + ".");
                    yield break;
                }
                foreach (LapInstrument h in holders)
                {
                    _exposeExtra.TryGetValue(h, out float e);
                    float step = Mathf.Min(ExposeStep, ExposeMaxExtra - e);
                    if (step < 0.001f || h.Port == null) continue;
                    Vector3 d = ExposeDir(h, worstA, worstB);
                    if (d.sqrMagnitude < 0.5f) continue;
                    Vector3 t0 = h.Tip.position;
                    yield return ExposeMove(h, h.Port, t0 + d * step, 0.8f, "exposure round " + (round + 1));
                    float got = Vector3.Distance(h.Tip.position, t0);
                    _exposeExtra[h] = e + got;
                    _exposeTravel.TryGetValue(h, out float tr);
                    _exposeTravel[h] = tr + got;
                    Debug.Log("[Surgeo] Lap expose: round " + (round + 1) + " (" + when + "): " + h.name + " drew " + (got * 1000f).ToString("0.0") + " of " + (step * 1000f).ToString("0.0") + " mm more ("
                              + (Vector3.Dot(d, Cranial) * 1000f * step).ToString("0") + " mm cranial, " + (Vector3.Dot(d, PatientLeft) * 1000f * step).ToString("0") + " mm to the patient's left, " + (Vector3.Dot(d, Anterior) * 1000f * step).ToString("0")
                              + " mm anterior asked) for " + worstWhat + ".");
                }
                yield return Wait(0.5f);
            }
        }
    }
}
