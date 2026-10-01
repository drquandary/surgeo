using System;
using System.IO;
using Surgeo.Core;
using Surgeo.Core.Geometry;
using Surgeo.Core.IO;
using Surgeo.Core.Tissue;
using Surgeo.Demo;
using Surgeo.Editor.Rendering;
using Surgeo.Runtime;
using UnityEditor;
using UnityEngine;
using UnityEngine.SceneManagement;

namespace Surgeo.Editor.Tissue
{
    /// <summary>
    /// Builds the solid organ lab scene: a kidney and a piece of liver (<see cref="SolidTissueBody"/>, surfaces wrapped
    /// from the BodyParts3D meshes in SampleModels with <see cref="OrganSurface.ShrinkWrap"/> and saved as mesh assets) on
    /// a padded table in the operating room, a scripted scalpel and grasper and the <see cref="SolidOrganLab"/> script.
    /// Menu Surgeo > Tissue > Create Solid Organ Lab Scene, or SurgeoRenderCheck -surgeo-build-scene solidlab.
    /// </summary>
    public static class SolidOrganLabSceneBuilder
    {
        public const string ScenePath = "Assets/Surgeo/Scenes/SolidOrganLab.unity";
        public const string AssetFolder = "Assets/Surgeo/Scenes/SolidOrganLab";
        public const string KidneyObj = "SampleModels/BodyParts3D/right_kidney_FJ3147.obj";
        public const string LiverObj = "SampleModels/BodyParts3D/liver_segment_FJ2824.obj";
        public static readonly Vector3 TableTop = new Vector3(0f, 0.9f, 0.45f);
        public static readonly Vector3 TableSize = new Vector3(1.2f, 0.05f, 0.7f);
        public const float PadThickness = 0.04f;

        [MenuItem("Surgeo/Tissue/Create Solid Organ Lab Scene", priority = 92)]
        public static void CreateMenu()
        {
            if (!UnityEditor.SceneManagement.EditorSceneManager.SaveCurrentModifiedScenesIfUserWantsTo()) return;
            try { Build(ScenePath); }
            finally { EditorUtility.ClearProgressBar(); }
        }

        /// <summary>
        /// The wrapped surface of a BodyParts3D organ in lab space (metres, centred on the origin): each source point
        /// (x, y, z) in millimetres goes through the rotation given as the rows of a matrix. Null when the file is missing.
        /// </summary>
        public static MeshData Wrap(string relativePath, Vector3 row0, Vector3 row1, Vector3 row2, float edge)
        {
            string path = Path.GetFullPath(Path.Combine(Application.dataPath, "..", relativePath));
            if (!File.Exists(path)) { Debug.LogWarning("Surgeo: " + path + " not found."); return null; }
            MeshData src = ObjIO.Load(path);
            var pos = new Vec3[src.VertexCount];
            Vec3 c = Vec3.Zero;
            for (int i = 0; i < pos.Length; i++)
            {
                Vec3 p = src.Positions[i];
                var v = new Vector3(p.x, p.y, p.z);
                pos[i] = new Vec3(Vector3.Dot(row0, v), Vector3.Dot(row1, v), Vector3.Dot(row2, v)) * 0.001f;
                c += pos[i];
            }
            c *= 1f / pos.Length;
            for (int i = 0; i < pos.Length; i++) pos[i] -= c;
            return OrganSurface.ShrinkWrap(new MeshData(pos, src.Triangles, Path.GetFileNameWithoutExtension(path)), edge);
        }

