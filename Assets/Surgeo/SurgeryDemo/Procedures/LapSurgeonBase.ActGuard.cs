using System;
using System.Collections.Generic;
using System.Globalization;
using UnityEngine;
using Surgeo.Core;
using Surgeo.Core.Deformable;
using Surgeo.Runtime;

namespace Surgeo.Demo
{
    /// <summary>
    /// "-surgeo-lap-act-guard 1" (off by default): an act is done only where the tool is. Run K1 (12-04): with tool-solid the clip applier
    /// stopped 16 to 115 mm short of its goal and the clip was closed anyway where the jaws stopped (the drawn clips floated in front of the
    /// gall bladder's neck; the world's clip took particles picked by the plan, not by the jaws); the scissors stopped 24 mm short and the cut
    /// was still made; the hook electrode ended 12 mm inside the liver (particle tissue: tool-solid checks the static organs and the other
    /// tools only). With it on:
    /// (A) a clip is closed, a tie tied and a cut across a tube made only when the jaws are AT the structure: the jaws (the segment from their
    ///     hinge to their far end) within the structure's radius + ActSpare (2 mm) of the structure's centre where the act aims, and of the
    ///     structure's nearest point now. Else the act is not done: one line "[Surgeo] Lap act-guard: TOOL VERB on STRUCTURE not done: jaws N mm
    ///     from it (WHAT STOPPED IT)", the tool backs off, the plan's "Plan: NOT DONE" line says so, and the plan goes on with its next action.
    /// (B) a burning tool (the hook, the sealer, or any tool while Active) does not take a pose whose working end (hinge to far end, the
    ///     shaft's radius) would lie more than ActBurnEnter (1 mm) inside the world's particle tissue, the tissue it is dividing left out, and
    ///     deeper than it lies now: it stops at its last such pose on the line (as tool-solid's gate: it may slide along or come out). The
    ///     depth is read from the world's particle readback (DissectWorld.ParticleClearance, ClearanceAt's hash without the static organs).
    /// Generic: no organ, case or step names in any decision. Off: none of this runs and every act is as before.
    /// </summary>
    public abstract partial class LapSurgeonBase
    {
        static readonly string s_ActGuardRaw = SurgeoCommandLine.RawValue("-surgeo-lap-act-guard");
        public static readonly bool ActGuardOn = s_ActGuardRaw == "1";
        static float ActArg(string flag, float fallback) =>
            float.TryParse(SurgeoCommandLine.RawValue(flag), NumberStyles.Float, CultureInfo.InvariantCulture, out float v) && v >= 0f ? v : fallback;
        /// <summary>The jaws may be this far (m) past the structure's radius from it ("-surgeo-lap-act-guard-spare-mm", 2).</summary>
        static readonly float ActSpare = 0.001f * ActArg("-surgeo-lap-act-guard-spare-mm", 2f);
        /// <summary>A burning tool's working end may go this far (m) into particle tissue it is not dividing ("-surgeo-lap-act-guard-burn-mm", 1).</summary>
        static readonly float ActBurnEnter = 0.001f * ActArg("-surgeo-lap-act-guard-burn-mm", 1f);

        // The world organ the tool now at work is dividing (left out of (B)); -1: none. Set for the length of a world action (PlanActWorld).
        int _actTargetOrgan = -1;
        LapInstrument _actTargetTool;
        string _actTargetName = "";

        sealed class ActTrack { public Vector3 Last; public bool HasLast, Stopped; public string By = ""; public int LogFrame = -1000; }
        readonly Dictionary<LapInstrument, ActTrack> _actTrack = new Dictionary<LapInstrument, ActTrack>();
        int _actDone, _actRefused, _actBurnStops, _actBurnFrames, _actRefusedNow;
        string _actLastWhy = "";

        /// <summary>The one line at the start (Awake) when the switch is on.</summary>
        void ActGuardStart()
        {
            if (!ActGuardOn) return;
            Debug.Log("[Surgeo] Lap act-guard on (-surgeo-lap-act-guard 1): a clip, a tie or a cut across a tube is made only with the jaws within the structure's radius + " +
                      (ActSpare * 1000f).ToString("0.0", CultureInfo.InvariantCulture) + " mm of it (else not done, logged, the plan goes on); a burning tool's working end may go " +
                      (ActBurnEnter * 1000f).ToString("0.0", CultureInfo.InvariantCulture) + " mm into particle tissue it is not dividing, no deeper.");
        }

