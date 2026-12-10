using System;
using System.Collections;
using System.Collections.Generic;
using System.Globalization;
using UnityEngine;
using Surgeo.Core;
using Surgeo.Runtime;

namespace Surgeo.Demo
{
    /// <summary>
    /// "-surgeo-lap-shaft-guard 1" (off by default): the WHOLE tool keeps out of the organs, its shaft as well as its working end.
    /// Run K1 (12-04): the hook electrode, dividing the peritoneum over Calot's triangle, was held short of its seam (tool-solid: "no clear
    /// way ... stops short ... 28 mm short of the goal", then 110 to 134 mm short), yet each stroke of the division then called Through with
    /// the seam's own points: the tip went from where it had stopped straight onto the line in one frame and swept along it, its shaft
    /// through the gall bladder (up to 21 mm, 448 frames) and its working end 12 mm into the liver (self-check (r) and (n) FAIL), and the
    /// joins along the line were let go wherever the hook was. tool-solid's pose check knows the static organs and the other shafts only;
    /// the liver and the gall bladder are particle tissue in that world, and the tool's own collider pushes the particles 1.5 mm off its
    /// shaft, so nothing measured it inside them. act-guard's burn check (off in K1) looks at the working end alone.
    /// With it on:
    /// (1) every scripted pose (Through, MoveTipOriented, the push in of InsertInto) is checked before it is taken, the whole tool: its shaft
    ///     from the cannula's end to the jaws' hinge (3 mm short of it, 10 mm when the jaws are at work, as (r)) and its working end (hinge to
    ///     the jaws' far end; left out while it holds tissue), each against the world's particle tissue (DissectWorld.ShaftScan: a particle
    ///     inside the capsule, and a tunnel of one organ round it, the measure a shaft's collider cannot hide) and against the static organs
    ///     (the static-solid field, else the other-organs field). The shaft may go ShaftAllow (1 mm, "-surgeo-lap-shaft-guard-mm") in; the
    ///     working end of a burning tool at its act the act-guard's ActBurnEnter ("-surgeo-lap-act-guard-burn-mm", 1) into tissue it is not
    ///     working on (the tissue it works on is left out); any other working end ShaftAllow. A pose deeper than that, and deeper than the tool
    ///     is now by any of those measures, is not taken: the tool stops at its farthest such pose on the line (it may slide along or come out).
    /// (2) a stroke of work (divide_sheet, by its glue or join lines and by its cut strokes; dissect_off) starts only with the jaws within
    ///     ShaftReachTol (3 mm, "-surgeo-lap-shaft-guard-reach-mm") of its start. Else, in order: the way is asked open (SolidOpenWay, the
    ///     expose path, when set); then adjusted approaches whose whole pose is clear now (slid along the stroke, the goal 2 mm aside so the
    ///     shaft comes in at another angle, 2 mm short along its shaft; at most "-surgeo-lap-shaft-guard-tries" 3, each a full move); then it stops short and
    ///     says so. Whatever the approach, the stroke's tissue is let go or cut ONLY where the jaws went (each line point the jaws came
    ///     within ShaftReachTol of): a stroke held short does no work, the line is not through, and the plan's "Plan: NOT DONE" line says why.
    /// (3) the self-check (r) already measures the shaft and the working end of every tool in the body; with this switch a burning tool's
    ///     working end at work is measured too, for tunnels of the organs it is not working on (DissectWorld.ShaftGuard.cs).
    /// Generic: no organ, case or step names in any decision. Off: none of this runs and every move and act is as before.
    /// </summary>
    public abstract partial class LapSurgeonBase
    {
        public static readonly bool ShaftGuardOn = DissectWorld.ShaftGuardFlag;
        /// <summary>The shaft (and a working end not burning at its act) may go this far (m) into tissue ("-surgeo-lap-shaft-guard-mm", 1).</summary>
        static readonly float ShaftAllow = 0.001f * ActArg("-surgeo-lap-shaft-guard-mm", 1f);
        /// <summary>The jaws count as at a stroke's point within this (m) of it ("-surgeo-lap-shaft-guard-reach-mm", 3).</summary>
        static readonly float ShaftReachTol = 0.001f * ActArg("-surgeo-lap-shaft-guard-reach-mm", 3f);
        /// <summary>Adjusted approaches tried before a stroke stops short ("-surgeo-lap-shaft-guard-tries", 3).</summary>
        static readonly int ShaftTries = Mathf.Clamp((int)ActArg("-surgeo-lap-shaft-guard-tries", 3f), 0, 20);
        const float SgAside = 0.002f;
        // the measures of a pose: the shaft (particles inside, a tunnel round it, static organs), then the working end (the same three)
        const int SgN = 6;
        static readonly string[] SgPart = { "shaft", "shaft", "shaft", "working end", "working end", "working end" };
        static readonly string[] SgHow = { "particles in it", "particles round it", "static", "particles in it", "particles round it", "static" };

