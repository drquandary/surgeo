using UnityEngine;

namespace Surgeo.Demo
{
    /// <summary>A snapshot point of <see cref="StretchTrace"/> (diagnostic): PostStep.</summary>
    [DefaultExecutionOrder(1002)]
    public sealed class StretchTracePost : MonoBehaviour
    {
        void FixedUpdate() => StretchTrace.Snap(StretchTrace.Point.PostStep);
    }
}
