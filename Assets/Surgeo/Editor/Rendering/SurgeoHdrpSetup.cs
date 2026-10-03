using System;
using System.Collections.Generic;
using System.Reflection;
using Surgeo.Runtime;
using UnityEditor;
using UnityEngine;
using UnityEngine.Rendering;
using UnityEngine.Rendering.HighDefinition;

namespace Surgeo.Editor.Rendering
{
    /// <summary>
    /// The PC (RTX) rendering path: the High Definition Render Pipeline with hardware ray tracing (DXR, Direct3D 12) and
    /// NVIDIA DLSS. Menu Surgeo > Rendering > Use HDRP Ray Tracing (PC). It creates (or updates) an HDRP asset, makes the
    /// desktop half of the quality levels and the editor use it (the Quest half keeps its URP asset, so an Android build
    /// stays possible), turns Direct3D 12 on for Windows, makes the diffusion profiles of the tissue families and the
    /// volume profile, and converts the Surgeo materials (TissueMaterialLibrary) to HDRP.
    ///
    /// Ray traced: reflections, global illumination, ambient occlusion, the shadows of the surgical lamps and of the
    /// ceiling light, and subsurface scattering. Unity's DLSS (com.unity.modules.nvidia) upscales through HDRP's dynamic
    /// resolution. Everything else (simulation, cutting, scenes) is the same as on the URP path.
    ///
    /// The light units: the scenes were tuned with URP light intensities. On this path point and spot lights use candela
    /// and the ceiling light lux, with the same numbers, and a fixed exposure (FixedExposureEv100) brings the image to
    /// about the URP brightness (URP has no 1/pi in its diffuse term: an exposure multiplier of pi, EV100 = log2(1 /
    /// (1.2 pi)) = -1.91). Values are artistic, tuned by eye, not measured operating room photometry.
    /// </summary>
    public static class SurgeoHdrpSetup
    {
        public const string HdrpAssetPath = SurgeoRenderingSetup.PipelineFolder + "/Surgeo_DesktopHDRP.asset";
        public const string HdrpVolumePath = SurgeoRenderingSetup.PipelineFolder + "/Surgeo_HDRP_Volume.asset";
        public const string DiffusionFolder = SurgeoRenderingSetup.PipelineFolder + "/Diffusion";
        /// <summary>Exposure that gives about the brightness the scenes had in URP (see the class notes).</summary>
        public const float FixedExposureEv100 = -1.91f;

        /// <summary>Whether the editor currently renders with HDRP (the materials and scenes are then made for HDRP).</summary>
        public static bool IsActive => GraphicsSettings.defaultRenderPipeline is HDRenderPipelineAsset;

        [MenuItem("Surgeo/Rendering/Use HDRP Ray Tracing (PC)", priority = 62)]
        public static void UseHdrpMenu()
        {
            Setup();
            TissueMaterialLibrary.EnsureAll();
            Debug.Log("Surgeo: HDRP with ray tracing and DLSS set up (" + HdrpAssetPath + "). Restart the editor once so it runs on Direct3D 12 (ray tracing needs it). Rebuild or convert the scenes: Surgeo > Rendering > Convert Open Scene to HDRP.");
        }

        /// <summary>Batch mode: -executeMethod Surgeo.Editor.Rendering.SurgeoHdrpSetup.SetupFromCommandLine (exit 0 on success).</summary>
        public static void SetupFromCommandLine()
        {
            int code = 1;
            try
            {
                Setup();
                TissueMaterialLibrary.EnsureAll();
                Debug.Log("Surgeo: HDRP set up in batch mode. Active pipeline " + GraphicsSettings.defaultRenderPipeline + ", ray tracing support in the asset " +
                          ((HDRenderPipelineAsset)GraphicsSettings.defaultRenderPipeline).currentPlatformRenderPipelineSettings.supportRayTracing + ".");
                code = 0;
            }
            catch (Exception e) { Debug.LogException(e); }
            EditorApplication.Exit(code);
        }

        [MenuItem("Surgeo/Rendering/Use URP (Quest and Direct3D 11)", priority = 63)]
        public static void UseUrpMenu()
        {
            SurgeoRenderSettings settings = SurgeoRenderingSetup.Setup();
            TissueMaterialLibrary.EnsureAll();
            Debug.Log("Surgeo: URP active again (" + AssetDatabase.GetAssetPath(settings.DesktopPipeline) + ").");
        }

