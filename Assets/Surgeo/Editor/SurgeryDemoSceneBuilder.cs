using System.Collections.Generic;
using System.IO;
using UnityEditor;
using UnityEngine;
using UnityEngine.SceneManagement;
using Surgeo.Core;
using Surgeo.Core.Deformable;
using Surgeo.Core.Geometry;
using Surgeo.Core.IO;
using Surgeo.Demo;
using Surgeo.Editor.Rendering;
using Surgeo.Runtime;
// UnityEngine also declares a SimulationMode (Physics.simulationMode); the alias keeps the Surgeo enum unambiguous.
using SimulationMode = Surgeo.Core.Deformable.SimulationMode;

namespace Surgeo.Editor
{
    /// <summary>
    /// Menu Surgeo/Create Surgery Demo Scene. Loads the BodyParts3D sample models (Unity imported meshes under Assets
    /// when present, else the OBJ files in SampleModels through ObjIO) and builds the patient on a table: an abdomen
    /// skin patch (Skin preset, surface mode, cuttable, rim pinned), the liver segment under it (Liver preset, volume
    /// mode), a rib (rigid), a small foreign object between skin and liver, plus the XR rig, the physics hands, the
    /// instruments on a rack, the PatientAssembly, the SurgeryProcedure and a research logger. Skin and liver get a
    /// SoftBodyRestSupport (the abdominal wall and the ligaments are not modelled). The scene uses the realistic tissue
    /// materials and the operating room with a fenestrated drape (OperatingRoomBuilder). The region and the placement
    /// are pure geometry (bounding boxes); the procedure script only listens to events.
    /// </summary>
    public static class SurgeryDemoSceneBuilder
    {
        public const string ScenePath = "Assets/Surgeo/Scenes/SurgeryDemo.unity";
        public const string AssetFolder = "Assets/Surgeo/Generated/SurgeryDemo";
        public const string SampleFolder = "SampleModels/BodyParts3D";
        public const string SkinFile = "skin_FJ2810.obj";
        public const string LiverFile = "liver_segment_FJ2824.obj";
        public const string RibFile = "right_first_rib_FJ3334.obj";
        /// <summary>Height (mm, BodyParts3D units) of the abdomen band cut out of the whole body skin.</summary>
        public const float AbdomenBandMillimetres = 300f;
        public const float MillimetresToMetres = 0.001f;
        public const float TableHeight = 0.8f;
        public static readonly Vector3 TableSize = new Vector3(2.0f, 0.05f, 0.9f);

        [MenuItem("Surgeo/Create Surgery Demo Scene", priority = 31)]
        public static void CreateMenu()
        {
            if (!EditorUtility.DisplayDialog("Surgeo", "Create the surgery demo scene from the BodyParts3D samples? This loads the 14 MB skin model and generates three soft bodies. The current scene must be saved first.", "Create", "Cancel")) return;
            if (!UnityEditor.SceneManagement.EditorSceneManager.SaveCurrentModifiedScenesIfUserWantsTo()) return;
            try
            {
                Build(ScenePath, AssetFolder, QualityPreset.QuestBalanced);
            }
            finally
            {
                EditorUtility.ClearProgressBar();
            }
        }

        /// <summary>
        /// Loads a sample model in the BodyParts3D source frame (millimetres, x left, y posterior, z up): a Unity mesh
        /// named like the file under Assets (Unity's OBJ import negated x and reversed the triangles, which is undone
        /// here), else the OBJ in SampleModels. Null when neither exists.
        /// </summary>
        public static MeshData LoadSample(string fileName)
        {
            string stem = Path.GetFileNameWithoutExtension(fileName);
            string[] guids = AssetDatabase.FindAssets(stem + " t:Mesh");
            for (int i = 0; i < guids.Length; i++)
            {
                var mesh = AssetDatabase.LoadAssetAtPath<Mesh>(AssetDatabase.GUIDToAssetPath(guids[i]));
                if (mesh == null || !mesh.isReadable) continue;
                MeshData imported = CoreConvert.ToMeshData(mesh, stem);
                ApplyToScene(imported, new Transform3(new Mat3(-1f, 0f, 0f, 0f, 1f, 0f, 0f, 0f, 1f), Vec3.Zero));
                return imported;
            }
            string path = Path.Combine(SurgeoEditorUtil.RepoRoot(), SampleFolder, fileName);
            if (!File.Exists(path))
            {
                Debug.LogWarning("Surgeo: sample model not found: " + path + ". Download BodyParts3D (see SampleModels/BodyParts3D/ATTRIBUTION.txt) or import the OBJ under Assets.");
                return null;
            }
            MeshData data = ObjIO.Load(path);
            data.Name = stem;
            return data;
        }