        /// <summary>Once a step (Done): what the guard did.</summary>
        void ActGuardStepReport()
        {
            if (!ActGuardOn) return;
            Debug.Log("[Surgeo] Lap act-guard in '" + Phase + "': acts done at the structure " + _actDone + ", not done (jaws away from it) " + _actRefused +
                      "; burning tool stopped by particle tissue " + _actBurnStops + " times (" + _actBurnFrames + " frames held).");
            _actDone = _actRefused = _actBurnStops = _actBurnFrames = 0;
        }

        /// <summary>A world action begins (PlanActWorld): the tissue its tool divides is left out of (B).</summary>
        void ActGuardBegin(ITissue tissue, string name, LapInstrument tool)
        {
            if (!ActGuardOn) return;
            DissectWorld w = DissectWorld.Instance;
            _actTargetOrgan = w != null ? w.OrganOf(tissue) : -1;
            _actTargetTool = tool;
            _actTargetName = name ?? "";
            _actRefusedNow = 0;
        }

        void ActGuardEnd()
        {
            if (!ActGuardOn) return;
            _actTargetOrgan = -1; _actTargetTool = null; _actTargetName = "";
        }

        // ------------------------------------------------------------------ (A) the jaws at the structure

        /// <summary>The jaws' segment now: from their hinge (the hook's wire) to their far end (as tool-solid's working end).</summary>
        void ActJaws(LapInstrument tool, out Vector3 hinge, out Vector3 end)
        {
            Vector3 axis = tool.transform.forward;
            hinge = tool.transform.TransformPoint(new Vector3(0f, 0f, SolidWorkZ(tool)));
            end = tool.Tip.position + axis * Mathf.Max(0.002f, tool.JawReach());
            if (Vector3.Dot(end - hinge, axis) < 0.002f) end = hinge + axis * 0.002f;
        }

        /// <summary>What held the tool short of its goal, as far as is known (tool-solid, this guard, the planner, the press).</summary>
        string ActWhy(LapInstrument tool)
        {
            var parts = new List<string>(4);
            if (_actTrack.TryGetValue(tool, out ActTrack at) && at.Stopped) parts.Add("held back by particle tissue: " + at.By);
            if (SolidOn && _solidTrack.TryGetValue(tool, out SolidTrack st) && (st.Stopped || st.StoppedInMove) && st.By.Length > 0) parts.Add("tool-solid stopped it at " + st.By);
            if (tool.MustReach) parts.Add("the planner found no clear way to its goal");
            if (tool.Retract > 0.0005f) parts.Add("drawn back " + (tool.Retract * 1000f).ToString("0") + " mm by the press");
            return parts.Count > 0 ? string.Join("; ", parts) : "its move ended there";
        }

        /// <summary>
        /// (A): true when the switch is off, or when the tool's jaws are at the structure: the jaws' segment within radius + ActSpare of the
        /// act's centre and of the structure's nearest point now (pointCount/pointAt: the structure's points; none: the centre alone). Logged
        /// either way when on; a refusal is counted and its reason kept (ActLastWhy) for the plan's NOT DONE line.
        /// </summary>
        bool ActJawsAt(LapInstrument tool, string verb, string structure, Vector3 centre, float radius, int pointCount, Func<int, Vector3> pointAt)
        {
            if (!ActGuardOn) return true;
            if (tool == null || tool.Tip == null) return true;
            ActJaws(tool, out Vector3 hinge, out Vector3 end);
            float allowed = Mathf.Max(0f, radius) + ActSpare;
            float dCentre = SolidPointSeg(centre, hinge, end);
            float dPoint = float.MaxValue;
            if (pointAt != null)
                for (int i = 0; i < pointCount; i++) dPoint = Mathf.Min(dPoint, SolidPointSeg(pointAt(i), hinge, end));
            bool havePoints = dPoint < float.MaxValue;
            bool ok = dCentre <= allowed && (!havePoints || dPoint <= allowed);
            string nums = "centre " + (dCentre * 1000f).ToString("0.0", CultureInfo.InvariantCulture) + " mm, nearest point " + (havePoints ? (dPoint * 1000f).ToString("0.0", CultureInfo.InvariantCulture) + " mm" : "unknown") +
                          ", allowed " + (allowed * 1000f).ToString("0.0", CultureInfo.InvariantCulture) + " mm (radius " + (radius * 1000f).ToString("0.0", CultureInfo.InvariantCulture) + " + " + (ActSpare * 1000f).ToString("0.0", CultureInfo.InvariantCulture) + ")";
            if (ok)
            {
                _actDone++; _actRefusedNow = 0;
                Debug.Log("[Surgeo] Lap act-guard: " + tool.name + " " + verb + " on " + structure + " in '" + Phase + "': jaws at it (" + nums + ").");
                return true;
            }
            _actRefused++; _actRefusedNow = 1;
            float miss = Mathf.Max(dCentre, havePoints ? dPoint : 0f);
            string why = ActWhy(tool);
            _actLastWhy = "jaws " + (miss * 1000f).ToString("0", CultureInfo.InvariantCulture) + " mm from it (" + why + ") (act-guard)";
            Debug.LogWarning("[Surgeo] Lap act-guard: " + tool.name + " " + verb + " on " + structure + " not done: jaws " + (miss * 1000f).ToString("0", CultureInfo.InvariantCulture) + " mm from it (" + why + "; " + nums + ") in '" + Phase + "'.");
            return false;
        }