        /// <summary>Creates or updates everything the HDRP path needs and makes it the editor's and the desktop's pipeline.</summary>
        public static HDRenderPipelineAsset Setup()
        {
            // The URP assets stay (the Quest half of the quality levels keeps using them).
            SurgeoRenderSettings settings = SurgeoRenderingSetup.Setup();
            HDRenderPipelineAsset asset = EnsureAsset();
            GraphicsSettings.defaultRenderPipeline = asset;
            SurgeoRenderingSetup.AssignQualityLevels(asset, settings.QuestPipeline);
            EnsureGlobalSettings();
            DiffusionProfileSettings[] profiles = EnsureDiffusionProfiles();
            EnsureVolumeProfile(profiles);
            ConfigurePlayer();
            AssetDatabase.SaveAssets();
            return asset;
        }

        /// <summary>Runs Setup when the HDRP asset is missing or not active.</summary>
        public static void EnsureReady()
        {
            if (!IsActive || AssetDatabase.LoadAssetAtPath<HDRenderPipelineAsset>(HdrpAssetPath) == null) Setup();
        }

        static HDRenderPipelineAsset EnsureAsset()
        {
            SurgeoEditorUtil.EnsureFolder(SurgeoRenderingSetup.PipelineFolder);
            var asset = AssetDatabase.LoadAssetAtPath<HDRenderPipelineAsset>(HdrpAssetPath);
            if (asset == null)
            {
                asset = ScriptableObject.CreateInstance<HDRenderPipelineAsset>();
                asset.name = "Surgeo_DesktopHDRP";
                AssetDatabase.CreateAsset(asset, HdrpAssetPath);
            }
            RenderPipelineSettings s = asset.currentPlatformRenderPipelineSettings;
            s.supportRayTracing = true;
            s.supportedRayTracingMode = RenderPipelineSettings.SupportedRayTracingMode.Both;
            s.supportSSR = true;
            s.supportSSGI = true;
            s.supportSSAO = true;
            s.supportSubsurfaceScattering = true;
            s.supportMotionVectors = true; // DLSS and TAA need them
            s.supportDecals = true;
            s.supportVolumetrics = false;
            s.supportDistortion = false;
            s.colorBufferFormat = RenderPipelineSettings.ColorBufferFormat.R16G16B16A16;
            s.msaaSampleCount = MSAASamples.None;
            s.hdShadowInitParams.supportScreenSpaceShadows = true;
            s.hdShadowInitParams.maxScreenSpaceShadowSlots = 4;

            GlobalDynamicResolutionSettings dr = s.dynamicResolutionSettings;
            dr.enabled = true;
            dr.dynResType = DynamicResolutionType.Hardware;
            dr.enableDLSS = true;
            dr.DLSSUseOptimalSettings = true;
            dr.DLSSPerfQualitySetting = 2; // NVIDIA quality preset "Quality" (0 performance, 1 balanced, 2 quality, 3 ultra performance)
            dr.DLSSSharpness = 0.3f;
            dr.advancedUpscalersByPriority = new List<AdvancedUpscalers> { AdvancedUpscalers.DLSS };
            dr.maxPercentage = 100f;
            dr.minPercentage = 50f;
            dr.forceResolution = false;
            s.dynamicResolutionSettings = dr;
            asset.currentPlatformRenderPipelineSettings = s;
            EditorUtility.SetDirty(asset);
            return asset;
        }

        /// <summary>HDRP's global settings (its resources, the ray tracing resources and the default frame settings).</summary>
        static void EnsureGlobalSettings()
        {
            // HDRenderPipelineGlobalSettings.Ensure(bool) is internal; it creates the asset with every resource when missing.
            Type globals = typeof(HDRenderPipeline).Assembly.GetType("UnityEngine.Rendering.HighDefinition.HDRenderPipelineGlobalSettings");
            MethodInfo ensure = globals?.GetMethod("Ensure", BindingFlags.Static | BindingFlags.NonPublic | BindingFlags.Public);
            if (ensure != null) ensure.Invoke(null, new object[] { true });
            else Debug.LogWarning("Surgeo: HDRenderPipelineGlobalSettings.Ensure not found (HDRP version change?); open Window > Rendering > HDRP Wizard once.");
        }

        static void ConfigurePlayer()
        {
            // Ray tracing needs Direct3D 12 (the editor too: restart it once after this).
            PlayerSettings.SetUseDefaultGraphicsAPIs(BuildTarget.StandaloneWindows64, false);
            PlayerSettings.SetGraphicsAPIs(BuildTarget.StandaloneWindows64, new[] { GraphicsDeviceType.Direct3D12 });
            if (PlayerSettings.colorSpace != ColorSpace.Linear) PlayerSettings.colorSpace = ColorSpace.Linear;
        }

