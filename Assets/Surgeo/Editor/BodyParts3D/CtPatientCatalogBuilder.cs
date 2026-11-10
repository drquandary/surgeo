using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using UnityEditor;
using UnityEngine;
using Surgeo.Core.Anatomy;
using Surgeo.Core.IO;
using Surgeo.Runtime;

namespace Surgeo.Editor.BodyParts3D
{
    /// <summary>
    /// Which patient the full body scene builders put on the table: the BodyParts3D body (default) or a CT patient,
    /// a case folder written by Tools/CtPatient/ct_case_to_surgeo.py (organ surfaces from a CT scan in the BodyParts3D
    /// frame). For a CT patient the builders get a patient catalog (<see cref="CtPatientCatalogBuilder"/>): the
    /// BodyParts3D catalog with the CT organs in place of their BodyParts3D parts. Scenes and generated assets of a CT
    /// patient go to their own paths (suffix _CT_case), so the BodyParts3D scenes are never overwritten.
    /// Chosen with Surgeo > Patient, or on the command line with -surgeo-patient CASE_FOLDER (or bp3d).
    /// </summary>
    public static class PatientSource
    {
        const string PrefKey = "Surgeo.PatientCase";

        /// <summary>The CT case folder in use, or null for the BodyParts3D body.</summary>
        public static string CaseFolder
        {
            get
            {
                if (SurgeoCommandLine.Has("-surgeo-patient"))
                {
                    string v = SurgeoCommandLine.RawValue("-surgeo-patient");
                    return string.IsNullOrEmpty(v) || v.Equals("bp3d", StringComparison.OrdinalIgnoreCase) ? null : Path.GetFullPath(v);
                }
                string p = EditorPrefs.GetString(PrefKey, "");
                return p.Length > 0 && Directory.Exists(p) ? p : null;
            }
        }

        /// <summary>A short name of the CT case (its folder's name), or null for the BodyParts3D body.</summary>
        public static string CaseName
        {
            get
            {
                string f = CaseFolder;
                return f == null ? null : SurgeoEditorUtil.SafeName(Path.GetFileName(f.TrimEnd('/', '\\')));
            }
        }

        /// <summary>A scene path for this patient: the BodyParts3D path, or the same with _CT_case before .unity.</summary>
        public static string ScenePath(string bodyParts3DPath)
        {
            string n = CaseName;
            if (n == null) return bodyParts3DPath;
            int dot = bodyParts3DPath.LastIndexOf('.');
            return dot < 0 ? bodyParts3DPath + "_CT_" + n : bodyParts3DPath.Substring(0, dot) + "_CT_" + n + bodyParts3DPath.Substring(dot);
        }

        /// <summary>A generated asset folder for this patient.</summary>
        public static string AssetFolder(string bodyParts3DFolder) => CaseName == null ? bodyParts3DFolder : bodyParts3DFolder + "_CT_" + CaseName;

        /// <summary>The catalog a scene builder places: the BodyParts3D catalog, or this CT patient's catalog built on it.</summary>
        public static BodyPartCatalog SceneCatalog(BodyPartCatalog bodyParts3D)
        {
            string f = CaseFolder;
            if (f == null || bodyParts3D == null) return bodyParts3D;
            BodyPartCatalog patient = CtPatientCatalogBuilder.Build(bodyParts3D, f, false);
            return patient != null ? patient : bodyParts3D;
        }

        [MenuItem("Surgeo/Patient/Use CT Patient...", priority = 60)]
        public static void UseCtMenu()
        {
            string start = Path.Combine(SurgeoEditorUtil.RepoRoot(), "SampleModels", "CtPatients");
            string f = EditorUtility.OpenFolderPanel("CT patient folder (with " + CtPatientCase.FileName + ")", Directory.Exists(start) ? start : SurgeoEditorUtil.RepoRoot(), "");
            if (string.IsNullOrEmpty(f)) return;
            if (!File.Exists(Path.Combine(f, CtPatientCase.FileName)))
            {
                EditorUtility.DisplayDialog("Surgeo", "No " + CtPatientCase.FileName + " in " + f + ". Make one with Tools/CtPatient/ct_case_to_surgeo.py.", "OK");
                return;
            }
            EditorPrefs.SetString(PrefKey, f);
            BodyPartCatalog c = CtPatientCatalogBuilder.Build(BodyParts3DCatalogBuilder.Load(), f, false);
            Debug.Log("Surgeo: patient is now the CT case " + f + (c != null ? " (" + c.Count + " parts)" : " (its catalog could not be built; see the log)") + ". Scene builders write to the _CT_" + CaseName + " paths.");
        }

