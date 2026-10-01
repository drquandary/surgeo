using System;
using System.Collections.Generic;
using System.IO;
using UnityEditor;
using UnityEngine;
using Surgeo.Core.Deformable;
// UnityEngine also declares a SimulationMode (Physics.simulationMode); the alias keeps the Surgeo enum unambiguous.
using SimulationMode = Surgeo.Core.Deformable.SimulationMode;

namespace Surgeo.Editor
{
    /// <summary>
    /// Settings of a ".surgeo.json" sidecar (next to a model: "liver.obj" + "liver.surgeo.json" or "liver.obj.surgeo.json").
    /// Missing fields keep their defaults, so <c>{ "preset": "Liver" }</c> is a complete sidecar.
    /// </summary>
    [Serializable]
    public class SoftBodyImportSettings
    {
        public string preset = "GenericSoft";
        public string quality = "QuestBalanced";
        public string mode = "Auto";
        public string resolution = "Medium";
        public int maxParticles = 6000;
        public bool cuttable = true;
        public bool debugDrawer = false;
        /// <summary>Prefab name; empty = the model name.</summary>
        public string name = "";
        /// <summary>Output folder; empty = the model's folder.</summary>
        public string outputFolder = "";

        public static SoftBodyImportSettings Parse(string json)
        {
            var settings = new SoftBodyImportSettings();
            if (string.IsNullOrWhiteSpace(json)) return settings;
            JsonUtility.FromJsonOverwrite(json, settings);
            return settings;
        }

        public string ToJson() => JsonUtility.ToJson(this, true);

        public SoftBodyBuildRequest ToRequest()
        {
            return new SoftBodyBuildRequest
            {
                PresetName = string.IsNullOrEmpty(preset) ? "GenericSoft" : preset,
                Quality = ParseEnum(quality, QualityPreset.QuestBalanced),
                Mode = ParseEnum(mode, SimulationMode.Auto),
                Resolution = ParseEnum(resolution, ResolutionPreset.Medium),
                MaxParticles = maxParticles,
                Cuttable = cuttable,
                AddDebugDrawer = debugDrawer,
                Name = name ?? "",
                OutputFolder = outputFolder ?? ""
            };
        }

        private static T ParseEnum<T>(string value, T fallback) where T : struct
        {
            if (string.IsNullOrEmpty(value)) return fallback;
            return Enum.TryParse(value, true, out T parsed) ? parsed : fallback;
        }
    }

    /// <summary>
    /// Automatic physicalization on import, opt in per model: a ".surgeo.json" sidecar next to the model or the asset
    /// label "Surgeo" (Inspector, label icon at the bottom). Models without either are untouched. Marked models are
    /// made readable (the pipeline needs the vertices) and turned into a prefab with SoftBodyObject + CuttableObject
    /// through <see cref="SoftBodyBuilderWindow.Build"/> once the import batch has finished.
    /// </summary>
    public class SoftBodyImporter : AssetPostprocessor
    {
        public const string Label = "Surgeo";
        public const string SidecarSuffix = ".surgeo.json";
        private static readonly string[] ModelExtensions = { ".obj", ".fbx", ".glb", ".gltf", ".dae", ".blend", ".3ds", ".ply", ".stl" };
        private static readonly HashSet<string> Pending = new HashSet<string>();
        private static bool _scheduled;

        /// <summary>Disable to import models without generating anything (for example while running batch tests).</summary>
        public static bool Enabled = true;

        public static bool IsModelPath(string path)
        {
            if (string.IsNullOrEmpty(path)) return false;
            string ext = Path.GetExtension(path).ToLowerInvariant();
            return Array.IndexOf(ModelExtensions, ext) >= 0;
        }

        /// <summary>Path of the sidecar for a model path ("a/liver.obj" gives "a/liver.surgeo.json"; "a/liver.obj.surgeo.json" is accepted too).</summary>
        public static string SidecarPathFor(string modelPath)
        {
            if (string.IsNullOrEmpty(modelPath)) return null;
            string withoutExt = Path.ChangeExtension(modelPath, null);
            if (!string.IsNullOrEmpty(withoutExt) && withoutExt.EndsWith(".")) withoutExt = withoutExt.Substring(0, withoutExt.Length - 1);
            return withoutExt + SidecarSuffix;
        }

        public static string AlternativeSidecarPathFor(string modelPath) => string.IsNullOrEmpty(modelPath) ? null : modelPath + SidecarSuffix;

        /// <summary>Reads the sidecar of a model (either spelling). Null when the model has none.</summary>
        public static SoftBodyImportSettings ReadSidecar(string modelPath)
        {
            foreach (string candidate in new[] { SidecarPathFor(modelPath), AlternativeSidecarPathFor(modelPath) })
            {
                if (string.IsNullOrEmpty(candidate) || !File.Exists(candidate)) continue;
                try { return SoftBodyImportSettings.Parse(File.ReadAllText(candidate)); }
                catch (Exception e) { Debug.LogWarning("Surgeo: could not read sidecar " + candidate + ": " + e.Message); }
            }
            return null;
        }

