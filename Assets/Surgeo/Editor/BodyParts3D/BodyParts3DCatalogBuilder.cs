using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using UnityEditor;
using UnityEngine;
using UnityEngine.Rendering;
using Surgeo.Core;
using Surgeo.Core.Geometry;
using Surgeo.Core.IO;
using Surgeo.Editor.Rendering;
using Surgeo.Runtime;

namespace Surgeo.Editor.BodyParts3D
{
    /// <summary>
    /// Builds the BodyPartCatalog asset from a BodyParts3D 4.0 folder (default SampleModels/BodyParts3D/BP3D_4.0):
    /// one entry per IS-A element file with name, side, tissue look, physics preset and bounds, the Surgeo/Tissue
    /// material of every look, and a report (BodyPartCatalog.tsv). Meshes are imported on demand (the part browser,
    /// the overview scene) or all at once, one mesh asset per part in Generated/BodyParts3D/Meshes, converted to the
    /// catalog frame (see BodyPartCatalog). The OBJ folder stays outside Assets, so Unity does not import 2,234 models
    /// by itself.
    /// Batch mode: -executeMethod Surgeo.Editor.BodyParts3D.BodyParts3DCatalogBuilder.BuildFromCommandLine
    ///   [-surgeo-bp3d-root PATH] [-surgeo-bp3d-meshes all]
    /// </summary>
    public static class BodyParts3DCatalogBuilder
    {
        public const string Folder = "Assets/Surgeo/Generated/BodyParts3D";
        public const string CatalogPath = Folder + "/BodyPartCatalog.asset";
        public const string MeshFolder = Folder + "/Meshes";
        public const string ReportPath = Folder + "/BodyPartCatalog.tsv";

        public static string DefaultRoot() => Path.Combine(SurgeoEditorUtil.RepoRoot(), "SampleModels", "BodyParts3D", "BP3D_4.0");

        [MenuItem("Surgeo/BodyParts3D/Build Catalog", priority = 70)]
        public static void BuildMenu()
        {
            string root = DefaultRoot();
            if (!Directory.Exists(Path.Combine(root, BodyParts3DIndex.IsaFolder)))
            {
                root = EditorUtility.OpenFolderPanel("BodyParts3D 4.0 folder (with isa_BP3D_4.0_obj_99)", SurgeoEditorUtil.RepoRoot(), "");
                if (string.IsNullOrEmpty(root)) return;
            }
            try { BuildCatalog(root, false); }
            finally { EditorUtility.ClearProgressBar(); }
        }

        [MenuItem("Surgeo/BodyParts3D/Import All Meshes", priority = 71)]
        public static void ImportAllMenu()
        {
            if (!EditorUtility.DisplayDialog("Surgeo", "Import all 2,234 BodyParts3D meshes into the project? This reads about 460 MB of OBJ files and writes one mesh asset per part.", "Import", "Cancel")) return;
            try { BuildCatalog(DefaultRootOrCatalogRoot(), true); }
            finally { EditorUtility.ClearProgressBar(); }
        }

        public static void BuildFromCommandLine()
        {
            int code = 1;
            try
            {
                string root = SurgeoCommandLine.RawValue("-surgeo-bp3d-root");
                if (string.IsNullOrEmpty(root)) root = DefaultRoot();
                bool all = SurgeoCommandLine.Value("-surgeo-bp3d-meshes") == "all";
                BodyPartCatalog catalog = BuildCatalog(root, all);
                code = catalog != null && catalog.Count > 0 ? 0 : 1;
            }
            catch (Exception e) { Debug.LogException(e); }
            EditorApplication.Exit(code);
        }

        static string DefaultRootOrCatalogRoot()
        {
            BodyPartCatalog c = Load();
            return c != null && !string.IsNullOrEmpty(c.SourceFolder) && Directory.Exists(c.SourceFolder) ? c.SourceFolder : DefaultRoot();
        }

        /// <summary>The OBJ folder of a catalog: the one it was built from when it still exists, else the default.</summary>
        public static string RootOf(BodyPartCatalog catalog)
            => catalog != null && !string.IsNullOrEmpty(catalog.SourceFolder) && Directory.Exists(catalog.SourceFolder) ? catalog.SourceFolder : DefaultRoot();

