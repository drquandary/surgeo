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

        /// <summary>Clearances over this are not measured (a particle search of 5 hash cells, the depth grids' 31 mm): "30 mm or more".</summary>
        public const float ClearanceCap = 0.03f;

        /// <summary>True when the latest position readback is recent enough to measure against (under three read back intervals old).</summary>
        public bool ClearanceKnown => _posVersion > 0 && _step - _posStep <= 3 * PosEvery;

        /// <summary>
        /// The clearance (m) of a world point from the world's tissue (the particles of the latest readback, a ring search through a 6 mm hash,
        /// so real distances up to 30 mm) and the static organs on the paper surface (the depth grids, to 31 mm; the solid field of
        /// -surgeo-static-solid only where it is below its own 8 mm clamp, since at the clamp it says "8 mm or more"); negative inside; organ names
        /// what is nearest; ClearanceCap (30 mm) when nothing is nearer. exclude: organs (by name) left out (the check of the lens in its port).
        /// Asks for the readback to go on, at once when the last is stale.
        /// </summary>
        /// noExtra: the caller's field (ExtraClearance) left out too (-surgeo-selfcheck-lens-cannula: the lens inside a port's cannula).
        public float ClearanceAt(Vector3 p, out string organ, HashSet<string> exclude = null, bool noExtra = false)
        {
            organ = null;
            _posAsked = Time.unscaledTime;
            if (_posVersion <= 0 || _step - _posStep > 3 * PosEvery) _posStep = -100000;      // stale or none: the next step reads the positions back
            float best = ClearanceCap;
            if (_posVersion > 0)
            {
                Vector3[] x = _posX[_posVersion & 1];
                if (x != null)
                {
                    if (_hashVersion != _posVersion) { ClearanceHashBuild(x); _hashVersion = _posVersion; }
                    int i = Mathf.FloorToInt((p.x - _hashOrigin.x) / HashCell), j = Mathf.FloorToInt((p.y - _hashOrigin.y) / HashCell), k = Mathf.FloorToInt((p.z - _hashOrigin.z) / HashCell);
                    int bestA = -1; float bestCentre = float.MaxValue;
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
                                if (exclude != null) { int ox = (_info[a] >> 16) & 0xFFF; if (ox < _organs.Count && exclude.Contains(_organs[ox].Name)) continue; }
                                float centre = (x[a] - p).magnitude;
                                float pr = (_info[a] & FineBit) != 0 && _fine != null ? 0.5f * _fine.H : _radius;
                                if (centre - pr < best) { best = centre - pr; bestA = a; }
                                if (centre < bestCentre) bestCentre = centre;
                            }
                        }
                        if (bestCentre <= ring * HashCell) break;      // nothing in a farther ring can be nearer
                    }
                    if (bestA >= 0) { int oi = (_info[bestA] >> 16) & 0xFFF; organ = oi < _organs.Count ? _organs[oi].Name : "organ " + oi; }
                }
            }
            if (StaticSolid.Active && StaticSolid.Distance(p, out _, out float sd) && sd < 0.999f * StaticSolid.ClampM && sd < best) { best = sd; organ = "static organ (solid field)"; }
            if (StaticSplatRenderer.StaticDepthOrgans > 0)
            {
                float depth = StaticSplatRenderer.StaticDepthAt(p, out string so, exclude);
                if (so != null && -depth < best) { best = -depth; organ = so; }
            }
            if (ExtraClearance != null && !noExtra) { float e = ExtraClearance(p); if (e < best) { best = e; organ = organ ?? "static anatomy"; } }
            return best;
        }
    }
}
