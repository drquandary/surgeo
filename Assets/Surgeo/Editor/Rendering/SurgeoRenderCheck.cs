using System;
using System.Collections.Generic;
using System.IO;
using UnityEditor;
using UnityEditor.SceneManagement;
using UnityEngine;
using UnityEngine.Rendering;
using Surgeo.Runtime;

namespace Surgeo.Editor.Rendering
{
    /// <summary>
    /// Renders the preset views of a scene (the DesktopViewController views of its main camera) to PNG files, with the
    /// same pipeline, post processing and materials the desktop build uses, plus one image of the Quest shader tier.
    /// For checking the look without Play mode and without a person at the editor. In edit mode the soft bodies show
    /// their rest shape. Batch mode (graphics device needed, so no -nographics):
    ///   Unity.exe -batchmode -quit -projectPath PROJECT
    ///     -executeMethod Surgeo.Editor.Rendering.SurgeoRenderCheck.RenderFromCommandLine
    ///     [-surgeo-scene Assets/Surgeo/Scenes/SurgeryDemo.unity] [-surgeo-build-scene demo|validation|anatomy|fullbody|cuttinglab|organlab|solidlab|organcutlab] [-surgeo-rebuild-room]
    ///     [-surgeo-out C:\shots] [-surgeo-width 1600 -surgeo-height 900]
    /// </summary>
    public static class SurgeoRenderCheck
    {
        [MenuItem("Surgeo/Rendering/Render Check Screenshots", priority = 63)]
        public static void RenderMenu()
        {
            var scene = EditorSceneManager.GetActiveScene();
            if (string.IsNullOrEmpty(scene.path)) { EditorUtility.DisplayDialog("Surgeo", "Save the scene first.", "OK"); return; }
            if (!EditorSceneManager.SaveCurrentModifiedScenesIfUserWantsTo()) return;
            string outDir = Path.Combine(SurgeoEditorUtil.RepoRoot(), "RenderCheck");
            List<string> files = Render(scene.path, outDir, 1600, 900);
            Debug.Log("Surgeo: " + files.Count + " render check images in " + outDir);
            if (files.Count > 0) EditorUtility.RevealInFinder(files[0]);
        }

        public static void RenderFromCommandLine()
        {
            int code = 1;
            try
            {
                string scene = SurgeoCommandLine.RawValue("-surgeo-scene");
                if (string.IsNullOrEmpty(scene)) scene = SurgeryDemoSceneBuilder.ScenePath;
                // -surgeo-build-scene demo|validation|anatomy|fullbody|cuttinglab|organlab|solidlab|organcutlab: (re)build that scene first.
                string build = SurgeoCommandLine.Value("-surgeo-build-scene");
                try
                {
                    if (build == "demo")
                    {
                        SurgeryDemoSceneBuilder.Build(SurgeryDemoSceneBuilder.ScenePath, SurgeryDemoSceneBuilder.AssetFolder, Surgeo.Core.Deformable.QualityPreset.QuestBalanced);
                        scene = SurgeryDemoSceneBuilder.ScenePath;
                    }
                    else if (build == "validation")
                    {
                        ValidationSceneBuilder.Build(ValidationSceneBuilder.ScenePath, ValidationSceneBuilder.AssetFolder, Surgeo.Core.Deformable.QualityPreset.QuestBalanced, Surgeo.Core.Deformable.ResolutionPreset.Medium);
                        scene = ValidationSceneBuilder.ScenePath;
                    }
                    else if (build == "anatomy")
                    {
                        BodyParts3D.AnatomyOverviewSceneBuilder.Build(BodyParts3D.AnatomyOverviewSceneBuilder.ScenePath);
                        scene = BodyParts3D.AnatomyOverviewSceneBuilder.ScenePath;
                    }
                    else if (build == "cuttinglab")
                    {
                        if (Tissue.CuttingLabSceneBuilder.Build(Tissue.CuttingLabSceneBuilder.ScenePath) == null) throw new Exception("the cutting lab scene could not be built");
                        scene = Tissue.CuttingLabSceneBuilder.ScenePath;
                    }
                    else if (build == "organcutlab")
                    {
                        if (Tissue.OrganCuttingLabSceneBuilder.Build(Tissue.OrganCuttingLabSceneBuilder.ScenePath) == null) throw new Exception("the organ cutting lab scene could not be built");
                        scene = Tissue.OrganCuttingLabSceneBuilder.ScenePath;
                    }
                    else if (build == "solidlab")
                    {
                        if (Tissue.SolidOrganLabSceneBuilder.Build(Tissue.SolidOrganLabSceneBuilder.ScenePath) == null) throw new Exception("the solid organ lab scene could not be built");
                        scene = Tissue.SolidOrganLabSceneBuilder.ScenePath;
                    }
                    else if (build == "organlab")
                    {
                        if (Tissue.HollowOrganLabSceneBuilder.Build(Tissue.HollowOrganLabSceneBuilder.ScenePath) == null) throw new Exception("the hollow organ lab scene could not be built");
                        scene = Tissue.HollowOrganLabSceneBuilder.ScenePath;
                    }
                    else if (build == "fullbody")
                    {
                        if (BodyParts3D.FullBodySurgerySceneBuilder.Build(BodyParts3D.FullBodySurgerySceneBuilder.ScenePath) == null) throw new Exception("the full body scene could not be built");
                        scene = BodyParts3D.FullBodySurgerySceneBuilder.ScenePath;
                    }
                }
                finally { EditorUtility.ClearProgressBar(); }
                // -surgeo-rebuild-room: rebuild only the operating room of the scene (fast look iterations).
                if (SurgeoCommandLine.Has("-surgeo-rebuild-room"))
                {
                    EditorSceneManager.OpenScene(scene, OpenSceneMode.Single);
                    TissueMaterialLibrary.EnsureAll();
                    OperatingRoomBuilder.RebuildInOpenScene();
                    EditorSceneManager.SaveScene(EditorSceneManager.GetActiveScene());
                }
                string outDir = SurgeoCommandLine.RawValue("-surgeo-out");
                if (string.IsNullOrEmpty(outDir)) outDir = Path.Combine(SurgeoEditorUtil.RepoRoot(), "RenderCheck");
                int width = ParseInt(SurgeoCommandLine.Value("-surgeo-width"), 1600);
                int height = ParseInt(SurgeoCommandLine.Value("-surgeo-height"), 900);
                List<string> files = Render(scene, outDir, width, height);
                code = files.Count > 0 ? 0 : 1;
            }
            catch (Exception e) { Debug.LogException(e); }
            EditorApplication.Exit(code);
        }

