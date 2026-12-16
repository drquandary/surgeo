using System;
using System.Collections;
using System.Collections.Generic;
using System.Globalization;
using UnityEngine;
using Surgeo.Core;
using Surgeo.Runtime;
using InstrumentPath = Surgeo.Core.Tissue.InstrumentPath;

namespace Surgeo.Demo
{
    /// <summary>
    /// "-surgeo-lap-tool-solid 1" (off by default): the instruments are solid to each other and to the static organs.
    /// Each shaft had a kinematic collider that pushes the particle tissue off it, but the tools are scripted: nothing
    /// stopped a tool, kinematic colliders never meet each other (the clip applier's thin shaft ran straight through the
    /// grasper's thick one, run I5) and the static organs are not pushed (their meshes only dent for drawing). With it on:
    /// (1) the ways (InstrumentPath and PivotPathPlanner, through ToolClear) and the port choice (PlanPort) count the shafts
    ///     of the other tools in the body (their radius plus SolidMargin, 2 mm) and the static organs (the static-solid
    ///     field, else the world's other-organs field) as obstacles, as they count tissue;
    /// (2) every scripted pose (Through, MoveTipOriented, the push in of InsertInto) is checked before it is taken: the
    ///     shaft and working end against the other tools' shafts and the static organs; a pose that would go more than
    ///     SolidEnter (0.5 mm) into either, and deeper than the tool is now, is not taken: the tool stops at its last clear
    ///     pose on the way (it may still slide along or come out), and a move so stopped is planned again round them;
    /// (3) a move with no clear way (Way: "no clear way ...") is not pushed through: the tool tries the other free ports,
    ///     then waits held back clear of tissue (SolidOpenWay, when set, is run to open the way; else a wait), at most
    ///     SolidRetries times, then goes along its goal's line only as far as its shaft is clear.
    /// The particle tissue is still pushed aside by the shaft colliders as before; only the scripted pose is checked.
    /// Off: none of this runs and the moves are as before.
    /// </summary>
    public abstract partial class LapSurgeonBase
    {
        public static readonly bool SolidOn = SurgeoCommandLine.RawValue("-surgeo-lap-tool-solid") == "1";
        static float SolidArg(string flag, float fallback) =>
            float.TryParse(SurgeoCommandLine.RawValue(flag), NumberStyles.Float, CultureInfo.InvariantCulture, out float v) && v >= 0f ? v : fallback;
        /// <summary>Planning keeps the shafts this far (m) apart, past both radii ("-surgeo-lap-tool-solid-margin-mm", 2).</summary>
        static readonly float SolidMargin = 0.001f * SolidArg("-surgeo-lap-tool-solid-margin-mm", 2f);
        /// <summary>A pose may go this far (m) into another tool's shaft or a static organ ("-surgeo-lap-tool-solid-enter-mm", 0.5).</summary>
        static readonly float SolidEnter = 0.001f * SolidArg("-surgeo-lap-tool-solid-enter-mm", 0.5f);
        /// <summary>Waits for the way to open before going only as far as is clear ("-surgeo-lap-tool-solid-retries", 2).</summary>
        static readonly int SolidRetries = Mathf.Clamp((int)SolidArg("-surgeo-lap-tool-solid-retries", 2f), 0, 10);
        /// <summary>Each wait (s) when nothing is set to open the way ("-surgeo-lap-tool-solid-wait", 1).</summary>
        static readonly float SolidWaitSeconds = Mathf.Clamp(SolidArg("-surgeo-lap-tool-solid-wait", 1f), 0f, 10f);
        /// <summary>Plans round what stopped a move (after the first way) before it stops short.</summary>
        const int SolidRounds = 2;
        /// <summary>The field gives at most this (m) outside the static organs.</summary>
        const float SolidFar = 0.008f;

        /// <summary>
        /// Run while a tool waits for its way (the tool, its goal), when set: what opens the way (e.g. the graspers lifting
        /// the tissue further). Null: the tool waits SolidWaitSeconds.
        /// </summary>
        public Func<LapInstrument, Vector3, IEnumerator> SolidOpenWay;

        // The tool whose way is being planned (ToolClear counts the other tools' shafts and the static organs for it); null: as before.
        LapInstrument _solidFor;
        // Set by Way when it found no clear way and the switch is on (the move is not pushed through).
        bool _solidNoWay;

        struct SolidObstacle { public Vector3 A, B; public float R; public LapInstrument Tool; }
        readonly List<SolidObstacle> _solidPlanObs = new List<SolidObstacle>(8), _solidGateObs = new List<SolidObstacle>(8);

