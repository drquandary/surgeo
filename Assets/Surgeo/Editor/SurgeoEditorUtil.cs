using System;
using System.IO;
using UnityEditor;
using UnityEditor.SceneManagement;
using UnityEngine;
using Surgeo.Core.Deformable;
using Surgeo.Runtime;

namespace Surgeo.Editor
{
    /// <summary>
    /// Helpers shared by the inspector, the builder window, the validator, the importer and the scene builders:
    /// asset folders, saving generated assets next to their scene or prefab, default render materials, layers.
    /// Everything here is editor only; nothing knows about anatomy.
    /// </summary>
    public static class SurgeoEditorUtil
    {
        public const string GeneratedFolderName = "SurgeoGenerated";
        public const string DefaultGeneratedFolder = "Assets/Surgeo/Generated";
        public const string UrpLitShader = "Universal Render Pipeline/Lit";

        /// <summary>Creates every missing folder of an "Assets/..." path through the AssetDatabase.</summary>
        public static void EnsureFolder(string assetFolder)
        {
            if (string.IsNullOrEmpty(assetFolder)) return;
            assetFolder = assetFolder.Replace('\\', '/').TrimEnd('/');
            if (AssetDatabase.IsValidFolder(assetFolder)) return;
            string[] parts = assetFolder.Split('/');
            if (parts.Length == 0 || parts[0] != "Assets")
            {
                Directory.CreateDirectory(assetFolder);
                AssetDatabase.Refresh();
                return;
            }
            string current = parts[0];
            for (int i = 1; i < parts.Length; i++)
            {
                string next = current + "/" + parts[i];
                if (!AssetDatabase.IsValidFolder(next)) AssetDatabase.CreateFolder(current, parts[i]);
                current = next;
            }
        }

        /// <summary>Folder of the scene or prefab that owns the object, or "Assets" for objects in an unsaved scene.</summary>
        public static string OwnerFolder(Component component)
        {
            string path = null;
            if (component != null)
            {
                var stage = PrefabStageUtility.GetPrefabStage(component.gameObject);
                if (stage != null) path = stage.assetPath;
                else if (PrefabUtility.IsPartOfPrefabAsset(component)) path = AssetDatabase.GetAssetPath(component);
                else if (component.gameObject.scene.IsValid()) path = component.gameObject.scene.path;
            }
            if (string.IsNullOrEmpty(path)) return "Assets";
            string dir = Path.GetDirectoryName(path);
            return string.IsNullOrEmpty(dir) ? "Assets" : dir.Replace('\\', '/');
        }

        /// <summary>"&lt;owner folder&gt;/SurgeoGenerated" for a component.</summary>
        public static string GeneratedFolderFor(Component component) => OwnerFolder(component) + "/" + GeneratedFolderName;

        /// <summary>Strips characters that are not valid in asset file names.</summary>
        public static string SafeName(string name)
        {
            if (string.IsNullOrEmpty(name)) return "SoftBody";
            char[] chars = name.ToCharArray();
            char[] invalid = Path.GetInvalidFileNameChars();
            for (int i = 0; i < chars.Length; i++)
            {
                if (Array.IndexOf(invalid, chars[i]) >= 0 || chars[i] == '/' || chars[i] == '\\' || chars[i] == ' ') chars[i] = '_';
            }
            return new string(chars);
        }

        /// <summary>The mesh the pipeline would use: SourceMesh, else the MeshFilter mesh.</summary>
        public static Mesh SourceMeshOf(SoftBodyObject body)
        {
            if (body == null) return null;
            if (body.SourceMesh != null) return body.SourceMesh;
            var filter = body.GetComponent<MeshFilter>();
            return filter != null ? filter.sharedMesh : null;
        }

        /// <summary>The settings Generate would use (the object's quality, resolution, mode, roles and particle cap).</summary>
        public static BuildSettings EffectiveBuildSettings(SoftBodyObject body)
        {
            return body != null ? body.BuildSettingsForGeneration() : new BuildSettings();
        }

