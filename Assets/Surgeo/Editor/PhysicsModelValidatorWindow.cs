using System;
using System.Collections.Generic;
using UnityEditor;
using UnityEngine;
using Surgeo.Core.Deformable;
using Surgeo.Core.Geometry;
using Surgeo.Core.Processing;
using Surgeo.Runtime;
// UnityEngine also declares a SimulationMode (Physics.simulationMode); the alias keeps the Surgeo enum unambiguous.
using SimulationMode = Surgeo.Core.Deformable.SimulationMode;

namespace Surgeo.Editor
{
    /// <summary>
    /// Menu Surgeo/Physics Model Validator: analyses a mesh with <see cref="SoftBodyMeshAnalyzer"/>, lists the
    /// <see cref="MeshValidator"/> findings and offers the single step fixes of <see cref="SoftBodyMeshRepair"/> for the
    /// ones that have one. Fixes are applied to a working copy; Save writes the repaired copy as a Mesh asset next to
    /// the source (the source asset is never modified). The static helpers are the same operations without the window.
    /// </summary>
    public class PhysicsModelValidatorWindow : EditorWindow
    {
        private UnityEngine.Object _source;
        private Mesh _sourceMesh;
        private MeshData _working;
        private ValidationResult _result;
        private BuildSettings _settings = new BuildSettings();
        private readonly List<string> _applied = new List<string>();
        private Vector2 _scroll;
        private Vector2 _analysisScroll;
        private bool _showAnalysis;

        [MenuItem("Surgeo/Physics Model Validator", priority = 11)]
        public static void Open()
        {
            var window = GetWindow<PhysicsModelValidatorWindow>("Physics Model Validator");
            window.minSize = new Vector2(420f, 440f);
            window.Show();
        }

        private void OnGUI()
        {
            EditorGUILayout.LabelField("Model", EditorStyles.boldLabel);
            UnityEngine.Object next = EditorGUILayout.ObjectField("Mesh or model", _source, typeof(UnityEngine.Object), false);
            if (next != _source)
            {
                _source = next;
                _sourceMesh = SoftBodyBuilderWindow.ResolveMesh(_source, out _);
                _working = null;
                _result = null;
                _applied.Clear();
            }
            _settings.Mode = (SimulationMode)EditorGUILayout.EnumPopup("Intended mode", _settings.Mode);
            _settings.Quality = (QualityPreset)EditorGUILayout.EnumPopup("Quality", _settings.Quality);

            using (new EditorGUILayout.HorizontalScope())
            {
                using (new EditorGUI.DisabledScope(_sourceMesh == null))
                {
                    if (GUILayout.Button("Validate")) Validate(true);
                }
                using (new EditorGUI.DisabledScope(_result == null || !HasAnyFix(_result)))
                {
                    if (GUILayout.Button("Apply all fixes")) ApplyAll();
                }
                using (new EditorGUI.DisabledScope(_working == null || _applied.Count == 0))
                {
                    if (GUILayout.Button("Save repaired mesh")) Save();
                }
            }
            if (_result == null)
            {
                if (_sourceMesh == null) EditorGUILayout.HelpBox("Drop a mesh or a model asset and press Validate.", MessageType.Info);
                return;
            }

            EditorGUILayout.Space();
            var a = _result.Analysis;
            string verdict = _result.HasErrors ? "Not usable" : (_result.HasWarnings ? "Usable with warnings" : "Ready");
            EditorGUILayout.LabelField("Verdict", verdict + "  (" + a.Classification + ", recommended " + a.RecommendedMode + ", effective " + _result.EffectiveMode + ")");
            SurgeoEditorUtil.DrawCostLabel("Estimated Quest cost", _result.EstimatedQuestCostMs);
            EditorGUILayout.LabelField("Geometry", a.VertexCount + " vertices, " + a.TriangleCount + " triangles, " + a.ComponentCount + " components, " + a.BoundaryLoopCount + " boundary loops");
            if (_applied.Count > 0) EditorGUILayout.LabelField("Applied fixes", string.Join(", ", _applied));

            EditorGUILayout.Space();
            EditorGUILayout.LabelField("Findings (" + _result.Issues.Count + ")", EditorStyles.boldLabel);
            _scroll = EditorGUILayout.BeginScrollView(_scroll, GUILayout.MinHeight(120f));
            if (_result.Issues.Count == 0) EditorGUILayout.HelpBox("No issues found.", MessageType.Info);
            for (int i = 0; i < _result.Issues.Count; i++)
            {
                ValidationIssue issue = _result.Issues[i];
                using (new EditorGUILayout.HorizontalScope())
                {
                    EditorGUILayout.HelpBox(issue.Code + ": " + issue.Message, ToMessageType(issue.Severity));
                    if (issue.AutoFixAvailable && !string.IsNullOrEmpty(issue.FixName))
                    {
                        if (GUILayout.Button("Fix: " + issue.FixName, GUILayout.Width(200f), GUILayout.Height(38f))) Apply(issue.FixName);
                    }
                }
            }
            EditorGUILayout.EndScrollView();

            _showAnalysis = EditorGUILayout.Foldout(_showAnalysis, "Analysis details", true);
            if (_showAnalysis) SurgeoEditorUtil.DrawScrollableText(ref _analysisScroll, a.Summary(), 80f, 260f);
        }

