using System;
using System.Reflection;
using Surgeo.Runtime;
using UnityEditor;
using UnityEngine;
using UnityEngine.Rendering;
using UnityEngine.Rendering.Universal;

namespace Surgeo.Editor.Rendering
{
    /// <summary>
    /// Menu Surgeo/Rendering/Setup Realistic Rendering. Creates (or updates) two Universal Render Pipeline assets and
    /// makes the project use them:
    ///   Desktop: Forward+, HDR, 4 shadow cascades at 4096, soft shadows (high), spot light shadows, reflection probe
    ///   blending and box projection, SSAO, no MSAA (DLSS 5 and other post frame upscalers read a clean frame and the
    ///   depth buffer; a multisampled depth buffer cannot be read by ReShade based injectors).
    ///   Quest: Forward, no HDR, 4x MSAA, one cascade at 1024, hard shadows, no SSAO.
    /// The quality levels pick the asset per platform, the standard Unity way: the lower half of the levels use the Quest
    /// asset and are excluded from Standalone builds, the upper half use the desktop asset and are excluded from Android
    /// builds, and the Android and Standalone default levels are moved into their half when needed. URP strips shader
    /// variants per build target from exactly these assets, so each build keeps the variants its own asset needs.
    /// Also the post processing volume profile (ACES tone mapping, a little bloom) and a settings asset that records
    /// which assets are Surgeo's. Before this existed the project had no pipeline asset, so every URP material rendered
    /// with the built in pipeline's error shader. Every step is idempotent.
    /// </summary>
    public static class SurgeoRenderingSetup
    {
        public const string Root = "Assets/Surgeo/Generated/Rendering";
        public const string PipelineFolder = Root + "/Pipeline";
        public const string DesktopAssetPath = PipelineFolder + "/Surgeo_Desktop.asset";
        public const string QuestAssetPath = PipelineFolder + "/Surgeo_Quest.asset";
        public const string VolumeProfilePath = PipelineFolder + "/Surgeo_PostProcessing.asset";
        public const string SettingsPath = PipelineFolder + "/SurgeoRenderSettings.asset";
        public const string QualitySettingsPath = "ProjectSettings/QualitySettings.asset";

        [MenuItem("Surgeo/Rendering/Setup Realistic Rendering", priority = 60)]
        public static void SetupMenu()
        {
            SurgeoRenderSettings settings = Setup();
            TissueMaterialLibrary.EnsureAll();
            Debug.Log("Surgeo: realistic rendering set up. Desktop pipeline " + AssetDatabase.GetAssetPath(settings.DesktopPipeline) + ", Quest pipeline " + AssetDatabase.GetAssetPath(settings.QuestPipeline) + ". Quality levels: " + string.Join(", ", QualitySettings.names) + ".");
        }

        /// <summary>Creates or updates the pipeline assets, the volume profile and the settings asset, and activates the desktop pipeline in the editor.</summary>
        public static SurgeoRenderSettings Setup()
        {
            SurgeoEditorUtil.EnsureFolder(PipelineFolder);
            UniversalRenderPipelineAsset desktop = EnsurePipeline(DesktopAssetPath, true);
            UniversalRenderPipelineAsset quest = EnsurePipeline(QuestAssetPath, false);
            VolumeProfile profile = EnsureVolumeProfile();

            var settings = AssetDatabase.LoadAssetAtPath<SurgeoRenderSettings>(SettingsPath);
            if (settings == null)
            {
                settings = ScriptableObject.CreateInstance<SurgeoRenderSettings>();
                AssetDatabase.CreateAsset(settings, SettingsPath);
            }
            settings.DesktopPipeline = desktop;
            settings.QuestPipeline = quest;
            settings.PostProcessing = profile;
            EditorUtility.SetDirty(settings);

            // The default asset (editor, and any platform whose level has none) is the desktop one; the quality levels
            // give Android the Quest asset.
            if (GraphicsSettings.defaultRenderPipeline != desktop) GraphicsSettings.defaultRenderPipeline = desktop;
            AssignQualityLevels(desktop, quest);
            if (PlayerSettings.colorSpace != ColorSpace.Linear) PlayerSettings.colorSpace = ColorSpace.Linear;
            AssetDatabase.SaveAssets();
            return settings;
        }