        sealed class SolidTrack
        {
            public Vector3 Last; public bool HasLast;
            public bool Stopped, StoppedInMove;
            public string By = "";
            public int LogFrame = -1000;
        }
        readonly Dictionary<LapInstrument, SolidTrack> _solidTrack = new Dictionary<LapInstrument, SolidTrack>();
        readonly Dictionary<LapInstrument, (int frame, float reach)> _solidReach = new Dictionary<LapInstrument, (int, float)>();
        // A tool that changed port: the scripts' calls with the old port go to the new one while it is in it.
        readonly Dictionary<LapInstrument, (Trocar from, Trocar to)> _solidSwap = new Dictionary<LapInstrument, (Trocar, Trocar)>();

        // Per step (Done): the checks and what they did.
        int _solidChecks, _solidGateCalls, _solidStops, _solidStopFrames, _solidByTool, _solidByStatic, _solidRoundsTaken, _solidSwaps, _solidWaits, _solidShortCount, _solidNoWays;
        long _solidPlanSamples;
        double _solidMs, _solidWorstFrameMs, _solidFrameMs;
        int _solidFrame = -1;

        SolidTrack Track(LapInstrument inst)
        {
            if (!_solidTrack.TryGetValue(inst, out SolidTrack t)) _solidTrack[inst] = t = new SolidTrack();
            return t;
        }

        /// <summary>The one line at the start (Awake) when the switch is on.</summary>
        void SolidStart()
        {
            if (!SolidOn) return;
            Debug.Log("[Surgeo] Lap tool-solid on (-surgeo-lap-tool-solid 1): each scripted pose is checked against the other tools' shafts and the static organs (" +
                      (StaticSolid.Active ? "the static-solid field" : "the static-solid field once built, else the world's other-organs field") + ") and may go " +
                      (SolidEnter * 1000f).ToString("0.0", CultureInfo.InvariantCulture) + " mm in; the ways and the port choice keep " + (SolidMargin * 1000f).ToString("0.0", CultureInfo.InvariantCulture) +
                      " mm off the other shafts; with no clear way a tool tries the other free ports, then waits held back (" + SolidRetries + " tries of " +
                      SolidWaitSeconds.ToString("0.0", CultureInfo.InvariantCulture) + " s), then goes only as far as is clear.");
        }

        /// <summary>Once a step (Done): what the checks did and what they cost.</summary>
        void SolidStepReport()
        {
            if (!SolidOn) return;
            Debug.Log("[Surgeo] Lap tool-solid in '" + Phase + "': " + _solidGateCalls + " poses checked (" + _solidChecks + " shaft tests), " + _solidPlanSamples + " planning samples with the other shafts and the static organs, " +
                      _solidMs.ToString("0.00", CultureInfo.InvariantCulture) + " ms in all for the pose checks (worst frame " + _solidWorstFrameMs.ToString("0.00", CultureInfo.InvariantCulture) + " ms); stops " + _solidStops +
                      " (" + _solidStopFrames + " frames held; by a tool's shaft " + _solidByTool + ", by a static organ " + _solidByStatic + "); ways round after a stop " + _solidRoundsTaken +
                      "; moves with no clear way " + _solidNoWays + "; changes of port " + _solidSwaps + "; waits " + _solidWaits + "; stopped short of the goal " + _solidShortCount + ".");
            _solidChecks = _solidGateCalls = _solidStops = _solidStopFrames = _solidByTool = _solidByStatic = _solidRoundsTaken = _solidSwaps = _solidWaits = _solidShortCount = _solidNoWays = 0;
            _solidPlanSamples = 0;
            _solidMs = _solidWorstFrameMs = _solidFrameMs = 0.0;
            _solidSwap.Clear();
        }

        // ------------------------------------------------------------------ geometry

        /// <summary>Where the working end starts (the jaws' hinge, the hook's wire), m along the shaft from the instrument's origin (as LapInstrument.DentCapsules).</summary>
        static float SolidWorkZ(LapInstrument i) =>
            i.JawA != null && i.JawA.parent != null && i.JawA.parent != i.transform ? i.JawA.parent.localPosition.z
            : i.Tip != null ? i.Tip.localPosition.z - (i.Tool == LapTool.Hook ? 0.009f : 0.004f)
            : i.TipDistance;

        /// <summary>How far the jaws reach past the tip (m), read every 10 frames (it walks the jaws' meshes).</summary>
        float SolidReach(LapInstrument i)
        {
            if (_solidReach.TryGetValue(i, out (int frame, float reach) r) && Time.frameCount - r.frame < 10) return r.reach;
            float reach = Mathf.Max(0.002f, i.JawReach());
            _solidReach[i] = (Time.frameCount, reach);
            return reach;
        }

