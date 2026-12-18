using UnityEngine;
using UnityEngine.Rendering;
using Debug = UnityEngine.Debug;

namespace Surgeo.Runtime
{
    // -surgeo-dissect-world-grasp-spread MM (default 0: off, a hold is as it was).
    //
    // The paper's spreading grip, which the port left out. In the paper a pick does not take one particle: the picked
    // particle is given "mouse heat" 1, the heat spreads through the blocks each step
    // (xpbd_3d_lsm_compact_region_subgroup_update_cs.glsl: +0.02 laplacian - 0.01 heat) and every particle warmer than
    // 0.001 is dragged with the pick (xpbd_3d_lsm_interact_cs.glsl, kModeSelectHeat, the demos' default). At rest that
    // reaches about 8 particles out through the connected tissue: some 16 mm at 2 mm spacing, well over a thousand
    // particles. The port's hold takes what lies between the jaws (4 mm, about 20 particles).
    //
    // Why it matters here (the pull bench, 2026-12-17): a block is drawn to the best fit of all its particles, so a few
    // held ones among sixty do not move it. A 4 mm hold drawn 57 mm tore out of the organ (its neighbours 2 mm away at
    // rest ended 39 mm behind, the first ring followed 53 %); a 16 mm hold was followed by 84 to 86 % and the organ
    // under it came along.
    //
    // What the switch does: the jaws still hold only what lies between them, fixed, as before (the grasp checks read that
    // set and are unchanged). Round it, the grasped organ's particles within MM more of the jaws' point are CARRIED: free
    // particles of the solver, drawn each iteration a share of the way to their place in the jaws' frame, the share 1 at
    // the jaws' reach and falling to 0 at the edge (times -surgeo-dissect-world-grasp-spread-k, default 1). Carried, not
    // fixed, they are still pushed by the lining, the static organs and the other organs: a fixed part that wide was
    // swung through the lining (w2grasp, and the bench's own 16 mm handle: 248 pairs of held particles torn apart at the
    // wall).
    //
    // By default it takes a ball about the jaws' point, of the grasped organ, less what a cut has set loose: a piece of
    // the same organ across a cut inside the ball is carried too.
    //
    // -surgeo-dissect-world-grasp-spread-connected 1 (default 0): as the paper's heat, the grip spreads through
    // connected tissue only. HoldPick then carries nothing; a step after the jaws have taken their particles the held
    // set is read back, and from those particles the walk goes through the blocks that hold them (the same joins the
    // piece checks walk, FloodCore: never into another organ, never across a cut), adding up rest lengths: a particle
    // reached within MM is carried, its share 1 at the jaws and 0 at MM. The kernel CarryTake gives each its place in
    // the jaws' frame as the jaws stand then. Tissue across a cut is not reached unless it is joined round the cut's end
    // within MM.
    public sealed partial class DissectWorld
    {
        static readonly float CarrySpread = Mathf.Max(0f, Arg("-surgeo-dissect-world-grasp-spread", 0f)) * 1e-3f;
        static readonly float CarryK = Mathf.Clamp01(Arg("-surgeo-dissect-world-grasp-spread-k", 1f));
        static readonly bool CarryConnected = Arg("-surgeo-dissect-world-grasp-spread-connected", 0f) > 0.5f;
        ComputeBuffer _gCarry;      // a particle: xyz its place in the jaws' frame, w 0 none, else its hold + 1 + half its share
        ComputeBuffer _gCarryAsk;   // connected: a particle's hold + 1 + half its share as the walk found it, 0 none
        bool _carrySaid;
        int _kCarryTake = -1;
        struct CarryWant { public int Slot, Organ, Step; }
        readonly System.Collections.Generic.List<CarryWant> _carryWants = new System.Collections.Generic.List<CarryWant>();
        readonly System.Collections.Generic.List<int> _carryQ = new System.Collections.Generic.List<int>(4096), _carryTouched = new System.Collections.Generic.List<int>(4096);
        readonly System.Collections.Generic.List<float> _carryQD = new System.Collections.Generic.List<float>(4096);
        AsyncGPUReadbackRequest _carryRead; bool _carryReading; int _carryReadStep, _carryLogs;
        float[] _carryDist, _carryAsk; int[] _carryHeld;

