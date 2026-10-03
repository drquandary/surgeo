using System;
using System.Collections.Generic;
using System.Linq;
using UnityEditor;
using UnityEditor.SceneManagement;
using UnityEngine;
using UnityEngine.Rendering;
using UnityEngine.SceneManagement;
using Surgeo.Core;
using Surgeo.Core.Deformable;
using Surgeo.Core.Geometry;
using Surgeo.Core.Spatial;
using Surgeo.Core.Tissue;
using Surgeo.Core.Topology;
using Surgeo.Demo;
using Surgeo.Editor.Rendering;
using Surgeo.Runtime;
// UnityEngine also declares a SimulationMode (Physics.simulationMode); the alias keeps the Surgeo enum unambiguous.
using SimulationMode = Surgeo.Core.Deformable.SimulationMode;

namespace Surgeo.Editor.BodyParts3D
{
    /// <summary>
    /// Surgeo > BodyParts3D > Create Full Body Appendectomy Scene: every BodyParts3D part (2,234) with its tissue
    /// material lying on the operating table, and a simplified open appendectomy that the ScriptedSurgeon plays with
    /// visible instruments (key P) while AppendectomyProcedure recognises the steps.
    ///
    /// What is simulated: a window of the real skin around a low right iliac (Lanz type) incision is cut out of the
    /// static skin and of the right external oblique under it and becomes one layered abdominal wall
    /// (<see cref="LayeredTissueBody"/>: skin, fat, fascia, muscle, each column as thick as the skin to the back of the
    /// external oblique there) whose rim is pinned to the static rest (same vertices as the skin, so no seam). The
    /// appendix is a hollow organ wall (a layered Shell swept along the BodyParts3D appendix) with its open base rim
    /// pinned; the terminal ileum in front of it (two parts) are volume soft bodies held at their far ends; the right
    /// kidney and a liver segment are cuttable volumetric organs (<see cref="VolumetricOrganBody"/>) held where they lie.
    /// All other parts are static meshes: they do not move and nothing collides with them. The anatomy decides the
    /// plan: the incision follows the skin surface, the grasp and cut points follow the appendix axis near its base.
    ///
    /// Frames: the patient root's local space is the catalog frame (X = patient's left, Y = up, Z = posterior,
    /// metres). The root turns it so the patient lies on the back with the head at +x; the patient's left is -z.
    /// The surgeon stands on the patient's right (+z side), the usual side for an appendectomy.
    /// </summary>
    public static class FullBodySurgerySceneBuilder
    {
        public const string ScenePath = "Assets/Surgeo/Scenes/FullBodyAppendectomy.unity";
        public const string AssetFolder = "Assets/Surgeo/Generated/FullBodySurgery";

        public const string SkinId = "FJ2810";
        public const string ExternalObliqueId = "FJ1452"; // right external oblique
        public const string AppendixId = "FJ2565";
        public static readonly string[] IleumIds = { "FJ2598", "FJ2599" }; // distal part of ileum, ileocecal junction
        public const string KidneyId = "FJ3147"; // right kidney
        public const string LiverSegmentId = "FJ2824"; // hepatovenous segment VIII (the organ cutting lab's liver piece)
        /// <summary>Edge length of the wrapped organ surfaces (OrganSurface.ShrinkWrap), as in the organ cutting lab.</summary>
        public const float OrganWrapEdge = 0.0025f;
        /// <summary>Ring spacing of the swept appendix wall (HollowOrganMesh.Sweep), as in the hollow organ lab.</summary>
        public const float AppendixSpacing = 0.0015f;
        /// <summary>Range of the per column wall thickness, as a factor of the spec's total thickness.</summary>
        public const float MinThicknessScale = 0.4f, MaxThicknessScale = 2.5f;

        // The plan in the BodyParts3D source frame (millimetres: x left, y posterior, z up), converted with SourceToCatalog.
        /// <summary>Centre of the incision on the body surface (source x, source z): over the base of the appendix.</summary>
        public static readonly Vector2 IncisionCentreMm = new Vector2(-82f, 876f);
        public const float IncisionLengthMm = 56f;
        /// <summary>Window cut out of skin and muscle (source x range, source z range).</summary>
        public static readonly Vector4 WindowMm = new Vector4(-135f, -30f, 838f, 922f);
        /// <summary>Only triangles in front of this depth (source y, mm) belong to the window (the front of the body).</summary>
        public const float SkinWindowMaxYMm = -120f, MuscleWindowMaxYMm = -140f;

        public const float TableHeight = 0.8f;
        public static readonly Vector3 TableSize = new Vector3(2.1f, 0.05f, 0.9f);
        public const float PadThickness = 0.02f;
        /// <summary>Parts that reach through the outer skin are pushed this far under it (see SkinConformer).</summary>
        public const float ConformDepth = 0.0015f;
        /// <summary>A part higher than this outside the skin lies in a body opening (orbit, nose, mouth), not through the skin: left alone.</summary>
        public const float ConformMaxProtrusion = 0.012f;
        /// <summary>Only the body below the chin is conformed (catalog height, metres): the face has the openings.</summary>
        public const float ConformMaxHeight = 1.43f;

        [MenuItem("Surgeo/BodyParts3D/Create Full Body Appendectomy Scene", priority = 74)]
        public static void CreateMenu()
        {
            if (!EditorUtility.DisplayDialog("Surgeo", "Create the full body appendectomy scene? It needs the BodyParts3D catalog (all meshes are imported the first time) and generates the layered abdominal wall, the appendix wall, the ileum and two cuttable organs. The current scene must be saved first.", "Create", "Cancel")) return;
            if (!EditorSceneManager.SaveCurrentModifiedScenesIfUserWantsTo()) return;
            try { Build(ScenePath); }
            finally { EditorUtility.ClearProgressBar(); }
        }

        /// <summary>Batch mode: -executeMethod Surgeo.Editor.BodyParts3D.FullBodySurgerySceneBuilder.BuildFromCommandLine</summary>
        public static void BuildFromCommandLine()
        {
            int code = 1;
            try { code = Build(ScenePath) != null ? 0 : 1; }
            catch (Exception e) { Debug.LogException(e); }
            finally { EditorUtility.ClearProgressBar(); }
            EditorApplication.Exit(code);
        }

        /// <summary>Catalog frame to the table: the patient on the back, head towards +x, patient's left towards -z.</summary>
        public static Quaternion SupineRotation => Quaternion.LookRotation(Vector3.down, Vector3.right);

        public static Vector3 Mm(float x, float y, float z) => BodyPartCatalog.SourceToCatalog(new Vector3(x, y, z));

        // ------------------------------------------------------------------ build

