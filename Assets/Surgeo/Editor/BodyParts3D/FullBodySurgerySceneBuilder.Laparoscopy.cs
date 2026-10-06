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
using Surgeo.Core.Processing;
using Surgeo.Core.Tissue;
using Surgeo.Demo;
using Surgeo.Editor.Rendering;
using Surgeo.Runtime;
using SimulationMode = Surgeo.Core.Deformable.SimulationMode;

namespace Surgeo.Editor.BodyParts3D
{
    /// <summary>
    /// Surgeo > BodyParts3D > Create Laparoscopic Appendectomy Scene: the same full body patient as the open
    /// appendectomy (every BodyParts3D part on the table), set up for laparoscopy:
    ///   * the abdominal wall (skin, muscles and the vessels in the wall) has two shapes, flat and filled with gas
    ///     (<see cref="Pneumoperitoneum"/>: the wall rises as a dome, LapLift at the middle), blended by the
    ///     "Insufflation" <see cref="MeshBlend"/>;
    ///   * the small bowel has two places, as it lies and slid out of the right lower quadrant and the pelvis when the
    ///     table tilts head down and left side down (<see cref="OrganSlide"/>), blended by the "Bowel slide" MeshBlend;
    ///   * the lining of the gas filled cavity (parietal peritoneum, <see cref="CavityLining"/>) covers the abdominal
    ///     wall, the retroperitoneum and the pelvis, so the scope sees a closed, smooth cavity and not the muscles, bones
    ///     and gaps of the BodyParts3D model;
    ///   * the appendix (hollow organ wall) and the terminal ileum are soft bodies, as in the open scene;
    ///   * the camera has an <see cref="Endoscope"/>: V switches to the laparoscope's picture.
    /// The organs are classified as in the cavity (organ: bowel, liver, spleen, gall bladder, mesentery and the vessels
    /// in it) or behind the lining (wall: everything else).
    /// </summary>
    public static partial class FullBodySurgerySceneBuilder
    {
        public const string LapScenePath = "Assets/Surgeo/Scenes/FullBodyLapAppendectomy.unity";
        public const string LapAssetFolder = "Assets/Surgeo/Generated/FullBodyLap";

        /// <summary>Rise of the abdominal wall at the middle of the dome (m) at full insufflation.</summary>
        public const float LapLift = 0.05f;
        /// <summary>How far the small bowel slides (m) out of the right lower quadrant when the table tilts.</summary>
        public const float LapBowelSlide = 0.05f;
        /// <summary>Voxel size (m) of the cavity lining.</summary>
        public const float LapVoxel = 0.0025f;
        /// <summary>
        /// The lining lies at least this far (m) under the skin: the BodyParts3D wall has no rectus muscle and no
        /// preperitoneal fat, so its own depth (skin to external oblique, about 12 mm at the umbilicus) is too thin.
        /// </summary>
        public const float LapMinWall = 0.018f;
        public const string MesoappendixId = "FJ3397";

        static string _folder = AssetFolder;
        static string Folder => _folder;

        [MenuItem("Surgeo/BodyParts3D/Create Laparoscopic Appendectomy Scene", priority = 75)]
        public static void CreateLapMenu()
        {
            if (!EditorUtility.DisplayDialog("Surgeo", "Create the laparoscopic appendectomy scene? It needs the BodyParts3D catalog and generates the insufflated abdominal wall, the slid bowel, the lining of the cavity and the soft bodies. The current scene must be saved first.", "Create", "Cancel")) return;
            if (!EditorSceneManager.SaveCurrentModifiedScenesIfUserWantsTo()) return;
            try { BuildLaparoscopic(LapScenePath); }
            finally { EditorUtility.ClearProgressBar(); _folder = AssetFolder; }
        }

        /// <summary>Batch mode: -executeMethod Surgeo.Editor.BodyParts3D.FullBodySurgerySceneBuilder.BuildLapFromCommandLine</summary>
        public static void BuildLapFromCommandLine()
        {
            int code = 1;
            try { code = BuildLaparoscopic(LapScenePath) != null ? 0 : 1; }
            catch (Exception e) { Debug.LogException(e); }
            finally { EditorUtility.ClearProgressBar(); _folder = AssetFolder; }
            EditorApplication.Exit(code);
        }

        static readonly string[] LapOrganVessels = { "superior mesenteric", "sigmoid", "colic", "ileal", "jejunal", "ileocolic", "appendicular", "gastric", "gastro", "epiploic", "hepatic", "portal", "cystic", "marginal" };

        /// <summary>True for a part that lies in the peritoneal cavity (has its own surface there), false for the wall and what lies behind the lining.</summary>
        public static bool LapIsOrgan(BodyPartEntry p)
        {
            string n = (p.Name ?? "").ToLowerInvariant();
            if (p.Look == "Bowel" || p.Look == "Liver" || p.Look == "Spleen" || p.Look == "Bile" || p.Look == "Fat" || n.Contains("taenia")) return true;
            return (p.Look == "Artery" || p.Look == "Vein") && LapOrganVessels.Any(k => n.Contains(k)) && !n.Contains("inferior mesenteric") && !n.Contains("epigastric");
        }

