using System.Collections.Generic;
using UnityEditor;
using UnityEditor.SceneManagement;
using UnityEngine;
using UnityEngine.SceneManagement;
using Surgeo.Core.Deformable;
using Surgeo.Core.Geometry;
using Surgeo.Demo;
using Surgeo.Runtime;
// UnityEngine also declares a SimulationMode (Physics.simulationMode); the alias keeps the Surgeo enum unambiguous.
using SimulationMode = Surgeo.Core.Deformable.SimulationMode;

namespace Surgeo.Editor
{
    /// <summary>
    /// Building blocks shared by the validation and the surgery demo scene builders: an empty scene with light and
    /// ground, a table, the XR origin with its camera, the hand tracking hub with the OpenXR and simulated providers,
    /// two physics hands, the instruments (scalpel, forceps, probe) with their rack, notes, and soft bodies generated
    /// from meshes with their assets saved beside the scene. Package types the Editor assembly does not reference
    /// (XROrigin, TrackedPoseDriver) are added by type name and skipped with a warning when the package is missing.
    /// </summary>
    public static class SceneRigBuilder
    {
        public const string XROriginType = "Unity.XR.CoreUtils.XROrigin";
        public const string TrackedPoseDriverType = "UnityEngine.InputSystem.XR.TrackedPoseDriver";

        // ------------------------------------------------------------------ scene, ground, table

        /// <summary>A new empty scene with a directional light.</summary>
        public static Scene NewScene()
        {
            Scene scene = EditorSceneManager.NewScene(NewSceneSetup.EmptyScene, NewSceneMode.Single);
            var lightGo = new GameObject("Directional Light");
            var light = lightGo.AddComponent<Light>();
            light.type = LightType.Directional;
            light.intensity = 1.2f;
            Surgeo.Runtime.SurgeoHdrpLight.Keep(light, 1.2f);
            light.shadows = LightShadows.Soft;
            lightGo.transform.rotation = Quaternion.Euler(50f, -30f, 0f);
            return scene;
        }

        /// <summary>Saves the open scene at the asset path (folders created as needed).</summary>
        public static bool SaveScene(Scene scene, string scenePath)
        {
            int slash = scenePath.LastIndexOf('/');
            if (slash > 0) SurgeoEditorUtil.EnsureFolder(scenePath.Substring(0, slash));
            bool ok = EditorSceneManager.SaveScene(scene, scenePath);
            if (ok) Debug.Log("Surgeo: scene saved to " + scenePath);
            else Debug.LogWarning("Surgeo: could not save the scene to " + scenePath);
            return ok;
        }

        /// <summary>A 6 x 6 m ground box whose top face is at height y.</summary>
        public static GameObject CreateGround(float y, Material material, float size = 6f)
        {
            var ground = GameObject.CreatePrimitive(PrimitiveType.Cube);
            ground.name = "Ground";
            ground.transform.position = new Vector3(0f, y - 0.05f, 0f);
            ground.transform.localScale = new Vector3(size, 0.1f, size);
            ground.isStatic = true;
            if (material != null) ground.GetComponent<MeshRenderer>().sharedMaterial = material;
            return ground;
        }

        /// <summary>A table: one box (top at center.y + size.y / 2) with four legs down to the ground, all static colliders.</summary>
        public static GameObject CreateTable(Vector3 topCenter, Vector3 size, float groundY, Material material)
        {
            var root = new GameObject("Table");
            root.transform.position = topCenter;
            var top = GameObject.CreatePrimitive(PrimitiveType.Cube);
            top.name = "Top";
            top.transform.SetParent(root.transform, false);
            top.transform.localPosition = new Vector3(0f, -size.y * 0.5f, 0f);
            top.transform.localScale = size;
            if (material != null) top.GetComponent<MeshRenderer>().sharedMaterial = material;
            float legHeight = topCenter.y - size.y - groundY;
            if (legHeight > 0.05f)
            {
                for (int i = 0; i < 4; i++)
                {
                    var leg = GameObject.CreatePrimitive(PrimitiveType.Cube);
                    leg.name = "Leg" + i;
                    leg.transform.SetParent(root.transform, false);
                    float sx = (i & 1) == 0 ? -1f : 1f, sz = (i & 2) == 0 ? -1f : 1f;
                    leg.transform.localPosition = new Vector3(sx * (size.x * 0.5f - 0.04f), -size.y - legHeight * 0.5f, sz * (size.z * 0.5f - 0.04f));
                    leg.transform.localScale = new Vector3(0.06f, legHeight, 0.06f);
                    if (material != null) leg.GetComponent<MeshRenderer>().sharedMaterial = material;
                }
            }
            root.isStatic = true;
            return root;
        }

