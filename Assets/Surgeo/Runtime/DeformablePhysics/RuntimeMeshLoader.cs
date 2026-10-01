using System;
using Surgeo.Core.Deformable;
using Surgeo.Core.Geometry;
using Surgeo.Core.IO;
using UnityEngine;

namespace Surgeo.Runtime
{
    /// <summary>
    /// Physicalizes a mesh at runtime: creates a GameObject with MeshFilter, MeshRenderer, SoftBodyObject and
    /// CuttableObject, runs the build pipeline and activates it (Awake then builds the live state). Sources: any
    /// UnityEngine.Mesh (from a MeshFilter, an addressable, or a GLB imported by glTFast: pass the meshes it created)
    /// or OBJ text parsed by the Core ObjIO. GLB loading itself is not wrapped here: the Runtime assembly does not
    /// reference the glTFast assembly, so callers import with glTFast and hand the resulting Mesh to CreateFromMesh.
    /// Generation is synchronous and may take tens to hundreds of milliseconds for large meshes.
    /// </summary>
    public static class RuntimeMeshLoader
    {
        public static SoftBodyObject CreateFromMesh(Mesh mesh, Material renderMaterial, MaterialPresetData material, BuildSettings settings, Transform parent = null)
        {
            return CreateFromMesh(mesh, renderMaterial, material, settings, parent, out _);
        }

        public static SoftBodyObject CreateFromMesh(Mesh mesh, Material renderMaterial, MaterialPresetData material, BuildSettings settings, Transform parent, out BuildReport report)
        {
            if (mesh == null) throw new ArgumentNullException(nameof(mesh));
            settings ??= new BuildSettings();
            material ??= MaterialPresetData.GenericSoft();
            var go = new GameObject(mesh.name ?? "SoftBody");
            go.SetActive(false);
            if (parent != null) go.transform.SetParent(parent, false);
            var filter = go.AddComponent<MeshFilter>();
            filter.sharedMesh = mesh;
            var renderer = go.AddComponent<MeshRenderer>();
            if (renderMaterial != null)
            {
                int slots = Mathf.Max(1, mesh.subMeshCount);
                var mats = new Material[slots];
                for (int i = 0; i < slots; i++) mats[i] = renderMaterial;
                renderer.sharedMaterials = mats;
            }
            var body = go.AddComponent<SoftBodyObject>();
            body.SourceMesh = mesh;
            body.Mode = settings.Mode;
            body.Quality = settings.Quality;
            body.Resolution = ResolutionPreset.Custom;
            body.BuildSettings = settings.Clone();
            body.SubMeshRoles = settings.SubMeshRoles;
            body.MaxParticles = settings.MaxParticles;
            body.MaterialPreset = SoftBodyMaterialPreset.CreateFrom(material);
            go.AddComponent<CuttableObject>();
            report = body.Generate(mesh);
            if (!report.Success) Debug.LogWarning("Surgeo: runtime generation of '" + go.name + "' reported problems:\n" + report.Summary(), go);
            go.SetActive(true);
            return body;
        }

        public static SoftBodyObject CreateFromObjText(string objText, Material renderMaterial, MaterialPresetData material, BuildSettings settings, Transform parent = null)
        {
            return CreateFromObjText(objText, renderMaterial, material, settings, parent, out _);
        }

        public static SoftBodyObject CreateFromObjText(string objText, Material renderMaterial, MaterialPresetData material, BuildSettings settings, Transform parent, out BuildReport report)
        {
            if (string.IsNullOrEmpty(objText)) throw new ArgumentException("empty OBJ text", nameof(objText));
            MeshData data = ObjIO.ParseText(objText, "obj");
            Mesh mesh = CoreConvert.ToUnityMesh(data);
            return CreateFromMesh(mesh, renderMaterial, material, settings, parent, out report);
        }

        /// <summary>Physicalizes an existing MeshFilter in place (adds SoftBodyObject and CuttableObject, keeps the renderer).</summary>
        public static SoftBodyObject PhysicalizeInPlace(MeshFilter filter, MaterialPresetData material, BuildSettings settings, out BuildReport report)
        {
            if (filter == null) throw new ArgumentNullException(nameof(filter));
            settings ??= new BuildSettings();
            material ??= MaterialPresetData.GenericSoft();
            var go = filter.gameObject;
            if (go.GetComponent<MeshRenderer>() == null) go.AddComponent<MeshRenderer>();
            var body = go.GetComponent<SoftBodyObject>();
            if (body == null) body = go.AddComponent<SoftBodyObject>();
            body.SourceMesh = filter.sharedMesh;
            body.Mode = settings.Mode;
            body.Quality = settings.Quality;
            body.Resolution = ResolutionPreset.Custom;
            body.BuildSettings = settings.Clone();
            body.SubMeshRoles = settings.SubMeshRoles;
            body.MaxParticles = settings.MaxParticles;
            body.MaterialPreset = SoftBodyMaterialPreset.CreateFrom(material);
            if (go.GetComponent<CuttableObject>() == null) go.AddComponent<CuttableObject>();
            report = body.Generate(filter.sharedMesh);
            return body;
        }
    }
}