        [MenuItem("Surgeo/Patient/Use BodyParts3D", priority = 61)]
        public static void UseBodyParts3DMenu()
        {
            EditorPrefs.DeleteKey(PrefKey);
            Debug.Log("Surgeo: patient is the BodyParts3D body.");
        }

        [MenuItem("Surgeo/Patient/Use CT Patient...", true)]
        [MenuItem("Surgeo/Patient/Use BodyParts3D", true)]
        static bool Validate()
        {
            Menu.SetChecked("Surgeo/Patient/Use BodyParts3D", CaseFolder == null);
            Menu.SetChecked("Surgeo/Patient/Use CT Patient...", CaseFolder != null);
            return true;
        }
    }

    /// <summary>
    /// Builds a CT patient's catalog: a copy of the BodyParts3D catalog in which each CT organ takes the place of its
    /// BodyParts3D part (<see cref="CtAnatomyMap"/>): one part keeps its id, look, preset and side with the CT mesh;
    /// several (the liver's segments) become one part CT_layer with their look. With the liver replaced, the
    /// BodyParts3D vessels and ducts inside the liver go too (<see cref="CtAnatomyMap.IsInsideLiver"/>). Layers the
    /// conversion marked not usable keep their BodyParts3D parts. Writes Generated/Patients/CASE/PatientCatalog.asset,
    /// its meshes and PatientCatalog.txt (what was replaced and why).
    /// </summary>
    public static class CtPatientCatalogBuilder
    {
        public const string Folder = "Assets/Surgeo/Generated/Patients";

