using System;
using System.IO;
using System.Text;
using UnityEditor;
using UnityEditor.Build.Reporting;
using UnityEditor.SceneManagement;
using UnityEngine;
using UnityEngine.Rendering;
using Surgeo.Runtime;

namespace Surgeo.Editor.Rendering
{
    /// <summary>
    /// Windows desktop build set up for DLSS 5 Autopilot. Surgeo has no DLSS of its own (Unity 6000.0 URP has no DLSS),
    /// so Autopilot uses its "feeder" route: a ReShade add-on builds the DLSS 5 input from the finished frame, the depth
    /// buffer and shader motion vectors. That route works best with 64-bit Direct3D 11, no MSAA, a borderless window at
    /// the display's own resolution and a render scale of 100 %, so this build uses exactly that:
    ///   Windows x64, Direct3D 11 only, borderless full screen window at native resolution, linear colour, the desktop
    ///   URP asset (HDR, soft shadows, SSAO, MSAA off, render scale 1), no anti aliasing on the camera, and XR not
    ///   started on Windows (so a connected Quest Link headset does not take over the camera).
    /// Menu Surgeo > Build > Windows Desktop Build (DLSS 5 ready), or in batch mode:
    ///   Unity.exe -batchmode -quit -projectPath PROJECT -buildTarget Win64
    ///     -executeMethod Surgeo.Editor.Rendering.SurgeoDesktopBuild.BuildFromCommandLine
    ///     -surgeo-build-path C:\Builds\SurgeoDesktop [-surgeo-scene Assets/Surgeo/Scenes/SurgeryDemo.unity] [-surgeo-rebuild-scene]
    ///     [-surgeo-il2cpp]  (IL2CPP scripting backend instead of Mono)
    /// </summary>
    public static class SurgeoDesktopBuild
    {
        public const string ExeName = "Surgeo.exe";
        public const string ReadmeName = "README_DLSS5.txt";
        public const string XRPerTargetType = "UnityEditor.XR.Management.XRGeneralSettingsPerBuildTarget";

        [MenuItem("Surgeo/Build/Windows Desktop Build (DLSS 5 ready)", priority = 80)]
        public static void BuildMenu()
        {
            string start = Path.Combine(SurgeoEditorUtil.RepoRoot(), "Builds");
            Directory.CreateDirectory(start);
            string folder = EditorUtility.SaveFolderPanel("Surgeo desktop build folder", start, "SurgeoDesktop");
            if (string.IsNullOrEmpty(folder)) return;
            if (!EditorSceneManager.SaveCurrentModifiedScenesIfUserWantsTo()) return;
            BuildReport report = Build(folder, null, false);
            bool ok = report != null && report.summary.result == BuildResult.Succeeded;
            EditorUtility.DisplayDialog("Surgeo", ok ? "Desktop build done:\n" + Path.Combine(folder, ExeName) + "\n\nSee " + ReadmeName + " there for the DLSS 5 steps." : "The desktop build failed. See the Console.", "OK");
            if (ok) EditorUtility.RevealInFinder(Path.Combine(folder, ExeName));
        }

        /// <summary>Batch mode entry point; exits with 0 on success and 1 on failure.</summary>
        public static void BuildFromCommandLine()
        {
            int code = 1;
            try
            {
                string folder = SurgeoCommandLine.RawValue("-surgeo-build-path");
                if (string.IsNullOrEmpty(folder)) folder = Path.Combine(SurgeoEditorUtil.RepoRoot(), "Builds", "SurgeoDesktop");
                BuildReport report = Build(folder, SurgeoCommandLine.RawValue("-surgeo-scene"), SurgeoCommandLine.Has("-surgeo-rebuild-scene"), SurgeoCommandLine.Has("-surgeo-il2cpp"));
                code = report != null && report.summary.result == BuildResult.Succeeded ? 0 : 1;
            }
            catch (Exception e)
            {
                Debug.LogException(e);
            }
            EditorApplication.Exit(code);
        }

        /// <summary>
        /// Builds the desktop player into the folder. The scene is the given one, else the surgery demo (built when
        /// missing or when rebuildScene is set), else the validation scene. Returns the build report (null when no
        /// scene could be made).
        /// </summary>
        public static BuildReport Build(string folder, string scenePath, bool rebuildScene) => Build(folder, scenePath, rebuildScene, false);