        /// <summary>
        /// Persists the generated SoftBodyAsset of a body as "&lt;folder&gt;/&lt;name&gt;_SoftBody.asset". An in memory asset
        /// becomes a new asset file (or replaces the data of an existing file at that path so references stay valid);
        /// an asset that already lives in the project is simply saved. A render mesh that is not an asset (procedural
        /// meshes) is saved next to it as "&lt;name&gt;_RenderMesh.asset". Returns the asset path or null.
        /// </summary>
        public static string SaveBodyAsset(SoftBodyObject body, string folder, string baseName = null)
        {
            if (body == null || body.Asset == null) return null;
            EnsureFolder(folder);
            string name = SafeName(string.IsNullOrEmpty(baseName) ? body.gameObject.name : baseName);
            string assetPath = folder + "/" + name + "_SoftBody.asset";
            SoftBodyAsset fresh = body.Asset;

            if (AssetDatabase.Contains(fresh))
            {
                EditorUtility.SetDirty(fresh);
                assetPath = AssetDatabase.GetAssetPath(fresh);
            }
            else
            {
                var existing = AssetDatabase.LoadAssetAtPath<SoftBodyAsset>(assetPath);
                if (existing != null)
                {
                    CopyAssetInto(fresh, existing);
                    body.Asset = existing;
                    EditorUtility.SetDirty(existing);
                    UnityEngine.Object.DestroyImmediate(fresh);
                }
                else
                {
                    fresh.name = name + "_SoftBody";
                    AssetDatabase.CreateAsset(fresh, assetPath);
                }
            }

            var filter = body.GetComponent<MeshFilter>();
            Mesh renderMesh = filter != null ? filter.sharedMesh : null;
            if (renderMesh != null && !AssetDatabase.Contains(renderMesh))
            {
                string meshPath = folder + "/" + name + "_RenderMesh.asset";
                if (AssetDatabase.LoadAssetAtPath<Mesh>(meshPath) != null) AssetDatabase.DeleteAsset(meshPath);
                renderMesh.name = name + "_RenderMesh";
                AssetDatabase.CreateAsset(renderMesh, meshPath);
            }
            if (body.SourceMesh != null && !AssetDatabase.Contains(body.SourceMesh))
            {
                string meshPath = folder + "/" + name + "_SourceMesh.asset";
                if (AssetDatabase.LoadAssetAtPath<Mesh>(meshPath) != null) AssetDatabase.DeleteAsset(meshPath);
                body.SourceMesh.name = name + "_SourceMesh";
                AssetDatabase.CreateAsset(body.SourceMesh, meshPath);
            }

            AssetDatabase.SaveAssets();
            MarkDirty(body);
            return assetPath;
        }

        /// <summary>Copies the built data and the inspector summary fields from one SoftBodyAsset to another.</summary>
        public static void CopyAssetInto(SoftBodyAsset source, SoftBodyAsset destination)
        {
            if (source == null || destination == null) return;
            destination.SetData(source.HasData ? source.Data : null);
            destination.SourceName = source.SourceName;
            destination.Mode = source.Mode;
            destination.ParticleCount = source.ParticleCount;
            destination.SurfaceTriangleCount = source.SurfaceTriangleCount;
            destination.RenderVertexCount = source.RenderVertexCount;
            destination.ReportSummary = source.ReportSummary;
            destination.EstimatedQuestCostMs = source.EstimatedQuestCostMs;
        }

        /// <summary>Marks the component and its owning scene or prefab dirty so the change is saved.</summary>
        public static void MarkDirty(Component component)
        {
            if (component == null) return;
            EditorUtility.SetDirty(component);
            if (Application.isPlaying) return;
            if (PrefabUtility.IsPartOfPrefabInstance(component)) PrefabUtility.RecordPrefabInstancePropertyModifications(component);
            var scene = component.gameObject.scene;
            if (scene.IsValid() && scene.isLoaded) EditorSceneManager.MarkSceneDirty(scene);
        }

        /// <summary>Shader.Find("Universal Render Pipeline/Lit"), falling back to Standard, then to any shader Unity offers.</summary>
        public static Shader DefaultLitShader()
        {
            // On the PC ray tracing path (HDRP active) new materials use HDRP Lit (same _BaseColor, _Metallic, _Smoothness).
            if (Rendering.SurgeoHdrpSetup.IsActive) { Shader hd = Shader.Find("HDRP/Lit"); if (hd != null) return hd; }
            Shader shader = Shader.Find(UrpLitShader);
            if (shader == null) shader = Shader.Find("Standard");
            if (shader == null) shader = Shader.Find("Diffuse");
            return shader;
        }

        /// <summary>A URP Lit material (Standard when URP is not installed), optionally saved as an asset (an existing asset at the path is reused).</summary>
        public static Material CreateDefaultMaterial(string name, Color color, string saveFolder = null)
        {
            if (!string.IsNullOrEmpty(saveFolder))
            {
                string existingPath = saveFolder + "/" + SafeName(name) + ".mat";
                var existing = AssetDatabase.LoadAssetAtPath<Material>(existingPath);
                if (existing != null) return existing;
            }
            var material = new Material(DefaultLitShader()) { name = name };
            if (material.HasProperty("_BaseColor")) material.SetColor("_BaseColor", color);
            if (material.HasProperty("_Color")) material.SetColor("_Color", color);
            if (!string.IsNullOrEmpty(saveFolder))
            {
                EnsureFolder(saveFolder);
                AssetDatabase.CreateAsset(material, saveFolder + "/" + SafeName(name) + ".mat");
            }
            return material;
        }

