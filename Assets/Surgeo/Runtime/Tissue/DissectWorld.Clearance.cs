using System;
using System.Collections.Generic;
using UnityEngine;
using Debug = UnityEngine.Debug;

namespace Surgeo.Runtime
{
    // Clearance of a point from tissue, for the scope (-surgeo-scope-free 1, LapDirector) and the lens check of the self-test (f):
    // the least of the distance to the nearest particle of the world (minus its radius: the particles are centres, the tissue reaches a
    // radius past them) from the latest position readback, through a spatial hash of 6 mm cells, and the depth of the static organs on the
    // paper surface (StaticSplatRenderer.Depth.cs: minus the depth inside, so the distance outside up to 31 mm). Negative inside.
    // The static anatomy that is not on the paper surface is measured by the caller's own field (ExtraClearance, set by LapDirector).
    public sealed partial class DissectWorld
    {
        public static readonly bool ScopeFree = SurgeoCommandLine.RawValue("-surgeo-scope-free") == "1";
        /// <summary>The static anatomy's clearance (m) at a point, when the camera director has a field for it (set by LapDirector).</summary>
        public static Func<Vector3, float> ExtraClearance;

        const float HashCell = 0.006f;
        int _hashVersion = -1, _hx, _hy, _hz;
        Vector3 _hashOrigin;
        int[] _hashStart, _hashItems;

        void ClearanceHashBuild(Vector3[] x)
        {
            Vector3 lo = new Vector3(float.MaxValue, float.MaxValue, float.MaxValue), hi = -lo;
            for (int a = 0; a < _nodes; a++) { if ((_info[a] & (Loose | BagBit)) != 0) continue; lo = Vector3.Min(lo, x[a]); hi = Vector3.Max(hi, x[a]); }
            if (lo.x > hi.x) { _hx = 0; return; }
            lo -= Vector3.one * HashCell; hi += Vector3.one * HashCell;
            _hashOrigin = lo;
            _hx = Mathf.Min(256, Mathf.CeilToInt((hi.x - lo.x) / HashCell) + 1); _hy = Mathf.Min(256, Mathf.CeilToInt((hi.y - lo.y) / HashCell) + 1); _hz = Mathf.Min(256, Mathf.CeilToInt((hi.z - lo.z) / HashCell) + 1);
            int cells = _hx * _hy * _hz;
            if (_hashStart == null || _hashStart.Length < cells + 1) _hashStart = new int[cells + 1]; else Array.Clear(_hashStart, 0, cells + 1);
            if (_hashItems == null || _hashItems.Length < _nodes) _hashItems = new int[_nodes];
            var cellOf = new int[_nodes];
            for (int a = 0; a < _nodes; a++)
            {
                if ((_info[a] & (Loose | BagBit)) != 0) { cellOf[a] = -1; continue; }
                int c = HashCellOf(x[a]);
                cellOf[a] = c;
                if (c >= 0) _hashStart[c + 1]++;
            }
            for (int c = 0; c < cells; c++) _hashStart[c + 1] += _hashStart[c];
            var fill = new int[cells];
            for (int a = 0; a < _nodes; a++) { int c = cellOf[a]; if (c >= 0) _hashItems[_hashStart[c] + fill[c]++] = a; }
        }

        int HashCellOf(Vector3 p)
        {
            int i = Mathf.FloorToInt((p.x - _hashOrigin.x) / HashCell), j = Mathf.FloorToInt((p.y - _hashOrigin.y) / HashCell), k = Mathf.FloorToInt((p.z - _hashOrigin.z) / HashCell);
            if (i < 0 || j < 0 || k < 0 || i >= _hx || j >= _hy || k >= _hz) return -1;
            return i + _hx * (j + _hy * k);
        }

        /// <summary>
        /// The clearance (m) of a world point from the world's tissue (the particles of the latest readback) and the static organs on the paper
        /// surface; negative inside; organ names what is nearest. 1 m when there is nothing near (or no readback yet). Asks for the readback
        /// to go on (every -surgeo-dissect-world-positions-every steps).
        /// </summary>
        public float ClearanceAt(Vector3 p, out string organ)
        {
            organ = null;
            _posAsked = Time.unscaledTime;
            float best = 1f;
            if (_posVersion > 0)
            {
                Vector3[] x = _posX[_posVersion & 1];
                if (x != null)
                {
                    if (_hashVersion != _posVersion) { ClearanceHashBuild(x); _hashVersion = _posVersion; }
                    int i = Mathf.FloorToInt((p.x - _hashOrigin.x) / HashCell), j = Mathf.FloorToInt((p.y - _hashOrigin.y) / HashCell), k = Mathf.FloorToInt((p.z - _hashOrigin.z) / HashCell);
                    int bestA = -1;
                    for (int dk = -1; dk <= 1; dk++) for (int dj = -1; dj <= 1; dj++) for (int di = -1; di <= 1; di++)
                    {
                        int ci = i + di, cj = j + dj, ck = k + dk;
                        if (ci < 0 || cj < 0 || ck < 0 || ci >= _hx || cj >= _hy || ck >= _hz) continue;
                        int c = ci + _hx * (cj + _hy * ck);
                        for (int q = _hashStart[c]; q < _hashStart[c + 1]; q++)
                        {
                            int a = _hashItems[q];
                            float pr = (_info[a] & FineBit) != 0 && _fine != null ? 0.5f * _fine.H : _radius;
                            float d = (x[a] - p).magnitude - pr;
                            if (d < best) { best = d; bestA = a; }
                        }
                    }
                    if (bestA >= 0) { int oi = (_info[bestA] >> 16) & 0xFFF; organ = oi < _organs.Count ? _organs[oi].Name : "organ " + oi; }
                }
            }
            if (StaticSolid.Active)
            {
                // -surgeo-static-solid: the field of all the static level-set organs (negative inside, 8 mm at most), preferred to the depth grids
                if (StaticSolid.Distance(p, out _, out float sd) && sd < best) { best = sd; organ = "static organ (solid field)"; }
            }
            else if (StaticSplatRenderer.StaticDepthOrgans > 0)
            {
                float depth = StaticSplatRenderer.StaticDepthAt(p, out string so);
                if (so != null && -depth < best) { best = -depth; organ = so; }
            }
            if (ExtraClearance != null) { float e = ExtraClearance(p); if (e < best) { best = e; organ = organ ?? "static anatomy"; } }
            return best;
        }
    }
}