        void CarryBind(CommandBuffer cmd, ComputeShader cs, int nodes)
        {
            if (_gCarry == null)
            {
                _gCarry = new ComputeBuffer(CarrySpread > 0f ? Mathf.Max(1, nodes) : 1, 16);
                _gCarry.SetData(new Vector4[_gCarry.count]);
            }
            cmd.SetComputeFloatParam(cs, "_CarrySpread", CarrySpread);
            cmd.SetComputeFloatParam(cs, "_CarryK", CarryK);
            cmd.SetComputeBufferParam(cs, _kGoal, "_CarryRead", _gCarry);
            cmd.SetComputeBufferParam(cs, _kHoldPick, "_Carry", _gCarry);
            cmd.SetComputeBufferParam(cs, _kHoldDrop, "_Carry", _gCarry);
            cmd.SetComputeIntParam(cs, "_CarryBall", CarryConnected ? 0 : 1);
            if (CarryConnected && CarrySpread > 0f)
            {
                if (_kCarryTake < 0) _kCarryTake = cs.FindKernel("CarryTake");
                if (_gCarryAsk == null) { _gCarryAsk = new ComputeBuffer(Mathf.Max(1, nodes), 4); _gCarryAsk.SetData(new float[_gCarryAsk.count]); }
                cmd.SetComputeBufferParam(cs, _kCarryTake, "_Carry", _gCarry); cmd.SetComputeBufferParam(cs, _kCarryTake, "_CarryAsk", _gCarryAsk);
                cmd.SetComputeBufferParam(cs, _kCarryTake, "_Held", _gHeld); cmd.SetComputeBufferParam(cs, _kCarryTake, "_HoldPose", _gHoldPose);
                cmd.SetComputeBufferParam(cs, _kCarryTake, "_X", _gX);
            }
            if (_carrySaid || CarrySpread <= 0f) return;
            _carrySaid = true;
            Debug.Log("[Surgeo] Dissect world: spreading grip (the paper's mouse heat; -surgeo-dissect-world-grasp-spread " + (CarrySpread * 1e3f).ToString("0.#")
                      + "): round what the jaws hold, the grasped organ's particles within " + (CarrySpread * 1e3f).ToString("0.#")
                      + " mm more are carried, drawn to their place in the jaws by a share that falls from " + CarryK.ToString("0.##")
                      + " to 0 at the edge; they stay free particles for the wall and the other organs."
                      + (CarryConnected ? " Through connected tissue only (-surgeo-dissect-world-grasp-spread-connected 1): the walk from the held particles, a step after the jaws close." : " A ball about the jaws' point."));
        }

        // HoldUpkeep has sent a pick for this hold (connected: the walk is owed once the held set can be read).
        void CarryNotePick(int slot, int organ)
        {
            if (!CarryConnected || CarrySpread <= 0f || organ < 0) return;
            _carryWants.RemoveAll(w => w.Slot == slot);
            _carryWants.Add(new CarryWant { Slot = slot, Organ = organ, Step = _step });
        }

        // The hold let go before its walk was made.
        void CarryNoteDrop(int slot)
        {
            if (CarryConnected) _carryWants.RemoveAll(w => w.Slot == slot);
        }