        /// <summary>The small bowel and its mesentery and vessels (they slide with the table tilt).</summary>
        public static bool LapIsSmallBowel(BodyPartEntry p)
        {
            string n = (p.Name ?? "").ToLowerInvariant();
            return n.Contains("ileum") || n.Contains("jejun") || n.Contains("mesentery of small") || n.Contains("ileal") || n.Contains("jejunal") || n.Contains("superior mesenteric");
        }

        /// <summary>The insufflated shape of the abdomen (catalog frame), centred between the pubis and the costal margin.</summary>
        public static Pneumoperitoneum LapDome() => new Pneumoperitoneum { CentreX = 0f, CentreY = 0.95f, HalfWidth = 0.14f, HalfUp = 0.15f, HalfDown = 0.15f, Lift = LapLift, Bulge = 0.012f, FrontZ = -0.19f, BackZ = -0.10f, WallDepth = 0.03f, WallFade = 0.02f };

        public static OrganSlide LapSlide() => new OrganSlide { Distance = LapBowelSlide };

        /// <summary>Distance (m) to a mesh surface, per voxel (EDT of the surface voxels).</summary>
        static float[] SurfaceDistance(VoxelSpace s, Vec3[] positions, int[] triangles)
        {
            var mark = new bool[s.Count];
            MeshVoxels.MarkSurface(positions, triangles, s, mark, null, 0);
            float[] d2 = GapFill.DistanceSquared(mark, s.Nx, s.Ny, s.Nz);
            var d = new float[d2.Length];
            for (int i = 0; i < d.Length; i++) d[i] = d2[i] >= float.MaxValue ? 1f : Mathf.Sqrt(d2[i]) * s.Voxel;
            return d;
        }

        /// <summary>Where the laparoscopy happens, in the catalog frame (the patient root's local space).</summary>
        public struct LapPlan
        {
            public Vector3 Umbilicus, UmbilicusDomed;
            public Vector3 AppendixBase, AppendixAxis, AppendixTip, AppendixCentre;
            public Vector3 PortUmbilical, PortLeftLower, PortSuprapubic;
        }

