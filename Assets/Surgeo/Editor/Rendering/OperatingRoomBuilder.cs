using System.Collections.Generic;
using UnityEditor;
using UnityEditor.SceneManagement;
using UnityEngine;
using UnityEngine.Rendering;
using UnityEngine.Rendering.Universal;
using Surgeo.Runtime;

namespace Surgeo.Editor.Rendering
{
    /// <summary>
    /// The operating room around a table: walls, ceiling with light panels, a wall monitor, two surgical lamps (spot
    /// lights, about 4800 K, soft shadows) aimed at the operating site, a ceiling light (directional, soft shadows) and
    /// four panel lights for the walls,
    /// three colour ambient light, a box projected reflection probe (baked to a cubemap asset), the global post
    /// processing volume, a drape over the table and the desktop camera setup (URP post processing on, HDR, no anti
    /// aliasing, DesktopViewController, SurgeoCameraQuality). Only visuals: nothing here has a collider, so the physics
    /// of the scene does not change. Light intensities are Unity light units tuned by eye with the ACES tone mapping.
    /// </summary>
    public static class OperatingRoomBuilder
    {
        public const float RoomHalfSize = 3f;
        public const float RoomHeight = 3f;
        public const string RootName = "Operating Room";
        public const float LampIntensity = 1.6f;
        public const float CeilingLightIntensity = 1.0f;
        public const float PanelLightIntensity = 0.9f;
        // The surgical field lighting (Build with surgicalField): Unity light units as above, tuned by eye with the
        // exposure of SurgeoHdrpSetup.SurgicalFieldExposureEv100; the spot angles in degrees, the inner cone in percent
        // of the angle (HDRP), the lamp head radius in metres.
        public const float MainLampIntensity = 12f, FillLampIntensity = 5f, SurgicalCeilingIntensity = 0.6f, SurgicalPanelIntensity = 0.6f;
        public const float MainLampAngle = 28f, MainLampInner = 35f, FillLampAngle = 30f, FillLampInner = 30f, SurgicalLampRadius = 0.25f;

        [MenuItem("Surgeo/Rendering/Add Operating Room to Open Scene", priority = 62)]
        public static void AddToOpenSceneMenu()
        {
            SurgeoRenderingSetup.EnsureReady();
            TissueMaterialLibrary.EnsureAll();
            RebuildInOpenScene();
            EditorSceneManager.MarkSceneDirty(EditorSceneManager.GetActiveScene());
        }

        /// <summary>
        /// Builds (or replaces) the room in the open scene around the object named Table, drapes the patient of a
        /// PatientAssembly when there is one, sets up the main camera and bakes the reflections. Does not save the scene.
        /// </summary>
        public static void RebuildInOpenScene()
        {
            GameObject table = GameObject.Find("Table");
            Vector3 top = new Vector3(0f, 0.8f, 0.45f), size = new Vector3(2f, 0.05f, 0.9f);
            if (table != null && TryRendererBounds(table, out Bounds b))
            {
                top = new Vector3(b.center.x, b.max.y, b.center.z);
                size = b.size;
            }
            else Debug.LogWarning("Surgeo: no object named Table; the room is centred on (0, 0.8, 0.45).");
            var patient = new List<Renderer>();
            var assembly = Object.FindFirstObjectByType<Surgeo.Demo.PatientAssembly>();
            if (assembly != null)
            {
                if (assembly.Skin != null && assembly.Skin.TryGetComponent(out Renderer skin)) patient.Add(skin);
                if (assembly.Organ != null && assembly.Organ.TryGetComponent(out Renderer organ)) patient.Add(organ);
            }
            var scene = EditorSceneManager.GetActiveScene();
            string folder = AssetFolderFor(scene.name);
            Build(top, size, Camera.main, true, patient, folder);
            BakeReflections(folder, scene.name);
        }

        /// <summary>Where the room of a scene keeps its generated assets (drape mesh, reflection cubemap).</summary>
        public static string AssetFolderFor(string sceneName) => SurgeoRenderingSetup.Root + "/Rooms/" + SurgeoEditorUtil.SafeName(string.IsNullOrEmpty(sceneName) ? "Untitled" : sceneName);