        public static SolidOrganLab Build(string scenePath)
        {
            if (!SurgeoLayerSetup.IsSetUp()) SurgeoLayerSetup.SetupMenu();
            SurgeoRenderingSetup.EnsureReady();
            TissueMaterialLibrary.EnsureAll();
            SurgeoEditorUtil.EnsureFolder(AssetFolder);

            // The kidney lies with its long axis (the body's up) along x and its thin side up: (x, y, z) to (z, y, -x).
            MeshData kidney = Wrap(KidneyObj, new Vector3(0, 0, 1), new Vector3(0, 1, 0), new Vector3(-1, 0, 0), 0.004f);
            // The liver piece keeps the body's up as up: (x, y, z) to (x, z, -y).
            MeshData liver = Wrap(LiverObj, new Vector3(1, 0, 0), new Vector3(0, 0, 1), new Vector3(0, -1, 0), 0.005f);
            if (kidney == null) kidney = ProceduralMeshes.IcoSphere(0.025f, 4, "kidney stand in");

            Scene scene = SceneRigBuilder.NewScene();
            SceneRigBuilder.CreateGround(0f, TissueMaterialLibrary.Room("Floor"));
            GameObject table = SceneRigBuilder.CreateTable(TableTop, TableSize, 0f, TissueMaterialLibrary.Room("Steel"));
            var pad = GameObject.CreatePrimitive(PrimitiveType.Cube);
            pad.name = "Table Pad";
            pad.transform.SetParent(table.transform, false);
            pad.transform.position = TableTop + new Vector3(0f, PadThickness * 0.5f, 0f);
            pad.transform.localScale = new Vector3(TableSize.x - 0.02f, PadThickness, TableSize.z - 0.02f);
            pad.GetComponent<MeshRenderer>().sharedMaterial = TissueMaterialLibrary.Room("TablePad");
            pad.isStatic = true;
            float padTop = TableTop.y + PadThickness;
            var towel = GameObject.CreatePrimitive(PrimitiveType.Cube);
            towel.name = "Towel";
            UnityEngine.Object.DestroyImmediate(towel.GetComponent<Collider>());
            towel.transform.position = new Vector3(TableTop.x, padTop + 0.0015f, TableTop.z);
            towel.transform.localScale = new Vector3(0.36f, 0.003f, 0.22f);
            towel.GetComponent<MeshRenderer>().sharedMaterial = TissueMaterialLibrary.Room("Drape");
            towel.isStatic = true;

            SolidTissueBody kidneyBody = Organ("Kidney (solid organ)", kidney, SolidTissueSpec.Kidney(), "Kidney", "Spleen", new Vector3(TableTop.x - 0.075f, 0f, TableTop.z), padTop);
            SolidTissueBody liverBody = liver != null
                ? Organ("Liver piece (solid organ)", liver, SolidTissueSpec.Liver(), "Liver", "Spleen", new Vector3(TableTop.x + 0.085f, 0f, TableTop.z), padTop)
                : null;

            Material steel = TissueMaterialLibrary.Room("BladeSteel");
            Vector3 site = new Vector3(TableTop.x, padTop + 0.03f, TableTop.z);
            Transform scalpel = BuildScalpel(steel, out Transform scalpelBase, out Transform scalpelTip);
            scalpel.SetPositionAndRotation(site + new Vector3(-0.12f, 0.08f, -0.09f), Quaternion.LookRotation(Vector3.right, Vector3.up));
            Transform grasper = BuildGrasper(steel, out Transform jaw);
            grasper.SetPositionAndRotation(site + new Vector3(0.0f, 0.1f, 0.09f), Quaternion.LookRotation(Vector3.down, Vector3.right));

            GameObject rig = SceneRigBuilder.CreateXRRig(new Vector3(site.x, 0f, site.z - 0.8f));
            Camera camera = rig.GetComponentInChildren<Camera>();
            string sceneName = Path.GetFileNameWithoutExtension(scenePath);
            string roomFolder = OperatingRoomBuilder.AssetFolderFor(sceneName);
            OperatingRoomBuilder.Build(TableTop, TableSize, camera, false, null, roomFolder, site);
            var view = camera.GetComponent<DesktopViewController>();
            if (view == null) view = camera.gameObject.AddComponent<DesktopViewController>();
            view.MinDistance = 0.03f;
            Vector3 k = kidneyBody.transform.position;
            Vector3 l = liverBody != null ? liverBody.transform.position : site;
            view.Views = new[]
            {
                new DesktopViewController.View { Name = "Overview", Pivot = site, Yaw = 0f, Pitch = 50f, Distance = 0.3f },
                new DesktopViewController.View { Name = "Kidney", Pivot = k, Yaw = 10f, Pitch = 60f, Distance = 0.115f },
                new DesktopViewController.View { Name = "Kidney pole", Pivot = k + new Vector3(-0.03f, 0f, 0f), Yaw = -35f, Pitch = 35f, Distance = 0.17f },
                new DesktopViewController.View { Name = "Liver", Pivot = l, Yaw = 20f, Pitch = 40f, Distance = 0.24f },
                new DesktopViewController.View { Name = "Room", Pivot = site, Yaw = -35f, Pitch = 25f, Distance = 1.6f }
            };
            DesktopViewController.View v0 = view.Views[0];
            Quaternion camRot = Quaternion.Euler(v0.Pitch, v0.Yaw, 0f);
            camera.transform.SetPositionAndRotation(v0.Pivot - camRot * Vector3.forward * v0.Distance, camRot);

            var labGo = new GameObject("Solid Organ Lab");
            var lab = labGo.AddComponent<SolidOrganLab>();
            lab.Kidney = kidneyBody;
            lab.Liver = liverBody;
            lab.Scalpel = scalpel; lab.ScalpelBase = scalpelBase; lab.ScalpelTip = scalpelTip;
            lab.Grasper = grasper; lab.GrasperJaw = jaw;
            lab.Director = view;

            SceneRigBuilder.CreateNote("Solid organ lab", Instructions);
            OperatingRoomBuilder.BakeReflections(roomFolder, sceneName);
            SceneRigBuilder.SaveScene(scene, scenePath);
            AssetDatabase.SaveAssets();
            Debug.Log("Surgeo: solid organ lab saved to " + scenePath + " (kidney " + kidney.VertexCount + " surface vertices" + (liver != null ? ", liver " + liver.VertexCount : "") + ").");
            return lab;
        }

