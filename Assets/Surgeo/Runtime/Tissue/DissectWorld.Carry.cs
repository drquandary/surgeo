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
    // What it does not do yet: the paper's heat goes through connected tissue only; this takes a ball about the jaws'
    // point, of the grasped organ, less what a cut has set loose. A piece of the same organ across a cut inside the ball
    // would be carried too.
    public sealed partial class DissectWorld
    {
        static readonly float CarrySpread = Mathf.Max(0f, Arg("-surgeo-dissect-world-grasp-spread", 0f)) * 1e-3f;
        static readonly float CarryK = Mathf.Clamp01(Arg("-surgeo-dissect-world-grasp-spread-k", 1f));
        ComputeBuffer _gCarry;      // a particle: xyz its place in the jaws' frame, w 0 none, else its hold + 1 + half its share
        bool _carrySaid;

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
            if (_carrySaid || CarrySpread <= 0f) return;
            _carrySaid = true;
            Debug.Log("[Surgeo] Dissect world: spreading grip (the paper's mouse heat; -surgeo-dissect-world-grasp-spread " + (CarrySpread * 1e3f).ToString("0.#")
                      + "): round what the jaws hold, the grasped organ's particles within " + (CarrySpread * 1e3f).ToString("0.#")
                      + " mm more are carried, drawn to their place in the jaws by a share that falls from " + CarryK.ToString("0.##")
                      + " to 0 at the edge; they stay free particles for the wall and the other organs.");
        }

        void CarryRelease() { _gCarry?.Release(); _gCarry = null; }
    }
}