        // ------------------------------------------------------------------ diffusion profiles

        /// <summary>A family of tissues that scatter light alike (one HDRP diffusion profile each).</summary>
        public enum ScatterFamily { Skin, Fat, Muscle, Organ, Vessel, Pale }

        /// <summary>
        /// The scattering of each family: mean free path colour (mm, per channel, red scatters furthest as in all soft
        /// tissue) and the transmission tint. Artistic values in the range of HDRP's skin preset, not measurements.
        /// </summary>
        static void Describe(ScatterFamily f, out Color distanceMm, out Color transmission)
        {
            switch (f)
            {
                case ScatterFamily.Skin: distanceMm = new Color(1.2f, 0.55f, 0.3f); transmission = new Color(1f, 0.35f, 0.2f); break;
                case ScatterFamily.Fat: distanceMm = new Color(2.5f, 1.8f, 0.9f); transmission = new Color(1f, 0.75f, 0.35f); break;
                case ScatterFamily.Muscle: distanceMm = new Color(1.4f, 0.35f, 0.25f); transmission = new Color(0.9f, 0.15f, 0.08f); break;
                case ScatterFamily.Organ: distanceMm = new Color(1.6f, 0.45f, 0.3f); transmission = new Color(0.85f, 0.15f, 0.08f); break;
                case ScatterFamily.Vessel: distanceMm = new Color(0.9f, 0.4f, 0.35f); transmission = new Color(0.8f, 0.15f, 0.1f); break;
                default: distanceMm = new Color(1.0f, 0.8f, 0.6f); transmission = new Color(0.9f, 0.8f, 0.65f); break;
            }
        }

        /// <summary>The scatter family of a tissue look (TissueMaterialLibrary.LookNames); null for looks without scattering.</summary>
        public static ScatterFamily? FamilyFor(string look)
        {
            switch (look)
            {
                case "Skin": case "Dermis": return ScatterFamily.Skin;
                case "Fat": return ScatterFamily.Fat;
                case "Muscle": case "Heart": return ScatterFamily.Muscle;
                case "Liver": case "Kidney": case "Spleen": case "Gland": case "Bowel": case "Mucosa": case "Bile": case "Brain": case "Blood": case "Fluid": return ScatterFamily.Organ;
                case "Artery": case "Vein": case "Nerve": return ScatterFamily.Vessel;
                case "Tendon": case "Fascia": case "Cartilage": case "Airway": case "Eye": return ScatterFamily.Pale;
                default: return null; // Hair, Bone, Tooth: no subsurface scattering
            }
        }

        public static DiffusionProfileSettings Profile(ScatterFamily f) => AssetDatabase.LoadAssetAtPath<DiffusionProfileSettings>(DiffusionFolder + "/Surgeo_" + f + ".asset");

        static DiffusionProfileSettings[] EnsureDiffusionProfiles()
        {
            SurgeoEditorUtil.EnsureFolder(DiffusionFolder);
            var list = new List<DiffusionProfileSettings>();
            foreach (ScatterFamily f in Enum.GetValues(typeof(ScatterFamily)))
            {
                string path = DiffusionFolder + "/Surgeo_" + f + ".asset";
                var p = AssetDatabase.LoadAssetAtPath<DiffusionProfileSettings>(path);
                if (p == null)
                {
                    p = ScriptableObject.CreateInstance<DiffusionProfileSettings>();
                    p.name = "Surgeo_" + f;
                    AssetDatabase.CreateAsset(p, path);
                }
                Describe(f, out Color d, out Color t);
                p.scatteringDistance = d;     // HDRP keeps the colour normalised and the largest channel as its multiplier
                p.worldScale = 1f;            // 1 unit = 1 m
                p.indexOfRefraction = 1.4f;   // soft tissue
                p.transmissionTint = t;
                EditorUtility.SetDirty(p);
                list.Add(p);
            }
            return list.ToArray();
        }

        // ------------------------------------------------------------------ volume