        // ------------------------------------------------------------------ XR rig and hands

        /// <summary>
        /// XR Origin (floor tracking) with a Camera Offset and the Main Camera (TrackedPoseDriver when the Input System
        /// package is present). Without the XR CoreUtils package a plain camera rig with the same layout is created.
        /// </summary>
        public static GameObject CreateXRRig(Vector3 position, float eyeHeight = 1.6f)
        {
            var origin = new GameObject("XR Origin");
            origin.transform.position = position;
            var offset = new GameObject("Camera Offset");
            offset.transform.SetParent(origin.transform, false);
            var cameraGo = new GameObject("Main Camera");
            cameraGo.tag = "MainCamera";
            cameraGo.transform.SetParent(offset.transform, false);
            cameraGo.transform.localPosition = new Vector3(0f, eyeHeight, 0f);
            var camera = cameraGo.AddComponent<Camera>();
            camera.nearClipPlane = 0.02f;
            camera.farClipPlane = 50f;
            camera.clearFlags = CameraClearFlags.Skybox;
            cameraGo.AddComponent<AudioListener>();

            Component xrOrigin = SurgeoEditorUtil.TryAddComponentByName(origin, XROriginType);
            if (xrOrigin != null)
            {
                SurgeoEditorUtil.SetObjectProperty(xrOrigin, "m_Camera", camera);
                SurgeoEditorUtil.SetObjectProperty(xrOrigin, "m_CameraFloorOffsetObject", offset);
                var so = new SerializedObject(xrOrigin);
                var mode = so.FindProperty("m_RequestedTrackingOriginMode");
                if (mode != null) { mode.enumValueIndex = 2; so.ApplyModifiedPropertiesWithoutUndo(); } // Floor
                // With a floor tracking origin the head pose comes from the device; the editor preview height is kept for the simulated provider.
            }
            else Debug.LogWarning("Surgeo: XR CoreUtils (Unity.XR.CoreUtils.XROrigin) not found; the scene uses a plain camera rig.");
            Component driver = SurgeoEditorUtil.TryAddComponentByName(cameraGo, TrackedPoseDriverType);
            if (driver == null) Debug.LogWarning("Surgeo: Input System TrackedPoseDriver not found; the camera will not follow the headset.");
            return origin;
        }

        /// <summary>Hand tracking hub with the OpenXR provider first and the simulated (mouse and keyboard) provider as fallback.</summary>
        public static HandTrackingHub CreateHandTracking(Transform xrOrigin)
        {
            var go = new GameObject("Hand Tracking");
            var hub = go.AddComponent<HandTrackingHub>();
            var openXr = go.AddComponent<OpenXRHandTrackingProvider>();
            openXr.XROrigin = xrOrigin;
            var simulated = go.AddComponent<SimulatedHandTrackingProvider>();
            hub.ProvidersInPriorityOrder = new MonoBehaviour[] { openXr, simulated };
            return hub;
        }

        /// <summary>The shared PhysicsHandSettings asset (created in the folder when missing).</summary>
        public static PhysicsHandSettings HandSettings(string assetFolder)
        {
            SurgeoEditorUtil.EnsureFolder(assetFolder);
            string path = assetFolder + "/PhysicsHandSettings.asset";
            var settings = AssetDatabase.LoadAssetAtPath<PhysicsHandSettings>(path);
            if (settings != null) return settings;
            settings = ScriptableObject.CreateInstance<PhysicsHandSettings>();
            settings.name = "PhysicsHandSettings";
            AssetDatabase.CreateAsset(settings, path);
            return settings;
        }