        /// <summary>True when the model asset carries the "Surgeo" label.</summary>
        public static bool HasLabel(string assetPath)
        {
            var asset = AssetDatabase.LoadMainAssetAtPath(assetPath);
            if (asset == null) return false;
            foreach (string label in AssetDatabase.GetLabels(asset)) if (string.Equals(label, Label, StringComparison.OrdinalIgnoreCase)) return true;
            return false;
        }

        /// <summary>A model is opted in when it has a sidecar or the label.</summary>
        public static bool IsOptedIn(string modelPath) => IsModelPath(modelPath) && (ReadSidecar(modelPath) != null || HasLabel(modelPath));

        private void OnPreprocessModel()
        {
            if (!Enabled || !IsModelPath(assetPath)) return;
            bool sidecar = File.Exists(SidecarPathFor(assetPath)) || File.Exists(AlternativeSidecarPathFor(assetPath));
            if (!sidecar && !HasLabel(assetPath)) return;
            var importer = assetImporter as ModelImporter;
            if (importer != null && !importer.isReadable) importer.isReadable = true;
        }

        private static void OnPostprocessAllAssets(string[] importedAssets, string[] deletedAssets, string[] movedAssets, string[] movedFromAssetPaths)
        {
            if (!Enabled || importedAssets == null) return;
            for (int i = 0; i < importedAssets.Length; i++)
            {
                string path = importedAssets[i];
                if (path.EndsWith(SidecarSuffix, StringComparison.OrdinalIgnoreCase))
                {
                    // A sidecar arrived (or changed): regenerate its model.
                    string model = FindModelForSidecar(path);
                    if (model != null) Pending.Add(model);
                    continue;
                }
                if (IsOptedIn(path)) Pending.Add(path);
            }
            if (Pending.Count > 0 && !_scheduled)
            {
                _scheduled = true;
                EditorApplication.delayCall += ProcessPending;
            }
        }

        private static string FindModelForSidecar(string sidecarPath)
        {
            string stem = sidecarPath.Substring(0, sidecarPath.Length - SidecarSuffix.Length);
            if (IsModelPath(stem) && File.Exists(stem)) return stem;
            foreach (string ext in ModelExtensions)
            {
                string candidate = stem + ext;
                if (File.Exists(candidate)) return candidate;
            }
            return null;
        }

        private static void ProcessPending()
        {
            _scheduled = false;
            var list = new List<string>(Pending);
            Pending.Clear();
            foreach (string path in list)
            {
                try { Generate(path); }
                catch (Exception e) { Debug.LogException(e); }
            }
        }

        /// <summary>Builds the prefab for one opted in model path (sidecar settings, or defaults for a labelled model). Returns the prefab or null.</summary>
        public static GameObject Generate(string modelPath)
        {
            var main = AssetDatabase.LoadMainAssetAtPath(modelPath);
            if (main == null) return null;
            Mesh mesh = SoftBodyBuilderWindow.ResolveMesh(main, out Material[] materials);
            if (mesh == null)
            {
                Debug.LogWarning("Surgeo: no mesh found in " + modelPath + "; nothing generated.");
                return null;
            }
            SoftBodyImportSettings settings = ReadSidecar(modelPath) ?? new SoftBodyImportSettings();
            SoftBodyBuildRequest request = settings.ToRequest();
            if (string.IsNullOrEmpty(request.Name)) request.Name = Path.GetFileNameWithoutExtension(modelPath) + "_SoftBody";
            GameObject prefab = SoftBodyBuilderWindow.Build(mesh, materials, request, main, out BuildReport report);
            if (prefab == null) Debug.LogWarning("Surgeo: automatic generation for " + modelPath + " failed.\n" + report.Summary());
            else Debug.Log("Surgeo: generated " + AssetDatabase.GetAssetPath(prefab) + " from " + modelPath + " (" + report.TotalParticles + " particles).", prefab);
            return prefab;
        }

        /// <summary>Writes a sidecar with the given settings next to a model (menu helper and tests).</summary>
        public static string WriteSidecar(string modelPath, SoftBodyImportSettings settings)
        {
            string path = SidecarPathFor(modelPath);
            File.WriteAllText(path, (settings ?? new SoftBodyImportSettings()).ToJson());
            return path;
        }

        [MenuItem("Assets/Surgeo/Add Soft Body Sidecar", true)]
        private static bool AddSidecarValidate()
        {
            var selected = Selection.activeObject;
            return selected != null && IsModelPath(AssetDatabase.GetAssetPath(selected));
        }

        [MenuItem("Assets/Surgeo/Add Soft Body Sidecar")]
        private static void AddSidecar()
        {
            string modelPath = AssetDatabase.GetAssetPath(Selection.activeObject);
            string path = WriteSidecar(modelPath, new SoftBodyImportSettings());
            AssetDatabase.ImportAsset(path);
            AssetDatabase.ImportAsset(modelPath, ImportAssetOptions.ForceUpdate);
            Debug.Log("Surgeo: sidecar written to " + path + "; edit the preset and mode there, the prefab regenerates on import.");
        }
    }
}