        public static ScriptedSurgeon Build(string scenePath)
        {
            var clock = System.Diagnostics.Stopwatch.StartNew();
            if (!SurgeoLayerSetup.IsSetUp()) SurgeoLayerSetup.SetupMenu();
            BodyPartCatalog catalog = BodyParts3DCatalogBuilder.Load();
            if (catalog == null || catalog.Count == 0 || catalog.Parts.Any(p => p.Mesh == null))
                catalog = BodyParts3DCatalogBuilder.BuildCatalog(BodyParts3DCatalogBuilder.RootOf(catalog), true);
            if (catalog == null || catalog.Count == 0) { Debug.LogError("Surgeo: no BodyParts3D catalog; see SampleModels/BodyParts3D/BP3D_4.0/README.md."); return null; }
            BodyPartEntry skinEntry = catalog.Find(SkinId), muscleEntry = catalog.Find(ExternalObliqueId), appendixEntry = catalog.Find(AppendixId);
            if (skinEntry?.Mesh == null || muscleEntry?.Mesh == null || appendixEntry?.Mesh == null)
            {
                Debug.LogError("Surgeo: the full body scene needs the skin, the right external oblique and the appendix meshes (" + SkinId + ", " + ExternalObliqueId + ", " + AppendixId + ").");
                return null;
            }
            SurgeoRenderingSetup.EnsureReady();
            TissueMaterialLibrary.EnsureAll();
            SurgeoEditorUtil.EnsureFolder(AssetFolder);

            // ---- anatomy in the catalog frame
            EditorUtility.DisplayProgressBar("Surgeo", "Cutting the skin and muscle windows", 0.05f);
            MeshData skin = CoreConvert.ToMeshData(skinEntry.Mesh, "Skin");
            MeshData muscle = CoreConvert.ToMeshData(muscleEntry.Mesh, "RightExternalOblique");
            MeshData appendix = CoreConvert.ToMeshData(appendixEntry.Mesh, "Appendix");
            Vector3 w0 = Mm(WindowMm.x, 0f, WindowMm.z), w1 = Mm(WindowMm.y, 0f, WindowMm.w);
            float skinMaxZ = SkinWindowMaxYMm * 0.001f, muscleMaxZ = MuscleWindowMaxYMm * 0.001f;
            bool InWindow(Vec3 c, float maxZ) => c.x >= w0.x && c.x <= w1.x && c.y >= w0.y && c.y <= w1.y && c.z <= maxZ;
            // Skin and muscle are thin closed shells (two sheets a few millimetres apart). The window keeps only the sheet
            // that faces the front: one layer to cut and to hold open (the back sheet would hang in the wound as a second
            // loose flap and is left out under the window). Front facing triangles that are not joined to the main
            // window (slivers where the region wraps round the flank) stay in the static mesh.
            int[] skinClass = WindowClasses(skin, c => InWindow(c, skinMaxZ), out string skinNote);
            int[] muscleClass = WindowClasses(muscle, c => InWindow(c, muscleMaxZ), out string muscleNote);
            MeshRegionExtractor.SplitTriangles(skin, t => skinClass[t] == 1, out MeshData skinWindow, out _, "SkinWindow", "unused");
            MeshRegionExtractor.SplitTriangles(skin, t => skinClass[t] == 0, out MeshData skinRest, out _, "Skin", "unused");
            MeshRegionExtractor.SplitTriangles(muscle, t => muscleClass[t] == 1, out MeshData muscleWindow, out _, "ExternalObliqueWindow", "unused");
            MeshRegionExtractor.SplitTriangles(muscle, t => muscleClass[t] == 0, out MeshData muscleRest, out _, "RightExternalOblique", "unused");
            // One subdivision: columns about 4.5 mm apart (the wall's cuts refine near the blade by themselves).
            MeshData skinPatch = MeshSubdivision.Midpoint(skinWindow, 1, "SkinWindow");
            Debug.Log("Surgeo: skin window: " + skinNote + ", " + skinPatch.TriangleCount + " triangles after subdivision; muscle window: " + muscleNote + ".");

            // ---- the abdominal wall: one layered body on the skin window, each column as thick as the skin to the back
            // of the external oblique there
            LayeredTissueSpec wallSpec = LayeredTissueSpec.AbdominalWall();
            wallSpec.PinRim = true;
            wallSpec.PinBottom = false;
            wallSpec.AllowThroughCut = true;
            float[] wallScale = WallThicknessScale(skinPatch, muscle, wallSpec.TotalThickness, out string thicknessNote);
            Debug.Log("Surgeo: abdominal wall thickness (skin to the back of the external oblique): " + thicknessNote + ".");

            // ---- the plan
            Plan plan = MakePlan(skinPatch, appendix, IleumIds.Select(id => catalog.Find(id)).Where(e => e?.Mesh != null).Select(e => CoreConvert.ToMeshData(e.Mesh, e.Id)).ToList());
            plan.WallDepth = WallDepthAlong(skinPatch, wallScale, wallSpec.TotalThickness, plan.IncisionStart, plan.IncisionEnd, 0.006f) + 0.005f;
            Debug.Log("Surgeo: plan: " + plan);

            // ---- scene, table, patient root
            EditorUtility.DisplayProgressBar("Surgeo", "Building the scene", 0.15f);
            Scene scene = SceneRigBuilder.NewScene();
            SceneRigBuilder.CreateGround(0f, TissueMaterialLibrary.Room("Floor"));
            var tableTop = new Vector3(0f, TableHeight, 0.45f);
            GameObject table = SceneRigBuilder.CreateTable(tableTop, TableSize, 0f, TissueMaterialLibrary.Room("Steel"));
            var pad = GameObject.CreatePrimitive(PrimitiveType.Cube);
            pad.name = "Table Pad";
            pad.transform.SetParent(table.transform, false);
            pad.transform.position = tableTop + new Vector3(0f, PadThickness * 0.5f, 0f);
            pad.transform.localScale = new Vector3(TableSize.x - 0.02f, PadThickness, TableSize.z - 0.02f);
            pad.GetComponent<MeshRenderer>().sharedMaterial = TissueMaterialLibrary.Room("TablePad");
            pad.isStatic = true;
            float padTop = tableTop.y + PadThickness;

            Bounds3 body = skin.ComputeBounds();
            Quaternion rot = SupineRotation;
            // scene = root + (Y, -Z, -X): lowest point (largest Z) on the pad, body centred on the table.
            var rootPosition = new Vector3(tableTop.x - (body.Min.y + body.Max.y) * 0.5f, padTop + 0.003f + body.Max.z, tableTop.z + (body.Min.x + body.Max.x) * 0.5f);
            var root = new GameObject(BodyPartBrowserWindow.RootName);
            root.transform.SetPositionAndRotation(rootPosition, rot);
            Transform Group(string look)
            {
                Transform g = root.transform.Find(look);
                if (g != null) return g;
                g = new GameObject(look).transform;
                g.SetParent(root.transform, false);
                return g;
            }

            // ---- static parts
            EditorUtility.DisplayProgressBar("Surgeo", "Placing the anatomy", 0.25f);
            BodyPartEntry kidneyEntry = catalog.Find(KidneyId), liverEntry = catalog.Find(LiverSegmentId);
            if (kidneyEntry?.Mesh == null) Debug.LogWarning("Surgeo: no right kidney (" + KidneyId + ") in the catalog; it is left out of the simulation.");
            if (liverEntry?.Mesh == null) Debug.LogWarning("Surgeo: no liver segment (" + LiverSegmentId + ") in the catalog; it is left out of the simulation.");
            var replaced = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { SkinId, ExternalObliqueId, AppendixId };
            if (kidneyEntry?.Mesh != null) replaced.Add(KidneyId);
            if (liverEntry?.Mesh != null) replaced.Add(LiverSegmentId);
            foreach (string id in IleumIds) replaced.Add(id);
            int placed = 0;
            var staticParts = new List<(BodyPartEntry part, GameObject go)>();
            foreach (BodyPartEntry part in catalog.Parts.Where(p => p.Mesh != null).OrderBy(p => p.Look).ThenBy(p => p.Id))
            {
                if (replaced.Contains(part.Id)) continue;
                GameObject go = catalog.Instantiate(part.Id, Group(part.Look));
                if (go == null) continue;
                go.isStatic = true;
                staticParts.Add((part, go));
                placed++;
            }
            EditorUtility.DisplayProgressBar("Surgeo", "Keeping the parts under the skin", 0.3f);
            ConformToSkin(skin, staticParts, muscleRest);
            Material skinMat = catalog.MaterialFor(skinEntry.Look), muscleMat = catalog.MaterialFor(muscleEntry.Look), bowelMat = catalog.MaterialFor(appendixEntry.Look);
            // The skin around the incision is painted with povidone iodine (PrepRadius around it; the static skin and the
            // wall share the catalog frame, so the stain runs on across the wall's pinned rim without a seam).
            Material preppedSkin = TissueMaterialLibrary.PreppedSkin(new Vector4(plan.IncisionCentre.x, plan.IncisionCentre.y, plan.IncisionCentre.z, PrepRadius));
            if (preppedSkin != null) skinMat = preppedSkin;
            StaticMesh(skinRest, "Skin_WithWindow", skinEntry.Id + " " + skinEntry.Name, Group(skinEntry.Look), skinMat);
            StaticMesh(muscleRest, "ExternalOblique_WithWindow", muscleEntry.Id + " " + muscleEntry.Name, Group(muscleEntry.Look), muscleMat);
            placed += 2;

            // ---- soft bodies
            EditorUtility.DisplayProgressBar("Surgeo", "The abdominal wall", 0.35f);
            var wallMats = new Material[wallSpec.Layers.Count + 2];
            wallMats[0] = skinMat;
            for (int i = 0; i < wallSpec.Layers.Count; i++) wallMats[1 + i] = TissueMaterialLibrary.ForTissue(wallSpec.Layers[i].Look);
            wallMats[wallMats.Length - 1] = TissueMaterialLibrary.ForTissue("Muscle");
            ResetBloodLook(wallMats);
            LayeredTissueBody wall = CreateLayered("Abdominal wall (layered tissue)", SaveMesh(skinPatch, "SkinWindow_Mesh"), wallSpec, Group(skinEntry.Look), wallMats, false);
            wall.ThicknessScale = wallScale;
            wall.gameObject.AddComponent<SoftBodyRestSupport>().Compliance = 0.1f;
            // Every cut surface bleeds (drawn blood: it runs down the wound walls, pools and drips; TissueBleeding).
            wall.gameObject.AddComponent<TissueBleeding>();

            EditorUtility.DisplayProgressBar("Surgeo", "The appendix wall", 0.5f);
            MeshData appendixWall = AppendixWallSurface(appendix, AppendixSpacing, out Vec3[] appendixLine, out float[] appendixRadii);
            EditorUtility.DisplayProgressBar("Surgeo", "Making room for the operation", 0.45f);
            PackOperativeField(root.transform, staticParts, plan.SkinNormal, appendixLine, appendixRadii);
            LayeredTissueSpec bowelSpec = LayeredTissueSpec.BowelWall();
            // The muscle coat is under a little tension (illustrative, as in the hollow organ lab), so an opened wall gapes.
            bowelSpec.Layers[0].InPlanePrestretch = 0.97f;
            bowelSpec.Layers[1].InPlanePrestretch = 0.97f;
            var bowelMats = new Material[bowelSpec.Layers.Count + 2];
            bowelMats[0] = bowelMat;
            for (int i = 0; i < bowelSpec.Layers.Count; i++) bowelMats[1 + i] = TissueMaterialLibrary.ForTissue(bowelSpec.Layers[i].Look);
            bowelMats[bowelMats.Length - 1] = TissueMaterialLibrary.ForTissue("Mucosa");
            ResetBloodLook(bowelMats);
            LayeredTissueBody appendixTissue = CreateLayered("Appendix (hollow organ wall)", SaveMesh(appendixWall, "AppendixWall_Mesh"), bowelSpec, Group(appendixEntry.Look), bowelMats, true);
            var appendixSupport = appendixTissue.gameObject.AddComponent<SoftBodyRestSupport>();
            appendixSupport.Compliance = 0.05f;
            // Blood may lie anywhere on the appendix's serosa (its triangles are small): drops from the wound land on it.
            appendixTissue.gameObject.AddComponent<TissueBleeding>().SkinReach = 0.2f;
            float lineLength = 0f;
            for (int i = 1; i < appendixLine.Length; i++) lineLength += Vec3.Distance(appendixLine[i - 1], appendixLine[i]);
            Debug.Log("Surgeo: appendix wall: " + appendixWall.VertexCount + " surface vertices, centre line " + (lineLength * 1000f).ToString("0") + " mm, radius " +
                      (appendixRadii.Min() * 1000f).ToString("0.0") + " to " + (appendixRadii.Max() * 1000f).ToString("0.0") + " mm, open (pinned) end at " + CoreConvert.ToVector3(appendixLine[0]).ToString("F3") + ".");

            EditorUtility.DisplayProgressBar("Surgeo", "The kidney and the liver segment", 0.55f);
            var organs = new List<VolumetricOrganBody>();
            if (kidneyEntry?.Mesh != null)
                organs.Add(CreateOrgan(kidneyEntry, VolumetricOrganSpec.Kidney(), Group(kidneyEntry.Look), catalog.MaterialFor(kidneyEntry.Look) ?? TissueMaterialLibrary.ForTissue("Kidney"), TissueMaterialLibrary.ForTissue("Spleen")));
            if (liverEntry?.Mesh != null)
                organs.Add(CreateOrgan(liverEntry, VolumetricOrganSpec.Liver(), Group(liverEntry.Look), catalog.MaterialFor(liverEntry.Look) ?? TissueMaterialLibrary.ForTissue("Liver"), TissueMaterialLibrary.ForTissue("Spleen")));

            BuildSettings organSettings = BuildSettings.ForQuality(QualityPreset.QuestHigh);
            organSettings.Resolution = ResolutionPreset.Custom;
            organSettings.TargetSurfaceTriangles = 3000;
            organSettings.MaxParticles = 8000;
            var ileumBodies = new List<SoftBodyObject>();
            foreach (string id in IleumIds)
            {
                BodyPartEntry e = catalog.Find(id);
                if (e?.Mesh == null) continue;
                EditorUtility.DisplayProgressBar("Surgeo", "Generating " + e.Name, 0.62f);
                BuildSettings ileumSettings = organSettings.Clone();
                ileumSettings.VoxelResolution = 18;
                SoftBodyObject b = CreateBody(e.Mesh, e.Name + " " + e.Id, "GenericSoft", SimulationMode.Volume, ileumSettings, Group(e.Look), catalog.MaterialFor(e.Look), false, out BuildReport r);
                b.gameObject.AddComponent<SoftBodyRestSupport>().Compliance = 0.03f;
                var ends = b.gameObject.AddComponent<SoftBodyRegionAnchor>();
                ends.LocalCenter = plan.IleumPush;
                ends.Radius = 0.024f;
                ends.Outside = true;
                LogReport(e.Name, r);
                ileumBodies.Add(b);
            }

            // ---- patient assembly and procedure
            var assembly = root.AddComponent<PatientAssembly>();
            assembly.Table = table.transform;
            assembly.Skin = wall.GetComponent<SoftBodyObject>();
            assembly.Organ = appendixTissue.GetComponent<SoftBodyObject>();
            assembly.OtherSoftBodies = new List<SoftBodyObject>(ileumBodies);
            foreach (VolumetricOrganBody organ in organs) assembly.OtherSoftBodies.Add(organ.GetComponent<SoftBodyObject>());

            // ---- collision: the wall is pushed by the instruments; the appendix and the ileum are held by them
            // (attachments), so they do not collide with them; nothing collides with the operative field colliders, which
            // are there for the clipping probe. The appendix slides along the wall's surfaces (wound walls included).
            int fieldLayer = LayerMask.NameToLayer(SurgeoLayerSetup.OperativeFieldLayer), graspLayerIndex = LayerMask.NameToLayer(SurgeoLayerSetup.GraspingToolLayer);
            int fieldMask = fieldLayer >= 0 ? 1 << fieldLayer : 0, graspMask = graspLayerIndex >= 0 ? 1 << graspLayerIndex : 0;
            foreach (SoftBodyObject b in root.GetComponentsInChildren<SoftBodyObject>(true)) b.CollisionLayers = ~fieldMask;
            appendixTissue.GetComponent<SoftBodyObject>().CollisionLayers = ~(fieldMask | graspMask);
            var appendixContact = appendixTissue.gameObject.AddComponent<SoftBodySurfaceContact>();
            appendixContact.Others = new[] { wall.GetComponent<SoftBodyObject>() };
            // Slow enough that no particle crosses a surface within one substep (6 substeps of the 50 Hz physics step:
            // 0.8 mm at 0.25 m/s, under its contact distance), and the surfaces within a step's travel are in the list.
            appendixTissue.GetComponent<SoftBodyObject>().MaxVelocity = AppendixMaxSpeed;
            appendixContact.Reach = 0.006f;
            // At rest the packing keeps 2.5 mm between the appendix and the static parts: only particles that moved
            // look for surfaces (the solver's cost grows with the triangles it gets).
            appendixContact.ActiveDistance = 0.0015f;

            // ---- the tissue between the organs: the BodyParts3D organs float in empty space, where a patient has fat,
            // omentum and mesentery; the narrow gaps between them near the operative field are filled (GapFill), out of
            // the space the operation uses.
            EditorUtility.DisplayProgressBar("Surgeo", "Filling the gaps between the organs", 0.65f);
            {
                var softRest = new List<MeshData> { appendixWall };
                foreach (string id in IleumIds) { BodyPartEntry e = catalog.Find(id); if (e?.Mesh != null) softRest.Add(CoreConvert.ToMeshData(e.Mesh, e.Id)); }
                if (kidneyEntry?.Mesh != null) softRest.Add(CoreConvert.ToMeshData(kidneyEntry.Mesh, kidneyEntry.Id));
                if (liverEntry?.Mesh != null) softRest.Add(CoreConvert.ToMeshData(liverEntry.Mesh, liverEntry.Id));
                GameObject fill = BuildGapFill(root.transform, staticParts, skinPatch, wallScale, wallSpec.TotalThickness, plan.IncisionCentre, CoreConvert.ToVector3(appendixLine[0]), softRest, catalog.MaterialFor("Fat") ?? TissueMaterialLibrary.ForTissue("Fat"), Group("Fat"), out string fillNote);
                Debug.Log("Surgeo: gap fill: " + fillNote);
                if (fill != null) staticParts.Add((new BodyPartEntry { Id = GapFillId, Name = "Fat and connective tissue between the organs (filled)", Look = "Fat" }, fill));
            }

            EditorUtility.DisplayProgressBar("Surgeo", "Operative field colliders", 0.66f);
            int fieldParts = BuildFieldColliders(root.transform, staticParts, plan.IncisionCentre, CoreConvert.ToVector3(appendixLine[0]), CoreConvert.ToVector3(appendixLine[appendixLine.Length - 1]), fieldLayer);
            Debug.Log("Surgeo: operative field: " + fieldParts + " static parts within " + (FieldRadius * 1000f).ToString("0") + " mm of the way from the incision to the appendix tip have a collider on the " + SurgeoLayerSetup.OperativeFieldLayer + " layer.");
            appendixContact.StaticSurfaces = AppendixFloor(root.transform, staticParts, appendixWall, appendixLine, out string floorNote);
            Debug.Log("Surgeo: appendix floor: " + floorNote);
            var procedure = root.AddComponent<AppendectomyProcedure>();
            procedure.Patient = assembly;
            procedure.Wall = wall;
            procedure.Appendix = appendixTissue;
            procedure.Ileum = ileumBodies.ToArray();

            // ---- drape: the patient covered up to the anaesthesia screen, a window over the prepped skin of the incision
            EditorUtility.DisplayProgressBar("Surgeo", "Draping", 0.7f);
            Transform rootT = root.transform;
            Vector3 site = rootT.TransformPoint(plan.IncisionCentre);
            Rect drapeWindow = DrapeWindow(rootT.TransformPoint(plan.IncisionStart), rootT.TransformPoint(plan.IncisionEnd), skinPatch, rootT.localToWorldMatrix, out string windowNote);
            Debug.Log("Surgeo: drape window " + windowNote + ".");
            var drapeRenderers = BuildFenestratedDrape(tableTop + Vector3.up * PadThickness, TableSize, drapeWindow, site.x + ScreenFromSite, new[] { skinRest, skinPatch }, rootT.localToWorldMatrix);

            // ---- instruments, tray, dish
            EditorUtility.DisplayProgressBar("Surgeo", "Instruments", 0.75f);
            // A Mayo tray over the patient's knees, its stand beside the table on the far side.
            Instruments tools = BuildInstruments(new Vector3(-0.5f, 1.2f, tableTop.z), tableTop.z - TableSize.z * 0.5f - 0.08f);

            // ---- rig, hands, room, camera
            GameObject rig = SceneRigBuilder.CreateXRRig(new Vector3(site.x, 0f, 1.25f));
            rig.transform.rotation = Quaternion.Euler(0f, 180f, 0f);
            SceneRigBuilder.CreateHandTracking(rig.transform);
            PhysicsHandSettings handSettings = SceneRigBuilder.HandSettings(AssetFolder);
            Material glove = TissueMaterialLibrary.Room("Glove");
            PhysicsHand left = SceneRigBuilder.CreatePhysicsHand(Handedness.Left, handSettings, rig.transform, glove, new Vector3(site.x + 0.2f, TableHeight + 0.35f, 0.95f));
            PhysicsHand right = SceneRigBuilder.CreatePhysicsHand(Handedness.Right, handSettings, rig.transform, glove, new Vector3(site.x - 0.2f, TableHeight + 0.35f, 0.95f));
            Camera camera = rig.GetComponentInChildren<Camera>();
            string sceneName = System.IO.Path.GetFileNameWithoutExtension(scenePath);
            string roomFolder = OperatingRoomBuilder.AssetFolderFor(sceneName);
            OperatingRoomBuilder.Build(tableTop, TableSize, camera, false, null, roomFolder, site, true);
            if (SurgeoHdrpSetup.IsActive)
            {
                // The exposure for the surgical field lighting, over the Surgeo HDRP volume (priority 10).
                var fieldVolume = new GameObject("Surgical Field Exposure").AddComponent<UnityEngine.Rendering.Volume>();
                fieldVolume.isGlobal = true;
                fieldVolume.priority = 20f;
                fieldVolume.sharedProfile = SurgeoHdrpSetup.EnsureSurgicalFieldProfile(AssetFolder + "/SurgicalField_Volume.asset");
            }
            var view = camera.GetComponent<DesktopViewController>();
            Vector3 bodyCentre = rootT.TransformPoint(new Vector3((body.Min.x + body.Max.x) * 0.5f, (body.Min.y + body.Max.y) * 0.5f, (body.Min.z + body.Max.z) * 0.5f));
            view.Views = new[]
            {
                new DesktopViewController.View { Name = "Surgeon", Pivot = site, Yaw = 180f, Pitch = 58f, Distance = 0.45f },
                new DesktopViewController.View { Name = "Close up", Pivot = site - Vector3.up * 0.025f, Yaw = 192f, Pitch = 74f, Distance = 0.2f },
                new DesktopViewController.View { Name = "Full body", Pivot = bodyCentre + Vector3.up * 0.08f, Yaw = 148f, Pitch = 30f, Distance = 2.35f },
                new DesktopViewController.View { Name = "Room", Pivot = bodyCentre + Vector3.up * 0.1f, Yaw = -40f, Pitch = 24f, Distance = 3.1f },
                // Not on a key (F5 belongs to DLSS 5 Autopilot); -surgeo-view 5 picks it: the right flank beside the window.
                new DesktopViewController.View { Name = "Right flank", Pivot = site + new Vector3(0f, -0.1f, 0.12f), Yaw = 180f, Pitch = 12f, Distance = 0.5f }
            };
            DesktopViewController.View v0 = view.Views[0];
            Quaternion camRot = Quaternion.Euler(v0.Pitch, v0.Yaw, 0f);
            camera.transform.SetPositionAndRotation(v0.Pivot - camRot * Vector3.forward * v0.Distance, camRot);

            // ---- scripted surgeon, layers, HUD
            var surgeonGo = new GameObject("Scripted Surgeon");
            var surgeon = surgeonGo.AddComponent<ScriptedSurgeon>();
            surgeon.Procedure = procedure;
            surgeon.Patient = rootT;
            surgeon.Wall = wall;
            surgeon.Appendix = appendixTissue;
            surgeon.Ileum = ileumBodies.ToArray();
            surgeon.AppendixSupport = appendixSupport;
            surgeon.Scalpel = tools.Scalpel; surgeon.ScalpelTip = tools.ScalpelTip;
            surgeon.Forceps = tools.Forceps; surgeon.ForcepsJaws = tools.ForcepsJaws; surgeon.ForcepsJawA = tools.JawA; surgeon.ForcepsJawB = tools.JawB;
            surgeon.RetractorCranial = tools.RetractorA; surgeon.RetractorCranialBlade = tools.RetractorABlade;
            surgeon.RetractorCaudal = tools.RetractorB; surgeon.RetractorCaudalBlade = tools.RetractorBBlade;
            surgeon.IleumRetractor = tools.Deaver; surgeon.IleumRetractorBlade = tools.DeaverBlade;
            surgeon.RetractorHandleAngle = RetractorHandleAngle;
            surgeon.IleumRetractorHandleAngle = DeaverHandleAngle;
            surgeon.DishDrop = tools.DishDrop;
            surgeon.Gauze = tools.Gauze; surgeon.GaugeFace = tools.GauzeFace;
            surgeon.IncisionStart = plan.IncisionStart;
            surgeon.IncisionEnd = plan.IncisionEnd;
            surgeon.SkinNormal = plan.SkinNormal;
            surgeon.WallDepth = plan.WallDepth;
            surgeon.IleumPushPoint = plan.IleumPush;
            surgeon.IleumPushDirection = plan.IleumPushDirection;
            surgeon.AppendixGraspPoint = plan.AppendixGrasp;
            surgeon.AppendixCutPoint = plan.AppendixCut;
            surgeon.AppendixAxis = plan.AppendixAxis;
            surgeon.HideDuringRun = new[] { left.gameObject, right.gameObject };
            surgeon.Director = view;

            var layers = root.AddComponent<AnatomyLayers>();
            layers.Patient = rootT;
            layers.Drape = drapeRenderers.ToArray();

            // ---- where the blood that leaves the wound goes: drops from the bottom of the wound fall on the organs under
            // it (the operative field colliders), blood that runs off the skin band soaks into the drape (BloodStains).
            var stainsGo = new GameObject("Blood Stains");
            var stains = stainsGo.AddComponent<BloodStains>();
            stains.LandOn = fieldMask;
            foreach (Renderer dr in drapeRenderers)
            {
                var mf = dr != null ? dr.GetComponent<MeshFilter>() : null;
                if (mf != null && mf.sharedMesh != null && (mf.sharedMesh.name == "FenestratedBodyDrape" || mf.sharedMesh.name == "DrapeWindowHem"))
                    stains.Cloth.Add(new BloodStains.ClothSurface { Mesh = mf.sharedMesh, Transform = dr.transform });
            }
            if (SurgeoHdrpSetup.IsActive)
            {
                var (filmDecal, clothDecal, swabDecal) = BloodStainMaterials.Ensure(AssetFolder + "/Blood");
                var decals = stainsGo.AddComponent<BloodStainDecals>();
                decals.Film = filmDecal;
                decals.Cloth = clothDecal;
                decals.Swab = swabDecal;
            }
            surgeon.Stains = stains;
            if (tools.Gauze != null && tools.Gauze.GetComponent<Swab>() != null) tools.Gauze.GetComponent<Swab>().Stains = stains;
            Debug.Log("Surgeo: blood stains: " + stains.Cloth.Count + " cloth meshes, landing on layer mask " + fieldMask + (SurgeoHdrpSetup.IsActive ? ", drawn with HDRP decals" : ", not drawn (no HDRP)") + ".");
            var hud = surgeonGo.AddComponent<ProcedureHud>();
            hud.Procedure = procedure;
            hud.Surgeon = surgeon;
            hud.Layers = layers;

            SceneRigBuilder.CreateLogger("fullbody_appendectomy");
            SceneRigBuilder.CreateNote("Full body appendectomy", Instructions + "\n" + BodyPartCatalog.Attribution + ".");

            EditorUtility.DisplayProgressBar("Surgeo", "Baking reflections", 0.9f);
            OperatingRoomBuilder.BakeReflections(roomFolder, sceneName);
            SceneRigBuilder.SaveScene(scene, scenePath);
            AssetDatabase.SaveAssets();
            EditorUtility.ClearProgressBar();
            Debug.Log("Surgeo: full body appendectomy scene with " + placed + " static parts and " + (2 + ileumBodies.Count + organs.Count) + " soft bodies saved to " + scenePath + " in " + clock.Elapsed.TotalSeconds.ToString("0.0") + " s.");
            return surgeon;
        }