        /// <summary>A physics hand root (built from tracking at runtime) with its grab constraint and a primitive visual.</summary>
        public static PhysicsHand CreatePhysicsHand(Handedness handedness, PhysicsHandSettings settings, Transform xrOrigin, Material visualMaterial, Vector3 restPosition)
        {
            var go = new GameObject("PhysicsHand " + handedness);
            go.transform.position = restPosition;
            var hand = go.AddComponent<PhysicsHand>();
            hand.Handedness = handedness;
            hand.Settings = settings;
            hand.XROrigin = xrOrigin;
            hand.AutoBuild = true;
            go.AddComponent<PhysicsGrabConstraint>();
            var visual = go.AddComponent<HandVisual>();
            visual.Material = visualMaterial;
            return hand;
        }

        // ------------------------------------------------------------------ tools

        /// <summary>A scalpel: a handle capsule with a thin blade box at the front, blade base and tip on the cutting edge.</summary>
        public static ScalpelTool CreateScalpel(Vector3 position, Quaternion rotation, Material handleMaterial, Material bladeMaterial, int layer)
        {
            var root = new GameObject("Scalpel");
            root.transform.SetPositionAndRotation(position, rotation);
            var rb = root.AddComponent<Rigidbody>();
            rb.mass = 0.03f;
            rb.interpolation = RigidbodyInterpolation.Interpolate;
            rb.collisionDetectionMode = CollisionDetectionMode.ContinuousDynamic;
            rb.linearDamping = 0.2f;
            rb.angularDamping = 0.5f;

            var handle = root.AddComponent<CapsuleCollider>();
            handle.direction = 2;
            handle.radius = 0.006f;
            handle.height = 0.12f;
            handle.center = new Vector3(0f, 0f, -0.02f);

            var bladeGo = new GameObject("Blade");
            bladeGo.transform.SetParent(root.transform, false);
            bladeGo.transform.localPosition = new Vector3(0f, 0f, 0.06f);
            var blade = bladeGo.AddComponent<BoxCollider>();
            blade.size = new Vector3(0.0015f, 0.012f, 0.04f);
            blade.center = new Vector3(0f, -0.002f, 0f);

            var baseT = new GameObject("BladeBase").transform;
            baseT.SetParent(root.transform, false);
            baseT.localPosition = new Vector3(0f, -0.008f, 0.04f);
            var tipT = new GameObject("BladeTip").transform;
            tipT.SetParent(root.transform, false);
            tipT.localPosition = new Vector3(0f, -0.008f, 0.08f);

            Primitive(PrimitiveType.Cylinder, root.transform, new Vector3(0f, 0f, -0.02f), Quaternion.Euler(90f, 0f, 0f), new Vector3(0.012f, 0.06f, 0.012f), handleMaterial, "HandleVisual");
            Primitive(PrimitiveType.Cube, root.transform, new Vector3(0f, -0.002f, 0.06f), Quaternion.identity, new Vector3(0.0015f, 0.012f, 0.04f), bladeMaterial, "BladeVisual");

            var grab = root.AddComponent<GrabbableRigid>();
            grab.BreakForce = 150f;
            grab.NonGrabColliders = new Collider[] { blade };
            var tool = root.AddComponent<ScalpelTool>();
            tool.Kind = SurgicalToolKind.Scalpel;
            tool.Body = rb;
            tool.BladeBase = baseT;
            tool.BladeTip = tipT;
            tool.BladeNormalLocal = Vector3.right;
            SurgeoEditorUtil.SetLayerRecursively(root, layer);
            return tool;
        }