        /// <summary>(A) on a world tissue: its surface points now.</summary>
        bool ActJawsAtWorld(LapInstrument tool, string verb, string structure, ITissue t, Vector3 centre, float radius) =>
            !ActGuardOn || ActJawsAt(tool, verb, structure, centre, radius, t != null ? t.PointCount : 0, t != null ? (Func<int, Vector3>)t.PointNow : null);

        /// <summary>(A) on an old soft body: its particles now.</summary>
        protected bool ActJawsAtBody(LapInstrument tool, string verb, string structure, SoftBodyObject body, Vector3 centre, float radius)
        {
            if (!ActGuardOn) return true;
            int n = body != null && body.State != null ? body.State.ParticleCount : 0;
            return ActJawsAt(tool, verb, structure, centre, radius, n, n > 0 ? (Func<int, Vector3>)(i => body.GetParticleWorldPosition(i)) : null);
        }

        /// <summary>The reason of the last refusal, for the plan's NOT DONE line.</summary>
        protected string ActLastWhy => _actLastWhy;

        /// <summary>" (the reason)" when the guard's last check in this action refused the act (then cleared); "" otherwise and when off.</summary>
        string ActTakeNote()
        {
            if (!ActGuardOn || _actRefusedNow == 0) return "";
            _actRefusedNow = 0;
            return " (" + _actLastWhy + ")";
        }

        // ------------------------------------------------------------------ (B) a burning tool and particle tissue

        bool ActBurner(LapInstrument inst) => inst.Tool == LapTool.Hook || inst.Tool == LapTool.Sealer || inst.Active;

        /// <summary>
        /// How far (m) the working end at a pose (tip, through the pivot) lies inside particle tissue it is not dividing (the most over samples
        /// 2 mm apart from its hinge to its far end; the shaft's radius less the particle clearance); NaN when the world's positions are not known.
        /// </summary>
        float ActBurnPen(LapInstrument inst, Vector3 pivot, float inside, Vector3 tip, int skip, out int organ)
        {
            organ = -1;
            DissectWorld w = DissectWorld.Instance;
            if (w == null) return float.NaN;
            SolidPoseOf(inst, pivot, inside, tip, out _, out Vector3 hinge, out Vector3 end);
            Vector3 axis = (tip - pivot).normalized;
            if (inst.WireHook)
            {
                var wire = PredictWire(inst, pivot, tip);
                float straight = ActSegment(w, inst, pivot, inside, skip, axis, wire.Root, wire.Bend, LapInstrument.WireRadius, out organ);
                float bend = ActSegment(w, inst, pivot, inside, skip, axis, wire.Bend, wire.End, LapInstrument.WireRadius, out int other);
                if (float.IsNaN(straight) || float.IsNaN(bend)) return float.NaN;
                if (bend > straight) { organ = other; return bend; }
                return straight;
            }
            return ActSegment(w, inst, pivot, inside, skip, axis, hinge, end, inst.ShaftRadius, out organ);
        }

