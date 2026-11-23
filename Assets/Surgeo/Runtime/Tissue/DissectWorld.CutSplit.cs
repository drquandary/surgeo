using System.Collections.Generic;
using Unity.Mathematics;
using UnityEngine;

namespace Surgeo.Runtime
{
    public sealed partial class DissectWorld : MonoBehaviour
    {
        // ---- -surgeo-world-cut-split 1: a splat's corners stay on its own side of a cut.
        // The paper draws each splat from its own particle's region, and a cut refills the slots of the other side's particles with
        // clones of this side's (xpbd_3d_lsm_region_cut_cs.glsl:466-467, :486-487; quad_splat_ms.glsl:374, :397-398), so a splat never
        // blends both sides. DEVIATION (D-B3a): we have no clones; the corners across the cut are dropped and the weights of those
        // left renormalised (the affine of the remaining corners extrapolates). A splat left with none is carried by its own particle.
        static readonly bool s_CutSplit = Arg("-surgeo-world-cut-split", 0f) > 0.5f;
        readonly Dictionary<long, long> _splitCache = new Dictionary<long, long>();
        int _splitSplats, _splitDropped;

        void SplitSplatCorners(int gi, int a, Vector3[] x, in Sweep w)
        {
            WSplat sp = _splatsA[gi];
            int[] nn = { sp.N0.x, sp.N0.y, sp.N0.z, sp.N0.w, sp.N1.x, sp.N1.y, sp.N1.z, sp.N1.w };
            float[] wn = { sp.W0.x, sp.W0.y, sp.W0.z, sp.W0.w, sp.W1.x, sp.W1.y, sp.W1.z, sp.W1.w };
            int dropped = 0; float sum = 0f;
            for (int q = 0; q < 8; q++)
            {
                int k = nn[q];
                if (k >= 0 && wn[q] > 0f && k != a)
                {
                    long key = (long)a * _nodes + k;
                    bool crosses;
                    if (_splitCache.TryGetValue(key, out long v) && (v >> 1) == _stamp) crosses = (v & 1) != 0;
                    else
                    {
                        crosses = Crosses(x[a], x[k], in w);
                        if (_splitCache.Count > 400000) _splitCache.Clear();
                        _splitCache[key] = ((long)_stamp << 1) | (crosses ? 1L : 0L);
                    }
                    if (crosses) { nn[q] = -1; wn[q] = 0f; dropped++; continue; }
                }
                if (nn[q] >= 0) sum += wn[q];
            }
            if (dropped == 0) return;
            if (!(sum > 1e-6f))
            {
                for (int q = 0; q < 8; q++) { nn[q] = -1; wn[q] = 0f; }
                nn[0] = a; wn[0] = 1f;
            }
            else for (int q = 0; q < 8; q++) if (nn[q] >= 0) wn[q] /= sum;
            sp.N0 = new int4(nn[0], nn[1], nn[2], nn[3]); sp.N1 = new int4(nn[4], nn[5], nn[6], nn[7]);
            sp.W0 = new float4(wn[0], wn[1], wn[2], wn[3]); sp.W1 = new float4(wn[4], wn[5], wn[6], wn[7]);
            _splatsA[gi] = sp; _dirtySplats.Add(gi);
            int first = -1; for (int q = 0; q < 8 && first < 0; q++) if (nn[q] >= 0) first = nn[q];
            _splatNode0[gi] = first;
            _splitSplats++; _splitDropped += dropped;
        }

        void SplitLog(string organ)
        {
            if (_splitSplats == 0) return;
            Debug.Log("[Surgeo] cut-split: " + organ + ": " + _splitSplats + " splats dropped " + _splitDropped + " corners across the cut (so far).");
        }
    }
}
