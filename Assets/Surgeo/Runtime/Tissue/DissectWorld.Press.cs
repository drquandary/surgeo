using System.Collections.Generic;
using UnityEngine;

namespace Surgeo.Runtime
{
    // "-surgeo-lap-press-mm N" (off by default; N > 0 turns it on, e.g. 4): a tool may PRESS soft (world, particle) tissue that is free to
    // give, as real instruments push and slide past soft tissue. Run N5 (12-09): the shaft-guard, act-guard and approach refused any contact
    // with world tissue other than the target ("Lap approach: ... its working end 2.3 mm into CT_liver Liver (particles in it)", "act-guard:
    // held back by Gall bladder"), so the clip applier never reached the artery and the hook never reached its seams. The paper's solver
    // makes world particles give way to the tools' colliders (DissectWorld.compute NodeShapes: every shaft capsule pushes every particle that
    // is not pinned and not held; the tip capsules push the working end's tissue too: -surgeo-lap-tip-colliders 1 every organ but the
    // tissues operated on (group 1), 2 every organ unless the tool is engaged; 0 none), so a planned pose a few mm into particles that
    // capsule pushes is not a tool passing through an organ: after the solve the particles sit off the capsule. What a part does NOT
    // push (the group its tip capsule spares: unpushedGroup) counts as fixed.
    // Here (reading only; nothing in the simulation changes):
    //   PressScan:       ShaftScan's measures (DissectWorld.ShaftGuard.cs) with the deepest particle inside the capsule split in two:
    //                    FIXED particles (pinned, PinBit, the follow-moves' held ones included: no shaft pushes them; or within a hold's
    //                    reach of a hold's jaws: the solver does not push a held particle) and FREE ones (every other). The tunnel (an
    //                    organ standing round the capsule) is measured exactly as ShaftScan does. Pinned particles count as fixed here
    //                    although ShaftScan leaves them out (the press is let only where the tissue can give).
    //   PressClearance:  ParticleClearance (DissectWorld.ActGuard.cs) split the same way, for the act-guard's burning working end.
    //   (r) and (s):     with the switch on, a pinned particle inside a tool's capsule counts for "particles in it" (no shaft pushes it,
    //                    so it is a true visible overlap), and the capsules are those of the step whose solve the positions read back
    //                    come from (the readback is asked before the step's own solve: off, the capsules of the step itself were paired
    //                    with the positions the solver left one step earlier, the planned pose against unpushed particles).
    // Off: none of this runs; PressOn is false and every caller takes its old path.
    public sealed partial class DissectWorld
    {
        /// <summary>"-surgeo-lap-press-mm N": how far (mm) a tool may press free world tissue; 0 (the default): off.</summary>
        public static readonly float PressMm = Arg("-surgeo-lap-press-mm", 0f);
        public static bool PressOn => PressMm > 0f;

        /// <summary>What a capsule meets of the world's particles, with the free and the fixed particles apart (PressScan).</summary>
        public struct PressScanResult
        {
            /// <summary>The most a FIXED particle (pinned, or held) lies inside the capsule (m); negative or -inf when none.</summary>
            public float Fixed; public int FixedOrgan;
            /// <summary>The most a FREE particle lies inside the capsule (m); negative or -inf when none.</summary>
            public float Free; public int FreeOrgan;
            /// <summary>The longest tunnel of one organ round the capsule (m, whole 4 mm slices), as ShaftScan.</summary>
            public float Tunnel; public int TunnelOrgan;
        }

        readonly Dictionary<long, byte> _prRing = new Dictionary<long, byte>();
        readonly List<Vector3> _prHolds = new List<Vector3>(HoldCount);

        /// <summary>The jaws of the holds that are on now (the particles within the grasp's reach of them are held, not free).</summary>
        void PressHolds()
        {
            _prHolds.Clear();
            for (int k = 0; k < HoldCount; k++) if (_holdSlots[k].On && _holdSlots[k].Follow != null) _prHolds.Add(_holdSlots[k].Follow.position);
        }

        /// <summary>The group of the tissues operated on (the case's data tissues): the old tip capsules (He.w 1) do not push it (DissectWorld.compute NodeShapes).</summary>
        public const int PressOperatedGroup = 1;

        /// <summary>
        /// True for a particle this part of a tool may not press: pinned (PinBit), within the grasp's reach (+1 mm) of a hold's jaws, or of
        /// the group the part's collider does not push (unpushedGroup; -1: none).
        /// </summary>
        bool PressFixed(int p, Vector3 at, int unpushedGroup)
        {
            if ((_info[p] & PinBit) != 0) return true;
            if (unpushedGroup >= 0 && (_info[p] & 255) == unpushedGroup) return true;
            float hr = GraspReachMax + HoldNearMargin, hr2 = hr * hr;
            for (int k = 0; k < _prHolds.Count; k++) if ((at - _prHolds[k]).sqrMagnitude <= hr2) return true;
            return false;
        }

