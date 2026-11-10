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
            var byId = plan.Where(r => r.Removed.Count == 0).ToDictionary(r => r.PartId, StringComparer.OrdinalIgnoreCase);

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

            int replaced = 0, left = 0;
            foreach (BodyPartEntry p in bodyParts3D.Parts)
            {
                if (p == null) continue;
                if (removed.Contains(p.Id)) { left++; continue; }
                if (byId.TryGetValue(p.Id, out CtAnatomyMap.Replacement r) && meshes.TryGetValue(r.PartId, out Mesh m))
                {
                    cat.Parts.Add(FromCt(p, r, m, caseFolder));
                    replaced++;
                }
                else cat.Parts.Add(Copy(p));
            }
            foreach (CtAnatomyMap.Replacement r in plan.Where(r => r.Removed.Count > 0))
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

        static BodyPartEntry Copy(BodyPartEntry p) => new BodyPartEntry
        {
            Id = p.Id, ConceptId = p.ConceptId, Name = p.Name, Side = p.Side, Look = p.Look, LookRule = p.LookRule, PhysicsPreset = p.PhysicsPreset,
            Rigid = p.Rigid, InPartOf = p.InPartOf, Bounds = p.Bounds, VolumeCm3 = p.VolumeCm3, SourceFile = p.SourceFile, Mesh = p.Mesh
        };
    }
}
