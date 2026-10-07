using UnityEditor;
using UnityEngine;
using UnityEngine.Rendering;
using UnityEngine.Rendering.HighDefinition;

namespace Surgeo.Editor.Rendering
{
    /// <summary>
    /// Assets of the laparoscope picture (<see cref="Surgeo.Runtime.Endoscope"/>): the black mask ring's material and the
    /// volume profile of the inside of the body. The profile is read on top of the room's volumes (the scope volume
    /// sits on its own layer with a higher priority; EndoscopeHdrp adds that layer to the camera in the scope view), so
    /// it sets only what differs inside the body:
    ///   * a black sky, so the ambient light and the rays that leave the scene bring no light (the only light is the
    ///     scope's lamp; the room lights are off in the scope view);
    ///   * no reflection probes (they hold the room);
    ///   * the camera's automatic exposure round the lamp's level at a few centimetres (ScopeExposureEv100 within -3 and
    ///     +4 EV, ScopeLampCandela), so a close surface does not burn out and a far view is not black;
    ///   * the look of a laparoscope camera: a neutral tone curve with the mid tones lifted (as a camera head's gain and
    ///     gamma do: the picture of a real laparoscope has no black recesses inside the field), little ambient occlusion
    ///     (the light comes from the lens, so the creases it does not reach are hidden behind what lights them), some
    ///     bloom on the wet highlights, a slight vignette inside the round field, a little chromatic aberration and
    ///     sensor grain. Set against 27 frames of a real laparoscopic operation (7 October 2026): with the room's ACES
    ///     curve 39 % (cholecystectomy) and 16 % (appendectomy) of the field was darker than 24 of 255, against at most
    ///     6 % (median 0.2 %) in the real frames; with these settings 2 % and 2 %.
    /// </summary>
    public static class EndoscopeSetup
    {
        public const string ScopeVolumeLayer = "ScopeVolume";
        /// <summary>Fixed exposure (EV100) of the scope picture, set against ScopeLampCandela at about 5 cm.</summary>
        public const float ScopeExposureEv100 = 9.5f;
        /// <summary>
        /// Exposure compensation (EV) of the scope's automatic exposure, set against 27 frames of a real laparoscopic
        /// operation (mean luminance of the field 0.26 to 0.43, median 0.36, gamma encoded): +1 EV under the ACES curve
        /// (6 October 2026, lapshots_l3); +0.25 EV under the neutral curve with the lifted mid tones (7 October 2026:
        /// cholecystectomy views 0.26 to 0.39, appendectomy views 0.38 to 0.49, the bowel close up).
        /// </summary>
        public const float ScopeExposureCompensation = 0.25f;
        /// <summary>Mid tone lift of the scope picture (LiftGammaGain gamma, w).</summary>
        public const float ScopeMidtoneLift = 0.15f;
        /// <summary>Ambient occlusion in the scope picture (the room's is 1).</summary>
        public const float ScopeAmbientOcclusion = 0.3f;
        /// <summary>The scope lamp (candela on the axis).</summary>
        public const float ScopeLampCandela = 2.5f;

        public static Material MaskMaterial(string folder)
        {
            string path = folder + "/EndoscopeMask.mat";
            var m = AssetDatabase.LoadAssetAtPath<Material>(path);
            Shader unlit = Shader.Find("HDRP/Unlit");
            if (m == null)
            {
                m = new Material(unlit != null ? unlit : Shader.Find("Unlit/Color")) { name = "EndoscopeMask" };
                SurgeoEditorUtil.EnsureFolder(folder);
                AssetDatabase.CreateAsset(m, path);
            }
            if (unlit != null && m.shader != unlit) m.shader = unlit;
            if (m.HasProperty("_UnlitColor")) m.SetColor("_UnlitColor", Color.black);
            if (m.HasProperty("_Color")) m.SetColor("_Color", Color.black);
            if (m.HasProperty("_DoubleSidedEnable")) m.SetFloat("_DoubleSidedEnable", 1f);
            // Drawn over everything (transparent, depth test off, sorted last): tissue that comes nearer the lens than
            // the ring (a wall the lens brushes) must not show outside the round field.
            if (m.HasProperty("_SurfaceType")) m.SetFloat("_SurfaceType", 1f);
            if (m.HasProperty("_BlendMode")) m.SetFloat("_BlendMode", 0f);
            if (m.HasProperty("_ZTestTransparent")) m.SetFloat("_ZTestTransparent", (float)UnityEngine.Rendering.CompareFunction.Always);
            if (m.HasProperty("_TransparentZWrite")) m.SetFloat("_TransparentZWrite", 0f);
            if (m.HasProperty("_TransparentSortPriority")) m.SetFloat("_TransparentSortPriority", 100f);
            if (m.HasProperty("_EnableFogOnTransparent")) m.SetFloat("_EnableFogOnTransparent", 0f);
            if (unlit != null) HDMaterial.ValidateMaterial(m);
            EditorUtility.SetDirty(m);
            return m;
        }