        /// <summary>Runs Setup when the project has no render pipeline asset yet (the scene builders call this).</summary>
        public static void EnsureReady()
        {
            if (GraphicsSettings.defaultRenderPipeline == null || AssetDatabase.LoadAssetAtPath<SurgeoRenderSettings>(SettingsPath) == null) Setup();
        }

        /// <summary>
        /// Lower half of the quality levels: Quest asset, not in Standalone builds. Upper half: desktop asset, not in
        /// Android builds. With a single level both platforms use it with the desktop asset (a warning says so).
        /// </summary>
        public static void AssignQualityLevels(RenderPipelineAsset desktop, RenderPipelineAsset quest)
        {
            UnityEngine.Object[] objects = AssetDatabase.LoadAllAssetsAtPath(QualitySettingsPath);
            if (objects == null || objects.Length == 0 || objects[0] == null)
            {
                Debug.LogWarning("Surgeo: could not open " + QualitySettingsPath + "; quality levels left as they are.");
                return;
            }
            var so = new SerializedObject(objects[0]);
            SerializedProperty levels = so.FindProperty("m_QualitySettings");
            if (levels == null || levels.arraySize == 0) { Debug.LogWarning("Surgeo: no quality levels found."); return; }
            int count = levels.arraySize;
            int questCount = count >= 2 ? count / 2 : 0;
            if (questCount == 0) Debug.LogWarning("Surgeo: only one quality level; Android builds will use the desktop pipeline asset. Add a second level for the Quest settings.");
            for (int i = 0; i < count; i++)
            {
                SerializedProperty level = levels.GetArrayElementAtIndex(i);
                bool isQuest = i < questCount;
                SerializedProperty pipeline = level.FindPropertyRelative("customRenderPipeline");
                if (pipeline != null) pipeline.objectReferenceValue = isQuest ? quest : desktop;
                SerializedProperty excluded = level.FindPropertyRelative("excludedTargetPlatforms");
                if (excluded != null && questCount > 0)
                {
                    // Keep other exclusions the user made; make sure the one this level needs is present and the other is not.
                    string add = isQuest ? "Standalone" : "Android", remove = isQuest ? "Android" : "Standalone";
                    var names = new System.Collections.Generic.List<string>();
                    for (int k = 0; k < excluded.arraySize; k++)
                    {
                        string n = excluded.GetArrayElementAtIndex(k).stringValue;
                        if (n != remove && !names.Contains(n)) names.Add(n);
                    }
                    if (!names.Contains(add)) names.Add(add);
                    excluded.arraySize = names.Count;
                    for (int k = 0; k < names.Count; k++) excluded.GetArrayElementAtIndex(k).stringValue = names[k];
                }
            }
            if (questCount > 0)
            {
                SetPlatformDefault(so, "Android", 0, questCount - 1, questCount - 1);
                SetPlatformDefault(so, "Standalone", questCount, count - 1, count - 1);
                SerializedProperty current = so.FindProperty("m_CurrentQuality");
                if (current != null && current.intValue < questCount) current.intValue = count - 1;
            }
            so.ApplyModifiedPropertiesWithoutUndo();
            if (QualitySettings.GetQualityLevel() < questCount) QualitySettings.SetQualityLevel(count - 1, true);
        }

        /// <summary>Moves the per platform default quality level into [min, max] (fallback when outside or missing).</summary>
        static void SetPlatformDefault(SerializedObject so, string platform, int min, int max, int fallback)
        {
            SerializedProperty map = so.FindProperty("m_PerPlatformDefaultQuality");
            if (map == null || !map.isArray) { Debug.LogWarning("Surgeo: per platform default quality not found; set the " + platform + " default by hand."); return; }
            for (int k = 0; k < map.arraySize; k++)
            {
                SerializedProperty entry = map.GetArrayElementAtIndex(k);
                SerializedProperty key = entry.FindPropertyRelative("first");
                SerializedProperty value = entry.FindPropertyRelative("second");
                if (key == null || value == null || key.stringValue != platform) continue;
                if (value.intValue < min || value.intValue > max) value.intValue = fallback;
                return;
            }
            map.arraySize++;
            SerializedProperty added = map.GetArrayElementAtIndex(map.arraySize - 1);
            SerializedProperty addedKey = added.FindPropertyRelative("first");
            SerializedProperty addedValue = added.FindPropertyRelative("second");
            if (addedKey != null && addedValue != null) { addedKey.stringValue = platform; addedValue.intValue = fallback; }
        }

