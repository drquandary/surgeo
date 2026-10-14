using UnityEngine;

namespace Surgeo.Demo
{
    /// <summary>A snapshot point of <see cref="StretchTrace"/> (diagnostic): PreStep.</summary>
    [DefaultExecutionOrder(999)]
    public sealed class StretchTracePre : MonoBehaviour
    {
        void FixedUpdate() => StretchTrace.Snap(StretchTrace.Point.PreStep);
    }
}