        readonly float[] _sgWant = new float[SgN], _sgCur = new float[SgN], _sgTry = new float[SgN], _sgAllow = new float[SgN];
        readonly string[] _sgNames = new string[SgN];

        // the act now at work (PlanActWorld): its tool and the world organ it works on (left out of its working end's measure)
        LapInstrument _sgTargetTool;
        int _sgTargetOrgan = -1;

        sealed class SgTrack { public Vector3 Last; public bool HasLast, Stopped; public string By = ""; public int LogFrame = -1000; }
        readonly Dictionary<LapInstrument, SgTrack> _sgTrack = new Dictionary<LapInstrument, SgTrack>();

        sealed class SgStroke { public LapInstrument Tool; public Vector3[] Pts; public float[] Best; }
        SgStroke _sgStroke;

        // per step (Done)
        int _sgGates, _sgStops, _sgStopFrames, _sgByShaft, _sgByEnd, _sgStrokes, _sgWhole, _sgPart, _sgNone, _sgApproaches, _sgOpened, _sgAdjusted, _sgShort;
        double _sgMs, _sgWorstFrameMs, _sgFrameMs;
        int _sgFrame = -1;
        // per act (ShaftGuardBegin), for the plan's NOT DONE line
        int _sgActStrokes, _sgActPart, _sgActNone;
        string _sgActWhy = "";

        static string SgMm(float m) => (m * 1000f).ToString("0.0", CultureInfo.InvariantCulture);

        /// <summary>The one line at the start (Awake) when the switch is on.</summary>
        void ShaftGuardStart()
        {
            if (!ShaftGuardOn) return;
            Debug.Log("[Surgeo] Lap shaft-guard on (-surgeo-lap-shaft-guard 1): every scripted pose of a tool is checked whole (its shaft from the cannula to the jaws and its working end) against the world's particle tissue " +
                      "(a particle in it, or an organ's tunnel round it) and the static organs: the shaft may go " + SgMm(ShaftAllow) + " mm in, a burning tool's working end " + SgMm(ActBurnEnter) +
                      " mm into tissue it is not working on, never deeper than it is; a stroke of work starts only with the jaws within " + SgMm(ShaftReachTol) + " mm of it (else the way is asked open, then up to " +
                      ShaftTries + " other approaches, then it stops short) and its tissue is let go or cut only where the jaws went (else NOT DONE).");
        }

        /// <summary>Once a step (Done): what the guard did.</summary>
        void ShaftGuardStepReport()
        {
            if (!ShaftGuardOn) return;
            Debug.Log("[Surgeo] Lap shaft-guard in '" + Phase + "': " + _sgGates + " poses checked whole, " + _sgMs.ToString("0.00", CultureInfo.InvariantCulture) + " ms in all (worst frame " + _sgWorstFrameMs.ToString("0.00", CultureInfo.InvariantCulture) +
                      " ms); stops " + _sgStops + " (" + _sgStopFrames + " frames held; by the shaft " + _sgByShaft + ", by the working end " + _sgByEnd + "); strokes " + _sgStrokes + " (the jaws along all of it " + _sgWhole +
                      ", part of it " + _sgPart + ", none of it " + _sgNone + "); strokes whose start the jaws missed " + _sgApproaches + " (the way asked open " + _sgOpened + ", other approaches tried " + _sgAdjusted + ", stopped short " + _sgShort + ").");
            _sgGates = _sgStops = _sgStopFrames = _sgByShaft = _sgByEnd = _sgStrokes = _sgWhole = _sgPart = _sgNone = _sgApproaches = _sgOpened = _sgAdjusted = _sgShort = 0;
            _sgMs = _sgWorstFrameMs = _sgFrameMs = 0.0;
        }