        /// <summary>
        /// Builds the room around the table (top centre and size in world space) and sets up the camera (may be null).
        /// With patient renderers the drape is a fenestrated sheet laid over them with an opening over the operating
        /// site (saved in assetFolder when given); without, a flat sheet. An older room made by this builder is
        /// replaced. siteOverride aims the lamps and the camera at a given operating site instead. Returns the room root.
        /// </summary>
        public static GameObject Build(Vector3 tableTop, Vector3 tableSize, Camera camera, bool drape, IList<Renderer> patient = null, string assetFolder = null, Vector3? siteOverride = null, bool surgicalField = false)
        {
            var old = GameObject.Find(RootName);
            if (old != null) Object.DestroyImmediate(old);
            var root = new GameObject(RootName);
            // The operating site: the middle of the drape opening on the patient, else just above the table centre.
            Vector3 site = tableTop + new Vector3(0f, 0.06f, 0f);
            if (drape && BuildDrape(root.transform, tableTop, tableSize, patient, assetFolder, out Vector3 opening)) site = opening;
            if (siteOverride.HasValue) site = siteOverride.Value;

            BuildShell(root.transform);
            if (surgicalField)
            {
                // The light of a real operation: one strong lamp almost straight above the field (a little towards the
                // head and the surgeon's side), a weaker one from the other side, both with large heads (very soft
                // shadows) and a defined light field about 20 cm across; the room much dimmer than the field (the scene
                // sets the exposure for the field, SurgeoHdrpSetup.EnsureSurgicalFieldProfile).
                BuildLamp(root.transform, "Surgical Lamp A", site + new Vector3(0.12f, 1.1f, 0.22f), site, MainLampIntensity, MainLampAngle, MainLampInner, SurgicalLampRadius);
                BuildLamp(root.transform, "Surgical Lamp B", site + new Vector3(-0.35f, 1.0f, -0.3f), site, FillLampIntensity, FillLampAngle, FillLampInner, SurgicalLampRadius);
                BuildPanelLights(root.transform, SurgicalPanelIntensity);
                SetupCeilingLight(SurgicalCeilingIntensity);
            }
            else
            {
                BuildLamp(root.transform, "Surgical Lamp A", site + new Vector3(-0.45f, 1.1f, -0.3f), site);
                BuildLamp(root.transform, "Surgical Lamp B", site + new Vector3(0.4f, 1.05f, 0.3f), site);
                BuildPanelLights(root.transform);
                SetupCeilingLight();
            }
            SetupAmbient();
            BuildReflectionProbe(root.transform);
            BuildVolume(root.transform);
            if (camera != null) SetupCamera(camera, site);
            root.isStatic = true;
            return root;
        }

        // ------------------------------------------------------------------ geometry

        static void BuildShell(Transform root)
        {
            Material wall = TissueMaterialLibrary.Room("Wall");
            Material ceiling = TissueMaterialLibrary.Room("Ceiling");
            Material glass = TissueMaterialLibrary.Room("LampGlass");
            Material monitor = TissueMaterialLibrary.Room("Monitor");
            Material housing = TissueMaterialLibrary.Room("LampHousing");
            float h = RoomHalfSize, t = 0.1f;
            // The shell casts no shadows: the directional light stands for the ceiling panels inside the room, so the
            // ceiling and the walls must not block it.
            Box(root, "Wall North", new Vector3(0f, RoomHeight * 0.5f, h + t * 0.5f), new Vector3(2f * h + 2f * t, RoomHeight, t), wall, false);
            Box(root, "Wall South", new Vector3(0f, RoomHeight * 0.5f, -h - t * 0.5f), new Vector3(2f * h + 2f * t, RoomHeight, t), wall, false);
            Box(root, "Wall East", new Vector3(h + t * 0.5f, RoomHeight * 0.5f, 0f), new Vector3(t, RoomHeight, 2f * h), wall, false);
            Box(root, "Wall West", new Vector3(-h - t * 0.5f, RoomHeight * 0.5f, 0f), new Vector3(t, RoomHeight, 2f * h), wall, false);
            Box(root, "Ceiling", new Vector3(0f, RoomHeight + t * 0.5f, 0f), new Vector3(2f * h + 2f * t, t, 2f * h + 2f * t), ceiling, false);
            // Light panels: a laminar flow ceiling field over the table and two rows beside it.
            for (int i = 0; i < 6; i++)
            {
                float x = (i % 3 - 1) * 1.5f, z = i < 3 ? -1.2f : 1.8f;
                Box(root, "Ceiling Panel " + i, new Vector3(x, RoomHeight - 0.01f, z), new Vector3(1.2f, 0.02f, 0.6f), glass, false);
            }
            Box(root, "Laminar Flow Field", new Vector3(0f, RoomHeight - 0.02f, 0.45f), new Vector3(2.4f, 0.03f, 1.6f), housing, false);
            // Wall monitor opposite the surgeon (the surgeon stands on the -z side).
            Box(root, "Monitor Frame", new Vector3(-0.9f, 1.75f, h - 0.04f), new Vector3(1.0f, 0.62f, 0.05f), housing, true);
            Box(root, "Monitor Screen", new Vector3(-0.9f, 1.75f, h - 0.07f), new Vector3(0.92f, 0.54f, 0.01f), monitor, false);
            // Baseboards give the walls a floor line.
            Material steel = TissueMaterialLibrary.Room("Steel");
            Box(root, "Baseboard North", new Vector3(0f, 0.05f, h - 0.01f), new Vector3(2f * h, 0.1f, 0.02f), steel, false);
            Box(root, "Baseboard South", new Vector3(0f, 0.05f, -h + 0.01f), new Vector3(2f * h, 0.1f, 0.02f), steel, false);
            Box(root, "Baseboard East", new Vector3(h - 0.01f, 0.05f, 0f), new Vector3(0.02f, 0.1f, 2f * h), steel, false);
            Box(root, "Baseboard West", new Vector3(-h + 0.01f, 0.05f, 0f), new Vector3(0.02f, 0.1f, 2f * h), steel, false);
        }