        /// <summary>A tool's capsules at a pose (tip, through the pivot): the shaft from its cannula's end to the hinge, the working end from the hinge past the jaws.</summary>
        void SolidPoseOf(LapInstrument i, Vector3 pivot, float inside, Vector3 tip, out Vector3 a, out Vector3 hinge, out Vector3 end)
        {
            Vector3 axis = tip - pivot;
            axis = axis.sqrMagnitude > 1e-12f ? axis.normalized : i.transform.forward;
            float behind = Mathf.Max(0f, (i.Tip != null ? i.Tip.localPosition.z : i.TipDistance) - SolidWorkZ(i));
            a = pivot + axis * inside;
            hinge = tip - axis * behind;
            if (Vector3.Dot(hinge - a, axis) < 0f) hinge = a;
            end = tip + axis * SolidReach(i);
        }

        /// <summary>The shafts (cannula's end to hinge) of the other tools now in the body.</summary>
        void SolidObstacles(LapInstrument self, List<SolidObstacle> into)
        {
            into.Clear();
            foreach (LapInstrument o in LapInstrument.All)
            {
                if (o == null || o == self || o.Port == null || o.Tip == null || !o.isActiveAndEnabled) continue;
                Vector3 pivot = o.Port.transform.position;
                float inside = o.Port.Inside;
                if (Vector3.Dot(o.Tip.position - pivot, o.transform.forward) <= inside + 0.002f) continue;      // in its cannula, or out
                SolidPoseOf(o, pivot, inside, o.Tip.position, out Vector3 a, out Vector3 hinge, out _);
                if ((hinge - a).sqrMagnitude < 1e-8f) continue;
                into.Add(new SolidObstacle { A = a, B = hinge, R = o.ShaftRadius, Tool = o });
            }
        }

        /// <summary>Signed distance (m, negative inside) to the static organs: the static-solid field, else the world's other-organs field; SolidFar when neither knows the point.</summary>
        static float SolidStatic(Vector3 p)
        {
            if (StaticSolid.Active) return StaticSolid.Distance(p, out _, out float d) ? Mathf.Min(d, SolidFar) : SolidFar;
            DissectWorld w = DissectWorld.Instance;
            if (w != null && w.OtherOrgansDistance(p, out float e)) return Mathf.Min(e, SolidFar);
            return SolidFar;
        }

        static float SolidPointSeg(Vector3 p, Vector3 a, Vector3 b)
        {
            Vector3 ab = b - a;
            float t = Mathf.Clamp01(Vector3.Dot(p - a, ab) / Mathf.Max(1e-12f, ab.sqrMagnitude));
            return Vector3.Distance(p, a + ab * t);
        }

        /// <summary>The least distance between two segments, and the point on the first (Ericson, Real-Time Collision Detection 5.1.9).</summary>
        static float SolidSegSeg(Vector3 p1, Vector3 q1, Vector3 p2, Vector3 q2, out Vector3 c1)
        {
            Vector3 d1 = q1 - p1, d2 = q2 - p2, r = p1 - p2;
            float a = Vector3.Dot(d1, d1), e = Vector3.Dot(d2, d2), f = Vector3.Dot(d2, r);
            const float eps = 1e-12f;
            float s, t;
            if (a <= eps && e <= eps) { c1 = p1; return Vector3.Distance(p1, p2); }
            if (a <= eps) { s = 0f; t = Mathf.Clamp01(f / e); }
            else
            {
                float c = Vector3.Dot(d1, r);
                if (e <= eps) { t = 0f; s = Mathf.Clamp01(-c / a); }
                else
                {
                    float b = Vector3.Dot(d1, d2), denom = a * e - b * b;
                    s = denom > eps ? Mathf.Clamp01((b * f - c * e) / denom) : 0f;
                    t = (b * s + f) / e;
                    if (t < 0f) { t = 0f; s = Mathf.Clamp01(-c / a); }
                    else if (t > 1f) { t = 1f; s = Mathf.Clamp01((b - c) / a); }
                }
            }
            c1 = p1 + d1 * s;
            return Vector3.Distance(c1, p2 + d2 * t);
        }