        /// <summary>A world action begins (PlanActWorld): its tool, and the organ it works on (left out of its working end's measure, and named to (r)).</summary>
        void ShaftGuardBegin(ITissue tissue, LapInstrument tool)
        {
            if (!ShaftGuardOn) return;
            DissectWorld w = DissectWorld.Instance;
            _sgTargetOrgan = w != null ? w.OrganOf(tissue) : -1;
            _sgTargetTool = tool;
            DissectWorld.ShaftGuardWork(tool, _sgTargetOrgan);
            _sgActStrokes = _sgActPart = _sgActNone = 0; _sgActWhy = "";
        }

        void ShaftGuardEnd()
        {
            if (!ShaftGuardOn) return;
            DissectWorld.ShaftGuardWork(_sgTargetTool, -1);
            _sgTargetTool = null; _sgTargetOrgan = -1;
            _sgStroke = null;
        }

        /// <summary>" (shaft-guard: ...)" for the plan's NOT DONE line when strokes of this act did no work where the jaws were not; "" otherwise and when off.</summary>
        string ShaftTakeNote()
        {
            if (!ShaftGuardOn || _sgActPart + _sgActNone == 0) return "";
            string s = " (shaft-guard: of " + _sgActStrokes + " strokes " + _sgActNone + " did no work and " + _sgActPart + " worked only where the jaws went: " + (_sgActWhy.Length > 0 ? _sgActWhy : "the jaws did not reach the line") + ")";
            _sgActPart = _sgActNone = 0; _sgActWhy = "";
            return s;
        }

        // ------------------------------------------------------------------ measuring a pose

        /// <summary>The world organ a tool holds (left out of its shaft's measure: held tissue goes with the jaws), or -1.</summary>
        int ShaftHeldOrgan(LapInstrument inst)
        {
            DissectWorld w = DissectWorld.Instance;
            return w != null && _worldHeld.TryGetValue(inst, out PlanStructure ps) && ps != null && ps.World != null ? w.OrganOf(ps.World) : -1;
        }

        /// <summary>The allowances of a tool's measures now (shaft, then working end).</summary>
        void ShaftAllowances(LapInstrument inst)
        {
            float end = inst == _sgTargetTool && ActBurner(inst) ? ActBurnEnter : ShaftAllow;
            for (int i = 0; i < SgN; i++) _sgAllow[i] = i < 3 ? ShaftAllow : end;
        }

        /// <summary>How far (m) a capsule from a to b of radius r goes into the static organs (marched 1 to 6 mm a step as tool-solid does); where.</summary>
        static float ShaftStaticPen(Vector3 a, Vector3 b, float r, out Vector3 at)
        {
            at = a;
            float worst = float.NegativeInfinity;
            Vector3 d = b - a;
            float len = d.magnitude;
            if (len < 1e-5f) return worst;
            d /= len;
            for (float t = 0f; ; )
            {
                Vector3 q = a + d * t;
                float sd = SolidStatic(q);
                if (r - sd > worst) { worst = r - sd; at = q; }
                if (t >= len) break;
                t = Mathf.Min(len, t + Mathf.Clamp(sd - r + 0.5f * ShaftAllow, 0.001f, 0.006f));
            }
            return worst;
        }

