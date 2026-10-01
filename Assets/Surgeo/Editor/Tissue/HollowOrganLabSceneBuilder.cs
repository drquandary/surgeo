using System;
using System.Collections.Generic;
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
    /// Builds the hollow organ lab scene: an appendix whose wall is a <see cref="LayeredTissueBody"/> with the
    /// <see cref="LayeredTissueSpec.BowelWall"/> layers, on a padded table in the operating room, a scripted scalpel and
    /// grasper and the <see cref="HollowOrganLab"/> script. The appendix follows the centre line and calibre of the
    /// BodyParts3D appendix (SampleModels/BodyParts3D/appendix_FJ2565.obj, <see cref="HollowOrganMesh"/>); without that
    /// file a straight 70 mm tube with a closed tip stands in. The outer surface is saved as a mesh asset; the wall is
    /// built when the scene starts.
    /// Menu Surgeo > Tissue > Create Hollow Organ Lab Scene, or SurgeoRenderCheck -surgeo-build-scene organlab.
    /// </summary>
    public static class HollowOrganLabSceneBuilder
    {
        public const string ScenePath = "Assets/Surgeo/Scenes/HollowOrganLab.unity";
        public const string AssetFolder = "Assets/Surgeo/Scenes/HollowOrganLab";
        public const string SourceObj = "SampleModels/BodyParts3D/appendix_FJ2565.obj";
        public static readonly Vector3 TableTop = new Vector3(0f, 0.9f, 0.45f);
        public static readonly Vector3 TableSize = new Vector3(1.2f, 0.05f, 0.7f);
        public const float PadThickness = 0.04f;
        public const float Spacing = 0.0015f;

        [MenuItem("Surgeo/Tissue/Create Hollow Organ Lab Scene", priority = 91)]
        public static void CreateMenu()
        {
            if (!UnityEditor.SceneManagement.EditorSceneManager.SaveCurrentModifiedScenesIfUserWantsTo()) return;
            try { Build(ScenePath); }
            finally { EditorUtility.ClearProgressBar(); }
        }

        /// <summary>
        /// The organ's centre line (base to tip) and radii in lab space: the BodyParts3D appendix in metres, turned so
        /// the body's up (+z) is up (+y), centred on the origin. Returns the source name.
        /// </summary>
        public static string OrganLine(out Vector3[] line, out float[] radii)
        {
            string path = Path.GetFullPath(Path.Combine(Application.dataPath, "..", SourceObj));
            if (File.Exists(path))
            {
                MeshData src = ObjIO.Load(path);
                var pos = new Vec3[src.VertexCount];
                // Millimetres to metres; (x, y, z) to (x, z, -y), a rotation that takes the body's up to +y.
                for (int i = 0; i < pos.Length; i++) { Vec3 p = src.Positions[i]; pos[i] = new Vec3(p.x, p.z, -p.y) * 0.001f; }
                // The base (where it joins the caecum) is the end with the smallest x, as in the full body scene.
                Vec3 baseEnd = pos[0];
                foreach (Vec3 p in pos) if (p.x < baseEnd.x) baseEnd = p;
                HollowOrganMesh.Centreline(new MeshData(pos, src.Triangles, "appendix"), baseEnd, 24, 3, out Vec3[] c, out float[] r);
                Vec3 mid = Vec3.Zero;
                foreach (Vec3 p in c) mid += p;
                mid *= 1f / c.Length;
                line = new Vector3[c.Length];
                for (int i = 0; i < c.Length; i++) line[i] = CoreConvert.ToVector3(c[i] - mid);
                radii = r;
                return "BodyParts3D appendix FJ2565 (FMA14542)";
            }
            Debug.LogWarning("Surgeo: " + path + " not found; the hollow organ lab uses a straight tube.");
            line = new Vector3[15];
            radii = new float[15];
            for (int i = 0; i < 15; i++) { line[i] = new Vector3(-0.035f + 0.07f * i / 14f, 0f, 0f); radii[i] = 0.0045f; }
            return "straight tube (the BodyParts3D appendix file was not found)";
        }

        public static HollowOrganLab Build(string scenePath)
        {
            if (!SurgeoLayerSetup.IsSetUp()) SurgeoLayerSetup.SetupMenu();
            SurgeoRenderingSetup.EnsureReady();
            TissueMaterialLibrary.EnsureAll();
            SurgeoEditorUtil.EnsureFolder(AssetFolder);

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
            // A green towel under the organ (contrast).
            var towel = GameObject.CreatePrimitive(PrimitiveType.Cube);
            towel.name = "Towel";
            UnityEngine.Object.DestroyImmediate(towel.GetComponent<Collider>());
            towel.transform.position = new Vector3(TableTop.x, padTop + 0.0015f, TableTop.z);
            towel.transform.localScale = new Vector3(0.24f, 0.003f, 0.16f);
            towel.GetComponent<MeshRenderer>().sharedMaterial = TissueMaterialLibrary.Room("Drape");
            towel.isStatic = true;

            // ---- the organ: outer surface swept along the centre line, saved as a mesh asset
            string source = OrganLine(out Vector3[] line, out float[] radii);
            var cLine = new Vec3[line.Length];
            for (int i = 0; i < line.Length; i++) cLine[i] = CoreConvert.ToVec3(line[i]);
            MeshData surface = HollowOrganMesh.Sweep(cLine, radii, Spacing, true, "AppendixWall");
            Mesh mesh = CoreConvert.ToUnityMesh(surface);
            mesh.name = "AppendixWall";
            string meshPath = AssetFolder + "/AppendixWall.asset";
            AssetDatabase.DeleteAsset(meshPath);
            AssetDatabase.CreateAsset(mesh, meshPath);
            float low = float.MaxValue;
            for (int i = 0; i < line.Length; i++) low = Mathf.Min(low, line[i].y - radii[i]);

            LayeredTissueSpec spec = LayeredTissueSpec.BowelWall();
            // The muscle coat is under a little tension (illustrative), so an opened wall gapes.
            spec.Layers[0].InPlanePrestretch = 0.97f;
            spec.Layers[1].InPlanePrestretch = 0.97f;
            var organGo = new GameObject("Appendix (hollow organ wall)");
            organGo.transform.position = new Vector3(TableTop.x, padTop + 0.003f - low, TableTop.z);
            organGo.AddComponent<MeshFilter>();
            var mr = organGo.AddComponent<MeshRenderer>();
            var mats = new Material[spec.Layers.Count + 2];
            mats[0] = TissueMaterialLibrary.ForTissue("Bowel");
            for (int i = 0; i < spec.Layers.Count; i++) mats[1 + i] = TissueMaterialLibrary.ForTissue(spec.Layers[i].Look);
            mats[mats.Length - 1] = TissueMaterialLibrary.ForTissue("Mucosa");
            mr.sharedMaterials = mats;
            var body = organGo.AddComponent<SoftBodyObject>();
            body.Substeps = 6;
            body.ParallelConstraints = true;
            body.SolverIterations = 1;
            body.Cuttable = true;
            body.MinimumCutSpeed = 0f;
            body.SimulateWhenInvisible = true;
            body.CollisionLayers = 0; // held by its base and a soft support; the tools act through attachments
            var organ = organGo.AddComponent<LayeredTissueBody>();
            organ.SurfaceMesh = mesh;
            organ.Spec = spec;
            var renderer = organGo.AddComponent<LayeredTissueRenderer>();
            renderer.ShowRim = true;
            renderer.ShowBottom = true; // the mucosa, seen through an opened wall

            // ---- instruments (visual; the script cuts through ApplyCut and grips through attachments)
            Material steel = TissueMaterialLibrary.Room("BladeSteel");
            Vector3 site = organGo.transform.position;
            Transform scalpel = BuildScalpel(steel, out Transform scalpelBase, out Transform scalpelTip);
            scalpel.SetPositionAndRotation(site + new Vector3(-0.1f, 0.07f, -0.07f), Quaternion.LookRotation(Vector3.right, Vector3.up));
            Transform grasper = BuildGrasper(steel, out Transform jaw);
            grasper.SetPositionAndRotation(site + new Vector3(0.1f, 0.08f, 0.06f), Quaternion.LookRotation(Vector3.down, Vector3.right));

            // ---- rig, room, camera views
            GameObject rig = SceneRigBuilder.CreateXRRig(new Vector3(site.x, 0f, site.z - 0.8f));
            Camera camera = rig.GetComponentInChildren<Camera>();
            string sceneName = Path.GetFileNameWithoutExtension(scenePath);
            string roomFolder = OperatingRoomBuilder.AssetFolderFor(sceneName);
            OperatingRoomBuilder.Build(TableTop, TableSize, camera, false, null, roomFolder, site);
            var view = camera.GetComponent<DesktopViewController>();
            if (view == null) view = camera.gameObject.AddComponent<DesktopViewController>();
            view.MinDistance = 0.03f; // close views of a 9 mm organ
            Vector3 At(float f)
            {
                float total = 0f;
                for (int i = 1; i < line.Length; i++) total += Vector3.Distance(line[i - 1], line[i]);
                float target = f * total, run = 0f;
                for (int i = 1; i < line.Length; i++)
                {
                    float seg = Vector3.Distance(line[i - 1], line[i]);
                    if (run + seg >= target) return site + Vector3.Lerp(line[i - 1], line[i], (target - run) / Mathf.Max(seg, 1e-9f));
                    run += seg;
                }
                return site + line[line.Length - 1];
            }
            view.Views = new[]
            {
                new DesktopViewController.View { Name = "Overview", Pivot = site, Yaw = 0f, Pitch = 50f, Distance = 0.15f },
                new DesktopViewController.View { Name = "Incision", Pivot = At(0.52f), Yaw = 10f, Pitch = 58f, Distance = 0.055f },
                new DesktopViewController.View { Name = "Transection", Pivot = At(0.16f), Yaw = -30f, Pitch = 38f, Distance = 0.06f },
                new DesktopViewController.View { Name = "Removal", Pivot = site + new Vector3(0.005f, 0.012f, 0f), Yaw = 10f, Pitch = 28f, Distance = 0.15f },
                new DesktopViewController.View { Name = "Room", Pivot = site, Yaw = -35f, Pitch = 25f, Distance = 1.6f }
            };
            DesktopViewController.View v0 = view.Views[0];
            Quaternion camRot = Quaternion.Euler(v0.Pitch, v0.Yaw, 0f);
            camera.transform.SetPositionAndRotation(v0.Pivot - camRot * Vector3.forward * v0.Distance, camRot);

            // ---- script and panel
            var labGo = new GameObject("Hollow Organ Lab");
            var lab = labGo.AddComponent<HollowOrganLab>();
            lab.Organ = organ;
            lab.Scalpel = scalpel; lab.ScalpelBase = scalpelBase; lab.ScalpelTip = scalpelTip;
            lab.Grasper = grasper; lab.GrasperJaw = jaw;
            lab.Director = view;
            lab.Centreline = line;
            lab.Radii = radii;

            SceneRigBuilder.CreateNote("Hollow organ lab", Instructions + "\nOrgan: " + source + ".");
            OperatingRoomBuilder.BakeReflections(roomFolder, sceneName);
            SceneRigBuilder.SaveScene(scene, scenePath);
            AssetDatabase.SaveAssets();
            Debug.Log("Surgeo: hollow organ lab saved to " + scenePath + " (" + source + ", " + surface.VertexCount + " surface vertices).");
            return lab;
        }

        public const string Instructions =
            "Hollow organ lab: an appendix whose wall (serosa and longitudinal muscle, circular muscle, submucosa and mucosa) is built as layered tetrahedral tissue.\n" +
            "P plays the script (a cut into the muscle coat, a second pass into the lumen, a transection near the base in one stroke, the free piece lifted away), Backspace rebuilds, H hides the panel.\n" +
            "F1 overview, F2 incision, F3 transection, F4 removal. Wall thicknesses and materials are illustrative values, not measurements.";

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
