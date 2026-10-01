using System;
using System.Collections.Generic;

namespace Surgeo.Core.Deformable
{
    /// <summary>
    /// End of step tearing, shared by the managed solver and the Burst backend so both tear exactly the same constraints.
    ///
    /// Strain is measured after the whole step (after collisions), not inside a substep, and a Structural or Lattice
    /// constraint tears only after its strain has stayed above the material TearThreshold for
    /// SolverSettings.TearPersistence seconds. Without that filter, bodies stepped with few substeps tore on contact:
    /// the first frames of an impact stretch the links next to the contact far past any tear threshold before the
    /// solver catches up (measured: a liver ball resting on a table tore 176 links at 4 substeps, 0 at 16).
    /// </summary>
    public static class TearDetector
    {
        /// <summary>
        /// Updates every constraint's over strain timer and removes the ones that tore. Appends the removed indices
        /// (descending, as removed with swap back) to state.TornThisStep and copies of the constraints to tornOut.
        /// Returns the number torn. Does nothing when tearing is off or the material has no threshold.
        /// </summary>
        public static int Update(SoftBodyState state, SolverSettings settings, float dt, List<DistanceConstraintData> tornOut, List<int> scratch)
        {
            if (settings == null || !settings.EnableTearing || state.Material.TearThreshold <= 0f) return 0;
            float threshold = state.Material.TearThreshold;
            float persistence = MathF.Max(0f, settings.TearPersistence);
            var dist = state.Distance;
            Vec3[] pos = state.Positions;
            scratch.Clear();
            for (int i = 0; i < dist.Count; i++)
            {
                ref DistanceConstraintData c = ref dist.Items[i];
                if (c.Type != DistanceConstraintType.Structural && c.Type != DistanceConstraintType.Lattice) continue;
                if (c.RestLength <= ConstraintKernels.MinLength) continue;
                float strain = Vec3.Distance(pos[c.A], pos[c.B]) / c.RestLength - 1f;
                if (strain > threshold)
                {
                    c.OverStrainTime += dt;
                    if (c.OverStrainTime >= persistence) scratch.Add(i);
                }
                else c.OverStrainTime = 0f;
            }
            if (scratch.Count == 0) return 0;
            // Descending removal with swap back keeps every remaining candidate at its original index.
            for (int k = scratch.Count - 1; k >= 0; k--)
            {
                int idx = scratch[k];
                state.TornThisStep.Add(idx);
                tornOut?.Add(dist.Items[idx]);
                dist.RemoveAtSwapBack(idx);
            }
            state.ConstraintVersion++;
            return scratch.Count;
        }
    }
}
