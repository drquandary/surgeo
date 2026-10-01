# Architecture overview

Surgeo has two layers: an engine independent core (pure C#) that does all the geometry and physics, and thin Unity
layers that convert Unity objects to core data and back. This page follows a mesh from import to a cut in VR.

```
model (FBX, OBJ, GLB, Mesh)
   |  CoreConvert.ToMeshData
   v
MeshData ---> SoftBodyBuildPipeline.Build ---> SoftBodyAssetData ---> SoftBodyAsset (ScriptableObject, binary blob)
                 analyze, repair, simplify,                                |
                 surface particles + constraints,                          v  SoftBodyObject.Awake
                 voxel lattice + tets (volume),                    SoftBodyState (live particles, constraints, surface)
                 render binding, collision proxy                           |
                                                                           v  SoftBodyManager.FixedUpdate
                                              Unity colliders --> SoftBodyCollisionSystem --> CollisionShape[]
                                              hands, tools     --> attachments (grab), BladeSweep (cut)
                                                                           |
                                    XPBDSolverCore (managed) or the Burst job chain: predict, constraints,
                                    collide, velocities per substep; then deformation damping and tearing;
                                    contacts and torn constraints back to the state
                                                                           |
                                              SurfaceCutter + VolumeCutter + RenderMeshCutter on a cut
                                                                           v
                                              RenderMeshBinder.Apply --> SoftBodyRenderer --> UnityEngine.Mesh
```

## Core (`Assets/Surgeo/Core`, asmdef `Surgeo.Core`, no engine references)

* **Math**: `Vec3`, `Vec2`, `Vec3i`, `Bounds3`, `Mat3`, `Quat`, `Pose3`, `Transform3`, `MathUtil` (closest points,
  ray and segment tests, barycentrics). `Vec3` shares the layout of `Vector3`.
* **Geometry**: `MeshData` (positions, normals, uvs, triangles, submesh ranges), `ProceduralMeshes` (the 13 shape
  validation set), `MeshRegionExtractor` (cut a region out of a large mesh by bounds), `ObjIO`.
* **Topology and spatial**: `TopologyMesh` (editable triangle connectivity with stable slot ids, edge map tolerant
  of non manifold input, boundary loops, components), `LocalTopologyEditor` (edge and interior splits, vertex
  duplication), `SpatialHash`, `TriangleBVH`.
* **Model processing**: `SoftBodyMeshAnalyzer` (closed or open, thickness, components, winding, estimates and a
  recommended mode), `MeshValidator` (findings with stable codes and the name of the repair step that fixes them),
  `SoftBodyMeshRepair` (weld, degenerate triangles, dangling fins, winding, tiny components, small holes, unused
  vertices, normals, scale), `MeshSimplifier` (quadric edge collapse with boundary and submesh preservation).
* **Generation**: `SimulationMeshGenerator` (surface particles, structural, shear and bending constraints),
  `Voxelizer` and `VolumeGenerator` (interior lattice, tetrahedra, skin tets, surface to interior links),
  `RenderMeshBinder` (render vertex to triangle, tetrahedron or nearest particles), `CollisionProxyGenerator`,
  `MassCalculator`.
* **XPBD**: `SoftBodyState` (over allocated particle arrays, `DynamicArray` constraint lists, the surface
  `TopologyMesh`, versions that tell the Unity layer what changed), `XPBDSolverCore` (substepping, Gauss Seidel
  passes over distance, dihedral bending, tetrahedral volume, global volume, shape matching clusters and
  attachments, attachment breaking, collisions with contact mass scaling, sleeping), `DeformationDamping` (damps
  motion relative to each piece's rigid motion), `TearDetector` (tears links whose strain stays above the threshold
  for `TearPersistence` seconds), `ShapeMatching`, `ConstraintKernels` (Burst compatible static kernels),
  `CollisionSolverCore` and `ShapeQueries` (sphere, capsule, box, plane, triangle with friction), `SelfCollision`.
  Every compliance comes from the material's Young's modulus and Poisson ratio and the constraint's own rest length
  or volume, so a preset behaves the same at any object size (see `SoftBodyState.ApplyMaterialCompliance` and
  `Docs/MaterialPresets.md`).
* **Cutting**: `BladeSweep` (the quad swept by the blade edge in one step), `BladeIntersectionDetector` and
  `CutChainBuilder` (which triangles the quad crosses, chained into paths), `SurfaceCutter` (splits edges and
  triangles along the path, duplicates the path vertices, re points constraints by side, adds bending
  constraints around the cut), `VolumeCutter` (removes the interior constraints and tetrahedra the quad crosses),
  `TearProcessor` (turns over strained constraints into open edges), `RenderMeshCutter` (the same split on the
  high resolution render mesh plus rebinding near the incision).
* **Pipeline**: `SoftBodyBuildPipeline.Build(MeshData, BuildSettings, MaterialPresetData, BuildReport)` runs all of
  it and produces a `SoftBodyAssetData`; `SoftBodyAssetSerializer` writes and reads it as a binary blob.

The core compiles with `Tools/DotnetTests/Core/Surgeo.Core.csproj`, its tests run with plain `dotnet test`, and the
CLI in `Tools/DotnetTests/Cli` builds, drops and cuts any OBJ without Unity.

## Unity runtime (`Assets/Surgeo/Runtime`, asmdef `Surgeo.Runtime`)

* `CoreConvert`: Unity types to core types and back, meshes in both directions with submeshes and 32 bit indices.
* `SoftBodyAsset` (ScriptableObject holding the serialized asset data plus summary fields), `SoftBodyMaterialPreset`.
* `SoftBodyObject`: the component. Holds generation settings, the asset, and at runtime the `SoftBodyState`, the
  `SoftBodyRenderer`, the `SoftBodyCollisionSystem`, the solver backend and the cutters. Converts between world space
  and simulation space (`SimToWorld`, `WorldToSim`), answers particle queries for hands and tools
  (`FindParticlesNear`), owns attachments (`AddAttachment`, `MoveAttachments`, `RemoveAttachments`) and the cut entry
  point (`ApplyCut`). Rigid mode assets become a MeshCollider plus Rigidbody instead.
* `SoftBodyManager`: steps every body in FixedUpdate in two passes (begin: gather colliders and schedule; finish:
  complete jobs, reactions, tears, render upload), so Burst bodies overlap on worker threads.
* Solver backends: `ManagedSolverBackend` (the core stepper as is) and `BurstSolverBackend` (`NativeSoftBodyBuffers`
  mirrors of the state, `PredictJob`, `SolveConstraintsJob`, `CollideJob`, `UpdateVelocitiesJob`; deferred list edits
  for broken attachments and torn constraints so results match the managed path).
* `SoftBodyCollisionSystem`: overlap box around the body, Unity colliders to `CollisionShape` (sphere, capsule, box,
  convex mesh as box, non convex mesh as nearby triangles), penalty reactions on non kinematic rigidbodies.
* `CuttableObject` and `ICuttable`: tool gating, sweep forwarding, `CutEvent` reporting.
* `SoftBodyGrabConstraint`: a grasp as distance weighted attachments that follow an anchor transform.
* `SoftBodyDebugDrawer`, `RuntimeLineDrawer`, `SoftBodyDebugOptions`: particles, constraints, tets, proxy, hash,
  cuts, boundaries, broken constraints, binding, contacts, attachments, bounds.
* `RuntimeMeshLoader`: physicalize a Mesh or OBJ text at runtime.

## Physical interaction (`Assets/Surgeo/Runtime/PhysicalInteraction`)

* Tracking: `IHandTrackingProvider` with `OpenXRHandTrackingProvider` (Unity XR Hands, session to world through the
  XR origin) and `SimulatedHandTrackingProvider` (mouse and keyboard, procedural `SimulatedHandLayout`);
  `HandTrackingHub` picks the first available provider; `HandTrackingData` is the shared world space sample.
* Hands: `PhysicsHand` (wrist rigidbody driven by a velocity controller, never teleports except beyond the snap
  distance), `PhysicsHandBuilder` (five `PhysicsFinger` chains of capsules and configurable joints with slerp drives,
  palm box, contact trackers, layer), `HandContactTracker` (contacts with persistence), `HandVisual`.
* Grasping: `GraspDetector` (pinch, tripod, power on rigid bodies from opposing contacts; soft grabs from finger tips
  near particles while curled), `PhysicsGrabConstraint` (a configurable joint to rigid bodies, a
  `SoftBodyGrabConstraint` to soft bodies, slip on force, two handed), `GrabbableRigid` marker, `GrabEvents`.
* Tools: `SurgicalTool` base (held state through the grab events), `ScalpelTool` (builds the `BladeSweep` every
  step, speed, force and orientation gates, offers it to every `ICuttable` in range), `ForcepsTool` (hinged jaws
  driven by the squeeze, grips rigid or soft), `ProbeTool`.
* `ResearchSessionLogger`: hand poses, contacts, grasps, tool poses and sweeps, cuts, topology changes and a
  deformation summary, streamed to CSV and JSON.

## Editor and demo (`Assets/Surgeo/Editor`, `Assets/Surgeo/SurgeryDemo`)

* Inspector (`SoftBodyObjectEditor`), `SoftBodyBuilderWindow` (mesh to prefab), `PhysicsModelValidatorWindow`
  (findings and one click repairs), `SoftBodyImporter` (sidecar or label opt in), `MaterialPresetLibrary`,
  `SurgeoLayerSetup`, `SceneRigBuilder` with `ValidationSceneBuilder` and `SurgeryDemoSceneBuilder`.
* Demo: `PatientAssembly` (parts and reset, foreign object removal detection), `ToolRack`, `SurgeryProcedure`
  (incision, wound opened, foreign object removed, from events only), `SoftBodyRimAnchor` (pins the open rim of a
  patch), `SkinnedSoftBodyDriver` (animated meshes drive a soft body, see `SkinnedMeshSupport.md`), `SurgeoNote`.

## Spaces and units

Core geometry is in metres. Simulation space is the source mesh's local space scaled by the asset's
`SourceToSimulation` (uniform). `SoftBodyObject.SimToWorld = transform.localToWorldMatrix * inverse(SourceToSimulation)`.
Hands and tools work in world space and call the world space API of `SoftBodyObject`, which converts. BodyParts3D
models are in millimetres; the demo scene builder scales and rotates them into the table frame.

## Threading and allocation rules

Per step code allocates nothing: constraint lists are `DynamicArray`s with direct access to their backing arrays,
scratch lists are reused, native buffers only grow. The Burst backend re uploads constraint lists only when their
versions change, the surface triangles only when the topology version changes, attachments every step. After
`Finish`, the managed `SoftBodyState` is authoritative again, so cutting, grabbing and rendering read it directly.
