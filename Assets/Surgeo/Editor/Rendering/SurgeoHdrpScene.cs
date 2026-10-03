using Surgeo.Runtime;
using UnityEditor;
using UnityEditor.SceneManagement;
using UnityEngine;
using UnityEngine.Rendering;
using UnityEngine.Rendering.HighDefinition;
using UnityEngine.SceneManagement;

namespace Surgeo.Editor.Rendering
{
    /// <summary>
    /// Makes a Surgeo scene render on the PC ray tracing path (SurgeoHdrpSetup): HDRP light, camera and probe data, the
    /// HDRP volume (ray traced reflections, global illumination, ambient occlusion), ray traced soft shadows for the
    /// lamps and the ceiling light, and SurgeoHdrpCamera (DLSS, dynamic ray tracing geometry for soft bodies) on every
    /// camera. Idempotent; the URP parts of the scene stay (they are ignored by HDRP), so the scene still opens on URP.
    /// Menu Surgeo > Rendering > Convert Open Scene to HDRP; the scene builders and the desktop build call Apply.
    /// </summary>
    public static class SurgeoHdrpScene
    {
        public const string VolumeName = "Surgeo HDRP Volume";
        /// <summary>Soft shadow source sizes: lamp head radius (m) and the ceiling panels' angular diameter (degrees).</summary>
        public const float LampRadius = 0.12f, CeilingAngle = 8f;

        [MenuItem("Surgeo/Rendering/Convert Open Scene to HDRP", priority = 64)]
        public static void ConvertMenu()
        {
            SurgeoHdrpSetup.EnsureReady();
            Scene scene = SceneManager.GetActiveScene();
            string report = Apply(scene);
            EditorSceneManager.MarkSceneDirty(scene);
            Debug.Log("Surgeo: " + scene.name + " converted for HDRP: " + report + ". Save the scene to keep it.");
        }

        /// <summary>Applies the HDRP setup to a loaded scene. Returns a short report.</summary>
        public static string Apply(Scene scene)
        {
            int lights = 0, rtShadows = 0, cameras = 0, probes = 0;
            foreach (GameObject root in scene.GetRootGameObjects())
            {
                foreach (Light l in root.GetComponentsInChildren<Light>(true))
                {
                    ConvertLight(l, ref rtShadows);
                    lights++;
                }
                foreach (Camera c in root.GetComponentsInChildren<Camera>(true))
                {
                    if (c.targetTexture != null) continue; // capture cameras keep their own setup
                    var data = c.GetComponent<HDAdditionalCameraData>();
                    if (data == null) data = c.gameObject.AddComponent<HDAdditionalCameraData>();
                    data.clearColorMode = HDAdditionalCameraData.ClearColorMode.Sky;
                    data.antialiasing = HDAdditionalCameraData.AntialiasingMode.TemporalAntialiasing;
                    data.allowDynamicResolution = true;
                    data.allowDeepLearningSuperSampling = true;
                    c.allowDynamicResolution = true;
                    c.allowHDR = true;
                    c.allowMSAA = false;
                    if (c.GetComponent<SurgeoHdrpCamera>() == null) c.gameObject.AddComponent<SurgeoHdrpCamera>();
                    EditorUtility.SetDirty(c.gameObject);
                    cameras++;
                }
                foreach (ReflectionProbe p in root.GetComponentsInChildren<ReflectionProbe>(true))
                {
                    // Ray traced reflections replace the URP box probe; a legacy probe without HDRP data would only warn.
                    if (p.GetComponent<HDAdditionalReflectionData>() != null) continue;
                    p.enabled = false;
                    EditorUtility.SetDirty(p);
                    probes++;
                }
            }
            EnsureVolume(scene);
            return lights + " lights (" + rtShadows + " with ray traced shadows), " + cameras + " cameras, " + probes + " URP probes off";
        }

        static void ConvertLight(Light l, ref int rtShadows)
        {
            // The URP intensity: kept by SurgeoHdrpLight (the scene builders add it; HDRP's light data puts its own
            // defaults on the light: 600 lumen for point and spot lights, 100,000 lux for a directional light).
            var keep = l.GetComponent<SurgeoHdrpLight>();
            float intensity = keep != null ? keep.Intensity : l.intensity;
            var hd = l.GetComponent<HDAdditionalLightData>();
            if (hd == null) hd = l.gameObject.AddComponent<HDAdditionalLightData>();
            // URP intensities, same numbers: candela for point and spot lights, lux for directional (SurgeoHdrpSetup).
            keep = SurgeoHdrpLight.Keep(l, intensity);
            EditorUtility.SetDirty(keep);
            bool shadows = l.shadows != LightShadows.None;
            if (shadows && (l.type == LightType.Spot || l.type == LightType.Directional || l.type == LightType.Point))
            {
                hd.useRayTracedShadows = true;
                hd.useScreenSpaceShadows = true;
                hd.numRayTracingSamples = 2; // with 4 samples, turning the ray traced shadows off saved about 8 ms of GPU time per frame (RTX 4090, 1600 x 900, Docs/RayTracingHDRP.md)
                hd.filterTracedShadow = true;
                if (l.type == LightType.Directional) hd.angularDiameter = CeilingAngle;
                else hd.shapeRadius = keep.ShapeRadius > 0f ? keep.ShapeRadius : LampRadius;
                rtShadows++;
            }
            if (l.type == LightType.Spot && keep.InnerSpotPercent >= 0f) hd.SetSpotAngle(l.spotAngle, keep.InnerSpotPercent);
            EditorUtility.SetDirty(hd);
            EditorUtility.SetDirty(l);
        }

        static void EnsureVolume(Scene scene)
        {
            VolumeProfile profile = SurgeoHdrpSetup.EnsureVolumeProfile();
            Volume volume = null;
            foreach (GameObject root in scene.GetRootGameObjects())
                if (root.name == VolumeName) volume = root.GetComponent<Volume>();
            if (volume == null)
            {
                var go = new GameObject(VolumeName);
                SceneManager.MoveGameObjectToScene(go, scene);
                volume = go.AddComponent<Volume>();
            }
            volume.isGlobal = true;
            volume.priority = 10f;
            volume.sharedProfile = profile;
            EditorUtility.SetDirty(volume);
        }
    }
}