        public const string Instructions =
            "Full body appendectomy: all BodyParts3D parts on the table; a simplified open appendectomy through a low right iliac incision.\n" +
            "P plays the scripted surgeon (P again pauses), Backspace resets. L cycles the layers (drape, skin, muscles, organs), H hides the panel.\n" +
            "Simulated: the abdominal wall at the incision (layered skin, fat, fascia and muscle, pinned at its rim), the terminal ileum (moved aside), the appendix wall (a hollow organ, cut at its base and carried to the kidney dish), and the right kidney and a liver segment (cuttable organs). The other parts are static and do not collide.\n" +
            "Desktop: F1 surgeon, F2 close up, F3 full body, F4 room; middle mouse drag orbits, W/S closer or farther. The simulated hands (mouse) are hidden from the start of the script until Backspace.";

        /// <summary>
        /// Sorts the triangles of a thin shell for a window: 1 = the window (in the region, facing the front (-Z), and in
        /// the largest connected piece of those), 2 = left out (in the region, facing back: the sheet under the window),
        /// 0 = static (everything else, including front facing slivers not joined to the window).
        /// </summary>
        public static int[] WindowClasses(MeshData mesh, Func<Vec3, bool> inRegion, out string note)
        {
            int tc = mesh.TriangleCount;
            var cls = new int[tc];
            var candidate = new bool[tc];
            int back = 0;
            for (int t = 0; t < tc; t++)
            {
                if (!inRegion(mesh.TriangleCentroid(t))) continue;
                if (mesh.TriangleNormal(t).z < 0f) candidate[t] = true;
                else { cls[t] = 2; back++; }
            }
            // Connected pieces of the candidates (through shared vertices).
            var parent = new int[mesh.VertexCount];
            for (int i = 0; i < parent.Length; i++) parent[i] = i;
            int Find(int i) { while (parent[i] != i) { parent[i] = parent[parent[i]]; i = parent[i]; } return i; }
            for (int t = 0; t < tc; t++)
            {
                if (!candidate[t]) continue;
                int a = Find(mesh.Triangles[t * 3]), b = Find(mesh.Triangles[t * 3 + 1]), c = Find(mesh.Triangles[t * 3 + 2]);
                parent[b] = a; parent[Find(c)] = Find(a);
            }
            var size = new Dictionary<int, int>();
            for (int t = 0; t < tc; t++)
            {
                if (!candidate[t]) continue;
                int r = Find(mesh.Triangles[t * 3]);
                size.TryGetValue(r, out int n);
                size[r] = n + 1;
            }
            int best = -1, bestSize = 0, pieces = size.Count;
            foreach (var kv in size) if (kv.Value > bestSize) { bestSize = kv.Value; best = kv.Key; }
            int kept = 0, returned = 0;
            for (int t = 0; t < tc; t++)
            {
                if (!candidate[t]) continue;
                if (Find(mesh.Triangles[t * 3]) == best) { cls[t] = 1; kept++; }
                else { cls[t] = 0; returned++; }
            }
            note = kept + " front triangles in the window, " + back + " back triangles left out, " + returned + " front triangles in " + (pieces - 1) + " separate slivers kept static";
            return cls;
        }

        /// <summary>Pushes whatever reaches through the outer skin back under it (skin and hair parts excepted); logs what moved.</summary>
        private static void ConformToSkin(MeshData skin, List<(BodyPartEntry part, GameObject go)> parts, MeshData muscleRest)
        {
            SkinConformer conformer = SkinConformer.FromSkin(skin);
            var report = new List<(string name, float height, int moved)>();
            var skipped = new List<string>();
            int total = 0;
            foreach (var (part, go) in parts)
            {
                if (part.Look == "Skin" || part.Look == "Hair") continue;
                var filter = go.GetComponent<MeshFilter>();
                Mesh mesh = filter.sharedMesh;
                Vector3[] v = mesh.vertices;
                float maxHeight = conformer.MaxHeight(v, ConformMaxHeight);
                if (maxHeight <= -ConformDepth) continue;
                if (maxHeight > ConformMaxProtrusion) { skipped.Add(part.Id + " " + part.Name + " (" + (maxHeight * 1000f).ToString("0.0") + " mm)"); continue; }
                int moved = conformer.Conform(v, ConformDepth, out maxHeight, ConformMaxHeight);
                if (moved == 0) continue;
                Mesh copy = UnityEngine.Object.Instantiate(mesh);
                copy.vertices = v;
                copy.RecalculateBounds();
                filter.sharedMesh = SurgeoEditorUtil.SaveMeshAsset(copy, AssetFolder + "/Conformed", part.Id);
                report.Add((part.Id + " " + part.Name, maxHeight, moved));
                total += moved;
            }
            var mv = new Vector3[muscleRest.VertexCount];
            for (int i = 0; i < mv.Length; i++) mv[i] = CoreConvert.ToVector3(muscleRest.Positions[i]);
            int mm = conformer.Conform(mv, ConformDepth, out float mh, ConformMaxHeight);
            if (mm > 0)
            {
                for (int i = 0; i < mv.Length; i++) muscleRest.Positions[i] = CoreConvert.ToVec3(mv[i]);
                report.Add(("right external oblique (outside the window)", mh, mm));
                total += mm;
            }
            report.Sort((a, b) => b.height.CompareTo(a.height));
            var sb = new System.Text.StringBuilder();
            sb.Append("Surgeo: outer skin sheet ").Append(conformer.OuterVertexCount).Append(" vertices, ").Append((conformer.OuterVolume * 1000f).ToString("0.0")).Append(" litres; ")
              .Append(report.Count).Append(" parts reached within ").Append((ConformDepth * 1000f).ToString("0.0")).Append(" mm of the skin or through it, ").Append(total).Append(" vertices moved under it. Highest:");
            for (int i = 0; i < report.Count; i++) sb.Append("\n  ").Append(report[i].name).Append(": ").Append((report[i].height * 1000f).ToString("0.0")).Append(" mm, ").Append(report[i].moved).Append(" vertices");
            if (skipped.Count > 0) sb.Append("\nLeft alone (in a body opening): ").Append(string.Join(", ", skipped));
            Debug.Log(sb.ToString());
        }

        // ------------------------------------------------------------------ plan

        /// <summary>Everything the scripted surgeon needs, in the catalog frame (the patient root's local space).</summary>
        public struct Plan
        {
            public Vector3 IncisionStart, IncisionEnd, IncisionCentre, SkinNormal;
            /// <summary>Depth below the skin that the strokes through the wall reach: the thickest wall column under the line plus 5 mm.</summary>
            public float WallDepth;
            public Vector3 AppendixBase, AppendixAxis, AppendixCut, AppendixGrasp;
            public Vector3 IleumPush, IleumPushDirection;

            public override string ToString() =>
                "incision " + IncisionStart.ToString("F3") + " to " + IncisionEnd.ToString("F3") + ", normal " + SkinNormal.ToString("F2") + ", wall depth " + (WallDepth * 1000f).ToString("0") +
                " mm; appendix base " + AppendixBase.ToString("F3") + ", axis " + AppendixAxis.ToString("F2") + ", cut " + AppendixCut.ToString("F3") + ", grasp " + AppendixGrasp.ToString("F3") +
                "; ileum push " + IleumPush.ToString("F3") + " towards " + IleumPushDirection.ToString("F2");
        }

        /// <summary>
        /// The plan from the anatomy (the wall depth is set by the caller from the wall's thickness, see
        /// <see cref="WallDepthAlong"/>).
        /// </summary>
        public static Plan MakePlan(MeshData skinPatch, MeshData appendix, IList<MeshData> ileum)
        {
            var plan = new Plan();
            Vector3 c = Mm(IncisionCentreMm.x, 0f, IncisionCentreMm.y);
            float half = IncisionLengthMm * 0.0005f;
            plan.IncisionStart = OnSurface(skinPatch, c.x - half, c.y, out _);
            plan.IncisionEnd = OnSurface(skinPatch, c.x + half, c.y, out _);
            plan.IncisionCentre = OnSurface(skinPatch, c.x, c.y, out Vector3 normal);
            plan.SkinNormal = normal;
            plan.WallDepth = LayeredTissueSpec.AbdominalWall().TotalThickness + 0.005f;

            // Appendix: the end nearest the caecum (smallest x, lateral) is the base; the local axis there points to the tip.
            Vec3 baseEnd = appendix.Positions[0];
            foreach (Vec3 p in appendix.Positions) if (p.x < baseEnd.x) baseEnd = p;
            LocalAxis(appendix, baseEnd, 0.026f, out Vec3 centre, out Vec3 axis);
            if (axis.x < 0f) axis = -axis;
            Vec3 baseCentre = SectionCentre(appendix, CoreConvert.ToVector3(centre), CoreConvert.ToVector3(axis), Vec3.Dot(baseEnd - centre, axis) + 0.003f, 0.003f);
            plan.AppendixBase = CoreConvert.ToVector3(baseCentre) - CoreConvert.ToVector3(axis) * 0.003f;
            plan.AppendixAxis = CoreConvert.ToVector3(axis);
            plan.AppendixCut = CoreConvert.ToVector3(SectionCentre(appendix, CoreConvert.ToVector3(centre), plan.AppendixAxis, Vec3.Dot(baseEnd - centre, axis) + 0.010f, 0.003f));
            plan.AppendixGrasp = CoreConvert.ToVector3(SectionCentre(appendix, CoreConvert.ToVector3(centre), plan.AppendixAxis, Vec3.Dot(baseEnd - centre, axis) + 0.019f, 0.003f));

            // Ileum: its most lateral point at the height of the grasp point, pushed towards the midline (+x).
            plan.IleumPushDirection = Vector3.right;
            plan.IleumPush = plan.AppendixGrasp + new Vector3(0f, 0f, -0.02f);
            float best = float.MaxValue;
            if (ileum != null)
                foreach (MeshData m in ileum)
                    foreach (Vec3 p in m.Positions)
                    {
                        if (Mathf.Abs(p.y - plan.AppendixGrasp.y) > 0.008f) continue;
                        if (p.x < best) { best = p.x; plan.IleumPush = CoreConvert.ToVector3(p); }
                    }
            return plan;
        }

        /// <summary>The frontmost (smallest z) surface point of the mesh on the line through (x, y) along z, with the outward normal there. Falls back to the nearest vertex.</summary>
        public static Vector3 OnSurface(MeshData mesh, float x, float y, out Vector3 normal)
        {
            float best = float.PositiveInfinity;
            normal = Vector3.back;
            for (int t = 0; t < mesh.TriangleCount; t++)
            {
                if (!ZAt(mesh, t, x, y, out float z)) continue;
                if (z >= best) continue;
                best = z;
                Vec3 n = mesh.TriangleNormal(t);
                normal = CoreConvert.ToVector3(n.z > 0f ? -n : n);
            }
            if (float.IsPositiveInfinity(best))
            {
                Vec3 nearest = mesh.Positions[0];
                foreach (Vec3 p in mesh.Positions) if ((p.x - x) * (p.x - x) + (p.y - y) * (p.y - y) < (nearest.x - x) * (nearest.x - x) + (nearest.y - y) * (nearest.y - y)) nearest = p;
                return CoreConvert.ToVector3(nearest);
            }
            return new Vector3(x, y, best);
        }

        /// <summary>The deepest (largest z) surface of the mesh on the line through (x, y) along z; NaN when the line misses.</summary>
        public static float DeepestZ(MeshData mesh, float x, float y)
        {
            float best = float.NaN;
            for (int t = 0; t < mesh.TriangleCount; t++)
                if (ZAt(mesh, t, x, y, out float z) && (float.IsNaN(best) || z > best)) best = z;
            return best;
        }

        private static bool ZAt(MeshData mesh, int t, float x, float y, out float z)
        {
            z = 0f;
            mesh.GetTriangle(t, out int ia, out int ib, out int ic);
            Vec3 a = mesh.Positions[ia], b = mesh.Positions[ib], c = mesh.Positions[ic];
            float den = (b.y - c.y) * (a.x - c.x) + (c.x - b.x) * (a.y - c.y);
            if (Mathf.Abs(den) < 1e-14f) return false;
            float w1 = ((b.y - c.y) * (x - c.x) + (c.x - b.x) * (y - c.y)) / den;
            float w2 = ((c.y - a.y) * (x - c.x) + (a.x - c.x) * (y - c.y)) / den;
            float w3 = 1f - w1 - w2;
            if (w1 < -1e-5f || w2 < -1e-5f || w3 < -1e-5f) return false;
            z = w1 * a.z + w2 * b.z + w3 * c.z;
            return true;
        }

        /// <summary>Centre and main direction (largest spread) of the vertices within radius of a point.</summary>
        public static void LocalAxis(MeshData mesh, Vec3 near, float radius, out Vec3 centre, out Vec3 axis)
        {
            var pts = new List<Vec3>();
            foreach (Vec3 p in mesh.Positions) if (Vec3.DistanceSq(p, near) <= radius * radius) pts.Add(p);
            if (pts.Count < 3) pts.AddRange(mesh.Positions);
            Vec3 sum = Vec3.Zero;
            foreach (Vec3 p in pts) sum += p;
            centre = sum * (1f / pts.Count);
            double xx = 0, xy = 0, xz = 0, yy = 0, yz = 0, zz = 0;
            foreach (Vec3 p in pts)
            {
                Vec3 d = p - centre;
                xx += d.x * d.x; xy += d.x * d.y; xz += d.x * d.z; yy += d.y * d.y; yz += d.y * d.z; zz += d.z * d.z;
            }
            // Power iteration on the covariance matrix.
            var v = new Vec3(1f, 0.3f, 0.2f).Normalized;
            for (int i = 0; i < 60; i++)
            {
                var w = new Vec3((float)(xx * v.x + xy * v.y + xz * v.z), (float)(xy * v.x + yy * v.y + yz * v.z), (float)(xz * v.x + yz * v.y + zz * v.z));
                if (w.LengthSq < 1e-30f) break;
                v = w.Normalized;
            }
            axis = v;
        }

        /// <summary>Centre of the vertices within halfWidth of the plane at distance along the axis from origin (the axis point when none).</summary>
        public static Vec3 SectionCentre(MeshData mesh, Vector3 origin, Vector3 axis, float distance, float halfWidth)
        {
            Vec3 o = CoreConvert.ToVec3(origin), a = CoreConvert.ToVec3(axis).Normalized;
            Vec3 sum = Vec3.Zero;
            int n = 0;
            foreach (Vec3 p in mesh.Positions)
            {
                if (Mathf.Abs(Vec3.Dot(p - o, a) - distance) > halfWidth) continue;
                if (Vec3.DistanceSq(p, o + a * distance) > 0.012f * 0.012f) continue;
                sum += p;
                n++;
            }
            return n > 0 ? sum * (1f / n) : o + a * distance;
        }

        // ------------------------------------------------------------------ abdominal wall and appendix wall

        /// <summary>Outward vertex normals of a surface from its triangle winding (area weighted, unit; zero where undefined).</summary>
        public static Vec3[] VertexNormals(MeshData mesh)
        {
            var normals = new Vec3[mesh.VertexCount];
            int[] tri = mesh.Triangles;
            for (int t = 0; t + 2 < tri.Length; t += 3)
            {
                Vec3 a = mesh.Positions[tri[t]], b = mesh.Positions[tri[t + 1]], c = mesh.Positions[tri[t + 2]];
                Vec3 fn = Vec3.Cross(b - a, c - a);
                normals[tri[t]] += fn; normals[tri[t + 1]] += fn; normals[tri[t + 2]] += fn;
            }
            for (int i = 0; i < normals.Length; i++) normals[i] = normals[i].LengthSq > 1e-30f ? normals[i].Normalized : Vec3.Zero;
            return normals;
        }