        /// <summary>The catalog asset (null when it has not been built).</summary>
        public static BodyPartCatalog Load() => AssetDatabase.LoadAssetAtPath<BodyPartCatalog>(CatalogPath);

        /// <summary>Creates or updates the catalog. Mesh references of parts that still exist are kept.</summary>
        public static BodyPartCatalog BuildCatalog(string root, bool importAllMeshes)
        {
            var start = DateTime.Now;
            List<BodyPartRecord> records = BodyParts3DIndex.Build(root, null,
                (done, total) => { if (done % 50 == 0) EditorUtility.DisplayProgressBar("Surgeo", "Reading BodyParts3D headers (" + done + " of " + total + ")", 0.3f * done / total); });
            SurgeoRenderingSetup.EnsureReady();
            TissueMaterialLibrary.EnsureAll();

            SurgeoEditorUtil.EnsureFolder(Folder);
            var catalog = Load();
            if (catalog == null)
            {
                catalog = ScriptableObject.CreateInstance<BodyPartCatalog>();
                AssetDatabase.CreateAsset(catalog, CatalogPath);
            }
            var oldMeshes = new Dictionary<string, Mesh>(StringComparer.OrdinalIgnoreCase);
            foreach (BodyPartEntry old in catalog.Parts) if (old != null && old.Mesh != null) oldMeshes[old.Id] = old.Mesh;

            catalog.Parts.Clear();
            foreach (BodyPartRecord r in records)
            {
                Vector3 a = BodyPartCatalog.SourceToCatalog(new Vector3(r.MinX, r.MinY, r.MinZ));
                Vector3 b = BodyPartCatalog.SourceToCatalog(new Vector3(r.MaxX, r.MaxY, r.MaxZ));
                var bounds = new Bounds((a + b) * 0.5f, Vector3.zero);
                bounds.Encapsulate(a); bounds.Encapsulate(b);
                oldMeshes.TryGetValue(r.Id, out Mesh mesh);
                if (mesh == null) mesh = AssetDatabase.LoadAssetAtPath<Mesh>(MeshPath(r.Id));
                catalog.Parts.Add(new BodyPartEntry
                {
                    Id = r.Id, ConceptId = r.ConceptId, Name = r.Name, Side = (BodyPartSide)(int)r.Side, Look = r.Look, LookRule = r.Rule,
                    PhysicsPreset = r.PhysicsPreset, Rigid = r.Rigid, InPartOf = r.InPartOf, Bounds = bounds, VolumeCm3 = r.VolumeCm3,
                    SourceFile = r.RelativePath, Mesh = mesh
                });
            }
            catalog.Materials.Clear();
            foreach (string look in TissueMaterialLibrary.LookNames)
                catalog.Materials.Add(new BodyPartCatalog.LookMaterial { Look = look, Material = TissueMaterialLibrary.ForTissue(look) });
            catalog.Source = "BodyParts3D 4.0, IS-A tree, polygon reduction 99 %. " + BodyPartCatalog.Attribution + ".";
            catalog.SourceFolder = root.Replace('\\', '/');
            catalog.InvalidateLookup();
            EditorUtility.SetDirty(catalog);

            File.WriteAllText(Path.Combine(SurgeoEditorUtil.RepoRoot(), ReportPath), BodyParts3DIndex.ToTsv(records));
            AssetDatabase.ImportAsset(ReportPath);
            string summary = BodyParts3DIndex.Summary(records);

            if (importAllMeshes) ImportMeshes(catalog, root, catalog.Parts);
            AssetDatabase.SaveAssets();
            int withMesh = catalog.Parts.Count(p => p.Mesh != null);
            Debug.Log("Surgeo: BodyParts3D catalog " + CatalogPath + ": " + catalog.Count + " parts, " + withMesh + " with meshes, " + (DateTime.Now - start).TotalSeconds.ToString("0.0") + " s. Report " + ReportPath + ".\n" + summary);
            return catalog;
        }

        public static string MeshPath(string id) => MeshFolder + "/" + SurgeoEditorUtil.SafeName(id) + ".asset";

