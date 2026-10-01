using System;
using System.IO;
using UnityEditor;
using UnityEngine;
using Surgeo.Core.Deformable;
using Surgeo.Runtime;
// UnityEngine also declares a SimulationMode (Physics.simulationMode); the alias keeps the Surgeo enum unambiguous.
using SimulationMode = Surgeo.Core.Deformable.SimulationMode;

namespace Surgeo.Editor
{
    /// <summary>What the builder makes from a mesh: the material preset, quality, mode, resolution, cuttability and output folder.</summary>
    [Serializable]
    public class SoftBodyBuildRequest
    {
        public string PresetName = "GenericSoft";
        public QualityPreset Quality = QualityPreset.QuestBalanced;
        public SimulationMode Mode = SimulationMode.Auto;
        public ResolutionPreset Resolution = ResolutionPreset.Medium;
        public int MaxParticles = 6000;
        public bool Cuttable = true;
        public bool AddDebugDrawer = false;
        /// <summary>Asset folder for the prefab, the SoftBodyAsset and any saved meshes. Empty = next to the source model, or Assets/Surgeo/Generated.</summary>
        public string OutputFolder = "";
        /// <summary>Prefab name. Empty = the mesh name.</summary>
        public string Name = "";
    }

    /// <summary>
    /// Menu Surgeo/Soft Body Builder: drag any Mesh or model asset, pick a preset, quality and mode, press Generate and
    /// get a prefab with SoftBodyObject + CuttableObject and its generated SoftBodyAsset saved next to it. The static
    /// <see cref="Build"/> is the same operation without the window (importer, scene builders, tests).
    /// </summary>
    public class SoftBodyBuilderWindow : EditorWindow
    {
        private UnityEngine.Object _source;
        private SoftBodyBuildRequest _request = new SoftBodyBuildRequest();
        private int _presetIndex = Array.IndexOf(MaterialPresetData.PresetNames, "GenericSoft");
        private string _reportText;
        private Vector2 _reportScroll;
        private GameObject _lastPrefab;

        [MenuItem("Surgeo/Soft Body Builder", priority = 10)]
        public static void Open()
        {
            var window = GetWindow<SoftBodyBuilderWindow>("Soft Body Builder");
            window.minSize = new Vector2(360f, 420f);
            window.Show();
        }