        /// <summary>
        /// Thickness of the abdominal wall at every vertex of the window, as a factor of the spec's total thickness
        /// (LayeredTissueBody.ThicknessScale): a ray from the vertex inward (against its outward normal) through the
        /// whole external oblique; the distance to its second hit (the back face of the muscle) is the wall there. With
        /// one hit only, that hit plus 10 mm. Vertices whose ray misses the muscle take the mean of their measured
        /// neighbours (spreading over the surface), or the median when nothing near was measured. Each factor is clamped
        /// to [MinThicknessScale, MaxThicknessScale]. note gets the smallest, median and largest thickness (mm).
        /// </summary>
        public static float[] WallThicknessScale(MeshData window, MeshData muscle, float specTotal, out string note)
        {
            int n = window.VertexCount;
            var thickness = new float[n];
            var known = new bool[n];
            Vec3[] normals = VertexNormals(window);
            var bvh = new TriangleBVH(muscle.Positions, muscle.Triangles);
            const float reach = 0.15f, skip = 1e-4f;
            int twoHits = 0, oneHit = 0;
            for (int i = 0; i < n; i++)
            {
                Vec3 nrm = normals[i];
                if (nrm.LengthSq < 0.5f) continue;
                Vec3 origin = window.Positions[i], inward = -nrm;
                if (bvh.Raycast(origin, inward, out float first, reach) < 0) continue;
                if (bvh.Raycast(origin + inward * (first + skip), inward, out float second, reach) >= 0)
                {
                    thickness[i] = first + skip + second;
                    twoHits++;
                }
                else
                {
                    thickness[i] = first + 0.01f;
                    oneHit++;
                }
                known[i] = true;
            }
            var measured = new List<float>();
            for (int i = 0; i < n; i++) if (known[i]) measured.Add(thickness[i]);
            measured.Sort();
            float median = measured.Count > 0 ? measured[measured.Count / 2] : specTotal;
            // Spread the measured values to the vertices whose rays missed, ring by ring.
            TopologyMesh topo = TopologyMesh.Build(n, window.Triangles);
            var nb = new List<int>(16);
            int filled = 0, fromMedian = 0;
            for (int round = 0; round < 64; round++)
            {
                var next = new List<(int v, float t)>();
                for (int i = 0; i < n; i++)
                {
                    if (known[i]) continue;
                    topo.GetVertexNeighbours(i, nb);
                    float sum = 0f; int count = 0;
                    foreach (int j in nb) if (known[j]) { sum += thickness[j]; count++; }
                    if (count > 0) next.Add((i, sum / count));
                }
                if (next.Count == 0) break;
                foreach (var (v, t) in next) { thickness[v] = t; known[v] = true; filled++; }
            }
            for (int i = 0; i < n; i++) if (!known[i]) { thickness[i] = median; known[i] = true; fromMedian++; }
            var scale = new float[n];
            var final = new List<float>(n);
            for (int i = 0; i < n; i++)
            {
                scale[i] = Mathf.Clamp(thickness[i] / Mathf.Max(1e-6f, specTotal), MinThicknessScale, MaxThicknessScale);
                final.Add(scale[i] * specTotal);
            }
            final.Sort();
            note = n == 0 ? "no vertices" :
                "min " + (final[0] * 1000f).ToString("0.0") + " mm, median " + (final[n / 2] * 1000f).ToString("0.0") + " mm, max " + (final[n - 1] * 1000f).ToString("0.0") +
                " mm (spec " + (specTotal * 1000f).ToString("0.0") + " mm; " + twoHits + " columns measured to the back of the muscle, " + oneHit + " to its front plus 10 mm, " +
                filled + " filled from neighbours, " + fromMedian + " set to the median " + (median * 1000f).ToString("0.0") + " mm; factors clamped to " +
                MinThicknessScale.ToString("0.0") + " to " + MaxThicknessScale.ToString("0.0") + ")";
            return scale;
        }

        /// <summary>The thickest wall (metres) at the window vertices within radius of the line from a to b (catalog frame); the spec's total when none is near.</summary>
        public static float WallDepthAlong(MeshData window, float[] scale, float specTotal, Vector3 a, Vector3 b, float radius)
        {
            float best = 0f;
            Vector3 ab = b - a;
            for (int i = 0; i < window.VertexCount; i++)
            {
                Vector3 p = CoreConvert.ToVector3(window.Positions[i]);
                float t = Mathf.Clamp01(Vector3.Dot(p - a, ab) / Mathf.Max(1e-12f, ab.sqrMagnitude));
                if ((a + ab * t - p).sqrMagnitude > radius * radius) continue;
                float s = scale != null && i < scale.Length ? scale[i] : 1f;
                best = Mathf.Max(best, s * specTotal);
            }
            return best > 0f ? best : specTotal;
        }

        /// <summary>
        /// The outer surface of the appendix wall in the catalog frame (not recentred): the centre line and calibre of
        /// the BodyParts3D appendix (HollowOrganMesh.Centreline, from its base: the end nearest the caecum, the vertex
        /// with the smallest x, as MakePlan picks it) and a clean tube swept along it with a closed tip. The tube starts
        /// open at the base, so its rim there is the pinned end of the layered wall.
        /// </summary>
        public static MeshData AppendixWallSurface(MeshData appendix, float spacing, out Vec3[] line, out float[] radii)
        {
            Vec3 baseEnd = appendix.Positions[0];
            foreach (Vec3 p in appendix.Positions) if (p.x < baseEnd.x) baseEnd = p;
            HollowOrganMesh.Centreline(appendix, baseEnd, 24, 3, out line, out radii);
            return HollowOrganMesh.Sweep(line, radii, spacing, true, "AppendixWall");
        }

        /// <summary>
        /// A layered tissue body under the parent with an identity local transform (its surface stays in the catalog
        /// frame), set up as in the cutting and hollow organ labs; the tissue is built when the scene starts.
        /// </summary>
        private static LayeredTissueBody CreateLayered(string name, Mesh surface, LayeredTissueSpec spec, Transform parent, Material[] materials, bool showBottom)
        {
            var go = new GameObject(name);
            go.transform.SetParent(parent, false);
            go.AddComponent<MeshFilter>();
            go.AddComponent<MeshRenderer>().sharedMaterials = materials;
            var body = go.AddComponent<SoftBodyObject>();
            body.Substeps = 6;
            body.ParallelConstraints = true;
            body.SolverIterations = 1;
            body.Cuttable = true;
            body.MinimumCutSpeed = 0f;
            body.SimulateWhenInvisible = true;
            // Collisions stay on (the default): the appendix lands in the kidney dish, the simulated hands push the wall.
            var tissue = go.AddComponent<LayeredTissueBody>();
            tissue.SurfaceMesh = surface;
            tissue.Spec = spec;
            var renderer = go.AddComponent<LayeredTissueRenderer>();
            // The rim of a window cut out of the body lies inside the body; drawn, its skin band showed through the
            // static skin around the window edge.
            renderer.ShowRim = false;
            renderer.ShowBottom = showBottom;
            go.AddComponent<CuttableObject>().MaxTrianglesPerCut = 4000;
            return tissue;
        }

        /// <summary>
        /// A cuttable volumetric organ from a catalog part, in the catalog frame (no recentring): the wrapped surface
        /// (OrganSurface.ShrinkWrap) is simulated, the catalog mesh is the detail it is drawn onto. Cuts are prepared on
        /// the background worker, the drawing deforms on the GPU where available (Windows), and a soft support on every
        /// particle (<see cref="VolumetricOrganSupport"/>) keeps the organ where it lies.
        /// </summary>
        private static VolumetricOrganBody CreateOrgan(BodyPartEntry entry, VolumetricOrganSpec spec, Transform parent, Material capsule, Material cut)
        {
            MeshData raw = CoreConvert.ToMeshData(entry.Mesh, entry.Id);
            MeshData wrap = OrganSurface.ShrinkWrap(raw, OrganWrapEdge);
            Mesh surface = SaveMesh(wrap, entry.Id + "_wrap");
            var go = new GameObject(entry.Name + " " + entry.Id + " (cuttable organ)");
            go.transform.SetParent(parent, false);
            go.AddComponent<MeshFilter>();
            go.AddComponent<MeshRenderer>().sharedMaterials = new[] { capsule, cut };
            var body = go.AddComponent<SoftBodyObject>();
            body.Substeps = 6;
            body.SolverIterations = 1;
            body.ParallelConstraints = true;
            body.Cuttable = true;
            body.MinimumCutSpeed = 0f;
            body.SimulateWhenInvisible = true;
            body.CollisionLayers = 0; // held by a soft support; the tools act through attachments and cuts
            var organ = go.AddComponent<VolumetricOrganBody>();
            organ.SurfaceMesh = surface;
            organ.DetailMesh = entry.Mesh;
            organ.Spec = spec;
            organ.BackgroundCutting = true;
            go.AddComponent<VolumetricOrganRenderer>().GpuDeformation = true;
            go.AddComponent<CuttableObject>().MaxTrianglesPerCut = 4000;
            go.AddComponent<VolumetricOrganSupport>();
            Debug.Log("Surgeo: " + entry.Id + " " + entry.Name + ": wrapped surface " + wrap.VertexCount + " vertices (source " + raw.VertexCount + ").");
            return organ;
        }

        // ------------------------------------------------------------------ helpers

        private static Mesh SaveMesh(MeshData data, string name) => SceneRigBuilder.SaveMesh(data, AssetFolder, name);

        private static GameObject StaticMesh(MeshData data, string assetName, string objectName, Transform parent, Material material)
        {
            Mesh mesh = SaveMesh(data, assetName);
            var go = new GameObject(objectName);
            go.transform.SetParent(parent, false);
            go.AddComponent<MeshFilter>().sharedMesh = mesh;
            go.AddComponent<MeshRenderer>().sharedMaterial = material;
            go.isStatic = true;
            return go;
        }

        /// <summary>A soft body under the parent with an identity local transform (its mesh stays in the catalog frame), generated with custom settings.</summary>
        private static SoftBodyObject CreateBody(Mesh mesh, string name, string preset, SimulationMode mode, BuildSettings settings, Transform parent, Material material, bool cuttable, out BuildReport report)
        {
            var go = new GameObject(name);
            go.transform.SetParent(parent, false);
            var filter = go.AddComponent<MeshFilter>();
            filter.sharedMesh = mesh;
            var renderer = go.AddComponent<MeshRenderer>();
            var mats = new Material[Mathf.Max(1, mesh.subMeshCount)];
            for (int i = 0; i < mats.Length; i++) mats[i] = material;
            renderer.sharedMaterials = mats;
            var body = go.AddComponent<SoftBodyObject>();
            body.SourceMesh = mesh;
            body.Mode = mode;
            body.Quality = QualityPreset.QuestHigh;
            body.Resolution = ResolutionPreset.Custom;
            body.BuildSettings = settings;
            body.MaxParticles = settings.MaxParticles;
            body.Cuttable = cuttable;
            body.SimulateWhenInvisible = true;
            body.MaterialPreset = MaterialPresetLibrary.FindOrCreate(preset);
            if (cuttable) go.AddComponent<CuttableObject>().MaxTrianglesPerCut = 4000;
            report = body.Generate(mesh);
            filter.sharedMesh = mesh;
            if (body.Asset != null && body.Asset.HasData) SurgeoEditorUtil.SaveBodyAsset(body, AssetFolder, SurgeoEditorUtil.SafeName(name));
            else Debug.LogWarning("Surgeo: no simulation data for '" + name + "'.\n" + report.Summary(), go);
            return body;
        }

        private static void LogReport(string what, BuildReport report)
        {
            if (report == null) return;
            if (!report.Success) Debug.LogWarning("Surgeo: " + what + " generated with errors.\n" + report.Summary());
            else Debug.Log("Surgeo: " + what + ": " + report.TotalParticles + " particles (" + report.InteriorParticles + " interior), " + report.SimulationTriangles + " simulation triangles, spacing " + (report.ParticleSpacing * 1000f).ToString("0.0") + " mm.");
        }

        // ------------------------------------------------------------------ drape

        /// <summary>Radius (m) of the skin painted with povidone iodine around the incision (under the drape beyond the window).</summary>
        public const float PrepRadius = 0.15f;
        /// <summary>Half width (m) of the folded edge of the drape window (it is 0.4 times as high).</summary>
        public const float HemRadius = 0.002f;

        /// <summary>
        /// A flat roll (2 r wide, flat times as high) along each edge of the window (world xz), lying on the sheet
        /// (height(x, z) is the sheet's height, smoothed along the edge) just outside the opening, like a folded cloth
        /// edge; points every step metres. One mesh for the four edges (open tubes, 10 sides; the corners overlap).
        /// </summary>
        public static Mesh WindowHem(Rect window, Func<float, float, float> height, float step, float r, float flat = 0.4f)
        {
            var vertices = new List<Vector3>();
            var normals = new List<Vector3>();
            var triangles = new List<int>();
            const int sides = 10;
            void Edge(Vector2 a, Vector2 b, Vector2 outward)
            {
                float len = Vector2.Distance(a, b);
                int n = Mathf.Max(2, Mathf.CeilToInt(len / step) + 1);
                Vector3 along = new Vector3(b.x - a.x, 0f, b.y - a.y).normalized;
                Vector3 side = new Vector3(outward.x, 0f, outward.y);
                int start = vertices.Count;
                // The sheet's height a little outside the edge (the cells on the edge belong to the sheet), smoothed
                // along the edge (the sheet's 1 cm cells would make the roll wave).
                var hs = new float[n];
                for (int k = 0; k < n; k++)
                {
                    Vector2 q = Vector2.Lerp(a, b, k / (float)(n - 1)) + outward * r;
                    hs[k] = height(q.x, q.y);
                }
                for (int k = 0; k < n; k++)
                {
                    float sum = 0f; int cnt = 0;
                    for (int o = -3; o <= 3; o++) { int kk = k + o; if (kk < 0 || kk >= n) continue; sum += hs[kk]; cnt++; }
                    Vector2 q = Vector2.Lerp(a, b, k / (float)(n - 1)) + outward * r;
                    Vector3 c = new Vector3(q.x, sum / cnt + flat * r * 0.5f, q.y);
                    for (int sIdx = 0; sIdx < sides; sIdx++)
                    {
                        // A flat roll: as wide as 2 r, flat times as high; the normal of the ellipse.
                        float ang = sIdx * Mathf.PI * 2f / sides;
                        float cs = Mathf.Cos(ang), sn = Mathf.Sin(ang);
                        vertices.Add(c + (side * cs + Vector3.up * (sn * flat)) * r);
                        normals.Add((side * (cs * flat) + Vector3.up * sn).normalized);
                    }
                }
                for (int k = 0; k < n - 1; k++)
                    for (int sIdx = 0; sIdx < sides; sIdx++)
                    {
                        int i0 = start + k * sides + sIdx, i1 = start + k * sides + (sIdx + 1) % sides;
                        int j0 = i0 + sides, j1 = i1 + sides;
                        // Outward facing whichever way the edge runs: the face normal of (i0, j0, i1) is
                        // cross(along, around), which at the first side is cross(along, up).
                        if (Vector3.Dot(Vector3.Cross(along, Vector3.up), side) > 0f) { triangles.Add(i0); triangles.Add(j0); triangles.Add(i1); triangles.Add(i1); triangles.Add(j0); triangles.Add(j1); }
                        else { triangles.Add(i0); triangles.Add(i1); triangles.Add(j0); triangles.Add(i1); triangles.Add(j1); triangles.Add(j0); }
                    }
            }
            Vector2 c00 = new Vector2(window.xMin, window.yMin), c10 = new Vector2(window.xMax, window.yMin), c11 = new Vector2(window.xMax, window.yMax), c01 = new Vector2(window.xMin, window.yMax);
            Edge(c00 - Vector2.right * r, c10 + Vector2.right * r, Vector2.down);
            Edge(c10 - Vector2.up * r, c11 + Vector2.up * r, Vector2.right);
            Edge(c11 + Vector2.right * r, c01 - Vector2.right * r, Vector2.up);
            Edge(c01 + Vector2.up * r, c00 - Vector2.up * r, Vector2.left);
            var mesh = new Mesh { name = "DrapeWindowHem" };
            mesh.SetVertices(vertices);
            mesh.SetNormals(normals);
            mesh.SetTriangles(triangles, 0);
            var uv = new Vector2[vertices.Count];
            for (int i = 0; i < uv.Length; i++) uv[i] = new Vector2(vertices[i].x, vertices[i].z);
            mesh.uv = uv;
            mesh.RecalculateTangents();
            mesh.RecalculateBounds();
            return mesh;
        }

        /// <summary>How far (m) towards the head from the incision the anaesthesia screen stands (about the lower chest).</summary>
        public const float ScreenFromSite = 0.36f;
        /// <summary>Drape window margins (m): beyond each end of the incision, and either side of it.</summary>
        public const float WindowEndMargin = 0.017f, WindowSideMargin = 0.03f;
        /// <summary>Cell size (m) of the drape sheet; the window edges lie on cell lines.</summary>
        public const float DrapeCell = 0.01f;

        /// <summary>
        /// The drape window (world xz, axis aligned: the incision runs along world z on the supine patient) around the
        /// incision: WindowEndMargin beyond its ends and WindowSideMargin either side, in whole cells, and kept inside
        /// the skin patch (the simulated wall) so the drape hides the patch's pinned rim.
        /// </summary>
        public static Rect DrapeWindow(Vector3 incisionStart, Vector3 incisionEnd, MeshData patch, Matrix4x4 toWorld, out string note)
        {
            float minX = Mathf.Min(incisionStart.x, incisionEnd.x) - WindowSideMargin, maxX = Mathf.Max(incisionStart.x, incisionEnd.x) + WindowSideMargin;
            float minZ = Mathf.Min(incisionStart.z, incisionEnd.z) - WindowEndMargin, maxZ = Mathf.Max(incisionStart.z, incisionEnd.z) + WindowEndMargin;
            // Whole cells, centred.
            float cx = (minX + maxX) * 0.5f, cz = (minZ + maxZ) * 0.5f;
            float w = Mathf.Max(1, Mathf.RoundToInt((maxX - minX) / DrapeCell)) * DrapeCell, h = Mathf.Max(1, Mathf.RoundToInt((maxZ - minZ) / DrapeCell)) * DrapeCell;
            var window = new Rect(cx - w * 0.5f, cz - h * 0.5f, w, h);
            // The patch's extent (world xz) for the log: the window must lie inside it.
            float pMinX = float.MaxValue, pMaxX = float.MinValue, pMinZ = float.MaxValue, pMaxZ = float.MinValue;
            foreach (Vec3 v in patch.Positions)
            {
                Vector3 p = toWorld.MultiplyPoint3x4(CoreConvert.ToVector3(v));
                pMinX = Mathf.Min(pMinX, p.x); pMaxX = Mathf.Max(pMaxX, p.x); pMinZ = Mathf.Min(pMinZ, p.z); pMaxZ = Mathf.Max(pMaxZ, p.z);
            }
            float inside = Mathf.Min(Mathf.Min(window.xMin - pMinX, pMaxX - window.xMax), Mathf.Min(window.yMin - pMinZ, pMaxZ - window.yMax));
            note = (window.width * 1000f).ToString("0") + " x " + (window.height * 1000f).ToString("0") + " mm (world x by z) at (" + window.center.x.ToString("0.000") + ", " + window.center.y.ToString("0.000") +
                   "); the skin patch spans " + ((pMaxX - pMinX) * 1000f).ToString("0") + " x " + ((pMaxZ - pMinZ) * 1000f).ToString("0") + " mm, the window lies " + (inside * 1000f).ToString("0") + " mm inside its bounding box at the nearest side";
            return window;
        }

