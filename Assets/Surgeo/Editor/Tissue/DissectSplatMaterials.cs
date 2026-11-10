using System.Collections.Generic;
using System.IO;
using Surgeo.Runtime;
using UnityEditor;
using UnityEngine;

namespace Surgeo.Editor.Tissue
{
    /// <summary>
    /// Writes the alpha tested "splat" twins of the Surgeo/TissueHDRP materials a scene uses
    /// (Resources/Surgeo/DissectSplat/NAME_Splat.mat), so that a player build keeps their shader variants
    /// (DissectSplatRenderer loads them by name). Batch: -executeMethod Surgeo.Editor.Tissue.DissectSplatMaterials.BakeFromCommandLine
    /// [-surgeo-scene Assets/.../Scene.unity] (default: the organ cutting lab and the lap chole scene).
    /// </summary>
    public static class DissectSplatMaterials
    {
        public const string Folder = "Assets/Surgeo/Resources/Surgeo/DissectSplat";
        private static readonly string[] DefaultScenes =
        {
            "Assets/Surgeo/Scenes/OrganCuttingLab.unity",
            "Assets/Surgeo/Scenes/FullBodyLapCholecystectomy.unity",
        };

        [MenuItem("Surgeo/Organ splats/Bake splat materials")]
        public static void BakeMenu() => Bake(DefaultScenes);

        public static void BakeFromCommandLine()
        {
            string scene = null;
            string[] args = System.Environment.GetCommandLineArgs();
            for (int i = 0; i < args.Length - 1; i++) if (args[i] == "-surgeo-scene") scene = args[i + 1];
            int n = Bake(scene != null ? new[] { scene } : DefaultScenes);
            Debug.Log("Surgeo: baked " + n + " organ splat materials.");
            EditorApplication.Exit(0);
        }

        public static int Bake(IEnumerable<string> scenes)
        {
            if (!AssetDatabase.IsValidFolder(Folder)) { Directory.CreateDirectory(Folder); AssetDatabase.Refresh(); }
            var done = new HashSet<string>();
            int count = 0;
            foreach (string scene in scenes)
            {
                if (!File.Exists(scene)) { Debug.LogWarning("Surgeo: splat materials: no scene " + scene); continue; }
                foreach (string dep in AssetDatabase.GetDependencies(scene, true))
                {
                    if (!dep.EndsWith(".mat") || dep.StartsWith(Folder) || !done.Add(dep)) continue;
                    var src = AssetDatabase.LoadAssetAtPath<Material>(dep);
                    if (src == null || src.shader == null || src.shader.name != "Surgeo/TissueHDRP") continue;
                    var m = new Material(src) { name = src.name + "_Splat" };
                    DissectSplatRenderer.ConfigureSplatMaterial(m);
                    string path = Folder + "/" + src.name + "_Splat.mat";
                    var old = AssetDatabase.LoadAssetAtPath<Material>(path);
                    if (old != null) { EditorUtility.CopySerialized(m, old); Object.DestroyImmediate(m); }
                    else AssetDatabase.CreateAsset(m, path);
                    count++;
                }
            }
            AssetDatabase.SaveAssets();
            return count;
        }
    }
}
