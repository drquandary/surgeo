using UnityEngine;

namespace Surgeo.Demo
{
    /// <summary>A snapshot point of <see cref="StretchTrace"/> (diagnostic): LateStart.</summary>
    [DefaultExecutionOrder(-1000)]
    public sealed class StretchTraceLateStart : MonoBehaviour
    {
        void LateUpdate() => StretchTrace.Snap(StretchTrace.Point.LateStart);
    }
}
