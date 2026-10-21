using UnityEngine;

namespace Surgeo.Demo
{
    /// <summary>A snapshot point of <see cref="StretchTrace"/> (diagnostic): PreStep.</summary>
    [DefaultExecutionOrder(999)]
    public sealed class StretchTracePre : MonoBehaviour
    {
        void FixedUpdate()
        {
            long fcStart = Surgeo.Runtime.FrameCost.Begin();
            try { StretchTrace.Snap(StretchTrace.Point.PreStep); }
            finally { Surgeo.Runtime.FrameCost.End("Script StretchTracePre FixedUpdate", fcStart); }
        }
    }
}
