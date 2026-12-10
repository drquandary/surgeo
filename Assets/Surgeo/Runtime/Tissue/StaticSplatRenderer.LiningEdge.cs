using System.Collections.Generic;
using UnityEngine;

namespace Surgeo.Runtime
{
    // "-surgeo-static-lining-edge-mm E" (default 0: off; with -surgeo-static-lining-mm T): the lining's triangles within E mm of one of its
    // free edges (an edge only one triangle has, the vertices welded by place) are thickened only the thin rule's 2 voxels away from the
    // cavity, not T: the slab tapers off at the lining's rims.
    // Why (run N5, 12-09, sheet of stills 07 to 15): the window the scene's -surgeo-lining-uncover-mm cut in the lining round the operative
    // area showed crumbly orange edges, clumps of splats with gaps between them. At a free edge the lining's triangles curl and their side
    // is unsure (OrientAway's vote is per component), and the slab T deep (6 mm on 1 mm voxels) marched from a curled rim turns it into
    // lumps on both sides; the bake's pocket rule then opens holes in the thick lumps (interior cells deeper than 4.5 voxels made outside).
    // A rim 2 voxels thick has neither. The rest of the lining keeps its T deep slab; nothing changes away from its rims.
    // One line per baked lining: "[Surgeo] static-lining-edge: ...". Off: LiningEdgeNear is not called.
    public sealed partial class StaticSplatRenderer
    {
        static readonly float s_LiningEdgeM = Arg("-surgeo-static-lining-edge-mm", 0f) / 1000f;

        /// <summary>
        /// Per triangle: true when its centre lies within reach (mesh-local units) of a vertex on a free edge (an edge of one triangle; the
        /// vertices welded by place first, so a seam of split vertices is not an edge). near: how many are; freeEdges: the free edges found.
        /// </summary>
        static bool[] LiningEdgeNear(Vector3[] v, int[] tris, float reach, out int near, out int freeEdges)
        {
            near = 0; freeEdges = 0;
            int nt = tris.Length / 3;
            var flag = new bool[nt];
            if (nt == 0 || reach <= 0f) return flag;
            // weld by place (1e-6 of the mesh's units)
            var weld = new int[v.Length];
            var at = new Dictionary<(long, long, long), int>(v.Length);
            for (int i = 0; i < v.Length; i++)
            {
                var key = ((long)Mathf.Round(v[i].x * 1e6f), (long)Mathf.Round(v[i].y * 1e6f), (long)Mathf.Round(v[i].z * 1e6f));
                if (!at.TryGetValue(key, out int w)) { w = i; at[key] = w; }
                weld[i] = w;
            }
            var edges = new Dictionary<long, int>(3 * nt);
            for (int t = 0; t < nt; t++)
                for (int e = 0; e < 3; e++)
                {
                    int a = weld[tris[3 * t + e]], b = weld[tris[3 * t + (e + 1) % 3]];
                    if (a == b) continue;
                    long k = a < b ? ((long)a << 32) | (uint)b : ((long)b << 32) | (uint)a;
                    edges.TryGetValue(k, out int c); edges[k] = c + 1;
                }
            // the free edges' vertices in a hash of cells reach across
            var cells = new Dictionary<(int, int, int), List<Vector3>>();
            var seen = new HashSet<int>();
            foreach (var kv in edges)
            {
                if (kv.Value != 1) continue;
                freeEdges++;
                int a = (int)(kv.Key >> 32), b = (int)(kv.Key & 0xFFFFFFFF);
                foreach (int q in new[] { a, b })
                {
                    if (!seen.Add(q)) continue;
                    var ck = (Mathf.FloorToInt(v[q].x / reach), Mathf.FloorToInt(v[q].y / reach), Mathf.FloorToInt(v[q].z / reach));
                    if (!cells.TryGetValue(ck, out List<Vector3> l)) cells[ck] = l = new List<Vector3>(4);
                    l.Add(v[q]);
                }
            }
            if (freeEdges == 0) return flag;
            float r2 = reach * reach;
            for (int t = 0; t < nt; t++)
            {
                Vector3 c = (v[tris[3 * t]] + v[tris[3 * t + 1]] + v[tris[3 * t + 2]]) / 3f;
                int ci = Mathf.FloorToInt(c.x / reach), cj = Mathf.FloorToInt(c.y / reach), ck = Mathf.FloorToInt(c.z / reach);
                bool hit = false;
                for (int dk = -1; dk <= 1 && !hit; dk++) for (int dj = -1; dj <= 1 && !hit; dj++) for (int di = -1; di <= 1 && !hit; di++)
                {
                    if (!cells.TryGetValue((ci + di, cj + dj, ck + dk), out List<Vector3> l)) continue;
                    for (int i = 0; i < l.Count; i++) if ((l[i] - c).sqrMagnitude <= r2) { hit = true; break; }
                }
                if (hit) { flag[t] = true; near++; }
            }
            return flag;
        }
    }
}