        /// <summary>A lamp head (housing, glowing glass) on an arm from the ceiling, with a spot light aimed at the site.</summary>
        static void BuildLamp(Transform root, string name, Vector3 position, Vector3 target, float intensity = LampIntensity, float spotAngle = 34f, float innerPercent = -1f, float shapeRadius = 0f)
        {
            position.y = Mathf.Min(position.y, RoomHeight - 0.5f);
            Material housing = TissueMaterialLibrary.Room("LampHousing");
            Material glass = TissueMaterialLibrary.Room("LampGlass");
            Material steel = TissueMaterialLibrary.Room("Steel");
            var lamp = new GameObject(name);
            lamp.transform.SetParent(root, false);
            lamp.transform.position = position;
            Vector3 aim = (target - position).normalized;
            lamp.transform.rotation = Quaternion.FromToRotation(Vector3.down, aim);

            float armTop = RoomHeight, armBottom = position.y + 0.12f;
            var arm = Primitive(PrimitiveType.Cylinder, root, name + " Arm", new Vector3(position.x, (armTop + armBottom) * 0.5f, position.z), Quaternion.identity,
                new Vector3(0.05f, (armTop - armBottom) * 0.5f, 0.05f), steel, false);
            arm.isStatic = true;
            Primitive(PrimitiveType.Sphere, lamp.transform, "Joint", new Vector3(0f, 0.1f, 0f), Quaternion.identity, new Vector3(0.08f, 0.08f, 0.08f), steel, true);
            Primitive(PrimitiveType.Cylinder, lamp.transform, "Housing", Vector3.zero, Quaternion.identity, new Vector3(0.6f, 0.05f, 0.6f), housing, true);
            Primitive(PrimitiveType.Cylinder, lamp.transform, "Glass", new Vector3(0f, -0.052f, 0f), Quaternion.identity, new Vector3(0.48f, 0.004f, 0.48f), glass, true);
            Primitive(PrimitiveType.Cylinder, lamp.transform, "Handle", new Vector3(0f, -0.1f, 0f), Quaternion.identity, new Vector3(0.035f, 0.05f, 0.035f), steel, true);

            var lightGo = new GameObject("Spot Light");
            lightGo.transform.SetParent(lamp.transform, false);
            lightGo.transform.localPosition = new Vector3(0f, -0.08f, 0f);
            lightGo.transform.rotation = Quaternion.LookRotation(aim, Vector3.forward);
            var light = lightGo.AddComponent<Light>();
            light.type = LightType.Spot;
            light.spotAngle = spotAngle;
            light.innerSpotAngle = innerPercent >= 0f ? spotAngle * innerPercent * 0.01f : 14f;
            light.range = 4f;
            light.intensity = intensity;
            Surgeo.Runtime.SurgeoHdrpLight keep = Surgeo.Runtime.SurgeoHdrpLight.Keep(light, intensity);
            keep.ShapeRadius = shapeRadius;
            keep.InnerSpotPercent = innerPercent;
            light.useColorTemperature = true;
            light.colorTemperature = 4800f;
            light.color = Color.white;
            light.shadows = LightShadows.Soft;
            light.shadowStrength = 0.92f;
            light.shadowNearPlane = 0.2f;
            light.lightmapBakeType = LightmapBakeType.Realtime;
            var data = lightGo.GetComponent<UniversalAdditionalLightData>();
            if (data == null) data = lightGo.AddComponent<UniversalAdditionalLightData>();
            // The tier property is read only; the serialized field is what the inspector sets.
            var so = new SerializedObject(data);
            SerializedProperty tier = so.FindProperty("m_AdditionalLightsShadowResolutionTier");
            if (tier != null) { tier.intValue = UniversalAdditionalLightData.AdditionalLightsShadowResolutionTierHigh; so.ApplyModifiedPropertiesWithoutUndo(); }
        }

