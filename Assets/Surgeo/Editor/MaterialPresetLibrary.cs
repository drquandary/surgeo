using System.Collections.Generic;
using UnityEditor;
using UnityEngine;
using Surgeo.Core.Deformable;
using Surgeo.Runtime;

namespace Surgeo.Editor
{
    /// <summary>
    /// Creates and finds the <see cref="SoftBodyMaterialPreset"/> assets, one per <see cref="MaterialPresetData.PresetNames"/>
    /// entry, in Assets/Surgeo/Presets. Existing assets are left untouched so hand edited values survive.
    /// </summary>
    public static class MaterialPresetLibrary
    {
        public const string PresetFolder = "Assets/Surgeo/Presets";

        [MenuItem("Surgeo/Create Material Presets")]
        public static void CreateMenu()
        {
            var created = CreateAll(PresetFolder);
            Debug.Log("Surgeo: " + created.Count + " material preset assets ready in " + PresetFolder + ".");
            if (created.Count > 0) EditorGUIUtility.PingObject(created[0]);
        }

        /// <summary>Creates the missing preset assets in a folder and returns every preset asset in that folder (in PresetNames order).</summary>
        public static List<SoftBodyMaterialPreset> CreateAll(string folder)
        {
            SurgeoEditorUtil.EnsureFolder(folder);
            var result = new List<SoftBodyMaterialPreset>();
            bool createdAny = false;
            foreach (string name in MaterialPresetData.PresetNames)
            {
                string path = folder + "/" + name + ".asset";
                var existing = AssetDatabase.LoadAssetAtPath<SoftBodyMaterialPreset>(path);
                if (existing == null)
                {
                    existing = SoftBodyMaterialPreset.CreateFrom(MaterialPresetData.ByName(name));
                    existing.name = name;
                    AssetDatabase.CreateAsset(existing, path);
                    createdAny = true;
                }
                result.Add(existing);
            }
            if (createdAny) AssetDatabase.SaveAssets();
            return result;
        }

        /// <summary>Deletes the preset assets of a folder (used by tests on a temporary folder). Returns how many were removed.</summary>
        public static int DeleteAll(string folder)
        {
            int removed = 0;
            foreach (string name in MaterialPresetData.PresetNames)
            {
                string path = folder + "/" + name + ".asset";
                if (AssetDatabase.LoadAssetAtPath<SoftBodyMaterialPreset>(path) != null && AssetDatabase.DeleteAsset(path)) removed++;
            }
            return removed;
        }

        /// <summary>
        /// Finds a preset asset by name: first by asset name, then by the Data.Name field, anywhere in the project.
        /// Unknown names return null (callers fall back to GenericSoft, which is what a null MaterialPreset means).
        /// </summary>
        public static SoftBodyMaterialPreset Find(string name)
        {
            if (string.IsNullOrEmpty(name)) return null;
            var direct = AssetDatabase.LoadAssetAtPath<SoftBodyMaterialPreset>(PresetFolder + "/" + name + ".asset");
            if (direct != null) return direct;
            string[] guids = AssetDatabase.FindAssets("t:SoftBodyMaterialPreset");
            SoftBodyMaterialPreset byData = null;
            for (int i = 0; i < guids.Length; i++)
            {
                string path = AssetDatabase.GUIDToAssetPath(guids[i]);
                var preset = AssetDatabase.LoadAssetAtPath<SoftBodyMaterialPreset>(path);
                if (preset == null) continue;
                if (preset.name == name) return preset;
                if (byData == null && preset.Data != null && preset.Data.Name == name) byData = preset;
            }
            return byData;
        }

        /// <summary>Finds a preset, creating the standard set first when it is missing.</summary>
        public static SoftBodyMaterialPreset FindOrCreate(string name)
        {
            var preset = Find(name);
            if (preset != null) return preset;
            CreateAll(PresetFolder);
            return Find(name);
        }
    }
}