        /// <summary>Forceps: a handle body and two jaw bodies (hinges are created by ForcepsTool at Awake).</summary>
        public static ForcepsTool CreateForceps(Vector3 position, Quaternion rotation, Material material, int layer)
        {
            var root = new GameObject("Forceps");
            root.transform.SetPositionAndRotation(position, rotation);
            var rb = root.AddComponent<Rigidbody>();
            rb.mass = 0.05f;
            rb.interpolation = RigidbodyInterpolation.Interpolate;
            rb.collisionDetectionMode = CollisionDetectionMode.ContinuousDynamic;
            rb.linearDamping = 0.2f;
            rb.angularDamping = 0.5f;
            var handle = root.AddComponent<CapsuleCollider>();
            handle.direction = 2;
            handle.radius = 0.008f;
            handle.height = 0.1f;
            handle.center = new Vector3(0f, 0f, -0.03f);
            Primitive(PrimitiveType.Cylinder, root.transform, new Vector3(0f, 0f, -0.03f), Quaternion.Euler(90f, 0f, 0f), new Vector3(0.016f, 0.05f, 0.016f), material, "HandleVisual");

            Rigidbody jawA = CreateJaw(root.transform, "JawA", new Vector3(0.006f, 0f, 0.02f), material, out Transform tipA);
            Rigidbody jawB = CreateJaw(root.transform, "JawB", new Vector3(-0.006f, 0f, 0.02f), material, out Transform tipB);

            var grab = root.AddComponent<GrabbableRigid>();
            grab.BreakForce = 200f;
            var tool = root.AddComponent<ForcepsTool>();
            tool.Kind = SurgicalToolKind.Forceps;
            tool.Body = rb;
            tool.JawA = jawA;
            tool.JawB = jawB;
            tool.JawTipA = tipA;
            tool.JawTipB = tipB;
            tool.HingeAxisLocal = Vector3.up;
            tool.JawADirection = 1f;
            tool.JawBDirection = -1f;
            tool.OpenAngle = 20f;
            SurgeoEditorUtil.SetLayerRecursively(root, layer);
            return tool;
        }

        private static Rigidbody CreateJaw(Transform parent, string name, Vector3 localPosition, Material material, out Transform tip)
        {
            var jaw = new GameObject(name);
            jaw.transform.SetParent(parent, false);
            jaw.transform.localPosition = localPosition;
            var rb = jaw.AddComponent<Rigidbody>();
            rb.mass = 0.01f;
            rb.useGravity = false;
            var box = jaw.AddComponent<BoxCollider>();
            box.size = new Vector3(0.004f, 0.006f, 0.06f);
            box.center = new Vector3(0f, 0f, 0.03f);
            Primitive(PrimitiveType.Cube, jaw.transform, box.center, Quaternion.identity, box.size, material, "JawVisual");
            tip = new GameObject("Tip").transform;
            tip.SetParent(jaw.transform, false);
            tip.localPosition = new Vector3(0f, 0f, 0.06f);
            return rb;
        }

        /// <summary>A blunt probe: a capsule rigidbody with a ProbeTool.</summary>
        public static ProbeTool CreateProbe(Vector3 position, Quaternion rotation, Material material, int layer)
        {
            var root = new GameObject("Probe");
            root.transform.SetPositionAndRotation(position, rotation);
            var rb = root.AddComponent<Rigidbody>();
            rb.mass = 0.02f;
            rb.interpolation = RigidbodyInterpolation.Interpolate;
            rb.collisionDetectionMode = CollisionDetectionMode.ContinuousDynamic;
            var capsule = root.AddComponent<CapsuleCollider>();
            capsule.direction = 2;
            capsule.radius = 0.004f;
            capsule.height = 0.14f;
            Primitive(PrimitiveType.Capsule, root.transform, Vector3.zero, Quaternion.Euler(90f, 0f, 0f), new Vector3(0.008f, 0.07f, 0.008f), material, "ProbeVisual");
            root.AddComponent<GrabbableRigid>();
            var tool = root.AddComponent<ProbeTool>();
            tool.Kind = SurgicalToolKind.Probe;
            tool.Body = rb;
            SurgeoEditorUtil.SetLayerRecursively(root, layer);
            return tool;
        }

