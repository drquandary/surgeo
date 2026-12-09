using System.Collections.Generic;
using UnityEngine;

namespace Surgeo.Runtime
{
    // -surgeo-lap-shaft-guard 1 (LapSurgeonBase.ShaftGuard.cs, off by default): the whole tool (its shaft from the cannula to the jaws'
    // hinge, and its working end) against the world's PARTICLE tissue, measured as the self-check (r) tool_in_organ measures it
    // (DissectWorld.ToolChecks.cs): the deepest particle inside the capsule, and the longest tunnel of one organ round it (4 mm slices
    // whose particles within 5.5 mm of the capsule's surface fill -surgeo-selfcheck-tools-ring (6) of 8 sectors round the axis). The tunnel
    // is what a shaft's own collider cannot hide: the collider pushes the particles 1.5 mm off the shaft, so "particles inside it" reads
    // clear while the organ stands round it. From the latest position readback through ClearanceAt's 6 mm hash. Reading only.
    // Also, for (r): with the switch on, a burning tool's working end at work is measured for tunnels of the organs it is NOT working
    // on (ShaftGuardWork names the one it works on); off, it is left out of (r) as before.
    public sealed partial class DissectWorld
    {
        public static readonly bool ShaftGuardFlag = SurgeoCommandLine.RawValue("-surgeo-lap-shaft-guard") == "1";
        static readonly Dictionary<LapInstrument, int> s_ShaftWork = new Dictionary<LapInstrument, int>();

        /// <summary>The world organ a tool is now working on (its act's tissue), or -1 when its act is over. Nothing when the switch is off.</summary>
        public static void ShaftGuardWork(LapInstrument li, int organ)
        {
            if (!ShaftGuardFlag || li == null) return;
            if (organ < 0) s_ShaftWork.Remove(li); else s_ShaftWork[li] = organ;
        }

        /// <summary>For (r): the organ a burning tool at work is working on, when the switch is on and it is known.</summary>
        static bool ShaftGuardWorkOf(LapInstrument li, out int organ)
        {
            organ = -1;
            if (!ShaftGuardFlag || li == null || li.Holding) return false;
            if (!(li.Active || li.Tool == LapTool.Hook || li.Tool == LapTool.Sealer)) return false;
            return s_ShaftWork.TryGetValue(li, out organ) && organ >= 0;
        }

        /// <summary>What a capsule meets of the world's particles (ShaftScan).</summary>
        public struct ShaftScanResult
        {
            /// <summary>The most a particle lies inside the capsule (m: radius + the particle's radius - its distance from the axis); negative when none is.</summary>
            public float Overlap;
            public int OverlapOrgan;
            /// <summary>The longest tunnel of one organ round the capsule (m, whole 4 mm slices); 0 when none.</summary>
            public float Tunnel;
            public int TunnelOrgan;
        }

        readonly Dictionary<long, byte> _sgRing = new Dictionary<long, byte>();

        /// <summary>
        /// The world's particles against a capsule (segment a to b, radius r), organs skipA and skipB left out (-1: none), with the self-check
        /// (r)'s measures: the deepest particle inside it and the longest tunnel of one organ round it. False when no recent readback is there
        /// (it is asked for; the caller then lets the pose be). Pinned, loose, bagged and lining particles are not counted (as (r)).
        /// </summary>
        public bool ShaftScan(Vector3 a, Vector3 b, float r, int skipA, int skipB, out ShaftScanResult res)
        {
            res = new ShaftScanResult { Overlap = float.NegativeInfinity, OverlapOrgan = -1, Tunnel = 0f, TunnelOrgan = -1 };
            _posAsked = Time.unscaledTime;
            if (!_built || _posVersion <= 0 || _step - _posStep > 3 * PosEvery) { _posStep = -100000; return false; }      // stale or none: the next step reads the positions back
            Vector3[] x = _posX[_posVersion & 1];
            int[] og = _posOrgan[_posVersion & 1];
            if (x == null || og == null) return false;
            if (_hashVersion != _posVersion) { ClearanceHashBuild(x); _hashVersion = _posVersion; }
            if (_hx == 0) return true;
            Vector3 seg = b - a;
            float len = seg.magnitude;
            if (len < 1e-5f) return true;
            Vector3 ax = seg / len;
            Vector3 u = Vector3.Cross(ax, Mathf.Abs(ax.y) < 0.9f ? Vector3.up : Vector3.right).normalized, v = Vector3.Cross(ax, u);
            float reach = r + TcRingOut + 0.001f;
            _sgRing.Clear();
            // pieces of at most 20 mm (a long slanted shaft's box would take in much of the world); a particle met twice changes nothing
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
                            // only the cells the capsule's reach can touch (the box of a slanted piece is mostly far from it)
                            Vector3 cc = _hashOrigin + new Vector3((ci + 0.5f) * HashCell, (cj + 0.5f) * HashCell, (ck + 0.5f) * HashCell) - pa, ps = pb - pa;
                            Vector3 cr = cc - ps * Mathf.Clamp01(Vector3.Dot(cc, ps) / Mathf.Max(1e-12f, ps.sqrMagnitude));
                            if (cr.sqrMagnitude > (reach + 0.87f * HashCell) * (reach + 0.87f * HashCell)) continue;
                            int c = ci + _hx * (cj + _hy * ck);
                            for (int h = _hashStart[c]; h < _hashStart[c + 1]; h++)
                            {
                                int p = _hashItems[h];
                                if (p >= og.Length) continue;
                                int oi = og[p];
                                if (oi < 0 || oi == skipA || oi == skipB) continue;
                                Vector3 rel = x[p] - a;
                                float t = Vector3.Dot(rel, ax);
                                Vector3 rad = rel - ax * Mathf.Clamp(t, 0f, len);
                                float dist = rad.magnitude;
                                float pr = (_info[p] & FineBit) != 0 && _fine != null ? 0.5f * _fine.H : _radius;
                                float over = r + pr - dist;
                                if (over > res.Overlap) { res.Overlap = over; res.OverlapOrgan = oi; }
                                if (t < 0f || t >= len || dist > r + TcRingOut) continue;
                                int slice = Mathf.Min(65535, (int)(t / TcSlice));
                                long key = ((long)oi << 16) | (uint)slice;
                                _sgRing.TryGetValue(key, out byte bits);
                                _sgRing[key] = (byte)(bits | (1 << SectorOf(rad, u, v)));
                            }
                        }
            }
            TunnelOf(_sgRing, TcRingMin, out int organ, out int slices);
            res.Tunnel = slices * TcSlice; res.TunnelOrgan = organ;
            return true;
        }
    }
}