        /// <summary>Loads or creates a URP asset with its renderer and applies the desktop or Quest settings.</summary>
        public static UniversalRenderPipelineAsset EnsurePipeline(string path, bool desktop)
        {
            var asset = AssetDatabase.LoadAssetAtPath<UniversalRenderPipelineAsset>(path);
            if (asset == null)
            {
                string rendererPath = path.Replace(".asset", "_Renderer.asset");
                ScriptableRendererData renderer = CreateRendererData(rendererPath);
                asset = UniversalRenderPipelineAsset.Create(renderer);
                AssetDatabase.CreateAsset(asset, path);
            }
            ScriptableRendererData data = GetRendererData(asset);
            var so = new SerializedObject(asset);
            Set(so, "m_SupportsHDR", desktop);
            Set(so, "m_MSAA", desktop ? 1 : 4);
            Set(so, "m_RenderScale", 1f);
            Set(so, "m_RequireDepthTexture", desktop);
            Set(so, "m_RequireOpaqueTexture", false);
            Set(so, "m_MainLightRenderingMode", 1);          // per pixel
            Set(so, "m_MainLightShadowsSupported", true);
            Set(so, "m_MainLightShadowmapResolution", desktop ? 4096 : 1024);
            Set(so, "m_AdditionalLightsRenderingMode", 1);   // per pixel
            Set(so, "m_AdditionalLightsPerObjectLimit", desktop ? 8 : 2);
            Set(so, "m_AdditionalLightShadowsSupported", desktop);
            Set(so, "m_AdditionalLightsShadowmapResolution", desktop ? 4096 : 512);
            Set(so, "m_ReflectionProbeBlending", desktop);
            Set(so, "m_ReflectionProbeBoxProjection", true);
            Set(so, "m_ShadowDistance", desktop ? 6f : 3f);
            Set(so, "m_ShadowCascadeCount", desktop ? 4 : 1);
            Set(so, "m_ShadowDepthBias", 0.6f);
            Set(so, "m_ShadowNormalBias", 0.6f);
            Set(so, "m_SoftShadowsSupported", desktop);
            Set(so, "m_SoftShadowQuality", desktop ? 3 : 1);  // high : low
            Set(so, "m_ColorGradingMode", desktop ? 1 : 0);   // HDR grading on desktop
            Set(so, "m_SupportsLightCookies", desktop);
            so.ApplyModifiedPropertiesWithoutUndo();

            if (data != null)
            {
                var rso = new SerializedObject(data);
                Set(rso, "m_RenderingMode", desktop ? 2 : 0);      // Forward+ : Forward
                Set(rso, "m_DepthPrimingMode", 0);
                rso.ApplyModifiedPropertiesWithoutUndo();
                if (desktop) EnsureSsao(data);
                EditorUtility.SetDirty(data);
            }
            EditorUtility.SetDirty(asset);
            return asset;
        }

        static ScriptableRendererData CreateRendererData(string path)
        {
            // URP's own factory (internal) fills the post processing and shader resources of the renderer.
            MethodInfo create = typeof(UniversalRenderPipelineAsset).GetMethod("CreateRendererAsset", BindingFlags.Static | BindingFlags.NonPublic | BindingFlags.Public);
            if (create != null)
            {
                ParameterInfo[] ps = create.GetParameters();
                object[] args = new object[ps.Length];
                args[0] = path;
                args[1] = Enum.ToObject(ps[1].ParameterType, 0); // RendererType.UniversalRenderer
                if (ps.Length > 2) args[2] = false;               // path is the full asset path
                if (ps.Length > 3) args[3] = "Renderer";
                if (create.Invoke(null, args) is ScriptableRendererData made) return made;
            }
            var data = ScriptableObject.CreateInstance<UniversalRendererData>();
            AssetDatabase.CreateAsset(data, path);
            return data;
        }