        /// <summary>
        /// The measures of a tool at a pose (tip, through the pivot): m[0..2] its shaft (deepest particle in it, the longest tunnel of one organ
        /// round it, static organs), m[3..5] its working end; NegativeInfinity where not measured (no readback, a holding end, too short).
        /// names: what each is in (null: not wanted).
        /// </summary>
        void ShaftMeasure(LapInstrument inst, Vector3 pivot, float inside, Vector3 tip, float[] m, string[] names)
        {
            for (int i = 0; i < SgN; i++) { m[i] = float.NegativeInfinity; if (names != null) names[i] = null; }
            SolidPoseOf(inst, pivot, inside, tip, out Vector3 a, out Vector3 hinge, out Vector3 end);
            Vector3 axis = tip - pivot;
            axis = axis.sqrMagnitude > 1e-12f ? axis.normalized : inst.transform.forward;
            bool holds = HoldsAnything(inst);
            bool atWork = holds || inst.Active || inst.Engaged;
            Vector3 sb = hinge - axis * (atWork && !DissectWorld.BurnShaftFull(inst) ? 0.010f : 0.003f);      // as (r): the shaft is judged to 3 mm short of the hinge, 10 mm when the jaws work (-surgeo-lap-burn-shaft: not for a jawless burner)
            bool shaftOk = Vector3.Dot(sb - a, axis) > 0.001f;
            float r = inst.ShaftRadius;
            float rw = r; DissectWorld.JawsTrueEnd(inst, hinge, ref end, ref rw);      // -surgeo-lap-jaws-true: the working end as the closed jaws (off: unchanged)
            int held = ShaftHeldOrgan(inst), target = inst == _sgTargetTool ? _sgTargetOrgan : -1;
            DissectWorld w = DissectWorld.Instance;
            if (w != null)
            {
                if (shaftOk && (PressOn ? PressScanPart(w, inst, false, a, sb, r, held, -1, out DissectWorld.ShaftScanResult rs) : w.ShaftScan(a, sb, r, held, -1, out rs)))      // -surgeo-lap-press-mm: free particles pressed (LapSurgeonBase.Press.cs)
                {
                    m[0] = rs.Overlap; m[1] = rs.Tunnel;
                    if (names != null) { names[0] = w.OrganName(rs.OverlapOrgan); names[1] = w.OrganName(rs.TunnelOrgan); }
                }
                if (!holds && (PressOn ? PressScanPart(w, inst, true, hinge, end, rw, held, target, out DissectWorld.ShaftScanResult re) : w.ShaftScan(hinge, end, rw, held, target, out re)))
                {
                    m[3] = re.Overlap; m[4] = re.Tunnel;
                    if (names != null) { names[3] = w.OrganName(re.OverlapOrgan); names[4] = w.OrganName(re.TunnelOrgan); }
                }
            }
            // the static organs from 5 mm past the cannula's end (the wall round the port is not an organ to keep out of)
            Vector3 s0 = a + axis * 0.005f;
            if (shaftOk && Vector3.Dot(sb - s0, axis) > 0.001f)
            {
                m[2] = ShaftStaticPen(s0, sb, r, out Vector3 at2);
                if (names != null) names[2] = ShaftStaticName(at2);
            }
            if (!holds && Vector3.Dot(end - s0, axis) > 0.001f)
            {
                Vector3 e0 = Vector3.Dot(hinge - s0, axis) > 0f ? hinge : s0;
                m[5] = ShaftStaticPen(e0, end, rw, out Vector3 at5);
                if (names != null) names[5] = ShaftStaticName(at5);
            }
        }

        string ShaftStaticName(Vector3 at)
        {
            string organ = Director != null && Director.Clearance != null ? Director.Clearance.OrganAt(at) : "";
            return string.IsNullOrEmpty(organ) ? "a static organ" : "static organ " + organ;
        }

        /// <summary>True when every measure is within its allowance, or (cur given) no deeper than it is now.</summary>
        bool ShaftWithin(float[] m, float[] cur)
        {
            for (int i = 0; i < SgN; i++)
            {
                float lim = _sgAllow[i];
                if (cur != null && cur[i] > lim) lim = cur[i];
                if (m[i] > lim + 1e-5f) return false;
            }
            return true;
        }

        /// <summary>The measure that went most past what is let (want against cur), for the log.</summary>
        int ShaftWorst(float[] want, float[] cur)
        {
            int worst = 0; float most = float.NegativeInfinity;
            for (int i = 0; i < SgN; i++)
            {
                float lim = Mathf.Max(_sgAllow[i], cur != null ? cur[i] : float.NegativeInfinity);
                if (want[i] - lim > most) { most = want[i] - lim; worst = i; }
            }
            return worst;
        }

