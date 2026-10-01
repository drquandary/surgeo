using System.Collections.Generic;
using System.Linq;
using UnityEditor;
using UnityEditor.SceneManagement;
using UnityEngine;
using UnityEngine.SceneManagement;
using Surgeo.Core.Deformable;
using Surgeo.Editor.Rendering;
using Surgeo.Runtime;

namespace Surgeo.Editor.BodyParts3D
{
    /// <summary>
    /// Surgeo > BodyParts3D > Create Anatomy Overview Scene: every BodyParts3D part (all 2,234, visual only) with its
    /// tissue material, standing in the operating room, grouped by look under "BodyParts3D Patient". Skin, hair,
    /// muscle and tendon start hidden so the organs, vessels, nerves and skeleton show; switch the groups on in the
    /// Hierarchy. The desktop views (F1 to F4) show the front, the torso, the right side and the kidneys from behind.
    /// A camera at the front sees the patient's right on the left of the picture, so the liver appears on the left.
    /// </summary>
    public static class AnatomyOverviewSceneBuilder
    {
        public const string ScenePath = "Assets/Surgeo/Scenes/AnatomyOverview.unity";
        /// <summary>The catalog frame puts the soles about 8 cm below Y = 0; the patient root lifts them onto the floor.</summary>
        public const float FloorLift = 0.08f;
        /// <summary>Hidden at the start: the outer layers, and the fibrous sheets (linea alba, iliotibial tract) that float without the muscles.</summary>
        public static readonly string[] HiddenLooks = { "Skin", "Hair", "Muscle", "Tendon" };

        [MenuItem("Surgeo/BodyParts3D/Create Anatomy Overview Scene", priority = 73)]
        public static void CreateMenu()
        {
            if (!EditorUtility.DisplayDialog("Surgeo", "Create the anatomy overview scene? It imports all 2,234 BodyParts3D meshes the first time (a few minutes). The current scene must be saved first.", "Create", "Cancel")) return;
            if (!EditorSceneManager.SaveCurrentModifiedScenesIfUserWantsTo()) return;
            try { Build(ScenePath); }
            finally { EditorUtility.ClearProgressBar(); }
        }

        /// <summary>Builds and saves the scene; returns the number of parts placed.</summary>
        public static int Build(string scenePath)
        {
            BodyPartCatalog catalog = BodyParts3DCatalogBuilder.Load();
            if (catalog == null || catalog.Count == 0 || catalog.Parts.Any(p => p.Mesh == null))
                catalog = BodyParts3DCatalogBuilder.BuildCatalog(BodyParts3DCatalogBuilder.RootOf(catalog), true);
            if (catalog == null || catalog.Count == 0) { Debug.LogError("Surgeo: no BodyParts3D catalog; see SampleModels/BodyParts3D/BP3D_4.0/README.md."); return 0; }

            Scene scene = SceneRigBuilder.NewScene();
            SceneRigBuilder.CreateGround(0f, TissueMaterialLibrary.Room("Floor"));
            var root = new GameObject(BodyPartBrowserWindow.RootName);
            root.transform.position = new Vector3(0f, FloorLift, 0f);
            int placed = 0;
            foreach (IGrouping<string, BodyPartEntry> group in catalog.Parts.Where(p => p.Mesh != null).GroupBy(p => p.Look).OrderBy(g => g.Key))
            {
                var g = new GameObject(group.Key);
                g.transform.SetParent(root.transform, false);
                foreach (BodyPartEntry part in group.OrderBy(p => p.Id))
                {
                    GameObject go = catalog.Instantiate(part.Id, g.transform);
                    if (go == null) continue;
                    go.isStatic = true;
                    placed++;
                }
                if (System.Array.IndexOf(HiddenLooks, group.Key) >= 0) g.SetActive(false);
            }

            var cameraGo = new GameObject("Main Camera") { tag = "MainCamera" };
            var camera = cameraGo.AddComponent<Camera>();
            cameraGo.AddComponent<AudioListener>();
            // The room's lamps aim at the abdomen; there is no table, so no drape.
            Vector3 abdomen = new Vector3(0f, 1.0f + FloorLift, -0.1f);
            OperatingRoomBuilder.Build(abdomen - new Vector3(0f, 0.06f, 0f), new Vector3(0.6f, 0.05f, 0.4f), camera, false);
            var view = camera.GetComponent<DesktopViewController>();
            view.Views = new[]
            {
                new DesktopViewController.View { Name = "Front", Pivot = new Vector3(0f, 0.86f + FloorLift, -0.1f), Yaw = 0f, Pitch = 4f, Distance = 2.3f },
                new DesktopViewController.View { Name = "Torso", Pivot = new Vector3(0f, 1.15f + FloorLift, -0.1f), Yaw = 0f, Pitch = 6f, Distance = 0.95f },
                new DesktopViewController.View { Name = "Right side", Pivot = new Vector3(0f, 1.1f + FloorLift, -0.1f), Yaw = 90f, Pitch = 6f, Distance = 1.1f },
                new DesktopViewController.View { Name = "Kidneys from behind", Pivot = new Vector3(0f, 1.02f + FloorLift, -0.08f), Yaw = 180f, Pitch = 12f, Distance = 0.7f }
            };
            DesktopViewController.View v = view.Views[0];
            Quaternion rot = Quaternion.Euler(v.Pitch, v.Yaw, 0f);
            camera.transform.SetPositionAndRotation(v.Pivot - rot * Vector3.forward * v.Distance, rot);
            SceneRigBuilder.CreateNote("Anatomy overview",
                "All BodyParts3D parts (" + placed + ") with their tissue materials, grouped by look under " + BodyPartBrowserWindow.RootName + ". " +
                "Skin, Hair, Muscle and Tendon start hidden: tick them in the Hierarchy. The patient faces -Z; +X is the patient's left. " +
                "Surgeo > BodyParts3D > Part Browser adds single parts, also as soft bodies. " + BodyPartCatalog.Attribution + ".");

            string sceneName = System.IO.Path.GetFileNameWithoutExtension(scenePath);
            OperatingRoomBuilder.BakeReflections(OperatingRoomBuilder.AssetFolderFor(sceneName), sceneName);
            SceneRigBuilder.SaveScene(scene, scenePath);
            AssetDatabase.SaveAssets();
            Debug.Log("Surgeo: anatomy overview with " + placed + " parts saved to " + scenePath + ".");
            return placed;
        }
    }
}
