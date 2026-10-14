using UnityEngine;

namespace Surgeo.Demo
{
    /// <summary>A snapshot point of <see cref="StretchTrace"/> (diagnostic): LateEnd.</summary>
    [DefaultExecutionOrder(350)]
    public sealed class StretchTraceLateEnd : MonoBehaviour
    {
        void LateUpdate() => StretchTrace.Snap(StretchTrace.Point.LateEnd);
    }
}
