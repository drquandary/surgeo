using System.Globalization;
using UnityEngine;
using Surgeo.Core;
using Surgeo.Runtime;

namespace Surgeo.Demo
{
    /// <summary>
    /// "-surgeo-lap-press-mm N" (off by default; e.g. 4): the tools may press soft tissue that can give, as real instruments do. Run N5
    /// (12-09): the operative area was uncovered but nothing was done: the clip applier found "no clear whole-tool pose ... its working end
    /// 2.3 mm into CT_liver Liver (particles in it)" from every port, and the hook was "held back by Gall bladder FJ2817" 15 to 17 mm short of
    /// its seams (act-guard), so no clip, no cut, no bag. The guards (shaft-guard, act-guard, approach) refused any contact with world tissue
    /// other than the target beyond 1 mm, but the paper's solver makes world particles give way to the tools' colliders: a pose a few mm into
    /// free particles is a tool pushing tissue aside, not a tool through an organ (DissectWorld.Press.cs).
    /// With it on (the shaft-guard and the act-guard keep everything else they do):
    /// (1) the deepest particle inside a tool's shaft or working end at a pose is measured apart for FREE particles and FIXED ones (pinned:
    ///     no shaft pushes them; held by a grasp: the solver pushes none). A free particle may lie up to PressLimit(r) = min(N mm, the
    ///     capsule's radius) inside (the axis stays out of the tissue: the tissue is pressed, not passed through); a fixed one, as before, the
    ///     guard's own allowance (1 mm, the burner's 1 mm). The tunnel (an organ standing round the capsule, 6 of 8 sectors: a tool INSIDE
    ///     an organ) and the static organs (tool-solid, and the static measure) keep their limits; the other tools' shafts too.
    /// (2) a working end presses only what its tip capsule pushes: with -surgeo-lap-tip-colliders 1 every free particle but the tissues
    ///     operated on (the case's data tissues, group 1); with 2 every free particle while the tool is not engaged in a stroke of work;
    ///     with no tip capsules (0), a tool engaged under 2, or one that holds or burns (no tip capsule then), nothing: the working end
    ///     keeps the strict allowance.
    /// (3) the self-checks measure what is SEEN after the solve: (r) tool_in_organ and (s) shaft pair the positions read back with the
    ///     poses they were solved against, and count pinned particles inside a capsule (no shaft pushes them) (DissectWorld.Press.cs);
    ///     (n) follows (r). Static organs (e) are as before (no press into static scenery).
    /// Per step: "[Surgeo] Lap press in 'STEP': ..." (pose checks that let a press, the deepest planned press and where). Off: none of this runs.
    /// Generic: no organ, case or step names in any decision.
    /// </summary>
    public abstract partial class LapSurgeonBase
    {
        static bool PressOn => DissectWorld.PressOn;
        static readonly float PressM = 0.001f * DissectWorld.PressMm;

        // per step
        int _prLet, _prRefusedFixed;
        float _prDeep = float.NegativeInfinity;
        string _prDeepWhat = "";

        /// <summary>A free particle may lie this far (m) inside a capsule of radius r: min(N mm, r).</summary>
        static float PressLimit(float r) => Mathf.Min(PressM, r);

        /// <summary>The one line at the start (Awake) when the switch is on.</summary>
        void PressStart()
        {
            if (!PressOn) return;
            Debug.Log("[Surgeo] Lap press on (-surgeo-lap-press-mm " + DissectWorld.PressMm.ToString("0.#", CultureInfo.InvariantCulture) + "): a tool's shaft, and its working end where its tip capsule pushes (tip colliders " +
                      DissectWorld.TipPushMode + (DissectWorld.TipPushMode == 1 ? ": not the tissues operated on" : DissectWorld.TipPushMode >= 2 ? ": not while engaged in a stroke" : ": none, the working ends stay strict") + "), may press free world tissue up to " + DissectWorld.PressMm.ToString("0.#", CultureInfo.InvariantCulture) +
                      " mm, never past its own radius (the solver's colliders push those particles aside); pinned and held particles, an organ round the tool (a tunnel), the static organs and the other tools keep their limits; " +
                      "the self-checks (r) and (s) pair the positions with the poses they were solved against and count pinned particles in a tool.");
        }

        /// <summary>Once a step (Done): what the press let.</summary>
        void PressStepReport()
        {
            if (!PressOn) return;
            Debug.Log("[Surgeo] Lap press in '" + Phase + "': pose checks that let a tool press free tissue " + _prLet + " (deepest planned press " +
                      (_prLet > 0 ? (_prDeep * 1000f).ToString("0.0", CultureInfo.InvariantCulture) + " mm, " + _prDeepWhat : "none") + "); pose checks held by pinned or held particles " + _prRefusedFixed +
                      "; what is seen after the solve: SELFCHECK tool_in_organ and shaft.");
            _prLet = _prRefusedFixed = 0; _prDeep = float.NegativeInfinity; _prDeepWhat = "";
        }