        private void OnGUI()
        {
            EditorGUILayout.LabelField("Source", EditorStyles.boldLabel);
            _source = EditorGUILayout.ObjectField("Mesh or model", _source, typeof(UnityEngine.Object), false);
            Mesh mesh = ResolveMesh(_source, out Material[] materials);
            if (_source != null && mesh == null) EditorGUILayout.HelpBox("Drop a Mesh, a model asset (FBX, OBJ, GLB) or a GameObject with a MeshFilter.", MessageType.Warning);
            else if (mesh != null) EditorGUILayout.LabelField("Mesh", mesh.name + "  (" + mesh.vertexCount + " vertices, " + mesh.triangles.Length / 3 + " triangles, " + Mathf.Max(1, mesh.subMeshCount) + " submeshes)");

            EditorGUILayout.Space();
            EditorGUILayout.LabelField("Settings", EditorStyles.boldLabel);
            _presetIndex = EditorGUILayout.Popup("Material preset", Mathf.Max(0, _presetIndex), MaterialPresetData.PresetNames);
            _request.PresetName = MaterialPresetData.PresetNames[Mathf.Clamp(_presetIndex, 0, MaterialPresetData.PresetNames.Length - 1)];
            _request.Quality = (QualityPreset)EditorGUILayout.EnumPopup("Quality", _request.Quality);
            _request.Mode = (SimulationMode)EditorGUILayout.EnumPopup("Mode", _request.Mode);
            _request.Resolution = (ResolutionPreset)EditorGUILayout.EnumPopup("Resolution", _request.Resolution);
            _request.MaxParticles = EditorGUILayout.IntField("Max particles", _request.MaxParticles);
            _request.Cuttable = EditorGUILayout.Toggle("Cuttable", _request.Cuttable);
            _request.AddDebugDrawer = EditorGUILayout.Toggle("Add debug drawer", _request.AddDebugDrawer);
            _request.Name = EditorGUILayout.TextField("Prefab name", _request.Name);
            _request.OutputFolder = EditorGUILayout.TextField("Output folder", _request.OutputFolder);
            EditorGUILayout.LabelField(" ", "empty = next to the source (" + DefaultFolderFor(_source) + ")", EditorStyles.miniLabel);

            EditorGUILayout.Space();
            using (new EditorGUI.DisabledScope(mesh == null))
            {
                if (GUILayout.Button("Generate", GUILayout.Height(28f)))
                {
                    _lastPrefab = null;
                    try
                    {
                        EditorUtility.DisplayProgressBar("Surgeo", "Generating " + mesh.name, 0.3f);
                        _lastPrefab = Build(mesh, materials, _request, _source, out BuildReport report);
                        _reportText = report.Summary();
                    }
                    catch (Exception ex)
                    {
                        _reportText = "Generation failed: " + ex.Message;
                        Debug.LogException(ex);
                    }
                    finally
                    {
                        EditorUtility.ClearProgressBar();
                    }
                }
            }
            if (_lastPrefab != null)
            {
                using (new EditorGUILayout.HorizontalScope())
                {
                    EditorGUILayout.ObjectField("Prefab", _lastPrefab, typeof(GameObject), false);
                    if (GUILayout.Button("Ping", GUILayout.Width(50f))) EditorGUIUtility.PingObject(_lastPrefab);
                }
            }
            if (!string.IsNullOrEmpty(_reportText))
            {
                EditorGUILayout.Space();
                EditorGUILayout.LabelField("Build report", EditorStyles.boldLabel);
                SurgeoEditorUtil.DrawScrollableText(ref _reportScroll, _reportText, 80f, 400f);
            }
        }

        // ------------------------------------------------------------------ static API

        /// <summary>Mesh (and renderer materials when available) of a dropped object: a Mesh, a model asset or a GameObject.</summary>
        public static Mesh ResolveMesh(UnityEngine.Object source, out Material[] materials)
        {
            materials = null;
            if (source == null) return null;
            if (source is Mesh direct) return direct;
            if (source is GameObject go)
            {
                var filter = go.GetComponentInChildren<MeshFilter>(true);
                if (filter != null)
                {
                    var renderer = filter.GetComponent<MeshRenderer>();
                    if (renderer != null) materials = renderer.sharedMaterials;
                    return filter.sharedMesh;
                }
                var skinned = go.GetComponentInChildren<SkinnedMeshRenderer>(true);
                if (skinned != null)
                {
                    materials = skinned.sharedMaterials;
                    return skinned.sharedMesh;
                }
                return null;
            }
            // Any other asset (a model importer's main object, a sub asset): look for meshes at its path.
            string path = AssetDatabase.GetAssetPath(source);
            if (string.IsNullOrEmpty(path)) return null;
            foreach (var sub in AssetDatabase.LoadAllAssetsAtPath(path))
            {
                if (sub is Mesh m) return m;
            }
            return null;
        }

        /// <summary>Output folder when the request leaves it empty: the model's folder, or Assets/Surgeo/Generated for meshes without a path.</summary>
        public static string DefaultFolderFor(UnityEngine.Object source)
        {
            string path = source != null ? AssetDatabase.GetAssetPath(source) : null;
            if (string.IsNullOrEmpty(path) || !path.StartsWith("Assets")) return SurgeoEditorUtil.DefaultGeneratedFolder;
            string dir = Path.GetDirectoryName(path);
            return string.IsNullOrEmpty(dir) ? "Assets" : dir.Replace('\\', '/');
        }

