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
        /// <summary>BodyParts3D "pubic hair" (hair of the trunk), clipped before a laparoscopy.</summary>
        public const string ClippedHairId = "FJ2815";
        public const int MesoAlong = 28, MesoAcross = 8;

        /// <summary>
        /// Height (m) of the mesoappendix over the appendix along it (s 0 at the base, 1 at the tip), after the BodyParts3D
        /// mesoappendix: about 9 mm at the base, 35 mm a third of the way out, a few millimetres at the tip.
        /// </summary>
        public static float MesoHeight(float s) => 0.009f + 0.026f * Mathf.Exp(-((s - 0.35f) / 0.2f) * ((s - 0.35f) / 0.2f)) - 0.004f * s;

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
            // The pubic hair (hair of the trunk) is clipped before the prep: not placed.
            var soft = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { AppendixId, MesoappendixId, ClippedHairId };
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

            // ---- the mesoappendix (in place of the BodyParts3D part): a fold of fat from the appendix up to its root on the
            // mesentery of the terminal ileum, pinned at the root and at the caecum, its free edge following the appendix.
            EditorUtility.DisplayProgressBar("Surgeo", "The mesoappendix", 0.4f);
            MesoSheet.Result mesoSheet = MesoSheet.Build(appendixLine, appendixRadii, new Vec3(0f, 1f, -0.15f).Normalized, MesoHeight, MesoAlong, MesoAcross, 0.2f, new Vec3(0f, 0f, 1f), 0.004f, "Mesoappendix");
            var mesoSpec = new LayeredTissueSpec { Shell = false, PinRim = false, PinBottom = false, AllowThroughCut = true, RefineEdgeLength = 0.0015f, RefineRadius = 0.0015f, ContinueRadius = 0.002f, MinCutAdvance = 0.0008f };
            mesoSpec.Layers.Add(new TissueLayerSpec("Serosa", 0.0005f, 1, "Tendon", "Mucosa"));
            mesoSpec.Layers.Add(new TissueLayerSpec("Fat", 0.003f, 1, "Fat", "Fat"));
            Material mesoFat = catalog.MaterialFor("Fat") ?? TissueMaterialLibrary.ForTissue("Fat");
            var mesoMats = new[] { mesoFat, TissueMaterialLibrary.ForTissue("Mucosa"), mesoFat, mesoFat };
            ResetBloodLook(mesoMats);
            LayeredTissueBody meso = CreateLayered("Mesoappendix (fat fold)", SaveMesh(mesoSheet.Mesh, "Mesoappendix_Mesh"), mesoSpec, Group("Fat"), mesoMats, true);
            var anchors = meso.gameObject.AddComponent<SheetAnchors>();
            anchors.Sheet = meso.GetComponent<SoftBodyObject>();
            anchors.Follow = appendixTissue.GetComponent<SoftBodyObject>();
            anchors.Space = rootT;
            var pinned = new List<Vector3>();
            var linked = new List<Vector3>();
            for (int i = 0; i < mesoSheet.Mesh.VertexCount; i++)
            {
                Vec2 st = mesoSheet.Params[i];
                Vector3 p = CoreConvert.ToVector3(mesoSheet.Mesh.Positions[i]);
                if (st.y > 0.999f || st.x < 0.001f) pinned.Add(p);
                else if (st.y < 0.001f) linked.Add(p);
            }
            anchors.Pinned = pinned.ToArray();
            anchors.Linked = linked.ToArray();
            softRest.Add(mesoSheet.Mesh);
            // The line of the sealer's bites: a quarter of the way from the appendix to the root, from the tip to the base.
            var biteLine = new List<Vector3>();
            for (int a = MesoAlong; a >= 2; a -= 3) biteLine.Add(CoreConvert.ToVector3(mesoSheet.Mesh.Positions[a * (MesoAcross + 1) + 2]));
            Debug.Log("Surgeo: mesoappendix sheet " + mesoSheet.Mesh.VertexCount + " vertices (" + pinned.Count + " pinned at the root and the caecum, " + linked.Count + " on the appendix), " + biteLine.Count + " points on the bite line.");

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
                new DesktopViewController.View { Name = "Side", Pivot = site, Yaw = 0f, Pitch = 6f, Distance = 0.8f },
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
            // The lens keeps clear of the lining, the organs and the soft bodies, and sees its target (ScopeClearance).
            var clearance = directorGo.AddComponent<ScopeClearance>();
            if (lining != null && lining.GetComponent<MeshFilter>() != null) clearance.Static.Add(lining.GetComponent<MeshFilter>());
            foreach (var (part, go) in staticParts)
                if (LapIsOrgan(part) && go.GetComponent<MeshFilter>() != null) clearance.Static.Add(go.GetComponent<MeshFilter>());
            clearance.Soft.AddRange(ileumBodies);
            if (appendixTissue != null) clearance.Layered.Add(appendixTissue);
            if (meso != null) clearance.Layered.Add(meso);
            director.Clearance = clearance;
            Debug.Log("Surgeo: scope clearance over " + clearance.Static.Count + " static meshes, " + clearance.Soft.Count + " soft bodies and " + clearance.Layered.Count + " layered bodies.");

            var layers = root.AddComponent<AnatomyLayers>();
            layers.Patient = rootT;
            layers.Drape = drapeRenderers.ToArray();

            // ---- the laparoscopic set: tray of instruments, ports, wall dents, port incisions, the surgeon
            EditorUtility.DisplayProgressBar("Surgeo", "Instruments and ports", 0.85f);
            Vector3 ileumPoint = plan.AppendixCentre;
            {
                float best = float.MaxValue;
                Vector3 want = plan.AppendixBase + new Vector3(0f, 0.012f, -0.02f);
                for (int k = 1; k < 1 + ileumBodies.Count && k < softRest.Count; k++)
                    foreach (Vec3 p in softRest[k].Positions)
                    {
                        float d = (CoreConvert.ToVector3(p) - want).sqrMagnitude;
                        if (d < best) { best = d; ileumPoint = CoreConvert.ToVector3(p); }
                    }
            }
            LapSurgeon surgeon = BuildLapSet(rootT, staticParts, lining, plan, front, director, view, appendixTissue, appendixSupport, ileumBodies, ileumPoint, tableTop);
            surgeon.Mesoappendix = meso;
            surgeon.MesoBiteLine = biteLine.ToArray();
            if (surgeon.Procedure != null) surgeon.Procedure.Mesoappendix = meso;
            Debug.Log("Surgeo: laparoscopic set: " + surgeon.GetComponentsInChildren<LapInstrument>(true).Length + " instruments; terminal ileum grasp point " + ileumPoint.ToString("F3") + ".");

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

        /// <summary>
        /// The instruments on a tray beside the table (the surgeon's side, by the legs), the three trocars at the port
        /// sites (out of sight until they are placed), the wall dents (skin, wall muscles and lining), the port incision
        /// and closure decals (HDRP), the gas tubing, the vessel sealer's smoke, the step recogniser and the scripted
        /// surgeon.
        /// </summary>
        static LapSurgeon BuildLapSet(Transform root, List<(BodyPartEntry part, GameObject go)> parts, GameObject lining, LapPlan plan, FrontHeight front, LapDirector director, DesktopViewController view, LayeredTissueBody appendix, SoftBodyRestSupport appendixSupport, List<SoftBodyObject> ileum, Vector3 ileumPoint, Vector3 tableTop)
        {
            LapInstrumentFactory.Begin(LapAssetFolder);
            var setRoot = new GameObject("Laparoscopic set").transform;
            Vector3 cranial = root.TransformDirection(Vector3.up);
            Vector3 site = root.TransformPoint(plan.UmbilicusDomed);

            // Tray (Mayo stand) beside the table on the surgeon's side (-z), by the legs.
            Vector3 tray = new Vector3(site.x - 0.62f, 1.02f, tableTop.z - TableSize.z * 0.5f - 0.3f);
            Part(PrimitiveType.Cube, setRoot, "Instrument tray", tray, Quaternion.identity, new Vector3(0.5f, 0.012f, 0.38f), TissueMaterialLibrary.Room("Steel"));
            Part(PrimitiveType.Cube, setRoot, "Tray towel", tray + Vector3.up * 0.0065f, Quaternion.identity, new Vector3(0.48f, 0.002f, 0.36f), TissueMaterialLibrary.Room("Drape"));
            Part(PrimitiveType.Cylinder, setRoot, "Tray stand", new Vector3(tray.x, tray.y * 0.5f, tray.z + 0.16f), Quaternion.identity, new Vector3(0.03f, tray.y * 0.5f, 0.03f), TissueMaterialLibrary.Room("Steel"));
            float top = tray.y + 0.0085f;
            Quaternion lie = Quaternion.LookRotation(Vector3.right, Vector3.up);
            int slot = 0;
            Vector3 Slot() => new Vector3(tray.x - 0.2f, top + 0.006f, tray.z - 0.16f + 0.03f * slot++);
            T Lay<T>(T c) where T : Component
            {
                c.transform.SetParent(setRoot, false);
                c.transform.SetPositionAndRotation(Slot(), lie);
                return c;
            }
            LapInstrument scalpel = Lay(LapInstrumentFactory.Scalpel("Scalpel (11 blade)"));
            LapInstrument veress = Lay(LapInstrumentFactory.Veress("Veress needle", out Transform stylet));
            LapInstrument graspL = Lay(LapInstrumentFactory.Grasper("Atraumatic grasper (left lower port)"));
            LapInstrument graspR = Lay(LapInstrumentFactory.Grasper("Atraumatic grasper (suprapubic port)"));
            LapInstrument maryland = Lay(LapInstrumentFactory.Maryland("Maryland dissector"));
            LapInstrument sealer = Lay(LapInstrumentFactory.Sealer("Vessel sealer 5 mm"));
            LapInstrument scissors = Lay(LapInstrumentFactory.Scissors("Laparoscopic scissors"));
            LapInstrument loopApplier = Lay(LapInstrumentFactory.LoopApplier("Endoloop", out Transform loop));
            LapInstrument bag = Lay(LapInstrumentFactory.BagIntroducer("Retrieval bag", out Transform pouch));
            LapInstrument suction = Lay(LapInstrumentFactory.Suction("Suction irrigation"));
            pouch.gameObject.SetActive(false);
            // The scope lies on the tray too.
            if (director != null && director.Scope != null)
            {
                Vector3 p = Slot();
                director.HasScopeRest = true;
                director.ScopeRestPosition = p + Vector3.up * 0.01f;
                director.ScopeRestRotation = lie;
                director.Scope.SetPositionAndRotation(director.ScopeRestPosition, director.ScopeRestRotation);
            }

            // The ports: pivots in the wall, aimed at the right lower quadrant.
            Vector3 aim = root.TransformPoint(plan.AppendixCentre);
            Trocar Port(string name, Vector3 skinLocal, float diameter, bool gas)
            {
                Trocar t = LapInstrumentFactory.Port(name, diameter, 0.015f, gas);
                t.transform.SetParent(setRoot, false);
                Vector3 skin = root.TransformPoint(skinLocal);
                Vector3 inward = (aim - skin).normalized;
                t.transform.SetPositionAndRotation(skin + inward * 0.015f, Quaternion.LookRotation(inward, cranial));
                t.Insertion = 0f;
                t.Apply();
                t.gameObject.SetActive(false);
                return t;
            }
            Trocar umb = Port("Umbilical port 12 mm", plan.PortUmbilical, 0.012f, true);
            Trocar llq = Port("Left lower port 12 mm", plan.PortLeftLower, 0.012f, false);
            Trocar supra = Port("Suprapubic port 5 mm", plan.PortSuprapubic, 0.005f, false);

            // The wall layers that dent round a needle or a trocar.
            var dent = setRoot.gameObject.AddComponent<WallDent>();
            var dentIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { SkinId, "FJ1452", "FJ1452M", "FJ1448" };
            foreach (var (part, go) in parts) if (dentIds.Contains(part.Id)) dent.Targets.Add(go.GetComponent<MeshFilter>());
            if (lining != null) dent.Targets.Add(lining.GetComponent<MeshFilter>());

            // Gas tubing (clear, from the tap away to the insufflator).
            var tubing = new GameObject("Gas tubing").transform;
            tubing.SetParent(setRoot, false);
            Part(PrimitiveType.Cylinder, tubing, "Tube", new Vector3(0f, 0f, 0.3f), Quaternion.Euler(90f, 0f, 0f), new Vector3(0.007f, 0.3f, 0.007f), LapInstrumentFactory.Tubing);
            tubing.gameObject.SetActive(false);

            // Port incisions and closures (rest and domed skin points, for the decals to ride on the wall).
            Vector3 Flat(Vector3 domed)
            {
                float z = front.At(domed.x, domed.y);
                return float.IsNaN(z) ? domed : new Vector3(domed.x, domed.y, z);
            }
            Vector3[] domedSkin = { plan.PortUmbilical, plan.PortLeftLower, plan.PortSuprapubic };
            Vector3[] restSkin = { plan.Umbilicus, Flat(plan.PortLeftLower), Flat(plan.PortSuprapubic) };
            float[] lengths = { 0.014f, 0.013f, 0.007f };
            var incisions = new GameObject[3];
            var closures = new GameObject[3];
            if (SurgeoHdrpSetup.IsActive)
            {
                Material cutMat = LapDecals.Incision(LapAssetFolder + "/Decals"), closedMat = LapDecals.Closure(LapAssetFolder + "/Decals");
                for (int i = 0; i < 3; i++)
                {
                    incisions[i] = PortDecal(setRoot, "Port incision " + i, cutMat, lengths[i], root.TransformDirection(Vector3.forward), cranial);
                    closures[i] = PortDecal(setRoot, "Port closure " + i, closedMat, lengths[i], root.TransformDirection(Vector3.forward), cranial);
                }
            }

            // Smoke of the vessel sealer.
            ParticleSystem smoke = SealerSmoke(setRoot);

            // Recogniser and piece counter.
            var go2 = new GameObject("Laparoscopic Surgeon");
            var pieces = go2.AddComponent<AppendectomyProcedure>();
            pieces.Appendix = appendix;
            pieces.LogMarkers = false;
            pieces.enabled = false;
            var procedure = go2.AddComponent<LapAppendectomyProcedure>();
            procedure.Director = director;
            procedure.Ports = new[] { llq, supra };
            procedure.CameraPort = umb;
            procedure.Appendix = appendix;
            procedure.Ileum = ileum.ToArray();
            procedure.Pieces = pieces;
            var surgeon = go2.AddComponent<LapSurgeon>();
            surgeon.Director = director;
            surgeon.Room = view;
            surgeon.PortUmbilical = umb; surgeon.PortLeftLower = llq; surgeon.PortSuprapubic = supra;
            surgeon.Scalpel = scalpel; surgeon.Veress = veress; surgeon.VeressStylet = stylet;
            surgeon.GrasperLeft = graspL; surgeon.GrasperRight = graspR; surgeon.Maryland = maryland; surgeon.Sealer = sealer;
            surgeon.Scissors = scissors; surgeon.LoopApplier = loopApplier; surgeon.Loop = loop; surgeon.Bag = bag; surgeon.BagPouch = pouch;
            surgeon.Suction = suction;
            surgeon.GasTubing = tubing;
            surgeon.Dent = dent;
            surgeon.Incisions = incisions;
            surgeon.Closures = closures;
            surgeon.IncisionRest = restSkin;
            surgeon.IncisionDomed = domedSkin;
            surgeon.Appendix = appendix;
            surgeon.AppendixSupport = appendixSupport;
            surgeon.Ileum = ileum.ToArray();
            surgeon.Pieces = pieces;
            surgeon.Procedure = procedure;
            surgeon.Smoke = smoke;
            surgeon.AppendixBase = plan.AppendixBase;
            surgeon.AppendixTip = plan.AppendixTip;
            surgeon.AppendixCentre = plan.AppendixCentre;
            surgeon.AppendixAxis = plan.AppendixAxis;
            surgeon.IleumPoint = ileumPoint;
            return surgeon;
        }

        /// <summary>An HDRP decal at a port site (inactive): length along the body, projected along forward (into the skin).</summary>
        static GameObject PortDecal(Transform parent, string name, Material mat, float length, Vector3 forward, Vector3 cranial)
        {
            var go = new GameObject(name);
            go.transform.SetParent(parent, false);
            go.transform.rotation = Quaternion.LookRotation(forward, Vector3.Cross(forward, cranial));
            var d = go.AddComponent<UnityEngine.Rendering.HighDefinition.DecalProjector>();
            d.material = mat;
            d.size = new Vector3(length, length * 0.5f, 0.03f);
            d.pivot = Vector3.zero;
            d.fadeFactor = 1f;
            go.SetActive(false);
            return go;
        }

        /// <summary>The vessel sealer's plume: small grey puffs that rise and spread (HDRP unlit, transparent).</summary>
        static ParticleSystem SealerSmoke(Transform parent)
        {
            var go = new GameObject("Sealer smoke");
            go.transform.SetParent(parent, false);
            var ps = go.AddComponent<ParticleSystem>();
            ps.Stop(true, ParticleSystemStopBehavior.StopEmittingAndClear);
            var main = ps.main;
            main.playOnAwake = false;
            main.loop = true;
            main.duration = 1f;
            main.startLifetime = new ParticleSystem.MinMaxCurve(0.9f, 1.6f);
            main.startSpeed = new ParticleSystem.MinMaxCurve(0.004f, 0.012f);
            main.startSize = new ParticleSystem.MinMaxCurve(0.003f, 0.008f);
            main.startColor = new Color(0.85f, 0.84f, 0.82f, 0.35f);
            main.gravityModifier = -0.004f;
            main.simulationSpace = ParticleSystemSimulationSpace.World;
            main.maxParticles = 400;
            var emission = ps.emission;
            emission.rateOverTime = 70f;
            var shape = ps.shape;
            shape.shapeType = ParticleSystemShapeType.Sphere;
            shape.radius = 0.002f;
            var size = ps.sizeOverLifetime;
            size.enabled = true;
            size.size = new ParticleSystem.MinMaxCurve(1f, AnimationCurve.Linear(0f, 0.6f, 1f, 2.6f));
            var col = ps.colorOverLifetime;
            col.enabled = true;
            var grad = new Gradient();
            grad.SetKeys(new[] { new GradientColorKey(Color.white, 0f), new GradientColorKey(Color.white, 1f) }, new[] { new GradientAlphaKey(0f, 0f), new GradientAlphaKey(0.45f, 0.15f), new GradientAlphaKey(0f, 1f) });
            col.color = grad;
            var noise = ps.noise;
            noise.enabled = true;
            noise.strength = 0.004f;
            noise.frequency = 2f;
            var r = go.GetComponent<ParticleSystemRenderer>();
            r.sharedMaterial = SmokeMaterial(LapAssetFolder + "/SealerSmoke.mat");
            r.renderMode = ParticleSystemRenderMode.Billboard;
            r.shadowCastingMode = ShadowCastingMode.Off;
            return ps;
        }

        static Material SmokeMaterial(string path)
        {
            var m = AssetDatabase.LoadAssetAtPath<Material>(path);
            Shader unlit = Shader.Find("HDRP/Unlit");
            if (m == null)
            {
                m = new Material(unlit != null ? unlit : Shader.Find("Sprites/Default")) { name = "SealerSmoke" };
                AssetDatabase.CreateAsset(m, path);
            }
            // A soft round puff.
            const int n = 64;
            var tex = new Texture2D(n, n, TextureFormat.RGBA32, true);
            var px = new Color[n * n];
            for (int y = 0; y < n; y++)
                for (int x = 0; x < n; x++)
                {
                    float dx = (x + 0.5f) / n * 2f - 1f, dy = (y + 0.5f) / n * 2f - 1f;
                    float r = Mathf.Sqrt(dx * dx + dy * dy);
                    float a = Mathf.Clamp01(1f - r);
                    a = a * a * (0.75f + 0.25f * Mathf.PerlinNoise(x * 0.15f, y * 0.15f));
                    px[y * n + x] = new Color(1f, 1f, 1f, a);
                }
            tex.SetPixels(px);
            tex.Apply(true, false);
            Texture2D saved = BloodStainMaterials.SaveTexture(tex, System.IO.Path.ChangeExtension(path, ".png"));
            if (unlit != null)
            {
                m.SetTexture("_UnlitColorMap", saved);
                m.SetColor("_UnlitColor", new Color(0.8f, 0.8f, 0.78f, 1f));
                m.SetFloat("_SurfaceType", 1f);  // transparent
                m.SetFloat("_BlendMode", 0f);    // alpha
                m.SetFloat("_DoubleSidedEnable", 1f);
                UnityEngine.Rendering.HighDefinition.HDMaterial.ValidateMaterial(m);
            }
            EditorUtility.SetDirty(m);
            return m;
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
            // The soft bodies move: they do not block the cavity, the lining runs on under them and keeps clear of them.
            var softVox = new bool[s.Count];
            foreach (MeshData m in softRest)
            {
                MeshVoxels.MarkInside(m.Positions, m.Triangles, s, softVox, null, 0, out _);
                MeshVoxels.MarkSurface(m.Positions, m.Triangles, s, softVox, null, 0);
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
            CavityLiningResult res = CavityLining.Build(s, wall, label, organ, seeds, settings, Allowed, softVox);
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
            renderer.sharedMaterial = PeritoneumMaterial();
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
        /// The tint of the lining from what lies under it, as a multiplier of the peritoneum's colour (rgb, 1 keeps it;
        /// the shader's _SurgeoTint) and how strongly it shows through (a: less where it lies deeper under the lining).
        /// The thin parietal peritoneum lets the colour of muscle (pink red), vessels (red, blue), fat (yellow) and bone
        /// (white) through.
        /// </summary>
        static Color32 LiningTint(string look, float depth)
        {
            Color c;
            switch (look)
            {
                case "Muscle": c = new Color(1.0f, 0.70f, 0.66f); break;
                case "Artery": c = new Color(1.0f, 0.55f, 0.52f); break;
                case "Vein": c = new Color(0.62f, 0.55f, 0.78f); break;
                case "Fat": c = new Color(1.0f, 0.95f, 0.70f); break;
                case "Bone": c = new Color(1.0f, 1.0f, 0.95f); break;
                case "Kidney": c = new Color(0.85f, 0.55f, 0.50f); break;
                case "Mucosa": c = new Color(1.0f, 0.85f, 0.80f); break;
                case "Tendon": c = new Color(1.0f, 0.97f, 0.93f); break;
                default: c = Color.white; break;
            }
            float strength = Mathf.Clamp01(1f - (depth - 0.004f) / 0.012f);
            return new Color(c.r, c.g, c.b, strength);
        }

        /// <summary>
        /// The parietal peritoneum: the bowel's serosa look (wet, pink, fine vessels) a little paler, with the vertex tint
        /// on (the colour of what lies under the lining, LiningTint).
        /// </summary>
        static Material PeritoneumMaterial()
        {
            Material serosa = TissueMaterialLibrary.ForTissue("Bowel");
            string path = LapAssetFolder + "/Peritoneum.mat";
            var m = AssetDatabase.LoadAssetAtPath<Material>(path);
            if (m == null)
            {
                m = new Material(serosa) { name = "Peritoneum" };
                AssetDatabase.CreateAsset(m, path);
            }
            else m.CopyPropertiesFromMaterial(serosa);
            if (m.HasProperty("_BaseColor")) m.SetColor("_BaseColor", new Color(1.0f, 0.93f, 0.9f));
            if (m.HasProperty("_SurgeoTint")) m.SetVector("_SurgeoTint", new Vector4(1f, 1f, 0f, 0f));
            // The parietal peritoneum shows a sparse net of small vessels (wider apart than on fat).
            if (m.HasProperty("_SurgeoVessels")) m.SetVector("_SurgeoVessels", new Vector4(0.6f, 30f, 0.00045f, 2.3f));
            EditorUtility.SetDirty(m);
            return m;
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
