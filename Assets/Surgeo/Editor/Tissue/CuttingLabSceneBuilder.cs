using System;
using Surgeo.Core.Tissue;
using Surgeo.Demo;
using Surgeo.Editor.Rendering;
using Surgeo.Runtime;
using UnityEditor;
using UnityEditor.SceneManagement;
using UnityEngine;
using UnityEngine.SceneManagement;

namespace Surgeo.Editor.Tissue
{
    /// <summary>
    /// Builds the layered cutting lab scene: a 10 x 8 cm patch of abdominal wall (skin 2.5 mm, fat 18 mm, fascia 1 mm,
    /// muscle 10 mm; a <see cref="LayeredTissueBody"/>) on a padded table in the operating room, drapes on three sides
    /// (the near side stays open as a cutaway that shows the layers), a scripted scalpel, two retractors and the
    /// <see cref="CuttingLab"/> script with its panel. The tissue itself is built when the scene starts (about a tenth
    /// of a second), so the saved scene holds only the settings.
    /// Menu Surgeo > Tissue > Create Layered Cutting Lab Scene, batch mode BuildFromCommandLine, or
    /// SurgeoRenderCheck -surgeo-build-scene cuttinglab.
    /// </summary>
    public static class CuttingLabSceneBuilder
    {
        public const string ScenePath = "Assets/Surgeo/Scenes/LayeredCuttingLab.unity";
        public static readonly Vector3 TableTop = new Vector3(0f, 0.9f, 0.45f);
        public static readonly Vector3 TableSize = new Vector3(1.2f, 0.05f, 0.7f);
        public const float PadThickness = 0.04f;

        [MenuItem("Surgeo/Tissue/Create Layered Cutting Lab Scene", priority = 90)]
        public static void CreateMenu()
        {
            if (!EditorSceneManager.SaveCurrentModifiedScenesIfUserWantsTo()) return;
            try { Build(ScenePath); }
            finally { EditorUtility.ClearProgressBar(); }
        }

        /// <summary>Batch mode: -executeMethod Surgeo.Editor.Tissue.CuttingLabSceneBuilder.BuildFromCommandLine</summary>
        public static void BuildFromCommandLine()
        {
            int code = 1;
            try { code = Build(ScenePath) != null ? 0 : 1; }
            catch (Exception e) { Debug.LogException(e); }
            finally { EditorUtility.ClearProgressBar(); }
            EditorApplication.Exit(code);
        }