        /// <summary>
        /// The abdomen band of the whole body skin: a slab of AbdomenBandMillimetres around the liver's height, front
        /// half only (the half that contains the liver). BodyParts3D: z is the vertical body axis, y the depth axis.
        /// </summary>
        public static MeshData ExtractAbdomenPatch(MeshData skin, MeshData liver, out bool anteriorIsNegativeY)
        {
            Bounds3 skinBounds = skin.ComputeBounds();
            Bounds3 liverBounds = liver.ComputeBounds();
            anteriorIsNegativeY = liverBounds.Center.y < skinBounds.Center.y;
            Bounds3 box = MeshRegionExtractor.BandBox(skinBounds, 2, liverBounds.Center.z, AbdomenBandMillimetres, 1, anteriorIsNegativeY ? -1f : 1f);
            return MeshRegionExtractor.ExtractByBounds(skin, box, "abdomen_skin");
        }

        /// <summary>
        /// Millimetres to metres, centred on origin (BodyParts3D units) and turned so the patient lies on the back along
        /// the table: body vertical axis z becomes Unity x (head towards +x), the anterior side becomes Unity +y, and the
        /// patient's left (body +x) becomes Unity -z, which is where the left side of a supine patient with the head at
        /// +x is in Unity's left handed axes. BodyParts3D is right handed (x left, y posterior, z up), so for it the
        /// matrix has determinant -1 and the triangle order must be reversed (ApplyToScene does both); without that the
        /// patient would be a mirror image, left and right swapped.
        /// </summary>
        public static Transform3 PatientToScene(Vec3 originMillimetres, bool anteriorIsNegativeY)
        {
            Mat3 axes = anteriorIsNegativeY
                ? new Mat3(0f, 0f, 1f, 0f, -1f, 0f, -1f, 0f, 0f)
                : new Mat3(0f, 0f, 1f, 0f, 1f, 0f, -1f, 0f, 0f);
            Mat3 linear = axes * MillimetresToMetres;
            return new Transform3(linear, -(linear * originMillimetres));
        }

        /// <summary>Transforms mesh data and reverses the triangle order when the transform changes handedness (keeps the faces outward).</summary>
        public static void ApplyToScene(MeshData data, Transform3 toScene)
        {
            data.Transform(toScene);
            if (toScene.Linear.Determinant < 0f) data.FlipTriangleOrder();
        }

