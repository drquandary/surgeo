# Unity layer contracts

Three workers build the Unity layers in parallel. Each owns folders; nobody edits another's folder. The names and
members below are promises: implement them exactly so the pieces fit without a merge round.

Unity version 6000.0 (Unity 6), URP, OpenXR + Unity XR Hands 1.5, Burst 1.8, Collections 2.5, Mathematics 1.3.
Packages are in `Packages/manifest.json`. asmdefs exist: `Surgeo.Core` (no engine refs), `Surgeo.Runtime`,
`Surgeo.Editor` (editor only), `Surgeo.SurgeryDemo`, `Surgeo.Tests.Runtime`.

Nothing in the Unity layers may contain anatomy specific physics. A liver is a SoftBodyObject with the Liver preset.

## Conversions (Runtime, `Surgeo.Runtime/Common/`)  owner: worker E

```csharp
namespace Surgeo.Runtime {
  public static class CoreConvert {
    public static Vec3 ToVec3(Vector3 v); public static Vector3 ToVector3(Vec3 v);
    public static Quat ToQuat(Quaternion q); public static Quaternion ToQuaternion(Quat q);
    public static Transform3 ToTransform3(Matrix4x4 m);           // world <-> sim space
    public static Pose3 ToPose3(Transform t);                      // rigid part only
    public static MeshData ToMeshData(Mesh mesh, string name = null);        // all submeshes, triangles only (converts quads/strips via mesh.GetTriangles)
    public static Mesh ToUnityMesh(MeshData data, Mesh reuse = null);        // 32 bit indices when needed, submeshes preserved
    public static void CopyPositions(Vec3[] src, int count, Vector3[] dst);
  }
}
```

## Deformable runtime (`Surgeo.Runtime/DeformablePhysics/`)  owner: worker E