        /// <summary>Imports the meshes of the given parts that have none yet (reads the OBJ, converts to the catalog frame). Returns how many were imported.</summary>
        public static int ImportMeshes(BodyPartCatalog catalog, string root, IList<BodyPartEntry> parts)
        {
            if (catalog == null || parts == null) return 0;
            if (string.IsNullOrEmpty(root)) root = RootOf(catalog);
            SurgeoEditorUtil.EnsureFolder(MeshFolder);
            int imported = 0, failed = 0;
            long vertices = 0, triangles = 0;
            var todo = parts.Where(p => p != null && p.Mesh == null).ToList();
            AssetDatabase.StartAssetEditing();
            try
            {
                for (int i = 0; i < todo.Count; i++)
                {
                    BodyPartEntry part = todo[i];
                    if (i % 20 == 0) EditorUtility.DisplayProgressBar("Surgeo", "Importing BodyParts3D meshes (" + i + " of " + todo.Count + ")", 0.3f + 0.7f * i / Math.Max(1, todo.Count));
                    string path = Path.Combine(root, part.SourceFile);
                    try
                    {
                        MeshData data = ObjIO.Load(path);
                        Mesh mesh = ToCatalogMesh(data, part.Id);
                        string assetPath = MeshPath(part.Id);
                        if (AssetDatabase.LoadAssetAtPath<Mesh>(assetPath) != null) AssetDatabase.DeleteAsset(assetPath);
                        AssetDatabase.CreateAsset(mesh, assetPath);
                        part.Mesh = mesh;
                        vertices += mesh.vertexCount;
                        triangles += data.Triangles.Length / 3;
                        imported++;
                    }
                    catch (Exception e)
                    {
                        failed++;
                        Debug.LogWarning("Surgeo: could not import " + part.Id + " (" + path + "): " + e.Message);
                    }
                }
            }
            finally
            {
                AssetDatabase.StopAssetEditing();
                EditorUtility.ClearProgressBar();
            }
            EditorUtility.SetDirty(catalog);
            AssetDatabase.SaveAssets();
            // Assets created inside StartAssetEditing are imported at StopAssetEditing: reload the references.
            foreach (BodyPartEntry part in todo)
                if (part.Mesh == null || !AssetDatabase.Contains(part.Mesh)) part.Mesh = AssetDatabase.LoadAssetAtPath<Mesh>(MeshPath(part.Id));
            EditorUtility.SetDirty(catalog);
            AssetDatabase.SaveAssets();
            if (imported > 0 || failed > 0)
                Debug.Log("Surgeo: imported " + imported + " BodyParts3D meshes (" + vertices + " vertices, " + triangles + " triangles)" + (failed > 0 ? ", " + failed + " failed" : "") + ".");
            return imported;
        }

        /// <summary>
        /// BodyParts3D mesh data (millimetres, x left, y posterior, z up, right handed) to a Unity mesh in the catalog
        /// frame (metres, X left, Y up, Z posterior). Swapping y and z changes handedness, so the triangle order is
        /// reversed as well; the shape is not mirrored and the faces stay outward.
        /// </summary>
        public static Mesh ToCatalogMesh(MeshData data, string name)
        {
            int n = data.Positions.Length;
            var vertices = new Vector3[n];
            for (int i = 0; i < n; i++) vertices[i] = BodyPartCatalog.SourceToCatalog(new Vector3(data.Positions[i].x, data.Positions[i].y, data.Positions[i].z));
            var mesh = new Mesh { name = name };
            if (n > 65535) mesh.indexFormat = IndexFormat.UInt32;
            mesh.SetVertices(vertices);
            if (data.HasNormals)
            {
                var normals = new Vector3[n];
                for (int i = 0; i < n; i++) { Vec3 v = data.Normals[i]; normals[i] = new Vector3(v.x, v.z, v.y).normalized; }
                mesh.SetNormals(normals);
            }
            int[] tris = new int[data.Triangles.Length];
            for (int t = 0; t + 2 < tris.Length; t += 3)
            {
                tris[t] = data.Triangles[t];
                tris[t + 1] = data.Triangles[t + 2];
                tris[t + 2] = data.Triangles[t + 1];
            }
            mesh.SetTriangles(tris, 0, true);
            if (!data.HasNormals) mesh.RecalculateNormals();
            mesh.RecalculateBounds();
            return mesh;
        }
    }
}