        /// <summary>
        /// How far (m) the tool at a pose goes into another tool's shaft or a static organ (the most of its capsules; at most
        /// 0 when clear), and what: the shaft and, with workEnd, the working end, against the obstacles and the static field.
        /// </summary>
        float SolidPen(LapInstrument inst, Vector3 pivot, float inside, Vector3 tip, bool workEnd, List<SolidObstacle> obs, out string by, out Vector3 at)
        {
            _solidChecks++;
            by = ""; at = tip;
            SolidPoseOf(inst, pivot, inside, tip, out Vector3 a, out Vector3 hinge, out Vector3 end);
            bool bent = inst.WireHook;
            if (bent)
            {
                var wire = PredictWire(inst, pivot, tip);
                a = pivot + inside * (wire.Bend - wire.Root).normalized;
                hinge = wire.Root;
            }
            float r = inst.ShaftRadius, rEnd = inst.ShaftRadius * 1.3f + 0.0005f;
            if (DissectWorld.JawsTrueOn && DissectWorld.JawRadius(inst) > 0f)
            {
                // -surgeo-lap-jaws-true: the working end from the closed jaws' radius (as above), its far sphere drawn back to the jaws' far end
                rEnd = Mathf.Min(rEnd, DissectWorld.JawRadius(inst) * 1.3f + 0.0005f);
                Vector3 he = end - hinge; float hl = he.magnitude;
                if (hl > 1e-5f) end = hinge + he / hl * Mathf.Max(0.001f, hl - rEnd);
            }
            float worst = -SolidFar;
            foreach (SolidObstacle o in obs)
            {
                float pen = r + o.R - SolidSegSeg(a, hinge, o.A, o.B, out Vector3 c);
                if (pen > worst) { worst = pen; by = "the shaft of " + o.Tool.name; at = c; }
                if (!workEnd || bent) continue;
                pen = rEnd + o.R - SolidSegSeg(hinge, end, o.A, o.B, out c);
                if (pen > worst) { worst = pen; by = "the shaft of " + o.Tool.name; at = c; }
            }
            // The static organs: marched from the cannula's end, steps as long as the clearance allows (1 to 6 mm).
            if (bent && workEnd) worst = WireSolidPen(inst, pivot, tip, obs, worst, ref by, ref at);
            Vector3 stop = workEnd && !bent ? end : hinge;
            Vector3 d = stop - a;
            float len = d.magnitude, hingeAt = Vector3.Distance(a, hinge);
            if (len < 1e-5f) return worst;
            d /= len;
            for (float t = 0f; ; )
            {
                Vector3 q = a + d * t;
                float rad = t > hingeAt ? rEnd : r;
                float sd = SolidStatic(q);
                float pen = rad - sd;
                if (pen > worst) { worst = pen; by = "static"; at = q; }
                if (t >= len) break;
                t = Mathf.Min(len, t + Mathf.Clamp(sd - rad + 0.5f * SolidEnter, 0.001f, 0.006f));
            }
            return worst;
        }

        string SolidWhat(string by, Vector3 at)
        {
            if (by != "static") return by;
            string organ = Director != null && Director.Clearance != null ? Director.Clearance.OrganAt(at) : "";
            return organ.Length > 0 ? "static organ " + organ : "a static organ";
        }

        // ------------------------------------------------------------------ planning (ToolClear)

        /// <summary>Way and the solid planning: the tool whose way is planned (its obstacles gathered now); returns it.</summary>
        LapInstrument SolidPlanFor(LapInstrument inst)
        {
            if (inst == null) return null;
            SolidObstacles(inst, _solidPlanObs);
            return inst;
        }

        /// <summary>
        /// The clearance (m, 0 to max) of the planned tool's axis at a point from the other tools' shafts (their surface less
        /// the tool's own radius and SolidMargin) and from the static organs (less the tool's radius), for ToolClear.
        /// </summary>
        float SolidClear(Vector3 p, float max)
        {
            _solidPlanSamples++;
            float self = _solidFor != null ? _solidFor.ShaftRadius : 0f;
            float best = max;
            foreach (SolidObstacle o in _solidPlanObs) best = Mathf.Min(best, SolidPointSeg(p, o.A, o.B) - o.R - self - SolidMargin);
            if (best > 0f) best = Mathf.Min(best, SolidStatic(p) - self);
            return Mathf.Clamp(best, 0f, max);
        }

        /// <summary>
        /// PlanPort: what the straight shaft from the port to the place (less spare) meets when the switch is on, as a note
        /// for its line (" (crosses the shaft of X; 12 mm in static organs)"), or null when nothing (or off).
        /// </summary>
        string SolidPortNote(LapInstrument tool, Trocar p, Vector3 place, float spare)
        {
            if (!SolidOn || tool == null || p == null) return null;
            Vector3 pivot = p.transform.position, d = place - pivot;
            float len = d.magnitude - spare;
            if (len <= p.Inside) return null;
            d.Normalize();
            Vector3 a = pivot + d * p.Inside, b = pivot + d * len;
            SolidObstacles(tool, _solidGateObs);
            var sb = new System.Text.StringBuilder();
            foreach (SolidObstacle o in _solidGateObs)
                if (SolidSegSeg(a, b, o.A, o.B, out _) < tool.ShaftRadius + o.R + SolidMargin) sb.Append(sb.Length > 0 ? ", " : "").Append("the shaft of ").Append(o.Tool.name);
            float inStatic = 0f;
            for (float t = p.Inside; t < len; t += 0.002f) if (SolidStatic(pivot + d * t) < tool.ShaftRadius + SolidEnter) inStatic += 0.002f;
            if (inStatic > 0.004f) sb.Append(sb.Length > 0 ? "; " : "").Append((inStatic * 1000f).ToString("0")).Append(" mm in static organs");
            return sb.Length > 0 ? " (crosses " + sb + ")" : null;
        }

