using System.Collections.Generic;
using UnityEngine;
using UnityEngine.Rendering;
using UnityEngine.Rendering.HighDefinition;

namespace Surgeo.Runtime
{
    /// <summary>
    /// The camera side of the PC ray tracing path (HDRP, see SurgeoHdrpSetup in the editor). It
    ///   * turns on NVIDIA DLSS for this camera (HDRP dynamic resolution) with the chosen quality, or TAA without it;
    ///   * marks the renderers of every soft body (and of cut pieces that appear later) as dynamic geometry for ray
    ///     tracing, so the ray tracing acceleration structure follows the deforming and cut tissue every frame;
    ///   * can turn the ray traced effects off for comparisons.
    /// Command line: -surgeo-dlss off|performance|balanced|quality|ultra (default quality), -surgeo-rt off,
    /// -surgeo-aa taa|smaa|fxaa|none (used when DLSS is off). F9 cycles DLSS off / quality / performance.
    /// The first frame logs what the GPU supports (ray tracing, DLSS) and what is in use.
    /// </summary>
    [DisallowMultipleComponent]
    [RequireComponent(typeof(Camera))]
    public sealed class SurgeoHdrpCamera : MonoBehaviour
    {
        public enum DlssMode { Off = -1, Performance = 0, Balanced = 1, Quality = 2, UltraPerformance = 3 }

        public DlssMode Dlss = DlssMode.Quality;
        public bool RayTracing = true;
        [Tooltip("Single ray traced effects back to their screen space versions (-surgeo-rt-skip reflections,gi,ao,shadows), to measure what each costs.")]
        public bool SkipReflections, SkipGlobalIllumination, SkipAmbientOcclusion, SkipShadows;
        public HDAdditionalCameraData.AntialiasingMode FallbackAntialiasing = HDAdditionalCameraData.AntialiasingMode.TemporalAntialiasing;
        [Tooltip("Seconds between scans for new soft body renderers (cut pieces).")]
        public float RescanInterval = 0.5f;

        Camera _camera;
        HDAdditionalCameraData _data;
        float _nextScan;
        bool _logged;
        Volume _rtOff;
        readonly HashSet<int> _marked = new HashSet<int>();

        /// <summary>Renderers marked as dynamic ray tracing geometry so far.</summary>
        public int DynamicRenderers => _marked.Count;

        void Awake()
        {
            _camera = GetComponent<Camera>();
            _data = GetComponent<HDAdditionalCameraData>();
            if (_data == null) _data = gameObject.AddComponent<HDAdditionalCameraData>();
            string d = SurgeoCommandLine.Value("-surgeo-dlss");
            if (d == "off") Dlss = DlssMode.Off;
            else if (d == "performance") Dlss = DlssMode.Performance;
            else if (d == "balanced") Dlss = DlssMode.Balanced;
            else if (d == "quality") Dlss = DlssMode.Quality;
            else if (d == "ultra") Dlss = DlssMode.UltraPerformance;
            if (SurgeoCommandLine.Value("-surgeo-rt") == "off") RayTracing = false;
            if (SurgeoCommandLine.Has("-surgeo-no-sss"))
            {
                // Check: subsurface scattering off for this camera.
                _data.customRenderingSettings = true;
                FrameSettingsOverrideMask mask = _data.renderingPathCustomFrameSettingsOverrideMask;
                mask.mask[(uint)FrameSettingsField.SubsurfaceScattering] = true;
                _data.renderingPathCustomFrameSettingsOverrideMask = mask;
                _data.renderingPathCustomFrameSettings.SetEnabled(FrameSettingsField.SubsurfaceScattering, false);
                Debug.Log("Surgeo: subsurface scattering off (-surgeo-no-sss).");
            }
            string skip = SurgeoCommandLine.Value("-surgeo-rt-skip");
            if (!string.IsNullOrEmpty(skip))
                foreach (string k in skip.Split(','))
                {
                    string t = k.Trim();
                    if (t == "reflections") SkipReflections = true;
                    else if (t == "gi") SkipGlobalIllumination = true;
                    else if (t == "ao") SkipAmbientOcclusion = true;
                    else if (t == "shadows") SkipShadows = true;
                }
            string aa = SurgeoCommandLine.Value("-surgeo-aa");
            if (aa == "taa") FallbackAntialiasing = HDAdditionalCameraData.AntialiasingMode.TemporalAntialiasing;
            else if (aa == "smaa") FallbackAntialiasing = HDAdditionalCameraData.AntialiasingMode.SubpixelMorphologicalAntiAliasing;
            else if (aa == "fxaa") FallbackAntialiasing = HDAdditionalCameraData.AntialiasingMode.FastApproximateAntialiasing;
            else if (aa == "none") FallbackAntialiasing = HDAdditionalCameraData.AntialiasingMode.None;
            Apply();
        }