```csharp
namespace Surgeo.Runtime {
  // ScriptableObject holding a built SoftBodyAssetData (serialized as a binary blob + summary fields for the inspector).
  public class SoftBodyAsset : ScriptableObject {
    public SoftBodyAssetData Data { get; }            // deserialized lazily, cached
    public void SetData(SoftBodyAssetData data);      // serializes into the blob
    public bool HasData { get; }
    public string SourceName; public SimulationMode Mode; public int ParticleCount; public int SurfaceTriangleCount;
    public int RenderVertexCount; public string ReportSummary; public float EstimatedQuestCostMs;
  }

  [CreateAssetMenu] public class SoftBodyMaterialPreset : ScriptableObject {
    public MaterialPresetData Data;                   // editable in the inspector
    public static SoftBodyMaterialPreset CreateFrom(MaterialPresetData d);
  }

  public enum SoftBodySolverBackend { Auto, Burst, Managed }

  [RequireComponent(typeof(MeshFilter), typeof(MeshRenderer))]
  public class SoftBodyObject : MonoBehaviour {
    // Source
    public Mesh SourceMesh;                            // null = take it from MeshFilter.sharedMesh at generation time
    public SimulationMode Mode = SimulationMode.Auto;
    public ResolutionPreset Resolution = ResolutionPreset.Medium;
    public QualityPreset Quality = QualityPreset.QuestBalanced;
    public BuildSettings BuildSettings;                // full custom settings (Resolution Custom uses these numbers)
    public SubMeshRole[] SubMeshRoles;                 // one per material slot of the renderer
    // Material
    public SoftBodyMaterialPreset MaterialPreset;      // null = GenericSoft
    public float ComplianceMultiplier = 1f; public float DampingOverride = -1f; public float FrictionOverride = -1f; public float TearThresholdOverride = -1f;
    // Cutting
    public bool Cuttable = true; public float CutResistance = -1f; public float MinimumCutSpeed = 0.05f; public float MinimumCutForce = 0f;
    // Performance
    public int Substeps = 4; public int SolverIterations = 1; public int MaxParticles = 6000; public SoftBodySolverBackend Backend = SoftBodySolverBackend.Auto;
    public bool SelfCollision = false; public LayerMask CollisionLayers = ~0; public float CollisionMargin = 0.001f;
    public bool SimulateWhenInvisible = false; public bool Sleeping;    // read only in practice
    // Generated
    public SoftBodyAsset Asset;                        // the generated asset (editor: saved next to the scene/prefab; runtime: in memory)
    // Runtime access (valid after Awake when Asset has data)
    public SoftBodyState State { get; }                // the live Core state (particles in sim space)
    public MaterialPresetData EffectiveMaterial { get; }
    public Matrix4x4 SimToWorld { get; }               // transform.localToWorldMatrix * SourceToSimulation inverse handled internally
    public Matrix4x4 WorldToSim { get; }
    public bool IsReady { get; }
    public event Action<SoftBodyObject> TopologyChanged;   // fired after a cut or tear rebuilt the mesh
    // Queries used by hands, tools, demo
    public int FindParticlesNear(Vector3 worldPoint, float worldRadius, List<int> result, bool boundaryOnly = false);   // closest first
    public Vector3 GetParticleWorldPosition(int particle);
    public Vector3 GetParticleWorldVelocity(int particle);
    public Bounds WorldBounds { get; }
    // Attachments (used by SoftBodyGrabConstraint and hybrid skinning)
    public int AddAttachment(int particle, Vector3 worldTarget, float compliance, float weight, int owner, float breakForce = 0f);
    public void MoveAttachments(int owner, Func<Vector3, Vector3> mapWorldTarget);
    public void RemoveAttachments(int owner);
    // Generation (editor and runtime share this; runtime generation is allowed to be slow)
    public BuildReport Generate(Mesh mesh = null);      // runs SoftBodyBuildPipeline, fills Asset (creates a runtime asset instance when none), rebuilds render mesh
    public void ClearGenerated();
    public void ResetToRest();
    // Cutting entry (called by ScalpelTool through CuttableObject, or directly)
    public bool ApplyCut(in BladeSweep worldSweep, out CutResult result);   // converts to sim space, cuts sim surface + render mesh, rebinds, rebuilds Mesh, fires TopologyChanged
    // Debug
    public SoftBodyDebugOptions DebugOptions;          // toggles: Particles, Constraints, VolumeCells, CollisionProxy, SpatialHash, CutIntersections, BoundaryEdges, BrokenConstraints, Binding, Contacts, Attachments (named DebugOptions, not Debug: a field called Debug would hide UnityEngine.Debug inside the class)
  }

  public interface ICuttable {
    bool CanBeCutBy(SurgicalToolKind kind, int toolId);
    bool TryCut(in BladeSweep worldSweep, float force, out CutResult result);
    SoftBodyObject Body { get; }
  }
  public enum SurgicalToolKind { None, Scalpel, Forceps, Probe, Other }

  [RequireComponent(typeof(SoftBodyObject))]
  public class CuttableObject : MonoBehaviour, ICuttable {
    public SurgicalToolKind[] AllowedTools = { SurgicalToolKind.Scalpel };
    public float CuttingThreshold = 0f;               // extra force needed on top of the material's cut resistance
    public int MaxTrianglesPerCut = 64;
    public bool HealingEnabled = false;
    public bool CutRenderMesh = true;
    public bool DebugBoundaries = false;
    public event Action<CutEvent> Cut;
    public SoftBodyObject Body { get; }
  }

  public struct CutEvent {                            // what happened, in world space, for logging and the demo
    public SoftBodyObject Body; public int ToolId; public float Time; public int TrianglesCut; public int NewParticles;
    public Vector3[] Polyline; public float Force; public float Speed; public int ComponentsAfter;
  }

  // Creates attachment constraints for a grasp; one instance per (hand or tool jaw) x body.
  public class SoftBodyGrabConstraint {
    public SoftBodyGrabConstraint(SoftBodyObject body, int owner);
    public bool Attach(Vector3 worldCenter, float worldRadius, Transform anchor, float compliance = 1e-6f, float breakForce = 0f, bool boundaryOnly = false); // picks particles near the point, weights by distance, stores local offsets relative to anchor
    public void Update();                             // moves targets with the anchor (call every FixedUpdate)
    public void Release();
    public bool IsAttached { get; } public int ParticleCount { get; } public Vector3 WorldCenter { get; }
    public float EstimatedForce { get; }              // sum of attachment forces (for slip)
  }

  // Bridge: Unity colliders -> Core CollisionShape list in sim space; reaction impulses back onto rigidbodies.
  public class SoftBodyCollisionSystem {
    public SoftBodyCollisionSystem(SoftBodyObject body);
    public int Gather(LayerMask layers, Collider[] scratch, List<CollisionShape> shapes, List<Collider> sources); // OverlapBox on WorldBounds expanded by margin; spheres, capsules, boxes exact; MeshCollider convex -> box approximation, non convex -> triangles near the body (limited count)
    public void ApplyReactions(List<ContactRecord> contacts, List<Collider> sources, float dt);  // AddForceAtPosition on non kinematic rigidbodies, mass scaled, clamped
  }

  // Loads a Mesh (from a MeshFilter, GLB via glTFast when SURGEO_GLTFAST, or OBJ text) and physicalizes it at runtime.
  public static class RuntimeMeshLoader {
    public static SoftBodyObject CreateFromMesh(Mesh mesh, Material renderMaterial, MaterialPresetData material, BuildSettings settings, Transform parent = null);
    public static SoftBodyObject CreateFromObjText(string objText, Material renderMaterial, MaterialPresetData material, BuildSettings settings, Transform parent = null);
  }

  public class SoftBodyDebugDrawer : MonoBehaviour { /* draws with Gizmos and a runtime GL line renderer according to SoftBodyObject.DebugOptions */ }
}
```