        float ActSegment(DissectWorld w, LapInstrument inst, Vector3 pivot, float inside, int skip, Vector3 axis,
                         Vector3 hinge, Vector3 end, float r, out int organ)
        {
            organ = -1;
            float len = Vector3.Distance(hinge, end), worst = float.NegativeInfinity;
            int n = inst.WireHook ? Mathf.CeilToInt(len / 0.0005f) : Mathf.Clamp(Mathf.CeilToInt(len / 0.002f), 1, 12);
            for (int k = 0; k <= n; k++)
            {
                Vector3 q = Vector3.Lerp(hinge, end, (float)k / n);
                if (Vector3.Dot(q - pivot, axis) < inside + 0.005f) continue;      // in its cannula or just out of it (the wall round it)
                float pen; int o;
                if (PressOn) { if (!PressBurnAt(w, inst, q, skip, r, out pen, out o)) return float.NaN; }      // -surgeo-lap-press-mm: free particles pressed (LapSurgeonBase.Press.cs)
                else { if (!w.ParticleClearance(q, skip, out float c, out o)) return float.NaN; pen = r - c; }
                if (pen > worst) { worst = pen; organ = o; }
            }
            return worst;
        }

        /// <summary>
        /// (B): the tip a burning tool's pose may take (Through): want, unless its working end there would lie more than ActBurnEnter inside
        /// particle tissue it is not dividing and deeper than now; then the farthest pose towards want on the line from where it is that does not.
        /// </summary>
        Vector3 ActBurnGate(LapInstrument inst, Trocar port, Vector3 want)
        {
            if (!ActGuardOn || inst == null || port == null || inst.Tip == null || inst.Tool == LapTool.Scope || !ActBurner(inst) || HoldsAnything(inst)) return want;
            Vector3 pivot = port.transform.position;
            float inside = port.Inside;
            if (Vector3.Distance(want, pivot) <= inside + 0.002f) return want;      // in its cannula
            int skip = inst == _actTargetTool && ContactWorking(inst) ? _actTargetOrgan : -1;
            if (!_actTrack.TryGetValue(inst, out ActTrack tr)) _actTrack[inst] = tr = new ActTrack();
            float penWant = ActBurnPen(inst, pivot, inside, want, skip, out int organ);
            if (float.IsNaN(penWant) || penWant <= ActBurnEnter) { tr.Last = want; tr.HasLast = true; tr.Stopped = false; return want; }
            Vector3 now = inst.Tip.position;
            Vector3 cur = tr.HasLast && Vector3.Distance(tr.Last, now) <= inst.Retract + 0.001f ? tr.Last : now;
            float penCur = Vector3.Distance(cur, pivot) <= inside + 0.002f ? float.NegativeInfinity : ActBurnPen(inst, pivot, inside, cur, skip, out _);
            if (float.IsNaN(penCur)) penCur = float.NegativeInfinity;
            float limit = Mathf.Max(ActBurnEnter, penCur) + 1e-5f;
            if (penWant <= limit) { tr.Last = want; tr.HasLast = true; tr.Stopped = false; return want; }
            float lo = 0f, hi = 1f;
            for (int k = 0; k < 6; k++)
            {
                float mid = 0.5f * (lo + hi);
                Vector3 q = Vector3.Lerp(cur, want, mid);
                float pq = Vector3.Distance(q, pivot) <= inside + 0.002f ? float.NegativeInfinity : ActBurnPen(inst, pivot, inside, q, skip, out _);
                if (float.IsNaN(pq) || pq <= limit) lo = mid; else hi = mid;
            }
            Vector3 kept = Vector3.Lerp(cur, want, lo);
            DissectWorld w = DissectWorld.Instance;
            string what = (organ >= 0 && w != null ? w.OrganName(organ) : null) ?? "particle tissue";
            if (!tr.Stopped)
            {
                _actBurnStops++;
                if (Time.frameCount - tr.LogFrame > 30)
                {
                    tr.LogFrame = Time.frameCount;
                    Debug.Log("[Surgeo] Lap act-guard: " + inst.name + " stopped in '" + Phase + "': its working end would go " + (penWant * 1000f).ToString("0.0", CultureInfo.InvariantCulture) + " mm into " + what +
                              " (particle tissue" + (skip >= 0 ? ", not " + _actTargetName + " which it divides" : "") + "; it may go " + (ActBurnEnter * 1000f).ToString("0.0", CultureInfo.InvariantCulture) +
                              " mm); held " + (Vector3.Distance(kept, want) * 1000f).ToString("0.0", CultureInfo.InvariantCulture) + " mm short of the pose asked.");
                }
            }
            _actBurnFrames++;
            tr.Stopped = true; tr.By = what;
            tr.Last = kept; tr.HasLast = true;
            return kept;
        }
    }
}
