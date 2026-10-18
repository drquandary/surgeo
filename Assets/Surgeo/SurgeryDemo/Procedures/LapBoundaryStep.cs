using System.Collections.Generic;
using Surgeo.Core.Deformable;
using Surgeo.Runtime;
using UnityEngine;

namespace Surgeo.Demo
{
    /// <summary>
    /// The static boundary after every physics step too (not only once a frame) for the bodies given: the step then starts
    /// from where the boundary put them, and the picture shows the same answer whether a frame took one step or two. Once
    /// a frame only, the boundary put free particles of the cut peritoneum over Calot's triangle out of the anatomy a
    /// different way each frame (the way they came in), the step drew them back, and the picture showed them flicker 8 to
    /// 16 mm (jump probe, run j7v, step 9). Runs after the strain limit and the census (1004), before the jump probe's look
    /// after the step. -surgeo-lap-boundary-frame-only turns it off.
    /// </summary>
    [DefaultExecutionOrder(1004)]
    public sealed class LapBoundaryStep : MonoBehaviour
    {
        public LapSurgeonBase Surgeon;
        public readonly List<System.Func<SoftBodyObject>> Bodies = new List<System.Func<SoftBodyObject>>();
        /// <summary>Strain limits settled after the boundary (LapStrainLimit.Settle), as the late pass does.</summary>
        public readonly List<LapStrainLimit> Then = new List<LapStrainLimit>();

        void FixedUpdate() { if (!SoftBodyManager.Overlap) OnSoftBodyStep(); }
        void OnEnable() { if (SoftBodyManager.Overlap) SoftBodyManager.AddAfterStep(1004, OnSoftBodyStep); }
        void OnDisable() => SoftBodyManager.RemoveAfterStep(OnSoftBodyStep);
        /// <summary>After the soft bodies' step: in FixedUpdate, or after the overlapped step's finish (SoftBodyManager.Overlap).</summary>
        void OnSoftBodyStep()
        {
            long fcStart = Surgeo.Runtime.FrameCost.Begin();
            try
            {
                if (Surgeon == null) return;
                LapStaticBoundary boundary = Surgeon.Boundary;
                if (boundary == null || !boundary.isActiveAndEnabled) return;
                long cost = FrameCost.Begin();
                foreach (var get in Bodies)
                {
                    SoftBodyObject b = get();
                    if (b == null || b.State == null || !b.isActiveAndEnabled || b.ExternallyStepped || b.IsRigid) continue;
                    boundary.KeepAgain(b);
                }
                FrameCost.End("Static boundary in the step", cost);
                foreach (LapStrainLimit lim in Then) if (lim != null && lim.isActiveAndEnabled) lim.Settle("Strain limit after the step");
            }
            finally { Surgeo.Runtime.FrameCost.End("Script LapBoundaryStep FixedUpdate", fcStart); }
        }
    }
}
