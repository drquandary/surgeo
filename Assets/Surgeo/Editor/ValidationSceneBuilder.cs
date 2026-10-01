using System.Collections.Generic;
using UnityEditor;
using UnityEngine;
using UnityEngine.SceneManagement;
using Surgeo.Core.Deformable;
using Surgeo.Core.Geometry;
using Surgeo.Editor.Rendering;
using Surgeo.Runtime;
// UnityEngine also declares a SimulationMode (Physics.simulationMode); the alias keeps the Surgeo enum unambiguous.
using SimulationMode = Surgeo.Core.Deformable.SimulationMode;

namespace Surgeo.Editor
{
    /// <summary>
    /// Menu Surgeo/Create Validation Scene: the 13 validation shapes as generated soft bodies on a table, a ground
    /// plane, the XR origin with two physics hands, a scalpel, forceps and a probe on a rack, and a note with the
    /// controls. Assets (meshes, SoftBodyAssets, materials, hand settings) go to Assets/Surgeo/Generated/ValidationScene,
    /// the scene to Assets/Surgeo/Scenes/ValidationScene.unity.
    /// </summary>
    public static class ValidationSceneBuilder
    {
        public const string ScenePath = "Assets/Surgeo/Scenes/ValidationScene.unity";
        public const string AssetFolder = "Assets/Surgeo/Generated/ValidationScene";
        public const float TableHeight = 0.8f;
        public static readonly Vector3 TableSize = new Vector3(2.6f, 0.05f, 1.6f);

        /// <summary>Preset per validation shape (anything not listed uses GenericSoft).</summary>
        public static readonly Dictionary<string, string> PresetByShape = new Dictionary<string, string>
        {
            { "plane", "Skin" }, { "cloth", "Cloth" }, { "sphere", "Rubber" }, { "blob", "Fat" }, { "organLike", "Liver" },
            { "torus", "Rubber" }, { "cylinder", "Muscle" }, { "cube", "Foam" }, { "highres", "Liver" }, { "closedSurface", "Rubber" },
            { "openSurface", "Skin" }, { "twoMaterials", "Muscle" }, { "brokenScan", "GenericSoft" }
        };

        [MenuItem("Surgeo/Create Validation Scene", priority = 30)]
        public static void CreateMenu()
        {
            if (!EditorUtility.DisplayDialog("Surgeo", "Create the validation scene? Generating the 13 shapes takes a moment. The current scene must be saved first.", "Create", "Cancel")) return;
            if (!UnityEditor.SceneManagement.EditorSceneManager.SaveCurrentModifiedScenesIfUserWantsTo()) return;
            try
            {
                Build(ScenePath, AssetFolder, QualityPreset.QuestBalanced, ResolutionPreset.Medium);
            }
            finally
            {
                EditorUtility.ClearProgressBar();
            }
        }

        /// <summary>Builds the scene, saves it and returns the created soft bodies.</summary>
        public static List<SoftBodyObject> Build(string scenePath, string assetFolder, QualityPreset quality, ResolutionPreset resolution)
        {
            if (!SurgeoLayerSetup.IsSetUp()) SurgeoLayerSetup.SetupMenu();
            SurgeoEditorUtil.EnsureFolder(assetFolder);
            SurgeoRenderingSetup.EnsureReady();
            TissueMaterialLibrary.EnsureAll();
            Scene scene = SceneRigBuilder.NewScene();
            Material floorMat = TissueMaterialLibrary.Room("Floor");
            Material tableMat = TissueMaterialLibrary.Room("Steel");
            Material handMat = TissueMaterialLibrary.Room("Glove");
            Material toolMat = TissueMaterialLibrary.Room("Steel");
            Material bladeMat = TissueMaterialLibrary.Room("BladeSteel");

            SceneRigBuilder.CreateGround(0f, floorMat);
            SceneRigBuilder.CreateTable(new Vector3(0f, TableHeight, 0.4f), TableSize, 0f, tableMat);

            // A null material gives every shape the tissue (or rubber, foam, cloth) material of its preset.
            var bodies = BuildShapes(assetFolder, quality, resolution, null, new Vector3(0f, TableHeight, 0.4f), TableSize);

            GameObject rig = SceneRigBuilder.CreateXRRig(new Vector3(0f, 0f, -0.4f));
            SceneRigBuilder.CreateHandTracking(rig.transform);
            PhysicsHandSettings settings = SceneRigBuilder.HandSettings(assetFolder);
            SceneRigBuilder.CreatePhysicsHand(Handedness.Left, settings, rig.transform, handMat, new Vector3(-0.2f, TableHeight + 0.2f, 0f));
            SceneRigBuilder.CreatePhysicsHand(Handedness.Right, settings, rig.transform, handMat, new Vector3(0.2f, TableHeight + 0.2f, 0f));

            int toolLayer = SurgeoEditorUtil.LayerOrDefault(SurgeoLayerSetup.SurgicalToolLayer);
            Quaternion toolRot = Quaternion.Euler(0f, 0f, 90f);
            var tools = new List<SurgicalTool>
            {
                SceneRigBuilder.CreateScalpel(new Vector3(-0.3f, TableHeight + 0.03f, -0.2f), toolRot, toolMat, bladeMat, toolLayer),
                SceneRigBuilder.CreateForceps(new Vector3(0f, TableHeight + 0.03f, -0.2f), toolRot, toolMat, toolLayer),
                SceneRigBuilder.CreateProbe(new Vector3(0.3f, TableHeight + 0.03f, -0.2f), toolRot, toolMat, toolLayer)
            };
            SceneRigBuilder.CreateToolRack(tools);
            SceneRigBuilder.CreateLogger("validation");
            SceneRigBuilder.CreateNote("Validation scene", Instructions);
            OperatingRoomBuilder.Build(new Vector3(0f, TableHeight, 0.4f), TableSize, rig.GetComponentInChildren<Camera>(), true);
            string sceneName = System.IO.Path.GetFileNameWithoutExtension(scenePath);
            OperatingRoomBuilder.BakeReflections(OperatingRoomBuilder.AssetFolderFor(sceneName), sceneName);

            SceneRigBuilder.SaveScene(scene, scenePath);
            AssetDatabase.SaveAssets();
            return bodies;
        }