        /// <summary>
        /// Builds a prefab from a mesh: MeshFilter + MeshRenderer (the given materials, or a default lit material),
        /// SoftBodyObject generated with the request, CuttableObject when requested, saved as
        /// "&lt;folder&gt;/&lt;name&gt;.prefab" with its SoftBodyAsset beside it. Returns the prefab asset (null when the
        /// pipeline produced no data; the report says why).
        /// </summary>
        public static GameObject Build(Mesh mesh, Material[] materials, SoftBodyBuildRequest request, UnityEngine.Object source, out BuildReport report)
        {
            if (mesh == null) throw new ArgumentNullException(nameof(mesh));
            request ??= new SoftBodyBuildRequest();
            string folder = string.IsNullOrEmpty(request.OutputFolder) ? DefaultFolderFor(source != null ? source : mesh) : request.OutputFolder.Replace('\\', '/').TrimEnd('/');
            string name = SurgeoEditorUtil.SafeName(string.IsNullOrEmpty(request.Name) ? mesh.name : request.Name);
            SurgeoEditorUtil.EnsureFolder(folder);

            var go = new GameObject(name);
            try
            {
                var filter = go.AddComponent<MeshFilter>();
                filter.sharedMesh = mesh;
                var renderer = go.AddComponent<MeshRenderer>();
                int slots = Mathf.Max(1, mesh.subMeshCount);
                var mats = new Material[slots];
                bool anyGiven = false;
                for (int i = 0; i < slots; i++)
                {
                    mats[i] = materials != null && i < materials.Length ? materials[i] : null;
                    if (mats[i] != null) anyGiven = true;
                }
                if (!anyGiven)
                {
                    Material shared = SurgeoEditorUtil.CreateDefaultMaterial(name + "_Material", new Color(0.85f, 0.6f, 0.55f), folder);
                    for (int i = 0; i < slots; i++) mats[i] = shared;
                }
                else for (int i = 0; i < slots; i++) if (mats[i] == null) mats[i] = mats[0];
                renderer.sharedMaterials = mats;

                var body = go.AddComponent<SoftBodyObject>();
                body.SourceMesh = mesh;
                body.Quality = request.Quality;
                body.Mode = request.Mode;
                body.Resolution = request.Resolution;
                body.MaxParticles = Mathf.Max(0, request.MaxParticles);
                body.Cuttable = request.Cuttable;
                body.MaterialPreset = MaterialPresetLibrary.FindOrCreate(request.PresetName);
                if (request.Cuttable) go.AddComponent<CuttableObject>();
                if (request.AddDebugDrawer) go.AddComponent<SoftBodyDebugDrawer>();

                report = body.Generate(mesh);
                if (body.Asset == null || !body.Asset.HasData)
                {
                    report.Error("builder", "No simulation data was generated for '" + mesh.name + "'.");
                    return null;
                }
                SurgeoEditorUtil.SaveBodyAsset(body, folder, name);
                // The runtime mesh the body built in Generate (play mode only) never reaches the prefab: the MeshFilter keeps the source mesh.
                filter.sharedMesh = mesh;

                string prefabPath = folder + "/" + name + ".prefab";
                GameObject prefab = PrefabUtility.SaveAsPrefabAsset(go, prefabPath, out bool success);
                if (!success || prefab == null)
                {
                    report.Error("builder", "Could not save the prefab at " + prefabPath + ".");
                    return null;
                }
                report.Info("builder", "Saved " + prefabPath);
                AssetDatabase.SaveAssets();
                return prefab;
            }
            finally
            {
                UnityEngine.Object.DestroyImmediate(go);
            }
        }

        /// <summary>Convenience overload: default materials, preset and quality by value.</summary>
        public static GameObject Build(Mesh mesh, string presetName, QualityPreset quality, SimulationMode mode, string folder, out BuildReport report)
        {
            var request = new SoftBodyBuildRequest { PresetName = presetName, Quality = quality, Mode = mode, OutputFolder = folder };
            return Build(mesh, null, request, null, out report);
        }
    }
}