        SgTrack SgTrackOf(LapInstrument inst)
        {
            if (!_sgTrack.TryGetValue(inst, out SgTrack t)) _sgTrack[inst] = t = new SgTrack();
            return t;
        }

        // ------------------------------------------------------------------ (1) each pose

        /// <summary>
        /// The tip a scripted pose may take (after tool-solid's and act-guard's gates): want when the whole tool there is within its
        /// allowances or no deeper than it is now by any measure; else the farthest pose towards want on the line from where it is that is.
        /// </summary>
        Vector3 ShaftGate(LapInstrument inst, Trocar port, Vector3 want)
        {
            if (!ShaftGuardOn || inst == null || port == null || inst.Tip == null || inst.Tool == LapTool.Scope) return want;
            Vector3 pivot = port.transform.position;
            float inside = port.Inside;
            if (Vector3.Distance(want, pivot) <= inside + 0.002f) return want;      // in its cannula
            long cost = FrameCost.Begin();
            long t0 = System.Diagnostics.Stopwatch.GetTimestamp();
            try
            {
                _sgGates++;
                ShaftAllowances(inst);
                SgTrack tr = SgTrackOf(inst);
                ShaftMeasure(inst, pivot, inside, want, _sgWant, _sgNames);
                if (ShaftWithin(_sgWant, null)) { tr.Last = want; tr.HasLast = true; tr.Stopped = false; return want; }
                // where it is: the pose last let through (the press may have drawn the drawn tool back since), else the drawn tip
                Vector3 now = inst.Tip.position;
                Vector3 cur = tr.HasLast && Vector3.Distance(tr.Last, now) <= inst.Retract + 0.001f ? tr.Last : now;
                Vector3 dirWant = (want - pivot).normalized;
                bool curIn = Vector3.Dot(cur - pivot, dirWant) <= inside + 0.002f;
                if (curIn) for (int i = 0; i < SgN; i++) _sgCur[i] = float.NegativeInfinity;
                else ShaftMeasure(inst, pivot, inside, cur, _sgCur, null);
                if (ShaftWithin(_sgWant, _sgCur)) { tr.Last = want; tr.HasLast = true; tr.Stopped = false; return want; }
                float lo = 0f, hi = 1f;
                for (int k = 0; k < 6; k++)
                {
                    float mid = 0.5f * (lo + hi);
                    Vector3 q = Vector3.Lerp(cur, want, mid);
                    if (Vector3.Dot(q - pivot, dirWant) <= inside + 0.002f) { lo = mid; continue; }
                    ShaftMeasure(inst, pivot, inside, q, _sgTry, null);
                    if (ShaftWithin(_sgTry, _sgCur)) lo = mid; else hi = mid;
                }
                Vector3 kept = Vector3.Lerp(cur, want, lo);
                int wi = ShaftWorst(_sgWant, _sgCur);
                string what = (_sgNames[wi] ?? "tissue") + " (" + SgHow[wi] + ")";
                string by = "its " + SgPart[wi] + " would go " + SgMm(_sgWant[wi]) + " mm into " + what;
                if (!tr.Stopped)
                {
                    _sgStops++;
                    if (wi < 3) _sgByShaft++; else _sgByEnd++;
                    if (Time.frameCount - tr.LogFrame > 30)
                    {
                        tr.LogFrame = Time.frameCount;
                        Debug.Log("[Surgeo] Lap shaft-guard: " + inst.name + " stopped in '" + Phase + "': " + by + " (it may go " + SgMm(_sgAllow[wi]) + " mm" +
                                  (_sgCur[wi] > _sgAllow[wi] ? ", or no deeper than its " + SgMm(_sgCur[wi]) + " mm now" : "") + "); held " + SgMm(Vector3.Distance(kept, want)) + " mm short of the pose asked.");
                    }
                }
                _sgStopFrames++;
                tr.Stopped = true; tr.By = by;
                tr.Last = kept; tr.HasLast = true;
                return kept;
            }
            finally
            {
                double ms = (System.Diagnostics.Stopwatch.GetTimestamp() - t0) * 1000.0 / System.Diagnostics.Stopwatch.Frequency;
                _sgMs += ms;
                if (_sgFrame != Time.frameCount) { _sgFrame = Time.frameCount; _sgFrameMs = 0.0; }
                _sgFrameMs += ms;
                if (_sgFrameMs > _sgWorstFrameMs) _sgWorstFrameMs = _sgFrameMs;
                FrameCost.End("Shaft guard checks", cost);
            }
        }