        /// <summary>
        /// With the switch on: a particle the readback's organ map leaves out (og &lt; 0) that still counts for "particles in it": a pinned
        /// particle (not loose, not bagged, not the lining). Its organ is -1 - og. False when off.
        /// </summary>
        bool PressCountsPinned(int a, int og)
        {
            if (!PressOn || og >= 0 || a < 0 || a >= _info.Length) return false;
            int f = _info[a], oi = -1 - og;
            return (f & PinBit) != 0 && (f & (Loose | BagBit)) == 0 && !(oi >= 0 && oi < _organs.Count && _organs[oi].Lining);
        }

        /// <summary>
        /// The world's particles against a capsule (a to b, radius r), organs skipA and skipB left out: the deepest FIXED and FREE particles
        /// inside it and the longest tunnel of one organ round it (as ShaftScan). False when no recent readback is there (it is asked for).
        /// </summary>
        public bool PressScan(Vector3 a, Vector3 b, float r, int skipA, int skipB, int unpushedGroup, out PressScanResult res)
        {
            res = new PressScanResult { Fixed = float.NegativeInfinity, FixedOrgan = -1, Free = float.NegativeInfinity, FreeOrgan = -1, Tunnel = 0f, TunnelOrgan = -1 };
            _posAsked = Time.unscaledTime;
            if (!_built || _posVersion <= 0 || _step - _posStep > 3 * PosEvery) { _posStep = -100000; return false; }
            Vector3[] x = _posX[_posVersion & 1];
            int[] og = _posOrgan[_posVersion & 1];
            if (x == null || og == null) return false;
            if (_hashVersion != _posVersion) { ClearanceHashBuild(x); _hashVersion = _posVersion; }
            if (_hx == 0) return true;
            Vector3 seg = b - a;
            float len = seg.magnitude;
            if (len < 1e-5f) return true;
            PressHolds();
            Vector3 ax = seg / len;
            Vector3 u = Vector3.Cross(ax, Mathf.Abs(ax.y) < 0.9f ? Vector3.up : Vector3.right).normalized, v = Vector3.Cross(ax, u);
            float reach = r + TcRingOut + 0.001f;
            _prRing.Clear();
            int np = Mathf.Max(1, Mathf.CeilToInt(len / 0.02f));
            for (int q = 0; q < np; q++)
            {
                Vector3 pa = a + seg * ((float)q / np), pb = a + seg * ((float)(q + 1) / np);
                Vector3 lo = Vector3.Min(pa, pb) - Vector3.one * reach, hi = Vector3.Max(pa, pb) + Vector3.one * reach;
                int i0 = Mathf.Max(0, Mathf.FloorToInt((lo.x - _hashOrigin.x) / HashCell)), j0 = Mathf.Max(0, Mathf.FloorToInt((lo.y - _hashOrigin.y) / HashCell)), k0 = Mathf.Max(0, Mathf.FloorToInt((lo.z - _hashOrigin.z) / HashCell));
                int i1 = Mathf.Min(_hx - 1, Mathf.FloorToInt((hi.x - _hashOrigin.x) / HashCell)), j1 = Mathf.Min(_hy - 1, Mathf.FloorToInt((hi.y - _hashOrigin.y) / HashCell)), k1 = Mathf.Min(_hz - 1, Mathf.FloorToInt((hi.z - _hashOrigin.z) / HashCell));
                for (int ck = k0; ck <= k1; ck++)
                    for (int cj = j0; cj <= j1; cj++)
                        for (int ci = i0; ci <= i1; ci++)
                        {
                            Vector3 cc = _hashOrigin + new Vector3((ci + 0.5f) * HashCell, (cj + 0.5f) * HashCell, (ck + 0.5f) * HashCell) - pa, ps = pb - pa;
                            Vector3 cr = cc - ps * Mathf.Clamp01(Vector3.Dot(cc, ps) / Mathf.Max(1e-12f, ps.sqrMagnitude));
                            if (cr.sqrMagnitude > (reach + 0.87f * HashCell) * (reach + 0.87f * HashCell)) continue;
                            int c = ci + _hx * (cj + _hy * ck);
                            for (int h = _hashStart[c]; h < _hashStart[c + 1]; h++)
                            {
                                int p = _hashItems[h];
                                if (p >= og.Length) continue;
                                int oi = og[p];
                                bool pinOnly = false;
                                if (oi < 0)
                                {
                                    if (!PressCountsPinned(p, oi)) continue;
                                    oi = -1 - oi; pinOnly = true;
                                }
                                if (oi == skipA || oi == skipB) continue;
                                Vector3 rel = x[p] - a;
                                float t = Vector3.Dot(rel, ax);
                                Vector3 rad = rel - ax * Mathf.Clamp(t, 0f, len);
                                float dist = rad.magnitude;
                                float pr = (_info[p] & FineBit) != 0 && _fine != null ? 0.5f * _fine.H : _radius;
                                float over = r + pr - dist;
                                if (over > res.Fixed || over > res.Free)
                                {
                                    if (pinOnly || PressFixed(p, x[p], unpushedGroup)) { if (over > res.Fixed) { res.Fixed = over; res.FixedOrgan = oi; } }
                                    else if (over > res.Free) { res.Free = over; res.FreeOrgan = oi; }
                                }
                                if (pinOnly || t < 0f || t >= len || dist > r + TcRingOut) continue;      // the tunnel as ShaftScan (pinned particles not in it)
                                int slice = Mathf.Min(65535, (int)(t / TcSlice));
                                long key = ((long)oi << 16) | (uint)slice;
                                _prRing.TryGetValue(key, out byte bits);
                                _prRing[key] = (byte)(bits | (1 << SectorOf(rad, u, v)));
                            }
                        }
            }
            TunnelOf(_prRing, TcRingMin, out int organ, out int slices);
            res.Tunnel = slices * TcSlice; res.TunnelOrgan = organ;
            return true;
        }

