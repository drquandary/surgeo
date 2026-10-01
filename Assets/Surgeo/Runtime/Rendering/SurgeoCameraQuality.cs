using UnityEngine;
using UnityEngine.Rendering.Universal;

namespace Surgeo.Runtime
{
    /// <summary>
    /// Per camera render options that follow the quality tier. Desktop: post processing (tone mapping, bloom) on,
    /// HDR on, and no anti aliasing by default, because DLSS 5 (and any other neural or temporal upscaler injected
    /// after the frame, such as the DLSS 5 Autopilot feeder route) wants the raw frame; F8 or -surgeo-aa smaa turns
    /// SMAA on for plain viewing. Quest: post processing off (cheap), MSAA comes from the Quest pipeline asset.
    /// </summary>
    [DisallowMultipleComponent]
    [RequireComponent(typeof(Camera))]
    public sealed class SurgeoCameraQuality : MonoBehaviour
    {
        [Tooltip("Anti aliasing on desktop. None suits DLSS 5 / upscalers; SMAA for plain viewing.")]
        public AntialiasingMode DesktopAntialiasing = AntialiasingMode.None;

        Camera _camera;

        void Awake()
        {
            _camera = GetComponent<Camera>();
            string aa = SurgeoCommandLine.Value("-surgeo-aa");
            if (aa == "smaa") DesktopAntialiasing = AntialiasingMode.SubpixelMorphologicalAntiAliasing;
            else if (aa == "fxaa") DesktopAntialiasing = AntialiasingMode.FastApproximateAntialiasing;
            else if (aa == "none") DesktopAntialiasing = AntialiasingMode.None;
            Apply();
        }

        public void Apply()
        {
            if (_camera == null) return;
            // On the HDRP (PC ray tracing) path SurgeoHdrpCamera owns anti aliasing and upscaling.
            if (!(UnityEngine.Rendering.GraphicsSettings.currentRenderPipeline is UniversalRenderPipelineAsset)) return;
            var data = _camera.GetUniversalAdditionalCameraData();
            bool low = SurgeoRenderingProfile.IsLowQuality;
            _camera.allowHDR = !low;
            _camera.allowMSAA = low;
            if (data == null) return;
            data.renderPostProcessing = !low;
            data.antialiasing = low ? AntialiasingMode.None : DesktopAntialiasing;
            data.antialiasingQuality = AntialiasingQuality.High;
            data.renderShadows = true;
        }

        void Update()
        {
            if (SurgeoRenderingProfile.IsLowQuality) return;
            if (!(UnityEngine.Rendering.GraphicsSettings.currentRenderPipeline is UniversalRenderPipelineAsset)) return;
            if (!SurgeoInput.KeyDown(SurgeoKey.F8)) return;
            DesktopAntialiasing = DesktopAntialiasing == AntialiasingMode.None ? AntialiasingMode.SubpixelMorphologicalAntiAliasing : AntialiasingMode.None;
            Apply();
        }
    }
}
