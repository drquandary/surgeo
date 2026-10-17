using UnityEngine;

namespace Surgeo.Demo
{
    /// <summary>A snapshot point of <see cref="StretchTrace"/> (diagnostic): PostStep.</summary>
    [DefaultExecutionOrder(1002)]
    public sealed class StretchTracePost : MonoBehaviour
    {
        void FixedUpdate()
        {
            long fcStart = Surgeo.Runtime.FrameCost.Begin();
            try { StretchTrace.Snap(StretchTrace.Point.PostStep); }
            finally { Surgeo.Runtime.FrameCost.End("Script StretchTracePost FixedUpdate", fcStart); }
        }
    }
}
