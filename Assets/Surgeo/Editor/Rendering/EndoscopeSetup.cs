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
    ///   * the look of a laparoscope camera: some bloom on the wet highlights, a slight vignette inside the round field,
    ///     a little chromatic aberration and sensor grain.
    /// </summary>
    public static class EndoscopeSetup
    {
        public const string ScopeVolumeLayer = "ScopeVolume";
        /// <summary>Fixed exposure (EV100) of the scope picture, set against ScopeLampCandela at about 5 cm.</summary>
        public const float ScopeExposureEv100 = 9.5f;
        /// <summary>Exposure compensation (EV) of the scope's automatic exposure.</summary>
        public const float ScopeExposureCompensation = 0f;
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
            var bloom = GetOrAdd<UnityEngine.Rendering.HighDefinition.Bloom>(profile);
            bloom.threshold.Override(0.95f);
            bloom.intensity.Override(0.3f);
            bloom.scatter.Override(0.55f);
            var vignette = GetOrAdd<UnityEngine.Rendering.HighDefinition.Vignette>(profile);
            vignette.intensity.Override(0.3f);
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