        /// <summary>
        /// As above; il2cpp builds with the IL2CPP scripting backend (C# compiled to native code; needs the Unity
        /// "Windows Build Support (IL2CPP)" module). In the organ cutting lab it measured no clear gain over Mono (see
        /// Docs/OrganCutting.md). The project's own backend setting is put back after the build, so other builds stay on Mono.
        /// </summary>
        public static BuildReport Build(string folder, string scenePath, bool rebuildScene, bool il2cpp)
        {
            var standalone = UnityEditor.Build.NamedBuildTarget.Standalone;
            if (!il2cpp) return BuildWith(folder, scenePath, rebuildScene);
            ScriptingImplementation before = PlayerSettings.GetScriptingBackend(standalone);
            Il2CppCompilerConfiguration beforeConfig = PlayerSettings.GetIl2CppCompilerConfiguration(standalone);
            PlayerSettings.SetScriptingBackend(standalone, ScriptingImplementation.IL2CPP);
            // Master: the C++ compiler's full optimisation with link time code generation (slower build, faster player).
            PlayerSettings.SetIl2CppCompilerConfiguration(standalone, Il2CppCompilerConfiguration.Master);
            try { return BuildWith(folder, scenePath, rebuildScene); }
            finally
            {
                PlayerSettings.SetScriptingBackend(standalone, before);
                PlayerSettings.SetIl2CppCompilerConfiguration(standalone, beforeConfig);
                AssetDatabase.SaveAssets();
            }
        }

        /// <summary>
        /// Whether desktop builds use the PC ray tracing path (HDRP, Direct3D 12, DLSS). On by default; -surgeo-urp builds
        /// the earlier URP / Direct3D 11 player (the DLSS 5 Autopilot feeder route).
        /// </summary>
        public static bool UseHdrp => !SurgeoCommandLine.Has("-surgeo-urp");

        static BuildReport BuildWith(string folder, string scenePath, bool rebuildScene)
        {
            bool hdrp = UseHdrp;
            if (hdrp) SurgeoHdrpSetup.EnsureReady();
            else
            {
                SurgeoRenderSettings settings = SurgeoRenderingSetup.Setup();
                GraphicsSettings.defaultRenderPipeline = settings.DesktopPipeline;
            }
            TissueMaterialLibrary.EnsureAll();
            scenePath = PickScene(scenePath, rebuildScene);
            if (scenePath == null)
            {
                Debug.LogError("Surgeo: no scene to build (the surgery demo needs the BodyParts3D samples; the validation scene could not be made either).");
                return null;
            }
            if (hdrp)
            {
                var scene = EditorSceneManager.OpenScene(scenePath, OpenSceneMode.Single);
                Debug.Log("Surgeo: " + scenePath + " for HDRP: " + SurgeoHdrpScene.Apply(scene) + ".");
                EditorSceneManager.SaveScene(scene);
            }
            ConfigurePlayer(hdrp);
            DisableXROnStandalone();
            AssetDatabase.SaveAssets();

            Directory.CreateDirectory(folder);
            var options = new BuildPlayerOptions
            {
                scenes = new[] { scenePath },
                locationPathName = Path.Combine(folder, ExeName),
                target = BuildTarget.StandaloneWindows64,
                targetGroup = BuildTargetGroup.Standalone,
                options = BuildOptions.None
            };
            // Opt-in capture support for the cutting profiling player; restore the project setting.
            bool beforeTimings = PlayerSettings.enableFrameTimingStats;
            if (SurgeoCommandLine.Has("-surgeo-profile-build")) PlayerSettings.enableFrameTimingStats = true;
            BuildReport report;
            try { report = BuildPipeline.BuildPlayer(options); }
            finally { PlayerSettings.enableFrameTimingStats = beforeTimings; }
            BuildSummary s = report.summary;
            Debug.Log("Surgeo: desktop build " + s.result + " (" + s.totalErrors + " errors, " + s.totalWarnings + " warnings, " + (s.totalSize / (1024 * 1024)) + " MB, " + s.totalTime + ") at " + options.locationPathName);
            if (s.result == BuildResult.Succeeded)
            {
                RemoveUnusedD3D12Folder(folder);
                WriteReadme(folder, scenePath);
            }
            return report;
        }

        static string PickScene(string requested, bool rebuild)
        {
            if (!string.IsNullOrEmpty(requested))
            {
                if (File.Exists(Path.Combine(SurgeoEditorUtil.RepoRoot(), requested))) return requested;
                Debug.LogWarning("Surgeo: scene " + requested + " not found; using the surgery demo.");
            }
            string demo = SurgeryDemoSceneBuilder.ScenePath;
            if (rebuild || !File.Exists(Path.Combine(SurgeoEditorUtil.RepoRoot(), demo)))
            {
                try
                {
                    if (SurgeryDemoSceneBuilder.Build(demo, SurgeryDemoSceneBuilder.AssetFolder, Surgeo.Core.Deformable.QualityPreset.QuestBalanced) != null) return demo;
                }
                finally { EditorUtility.ClearProgressBar(); }
            }
            else return demo;
            string validation = ValidationSceneBuilder.ScenePath;
            if (rebuild || !File.Exists(Path.Combine(SurgeoEditorUtil.RepoRoot(), validation)))
            {
                try { ValidationSceneBuilder.Build(validation, ValidationSceneBuilder.AssetFolder, Surgeo.Core.Deformable.QualityPreset.QuestBalanced, Surgeo.Core.Deformable.ResolutionPreset.Medium); }
                finally { EditorUtility.ClearProgressBar(); }
            }
            return File.Exists(Path.Combine(SurgeoEditorUtil.RepoRoot(), validation)) ? validation : null;
        }