        private static MessageType ToMessageType(MessageLevel level)
        {
            switch (level)
            {
                case MessageLevel.Error: return MessageType.Error;
                case MessageLevel.Warning: return MessageType.Warning;
                default: return MessageType.Info;
            }
        }

        private void Validate(bool fresh)
        {
            if (_sourceMesh == null) return;
            if (fresh || _working == null)
            {
                _working = CoreConvert.ToMeshData(_sourceMesh, _sourceMesh.name);
                _applied.Clear();
            }
            _result = Validate(_working, _settings);
            Repaint();
        }

        private void Apply(string fixName)
        {
            if (_working == null) return;
            MeshData fixedMesh = ApplyFix(_working, fixName, _settings, out int changed);
            if (fixedMesh == null)
            {
                Debug.LogWarning("Surgeo: unknown fix '" + fixName + "'.");
                return;
            }
            _working = fixedMesh;
            _applied.Add(fixName + " (" + changed + ")");
            _result = Validate(_working, _settings);
            Repaint();
        }

        private void ApplyAll()
        {
            if (_working == null || _result == null) return;
            _working = ApplyAllFixes(_working, _settings, _result, _applied);
            _result = Validate(_working, _settings);
            Repaint();
        }

        private void Save()
        {
            if (_working == null || _sourceMesh == null) return;
            string folder = SoftBodyBuilderWindow.DefaultFolderFor(_source != null ? _source : _sourceMesh);
            Mesh repaired = CoreConvert.ToUnityMesh(_working);
            Mesh saved = SurgeoEditorUtil.SaveMeshAsset(repaired, folder, SurgeoEditorUtil.SafeName(_sourceMesh.name) + "_Repaired");
            AssetDatabase.SaveAssets();
            Debug.Log("Surgeo: repaired mesh saved as " + AssetDatabase.GetAssetPath(saved), saved);
            EditorGUIUtility.PingObject(saved);
        }

        // ------------------------------------------------------------------ static API

        public static ValidationResult Validate(MeshData mesh, BuildSettings settings) => SoftBodyBuildPipeline.ValidateSource(mesh, settings ?? new BuildSettings());

        public static bool HasAnyFix(ValidationResult result)
        {
            if (result == null) return false;
            for (int i = 0; i < result.Issues.Count; i++) if (result.Issues[i].AutoFixAvailable && !string.IsNullOrEmpty(result.Issues[i].FixName)) return true;
            return false;
        }

        /// <summary>
        /// Runs one <see cref="SoftBodyMeshRepair"/> step by the name the validator put into <see cref="ValidationIssue.FixName"/>.
        /// Returns a new mesh (the input is never modified) or null for an unknown name. changed counts what the step touched.
        /// </summary>
        public static MeshData ApplyFix(MeshData mesh, string fixName, BuildSettings settings, out int changed)
        {
            changed = 0;
            if (mesh == null || string.IsNullOrEmpty(fixName)) return null;
            settings ??= new BuildSettings();
            switch (fixName)
            {
                case "ValidateIndices": return SoftBodyMeshRepair.ValidateIndices(mesh, out changed);
                case "WeldVertices":
                    {
                        float tolerance = settings.WeldToleranceRelative * mesh.ComputeBounds().Size.Length;
                        return SoftBodyMeshRepair.WeldVertices(mesh, tolerance, out changed, out _);
                    }
                case "RemoveDegenerateTriangles": return SoftBodyMeshRepair.RemoveDegenerateTriangles(mesh, settings.MinTriangleQuality, out changed);
                case "RemoveDanglingFins": return SoftBodyMeshRepair.RemoveDanglingFins(mesh, out changed);
                case "FixWinding": return SoftBodyMeshRepair.FixWinding(mesh, out changed);
                case "DropTinyComponents": return SoftBodyMeshRepair.DropTinyComponents(mesh, settings.DropTinyComponentsFraction, out changed);
                case "CloseSmallHoles": return SoftBodyMeshRepair.CloseSmallHoles(mesh, settings.CloseHolesUpToVertices, out changed);
                case "RemoveUnusedVertices": return SoftBodyMeshRepair.RemoveUnusedVertices(mesh, out changed);
                case "RecalculateNormals":
                    {
                        changed = mesh.VertexCount;
                        return SoftBodyMeshRepair.RecalculateNormals(mesh);
                    }
                case "ZipCracks": return SoftBodyMeshRepair.ZipCracks(mesh, SoftBodyMeshRepair.CrackZipEdgeFraction, out changed);
                default: return null;
            }
        }

        /// <summary>Applies every fix the result offers, once each, in the order the validator listed them. appliedLog receives "name (count)" entries.</summary>
        public static MeshData ApplyAllFixes(MeshData mesh, BuildSettings settings, ValidationResult result, List<string> appliedLog = null)
        {
            if (mesh == null || result == null) return mesh;
            var done = new HashSet<string>();
            MeshData current = mesh;
            for (int i = 0; i < result.Issues.Count; i++)
            {
                ValidationIssue issue = result.Issues[i];
                if (!issue.AutoFixAvailable || string.IsNullOrEmpty(issue.FixName) || !done.Add(issue.FixName)) continue;
                MeshData next = ApplyFix(current, issue.FixName, settings, out int changed);
                if (next == null) continue;
                current = next;
                appliedLog?.Add(issue.FixName + " (" + changed + ")");
            }
            return current;
        }
    }
}
