using System.Collections.Generic;
using UnityEditor;
using UnityEngine;
using Surgeo.Core.Deformable;
using Surgeo.Core.Geometry;
using Surgeo.Runtime;

namespace Surgeo.Editor
{
    /// <summary>
    /// Inspector for <see cref="SoftBodyObject"/>: the serialized fields grouped under Source, Material, Cutting,
    /// Performance and Generated, then the pipeline buttons. Generated assets are saved next to the owning scene or
    /// prefab in a SurgeoGenerated folder.
    /// </summary>
    [CustomEditor(typeof(SoftBodyObject))]
    public class SoftBodyObjectEditor : UnityEditor.Editor
    {
        private static readonly string[] SourceFields = { "SourceMesh", "Mode", "Resolution", "Quality", "BuildSettings", "SubMeshRoles" };
        private static readonly string[] MaterialFields = { "MaterialPreset", "ComplianceMultiplier", "DampingOverride", "FrictionOverride", "TearThresholdOverride" };
        private static readonly string[] CuttingFields = { "Cuttable", "CutResistance", "MinimumCutSpeed", "MinimumCutForce" };
        private static readonly string[] PerformanceFields = { "Substeps", "SolverIterations", "MaxParticles", "Backend", "SelfCollision", "CollisionLayers", "CollisionMargin", "SimulateWhenInvisible", "Sleeping" };
        private static readonly string[] GeneratedFields = { "Asset", "DebugOptions", "Debug" };

        private string _analysisText;
        private string _validationText;
        private string _reportText;
        private Vector2 _analysisScroll;
        private Vector2 _validationScroll;
        private Vector2 _reportScroll;
        private readonly List<string> _drawn = new List<string>();

        public override void OnInspectorGUI()
        {
            serializedObject.Update();
            _drawn.Clear();
            _drawn.Add("m_Script");

            DrawGroup("Source", SourceFields);
            DrawGroup("Material", MaterialFields);
            DrawGroup("Cutting", CuttingFields);
            DrawGroup("Performance", PerformanceFields);
            DrawGroup("Generated", GeneratedFields);

            // Anything the contract added later still shows up.
            var remaining = new List<string>();
            var iterator = serializedObject.GetIterator();
            bool enter = true;
            while (iterator.NextVisible(enter))
            {
                enter = false;
                if (!_drawn.Contains(iterator.name)) remaining.Add(iterator.name);
            }
            if (remaining.Count > 0)
            {
                EditorGUILayout.Space();
                EditorGUILayout.LabelField("Other", EditorStyles.boldLabel);
                DrawPropertiesExcluding(serializedObject, _drawn.ToArray());
            }
            serializedObject.ApplyModifiedProperties();

            var body = (SoftBodyObject)target;
            DrawAssetSummary(body);
            DrawButtons(body);
            DrawTextPanel("Analysis", ref _analysisText, ref _analysisScroll);
            DrawTextPanel("Validation", ref _validationText, ref _validationScroll);
            DrawTextPanel("Build report", ref _reportText, ref _reportScroll);
        }

        private void DrawGroup(string title, string[] fields)
        {
            bool any = false;
            for (int i = 0; i < fields.Length; i++) if (serializedObject.FindProperty(fields[i]) != null) { any = true; break; }
            if (!any) return;
            EditorGUILayout.Space();
            EditorGUILayout.LabelField(title, EditorStyles.boldLabel);
            for (int i = 0; i < fields.Length; i++)
            {
                var property = serializedObject.FindProperty(fields[i]);
                if (property == null) continue;
                _drawn.Add(fields[i]);
                bool readOnly = fields[i] == "Sleeping";
                using (new EditorGUI.DisabledScope(readOnly))
                {
                    EditorGUILayout.PropertyField(property, true);
                }
            }
        }

        private static void DrawAssetSummary(SoftBodyObject body)
        {
            var asset = body.Asset;
            EditorGUILayout.Space();
            if (asset == null || !asset.HasData)
            {
                EditorGUILayout.HelpBox("No simulation data generated yet. Press Generate Simulation.", MessageType.Info);
                return;
            }
            EditorGUILayout.LabelField("Generated asset", EditorStyles.boldLabel);
            EditorGUILayout.LabelField("Source", asset.SourceName);
            EditorGUILayout.LabelField("Mode", asset.Mode.ToString());
            EditorGUILayout.LabelField("Particles", asset.ParticleCount.ToString());
            EditorGUILayout.LabelField("Surface triangles", asset.SurfaceTriangleCount.ToString());
            EditorGUILayout.LabelField("Render vertices", asset.RenderVertexCount.ToString());
            Color previous = GUI.color;
            GUI.color = SurgeoEditorUtil.CostColor(asset.EstimatedQuestCostMs);
            string costLabel = asset.EstimatedQuestCostMs.ToString("0.00") + " ms per frame" + (asset.EstimatedQuestCostMs > 8f ? "  (above the 8 ms budget)" : "");
            EditorGUILayout.LabelField("Estimated Quest cost", costLabel);
            GUI.color = previous;
            if (!string.IsNullOrEmpty(asset.ReportSummary)) EditorGUILayout.HelpBox(asset.ReportSummary, MessageType.None);
        }