        /// <summary>Builds the scene, saves it and returns the patient assembly.</summary>
        public static PatientAssembly Build(string scenePath, string assetFolder, QualityPreset quality)
        {
            if (!SurgeoLayerSetup.IsSetUp()) SurgeoLayerSetup.SetupMenu();
            SurgeoEditorUtil.EnsureFolder(assetFolder);
            EditorUtility.DisplayProgressBar("Surgeo", "Loading BodyParts3D models", 0.05f);
            MeshData skin = LoadSample(SkinFile);
            MeshData liver = LoadSample(LiverFile);
            MeshData rib = LoadSample(RibFile);
            if (skin == null || liver == null)
            {
                Debug.LogError("Surgeo: the skin and liver sample models are required for the demo scene.");
                return null;
            }

            EditorUtility.DisplayProgressBar("Surgeo", "Extracting the abdomen patch", 0.15f);
            MeshData patch = ExtractAbdomenPatch(skin, liver, out bool anteriorNegative);
            Vec3 origin = patch.ComputeBounds().Center;
            Transform3 toScene = PatientToScene(origin, anteriorNegative);
            ApplyToScene(patch, toScene);
            MeshData liverScene = liver.Clone();
            ApplyToScene(liverScene, toScene);
            MeshData ribScene = null;
            if (rib != null)
            {
                ribScene = rib.Clone();
                ApplyToScene(ribScene, PatientToScene(rib.ComputeBounds().Center, anteriorNegative));
            }

            // Realistic rendering: URP pipeline assets (created when the project has none), tissue and room materials.
            EditorUtility.DisplayProgressBar("Surgeo", "Preparing tissue materials", 0.2f);
            SurgeoRenderingSetup.EnsureReady();
            TissueMaterialLibrary.EnsureAll();
            Scene scene = SceneRigBuilder.NewScene();
            Material floorMat = TissueMaterialLibrary.Room("Floor");
            Material tableMat = TissueMaterialLibrary.Room("Steel");
            Material skinMat = TissueMaterialLibrary.ForTissue("Skin");
            Material liverMat = TissueMaterialLibrary.ForTissue("Liver");
            Material boneMat = TissueMaterialLibrary.ForTissue("Bone");
            Material metalMat = TissueMaterialLibrary.Room("Steel");
            Material handMat = TissueMaterialLibrary.Room("Glove");
            Material bladeMat = TissueMaterialLibrary.Room("BladeSteel");

            SceneRigBuilder.CreateGround(0f, floorMat);
            var tableTop = new Vector3(0f, TableHeight, 0.45f);
            GameObject table = SceneRigBuilder.CreateTable(tableTop, TableSize, 0f, tableMat);

            // Patient: the lowest point of skin patch and liver rests just above the table top.
            Bounds3 patientBounds = patch.ComputeBounds();
            patientBounds.Encapsulate(liverScene.ComputeBounds());
            var patientPosition = new Vector3(tableTop.x, tableTop.y - patientBounds.Min.y + 0.005f, tableTop.z);
            var patientRoot = new GameObject("Patient");
            patientRoot.transform.position = patientPosition;
            var assembly = patientRoot.AddComponent<PatientAssembly>();
            assembly.Table = table.transform;

            EditorUtility.DisplayProgressBar("Surgeo", "Generating the skin patch", 0.3f);
            Mesh skinMesh = SceneRigBuilder.SaveMesh(patch, assetFolder, "AbdomenSkin_Mesh");
            SoftBodyObject skinBody = SceneRigBuilder.CreateSoftBody(skinMesh, "Skin", "Skin", SimulationMode.Surface, quality, ResolutionPreset.Medium,
                patientPosition, Quaternion.identity, skinMat, assetFolder, true, true, out BuildReport skinReport);
            skinBody.transform.SetParent(patientRoot.transform, true);
            skinBody.gameObject.AddComponent<SoftBodyRimAnchor>();
            // The abdominal wall under the skin is not modelled: hold the patch loosely in shape so it does not
            // collapse onto the liver and fold.
            skinBody.gameObject.AddComponent<SoftBodyRestSupport>().Compliance = 0.1f;
            LogReport("skin", skinReport);

            EditorUtility.DisplayProgressBar("Surgeo", "Generating the liver", 0.55f);
            Mesh liverMesh = SceneRigBuilder.SaveMesh(liverScene, assetFolder, "Liver_Mesh");
            SoftBodyObject liverBody = SceneRigBuilder.CreateSoftBody(liverMesh, "Liver", "Liver", SimulationMode.Volume, quality, ResolutionPreset.Medium,
                patientPosition, Quaternion.identity, liverMat, assetFolder, true, true, out BuildReport liverReport);
            liverBody.transform.SetParent(patientRoot.transform, true);
            // Ligaments and neighbouring organs are not modelled: hold the liver loosely so it does not flatten on the table.
            liverBody.gameObject.AddComponent<SoftBodyRestSupport>().Compliance = 0.05f;
            LogReport("liver", liverReport);

            SoftBodyObject ribBody = null;
            if (ribScene != null)
            {
                EditorUtility.DisplayProgressBar("Surgeo", "Preparing the rib", 0.75f);
                Mesh ribMesh = SceneRigBuilder.SaveMesh(ribScene, assetFolder, "Rib_Mesh");
                Bounds3 ribBounds = ribScene.ComputeBounds();
                var ribPosition = new Vector3(tableTop.x - 0.55f, tableTop.y - ribBounds.Min.y + 0.005f, tableTop.z - 0.2f);
                ribBody = SceneRigBuilder.CreateSoftBody(ribMesh, "Rib", "Cartilage", SimulationMode.Rigid, quality, ResolutionPreset.Low,
                    ribPosition, Quaternion.identity, boneMat, assetFolder, false, false, out BuildReport ribReport);
                ribBody.transform.SetParent(patientRoot.transform, true);
                ribBody.gameObject.AddComponent<GrabbableRigid>();
                LogReport("rib", ribReport);
            }

            // Foreign object: a small capsule between the skin and the liver under the middle of the patch.
            Bounds skinWorld = skinBody.WorldBounds;
            var foreign = new GameObject("Foreign Object");
            foreign.transform.position = new Vector3(skinWorld.center.x, skinWorld.max.y - 0.02f, skinWorld.center.z);
            foreign.transform.rotation = Quaternion.Euler(0f, 0f, 90f);
            var foreignRb = foreign.AddComponent<Rigidbody>();
            foreignRb.mass = 0.005f;
            foreignRb.interpolation = RigidbodyInterpolation.Interpolate;
            var foreignCollider = foreign.AddComponent<CapsuleCollider>();
            foreignCollider.radius = 0.005f;
            foreignCollider.height = 0.03f;
            SceneRigBuilder.Primitive(PrimitiveType.Capsule, foreign.transform, Vector3.zero, Quaternion.identity, new Vector3(0.01f, 0.015f, 0.01f), metalMat, "Visual");
            foreign.AddComponent<GrabbableRigid>().BreakForce = 100f;
            foreign.transform.SetParent(patientRoot.transform, true);

            assembly.Skin = skinBody;
            assembly.Organ = liverBody;
            assembly.Rib = ribBody;
            assembly.ForeignObject = foreignRb;
            var procedure = patientRoot.AddComponent<SurgeryProcedure>();
            procedure.Patient = assembly;

            // Rig, hands, tools.
            EditorUtility.DisplayProgressBar("Surgeo", "Building the rig", 0.9f);
            GameObject rig = SceneRigBuilder.CreateXRRig(new Vector3(0f, 0f, -0.35f));
            SceneRigBuilder.CreateHandTracking(rig.transform);
            PhysicsHandSettings settings = SceneRigBuilder.HandSettings(assetFolder);
            SceneRigBuilder.CreatePhysicsHand(Handedness.Left, settings, rig.transform, handMat, new Vector3(-0.2f, TableHeight + 0.2f, 0.1f));
            SceneRigBuilder.CreatePhysicsHand(Handedness.Right, settings, rig.transform, handMat, new Vector3(0.2f, TableHeight + 0.2f, 0.1f));
            int toolLayer = SurgeoEditorUtil.LayerOrDefault(SurgeoLayerSetup.SurgicalToolLayer);
            Quaternion toolRot = Quaternion.Euler(0f, 0f, 90f);
            float toolZ = tableTop.z - TableSize.z * 0.5f + 0.1f;
            var tools = new List<SurgicalTool>
            {
                SceneRigBuilder.CreateScalpel(new Vector3(-0.35f, TableHeight + 0.03f, toolZ), toolRot, metalMat, bladeMat, toolLayer),
                SceneRigBuilder.CreateForceps(new Vector3(-0.2f, TableHeight + 0.03f, toolZ), toolRot, metalMat, toolLayer),
                SceneRigBuilder.CreateProbe(new Vector3(-0.05f, TableHeight + 0.03f, toolZ), toolRot, metalMat, toolLayer)
            };
            SceneRigBuilder.CreateToolRack(tools);
            SceneRigBuilder.CreateLogger("surgery_demo");
            SceneRigBuilder.CreateNote("Surgery demo", Instructions);

            // Operating room, lamps, reflections, post processing and the desktop camera (DLSS 5 friendly).
            EditorUtility.DisplayProgressBar("Surgeo", "Building the operating room", 0.95f);
            // The drape lies over the skin and the liver with an opening over the operating site.
            string sceneName = Path.GetFileNameWithoutExtension(scenePath);
            string roomFolder = OperatingRoomBuilder.AssetFolderFor(sceneName);
            var patientRenderers = new List<Renderer> { skinBody.GetComponent<Renderer>(), liverBody.GetComponent<Renderer>() };
            OperatingRoomBuilder.Build(tableTop, TableSize, rig.GetComponentInChildren<Camera>(), true, patientRenderers, roomFolder);
            OperatingRoomBuilder.BakeReflections(roomFolder, sceneName);

            SceneRigBuilder.SaveScene(scene, scenePath);
            AssetDatabase.SaveAssets();
            EditorUtility.ClearProgressBar();
            return assembly;
        }