        /// <summary>InsertInto's push in along the port's axis: the depth (m past the pivot) the tool may take now (as ShaftGate); depth itself when off.</summary>
        float ShaftDepth(LapInstrument inst, Trocar port, Vector3 axis, float depth)
        {
            if (!ShaftGuardOn || inst == null || port == null || depth <= port.Inside + 0.002f) return depth;
            Vector3 pivot = port.transform.position;
            Vector3 kept = ShaftGate(inst, port, pivot + axis * depth);
            return Mathf.Min(depth, Vector3.Dot(kept - pivot, axis));
        }

        /// <summary>True when the whole tool at the pose (tip through the port's pivot) is within its allowances now (and, with tool-solid, clear of the other shafts and the static organs), and in reach.</summary>
        bool ShaftPoseClear(LapInstrument inst, Trocar port, Vector3 tip)
        {
            Vector3 pivot = port.transform.position;
            if (Vector3.Distance(pivot, tip) > inst.TipDistance - 0.02f) return false;
            ShaftAllowances(inst);
            ShaftMeasure(inst, pivot, port.Inside, tip, _sgTry, null);
            if (!ShaftWithin(_sgTry, null)) return false;
            if (SolidOn)
            {
                SolidObstacles(inst, _solidGateObs);
                if (SolidPen(inst, pivot, port.Inside, tip, !HoldsAnything(inst), _solidGateObs, out _, out _) > SolidEnter) return false;
            }
            return true;
        }

        // ------------------------------------------------------------------ (2) strokes of work

        /// <summary>The distance (m) from a point to the tool's jaws now (hinge to far end).</summary>
        float ShaftJawsFrom(LapInstrument tool, Vector3 p)
        {
            ActJaws(tool, out Vector3 hinge, out Vector3 end);
            return SolidPointSeg(p, hinge, end);
        }

        /// <summary>What held the tool where it is, as far as is known (this guard, tool-solid, act-guard, the planner, the press).</summary>
        string ShaftWhy(LapInstrument tool)
        {
            var parts = new List<string>(5);
            if (_sgTrack.TryGetValue(tool, out SgTrack sg) && sg.Stopped && sg.By.Length > 0) parts.Add("shaft-guard: " + sg.By);
            if (SolidOn && _solidTrack.TryGetValue(tool, out SolidTrack st) && (st.Stopped || st.StoppedInMove) && st.By.Length > 0) parts.Add("tool-solid stopped it at " + st.By);
            if (ActGuardOn && _actTrack.TryGetValue(tool, out ActTrack at) && at.Stopped) parts.Add("act-guard: held back by " + at.By);
            if (tool.MustReach) parts.Add("the planner found no clear way to its goal");
            if (tool.Retract > 0.0005f) parts.Add("drawn back " + (tool.Retract * 1000f).ToString("0", CultureInfo.InvariantCulture) + " mm by the press");
            return parts.Count > 0 ? string.Join("; ", parts) : "its move ended there";
        }

