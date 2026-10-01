using System.Collections.Generic;
using System.Linq;
using UnityEditor;
using UnityEditor.SceneManagement;
using UnityEngine;
using Surgeo.Core.Deformable;
using Surgeo.Editor.Rendering;
using Surgeo.Runtime;
// UnityEngine also declares a SimulationMode (Physics.simulationMode); the alias keeps the Surgeo enum unambiguous.
using SimulationMode = Surgeo.Core.Deformable.SimulationMode;

namespace Surgeo.Editor.BodyParts3D
{
    /// <summary>
    /// Surgeo > BodyParts3D > Part Browser: search the 2,234 BodyParts3D parts by name or FJ id, filter by tissue look
    /// and side, and add the selected parts to the open scene, either as visual meshes with their tissue material or as
    /// Surgeo soft bodies (bones and teeth as rigid bodies) with the physics preset of their look. Parts go under a
    /// "BodyParts3D Patient" object whose local space is the catalog frame (standing patient facing -Z, metres); move
    /// or turn that object to place the patient.
    /// </summary>
    public sealed class BodyPartBrowserWindow : EditorWindow
    {
        public const string RootName = "BodyParts3D Patient";

        BodyPartCatalog _catalog;
        string _query = "";
        int _lookFilter; // 0 = all
        int _sideFilter; // 0 = all, 1 midline, 2 left, 3 right
        Vector2 _scroll;
        readonly HashSet<string> _selected = new HashSet<string>();
        List<BodyPartEntry> _shown = new List<BodyPartEntry>();
        QualityPreset _quality = QualityPreset.QuestBalanced;
        ResolutionPreset _resolution = ResolutionPreset.Low;

        [MenuItem("Surgeo/BodyParts3D/Part Browser", priority = 72)]
        public static void Open() => GetWindow<BodyPartBrowserWindow>("Body Parts");

        void OnEnable()
        {
            if (_catalog == null) _catalog = BodyParts3DCatalogBuilder.Load();
            Refresh();
        }

        void Refresh()
        {
            _shown.Clear();
            if (_catalog == null) return;
            string look = _lookFilter > 0 ? TissueMaterialLibrary.LookNames[_lookFilter - 1] : null;
            foreach (BodyPartEntry p in _catalog.Search(_query, 100000))
            {
                if (look != null && p.Look != look) continue;
                if (_sideFilter > 0 && (int)p.Side != _sideFilter - 1) continue;
                _shown.Add(p);
            }
        }

        void OnGUI()
        {
            _catalog = (BodyPartCatalog)EditorGUILayout.ObjectField("Catalog", _catalog, typeof(BodyPartCatalog), false);
            if (_catalog == null)
            {
                EditorGUILayout.HelpBox("No catalog yet. It is built from the OBJ files in SampleModels/BodyParts3D/BP3D_4.0.", MessageType.Info);
                if (GUILayout.Button("Build Catalog"))
                {
                    try { _catalog = BodyParts3DCatalogBuilder.BuildCatalog(BodyParts3DCatalogBuilder.DefaultRoot(), false); }
                    finally { EditorUtility.ClearProgressBar(); }
                    Refresh();
                }
                return;
            }

            EditorGUI.BeginChangeCheck();
            _query = EditorGUILayout.TextField("Search (name or FJ id)", _query);
            string[] looks = new[] { "All looks" }.Concat(TissueMaterialLibrary.LookNames).ToArray();
            _lookFilter = EditorGUILayout.Popup("Look", _lookFilter, looks);
            _sideFilter = EditorGUILayout.Popup("Side", _sideFilter, new[] { "All sides", "Midline", "Left", "Right" });
            if (EditorGUI.EndChangeCheck()) Refresh();

            EditorGUILayout.LabelField(_shown.Count + " of " + _catalog.Count + " parts shown, " + _selected.Count + " selected, " + _catalog.Parts.Count(p => p.Mesh != null) + " meshes imported");
            using (new EditorGUILayout.HorizontalScope())
            {
                if (GUILayout.Button("Select shown")) foreach (BodyPartEntry p in _shown) _selected.Add(p.Id);
                if (GUILayout.Button("Clear selection")) _selected.Clear();
            }

            _scroll = EditorGUILayout.BeginScrollView(_scroll, GUILayout.ExpandHeight(true));
            int shown = 0;
            foreach (BodyPartEntry p in _shown)
            {
                if (++shown > 500) { EditorGUILayout.LabelField("... narrow the search to see the rest"); break; }
                using (new EditorGUILayout.HorizontalScope())
                {
                    bool on = _selected.Contains(p.Id);
                    bool now = EditorGUILayout.ToggleLeft(p.Id, on, GUILayout.Width(90));
                    if (now != on) { if (now) _selected.Add(p.Id); else _selected.Remove(p.Id); }
                    EditorGUILayout.LabelField(p.Name, GUILayout.MinWidth(200));
                    EditorGUILayout.LabelField(p.Side.ToString(), GUILayout.Width(55));
                    EditorGUILayout.LabelField(p.Look + (p.Mesh != null ? "" : " *"), GUILayout.Width(80));
                }
            }
            EditorGUILayout.EndScrollView();
            EditorGUILayout.LabelField("* mesh not imported yet (imported when added)", EditorStyles.miniLabel);

            _quality = (QualityPreset)EditorGUILayout.EnumPopup("Soft body quality", _quality);
            _resolution = (ResolutionPreset)EditorGUILayout.EnumPopup("Soft body resolution", _resolution);
            using (new EditorGUI.DisabledScope(_selected.Count == 0))
            using (new EditorGUILayout.HorizontalScope())
            {
                if (GUILayout.Button("Add selected (visual)")) AddSelected(false);
                if (GUILayout.Button("Add selected as soft bodies")) AddSelected(true);
            }
        }