        private void DrawButtons(SoftBodyObject body)
        {
            EditorGUILayout.Space();
            EditorGUILayout.LabelField("Pipeline", EditorStyles.boldLabel);
            Mesh mesh = SurgeoEditorUtil.SourceMeshOf(body);
            bool hasMesh = mesh != null;
            bool hasData = body.Asset != null && body.Asset.HasData;

            using (new EditorGUILayout.HorizontalScope())
            {
                using (new EditorGUI.DisabledScope(!hasMesh))
                {
                    if (GUILayout.Button("Analyze Mesh")) Analyze(body, mesh);
                    if (GUILayout.Button("Validate")) Validate(body, mesh);
                }
            }
            using (new EditorGUILayout.HorizontalScope())
            {
                using (new EditorGUI.DisabledScope(!hasMesh))
                {
                    if (GUILayout.Button(hasData ? "Regenerate" : "Generate Simulation")) Generate(body);
                }
                using (new EditorGUI.DisabledScope(!hasData))
                {
                    if (GUILayout.Button("Clear Generated Data")) Clear(body);
                }
            }
            if (!hasMesh) EditorGUILayout.HelpBox("Assign a Source Mesh or a MeshFilter mesh first.", MessageType.Warning);
        }

        private static void DrawTextPanel(string title, ref string text, ref Vector2 scroll)
        {
            if (string.IsNullOrEmpty(text)) return;
            EditorGUILayout.Space();
            EditorGUILayout.LabelField(title, EditorStyles.boldLabel);
            scroll = EditorGUILayout.BeginScrollView(scroll, GUILayout.MinHeight(60f), GUILayout.MaxHeight(220f));
            EditorGUILayout.TextArea(text, EditorStyles.helpBox);
            EditorGUILayout.EndScrollView();
        }

        private void Analyze(SoftBodyObject body, Mesh mesh)
        {
            MeshData data = CoreConvert.ToMeshData(mesh, mesh.name);
            var settings = SurgeoEditorUtil.EffectiveBuildSettings(body);
            var report = SoftBodyBuildPipeline.Analyze(data, settings);
            _analysisText = report.Summary();
            Repaint();
        }

        private void Validate(SoftBodyObject body, Mesh mesh)
        {
            MeshData data = CoreConvert.ToMeshData(mesh, mesh.name);
            var settings = SurgeoEditorUtil.EffectiveBuildSettings(body);
            var result = SoftBodyBuildPipeline.ValidateSource(data, settings);
            _validationText = result.ToText();
            Repaint();
        }

        private void Generate(SoftBodyObject body)
        {
            Undo.RecordObject(body, "Generate Soft Body");
            BuildReport report;
            try
            {
                EditorUtility.DisplayProgressBar("Surgeo", "Generating simulation for " + body.name, 0.3f);
                report = body.Generate();
            }
            finally
            {
                EditorUtility.ClearProgressBar();
            }
            _reportText = report != null ? report.Summary() : "Generate returned no report.";
            if (report != null && !report.Success) Debug.LogWarning("Surgeo: generation of " + body.name + " reported errors.\n" + _reportText, body);

            if (body.Asset != null && body.Asset.HasData && !Application.isPlaying)
            {
                string folder = SurgeoEditorUtil.GeneratedFolderFor(body);
                string path = SurgeoEditorUtil.SaveBodyAsset(body, folder);
                if (!string.IsNullOrEmpty(path)) Debug.Log("Surgeo: saved " + path, body.Asset);
            }
            SurgeoEditorUtil.MarkDirty(body);
            Repaint();
        }

        private void Clear(SoftBodyObject body)
        {
            Undo.RecordObject(body, "Clear Soft Body Data");
            body.ClearGenerated();
            _reportText = null;
            SurgeoEditorUtil.MarkDirty(body);
            Repaint();
        }
    }
}