        /// <summary>Opens the scene, renders every preset view (and the first view in the Quest shader tier) and returns the files written.</summary>
        public static List<string> Render(string scenePath, string outDir, int width, int height)
        {
            var files = new List<string>();
            EditorSceneManager.OpenScene(scenePath, OpenSceneMode.Single);
            Camera camera = Camera.main;
            if (camera == null)
            {
                foreach (Camera c in UnityEngine.Object.FindObjectsByType<Camera>(FindObjectsSortMode.None)) { camera = c; break; }
            }
            if (camera == null) { Debug.LogError("Surgeo: no camera in " + scenePath); return files; }
            var controller = camera.GetComponent<DesktopViewController>();
            DesktopViewController.View[] views = controller != null && controller.Views != null && controller.Views.Length > 0
                ? controller.Views
                : OperatingRoomBuilder.DefaultViews(new Vector3(0f, 0.86f, 0.45f));
            Directory.CreateDirectory(outDir);
            string stem = Path.GetFileNameWithoutExtension(scenePath);
            Debug.Log("Surgeo render check: pipeline " + (GraphicsSettings.currentRenderPipeline != null ? GraphicsSettings.currentRenderPipeline.name : "built-in") +
                      ", quality level " + QualitySettings.names[QualitySettings.GetQualityLevel()] + ", graphics " + SystemInfo.graphicsDeviceType + ", " + width + "x" + height);

            Vector3 oldPosition = camera.transform.position;
            Quaternion oldRotation = camera.transform.rotation;
            RenderTexture oldTarget = camera.targetTexture;
            var rt = new RenderTexture(width, height, 24, RenderTextureFormat.ARGB32, RenderTextureReadWrite.sRGB) { antiAliasing = 1, name = "SurgeoRenderCheck" };
            rt.Create();
            var readback = new Texture2D(width, height, TextureFormat.RGBA32, false, false);
            try
            {
                Shader.DisableKeyword(SurgeoRenderingProfile.LowQualityKeyword);
                for (int i = 0; i < views.Length; i++)
                    files.Add(RenderView(camera, views[i], rt, readback, Path.Combine(outDir, stem + "_" + (i + 1) + "_" + SurgeoEditorUtil.SafeName(views[i].Name) + ".png")));
                Shader.EnableKeyword(SurgeoRenderingProfile.LowQualityKeyword);
                files.Add(RenderView(camera, views[0], rt, readback, Path.Combine(outDir, stem + "_questShaderTier_" + SurgeoEditorUtil.SafeName(views[0].Name) + ".png")));
            }
            finally
            {
                Shader.DisableKeyword(SurgeoRenderingProfile.LowQualityKeyword);
                camera.targetTexture = oldTarget;
                camera.transform.SetPositionAndRotation(oldPosition, oldRotation);
                RenderTexture.active = null;
                rt.Release();
                UnityEngine.Object.DestroyImmediate(rt);
                UnityEngine.Object.DestroyImmediate(readback);
            }
            files.RemoveAll(f => f == null);
            foreach (string f in files) Debug.Log("Surgeo render check: wrote " + f);
            return files;
        }

        static string RenderView(Camera camera, DesktopViewController.View view, RenderTexture rt, Texture2D readback, string path)
        {
            Quaternion rot = Quaternion.Euler(view.Pitch, view.Yaw, 0f);
            camera.transform.SetPositionAndRotation(view.Pivot - rot * Vector3.forward * view.Distance, rot);
            // Twice: the first frame warms up the temporal parts (SSAO blue noise index, auto exposure history).
            for (int pass = 0; pass < 2; pass++)
            {
                var request = new RenderPipeline.StandardRequest { destination = rt };
                if (RenderPipeline.SupportsRenderRequest(camera, request)) RenderPipeline.SubmitRenderRequest(camera, request);
                else
                {
                    camera.targetTexture = rt;
                    camera.Render();
                    camera.targetTexture = null;
                }
            }
            RenderTexture previous = RenderTexture.active;
            RenderTexture.active = rt;
            readback.ReadPixels(new Rect(0, 0, rt.width, rt.height), 0, 0, false);
            readback.Apply(false, false);
            RenderTexture.active = previous;
            File.WriteAllBytes(path, readback.EncodeToPNG());
            return path;
        }

        static int ParseInt(string s, int fallback) => int.TryParse(s, out int v) && v > 16 ? v : fallback;
    }
}
