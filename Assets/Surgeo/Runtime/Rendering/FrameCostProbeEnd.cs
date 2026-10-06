namespace Surgeo.Runtime
{
    /// <summary>Ends the frame span of <see cref="FrameCostProbe"/> (runs after every other LateUpdate).</summary>
    [UnityEngine.DefaultExecutionOrder(32000)]
    public sealed class FrameCostProbeEnd : UnityEngine.MonoBehaviour
    {
        void LateUpdate() => FrameCostProbe.Finish();
    }
}