        public static BodyPartCatalog Build(BodyPartCatalog bodyParts3D, string caseFolder, bool allowUnusable)
        {
            if (bodyParts3D == null || bodyParts3D.Count == 0) { Debug.LogError("Surgeo: a CT patient needs the BodyParts3D catalog (Surgeo > BodyParts3D > Build Catalog)."); return null; }
            CtPatientCase c;
            try { c = CtPatientCase.Load(caseFolder); }
            catch (Exception e) { Debug.LogError("Surgeo: could not read the CT patient " + caseFolder + ": " + e.Message); return null; }

            var notes = new List<string>();
            List<CtAnatomyMap.Replacement> plan = CtAnatomyMap.Plan(c, bodyParts3D.Parts.Where(p => p != null).Select(p => (p.Id, p.Look)).ToList(), allowUnusable, notes);
            var byId = plan.Where(r => r.Removed.Count == 0 && !r.IsNew).ToDictionary(r => r.PartId, StringComparer.OrdinalIgnoreCase);

            string name = SurgeoEditorUtil.SafeName(Path.GetFileName(caseFolder.TrimEnd('/', '\\')));
            string dir = Folder + "/" + name, meshDir = dir + "/Meshes";
            SurgeoEditorUtil.EnsureFolder(meshDir);

            var meshes = new Dictionary<string, Mesh>(StringComparer.OrdinalIgnoreCase);
            foreach (CtAnatomyMap.Replacement r in plan)
            {
                string path = Path.Combine(caseFolder, r.Layer.File);
                try
                {
                    Mesh mesh = BodyParts3DCatalogBuilder.ToCatalogMesh(ObjIO.Load(path), r.PartId);
                    string assetPath = meshDir + "/" + SurgeoEditorUtil.SafeName(r.PartId) + ".asset";
                    if (AssetDatabase.LoadAssetAtPath<Mesh>(assetPath) != null) AssetDatabase.DeleteAsset(assetPath);
                    AssetDatabase.CreateAsset(mesh, assetPath);
                    meshes[r.PartId] = mesh;
                }
                catch (Exception e) { notes.Add(r.Layer.Name + ": could not load " + path + " (" + e.Message + "), BodyParts3D kept"); }
            }

            string catalogPath = dir + "/PatientCatalog.asset";
            if (AssetDatabase.LoadAssetAtPath<BodyPartCatalog>(catalogPath) != null) AssetDatabase.DeleteAsset(catalogPath);
            var cat = ScriptableObject.CreateInstance<BodyPartCatalog>();
            cat.Source = "CT patient " + c.CaseId + " (" + c.Source + ") on " + bodyParts3D.Source;
            cat.SourceFolder = bodyParts3D.SourceFolder;
            cat.Materials = new List<BodyPartCatalog.LookMaterial>(bodyParts3D.Materials);

            // Only organs whose mesh loaded replace anything; with the CT liver in, the vessels inside the BodyParts3D liver go too.
            var removed = new HashSet<string>(plan.Where(r => meshes.ContainsKey(r.PartId)).SelectMany(r => r.Removed), StringComparer.OrdinalIgnoreCase);
            if (meshes.ContainsKey("CT_liver"))
            {
                int n = 0;
                foreach (BodyPartEntry p in bodyParts3D.Parts)
                    if (p != null && CtAnatomyMap.IsInsideLiver(p.Name, p.Look) && removed.Add(p.Id)) n++;
                notes.Add("liver: " + n + " BodyParts3D vessels and ducts inside the liver left out");
            }

            // A whole torso case: the BodyParts3D parts in the CT body go (the CT has the torso), but for the vessels and
            // ducts of the liver's hilum, which move with the CT.
            var shifted = new Dictionary<string, Mesh>(StringComparer.OrdinalIgnoreCase);
            if (!string.IsNullOrEmpty(c.TorsoMask))
            {
                TorsoMask mask = TorsoMask.Read(Path.Combine(caseFolder, c.TorsoMask));
                BodyPartEntry near = string.IsNullOrEmpty(c.KeepNear) ? null : bodyParts3D.Find(c.KeepNear);
                Vector3 nearMm = near != null ? ToMm(near.Bounds.center) : new Vector3(1e9f, 1e9f, 1e9f);
                var d = new Vector3(c.KeepShiftMm.x, c.KeepShiftMm.z, c.KeepShiftMm.y) * 0.001f;   // mm to catalog axes
                int gone = 0, kept = 0;
                foreach (BodyPartEntry p in bodyParts3D.Parts)
                {
                    if (p == null || p.Mesh == null || removed.Contains(p.Id) || byId.ContainsKey(p.Id) || p.Look == "Skin" || p.Look == "Hair") continue;
                    Vector3 mm = ToMm(p.Bounds.center);
                    if (!mask.Inside(mm)) continue;
                    bool hilum = (p.Look == "Bile" || p.Look == "Artery" || p.Look == "Vein") && (mm - nearMm).magnitude <= c.KeepNearMm;
                    if (!hilum) { removed.Add(p.Id); gone++; continue; }
                    Mesh copy = UnityEngine.Object.Instantiate(p.Mesh);
                    Vector3[] v = copy.vertices;
                    for (int i = 0; i < v.Length; i++) v[i] += d;
                    copy.vertices = v; copy.RecalculateBounds();
                    string assetPath = meshDir + "/" + SurgeoEditorUtil.SafeName(p.Id) + "_moved.asset";
                    if (AssetDatabase.LoadAssetAtPath<Mesh>(assetPath) != null) AssetDatabase.DeleteAsset(assetPath);
                    AssetDatabase.CreateAsset(copy, assetPath);
                    shifted[p.Id] = copy; kept++;
                }
                notes.Add("torso: " + gone + " BodyParts3D parts in the CT body left out; " + kept + " hilum vessels and ducts within " + c.KeepNearMm.ToString("0") +
                          " mm of " + c.KeepNear + " kept, moved " + c.KeepShiftMm.x.ToString("0.0") + ", " + c.KeepShiftMm.y.ToString("0.0") + ", " + c.KeepShiftMm.z.ToString("0.0") + " mm with the CT");
            }

            int replaced = 0, left = 0;
            foreach (BodyPartEntry p in bodyParts3D.Parts)
            {
                if (p == null) continue;
                if (removed.Contains(p.Id)) { left++; continue; }
                if (shifted.TryGetValue(p.Id, out Mesh sm)) { BodyPartEntry e = Copy(p); e.Mesh = sm; e.Bounds = sm.bounds; cat.Parts.Add(e); continue; }
                if (byId.TryGetValue(p.Id, out CtAnatomyMap.Replacement r) && meshes.TryGetValue(r.PartId, out Mesh m))
                {
                    cat.Parts.Add(FromCt(p, r, m, caseFolder));
                    replaced++;
                }
                else cat.Parts.Add(Copy(p));
            }
            foreach (CtAnatomyMap.Replacement r in plan.Where(r => r.Removed.Count > 0 || r.IsNew))
            {
                if (!meshes.TryGetValue(r.PartId, out Mesh m)) continue;
                BodyPartEntry template = bodyParts3D.Find(r.TemplateId);
                BodyPartEntry e = FromCt(template, r, m, caseFolder);
                e.Id = r.PartId;
                e.ConceptId = "";
                e.Look = r.Look;
                cat.Parts.Add(e);
                replaced++;
            }
            cat.InvalidateLookup();
            AssetDatabase.CreateAsset(cat, catalogPath);
            AssetDatabase.SaveAssets();

            string log = "CT patient " + c.CaseId + " from " + caseFolder + "\nanchor " + c.AnchorLayer + " onto " + c.AnchorPartId +
                         ", shift " + c.ShiftMm.x.ToString("0.0") + ", " + c.ShiftMm.y.ToString("0.0") + ", " + c.ShiftMm.z.ToString("0.0") + " mm\n" +
                         replaced + " CT organs, " + left + " BodyParts3D parts left out, " + cat.Count + " parts\n" + string.Join("\n", notes) + "\n";
            File.WriteAllText(Path.Combine(SurgeoEditorUtil.RepoRoot(), dir, "PatientCatalog.txt"), log);
            Debug.Log("Surgeo: " + log);
            return cat;
        }