        /// <summary>The 13 shapes on a grid on the table top. Each is generated and saved; failures are logged and skipped.</summary>
        public static List<SoftBodyObject> BuildShapes(string assetFolder, QualityPreset quality, ResolutionPreset resolution, Material material, Vector3 tableTopCenter, Vector3 tableSize)
        {
            var bodies = new List<SoftBodyObject>();
            string[] names = ProceduralMeshes.ValidationSetNames;
            int columns = 5;
            float spacingX = tableSize.x / columns;
            float spacingZ = tableSize.z / 3f;
            for (int i = 0; i < names.Length; i++)
            {
                string name = names[i];
                EditorUtility.DisplayProgressBar("Surgeo", "Generating " + name + " (" + (i + 1) + " of " + names.Length + ")", (i + 0.5f) / names.Length);
                int col = i % columns, row = i / columns;
                var position = new Vector3(tableTopCenter.x + (col - (columns - 1) * 0.5f) * spacingX, tableTopCenter.y + 0.2f, tableTopCenter.z + (row - 1) * spacingZ);
                SoftBodyObject body = BuildShape(name, assetFolder, quality, resolution, material, position);
                if (body != null) bodies.Add(body);
            }
            EditorUtility.ClearProgressBar();
            return bodies;
        }

        /// <summary>One validation shape as a generated soft body at the position (its mesh saved in the folder). A null material means the realistic material of the shape's preset.</summary>
        public static SoftBodyObject BuildShape(string shapeName, string assetFolder, QualityPreset quality, ResolutionPreset resolution, Material material, Vector3 position)
        {
            MeshData data = ProceduralMeshes.ValidationShape(shapeName);
            Mesh mesh = SceneRigBuilder.SaveMesh(data, assetFolder, shapeName + "_Mesh");
            string preset = PresetByShape.TryGetValue(shapeName, out string p) ? p : "GenericSoft";
            if (material == null) material = TissueMaterialLibrary.ForPreset(preset);
            SoftBodyObject body = SceneRigBuilder.CreateSoftBody(mesh, "Shape " + shapeName, preset, SimulationMode.Auto, quality, resolution, position, Quaternion.identity, material, assetFolder, true, true, out BuildReport report);
            if (!report.Success) Debug.LogWarning("Surgeo: " + shapeName + " generated with errors.\n" + report.Summary());
            return body;
        }

        public const string Instructions =
            "Validation scene: the 13 test shapes drop onto the table when Play starts.\n" +
            "Quest: hand tracking through OpenXR (enable the Meta Quest feature group and hand tracking in the OpenXR settings).\n" +
            "Editor: the simulated hand follows the mouse. Scroll wheel = distance, Q/E = roll, right mouse button = flip palm, keys 1 to 5 curl thumb to pinky, Space = pinch.\n" +
            "Pinch or wrap fingers around a shape or a tool to grab it. Slice with the scalpel edge (no button): it needs speed and a slicing motion.\n" +
            "Enable toggles in a shape's SoftBodyObject debug options to see particles, constraints, contacts and cuts.\n" +
            "Desktop (no headset): F1 to F4 = views, middle mouse drag = orbit, Shift + middle drag = pan, W/S = closer or farther, A/D/R/F = move the view, F8 = SMAA on or off.";
    }
}