        static ScriptableRendererData GetRendererData(UniversalRenderPipelineAsset asset)
        {
            var so = new SerializedObject(asset);
            SerializedProperty list = so.FindProperty("m_RendererDataList");
            if (list != null && list.arraySize > 0) return list.GetArrayElementAtIndex(0).objectReferenceValue as ScriptableRendererData;
            return null;
        }

        /// <summary>Adds the SSAO renderer feature once (sub asset of the renderer).</summary>
        static void EnsureSsao(ScriptableRendererData data)
        {
            foreach (ScriptableRendererFeature f in data.rendererFeatures)
                if (f is ScreenSpaceAmbientOcclusion existing) { TuneSsao(existing); return; }
            var ssao = ScriptableObject.CreateInstance<ScreenSpaceAmbientOcclusion>();
            ssao.name = "Screen Space Ambient Occlusion";
            AssetDatabase.AddObjectToAsset(ssao, data);
            var so = new SerializedObject(data);
            SerializedProperty features = so.FindProperty("m_RendererFeatures");
            SerializedProperty map = so.FindProperty("m_RendererFeatureMap");
            features.arraySize++;
            features.GetArrayElementAtIndex(features.arraySize - 1).objectReferenceValue = ssao;
            if (map != null && AssetDatabase.TryGetGUIDAndLocalFileIdentifier(ssao, out string _, out long localId))
            {
                map.arraySize++;
                map.GetArrayElementAtIndex(map.arraySize - 1).longValue = localId;
            }
            so.ApplyModifiedPropertiesWithoutUndo();
            TuneSsao(ssao);
        }

        /// <summary>Contact shadow scale for tissue folds and instruments (a few centimetres), moderate strength.</summary>
        static void TuneSsao(ScreenSpaceAmbientOcclusion ssao)
        {
            var so = new SerializedObject(ssao);
            Set(so, "m_Settings.Intensity", 1.5f);
            Set(so, "m_Settings.Radius", 0.05f);
            Set(so, "m_Settings.DirectLightingStrength", 0.3f);
            so.ApplyModifiedPropertiesWithoutUndo();
            EditorUtility.SetDirty(ssao);
        }

        /// <summary>ACES tone mapping, a little bloom, neutral colour grading.</summary>
        public static VolumeProfile EnsureVolumeProfile()
        {
            var profile = AssetDatabase.LoadAssetAtPath<VolumeProfile>(VolumeProfilePath);
            if (profile == null)
            {
                profile = ScriptableObject.CreateInstance<VolumeProfile>();
                AssetDatabase.CreateAsset(profile, VolumeProfilePath);
            }
            var tone = GetOrAdd<Tonemapping>(profile);
            tone.mode.Override(TonemappingMode.ACES);
            var bloom = GetOrAdd<Bloom>(profile);
            bloom.threshold.Override(1.1f);
            bloom.intensity.Override(0.3f);
            bloom.scatter.Override(0.6f);
            var color = GetOrAdd<ColorAdjustments>(profile);
            color.postExposure.Override(0f);
            color.contrast.Override(8f);
            color.saturation.Override(4f);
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

        static void Set(SerializedObject so, string name, bool value) { var p = so.FindProperty(name); if (p != null) p.boolValue = value; else Missing(so, name); }
        static void Set(SerializedObject so, string name, float value) { var p = so.FindProperty(name); if (p != null) p.floatValue = value; else Missing(so, name); }
        static void Set(SerializedObject so, string name, int value)
        {
            var p = so.FindProperty(name);
            if (p == null) { Missing(so, name); return; }
            if (p.propertyType == SerializedPropertyType.Enum) p.intValue = value;
            else p.intValue = value;
        }

        static void Missing(SerializedObject so, string name) => Debug.LogWarning("Surgeo: " + so.targetObject.GetType().Name + " has no field " + name + " (URP version change?); left as is.");
    }
}