        /// <summary>Drape over the table (fenestrated over the patient when given). True with the opening centre when fenestrated.</summary>
        static bool BuildDrape(Transform root, Vector3 tableTop, Vector3 tableSize, IList<Renderer> patient, string assetFolder, out Vector3 opening)
        {
            opening = default;
            Material drape = TissueMaterialLibrary.Room("Drape");
            var go = new GameObject("Drape");
            go.transform.SetParent(root, false);
            float sx = tableSize.x + 0.12f, sz = tableSize.z + 0.12f, hang = 0.4f, t = 0.003f;
            bool fenestrated = false;
            if (patient != null && patient.Count > 0)
            {
                Mesh mesh = FenestratedDrapeMesh(tableTop, sx, sz, patient, out Rect window, out opening);
                if (mesh != null)
                {
                    if (!string.IsNullOrEmpty(assetFolder)) mesh = SurgeoEditorUtil.SaveMeshAsset(mesh, assetFolder, "FenestratedDrape");
                    var top = new GameObject("Fenestrated Sheet");
                    top.transform.SetParent(go.transform, false);
                    top.AddComponent<MeshFilter>().sharedMesh = mesh;
                    var r = top.AddComponent<MeshRenderer>();
                    r.sharedMaterial = drape;
                    r.shadowCastingMode = ShadowCastingMode.TwoSided;
                    top.isStatic = true;
                    fenestrated = true;
                    Debug.Log("Surgeo: fenestrated drape over the patient, opening " + window.width.ToString("0.00") + " x " + window.height.ToString("0.00") + " m at (" + window.center.x.ToString("0.00") + ", " + window.center.y.ToString("0.00") + ").");
                }
            }
            // The flat top sheet sits 1.5 mm above the table so bodies resting on the table collider still look like they rest on it.
            if (!fenestrated)
                Primitive(PrimitiveType.Cube, go.transform, "Top", tableTop + new Vector3(0f, t * 0.5f, 0f), Quaternion.identity, new Vector3(sx, t, sz), drape, false, true);
            Primitive(PrimitiveType.Cube, go.transform, "Side North", tableTop + new Vector3(0f, -hang * 0.5f, sz * 0.5f), Quaternion.identity, new Vector3(sx, hang, t), drape, false, true);
            Primitive(PrimitiveType.Cube, go.transform, "Side South", tableTop + new Vector3(0f, -hang * 0.5f, -sz * 0.5f), Quaternion.identity, new Vector3(sx, hang, t), drape, false, true);
            Primitive(PrimitiveType.Cube, go.transform, "Side East", tableTop + new Vector3(sx * 0.5f, -hang * 0.5f, 0f), Quaternion.identity, new Vector3(t, hang, sz), drape, false, true);
            Primitive(PrimitiveType.Cube, go.transform, "Side West", tableTop + new Vector3(-sx * 0.5f, -hang * 0.5f, 0f), Quaternion.identity, new Vector3(t, hang, sz), drape, false, true);
            go.isStatic = true;
            return fenestrated;
        }