        public static VolumeProfile ScopeProfile(string path)
        {
            var profile = AssetDatabase.LoadAssetAtPath<VolumeProfile>(path);
            if (profile == null)
            {
                profile = ScriptableObject.CreateInstance<VolumeProfile>();
                AssetDatabase.CreateAsset(profile, path);
            }
            var env = GetOrAdd<VisualEnvironment>(profile);
            env.skyType.Override((int)SkyType.Gradient);
            env.skyAmbientMode.Override(SkyAmbientMode.Dynamic);
            var sky = GetOrAdd<GradientSky>(profile);
            sky.top.Override(Color.black);
            sky.middle.Override(Color.black);
            sky.bottom.Override(Color.black);
            sky.exposure.Override(0f);
            var indirect = GetOrAdd<IndirectLightingController>(profile);
            indirect.reflectionProbeIntensityMultiplier.Override(0f);
            // The camera head's automatic exposure: the brightness of the middle of the picture (centre weighted, the
            // darkest 45 % and the brightest 5 % of the pixels left out: the black ring and the recesses, the highlights).
            var exposure = GetOrAdd<Exposure>(profile);
            exposure.mode.Override(ExposureMode.AutomaticHistogram);
            exposure.fixedExposure.Override(ScopeExposureEv100);
            exposure.meteringMode.Override(MeteringMode.CenterWeighted);
            exposure.limitMin.Override(ScopeExposureEv100 - 3f);
            exposure.limitMax.Override(ScopeExposureEv100 + 4f);
            exposure.compensation.Override(ScopeExposureCompensation);
            exposure.adaptationMode.Override(AdaptationMode.Progressive);
            exposure.adaptationSpeedDarkToLight.Override(3f);
            exposure.adaptationSpeedLightToDark.Override(4f);
            exposure.histogramPercentages.Override(new Vector2(45f, 95f));
            var tone = GetOrAdd<UnityEngine.Rendering.HighDefinition.Tonemapping>(profile);
            tone.mode.Override(UnityEngine.Rendering.HighDefinition.TonemappingMode.Neutral);
            var lgg = GetOrAdd<UnityEngine.Rendering.HighDefinition.LiftGammaGain>(profile);
            lgg.gamma.Override(new Vector4(1f, 1f, 1f, ScopeMidtoneLift));
            var ao = GetOrAdd<ScreenSpaceAmbientOcclusion>(profile);
            ao.intensity.Override(ScopeAmbientOcclusion);
            var bloom = GetOrAdd<UnityEngine.Rendering.HighDefinition.Bloom>(profile);
            bloom.threshold.Override(0.95f);
            bloom.intensity.Override(0.3f);
            bloom.scatter.Override(0.55f);
            var vignette = GetOrAdd<UnityEngine.Rendering.HighDefinition.Vignette>(profile);
            vignette.intensity.Override(0.12f);
            vignette.smoothness.Override(0.5f);
            vignette.rounded.Override(true);
            var ca = GetOrAdd<UnityEngine.Rendering.HighDefinition.ChromaticAberration>(profile);
            ca.intensity.Override(0.12f);
            var grain = GetOrAdd<UnityEngine.Rendering.HighDefinition.FilmGrain>(profile);
            grain.type.Override(UnityEngine.Rendering.HighDefinition.FilmGrainLookup.Thin1);
            grain.intensity.Override(0.12f);
            var contact = GetOrAdd<ContactShadows>(profile);
            contact.enable.Override(true);
            contact.length.Override(0.01f);
            var shadows = GetOrAdd<HDShadowSettings>(profile);
            shadows.maxShadowDistance.Override(1f);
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