        /// <summary>
        /// The drape: one sheet over the table from the foot end to the anaesthesia screen (screenX) that lies on the
        /// body (height field of the body meshes, lifted a few millimetres, spread like cloth so it tents over edges),
        /// open over the window (world xz) around the incision, with skirts down the table sides and the foot end, and
        /// the anaesthesia screen across the table (a sheet standing from the table to 45 cm above it). The grid lines
        /// pass through the window edges, so the opening has straight edges.
        /// </summary>
        private static List<Renderer> BuildFenestratedDrape(Vector3 tableTop, Vector3 tableSize, Rect window, float screenX, IList<MeshData> bodyMeshes, Matrix4x4 toWorld)
        {
            var renderers = new List<Renderer>();
            Material drape = TissueMaterialLibrary.Room("Drape");
            var root = new GameObject("Drape");
            const float clearance = 0.004f, slope = 1.0f, hang = 0.4f, t = 0.003f, screenHeight = 0.45f;
            float cell = DrapeCell;
            float xFoot = tableTop.x - tableSize.x * 0.5f - 0.06f, x1 = screenX;
            float sizeZ = tableSize.z + 0.12f, zMin = tableTop.z - sizeZ * 0.5f, zMax = zMin + sizeZ;
            // Grid lines through the window edges, covering the table.
            float x0 = window.xMin - Mathf.Ceil((window.xMin - xFoot) / cell) * cell;
            float z0 = window.yMin - Mathf.Ceil((window.yMin - zMin) / cell) * cell;
            int nx = Mathf.CeilToInt((x1 - x0) / cell) + 1, nz = Mathf.CeilToInt((zMax - z0) / cell) + 1;
            float dx = cell, dz = cell;
            var bodyH = new float[nx * nz];
            for (int i = 0; i < bodyH.Length; i++) bodyH[i] = float.NegativeInfinity;
            foreach (MeshData m in bodyMeshes)
            {
                var v = new Vector3[m.VertexCount];
                for (int i = 0; i < v.Length; i++) v[i] = toWorld.MultiplyPoint3x4(CoreConvert.ToVector3(m.Positions[i]));
                for (int k = 0; k < m.Triangles.Length; k += 3)
                    OperatingRoomBuilder.RasteriseMax(v[m.Triangles[k]], v[m.Triangles[k + 1]], v[m.Triangles[k + 2]], bodyH, nx, nz, x0, z0, dx, dz);
                for (int i = 0; i < v.Length; i++) OperatingRoomBuilder.SplatVertex(v[i], bodyH, nx, nz, x0, z0, dx, dz);
            }
            float floorY = tableTop.y + 0.0015f;
            var h = new float[bodyH.Length];
            for (int i = 0; i < h.Length; i++) h[i] = float.IsNegativeInfinity(bodyH[i]) ? floorY : Mathf.Max(floorY, bodyH[i] + clearance);
            var lifted = (float[])h.Clone();
            float diag = Mathf.Sqrt(dx * dx + dz * dz);
            for (int sweep = 0; sweep < 16; sweep++)
            {
                bool forward = (sweep & 1) == 0;
                for (int jj = 0; jj < nz; jj++)
                {
                    int j = forward ? jj : nz - 1 - jj;
                    for (int ii = 0; ii < nx; ii++)
                    {
                        int i = forward ? ii : nx - 1 - ii;
                        float best = h[j * nx + i];
                        for (int oj = -1; oj <= 1; oj++)
                            for (int oi = -1; oi <= 1; oi++)
                            {
                                if (oi == 0 && oj == 0) continue;
                                int ni = i + oi, nj = j + oj;
                                if (ni < 0 || nj < 0 || ni >= nx || nj >= nz) continue;
                                float d = oi != 0 && oj != 0 ? diag : (oi != 0 ? dx : dz);
                                best = Mathf.Max(best, h[nj * nx + ni] - slope * d);
                            }
                        h[j * nx + i] = best;
                    }
                }
            }
            var tmp = new float[h.Length];
            for (int pass = 0; pass < 3; pass++)
            {
                for (int j = 0; j < nz; j++)
                    for (int i = 0; i < nx; i++)
                    {
                        float sum = 0f; int n = 0;
                        for (int oj = -1; oj <= 1; oj++)
                            for (int oi = -1; oi <= 1; oi++)
                            {
                                int ni = i + oi, nj = j + oj;
                                if (ni < 0 || nj < 0 || ni >= nx || nj >= nz) continue;
                                sum += h[nj * nx + ni]; n++;
                            }
                        tmp[j * nx + i] = Mathf.Max(lifted[j * nx + i], sum / n);
                    }
                Array.Copy(tmp, h, h.Length);
            }

            // Vertices: grid points beyond the sheet's outline are pulled onto it (their cells collapse onto the edge).
            // The sides and the foot end meet the skirts on the table; the head end stays on the body under the screen.
            var vertices = new Vector3[nx * nz];
            var uvs = new Vector2[nx * nz];
            for (int j = 0; j < nz; j++)
                for (int i = 0; i < nx; i++)
                {
                    int idx = j * nx + i;
                    float x = Mathf.Clamp(x0 + i * dx, xFoot, x1), z = Mathf.Clamp(z0 + j * dz, zMin, zMax);
                    bool rim = x <= xFoot + 1e-5f || z <= zMin + 1e-5f || z >= zMax - 1e-5f;
                    vertices[idx] = new Vector3(x, rim ? Mathf.Min(h[idx], floorY) : h[idx], z);
                    uvs[idx] = new Vector2(x - xFoot, z - zMin);
                }
            var triangles = new List<int>((nx - 1) * (nz - 1) * 6);
            int open = 0;
            for (int j = 0; j < nz - 1; j++)
                for (int i = 0; i < nx - 1; i++)
                {
                    float cx = x0 + (i + 0.5f) * dx, cz = z0 + (j + 0.5f) * dz;
                    if (window.Contains(new Vector2(cx, cz))) { open++; continue; }
                    int a = j * nx + i, b = a + 1, c = a + nx, d = c + 1;
                    triangles.Add(a); triangles.Add(c); triangles.Add(b);
                    triangles.Add(b); triangles.Add(c); triangles.Add(d);
                }
            var mesh = new Mesh { name = "FenestratedBodyDrape" };
            if (vertices.Length > 65000) mesh.indexFormat = IndexFormat.UInt32;
            mesh.vertices = vertices;
            mesh.uv = uvs;
            mesh.SetTriangles(triangles, 0);
            mesh.RecalculateNormals();
            mesh.RecalculateTangents();
            mesh.RecalculateBounds();
            mesh = SurgeoEditorUtil.SaveMeshAsset(mesh, AssetFolder, "FenestratedBodyDrape");
            var sheet = new GameObject("Sheet");
            sheet.transform.SetParent(root.transform, false);
            sheet.AddComponent<MeshFilter>().sharedMesh = mesh;
            var r = sheet.AddComponent<MeshRenderer>();
            r.sharedMaterial = drape;
            r.shadowCastingMode = ShadowCastingMode.TwoSided;
            sheet.isStatic = true;
            renderers.Add(r);
            Debug.Log("Surgeo: drape sheet " + nx + " x " + nz + " points, " + open + " cells open over the window.");
            // The folded edge of the opening: a soft roll along each window edge, on the sheet, so the opening shows
            // the cloth's thickness instead of a paper edge.
            Mesh hem = WindowHem(window, (x, z) =>
            {
                int i = Mathf.Clamp(Mathf.RoundToInt((x - x0) / dx), 0, nx - 1), j = Mathf.Clamp(Mathf.RoundToInt((z - z0) / dz), 0, nz - 1);
                return h[j * nx + i];
            }, cell * 0.5f, HemRadius);
            hem = SurgeoEditorUtil.SaveMeshAsset(hem, AssetFolder, "DrapeWindowHem");
            var hemGo = new GameObject("Window Hem");
            hemGo.transform.SetParent(root.transform, false);
            hemGo.AddComponent<MeshFilter>().sharedMesh = hem;
            var hemR = hemGo.AddComponent<MeshRenderer>();
            hemR.sharedMaterial = drape;
            hemR.shadowCastingMode = ShadowCastingMode.On;
            hemGo.isStatic = true;
            renderers.Add(hemR);
            float len = x1 - xFoot, cxs = (xFoot + x1) * 0.5f;
            renderers.Add(OperatingRoomBuilder.Primitive(PrimitiveType.Cube, root.transform, "Skirt North", new Vector3(cxs, tableTop.y - hang * 0.5f, zMax), Quaternion.identity, new Vector3(len, hang, t), drape, false, true).GetComponent<Renderer>());
            renderers.Add(OperatingRoomBuilder.Primitive(PrimitiveType.Cube, root.transform, "Skirt South", new Vector3(cxs, tableTop.y - hang * 0.5f, zMin), Quaternion.identity, new Vector3(len, hang, t), drape, false, true).GetComponent<Renderer>());
            renderers.Add(OperatingRoomBuilder.Primitive(PrimitiveType.Cube, root.transform, "Skirt Foot", new Vector3(xFoot, tableTop.y - hang * 0.5f, (zMin + zMax) * 0.5f), Quaternion.identity, new Vector3(t, hang, sizeZ), drape, false, true).GetComponent<Renderer>());
            // The anaesthesia screen: from below the table edge to screenHeight above the table, across the table.
            float screenBottom = tableTop.y - hang, screenTop = tableTop.y + screenHeight;
            renderers.Add(OperatingRoomBuilder.Primitive(PrimitiveType.Cube, root.transform, "Anaesthesia Screen", new Vector3(x1, (screenBottom + screenTop) * 0.5f, (zMin + zMax) * 0.5f), Quaternion.identity, new Vector3(t, screenTop - screenBottom, sizeZ), drape, false, true).GetComponent<Renderer>());
            return renderers;
        }

        // ------------------------------------------------------------------ instruments

        private sealed class Instruments
        {
            public Transform Scalpel, ScalpelTip, Forceps, ForcepsJaws, JawA, JawB, RetractorA, RetractorABlade, RetractorB, RetractorBBlade, Deaver, DeaverBlade, DishDrop, Gauze, GauzeFace;
        }

        /// <summary>A Mayo tray with the scripted instruments (visual only) and a kidney dish with colliders, centred at trayTop.</summary>
        private static Instruments BuildInstruments(Vector3 trayTop, float standZ)
        {
            // Instruments in the smooth blade steel (the brushed table steel streaks at this size). The parts that go into
            // the wound (blades, jaws) use the same steel on the tissue shader, which can draw blood on them (InstrumentBlood).
            Material trayMat = TissueMaterialLibrary.Room("BladeSteel"), steel = trayMat, blade = TissueMaterialLibrary.InstrumentSteel();
            var tools = new Instruments();
            var tray = new GameObject("Mayo Tray");
            tray.transform.position = trayTop;
            var top = GameObject.CreatePrimitive(PrimitiveType.Cube);
            top.name = "Tray";
            top.transform.SetParent(tray.transform, false);
            top.transform.localPosition = new Vector3(0f, -0.006f, 0f);
            top.transform.localScale = new Vector3(0.5f, 0.012f, 0.34f);
            top.GetComponent<MeshRenderer>().sharedMaterial = trayMat;
            // Stand: a pole beside the table and an arm reaching over the patient to the tray.
            float dz = standZ - trayTop.z;
            var pole = GameObject.CreatePrimitive(PrimitiveType.Cylinder);
            pole.name = "Pole";
            UnityEngine.Object.DestroyImmediate(pole.GetComponent<Collider>());
            pole.transform.SetParent(tray.transform, false);
            pole.transform.localPosition = new Vector3(0f, -trayTop.y * 0.5f - 0.01f, dz);
            pole.transform.localScale = new Vector3(0.03f, trayTop.y * 0.5f, 0.03f);
            pole.GetComponent<MeshRenderer>().sharedMaterial = trayMat;
            var arm = GameObject.CreatePrimitive(PrimitiveType.Cube);
            arm.name = "Arm";
            UnityEngine.Object.DestroyImmediate(arm.GetComponent<Collider>());
            arm.transform.SetParent(tray.transform, false);
            arm.transform.localPosition = new Vector3(0f, -0.02f, dz * 0.5f);
            arm.transform.localScale = new Vector3(0.025f, 0.02f, Mathf.Abs(dz));
            arm.GetComponent<MeshRenderer>().sharedMaterial = trayMat;
            var foot = GameObject.CreatePrimitive(PrimitiveType.Cube);
            foot.name = "Base";
            foot.transform.SetParent(tray.transform, false);
            foot.transform.localPosition = new Vector3(0f, -trayTop.y + 0.01f, dz);
            foot.transform.localScale = new Vector3(0.4f, 0.02f, 0.25f);
            foot.GetComponent<MeshRenderer>().sharedMaterial = trayMat;

            // Scalpel: +z from handle to blade, cutting edge on the -y side, blade face normal +x. Tip child at the point.
            tools.Scalpel = new GameObject("Scalpel (scripted)").transform;
            Part(PrimitiveType.Cylinder, tools.Scalpel, "Handle", new Vector3(0f, 0f, -0.05f), Quaternion.Euler(90f, 0f, 0f), new Vector3(0.011f, 0.06f, 0.011f), steel);
            Part(PrimitiveType.Cube, tools.Scalpel, "Blade", new Vector3(0f, -0.002f, 0.027f), Quaternion.identity, new Vector3(0.0012f, 0.011f, 0.036f), blade);
            tools.ScalpelTip = Child(tools.Scalpel, "Tip", new Vector3(0f, -0.006f, 0.045f));
            tools.Scalpel.SetPositionAndRotation(trayTop + new Vector3(-0.1f, 0.006f, 0.14f), Quaternion.LookRotation(Vector3.left, Vector3.back));

            // Babcock forceps: shaft along +y above the jaws, jaws hinge at the bottom; Jaws child between the jaw tips.
            tools.Forceps = new GameObject("Babcock Forceps (scripted)").transform;
            Part(PrimitiveType.Cube, tools.Forceps, "Shaft A", new Vector3(0.0035f, 0.1f, 0f), Quaternion.Euler(0f, 0f, -1.2f), new Vector3(0.004f, 0.18f, 0.006f), steel);
            Part(PrimitiveType.Cube, tools.Forceps, "Shaft B", new Vector3(-0.0035f, 0.1f, 0f), Quaternion.Euler(0f, 0f, 1.2f), new Vector3(0.004f, 0.18f, 0.006f), steel);
            Part(PrimitiveType.Cube, tools.Forceps, "Ring A", new Vector3(0.012f, 0.195f, 0f), Quaternion.identity, new Vector3(0.018f, 0.02f, 0.004f), steel);
            Part(PrimitiveType.Cube, tools.Forceps, "Ring B", new Vector3(-0.012f, 0.195f, 0f), Quaternion.identity, new Vector3(0.018f, 0.02f, 0.004f), steel);
            tools.JawA = Child(tools.Forceps, "Jaw A", new Vector3(0.0025f, 0.012f, 0f));
            tools.JawB = Child(tools.Forceps, "Jaw B", new Vector3(-0.0025f, 0.012f, 0f));
            Part(PrimitiveType.Cube, tools.JawA, "Jaw", new Vector3(0.001f, -0.008f, 0f), Quaternion.identity, new Vector3(0.0025f, 0.016f, 0.007f), blade);
            Part(PrimitiveType.Cube, tools.JawB, "Jaw", new Vector3(-0.001f, -0.008f, 0f), Quaternion.identity, new Vector3(0.0025f, 0.016f, 0.007f), blade);
            tools.ForcepsJaws = Child(tools.Forceps, "Jaws", new Vector3(0f, -0.002f, 0f));
            tools.Forceps.SetPositionAndRotation(trayTop + new Vector3(0.0f, 0.005f, 0.1f), Quaternion.Euler(90f, 90f, 0f));

            // Retractors: handle along +z to the blade, blade hanging down (-y) at the far end; Blade child at its lower middle.
            // Plain blades (no lip): a lip would have to go into tissue that is not cut to hook under the edge.
            tools.RetractorA = Retractor("Langenbeck Retractor A (scripted)", 0.02f, 0.025f, 0f, RetractorHandleAngle, steel, blade, out tools.RetractorABlade);
            tools.RetractorB = Retractor("Langenbeck Retractor B (scripted)", 0.02f, 0.025f, 0f, RetractorHandleAngle, steel, blade, out tools.RetractorBBlade);
            tools.Deaver = Retractor("Deaver Retractor (scripted)", 0.022f, 0.065f, 0f, DeaverHandleAngle, steel, blade, out tools.DeaverBlade);
            tools.RetractorA.SetPositionAndRotation(trayTop + new Vector3(-0.14f, 0.004f, 0.0f), Quaternion.LookRotation(Vector3.right, Vector3.forward));
            tools.RetractorB.SetPositionAndRotation(trayTop + new Vector3(-0.14f, 0.004f, -0.05f), Quaternion.LookRotation(Vector3.right, Vector3.forward));
            tools.Deaver.SetPositionAndRotation(trayTop + new Vector3(-0.14f, 0.004f, -0.1f), Quaternion.LookRotation(Vector3.right, Vector3.forward));

            // A folded gauze swab (no collider: it blots the skin and lies on the drape; Swab soaks up the blood it touches).
            tools.Gauze = GauzePad(TissueMaterialLibrary.Room("Gauze"), GauzeSize, GauzeThickness, out tools.GauzeFace);
            tools.Gauze.SetPositionAndRotation(trayTop + new Vector3(0.12f, 0.0005f, -0.11f), Quaternion.identity);

            // Solid instruments: colliders on the SurgicalTool layer, so the soft tissue that collides with that layer (the
            // abdominal wall) is pushed aside instead of passed through. The scalpel blade stays without a collider (it
            // cuts the wall); the appendix and the ileum do not collide with this layer (the instruments hold them).
            // The forceps are on their own layer: the appendix they hold does not collide with them, but it does with
            // the other instruments.
            PhysicsMaterial toolSurface = InstrumentSurface();
            int toolLayer = LayerMask.NameToLayer(SurgeoLayerSetup.SurgicalToolLayer), graspLayer = LayerMask.NameToLayer(SurgeoLayerSetup.GraspingToolLayer);
            MakeSolid(tools.Scalpel, toolSurface, toolLayer, "Handle");
            MakeSolid(tools.Forceps, toolSurface, graspLayer >= 0 ? graspLayer : toolLayer, "Shaft A", "Shaft B", "Ring A", "Ring B", "Jaw");
            MakeSolid(tools.RetractorA, toolSurface, toolLayer, "Handle", "Blade", "Lip");
            MakeSolid(tools.RetractorB, toolSurface, toolLayer, "Handle", "Blade", "Lip");
            MakeSolid(tools.Deaver, toolSurface, toolLayer, "Handle", "Blade");

            // Blood on the parts that go into the wound: from the tip back as far as they touched bloody tissue.
            // The wound edge a retractor holds lies about 2.5 mm from its blade's centre plane (collider and margin), so
            // the retractors reach further.
            AddInstrumentBlood(tools.Scalpel, "Blade", Vector3.forward, new Vector3(0f, 0.35f, 0f), 0.003f);
            AddInstrumentBlood(tools.Forceps, "Jaw", Vector3.down, new Vector3(0f, 0f, 0.35f), 0.003f);
            AddInstrumentBlood(tools.RetractorA, "Blade", Vector3.down, new Vector3(0.35f, 0f, 0f), 0.0055f);
            AddInstrumentBlood(tools.RetractorB, "Blade", Vector3.down, new Vector3(0.35f, 0f, 0f), 0.0055f);
            AddInstrumentBlood(tools.Deaver, "Blade", Vector3.down, new Vector3(0.35f, 0f, 0f), 0.003f);

            // Kidney dish with colliders (the appendix lands in it).
            var dish = new GameObject("Kidney Dish");
            dish.transform.SetParent(tray.transform, false);
            dish.transform.localPosition = new Vector3(0.14f, 0f, 0.02f);
            DishWall(dish.transform, "Bottom", new Vector3(0f, 0.002f, 0f), new Vector3(0.17f, 0.004f, 0.09f), steel);
            DishWall(dish.transform, "Wall N", new Vector3(0f, 0.017f, 0.045f), new Vector3(0.17f, 0.03f, 0.003f), steel);
            DishWall(dish.transform, "Wall S", new Vector3(0f, 0.017f, -0.045f), new Vector3(0.17f, 0.03f, 0.003f), steel);
            DishWall(dish.transform, "Wall E", new Vector3(0.085f, 0.017f, 0f), new Vector3(0.003f, 0.03f, 0.09f), steel);
            DishWall(dish.transform, "Wall W", new Vector3(-0.085f, 0.017f, 0f), new Vector3(0.003f, 0.03f, 0.09f), steel);
            tools.DishDrop = Child(dish.transform, "Drop", new Vector3(0f, 0.05f, 0f));
            return tools;
        }

