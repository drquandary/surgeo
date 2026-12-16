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
        // Keep displayed-mesh overlap independent so it cannot mask a worsening static field.
        static readonly bool DrawnGuard = Arg1("-surgeo-lap-drawn-guard");
        const int SgN = 8;
        static readonly string[] SgPart = { "shaft", "shaft", "shaft", "working end", "working end", "working end", "shaft", "working end" };
        static readonly string[] SgHow = { "particles in it", "particles round it", "static", "particles in it", "particles round it", "static", "displayed surface", "displayed surface" };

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
            for (int i = 0; i < SgN; i++) _sgAllow[i] = (i < 3 || i == 6) ? ShaftAllow : end;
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
            LapInstrument.WirePose wire = default;
            if (inst.WireHook)
            {
                wire = PredictWire(inst, pivot, tip);
                axis = (wire.Bend - wire.Root).normalized;
                a = pivot + inside * axis;
                hinge = wire.Root;
                end = wire.End;
            }
            bool holds = HoldsAnything(inst);
            bool atWork = holds || inst.Active || inst.Engaged;
            Vector3 sb = hinge - axis * (atWork && !DissectWorld.BurnShaftFull(inst) ? 0.010f : 0.003f);      // as (r): the shaft is judged to 3 mm short of the hinge, 10 mm when the jaws work (-surgeo-lap-burn-shaft: not for a jawless burner)
            if (inst.WireHook) sb = hinge;
            bool shaftOk = Vector3.Dot(sb - a, axis) > 0.001f;
            float r = inst.ShaftRadius;
            float rw = r; DissectWorld.JawsTrueEnd(inst, hinge, ref end, ref rw);      // -surgeo-lap-jaws-true: the working end as the closed jaws (off: unchanged)
            int held = ShaftHeldOrgan(inst), target = inst == _sgTargetTool && ContactWorking(inst) ? _sgTargetOrgan : -1;
            DissectWorld w = DissectWorld.Instance;
            if (w != null)
            {
                if (shaftOk && (PressOn ? PressScanPart(w, inst, false, a, sb, r, held, -1, out DissectWorld.ShaftScanResult rs) : w.ShaftScan(a, sb, r, held, -1, out rs)))      // -surgeo-lap-press-mm: free particles pressed (LapSurgeonBase.Press.cs)
                {
                    m[0] = rs.Overlap; m[1] = rs.Tunnel;
                    if (names != null) { names[0] = w.OrganName(rs.OverlapOrgan); names[1] = w.OrganName(rs.TunnelOrgan); }
                }
                if (inst.WireHook)
                {
                    ShaftWorkSegment(inst, w, hinge, wire.Bend, LapInstrument.WireRadius, held, target, m, names);
                    ShaftWorkSegment(inst, w, wire.Bend, end, LapInstrument.WireRadius, held, target, m, names);
                }
                else if (!holds && (PressOn ? PressScanPart(w, inst, true, hinge, end, rw, held, target, out DissectWorld.ShaftScanResult re) : w.ShaftScan(hinge, end, rw, held, target, out re)))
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
                if (DrawnGuard)
                    m[6] = StaticSplatRenderer.DrawnSegmentOverlap(s0, sb, r);
            }
            if (!holds && Vector3.Dot(end - s0, axis) > 0.001f)
            {
                Vector3 e0 = Vector3.Dot(hinge - s0, axis) > 0f ? hinge : s0;
                Vector3 at5;
                if (inst.WireHook)
                {
                    m[5] = ShaftStaticPen(e0, wire.Bend, LapInstrument.WireRadius, out at5);
                    float bent = ShaftStaticPen(wire.Bend, end, LapInstrument.WireRadius, out Vector3 atBend);
                    if (bent > m[5]) { m[5] = bent; at5 = atBend; }
                }
                else m[5] = ShaftStaticPen(e0, end, rw, out at5);
                if (names != null) names[5] = ShaftStaticName(at5);
                if (DrawnGuard)
                    m[7] = inst.WireHook
                        ? Mathf.Max(StaticSplatRenderer.DrawnSegmentOverlap(e0, wire.Bend, LapInstrument.WireRadius),
                                    StaticSplatRenderer.DrawnSegmentOverlap(wire.Bend, end, LapInstrument.WireRadius))
                        : StaticSplatRenderer.DrawnSegmentOverlap(e0, end, rw);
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

        // One tally per full HookContactPose search. Only the existing ConnectedStrokes/WireHook paths fill it;
        // ordinary searches pass null and keep their previous cost.
        sealed class HookRejectTally
        {
            public int Tested, Reach, ParticleOverlap, ParticleTunnel, Static, Tool, Burn, Unknown;
            public void Clear()
            {
                Tested = Reach = ParticleOverlap = ParticleTunnel = Static = Tool = Burn = Unknown = 0;
            }
        }
        readonly HookRejectTally _hookReject = new HookRejectTally();
        readonly string[] _contactOrgans = new string[SgN];
        string _contactCheck, _contactOrgan;
        Vector3 _contactPoint;
        string ContactBlocker => _contactCheck + " organ='" + (_contactOrgan ?? "unknown") + "' at=" + _contactPoint.ToString("F5");
        void ContactBlocked(string check, string organ, Vector3 point)
        {
            _contactCheck = check; _contactOrgan = organ; _contactPoint = point;
        }

        void NoteShaftReject(HookRejectTally reject, float[] m)
        {
            // The measure farthest beyond its allowance: one category per rejected candidate.
            int i = ShaftWorst(m, null);
            if (i == 0 || i == 3) reject.ParticleOverlap++;
            else if (i == 1 || i == 4) reject.ParticleTunnel++;
            else reject.Static++;
        }

        /// <summary>True when the whole tool at the pose (tip through the port's pivot) is within its allowances now (and, with tool-solid, clear of the other shafts and the static organs), and in reach.</summary>
        bool ShaftPoseClear(LapInstrument inst, Trocar port, Vector3 tip, HookRejectTally reject = null)
        {
            Vector3 pivot = port.transform.position;
            if (Vector3.Distance(pivot, tip) > inst.TipDistance - 0.02f)
            {
                if (ConnectedStrokes) ContactBlocked("reach", null, tip);
                if (reject != null) reject.Reach++;
                return false;
            }
            ShaftAllowances(inst);
            ShaftMeasure(inst, pivot, port.Inside, tip, _sgTry, ConnectedStrokes ? _contactOrgans : null);
            if (!ShaftWithin(_sgTry, null))
            {
                if (reject != null) NoteShaftReject(reject, _sgTry);
                if (ConnectedStrokes)
                {
                    int worst = ShaftWorst(_sgTry, null);
                    ContactBlocked(SgPart[worst] + " " + SgHow[worst], _contactOrgans[worst], tip);
                }
                return false;
            }
            if (SolidOn)
            {
                SolidObstacles(inst, _solidGateObs);
                float pen = SolidPen(inst, pivot, port.Inside, tip, !HoldsAnything(inst), _solidGateObs, out string by, out _);
                if (pen > SolidEnter)
                {
                    if (ConnectedStrokes) ContactBlocked("solid", by, tip);
                    if (reject != null)
                    {
                        if (by == "static") reject.Static++;
                        else if (!string.IsNullOrEmpty(by)) reject.Tool++;
                        else reject.Unknown++;
                    }
                    return false;
                }
            }
            return true;
        }

        void ShaftWorkSegment(LapInstrument inst, DissectWorld w, Vector3 a, Vector3 b, float r, int held, int target, float[] m, string[] names)
        {
            if (w == null) return;
            DissectWorld.ShaftScanResult s;
            bool ok = PressOn ? PressScanPart(w, inst, true, a, b, r, held, target, out s)
                              : w.ShaftScan(a, b, r, held, target, out s);
            if (!ok) return;
            if (s.Overlap > m[3])
            {
                m[3] = s.Overlap;
                if (names != null) names[3] = w.OrganName(s.OverlapOrgan);
            }
            if (s.Tunnel > m[4])
            {
                m[4] = s.Tunnel;
                if (names != null) names[4] = w.OrganName(s.TunnelOrgan);
            }
        }

        static readonly bool ConnectedStrokes = Arg1("-surgeo-lap-connected-strokes");
        // Until actual work begins, the approach must clear even the intended tissue.
        static bool ContactWorking(LapInstrument tool) =>
            !ConnectedStrokes || tool.Holding || tool.Active || tool.Engaged;
        const float ContactStep = 0.001f;
        // Independent trials in one player. All require connected strokes.
        static readonly bool ContactPhase = ConnectedStrokes && Arg1("-surgeo-lap-contact-phase");
        static readonly bool ContactTracking = ConnectedStrokes && Arg1("-surgeo-lap-contact-tracking");
        static readonly bool ContactSites = ConnectedStrokes && Arg1("-surgeo-lap-contact-sites");
        static readonly bool ContactBend = ConnectedStrokes && Arg1("-surgeo-lap-contact-bend");

        // A free endpoint does not imply a free segment. Sample from the
        // actual tool pose again on each tick as the exposure changes.
        bool ContactEdgeClear(LapInstrument tool, Trocar port, Vector3 start, Vector3 end)
        {
            ContactBlocked("missing live clearance", null, start);
            if (DissectWorld.Instance == null || !DissectWorld.Instance.ClearanceKnown) return false;
            int count = Mathf.Max(1, Mathf.CeilToInt(Vector3.Distance(start, end) / ContactStep));
            for (int k = 0; k <= count; k++)
            {
                Vector3 point = Vector3.Lerp(start, end, (float)k / count);
                if (!ShaftPoseClear(tool, port, point)) return false;
                if (ActGuardOn && ActBurner(tool))
                {
                    float pen = ActBurnPen(tool, port.transform.position, port.Inside, point,
                                           tool == _actTargetTool && ContactWorking(tool) ? _actTargetOrgan : -1, out int organ);
                    if (float.IsNaN(pen) || pen > ActBurnEnter)
                    {
                        ContactBlocked("burn", DissectWorld.Instance.OrganName(organ), point);
                        return false;
                    }
                }
            }
            return true;
        }

        static readonly bool ContactDetour = ConnectedStrokes && Arg1("-surgeo-lap-contact-detour");
        static readonly bool ContactRetry = ConnectedStrokes && Arg1("-surgeo-lap-contact-retry");
        static readonly bool ContactReplan = ConnectedStrokes && Arg1("-surgeo-lap-contact-replan");

        static IEnumerable<Vector3> ApproachOptions(Vector3 start, Vector3 end)
        {
            Vector3 axis = (end - start).normalized;
            if (axis.sqrMagnitude < 0.5f) yield break;
            Vector3 u = Vector3.Cross(axis, Mathf.Abs(axis.y) < 0.9f ? Vector3.up : Vector3.right).normalized;
            Vector3 v = Vector3.Cross(axis, u);
            Vector3 mid = Vector3.Lerp(start, end, 0.5f);
            for (int ring = 1; ring <= 2; ring++)
                for (int j = 0; j < 8; j++)
                {
                    float angle = j * Mathf.PI / 4f;
                    yield return mid + (Mathf.Cos(angle) * u + Mathf.Sin(angle) * v) * (0.006f * ring);
                }
        }

        // Search the layers backwards so the long approach is checked only
        // for candidates that have a connected route to the end.
        Vector3[] ContactRoute(LapInstrument tool, Trocar port, Vector3[] points, out string reason, out Vector3? via, bool allowDetour = true)
        {
            via = null;
            reason = "port changed";
            if (port == null || tool.Port != port) return null;
            reason = "clear";
            var options = new List<Vector3>[points.Length];
            for (int i = 0; i < points.Length; i++)
            {
                Vector3 tip = points[i];
                options[i] = new List<Vector3>();
                if (!HookContactPose(tool, port, points[i], ref tip, options[i]))
                {
                    reason = "no contact candidate at point " + (i + 1);
                    return null;
                }
            }
            var route = StrokeRoute.Find(options, tool.Tip.position,
                                         (x, y) => ContactEdgeClear(tool, port, x, y), out int blocked);
            if (allowDetour && ContactDetour && route == null && blocked < 0 && points.Length > 0)
            {
                Vector3 start = tool.Tip.position;
                foreach (Vector3 candidate in ApproachOptions(start, points[0]))
                {
                    if (!ContactEdgeClear(tool, port, start, candidate)) continue;
                    route = StrokeRoute.Find(options, candidate, (x, y) => ContactEdgeClear(tool, port, x, y));
                    if (route == null) continue;
                    via = candidate;
                    reason = "clear via waypoint";
                    break;
                }
            }
            if (route == null)
            {
                reason = blocked < 0 ? "blocked approach" : "blocked after point " + (blocked + 1);
                Debug.Log("[Surgeo] Contact edge " + reason + " last rejection=" + ContactBlocker);
            }
            return route;
        }

        IEnumerator FollowContactRoute(LapInstrument tool, Trocar port, Vector3[] samples,
                                       Func<int, Vector3> livePoint, bool[] reached)
        {
            tool.Active = false;
            if (ContactPhase) tool.Engaged = false;
            string reason;
            Vector3? via;
            var path = ContactRoute(tool, port, samples, out reason, out via);
            if (path == null && tool.WireHook && tool.Port == port)
            {
                // The exposure and approach may have changed both the start and the
                // tissue since the early roll estimate. Try complete routes now.
                Debug.Log("[Surgeo] Contact search initial roll=" + _wireRoll + " result=" + reason);
                yield return WireChooseRoll(tool, port, samples, true);
                for (int i = 0; i < samples.Length; i++) samples[i] = livePoint(i);
                path = ContactRoute(tool, port, samples, out reason, out via);
            }
            int arrived = 0;
            bool retried = false;
            // ContactReplan: one bounded re-plan of the remaining suffix after
            // a blocked work edge. The reached prefix is never replayed and no
            // approach waypoint is allowed once contact has been made.
            bool replanned = false, replan = false;
            int begin = via.HasValue ? -1 : 0, resumeAt = 0;
            _sgStrokes++; _sgActStrokes++;
            try
            {
                if (path == null) yield break;
                var guard = SoftGuard(tool, port, tool.Tip.position);
                // One bounded re-plan, only before the first contact and only
                // while the tool is inactive: the route is a snapshot, so a
                // blocked live edge or a missed contact can leave the tool at a
                // new actual position with stale samples. Never after a reached
                // point, never on a port change, and never recursively.
                bool CanRetry() => ContactRetry && !retried && arrived == 0 && !tool.Active && tool.Port == port;
                // Stop the working energy before any contact re-plan. With
                // ContactPhase the inactive approach allowances apply again.
                void StopWorkEnergy()
                {
                    tool.Active = false;
                    if (ContactPhase) tool.Engaged = false;
                    if (Smoke != null) Smoke.Stop();
                }
                // Refresh the not-yet-reached suffix from the actual tip and
                // live tissue samples. A route is only usable if it starts
                // with the same next point: skipping it would bridge a gap.
                Vector3[] RefreshRemaining(int from, out Vector3? freshVia)
                {
                    for (int j = from; j < samples.Length; j++) samples[j] = livePoint(j);
                    var rest = new Vector3[samples.Length - from];
                    Array.Copy(samples, from, rest, 0, rest.Length);
                    var suffix = ContactRoute(tool, port, rest, out string why, out freshVia, false);
                    reason = why;
                    return suffix;
                }
                bool again;
                do
                {
                    again = false;
                    if (via.HasValue && begin < 0) Debug.Log("[Surgeo] Contact detour via " + via.Value);
                    // Index -1 is an inactive approach only. Never mark it as contact.
                    for (int i = begin; i < path.Length; i++)
                    {
                        // Before a work segment, rebuild the remaining route from
                        // where the tool actually is and where the tissue is now.
                        if (ContactReplan && i > 0)
                        {
                            var suffix = RefreshRemaining(i, out _);
                            if (suffix == null)
                            {
                                Debug.Log("[Surgeo] Contact replan before point " + (i + 1) + " result=" + reason);
                                yield break;
                            }
                            Array.Copy(suffix, 0, path, i, suffix.Length);
                            via = null;
                        }
                        Vector3 target = i < 0 ? via.Value : path[i];
                        bool track = i >= 0 && ContactTracking;
                        // Track displacement of this tissue sample while preserving the
                        // selected tip offset. Bound the pursuit and check every new edge.
                        Vector3 offset = i < 0 ? default : target - samples[i];
                        Vector3 origin = tool.Tip.position;
                        float extra = track ? ShaftReachTol : 0f;
                        int ticks = Mathf.Max(1, Mathf.CeilToInt((Vector3.Distance(origin, target) + extra) / ContactStep));
                        for (int k = 0; k < ticks; k++)
                        {
                            while (Paused) yield return _wait;
                            reason = "port changed";
                            if (tool.Port != port) yield break;
                            Vector3 goal = track ? livePoint(i) + offset : target;
                            Vector3 current = tool.Tip.position;
                            Vector3 want = track ? Vector3.MoveTowards(current, goal, ContactStep)
                                                           : Vector3.Lerp(origin, goal, (k + 1f) / ticks);
                            reason = "approach clipped by soft tissue";
                            if ((guard(want) - want).sqrMagnitude > 1e-10f) yield break;
                            if (i > 0 && !tool.Active)
                            {
                                reason = "lost start contact";
                                if (ShaftJawsFrom(tool, livePoint(i - 1)) > ShaftReachTol ||
                                    !ContactEdgeClear(tool, port, current, current)) yield break;
                                tool.Engaged = tool.Active = true;
                                if (Smoke != null) Smoke.Play();
                            }
                            reason = "live edge blocked";
                            if (!ContactEdgeClear(tool, port, current, want))
                            {
                                Debug.Log("[Surgeo] Contact edge live point=" + (i + 1) + " rejection=" + ContactBlocker);
                                if (i > 0 && ContactReplan)
                                {
                                    // Work stops first. A retry must keep the
                                    // reached prefix anchored at the prior live
                                    // contact and a clear current pose.
                                    StopWorkEnergy();
                                    bool prior = arrived >= i &&
                                                 ShaftJawsFrom(tool, livePoint(i - 1)) <= ShaftReachTol &&
                                                 ContactEdgeClear(tool, port, current, current);
                                    if (replanned || tool.Port != port || !prior) yield break;
                                    replanned = replan = true;
                                    resumeAt = i;
                                    via = null;
                                    again = true;
                                    break;
                                }
                                if (!CanRetry()) yield break;
                                again = true;
                                break;
                            }
                            Through(tool, port, want, 0f);
                            if (Smoke != null && tool.Active) Smoke.transform.position = tool.Tip.position;
                            FollowHolds();
                            reason = "move clipped";
                            if (Vector3.Distance(tool.Tip.position, want) > ContactStep) yield break;
                            yield return _wait;
                            if (track && (want - goal).sqrMagnitude < 1e-12f &&
                                ShaftJawsFrom(tool, livePoint(i)) <= ShaftReachTol) break;
                        }
                        if (again) break;
                        if (i < 0) continue;
                        reason = "missed live contact";
                        if (ShaftJawsFrom(tool, livePoint(i)) > ShaftReachTol ||
                            !ContactEdgeClear(tool, port, tool.Tip.position, tool.Tip.position))
                        {
                            if (!CanRetry()) yield break;
                            again = true;
                            break;
                        }
                        reached[i] = true;
                        arrived++;
                    }
                    if (again)
                    {
                        if (replan)
                        {
                            replan = false;
                            begin = resumeAt;
                            via = null;
                            guard = SoftGuard(tool, port, tool.Tip.position);
                            Debug.Log("[Surgeo] Contact replan after " + reason + ": resume point " + (begin + 1) +
                                      " from the actual tip " + tool.Tip.position + " with live samples and no waypoint");
                        }
                        else
                        {
                            retried = true;
                            Debug.Log("[Surgeo] Contact retry after " + reason + ": refresh samples and route from the actual tip " + tool.Tip.position);
                            for (int j = 0; j < samples.Length; j++) samples[j] = livePoint(j);
                            path = ContactRoute(tool, port, samples, out reason, out via);
                            if (path == null) yield break;
                            begin = via.HasValue ? -1 : 0;
                            guard = SoftGuard(tool, port, tool.Tip.position);
                        }
                    }
                } while (again);
            }
            finally
            {
                tool.Active = false;
                if (ContactPhase) tool.Engaged = false;
                if (Smoke != null) Smoke.Stop();
                if (arrived == samples.Length) _sgWhole++;
                else
                {
                    if (arrived < 2) { _sgNone++; _sgActNone++; }
                    else { _sgPart++; _sgActPart++; }
                    if (_sgActWhy.Length == 0) _sgActWhy = reason;
                }
                Debug.Log("[Surgeo] Contact route " + tool.name + " arrived=" + arrived + "/" + samples.Length +
                          " result=" + (arrived == samples.Length ? "complete" : reason));
            }
        }

        float _wireRoll;
        LapInstrument.WirePose PredictWire(LapInstrument tool, Vector3 pivot, Vector3 tip)
        {
            return new LapInstrument.WirePose(tip, tool.WireRotation(tip, pivot, Anterior, _wireRoll), tool.Tip.localPosition);
        }

        // Check the two wire sections separately. Retain the worst static or
        // other-instrument overlap, including endpoints at the bend.
        float WireSolidPen(LapInstrument inst, Vector3 pivot, Vector3 tip, List<SolidObstacle> obs,
                           float worst, ref string by, ref Vector3 at)
        {
            var wire = PredictWire(inst, pivot, tip);
            for (int part = 0; part < 2; part++)
            {
                Vector3 a = part == 0 ? wire.Root : wire.Bend;
                Vector3 b = part == 0 ? wire.Bend : wire.End;
                foreach (var o in obs)
                {
                    float overlap = LapInstrument.WireRadius + o.R - SolidSegSeg(a, b, o.A, o.B, out Vector3 c);
                    if (overlap > worst) { worst = overlap; by = "the shaft of " + o.Tool.name; at = c; }
                }
                int count = part == 0 ? 18 : 8;
                for (int k = 0; k <= count; k++)
                {
                    Vector3 q = Vector3.Lerp(a, b, k / (float)count);
                    float pen = LapInstrument.WireRadius - SolidStatic(q);
                    if (pen > worst) { worst = pen; by = "static"; at = q; }
                }
            }
            return worst;
        }

        // Rank continuous runs before isolated hits. Rotate only along a
        // checked arc at the current tip, then re-plan after the exposure move.
        IEnumerator WireChooseRoll(LapInstrument tool, Trocar port, Vector3[] points, bool completeOnly = false)
        {
            if (ConnectedStrokes && SolidOn) port = SolidPort(tool, port);
            float saved = _wireRoll, chosen = saved;
            int best = -1;
            try
            {
                // The current orientation already failed in completeOnly mode.
                // Try both directions to 180 degrees when an arc is obstructed.
                for (int i = completeOnly ? 1 : 0; i < (completeOnly ? 9 : 8); i++)
                {
                    float delta = ((i + 1) / 2) * (i % 2 == 0 ? -45f : 45f);
                    bool valid = true;
                    for (int k = 1; k <= Mathf.Abs(delta) / 5f; k++)
                    {
                        _wireRoll = saved + Mathf.Sign(delta) * k * 5f;
                        Vector3 here = tool.Tip.position;
                        if (!(completeOnly ? ContactEdgeClear(tool, port, here, here) : ShaftPoseClear(tool, port, here)))
                        {
                            if (completeOnly) Debug.Log("[Surgeo] Contact search roll=" + (saved + delta) + " blocked rotation at=" + _wireRoll);
                            valid = false;
                            break;
                        }
                    }
                    if (!valid) continue;
                    _wireRoll = saved + delta;
                    if (completeOnly)
                    {
                        string why;
                        var route = ContactRoute(tool, port, points, out why, out _);
                        Debug.Log("[Surgeo] Contact search roll=" + _wireRoll + " result=" + why);
                        if (route == null) continue;
                        chosen = _wireRoll;
                        best = points.Length;
                        break;
                    }
                    int score = 0;
                    bool previous = false;
                    Vector3 prior = default;
                    foreach (var point in points)
                    {
                        Vector3 candidate = point;
                        bool hit = HookContactPose(tool, port, point, ref candidate);
                        bool connected = hit && previous && (!ConnectedStrokes || ContactEdgeClear(tool, port, prior, candidate));
                        if (hit) score += 1 + (connected ? points.Length + 1 : 0);
                        prior = candidate;
                        previous = hit;
                    }
                    if (score > best) { best = score; chosen = _wireRoll; }
                    if (score == points.Length + (points.Length - 1) * (points.Length + 1)) break;
                }
            }
            finally { _wireRoll = saved; }
            Debug.Log("[Surgeo] Hook wire roll requested=" + chosen + " previous=" + saved + " score=" + best);
            while (Mathf.Abs(chosen - _wireRoll) > 0.001f)
            {
                float previous = _wireRoll;
                _wireRoll = Mathf.MoveTowards(_wireRoll, chosen, 5f);
                Vector3 current = tool.Tip.position;
                if (completeOnly ? tool.Port != port || !ContactEdgeClear(tool, port, current, current)
                                 : !ShaftPoseClear(tool, port, current))
                {
                    _wireRoll = previous;
                    Debug.Log("[Surgeo] Hook wire roll blocked at=" + previous + " requested=" + chosen);
                    break;
                }
                Through(tool, port, current, _wireRoll);
                FollowHolds();
                yield return _wait;
            }
        }

        static readonly bool HookPathOn = Arg1("-surgeo-lap-hook-path");

        // Intermediate targets are only requests. Through still gates every pose,
        // and the guard tests the original samples against actual jaw positions.
        Vector3[] HookPath(LapInstrument tool, Trocar port, Vector3[] samples, Vector3 a, Vector3 b)
        {
            int last = samples.Length - 1, clear = 0;
            if (last < 2) return null;
            var path = new Vector3[samples.Length];
            path[0] = a; path[last] = b;
            for (int k = 1; k < last; k++)
            {
                path[k] = Vector3.Lerp(a, b, (float)k / last);
                if (HookContactPose(tool, port, samples[k], ref path[k])) clear++;
            }
            Debug.Log("[Surgeo] Hook path: clear intermediate poses " + clear + "/" + (last - 1));
            return clear == 0 ? null : path;
        }

        static Vector3 HookPathAt(Vector3[] path, float u)
        {
            float position = Mathf.Clamp01(u) * (path.Length - 1);
            int i = Mathf.Min((int)position, path.Length - 2);
            return Vector3.Lerp(path[i], path[i + 1], position - i);
        }

        static readonly bool HookTraceOn = Arg1("-surgeo-lap-hook-trace");

        // Through positions the tip, while the working end extends beyond it.
        // Search from the actual seam, including poses with the tip drawn back.
        void LogHookRejects(LapInstrument tool, Vector3 seam)
        {
            HookRejectTally d = _hookReject;
            Debug.Log("[Surgeo] Contact search no choices tool='" + (tool != null ? tool.name : "none") + "' phase='" + Phase +
                      "' seam=" + seam.ToString("F4") + " tested=" + d.Tested + " reach=" + d.Reach +
                      " particle_overlap=" + d.ParticleOverlap + " particle_tunnel=" + d.ParticleTunnel +
                      " static=" + d.Static + " other_tool=" + d.Tool + " burn=" + d.Burn + " unknown=" + d.Unknown);
        }

        bool HookContactPose(LapInstrument tool, Trocar port, Vector3 seam, ref Vector3 tip, List<Vector3> choices = null)
        {
            var world = DissectWorld.Instance;
            bool diag = choices != null && (ConnectedStrokes || (tool != null && tool.WireHook));
            if (diag) _hookReject.Clear();
            if (world == null || !world.ClearanceKnown || port == null)
            {
                if (diag) { _hookReject.Unknown++; LogHookRejects(tool, seam); }
                return false;
            }
            Vector3 pivot = port.transform.position;
            Vector3 axis = (seam - pivot).normalized;
            if (axis.sqrMagnitude < 0.9f)
            {
                if (diag) { _hookReject.Unknown++; LogHookRejects(tool, seam); }
                return false;
            }
            Vector3 x = Vector3.Cross(axis, Mathf.Abs(axis.y) < 0.9f ? Vector3.up : Vector3.right).normalized;
            Vector3 y = Vector3.Cross(axis, x);
            float reach = Mathf.Max(0.002f, tool.JawReach());
            float tol = Mathf.Max(0f, ShaftReachTol - 0.00015f);
            for (int ring = 0; ring <= 2; ring++)
            {
                int count = ring == 0 ? 1 : 8;
                for (int i = 0; i < count; i++)
                {
                    float phi = i * (2f * Mathf.PI / count);
                    Vector3 radial = (x * Mathf.Cos(phi) + y * Mathf.Sin(phi)) * (tol * ring * 0.5f);
                    Vector3 dir = (seam + radial - pivot).normalized;
                    float spare = Mathf.Sqrt(Mathf.Max(0f, tol * tol - radial.sqrMagnitude));
                    // A bent wire contacts laterally. Retain the old candidates
                    // and also sample the bend plane and both sides of it.
                    bool bent = tool.WireHook && ContactBend;
                    int countAlong = bent ? (spare > 1e-6f ? 6 : 2) : 3;
                    for (int j = 0; j < countAlong; j++)
                    {
                        if (diag) _hookReject.Tested++;
                        float back = bent && spare <= 1e-6f ? (j == 0 ? reach : 0f) :
                                     j < 3 ? reach + spare * (1f - j * 0.5f) :
                                     j == 3 ? 0f : j == 4 ? spare : -spare;
                        Vector3 p = seam + radial - dir * back;
                        if (tool.WireHook)
                        {
                            var wire = PredictWire(tool, pivot, p);
                            if (SolidPointSeg(seam, wire.Bend, wire.End) > ShaftReachTol)
                            {
                                if (diag) _hookReject.Reach++;
                                continue;
                            }
                        }
                        else if ((p + dir * reach - seam).sqrMagnitude > ShaftReachTol * ShaftReachTol)
                        {
                            if (diag) _hookReject.Reach++;
                            continue;
                        }
                        if (!ShaftPoseClear(tool, port, p, diag ? _hookReject : null)) continue;
                        if (tool.WireHook && ActGuardOn)
                        {
                            float burn = ActBurnPen(tool, pivot, port.Inside, p, tool == _actTargetTool && ContactWorking(tool) ? _actTargetOrgan : -1, out _);
                            if (float.IsNaN(burn))
                            {
                                if (diag) _hookReject.Unknown++;
                                continue;
                            }
                            if (burn > ActBurnEnter)
                            {
                                if (diag) _hookReject.Burn++;
                                continue;
                            }
                        }
                        if (choices != null)
                        {
                            if (!choices.Contains(p)) choices.Add(p);
                            continue;
                        }
                        tip = p;
                        return true;
                    }
                }
            }
            if (choices != null && choices.Count > 0) return true;
            if (diag) LogHookRejects(tool, seam);
            return false;
        }

        // ------------------------------------------------------------------ (2) strokes of work

        /// <summary>The distance (m) from a point to the tool's jaws now (hinge to far end).</summary>
        float ShaftJawsFrom(LapInstrument tool, Vector3 p)
        {
            if (tool.WireHook) return SolidPointSeg(p, tool.CurrentWire.Bend, tool.CurrentWire.End);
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
            if (inst.WireHook) { var wire = inst.CurrentWire; hinge = wire.Bend; end = wire.End; }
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

    // Pure geometry-independent route selection. One successor per reachable
    // pose is sufficient for a fixed roll and frozen collision snapshot.
    internal static class StrokeRoute
    {
        public static T[] Find<T>(List<T>[] poses, T start, Func<T, T, bool> clear)
            => Find(poses, start, clear, out _);

        public static T[] Find<T>(List<T>[] poses, T start, Func<T, T, bool> clear, out int blocked)
        {
            blocked = -1;
            if (poses.Length == 0) return null;
            var next = new int[poses.Length][];
            for (int i = poses.Length - 1; i >= 0; i--)
            {
                next[i] = new int[poses[i].Count];
                bool any = false;
                for (int j = 0; j < poses[i].Count; j++)
                {
                    if (i == poses.Length - 1) { any = true; continue; }
                    next[i][j] = -1;
                    for (int k = 0; k < poses[i + 1].Count; k++)
                    {
                        if (next[i + 1][k] < 0 || !clear(poses[i][j], poses[i + 1][k])) continue;
                        next[i][j] = k;
                        any = true;
                        break;
                    }
                }
                if (!any) { blocked = i; return null; }
            }
            for (int k = 0; k < poses[0].Count; k++)
            {
                if (next[0][k] < 0 || !clear(start, poses[0][k])) continue;
                var path = new T[poses.Length];
                int j = k;
                for (int i = 0; i < poses.Length; i++)
                {
                    path[i] = poses[i][j];
                    j = next[i][j];
                }
                return path;
            }
            return null;
        }
    }
}