        /// <summary>The allowance of the shaft-guard's measure (shaft, or working end) for this tool now (as ShaftAllowances).</summary>
        float PressAllowOf(LapInstrument inst, bool end) => end && inst == _sgTargetTool && ActBurner(inst) ? ActBurnEnter : ShaftAllow;

        /// <summary>
        /// What the collider of a tool's part pushes now (DissectWorld.GatherShapes, DissectWorld.compute NodeShapes): its shaft every free
        /// particle (He.w 0 or 3); its working end, with tip colliders 1, every free particle but the tissues operated on (He.w 1), with
        /// tip colliders 2 every free particle while the tool is not engaged in a stroke of work (He.w 2), else nothing (no tip capsule).
        /// Returns false when the part pushes nothing; unpushedGroup: the group it leaves (-1: none).
        /// </summary>
        static bool PressPart(LapInstrument inst, bool end, out int unpushedGroup)
        {
            unpushedGroup = -1;
            if (!end) return true;
            if (inst.Holding || inst.Active || inst.Tool == LapTool.Scope) return false;      // LapInstrument.TipCapsule: no tip capsule while it holds or burns
            int mode = DissectWorld.TipPushMode;
            if (mode == 1) { unpushedGroup = DissectWorld.PressOperatedGroup; return true; }
            return mode >= 2 && !inst.Engaged;
        }

        /// <summary>
        /// With the switch on, in place of ShaftScan (ShaftMeasure): the capsule against the world's particles with the free particles
        /// pressed. rs.Overlap is what the shaft-guard compares with its allowance: the fixed particles' depth, or the free particles' depth
        /// less what the press lets, the deeper; the tunnel as before.
        /// </summary>
        bool PressScanPart(DissectWorld w, LapInstrument inst, bool end, Vector3 a, Vector3 b, float r, int skipA, int skipB, out DissectWorld.ShaftScanResult rs)
        {
            rs = new DissectWorld.ShaftScanResult { Overlap = float.NegativeInfinity, OverlapOrgan = -1, Tunnel = 0f, TunnelOrgan = -1 };
            bool pushes = PressPart(inst, end, out int unpushed);
            if (!w.PressScan(a, b, r, skipA, skipB, unpushed, out DissectWorld.PressScanResult ps)) return false;
            float allow = PressAllowOf(inst, end);
            float extra = pushes ? Mathf.Max(0f, PressLimit(r) - allow) : 0f;
            float free = ps.Free - extra;
            if (ps.Fixed >= free) { rs.Overlap = ps.Fixed; rs.OverlapOrgan = ps.FixedOrgan; }
            else { rs.Overlap = free; rs.OverlapOrgan = ps.FreeOrgan; }
            rs.Tunnel = ps.Tunnel; rs.TunnelOrgan = ps.TunnelOrgan;
            if (ps.Free > allow + 1e-5f && free <= allow + 1e-5f)
            {
                _prLet++;
                if (ps.Free > _prDeep) { _prDeep = ps.Free; _prDeepWhat = inst.name + "'s " + (end ? "working end" : "shaft") + " on " + (w.OrganName(ps.FreeOrgan) ?? "tissue"); }
            }
            if (ps.Fixed > allow + 1e-5f) _prRefusedFixed++;
            return true;
        }

        /// <summary>
        /// With the switch on, in place of ParticleClearance (ActBurnPen): how far (m) a burning working end of radius r at q lies in particle
        /// tissue, the free particles' depth less what the press lets (while its tip capsule pushes), the fixed ones' as it is.
        /// </summary>
        bool PressBurnAt(DissectWorld w, LapInstrument inst, Vector3 q, int skip, float r, out float pen, out int organ)
        {
            pen = float.NegativeInfinity; organ = -1;
            bool pushes = PressPart(inst, true, out int unpushed);
            if (!w.PressClearance(q, skip, unpushed, out float free, out int freeOrgan, out float fix, out int fixOrgan)) return false;
            float extra = pushes ? Mathf.Max(0f, PressLimit(r) - ActBurnEnter) : 0f;
            float pf = r - free - extra, px = r - fix;
            if (px >= pf) { pen = px; organ = fixOrgan; } else { pen = pf; organ = freeOrgan; }
            return true;
        }
    }
}