        // ------------------------------------------------------------------ operative field

        /// <summary>The recorded operative sweep (ClippingProbe, -surgeo-sweep-out), read by <see cref="PackOperativeField"/>.</summary>
        public const string SweepAsset = AssetFolder + "/OperativeSweep.bytes";
        /// <summary>Clearance (m) kept between the static anatomy and the swept space.</summary>
        public const float PackMargin = 0.003f;
        /// <summary>How fast a push fades away from where it is needed (m of push per m of distance).</summary>
        public const float PackSlope = 0.5f;
        /// <summary>Largest push (m) looked for along one direction.</summary>
        public const float PackMaxShift = 0.1f;
        /// <summary>The furthest (m) a static part is pushed. A part that would have to move further (the sweep goes deep
        /// into it: the mesentery under the ileum the Deaver moves) is pushed this far and the points still in the space
        /// are reported.</summary>
        public const float PackMaxPush = 0.025f;

        /// <summary>
        /// Moves the static anatomy out of the space the operation uses (the operative sweep: every voxel an instrument,
        /// the removed appendix or a moved soft body went through in a recorded scripted run, grown by
        /// <see cref="PackMargin"/>), as the bowel is packed away in a real operation. Static parts do not collide with
        /// anything, so this is what keeps the instruments and the appendix from passing through them. Per part that
        /// reaches into the space: one direction (of 26, none towards the skin) with the least total push; every point
        /// in the space must move along it until it leaves the space for good, and the push fades with distance
        /// (<see cref="PackSlope"/>) so the part bends instead of tearing. A point that the fading push would leave in
        /// the space is pushed through it as well, round after round. The part keeps its triangles; only vertices move.
        /// </summary>
        private static void PackOperativeField(Transform root, List<(BodyPartEntry part, GameObject go)> parts, Vector3 skinNormal, Vec3[] appendixLine, float[] appendixRadii)
        {
            var clock = System.Diagnostics.Stopwatch.StartNew();
            OperativeSweep sweep = null;
            if (System.IO.File.Exists(SweepAsset))
            {
                sweep = OperativeSweep.FromBytes(System.IO.File.ReadAllBytes(SweepAsset));
                if (sweep == null) Debug.LogWarning("Surgeo: " + SweepAsset + " is not an operative sweep; only the room round the appendix is made.");
            }
            else Debug.Log("Surgeo: no operative sweep at " + SweepAsset + " (record one with the player flag -surgeo-sweep-out); only the room round the appendix is made.");
            Vector3 appendixCentre = Vector3.zero;
            foreach (Vec3 q in appendixLine) appendixCentre += CoreConvert.ToVector3(q);
            appendixCentre /= Mathf.Max(1, appendixLine.Length);
            // The sweep grown by the margin (the space every part is pushed out of) and the appendix at rest grown by its
            // clearance (only the parts it is not attached to are pushed out of that).
            OperativeSweep space = sweep != null ? sweep.Dilated(Mathf.CeilToInt(PackMargin / sweep.Voxel)) : new OperativeSweep(appendixCentre - Vector3.one * 0.12f, 0.0015f, 160, 160, 160);
            int sweepVoxels = space.Count();
            OperativeSweep spaceWithAppendix = space.Copy();
            for (int i = 0; i + 1 < appendixLine.Length; i++)
                MarkCapsule(spaceWithAppendix, CoreConvert.ToVector3(appendixLine[i]), CoreConvert.ToVector3(appendixLine[i + 1]), Mathf.Max(appendixRadii[i], appendixRadii[i + 1]) + AppendixClearance);
            Vector3 basePoint = CoreConvert.ToVector3(appendixLine[0]);
            Vector3 smin = space.Origin, smax = space.Max;
            Vector3 outward = skinNormal.sqrMagnitude > 1e-8f ? skinNormal.normalized : Vector3.back;
            var dirs = new List<Vector3>();
            for (int x = -1; x <= 1; x++)
                for (int y = -1; y <= 1; y++)
                    for (int z = -1; z <= 1; z++)
                    {
                        if (x == 0 && y == 0 && z == 0) continue;
                        Vector3 u = new Vector3(x, y, z).normalized;
                        if (Vector3.Dot(u, outward) > 0.35f) continue; // not towards the skin
                        dirs.Add(u);
                    }
            float step = space.Voxel * 0.5f;
            var bones = new List<string>();

            // Distance along u at which the ray from x leaves the space for good (0 when it never enters), -1 when it is
            // still inside at PackMaxShift.
            OperativeSweep current = space;
            float FarExit(Vector3 x, Vector3 u)
            {
                float last = -1f;
                for (float t = 0f; t <= PackMaxShift; t += step)
                    if (current.Contains(x + u * t)) last = t;
                if (last < 0f) return 0f;
                if (last + step > PackMaxShift) return -1f;
                return last + current.Voxel;
            }

            var sb = new System.Text.StringBuilder();
            int movedParts = 0, movedVertices = 0, unresolvedTotal = 0;
            foreach (var (part, go) in parts)
            {
                if (part.Look == "Skin" || part.Look == "Hair") continue;
                var filter = go.GetComponent<MeshFilter>();
                Mesh mesh = filter != null ? filter.sharedMesh : null;
                if (mesh == null) continue;
                Matrix4x4 toCat = root.worldToLocalMatrix * go.transform.localToWorldMatrix;
                Bounds mb = mesh.bounds;
                Vector3 lo = Vector3.positiveInfinity, hi = Vector3.negativeInfinity;
                for (int k = 0; k < 8; k++)
                {
                    Vector3 c = toCat.MultiplyPoint3x4(mb.center + Vector3.Scale(mb.extents, new Vector3((k & 1) != 0 ? 1 : -1, (k & 2) != 0 ? 1 : -1, (k & 4) != 0 ? 1 : -1)));
                    lo = Vector3.Min(lo, c); hi = Vector3.Max(hi, c);
                }
                if (hi.x < smin.x || hi.y < smin.y || hi.z < smin.z || lo.x > smax.x || lo.y > smax.y || lo.z > smax.z) continue;

                current = IsAttachedToAppendix(part, mesh, toCat, basePoint) ? space : spaceWithAppendix;
                Vector3[] local = mesh.vertices;
                int nv = local.Length;
                var p = new Vector3[nv];
                for (int i = 0; i < nv; i++) p[i] = toCat.MultiplyPoint3x4(local[i]);
                int[] tris = mesh.triangles;
                int nt = tris.Length / 3;
                var centre = new Vector3[nt];
                for (int t = 0; t < nt; t++) centre[t] = (p[tris[3 * t]] + p[tris[3 * t + 1]] + p[tris[3 * t + 2]]) * (1f / 3f);

                // Points in the space: vertices and triangle centres (a large triangle can cross a thin instrument's
                // path with all three corners outside it).
                var insideV = new List<int>();
                var insideT = new List<int>();
                for (int i = 0; i < nv; i++) if (current.Contains(p[i])) insideV.Add(i);
                for (int t = 0; t < nt; t++) if (current.Contains(centre[t])) insideT.Add(t);
                if (insideV.Count == 0 && insideT.Count == 0) continue;
                if (IsBone(part)) { bones.Add(part.Id + " " + part.Name + " (" + insideV.Count + " vertices)"); continue; }

                // The direction with the least total push.
                Vector3 best = Vector3.zero;
                double bestCost = double.MaxValue;
                foreach (Vector3 u in dirs)
                {
                    double cost = 0;
                    bool ok = true;
                    foreach (int i in insideV) { float e = FarExit(p[i], u); if (e < 0f) { ok = false; break; } cost += e; }
                    if (ok) foreach (int t in insideT) { float e = FarExit(centre[t], u); if (e < 0f) { ok = false; break; } cost += e; }
                    if (ok && cost < bestCost) { bestCost = cost; best = u; }
                }
                if (bestCost == double.MaxValue) { sb.Append("\n  ").Append(part.Id).Append(' ').Append(part.Name).Append(": no direction clears it (left as it is)"); unresolvedTotal += insideV.Count; continue; }

                // Required pushes (vertex, at least this far along best), then the fading push field, round after round.
                var need = new float[nv];
                var sources = new Dictionary<long, (Vector3 pos, float t)>();
                float cell = 0.003f;
                void AddSource(Vector3 pos, float t)
                {
                    long key = ((long)(Mathf.FloorToInt(pos.x / cell) & 0x1FFFFF) << 42) | ((long)(Mathf.FloorToInt(pos.y / cell) & 0x1FFFFF) << 21) | (long)(Mathf.FloorToInt(pos.z / cell) & 0x1FFFFF);
                    if (!sources.TryGetValue(key, out var old) || t > old.t) sources[key] = (pos, t);
                }
                void Require(int i, float t) { if (t > need[i]) need[i] = t; AddSource(p[i], t); }
                foreach (int i in insideV) Require(i, FarExit(p[i], best));
                foreach (int t in insideT)
                {
                    float e = FarExit(centre[t], best);
                    if (e < 0f) continue;
                    Require(tris[3 * t], e); Require(tris[3 * t + 1], e); Require(tris[3 * t + 2], e);
                }
                var d = new float[nv];
                int unresolved = 0;
                for (int round = 0; round < 12; round++)
                {
                    var src = sources.Values.ToArray();
                    System.Threading.Tasks.Parallel.For(0, nv, i =>
                    {
                        float v = need[i];
                        Vector3 q = p[i];
                        for (int k = 0; k < src.Length; k++)
                        {
                            float r = src[k].t - PackSlope * Vector3.Distance(q, src[k].pos);
                            if (r > v) v = r;
                        }
                        d[i] = v;
                    });
                    int added = 0;
                    unresolved = 0;
                    for (int i = 0; i < nv; i++)
                    {
                        if (d[i] <= 0f || !current.Contains(p[i] + best * d[i])) continue;
                        float e = FarExit(p[i], best);
                        if (e <= need[i] || e < 0f) { unresolved++; continue; }
                        Require(i, e); added++;
                    }
                    for (int t = 0; t < nt; t++)
                    {
                        int a = tris[3 * t], b = tris[3 * t + 1], c = tris[3 * t + 2];
                        float dt = (d[a] + d[b] + d[c]) * (1f / 3f);
                        if (dt <= 0f || !current.Contains(centre[t] + best * dt)) continue;
                        float e = FarExit(centre[t], best);
                        if (e < 0f || (e <= need[a] && e <= need[b] && e <= need[c])) { unresolved++; continue; }
                        Require(a, e); Require(b, e); Require(c, e); added++;
                    }
                    if (added == 0) break;
                }

                // Apply: new vertices (back in the mesh's frame), normals recomputed where the part moved.
                Matrix4x4 fromCat = toCat.inverse;
                var moved = (Vector3[])local.Clone();
                int count = 0;
                float maxShift = 0f;
                for (int i = 0; i < nv; i++)
                {
                    if (d[i] <= 1e-5f) continue;
                    moved[i] = fromCat.MultiplyPoint3x4(p[i] + best * d[i]);
                    count++;
                    maxShift = Mathf.Max(maxShift, d[i]);
                }
                if (count == 0) continue;
                string clampNote = "";
                if (maxShift > PackMaxPush)
                {
                    // A large part (the mesentery under the bowel the Deaver moves): pushed by at most PackMaxPush, the
                    // points that need more stay in the space (counted), the part does not tear or travel far.
                    int still = 0;
                    for (int i = 0; i < nv; i++)
                    {
                        if (d[i] <= 1e-5f) continue;
                        if (d[i] > PackMaxPush) d[i] = PackMaxPush;
                        moved[i] = fromCat.MultiplyPoint3x4(p[i] + best * d[i]);
                        if (current.Contains(p[i] + best * d[i])) still++;
                    }
                    clampNote = " (would need " + (maxShift * 1000f).ToString("0.0") + " mm; held to " + (PackMaxPush * 1000f).ToString("0") + " mm, " + still + " vertices still in the space)";
                    unresolved += still;
                    maxShift = PackMaxPush;
                }
                Mesh copy = UnityEngine.Object.Instantiate(mesh);
                copy.vertices = moved;
                Vector3[] oldNormals = mesh.normals;
                copy.RecalculateNormals();
                if (oldNormals != null && oldNormals.Length == nv)
                {
                    Vector3[] nn = copy.normals;
                    for (int i = 0; i < nv; i++) if (d[i] <= 1e-5f) nn[i] = oldNormals[i];
                    copy.normals = nn;
                }
                if (mesh.tangents != null && mesh.tangents.Length == nv) copy.RecalculateTangents();
                copy.RecalculateBounds();
                filter.sharedMesh = SurgeoEditorUtil.SaveMeshAsset(copy, AssetFolder + "/Packed", part.Id);
                movedParts++;
                movedVertices += count;
                unresolvedTotal += unresolved;
                sb.Append("\n  ").Append(part.Id).Append(' ').Append(part.Name).Append(": ").Append(insideV.Count).Append(" vertices and ").Append(insideT.Count)
                  .Append(" triangle centres in the space; pushed along ").Append(best.ToString("F2")).Append(" up to ").Append((maxShift * 1000f).ToString("0.0")).Append(" mm, ")
                  .Append(count).Append(" vertices moved").Append(unresolved > 0 ? ", " + unresolved + " points left in the space" : "").Append(clampNote);
            }
            Debug.Log("Surgeo: operative field packed in " + clock.ElapsedMilliseconds + " ms: sweep " + (sweep != null ? sweep.Count() + " voxels (" + (sweep.Voxel * 1000f).ToString("0.0") + " mm), grown by " + (PackMargin * 1000f).ToString("0.0") + " mm to " + sweepVoxels : "none") +
                      ", with the appendix at rest (plus " + (AppendixClearance * 1000f).ToString("0.0") + " mm) " + spaceWithAppendix.Count() + "; " + movedParts + " static parts moved, " + movedVertices + " vertices, " + unresolvedTotal + " points left in the space." +
                      (bones.Count > 0 ? " Bones are never moved; in the space: " + string.Join(", ", bones) + "." : "") + sb);
        }