        /// <summary>
        /// Ray traced reflections, global illumination and ambient occlusion, ray traced contact shadows, a dim grey
        /// gradient sky (the room shell blocks most of it), fixed exposure, ACES tone mapping and a little bloom.
        /// </summary>
        public static VolumeProfile EnsureVolumeProfile(DiffusionProfileSettings[] profiles = null)
        {
            var profile = AssetDatabase.LoadAssetAtPath<VolumeProfile>(HdrpVolumePath);
            if (profile == null)
            {
                profile = ScriptableObject.CreateInstance<VolumeProfile>();
                AssetDatabase.CreateAsset(profile, HdrpVolumePath);
            }
            var env = GetOrAdd<VisualEnvironment>(profile);
            env.skyType.Override((int)SkyType.Gradient);
            env.skyAmbientMode.Override(SkyAmbientMode.Dynamic);
            var sky = GetOrAdd<GradientSky>(profile);
            sky.top.Override(new Color(0.55f, 0.6f, 0.62f));
            sky.middle.Override(new Color(0.5f, 0.52f, 0.53f));
            sky.bottom.Override(new Color(0.3f, 0.3f, 0.31f));
            sky.gradientDiffusion.Override(1f);
            sky.exposure.Override(0f);

            var exposure = GetOrAdd<Exposure>(profile);
            exposure.mode.Override(ExposureMode.Fixed);
            exposure.fixedExposure.Override(FixedExposureEv100);

            var tone = GetOrAdd<UnityEngine.Rendering.HighDefinition.Tonemapping>(profile);
            tone.mode.Override(UnityEngine.Rendering.HighDefinition.TonemappingMode.ACES);
            var bloom = GetOrAdd<UnityEngine.Rendering.HighDefinition.Bloom>(profile);
            bloom.threshold.Override(1.1f);
            bloom.intensity.Override(0.15f);
            bloom.scatter.Override(0.6f);

            var rt = GetOrAdd<RayTracingSettings>(profile);
            rt.rayBias.Override(0.0005f);
            rt.distantRayBias.Override(0.001f);

            var ssr = GetOrAdd<ScreenSpaceReflection>(profile);
            ssr.enabled.Override(true);
            ssr.tracing.Override(RayCastingMode.RayTracing);
            ssr.mode.Override(RayTracingMode.Quality);
            ssr.sampleCount.Override(1);
            ssr.bounceCount.Override(1);

            var gi = GetOrAdd<GlobalIllumination>(profile);
            gi.enable.Override(true);
            gi.tracing.Override(RayCastingMode.RayTracing);
            gi.mode.Override(RayTracingMode.Performance);

            var ao = GetOrAdd<ScreenSpaceAmbientOcclusion>(profile);
            ao.rayTracing.Override(true);
            ao.intensity.Override(1.0f);

            var contact = GetOrAdd<ContactShadows>(profile);
            contact.enable.Override(true);
            contact.length.Override(0.03f);

            var shadows = GetOrAdd<HDShadowSettings>(profile);
            shadows.maxShadowDistance.Override(8f);

            if (profiles != null && profiles.Length > 0)
            {
                var dpl = GetOrAdd<DiffusionProfileList>(profile);
                dpl.diffusionProfiles.Override(profiles);
            }
            EditorUtility.SetDirty(profile);
            return profile;
        }

        /// <summary>Exposure for the surgical field lighting (OperatingRoomBuilder.Build with surgicalField): the field a little darker than before (EV100 0 washed the skin and the iodine out under ACES), the room much darker.</summary>
        public const float SurgicalFieldExposureEv100 = 0.5f;
        /// <summary>Gradient sky exposure (EV) with the surgical field lighting: less light from the sky in the room.</summary>
        public const float SurgicalFieldSkyExposure = -0.8f;

        /// <summary>
        /// A volume profile at path that sets only the exposure (fixed, SurgicalFieldExposureEv100) and the gradient sky's
        /// exposure (SurgicalFieldSkyExposure), for a scene lit by the surgical field lamps: put on a global volume above
        /// the Surgeo HDRP volume, so everything else comes from it.
        /// </summary>
        public static VolumeProfile EnsureSurgicalFieldProfile(string path)
        {
            var profile = AssetDatabase.LoadAssetAtPath<VolumeProfile>(path);
            if (profile == null)
            {
                profile = ScriptableObject.CreateInstance<VolumeProfile>();
                AssetDatabase.CreateAsset(profile, path);
            }
            var exposure = GetOrAdd<Exposure>(profile);
            exposure.mode.Override(ExposureMode.Fixed);
            exposure.fixedExposure.Override(SurgicalFieldExposureEv100);
            var sky = GetOrAdd<GradientSky>(profile);
            sky.exposure.Override(SurgicalFieldSkyExposure);
            EditorUtility.SetDirty(profile);
            return profile;
        }

        static T GetOrAdd<T>(VolumeProfile profile) where T : VolumeComponent
        {
            if (profile.TryGet(out T existing)) return existing;
            T component = profile.Add<T>(true);
            component.name = typeof(T).Name;
            AssetDatabase.AddObjectToAsset(component, profile);
            return component;
        }
    }
}
