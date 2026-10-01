using UnityEngine;
using UnityEngine.Rendering;

namespace Surgeo.Runtime
{
    /// <summary>
    /// Records the render pipeline assets and the post processing profile that Surgeo > Rendering > Setup Realistic
    /// Rendering created (Assets/Surgeo/Generated/Rendering/Pipeline/SurgeoRenderSettings.asset). The quality levels
    /// decide which asset a platform uses; the scene builders read the profile from here.
    /// </summary>
    public sealed class SurgeoRenderSettings : ScriptableObject
    {
        [Tooltip("Windows and editor: HDR, soft shadows, SSAO, no MSAA (DLSS 5 and other post upscalers want a clean, non multisampled frame).")]
        public RenderPipelineAsset DesktopPipeline;

        [Tooltip("Quest (Android): lighter shadows, MSAA, no HDR post processing.")]
        public RenderPipelineAsset QuestPipeline;

        [Tooltip("Post processing volume profile used by the scene builders.")]
        public VolumeProfile PostProcessing;
    }
}
