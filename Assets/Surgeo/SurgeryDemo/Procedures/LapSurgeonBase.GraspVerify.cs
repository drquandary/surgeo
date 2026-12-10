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
    ///  2. after the hold is taken, the held set itself is read back from the GPU (DissectWorld.HeldRead.cs, as NVIDIA's grasp
    ///     counts its held slots): the hold is asked again ("re-armed") every reading until it holds at least
    ///     GraspVerifyHeldMin (3, -surgeo-lap-grasp-verify-held N) particles of the tissue, for at most 1 s (else "empty
    ///     capture"); then for 0.5 s every reading must keep that many, at least half of what it holds must be of that tissue
    ///     (else "wrong patch") and their median distance from the jaws must stay within the grasp's reach + 2 mm (else "not
    ///     in the jaws"). Without a held-set reading (world not built) the old count by distance stands in, logged so;
    ///  3. after the grasper's retract: the surface points that were in its jaws must have followed the jaws at least
    ///     GraspVerifyMoveMm (5, -surgeo-lap-grasp-verify-mm) along the jaws' move and at least half of it, and at least half
    ///     of the particles captured in 2. must still be within 2 mm of their place in the jaws (else "retention loss").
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
        static readonly int GraspVerifyHeldMin = ArgN("-surgeo-lap-grasp-verify-held") >= 1f ? Mathf.RoundToInt(ArgN("-surgeo-lap-grasp-verify-held")) : 3;
        const float GraspVerifyArmSec = 1f, GraspVerifyQualifySec = 0.5f, GraspVerifyKeepMm = 2f;
        // the particles a grasper captured (2.) and their places in its tip's frame, for the retention check (3.)
        readonly Dictionary<LapInstrument, (List<int> ids, Vector3[] local)> _gvCap = new Dictionary<LapInstrument, (List<int>, Vector3[])>();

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
            Debug.Log("[Surgeo] Lap grasp-verify: on (-surgeo-lap-grasp-verify 1): a grasp is taken only with at least " + GraspVerifyPoints + " surface points of its tissue within the grasp's reach of the closed jaws; once taken, the GPU's held set is read back: the hold is re-armed until it holds at least "
                      + GraspVerifyHeldMin + " particles of that tissue (" + GraspVerifyArmSec.ToString("0.0") + " s at most), keeps them " + GraspVerifyQualifySec.ToString("0.0") + " s in the jaws, and after the retract the held tissue must follow the jaws at least "
                      + GraspVerifyMoveMm.ToString("0.0") + " mm and " + (GraspVerifyFollow * 100f).ToString("0") + " % of their move with half the captured particles within " + GraspVerifyKeepMm.ToString("0.0") + " mm of their place in the jaws. Else NOT DONE: the grasper lets go and comes out, its retract and every later action on tissue are not played.");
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

        /// <summary>
        /// After the hold was taken: the GPU's held set (DissectWorld.HeldTry) must come to hold at least GraspVerifyHeldMin particles
        /// of the tissue (the hold re-armed at every reading, GraspVerifyArmSec at most) and keep them in the jaws for
        /// GraspVerifyQualifySec; else NOT DONE and the grasper lets go. Sets _gvOk.
        /// </summary>
        IEnumerator GraspVerifyHeld(ProcedureAction x, PlanStructure s, LapInstrument tool, List<int> idx, float reach)
        {
            GraspVerifyAnnounce();
            _gvOk = false;
            _gvCap.Remove(tool);
            if (!WorldHolding(tool)) { GraspVerifyBreak(x, tool, "the world took no hold (all holds used, or not built)"); yield break; }
            _gvGrip[tool] = (s.World, idx ?? new List<int>(), s.Name);
            DissectWorld w = DissectWorld.Instance;
            ITissue t = s.World;
            int owner = PlanOwner(tool);
            int organ = w != null ? w.OrganOf(t) : -1;
            int since = w != null ? w.StepNow + 2 : 0;
            int rearms = 0, n = 0, all = 0;
            bool read = false;
            List<int> ids = null;
            // 1. armed until it holds: every fresh reading of the held set, the hold asked again where the jaws are
            for (float e = 0f; w != null && organ >= 0 && e < GraspVerifyArmSec; e += Time.fixedDeltaTime)
            {
                yield return _wait;
                if (!w.HeldTry(owner, since, out ids)) continue;
                read = true;
                GraspVerifyCount(w, ids, organ, out n, out all);
                if (n >= GraspVerifyHeldMin) break;
                t.Grasp(tool.Tip.position, s.GrabRadius, owner, tool.Tip);
                rearms++;
                since = w.StepNow + 2;
            }
            if (!read)
            {
                // no held-set reading (no world, or the tissue is not in it): the old count by distance
                yield return Wait(0.5f);
                int c = GraspVerifyParticles(t, tool.Tip.position, reach);
                if (c == 0) { GraspVerifyBreak(x, tool, "the hold is on but no particle of " + s.Name + " lies within the grasp's reach " + (reach * 1000f).ToString("0.0") + " mm of the jaws (by distance, the held set not read back)"); yield return GraspVerifyLetGo(tool); yield break; }
                _gvOk = true;
                Debug.Log("[Surgeo] Lap grasp-verify: " + tool.name + " holds " + s.Name + ": " + (idx != null ? idx.Count : 0) + " surface points in the jaws at the close, " + (c < 0 ? "particles not read back (no check)" : c + " particles within " + (reach * 1000f).ToString("0.0") + " mm of the jaws (by distance; the held set not read back)") + ".");
                yield break;
            }
            if (n < GraspVerifyHeldMin)
            {
                GraspVerifyBreak(x, tool, "empty capture: the hold took " + n + " particles of " + s.Name + " (" + all + " in all) in " + GraspVerifyArmSec.ToString("0.0") + " s, re-armed " + rearms + " times; at least " + GraspVerifyHeldMin + " needed");
                yield return GraspVerifyLetGo(tool);
                yield break;
            }
            // 2. qualified: held, of the tissue and in the jaws, at every reading for GraspVerifyQualifySec
            string bad = null;
            float worstMed = 0f;
            int least = n;
            for (float e = 0f; e < GraspVerifyQualifySec && bad == null; e += Time.fixedDeltaTime)
            {
                yield return _wait;
                if (!w.HeldTry(owner, w.StepNow - 1, out ids)) continue;
                GraspVerifyCount(w, ids, organ, out n, out all);
                least = Mathf.Min(least, n);
                float med = GraspVerifyMedian(w, ids, organ, tool.Tip.position);
                worstMed = Mathf.Max(worstMed, med);
                if (n < GraspVerifyHeldMin) bad = "retention loss while qualifying: " + n + " particles of " + s.Name + " held (" + GraspVerifyHeldMin + " needed)";
                else if (n * 2 < all) bad = "wrong patch: " + n + " of the " + all + " held particles are of " + s.Name;
                else if (med > reach + GraspVerifyKeepMm * 0.001f) bad = "not in the jaws: the held particles' median distance from them is " + (med * 1000f).ToString("0.0") + " mm (at most " + ((reach + GraspVerifyKeepMm * 0.001f) * 1000f).ToString("0.0") + ")";
            }
            if (bad != null) { GraspVerifyBreak(x, tool, bad); yield return GraspVerifyLetGo(tool); yield break; }
            // the capture: the held particles of the tissue and their places in the tip's frame
            if (w.HeldTry(owner, w.StepNow - 4, out ids) && w.TryPositions(out Vector3[] px, out int[] og, out _) && px != null && og != null)
            {
                var keep = new List<int>();
                foreach (int i in ids) if (i < og.Length && og[i] == organ) keep.Add(i);
                var local = new Vector3[keep.Count];
                for (int k = 0; k < keep.Count; k++) local[k] = tool.Tip.InverseTransformPoint(px[keep[k]]);
                _gvCap[tool] = (keep, local);
            }
            _gvOk = true;
            Debug.Log("[Surgeo] Lap grasp-verify: " + tool.name + " holds " + s.Name + ": " + (idx != null ? idx.Count : 0) + " surface points in the jaws at the close; the GPU's held set: " + least + "+ particles of it (" + all + " held in all), re-armed " + rearms
                      + " times, their median distance from the jaws at most " + (worstMed * 1000f).ToString("0.0") + " mm over " + GraspVerifyQualifySec.ToString("0.0") + " s: qualified.");
        }

        /// <summary>Of the held ids: those of the organ (n) and all (all), by the latest position readback's organ array.</summary>
        static void GraspVerifyCount(DissectWorld w, List<int> ids, int organ, out int n, out int all)
        {
            n = 0; all = ids != null ? ids.Count : 0;
            if (ids == null || !w.TryPositions(out _, out int[] og, out _) || og == null) return;
            foreach (int i in ids) if (i < og.Length && (og[i] == organ || og[i] == -1 - organ)) n++;
        }

        /// <summary>The median distance from the point of the held particles of the organ (latest readback); 0 when none.</summary>
        static float GraspVerifyMedian(DissectWorld w, List<int> ids, int organ, Vector3 at)
        {
            if (ids == null || ids.Count == 0 || !w.TryPositions(out Vector3[] x, out int[] og, out _) || x == null || og == null) return 0f;
            var d = new List<float>();
            foreach (int i in ids) if (i < x.Length && i < og.Length && (og[i] == organ || og[i] == -1 - organ)) d.Add(Vector3.Distance(x[i], at));
            if (d.Count == 0) return 0f;
            d.Sort();
            return d[d.Count / 2];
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
            _gvCap.Remove(tool);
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
            // retention (NVIDIA's retention_loss): at least half the captured particles within GraspVerifyKeepMm of their place in the jaws
            if (_gvCap.TryGetValue(tool, out var cap) && cap.ids.Count > 0 && DissectWorld.Instance != null && DissectWorld.Instance.TryPositions(out Vector3[] px, out _, out _) && px != null)
            {
                int kept = 0;
                for (int k = 0; k < cap.ids.Count; k++) if (cap.ids[k] < px.Length && Vector3.Distance(px[cap.ids[k]], tool.Tip.TransformPoint(cap.local[k])) <= GraspVerifyKeepMm * 0.001f) kept++;
                words += "; " + kept + " of the " + cap.ids.Count + " captured particles within " + GraspVerifyKeepMm.ToString("0.0") + " mm of their place in the jaws";
                if (kept * 2 < cap.ids.Count) { ok = false; words += " (retention loss)"; }
            }
            if (ok && shortWhy != null) { GraspVerifyBreak(x, tool, shortWhy + " (" + words + "; it keeps its hold)"); yield break; }
            if (ok) { Debug.Log("[Surgeo] Lap grasp-verify: " + words + ": the retraction holds."); yield break; }
            GraspVerifyBreak(x, tool, words + "; at least " + GraspVerifyMoveMm.ToString("0.0") + " mm and " + (GraspVerifyFollow * 100f).ToString("0") + " % needed");
            yield return GraspVerifyLetGo(tool);
        }
    }
}
