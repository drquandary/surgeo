using UnityEngine;
using UnityEngine.Rendering;
using UnityEngine.Rendering.HighDefinition;

namespace Surgeo.Runtime
{
    /// <summary>
    /// What a laparoscope's optics and camera head add to the scope picture, on top of the scope volume
    /// (EndoscopeSetup.ScopeProfile in the editor: exposure, tone curve, bloom, vignette, chromatic aberration):
    ///   * barrel distortion of the wide angle rod lens (LensDistortion, part of HDRP's uber pass, no pass of its own);
    ///   * focus: a laparoscope is focused at a few centimetres with a deep field, so only what comes within about a
    ///     centimetre of the lens and the far recesses blur (DepthOfField, manual ranges);
    ///   * a little motion blur from the camera's shutter (MotionBlur);
    ///   * a little more colour (ColorAdjustments saturation; camera heads are set up to show red tissue rich);
    ///   * the camera head: edge enhancement (an unsharp mask on luma, clamped so strong edges do not ring) and sensor
    ///     noise that grows with the square root of the signal (shot noise) on a floor (read noise), mostly in luma, in
    ///     one custom pass after post processing (EndoscopeCameraHeadPass, Resources/Surgeo/EndoscopeCameraHead.shader); HDRP's film
    ///     grain is turned off in the scope view while the pass runs.
    /// Everything runs after DLSS (the HDRP asset's DLSS injection point is before post processing), at the output
    /// resolution, so the upscaler and a neural pass hooked on its input (DLSS 5 through OptiScaler) get a clean frame,
    /// and the noise and edge enhancement are not smeared by their temporal accumulation.
    /// Only in the scope view: the profile changes go on a runtime copy of the scope volume's profile, and the custom
    /// pass volume sits on the scope volume's layer, which only the scope view's camera reads (EndoscopeHdrp).
    /// Command line: -surgeo-scope-look off; -surgeo-scope-look-set "Sharpen=0.6,ShotNoise=0.03,DepthOfField=false"
    /// (any public field below).
    /// </summary>
    [AddComponentMenu("Surgeo/Endoscopy/Endoscope Camera Look")]
    [DisallowMultipleComponent]
    public sealed class EndoscopeCameraLook : MonoBehaviour
    {
        [Tooltip("Barrel distortion of the lens (HDRP LensDistortion intensity, positive is barrel).")]
        public float Distortion = 0.22f;
        [Tooltip("Scale of the distorted picture (below 1 shows more of the edge).")]
        public float DistortionScale = 1f;
        public bool DepthOfField = true;
        [Tooltip("Distance from the lens (m) within which the picture is out of focus, sharp from here on.")]
        public float NearBlurEnd = 0.012f;
        [Tooltip("Distance (m) where the far blur starts, and where it is full.")]
        public float FarBlurStart = 0.18f, FarBlurEnd = 0.6f;
        [Tooltip("Motion blur intensity (0 off).")]
        public float MotionBlur = 0.25f;
        [Tooltip("Saturation (HDRP ColorAdjustments, -100 to 100).")]
        public float Saturation = 8f;
        public bool CameraHead = true;
        [Tooltip("Edge enhancement: unsharp mask amount on luma.")]
        public float Sharpen = 1.5f;
        [Tooltip("Largest change of a pixel's luma by the edge enhancement (1 = white).")]
        public float SharpenClamp = 0.05f;
        [Tooltip("Read noise (1 = white, in a gamma 2 encoding).")]
        public float NoiseFloor = 0.002f;
        [Tooltip("Shot noise at white (grows with the square root of the signal).")]
        public float ShotNoise = 0.007f;
        [Tooltip("Share of the noise that differs per colour channel.")]
        public float ChromaNoise = 0.15f;

        static readonly int SharpenId = Shader.PropertyToID("_Sharpen");
        static readonly int SharpenClampId = Shader.PropertyToID("_SharpenClamp");
        static readonly int NoiseFloorId = Shader.PropertyToID("_NoiseFloor");
        static readonly int ShotNoiseId = Shader.PropertyToID("_ShotNoise");
        static readonly int ChromaNoiseId = Shader.PropertyToID("_ChromaNoise");

        Material _material;
        bool _done;