        /// <summary>The planning clearance for a tool (the field, the particles, the other shafts and the static organs), or null when the cavity is not known.</summary>
        Func<Vec3, float> SolidClearOf(LapInstrument inst)
        {
            ScopeClearance clear = Director != null ? Director.Clearance : null;
            if (clear == null || !clear.GasKnown) return null;
            _solidFor = SolidPlanFor(inst);
            return p => ToolClear(clear, CoreConvert.ToVector3(p), 0.004f);
        }

        // ------------------------------------------------------------------ each pose

        /// <summary>The port a script's call means: the new one for a tool that changed port (while it is in it).</summary>
        Trocar SolidPort(LapInstrument inst, Trocar port)
        {
            if (inst == null || !_solidSwap.TryGetValue(inst, out (Trocar from, Trocar to) s)) return port;
            if (inst.Port == null) { _solidSwap.Remove(inst); return port; }
            return port == s.from && inst.Port == s.to ? s.to : port;
        }

        /// <summary>
        /// The tip a scripted pose may take: want when the tool there goes no more than SolidEnter into another tool's shaft
        /// or a static organ, or no deeper than it is now (coming out, sliding along); else the farthest pose towards want
        /// on the line from where it is that does (it stops there, and the stop is logged).
        /// </summary>
        Vector3 SolidGate(LapInstrument inst, Trocar port, Vector3 want)
        {
            if (!SolidOn || inst == null || port == null || inst.Tip == null || inst.Tool == LapTool.Scope) return want;
            Vector3 pivot = port.transform.position;
            float inside = port.Inside;
            if (Vector3.Distance(want, pivot) <= inside + 0.002f) return want;      // in its cannula
            long cost = FrameCost.Begin();
            long t0 = System.Diagnostics.Stopwatch.GetTimestamp();
            try
            {
                _solidGateCalls++;
                // A tool holding tissue: its jaws are on the tissue (their own guard keeps them off the static anatomy); its shaft is checked.
                bool workEnd = !HoldsAnything(inst);
                SolidObstacles(inst, _solidGateObs);
                SolidTrack tr = Track(inst);
                float penWant = SolidPen(inst, pivot, inside, want, workEnd, _solidGateObs, out string by, out Vector3 at);
                if (penWant <= SolidEnter) { tr.Last = want; tr.HasLast = true; tr.Stopped = false; return want; }
                // Where it is: the pose last let through (the press may have drawn the drawn tool back since), else the drawn tip.
                Vector3 now = inst.Tip.position;
                Vector3 cur = tr.HasLast && Vector3.Distance(tr.Last, now) <= inst.Retract + 0.001f ? tr.Last : now;
                float penCur = Vector3.Distance(cur, pivot) <= inside + 0.002f ? -SolidFar : SolidPen(inst, pivot, inside, cur, workEnd, _solidGateObs, out _, out _);
                float limit = Mathf.Max(SolidEnter, penCur) + 1e-5f;
                if (penWant <= limit) { tr.Last = want; tr.HasLast = true; tr.Stopped = false; return want; }
                float lo = 0f, hi = 1f;
                for (int k = 0; k < 6; k++)
                {
                    float mid = 0.5f * (lo + hi);
                    Vector3 q = Vector3.Lerp(cur, want, mid);
                    float pq = Vector3.Distance(q, pivot) <= inside + 0.002f ? -SolidFar : SolidPen(inst, pivot, inside, q, workEnd, _solidGateObs, out _, out _);
                    if (pq <= limit) lo = mid; else hi = mid;
                }
                Vector3 kept = Vector3.Lerp(cur, want, lo);
                string what = SolidWhat(by, at);
                if (!tr.Stopped)
                {
                    _solidStops++;
                    if (by == "static") _solidByStatic++; else _solidByTool++;
                    if (Time.frameCount - tr.LogFrame > 30)
                    {
                        tr.LogFrame = Time.frameCount;
                        Debug.Log("[Surgeo] Lap tool-solid: " + inst.name + " stopped in '" + Phase + "': its next pose would go " + (penWant * 1000f).ToString("0.0", CultureInfo.InvariantCulture) + " mm into " + what +
                                  " (it may go " + (SolidEnter * 1000f).ToString("0.0", CultureInfo.InvariantCulture) + " mm); held at its last clear pose, " + (Vector3.Distance(kept, want) * 1000f).ToString("0.0", CultureInfo.InvariantCulture) + " mm short of the pose asked.");
                    }
                }
                _solidStopFrames++;
                tr.Stopped = true; tr.StoppedInMove = true; tr.By = what;
                tr.Last = kept; tr.HasLast = true;
                return kept;
            }
            finally
            {
                double ms = (System.Diagnostics.Stopwatch.GetTimestamp() - t0) * 1000.0 / System.Diagnostics.Stopwatch.Frequency;
                _solidMs += ms;
                if (_solidFrame != Time.frameCount) { _solidFrame = Time.frameCount; _solidFrameMs = 0.0; }
                _solidFrameMs += ms;
                if (_solidFrameMs > _solidWorstFrameMs) _solidWorstFrameMs = _solidFrameMs;
                FrameCost.End("Tool solid checks", cost);
            }
        }