        /// <summary>Room (m) kept between the appendix at rest and the static parts it is not attached to.</summary>
        public const float AppendixClearance = 0.0025f;

        /// <summary>Bones and cartilage: never moved by the packing (an instrument path through them is a path to change).</summary>
        private static bool IsBone(BodyPartEntry part)
        {
            string look = part.Look ?? "";
            return look.IndexOf("Bone", StringComparison.OrdinalIgnoreCase) >= 0 || look.IndexOf("Cartilage", StringComparison.OrdinalIgnoreCase) >= 0 || look.IndexOf("Tooth", StringComparison.OrdinalIgnoreCase) >= 0;
        }

        /// <summary>
        /// The parts the appendix is attached to: the one that holds its base (the base point lies inside it: the
        /// caecum) and its own mesentery and vessels (mesoappendix, appendicular artery and vein).
        /// </summary>
        private static bool IsAttachedToAppendix(BodyPartEntry part, Mesh mesh, Matrix4x4 toCat, Vector3 basePoint)
        {
            string n = part.Name ?? "";
            return n.IndexOf("Mesoappendix", StringComparison.OrdinalIgnoreCase) >= 0 || n.IndexOf("Appendicular", StringComparison.OrdinalIgnoreCase) >= 0 || Contains(mesh, toCat, basePoint);
        }

        /// <summary>Sets every voxel whose centre lies within radius of the segment a to b.</summary>
        private static void MarkCapsule(OperativeSweep grid, Vector3 a, Vector3 b, float radius)
        {
            Vector3 lo = Vector3.Min(a, b) - Vector3.one * radius, hi = Vector3.Max(a, b) + Vector3.one * radius;
            float v = grid.Voxel;
            int x0 = Mathf.Max(0, Mathf.FloorToInt((lo.x - grid.Origin.x) / v)), x1 = Mathf.Min(grid.Nx - 1, Mathf.FloorToInt((hi.x - grid.Origin.x) / v));
            int y0 = Mathf.Max(0, Mathf.FloorToInt((lo.y - grid.Origin.y) / v)), y1 = Mathf.Min(grid.Ny - 1, Mathf.FloorToInt((hi.y - grid.Origin.y) / v));
            int z0 = Mathf.Max(0, Mathf.FloorToInt((lo.z - grid.Origin.z) / v)), z1 = Mathf.Min(grid.Nz - 1, Mathf.FloorToInt((hi.z - grid.Origin.z) / v));
            for (int x = x0; x <= x1; x++)
                for (int y = y0; y <= y1; y++)
                    for (int z = z0; z <= z1; z++)
                        if (DistanceToSegment(grid.Origin + new Vector3(x + 0.5f, y + 0.5f, z + 0.5f) * v, a, b) <= radius) grid.Set(x, y, z);
        }

        /// <summary>Static parts with a vertex this close (m) to the way from the incision to the appendix tip get a field collider.</summary>
        public const float FieldRadius = 0.07f;

        /// <summary>
        /// A mesh collider (a readable copy of the drawn mesh) on the OperativeField layer for every static part that comes
        /// within <see cref="FieldRadius"/> of the segments incision centre to appendix base and base to tip (catalog frame).
        /// The skin and hair are left out (the skin has the window cut out of it: not closed). Returns the count.
        /// </summary>
        private static int BuildFieldColliders(Transform root, List<(BodyPartEntry part, GameObject go)> parts, Vector3 incision, Vector3 appendixBase, Vector3 appendixTip, int layer)
        {
            int count = 0;
            if (layer < 0)
            {
                Debug.LogError("Surgeo: no " + SurgeoLayerSetup.OperativeFieldLayer + " layer (Surgeo/Setup Project); no operative field colliders.");
                return 0;
            }
            Vector3 lo = Vector3.Min(incision, Vector3.Min(appendixBase, appendixTip)) - Vector3.one * FieldRadius;
            Vector3 hi = Vector3.Max(incision, Vector3.Max(appendixBase, appendixTip)) + Vector3.one * FieldRadius;
            foreach (var (part, go) in parts)
            {
                if (part.Look == "Skin" || part.Look == "Hair") continue;
                var filter = go.GetComponent<MeshFilter>();
                Mesh mesh = filter != null ? filter.sharedMesh : null;
                if (mesh == null) continue;
                Matrix4x4 toCatalog = root.worldToLocalMatrix * go.transform.localToWorldMatrix;
                Vector3[] v = mesh.vertices;
                bool near = false;
                for (int i = 0; i < v.Length && !near; i++)
                {
                    Vector3 p = toCatalog.MultiplyPoint3x4(v[i]);
                    if (p.x < lo.x || p.y < lo.y || p.z < lo.z || p.x > hi.x || p.y > hi.y || p.z > hi.z) continue;
                    if (DistanceToSegment(p, incision, appendixBase) <= FieldRadius || DistanceToSegment(p, appendixBase, appendixTip) <= FieldRadius) near = true;
                }
                if (!near) continue;
                Mesh copy = UnityEngine.Object.Instantiate(mesh);
                copy.name = part.Id + "_field";
                Mesh saved = SurgeoEditorUtil.SaveMeshAsset(copy, AssetFolder + "/Field", part.Id);
                var cgo = new GameObject("Field collider");
                cgo.transform.SetParent(go.transform, false);
                cgo.isStatic = true;
                cgo.layer = layer;
                var mc = cgo.AddComponent<MeshCollider>();
                mc.sharedMesh = saved;
                count++;
            }
            return count;
        }

        /// <summary>Speed limit (m/s) of the appendix particles: no surface is crossed within one solver substep.</summary>
        public const float AppendixMaxSpeed = 0.25f;

        /// <summary>Static parts the appendix rests on and is taken out past, within this distance (m) of it.</summary>
        public const float AppendixFloorReach = 0.04f;

        /// <summary>
        /// The static parts the appendix collides with (<see cref="SoftBodySurfaceContact.StaticSurfaces"/>): every part
        /// that comes within <see cref="AppendixFloorReach"/> of the appendix, except the ones it is attached to: the part
        /// that holds its base (the base point lies inside it: the caecum) and its own mesentery and vessels
        /// (mesoappendix, appendicular artery and vein), which it leaves when it is divided. Skin and hair are left out.
        /// </summary>
        /// <summary>Edge length (m) the appendix floor surfaces are simplified to (contact surfaces, not drawn).</summary>
        public const float FloorEdge = 0.003f;

        private static SoftBodySurfaceContact.StaticSurface[] AppendixFloor(Transform root, List<(BodyPartEntry part, GameObject go)> parts, MeshData appendixWall, Vec3[] line, out string note)
        {
            // Own simplified copies (edges about FloorEdge) of the drawn meshes: far fewer triangles for the solver, and
            // not the drawn meshes, which static batching replaces with combined ones in a build.
            var result = new List<SoftBodySurfaceContact.StaticSurface>();
            int trianglesIn = 0, trianglesOut = 0;
            var left = new List<string>();
            int noCollider = 0;
            Bounds3 ab = appendixWall.ComputeBounds();
            Vector3 lo = CoreConvert.ToVector3(ab.Min) - Vector3.one * AppendixFloorReach, hi = CoreConvert.ToVector3(ab.Max) + Vector3.one * AppendixFloorReach;
            Vector3 basePoint = CoreConvert.ToVector3(line[0]);
            foreach (var (part, go) in parts)
            {
                if (part.Look == "Skin" || part.Look == "Hair") continue;
                // The gap fill keeps GapClearance from the appendix at rest and stays out of its way out: not a floor.
                if (part.Id == GapFillId) continue;
                var filter = go.GetComponent<MeshFilter>();
                Mesh mesh = filter != null ? filter.sharedMesh : null;
                if (mesh == null) continue;
                Matrix4x4 toCat = root.worldToLocalMatrix * go.transform.localToWorldMatrix;
                Vector3[] v = mesh.vertices;
                bool near = false;
                for (int i = 0; i < v.Length && !near; i++)
                {
                    Vector3 p = toCat.MultiplyPoint3x4(v[i]);
                    near = p.x >= lo.x && p.y >= lo.y && p.z >= lo.z && p.x <= hi.x && p.y <= hi.y && p.z <= hi.z;
                }
                if (!near) continue;
                if (IsAttachedToAppendix(part, mesh, toCat, basePoint))
                {
                    left.Add(part.Id + " " + part.Name);
                    continue;
                }
                MeshData data = CoreConvert.ToMeshData(mesh, part.Id);
                double area = 0;
                for (int t = 0; t + 2 < data.Triangles.Length; t += 3)
                    area += 0.5 * Vec3.Cross(data.Positions[data.Triangles[t + 1]] - data.Positions[data.Triangles[t]], data.Positions[data.Triangles[t + 2]] - data.Positions[data.Triangles[t]]).Length;
                int target = Mathf.Clamp((int)(area / (0.433 * FloorEdge * FloorEdge)), 40, data.TriangleCount);
                MeshData simple = target < data.TriangleCount ? Surgeo.Core.Processing.MeshSimplifier.Simplify(data, target) : data;
                if (simple == null || simple.TriangleCount == 0) { noCollider++; continue; }
                trianglesIn += data.TriangleCount; trianglesOut += simple.TriangleCount;
                Mesh saved = SurgeoEditorUtil.SaveMeshAsset(CoreConvert.ToUnityMesh(simple), AssetFolder + "/Floor", part.Id);
                result.Add(new SoftBodySurfaceContact.StaticSurface { Mesh = saved, Transform = go.transform });
            }
            note = result.Count + " static parts within " + (AppendixFloorReach * 1000f).ToString("0") + " mm (" + noCollider + " left out: no surface), " + trianglesIn + " triangles simplified to " + trianglesOut +
                   " (edges about " + (FloorEdge * 1000f).ToString("0") + " mm); attached ones left out: " + (left.Count > 0 ? string.Join(", ", left) : "none") + ".";
            return result.ToArray();
        }

        /// <summary>True when the point lies inside the closed mesh (odd number of crossings of a ray along +z), catalog frame.</summary>
        private static bool Contains(Mesh mesh, Matrix4x4 toCat, Vector3 point)
        {
            Vector3[] v = mesh.vertices;
            int[] t = mesh.triangles;
            int crossings = 0;
            for (int k = 0; k + 2 < t.Length; k += 3)
            {
                Vector3 a = toCat.MultiplyPoint3x4(v[t[k]]), b = toCat.MultiplyPoint3x4(v[t[k + 1]]), c = toCat.MultiplyPoint3x4(v[t[k + 2]]);
                float d1 = (b.x - a.x) * (point.y - a.y) - (b.y - a.y) * (point.x - a.x);
                float d2 = (c.x - b.x) * (point.y - b.y) - (c.y - b.y) * (point.x - b.x);
                float d3 = (a.x - c.x) * (point.y - c.y) - (a.y - c.y) * (point.x - c.x);
                bool inside = (d1 > 0f && d2 > 0f && d3 > 0f) || (d1 < 0f && d2 < 0f && d3 < 0f);
                if (!inside) continue;
                Vector3 nrm = Vector3.Cross(b - a, c - a);
                if (Mathf.Abs(nrm.z) < 1e-12f) continue;
                float z = a.z - ((point.x - a.x) * nrm.x + (point.y - a.y) * nrm.y) / nrm.z;
                if (z > point.z) crossings++;
            }
            return (crossings & 1) == 1;
        }

        private static float DistanceToSegment(Vector3 p, Vector3 a, Vector3 b)
        {
            Vector3 ab = b - a;
            float t = ab.sqrMagnitude > 1e-12f ? Mathf.Clamp01(Vector3.Dot(p - a, ab) / ab.sqrMagnitude) : 0f;
            return Vector3.Distance(p, a + ab * t);
        }

        /// <summary>Low friction steel for the instrument colliders (the tissue slides along the instruments).</summary>
        private static PhysicsMaterial InstrumentSurface()
        {
            string path = AssetFolder + "/InstrumentSteel.asset";
            var m = AssetDatabase.LoadAssetAtPath<PhysicsMaterial>(path);
            if (m != null) return m;
            m = new PhysicsMaterial("InstrumentSteel") { dynamicFriction = 0.15f, staticFriction = 0.15f, bounciness = 0f };
            AssetDatabase.CreateAsset(m, path);
            return m;
        }

        /// <summary>
        /// Colliders that match the primitive shape of the named parts (box for a cube, at least
        /// <see cref="MinSolidThickness"/> thick; capsule for a cylinder) on the given layer, and a kinematic rigidbody
        /// on the instrument (it is moved by its transform).
        /// </summary>
        /// <summary>Thinnest instrument collider (m): a thin blade gets a collider this thick, so the tissue particles cannot slip past it.</summary>
        public const float MinSolidThickness = 0.002f;

        private static void MakeSolid(Transform instrument, PhysicsMaterial surface, int layer, params string[] partNames)
        {
            foreach (Transform t in instrument.GetComponentsInChildren<Transform>(true))
            {
                if (Array.IndexOf(partNames, t.name) < 0) continue;
                var mf = t.GetComponent<MeshFilter>();
                if (mf == null || mf.sharedMesh == null) continue;
                Collider c;
                if (mf.sharedMesh.name.IndexOf("Cylinder", StringComparison.OrdinalIgnoreCase) >= 0)
                {
                    var capsule = t.gameObject.AddComponent<CapsuleCollider>();
                    capsule.center = Vector3.zero; capsule.radius = 0.5f; capsule.height = 2f; capsule.direction = 1;
                    c = capsule;
                }
                else
                {
                    var box = t.gameObject.AddComponent<BoxCollider>();
                    Vector3 sc = t.lossyScale;
                    box.center = Vector3.zero;
                    box.size = new Vector3(Mathf.Max(1f, MinSolidThickness / Mathf.Max(1e-5f, Mathf.Abs(sc.x))), Mathf.Max(1f, MinSolidThickness / Mathf.Max(1e-5f, Mathf.Abs(sc.y))), Mathf.Max(1f, MinSolidThickness / Mathf.Max(1e-5f, Mathf.Abs(sc.z))));
                    c = box;
                }
                c.sharedMaterial = surface;
                if (layer >= 0) t.gameObject.layer = layer;
            }
            var rb = instrument.GetComponent<Rigidbody>();
            if (rb == null) rb = instrument.gameObject.AddComponent<Rigidbody>();
            rb.isKinematic = true;
            rb.useGravity = false;
        }

        /// <summary>Handle angle (degrees above the skin) the scripted surgeon holds the wound retractors at; the blades are built at this angle to the handle, so they hang straight down into the wound.</summary>
        public const float RetractorHandleAngle = 45f;
        /// <summary>The same for the Deaver retractor (steeper: its handle rises out of the wound over the medial skin).</summary>
        public const float DeaverHandleAngle = 60f;

        /// <summary>
        /// A retractor: a handle along +z from the root to the blade mount, the blade hanging from the mount along the
        /// mount's -y (tilted by handleAngle, so with the handle held at that angle the blade is perpendicular to the skin) and a lip of lipLength (0 for none) at the blade's lower end, pointing back under
        /// the wound edge. "Blade Point" is on the blade 80 % of the way down.
        /// </summary>
        private static Transform Retractor(string name, float bladeWidth, float bladeDepth, float lipLength, float handleAngle, Material steel, Material bladeSteel, out Transform bladePoint)
        {
            var root = new GameObject(name).transform;
            Part(PrimitiveType.Cube, root, "Handle", new Vector3(0f, 0f, 0.055f), Quaternion.identity, new Vector3(0.007f, 0.0025f, 0.11f), steel);
            Transform mount = Child(root, "Blade Mount", new Vector3(0f, 0f, 0.11f));
            mount.localRotation = Quaternion.Euler(-handleAngle, 0f, 0f);
            // 2 mm steel: as thick as its collider (MinSolidThickness), so the wound edge the blade holds lies on the steel.
            Part(PrimitiveType.Cube, mount, "Blade", new Vector3(0f, -bladeDepth * 0.5f, 0f), Quaternion.identity, new Vector3(bladeWidth, bladeDepth, MinSolidThickness), bladeSteel);
            if (lipLength > 0f)
                Part(PrimitiveType.Cube, mount, "Lip", new Vector3(0f, -bladeDepth + 0.00075f, -lipLength * 0.5f), Quaternion.identity, new Vector3(bladeWidth, 0.0015f, lipLength), steel);
            bladePoint = Child(mount, "Blade Point", new Vector3(0f, -bladeDepth * 0.8f, 0f));
            return root;
        }

        /// <summary>Voxel (m), the radius (m) of the ball whose closing fills the gaps (gaps up to about twice it close), and the half size (m) of the box round the operative field that is filled.</summary>
        public const float GapVoxel = 0.0025f, GapRadius = 0.007f, GapHalfSize = 0.065f;
        /// <summary>Part id of the gap fill in the static part list.</summary>
        public const string GapFillId = "GapFill";
        /// <summary>How far (m) the fill keeps from the soft bodies at rest (the appendix, the ileum; they move).</summary>
        public const float GapClearance = 0.004f;