        void AddSelected(bool simulate)
        {
            var parts = _selected.Select(id => _catalog.Find(id)).Where(p => p != null).ToList();
            if (simulate && parts.Count > 20 && !EditorUtility.DisplayDialog("Surgeo", "Generate " + parts.Count + " soft bodies? Each one is generated now and simulated in Play mode.", "Generate", "Cancel")) return;
            try
            {
                List<GameObject> added = AddParts(_catalog, parts, simulate, _quality, _resolution);
                if (added.Count > 0) Selection.objects = added.ToArray();
            }
            finally { EditorUtility.ClearProgressBar(); }
            Refresh();
        }

        /// <summary>The patient root of the open scene (created at the origin when missing).</summary>
        public static Transform PatientRoot()
        {
            GameObject root = GameObject.Find(RootName);
            if (root == null) root = new GameObject(RootName);
            return root.transform;
        }

        /// <summary>
        /// Adds parts to the open scene under the patient root (grouped by look), importing missing meshes first.
        /// simulate: soft bodies (rigid for bones and teeth) with the physics preset of the look; otherwise visual only.
        /// </summary>
        public static List<GameObject> AddParts(BodyPartCatalog catalog, IList<BodyPartEntry> parts, bool simulate, QualityPreset quality, ResolutionPreset resolution)
        {
            var added = new List<GameObject>();
            if (catalog == null || parts == null || parts.Count == 0) return added;
            BodyParts3DCatalogBuilder.ImportMeshes(catalog, null, parts);
            Transform root = PatientRoot();
            string assetFolder = BodyParts3DCatalogBuilder.Folder + "/SoftBodies";
            for (int i = 0; i < parts.Count; i++)
            {
                BodyPartEntry p = parts[i];
                if (p.Mesh == null) continue;
                Transform group = root.Find(p.Look);
                if (group == null)
                {
                    group = new GameObject(p.Look).transform;
                    group.SetParent(root, false);
                }
                GameObject go;
                if (simulate)
                {
                    EditorUtility.DisplayProgressBar("Surgeo", "Generating " + p.Name + " (" + (i + 1) + " of " + parts.Count + ")", (i + 0.5f) / parts.Count);
                    SimulationMode mode = p.Rigid ? SimulationMode.Rigid : SimulationMode.Auto;
                    SoftBodyObject body = SceneRigBuilder.CreateSoftBody(p.Mesh, p.Id + " " + p.Name, p.PhysicsPreset, mode, quality, resolution,
                        group.position, group.rotation, catalog.MaterialFor(p.Look), assetFolder, !p.Rigid, false, out BuildReport report);
                    if (body == null) continue;
                    go = body.gameObject;
                    go.transform.SetParent(group, true);
                    if (!report.Success) Debug.LogWarning("Surgeo: " + p.Id + " " + p.Name + " generated with errors.\n" + report.Summary(), go);
                }
                else
                {
                    go = catalog.Instantiate(p.Id, group);
                    if (go == null) continue;
                    go.isStatic = false;
                }
                added.Add(go);
            }
            EditorSceneManager.MarkSceneDirty(EditorSceneManager.GetActiveScene());
            Debug.Log("Surgeo: added " + added.Count + " BodyParts3D parts" + (simulate ? " as soft bodies" : "") + " under " + RootName + ".");
            return added;
        }
    }
}
