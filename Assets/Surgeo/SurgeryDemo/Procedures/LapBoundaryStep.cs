using System.Collections.Generic;
using Surgeo.Core;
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

        /// <summary>What the boundary moved each particle in this physics step (sim units), before the strain limits after it.</summary>
        public sealed class Kept { public Vec3[] Pre = new Vec3[0], Delta = new Vec3[0]; public int Count = -1; public float At = -1f; }
        public static readonly Dictionary<SoftBodyObject, Kept> Moved = new Dictionary<SoftBodyObject, Kept>();
        /// <summary>The boundary's moves of the body in the physics step now, or null.</summary>
        public static Vec3[] MovedNow(SoftBodyObject b)
        {
            return b != null && Moved.TryGetValue(b, out Kept k) && k.At == Time.fixedTime && k.Count == b.State.ParticleCount ? k.Delta : null;
        }

        void FixedUpdate()
        {
            if (Surgeon == null) return;
            LapStaticBoundary boundary = Surgeon.Boundary;
            if (boundary == null || !boundary.isActiveAndEnabled) return;
            long cost = FrameCost.Begin();
            foreach (var get in Bodies)
            {
                SoftBodyObject b = get();
                if (b == null || b.State == null || !b.isActiveAndEnabled || b.ExternallyStepped || b.IsRigid) continue;
                int n = b.State.ParticleCount;
                if (!Moved.TryGetValue(b, out Kept k)) Moved[b] = k = new Kept();
                if (k.Pre.Length < n) { k.Pre = new Vec3[n + n / 4]; k.Delta = new Vec3[k.Pre.Length]; }
                System.Array.Copy(b.State.Positions, k.Pre, n);
                boundary.KeepAgain(b);
                Vec3[] pos = b.State.Positions;
                for (int i = 0; i < n; i++) k.Delta[i] = pos[i] - k.Pre[i];
                k.Count = n;
                k.At = Time.fixedTime;
            }
            FrameCost.End("Static boundary in the step", cost);
            foreach (LapStrainLimit lim in Then) if (lim != null && lim.isActiveAndEnabled) lim.Settle("Strain limit after the step");
        }
    }
}