        /// <summary>
        /// ParticleClearance (the latest readback, the lining left out, organ skip left out) apart for the FREE and the FIXED particles
        /// (pinned, or held): each the distance to the nearest such particle less its radius (ClearanceCap when none is near). False when
        /// no recent readback is there (it is asked for).
        /// </summary>
        public bool PressClearance(Vector3 p, int skip, int unpushedGroup, out float free, out int freeOrgan, out float fix, out int fixOrgan)
        {
            free = fix = ClearanceCap; freeOrgan = fixOrgan = -1;
            _posAsked = Time.unscaledTime;
            if (_posVersion <= 0 || _step - _posStep > 3 * PosEvery) { _posStep = -100000; return false; }
            Vector3[] x = _posX[_posVersion & 1];
            if (x == null) return false;
            if (_hashVersion != _posVersion) { ClearanceHashBuild(x); _hashVersion = _posVersion; }
            if (_hx == 0) return true;
            PressHolds();
            int i = Mathf.FloorToInt((p.x - _hashOrigin.x) / HashCell), j = Mathf.FloorToInt((p.y - _hashOrigin.y) / HashCell), k = Mathf.FloorToInt((p.z - _hashOrigin.z) / HashCell);
            float bestFree = float.MaxValue, bestFix = float.MaxValue;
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
                        if (PressFixed(a, x[a], unpushedGroup))
                        {
                            if (centre - pr < fix) { fix = centre - pr; fixOrgan = ox; }
                            if (centre < bestFix) bestFix = centre;
                        }
                        else
                        {
                            if (centre - pr < free) { free = centre - pr; freeOrgan = ox; }
                            if (centre < bestFree) bestFree = centre;
                        }
                    }
                }
                if (bestFree <= ring * HashCell && bestFix <= ring * HashCell) break;      // nothing in a farther ring can be nearer
            }
            return true;
        }

        // ------------------------------------------------------------------ (r) and (s): the poses the positions were solved against

        readonly List<TcCap> _prCapsPrev = new List<TcCap>();
        int _prCapsStep = int.MinValue, _prCapsPrevStep = int.MinValue;
        readonly List<(string name, Vector3 p0, Vector3 p1, float r)> _prShaftsPrev = new List<(string, Vector3, Vector3, float)>(), _prShaftsNow = new List<(string, Vector3, Vector3, float)>();
        int _prShaftsStep = int.MinValue, _prShaftsPrevStep = int.MinValue;

        /// <summary>(r), each tick before the capsules are gathered anew: the capsules of the step before are kept (with the switch on).</summary>
        void PressKeepCaps()
        {
            if (!PressOn) return;
            _prCapsPrev.Clear(); _prCapsPrev.AddRange(_tcCaps);
            _prCapsPrevStep = _prCapsStep; _prCapsStep = _step;
        }

        /// <summary>(r)'s snapshot for a readback asked now: off, the capsules of this step; on, those of the step before (the solve the positions come from), when kept.</summary>
        List<TcCap> PressSnapCaps() => PressOn && _prCapsPrevStep == _step - 1 ? _prCapsPrev : _tcCaps;

        /// <summary>(s)'s snapshot with the switch on: the shafts of the step before (the solve the positions come from), else of this step.</summary>
        void PressShaftSnap(List<(string name, Vector3 p0, Vector3 p1, float r)> snap)
        {
            if (_prShaftsPrevStep == _step - 1 && _prShaftsStep == _step) { snap.AddRange(_prShaftsPrev); return; }
            foreach (LapInstrument li in LapInstrument.All)
                if (ShaftCapsule(li, out Vector3 a, out Vector3 b, out float r)) snap.Add((li.name, a, b, r));
        }

        /// <summary>(s), each step before its snapshot: the shafts of the step before are kept and this step's taken (with the switch on).</summary>
        void PressKeepShafts()
        {
            if (!PressOn || _prShaftsStep == _step) return;
            _prShaftsPrev.Clear(); _prShaftsPrev.AddRange(_prShaftsNow); _prShaftsPrevStep = _prShaftsStep;
            _prShaftsNow.Clear();
            foreach (LapInstrument li in LapInstrument.All)
                if (ShaftCapsule(li, out Vector3 a, out Vector3 b, out float r)) _prShaftsNow.Add((li.name, a, b, r));
            _prShaftsStep = _step;
        }
    }
}
