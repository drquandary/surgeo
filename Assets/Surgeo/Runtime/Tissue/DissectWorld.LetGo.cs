using UnityEngine;
using Debug = UnityEngine.Debug;

namespace Surgeo.Runtime
{
    // Two switches about one rule of the solver, both default off (generic: no case, organ or id is named).
    //
    // The rule (Goal, DissectWorld.compute): a particle stops following a block whose place for it is more than _Break away.
    // It was added after run dw14 (liver particles drawn 449 mm after the gall bladder) and is 3 particle spacings (6 mm on
    // the 2 mm lattice). It leaves no trace: the particle is not marked, the block keeps it in its fit, nothing is logged.
    //
    // Run benchR6 (12-16, the retraction bench with no scripted organ move): jaws that held 23 particles drew them 57 mm; the
    // wall beside them followed 17.0 of 21.2, 16.0 of 21.2, then 8.5 of 14.6 mm; 371 pairs of neighbouring particles ended
    // over 3 times their rest distance apart; 13 s after the jaws let go nothing had come back (the particles the jaws had
    // held lay past the limit from every block of theirs, so they had no goal at all). The paper's code keeps a particle
    // until its residual is thresh_part (0.03) and then tears it from the region (a counted fracture, the region cut).
    //
    //   -surgeo-dissect-world-break-mm MM   the limit in mm (default 0: the old 3 particle spacings).
    //   -surgeo-selfcheck-letgo 1           counts, in the last Goal pass of each step, the block goals the rule left out,
    //                                       the particles with one or more left out and the particles left no block at
    //                                       all (cut loose and bagged particles are not counted; held and pinned ones
    //                                       never reach the rule). Prints "[Surgeo] SELFCHECK let_go step='..' .. PASS|FAIL"
    //                                       with the other self-checks (-surgeo-selfcheck 1): FAIL when any particle was
    //                                       let go in a step since the last line.
    public sealed partial class DissectWorld
    {
        static readonly float BreakMm = Arg("-surgeo-dissect-world-break-mm", 0f);
        public static readonly bool LetGoCheck = SurgeoCommandLine.RawValue("-surgeo-selfcheck-letgo") == "1";

        uint _lgGoals, _lgParts, _lgNone;                 // the newest step read back
        uint _lgGoalsMost, _lgPartsMost, _lgNoneMost;     // the most in one step since the last SELFCHECK line
        uint _lgPartsWindow, _lgNoneWindow;               // the most in one step since the last Report
        int _lgSteps;                                     // steps read back since the last SELFCHECK line

        /// <summary>How far a block's place for a particle may be from it before the particle stops following that block (m).</summary>
        float BreakDistance() => BreakMm > 0f ? BreakMm * 1e-3f : 3f * _h;

        /// <summary>One step's counts, from the stats readback (_Stats 12, 13, 14).</summary>
        void LetGoApply(uint goals, uint parts, uint none)
        {
            if (!LetGoCheck) return;
            _lgGoals = goals; _lgParts = parts; _lgNone = none; _lgSteps++;
            if (goals > _lgGoalsMost) _lgGoalsMost = goals;
            if (parts > _lgPartsMost) _lgPartsMost = parts;
            if (none > _lgNoneMost) _lgNoneMost = none;
            if (parts > _lgPartsWindow) _lgPartsWindow = parts;
            if (none > _lgNoneWindow) _lgNoneWindow = none;
        }

        /// <summary>With the solver's report every 150 steps.</summary>
        void LetGoLog()
        {
            if (!LetGoCheck) return;
            Debug.Log("[Surgeo] Dissect world: let go at step " + _step + " (limit " + (BreakDistance() * 1e3f).ToString("0.0") + " mm): now " + _lgParts + " particles do not follow " + _lgGoals +
                      " of their blocks, " + _lgNone + " of them follow none; most in a step since the last report: " + _lgPartsWindow + " particles, " + _lgNoneWindow + " following none.");
            _lgPartsWindow = 0; _lgNoneWindow = 0;
        }

        /// <summary>The self-check line for the step that has just finished.</summary>
        void LetGoReport(string step)
        {
            if (!LetGoCheck) return;
            bool ok = _lgSteps > 0 && _lgPartsMost == 0;
            Debug.Log("[Surgeo] SELFCHECK let_go step='" + step + "' limit_mm=" + (BreakDistance() * 1e3f).ToString("0.0") + " steps=" + _lgSteps + " particles_now=" + _lgParts + " goals_now=" + _lgGoals +
                      " no_block_now=" + _lgNone + " particles_most=" + _lgPartsMost + " goals_most=" + _lgGoalsMost + " no_block_most=" + _lgNoneMost + (_lgSteps == 0 ? " unavailable (no step read back)" : "") + " " + (ok ? "PASS" : "FAIL"));
            _lgGoalsMost = 0; _lgPartsMost = 0; _lgNoneMost = 0; _lgSteps = 0;
        }
    }
}