        public static GameObject BuildLaparoscopic(string scenePath)
        {
            var clock = System.Diagnostics.Stopwatch.StartNew();
            _folder = LapAssetFolder;
            if (!SurgeoLayerSetup.IsSetUp()) SurgeoLayerSetup.SetupMenu();
            BodyPartCatalog catalog = BodyParts3DCatalogBuilder.Load();
            if (catalog == null || catalog.Count == 0 || catalog.Parts.Any(p => p.Mesh == null))
                catalog = BodyParts3DCatalogBuilder.BuildCatalog(BodyParts3DCatalogBuilder.RootOf(catalog), true);
            if (catalog == null || catalog.Count == 0) { Debug.LogError("Surgeo: no BodyParts3D catalog; see SampleModels/BodyParts3D/BP3D_4.0/README.md."); return null; }
            BodyPartEntry skinEntry = catalog.Find(SkinId), appendixEntry = catalog.Find(AppendixId);
            if (skinEntry?.Mesh == null || appendixEntry?.Mesh == null) { Debug.LogError("Surgeo: the laparoscopy scene needs the skin and the appendix (" + SkinId + ", " + AppendixId + ")."); return null; }
            SurgeoRenderingSetup.EnsureReady();
            TissueMaterialLibrary.EnsureAll();
            SurgeoEditorUtil.EnsureFolder(LapAssetFolder);

            MeshData skin = CoreConvert.ToMeshData(skinEntry.Mesh, "Skin");
            MeshData appendix = CoreConvert.ToMeshData(appendixEntry.Mesh, "Appendix");
            var plan = new LapPlan();

            // ---- landmarks: the umbilicus is the deepest dent of the front of the skin near the midline
            FrontHeight front = FrontHeight.Of(skin.Positions, skin.Triangles, -0.20f, 0.70f, 0.002f, 201, 301);
            Vec3 umb = front.Dent(-0.03f, 0.03f, 0.85f, 1.10f, 0.025f, out float dent);
            plan.Umbilicus = CoreConvert.ToVector3(umb);
            Debug.Log("Surgeo: umbilicus at " + plan.Umbilicus.ToString("F3") + " (catalog), " + (dent * 1000f).ToString("0.0") + " mm deep.");

            // ---- scene, table, patient root
            EditorUtility.DisplayProgressBar("Surgeo", "Building the scene", 0.05f);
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
            var rootPosition = new Vector3(tableTop.x - (body.Min.y + body.Max.y) * 0.5f, padTop + 0.003f + body.Max.z, tableTop.z + (body.Min.x + body.Max.x) * 0.5f);
            var root = new GameObject(BodyPartBrowserWindow.RootName);
            root.transform.SetPositionAndRotation(rootPosition, SupineRotation);
            Transform rootT = root.transform;
            Transform Group(string look)
            {
                Transform g = rootT.Find(look);
                if (g != null) return g;
                g = new GameObject(look).transform;
                g.SetParent(rootT, false);
                return g;
            }

            // ---- static parts (all but the soft bodies)
            EditorUtility.DisplayProgressBar("Surgeo", "Placing the anatomy", 0.1f);
            var soft = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { AppendixId };
            foreach (string id in IleumIds) soft.Add(id);
            var staticParts = new List<(BodyPartEntry part, GameObject go)>();
            foreach (BodyPartEntry part in catalog.Parts.Where(p => p.Mesh != null).OrderBy(p => p.Look).ThenBy(p => p.Id))
            {
                if (soft.Contains(part.Id)) continue;
                GameObject go = catalog.Instantiate(part.Id, Group(part.Look));
                if (go == null) continue;
                go.isStatic = true;
                staticParts.Add((part, go));
            }
            EditorUtility.DisplayProgressBar("Surgeo", "Keeping the parts under the skin", 0.15f);
            ConformToSkin(skin, staticParts, new MeshData());
            // Iodine on the whole abdomen.
            Material prepped = TissueMaterialLibrary.PreppedSkin(new Vector4(plan.Umbilicus.x, plan.Umbilicus.y - 0.03f, plan.Umbilicus.z, 0.2f));
            foreach (var (part, go) in staticParts)
                if (part.Id == SkinId && prepped != null) go.GetComponent<MeshRenderer>().sharedMaterial = prepped;

            // ---- insufflation: the wall parts get a domed copy (MeshBlend "Insufflation")
            EditorUtility.DisplayProgressBar("Surgeo", "The gas filled abdomen", 0.2f);
            Pneumoperitoneum dome = LapDome();
            var depthSpace = VoxelSpace.Around(new Vec3(-0.22f, 0.70f, -0.30f), new Vec3(0.22f, 1.25f, 0.06f), 0.003f, 1);
            float[] skinDepth = SurfaceDistance(depthSpace, skin.Positions, skin.Triangles);
            var insufflation = new GameObject("Insufflation").AddComponent<MeshBlend>();
            insufflation.transform.SetParent(rootT, false);
            insufflation.Label = "Insufflation";
            int domedParts = 0, domedVertices = 0;
            float maxLift = 0f;
            foreach (var (part, go) in staticParts)
            {
                if (LapIsOrgan(part) || part.Look == "Bone" || part.Look == "Cartilage" || part.Look == "Hair" || part.Look == "Tooth") continue;
                var filter = go.GetComponent<MeshFilter>();
                Mesh from = filter.sharedMesh;
                Vector3[] v = from.vertices;
                int moved = 0;
                for (int i = 0; i < v.Length; i++)
                {
                    Vec3 p = CoreConvert.ToVec3(v[i]);
                    Vec3 d = dome.Displacement(p, depthSpace.Sample(skinDepth, p));
                    if (d.LengthSq < 1e-10f) continue;
                    moved++;
                    maxLift = Mathf.Max(maxLift, d.Length);
                    v[i] += CoreConvert.ToVector3(d);
                }
                if (moved == 0) continue;
                Mesh to = UnityEngine.Object.Instantiate(from);
                to.vertices = v;
                to.RecalculateNormals();
                to.RecalculateBounds();
                to = SurgeoEditorUtil.SaveMeshAsset(to, LapAssetFolder + "/Domed", part.Id);
                insufflation.Entries.Add(new MeshBlend.Entry { Filter = filter, From = from, To = to });
                MakeBlendable(go);
                domedParts++;
                domedVertices += moved;
            }
            plan.UmbilicusDomed = plan.Umbilicus + CoreConvert.ToVector3(dome.Displacement(umb, 0f));
            Debug.Log("Surgeo: insufflation: " + domedParts + " wall parts, " + domedVertices + " vertices move, up to " + (maxLift * 1000f).ToString("0") + " mm; the umbilicus rises to " + plan.UmbilicusDomed.ToString("F3") + ".");

            // ---- the small bowel slides out of the right lower quadrant (MeshBlend "Bowel slide")
            OrganSlide slide = LapSlide();
            var bowelSlide = new GameObject("Bowel slide").AddComponent<MeshBlend>();
            bowelSlide.transform.SetParent(rootT, false);
            bowelSlide.Label = "Bowel slide";
            int slidParts = 0;
            foreach (var (part, go) in staticParts)
            {
                if (!LapIsOrgan(part) || !LapIsSmallBowel(part)) continue;
                var filter = go.GetComponent<MeshFilter>();
                Mesh from = filter.sharedMesh;
                Vector3[] v = from.vertices;
                bool any = false;
                for (int i = 0; i < v.Length; i++)
                {
                    Vec3 s = slide.Shift(CoreConvert.ToVec3(v[i]));
                    if (s.LengthSq < 1e-10f) continue;
                    any = true;
                    v[i] += CoreConvert.ToVector3(s);
                }
                if (!any) continue;
                Mesh to = UnityEngine.Object.Instantiate(from);
                to.vertices = v;
                to.RecalculateNormals();
                to.RecalculateBounds();
                to = SurgeoEditorUtil.SaveMeshAsset(to, LapAssetFolder + "/Slid", part.Id);
                bowelSlide.Entries.Add(new MeshBlend.Entry { Filter = filter, From = from, To = to });
                MakeBlendable(go);
                slidParts++;
            }
            Debug.Log("Surgeo: bowel slide: " + slidParts + " parts of the small bowel and its mesentery, up to " + (slide.Distance * 1000f).ToString("0") + " mm.");

            // ---- soft bodies: the appendix wall and the terminal ileum (as in the open scene)
            EditorUtility.DisplayProgressBar("Surgeo", "The appendix wall", 0.3f);
            MeshData appendixWall = AppendixWallSurface(appendix, AppendixSpacing, out Vec3[] appendixLine, out float[] appendixRadii);
            plan.AppendixBase = CoreConvert.ToVector3(appendixLine[0]);
            plan.AppendixTip = CoreConvert.ToVector3(appendixLine[appendixLine.Length - 1]);
            plan.AppendixCentre = CoreConvert.ToVector3(appendix.ComputeBounds().Center);
            plan.AppendixAxis = (CoreConvert.ToVector3(appendixLine[Mathf.Min(appendixLine.Length - 1, 6)]) - plan.AppendixBase).normalized;
            LayeredTissueSpec bowelSpec = LayeredTissueSpec.BowelWall();
            bowelSpec.Layers[0].InPlanePrestretch = 0.97f;
            bowelSpec.Layers[1].InPlanePrestretch = 0.97f;
            Material bowelMat = catalog.MaterialFor(appendixEntry.Look);
            var bowelMats = new Material[bowelSpec.Layers.Count + 2];
            bowelMats[0] = bowelMat;
            for (int i = 0; i < bowelSpec.Layers.Count; i++) bowelMats[1 + i] = TissueMaterialLibrary.ForTissue(bowelSpec.Layers[i].Look);
            bowelMats[bowelMats.Length - 1] = TissueMaterialLibrary.ForTissue("Mucosa");
            ResetBloodLook(bowelMats);
            LayeredTissueBody appendixTissue = CreateLayered("Appendix (hollow organ wall)", SaveMesh(appendixWall, "AppendixWall_Mesh"), bowelSpec, Group(appendixEntry.Look), bowelMats, true);
            var appendixSupport = appendixTissue.gameObject.AddComponent<SoftBodyRestSupport>();
            appendixSupport.Compliance = 0.05f;
            appendixTissue.gameObject.AddComponent<TissueBleeding>().SkinReach = 0.2f;

            BuildSettings organSettings = BuildSettings.ForQuality(QualityPreset.QuestHigh);
            organSettings.Resolution = ResolutionPreset.Custom;
            organSettings.TargetSurfaceTriangles = 3000;
            organSettings.MaxParticles = 8000;
            var ileumBodies = new List<SoftBodyObject>();
            var softRest = new List<MeshData> { appendixWall };
            foreach (string id in IleumIds)
            {
                BodyPartEntry e = catalog.Find(id);
                if (e?.Mesh == null) continue;
                EditorUtility.DisplayProgressBar("Surgeo", "Generating " + e.Name, 0.35f);
                BuildSettings ileumSettings = organSettings.Clone();
                ileumSettings.VoxelResolution = 18;
                SoftBodyObject b = CreateBody(e.Mesh, e.Name + " " + e.Id, "GenericSoft", SimulationMode.Volume, ileumSettings, Group(e.Look), catalog.MaterialFor(e.Look), false, out BuildReport r);
                b.gameObject.AddComponent<SoftBodyRestSupport>().Compliance = 0.03f;
                LogReport(e.Name, r);
                ileumBodies.Add(b);
                softRest.Add(CoreConvert.ToMeshData(e.Mesh, e.Id));
            }

            // ---- the lining of the cavity, made in the final shape (domed wall, slid bowel)
            EditorUtility.DisplayProgressBar("Surgeo", "The lining of the cavity", 0.45f);
            GameObject lining = BuildLining(rootT, staticParts, insufflation, bowelSlide, softRest, skin, dome, depthSpace, skinDepth, plan, Group("Peritoneum"), out string liningNote);
            Debug.Log("Surgeo: peritoneal lining: " + liningNote);

            // ---- ports (on the domed skin): umbilicus, left lower quadrant (lateral to the rectus), suprapubic midline
            plan.PortUmbilical = plan.UmbilicusDomed;
            plan.PortLeftLower = DomedFront(front, dome, 0.075f, 0.875f);
            plan.PortSuprapubic = DomedFront(front, dome, 0.0f, 0.835f);
            Debug.Log("Surgeo: ports (catalog, on the domed skin): umbilical " + plan.PortUmbilical.ToString("F3") + ", left lower " + plan.PortLeftLower.ToString("F3") + ", suprapubic " + plan.PortSuprapubic.ToString("F3") + ".");

            // ---- patient assembly
            var assembly = root.AddComponent<PatientAssembly>();
            assembly.Table = table.transform;
            assembly.Organ = appendixTissue.GetComponent<SoftBodyObject>();
            assembly.OtherSoftBodies = new List<SoftBodyObject>(ileumBodies);

            // ---- drape: a laparotomy sheet with a window over the whole abdomen
            EditorUtility.DisplayProgressBar("Surgeo", "Draping", 0.7f);
            Vector3 w0 = rootT.TransformPoint(new Vector3(-0.15f, 0.79f, -0.2f)), w1 = rootT.TransformPoint(new Vector3(0.15f, 1.10f, -0.2f));
            var drapeWindow = Rect.MinMaxRect(Mathf.Min(w0.x, w1.x), Mathf.Min(w0.z, w1.z), Mathf.Max(w0.x, w1.x), Mathf.Max(w0.z, w1.z));
            Vector3 site = rootT.TransformPoint(plan.UmbilicusDomed);
            var drapeRenderers = BuildFenestratedDrape(tableTop + Vector3.up * PadThickness, TableSize, drapeWindow, rootT.TransformPoint(new Vector3(0f, 1.25f, 0f)).x, new[] { skin }, rootT.localToWorldMatrix);

            // ---- camera, room
            EditorUtility.DisplayProgressBar("Surgeo", "Room and camera", 0.75f);
            GameObject rig = SceneRigBuilder.CreateXRRig(new Vector3(site.x, 0f, -0.4f));
            Camera camera = rig.GetComponentInChildren<Camera>();
            string sceneName = System.IO.Path.GetFileNameWithoutExtension(scenePath);
            string roomFolder = OperatingRoomBuilder.AssetFolderFor(sceneName);
            OperatingRoomBuilder.Build(tableTop, TableSize, camera, false, null, roomFolder, site, true);
            if (SurgeoHdrpSetup.IsActive)
            {
                var fieldVolume = new GameObject("Surgical Field Exposure").AddComponent<Volume>();
                fieldVolume.isGlobal = true;
                fieldVolume.priority = 20f;
                fieldVolume.sharedProfile = SurgeoHdrpSetup.EnsureSurgicalFieldProfile(AssetFolder + "/SurgicalField_Volume.asset");
            }
            var view = camera.GetComponent<DesktopViewController>();
            Vector3 bodyCentre = rootT.TransformPoint(CoreConvert.ToVector3(body.Center));
            // The surgeon stands on the patient's left (-z), the monitor at the patient's right foot.
            view.Views = new[]
            {
                new DesktopViewController.View { Name = "Surgeon", Pivot = site, Yaw = 10f, Pitch = 50f, Distance = 0.7f },
                new DesktopViewController.View { Name = "Abdomen", Pivot = site, Yaw = 0f, Pitch = 62f, Distance = 0.45f },
                new DesktopViewController.View { Name = "Full body", Pivot = bodyCentre + Vector3.up * 0.08f, Yaw = 148f, Pitch = 30f, Distance = 2.35f },
                new DesktopViewController.View { Name = "Room", Pivot = bodyCentre + Vector3.up * 0.1f, Yaw = -40f, Pitch = 24f, Distance = 3.1f },
                new DesktopViewController.View { Name = "Side", Pivot = site, Yaw = 90f, Pitch = 8f, Distance = 0.8f },
            };
            DesktopViewController.View v0 = view.Views[0];
            Quaternion camRot = Quaternion.Euler(v0.Pitch, v0.Yaw, 0f);
            camera.transform.SetPositionAndRotation(v0.Pivot - camRot * Vector3.forward * v0.Distance, camRot);

            // ---- the laparoscope and its picture
            EditorUtility.DisplayProgressBar("Surgeo", "The laparoscope", 0.8f);
            Endoscope endoscope = BuildEndoscope(camera, view, rootT, out Transform scope);

            // ---- director: command line states and scope views
            var directorGo = new GameObject("Laparoscopy Director");
            var director = directorGo.AddComponent<LapDirector>();
            director.Patient = rootT;
            director.Endoscope = endoscope;
            director.Scope = scope;
            director.Insufflation = insufflation;
            director.BowelSlide = bowelSlide;
            director.PortUmbilical = plan.PortUmbilical;
            director.PortLeftLower = plan.PortLeftLower;
            director.PortSuprapubic = plan.PortSuprapubic;
            director.AppendixBase = plan.AppendixBase;
            director.AppendixCentre = plan.AppendixCentre;
            director.AppendixTip = plan.AppendixTip;
            director.Appendix = appendixTissue;
            director.Ileum = ileumBodies.ToArray();

            var layers = root.AddComponent<AnatomyLayers>();
            layers.Patient = rootT;
            layers.Drape = drapeRenderers.ToArray();

            SceneRigBuilder.CreateLogger("fullbody_lap_appendectomy");
            SceneRigBuilder.CreateNote("Laparoscopic appendectomy", LapInstructions + "\n" + BodyPartCatalog.Attribution + ".");

            EditorUtility.DisplayProgressBar("Surgeo", "Baking reflections", 0.9f);
            OperatingRoomBuilder.BakeReflections(roomFolder, sceneName);
            SceneRigBuilder.SaveScene(scene, scenePath);
            AssetDatabase.SaveAssets();
            EditorUtility.ClearProgressBar();
            _folder = AssetFolder;
            Debug.Log("Surgeo: laparoscopic appendectomy scene with " + staticParts.Count + " static parts saved to " + scenePath + " in " + clock.Elapsed.TotalSeconds.ToString("0.0") + " s.");
            return directorGo;
        }

