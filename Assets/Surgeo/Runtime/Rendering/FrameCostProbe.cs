namespace Surgeo.Runtime
{
    /// <summary>
    /// Adds the main thread's span from the first Update to the last LateUpdate of each frame (the scripts and the
    /// engine's work between them; the rest of a frame is rendering, physics before Update and waiting) to FrameCost as
    /// "Update to LateUpdate" (with FrameCostProbeEnd, which runs last).
    /// </summary>
    [UnityEngine.DefaultExecutionOrder(-32000)]
    public sealed class FrameCostProbe : UnityEngine.MonoBehaviour
    {
        static long _start;
        public static void Ensure()
        {
            if (FindAnyObjectByType<FrameCostProbe>() != null) return;
            var go = new UnityEngine.GameObject("Frame cost probe");
            DontDestroyOnLoad(go);
            go.AddComponent<FrameCostProbe>();
            go.AddComponent<FrameCostProbeEnd>();
        }
        void Update() => _start = FrameCost.Begin();
        internal static void Finish() => FrameCost.End("Update to LateUpdate", _start);
    }
}