        static BodyPartEntry FromCt(BodyPartEntry template, CtAnatomyMap.Replacement r, Mesh mesh, string caseFolder)
        {
            BodyPartEntry e = Copy(template);
            e.Name = r.Name;
            e.Mesh = mesh;
            e.Bounds = mesh.bounds;
            e.VolumeCm3 = r.Layer.VolumeCm3;
            e.SourceFile = Path.Combine(caseFolder, r.Layer.File).Replace('\\', '/');
            e.LookRule = "ct:" + r.Layer.Name;
            e.InPartOf = false;
            return e;
        }

        /// <summary>Catalog frame (m; x, z, y of the BodyParts3D frame) to BodyParts3D millimetres.</summary>
        static Vector3 ToMm(Vector3 c) => new Vector3(c.x, c.z, c.y) * 1000f;

        /// <summary>
        /// The CT body of a whole torso case as voxels (Tools/CtSplat/ct_body.py): b'CTMK', int32 nx, ny, nz, float32
        /// origin[3] (BodyParts3D mm, centre of voxel 0), float32 spacing (mm), then nx*ny*nz bytes (1 inside), x fastest.
        /// </summary>
        sealed class TorsoMask
        {
            int _nx, _ny, _nz; Vector3 _o; float _h; byte[] _v;
            public static TorsoMask Read(string path)
            {
                using var br = new BinaryReader(File.OpenRead(path));
                if (new string(br.ReadChars(4)) != "CTMK") throw new FormatException(path + ": not a torso mask");
                var m = new TorsoMask { _nx = br.ReadInt32(), _ny = br.ReadInt32(), _nz = br.ReadInt32() };
                m._o = new Vector3(br.ReadSingle(), br.ReadSingle(), br.ReadSingle()); m._h = br.ReadSingle();
                m._v = br.ReadBytes(m._nx * m._ny * m._nz);
                return m;
            }
            public bool Inside(Vector3 mm)
            {
                Vector3 u = (mm - _o) / _h;
                int i = Mathf.RoundToInt(u.x), j = Mathf.RoundToInt(u.y), k = Mathf.RoundToInt(u.z);
                if (i < 0 || j < 0 || k < 0 || i >= _nx || j >= _ny || k >= _nz) return false;
                return _v[i + _nx * (j + _ny * k)] != 0;
            }
        }

        static BodyPartEntry Copy(BodyPartEntry p) => new BodyPartEntry
        {
            Id = p.Id, ConceptId = p.ConceptId, Name = p.Name, Side = p.Side, Look = p.Look, LookRule = p.LookRule, PhysicsPreset = p.PhysicsPreset,
            Rigid = p.Rigid, InPartOf = p.InPartOf, Bounds = p.Bounds, VolumeCm3 = p.VolumeCm3, SourceFile = p.SourceFile, Mesh = p.Mesh
        };
    }
}