        /// <summary>Applies the look to the scope volume (once). Off with -surgeo-scope-look off.</summary>
        public void Setup(Volume scopeVolume)
        {
            if (_done || scopeVolume == null || scopeVolume.sharedProfile == null) return;
            _done = true;
            if (SurgeoCommandLine.Value("-surgeo-scope-look") == "off") { Debug.Log("Surgeo: endoscope camera look off (-surgeo-scope-look off)."); return; }
            SurgeoCommandLine.SetFields(this, SurgeoCommandLine.RawValue("-surgeo-scope-look-set"), "Endoscope camera look");

            // A copy of the profile and its components, so the project's asset is not changed in play mode; it becomes
            // the volume's shared profile, so -surgeo-volume-set (applied after the scene loads) still reaches it.
            VolumeProfile source = scopeVolume.sharedProfile;
            VolumeProfile p = ScriptableObject.CreateInstance<VolumeProfile>();
            p.name = source.name + " (camera look)";
            foreach (VolumeComponent c in source.components)
            {
                if (c == null) continue;
                VolumeComponent copy = Instantiate(c);
                copy.name = c.name;
                p.components.Add(copy);
            }
            p.isDirty = true;
            scopeVolume.sharedProfile = p;

            var lens = GetOrAdd<LensDistortion>(p);
            lens.intensity.Override(Distortion);
            lens.scale.Override(DistortionScale);
            if (DepthOfField)
            {
                var dof = GetOrAdd<UnityEngine.Rendering.HighDefinition.DepthOfField>(p);
                dof.focusMode.Override(DepthOfFieldMode.Manual);
                dof.nearFocusStart.Override(0f);
                dof.nearFocusEnd.Override(NearBlurEnd);
                dof.farFocusStart.Override(FarBlurStart);
                dof.farFocusEnd.Override(FarBlurEnd);
            }
            if (MotionBlur > 0f) GetOrAdd<UnityEngine.Rendering.HighDefinition.MotionBlur>(p).intensity.Override(MotionBlur);
            GetOrAdd<ColorAdjustments>(p).saturation.Override(Saturation);

            if (CameraHead)
            {
                Shader shader = Resources.Load<Shader>("Surgeo/EndoscopeCameraHead");
                if (shader == null) Debug.LogWarning("Surgeo: endoscope camera head shader not found (Resources/Surgeo/EndoscopeCameraHead).");
                else
                {
                    _material = new Material(shader) { name = "EndoscopeCameraHead", hideFlags = HideFlags.DontSave };
                    _material.SetFloat(SharpenId, Sharpen);
                    _material.SetFloat(SharpenClampId, SharpenClamp);
                    _material.SetFloat(NoiseFloorId, NoiseFloor);
                    _material.SetFloat(ShotNoiseId, ShotNoise);
                    _material.SetFloat(ChromaNoiseId, ChromaNoise);
                    var go = new GameObject("Scope Camera Head Pass") { layer = scopeVolume.gameObject.layer };
                    go.transform.SetParent(scopeVolume.transform, false);
                    var volume = go.AddComponent<CustomPassVolume>();
                    volume.isGlobal = true;
                    volume.injectionPoint = CustomPassInjectionPoint.AfterPostProcess;
                    var pass = volume.AddPassOfType<EndoscopeCameraHeadPass>();
                    pass.name = "Camera head";
                    pass.Material = _material;
                    pass.targetColorBuffer = CustomPass.TargetBuffer.Camera;
                    pass.targetDepthBuffer = CustomPass.TargetBuffer.None;
                    pass.clearFlags = ClearFlag.None;
                    // The pass makes the sensor noise; HDRP's film grain would add a second grain.
                    if (p.TryGet(out FilmGrain grain)) grain.intensity.Override(0f);
                }
            }
            Debug.Log("Surgeo: endoscope camera look: distortion " + Distortion + ", depth of field " + (DepthOfField ? NearBlurEnd + " / " + FarBlurStart + " to " + FarBlurEnd + " m" : "off") +
                      ", motion blur " + MotionBlur + ", saturation " + Saturation + ", camera head " + (_material != null ? "sharpen " + Sharpen + " (clamp " + SharpenClamp + "), noise " + NoiseFloor + " + " + ShotNoise + " (chroma " + ChromaNoise + ")" : "off") + ".");
        }

        static T GetOrAdd<T>(VolumeProfile p) where T : VolumeComponent
        {
            if (p.TryGet(out T existing)) return existing;
            return p.Add<T>(false);
        }

        void OnDestroy()
        {
            if (_material != null) Destroy(_material);
        }
    }
}