        /// <summary>
        /// After the plan's own move to a stroke's start a: when the jaws are not within ShaftReachTol of it, the way is asked open (SolidOpenWay),
        /// then adjusted approaches whose whole pose is clear now are tried (slid along the stroke to b, the goal 2 mm aside, 2 mm short along
        /// the shaft), then it stops short and says so. The stroke itself (ShaftStrokeBegin/End) works only where the jaws go.
        /// </summary>
        IEnumerator ShaftApproach(LapInstrument tool, Trocar port, Vector3 a, Vector3 b, string what)
        {
            if (!ShaftGuardOn || tool == null || port == null || tool.Tip == null) yield break;
            if (SolidOn) port = SolidPort(tool, port);
            float d0 = ShaftJawsFrom(tool, a);
            if (d0 <= ShaftReachTol) yield break;
            _sgApproaches++;
            Debug.Log("[Surgeo] Lap shaft-guard: " + tool.name + " is not at the start of its stroke on " + what + " in '" + Phase + "': jaws " + SgMm(d0) + " mm from it (" + ShaftWhy(tool) + ").");
            if (SolidOpenWay != null)
            {
                _sgOpened++;
                Debug.Log("[Surgeo] Lap shaft-guard: " + tool.name + " asks for the way to its stroke on " + what + " to be opened.");
                yield return SolidOpenWay(tool, a);
                yield return MoveTip(tool, port, a, 0.6f);
                float d1 = ShaftJawsFrom(tool, a);
                if (d1 <= ShaftReachTol) { Debug.Log("[Surgeo] Lap shaft-guard: " + tool.name + " reached its stroke on " + what + " once the way was opened (jaws " + SgMm(d1) + " mm from its start)."); yield break; }
            }
            Vector3 pivot = port.transform.position, ax = a - pivot;
            ax = ax.sqrMagnitude > 1e-10f ? ax.normalized : tool.transform.forward;
            Vector3 e1 = Vector3.Cross(ax, Mathf.Abs(ax.y) < 0.9f ? Vector3.up : Vector3.right).normalized, e2 = Vector3.Cross(ax, e1);
            var cand = new List<Vector3>(10); var how = new List<string>(10);
            if ((b - a).sqrMagnitude > 1e-8f)
                foreach (float u in new[] { 0.25f, 0.5f, 0.75f }) { cand.Add(Vector3.Lerp(a, b, u)); how.Add("slid " + SgMm((b - a).magnitude * u) + " mm along the stroke"); }
            Vector3[] aside = { e1, -e1, e2, -e2 };
            foreach (Vector3 e in aside) { cand.Add(a + e * SgAside); how.Add("the goal " + SgMm(SgAside) + " mm aside (the shaft in at another angle)"); }
            cand.Add(a - ax * SgAside); how.Add(SgMm(SgAside) + " mm short along its shaft");
            int tries = 0;
            for (int i = 0; i < cand.Count && tries < ShaftTries; i++)
            {
                if (!ShaftPoseClear(tool, port, cand[i])) continue;
                tries++; _sgAdjusted++;
                yield return MoveTip(tool, port, cand[i], 0.5f);
                float dc = ShaftJawsFrom(tool, cand[i]);
                if (dc <= ShaftReachTol)
                {
                    Debug.Log("[Surgeo] Lap shaft-guard: " + tool.name + " reached its stroke on " + what + " another way: " + how[i] + " (jaws " + SgMm(dc) + " mm from there, " + SgMm(ShaftJawsFrom(tool, a)) + " mm from the stroke's start).");
                    yield break;
                }
            }
            _sgShort++;
            string why = ShaftWhy(tool);
            if (_sgActWhy.Length == 0) _sgActWhy = "jaws " + SgMm(ShaftJawsFrom(tool, a)) + " mm from a stroke's start (" + why + ")";
            Debug.LogWarning("[Surgeo] Lap shaft-guard: " + tool.name + " stops short of its stroke on " + what + " in '" + Phase + "': jaws " + SgMm(ShaftJawsFrom(tool, a)) + " mm from its start after " +
                             (SolidOpenWay != null ? "the way was asked open and " : "") + tries + " other approaches whose whole pose was clear (" + why + "); no work is done where the jaws are not.");
        }

        /// <summary>A stroke of work begins: the jaws' nearest approach to each of its points is kept (Through notes it each pose) until ShaftStrokeEnd.</summary>
        void ShaftStrokeBegin(LapInstrument tool, params Vector3[] pts)
        {
            if (!ShaftGuardOn || tool == null || tool.Tip == null || pts == null || pts.Length == 0) return;
            var best = new float[pts.Length];
            for (int i = 0; i < best.Length; i++) best[i] = float.MaxValue;
            _sgStroke = new SgStroke { Tool = tool, Pts = (Vector3[])pts.Clone(), Best = best };
            ShaftStrokeNote(tool);
        }

