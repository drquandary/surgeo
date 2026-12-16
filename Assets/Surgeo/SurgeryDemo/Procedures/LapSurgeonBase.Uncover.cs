using System.Collections.Generic;
using UnityEngine;
using Surgeo.Runtime;

namespace Surgeo.Demo
{
    /// <summary>
    /// Two plan switches for the operative area (both off by default; off, every pose and stroke is as before). Generic: no organ, case or
    /// step names in any decision. Logs: "[Surgeo] Lap clip-pose:", "[Surgeo] Lap seam-offset:".
    ///
    /// "-surgeo-lap-jaws-true 1" (DissectWorld.JawsTrue.cs; its measures are there): a clip or tie is put on with the jaws' far end the
    ///    structure's half-width + 1 mm past the structure's centre along the shaft, not with the tip 2 mm past it (the 10 mm clip applier's
    ///    jaws reach 3 mm past its tip: their far end lay 5 mm past the vessel's centre, in whatever the vessel lies on). Never deeper than
    ///    before, and the centre always at least 2 mm inside the jaws from the hinge. The approach check (LapSurgeonBase.Approach.cs) judges
    ///    the same pose the clip then takes (WorldClip). A jawless applier (a loop) keeps the 2 mm.
    /// "-surgeo-lap-seam-offset-mm D" (with the shaft-guard): a sheet's join line (seam_X: where the sheet lies joined on another tissue) is
    ///    worked D mm into the sheet from the seam, not on the seam itself: each stroke point is moved, at rest, D mm toward the sheet's own
    ///    points round it (square to the line), then read where the sheet is now. Run N4: the hook's working end at the seam on the cystic
    ///    duct was measured "8 mm into Cystic duct (particles round it)": a seam lies ON its partner, so a tool working exactly on it is in
    ///    its partner (the measure leaves out only the sheet it works on), the guard held the hook 22 mm short and no join was let go. A
    ///    surgeon divides the peritoneum beside the duct. The joins are still let go only where the jaws came within the guard's reach
    ///    (3 mm, -surgeo-lap-shaft-guard-reach-mm) of the seam's own points, so D must stay under that (it is capped at reach - 0.5 mm).
    ///    The approach and exposure checks judge the same offset points.
    /// </summary>
    public abstract partial class LapSurgeonBase
    {
        static readonly float SeamOffsetM = Mathf.Max(0f, ArgN("-surgeo-lap-seam-offset-mm")) * 0.001f;
        readonly HashSet<string> _clipPoseSaid = new HashSet<string>(), _seamOffsetSaid = new HashSet<string>();

        [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.AfterSceneLoad)]
        static void UncoverAnnounce()
        {
            if (SeamOffsetM > 0f)
                Debug.Log("[Surgeo] Lap seam-offset on (-surgeo-lap-seam-offset-mm " + (SeamOffsetM * 1000f).ToString("0.0") + "): a sheet's join line is worked " + (SeamOffsetCap(SeamOffsetM) * 1000f).ToString("0.0") +
                          " mm into the sheet beside the seam (the joins let go only where the jaws came within " + (ShaftReachTol * 1000f).ToString("0.0") + " mm of the seam's points)" + (ShaftGuardOn ? "." : "; NOTE: without -surgeo-lap-shaft-guard 1 the joins are let go along the line wherever the jaws went."));
        }

        /// <summary>The offset used: SeamOffsetM, never more than the guard's reach less 0.5 mm.</summary>
        float ActiveSeamOffset => _replayTrial > 1 && _replayOffset >= 0f ? _replayOffset : SeamOffsetM;
        static float SeamOffsetCap(float requested) => Mathf.Min(requested, Mathf.Max(0f, ShaftReachTol - 0.0005f));
        float SeamOffsetEff => SeamOffsetCap(ActiveSeamOffset);