        public const string LapInstructions =
            "Laparoscopic appendectomy on the full body patient (all BodyParts3D parts on the table).\n" +
            "V switches between the room and the laparoscope's picture. F1 surgeon, F2 abdomen, F3 full body, F4 room.\n" +
            "Simulated: the appendix wall (a hollow organ) and the terminal ileum. The abdominal wall rises as the abdomen fills with gas, the small bowel slides out of the right lower quadrant when the table tilts, and the lining of the cavity (peritoneum) covers the wall and the retroperitoneum.";

        /// <summary>A static part whose mesh changes at run time (MeshBlend): not batched, dynamic geometry for ray tracing.</summary>
        static void MakeBlendable(GameObject go)
        {
            GameObjectUtility.SetStaticEditorFlags(go, 0);
            var r = go.GetComponent<MeshRenderer>();
            if (r != null) r.rayTracingMode = UnityEngine.Experimental.Rendering.RayTracingMode.DynamicGeometry;
        }

        /// <summary>The front of the skin at (x, y) after the dome (catalog frame).</summary>
        static Vector3 DomedFront(FrontHeight front, Pneumoperitoneum dome, float x, float y)
        {
            float z = front.At(x, y);
            if (float.IsNaN(z)) z = -0.18f;
            var p = new Vec3(x, y, z);
            return CoreConvert.ToVector3(p + dome.Displacement(p, 0f));
        }