        /// <summary>InsertInto's push in along the port's axis: the depth (m past the pivot) the tool may take now (as SolidGate).</summary>
        float SolidDepth(LapInstrument inst, Trocar port, Vector3 axis, float depth)
        {
            if (!SolidOn || inst == null || port == null || depth <= port.Inside + 0.002f) return depth;
            Vector3 pivot = port.transform.position;
            Vector3 kept = SolidGate(inst, port, pivot + axis * depth);
            return Mathf.Min(depth, Vector3.Dot(kept - pivot, axis));
        }

        /// <summary>One pose of a solid move: through Through (which checks it), or oriented (checked here).</summary>
        void SolidPlace(LapInstrument inst, Trocar port, Vector3 tip, float roll, bool oriented, Vector3 up)
        {
            if (!oriented) { Through(inst, port, tip, roll); return; }
            tip = SolidGate(inst, port, tip);
            if (ShaftGuardOn) tip = ShaftGate(inst, port, tip);      // -surgeo-lap-shaft-guard 1
            Vector3 pivot = port.transform.position;
            inst.PlaceTip(tip, pivot, up, 0f);
            port.AlignWith(tip - pivot);
        }

        // ------------------------------------------------------------------ the moves

        /// <summary>MoveTip and MoveTipOriented with the switch on (as they are, plus the checks above).</summary>
        IEnumerator SolidMove(LapInstrument inst, Trocar port, Vector3 to, float seconds, float roll, bool oriented, Vector3 up)
        {
            if (inst == null || port == null) yield break;
            port = SolidPort(inst, port);
            Vector3 from = inst.Tip.position;
            if (!oriented && HoldsAnything(inst)) to = HeldGoal(inst, from, OutOfStatic(inst, port, to));
            to = SoftClearGoal(inst, port, to);
            _solidNoWay = false;
            List<Vector3> way = Way(inst, port, from, to);
            if (_solidNoWay) { yield return SolidNoWay(inst, port, to, seconds, roll, oriented, up, 0); yield break; }
            yield return SolidGo(inst, port, from, to, way, seconds, roll, oriented, up, 0);
        }

        /// <summary>Goes the way (null: straight); when a check stopped it short, plans again round what stopped it (SolidRounds times), else stops short and logs it.</summary>
        IEnumerator SolidGo(LapInstrument inst, Trocar port, Vector3 from, Vector3 to, List<Vector3> way, float seconds, float roll, bool oriented, Vector3 up, int depth)
        {
            SolidTrack tr = Track(inst);
            for (int round = 0; ; round++)
            {
                tr.StoppedInMove = false;
                Func<Vector3, Vector3> guard = SoftGuard(inst, port, from);
                List<Vector3> w = way;
                Vector3 f = from;
                yield return Tween(w == null ? seconds : seconds * 1.3f, s => SolidPlace(inst, port, guard(w == null ? Vector3.Lerp(f, to, s) : Along(f, w, s)), roll, oriented, up));
                Vector3 at = tr.HasLast ? tr.Last : inst.Tip.position;
                if (!tr.StoppedInMove || Vector3.Distance(at, to) <= 0.001f) yield break;
                if (round >= SolidRounds) break;
                // Stopped by another tool's shaft or a static organ: a way round them from where it stopped.
                from = at;
                _solidNoWay = false;
                way = Way(inst, port, from, to);
                if (_solidNoWay)
                {
                    if (depth == 0) { yield return SolidNoWay(inst, port, to, seconds, roll, oriented, up, depth + 1); yield break; }
                    break;
                }
                if (way == null) break;      // the plan sees the straight move clear: what stopped it is too close to the goal to go round
                _solidRoundsTaken++;
                Debug.Log("[Surgeo] Lap tool-solid: " + inst.name + " goes round what stopped it (" + tr.By + ") in '" + Phase + "' (" + way.Count + " points).");
            }
            _solidShortCount++;
            Vector3 end = tr.HasLast ? tr.Last : inst.Tip.position;
            Debug.LogWarning("[Surgeo] Lap tool-solid: " + inst.name + " stops short of its goal in '" + Phase + "' by " + (Vector3.Distance(end, to) * 1000f).ToString("0") + " mm: " + tr.By + " is in its way and no way round was found.");
        }

