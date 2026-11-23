using System.Collections.Generic;
using UnityEngine;

namespace Surgeo.Runtime
{
    public sealed partial class DissectWorld : MonoBehaviour
    {
        /// <summary>
        /// -surgeo-world-divide-bridges: what still joins the two sides of a division line on a sheet. The line is a polyline (rest, world). Each
        /// of the sheet's particles within 10 mm of it takes a side: the sign of its offset from the line's nearest point along the sheet's across
        /// direction (the main axis of those offsets, the sheet being thin), with a dead band of a quarter of a particle spacing. A block that is on and
        /// holds particles of both sides, its nearest point on the line inside the line's extent (a reach past its ends), is a bridge: the flood
        /// (Pieces) goes from one side to the other through it. restMeans gets each bridge's mean rest place of the sheet's particles in it; the
        /// return is their number. Nothing changes.
        /// </summary>
        public int FindBridges(WorldTissue sheet, Vector3[] restLine, float reach, List<Vector3> restMeans)
        {
            restMeans.Clear();
            int organ = LiveOrgan(sheet);
            if (!_built || organ < 0 || _organNodes == null || _organNodes[organ] == null || restLine == null || restLine.Length < 2 || _regOn == null) return 0;
            const float near = 0.010f;
            float total = 0f; for (int k = 0; k + 1 < restLine.Length; k++) total += (restLine[k + 1] - restLine[k]).magnitude;
            // the nearest point of the line to a rest place: its offset, and how far along the line it is (clamped ends read as outside)
            void Nearest(Vector3 p, out Vector3 off, out float alongLine, out bool inside)
            {
                float best = float.MaxValue, run = 0f; off = Vector3.zero; alongLine = 0f; inside = false;
                for (int k = 0; k + 1 < restLine.Length; k++)
                {
                    Vector3 ab = restLine[k + 1] - restLine[k]; float l = ab.magnitude;
                    if (l < 1e-9f) continue;
                    Vector3 dir = ab / l;
                    float u = Vector3.Dot(p - restLine[k], dir);
                    float uc = Mathf.Clamp(u, 0f, l);
                    Vector3 q = restLine[k] + dir * uc, d = p - q;
                    float dd = d.sqrMagnitude;
                    if (dd < best)
                    {
                        best = dd; alongLine = run + uc;
                        off = d - Vector3.Dot(d, dir) * dir;      // across the line (its own part along dropped)
                        inside = u >= -reach && u <= l + reach;
                    }
                    run += l;
                }
            }
            // the sheet's across direction: the main axis of the offsets (power iteration on their covariance)
            var offs = new List<Vector3>();
            foreach (int a in _organNodes[organ])
            {
                if ((_info[a] & Loose) != 0) continue;
                Nearest(_rest[a], out Vector3 off, out _, out _);
                if (off.magnitude <= near) offs.Add(off);
            }
            if (offs.Count < 8) return 0;
            float cxx = 0, cxy = 0, cxz = 0, cyy = 0, cyz = 0, czz = 0;
            foreach (Vector3 o in offs) { cxx += o.x * o.x; cxy += o.x * o.y; cxz += o.x * o.z; cyy += o.y * o.y; cyz += o.y * o.z; czz += o.z * o.z; }
            Vector3 c = (offs[0].sqrMagnitude > 1e-12f ? offs[0] : Vector3.right).normalized;
            for (int it = 0; it < 24; it++)
            {
                Vector3 n = new Vector3(cxx * c.x + cxy * c.y + cxz * c.z, cxy * c.x + cyy * c.y + cyz * c.z, cxz * c.x + cyz * c.y + czz * c.z);
                if (n.sqrMagnitude < 1e-20f) break;
                c = n.normalized;
            }
            float dead = 0.25f * (_organs[organ].Fine && _fine != null ? _fine.H : _h);
            var seen = new HashSet<int>();
            foreach (int a0 in _organNodes[organ])
            {
                if ((_info[a0] & Loose) != 0) continue;
                for (int sl = 0; sl < NR; sl++)
                {
                    int r0 = _nodeRegA[NR * a0 + sl];
                    if (r0 < 0) continue;
                    for (int part = -1; part < 2; part++)
                    {
                        int r = part < 0 ? r0 : _regAltA[2 * r0 + part];
                        if (r < 0 || _regOn[r] == 0 || !seen.Add(r)) continue;
                        bool pos = false, neg = false, inLine = false; Vector3 sum = Vector3.zero; int n = 0;
                        for (int q = 0; q < 64; q++)
                        {
                            int a = _regNodesA[r * 64 + q];
                            if (a < 0 || (_info[a] & Loose) != 0 || ((_info[a] >> 16) & 0xFFF) != organ) continue;
                            Nearest(_rest[a], out Vector3 off, out _, out bool inside);
                            if (off.magnitude > near) continue;
                            float side = Vector3.Dot(off, c);
                            if (side > dead) pos = true; else if (side < -dead) neg = true;
                            if (inside) inLine = true;
                            sum += _rest[a]; n++;
                        }
                        if (pos && neg && inLine && n > 0) restMeans.Add(sum / n);
                    }
                }
            }
            return restMeans.Count;
        }
    }
}