        /// <summary>
        /// A sheet over the table that lies on the patient: the patient meshes are rasterised into a height field
        /// (highest surface per 1 cm cell), lifted by a few millimetres, then spread with a limited slope so the sheet
        /// tents over edges like cloth instead of clinging to them, and smoothed without going below the lifted height.
        /// The cells over the operating site (the middle of the patient's top) are left open. Real surgery drapes
        /// everything but the operating field the same way; here it also hides the cut edges of the skin patch.
        /// </summary>
        public static Mesh FenestratedDrapeMesh(Vector3 tableTop, float sizeX, float sizeZ, IList<Renderer> patient, out Rect window, out Vector3 opening)
        {
            window = default;
            opening = default;
            const float cell = 0.01f, clearance = 0.004f, slope = 1.0f;
            int nx = Mathf.CeilToInt(sizeX / cell) + 1, nz = Mathf.CeilToInt(sizeZ / cell) + 1;
            float x0 = tableTop.x - sizeX * 0.5f, z0 = tableTop.z - sizeZ * 0.5f;
            float dx = sizeX / (nx - 1), dz = sizeZ / (nz - 1);
            float floorY = tableTop.y + 0.0015f;
            var body = new float[nx * nz];
            for (int i = 0; i < body.Length; i++) body[i] = float.NegativeInfinity;

            bool any = false;
            Bounds patientBounds = default;
            foreach (Renderer r in patient)
            {
                if (r == null || !r.TryGetComponent(out MeshFilter mf) || mf.sharedMesh == null || !mf.sharedMesh.isReadable) continue;
                if (!any) { patientBounds = r.bounds; any = true; } else patientBounds.Encapsulate(r.bounds);
                Mesh m = mf.sharedMesh;
                Vector3[] v = m.vertices;
                int[] tris = m.triangles;
                Matrix4x4 l2w = r.transform.localToWorldMatrix;
                for (int i = 0; i < v.Length; i++) v[i] = l2w.MultiplyPoint3x4(v[i]);
                for (int k = 0; k < tris.Length; k += 3) RasteriseMax(v[tris[k]], v[tris[k + 1]], v[tris[k + 2]], body, nx, nz, x0, z0, dx, dz);
                // Thin slivers can miss every grid point: every vertex also raises the four points around it.
                for (int i = 0; i < v.Length; i++) SplatVertex(v[i], body, nx, nz, x0, z0, dx, dz);
            }
            if (!any) return null;

            // Lift above the body; bare table cells stay just above the table.
            var h = new float[body.Length];
            for (int i = 0; i < h.Length; i++) h[i] = float.IsNegativeInfinity(body[i]) ? floorY : Mathf.Max(floorY, body[i] + clearance);
            var lifted = (float[])h.Clone();
            // Cloth tent: no cell lower than a neighbour minus slope times the distance (a few sweeps both ways).
            float diag = Mathf.Sqrt(dx * dx + dz * dz);
            for (int sweep = 0; sweep < 12; sweep++)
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
            // Smooth the folds a little, never below the lifted height.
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
                System.Array.Copy(tmp, h, h.Length);
            }
            // Keep the outer rim of the sheet on the table so it meets the side skirts.
            for (int j = 0; j < nz; j++)
                for (int i = 0; i < nx; i++)
                    if (i == 0 || j == 0 || i == nx - 1 || j == nz - 1) h[j * nx + i] = Mathf.Min(h[j * nx + i], floorY);

            // Opening over the operating site, centred on the top of the patient (cells within 3 cm of the highest
            // point): along the body (x) up to 20 cm, across (z) up to 14 cm.
            float top = float.NegativeInfinity;
            for (int i = 0; i < body.Length; i++) top = Mathf.Max(top, body[i]);
            double sumX = 0, sumZ = 0; int count = 0;
            for (int j = 0; j < nz; j++)
                for (int i = 0; i < nx; i++)
                    if (body[j * nx + i] >= top - 0.03f) { sumX += x0 + i * dx; sumZ += z0 + j * dz; count++; }
            float cx0 = count > 0 ? (float)(sumX / count) : patientBounds.center.x;
            float cz0 = count > 0 ? (float)(sumZ / count) : patientBounds.center.z;
            float wx = Mathf.Min(0.2f, patientBounds.size.x * 0.55f), wz = Mathf.Min(0.14f, patientBounds.size.z * 0.45f);
            window = new Rect(cx0 - wx * 0.5f, cz0 - wz * 0.5f, wx, wz);
            int ci = Mathf.Clamp(Mathf.RoundToInt((cx0 - x0) / dx), 0, nx - 1), cj = Mathf.Clamp(Mathf.RoundToInt((cz0 - z0) / dz), 0, nz - 1);
            float siteY = float.IsNegativeInfinity(body[cj * nx + ci]) ? top : body[cj * nx + ci];
            opening = new Vector3(cx0, siteY, cz0);

            var vertices = new Vector3[nx * nz];
            var uvs = new Vector2[nx * nz];
            for (int j = 0; j < nz; j++)
                for (int i = 0; i < nx; i++)
                {
                    int idx = j * nx + i;
                    vertices[idx] = new Vector3(x0 + i * dx, h[idx], z0 + j * dz);
                    uvs[idx] = new Vector2(i / (float)(nx - 1), j / (float)(nz - 1));
                }
            var triangles = new List<int>((nx - 1) * (nz - 1) * 6);
            for (int j = 0; j < nz - 1; j++)
                for (int i = 0; i < nx - 1; i++)
                {
                    float cx = x0 + (i + 0.5f) * dx, cz = z0 + (j + 0.5f) * dz;
                    if (window.Contains(new Vector2(cx, cz))) continue;
                    int a = j * nx + i, b = a + 1, cc = a + nx, d = cc + 1;
                    triangles.Add(a); triangles.Add(cc); triangles.Add(b);
                    triangles.Add(b); triangles.Add(cc); triangles.Add(d);
                }
            var mesh = new Mesh { name = "FenestratedDrape" };
            if (vertices.Length > 65000) mesh.indexFormat = IndexFormat.UInt32;
            mesh.vertices = vertices;
            mesh.uv = uvs;
            mesh.SetTriangles(triangles, 0);
            mesh.RecalculateNormals();
            mesh.RecalculateTangents();
            mesh.RecalculateBounds();
            return mesh;
        }