        private static SolidTissueBody Organ(string name, MeshData surface, SolidTissueSpec spec, string capsuleLook, string cutLook, Vector3 at, float padTop)
        {
            Mesh mesh = CoreConvert.ToUnityMesh(surface);
            mesh.name = surface.Name;
            string meshPath = AssetFolder + "/" + SurgeoEditorUtil.SafeName(surface.Name) + ".asset";
            AssetDatabase.DeleteAsset(meshPath);
            AssetDatabase.CreateAsset(mesh, meshPath);
            float low = float.MaxValue;
            foreach (Vec3 p in surface.Positions) low = Mathf.Min(low, p.y);
            var go = new GameObject(name);
            go.transform.position = new Vector3(at.x, padTop + 0.002f - low, at.z);
            go.AddComponent<MeshFilter>();
            var mr = go.AddComponent<MeshRenderer>();
            mr.sharedMaterials = new[] { TissueMaterialLibrary.ForTissue(capsuleLook), TissueMaterialLibrary.ForTissue(cutLook) };
            var body = go.AddComponent<SoftBodyObject>();
            body.Substeps = 6;
            body.SolverIterations = 1;
            body.ParallelConstraints = true;
            body.Cuttable = true;
            body.MinimumCutSpeed = 0f;
            body.SimulateWhenInvisible = true;
            body.CollisionLayers = 0; // held by a soft support; the tools act through attachments
            var organ = go.AddComponent<SolidTissueBody>();
            organ.SurfaceMesh = mesh;
            organ.Spec = spec;
            go.AddComponent<SolidTissueRenderer>();
            return organ;
        }

        public const string Instructions =
            "Solid organ lab: a kidney and a piece of liver, each a closed surface held in shape by internal links (after the ISPC method), cuttable at any depth and through.\n" +
            "P plays the script (a 5 mm and a 15 mm incision in the kidney, the lower pole cut off and lifted away, the end of the liver piece cut off), Backspace rebuilds, H hides the panel.\n" +
            "F1 overview, F2 kidney, F3 kidney pole, F4 liver. Materials are illustrative (the Liver preset stands in for kidney tissue).";

        private static GameObject Part(PrimitiveType type, Transform parent, string name, Vector3 localPosition, Quaternion localRotation, Vector3 localScale, Material material)
        {
            var go = GameObject.CreatePrimitive(type);
            go.name = name;
            UnityEngine.Object.DestroyImmediate(go.GetComponent<Collider>());
            go.transform.SetParent(parent, false);
            go.transform.localPosition = localPosition;
            go.transform.localRotation = localRotation;
            go.transform.localScale = localScale;
            go.GetComponent<MeshRenderer>().sharedMaterial = material;
            return go;
        }

        /// <summary>Scalpel: +z from the handle to the blade, blade face normal +x, cutting edge from Base (heel) to Tip (point).</summary>
        private static Transform BuildScalpel(Material steel, out Transform edgeBase, out Transform edgeTip)
        {
            var root = new GameObject("Scalpel (scripted)").transform;
            Part(PrimitiveType.Cylinder, root, "Handle", new Vector3(0f, 0f, -0.05f), Quaternion.Euler(90f, 0f, 0f), new Vector3(0.011f, 0.06f, 0.011f), steel);
            Part(PrimitiveType.Cube, root, "Blade", new Vector3(0f, -0.002f, 0.027f), Quaternion.identity, new Vector3(0.0008f, 0.011f, 0.036f), steel);
            edgeBase = new GameObject("Base").transform;
            edgeBase.SetParent(root, false);
            edgeBase.localPosition = new Vector3(0f, -0.0075f, 0.012f);
            edgeTip = new GameObject("Tip").transform;
            edgeTip.SetParent(root, false);
            edgeTip.localPosition = new Vector3(0f, -0.0075f, 0.045f);
            return root;
        }

        /// <summary>Grasper: shaft along +z to the jaws; Jaw child between the jaw tips.</summary>
        private static Transform BuildGrasper(Material steel, out Transform jawPoint)
        {
            var root = new GameObject("Grasper (scripted)").transform;
            Part(PrimitiveType.Cylinder, root, "Shaft", new Vector3(0f, 0f, -0.06f), Quaternion.Euler(90f, 0f, 0f), new Vector3(0.005f, 0.06f, 0.005f), steel);
            Part(PrimitiveType.Cube, root, "Jaw A", new Vector3(0.0018f, 0f, 0.006f), Quaternion.Euler(0f, 6f, 0f), new Vector3(0.0012f, 0.003f, 0.013f), steel);
            Part(PrimitiveType.Cube, root, "Jaw B", new Vector3(-0.0018f, 0f, 0.006f), Quaternion.Euler(0f, -6f, 0f), new Vector3(0.0012f, 0.003f, 0.013f), steel);
            jawPoint = new GameObject("Jaw").transform;
            jawPoint.SetParent(root, false);
            jawPoint.localPosition = new Vector3(0f, 0f, 0.011f);
            return root;
        }
    }
}