Simulation space: the asset's particle positions are in the SOURCE mesh's local space scaled by `SourceToSimulation`
(uniform). SoftBodyObject keeps particles in that space; `SimToWorld = transform.localToWorldMatrix * inverse(SourceToSimulation)`.
Hands and tools work in world space and call the world space API above; the object converts.

Rigid mode assets (no particles): SoftBodyObject adds a MeshCollider + Rigidbody instead of simulating.

## Physical interaction (`Surgeo.Runtime/PhysicalInteraction/`)  owner: worker F

```csharp
namespace Surgeo.Runtime {
  public enum Handedness { Left, Right }
  public enum FingerId { Thumb = 0, Index = 1, Middle = 2, Ring = 3, Pinky = 4 }
  public enum HandJointId { Wrist = 0, Palm = 1, ThumbMetacarpal, ThumbProximal, ThumbDistal, ThumbTip, IndexMetacarpal, IndexProximal, IndexIntermediate, IndexDistal, IndexTip, MiddleMetacarpal, MiddleProximal, MiddleIntermediate, MiddleDistal, MiddleTip, RingMetacarpal, RingProximal, RingIntermediate, RingDistal, RingTip, PinkyMetacarpal, PinkyProximal, PinkyIntermediate, PinkyDistal, PinkyTip, Count }

  public struct HandTrackingData {                   // world space
    public bool IsTracked; public float Confidence; public Handedness Handedness; public float Scale;
    public Pose Wrist; public Pose Palm; public Pose[] Joints;   // indexed by HandJointId, length Count
    public float[] FingerCurl;                        // 0 open .. 1 closed, indexed by FingerId
    public bool PinchIndex; public float PinchStrengthIndex;
  }

  public interface IHandTrackingProvider {
    bool TryGetHand(Handedness hand, ref HandTrackingData data);
    bool IsAvailable { get; }
    string Name { get; }
  }

  public class OpenXRHandTrackingProvider : MonoBehaviour, IHandTrackingProvider { public Transform XROrigin; }   // Unity XR Hands
  public class SimulatedHandTrackingProvider : MonoBehaviour, IHandTrackingProvider { /* editor: mouse + keys */ }
  public class HandTrackingHub : MonoBehaviour { public static IHandTrackingProvider Current; public MonoBehaviour[] ProvidersInPriorityOrder; }

  public class PhysicsHand : MonoBehaviour {
    public Handedness Handedness; public PhysicsHandSettings Settings;
    public Rigidbody WristBody; public Transform PalmCollider;
    public PhysicsFinger[] Fingers;                   // 5, indexed by FingerId
    public HandTrackingData Tracked { get; }          // last tracking sample
    public bool IsTracking { get; }
    public float GripStrength { get; }               // 0..1 from finger curls and contacts
    public HandContactTracker Contacts { get; }
    public Vector3 PalmCenter { get; } public Vector3 PalmNormal { get; }
    public GraspDetector Grasp { get; }
    public static void Build(PhysicsHand hand, Transform xrOrigin);   // creates rigidbodies, joints, colliders from the joint layout
  }
  public class PhysicsFinger : MonoBehaviour { public FingerId Id; public Rigidbody[] Phalanges; public ConfigurableJoint[] Joints; public Collider Tip; public float Curl { get; } public bool InContact { get; } }
  public class HandContactTracker : MonoBehaviour { /* on each finger/palm collider; records Collider, contact point, normal, impulse, persistence time */
    public struct Contact { public Collider Other; public Rigidbody OtherBody; public Vector3 Point; public Vector3 Normal; public float Impulse; public float Duration; public FingerId Finger; public bool IsPalm; }
    public IReadOnlyList<Contact> Current { get; } }

  public enum GraspType { None, Pinch, Tripod, Power, TwoHanded }
  public class GraspDetector {                        // pure logic, per hand
    public GraspType Evaluate(PhysicsHand hand, out Rigidbody rigidTarget, out SoftBodyObject softTarget, out Vector3 center);
  }
  public class PhysicsGrabConstraint : MonoBehaviour {  // per hand: temporary ConfigurableJoint to a rigid object, or a SoftBodyGrabConstraint to a soft body; breaks (slips) when force exceeds the grip
    public bool IsGrabbing { get; } public Rigidbody GrabbedBody { get; } public SoftBodyObject GrabbedSoftBody { get; } public GraspType Type { get; }
    public event Action<PhysicsGrabConstraint> Grabbed, Released;
  }
  public class GrabbableRigid : MonoBehaviour { public bool AllowTwoHanded = true; public float BreakForce = 200f; }   // optional marker; rigid bodies without it are still grabbable when they have a non kinematic Rigidbody

  public abstract class SurgicalTool : MonoBehaviour {
    public SurgicalToolKind Kind; public int ToolId; public Rigidbody Body;
    public bool IsHeld { get; } public PhysicsHand Holder { get; }
    public virtual void OnGrabbed(PhysicsHand hand); public virtual void OnReleased(PhysicsHand hand);
  }
  public class ScalpelTool : SurgicalTool {           // Kind = Scalpel
    public Transform BladeBase; public Transform BladeTip;   // the cutting edge segment
    public Vector3 BladeNormalLocal = Vector3.right;  // blade plane normal in tool space
    public float MinSpeed = 0.05f; public float MinForce = 0.3f; public float MaxAngleFromEdge = 45f;
    public BladeSweep LastSweep { get; } public float ContactForce { get; } public float Penetration { get; }
    public event Action<CutEvent> Cut;
    // FixedUpdate: builds the world BladeSweep from the last two blade poses, checks contacts (OnCollisionStay force estimate) with ICuttable objects, calls ICuttable.TryCut when speed/force/orientation gates pass. No button press.
  }
  public class ForcepsTool : SurgicalTool {           // Kind = Forceps; two jaws with a HingeJoint driven by a squeeze value
    public Rigidbody JawA, JawB; public Transform JawTipA, JawTipB; public float OpenAngle = 25f;
    public float Squeeze { get; }                     // 0 open .. 1 closed, from the holding hand's index/thumb curl
    public bool IsGripping { get; }                   // jaws closed on something
    public Rigidbody GrippedRigid { get; } public SoftBodyObject GrippedSoft { get; }
  }

  public class ResearchSessionLogger : MonoBehaviour {
    public bool LogHands = true, LogContacts = true, LogGrasps = true, LogTools = true, LogCuts = true, LogTopology = true, LogDeformation = true;
    public float SampleRate = 30f; public string SessionName;
    public void BeginSession(string name); public void EndSession();
    public void LogEvent(string category, string message, Vector3 position = default);
    public string ExportCsv(); public string ExportJson();     // written to Application.persistentDataPath/SurgeoLogs/<session>.csv|json
  }
}
```