        /// <summary>
        /// Unity copies the Direct3D 12 Agility SDK (D3D12\D3D12Core.dll) next to every Windows player. A Direct3D 11
        /// only build never loads it, but DLSS 5 Autopilot reads the folder as "the real renderer is D3D12" and would
        /// plan for the wrong API, so it is removed when Direct3D 12 is not in the graphics API list.
        /// </summary>
        public static void RemoveUnusedD3D12Folder(string folder)
        {
            if (Array.IndexOf(PlayerSettings.GetGraphicsAPIs(BuildTarget.StandaloneWindows64), GraphicsDeviceType.Direct3D12) >= 0) return;
            string d3d12 = Path.Combine(folder, "D3D12");
            if (!Directory.Exists(d3d12)) return;
            Directory.Delete(d3d12, true);
            Debug.Log("Surgeo: removed the unused D3D12 Agility SDK folder (Direct3D 11 build), so DLSS 5 Autopilot detects Direct3D 11.");
        }

        /// <summary>Player settings for the Windows build that the DLSS 5 feeder route needs.</summary>
        public static void ConfigurePlayer() => ConfigurePlayer(false);

        /// <summary>Player settings; hdrp: Direct3D 12 (ray tracing needs it) instead of Direct3D 11.</summary>
        public static void ConfigurePlayer(bool hdrp)
        {
            PlayerSettings.SetUseDefaultGraphicsAPIs(BuildTarget.StandaloneWindows64, false);
            PlayerSettings.SetGraphicsAPIs(BuildTarget.StandaloneWindows64, new[] { hdrp ? GraphicsDeviceType.Direct3D12 : GraphicsDeviceType.Direct3D11 });
            PlayerSettings.fullScreenMode = FullScreenMode.FullScreenWindow;
            PlayerSettings.defaultIsNativeResolution = true;
            PlayerSettings.resizableWindow = true;
            PlayerSettings.runInBackground = true;
            PlayerSettings.visibleInBackground = true;
            PlayerSettings.usePlayerLog = true;
            if (PlayerSettings.colorSpace != ColorSpace.Linear) PlayerSettings.colorSpace = ColorSpace.Linear;
        }

        /// <summary>
        /// Turns off "Initialize XR on Startup" for Windows only (XR Plug-in Management, read by reflection so the
        /// editor assembly does not depend on it). The Android (Quest) setting is not touched.
        /// </summary>
        public static void DisableXROnStandalone()
        {
            Type perTarget = SurgeoEditorUtil.FindType(XRPerTargetType);
            var method = perTarget?.GetMethod("XRGeneralSettingsForBuildTarget", System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.Static);
            if (method == null) return;
            var settings = method.Invoke(null, new object[] { BuildTargetGroup.Standalone }) as UnityEngine.Object;
            if (settings == null) return; // XR never configured for Windows: nothing starts.
            var so = new SerializedObject(settings);
            SerializedProperty init = so.FindProperty("m_InitManagerOnStart");
            if (init == null) { Debug.LogWarning("Surgeo: XR settings field m_InitManagerOnStart not found; turn off Initialize XR on Startup for Windows by hand."); return; }
            if (!init.boolValue) return;
            init.boolValue = false;
            so.ApplyModifiedPropertiesWithoutUndo();
            EditorUtility.SetDirty(settings);
            Debug.Log("Surgeo: Initialize XR on Startup turned off for Windows (the desktop build is a flat screen build; Quest settings unchanged).");
        }