        /// <summary>
        /// Fills the narrow gaps between the parts near the operative field (the box GapHalfSize round the middle of the
        /// way from the incision to the appendix base): the voxels inside a part (static parts except skin and hair, by
        /// ray parity along y, columns with an odd count left out; the soft bodies at rest; the abdominal wall's slab
        /// under the skin window, each column as deep as the wall there plus 4 mm) are closed with a ball of GapRadius
        /// (Surgeo.Core.Processing.GapFill.Closing); what the closing adds, minus the wall's slab and the operative sweep grown by PackMargin
        /// (the space the operation uses), minus pieces under 40 voxels, is the fill. Its surface (surface nets over the
        /// set blurred once) becomes a static part with the fat look; it keeps GapClearance from the soft bodies at rest.
        /// Null when nothing is filled.
        /// </summary>
        private static GameObject BuildGapFill(Transform root, List<(BodyPartEntry part, GameObject go)> parts, MeshData skinPatch, float[] wallScale, float wallThickness, Vector3 incision, Vector3 appendixBase, List<MeshData> softRest, Material material, Transform parent, out string note)
        {
            var clock = System.Diagnostics.Stopwatch.StartNew();
            float v = GapVoxel;
            int n = Mathf.CeilToInt(2f * GapHalfSize / v);
            Vector3 centre = 0.5f * (incision + appendixBase);
            Vector3 origin = centre - Vector3.one * (0.5f * n * v);
            int nx = n, ny = n, nz = n;
            var occ = new bool[nx * ny * nz];
            Vector3 lo = origin, hi = origin + Vector3.one * (n * v);
            int marked = 0, odd = 0;
            void MarkMesh(Vector3[] verts, int[] tris)
            {
                var columns = new Dictionary<int, List<float>>();
                for (int t = 0; t + 2 < tris.Length; t += 3)
                {
                    Vector3 a = verts[tris[t]], b = verts[tris[t + 1]], c = verts[tris[t + 2]];
                    float x0 = Mathf.Min(a.x, Mathf.Min(b.x, c.x)), x1 = Mathf.Max(a.x, Mathf.Max(b.x, c.x));
                    float z0 = Mathf.Min(a.z, Mathf.Min(b.z, c.z)), z1 = Mathf.Max(a.z, Mathf.Max(b.z, c.z));
                    int i0 = Mathf.Max(0, Mathf.CeilToInt((x0 - origin.x) / v - 0.5f - 0.013f)), i1 = Mathf.Min(nx - 1, Mathf.FloorToInt((x1 - origin.x) / v - 0.5f - 0.013f));
                    int k0 = Mathf.Max(0, Mathf.CeilToInt((z0 - origin.z) / v - 0.5f - 0.017f)), k1 = Mathf.Min(nz - 1, Mathf.FloorToInt((z1 - origin.z) / v - 0.5f - 0.017f));
                    for (int i = i0; i <= i1; i++)
                        for (int k = k0; k <= k1; k++)
                        {
                            // Column centres a little off the grid, so a ray does not pass exactly through mesh vertices.
                            float px = origin.x + (i + 0.5f + 0.013f) * v, pz = origin.z + (k + 0.5f + 0.017f) * v;
                            float d = (b.z - c.z) * (a.x - c.x) + (c.x - b.x) * (a.z - c.z);
                            if (Mathf.Abs(d) < 1e-14f) continue;
                            float w0 = ((b.z - c.z) * (px - c.x) + (c.x - b.x) * (pz - c.z)) / d;
                            float w1 = ((c.z - a.z) * (px - c.x) + (a.x - c.x) * (pz - c.z)) / d;
                            float w2 = 1f - w0 - w1;
                            if (w0 < 0f || w1 < 0f || w2 < 0f) continue;
                            float y = w0 * a.y + w1 * b.y + w2 * c.y;
                            int key = i * nz + k;
                            if (!columns.TryGetValue(key, out List<float> list)) { list = new List<float>(4); columns[key] = list; }
                            list.Add(y);
                        }
                }
                foreach (var kv in columns)
                {
                    List<float> ys = kv.Value;
                    if ((ys.Count & 1) != 0) { odd++; continue; }
                    ys.Sort();
                    int i = kv.Key / nz, k = kv.Key % nz;
                    for (int q = 0; q + 1 < ys.Count; q += 2)
                    {
                        int j0 = Mathf.Max(0, Mathf.CeilToInt((ys[q] - origin.y) / v - 0.5f)), j1 = Mathf.Min(ny - 1, Mathf.FloorToInt((ys[q + 1] - origin.y) / v - 0.5f));
                        for (int j = j0; j <= j1; j++) { int idx = Surgeo.Core.Processing.GapFill.Index(i, j, k, ny, nz); if (!occ[idx]) { occ[idx] = true; marked++; } }
                    }
                }
            }
            bool Overlaps(Vector3[] verts)
            {
                foreach (Vector3 p in verts) if (p.x >= lo.x && p.y >= lo.y && p.z >= lo.z && p.x <= hi.x && p.y <= hi.y && p.z <= hi.z) return true;
                return false;
            }
            int partsIn = 0;
            foreach (var (part, go) in parts)
            {
                if (part.Look == "Skin" || part.Look == "Hair") continue;
                var filter = go.GetComponent<MeshFilter>();
                Mesh mesh = filter != null ? filter.sharedMesh : null;
                if (mesh == null) continue;
                Matrix4x4 toCat = root.worldToLocalMatrix * go.transform.localToWorldMatrix;
                Vector3[] vs = mesh.vertices;
                for (int i = 0; i < vs.Length; i++) vs[i] = toCat.MultiplyPoint3x4(vs[i]);
                if (!Overlaps(vs)) continue;
                MarkMesh(vs, mesh.triangles);
                partsIn++;
            }
            // The soft bodies at rest, marked apart too: the fill keeps GapClearance from them (they move).
            var staticOcc = (bool[])occ.Clone();
            foreach (MeshData m in softRest)
            {
                if (m == null) continue;
                var vs = new Vector3[m.VertexCount];
                for (int i = 0; i < vs.Length; i++) vs[i] = CoreConvert.ToVector3(m.Positions[i]);
                if (!Overlaps(vs)) continue;
                MarkMesh(vs, m.Triangles);
                partsIn++;
            }
            var softOcc = new bool[occ.Length];
            for (int i = 0; i < occ.Length; i++) softOcc[i] = occ[i] && !staticOcc[i];
            float[] softDist = Surgeo.Core.Processing.GapFill.DistanceSquared(softOcc, nx, ny, nz);
            float clear = GapClearance / v;
            // The wall's slab: every skin window column from the skin to its depth plus 4 mm, 3 mm round.
            var wall = new bool[occ.Length];
            Vec3[] normals = VertexNormals(skinPatch);
            int rv = Mathf.CeilToInt(0.003f / v);
            for (int i = 0; i < skinPatch.VertexCount; i++)
            {
                Vector3 p = CoreConvert.ToVector3(skinPatch.Positions[i]);
                float depth = (wallScale != null && i < wallScale.Length ? wallScale[i] : 1f) * wallThickness + 0.004f;
                for (float s = -0.002f; s <= depth; s += 0.5f * v)
                {
                    Vector3 q = p - CoreConvert.ToVector3(normals[i]) * s;
                    int ci = Mathf.FloorToInt((q.x - origin.x) / v), cj = Mathf.FloorToInt((q.y - origin.y) / v), ck = Mathf.FloorToInt((q.z - origin.z) / v);
                    for (int a = ci - rv; a <= ci + rv; a++)
                        for (int b = cj - rv; b <= cj + rv; b++)
                            for (int c = ck - rv; c <= ck + rv; c++)
                                if (a >= 0 && b >= 0 && c >= 0 && a < nx && b < ny && c < nz) wall[Surgeo.Core.Processing.GapFill.Index(a, b, c, ny, nz)] = true;
                }
            }
            var occAll = new bool[occ.Length];
            for (int i = 0; i < occ.Length; i++) occAll[i] = occ[i] || wall[i];
            bool[] closed = Surgeo.Core.Processing.GapFill.Closing(occAll, nx, ny, nz, GapRadius / v);
            // The space the operation uses.
            OperativeSweep sweep = null;
            if (System.IO.File.Exists(SweepAsset)) sweep = OperativeSweep.FromBytes(System.IO.File.ReadAllBytes(SweepAsset));
            OperativeSweep space = sweep != null ? sweep.Dilated(Mathf.CeilToInt(PackMargin / sweep.Voxel)) : null;
            var fillSet = new bool[occ.Length];
            int filled = 0, inSweep = 0, nearSoft = 0;
            for (int x = 0; x < nx; x++)
                for (int y = 0; y < ny; y++)
                    for (int z = 0; z < nz; z++)
                    {
                        int i = Surgeo.Core.Processing.GapFill.Index(x, y, z, ny, nz);
                        if (!closed[i] || occAll[i]) continue;
                        if (softDist[i] <= clear * clear) { nearSoft++; continue; }
                        // The surface nets need the border outside.
                        if (x == 0 || y == 0 || z == 0 || x == nx - 1 || y == ny - 1 || z == nz - 1) continue;
                        Vector3 cpos = origin + new Vector3((x + 0.5f) * v, (y + 0.5f) * v, (z + 0.5f) * v);
                        if (space != null && space.Contains(cpos)) { inSweep++; continue; }
                        fillSet[i] = true;
                        filled++;
                    }
            int small = Surgeo.Core.Processing.GapFill.RemoveSmall(fillSet, nx, ny, nz, 40);
            int kept = 0;
            foreach (bool b in fillSet) if (b) kept++;
            note = partsIn + " parts in a " + (2f * GapHalfSize * 1000f).ToString("0") + " mm box (" + nx + " voxels of " + (v * 1000f).ToString("0.0") + " mm a side), " + marked + " voxels inside them (" + odd + " columns with an odd crossing count left out), closing radius " + (GapRadius * 1000f).ToString("0.0") + " mm: " + filled + " voxels to fill, " + inSweep + " left out in the operative sweep, " + nearSoft + " within " + (GapClearance * 1000f).ToString("0.0") + " mm of a soft body" + (sweep == null ? " (no sweep recorded)" : "") + ", " + small + " small pieces removed, " + kept + " kept (" + (kept * v * v * v * 1e6f).ToString("0.0") + " cm3)";
            if (kept == 0) { note += "; nothing to fill."; return null; }
            float[] field = Surgeo.Core.Processing.GapFill.Blur(fillSet, nx, ny, nz, 1);
            MeshData surface = Surgeo.Core.Processing.GapFill.SurfaceNets(field, nx, ny, nz, 0.5f, CoreConvert.ToVec3(origin), v, 3);
            surface.Name = "GapFill";
            GameObject go2 = StaticMesh(surface, "GapFill_Mesh", "Fat and connective tissue between the organs (filled)", parent, material);
            note += ", surface " + surface.TriangleCount + " triangles, in " + clock.ElapsedMilliseconds + " ms.";
            return go2;
        }

        /// <summary>Side (m) of the folded gauze swab and its thickness in the middle.</summary>
        public const float GauzeSize = 0.06f, GauzeThickness = 0.006f;

        /// <summary>
        /// A folded gauze swab: a soft pad (a grid top and bottom, thickest in the middle and rounded to a thin rim, with
        /// the low ridges of the folds), its contact face child "Face" at the middle of the bottom, forward pointing out
        /// of it (down), and a Swab that soaks up blood with it. Local y up, the pad centred on the origin's x and z, its
        /// bottom at y 0.
        /// </summary>
        private static Transform GauzePad(Material gauze, float size, float thickness, out Transform face)
        {
            var root = new GameObject("Gauze Swab (scripted)").transform;
            const int n = 24;
            var vertices = new List<Vector3>();
            var uvs = new List<Vector2>();
            var triangles = new List<int>();
            float half = 0.5f * size;
            float Height(float u, float v, bool top)
            {
                // u, v in [-1, 1]; rounded to the rim, a ridge where it is folded (thirds), a little lumpy.
                float edge = Mathf.Clamp01((1f - Mathf.Max(Mathf.Abs(u), Mathf.Abs(v))) / 0.18f);
                edge = Mathf.Sqrt(edge);
                float folds = 1f + 0.18f * Mathf.Cos(u * Mathf.PI * 1.5f) * Mathf.Cos(v * Mathf.PI * 1.5f) + 0.1f * Mathf.Abs(Mathf.Sin(v * Mathf.PI * 2f));
                float lump = 1f + 0.12f * Mathf.Sin(u * 11.3f + 1.7f) * Mathf.Sin(v * 9.1f + 0.4f) + 0.06f * Mathf.Sin(u * 23.1f - v * 17.3f);
                return top ? thickness * edge * folds * lump : -0.15f * thickness * edge;
            }
            for (int side = 0; side < 2; side++)
            {
                bool top = side == 0;
                int b0 = vertices.Count;
                for (int j = 0; j <= n; j++)
                    for (int i = 0; i <= n; i++)
                    {
                        float u = 2f * i / n - 1f, v = 2f * j / n - 1f;
                        // Both lifted by 0.15 thickness: the bottom middle at y 0, top and bottom meet at the rim.
                        vertices.Add(new Vector3(u * half, Height(u, v, top) + 0.15f * thickness, v * half));
                        uvs.Add(new Vector2((u + 1f) * 0.5f, (v + 1f) * 0.5f));
                    }
                for (int j = 0; j < n; j++)
                    for (int i = 0; i < n; i++)
                    {
                        int a = b0 + j * (n + 1) + i, b = a + 1, c = a + n + 1, d = c + 1;
                        if (top) { triangles.Add(a); triangles.Add(c); triangles.Add(b); triangles.Add(b); triangles.Add(c); triangles.Add(d); }
                        else { triangles.Add(a); triangles.Add(b); triangles.Add(c); triangles.Add(b); triangles.Add(d); triangles.Add(c); }
                    }
            }
            var mesh = new Mesh { name = "GauzePad" };
            mesh.SetVertices(vertices);
            mesh.SetUVs(0, uvs);
            mesh.SetTriangles(triangles, 0);
            mesh.RecalculateNormals();
            mesh.RecalculateTangents();
            mesh.RecalculateBounds();
            mesh = SurgeoEditorUtil.SaveMeshAsset(mesh, AssetFolder, "GauzePad");
            var pad = new GameObject("Pad");
            pad.transform.SetParent(root, false);
            pad.AddComponent<MeshFilter>().sharedMesh = mesh;
            var r = pad.AddComponent<MeshRenderer>();
            r.sharedMaterial = gauze;
            face = Child(root, "Face", Vector3.zero);
            face.localRotation = Quaternion.LookRotation(Vector3.down, Vector3.forward);
            var swab = root.gameObject.AddComponent<Swab>();
            swab.Face = face;
            swab.HalfSize = new Vector2(0.4f * size, 0.4f * size);
            swab.Thickness = thickness;
            swab.Reach = 0.006f;
            return root;
        }

        /// <summary>The blood look of the soft bodies' materials from the shader's defaults (the catalog's materials keep old values otherwise).</summary>
        private static void ResetBloodLook(Material[] materials)
        {
            foreach (Material m in materials)
            {
                if (m == null || !m.HasProperty("_SurgeoBloodColor")) continue;
                HdrpMaterials.ResetBloodLook(m);
                EditorUtility.SetDirty(m);
            }
        }

        /// <summary>
        /// InstrumentBlood on an instrument for its parts named partName (unit cubes): blood from the tip (object
        /// direction tip) back, sampled across at plus and minus across, picked up within reach (m) of bloody tissue.
        /// </summary>
        private static void AddInstrumentBlood(Transform instrument, string partName, Vector3 tip, Vector3 across, float reach)
        {
            var parts = new List<InstrumentBlood.Part>();
            foreach (Transform t in instrument.GetComponentsInChildren<Transform>(true))
            {
                if (t.name != partName) continue;
                var r = t.GetComponent<MeshRenderer>();
                if (r == null) continue;
                parts.Add(new InstrumentBlood.Part { Renderer = r, Axis = tip, Length = 1f, Across = across });
            }
            if (parts.Count == 0) { Debug.LogWarning("Surgeo: no part '" + partName + "' on " + instrument.name + " for blood."); return; }
            var blood = instrument.gameObject.AddComponent<InstrumentBlood>();
            blood.Parts = parts.ToArray();
            blood.Reach = reach;
        }

        private static void DishWall(Transform parent, string name, Vector3 local, Vector3 size, Material material)
        {
            var go = GameObject.CreatePrimitive(PrimitiveType.Cube);
            go.name = name;
            go.transform.SetParent(parent, false);
            go.transform.localPosition = local;
            go.transform.localScale = size;
            go.GetComponent<MeshRenderer>().sharedMaterial = material;
        }

        private static GameObject Part(PrimitiveType type, Transform parent, string name, Vector3 local, Quaternion rotation, Vector3 scale, Material material)
        {
            var go = GameObject.CreatePrimitive(type);
            go.name = name;
            UnityEngine.Object.DestroyImmediate(go.GetComponent<Collider>());
            go.transform.SetParent(parent, false);
            go.transform.localPosition = local;
            go.transform.localRotation = rotation;
            go.transform.localScale = scale;
            var r = go.GetComponent<MeshRenderer>();
            r.sharedMaterial = material;
            return go;
        }

        private static Transform Child(Transform parent, string name, Vector3 local)
        {
            var t = new GameObject(name).transform;
            t.SetParent(parent, false);
            t.localPosition = local;
            return t;
        }
    }
}
