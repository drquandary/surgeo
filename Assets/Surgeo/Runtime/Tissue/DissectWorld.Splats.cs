using System.Diagnostics;
using UnityEngine;
using Debug = UnityEngine.Debug;

namespace Surgeo.Runtime
{
    // The splat census (option C): the data tissues are drawn only by splats, so a hole, a splat stretched across a cut or a splat
    // left on taken-away particles shows in no metric that reads surface points. This counts them from the CPU arrays alone.
    public sealed partial class DissectWorld
    {
        int[] _censusStamp; int _censusToken;
        int _splatEdits, _censusSeen = -1;      // _splatEdits: bumped by each sweep, each bag upkeep and SpecimenOut; the census reruns only when it moved
        int _cU, _cS, _cC, _cB, _cK, _cG;       // the last census

        /// <summary>One line, each 150 steps with Report. Data mode always; the old path only behind -surgeo-dissect-world-splat-census.
        /// A splat with no live particle (every weighted particle -1, cut loose (Loose, which the bag also sets on what it takes
        /// away) or without weight) is sorted into one of three:
        /// K (kerf): all 8 indices -1; only ApplySweep's kerf, in the cut's own width, does that to a splat below the spares.
        /// G (specimen): every weighted particle is bagged, so the splat went away with the specimen.
        /// U (unbound): the rest, the real holes and lost slivers.
        /// Unused spares are not counted. S of C: the used and the room of the tissue with the largest share used (not the sum,
        /// which hides one small tissue running out).
        /// B (both sides): a splat with two or more live weighted particles where one of them shares no block (_nodeRegA) with the
        /// first live one, or where some are bagged and some are not. A cut clears the slots of the particles it parts from a
        /// block, so a splat bound across a cut reads as apart. A splat never mixes lattices (Bind reads one lattice) and the 8
        /// corners of a cell always share a block, so B is exactly 0 on intact tissue; the exception is
        /// -surgeo-dissect-world-thin-wide above 1.5, which binds over a wider reach.
        /// The pass is skipped, and the last numbers printed, when no sweep, bag upkeep or SpecimenOut came since.</summary>
        void SplatCensus()
        {
            if (!_dataMode && !SurgeoCommandLine.Has("-surgeo-dissect-world-splat-census")) return;
            if (_splatsA == null || _nodeRegA == null || _organs == null) return;
            long t0 = Stopwatch.GetTimestamp();
            bool rerun = _censusSeen != _splatEdits;
            if (rerun)
            {
                _censusSeen = _splatEdits;
                if (_censusStamp == null || _censusStamp.Length < _regions) _censusStamp = new int[_regions + 16];
                int[] stamp = _censusStamp;
                int unbound = 0, kerf = 0, gone = 0, both = 0, bestUsed = 0, bestCap = 0;
                float bestShare = -1f;
                foreach (Organ o in _organs)
                {
                    if (_dataMode ? o.Data == null : !o.IsTissue) continue;
                    int end = o.SplatFirst + o.SplatCount;
                    if (o.SpareCount > 0)
                    {
                        end = o.SpareFirst + o.SpareUsed;
                        float share = o.SpareUsed / (float)o.SpareCount;
                        if (share > bestShare || (share == bestShare && o.SpareCount > bestCap)) { bestShare = share; bestUsed = o.SpareUsed; bestCap = o.SpareCount; }
                    }
                    for (int i = o.SplatFirst; i < end; i++)
                    {
                        ref readonly WSplat sp = ref _splatsA[i];
                        int lead = -1, live = 0, weighted = 0, weightedBagged = 0;
                        bool anyBag = false, anyStay = false, apart = false, allNone = true;
                        for (int q = 0; q < 8; q++)
                        {
                            int a = q < 4 ? sp.N0[q] : sp.N1[q - 4];
                            if (a < 0) continue;
                            allNone = false;
                            float w = q < 4 ? sp.W0[q] : sp.W1[q - 4];
                            if (w <= 0f) continue;
                            weighted++;
                            bool bagged = _bagged != null && _bagged[a];
                            if (bagged) weightedBagged++;
                            if ((_info[a] & Loose) != 0) continue;
                            live++;
                            if (_bagged != null) { if (bagged) anyBag = true; else anyStay = true; }
                            if (lead < 0) { lead = a; continue; }
                            if (apart) continue;
                            // a second live particle: the lead's blocks are marked now, once for the splat
                            if (live == 2)
                            {
                                if (++_censusToken == int.MaxValue) { System.Array.Clear(stamp, 0, stamp.Length); _censusToken = 1; }
                                for (int sl = 0; sl < NR; sl++) { int r = _nodeRegA[NR * lead + sl]; if (r >= 0 && r < stamp.Length) stamp[r] = _censusToken; }
                            }
                            bool shares = false;
                            for (int sl = 0; sl < NR && !shares; sl++) { int r = _nodeRegA[NR * a + sl]; shares = r >= 0 && r < stamp.Length && stamp[r] == _censusToken; }
                            if (!shares) apart = true;
                        }
                        if (live == 0)
                        {
                            if (allNone) kerf++;
                            else if (weighted > 0 && weightedBagged == weighted) gone++;
                            else unbound++;
                            continue;
                        }
                        if (live > 1 && (apart || (anyBag && anyStay))) both++;
                    }
                }
                _cU = unbound; _cK = kerf; _cG = gone; _cB = both; _cS = bestUsed; _cC = bestCap;
            }
            double ms = (Stopwatch.GetTimestamp() - t0) * 1000.0 / Stopwatch.Frequency;
            Debug.Log("[Surgeo] Splat census: unbound " + _cU + "; spare used " + _cS + " of " + _cC + "; both sides " + _cB + "; kerf " + _cK + "; specimen " + _cG + " in " + ms.ToString("0.00") + " ms");
        }
    }
}
