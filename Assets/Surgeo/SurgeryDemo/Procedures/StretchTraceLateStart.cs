using UnityEngine;

namespace Surgeo.Demo
{
    /// <summary>A snapshot point of <see cref="StretchTrace"/> (diagnostic): LateStart.</summary>
    [DefaultExecutionOrder(-1000)]
    public sealed class StretchTraceLateStart : MonoBehaviour
    {
        void LateUpdate()
        {
            long fcStart = Surgeo.Runtime.FrameCost.Begin();
            try { StretchTrace.Snap(StretchTrace.Point.LateStart); }
            finally { Surgeo.Runtime.FrameCost.End("Script StretchTraceLateStart LateUpdate", fcStart); }
        }
    }
}
