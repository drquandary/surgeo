using System.Collections.Generic;
using UnityEngine;

namespace Surgeo.Runtime
{
    /// <summary>
    /// A longer fixed step with the soft bodies' substeps raised by the same ratio (rounded up), so no substep is longer than
    /// before: fewer fixed updates a frame, and with them fewer runs of the fix-up layers that run once a fixed update
    /// (at 30 fps a 20 ms step ran them 1.67 times a frame; one 33 ms step a frame was 7 to 17 ms a frame faster in lap
    /// chole runs p43 and p45, steps 5 to 12). Bodies that appear later are raised when they are first seen (looked for at
    /// the start and every 30 frames).
    /// </summary>
    public sealed class FixedStepSubsteps : MonoBehaviour
    {
        /// <summary>The ratio the substeps are raised by (the new step over the one before).</summary>
        public float Ratio = 1f;

        readonly HashSet<int> _scaled = new HashSet<int>();

        /// <summary>Sets the fixed step (s) and raises the soft bodies' substeps by the ratio to the step before; returns the component doing it (null when the step does not change).</summary>
        public static FixedStepSubsteps Apply(GameObject host, float step, string why)
        {
            if (step <= 0f || Mathf.Abs(step - Time.fixedDeltaTime) < 1e-6f) return null;
            float ratio = step / Time.fixedDeltaTime;
            Debug.Log("[Surgeo] Fixed step " + (Time.fixedDeltaTime * 1000f).ToString("0.0") + " to " + (step * 1000f).ToString("0.0") + " ms, soft body substeps times " + ratio.ToString("0.00") + " rounded up (" + why + ").");
            Time.fixedDeltaTime = step;
            var c = host.AddComponent<FixedStepSubsteps>();
            c.Ratio = ratio;
            c.ScaleNew();
            return c;
        }

        void Start() => ScaleNew();

        void Update()
        {
            if (Time.frameCount % 30 == 0) ScaleNew();
        }

        void ScaleNew()
        {
            if (Ratio == 1f) return;
            foreach (var body in FindObjectsByType<SoftBodyObject>(FindObjectsInactive.Include, FindObjectsSortMode.None))
            {
                if (!_scaled.Add(body.GetInstanceID())) continue;
                int before = body.Substeps;
                body.Substeps = Mathf.Max(1, Mathf.CeilToInt(before * Ratio - 1e-3f));
                Debug.Log("[Surgeo] " + body.name + " substeps " + before + " to " + body.Substeps + " (fixed step).");
            }
        }
    }
}
