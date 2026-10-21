using Surgeo.Runtime;
using UnityEngine;

namespace Surgeo.Demo
{
    /// <summary>A snapshot point of <see cref="StretchTrace"/> (diagnostic): PostStep.</summary>
    [DefaultExecutionOrder(1002)]
    public sealed class StretchTracePost : MonoBehaviour
    {
        void FixedUpdate() { if (!SoftBodyManager.Overlap) OnSoftBodyStep(); }
        void OnEnable() { if (SoftBodyManager.Overlap) SoftBodyManager.AddAfterStep(1002, OnSoftBodyStep); }
        void OnDisable() => SoftBodyManager.RemoveAfterStep(OnSoftBodyStep);
        /// <summary>After the soft bodies' step: in FixedUpdate, or after the overlapped step's finish (SoftBodyManager.Overlap).</summary>
        void OnSoftBodyStep()
        {
            long fcStart = Surgeo.Runtime.FrameCost.Begin();
            try { StretchTrace.Snap(StretchTrace.Point.PostStep); }
            finally { Surgeo.Runtime.FrameCost.End("Script StretchTracePost FixedUpdate", fcStart); }
        }
    }
}