        /// <summary>From Through after the pose is taken: the jaws' distance to the stroke's points.</summary>
        void ShaftStrokeNote(LapInstrument inst)
        {
            SgStroke s = _sgStroke;
            if (s == null || inst != s.Tool || inst.Tip == null) return;
            ActJaws(inst, out Vector3 hinge, out Vector3 end);
            for (int i = 0; i < s.Pts.Length; i++) { float d = SolidPointSeg(s.Pts[i], hinge, end); if (d < s.Best[i]) s.Best[i] = d; }
        }

        /// <summary>The stroke is over: which of its points the jaws came within ShaftReachTol of (null when off or none begun). Counted and logged when short.</summary>
        bool[] ShaftStrokeEnd(string what)
        {
            SgStroke s = _sgStroke;
            _sgStroke = null;
            if (!ShaftGuardOn || s == null) return null;
            ShaftStrokeNote(s.Tool);
            var reached = new bool[s.Pts.Length];
            int n = 0; float worst = 0f;
            for (int i = 0; i < reached.Length; i++) { reached[i] = s.Best[i] <= ShaftReachTol; if (reached[i]) n++; else worst = Mathf.Max(worst, s.Best[i]); }
            _sgStrokes++; _sgActStrokes++;
            if (n == reached.Length) { _sgWhole++; return reached; }
            if (n == 0) { _sgNone++; _sgActNone++; } else { _sgPart++; _sgActPart++; }
            string why = ShaftWhy(s.Tool);
            if (_sgActWhy.Length == 0) _sgActWhy = "the jaws came no nearer than " + SgMm(worst) + " mm to " + (reached.Length - n) + " of a stroke's " + reached.Length + " points (" + why + ")";
            Debug.LogWarning("[Surgeo] Lap shaft-guard: " + s.Tool.name + " stroke on " + what + " in '" + Phase + "': the jaws came within " + SgMm(ShaftReachTol) + " mm of " + n + " of its " + reached.Length +
                             " points (the farthest missed by " + SgMm(worst) + " mm; " + why + "): " + (n == 0 ? "no work done by it." : "work done only between the points reached."));
            return reached;
        }

        /// <summary>A glue or join line's stroke (rest points from..to): released only between consecutive points the jaws reached.</summary>
        int ShaftReleaseGlue(ITissue t, bool joins, ITissue other, Vector3[] rest, int from, int to, float radius, bool[] reached, ref int slivers)
        {
            if (reached == null) return 0;
            int broke = 0;
            for (int k = from; k < to; )
            {
                if (k + 1 - from >= reached.Length || !(reached[k - from] && reached[k + 1 - from])) { k++; continue; }
                int e = k + 1;
                while (e < to && e + 1 - from < reached.Length && reached[e + 1 - from]) e++;
                if (joins)
                {
                    var sub = new Vector3[e - k + 1];
                    Array.Copy(rest, k, sub, 0, sub.Length);
                    broke += t.ReleaseJoins(other, sub, radius, out int sl); slivers += sl;
                }
                else for (int j = k; j < e; j++) broke += t.ReleaseBedOwn(rest[j], rest[j + 1], radius);
                k = e;
            }
            return broke;
        }

        /// <summary>A dissect_off stroke (rest ends ra, rb; points reached: start, middle, end): its bed let go only where the jaws went.</summary>
        static int ShaftReleaseBed(ITissue t, Vector3 ra, Vector3 rb, float radius, bool[] reached)
        {
            if (reached == null || reached.Length < 3) return 0;
            if (reached[0] && reached[1] && reached[2]) return t.ReleaseBed(ra, rb, radius);
            Vector3 rm = Vector3.Lerp(ra, rb, 0.5f);
            int broke = 0;
            if (reached[0] && reached[1]) broke += t.ReleaseBed(ra, rm, radius);
            if (reached[1] && reached[2]) broke += t.ReleaseBed(rm, rb, radius);
            return broke;
        }

        /// <summary>A cut stroke's quad q (0: start to middle, 1: middle to end) is cut only when the jaws reached both its ends (true when off).</summary>
        static bool ShaftQuadReached(bool[][] reached, int k, int q) =>
            reached == null || (k >= 0 && k < reached.Length && reached[k] != null && reached[k].Length >= 3 && reached[k][q] && reached[k][q + 1]);
    }
}