        /// <summary>Saves a mesh as an asset (replacing an older one at the same path) and returns the persisted mesh.</summary>
        public static Mesh SaveMeshAsset(Mesh mesh, string folder, string name)
        {
            if (mesh == null) return null;
            EnsureFolder(folder);
            string path = folder + "/" + SafeName(name) + ".asset";
            if (AssetDatabase.LoadAssetAtPath<Mesh>(path) != null) AssetDatabase.DeleteAsset(path);
            mesh.name = name;
            AssetDatabase.CreateAsset(mesh, path);
            return mesh;
        }

        /// <summary>Sets the layer of a GameObject and all its children (ignored when the layer index is invalid).</summary>
        public static void SetLayerRecursively(GameObject go, int layer)
        {
            if (go == null || layer < 0 || layer > 31) return;
            go.layer = layer;
            foreach (Transform child in go.transform) SetLayerRecursively(child.gameObject, layer);
        }

        /// <summary>Layer index by name, or the Default layer (0) with a console warning when the project lacks it.</summary>
        public static int LayerOrDefault(string layerName)
        {
            int layer = LayerMask.NameToLayer(layerName);
            if (layer < 0)
            {
                Debug.LogWarning("Surgeo: layer '" + layerName + "' is missing; run Surgeo/Setup Project. Using Default.");
                return 0;
            }
            return layer;
        }

        /// <summary>Finds a type by full name in every loaded assembly (null when the package that defines it is absent).</summary>
        public static Type FindType(string fullTypeName)
        {
            foreach (var assembly in AppDomain.CurrentDomain.GetAssemblies())
            {
                Type type = null;
                try { type = assembly.GetType(fullTypeName, false); } catch (Exception) { type = null; }
                if (type != null) return type;
            }
            return null;
        }

        /// <summary>
        /// Adds a component by fully qualified type name through ObjectFactory (so its Reset defaults apply) when the type
        /// exists in a loaded assembly. Returns the existing or new component, or null when the type is unknown.
        /// </summary>
        public static Component TryAddComponentByName(GameObject go, string fullTypeName)
        {
            if (go == null) return null;
            Type type = FindType(fullTypeName);
            if (type == null || !typeof(Component).IsAssignableFrom(type)) return null;
            var existing = go.GetComponent(type);
            if (existing != null) return existing;
            try { return ObjectFactory.AddComponent(go, type); }
            catch (Exception) { return go.AddComponent(type); }
        }

        /// <summary>Sets a serialized object reference on a component by property name; false when the property does not exist.</summary>
        public static bool SetObjectProperty(Component component, string propertyName, UnityEngine.Object value)
        {
            if (component == null) return false;
            var so = new SerializedObject(component);
            var property = so.FindProperty(propertyName);
            if (property == null) return false;
            property.objectReferenceValue = value;
            so.ApplyModifiedPropertiesWithoutUndo();
            return true;
        }

        /// <summary>Repository root: the parent of the Assets folder.</summary>
        public static string RepoRoot() => Path.GetFullPath(Path.Combine(Application.dataPath, ".."));

        /// <summary>Colour for a per frame cost: green below 4 ms, yellow up to 8 ms, red above the 8 ms budget.</summary>
        public static Color CostColor(float ms) => ms > 8f ? new Color(1f, 0.45f, 0.4f) : (ms > 4f ? new Color(1f, 0.85f, 0.4f) : new Color(0.6f, 1f, 0.6f));

        /// <summary>Draws a label with the cost colour and a note when the cost is above the 8 ms Quest budget.</summary>
        public static void DrawCostLabel(string label, float ms)
        {
            Color previous = GUI.color;
            GUI.color = CostColor(ms);
            string text = ms.ToString("0.00") + " ms per frame" + (ms > 8f ? "  (above the 8 ms Quest budget)" : "");
            EditorGUILayout.LabelField(label, text);
            GUI.color = previous;
        }

        /// <summary>Text area inside a scroll view with a fixed height range, for reports.</summary>
        public static void DrawScrollableText(ref Vector2 scroll, string text, float minHeight = 60f, float maxHeight = 240f)
        {
            scroll = EditorGUILayout.BeginScrollView(scroll, GUILayout.MinHeight(minHeight), GUILayout.MaxHeight(maxHeight));
            EditorGUILayout.TextArea(text ?? "", EditorStyles.helpBox);
            EditorGUILayout.EndScrollView();
        }
    }
}