        /// <summary>
        /// The parietal peritoneum: the lining of the gas filled cavity (<see cref="CavityLining"/>) over the domed wall
        /// parts and what lies behind the cavity, in the final shapes of the blends (domed wall, slid bowel); the cavity
        /// keeps LapMinWall under the skin and stays out of the thighs (below the inguinal line). Added to the
        /// insufflation blend (its flat shape is the dome taken back off; it is shown only when the abdomen is full).
        /// </summary>
        static GameObject BuildLining(Transform root, List<(BodyPartEntry part, GameObject go)> parts, MeshBlend insufflation, MeshBlend bowelSlide, List<MeshData> softRest, MeshData skinRest, Pneumoperitoneum dome, VoxelSpace depthSpace, float[] skinDepth, LapPlan plan, Transform parent, out string note)
        {
            var clock = System.Diagnostics.Stopwatch.StartNew();
            Mesh FinalMesh(GameObject go)
            {
                var f = go.GetComponent<MeshFilter>();
                foreach (MeshBlend b in new[] { insufflation, bowelSlide })
                    foreach (MeshBlend.Entry e in b.Entries) if (e.Filter == f) return e.To;
                return f.sharedMesh;
            }
            // The domed skin, for the depth under the skin in the final shape.
            Vec3[] skinDomed = new Vec3[skinRest.VertexCount];
            for (int i = 0; i < skinDomed.Length; i++)
            {
                Vec3 p = skinRest.Positions[i];
                skinDomed[i] = p + dome.Displacement(p, depthSpace.Sample(skinDepth, p));
            }
            float[] domedDepth = SurfaceDistance(depthSpace, skinDomed, skinRest.Triangles);
            Vector3 u = plan.UmbilicusDomed;
            var s = VoxelSpace.Around(new Vec3(-0.18f, 0.745f, u.z - 0.03f), new Vec3(0.18f, 1.20f, 0.02f), LapVoxel, 1);
            var wall = new bool[s.Count];
            var organ = new bool[s.Count];
            var label = new int[s.Count];
            for (int i = 0; i < label.Length; i++) label[i] = -1;
            var looks = new List<string>();
            int wallParts = 0, organParts = 0, odd = 0;
            for (int k = 0; k < parts.Count; k++)
            {
                var (part, go) = parts[k];
                if (part.Look == "Hair") continue;
                Mesh m = FinalMesh(go);
                Vector3[] vs = m.vertices;
                var pos = new Vec3[vs.Length];
                for (int i = 0; i < vs.Length; i++) pos[i] = CoreConvert.ToVec3(vs[i]);
                if (!MeshVoxels.Overlaps(pos, s)) continue;
                int[] tris = m.triangles;
                bool isOrgan = LapIsOrgan(part);
                MeshVoxels.MarkInside(pos, tris, s, isOrgan ? organ : wall, isOrgan ? null : label, k, out int oc);
                MeshVoxels.MarkSurface(pos, tris, s, isOrgan ? organ : wall, isOrgan ? null : label, k);
                odd += oc;
                if (isOrgan) organParts++; else wallParts++;
            }
            foreach (MeshData m in softRest)
            {
                MeshVoxels.MarkInside(m.Positions, m.Triangles, s, organ, null, 0, out _);
                MeshVoxels.MarkSurface(m.Positions, m.Triangles, s, organ, null, 0);
            }
            bool Allowed(Vec3 p)
            {
                if (depthSpace.Sample(domedDepth, p) < LapMinWall) return false;
                float ax = Mathf.Abs(p.x);
                // Below the inguinal line (pubic tubercle to the anterior superior iliac spine) and in front: the thigh.
                float yIng = 0.795f + Mathf.Max(0f, ax - 0.025f) * (0.11f / 0.09f);
                return !(ax > 0.025f && p.y < yIng && p.z < -0.09f);
            }
            var seeds = new List<Vec3>
            {
                CoreConvert.ToVec3(u + new Vector3(0f, 0f, 0.035f)),
                CoreConvert.ToVec3(plan.AppendixCentre + new Vector3(0f, 0.01f, -0.04f)),
                new Vec3(0f, 0.85f, -0.12f)
            };
            var settings = new CavityLiningSettings();
            CavityLiningResult res = CavityLining.Build(s, wall, label, organ, seeds, settings, Allowed);
            note = wallParts + " wall parts, " + organParts + " organ parts and " + softRest.Count + " soft bodies in " + s.Nx + " x " + s.Ny + " x " + s.Nz + " voxels of " + (LapVoxel * 1000f).ToString("0.0") + " mm (" + odd + " columns with an odd crossing count): " + res.Note;
            if (res.Mesh == null) return null;

            // Vertex colours: what lies under the lining (the look of the nearest wall part), for the shader's tint.
            MeshData lm = res.Mesh;
            var colors = new Color32[lm.VertexCount];
            for (int i = 0; i < colors.Length; i++)
            {
                int l = res.VertexLabel[i];
                string look = l >= 0 && l < parts.Count ? parts[l].part.Look : "";
                float depth = res.VertexDepth[i];
                colors[i] = LiningTint(look, depth);
            }
            // The flat shape: the dome taken back off (fixed point: q = p - D(q)).
            var flat = new Vector3[lm.VertexCount];
            var domed = new Vector3[lm.VertexCount];
            for (int i = 0; i < flat.Length; i++)
            {
                Vec3 p = lm.Positions[i], q = p;
                for (int it = 0; it < 6; it++) q = p - dome.Displacement(q, depthSpace.Sample(skinDepth, q));
                flat[i] = CoreConvert.ToVector3(q);
                domed[i] = CoreConvert.ToVector3(p);
            }
            Mesh toMesh = LiningMesh(domed, lm.Triangles, colors, "PeritonealLining");
            Mesh fromMesh = LiningMesh(flat, lm.Triangles, colors, "PeritonealLining_Flat");
            toMesh = SurgeoEditorUtil.SaveMeshAsset(toMesh, LapAssetFolder, "PeritonealLining");
            fromMesh = SurgeoEditorUtil.SaveMeshAsset(fromMesh, LapAssetFolder, "PeritonealLining_Flat");
            var go2 = new GameObject("Parietal peritoneum (lining of the cavity)");
            go2.transform.SetParent(parent, false);
            var filter = go2.AddComponent<MeshFilter>();
            filter.sharedMesh = toMesh;
            var renderer = go2.AddComponent<MeshRenderer>();
            renderer.sharedMaterial = TissueMaterialLibrary.ForTissue("Fascia");
            MakeBlendable(go2);
            insufflation.Entries.Add(new MeshBlend.Entry { Filter = filter, From = fromMesh, To = toMesh });
            insufflation.ShowFrom.Add(renderer);
            note += ", in " + clock.ElapsedMilliseconds + " ms";
            return go2;
        }

