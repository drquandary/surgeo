using System.Collections.Generic;
using UnityEngine;

namespace Surgeo.Runtime
{
    // Two measures of a tool, shared by the shaft-guard and tool-solid (LapSurgeonBase) and the self-check (r) here, so the guard and the
    // gate judge a pose alike. Both off by default; off, every measure is as before.
    //
    // "-surgeo-lap-jaws-true 1": a tool WITH jaws has its working end measured as its jaws are: a capsule of the closed jaws' radius (the
    //    jaw meshes' farthest vertex from the tool's axis, 3.5 mm for the 10 mm clip applier) whose rounded end lies at the jaws' far end.
    //    Before, the working end was a capsule of the SHAFT's radius from the hinge to the jaws' far end, so its rounded end reached one
    //    shaft radius past the jaws (5 mm past for the 10 mm clip applier): with the clip site 2 mm short of the tip, the measure went
    //    about 10 mm past the vessel into whatever it lies on (run N4: every clip site "its working end 4.2 to 12 mm into" the liver or
    //    the gall bladder, from the one port the applier can use; no clip was placed). Tool-solid's working end against the static organs
    //    (1.3 shaft radii + 0.5 mm, from a sphere at the far end) is taken the same way, from the jaws' radius.
    // "-surgeo-lap-burn-shaft 1": a burning tool with NO jaws (the hook) has its shaft measured to 3 mm short of the hinge while it burns,
    //    as when it does not. Before, every tool "at work" had its shaft judged only to 10 mm short of the hinge (the room left for the
    //    tissue a pair of jaws holds, which bunches there) and its working end left out for the tissue it works on, so the last ~21 mm of
    //    the hook (2 mm past the tip, the 9 mm wire, 10 mm of shaft) could lie in the organ it works on unmeasured. Run N4, the gall
    //    bladder taken off its bed (the bed lies behind the gall bladder from the epigastric port): each stroke took the hook's end
    //    through the gall bladder unmeasured, and when the energy went off (r) found its shaft in a 20 mm tunnel of it.
    public sealed partial class DissectWorld
    {
        public static readonly bool JawsTrueOn = SurgeoCommandLine.RawValue("-surgeo-lap-jaws-true") == "1";
        public static readonly bool BurnShaftOn = SurgeoCommandLine.RawValue("-surgeo-lap-burn-shaft") == "1";
        static readonly Dictionary<LapInstrument, float> s_JawRadius = new Dictionary<LapInstrument, float>();

        [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.AfterSceneLoad)]
        static void JawsTrueAnnounce()
        {
            if (JawsTrueOn)
                Debug.Log("[Surgeo] jaws-true on (-surgeo-lap-jaws-true 1): a jawed tool's working end is measured as its closed jaws (their radius, the rounded end at the jaws' far end), by the shaft-guard, tool-solid and (r); a clip or tie puts the jaws' far end the structure's half-width + 1 mm past its centre.");
            if (BurnShaftOn)
                Debug.Log("[Surgeo] burn-shaft on (-surgeo-lap-burn-shaft 1): a burning tool with no jaws has its shaft measured to 3 mm short of the hinge while it burns too (the shaft-guard and (r)).");
        }

        /// <summary>The closed jaws' radius about the tool's axis (m): their meshes' farthest vertex from it; 0 when the tool has no jaws. Cached.</summary>
        public static float JawRadius(LapInstrument li)
        {
            if (li == null || (li.JawA == null && li.JawB == null)) return 0f;
            if (s_JawRadius.TryGetValue(li, out float r)) return r;
            r = 0f;
            foreach (Transform jaw in new[] { li.JawA, li.JawB })
            {
                if (jaw == null) continue;
                foreach (MeshFilter f in jaw.GetComponentsInChildren<MeshFilter>(true))
                {
                    if (f.sharedMesh == null || !f.sharedMesh.isReadable) continue;
                    // the jaw's own frame: z along the jaw from the hinge, x and y across (a jaw turns about x as it opens and is
                    // turned about z for the other side, neither of which changes this); its scale as the transform has it
                    float sc = Mathf.Abs(f.transform.lossyScale.x);
                    foreach (Vector3 v in f.sharedMesh.vertices) r = Mathf.Max(r, Mathf.Sqrt(v.x * v.x + v.y * v.y) * sc);
                }
            }
            s_JawRadius[li] = r;
            return r;
        }

        /// <summary>
        /// -surgeo-lap-jaws-true: the working end capsule hinge to end of radius r taken as the closed jaws: r the jaws' radius (never more
        /// than r), end drawn back by it so the rounded end lies at the jaws' far end (never behind the hinge). Unchanged when off or jawless.
        /// </summary>
        public static void JawsTrueEnd(LapInstrument li, Vector3 hinge, ref Vector3 end, ref float r)
        {
            if (!JawsTrueOn) return;
            float rj = JawRadius(li);
            if (rj <= 0f) return;
            rj = Mathf.Min(rj, r);
            Vector3 d = end - hinge;
            float len = d.magnitude;
            if (len < 1e-5f) { r = rj; return; }
            d /= len;
            end = hinge + d * Mathf.Max(0.001f, len - rj);
            r = rj;
        }

        /// <summary>-surgeo-lap-burn-shaft: true for a tool with no jaws that holds nothing (its shaft is judged to the hinge's spare at work too).</summary>
        public static bool BurnShaftFull(LapInstrument li) => BurnShaftOn && li != null && li.JawA == null && li.JawB == null && !li.Holding;
    }
}
