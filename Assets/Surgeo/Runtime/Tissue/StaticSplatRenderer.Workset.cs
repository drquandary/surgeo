using UnityEngine;

namespace Surgeo.Runtime
{
    // -surgeo-world-workset 1 (default off; DissectWorld.Workset.cs): the stomach, duodenum, colon, bowel, mesentery and mesocolon are static
    // scenery now, and most of them lie in the static level set's "operative region" (the data tissues' box grown by -surgeo-static-levelset-near,
    // 60 mm a side), where every organ took the world's N (4: 0.5 mm voxels, about as many splats as the world gave them). With the workset an
    // organ in that region takes the world's N only when one of its vertices lies within -surgeo-world-workset-static-near-mm (20) of the data
    // tissues' own box; the rest of the region takes N 2 (1 mm voxels, the static path's own far N: about an eighth of the splats). The lining
    // (Inward) keeps the old rule. The region itself is unchanged (the static-solid field's box, StaticSolid.Ensure, is built from it).
    // Geometry only, no names. Off: always true (the old N).
    public sealed partial class StaticSplatRenderer
    {
        static bool s_WsBoxKnown; static Bounds s_WsBox;
        static int s_WsNearCount, s_WsFarCount;

        /// <summary>False when the workset is on and no vertex of this organ lies within reach of the data tissues' box (the far N then); true otherwise.</summary>
        private bool WorksetStaticNear(Vector3[] v)
        {
            if (!DissectWorld.WorksetOn || Inward || v == null || v.Length == 0) return true;
            if (DissectWorld.BandEntry(name)) return true;      // -surgeo-world-workset-band: a banded organ's remainder takes the world's N, as its world piece does (no seam in the splat size); false when off
            if (!s_WsBoxKnown)      // the data tissues' box, once they exist (until then the old N)
            {
                foreach (WorldTissue t in WorldTissue.All)
                {
                    if (t == null) continue;
                    Renderer r = t.GetComponent<Renderer>();
                    if (r == null) continue;
                    if (!s_WsBoxKnown) { s_WsBox = r.bounds; s_WsBoxKnown = true; } else s_WsBox.Encapsulate(r.bounds);
                }
            }
            if (!s_WsBoxKnown) return true;
            float reach = Arg("-surgeo-world-workset-static-near-mm", 20f) * 1e-3f, r2 = reach * reach, best = float.MaxValue;
            Matrix4x4 l2w = transform.localToWorldMatrix;
            int stride = Mathf.Max(1, v.Length / 20000);
            for (int i = 0; i < v.Length; i += stride)
            {
                float d = s_WsBox.SqrDistance(l2w.MultiplyPoint3x4(v[i]));
                if (d < best) best = d;
                if (d <= r2) { s_WsNearCount++; return true; }
            }
            s_WsFarCount++;
            Debug.Log("[Surgeo] world workset: static '" + name + "' lies " + (Mathf.Sqrt(best) * 1e3f).ToString("0") + " mm from the data tissues' box (over " + (reach * 1e3f).ToString("0") +
                      " mm): its level set at N 2, not the world's (" + s_WsFarCount + " so far, " + s_WsNearCount + " near kept).");
            return false;
        }
    }
}