        static Mesh LiningMesh(Vector3[] v, int[] tris, Color32[] colors, string name)
        {
            var m = new Mesh { name = name, indexFormat = IndexFormat.UInt32 };
            m.vertices = v;
            m.triangles = tris;
            m.colors32 = colors;
            m.RecalculateNormals();
            m.RecalculateBounds();
            return m;
        }

        /// <summary>
        /// The tint of the lining from what lies under it (rgb: colour, a: how strongly it shows through, less where it
        /// lies deeper).
        /// </summary>
        static Color32 LiningTint(string look, float depth)
        {
            Color c;
            switch (look)
            {
                case "Muscle": c = new Color(0.72f, 0.36f, 0.32f); break;
                case "Artery": c = new Color(0.75f, 0.25f, 0.25f); break;
                case "Vein": c = new Color(0.40f, 0.30f, 0.45f); break;
                case "Fat": c = new Color(0.92f, 0.80f, 0.50f); break;
                case "Bone": c = new Color(0.90f, 0.86f, 0.78f); break;
                case "Kidney": c = new Color(0.60f, 0.30f, 0.28f); break;
                case "Mucosa": c = new Color(0.85f, 0.70f, 0.62f); break;
                default: c = new Color(0.88f, 0.74f, 0.68f); break;
            }
            float strength = Mathf.Clamp01(1f - (depth - 0.004f) / 0.01f);
            return new Color(c.r, c.g, c.b, strength);
        }