Physics hand design: Rigidbody + ConfigurableJoint (chosen over ArticulationBody for grab joint compatibility and
stable behaviour on Quest). Wrist body follows the tracked wrist with a velocity/angular velocity PD controller (never
teleports; snaps only when farther than 0.5 m). Phalanges are children with ConfigurableJoints whose target rotations
follow the tracked joint rotations (drive spring/damper from settings). Colliders: capsules on phalanges, sphere on tips,
box on the palm. Layer "PhysicsHand" collides with everything except the other hand's tracked visual.

Grasp rule of thumb: rigid grab when thumb and at least one finger touch the same rigidbody from opposing directions
(dot of contact normals < -0.3) for more than 3 physics steps, or palm + 3 fingers touch it (power). Two handed when
both hands grasp the same body. Slip when the joint force exceeds grip strength * material friction scale.
Soft grab when a finger tip or palm contact is on a SoftBodyObject collider proxy or within particle radius of its
particles (use body.FindParticlesNear) while the finger curl rises above the pinch threshold; attach through
SoftBodyGrabConstraint with the finger tip transform as anchor.

## Editor and demo (`Surgeo.Editor/`, `Surgeo.SurgeryDemo/`)  owner: worker G

* `SoftBodyObjectEditor` (custom inspector): buttons Analyze Mesh, Generate Simulation, Regenerate, Validate, Clear Generated Data; shows report summary and the analysis; saves the SoftBodyAsset as a .asset next to the scene or prefab.
* `SoftBodyBuilderWindow` (menu Surgeo/Soft Body Builder): drag any Mesh or model asset, pick preset, quality, mode, press Generate, creates a prefab with SoftBodyObject + CuttableObject.
* `PhysicsModelValidatorWindow` (menu Surgeo/Physics Model Validator): uses `MeshValidator` and `SoftBodyMeshAnalyzer` and offers the single step fixes from `SoftBodyMeshRepair` (writes a repaired Mesh asset).
* `SoftBodyImporter` (AssetPostprocessor, opt in by a `.surgeo.json` sidecar next to the model, or by a label): auto generates on import.
* `MaterialPresetLibrary` menu: creates the 12 preset assets in `Assets/Surgeo/Presets/`.
* `ValidationSceneBuilder` (menu Surgeo/Create Validation Scene): the 13 shapes as SoftBodyObjects on a table, a ground plane, XR origin with two PhysicsHands, a scalpel and forceps.
* `SurgeryDemoSceneBuilder` (menu Surgeo/Create Surgery Demo Scene): loads `SampleModels/BodyParts3D` OBJ files through `ObjIO` (or the Unity imported meshes when the user copied them under Assets), builds: skin patch (Skin preset, cuttable, surface mode, abdomen region extracted by bounding box), a soft organ inside (Liver preset, volume mode), a rib (Rigid), a foreign object (small rigid capsule), tools, hands, table. The procedure script `SurgeryProcedure` only tracks progress (incision made, wound opened, foreign object removed) through events; no anatomy specific physics.
* README.md at the repo root: what it is, requirements, install steps, Quest build settings (Android, Vulkan, ARM64, IL2CPP, OpenXR with Meta Quest feature group + hand tracking), how to physicalize a model in 5 steps, how to run the tests, the CLI, architecture overview, limitations, BodyParts3D attribution, license (MIT for the code).
