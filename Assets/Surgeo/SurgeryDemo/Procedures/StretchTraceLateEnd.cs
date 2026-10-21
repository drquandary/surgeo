using UnityEngine;

namespace Surgeo.Demo
{
    /// <summary>A snapshot point of <see cref="StretchTrace"/> (diagnostic): LateEnd.</summary>
    [DefaultExecutionOrder(350)]
    public sealed class StretchTraceLateEnd : MonoBehaviour
    {
        void LateUpdate()
        {
            long fcStart = Surgeo.Runtime.FrameCost.Begin();
            try { StretchTrace.Snap(StretchTrace.Point.LateEnd); }
            finally { Surgeo.Runtime.FrameCost.End("Script StretchTraceLateEnd LateUpdate", fcStart); }
        }
    }
}