        /// <summary>
        /// The 30 degree laparoscope (10 mm): camera head, light post, shaft 33 cm, lens at the tip; the camera's
        /// Endoscope (round mask ring, scope lamp, scope volume on its own layer).
        /// </summary>
        static Endoscope BuildEndoscope(Camera camera, DesktopViewController view, Transform patient, out Transform scope)
        {
            Material steel = TissueMaterialLibrary.InstrumentSteel();
            Material head = TissueMaterialLibrary.Room("LampHousing");
            Material rubber = TissueMaterialLibrary.Room("Rubber");
            var root = new GameObject("Laparoscope 30 deg 10 mm");
            scope = root.transform;
            const float shaftLength = 0.31f, shaftStart = 0.06f, radius = 0.005f;
            // Shaft along +z from shaftStart to the tip.
            Part(PrimitiveType.Cylinder, scope, "Shaft", new Vector3(0f, 0f, shaftStart + shaftLength * 0.5f), Quaternion.Euler(90f, 0f, 0f), new Vector3(2f * radius, shaftLength * 0.5f, 2f * radius), steel);
            Part(PrimitiveType.Cylinder, scope, "Eyepiece", new Vector3(0f, 0f, shaftStart - 0.012f), Quaternion.Euler(90f, 0f, 0f), new Vector3(0.022f, 0.012f, 0.022f), steel);
            Part(PrimitiveType.Cylinder, scope, "Light post", new Vector3(0f, 0.018f, shaftStart + 0.008f), Quaternion.identity, new Vector3(0.008f, 0.012f, 0.008f), steel);
            Part(PrimitiveType.Cylinder, scope, "Camera head", new Vector3(0f, 0f, shaftStart - 0.045f), Quaternion.Euler(90f, 0f, 0f), new Vector3(0.034f, 0.03f, 0.034f), head);
            Part(PrimitiveType.Cylinder, scope, "Camera cable", new Vector3(0f, 0f, shaftStart - 0.12f), Quaternion.Euler(90f, 0f, 0f), new Vector3(0.008f, 0.06f, 0.008f), rubber);
            foreach (Collider c in root.GetComponentsInChildren<Collider>()) UnityEngine.Object.DestroyImmediate(c);
            var tip = new GameObject("Lens").transform;
            tip.SetParent(scope, false);
            tip.localPosition = new Vector3(0f, 0f, shaftStart + shaftLength);
            tip.localRotation = Quaternion.identity;

            var endoscope = camera.gameObject.AddComponent<Endoscope>();
            endoscope.Tip = tip;
            endoscope.ViewAngle = 30f;
            endoscope.Camera = camera;
            endoscope.Orbit = view;
            endoscope.Horizon = patient;
            // The front of the body (catalog -Z) is up in the picture.
            endoscope.HorizonUpLocal = new Vector3(0f, 0f, -1f);

            // The lamp: a wide spot on the lens axis, small source (2 mm light guide), crisp shadows.
            var lampGo = new GameObject("Scope Lamp");
            lampGo.transform.SetParent(camera.transform, false);
            var lamp = lampGo.AddComponent<Light>();
            lamp.type = LightType.Spot;
            lamp.spotAngle = 120f;
            lamp.innerSpotAngle = 50f;
            lamp.range = 0.6f;
            lamp.useColorTemperature = true;
            lamp.colorTemperature = 5600f;
            lamp.color = Color.white;
            lamp.shadows = LightShadows.Soft;
            lamp.shadowNearPlane = 0.002f;
            lamp.lightmapBakeType = LightmapBakeType.Realtime;
            var keep = SurgeoHdrpLight.Keep(lamp, EndoscopeSetup.ScopeLampCandela);
            keep.ShapeRadius = 0.002f;
            keep.InnerSpotPercent = 40f;
            lamp.enabled = false;
            endoscope.Lamp = lamp;

            // The round field: a black ring at the near plane (no shadows, not in the ray tracing structure).
            var maskGo = new GameObject("Scope Mask");
            maskGo.AddComponent<MeshFilter>().sharedMesh = SurgeoEditorUtil.SaveMeshAsset(Endoscope.RingMesh(), LapAssetFolder, "EndoscopeMaskRing");
            var mr = maskGo.AddComponent<MeshRenderer>();
            mr.sharedMaterial = EndoscopeSetup.MaskMaterial(LapAssetFolder);
            mr.shadowCastingMode = ShadowCastingMode.Off;
            mr.receiveShadows = false;
            mr.rayTracingMode = UnityEngine.Experimental.Rendering.RayTracingMode.Off;
            maskGo.SetActive(false);
            endoscope.Mask = maskGo.transform;

            if (SurgeoHdrpSetup.IsActive)
            {
                int layer = LayerMask.NameToLayer(EndoscopeSetup.ScopeVolumeLayer);
                var volGo = new GameObject("Scope Volume");
                if (layer >= 0) volGo.layer = layer;
                var vol = volGo.AddComponent<Volume>();
                vol.isGlobal = true;
                vol.priority = 100f;
                vol.sharedProfile = EndoscopeSetup.ScopeProfile(LapAssetFolder + "/Scope_Volume.asset");
                var hd = camera.gameObject.AddComponent<EndoscopeHdrp>();
                hd.RoomVolumes = 1;
                hd.ScopeVolumes = layer >= 0 ? (1 | (1 << layer)) : 1;
            }
            return endoscope;
        }
    }
}