        /// <summary>
        /// -surgeo-lap-jaws-true: how far (m) past the structure's centre along the shaft the tip of a clip or tie applier goes: so its jaws'
        /// far end is the structure's half-width + 1 mm past the centre; never more than ApTipPast, never so far back that the centre lies less
        /// than 2 mm in front of the hinge. ApTipPast when off, for a jawless applier, or for no structure.
        /// </summary>
        float ClipTipPast(LapInstrument applier, PlanStructure s)
        {
            if (!DissectWorld.JawsTrueOn || applier == null || applier.Tip == null || s == null || DissectWorld.JawRadius(applier) <= 0f) return ApTipPast;
            float reach = Mathf.Max(0.002f, applier.JawReach());
            float behind = Mathf.Max(0f, applier.Tip.localPosition.z - SolidWorkZ(applier));      // hinge to tip
            float past = Mathf.Clamp(Mathf.Max(0f, s.HalfWidth) + 0.001f - reach, -Mathf.Max(0f, behind - 0.002f), ApTipPast);
            if (_clipPoseSaid.Add(s.Name))
            {
                Debug.Log("[Surgeo] Lap clip-pose (-surgeo-lap-jaws-true 1): " + applier.name + " on " + s.Name + ": the tip " + (past * 1000f).ToString("0.0") + " mm past the centre (was " + (ApTipPast * 1000f).ToString("0.0") +
                          "): the jaws reach " + (reach * 1000f).ToString("0.0") + " mm past the tip, so their far end lies " + ((past + reach) * 1000f).ToString("0.0") + " mm past it (half-width " + (s.HalfWidth * 1000f).ToString("0.0") +
                          " mm + 1), " + ((behind + past) * 1000f).ToString("0.0") + " mm from the hinge; closed jaws' radius " + (DissectWorld.JawRadius(applier) * 1000f).ToString("0.0") + " mm (shaft " + (applier.ShaftRadius * 1000f).ToString("0.0") + ").");
            }
            return past;
        }

        /// <summary>
        /// -surgeo-lap-seam-offset-mm: the rest point (world) of a join line's point k moved SeamOffsetEff into the sheet: toward the centroid of
        /// the sheet's own rest points within 6 mm of it, square to the line there (no farther than that centroid). The point itself when off,
        /// when the line is not a join line, or when the sheet's points round it give no side.
        /// </summary>
        Vector3 SeamOffsetRest(PlanStructure s, string line, Vector3[] restLine, int k)
        {
            Vector3 p = restLine[k];
            if (SeamOffsetEff <= 0f || s == null || s.World == null || WorldLineKind(s, line) != "join") return p;
            ITissue t = s.World;
            Vector3 tan = restLine[Mathf.Min(k + 1, restLine.Length - 1)] - restLine[Mathf.Max(k - 1, 0)];
            if (tan.sqrMagnitude < 1e-12f) return p;
            tan.Normalize();
            Vector3 sum = Vector3.zero; int n = 0;
            const float near2 = 0.006f * 0.006f;
            for (int i = 0; i < t.PointCount; i++)
            {
                Vector3 q = t.RestPoint(i);
                if ((q - p).sqrMagnitude > near2) continue;
                sum += q; n++;
            }
            if (n < 3) return p;
            Vector3 v = sum / n - p;
            v -= tan * Vector3.Dot(v, tan);
            float len = v.magnitude;
            if (len < 0.0005f) return p;
            return p + v / len * Mathf.Min(SeamOffsetEff, len);
        }

        /// <summary>WorldDivideGlue's stroke ends a and b for points from and to: moved into the sheet beside the seam (SeamOffsetRest), read now; unchanged when off.</summary>
        void SeamOffsetStroke(PlanStructure s, string line, Vector3[] rest, int from, int to, ref Vector3 a, ref Vector3 b)
        {
            if (SeamOffsetEff <= 0f || s == null || s.World == null || WorldLineKind(s, line) != "join") return;
            Vector3 ra = SeamOffsetRest(s, line, rest, from), rb = SeamOffsetRest(s, line, rest, to);
            Vector3 na = s.World.Now(ra, 0.004f), nb = s.World.Now(rb, 0.004f);
            if (_seamOffsetSaid.Add(s.Name + "/" + line))
            {
                Debug.Log("[Surgeo] Lap seam-offset: " + s.Name + " '" + line + "': the strokes run beside the seam, in the sheet: the first stroke's ends moved " + (Vector3.Distance(ra, rest[from]) * 1000f).ToString("0.0") + " and " +
                          (Vector3.Distance(rb, rest[to]) * 1000f).ToString("0.0") + " mm at rest (" + (Vector3.Distance(na, a) * 1000f).ToString("0.0") + " and " + (Vector3.Distance(nb, b) * 1000f).ToString("0.0") + " mm now).");
            }
            a = na; b = nb;
        }
    }
}
