using System;
using UnityEngine;
using Debug = UnityEngine.Debug;

namespace Surgeo.Runtime
{
    // -surgeo-world-readback-wait 1 (T5, RECOVERY_PLAN 0.3; test runs only, default off): every readback the surgeon, the cuts and the
    // clips read is waited for (AsyncGPUReadbackRequest.WaitForCompletion) and applied in the step that asked for it, so what they
    // read is a fixed number of solver steps old, not as many as the machine's load made it (about 4 at 491k particles). The waits are
    // in DissectWorld.cs (Step's end, CutUpkeep, PositionsUpkeep) and DissectWorld.ClipOwn.cs, one line each.
    // Deviation (test mode only): the paper reads the GPU back only once, synchronously, at the build (D:\DissectAnatomy\repo
    // src/ParticleGridBuilder.cpp:263 and :312) and has no per-step readback to wait for; no maths of the solver changes here.
    //
    // Under that switch, or under -surgeo-world-state-lines 1 alone (the lines without any of the waits or game-time clocks, to measure
    // today's runs), one line at each step's end (LapSurgeonBase.Done; step = the 1-based count of Done calls) and one at the end of the
    // scripted run (count + 1000):
    //   [Surgeo] SELFCHECK checksum step=<n> sim=<solver step> n=<particles> sum=<8 hex digits>
    // a hash of every particle's position read back from the GPU then, each coordinate rounded to 1 micrometre. Rounding does not hide
    // last-bit differences: with 1.47M coordinates some always lie near a rounding boundary, so any last-bit change (the GPU's atomic
    // order makes some) changes the sum. The sum only says "identical or not". After it, the "SELFCHECK state" lines (StateLines): per
    // organ, the mean place and the rms spread in micrometres, which tell float noise (runs micrometres apart) from divergence (mm).
    // No verdict: bench.py compares the lines of repeat runs.
    // Cost under either switch: the synchronous GetData at each Done stalls that frame (about 20 times a run) until the GPU has run
    // every step sent so far; it writes no state. (Without -surgeo-world-readback-wait the async readbacks still pending then finish
    // by that point too, which in that mode is one more load-dependent timing, not a change of what the solver computes.)
    public sealed partial class DissectWorld
    {
        public static readonly bool ReadbackWait = Arg("-surgeo-world-readback-wait", 0f) > 0.5f;
        /// <summary>-surgeo-world-state-lines 1 (default off): the checksum and state lines only, none of ReadbackWait's waits or clocks.</summary>
        public static readonly bool StateLinesOn = Arg("-surgeo-world-state-lines", 0f) > 0.5f;

        Vector3[] _sumX;

        /// <summary>The checksum and state lines for this moment (-surgeo-world-readback-wait or -surgeo-world-state-lines only): the positions read back now, synchronously.</summary>
        public void ChecksumLine(int step)
        {
            if (!ReadbackWait && !StateLinesOn) return;
            // no world (not built yet, or failed): the line all the same (n=0), so every run has one line per step
            int n = _built && _gX != null ? Math.Min(_nodes, _gX.count) : 0;
            if (n > 0 && (_sumX == null || _sumX.Length < n)) _sumX = new Vector3[n];
            if (n > 0) _gX.GetData(_sumX, 0, 0, n);      // stalls until the GPU has run every step sent so far: the state of solver step _step
            uint h = 0x9747b28c;
            for (int a = 0; a < n; a++) { Vector3 p = _sumX[a]; h = SumMix(h, Micro(p.x)); h = SumMix(h, Micro(p.y)); h = SumMix(h, Micro(p.z)); }
            h ^= (uint)(3 * n); h ^= h >> 16; h *= 0x85ebca6b; h ^= h >> 13; h *= 0xc2b2ae35; h ^= h >> 16;      // MurmurHash3's finish
            Debug.Log("[Surgeo] SELFCHECK checksum step=" + step + " sim=" + _step + " n=" + n + " sum=" + h.ToString("x8"));
            StateLines(step, n);
        }

        /// <summary>
        /// T5-1 (review A): the sum differs on any last-bit change (the GPU's atomic order makes some), so the size of a difference
        /// is given too. Per world organ with particles (the organ bits of _info; loose and bagged particles count with their organ),
        /// then the whole world as organ '*', from the same read as the checksum:
        ///   [Surgeo] SELFCHECK state step=<n> sim=<n> organ='<name>' n=<particles> mx=<int> my=<int> mz=<int> rms=<int>
        /// mx, my, mz: the mean place (world, whole micrometres); rms: the root mean square distance from it (micrometres). n counts
        /// all the organ's particles; one not a number or over 1 km off is left out of the mean and the rms. No verdict word.
        /// </summary>
        void StateLines(int step, int n)
        {
            int no = _organs.Count;
            var cnt = new int[no + 1]; var used = new int[no + 1];
            var sx = new double[no + 1]; var sy = new double[no + 1]; var sz = new double[no + 1]; var sq = new double[no + 1];
            for (int a = 0; a < n && a < _info.Length; a++)
            {
                int o = (_info[a] >> 16) & 0xFFF;
                Vector3 p = _sumX[a];
                double d2 = (double)p.x * p.x + (double)p.y * p.y + (double)p.z * p.z;
                bool ok = d2 < 1e6;      // false for not a number too
                for (int k = 0; k < 2; k++)
                {
                    int i = k == 0 ? o : no;      // the organ, then the whole world
                    if (k == 0 && o >= no) continue;
                    cnt[i]++;
                    if (!ok) continue;
                    used[i]++; sx[i] += p.x; sy[i] += p.y; sz[i] += p.z; sq[i] += d2;
                }
            }
            var ci = System.Globalization.CultureInfo.InvariantCulture;
            string Um(double v) => ((long)Math.Round(v * 1e6)).ToString(ci);
            for (int i = 0; i <= no; i++)
            {
                if (i < no && cnt[i] == 0) continue;
                double m = Math.Max(1, used[i]), mx = sx[i] / m, my = sy[i] / m, mz = sz[i] / m;
                double rms = used[i] > 0 ? Math.Sqrt(Math.Max(0.0, sq[i] / m - (mx * mx + my * my + mz * mz))) : 0.0;
                string name = i < no ? (_organs[i].Name ?? "").Replace('\'', '`') : "*";      // a quote in a name would end the field
                Debug.Log("[Surgeo] SELFCHECK state step=" + step + " sim=" + _step + " organ='" + name + "' n=" + cnt[i] + " mx=" + Um(mx) + " my=" + Um(my) + " mz=" + Um(mz) + " rms=" + Um(rms));
            }
        }

        /// <summary>A coordinate (m) in whole micrometres; not a number or past 2 km: one fixed value.</summary>
        static uint Micro(float v)
        {
            double m = Math.Round((double)v * 1e6);
            return m > -2e9 && m < 2e9 ? (uint)(int)m : 0x7fffffffu;
        }

        /// <summary>One 32-bit word into the hash (MurmurHash3 x86_32's body).</summary>
        static uint SumMix(uint h, uint k)
        {
            k *= 0xcc9e2d51; k = (k << 15) | (k >> 17); k *= 0x1b873593;
            h ^= k; h = (h << 13) | (h >> 19);
            return h * 5 + 0xe6546b64;
        }
    }
}