        private static void LogReport(string what, BuildReport report)
        {
            if (report == null) return;
            if (!report.Success) Debug.LogWarning("Surgeo: " + what + " generated with errors.\n" + report.Summary());
            else Debug.Log("Surgeo: " + what + ": " + report.TotalParticles + " particles, " + report.SimulationTriangles + " simulation triangles, estimated " + report.EstimatedQuestCostMs().ToString("0.0") + " ms.");
        }

        public const string Instructions =
            "Surgery demo: an abdomen skin patch (BodyParts3D) over a liver segment with a small foreign object between them.\n" +
            "Goal: make an incision with the scalpel (a slicing motion, no button), open the wound with the fingers or the forceps, take the object out.\n" +
            "The SurgeryProcedure component reports the steps (incision, wound opened, object removed); the ResearchSessionLogger can record the session.\n" +
            "Editor controls: mouse moves the right hand, scroll = distance, Q/E = roll, right mouse button = flip palm, keys 1 to 5 curl the fingers, Space = pinch.\n" +
            "The skin patch rim is pinned by SoftBodyRimAnchor; the rib is a rigid body; nothing in the scene is anatomy specific physics.\n" +
            "Desktop (no headset): F1 to F4 = views, middle mouse drag = orbit, Shift + middle drag = pan, W/S = closer or farther, A/D/R/F = move the view, F8 = SMAA on or off (keep it off for DLSS 5).";
    }
}