        public static CuttingLab Build(string scenePath)
        {
            if (!SurgeoLayerSetup.IsSetUp()) SurgeoLayerSetup.SetupMenu();
            SurgeoRenderingSetup.EnsureReady();
            TissueMaterialLibrary.EnsureAll();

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

            // ---- the tissue
            LayeredTissueSpec spec = LayeredTissueSpec.AbdominalWall();
            var tissueGo = new GameObject("Abdominal Wall Patch (layered tissue)");
            tissueGo.transform.position = new Vector3(TableTop.x, padTop + spec.TotalThickness, TableTop.z);
            tissueGo.AddComponent<MeshFilter>();
            var mr = tissueGo.AddComponent<MeshRenderer>();
            var mats = new Material[spec.Layers.Count + 2];
            mats[0] = TissueMaterialLibrary.ForTissue("Skin");
            for (int i = 0; i < spec.Layers.Count; i++) mats[1 + i] = TissueMaterialLibrary.ForTissue(spec.Layers[i].Look);
            mats[mats.Length - 1] = TissueMaterialLibrary.ForTissue("Muscle");
            mr.sharedMaterials = mats;
            var body = tissueGo.AddComponent<SoftBodyObject>();
            body.Substeps = 6;
            body.ParallelConstraints = true;
            body.SolverIterations = 1;
            body.Cuttable = true;
            body.MinimumCutSpeed = 0f;
            body.SimulateWhenInvisible = true;
            body.CollisionLayers = 0; // the bottom is pinned on the pad; the tools grip through attachments
            var tissue = tissueGo.AddComponent<LayeredTissueBody>();
            tissue.Width = 0.10f;
            tissue.Length = 0.08f;
            tissue.Spacing = 0.004f;
            tissue.Spec = spec;
            var renderer = tissueGo.AddComponent<LayeredTissueRenderer>();
            renderer.ShowRim = true;
            renderer.ShowBottom = false;

            // ---- drapes on three sides (far, left, right); the near side (-z) stays open as a cutaway
            Material drape = TissueMaterialLibrary.Room("Drape");
            Vector3 c = tissueGo.transform.position;
            float w = tissue.Width, l = tissue.Length, overlap = 0.006f, thick = 0.003f;
            Drape("Drape far", c + new Vector3(0f, thick * 0.5f + 0.0005f, l * 0.5f + 0.1f - overlap), new Vector3(w + 0.44f, thick, 0.2f), drape);
            Drape("Drape left", c + new Vector3(-(w * 0.5f + 0.1f - overlap), thick * 0.5f + 0.0005f, 0f), new Vector3(0.2f, thick, l), drape);
            Drape("Drape right", c + new Vector3(w * 0.5f + 0.1f - overlap, thick * 0.5f + 0.0005f, 0f), new Vector3(0.2f, thick, l), drape);

            // ---- instruments (visual only: the script cuts through ApplyCut and grips through attachments)
            Material steel = TissueMaterialLibrary.Room("BladeSteel");
            Transform scalpel = BuildScalpel(steel, out Transform scalpelBase, out Transform scalpelTip);
            scalpel.SetPositionAndRotation(c + new Vector3(-0.09f, 0.06f, -0.08f), Quaternion.LookRotation(Vector3.right, Vector3.up));
            Transform retractorA = BuildRetractor("Retractor A", steel, out Transform bladeA);
            Transform retractorB = BuildRetractor("Retractor B", steel, out Transform bladeB);
            retractorA.SetPositionAndRotation(c + new Vector3(0.02f, 0.05f, 0.09f), Quaternion.LookRotation(Vector3.back, Vector3.up));
            retractorB.SetPositionAndRotation(c + new Vector3(-0.02f, 0.05f, -0.09f), Quaternion.LookRotation(Vector3.forward, Vector3.up));

            // ---- rig, room, camera views
            Vector3 site = c;
            GameObject rig = SceneRigBuilder.CreateXRRig(new Vector3(site.x, 0f, site.z - 0.8f));
            Camera camera = rig.GetComponentInChildren<Camera>();
            string sceneName = System.IO.Path.GetFileNameWithoutExtension(scenePath);
            string roomFolder = OperatingRoomBuilder.AssetFolderFor(sceneName);
            OperatingRoomBuilder.Build(TableTop, TableSize, camera, false, null, roomFolder, site);
            var view = camera.GetComponent<DesktopViewController>();
            if (view == null) view = camera.gameObject.AddComponent<DesktopViewController>();
            view.Views = new[]
            {
                new DesktopViewController.View { Name = "Overview", Pivot = site, Yaw = 0f, Pitch = 55f, Distance = 0.24f },
                new DesktopViewController.View { Name = "Close up", Pivot = site + new Vector3(0f, -0.003f, 0f), Yaw = 8f, Pitch = 60f, Distance = 0.13f },
                new DesktopViewController.View { Name = "Cutaway", Pivot = site + new Vector3(0f, -0.012f, -0.025f), Yaw = 25f, Pitch = 30f, Distance = 0.19f },
                new DesktopViewController.View { Name = "Room", Pivot = site, Yaw = -35f, Pitch = 25f, Distance = 1.6f },
                // Not on a key; -surgeo-view 5: down into the retracted wound from above.
                new DesktopViewController.View { Name = "Into the wound", Pivot = site + new Vector3(0f, -0.006f, 0f), Yaw = 20f, Pitch = 72f, Distance = 0.12f }
            };
            DesktopViewController.View v0 = view.Views[0];
            Quaternion camRot = Quaternion.Euler(v0.Pitch, v0.Yaw, 0f);
            camera.transform.SetPositionAndRotation(v0.Pivot - camRot * Vector3.forward * v0.Distance, camRot);

            // ---- script and panel
            var labGo = new GameObject("Cutting Lab");
            var lab = labGo.AddComponent<CuttingLab>();
            lab.Tissue = tissue;
            lab.Scalpel = scalpel; lab.ScalpelBase = scalpelBase; lab.ScalpelTip = scalpelTip;
            lab.RetractorA = retractorA; lab.RetractorABlade = bladeA;
            lab.RetractorB = retractorB; lab.RetractorBBlade = bladeB;
            lab.Director = view;

            SceneRigBuilder.CreateNote("Layered cutting lab", Instructions);
            OperatingRoomBuilder.BakeReflections(roomFolder, sceneName);
            SceneRigBuilder.SaveScene(scene, scenePath);
            AssetDatabase.SaveAssets();
            Debug.Log("Surgeo: layered cutting lab saved to " + scenePath + ".");
            return lab;
        }

        public const string Instructions =
            "Layered cutting lab: a 10 x 8 cm patch of abdominal wall (skin, fat, fascia, muscle) built as layered tetrahedral tissue.\n" +
            "P plays the script (incision into the fat, gape, deepening pass, retraction, a curved skin incision), Backspace rebuilds the tissue, H hides the panel.\n" +
            "F1 overview, F2 close up, F3 cutaway (the open near side shows the layers), F4 room. Layer thicknesses are illustrative values, not measurements.";

        private static void Drape(string name, Vector3 centre, Vector3 size, Material material)
        {
            var go = GameObject.CreatePrimitive(PrimitiveType.Cube);
            go.name = name;
            UnityEngine.Object.DestroyImmediate(go.GetComponent<Collider>());
            go.transform.position = centre;
            go.transform.localScale = size;
            go.GetComponent<MeshRenderer>().sharedMaterial = material;
            go.isStatic = true;
        }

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

        /// <summary>Retractor: handle along +z, blade hanging down (-y) at the far end; Blade child at the blade's lower middle.</summary>
        private static Transform BuildRetractor(string name, Material steel, out Transform bladePoint)
        {
            var root = new GameObject(name + " (scripted)").transform;
            Part(PrimitiveType.Cube, root, "Handle", new Vector3(0f, 0f, -0.06f), Quaternion.identity, new Vector3(0.007f, 0.0025f, 0.12f), steel);
            Part(PrimitiveType.Cube, root, "Blade", new Vector3(0f, -0.011f, 0.0f), Quaternion.identity, new Vector3(0.018f, 0.022f, 0.0015f), steel);
            bladePoint = new GameObject("Blade Point").transform;
            bladePoint.SetParent(root, false);
            bladePoint.localPosition = new Vector3(0f, -0.02f, 0f);
            return root;
        }
    }
}