        /// <summary>
        /// No clear way to the goal (Way said so): not pushed through. Another free port whose shaft reaches the goal clear;
        /// else held back clear of tissue while the way may open (SolidOpenWay, or a wait), SolidRetries times; else along
        /// the goal's line only as far as the shaft is clear.
        /// </summary>
        IEnumerator SolidNoWay(LapInstrument inst, Trocar port, Vector3 to, float seconds, float roll, bool oriented, Vector3 up, int depth)
        {
            _solidNoWays++;
            var why = new System.Text.StringBuilder();
            Trocar alt = depth == 0 ? SolidFreePort(inst, port, to, why) : null;
            if (alt != null)
            {
                _solidSwaps++;
                Debug.Log("[Surgeo] Lap tool-solid: " + inst.name + " changes port in '" + Phase + "': no clear way from " + port.Label + "; from " + alt.Label + " its shaft reaches the goal clear (" + why + ").");
                yield return Withdraw(inst, 1.4f);
                yield return InsertInto(inst, alt, 0.055f, 2.2f);
                _solidSwap[inst] = (port, alt);
                port = alt;
                Vector3 f = inst.Tip.position;
                _solidNoWay = false;
                List<Vector3> w = Way(inst, port, f, to);
                if (!_solidNoWay) { yield return SolidGo(inst, port, f, to, w, seconds, roll, oriented, up, depth + 1); yield break; }
            }
            string others = why.Length > 0 ? why.ToString() : "none";
            for (int k = 1; k <= SolidRetries; k++)
            {
                Vector3 back = SolidHeldBack(inst, port, out float d);
                _solidWaits++;
                Debug.Log("[Surgeo] Lap surgeon: " + inst.name + " waits: no clear way to its goal in '" + Phase + "' (the other ports: " + others + "); held back clear of tissue " + (d * 1000f).ToString("0") +
                          " mm past the pivot of " + port.Label + ", try " + k + " of " + SolidRetries + (SolidOpenWay != null ? ", the way to be opened." : ", " + SolidWaitSeconds.ToString("0.0", CultureInfo.InvariantCulture) + " s."));
                Vector3 f0 = inst.Tip.position;
                if (Vector3.Distance(f0, back) > 0.0005f) yield return Tween(0.6f, s => SolidPlace(inst, port, Vector3.Lerp(f0, back, s), roll, oriented, up));
                if (SolidOpenWay != null) yield return SolidOpenWay(inst, to);
                else yield return Wait(SolidWaitSeconds);
                if (!SolidLineClear(inst, port, to)) continue;      // the goal's own line still passes tissue (checked quietly)
                Vector3 f = inst.Tip.position;
                _solidNoWay = false;
                List<Vector3> w = Way(inst, port, f, to);
                if (_solidNoWay) continue;
                Debug.Log("[Surgeo] Lap surgeon: " + inst.name + " has a clear way to its goal in '" + Phase + "' after waiting " + k + ".");
                yield return SolidGo(inst, port, f, to, w, seconds, roll, oriented, up, depth + 1);
                yield break;
            }
            // As far as is clear: along the goal's line to short of where its shaft first meets tissue.
            Vector3 part = SolidAsFar(inst, port, to, out float shortBy);
            _solidShortCount++;
            Vector3 g = inst.Tip.position;
            List<Vector3> pw = null;
            _solidNoWay = false;
            if (shortBy > 0.0005f) pw = Way(inst, port, g, part);
            if (shortBy <= 0.0005f || _solidNoWay)
            {
                Debug.LogWarning("[Surgeo] Lap surgeon: " + inst.name + " stops short: no clear way to its goal in '" + Phase + "' after " + SolidRetries + " waits; it stays held back, " + (Vector3.Distance(g, to) * 1000f).ToString("0") + " mm from the goal.");
                yield break;
            }
            Debug.LogWarning("[Surgeo] Lap surgeon: " + inst.name + " stops short: no clear way to its goal in '" + Phase + "' after " + SolidRetries + " waits; it goes along its goal's line only as far as its shaft is clear, " +
                             (shortBy * 1000f).ToString("0") + " mm short of the goal.");
            yield return SolidGo(inst, port, g, part, pw, seconds, roll, oriented, up, depth + 1);
        }