        internal static void SplatVertex(Vector3 p, float[] grid, int nx, int nz, float x0, float z0, float dx, float dz)
        {
            int i0 = Mathf.FloorToInt((p.x - x0) / dx), j0 = Mathf.FloorToInt((p.z - z0) / dz);
            for (int j = j0; j <= j0 + 1; j++)
                for (int i = i0; i <= i0 + 1; i++)
                {
                    if (i < 0 || j < 0 || i >= nx || j >= nz) continue;
                    int idx = j * nx + i;
                    if (p.y > grid[idx]) grid[idx] = p.y;
                }
        }

        /// <summary>Highest y of a world space triangle at every grid point its xz projection covers.</summary>
        internal static void RasteriseMax(Vector3 a, Vector3 b, Vector3 c, float[] grid, int nx, int nz, float x0, float z0, float dx, float dz)
        {
            float minX = Mathf.Min(a.x, Mathf.Min(b.x, c.x)), maxX = Mathf.Max(a.x, Mathf.Max(b.x, c.x));
            float minZ = Mathf.Min(a.z, Mathf.Min(b.z, c.z)), maxZ = Mathf.Max(a.z, Mathf.Max(b.z, c.z));
            int i0 = Mathf.Max(0, Mathf.CeilToInt((minX - x0) / dx)), i1 = Mathf.Min(nx - 1, Mathf.FloorToInt((maxX - x0) / dx));
            int j0 = Mathf.Max(0, Mathf.CeilToInt((minZ - z0) / dz)), j1 = Mathf.Min(nz - 1, Mathf.FloorToInt((maxZ - z0) / dz));
            if (i0 > i1 || j0 > j1)
            {
                // Smaller than a cell: mark its nearest grid point with the highest vertex.
                int i = Mathf.RoundToInt(((a.x + b.x + c.x) / 3f - x0) / dx), j = Mathf.RoundToInt(((a.z + b.z + c.z) / 3f - z0) / dz);
                if (i >= 0 && j >= 0 && i < nx && j < nz) grid[j * nx + i] = Mathf.Max(grid[j * nx + i], Mathf.Max(a.y, Mathf.Max(b.y, c.y)));
                return;
            }
            float den = (b.z - c.z) * (a.x - c.x) + (c.x - b.x) * (a.z - c.z);
            if (Mathf.Abs(den) < 1e-12f) return; // edge on from above
            for (int j = j0; j <= j1; j++)
            {
                float z = z0 + j * dz;
                for (int i = i0; i <= i1; i++)
                {
                    float x = x0 + i * dx;
                    float w1 = ((b.z - c.z) * (x - c.x) + (c.x - b.x) * (z - c.z)) / den;
                    float w2 = ((c.z - a.z) * (x - c.x) + (a.x - c.x) * (z - c.z)) / den;
                    float w3 = 1f - w1 - w2;
                    if (w1 < -1e-4f || w2 < -1e-4f || w3 < -1e-4f) continue;
                    float y = w1 * a.y + w2 * b.y + w3 * c.y;
                    int idx = j * nx + i;
                    if (y > grid[idx]) grid[idx] = y;
                }
            }
        }

        // ------------------------------------------------------------------ lighting

        /// <summary>
        /// Point lights under the outer ceiling panels (no shadows): they light the walls and the floor the way the
        /// panel field does in a real operating room, which the steep directional light alone does not.
        /// </summary>
        static void BuildPanelLights(Transform root, float intensity = PanelLightIntensity)
        {
            for (int k = 0; k < 4; k++)
            {
                float x = (k & 1) == 0 ? -1.5f : 1.5f, z = k < 2 ? -1.2f : 1.8f;
                var go = new GameObject("Panel Light " + k);
                go.transform.SetParent(root, false);
                go.transform.position = new Vector3(x, RoomHeight - 0.25f, z);
                var light = go.AddComponent<Light>();
                light.type = LightType.Point;
                light.range = 5f;
                light.intensity = intensity;
                Surgeo.Runtime.SurgeoHdrpLight.Keep(light, intensity);
                light.useColorTemperature = true;
                light.colorTemperature = 4500f;
                light.color = Color.white;
                light.shadows = LightShadows.None;
                light.lightmapBakeType = LightmapBakeType.Realtime;
            }
        }