        /// <summary>A rack that returns dropped tools to where they were placed.</summary>
        public static ToolRack CreateToolRack(IList<SurgicalTool> tools)
        {
            var go = new GameObject("Tool Rack");
            var rack = go.AddComponent<ToolRack>();
            rack.AutoRegisterSceneTools = false;
            for (int i = 0; i < tools.Count; i++)
            {
                if (tools[i] == null) continue;
                rack.Slots.Add(new ToolRack.Slot { Tool = tools[i], Anchor = null });
            }
            return rack;
        }

        // ------------------------------------------------------------------ misc

        public static SurgeoNote CreateNote(string title, string text)
        {
            var go = new GameObject("Note: " + title);
            var note = go.AddComponent<SurgeoNote>();
            note.Title = title;
            note.Text = text;
            return note;
        }

        public static ResearchSessionLogger CreateLogger(string sessionName)
        {
            var go = new GameObject("Research Logger");
            var logger = go.AddComponent<ResearchSessionLogger>();
            logger.SessionName = sessionName;
            logger.AutoBeginOnStart = false;
            return logger;
        }

        /// <summary>A primitive mesh without its collider, parented and scaled, for visuals of tools and rigid parts.</summary>
        public static GameObject Primitive(PrimitiveType type, Transform parent, Vector3 localPosition, Quaternion localRotation, Vector3 localScale, Material material, string name)
        {
            var go = GameObject.CreatePrimitive(type);
            go.name = name;
            var collider = go.GetComponent<Collider>();
            if (collider != null) Object.DestroyImmediate(collider);
            go.transform.SetParent(parent, false);
            go.transform.localPosition = localPosition;
            go.transform.localRotation = localRotation;
            go.transform.localScale = localScale;
            if (material != null) go.GetComponent<MeshRenderer>().sharedMaterial = material;
            return go;
        }

        // ------------------------------------------------------------------ soft bodies

        /// <summary>A Unity mesh from Core mesh data, saved as an asset in the folder.</summary>
        public static Mesh SaveMesh(MeshData data, string assetFolder, string name)
        {
            Mesh mesh = CoreConvert.ToUnityMesh(data);
            return SurgeoEditorUtil.SaveMeshAsset(mesh, assetFolder, name);
        }

        /// <summary>
        /// A soft body in the scene: MeshFilter + MeshRenderer + SoftBodyObject (+ CuttableObject, + SoftBodyDebugDrawer),
        /// generated at once and with its SoftBodyAsset saved in the folder. Returns null and logs when nothing was generated.
        /// </summary>
        public static SoftBodyObject CreateSoftBody(Mesh mesh, string name, string presetName, SimulationMode mode, QualityPreset quality, ResolutionPreset resolution,
            Vector3 position, Quaternion rotation, Material material, string assetFolder, bool cuttable, bool debugDrawer, out BuildReport report)
        {
            var go = new GameObject(name);
            go.transform.SetPositionAndRotation(position, rotation);
            var filter = go.AddComponent<MeshFilter>();
            filter.sharedMesh = mesh;
            var renderer = go.AddComponent<MeshRenderer>();
            int slots = Mathf.Max(1, mesh.subMeshCount);
            var mats = new Material[slots];
            for (int i = 0; i < slots; i++) mats[i] = material;
            renderer.sharedMaterials = mats;
            var body = go.AddComponent<SoftBodyObject>();
            body.SourceMesh = mesh;
            body.Mode = mode;
            body.Quality = quality;
            body.Resolution = resolution;
            body.Cuttable = cuttable;
            body.MaterialPreset = MaterialPresetLibrary.FindOrCreate(presetName);
            if (cuttable) go.AddComponent<CuttableObject>();
            if (debugDrawer) go.AddComponent<SoftBodyDebugDrawer>();
            report = body.Generate(mesh);
            if (body.Asset == null || !body.Asset.HasData)
            {
                Debug.LogWarning("Surgeo: no simulation data for '" + name + "'.\n" + report.Summary(), go);
                return body;
            }
            filter.sharedMesh = mesh;
            SurgeoEditorUtil.SaveBodyAsset(body, assetFolder, name);
            return body;
        }
    }
}