        static void WriteReadme(string folder, string scenePath)
        {
            var sb = new StringBuilder();
            sb.AppendLine("Surgeo desktop build (Windows x64, Direct3D 11)");
            sb.AppendLine("Scene: " + scenePath);
            sb.AppendLine("Built: " + DateTime.Now.ToString("yyyy-MM-dd HH:mm"));
            sb.AppendLine();
            sb.AppendLine("This build is set up for DLSS 5 Autopilot. Surgeo has no DLSS of its own, so Autopilot uses");
            sb.AppendLine("its feeder route (ReShade depth buffer plus shader motion vectors). The build already has what");
            sb.AppendLine("that route needs: 64-bit Direct3D 11, MSAA off, no anti aliasing, render scale 100 %, and a");
            sb.AppendLine("borderless window at the display's own resolution.");
            sb.AppendLine();
            sb.AppendLine("Steps:");
            sb.AppendLine("1. Check which route Autopilot picks (this only detects, it installs nothing):");
            sb.AppendLine("     dlss5-autopilot.exe \"" + folder + "\" --check");
            sb.AppendLine("2. Install with Autopilot as for any game (pick this folder or Surgeo.exe).");
            sb.AppendLine("3. Start Surgeo.exe. Set the resolution and window mode first, then turn DLSS 5 on:");
            sb.AppendLine("   Home -> tick LUMENITE: Kernel 2.0 (or VORT) and DLSS 5 Feed, provider above the feed ->");
            sb.AppendLine("   DLSS 5 panel -> on. (From the Autopilot README, feeder route.)");
            sb.AppendLine("4. If DLSS 5 shows nothing: ReShade -> Add-ons -> depth buffer list, one entry must be");
            sb.AppendLine("   selected; if none, turn off \"Use aspect ratio heuristics\".");
            sb.AppendLine();
            sb.AppendLine("Controls (keyboard and mouse, no headset):");
            sb.AppendLine("  F1 surgeon view, F2 close up, F3 assistant view, F4 room view");
            sb.AppendLine("  Middle mouse drag: orbit.  Shift + middle mouse drag: pan.");
            sb.AppendLine("  W / S: closer / farther.  A / D: left / right.  R / F: up / down.");
            sb.AppendLine("  Mouse: moves the simulated right hand. Scroll: hand distance. Q / E: roll.");
            sb.AppendLine("  Right mouse button: flip the palm. 1 to 5: curl fingers. Space: pinch.");
            sb.AppendLine("  F8: SMAA on / off (keep it off while DLSS 5 is on).");
            if (scenePath.Contains("FullBody"))
            {
                sb.AppendLine("  Full body appendectomy: P play / pause the scripted surgeon, Backspace reset,");
                sb.AppendLine("  L anatomy layers (drape, skin, muscles, organs), H hide the panel.");
                sb.AppendLine("  Views: F1 surgeon, F2 close up, F3 full body, F4 room.");
            }
            sb.AppendLine("  The keys avoid the ones Autopilot and ReShade use (Home, Insert, F5, F6, F10).");
            sb.AppendLine();
            sb.AppendLine("Command line options:");
            sb.AppendLine("  -surgeo-view 1..4          start view (5: right flank in the full body scene)");
            sb.AppendLine("  -surgeo-aa smaa|fxaa|none  anti aliasing (default none)");
            sb.AppendLine("  -surgeo-quality low        preview the Quest shader tier");
            sb.AppendLine("  -surgeo-screenshot x.png   save a screenshot after -surgeo-shot-delay seconds (default 4)");
            sb.AppendLine("  -surgeo-quit               quit after the screenshot");
            sb.AppendLine("  -surgeo-demo-incision      a scripted 8 cm incision after 1.5 s (to see a cut)");
            sb.AppendLine("  -surgeo-demo-surgery       play the scene's scripted procedure after 2 s (full body scene)");
            sb.AppendLine("  -surgeo-step-shots DIR     with -surgeo-demo-surgery: a screenshot at every step");
            sb.AppendLine("  -surgeo-record DIR         with -surgeo-demo-surgery: every frame as a JPG for a video (fixed frame rate)");
            sb.AppendLine("  -surgeo-record-fps N       frames per second of the recording (default 30)");
            sb.AppendLine("  -surgeo-record-size WxH    size of the recorded frames (default 1280x720)");
            sb.AppendLine("  -surgeo-hud 0              start with the procedure panel hidden");
            sb.AppendLine("  -surgeo-layers 1..4        start anatomy layer (1 drape, 2 skin, 3 muscles, 4 organs)");
            sb.AppendLine("  -screen-width W -screen-height H -screen-fullscreen 0|1   (Unity player options)");
            sb.AppendLine();
            sb.AppendLine("Window: without the -screen-* options the build always starts as a borderless full screen");
            sb.AppendLine("window at the display's own resolution (what the DLSS 5 feeder route needs), even if an");
            sb.AppendLine("earlier run was windowed. -surgeo-keep-window keeps Unity's remembered window instead.");
            File.WriteAllText(Path.Combine(folder, ReadmeName), sb.ToString());
        }
    }
}