        static void SetupCeilingLight(float intensity = CeilingLightIntensity)
        {
            Light sun = RenderSettings.sun;
            if (sun == null)
            {
                foreach (Light l in Object.FindObjectsByType<Light>(FindObjectsSortMode.None))
                    if (l.type == LightType.Directional) { sun = l; break; }
            }
            if (sun == null)
            {
                sun = new GameObject("Directional Light").AddComponent<Light>();
                sun.type = LightType.Directional;
            }
            sun.gameObject.name = "Ceiling Light";
            // Large ceiling panels: light from high above, soft and slightly weaker shadows than the lamps.
            sun.transform.rotation = Quaternion.Euler(72f, 25f, 0f);
            sun.intensity = intensity;
            Surgeo.Runtime.SurgeoHdrpLight.Keep(sun, intensity);
            sun.useColorTemperature = true;
            sun.colorTemperature = 4500f;
            sun.color = Color.white;
            sun.shadows = LightShadows.Soft;
            sun.shadowStrength = 0.65f;
            RenderSettings.sun = sun;
        }

        static void SetupAmbient()
        {
            RenderSettings.ambientMode = AmbientMode.Trilight;
            RenderSettings.ambientSkyColor = new Color(0.62f, 0.64f, 0.65f);
            RenderSettings.ambientEquatorColor = new Color(0.55f, 0.57f, 0.57f);
            RenderSettings.ambientGroundColor = new Color(0.34f, 0.35f, 0.35f);
            RenderSettings.fog = false;
            RenderSettings.skybox = null;
        }

        static void BuildReflectionProbe(Transform root)
        {
            var go = new GameObject("Room Reflection Probe");
            go.transform.SetParent(root, false);
            go.transform.position = new Vector3(0f, 1.5f, 0.45f);
            var probe = go.AddComponent<ReflectionProbe>();
            probe.mode = ReflectionProbeMode.Custom;
            probe.size = new Vector3(2f * RoomHalfSize, RoomHeight, 2f * RoomHalfSize);
            probe.center = new Vector3(0f, RoomHeight * 0.5f - 1.5f, -0.45f);
            probe.boxProjection = true;
            probe.resolution = 256;
            probe.hdr = true;
            probe.intensity = 1f;
            probe.blendDistance = 0.5f;
            probe.importance = 1;
            probe.nearClipPlane = 0.05f;
            probe.farClipPlane = 12f;
            probe.clearFlags = ReflectionProbeClearFlags.SolidColor;
            probe.backgroundColor = new Color(0.1f, 0.1f, 0.1f);
        }

        /// <summary>
        /// Bakes every custom reflection probe of the open scene to "folder/sceneName_probeName.exr", assigns the cubemap
        /// and makes the room probe the default reflection. Probes that fail to bake switch to realtime (rendered once
        /// on load). Call after the scene content exists so the reflections show it.
        /// </summary>
        public static void BakeReflections(string folder, string sceneName)
        {
            SurgeoEditorUtil.EnsureFolder(folder);
            foreach (ReflectionProbe probe in Object.FindObjectsByType<ReflectionProbe>(FindObjectsSortMode.None))
            {
                if (probe.mode != ReflectionProbeMode.Custom) continue;
                string path = folder + "/" + SurgeoEditorUtil.SafeName(sceneName + "_" + probe.name) + ".exr";
                bool ok = false;
                try { ok = Lightmapping.BakeReflectionProbe(probe, path); }
                catch (System.Exception e) { Debug.LogWarning("Surgeo: reflection bake failed: " + e.Message); }
                Texture cube = ok ? AssetDatabase.LoadAssetAtPath<Texture>(path) : null;
                if (cube != null)
                {
                    probe.customBakedTexture = cube;
                    RenderSettings.defaultReflectionMode = DefaultReflectionMode.Custom;
                    RenderSettings.customReflectionTexture = cube;
                    EditorUtility.SetDirty(probe);
                }
                else
                {
                    Debug.LogWarning("Surgeo: could not bake " + probe.name + "; it renders once at load instead.");
                    probe.mode = ReflectionProbeMode.Realtime;
                    probe.refreshMode = ReflectionProbeRefreshMode.OnAwake;
                    probe.timeSlicingMode = ReflectionProbeTimeSlicingMode.NoTimeSlicing;
                }
            }
        }