        /// <summary>Applies the DLSS, anti aliasing and ray tracing choices.</summary>
        public void Apply()
        {
            if (_data == null) return;
            bool dlss = Dlss != DlssMode.Off;
            _data.allowDynamicResolution = dlss;
            _data.allowDeepLearningSuperSampling = dlss;
            _data.deepLearningSuperSamplingUseCustomQualitySettings = dlss;
            if (dlss) _data.deepLearningSuperSamplingQuality = (uint)Dlss;
            _data.deepLearningSuperSamplingUseOptimalSettings = true;
            // DLSS does its own anti aliasing; without it TAA (or the chosen one) runs.
            _data.antialiasing = dlss ? HDAdditionalCameraData.AntialiasingMode.TemporalAntialiasing : FallbackAntialiasing;
            _camera.allowDynamicResolution = dlss;
            SetRayTracingOverride(!RayTracing);
        }

        /// <summary>A high priority volume that switches ray traced effects back to their screen space versions (all when off, else the skipped ones).</summary>
        void SetRayTracingOverride(bool off)
        {
            bool refl = off || SkipReflections, gi = off || SkipGlobalIllumination, ao = off || SkipAmbientOcclusion, shadows = off || SkipShadows;
            if (!refl && !gi && !ao && !shadows) { if (_rtOff != null) _rtOff.enabled = false; return; }
            if (_rtOff == null)
            {
                var go = new GameObject("Surgeo RT Off Volume");
                go.transform.SetParent(transform, false);
                _rtOff = go.AddComponent<Volume>();
                _rtOff.isGlobal = true;
                _rtOff.priority = 1000f;
                _rtOff.sharedProfile = ScriptableObject.CreateInstance<VolumeProfile>();
            }
            VolumeProfile p = _rtOff.sharedProfile;
            if (refl && !p.Has<ScreenSpaceReflection>()) p.Add<ScreenSpaceReflection>(true).tracing.Override(RayCastingMode.RayMarching);
            if (gi && !p.Has<GlobalIllumination>()) p.Add<GlobalIllumination>(true).tracing.Override(RayCastingMode.RayMarching);
            if (ao && !p.Has<ScreenSpaceAmbientOcclusion>()) p.Add<ScreenSpaceAmbientOcclusion>(true).rayTracing.Override(false);
            if (shadows)
                foreach (Light l in FindObjectsByType<Light>(FindObjectsSortMode.None))
                {
                    var hd = l.GetComponent<HDAdditionalLightData>();
                    if (hd != null) hd.useRayTracedShadows = false;
                }
            _rtOff.enabled = true;
        }

        void Update()
        {
            if (Time.unscaledTime >= _nextScan)
            {
                _nextScan = Time.unscaledTime + RescanInterval;
                MarkSoftBodies();
            }
            if (!_logged) { _logged = true; LogState(); }
            if (SurgeoInput.KeyDown(SurgeoKey.F9))
            {
                Dlss = Dlss == DlssMode.Off ? DlssMode.Quality : Dlss == DlssMode.Quality ? DlssMode.Performance : DlssMode.Off;
                Apply();
                Debug.Log("Surgeo: DLSS " + Dlss + ".");
            }
        }

        /// <summary>Marks every renderer under a soft body as dynamic geometry for the ray tracing acceleration structure.</summary>
        public void MarkSoftBodies()
        {
            foreach (SoftBodyObject body in FindObjectsByType<SoftBodyObject>(FindObjectsSortMode.None))
                foreach (Renderer r in body.GetComponentsInChildren<Renderer>(true))
                {
                    if (!_marked.Add(r.GetInstanceID())) continue;
                    r.rayTracingMode = UnityEngine.Experimental.Rendering.RayTracingMode.DynamicGeometry;
                }
        }

        void LogState()
        {
            Debug.Log("Surgeo: HDRP camera: graphics " + SystemInfo.graphicsDeviceType + ", ray tracing supported " + SystemInfo.supportsRayTracing +
                      (RayTracing ? " (on" + (SkipReflections ? ", reflections skipped" : "") + (SkipGlobalIllumination ? ", global illumination skipped" : "") + (SkipAmbientOcclusion ? ", ambient occlusion skipped" : "") + (SkipShadows ? ", shadows skipped" : "") + ")" : " (off by -surgeo-rt off)") + ", DLSS detected " + HDDynamicResolutionPlatformCapabilities.DLSSDetected +
                      ", DLSS " + Dlss + ", anti aliasing " + _data.antialiasing + ", dynamic ray tracing renderers " + _marked.Count + ".");
            var sb = new System.Text.StringBuilder("Surgeo: HDRP lights:");
            foreach (Light l in FindObjectsByType<Light>(FindObjectsSortMode.InstanceID))
                if (l.enabled) sb.Append(' ').Append(l.name).Append(' ').Append(l.type).Append(' ').Append(l.intensity.ToString("0.###")).Append(' ').Append(l.lightUnit).Append(';');
            Debug.Log(sb.ToString());
        }
    }
}