        /// <summary>A free working port the tool fits, is in, reaches the goal from, and whose straight shaft to it is clear (the nearest); why: each port's note.</summary>
        Trocar SolidFreePort(LapInstrument inst, Trocar port, Vector3 to, System.Text.StringBuilder why)
        {
            Func<Vec3, float> clearOf = SolidClearOf(inst);
            if (clearOf == null) return null;
            Trocar best = null;
            float bestReach = float.MaxValue;
            foreach (Trocar p in WorkingPorts)
            {
                if (p == null || p == port) continue;
                string note;
                bool taken = false;
                foreach (LapInstrument i in Tools) if (i != null && i != inst && i.Port == p) { taken = true; break; }
                float reach = Vector3.Distance(p.transform.position, to);
                if (taken) note = "taken";
                else if (!PlanFits(inst, p)) note = "too narrow";
                else if (p.Insertion < 0.99f) note = "not in";
                else if (reach > inst.TipDistance - 0.02f) note = "too far";
                else
                {
                    float b = InstrumentPath.BlockedLength(CoreConvert.ToVec3(p.transform.position), CoreConvert.ToVec3(to), clearOf, _pathSettings, _pathSettings.TipSpare);
                    note = b > 0f ? (b * 1000f).ToString("0") + " mm in tissue or by a shaft" : "clear";
                    if (b <= 0f && reach < bestReach) { bestReach = reach; best = p; }
                }
                why.Append(why.Length > 0 ? ", " : "").Append(p.Label).Append(' ').Append(note);
            }
            return best;
        }

        /// <summary>True when the shaft along the goal's own line from the port passes no tissue, shaft or static organ (its last TipSpare not counted).</summary>
        bool SolidLineClear(LapInstrument inst, Trocar port, Vector3 to)
        {
            Func<Vec3, float> clearOf = SolidClearOf(inst);
            return clearOf == null || InstrumentPath.PoseClear(CoreConvert.ToVec3(port.transform.position), CoreConvert.ToVec3(to), clearOf, _pathSettings, _pathSettings.TipSpare, out _);
        }

        /// <summary>The tip drawn back along its shaft until the whole shaft is clear (3 mm steps, not shallower than the planner's least depth); depth: past the pivot.</summary>
        Vector3 SolidHeldBack(LapInstrument inst, Trocar port, out float depth)
        {
            Vector3 pivot = port.transform.position, tip = inst.Tip.position, dir = tip - pivot;
            float d0 = dir.magnitude;
            depth = d0;
            if (d0 < 1e-4f) return tip;
            dir /= d0;
            float least = Mathf.Max(_pathSettings.MinDepth, port.Inside + 0.01f);
            Func<Vec3, float> clearOf = SolidClearOf(inst);
            if (clearOf == null || d0 <= least) return tip;
            for (float d = d0; d >= least; d -= 0.003f)
                if (InstrumentPath.PoseClear(CoreConvert.ToVec3(pivot), CoreConvert.ToVec3(pivot + dir * d), clearOf, _pathSettings, 0f, out _)) { depth = d; return pivot + dir * d; }
            depth = least;
            return pivot + dir * least;
        }

        /// <summary>The goal's line from the pivot to short of where its shaft first meets tissue, a shaft or a static organ (4 mm short, not shallower than the least depth); shortBy: how far short of the goal.</summary>
        Vector3 SolidAsFar(LapInstrument inst, Trocar port, Vector3 to, out float shortBy)
        {
            shortBy = 0f;
            Func<Vec3, float> clearOf = SolidClearOf(inst);
            Vector3 pivot = port.transform.position, dir = to - pivot;
            float len = dir.magnitude;
            if (clearOf == null || len < 1e-4f) return to;
            dir /= len;
            if (InstrumentPath.PoseClear(CoreConvert.ToVec3(pivot), CoreConvert.ToVec3(to), clearOf, _pathSettings, _pathSettings.TipSpare, out Vec3 at)) return to;
            float least = Mathf.Max(_pathSettings.MinDepth, port.Inside + 0.01f);
            float d = Mathf.Min(len, Mathf.Max(least, Vector3.Distance(CoreConvert.ToVector3(at), pivot) - 0.004f));
            shortBy = len - d;
            return pivot + dir * d;
        }
    }
}
