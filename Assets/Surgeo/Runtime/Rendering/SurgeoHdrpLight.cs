using UnityEngine;
using UnityEngine.Rendering;

namespace Surgeo.Runtime
{
    /// <summary>
    /// Keeps a light's intensity at the value the scene builder chose. The number is the URP intensity; on the PC ray
    /// tracing path (HDRP) the same number is used in candela for point and spot lights and in lux for directional
    /// lights (SurgeoHdrpSetup, SurgeoHdrpScene).
    /// Why: when a light gets HDRP light data for the first time, HDRP puts its own defaults on it (600 lumen for
    /// point and spot lights, 100,000 lux for a directional light), after the builder wrote its value. The value is
    /// kept here and applied when the light wakes up, on both pipelines.
    /// </summary>
    [DisallowMultipleComponent]
    [RequireComponent(typeof(Light))]
    [DefaultExecutionOrder(-1000)]
    public sealed class SurgeoHdrpLight : MonoBehaviour
    {
        public float Intensity = 1f;
        [Tooltip("HDRP only: the light's shape radius (m) for soft shadows; 0 keeps the scene default (SurgeoHdrpScene).")]
        public float ShapeRadius = 0f;
        [Tooltip("HDRP only: the inner cone of a spot light, percent of its angle (HDRP does not use Light.innerSpotAngle); negative keeps HDRP's value.")]
        public float InnerSpotPercent = -1f;

        void Awake() => Apply();

        /// <summary>Adds the component (or takes the one there), keeps the intensity and applies it.</summary>
        public static SurgeoHdrpLight Keep(Light light, float intensity)
        {
            var k = light.GetComponent<SurgeoHdrpLight>();
            if (k == null) k = light.gameObject.AddComponent<SurgeoHdrpLight>();
            k.Intensity = intensity;
            k.Apply();
            return k;
        }

        /// <summary>Unit for the light type on HDRP: lux for directional lights, candela for the others.</summary>
        public static LightUnit UnitFor(LightType type) => type == LightType.Directional ? LightUnit.Lux : LightUnit.Candela;

        /// <summary>Sets the light's unit (used by HDRP only) and intensity.</summary>
        public void Apply()
        {
            var l = GetComponent<Light>();
            if (l == null) return;
            LightUnit unit = UnitFor(l.type);
            if (l.lightUnit != unit) l.lightUnit = unit;
            if (!Mathf.Approximately(l.intensity, Intensity)) l.intensity = Intensity;
        }
    }
}