        static void BuildVolume(Transform root)
        {
            // EnsureVolumeProfile also re-applies the current tone mapping, bloom and exposure values.
            VolumeProfile profile = SurgeoRenderingSetup.EnsureVolumeProfile();
            var go = new GameObject("Post Processing");
            go.transform.SetParent(root, false);
            var volume = go.AddComponent<Volume>();
            volume.isGlobal = true;
            volume.priority = 0f;
            volume.weight = 1f;
            volume.sharedProfile = profile;
        }

        // ------------------------------------------------------------------ camera

        /// <summary>Desktop camera: post processing, HDR, no anti aliasing (DLSS 5 friendly), orbit controller around the site.</summary>
        public static void SetupCamera(Camera camera, Vector3 site)
        {
            camera.clearFlags = CameraClearFlags.SolidColor;
            camera.backgroundColor = new Color(0.1f, 0.1f, 0.1f);
            camera.fieldOfView = 50f;
            camera.allowHDR = true;
            camera.allowMSAA = false;
            camera.nearClipPlane = 0.02f;
            camera.farClipPlane = 30f;
            var data = camera.GetUniversalAdditionalCameraData();
            data.renderPostProcessing = true;
            data.antialiasing = AntialiasingMode.None;
            data.renderShadows = true;
            data.stopNaN = true;
            if (camera.GetComponent<SurgeoCameraQuality>() == null) camera.gameObject.AddComponent<SurgeoCameraQuality>();
            var view = camera.GetComponent<DesktopViewController>();
            if (view == null) view = camera.gameObject.AddComponent<DesktopViewController>();
            view.Views = DefaultViews(site);
            // Put the camera at the first view in the editor too, so the Game view shows what the desktop build shows.
            DesktopViewController.View v = view.Views[0];
            Quaternion rot = Quaternion.Euler(v.Pitch, v.Yaw, 0f);
            camera.transform.SetPositionAndRotation(v.Pivot - rot * Vector3.forward * v.Distance, rot);
            EditorUtility.SetDirty(camera);
        }

        /// <summary>Surgeon (standing on the -z side), close up, assistant (opposite side) and room views around the site.</summary>
        public static DesktopViewController.View[] DefaultViews(Vector3 site)
        {
            return new[]
            {
                new DesktopViewController.View { Name = "Surgeon", Pivot = site, Yaw = 0f, Pitch = 48f, Distance = 0.75f },
                new DesktopViewController.View { Name = "Close up", Pivot = site, Yaw = 15f, Pitch = 58f, Distance = 0.38f },
                new DesktopViewController.View { Name = "Assistant", Pivot = site, Yaw = 180f, Pitch = 42f, Distance = 0.85f },
                new DesktopViewController.View { Name = "Room", Pivot = site + new Vector3(0f, 0.05f, 0f), Yaw = -35f, Pitch = 22f, Distance = 2.4f }
            };
        }

        // ------------------------------------------------------------------ helpers

        static GameObject Box(Transform parent, string name, Vector3 position, Vector3 size, Material material, bool castShadows)
            => Primitive(PrimitiveType.Cube, parent, name, position, Quaternion.identity, size, material, false, castShadows);

        /// <summary>A primitive without collider. local = true places it in the parent's space, else in world space.</summary>
        internal static GameObject Primitive(PrimitiveType type, Transform parent, string name, Vector3 position, Quaternion rotation, Vector3 scale, Material material, bool local, bool castShadows = false)
        {
            GameObject go = GameObject.CreatePrimitive(type);
            go.name = name;
            Object.DestroyImmediate(go.GetComponent<Collider>());
            go.transform.SetParent(parent, false);
            if (local) { go.transform.localPosition = position; go.transform.localRotation = rotation; }
            else go.transform.SetPositionAndRotation(position, rotation);
            go.transform.localScale = scale;
            var r = go.GetComponent<MeshRenderer>();
            r.sharedMaterial = material;
            r.shadowCastingMode = castShadows ? ShadowCastingMode.On : ShadowCastingMode.Off;
            r.receiveShadows = true;
            r.reflectionProbeUsage = ReflectionProbeUsage.BlendProbes;
            go.isStatic = true;
            return go;
        }

        static bool TryRendererBounds(GameObject go, out Bounds bounds)
        {
            bounds = default;
            bool any = false;
            foreach (Renderer r in go.GetComponentsInChildren<Renderer>())
            {
                if (!any) { bounds = r.bounds; any = true; }
                else bounds.Encapsulate(r.bounds);
            }
            return any;
        }
    }
}
