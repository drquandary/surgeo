using UnityEngine;

namespace Surgeo.Runtime
{
    // For the act guard (-surgeo-lap-act-guard 1, LapSurgeonBase.ActGuard.cs): the clearance of a point from the world's PARTICLE tissue
    // only (no static organ, no caller's field, not the wall's lining: the static wall under it is tool-solid's), with one organ left out
    // (the tissue the tool is dividing), from the latest position readback through the same 6 mm hash as ClearanceAt. Reading only; nothing in the simulation changes. Off: nothing calls it.
    public sealed partial class DissectWorld
    {
        /// <summary>The world's organ index of a data tissue (WorldTissue), or -1.</summary>
        public int OrganOf(ITissue tissue)
        {
            if (tissue == null) return -1;
            for (int i = 0; i < _organs.Count; i++) if (_organs[i].Data != null && ReferenceEquals(_organs[i].Data, tissue)) return i;
            return -1;
        }

        /// <summary>
        /// The clearance (m) of a point from the world's particles (the latest readback; distance to the nearest particle less its radius,
        /// negative inside), organ skip left out; organ: the nearest one's index (-1 for none within ClearanceCap). False when no recent
        /// readback is there (it is asked for; the caller then lets the pose be). The wall's lining is left out. Asks for the readback to go on.
        /// </summary>
        public bool ParticleClearance(Vector3 p, int skip, out float clearance, out int organ)
        {
            clearance = ClearanceCap; organ = -1;
            _posAsked = Time.unscaledTime;
            if (_posVersion <= 0 || _step - _posStep > 3 * PosEvery) { _posStep = -100000; return false; }      // stale or none: the next step reads the positions back
            Vector3[] x = _posX[_posVersion & 1];
            if (x == null) return false;
            if (_hashVersion != _posVersion) { ClearanceHashBuild(x); _hashVersion = _posVersion; }
            if (_hx == 0) return true;
            int i = Mathf.FloorToInt((p.x - _hashOrigin.x) / HashCell), j = Mathf.FloorToInt((p.y - _hashOrigin.y) / HashCell), k = Mathf.FloorToInt((p.z - _hashOrigin.z) / HashCell);
            float bestCentre = float.MaxValue;
            for (int ring = 0; ring <= 5; ring++)
            {
                for (int dk = -ring; dk <= ring; dk++) for (int dj = -ring; dj <= ring; dj++) for (int di = -ring; di <= ring; di++)
                {
                    if (Mathf.Max(Mathf.Abs(di), Mathf.Max(Mathf.Abs(dj), Mathf.Abs(dk))) != ring) continue;
                    int ci = i + di, cj = j + dj, ck = k + dk;
                    if (ci < 0 || cj < 0 || ck < 0 || ci >= _hx || cj >= _hy || ck >= _hz) continue;
                    int c = ci + _hx * (cj + _hy * ck);
                    for (int q = _hashStart[c]; q < _hashStart[c + 1]; q++)
                    {
                        int a = _hashItems[q];
                        int ox = (_info[a] >> 16) & 0xFFF;
                        if (ox == skip || (ox < _organs.Count && _organs[ox].Lining)) continue;
                        float centre = (x[a] - p).magnitude;
                        float pr = (_info[a] & FineBit) != 0 && _fine != null ? 0.5f * _fine.H : _radius;
                        if (centre - pr < clearance) { clearance = centre - pr; organ = ox; }
                        if (centre < bestCentre) bestCentre = centre;
                    }
                }
                if (bestCentre <= ring * HashCell) break;      // nothing in a farther ring can be nearer
            }
            return true;
        }
    }
}
