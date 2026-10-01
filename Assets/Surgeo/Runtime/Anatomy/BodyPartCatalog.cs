using System;
using System.Collections.Generic;
using UnityEngine;

namespace Surgeo.Runtime
{
    public enum BodyPartSide { Midline, Left, Right }

    /// <summary>One anatomical part of the catalog (one BodyParts3D element file).</summary>
    [Serializable]
    public sealed class BodyPartEntry
    {
        [Tooltip("Element file id, e.g. FJ3147 (right kidney). Mirrored copies end in M.")]
        public string Id;
        [Tooltip("FMA concept id of the part.")]
        public string ConceptId;
        public string Name;
        [Tooltip("Side from the part's position (+x of the source data is the patient's left); from the name only for parts on the midline.")]
        public BodyPartSide Side;
        [Tooltip("Surgeo/Tissue material look (TissueMaterialLibrary.LookNames).")]
        public string Look;
        [Tooltip("Classifier rule that chose the look (for review).")]
        public string LookRule;
        [Tooltip("Soft body material preset when the part is simulated.")]
        public string PhysicsPreset;
        public bool Rigid;
        [Tooltip("Also in the BodyParts3D PART-OF tree.")]
        public bool InPartOf;
        [Tooltip("Bounds in the catalog frame (metres).")]
        public Bounds Bounds;
        public float VolumeCm3;
        [Tooltip("Source OBJ, relative to the BodyParts3D folder.")]
        public string SourceFile;
        [Tooltip("Imported mesh in the catalog frame (null until imported).")]
        public Mesh Mesh;
    }

    /// <summary>
    /// Index of BodyParts3D anatomy (2,234 parts of an adult male body) with a tissue material per part, so a scene or
    /// a scenario can load parts by element file id (FJ number) or search them by name. Built by Surgeo > BodyParts3D >
    /// Build Catalog from the OBJ files in SampleModels/BodyParts3D/BP3D_4.0.
    ///
    /// Catalog frame (Unity, metres): X = patient's left, Y = up, Z = posterior; the patient stands with the feet near
    /// Y = 0 and faces -Z, so a camera at -Z looking along +Z sees the front and the patient's right on the left of the
    /// picture. This is the BodyParts3D frame (x left, y posterior, z superior, millimetres, right handed) turned into
    /// Unity's left handed axes without mirroring (y and z swapped, triangle order reversed), so left and right are the
    /// anatomical left and right.
    /// </summary>
    [CreateAssetMenu(menuName = "Surgeo/Body Part Catalog", fileName = "BodyPartCatalog")]
    public sealed class BodyPartCatalog : ScriptableObject
    {
        [Serializable]
        public struct LookMaterial
        {
            public string Look;
            public Material Material;
        }

        public const string Attribution = "BodyParts3D, (c) The Database Center for Life Science licensed under CC Attribution 4.0 International";

        [TextArea] public string Source = "BodyParts3D 4.0, IS-A tree, polygon reduction 99 %";
        [Tooltip("Folder the catalog was built from (editor only: meshes are imported from here).")]
        public string SourceFolder;
        public List<BodyPartEntry> Parts = new List<BodyPartEntry>();
        public List<LookMaterial> Materials = new List<LookMaterial>();

        Dictionary<string, int> _byId;

        /// <summary>BodyParts3D millimetres (x left, y posterior, z up) to the catalog frame (metres).</summary>
        public static Vector3 SourceToCatalog(Vector3 millimetres) => new Vector3(millimetres.x, millimetres.z, millimetres.y) * 0.001f;

        public int Count => Parts.Count;

        public void InvalidateLookup() => _byId = null;

        /// <summary>The part with an element file id (case insensitive, "FJ3147" or "fj3147"), or null.</summary>
        public BodyPartEntry Find(string id)
        {
            if (string.IsNullOrEmpty(id)) return null;
            if (_byId == null || _byId.Count != Parts.Count)
            {
                _byId = new Dictionary<string, int>(Parts.Count, StringComparer.OrdinalIgnoreCase);
                for (int i = 0; i < Parts.Count; i++) if (Parts[i] != null && !string.IsNullOrEmpty(Parts[i].Id)) _byId[Parts[i].Id] = i;
            }
            return _byId.TryGetValue(id.Trim(), out int index) ? Parts[index] : null;
        }

        /// <summary>Parts whose name or id contains every word of the query (case insensitive), up to max results.</summary>
        public List<BodyPartEntry> Search(string query, int max = 200)
        {
            var result = new List<BodyPartEntry>();
            string[] words = (query ?? "").ToLowerInvariant().Split(new[] { ' ' }, StringSplitOptions.RemoveEmptyEntries);
            foreach (BodyPartEntry p in Parts)
            {
                if (p == null) continue;
                string hay = ((p.Name ?? "") + " " + p.Id + " " + p.Look).ToLowerInvariant();
                bool all = true;
                foreach (string w in words) if (!hay.Contains(w)) { all = false; break; }
                if (!all) continue;
                result.Add(p);
                if (result.Count >= max) break;
            }
            return result;
        }

        /// <summary>The material of a look (null when the catalog has none for it).</summary>
        public Material MaterialFor(string look)
        {
            foreach (LookMaterial m in Materials) if (m.Look == look) return m.Material;
            return null;
        }

        /// <summary>
        /// A visual (no physics) GameObject for a part at its place in the body, under parent (its local space is the
        /// catalog frame). Null when the part is unknown or its mesh has not been imported.
        /// </summary>
        public GameObject Instantiate(string id, Transform parent = null)
        {
            BodyPartEntry part = Find(id);
            if (part == null || part.Mesh == null) return null;
            var go = new GameObject(part.Id + " " + part.Name);
            go.transform.SetParent(parent, false);
            go.AddComponent<MeshFilter>().sharedMesh = part.Mesh;
            var renderer = go.AddComponent<MeshRenderer>();
            Material material = MaterialFor(part.Look);
            if (material != null) renderer.sharedMaterial = material;
            return go;
        }
    }
}