        // Each step after HoldUpkeep (connected only): the held set of an earlier step's picks is read, the walk made on the
        // CPU and the carried particles sent to CarryTake. One reading at a time; with -surgeo-world-readback-wait at once.
        void CarryUpkeep(CommandBuffer cmd, ComputeShader cs, int nodes)
        {
            if (!CarryConnected || CarrySpread <= 0f || _gHeld == null || _gCarryAsk == null || (_carryWants.Count == 0 && !_carryReading)) return;
            if (!_carryReading)
            {
                bool due = false;
                foreach (CarryWant w in _carryWants) if (w.Step < _step) { due = true; break; }      // sent in an earlier step: on the GPU by now
                if (!due) return;
                _carryRead = AsyncGPUReadback.Request(_gHeld); _carryReading = true; _carryReadStep = _step;
                if (ReadbackWait) _carryRead.WaitForCompletion();
            }
            if (!_carryRead.done) return;
            _carryReading = false;
            if (_carryRead.hasError) return;      // asked again at the next step
            var d = _carryRead.GetData<int>();
            if (_carryHeld == null || _carryHeld.Length != d.Length) _carryHeld = new int[d.Length];
            d.CopyTo(_carryHeld);
            int n = Mathf.Min(nodes, Mathf.Min(_carryHeld.Length, _gCarryAsk.count));
            if (_regNodesA == null || _nodeRegA == null || _regOn == null || _regAltA == null || _rest == null || _info == null) { _carryWants.Clear(); return; }
            if (_carryDist == null || _carryDist.Length != _nodes) { _carryDist = new float[_nodes]; for (int i = 0; i < _carryDist.Length; i++) _carryDist[i] = float.MaxValue; }
            var ask = new float[_gCarryAsk.count];      // a fresh array a reading: the command buffer keeps it until it runs
            bool any = false;
            for (int wi = _carryWants.Count - 1; wi >= 0; wi--)
            {
                CarryWant w = _carryWants[wi];
                if (w.Step >= _carryReadStep) continue;      // sent after this reading was asked: the next one
                _carryWants.RemoveAt(wi);
                if (w.Slot < 0 || w.Slot >= HoldCount || !_holdSlots[w.Slot].On) continue;
                long t0 = System.Diagnostics.Stopwatch.GetTimestamp();
                _carryQ.Clear(); _carryQD.Clear(); _carryTouched.Clear();
                int seeds = 0;
                for (int i = 0; i < n; i++)
                    if (_carryHeld[i] == w.Slot) { _carryDist[i] = 0f; _carryTouched.Add(i); _carryQ.Add(i); _carryQD.Add(0f); seeds++; }
                for (int h = 0; h < _carryQ.Count; h++)
                {
                    int a = _carryQ[h]; float da = _carryQD[h];
                    if (da > _carryDist[a] + 1e-6f) continue;      // a shorter way was found since
                    Vector3 ra = _rest[a];
                    for (int sl = 0; sl < NR; sl++)
                    {
                        int r0 = _nodeRegA[NR * a + sl];
                        if (r0 < 0) continue;
                        int r = r0;
                        if (_regOn[r0] == 0)
                        {
                            r = _regAltA[2 * r0 + ((_info[a] & 255) == 1 ? 0 : 1)];
                            if (r < 0 || _regOn[r] == 0) continue;
                        }
                        for (int q = 0; q < 64; q++)
                        {
                            int b = _regNodesA[r * 64 + q];
                            if (b < 0 || b == a || b >= n || (_info[b] & Loose) != 0 || ((_info[b] >> 16) & 0xFFF) != w.Organ) continue;
                            float nd = da + (ra - _rest[b]).magnitude;
                            if (nd > CarrySpread || nd >= _carryDist[b] - 0.00025f) continue;
                            if (_carryDist[b] == float.MaxValue) _carryTouched.Add(b);
                            _carryDist[b] = nd; _carryQ.Add(b); _carryQD.Add(nd);
                        }
                    }
                }
                int carried = 0;
                foreach (int b in _carryTouched)
                {
                    float share = 1f - _carryDist[b] / CarrySpread;
                    _carryDist[b] = float.MaxValue;
                    if (_carryHeld[b] >= 0 || share <= 0.02f) continue;
                    ask[b] = w.Slot + 1 + 0.5f * Mathf.Min(share, 0.998f); carried++;
                }
                any |= carried > 0;
                if (_carryLogs++ < 40)
                    Debug.Log("[Surgeo] Dissect world: spreading grip, connected: hold " + w.Slot + " (sent at step " + w.Step + ", read at " + _carryReadStep + "): " + seeds + " held particles, "
                              + carried + " more carried through joined tissue within " + (CarrySpread * 1e3f).ToString("0.#") + " mm, in "
                              + ((System.Diagnostics.Stopwatch.GetTimestamp() - t0) * 1000.0 / System.Diagnostics.Stopwatch.Frequency).ToString("0.0") + " ms.");
            }
            if (!any) return;
            cmd.SetBufferData(_gCarryAsk, ask);
            cmd.DispatchCompute(cs, _kCarryTake, (nodes + 63) / 64, 1, 1);
        }

        void CarryRelease()
        {
            _gCarry?.Release(); _gCarry = null; _gCarryAsk?.Release(); _gCarryAsk = null;
            _carryWants.Clear(); _carryReading = false; _carryDist = null;
        }
    }
}
