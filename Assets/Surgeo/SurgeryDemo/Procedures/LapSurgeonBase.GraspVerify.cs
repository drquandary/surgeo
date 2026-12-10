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
    /// "-surgeo-lap-grasp-verify 1" (default off): a grasp of tissue the world holds must prove itself before the plan
    /// goes on. In run N7 both graspers closed 11 and 43 mm from the gall bladder, ExposeWorldGrasp took the last try
    /// "all the same" (0 surface points in reach), the world registered a hold slot with nothing in it, the plan logged
    /// "holds" and kept both ports occupied by empty graspers; the clip applier then had no way in.
    /// With the switch on:
    ///  1. no grasp is taken with fewer than GraspVerifyPoints (3, -surgeo-lap-grasp-verify-points N) of the tissue's
    ///     surface points within the grasp's reach of the closed jaws (the expose path's last-try fallback, the plain world
    ///     grasp and the authored grasp all ask this);
    ///  2. after the hold is taken: the world's particles of that tissue within the grasp's reach of the jaws (the latest
    ///     position readback, by distance: the world keeps its held set on the GPU only) must be more than 0;
    ///  3. after the grasper's retract: the surface points that were in its jaws must have followed the jaws at least
    ///     GraspVerifyMoveMm (5, -surgeo-lap-grasp-verify-mm) along the jaws' move and at least half of it.
    /// A failure is a plan "NOT DONE" line; the grasper lets go (so the plan withdraws it: no port is left occupied by an
    /// empty grasper), its later retract is not played, and every later action that works on tissue (not an effect,
    /// look, grasp, retract or release) is not played either: the exposure it depends on is not there.
    /// Generic: no organ, case or step names; the numbers come from the description and the switches.
    /// Logs start with "[Surgeo] Lap grasp-verify".
    /// </summary>
    public abstract partial class LapSurgeonBase
    {
        static readonly bool GraspVerifyOn = Arg1("-surgeo-lap-grasp-verify");
        static readonly int GraspVerifyPoints = ArgN("-surgeo-lap-grasp-verify-points") >= 1f ? Mathf.RoundToInt(ArgN("-surgeo-lap-grasp-verify-points")) : 3;
        static readonly float GraspVerifyMoveMm = ArgN("-surgeo-lap-grasp-verify-mm") > 0f ? ArgN("-surgeo-lap-grasp-verify-mm") : 5f;
        const float GraspVerifyFollow = 0.5f;       // the share of the jaws' move the held tissue must follow

        bool _gvAnnounced;
        readonly HashSet<LapInstrument> _gvBroken = new HashSet<LapInstrument>();
        string _gvExposureLost;       // why the exposure is not there (null while it stands)
        readonly Dictionary<LapInstrument, (ITissue t, List<int> idx, string name)> _gvGrip = new Dictionary<LapInstrument, (ITissue, List<int>, string)>();
        Vector3 _gvHeld0, _gvTip0;
        int _gvHeldPts;
        bool _gvOk;

        void GraspVerifyAnnounce()
        {
            if (_gvAnnounced) return;
            _gvAnnounced = true;
            Debug.Log("[Surgeo] Lap grasp-verify: on (-surgeo-lap-grasp-verify 1): a grasp is taken only with at least " + GraspVerifyPoints + " surface points of its tissue within the grasp's reach of the closed jaws; once taken, the world's particles of that tissue within reach of the jaws must be more than 0; after the retract the held tissue must follow the jaws at least "
                      + GraspVerifyMoveMm.ToString("0.0") + " mm and " + (GraspVerifyFollow * 100f).ToString("0") + " % of their move. Else NOT DONE: the grasper lets go and comes out, its retract and every later action on tissue are not played.");
        }

        /// <summary>The tissue's surface points within reach of the point now, and the nearest one's distance (gap).</summary>
        static List<int> GraspVerifyNear(ITissue t, Vector3 at, float reach, out float gap)
        {
            var idx = new List<int>();
            gap = float.MaxValue;
            if (t == null) return idx;
            for (int i = 0; i < t.PointCount; i++)
            {
                float d = Vector3.Distance(t.PointNow(i), at);
                if (d < gap) gap = d;
                if (d <= reach) idx.Add(i);
            }
            return idx;
        }

        /// <summary>The world's particles of the tissue within reach of the point (the latest position readback); -1 when there is none to read.</summary>
        static int GraspVerifyParticles(ITissue t, Vector3 at, float reach)
        {
            DissectWorld w = DissectWorld.Instance;
            if (w == null || t == null) return -1;
            int organ = w.OrganOf(t);
            if (organ < 0 || !w.TryPositions(out Vector3[] x, out int[] og, out _) || x == null || og == null) return -1;
            int n = 0, m = Mathf.Min(x.Length, og.Length);
            float r2 = reach * reach;
            for (int a = 0; a < m; a++) if (og[a] == organ && (x[a] - at).sqrMagnitude <= r2) n++;
            return n;
        }

        /// <summary>
        /// Before a grasp is taken: true (and NOT DONE logged, the tool marked) when fewer than need surface points lie
        /// within reach of the closed jaws. The caller then does not call Grasp and lets the jaws open (GraspVerifyLetGo).
        /// </summary>
        bool GraspVerifyRefuses(ProcedureAction x, PlanStructure s, LapInstrument tool, int points, float gap, float reach, int need, string how)
        {
            GraspVerifyAnnounce();
            if (points >= need) return false;
            string why = "the jaws closed " + (gap * 1000f).ToString("0.0") + " mm from " + s.Name + "'s surface with " + points + " of its surface points within the grasp's reach "
                         + (reach * 1000f).ToString("0.0") + " mm (at least " + need + " needed" + (string.IsNullOrEmpty(how) ? "" : ", " + how) + "): no grasp taken";
            GraspVerifyBreak(x, tool, why);
            return true;
        }

        /// <summary>After the hold was taken: the particles in reach must be more than 0 (else NOT DONE and the grasper lets go). Sets _gvOk.</summary>
        IEnumerator GraspVerifyHeld(ProcedureAction x, PlanStructure s, LapInstrument tool, List<int> idx, float reach)
        {
            GraspVerifyAnnounce();
            _gvOk = false;
            if (!WorldHolding(tool)) { GraspVerifyBreak(x, tool, "the world took no hold (all holds used, or not built)"); yield break; }
            yield return Wait(0.5f);      // the hold is picked on the GPU at the next step; the positions are read back every few steps
            Vector3 tip = tool.Tip.position;
            int n = GraspVerifyParticles(s.World, tip, reach);
            _gvGrip[tool] = (s.World, idx ?? new List<int>(), s.Name);
            if (n == 0)
            {
                GraspVerifyBreak(x, tool, "the hold is on but no particle of " + s.Name + " lies within the grasp's reach " + (reach * 1000f).ToString("0.0") + " mm of the jaws (by distance, the latest readback)");
                yield return GraspVerifyLetGo(tool);
                yield break;
            }
            _gvOk = true;
            Debug.Log("[Surgeo] Lap grasp-verify: " + tool.name + " holds " + s.Name + ": " + (idx != null ? idx.Count : 0) + " surface points in the jaws at the close, "
                      + (n < 0 ? "particles not read back (no check)" : n + " particles within " + (reach * 1000f).ToString("0.0") + " mm of the jaws") + ".");
        }

        /// <summary>
        /// The plain world grasp (PlanActWorldBody's, without -surgeo-lap-expose) with the checks: the same approach (the
        /// tissue's surface nearest the port within 12 mm of the place, the jaws 4 mm off it, then 1 mm into it), then the
        /// count before the hold and the particles after it.
        /// </summary>
        IEnumerator GraspVerifyPlainWorld(ProcedureAction x, PlanStructure s, LapInstrument tool, Trocar port, Vector3 c)
        {
            ITissue t = s.World;
            Vector3 toPort = (port.transform.position - c).normalized;
            Vector3 surface = c;
            float best = float.MaxValue;
            for (int i = 0; i < t.PointCount; i++)
            {
                Vector3 p = t.PointNow(i);
                if ((p - c).sqrMagnitude > 0.012f * 0.012f) continue;
                float score = -Vector3.Dot(p - c, toPort);
                if (score < best) { best = score; surface = p; }
            }
            yield return Jaws(tool, 1f, 0.3f);
            yield return MoveTip(tool, port, surface + toPort * 0.004f, 1.6f);
            yield return MoveTip(tool, port, surface - toPort * 0.001f, 0.8f);
            yield return Jaws(tool, 0.15f, 0.3f);
            float reach = ExposeGraspReach(s.GrabRadius);
            List<int> idx = GraspVerifyNear(t, tool.Tip.position, reach, out float gap);
            if (GraspVerifyRefuses(x, s, tool, idx.Count, gap, reach, GraspVerifyPoints, null)) { yield return GraspVerifyLetGo(tool); yield break; }
            bool held = t.Grasp(tool.Tip.position, s.GrabRadius, PlanOwner(tool), tool.Tip);
            if (held) _worldHeld[tool] = s;
            Debug.Log("[Surgeo] Plan (world): " + tool.name + (held ? " holds " : " could not hold ") + s.Name + " within " + (s.GrabRadius * 1000f).ToString("0.0") + " mm of its tip.");
            yield return GraspVerifyHeld(x, s, tool, idx, reach);
        }

        /// <summary>The jaws open and let go of what they hold (world and old holds); the plan then withdraws the empty grasper.</summary>
        IEnumerator GraspVerifyLetGo(LapInstrument tool)
        {
            if (tool == null) yield break;
            yield return Jaws(tool, 1f, 0.3f);
            if (WorldHolding(tool)) WorldLetGo(tool);
            if (Holding(tool)) LetGo(PlanOwner(tool));
            _exposeGrip.Remove(tool);
            _gvGrip.Remove(tool);
        }

        /// <summary>A failed grasp or retract: NOT DONE, the tool marked (its retract skipped) and the exposure lost (later work skipped).</summary>
        void GraspVerifyBreak(ProcedureAction x, LapInstrument tool, string why)
        {
            if (tool != null) _gvBroken.Add(tool);
            if (_gvExposureLost == null) _gvExposureLost = (tool != null ? tool.name : "a grasper") + "'s " + x.Verb + " failed in '" + Phase + "'";
            Debug.LogWarning("[Surgeo] Lap grasp-verify: FAILED " + x.Verb + (tool != null ? " with " + tool.name : "") + (string.IsNullOrEmpty(x.Structure) ? "" : " on " + x.Structure) + ": " + why + ".");
            PlanFail(x, "grasp-verify: " + why);
        }

        /// <summary>RunPlan: true (NOT DONE logged) for an action not to be played: a retract of a grasper whose grasp failed; any work on tissue after the exposure failed.</summary>
        bool GraspVerifySkips(ProcedureAction x)
        {
            if (x == null) return false;
            LapInstrument tool = string.IsNullOrEmpty(x.Tool) ? null : PlanToolOf(x.Tool);
            if (x.Verb == "retract" && tool != null && _gvBroken.Contains(tool))
            {
                PlanFail(x, "grasp-verify: not played, its grasp was not verified");
                return true;
            }
            if (_gvExposureLost == null || x.Verb == "effect" || x.Verb == "look" || x.Verb == "grasp" || x.Verb == "retract" || x.Verb == "release") return false;
            PlanFail(x, "grasp-verify: not played, the exposure it needs is not there (" + _gvExposureLost + ")");
            return true;
        }

        /// <summary>Before the retract verb's move: where the tissue in the jaws is.</summary>
        void GraspVerifyBeforeRetract(LapInstrument tool)
        {
            _gvTip0 = tool != null && tool.Tip != null ? tool.Tip.position : Vector3.zero;
            _gvHeld0 = GraspVerifyGripCentre(tool, out _gvHeldPts);
        }

        Vector3 GraspVerifyGripCentre(LapInstrument tool, out int count)
        {
            count = 0;
            (ITissue t, List<int> idx) g;
            if (_gvGrip.TryGetValue(tool, out var gv)) g = (gv.t, gv.idx);
            else if (_exposeGrip.TryGetValue(tool, out var ge)) g = ge;
            else return Vector3.zero;
            if (g.t == null || g.idx == null) return Vector3.zero;
            Vector3 sum = Vector3.zero;
            foreach (int i in g.idx) if (i >= 0 && i < g.t.PointCount && !g.t.IsGone(i)) { sum += g.t.PointNow(i); count++; }
            return count > 0 ? sum / count : Vector3.zero;
        }

        /// <summary>After the retract verb's move: the held tissue must have followed the jaws (else NOT DONE, the grasper lets go and the exposure is lost).</summary>
        IEnumerator GraspVerifyAfterRetract(ProcedureAction x, LapInstrument tool, Vector3 asked)
        {
            GraspVerifyAnnounce();
            string shortWhy = _auShortWhy;      // -surgeo-lap-authored 1: the authored retract was held short (LapSurgeonBase.Authored.cs)
            _auShortWhy = null;
            if (tool == null || tool.Tip == null) yield break;
            if (!HoldsAnything(tool)) { GraspVerifyBreak(x, tool, "it holds nothing"); yield break; }
            if (_gvHeldPts == 0)
            {
                Debug.Log("[Surgeo] Lap grasp-verify: " + tool.name + "'s retract not measured: no surface points were recorded in its jaws (an old soft-body hold).");
                if (shortWhy != null) GraspVerifyBreak(x, tool, shortWhy);
                yield break;
            }
            yield return Wait(0.4f);      // the points are read back every few steps
            Vector3 tipMove = tool.Tip.position - _gvTip0;
            Vector3 held1 = GraspVerifyGripCentre(tool, out int pts);
            float jaws = tipMove.magnitude;
            float along = jaws > 1e-5f ? Vector3.Dot(held1 - _gvHeld0, tipMove / jaws) : 0f;
            bool ok = along * 1000f >= GraspVerifyMoveMm && along >= GraspVerifyFollow * jaws;
            string words = tool.name + "'s held tissue (" + pts + " surface points) followed " + (along * 1000f).ToString("0.0") + " mm of the jaws' " + (jaws * 1000f).ToString("0.0") + " mm (asked " + (asked.magnitude * 1000f).ToString("0.0") + " mm)";
            if (ok && shortWhy != null) { GraspVerifyBreak(x, tool, shortWhy + " (" + words + "; it keeps its hold)"); yield break; }
            if (ok) { Debug.Log("[Surgeo] Lap grasp-verify: " + words + ": the retraction holds."); yield break; }
            GraspVerifyBreak(x, tool, words + "; at least " + GraspVerifyMoveMm.ToString("0.0") + " mm and " + (GraspVerifyFollow * 100f).ToString("0") + " % needed");
            yield return GraspVerifyLetGo(tool);
        }
    }
}
