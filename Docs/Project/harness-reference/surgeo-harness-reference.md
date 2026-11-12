# Surgeo harness: full reference

Written 2026-11-11 as standalone knowledge for another project. It describes what Surgeo is, how every part works end to end, what was tried and what was learned, and where everything lives (repository folders, files, classes, PC scripts, logs, run flags). Sources: the live repository on the build PC (read only, branch `dissectible-splats`, worktree `C:\Users\jeffr\SurgeoTest\Surgeo-dissect`), the repository's own docs (`README.md`, `Docs/*.md`), the project's shared files and the project's run notes (about 45 notes covering 2026-09-23 to 2026-11-11).

Conventions used here: "chole" is the laparoscopic cholecystectomy, "app" the appendectomy, "GB" the gall bladder. A run "tag" (for example `dw18`, `sd34`, `p89`) names one build plus run on the PC; every log and output file carries it. Distances are in mm unless said, the code itself works in metres.

## Contents

1. What Surgeo is, in one page
2. State of the project on 2026-11-11 (branches, worktrees, what is live, what is paused)
3. Machine, tools and paths
4. Architecture: two layers and the data flow
5. The engine independent core (`Assets/Surgeo/Core`)
6. The soft body runtime (XPBD on Burst, the step, fields, contacts)
7. Tissue models (layered wall, hollow organs, solid organs, volumetric organs, sheets, beds, ties)
8. Cutting
9. Anatomy and scene building (BodyParts3D, the full body patient, laparoscopy cases, CT patients)
10. The laparoscopy runtime (scope, ports, instruments, organ give, clearance)
11. The scripted surgeons and the step recognisers
12. The planner agent (AccessPlanner, PivotPathPlanner)
13. The splat track: Dissectible Anatomy organs (splat renderers, DissectWorld, CT splats)
14. Rendering (HDRP tissue shader, blood, scope look, DLSS)
15. VR and physical interaction
16. Measurement: probes, audit, fuzz, gates
17. Performance tooling and the real time budget
18. Running it: scripts, outputs, timings, gotchas
19. Run flag reference
20. Tests
21. Design rules and lessons learned
22. Dead ends (tried and dropped)
23. Open problems
24. What is in the project's shared files
25. Data and licences
Appendix A. File by file map of the repository

---

## 1. What Surgeo is, in one page

Surgeo is a Unity 6 project (6000.0.80f1) that started as an open source framework for turning any 3D mesh into a physically interactive VR object (deformable, cuttable, grabbable with physics hands on Meta Quest 3) and grew into a full body surgical simulator that plays whole operations on a desktop PC with ray traced HDRP rendering. Its core idea is that nothing in the physics knows what a liver is: a liver is a mesh plus a material preset; a skin patch is a mesh in surface mode; a rib is a rigid mesh.

What it does today:

* Builds a full body patient from all 2,234 BodyParts3D parts (or from a CT scan, case s1086), textured with procedural tissue looks, on an operating table in a lit operating room.
* Plays scripted operations on that patient, start to finish, with every instrument as a lever about its port: an open appendectomy (8 steps), a laparoscopic appendectomy (17 steps), a laparoscopic cholecystectomy (19 steps), and a diagnostic laparoscopy with peritoneal biopsy (separate branch). The laparoscopic ones include the whole opening (skin incision, Veress needle with two clicks, insufflation that domes the wall, camera trocar, scope survey, working ports under vision, table tilt) and closing (ports out under vision, gas out, skin closed).
* Simulates the tissue the operation works on: soft bodies (XPBD on Burst jobs) for the gall bladder, cystic duct, cystic artery, peritoneum over Calot's triangle, appendix, mesoappendix and ileum; a layered abdominal wall (skin, fat, fascia, muscle) that a scalpel cuts layer by layer; cuttable volumetric organs (tetrahedra with the virtual node algorithm). Static organs give way to instrument shafts (`OrganGive`), the wall dents round needles and trocars (`WallDent`), the gas filled cavity has a generated lining (parietal peritoneum).
* Newest track (November 2026): organs simulated "the Dissectible Anatomy way" (McGraw and Myers 2026): every organ in the field is a lattice of particles in one GPU solver with particle to particle collision, drawn as volumetric splats bound to the same particles, cut by sweeps that split lattice blocks (`DissectWorld`).
* Measures itself: probes and an audit count every drawn vertex inside an organ, behind the lining, inside another soft body or inside a tool; drawn jumps; tissue health (inverted elements, stretch); frame cost. Gate scripts turn a run into PASS or FAIL against zero or against a baseline. A fuzz driver randomises instrument motion to find clipping the script never hits.
* Records: every frame as a JPG at fixed game time, captioned per step, encoded to MP4 with ffmpeg; per step screenshots; a research logger for VR sessions.

The standing requirement from the user (2026-10-17): it must run in real time. Budget 33.3 ms a frame (30 fps), 11 ms for VR. A physics fix that only works in slow offline recording is useless; every change is judged by its frame cost as well as by the gates.

## 2. State of the project on 2026-11-11

Nothing has ever been pushed to a remote. All branches live in one git repository on the PC, `C:\Users\jeffr\SurgeoTest\Surgeo`, with worktrees beside it. Commits are made as Jeffrey Vadala.

| Branch | Worktree | What it holds | State |
|---|---|---|---|
| `integrate` | `C:\Users\jeffr\SurgeoTest\Surgeo` (main tree) | The main line through the general collision work, soft contact, jagged mesh and Calot fixes, scope look | Base of the others; its working tree has had uncommitted experiment code |
| `v2-sdf` | (main tree at the time) | Rest space SDF drawing of the GB bound to XPBD tets (`RestFieldDraw`), last commit 749a0d02 | Paused (dark blotch bug), user wants meshless organs instead |
| `dissectible-splats` | `C:\Users\jeffr\SurgeoTest\Surgeo-dissect` | Splat renderers (d17025d4), agent planner cherry pick (f2d7bec7), DissectWorld milestones (3fd6f710, e6dab4f7, 5a3c6206) plus uncommitted work | Active, top priority ("stop everything else", 2026-11-10) |
| `ct-splat` | `D:\SurgeoWork\Surgeo-ctsplat` | CT s1086 straight to filled volumetric splats (`CtSplatOrgan`), whole CT torso case `s1086_body` | Resumed 2026-11-11, told to move onto the DissectWorld solver |
| `ct-patient-import` | `C:\Users\jeffr\SurgeoTest\Surgeo-ct` | CT patient import (TotalSegmentator meshes to BodyParts3D frame), scene `FullBodyLapCholecystectomy_CT_s1086.unity` | Merged into ct-splat |
| `surgery-agent` | `E:\SurgeoWork\Surgeo-agent` (slow USB drive) | PivotPathPlanner and AccessPlanner wired behind `-surgeo-agent` (1d8e1942) | Paused by the user until organs are all splats |
| `lsm-dissectible` | `C:\Users\jeffr\SurgeoTest\Surgeo-lsm` | CPU and GPU lattice shape matching backend trial | Closed: XPBD kept; scene there is stale |
| `dx-laparoscopy` | `C:\Users\jeffr\SurgeoTest\Surgeo-dx` | Third lap case: diagnostic laparoscopy and peritoneal biopsy (601069b1) | Done, not merged |

Open items the user has asked to keep visible: the robotic surgeon (paused; an unanswered question about AI written procedure descriptions), the v2-sdf mesh path, the diagnostic laparoscopy branch, the appendectomy on newer branches, a dark wedge at the right edge of the scope view, and (DissectWorld) jitter of the thin cut tissues and hollow looking organs (see section 23).

## 3. Machine, tools and paths

* PC "jeff4090": Windows, RTX 4090, i7-11700KF (8 cores, 16 threads). Unity `C:\Program Files\Unity\Hub\Editor\6000.0.80f1\Editor\Unity.exe`. A copy with IL2CPP at `C:\Users\jeffr\SurgeoTest\Unity6000.0.80f1_il2cpp` (IL2CPP gave no clear gain). VS2022, cmake, ffmpeg (`C:\Users\jeffr\AppData\Local\Microsoft\WinGet\Links\ffmpeg.exe`), Python, gh. No dotnet SDK on the PC: the pure C# core tests run in a Linux container with `dotnet-sdk-8.0`.
* Drives: C: (about 11 GB free), D: (builds, recordings, big worktrees), E: is a USB stick about 100 times slower for small files (never put worktrees there).
* `C:\Users\jeffr\SurgeoTest` holds the repository and its worktrees, every run script (`*.ps1`, `*.py`), every log (`lvid_TAG.log`, `lperf_TAG.log`, `run_*TAG.log`), probe folders (`probe_TAG`), audit folders (`clip_TAG_CASE[_fuzz]`), shots, frames and the final MP4s.
* `D:\SurgeoBuilds\...` holds players: `SurgeoLapChole2` (main chole harness), `SurgeoLap`, `SurgeoLapSplat` (splat branch), `SurgeoCtChole`, `SurgeoCtSplat`, `SurgeoCtBody`, `SurgeoLsm`, `SurgeoLapDx`, `SurgeoDissect`, `SurgeoFullBody`. `D:\SurgeoRecordings\lapvid_TAG` holds recorded frames.
* Older related projects (read only): InstaSurg (SOFA based predecessor) `C:\Users\jeffr\instasurg`, Unity side `C:\Users\jeffr\SofaUnityProject6`, CT to mesh tool `C:\Users\jeffr\ct2mesh`. CT case input: `C:\Users\jeffr\instasurg\cases\s1086` (ct.nii.gz 271x271x443 at 1.5 mm plus 117 TotalSegmentator labels).
* The Dissectible Anatomy reference demo built from github.com/temcgraw/dissectible_anatomy: `D:\DissectAnatomy\repo\bin\DissectDemo.exe`.

## 4. Architecture: two layers and the data flow

Surgeo has an engine independent core in pure C# (asmdef `Surgeo.Core`, `noEngineReferences: true`, netstandard2.1, C# 9) that does all geometry and physics, and thin Unity layers that convert Unity objects to core data and back. The core compiles in plain .NET (`Tools/DotnetTests/Core/Surgeo.Core.csproj`) and has its own NUnit suite and a CLI.

```
model (FBX, OBJ, GLB, Mesh)
   |  CoreConvert.ToMeshData
   v
MeshData ---> SoftBodyBuildPipeline.Build ---> SoftBodyAssetData ---> SoftBodyAsset (ScriptableObject, binary blob)
                 analyze, repair, simplify,                                |
                 surface particles + constraints,                          v  SoftBodyObject.Awake
                 voxel lattice + tets (volume),                    SoftBodyState (live particles, constraints, surface)
                 render binding, collision proxy                           |
                                                                           v  SoftBodyManager (once a frame)
                         Unity colliders --> SoftBodyCollisionSystem --> CollisionShape[]
                         hands, tools, surgeon --> attachments (holds), BladeSweep (cuts)
                         static anatomy --> StaticDistanceField / BakedAnatomy (organ + lining fields)
                         other soft bodies --> SoftContactWorld (hashed surface triangles)
                                                                           |
                 Burst job chain per body: predict, constraints (graph coloured, parallel), collide,
                 field jobs, strain limit, soft contact, field last word, step caps, velocities
                                                                           |
                 SurfaceCutter + VolumeCutter + RenderMeshCutter on a cut (or the tissue model's own cutter)
                                                                           v
                 RenderMeshBinder.Apply --> SoftBodyRenderer / LayeredTissueRenderer / splat renderers --> GPU
```

Spaces and units: core geometry in metres. Simulation space is the source mesh's local space scaled by `SourceToSimulation`; `SoftBodyObject.SimToWorld = transform.localToWorldMatrix * inverse(SourceToSimulation)`. BodyParts3D models are in millimetres in a whole body frame; the "catalog frame" is (x, z, y) * 0.001 of the source (X = patient's left, Y = up, Z = posterior; `BodyPartCatalog.SourceToCatalog`). CT data is RAS mm: to BodyParts3D negate x and y then add a shift (38.096, -116.421, 1455.517) for case s1086.

Threading and allocation rules: per step code allocates nothing (constraint lists are `DynamicArray`s with direct access to their backing arrays, native buffers only grow). The Burst backend re uploads constraint lists only when their versions change, surface triangles only when the topology version changes, attachments every step. After `Finish`, the managed `SoftBodyState` is authoritative again, so cutting, grabbing and rendering read it directly.

Assemblies and folders:

| Folder | Assembly | Role |
|---|---|---|
| `Assets/Surgeo/Core` | `Surgeo.Core` | Math, geometry, mesh processing, generation, XPBD solver, collision, cutting, tissue models, planners. No UnityEngine. |
| `Assets/Surgeo/Runtime` | `Surgeo.Runtime` | Components: soft bodies, Burst backend, fields, contacts, endoscopy, rendering, tissue renderers, splats, DissectWorld, VR hands and tools |
| `Assets/Surgeo/Editor` | `Surgeo.Editor` | Scene builders (full body, laparoscopy cases, labs), BodyParts3D catalog, materials, HDRP setup, desktop build |
| `Assets/Surgeo/SurgeryDemo` | `Surgeo.SurgeryDemo` | Scripted surgeons, procedures (step recognisers), probes, audits, patient helpers (rest support, blend follow) |
| `Assets/Surgeo/Rendering` | shaders | `Surgeo/TissueHDRP` (HDRP Lit variant), URP `Surgeo/Tissue` |
| `Assets/Surgeo/Resources/Surgeo` | compute | `DissectWorld.compute`, `DissectSplat.compute`, `VolumetricDeform.compute`, `RestFieldSkin.compute`, `EndoscopeCameraHead.shader` |
| `Assets/Surgeo/Tests` | Core, Editor, Runtime | NUnit EditMode and PlayMode tests |
| `Tools/` | (outside Unity) | `DotnetTests` (Core tests, CLI, stability bench), `ClipAudit` (clip_gate.py and bake/run scripts), `LapScore`, `RestField`, `CuttingValidation` |
| `Docs/` | | 17 design and verification docs (see section 24) |

## 5. The engine independent core (`Assets/Surgeo/Core`)

* **Math** (`Core/Math`): `Vec3`, `Vec2`, `Vec3i` (layout identical to `Vector3`), `Bounds3`, `Mat3`, `Quat`, `Pose3`, `Transform3`, `MathUtil` (closest points, ray and segment tests, barycentrics, `Hash01(seed)` for deterministic jitter).
* **Geometry** (`Core/Geometry`): `MeshData` (positions, normals, uvs, triangles, submesh ranges), `ProceduralMeshes` (13 validation shapes), `MeshRegionExtractor`, `MeshSubdivision`, `ObjIO`, `MeshInsideTest` (generalized winding number inside test and distance, for meshes that need not be closed: the clip audit's inside test), `AnatomyField` (one anatomy part's signed distance field baked in its own rest space, sign by winding), `InstrumentMeshes` (laparoscopic instrument and port shapes along +Z).
* **Topology and spatial**: `TopologyMesh` (editable connectivity with stable slot ids, tolerant of non manifold input), `LocalTopologyEditor` (edge and interior splits, vertex duplication), `SpatialHash`, `TriangleBVH`.
* **Model processing**: `SoftBodyMeshAnalyzer` (closed or open, thickness, components, recommended mode), `MeshValidator` (findings with stable codes and the repair that fixes each), `SoftBodyMeshRepair` (weld, degenerate triangles, fins, winding, tiny islands, holes, scale), `MeshSimplifier` (quadric edge collapse, Garland and Heckbert 1997), `SimulationMeshGenerator` (surface particles, structural, shear, bending constraints), `Voxelizer` and `VolumeGenerator` (interior lattice, tets, skin tets, surface to interior links).
* **Volume generation for the cavity** (`ModelProcessing/VolumeGeneration`): `MeshVoxels`/`VoxelSpace`, `GapFill` (exact distance transform, closing, surface nets: fills gaps between parts with fat), `CavityGrid` (which side of tissue a point is on in a gas filled abdomen: inside a closed organ by flood from outside its own box, behind the lining by the side its nearest lining voxel does not face, on a surface, or in gas), `CavityLining` (builds the parietal peritoneum surface of the gas filled cavity; settings such as `OrganContact` 4.5 mm, `BridgeReach` 20 mm, `SmoothClip`, `EdgeSink`, `SoftCoverMin`, `SoftOpensWall`/`SoftOpenReach`, `KeepCover` for wall vessels, `SoftDeepReach`).
* **Pipeline**: `SoftBodyBuildPipeline.Build(MeshData, BuildSettings, MaterialPresetData, BuildReport)` produces a `SoftBodyAssetData`; `SoftBodyAssetSerializer` writes and reads it as a binary blob. `MaterialPresetData` gives Young's modulus and Poisson ratio per preset (Skin, Muscle, Fat, Liver, Brain, Tendon, Cartilage, Kidney, GenericSoft, Rubber, Foam, Cloth, Rope), so compliances come from the constraint's own rest length or volume and behave the same at any size (`SoftBodyState.ApplyMaterialCompliance`).
* **XPBD** (`DeformablePhysics/XPBD`, `Constraints`, `Collision`): `SoftBodyState` (over allocated particle arrays, constraint lists, the surface `TopologyMesh`, version counters), `XPBDSolverCore` (Macklin, Mueller, Chentanez 2016 with substepping; Gauss Seidel passes over distance, dihedral bending, tet volume, global volume, shape matching clusters, attachments with breaking, collisions with contact mass scaling, sleeping), `ConstraintKernels` (Burst compatible static kernels), `ShapeMatching` (Mueller 2005), `RigidFit` (best rigid move of a particle set from rest, Mueller 2016 rotation extraction, works for flat sets), `DeformationDamping` (damps deformation, not rigid motion), `TearDetector` (tears links strained past a threshold for `TearPersistence` seconds), `CollisionSolverCore` and `ShapeQueries` (sphere, capsule, box, plane, triangle, one sided `TriangleFront`, with friction), `SelfCollision`. Particle indexing rule: surface particles first, interior after.
* **Cutting** (`DeformablePhysics/Cutting`): `BladeSweep` (the quad the blade edge sweeps in one step), `BladeIntersectionDetector` (which triangles it crosses, chained into paths), `SurfaceCutter` (splits edges and triangles along the path, duplicates path vertices, repoints constraints by side), `VolumeCutter` (removes interior constraints and tets the quad crosses), `TearProcessor`, `RenderMeshCutter` (same split on the render mesh plus rebinding), `CutSettings`, `CutResult`, `CutBoundary`.
* **Tissue** (`Core/Tissue`): the tissue models of section 7 (`LayeredTissueModel` 176 KB, `SolidTissueModel`, `HollowOrganMesh`, `MesoSheet`, `BiliaryTree`, `OrganSurface`, `TissuePatchMesh`, `IncisionGraph`), blood (`BloodFilm`, `BloodStainField`), retraction (`WoundBladeContact`, `WoundSpread`), laparoscopy geometry (`Pneumoperitoneum`, `SkinLandmarks` with `FrontHeight` and `OrganSlide`, `InstrumentPath`, `OrganCorridors`), the planners (`AccessPlanner`, `PivotPathPlanner`).
* **Volumetric organs** (`Core/Tissue/Volumetric`): `IsoStuffing` (isosurface stuffing, Labelle and Shewchuk 2007), `VirtualNodeMesh` (virtual node algorithm, Molino 2004, Sifakis 2007, with longest edge refinement), `VolumetricOrganModel`, `VolumetricOrganRender` (drawn surface embedded in tet copies), `VolumetricCutWorker` and `NativeCutGeometry` (cuts on a worker thread), `SmallHull`, `RestTetIndex`.

Coding rules of the core (from `Docs/CoreConventions.md`): no UnityEngine, no LINQ or closures or `new` in step functions, kernels as `public static` methods on floats and `Vec3` with `ref` parameters, deterministic randomness only, no em dashes anywhere, comments explain why. Every module ships tests on several unrelated procedural shapes plus a real BodyParts3D model where it makes sense, and tests assert geometric facts (counts, Euler characteristic, volume kept, pieces after a cut), not "did not throw".

## 6. The soft body runtime

### 6.1 Components

* `SoftBodyObject` (`Runtime/DeformablePhysics/SoftBodyObject.cs`): one per body. Holds generation settings, the `SoftBodyAsset`, and at runtime the `SoftBodyState`, renderer, collision system, solver backend and cutters. World to sim conversion, `FindParticlesNear`, attachments (`AddAttachment`, `MoveAttachments`, `RemoveAttachments`), `ApplyCut`. Surgery specific fields added over time: `ExternallyStepped` (another solver owns its motion, used by DissectWorld), `AnatomyTieOwners` (holds that tie on purpose: embeds, ligatures, sheet root pins, skipped by hold projection), `LastWordInStep`, `StepMoveCap`/`StepChangeCap`/`MaxVelocity` (step caps), `SoftContact`, `SplatContact`, `ContactTies`, `IgnoredColliders`.
* `SoftBodyManager` (execution order 1000): steps every body once per fixed update in a deterministic order, in two passes: Begin for each body (gather colliders, build settings, schedule the Burst job chain and return), then Finish for each body (complete, read back, rigidbody reactions, tears, render upload). Burst bodies therefore run in parallel on worker threads. `SoftContactWorld.Build` runs before any body begins. `AddAfterStep` registers scripts that must run on a step's result.
* Step overlap (`-surgeo-step-overlap`, now default in lap cases; `-surgeo-step-no-overlap` for the old way): the engine's FixedUpdate system is moved to just after LateUpdate; the manager begins the step there and returns; the step finishes at the start of the next frame's PreUpdate, then the after step scripts run (strain limit, probes, census). While the solver runs only drawing, input and PhysX run. `WaitForFixedUpdate` coroutines (the surgeon's cuts) run after the finish too. Any new post step FixedUpdate script must register with `AddAfterStep` or it runs before the step in overlap mode.
* Fixed step: the project's TimeManager step is 20 ms, so at 30 fps every fix up layer ran 1.67 times a frame. `-surgeo-fixed-step-ms 33.3333` (`SurgeoPlayerAutomation`, `FixedStepSubsteps`) gives one fixed update a frame and raises substeps by the same ratio (6 to 10, same substep length). One 33 ms step a frame is the lap chole default (`LapCholeSurgeon.Awake`; `-surgeo-lap-fixed-step-ms N` overrides). VR or 60 Hz would need interpolation.
* Backends (`SoftBodySolverBackends.cs`): `ManagedSolverBackend` (the core stepper) and `BurstSolverBackend` (in `Burst/XPBDSolverJobs.cs`, 104 KB: `NativeSoftBodyBuffers` mirrors, `PredictJob`, colour by colour `SolveConstraintsJob` with graph colouring for parallel constraints, `CollideJob`, `UpdateVelocitiesJob`, deferred list edits so results match the managed path to 0.16 micrometres after 40 steps). On the LSM branch a third backend, `LsmSolverBackend` (CPU and GPU lattice shape matching), plugs into the same interface.
* `SoftBodyCollisionSystem`: overlap box round the body, Unity colliders to `CollisionShape` (sphere, capsule, box, convex mesh as box, non convex mesh as nearby triangles), penalty reactions on non kinematic rigidbodies; a Burst shape grid when a body has 64 or more shapes.
* `SoftBodyRenderer` (generic), `RenderMeshBinder` (render vertex to triangle, tet or nearest particles).
* `SoftBodyGrabConstraint`, `CuttableObject` (tool gating by kind and force, `TryCut(in BladeSweep worldSweep, force, out CutResult)`, event `Cut`, static event `AnySweep` that DissectWorld listens to), `ICuttable`.

### 6.2 What a lap chole soft body step does now (the Burst job chain)

In order, per body, inside one 33 ms step of about 10 substeps:

1. Predict (gravity, velocities), holds and attachments (grasps, bed holds, rest support, embeds, ligature bands, sheet anchors).
2. `HoldTargetJob` (`StaticDistanceField.cs`): before the substeps, point hold targets are put out of the body's two static fields on the solver's copy (no restore needed), handing over to the particle past 4 mm (`-surgeo-hold-far`). Holds that tie on purpose (`AnatomyTieOwners`) are skipped. On for the chole's four bodies (`-surgeo-hold-project` for all).
3. Substeps: constraints (distance, bending, tet volume, shape matching) by colour, collide with shapes (instrument shaft capsules, the per case `SoftBodySurfaceContact` static triangles), then the field jobs: an organ field and a lining field (`StaticDistanceField`, below) push particles out to no deeper than their as built depth.
4. `SolverStrainLimit` in the last substep, before collide and fields: no stretch edge longer than a limit times rest (1.5 for the GB, 0.5 strain for Calot's peritoneum, `-surgeo-lap-calot-strain-limit`), no volume element inverted or under 10 % of rest (Burst `StrainLimitJobs`).
5. Soft contact (`SoftContactJob`, opt in, off by default; see 6.4).
6. Field last word (`FieldPairJob`: both fields together, a few Gauss Seidel rounds) then `StepCapJob`: per step move cap 1 mm and change cap 0.5 mm per 20 ms (scaled with the step: move cap times the ratio, change cap times its square), `MaxVelocity` 0.3 m/s. Set for every field body in `LapSurgeonBase.BindFields`. These caps killed drawn jumps (app 80.7k to 0) and took about 3 ms a frame off the main thread when they replaced the managed `LapSpeedLimit`. `-surgeo-solver-no-step-cap` opts out.
7. Velocities, damping, tears; read back; render upload.

The managed fix up layers that used to run after each step (`LapStaticBoundary` 330 ms a frame at worst, `LapHoldGuard`, `LapStrainLimit`, `LapBoundaryStep`, `LapSpeedLimit`, `FieldLastWord`) were deleted on 2026-10-20/21 (f3ed1dc1, 2027ab52) once their work moved into the solver. `Docs/Laparoscopy.md` and `Docs/GallbladderOneBoss.md` still describe them; the code no longer has them.

### 6.3 Static distance fields (`Runtime/DeformablePhysics/Burst/StaticDistanceField.cs`, `BakedAnatomy.cs`, `TriangleGather.cs`)

The "static" anatomy is not static: blends move it (insufflation, table tilt, liver lift), `OrganGive` pushes it, `WallDent` dents it. Two signed fields per body: organs (band 8 mm, chamfer past the band) and lining (band LiningBackReach plus 2 mm, gas past the band). Rebuilt in the background when the blend version changes. Each particle keeps its first as built depth (`Base`), so tissue built slightly inside an organ is not thrown out. Sign seams fixed by using unsigned distance plus the nearest cube's sign where the gradient is over 1.5.

Flags around it (most are now defaults or opt in): `-surgeo-lap-field-ahead` (cavity triangles gathered in 1 ms slices and boxes built ahead in the background; never shrink; boxes the bodies left also rebuilt in the background), `-surgeo-lap-field-cavity` (one box for the whole lining, 9.5 M cubes), `-surgeo-lap-field-workers N` (background build batched to about N workers), `-surgeo-lap-burst-gather` (Burst triangle gather), `-surgeo-lap-field-first-ahead`, `-surgeo-lap-field-baked` (read `BakedAnatomy` per part fields baked offline with `-surgeo-anatomy-bake DIR`), `-surgeo-lap-field-deterministic` (fixed frame counts for background builds), `-surgeo-field-organ-tolerance-mm`, `-surgeo-field-lining-tolerance-mm`.

`BakedAnatomy`: per part `AnatomyField` baked once in each mesh's own rest space, signed by winding; read where the part is drawn now (rigid move plus residual). A bug before 9be46586 made the organ field a copy of the lining's in every baked run (shared brick list).

### 6.4 Contacts between soft bodies

* `SoftBodySurfaceContact` (`Runtime/Tissue`): one way, a body's particles against the surface triangles of other things (static organs coarsened to 3 mm clusters, the lining triangle by triangle with its gas side as front, one sided `TriangleFront`). Still needed per case (`StaticContactBodies`): without it behind lining went 4x and jumps came back (sc4).
* `SoftContactWorld` and `SoftContactJob` (`Burst/SoftContact.cs`, design "Rule 6"): once a step every SoftContact body's surface triangles are hashed (4 mm cells, 2^18 buckets, counting sort); each particle is kept on the side it was last seen of the nearest other body's triangle, at least 1 mm off, two way (share 0.5), lagged a step, velocity into the surface removed. Particles within `-join-mm` (3) of another body at the first contact step are left out for good (as built joins). Flags `-surgeo-soft-contact`, `-mm`, `-reach-mm`, `-share`, `-join-mm`, `-one-way`, `-sheets-yield`, `-rearm-mm`. Result: off by default. Contact applied after each body's own solve is undone by anchors and bed holds on the next step; coupled lockstep substeps were 3.3x worse and 2x slower. This failure is what led to the single solver (DissectWorld).
* `SplatFieldContact` (`Burst/SplatFieldContact.cs`, `-surgeo-splat-contact`): the drawn splat points of a body (1 mm, tet plus barycentric) checked against the organ and lining fields and pushed back to their 4 particles by inverse mass. A third less sinking (sc0 to sc1); the user rejected it as a partial step.

### 6.5 Holding tissue in place

* `SoftBodyRestSupport` (`SurgeryDemo/Patient`): every particle held loosely at its start place, standing in for connective tissue; `FollowShape` moves the held places with the body's best rigid fit (`RigidFit`) so a body carried off its bed keeps its shape; lets go within 12 mm of a grasp (`GraspSupportRelease`).
* `BlendFollow`: held places of a body (rest support, pinned fold roots) move with the static organs it goes into, as the blends move them.
* `SoftBodyRegionAnchor`, `SoftBodyRimAnchor`, `VolumetricOrganSupport`, `SkinnedSoftBodyDriver` (animated meshes drive a body).
* `TissueBed` (`Runtime/Tissue/TissueBed.cs`): an organ held in its bed on another (GB in its fossa on the liver): particles within 4.5 mm of the liver under it, in 12 bands neck to fundus, each held place kept on its nearest drawn bed triangle (shares along two edges and height), released band by band (`Release(t)`), `Lifted`, `Suspended` (DissectWorld turns bed holds off and breaks shared lattice blocks instead), `LetGoSeconds`.
* `SheetAnchors`: holds a soft sheet where it is fixed (root pins) and where it meets another body (links), `Turn` (keeps a rest offset in a frame of three particles of the other body so pieces turn with it), `LetGoOf`.
* `Ligature`: a tied loop or clip round a tube (`Tie`, `TieClip`): particles of a thin band squeezed to a waist or flat.

## 7. Tissue models

* **Layered tissue** (`Core/Tissue/LayeredTissueModel.cs`, `LayeredTissueSpec`, Runtime `LayeredTissueBody`, `LayeredTissueRenderer`): a surface patch extruded into prisms of 3 tets per layer with per layer materials (skin 2.5 mm, fat 18 mm, fascia 1 mm, muscle 10 mm; per column thickness 12.6 to 30.3 mm in the full body). Exact incision path with refinement, depth limited splitting (`CutLevelLimit`), wound walls drawn per layer, pre tension so wounds gape, retraction, continued strokes and deepening, `IncisionGraph`. Graph coloured parallel constraint solve. Drawing: skin submesh 0, walls submesh 1 plus layer.
* **Hollow organ walls** (`LayeredTissueSpec.Shell`, `HollowOrganMesh`): the same layered model as a tube or bag (appendix 2 mm wall of three layers, the GB, cystic duct 3.6 mm across with rings 0.9 mm apart, cystic artery). `BiliaryTree` gives the chole centre line from the common hepatic duct junction along the duct to the neck and along the GB to the fundus.
* **Sheets** (`MesoSheet`): mesentery like folds between a tube organ and a root line (mesoappendix, peritoneum over Calot's triangle, 32 by 12 grid since 82a34542).
* **Solid organs, surface plus links** (`SolidTissueModel`, `OrganSurface`, Runtime `SolidTissueBody`, `SolidTissueRenderer`): a closed wrapped surface with internal links (Lee, Kim, Choi 2022); incisions that stop inside, wounds held open, cuts that take pieces off as closed pieces.
* **Volumetric organs** (`VolumetricOrganModel`, Runtime `VolumetricOrganBody`, `VolumetricOrganRenderer` with Burst, batched and GPU paths, `VolumetricOrganWorker`): isosurface stuffing at 6 mm (kidney) or 8 mm (liver), virtual node cuts that stop inside, deepen, meet, cross and pass twice; the cut runs on a worker thread with a budgeted publication.
* **Blood** (`BloodFilm` core; Runtime `TissueBleeding`, `BloodStains`, `BloodStainDecals`, `InstrumentBlood`, `Swab`, `BloodSplatTextures`): a drawn film per particle that bleeds then oozes, runs downhill by slope cubed, drips off low edges, lands as stains (decals) on organs, the drape or a pool, is blotted by a gauze swab; written as vertex colour and drawn by `SurgeoBlood.hlsl`. Not fluid dynamics.
* **Retraction by blades** (`WoundBladeContact`, `WoundSpread`): one sided plane contacts of retractor blades plus a spread field into the tissue behind the wound edge.
* **Gap fill** (`GapFill`, built by the full body builder): 7 mm ball closing of the parts near the field minus the parts, the wall slab, the operative sweep and 4 mm round soft bodies, drawn as fat.

## 8. Cutting

Three generations coexist:

1. Generic soft bodies: `ScalpelTool` (or a script) builds a `BladeSweep` each step and offers it to every `ICuttable` in range; `CuttableObject.TryCut` gates by tool kind and force and calls `SurfaceCutter`, `VolumeCutter` and `RenderMeshCutter`. Limitation: interior particles are not duplicated, so a deep cut through a solid closes again.
2. Tissue models: `LayeredTissueModel` cuts exactly along the blade path to its depth and duplicates particles; `SolidTissueModel` and `VolumetricOrganModel` (virtual node algorithm, worker thread) handle solid organs. In the laparoscopic surgeons, cuts are `SealCut` (energy hook strokes over a sheet line: a sweep quad a plus or minus normal times 8 mm to b plus or minus normal times 8 mm, 10 steps) and `CutAcross` (scissors across a tube at a share of its centre line); clips are `Ligature.TieClip`. Lessons: in a flat patch incisions never join into a closed ring; one straight cut from beyond the rim to beyond the rim separates. Cutting a moving, stretched sheet breaks a stroke into 2 to 11 incisions; cutting on the patch's built (rest) shape gives one (dx16). Saw toothed Calot strips came from cutting a sheet stretched 2 to 15 times its rest length, fixed by a solver strain limit on that sheet (fda6487f).
3. DissectWorld (splat track): every `TryCut` sweep also fires `CuttableObject.AnySweep`; `DissectWorld.OnSweep` queues the quad, reads particle positions back, removes from each nearby lattice block the particles across the sweep from the block centroid (recomputing rest mean, mass and pseudo inverse), drops splat and riding point weights across the sweep, deletes splats in the kerf (`-surgeo-dissect-world-kerf`, 0.2 mm) and writes new cut face splats from spare capacity (4,096 per body organ) onto the sweep plane over the cells of particles within 0.75 spacing. Only the tissue the sweep was made in (`Sweep.Organ`) is cut.

## 9. Anatomy and scene building

### 9.1 BodyParts3D

`Editor/BodyParts3D/BodyParts3DCatalogBuilder.cs` indexes all 2,234 parts of BodyParts3D 4.0 (`SampleModels/BodyParts3D/BP3D_4.0`, not in git) into a `BodyPartCatalog` asset (name, FJ id, side, tissue look, physics preset) using `BodyParts3DIndex` and `BodyParts3DClassifier`. `BodyPartBrowserWindow` adds parts by name or FJ id; `AnatomyOverviewSceneBuilder` shows the whole body. `SkinConformer` keeps parts under the skin. Known data issues: no omentum, no fat round the hepatoduodenal ligament or colon vessels, liver as 9 hepatovenous segments plus caudate lobe (some segments are duplicates under other parts), small pale GB, bare vessels that a laparoscope would see covered.

### 9.2 The full body scene builder (`Editor/BodyParts3D/FullBodySurgerySceneBuilder*.cs`, a partial class)

* `FullBodySurgerySceneBuilder.cs` (136 KB): open appendectomy scene: every part on the table (supine turn), the layered wall on the skin window, hollow appendix, volumetric kidney and liver segment, ileum as volume bodies, packing that moves static parts out of the `OperativeSweep`, drape, iodine prep, lamps (`OperatingRoomBuilder`), gap fill.
* `FullBodySurgerySceneBuilder.Laparoscopy.cs` (83 KB): `BuildLaparoscopic(LapCase)`, everything every laparoscopy shares: insufflation blend (`Pneumoperitoneum` dome 50 mm high, "Insufflation" `MeshBlend`), table tilt (`OrganSlide`, "Table tilt" `MeshBlend`), case organ moves (`LapOrganMove`, e.g. "Liver lift"), the cavity lining (`CavityLining`, written as `Logs/<scene>_lining.obj`), `BehindPeritoneum` (nerves, ureters, taeniae, omental and colic vessels left out), `LapCovered` (hilum vessels count as wall), the laparoscope, the tray, ports (`LapPortSpec`), instruments (`LapInstrumentFactory`), decals (`LapDecals`), `InFrontOfCover` (moves soft line and sheet points along the ray to the scope past every lining wall part: behind lining 277k to 5.7k, 001d8bf3), `OrganCorridors` (opt in `-surgeo-corridors`). Batch entry: `-executeMethod Surgeo.Editor.BodyParts3D.FullBodySurgerySceneBuilder.BuildLapFromCommandLine -surgeo-lap-case appendectomy|cholecystectomy|diagnostic`.
* `FullBodySurgerySceneBuilder.LapCholecystectomy.cs` (42 KB): `LapCholecystectomyCase`: four ports (umbilicus 12 mm scope; epigastric 10 mm at catalog (-0.012, 1.07); right subcostal 5 mm midclavicular (-0.071, 1.015) and anterior axillary (-0.116, 0.99)), table head up left side down (bowel, colon, stomach, duodenum slide 45 mm), liver lift 20 mm, soft bodies GB (hollow, in a `TissueBed`), cystic duct, cystic artery, Calot's peritoneum, `OutOfOrgans` (wall built 2.3 mm off static organs; press spread to neighbours, 6 rounds), `-surgeo-agent-ports` (epigastric moved to (-0.030, 1.08)).
* `FullBodySurgerySceneBuilder.LapAppendectomy.cs`: `LapAppendectomyCase`: umbilicus 12 mm, left lower 12 mm, suprapubic 5 mm; head down, left down (small bowel slides 50 mm); appendix wall, mesoappendix, soft terminal ileum.
* `.LapDiagnostic.cs` (dx branch): diagnostic laparoscopy, nodule patch on the left lateral wall, `LapCase.AfterLining` hook.
* Other builders: `SurgeryDemoSceneBuilder`, `ValidationSceneBuilder`, `SceneRigBuilder`, labs in `Editor/Tissue` (`CuttingLabSceneBuilder`, `HollowOrganLabSceneBuilder`, `SolidOrganLabSceneBuilder`, `OrganCuttingLabSceneBuilder`).

A new laparoscopic operation is a `LapCase` (soft bodies, ports, tilt, organ moves, scope views, survey, drape window, prep area, instruments, surgeon and recogniser), a `LapSurgeonBase` subclass and a `LapProcedure` subclass. Limit: its organs still have to be built as soft bodies by the scene builder.

Scenes: `Assets/Surgeo/Scenes/FullBodyLapAppendectomy.unity`, `FullBodyLapCholecystectomy.unity`, `FullBodyLapCholecystectomy_CT_s1086.unity`, `FullBodyLapDiagnostic.unity` (dx), plus the open appendectomy and lab scenes. A chole scene build takes about 26 minutes in batch mode on the splat branch (2 to 4 minutes earlier).

### 9.3 CT patients

* Mesh route (branch `ct-patient-import`): TotalSegmentator meshes of case s1086 converted RAS to BodyParts3D frame (negate x and y), BodyParts3D biliary tree kept (TotalSegmentator has no cystic duct, artery or CBD). Builder: `CtPatientCase.cs`, `CtPatientCatalogBuilder.cs`. Runs on the shared harness with no case code (ct2). CT GB is 4 times the BodyParts3D one.
* Splat route (branch `ct-splat`, tools in the project files `ctsplat/tools`): `ct2splat.py` turns every body voxel into a material id plus shade (walls and lumens, gas empty, glue = soft tissue within 6 mm of 2 or more organs), `vessels.py` grows portal and hepatic trees (space colonisation), `ct_body.py` builds the whole CT torso case `s1086_body` (BodyParts3D head and limbs kept, parts inside `torso_mask.bin` removed, CT shifted DX = -35 mm), `bowel_meshes.py`, `export_unity.py` writes `.bytes` volumes. Unity: `CtSplatOrgan.cs` (kinds Organ, Glue that tears past 2.5, Wall that is cut only) and `CtSplat.compute`; flags `-surgeo-ct-splats [case]` plus `-sub -size -band -lattice -iters -cut-mm`, `-surgeo-ct-splat-tear`, `-surgeo-ct-splat-shots DIR`. Skin must be a thin shell (two closed sheets) or the cavity dies. 694k splats at 0.08 to 0.2 ms main thread. Being moved onto the DissectWorld solver.

## 10. The laparoscopy runtime (`Runtime/Endoscopy`, `SurgeryDemo/Procedures/LapDirector.cs`)

* `Endoscope` (+ HDRP side `EndoscopeHdrp`, `EndoscopeCameraLook`, `EndoscopeCameraHeadPass`): a 30 degree, 10 mm laparoscope on the main camera: round field and mask, its own lamp (room lights off), its own volume (exposure, neutral tone curve with lifted mid tones, bloom, vignette, grain).
* `LapDirector`: scene state (`-surgeo-lap-state flat|insufflated|ready`), scope views (`-surgeo-scope N`, `-surgeo-lap-shots DIR`), and the camera assistant (`AimScope`): shaft through the camera port pivot, kept within 70 degrees of the port axis, lens at least 25 mm past the pivot; with `ScopeClearance` the lens stays 15 mm from tissue and its line of sight clear (3 mm, but for its last third); if not clear, the shaft is tried 30, 20, 10 degrees off the line on every side and the clear pose nearest the wanted distance wins; `PoseSmoothing` 3 per second. Line of sight give: an organ on the line is pushed off it like a 6 mm shaft (`-surgeo-lap-no-sight-give`). `CheckBlends` and the blend driven rebuilds also live here.
* `ScopeClearance` + Core `CavityGrid`: distance from any point to the nearest tissue and which side of tissue it is on (organ, behind lining, surface, gas); gas came to 2.5 to 3.2 L in the player. Rebuilt after blends (was a 690 to 770 ms main thread freeze, now 255 to 290 ms with parallel distance transforms; `-surgeo-clearance-async` worker build cuts freezes but raised behind lining, so off).
* `MeshBlend`: moves static meshes between two shapes with Burst jobs, only the moving vertices, deferred to Update when set inside a physics step (it had run 13 to 17 times in one slow frame).
* `OrganGive` (123 KB, the largest runtime file): where a shaft or jaws would pass into a static organ, the organ round it is pushed off (12 ways across the shaft plus one along it past the tip, least push wins, full within 8 mm and fading over 30 mm, up to 60 mm; follows at once, returns at 4 per second); also the lining (only into the wall, within 37 degrees), seams (touching organs move with a pushed one, 2 to 6 mm), cannulas, the camera's line of sight. Vertices in 2 cm cells, bases made ahead about 1 ms a frame, a pushed organ shows a dynamic copy for ray tracing. `Press` never carries a surface over a soft body when another way is free. Flags `-surgeo-give-core-mm`, `-reach-mm`, `-sight-mm`, `-surgeo-organ-trace NAME -surgeo-organ-trace-vertex V -surgeo-organ-trace-from FRAME`, `-surgeo-lap-no-give`, `-surgeo-lap-no-lining-give`, `-surgeo-lap-give-rt-static`. Its cost: 11 ms at step 12 in October (press 5.6, ways 3.5, write 5.3).
* `WallDent`: dents in the wall meshes round a needle or trocar before it goes through (the one writer of the lining mesh; OrganGive's lining push is added there).
* `Trocar`: cannula with valve head; `Deeper` lets the cannula slide in until 18 mm shows in the gas (`LapSurgeonBase.FitCannulaDepths`, `-surgeo-lap-short-cannulas` for the old 4 cm).
* `LapInstrument` (`LapTool` enum: grasper, hook, clip applier, scissors, sealer, suction, bag, endoloop pusher, scope, Veress needle, scalpel): shaft along local +Z, `Tip`, jaws (`Jaw` 0 to 1), `AddShaftCollider` (kinematic capsule the soft bodies collide with, `-surgeo-lap-no-shaft-colliders`), `PressOnGive` (`-surgeo-tool-press`: draws a tool back while OrganGive needs more than 6 mm; opt in).
* Core `InstrumentPath` (+ `InstrumentPathSettings`, `MaxWall` 6 cm): straight, or retract, turn about the pivot and advance; blocked moves logged ("no clear way").

## 11. The scripted surgeons and the step recognisers

* `LapSurgeonBase` (`SurgeryDemo/Procedures/LapSurgeonBase.cs`, 237 KB, partial with `LapSurgeonBase.Fuzz.cs`): everything every scripted laparoscopy shares. The opening (`OpenAbdomen`: skin incision, Veress with two clicks, insufflation with the needle riding the rising wall, camera trocar twisted in with tenting, scope in and survey) and the closing (`CloseAbdomen`). Ports (`PlacePort`, `PlaceWorkingPort`, `RemovePort`, `FitCannulaDepths`). Instrument motion as a lever about the port (`InsertInto`, `Withdraw`, `Transit` up and across 15 cm above the highest port site, `MoveTip`, `MoveTipOriented`, `MoveTipToGrip`, `Tween`, `ShaftClearOf`, `ShaftClearOfAll`). Grasping (`Grab`, `GripSurface`, `SurfaceGrip`, `LetGo`, `ReleaseAll`, `AddHold`, `HoldsOn`, `EaseHolds`, `FollowHolds`). Energy and cuts (`Coagulate`, `SealCut`, `CutAcross`). Tubes and sheets (`TubePoint`, `TubeRadius`, `SheetNormal`). Bag (`BagPoint`, `PouchInGas`, `LeavingParticles`). Guards (`SoftClearGoal` stops 5 mm short of a soft body the shaft would pass, `SoftGuard`, `HeldGoal`). Field set up (`BindFields`, `RefreshField`, `FieldTriangles`). The `Phase` it sets is what every probe and the audit use as the step. `-surgeo-agent` swaps the path planning in `Way` for `PivotPathPlanner`.
* `LapCholeSurgeon` (68 KB): the 19 step chole. Steps: 1 to 4 opening; 5 epigastric port; 6 two subcostal ports; 7 table tilt; 8 fundus grasped and pushed over the liver (liver lift); 9 Hartmann's pouch drawn out (Calot's triangle opens); 10 peritoneum over the triangle divided with the hook in short strokes; 11 critical view of safety; 12 cystic artery clipped (2 patient side, 1 GB side) and divided; 13 cystic duct the same; 14 GB off its bed neck to fundus (bed released band by band, rest hold follows its rigid fit); 15 bag and out through the epigastric port; 16 bed check, irrigation, suction; 17 to 19 closing. Case specific tuning lives here (`TuneStaticContact`, `LiningContactFor`, Calot strain limit, `LogIncisionTeeth`, PlaceClip with the scope 7 cm back).
* `LapSurgeon` (appendectomy, 17 steps): opening; ports; tilt; ileum lifted; appendix grasped and lifted; mesoappendix sealed and cut; three endoloops (`Ligature`); divided between loops; bag out through the left lower port (mesoappendix `LetGoOf` the specimen); irrigation and suction; closing.
* `LapDiagnosticSurgeon` (dx branch): survey, biopsy of a nodule patch held at its lower rim arc and cut once across its base on its rest shape.
* `ScriptedSurgeon` (109 KB): the open appendectomy (skin incision, retractor blades into the cut, wall split, ileum aside, appendix divided and placed in a kidney dish, gauze blot). `-surgeo-surgeon-set Name=value` sets fields without a rebuild.
* Step recognisers read the scene, not the script: `LapProcedure` (blend weights, pressure, ports in, scope tip past the port, specimen out, ports out, closed) with `LapCholecystectomyProcedure`, `LapAppendectomyProcedure`; `AppendectomyProcedure`, `SurgeryProcedure` (events only) for the open case; `ProcedureHud` draws them.
* Labs with their own scripts: `CuttingLab`, `HollowOrganLab`, `SolidOrganLab`, `OrganCuttingLab`.
* Fuzz driver (`LapSurgeonBase.Fuzz.cs`, `-surgeo-fuzz SEED`, `-surgeo-fuzz-from-step`, `-surgeo-fuzz-seconds`): for any lap case, once the case's own run has reached its working steps, random instrument motion through the ports, so clipping the script never hits is still found.

How a scripted run starts: `SurgeoPlayerAutomation` with `-surgeo-demo-surgery` finds the scene's `ISurgeoScriptedRun` after 2 s and plays it to the end; `-surgeo-demo-limit N` stops after N frames; `-surgeo-quit` ends the player.

## 12. The planner agent (`Core/Tissue/AccessPlanner.cs`, `PivotPathPlanner.cs`)

Goal: an AI surgeon that can do any surgery without running into walls and organs. Why the script hits things (measured offline): fixed port plus fixed goal per tool whose own line passes an organ (7 of 8 chole tasks blocked from the script's ports), the path check had no tool radius, `MaxWall` 6 cm forgave organs under the port as wall, and `InstrumentPath.Plan` knows only one turn at one depth.

* `PivotPathPlanner`: A* over direction times depth about the port pivot, lines marched lazily, `Begin`/`Step` to spread over frames, greed 1.6. 82 non straight moves offline: blocked 34 to 10.
* `AccessPlanner`: `From`/`Rank` (port per task, goal moved within a tolerance), `Assign` (ports over a task list; a holding tool keeps its port via `HoldsUntil`), `ChooseSites` (port sites from candidates). Gains are in port sites, not reassignment.
* Wiring: `-surgeo-agent` (LapSurgeonBase.Way, tool radius `-surgeo-agent-radius-mm` 2.5, falls back to the old plan), `-surgeo-agent-ports` at scene build. On `integrate`: "no clear way" 44 to 1, anatomy in tool 281 to 0, behind lining 19,332 to 3,843. On the splat branch the script was already nearly clean, so no measurable gain. 47 plans a run, most under 1 ms, worst 114 ms (not frame sliced).
* Offline rig: `/mnt/project-files/agent/offline` (C# CLI on dotnet 8) against baked `AnatomyField`s (`C:\Users\jeffr\SurgeoTest\anatomy_fields`, organs at rest, lining flat: the CLI puts the dome back on). Next piece (paused): a generic runner that plays a procedure described as data steps (act, tool, structure, share or line, holds, port) with the shared verbs and `AccessPlanner.Assign`.

## 13. The splat track: Dissectible Anatomy organs

Reference: McGraw and Myers 2026, "Real-Time Dissectible Deformable Models Using High-Performance Breakable Shape Constraints" (doi 10.1145/3820013), code github.com/temcgraw/dissectible_anatomy (C++/GLSL, NVIDIA mesh shaders, no licence file). Their method: particles on a coarse grid, lattice shape matching over 4x4x4 regions at stride 2 (per substep one region fit F = beta A + (1 - beta) R with a warm started rotation, one node skinning pass x += a_e (goal - x)), three particle collision passes through a uniform grid; defaults beta 0.5, a_e 0.5, 7 substeps. Volumetric splats (not Gaussian splats): each lattice cell owns 4x4x4 splats with a signed distance and a rest normal; only the shell near the zero set is drawn; each splat is pushed onto the zero set and deformed by the trilinear mix of its 8 corner particles' affine F; colour from a 3D volume at the rest position. A cut rewrites splat distances and splits regions; nothing else is static, so nothing can sink into anything.

What was built in Surgeo, in order:

1. Solver only (`LsmSolverBackend`, CPU then GPU, branch lsm-dissectible): lost to XPBD on distortion at rest (edge strain p99 108 to 126 % vs 0.06 %) and on lining gates; substeps, not finer lattices, fix distortion; finer lattices are worse.
2. Drawing only: `DissectSplatRenderer` (cut lab volumetric organs, splats bound to tet copies), `SoftBodySplatRenderer` (XPBD bodies, the GB wall 74,955 splats at 0.3 mm in 0.08 ms), `StaticSplatRenderer` (static organs, GPU reads the drawn mesh vertex buffer, 1.47 M splats in 0.4 ms main thread). Compute `DissectSplat.compute` (CopyMatrices, ParticleMatrices, SkinSplats to quads in a Mesh vertex buffer, outer and cut submeshes). Materials: `DissectSplatMaterials` bakes alpha tested `NAME_Splat.mat` twins of the TissueHDRP materials; the shader keyword `_SurgeoSplat` gives disk alpha. Shadows from a shadows only mesh proxy. Flags `-surgeo-organ-splats`, `-surgeo-body-splats 0.3 -surgeo-body-splat-size 1.15 -surgeo-body-splat-band 1.6`, `-surgeo-static-splats 1.0 -surgeo-static-splat-max 4000000`, `-surgeo-control-no-splats`.
3. Contact on drawn points only (`SplatFieldContact`), rejected as partial.
4. `DissectWorld` (`Runtime/Tissue/DissectWorld.cs` 151 KB, `Resources/Surgeo/DissectWorld.compute` 32 KB): the paper's method whole, inside the lap chole harness.

### 13.1 DissectWorld design

* One GPU particle lattice for every organ in the field (default spacing 3 mm, in use 2 mm). Kernels: Predict, Region (block fit), Goal, Embed, Gather, NodeShapes (instruments as sphere, capsule, box shapes that push particles), GridClear (in rows, the 65,535 group limit), GridInsert, Collide, Apply, Velocity, Output, NodeF, SkinWorld (splats).
* Organs in it: the liver (static segments named "Hepatovenous segment" and "Caudate lobe of liver", pinned where their free side is behind the lining) and the GB (milestone 1, dw3: 54,871 particles); then stomach plus duodenum and transverse plus ascending colon as separate bodies (`-surgeo-dissect-world-more`, milestone 2, dw4: 96,413 particles); then the Calot tissues (cystic duct, cystic artery, peritoneum over Calot's triangle) as bodies riding in the same lattice (`-surgeo-dissect-world-bodies "Cystic_duct;Cystic_artery;Peritoneum_over_Calot"`), hilum vessels (`-surgeo-dissect-world-vessels`: wide portal veins on the world lattice, thin ducts and arteries on the fine lattice, pinned when no liver particle is within 2 spacings), and a lining shell of pinned particles driven by the lining's MeshBlends (`-surgeo-dissect-world-lining`). Full load (s1, 2 mm plus fine 4): 406,191 particles (359,075 world including 33,693 lining; 47,116 fine of which 19,320 pinned), built in 15.5 s at load.
* Glue: organs that touch as built share blocks; a broken block lets them part, then only collision acts between them. The tissue bed is suspended (`TissueBed.Suspended`); `TissueBed.Released` breaks shared blocks band by band. Each body is its own class (`_Info` bits 10 to 15), so blocks never span two bodies except where glued.
* Fine lattice (`-surgeo-dissect-world-fine D`): bodies other than the GB go on a second lattice of spacing h/D over their own box; cells inside the closed surface by parity (a tube keeps its bore) or within 0.6 cell of it; each class 1 block of the world lattice takes up to 16 fine particles into free slots (two way coupling); fine particles have radius h/2D, their own grid cells, and collide one way against world particles at distance 1.8 Radius + RadiusF (was Radius + RadiusF, which let small particles slip between 2 mm world particles).
* `_Info` bits per particle: 0 to 7 group, 8 pinned, 9 tilt driven, 10 to 15 class, 16 to 27 organ, 29 fine lattice, 30 loose sliver. (A reused bit once hid the whole liver and GB: check bit clashes before a run.)
* Harness hooks: the GB `SoftBodyObject` (and the Calot bodies) become `ExternallyStepped`: their state particles ride in the lattice (Output kernel), their holds go in through Embed and Gather, the state is read back asynchronously one step behind (1.2 ms main thread). The static renderers skip `DissectWorld.ClaimsStatic`/`ClaimsBody` organs. The "Table tilt" MeshBlend becomes a per particle drive (`_Drive` buffer: anchors go all the way, the rest are pulled at most 0.1 mm a substep, `-surgeo-dissect-world-pull`). The liver lift blend still runs on the hidden liver mesh as a planning proxy for the tool planner and old fields. Organs not in the world are a `StaticDistanceField` with per particle as built depth.
* Region kernel safety: a block under 7 particles turns only (rotation from Apq, no stretch fit), columns capped at 2.5; Goal ignores a block whose goal is over 3 h away; a block's rest moment uses a pseudo inverse (eigen, directions under 1e-3 of the largest dropped; a diagonal term instead made organs shrink at rest). Loose slivers are frozen in Predict. `SkinWorld` hides a splat whose particles disagree by 1.5 spacings, only for group 1 (cut tissues), and caps drawn stretch at 2.
* Inside splats (`-surgeo-dissect-world-fill`, default 2, dw19): per particle splats facing the eye so organs look solid when cut; they poked through the skin as glittering discs where organs overlap after the tilt. Not kept.
* Diagnostics: "[Surgeo] Dissect world: ..." every 150 steps (pairs of organs overlapping, deepest, main thread ms) and `Diagnose()` (per organ count far from rest, farthest particle's flags and live blocks; must be polled every step, async readback data lasts one frame).
* Flags: `-surgeo-dissect-world [mm]`, `-organs`, `-more`, `-bodies`, `-substeps 6`, `-iters 1`, `-collide 3`, `-ae 0.5`, `-beta 0.5`, `-omega 0.33`, `-damp 0.985`, `-gravity 0`, `-splat 1.0`, `-body-splat 0.4`, `-field-every 150`, `-repeat K` (GPU bench), `-fine D`, `-fine-iters 4`, `-kerf 0.2`, `-vessels`, `-lining`, `-fill`, `-pull`.

### 13.2 DissectWorld results so far

* Milestone runs, recording: dw3 (liver plus GB) 0 overlapping pairs at rest, deepest 1.39 mm during retraction, frame 83 ms recording; dw5 vs control dwc back to back: frame 79 vs 83 ms, GB inverted 112 to 150 vs up to 1,436, behind lining 56 vs 91, jumps 14 vs 0. dw6 (solver x3) 78 ms: GPU solver cost is below what a recording frame shows.
* Full build dw18 (commit 5a3c6206): white shards gone, yellow patch clean; frame cost without recording (p17, p18, 1280x720, vsync on) median 33.4 ms in all 19 steps, p95 50 ms; step 10 p95 117 ms (cut sweeps 70 to 110 ms a batch); step 15 about 11 frames over 250 ms. Biggest main thread items: LapSurgeonBase 7 ms, static contacts 6.2, field refresh 6.1.
* Still wrong (user, 2026-11-11: "crazy amounts of jitter", "organs still are hollow"): drawn jitter of the cut thin tissues (cystic duct 7,876 frames, Calot peritoneum 6,416, cystic artery 4,400 with median 380 mm per frame), cut fragments of fine peritoneum free falling metres (whole blocks, nothing stops them), GB stretch gate 6 mm in steps 11 to 14 and 15 to 27 mm in 15 to 18, about 55,000 particles in over full grid cells from the tilt pile up, grasps still through the old hold points, lining drawn as its mesh, static splats are a surface skin so organs look hollow.

## 14. Rendering

* Pipelines: desktop on HDRP 17.0.4, Direct3D 12, hardware ray tracing (reflections, GI, AO, soft shadows), subsurface diffusion profiles per tissue family, NVIDIA DLSS (HDRP's own, DLSS 3.7.20); Quest on URP. Setup: `Editor/Rendering/SurgeoHdrpSetup.cs`, `SurgeoHdrpScene`, `SurgeoRenderingSetup` (URP), `SurgeoDesktopBuild` (batch `-executeMethod Surgeo.Editor.Rendering.SurgeoDesktopBuild.BuildFromCommandLine -surgeo-build-path DIR -surgeo-scene PATH [-surgeo-profile-build] [-surgeo-il2cpp] [-surgeo-urp]`). Runtime `SurgeoHdrpCamera` (`-surgeo-dlss`, `-surgeo-rt`, `-surgeo-rt-skip`, `-surgeo-aa`, `-surgeo-no-sss`), `SurgeoHdrpLight`, `SurgeoCameraQuality`, `SurgeoRenderingProfile` (`-surgeo-quality`), `SurgeoDesktopDisplay`.
* Tissue shader `Surgeo/TissueHDRP` (`Rendering/HDRP/SurgeoTissueHDRP.shader` 83 KB with `SurgeoTissueLitData.hlsl`, `SurgeoTissueLitProperties.hlsl`, `SurgeoSurface.hlsl`, `SurgeoBlood.hlsl`): HDRP Lit with rest frame triplanar mapping (rest position in UV2/UV3, so cut and deforming tissue keeps its texture without UVs; HDRP passes UV2/UV3 as 2D, the shader reads z from UV1), procedural serosal vessels (`_SurgeoVessels`), tint (`_SurgeoTint`), wet film patches with micro ripples (no HDRP clear coat), analytic noise bump through screen derivatives, blood absorb and scatter by vertex colour, splat alpha mode (`_SurgeoSplat`). Materials from `TissueMaterialLibrary` (looks such as Liver, Bile, Fat, Peritoneum, Artery, Vein, Skin) and `TissueTextureRecipes`/`ProceduralTextures`; overrides in `Assets/Surgeo/TextureOverrides/<Look>_Albedo.png`. Shader changes cost about 25 to 30 minutes of variant compiling per build.
* Operating room (`OperatingRoomBuilder`), drape with an anaesthesia screen, iodine prep (`Tissue_SkinPrepped`), port decals (`LapDecals`), blood decals (`BloodStainMaterials`).
* Endoscope camera look (`EndoscopeCameraLook`, `EndoscopeCameraHeadPass`, `Resources/Surgeo/EndoscopeCameraHead.shader`): lens distortion, manual depth of field, motion blur, saturation, then a custom pass after post: copy colour first (reading the camera colour in an AfterPostProcess FullScreenCustomPass gives black on D3D12), luma unsharp mask, shot and read noise. GPU cost about 0.1 to 0.5 ms. `-surgeo-scope-look off`, `-surgeo-scope-look-set "Sharpen=0.6,ShotNoise=0.01"`.
* Look tuning without rebuilds (`SurgeoLookOverrides`): `-surgeo-light-set`, `-surgeo-exposure`, `-surgeo-sky-exposure`, `-surgeo-material-set "Mat:_Prop=a/b/c/d|...;..."`, `-surgeo-volume-set`; blood `-surgeo-blood-set`, `-surgeo-blood-look`, `-surgeo-instrument-blood-set`, `-surgeo-stains-set`.
* DLSS 5: shown via OptiScaler's DLSS-NR hook on HDRP's DLSS call (route B, a copy of the build); the DLSS 5 Autopilot feeder route only works on the D3D11 URP build. No public DLSS 5 SDK or Unity integration as of 2026-10-24.
* Realism checks against real video: `Tools/LapScore/lapscore.py` (27 frames of a real laparoscopic nephrectomy, statistics only), and `look-match/look_compare.py` plus `organ_patches.py` (Endoscapes2023 frames, CC BY-NC-SA). Findings: Surgeo is yellower (b* about 18 vs 0 to 10), more saturated, softer, salmon orange vs real magenta purple, few wet glints (0.03 % vs 0.2 to 1 %).
* v2 rest field draw (`Rendering/HDRP/RestFieldDraw.cs`, `RestFieldSkin.compute`, `Tools/RestField/*.py`, `-surgeo-sdf-draw mesh|splat`, `-surgeo-sdf-field`, `-surgeo-sdf-max-off`): GB drawn from a fine rest space SDF bound to its XPBD tets with smooth per particle F and skinned normals cof(F) n0. Paused.

## 15. VR and physical interaction (`Runtime/PhysicalInteraction`)

Tracking providers (`OpenXRHandTrackingProvider` via Unity XR Hands, `SimulatedHandTrackingProvider` with mouse and keyboard, picked by `HandTrackingHub`), physics hands (`PhysicsHand` wrist rigidbody with a velocity controller, `PhysicsHandBuilder` five `PhysicsFinger` chains of capsules and configurable joints, `HandContactTracker`, `HandVisual`), grasping (`GraspDetector` pinch, tripod, power on rigid bodies, soft grabs from curled finger tips near particles; `PhysicsGrabConstraint` joint for rigid, `SoftBodyGrabConstraint` for soft, slip on force), tools (`SurgicalTool`, `ScalpelTool` with speed, force and orientation gates, `ForcepsTool` with hinged jaws, `ProbeTool`), `ResearchSessionLogger` (hand poses, contacts, grasps, tool sweeps, cuts, topology changes, CSV and JSON). Quest build checklist in `Docs/QuestBuildChecklist.md` (Android ARM64, IL2CPP, Vulkan, OpenXR with hand tracking, fixed step 1/72 s). Never run on a headset: the project moved to desktop HDRP surgery.

## 16. Measurement: probes, audit, fuzz, gates

Two generations of "what passes through what" measurement exist; the newer one is procedure independent.

| Tool | Flag | What it measures | Output |
|---|---|---|---|
| `ClippingProbe` | `-surgeo-clip-check DIR` | Open appendectomy: instrument points in static anatomy, wall, appendix, ileum, other instruments; particles in instruments | logs and CSV |
| `LapToolProbe` | `-surgeo-lap-tool-check DIR` | Each instrument sampled every 5 mm: in tissue past the wall, in a soft body's skin, in gas outside its port, in the wall past its cannula, tissue left in a shaft after OrganGive, cannula showing under 10 mm | `lap_tool_check.csv`, "Tool probe total" |
| `LapSurfaceProbe` | started with the tool probe | Drawn surfaces at the end of the frame: shaft or cannula capsules inside soft drawn triangles, soft drawn vertices inside static organs or behind the lining deeper than their material point lay as built (kept by rest place), counted over 3 mm | `lap_surface_check.csv`, "Surface probe total" |
| `LapJumpProbe` | started with the tool probe | Drawn jumps (motion change over 100 mm/s and 2 mm, or drawn faster than 250 mm/s), soft bodies switched on or off in view | `lap_jump_check.csv` (kind "drawn" rows are visible jumps), "Jump probe total" |
| `GallbladderCensus` | `-surgeo-gb-census` | GB inverted volume elements (not slivers) and longest edge extension, once a second and per step | "Gall bladder census" lines |
| `StretchTrace` (+ Pre, Post, LateStart, LateEnd) | `-surgeo-trace-stretch` | Which writer stretched a body's edges | logs |
| Particle and owner traces | `-surgeo-lap-particle-trace Body:index`, `-surgeo-owner-log` | One particle's holds and moves; which component owns each hold | logs |
| `ClipAudit` | `-surgeo-clip-audit [DIR]`, `-every`, `-no-soft` | Any scene, no procedure knowledge, independent of the solver's fields: copies what is drawn every few frames and checks on workers: soft vertex inside an anatomy mesh (winding number) against zero and against its first look, behind the lining, inside another closed soft body, through another soft surface, in a tool, anatomy in a shaft, drawn jumps, tissue health, frame time | `clip_audit.csv` (capped 3,000 rows a step), `clip_audit.json` (per step counts) |
| `AnatomyFieldBaker` | `-surgeo-anatomy-bake DIR [-surgeo-anatomy-bake-cell m]` | Bakes per part fields for `BakedAnatomy` and the offline planner | field files |
| Fuzz | `-surgeo-fuzz SEED` | Random instrument motion after the case's working steps start | audited like the script |

Gates:

* `C:\Users\jeffr\SurgeoTest\lap_gate.ps1 TAG` (reads `lsteps_TAG.log`, or `$env:LAP_GATE_LOG`): PASS only when the run finished; no shaft or cannula in a soft body's drawn surface; no soft body drawn inside a static organ or behind the lining by more than 3 mm past as built; jaws at most 3 mm in tissue they do not hold; no organ or lining left in a shaft over 3 mm; no instrument in the cavity outside a port or in the wall past its cannula; 0 drawn jumps and 0 shown or hidden in view; GB census never over 5 mm stretch past rest or 100 inverted non sliver elements (`LAP_GATE_NOCENSUS=1` skips); in a perf log, no step's median frame over 33.3 ms. Writes `lap_gate_TAG.txt`, exit 0 or 1.
* `Tools/ClipAudit/clip_gate.py RUN.json [BASE.json ...]`: against zero (the goal) or no worse than baselines per step, allowing max(`--noise-abs`, `--noise-rel` x baseline), step frame median up to 1.25 x baseline, run median and p99 up to 1.05 x. Counts: `in_organ_new`, `behind_lining_new`, `soft_in_soft_new`, `soft_through_soft`, `soft_in_tool`, `anatomy_in_tool`, `jumps`, `organ_push_frames_over_10mm`; goal only: `in_organ`, `behind_lining`, `soft_in_soft`. Baselines moved over time (cb2, bf1, ns1, sc5); compare only within one branch lineage.
* `lap_compare.py LOG_A LOG_B` (per step ms, drawn jumps, probe counts, census worst), `tot.py`, `jumps.py`, `cmpcost.py` in `SurgeoTest`.

Run to run noise is large (app step 11 jumps varied 37k to 49k on similar code; behind lining samples differ by tens on identical builds), so judge only large effects or several runs. Runs are not deterministic: blends advance by real frame time, ScopeClearance by real time, background fields swap in when ready. `-surgeo-lap-fixed-frame-time` and `-surgeo-lap-field-deterministic` (with `-surgeo-lap-burst-gather`) make checks repeatable through step 3; even then runs diverge at step 4.

## 17. Performance tooling and the real time budget

* Budget: 33.3 ms a frame (30 fps); 11 ms for VR. Measured on the RTX 4090: GPU 11 to 25 ms at 1080p, the main thread is the bottleneck (30 to 35 ms).
* `FrameCost` (components add their own main thread ms under a name), `FrameCostProbe`/`FrameCostProbeEnd` (span from first Update to last LateUpdate), `PlayerLoopCost` (ms per player loop phase, `-surgeo-perf-phases 1`), `CuttingFrameProfiler`, `CutProfiling` (`-surgeo-cut-profile`). Logs: "Surgeo: frame cost, step N: median ..." lines (median, p95, p99, frames over 33.3, 100 and 250 ms, the longest), a long frame log of up to 200 frames over 250 ms with every loop phase.
* Solver timing: `-surgeo-solver-timeline`, `-surgeo-solver-profile`, `BurstSolverBackend.BenchStamps`/`LastChainMs`, `-surgeo-small-colors` (small solver colours run serially).
* `-surgeo-perf-off TYPE,TYPE` turns listed components off for a checks off run; `-surgeo-perf-loop`; `-surgeo-fixed-fps 30` fixes game time at 1/30 s a frame so wall time per frame is the compute cost; `-surgeo-lap-no-physx` (Physics.simulationMode Script, removed 150 to 320 ms PhysX spikes).
* `lap_perf.ps1 TAG build|nobuild OFFLIST wallsec phases|nophases "flags"` (no recording, `lperf_TAG.log`), `dw_run.ps1 TAG FRAMES "args"` (splat player, no recording; 600 frames is a quick load check). Compare only runs with the same checks on or off, back to back: worker threads are shared with rendering, and other threads' runs on the PC swung medians 38 to 52 ms between hours. Frame times were sometimes quantized to 8.3 or 16.7 ms steps by PC state (vsync); then compare the logged main thread ms instead.
* Where the time went (chole, October, checks off): soft body 14 ms (job wait 10), OrganGive 11, rendering main thread 10, strain limit 5.7, hold guard 4.4, surgeon LateUpdate 3.1, TissueBed 1.9; render thread 20 to 24 ms. Medians went from 92 to 642 ms per step at the start (p1) to 23 to 40 ms (steps 1 to 9) after: Burst strain limit, OrganGive and TissueBed, Burst MeshBlend, contact caches, one 33 ms step a frame, step overlap, in solver fields and step caps replacing the managed layers, background field builds, sliced triangle gathers.
* Freezes (medians hide them): ScopeClearance rebuilds after each blend (fixed to 255 to 290 ms by parallel transforms and reused arrays), field box rebuilds when bodies leave the box (fixed with background ahead builds), PhysX spikes (fixed with no PhysX), field regathers in step 17 (sliced), OrganGive's base builds (made ahead).

## 18. Running it: scripts, outputs, timings, gotchas

Main PC scripts (all in `C:\Users\jeffr\SurgeoTest`):

| Script | What it does | Outputs |
|---|---|---|
| `unity_run.ps1 TAG METHOD args` | Batch Unity on the main tree, at below normal priority; also `tests-play -testFilter Full.Name` | `run_TAG.log`, `run_TAG_done.txt` |
| `lap_chain_jv.ps1 TAG` | Main chole harness: build to `D:\SurgeoBuilds\SurgeoLapChole2`, record with probes, gate | `run_lbTAG.log`, `lvid_TAG.log`, `probe_TAG\*.csv`, `lap_gate_TAG.txt`, `Surgeo_lap_cholecystectomy_TAG.mp4` |
| `lap_video2.ps1` | Record an existing player (does not rebuild) | frames, MP4 |
| `lap_perf.ps1` | Timing run, no recording | `lperf_TAG.log` |
| `lap_look.ps1 TAG wallsec "args"` | 1080p step shots and CPU/GPU medians per step | `look_TAG\`, `llook_TAG.log` |
| `clip_baked.ps1` / `clip_def.ps1 TAG SEED CASES "EXTRA"` | Build, bake, scripted and fuzzed audit runs for app and chole (about 10 min a run, 40 for both cases both modes) | `clip_TAG_CASE[_fuzz]\clip_audit.json` |
| `ct_clip.ps1 TAG SEED [regen]` | CT case: scene, build `SurgeoCtChole`, bake, fuzz, play | as above |
| `lap_splat.ps1 TAG build|player|nobuild "args"` | Splat branch: chole scene (about 26 min), splat materials, player to `D:\SurgeoBuilds\SurgeoLapSplat` (shader variants about 25 min; player only about 2 to 3.5 min), record 1280x720 30 fps with census and probes (about 14 to 15 min), captions (`make_lap_ass.py`), ffmpeg, gate | `run_lss/lsm/lsTAG.log`, `lvid_TAG.log`, `probe_TAG`, `lap_gate_TAG.txt`, MP4, `lap_splat_TAG_done.txt` |
| `dw_build.ps1 TAG`, `dw_run.ps1`, `dw_final.ps1 N`, `dw_chain*.ps1` | DissectWorld player build, no recording runs, final runs with args from `dw_args.txt`, chains waiting on `*_done.txt` | `lperf_TAG.log` |
| `ctsplat_chain.ps1`, `ctbody_chain.ps1` | CT splat organ and CT body runs | `D:\SurgeoBuilds\SurgeoCtSplat`, `SurgeoCtBody` |
| `agent_chain.ps1 TAG BUILD scene|noscene|nobuild "SCENE FLAGS" "RUN FLAGS"` | Planner worktree runs | `clip_agTAG.log`, `clip_agTAG\clip_audit.json` |
| `lsm_run.ps1`, `lsm_solo.ps1`, `lsm_gpu_chain*.ps1` | LSM trials | `D:\SurgeoBuilds\SurgeoLsm` |
| `dx_chain.ps1 TAG [noscene] [novideo]` | Diagnostic laparoscopy | `D:\SurgeoBuilds\SurgeoLapDx` |
| `dissect_lab.ps1 TAG build|nobuild "splat off"` | Organ cutting lab with splats | `Surgeo_dissect_TAG_MODE.mp4` |

Recording: `-surgeo-demo-surgery -surgeo-record DIR -surgeo-record-fps 30 -surgeo-record-size 1280x720` saves every frame as JPG at fixed game time (`Time.captureFramerate`) plus `frames.txt` (step per frame); `-surgeo-step-shots DIR`; `-surgeo-record-screen` records the back buffer (for in game DLSS passes). A recorded run reached step 10 in about 35 minutes in October (steps 10 to 13 at 2 to 5 minutes per game second then); the splat branch records a whole chole in about 15 minutes.

Gotchas collected the hard way:

* One player at a time: a build overwrites the running player's folder. A long run must be started detached (`Invoke-CimMethod Win32_Process -MethodName Create`), not as a child of the remote shell, or a reconnect kills it.
* Stop processes only by exact path or PID (a loose filter once killed the user's Steam helpers).
* Never edit source files while a multi case batch build runs: a change between cases fails with "script class layout is incompatible".
* Edit PC files with `[IO.File]::WriteAllText` (keeps LF); `Set-Content` rewrites the file as CRLF.
* Files copied to the PC from the shared cloud folder can arrive stale: compare MD5 after every copy before launching a run; files over 25 MB must be split.
* `Start-Process -ArgumentList` needs extra args wrapped in embedded quotes. A device call returns after 60 s: poll a `*_done.txt` instead of waiting.
* A Unity batch scene build can crash loading BodyParts3D meshes when the PC is overloaded; rerun.
* `-testFilter` needs the full test name (`Surgeo.Tests.InstrumentPathTests`).
* The gate's frame median rule is meant for perf logs; on a recorded log it always fails.

## 19. Run flag reference

All flags start with `-surgeo-`. Grouped by the file that reads them (from the live source, 231 distinct flags). Defaults and meanings for the important ones are in the sections above.

* Player automation (`SurgeoPlayerAutomation`): `demo-incision`, `demo-limit`, `demo-surgery`, `dump-meshes`, `fixed-fps`, `fixed-step-ms`, `hide`, `normal-scale`, `perf-loop`, `perf-off`, `perf-phases`, `quit`, `record`, `record-fps`, `record-screen`, `record-size`, `screenshot`, `shot-delay`, `step-shots`, `zero-rest-normals`. Also `hud` (ProcedureHud), `view` (DesktopViewController), `keep-window`, `quality`, `layers`.
* Step and solver: `step-overlap`, `step-no-overlap` (SoftBodyManager); `hold-far`, `hold-project`, `hold-stiff`, `lap-field-pair`, `small-colors`, `solver-profile`, `solver-sweep`, `solver-timeline`, `sweep-min-particles`, `sweep-threads`, `sweep-verify` (XPBDSolverJobs); `strain-verify`; soft contact `soft-contact`, `-join-mm`, `-mm`, `-one-way`, `-reach-mm`, `-rearm-mm`, `-share`, `-sheets-yield`; splat contact `splat-contact`, `-last`, `-mm`.
* Lap surgeon base: `agent`, `agent-radius-mm`, `field-lining-tolerance-mm`, `field-organ-tolerance-mm`, `lap-clear-goals`, `lap-field-ahead`, `lap-field-baked`, `lap-field-cavity`, `lap-field-deterministic`, `lap-field-first-ahead`, `lap-field-rebuilt`, `lap-field-workers`, `lap-give-rt-static`, `lap-managed-gather`, `lap-no-bed-surface`, `lap-no-blend-follow`, `lap-no-embed`, `lap-no-field-ahead`, `lap-no-field-last`, `lap-no-give`, `lap-no-guard`, `lap-no-lining-contact`, `lap-no-lining-give`, `lap-no-shaft-colliders`, `lap-no-soft-goals`, `lap-no-static-contact`, `lap-particle-trace`, `lap-short-cannulas`, `lap-static-back-reach`, `lap-static-cluster`, `lap-static-thickness`, `lap-static-triangles`, `lap-straight-paths`, `no-director`, `solver-no-step-cap`, `step-cap-mm`, `step-change-mm`; fuzz `fuzz`, `fuzz-from-step`, `fuzz-seconds`.
* Lap chole surgeon: `gb-census`, `lap-anchor-speed`, `lap-calot-strain-limit`, `lap-fixed-frame-time`, `lap-fixed-step-ms`, `lap-fundus-stays`, `lap-gb-lining-contact`, `lap-gb-local-support`, `lap-gb-local-support-release`, `lap-gb-no-inversion`, `lap-gb-no-strain-limit`, `lap-gb-strain-limit`, `lap-gb-taken-support`, `lap-no-physx`, `lap-physx`, `lap-rigid-bag`, `lap-support-lets-go-at-once`, `lap-tube-contact`, `trace-stretch`.
* Director, probes: `lap-no-sight-give`, `lap-shots`, `lap-state`, `scope` (LapDirector); `lap-tool-check`; `lap-fast-mms`, `lap-jump-mm`, `lap-jump-mms` (LapJumpProbe); `clip-audit`, `clip-audit-every`, `clip-audit-no-soft`; `anatomy-bake`, `anatomy-bake-cell`; `clip-check`, `no-soft-contact`, `no-tool-colliders`, `sweep-out` (ClippingProbe); `owner-log`.
* Endoscopy: `tool-press`, `tool-press-mm`, `tool-press-working` (LapInstrument); `give-core-mm`, `give-reach-mm`, `give-sight-mm`, `organ-trace`, `organ-trace-from`, `organ-trace-vertex` (OrganGive); `clearance-async`.
* Scene build (editor, batch): `lap-case`, `corridors`, `lap-no-front`, `lining-no-deep`, `lining-soft-reach-mm`, `lining-through-soft`, `agent-ports`, `lap-calot-back`, `bp3d-meshes`, `bp3d-root`; desktop build `build-path`, `il2cpp`, `profile-build`, `rebuild-scene`, `scene`, `urp`; render check `build-scene`, `height`, `out`, `rebuild-room`, `width`.
* Splats and DissectWorld: `organ-splats`, `organ-splat-band`, `organ-splat-both`, `organ-splat-size`; `body-splats`, `body-splat-band`, `body-splat-names`, `body-splat-size`, `body-splat-smooth`; `static-splats`, `static-splat-band`, `static-splat-max`, `static-splat-size`, `static-splat-smooth`; `dissect-world` and its `-ae -beta -bodies -body-splat -collide -damp -field-every -fill -fine -fine-iters -gravity -iters -kerf -lining -more -omega -organs -pull -repeat -splat -substeps -vessels`; CT branch `ct-splats` family.
* Rendering and look: `aa`, `dlss`, `no-sss`, `rt`, `rt-skip`, `scope-look`, `scope-look-set`, `exposure`, `light-set`, `material-set`, `sky-exposure`, `volume-set`, `sdf-draw`, `sdf-field`, `sdf-max-off`, blood `blood-look`, `blood-set`, `instrument-blood-set`, `stains-set`.
* Volumetric organs and cutting labs: `gpu-deformation`, `reference-mesh-upload`, `reference-deformation`, `budget-cut-publication`, `cut-profile`, `managed-cut-kernels`, `reference-displacement-bounds`, `reference-index-cache`, `reference-range-allocation`, `background-cutting`, `managed-solver`, `profile-minimal-diagnostics`, `serial-constraints`, `sync-cutting`, `vsync`; open appendectomy `close-view`, `surgeon-set`.
* LSM branch only: `lsm NAMES`, `lsm-particles`, `-iters`, `-rounds`, `-ae`, `-beta`, `-ac`, `-substeps`, `-ghost`, `lsm-bench`, `lsm-gpu`, `lsm-gpu-wait`, `lsm-gpu-sync`, `lsm-gpu-repeat`, `lsm-gpu-project`, `lsm-gpu-hold-out`, `lsm-solo`.

Typical splat branch run arguments: `-surgeo-body-splats 0.3 -surgeo-body-splat-size 1.15 -surgeo-body-splat-band 1.6 -surgeo-static-splats 1.0 -surgeo-static-splat-max 4000000 -surgeo-dissect-world 2 -surgeo-dissect-world-fine 4 -surgeo-dissect-world-bodies "Cystic_duct;Cystic_artery;Peritoneum_over_Calot" -surgeo-dissect-world-vessels -surgeo-dissect-world-lining` (current exact set in `dw_args.txt`).

## 20. Tests

* Core NUnit (`Assets/Surgeo/Tests/Core`, 46 files; run with `cd Tools/DotnetTests && dotnet test Tests/Surgeo.Core.Tests.csproj`): 322 tests as of round 17 covering analysis, repair, simplification, subdivision, generation, binding, XPBD (hanging cloth, ground contact, friction, volume, tearing, attachments, rigid fit, shape matching, self collision, determinism, momentum), cutting (plane, sphere, torus, blob, organ shapes, a BodyParts3D GB), layered tissue, hollow and solid organs, wound grips and blades, blood, gap fill, laparoscopy geometry, instrument paths, anatomy fields, inside test, planners.
* Unity EditMode (`Tests/Editor`, 23 tests) and PlayMode (`Tests/Runtime`, 388 of 391 passing in round 17: drop, cut, Burst vs managed agreement, grabbing, laparoscopy tools on a tube, tissue bed, mesh blend, scope clearance, organ give, hold target job, baked anatomy).
* `Tools/DotnetTests/Bench` stability benchmark (13 presets x 5 shapes x 3 qualities x 2 heights); `Tools/DotnetTests/Cli` (physicalize, drop and cut any OBJ without Unity); `Tools/CuttingValidation`.

## 21. Design rules and lessons learned

1. One boss per particle. Most stretching and clipping came from two rules asking for two places for the same particle every frame (a grasp vs the lining contact, a bed vs a boundary). Every position change should happen inside the solver's substep, with collision last.
2. Collision rules belong inside the solver, not in managed layers after the step. Each after step fix up added for one bug fought the physics and cost frame time (330 ms at worst). Moving them into Burst jobs, then deleting them, made runs both cleaner and faster.
3. Contact between separately solved bodies does not hold: what one body's contact fixes, the other's anchors undo on the next step. Bodies that touch must be in one solver (the reason for DissectWorld).
4. "Static" anatomy is never static (blends, gives, dents), so any field of it goes stale; either bake per part fields in rest space and read them where the part is drawn, or simulate the organs.
5. Measure what is drawn, not what is simulated, and measure it with code that is independent of the fix (`ClipAudit`), against zero as well as against "as built".
6. Judge changes back to back against a control, with several runs; the PC is shared and runs are not deterministic.
7. Real time is a hard requirement: report frame cost (median and the long frames) with every gate result.
8. Never call `Vector3.normalized` on a raw cross product: it returns zero under 1e-5 (any triangle under about 5 mm^2), which silently zeroes normals, sides and pushes. Divide by `magnitude` after a `sqrMagnitude > 1e-20` check.
9. HLSL: `q < 4 ? a[q] : b[q-4]` fails as out of bounds; unpack to arrays. A diagonal regulariser on shape matching moments shrinks bodies at rest; use a pseudo inverse.
10. Bit flags in packed GPU words clash easily; review them before a run.
11. Build anatomy clear of other anatomy (tissue built 12 mm behind the lining emerges through it) and push soft structures toward the camera past the lining at build time.
12. A sheet cut while stretched gives saw toothed edges; limit its strain. A cut on the rest shape gives one clean incision.
13. Thin tissue needs particles finer than its thickness; at 2 mm, a 1 mm artery is a chain of single particles and tears in particle sized steps.
14. When the user names a reference method, port all of it (solver, collision, drawing, cutting) before reporting; partial ports read as skipping steps. Build in one pass, check with compile and a short start, then few full runs.

## 22. Dead ends (tried and dropped)

| Idea | Result |
|---|---|
| Lattice shape matching backend instead of XPBD (CPU, GPU, many settings) | Distortion at rest, lining gates fail by 5 to 50 %; XPBD kept |
| Finer LSM lattice | Worse (rest strain p99 119 % at 0.96 mm, 303 % at 0.44 mm) |
| Lattice field push spread to neighbours in XPBD | App drawn jumps 3x after cuts |
| Soft contact two way, one way, held stays, inside substeps, coupled lockstep, front | Through counts 1.5x to 3.3x worse or no change, up to 2x slower |
| Lining deep open over vessels | Bare vein shards through ragged holes |
| Broad OrganGive push, camera sight cap, clear goal search | Worse everywhere, plus 9 ms a frame |
| Tool press (draw tools back) on by default | Chole behind lining tripled |
| Organ corridors by default | Behind lining 5x; now opt in |
| Draw only Taubin smoothing of Calot strips | Teeth stayed, renderer 1.2 to 4.1 ms |
| Straightening the cut path in rest space | No help |
| Active set strain limit | Equal results, slower in heavy steps |
| Async clearance build | Fewer freezes but more behind lining |
| Video Gaussians (Deform3DGS on CholecSeg8k) for materials | View dependence 1 %, wetness baked in; no usable materials |
| Surfel splats vs mesh from the same SDF (v2 phase 1) | Mesh won on look; then the user asked for meshless organs anyway |
| Inside fill splats in DissectWorld | Glittering discs where organs overlap |

## 23. Open problems (2026-11-11)

* DissectWorld: jitter of the cut thin tissues; cut fragments that free fall (look at the lining field deep skip, grid bounds, a rest distance cap); hollow look (splats only on surfaces); 55,000 particles in over full cells after the tilt; grasps still through old hold points (not particle contacts); lining drawn as its mesh; cut sweeps 70 to 110 ms a batch on the main thread; step 15 freezes; GB stretch gate fails in steps 11 to 18.
* CT splat body onto the DissectWorld solver.
* The agent's generic task runner (paused), port sites from AccessPlanner, retraction when every port is blocked.
* Settle as built overlaps at import (no rest rebuild API yet), so "zero is zero" instead of "no deeper than as built".
* The look: too yellow and saturated, few wet glints, simple instrument shapes, smoke blobs, plain bag.
* A dark wedge at the right edge of the scope view (seen in sp6 frame 2115).
* Never run on a headset; VR budget (11 ms) not attempted.

## 24. What is in the project's shared files (`/mnt/project-files/`)

| Folder | Contents |
|---|---|
| `knowledge/claude/` | `surgeo-progress.md` (rounds 3 to 17, Sept to Oct 2026), cutting evaluation and real time cutting notes, no clipping rounds 18 to 22 |
| `design/` | `general-collision-design.md` (the five plus one in solver rules), `stage/` (a large code snapshot of the October collision work: solver jobs, fields, OrganGive, LapSurgeonBase, ClipAudit, tests, clip_gate.py), `stage-ct/`, `v2/surgeo-v2-volumetric-plan.md`, `steps14-15/` (frames, videos) |
| `dissect/` | `unity/Assets` (local master of DissectWorld and splat files), `scripts/lap_splat.ps1`, `videos/` (dw4, dw9, dw18), frames, meshes |
| `ctsplat/` | CT to splat tools, body case files, Unity sources and volumes, images, chain scripts, two chole videos |
| `agent/` | Planner sources, tests, offline CLI and results |
| `lsm/` | LSM branch sources, GPU trial, scripts, videos |
| `v2splat/`, `vid2mat/`, `look-match/`, `endoscope-look/`, `jagged/`, `dx/`, `instasurg-review/` | Results and tools of those threads (each has a RESULTS or review doc) |
| `surgeo/` | An early chole video (m17v) |

Repository docs (`Docs/` in the repo): `ArchitectureOverview.md`, `CoreConventions.md`, `UnityLayerContracts.md` (component APIs), `Laparoscopy.md` (60 KB, how every laparoscopy part works, with verification rounds), `FullBodySurgery.md` (open appendectomy, blood, look, DLSS), `OrganCutting.md`, `GallbladderOneBoss.md`, `Rendering.md`, `RayTracingHDRP.md`, `BodyParts3D.md`, `MaterialPresets.md` (moduli with sources), `RealtimeCutting*.md`, `SkinnedMeshSupport.md`, `QuestBuildChecklist.md`. Some still describe the deleted managed layers (`LapStaticBoundary`, `LapHoldGuard`, `LapStrainLimit`).

## 25. Data and licences

* BodyParts3D 4.0, The Database Center for Life Science (README says CC BY 4.0, OBJ headers say CC BY-SA 2.1 JP: a mismatch).
* CT case s1086 segmented with TotalSegmentator (117 labels).
* Endoscapes2023 (CC BY-NC-SA 4.0, research only), CholecSeg8k (Kaggle), Cholec80 (by request).
* Dissectible Anatomy code has no licence file; Visible Human data from its public release.
* Papers the code follows: XPBD (Macklin, Mueller, Chentanez 2016), PBD (Mueller 2007), shape matching (Mueller 2005), isosurface stuffing (Labelle and Shewchuk 2007), virtual node algorithm (Molino 2004, Sifakis 2007), longest edge refinement (Rivara 1984), quadric simplification (Garland and Heckbert 1997), Dissectible Anatomy (McGraw and Myers 2026), material moduli in `Docs/MaterialPresets.md`.

## Appendix A. File by file map of the repository (branch dissectible-splats, 2026-11-11)

Generated from the worktree C:\Users\jeffr\SurgeoTest\Surgeo-dissect (commit 5a3c6206 plus uncommitted DissectWorld work). Size in KB; types are the first ones declared in the file; the note is the first line of its summary comment (cut at about 150 characters). `Assets/Surgeo/Generated` is left out.

### `Assets/Surgeo/Core/`

| File | KB | Main types | What it is |
|---|---|---|---|
| `CutProfiling.cs` | 2.8 | CutPhase, CutCounter, CutProfiling |  |

### `Assets/Surgeo/Core/DeformablePhysics/Binding/`

| File | KB | Main types | What it is |
|---|---|---|---|
| `RenderBindingData.cs` | 1.9 | BindingKind, RenderBindingEntry, RenderBindingData |  |
| `RenderMeshBinder.cs` | 22.2 | RenderMeshBinder | Binds render vertices to the simulation geometry once (build time) and applies particle motion to them |

### `Assets/Surgeo/Core/DeformablePhysics/Collision/`

| File | KB | Main types | What it is |
|---|---|---|---|
| `CollisionShape.cs` | 6.3 | CollisionShapeType, CollisionShape, ContactRecord |  |
| `CollisionSolverCore.cs` | 7.8 | CollisionSolverCore | Particle versus `CollisionShape` response for one soft body, called once per substep by the solver. |
| `SelfCollision.cs` | 4.9 | SelfCollision | Particle versus particle repulsion inside one soft body. Two particles closer than 2 * r are pushed apart to |
| `ShapeQueries.cs` | 6.6 | ShapeQueries | Point (with radius) against `CollisionShape` queries. Burst compatible: structs, floats and out |

### `Assets/Surgeo/Core/DeformablePhysics/Constraints/`

| File | KB | Main types | What it is |
|---|---|---|---|
| `ConstraintData.cs` | 7.5 | DistanceConstraintData, BendingConstraintData, VolumeConstraintData |  |
| `ConstraintKernels.cs` | 14.6 | ConstraintKernels | XPBD constraint projections (Macklin, Muller, Chentanez 2016). Every kernel takes positions by ref, |
| `RigidFit.cs` | 5.3 | RigidFit | The best rigid move (turn and shift) that takes the rest positions of a set of particles to where they are now: |
| `ShapeMatching.cs` | 7.5 | ShapeMatching | Shape matching clusters (Muller et al. 2005). For a cluster with particles p_i, rest positions q_i and masses m_i: |

### `Assets/Surgeo/Core/DeformablePhysics/Core/`

| File | KB | Main types | What it is |
|---|---|---|---|
| `BuildSettings.cs` | 11.5 | BuildSettings, BuildMessage, BuildReport | Everything the automatic physicalization pipeline needs to know. Presets set sensible values; |
| `DynamicArray.cs` | 2.8 | DynamicArray | Growable array with direct access to the backing store (so Burst jobs and native copies can read |
| `Enums.cs` | 3.5 | SimulationMode, ResolutionPreset, QualityPreset |  |
| `MaterialPresetData.cs` | 13.2 | MaterialPresetData | Physical material description. The same geometry behaves differently depending only on these numbers. |
| `SoftBodyAssetData.cs` | 5.0 | SoftBodyAssetData | Everything generated by the physicalization pipeline for one model. Pure data, engine independent, |
| `SoftBodyAssetSerializer.cs` | 25.7 | SoftBodyAssetSerializer | Binary round trip of a `SoftBodyAssetData`. The Unity layer stores the blob inside a ScriptableObject |
| `SoftBodyState.cs` | 22.5 | SoftBodyState | Mutable runtime state of one soft body: particle arrays, constraint lists and the simulation surface |

### `Assets/Surgeo/Core/DeformablePhysics/Cutting/`

| File | KB | Main types | What it is |
|---|---|---|---|
| `BladeIntersectionDetector.cs` | 21.2 | TriangleCut, BladeIntersectionDetector, CutPathNode | Where the swept blade quad crosses one surface triangle: the segment P0 P1. Edge0 / Edge1 say which edge of the |
| `BladeSweep.cs` | 4.4 | BladeSweep | The cutting edge of a blade over one step, in the soft body's simulation space: the segment Base to Tip at the |
| `CutBoundary.cs` | 3.9 | CutBoundary | One side of a new incision: the particles along it in path order. Side 0 holds the original path particles, |
| `CutResult.cs` | 3.6 | CutResult | What one call of `SurfaceCutter.Cut` did. Reusable: the cutter clears it at the start of every call, |
| `CutSettings.cs` | 3.3 | CutSettings | Knobs for `SurfaceCutter`, `VolumeCutter` and `RenderMeshCutter`. |
| `RenderMeshCutter.cs` | 27.4 | RenderMeshState, RenderMeshCutter | Growable copy of a bound render mesh that cutting edits in place: vertex attributes as dynamic arrays, an editable |
| `SurfaceCutter.cs` | 35.0 | SurfaceCutter, CutConstraintOps | Cuts the simulation surface of a `SoftBodyState` along a `BladeSweep`: |
| `TearProcessor.cs` | 7.5 | TearProcessor | Turns torn structural constraints (the solver appends their indices to SoftBodyState.TornThisStep and removes |
| `VolumeCutter.cs` | 6.1 | VolumeCutter | Interior part of a cut on a volume body: removes the Lattice, Shear and SurfaceToInterior distance constraints and |

### `Assets/Surgeo/Core/DeformablePhysics/Generation/`

| File | KB | Main types | What it is |
|---|---|---|---|
| `CollisionProxyGenerator.cs` | 5.3 | CollisionProxyGenerator | Builds `SoftBodyAssetData.CollisionProxyTriangles`: a coarse subset of the simulation surface |
| `MassCalculator.cs` | 4.5 | MassCalculator | Lumped mass helpers shared by the surface and volume generators. Masses are in kilograms and are |
| `ShapeMatchClusterGenerator.cs` | 6.1 | ShapeMatchClusterGenerator | Builds overlapping shape matching clusters for volume bodies from a regular grid of blocks over the rest bounds. |

### `Assets/Surgeo/Core/DeformablePhysics/Spatial/`

| File | KB | Main types | What it is |
|---|---|---|---|
| `SpatialHash.cs` | 8.5 | SpatialHash | Uniform grid hash for points and for axis aligned boxes (triangles). Rebuilt in O(n) with no |
| `TriangleBVH.cs` | 13.5 | TriangleBVH, Node, StackPool | Binary bounding volume hierarchy over triangles. Built once (median split on the longest axis), |

### `Assets/Surgeo/Core/DeformablePhysics/Topology/`

| File | KB | Main types | What it is |
|---|---|---|---|
| `LocalTopologyEditor.cs` | 14.3 | LocalTopologyEditor | Local edits on a `TopologyMesh` used by cutting and tearing, for the simulation surface (vertices are |
| `TopologyMesh.cs` | 20.9 | EdgeKeyComparer, TopologyMesh | Hash for packed edge keys. long.GetHashCode xors the two halves, so edges between nearby vertex indices |

### `Assets/Surgeo/Core/DeformablePhysics/XPBD/`

| File | KB | Main types | What it is |
|---|---|---|---|
| `DeformationDamping.cs` | 5.5 | DeformationDamping | Damps deformation without damping rigid motion (Muller et al. 2007, "Position Based Dynamics", section 3.5): |
| `SolverSettings.cs` | 4.5 | SolverSettings | Per body solver configuration. Substeps and Iterations are independent: on Quest the recommended |
| `TearDetector.cs` | 2.8 | TearDetector | End of step tearing, shared by the managed solver and the Burst backend so both tear exactly the same constraints. |
| `XPBDSolverCore.cs` | 19.5 | XPBDSolverCore | XPBD time stepper for one `SoftBodyState` (Macklin, Muller, Chentanez 2016 with substepping after |

### `Assets/Surgeo/Core/Geometry/`

| File | KB | Main types | What it is |
|---|---|---|---|
| `AnatomyField.cs` | 14.9 | AnatomyField | One anatomy part's signed distance field, baked once in the part's own mesh space (its rest shape), never built |
| `InstrumentMeshes.cs` | 9.2 | InstrumentMeshes | Shapes of laparoscopic instruments and ports, built along +Z (the shaft axis, towards the tip), metres: |
| `MeshData.cs` | 13.0 | SubMeshRange, MeshData |  |
| `MeshInsideTest.cs` | 18.6 | MeshInsideTest | Which side of a triangle mesh a point is on, and how far it is from the mesh, for meshes that need not be closed: |
| `MeshRegionExtractor.cs` | 7.9 | MeshRegionExtractor | Cuts a region out of a large mesh by geometry alone: a triangle belongs to the region when its centroid lies |
| `MeshSubdivision.cs` | 4.2 | MeshSubdivision | Flat midpoint subdivision: every triangle becomes four, with one new vertex in the middle of each edge (shared |
| `ProceduralMeshes.cs` | 21.0 | ProceduralMeshes | Test and validation shapes. The same pipeline must process every one of these plus real scans. |

### `Assets/Surgeo/Core/IO/`

| File | KB | Main types | What it is |
|---|---|---|---|
| `ObjIO.cs` | 8.5 | ObjIO | Minimal Wavefront OBJ reader/writer. Used by the command line tool, tests and runtime loading of |

### `Assets/Surgeo/Core/Math/`

| File | KB | Main types | What it is |
|---|---|---|---|
| `Mat3.cs` | 12.4 | Mat3, Quat, Pose3 |  |
| `MathUtil.cs` | 11.4 | MathUtil |  |
| `Vec3.cs` | 11.6 | Vec3, Vec2, Vec3i | Plain 3 component float vector. Blittable, no engine dependency, Burst compatible. |

### `Assets/Surgeo/Core/ModelProcessing/Analysis/`

| File | KB | Main types | What it is |
|---|---|---|---|
| `MeshAnalysisReport.cs` | 7.5 | MeshAnalysisReport | What `SoftBodyMeshAnalyzer` found out about a mesh. Topology statistics are computed on the |
| `ProcessingUtil.cs` | 9.9 | ProcessingUtil, TopologyBuild | Helpers shared by the analysis, repair, simplification and validation stages. |
| `SoftBodyMeshAnalyzer.cs` | 19.3 | SoftBodyMeshAnalyzer, Options | Inspects a mesh and decides what kind of thing it is (open surface, thin shell, solid, ...) and how it should be |

### `Assets/Surgeo/Core/ModelProcessing/Repair/`

| File | KB | Main types | What it is |
|---|---|---|---|
| `SoftBodyMeshRepair.cs` | 40.6 | SoftBodyMeshRepair | Turns an arbitrary triangle mesh into the cleanest surface it can: welded, without degenerate or duplicate |

### `Assets/Surgeo/Core/ModelProcessing/Simplification/`

| File | KB | Main types | What it is |
|---|---|---|---|
| `MeshSimplifier.cs` | 29.1 | MeshSimplifier, Quadric, Candidate | Quadric error metric edge collapse (Garland and Heckbert 1997) with a binary heap of candidate collapses. |
| `SimplifyOptions.cs` | 1.9 | SimplifyOptions |  |

### `Assets/Surgeo/Core/ModelProcessing/SurfaceGeneration/`

| File | KB | Main types | What it is |
|---|---|---|---|
| `SimulationMeshGenerator.cs` | 14.8 | SimulationMeshGenerator | Turns a simulation surface mesh (already repaired and simplified) into surface particles and surface |

### `Assets/Surgeo/Core/ModelProcessing/Validation/`

| File | KB | Main types | What it is |
|---|---|---|---|
| `MeshValidator.cs` | 8.0 | MeshValidator | Turns an analysis into a list of human readable issues, each tagged with the repair step that fixes it. |
| `ValidationResult.cs` | 3.7 | ValidationCode, ValidationIssue, ValidationResult |  |

### `Assets/Surgeo/Core/ModelProcessing/VolumeGeneration/`

| File | KB | Main types | What it is |
|---|---|---|---|
| `CavityGrid.cs` | 13.1 | CavityGrid, Organ | Which side of the tissue a point is on in a gas filled abdomen, in voxels: the surfaces (the lining of the cavity |
| `CavityLining.cs` | 33.3 | CavityLiningSettings, CavityLiningResult, CavityLining |  |
| `GapFill.cs` | 20.8 | GapFill, LineBuffers | Voxel tools to fill the gaps between parts of an anatomy that has no connective tissue between them (the |
| `MeshVoxels.cs` | 9.5 | VoxelSpace, MeshVoxels | A box of voxels: nx by ny by nz cubes of side Voxel from Origin. Index (x * ny + y) * nz + z, as `GapFill`; |
| `VolumeGenerator.cs` | 18.1 | VolumeGenerator | Volume mode generation: surface particles and constraints from `SimulationMeshGenerator`, then an |
| `Voxelizer.cs` | 8.4 | VoxelGrid, Voxelizer | Uniform voxel grid over a closed (or nearly closed) surface. Occupancy marks cells whose centre is inside |

### `Assets/Surgeo/Core/Pipeline/`

| File | KB | Main types | What it is |
|---|---|---|---|
| `SoftBodyBuildPipeline.cs` | 12.5 | SoftBodyBuildPipeline | The automatic physicalization pipeline. One call turns an arbitrary mesh into a simulation asset: |

### `Assets/Surgeo/Core/Tissue/`

| File | KB | Main types | What it is |
|---|---|---|---|
| `AccessPlanner.cs` | 18.1 | AccessTask, AccessPort, AccessOption |  |
| `BiliaryTree.cs` | 6.2 | BiliaryTree, Line | The gall bladder and its duct as one hollow organ for a cholecystectomy: a single centre line from where the |
| `BloodFilm.cs` | 18.4 | BloodFilm | Blood on the surface of a soft body, for drawing: an amount per particle (about the film depth: 0.1 a thin wet |
| `BloodStainField.cs` | 7.5 | BloodStainField, Kind, Stain | Where blood that left a bleeding surface (`BloodFilm.Drips`) has landed: round stains on other |
| `HollowOrganMesh.cs` | 11.1 | HollowOrganMesh | Outer surfaces for hollow organ walls (`LayeredTissueSpec.Shell`). Anatomy meshes of tubular organs |
| `IncisionGraph.cs` | 3.1 | IncisionRecord, IncisionGraph | One incision in a `LayeredTissueModel`: the path columns in order along the incision, as pairs. |
| `InstrumentPath.cs` | 10.8 | InstrumentPathSettings, InstrumentPathKind, InstrumentPath |  |
| `LayeredTissueModel.cs` | 175.6 | LayeredCutResult, LayeredTissueModel, Run |  |
| `LayeredTissueSpec.cs` | 7.8 | TissueLayerSpec, LayeredTissueSpec |  |
| `MesoSheet.cs` | 3.9 | MesoSheet, Result | A mesentery-like fold (a mesoappendix, a mesentery, a ligament) as an open sheet between a tube organ and the root |
| `OrganCorridors.cs` | 7.5 | OrganCorridors | The ways the instruments and the scope take from their ports to the work, kept clear of the organs that can be moved |
| `OrganSurface.cs` | 7.4 | OrganSurface | A clean closed surface for a solid organ (`SolidTissueModel`). Anatomy meshes (BodyParts3D) are |
| `PivotPathPlanner.cs` | 20.3 | PivotPlanSettings, PivotPlanStats, PivotPathPlanner |  |
| `Pneumoperitoneum.cs` | 3.4 | Pneumoperitoneum | The shape change of the abdominal wall when the abdomen is filled with gas (pneumoperitoneum, 12 to 15 mmHg of |
| `SkinLandmarks.cs` | 6.7 | FrontHeight, OrganSlide | Landmarks on the front of the body surface in the catalog frame (X = patient's left, Y = up, Z = posterior): a |
| `SolidTissueModel.cs` | 95.2 | SolidTissueSpec, SolidCutResult, SolidIncision |  |
| `TissuePatchMesh.cs` | 6.8 | TissuePatchMesh | Surface patches for `LayeredTissueModel`: a rectangular grid in the XZ plane with +Y out of the body, |
| `WoundBladeContact.cs` | 13.4 | BladeShape, WoundBladeContact | The pose and size of a retractor blade in a body's simulation space: a flat plate with a bevelled lower edge. |
| `WoundSpread.cs` | 6.5 | WoundSpread | How far a retractor blade's push on one wound edge reaches into the tissue behind it, driven by where the blade |

### `Assets/Surgeo/Core/Tissue/Volumetric/`

| File | KB | Main types | What it is |
|---|---|---|---|
| `BladeTravelAccumulator.cs` | 1.1 | BladeTravelAccumulator |  |
| `CutWorkerPatch.cs` | 2.6 | CutWorkerPatch, TetEdit, EdgeEdit |  |
| `IsoStuffing.cs` | 20.3 | TetMeshData, IsoStuffing |  |
| `NativeCutGeometry.cs` | 13.6 | CutGeometryKernels, NativeCutGeometry, DisplacementWork |  |
| `RestTetIndex.cs` | 3.5 | RestTetIndex, Branch, CenterComparer |  |
| `SmallHull.cs` | 7.9 | SmallHull | Convex hull of a handful of points (a piece of a tetrahedron: up to four corners and a few cut points), by brute |
| `VirtualNodeMesh.cs` | 61.3 | IVnParticles, VnCopy, ParticleQuad |  |
| `VirtualNodeMeshWorker.cs` | 5.6 | VirtualNodeMesh |  |
| `VolumetricCutWorker.cs` | 10.2 | VolumetricCutWorker, Completion |  |
| `VolumetricOrganModel.cs` | 41.4 | VolumetricOrganSpec, VolumetricCutResult, VolumetricOrganModel |  |
| `VolumetricOrganModelWorker.cs` | 8.0 | VolumetricOrganModel |  |
| `VolumetricOrganRender.cs` | 77.0 | VolumetricOrganRender, Piece, FaceGrid | The drawn surface of a `VolumetricOrganModel`, embedded in the tetrahedron copies: every copy draws the |
| `VolumetricRenderFrame.cs` | 3.2 | VolumetricRenderFrame, VolumetricOrganRender |  |

### `Assets/Surgeo/Editor/BodyParts3D/`

| File | KB | Main types | What it is |
|---|---|---|---|
| `AnatomyOverviewSceneBuilder.cs` | 5.9 | AnatomyOverviewSceneBuilder | Surgeo > BodyParts3D > Create Anatomy Overview Scene: every BodyParts3D part (all 2,234, visual only) with its |
| `BodyPartBrowserWindow.cs` | 9.1 | BodyPartBrowserWindow | Surgeo > BodyParts3D > Part Browser: search the 2,234 BodyParts3D parts by name or FJ id, filter by tissue look |
| `BodyParts3DCatalogBuilder.cs` | 11.7 | BodyParts3DCatalogBuilder | Builds the BodyPartCatalog asset from a BodyParts3D 4.0 folder (default SampleModels/BodyParts3D/BP3D_4.0): |
| `BodyParts3DClassifier.cs` | 10.7 | BodySide, BodyParts3DClassifier, Rule | Gives each BodyParts3D part a tissue look (a Surgeo/Tissue material, see TissueMaterialLibrary.LookNames), a body |
| `BodyParts3DIndex.cs` | 13.2 | BodyPartRecord, BodyParts3DIndex, Header |  |
| `FullBodySurgerySceneBuilder.LapAppendectomy.cs` | 17.2 | FullBodySurgerySceneBuilder, LapAppendectomyCase | The laparoscopic appendectomy: three ports (umbilicus 12 mm for the scope, left lower quadrant 12 mm, |
| `FullBodySurgerySceneBuilder.LapCholecystectomy.cs` | 42.5 | FullBodySurgerySceneBuilder, LapCholecystectomyCase | The laparoscopic cholecystectomy: four ports (umbilicus 12 mm for the scope, epigastric 10 mm, right subcostal |
| `FullBodySurgerySceneBuilder.Laparoscopy.cs` | 82.8 | FullBodySurgerySceneBuilder, LapPortSpec, LapOrganMove | Laparoscopic operations on the full body patient (every BodyParts3D part on the table). What every laparoscopy |
| `FullBodySurgerySceneBuilder.cs` | 135.9 | FullBodySurgerySceneBuilder, Plan | Surgeo > BodyParts3D > Create Full Body Appendectomy Scene: every BodyParts3D part (2,234) with its tissue |
| `LapInstrumentFactory.cs` | 25.2 | LapInstrumentFactory | The laparoscopic instruments and ports, built from shapes of revolution and jaws (`InstrumentMeshes`), |
| `SkinConformer.cs` | 7.2 | SkinConformer | Keeps the parts under the skin. In BodyParts3D some parts reach through the outer skin surface by a few |

### `Assets/Surgeo/Editor/`

| File | KB | Main types | What it is |
|---|---|---|---|
| `MaterialPresetLibrary.cs` | 4.0 | MaterialPresetLibrary | Creates and finds the `SoftBodyMaterialPreset` assets, one per `MaterialPresetData.PresetNames` |
| `PhysicsModelValidatorWindow.cs` | 10.9 | PhysicsModelValidatorWindow | Menu Surgeo/Physics Model Validator: analyses a mesh with `SoftBodyMeshAnalyzer`, lists the |
| `SceneRigBuilder.cs` | 20.1 | SceneRigBuilder | Building blocks shared by the validation and the surgery demo scene builders: an empty scene with light and |
| `SoftBodyBuilderWindow.cs` | 12.2 | SoftBodyBuildRequest, SoftBodyBuilderWindow |  |
| `SoftBodyImporter.cs` | 10.4 | SoftBodyImportSettings, SoftBodyImporter | Settings of a ".surgeo.json" sidecar (next to a model: "liver.obj" + "liver.surgeo.json" or "liver.obj.surgeo.json"). |
| `SoftBodyObjectEditor.cs` | 9.1 | SoftBodyObjectEditor | Inspector for `SoftBodyObject`: the serialized fields grouped under Source, Material, Cutting, |
| `SurgeoEditorUtil.cs` | 14.7 | SurgeoEditorUtil | Helpers shared by the inspector, the builder window, the validator, the importer and the scene builders: |
| `SurgeoLayerSetup.cs` | 4.7 | SurgeoLayerSetup | One click project setup (menu Surgeo/Setup Project): adds the layers the physics hands and tools expect, |
| `SurgeoNoteEditor.cs` | 0.7 | SurgeoNoteEditor |  |
| `SurgeryDemoSceneBuilder.cs` | 17.6 | SurgeryDemoSceneBuilder | Menu Surgeo/Create Surgery Demo Scene. Loads the BodyParts3D sample models (Unity imported meshes under Assets |
| `ValidationSceneBuilder.cs` | 8.7 | ValidationSceneBuilder | Menu Surgeo/Create Validation Scene: the 13 validation shapes as generated soft bodies on a table, a ground |

### `Assets/Surgeo/Editor/Rendering/`

| File | KB | Main types | What it is |
|---|---|---|---|
| `BloodStainMaterials.cs` | 3.7 | BloodStainMaterials | The HDRP decal materials that draw blood stains (BloodStainDecals): the splat atlases of BloodSplatTextures saved |
| `EndoscopeSetup.cs` | 8.6 | EndoscopeSetup | Assets of the laparoscope picture (`Surgeo.Runtime.Endoscope`): the black mask ring's material and the |
| `HdrpMaterials.cs` | 28.0 | HdrpMaterials, SurfaceLook | The HDRP versions of the Surgeo materials (SurgeoHdrpSetup). Tissue looks use Surgeo/TissueHDRP (HDRP Lit with |
| `LapDecals.cs` | 5.9 | LapDecals | HDRP decal materials for the laparoscopic port sites: a fresh skin incision (a dark red slit with a thin blood |
| `OperatingRoomBuilder.cs` | 36.6 | OperatingRoomBuilder | The operating room around a table: walls, ceiling with light panels, a wall monitor, two surgical lamps (spot |
| `ProceduralTextures.cs` | 11.1 | ProceduralTextures | Tileable noise for the procedural tissue and room textures. Everything is periodic over the unit square |
| `SurgeoDesktopBuild.cs` | 17.9 | SurgeoDesktopBuild | Windows desktop build set up for DLSS 5 Autopilot. Surgeo has no DLSS of its own (Unity 6000.0 URP has no DLSS), |
| `SurgeoHdrpScene.cs` | 6.2 | SurgeoHdrpScene | Makes a Surgeo scene render on the PC ray tracing path (SurgeoHdrpSetup): HDRP light, camera and probe data, the |
| `SurgeoHdrpSetup.cs` | 17.3 | SurgeoHdrpSetup, ScatterFamily | The PC (RTX) rendering path: the High Definition Render Pipeline with hardware ray tracing (DXR, Direct3D 12) and |
| `SurgeoRenderCheck.cs` | 10.8 | SurgeoRenderCheck | Renders the preset views of a scene (the DesktopViewController views of its main camera) to PNG files, with the |
| `SurgeoRenderingSetup.cs` | 17.1 | SurgeoRenderingSetup | Menu Surgeo/Rendering/Setup Realistic Rendering. Creates (or updates) two Universal Render Pipeline assets and |
| `TissueMaterialLibrary.cs` | 41.6 | TissueMaterialLibrary, TissueLook, TextureKind | The realistic materials: one Surgeo/Tissue material per tissue look (LookNames: the ten base tissues plus hair, |
| `TissueTextureRecipes.cs` | 23.1 | TissueTextureRecipes, TextureSet, Rgb | Procedural, tileable textures for the Surgeo/Tissue shader and the operating room. Plain C# (no UnityEngine): |

### `Assets/Surgeo/Editor/Tissue/`

| File | KB | Main types | What it is |
|---|---|---|---|
| `CuttingLabSceneBuilder.cs` | 12.2 | CuttingLabSceneBuilder | Builds the layered cutting lab scene: a 10 x 8 cm patch of abdominal wall (skin 2.5 mm, fat 18 mm, fascia 1 mm, |
| `DissectSplatMaterials.cs` | 2.9 | DissectSplatMaterials | Writes the alpha tested "splat" twins of the Surgeo/TissueHDRP materials a scene uses |
| `HollowOrganLabSceneBuilder.cs` | 14.9 | HollowOrganLabSceneBuilder | Builds the hollow organ lab scene: an appendix whose wall is a `LayeredTissueBody` with the |
| `OrganCuttingLabSceneBuilder.cs` | 14.4 | OrganCuttingLabSceneBuilder | Builds the organ cutting lab scene: a kidney and a piece of liver (`VolumetricOrganBody`: tetrahedra |
| `SolidOrganLabSceneBuilder.cs` | 13.3 | SolidOrganLabSceneBuilder | Builds the solid organ lab scene: a kidney and a piece of liver (`SolidTissueBody`, surfaces wrapped |

### `Assets/Surgeo/Rendering/HDRP/`

| File | KB | Main types | What it is |
|---|---|---|---|
| `SurgeoBlood.hlsl` | 8.2 |  |  |
| `SurgeoSurface.hlsl` | 14.0 |  |  |
| `SurgeoTissueHDRP.shader` | 82.5 |  |  |
| `SurgeoTissueLitData.hlsl` | 18.0 | LayerTexCoord |  |
| `SurgeoTissueLitProperties.hlsl` | 36.8 |  |  |

### `Assets/Surgeo/Rendering/Shaders/`

| File | KB | Main types | What it is |
|---|---|---|---|
| `SurgeoTissue.shader` | 5.1 |  |  |
| `SurgeoTissueForward.hlsl` | 10.0 | Attributes, Varyings, TissueSample |  |
| `SurgeoTissueInput.hlsl` | 0.9 |  |  |

### `Assets/Surgeo/Resources/Surgeo/`

| File | KB | Main types | What it is |
|---|---|---|---|
| `DissectSplat.compute` | 9.3 | M3, SplatRest, SplatBind |  |
| `DissectWorld.compute` | 31.8 | M3, Shape, Att |  |
| `EndoscopeCameraHead.shader` | 3.1 |  |  |
| `RestFieldSkin.compute` | 3.7 | PointRec |  |
| `VolumetricDeform.compute` | 5.5 | M3 |  |

### `Assets/Surgeo/Runtime/Anatomy/`

| File | KB | Main types | What it is |
|---|---|---|---|
| `AnatomyPart.cs` | 1.0 | AnatomyRole, AnatomyPart |  |
| `BodyPartCatalog.cs` | 6.1 | BodyPartSide, BodyPartEntry, BodyPartCatalog |  |

### `Assets/Surgeo/Runtime/Common/`

| File | KB | Main types | What it is |
|---|---|---|---|
| `CoreConvert.cs` | 7.9 | CoreConvert | Conversions between UnityEngine types and the engine independent Core types. Vec3 and Vector3 share the |

### `Assets/Surgeo/Runtime/DeformablePhysics/Burst/`

| File | KB | Main types | What it is |
|---|---|---|---|
| `BakedAnatomy.cs` | 31.4 | BakedAnatomy, Part, Info | The anatomy's baked fields (`AnatomyField`, one per mesh in its own rest space, signed by winding |
| `NativeSoftBodyBuffers.cs` | 29.3 | NativeSoftBodyBuffers, ColorDistanceJob, ColorVolumeJob | NativeArray mirrors of one `SoftBodyState` for the Burst jobs. Particle arrays (positions, previous |
| `SoftContact.cs` | 27.3 | SoftContactWorld, Topology, ClearJob | Soft against soft in the solver (design Rule 6). Once a step, before any body begins, the surface triangles of every |
| `SplatFieldContact.cs` | 25.0 | SplatFieldContact, SplatFieldJob, SplatGatherJob | Splat contact (the Dissectible Anatomy way: the drawn volume is what collides). A soft body drawn as splats |
| `StaticDistanceField.cs` | 54.2 | StaticDistanceField, Cells, GasBeyondJob | A signed distance field of the static anatomy (the organs and the lining as drawn when it is built), on a grid of |
| `StrainLimitJobs.cs` | 20.5 | StrainLimitJobs, StretchEdge, WorstJob | The strain limit's two projections (LapStrainLimit) as Burst jobs, run on the calling thread (Run): the same |
| `TriangleGather.cs` | 12.5 | TriangleGather, Kept, GatherJob | Burst work for the static fields' triangles, from the main thread: a mesh's chosen triangles at their corners' places |
| `XPBDSolverJobs.cs` | 103.7 | BurstKernels, ContactMassJob, PredictJob | Burst compatible copies of the Core constraint and collision kernels. |

### `Assets/Surgeo/Runtime/DeformablePhysics/`

| File | KB | Main types | What it is |
|---|---|---|---|
| `CuttableObject.cs` | 6.2 | CuttableObject | Makes a `SoftBodyObject` cuttable by surgical tools: gates cuts by tool kind and force, forwards the |
| `CuttingTypes.cs` | 1.7 | SurgicalToolKind, ICuttable, ISoftBodyCutHandler |  |
| `FixedStepSubsteps.cs` | 2.4 | FixedStepSubsteps | A longer fixed step with the soft bodies' substeps raised by the same ratio (rounded up), so no substep is longer than |
| `ISoftBodyShapeProvider.cs` | 0.9 | ISoftBodyShapeProvider | A source of collision shapes for one soft body that are not Unity colliders (for example the surface of another |
| `RuntimeMeshLoader.cs` | 5.0 | RuntimeMeshLoader | Physicalizes a mesh at runtime: creates a GameObject with MeshFilter, MeshRenderer, SoftBodyObject and |
| `SoftBodyAsset.cs` | 3.9 | SoftBodyAsset | ScriptableObject wrapper around a built `SoftBodyAssetData`. The data is stored as one binary blob |
| `SoftBodyCollisionSystem.cs` | 18.5 | SoftBodyCollisionSystem, MeshTriangleCache | Bridge between Unity colliders and the Core collision solver for one body. `Gather` overlaps the |
| `SoftBodyGrabConstraint.cs` | 7.6 | SoftBodyGrabConstraint | A grasp on a soft body: attachment constraints on the particles near a world point, weighted by distance, |
| `SoftBodyManager.cs` | 18.2 | SoftBodyManager, StepOverlapFinish, StepOverlapScripts | Steps every registered `SoftBodyObject` once per FixedUpdate, in a deterministic order |
| `SoftBodyMaterialPreset.cs` | 1.1 | SoftBodyMaterialPreset | A `MaterialPresetData` as an asset so it can be edited in the inspector and shared between objects. |
| `SoftBodyObject.cs` | 44.9 | SoftBodyObject | A mesh that behaves as a soft body. Holds the generation settings, the generated `SoftBodyAsset`, |
| `SoftBodyRenderer.cs` | 14.3 | SoftBodyRenderer | Pushes the deformed render mesh into a UnityEngine.Mesh every step. Owns the scratch arrays (Vec3 sim space |
| `SoftBodySolverBackends.cs` | 2.4 | SoftBodySolverBackend, ISoftBodySolverBackend, ManagedSolverBackend | One solver instance per body. The manager calls `Begin` for every body (the managed backend steps |

### `Assets/Surgeo/Runtime/DeformablePhysics/Debug/`

| File | KB | Main types | What it is |
|---|---|---|---|
| `RuntimeLineDrawer.cs` | 4.0 | ILineSink, RuntimeLineDrawer, Segment |  |
| `SoftBodyDebugDrawer.cs` | 14.6 | SoftBodyDebugDrawer, GizmoSink | Draws the body's internals according to `SoftBodyObject.DebugOptions`: with Gizmos in the editor |
| `SoftBodyDebugOptions.cs` | 4.0 | SoftBodyDebugOptions | Per body debug drawing toggles (SoftBodyObject.DebugOptions). Read by `SoftBodyDebugDrawer` (Gizmos in the editor, GL lines in |

### `Assets/Surgeo/Runtime/Endoscopy/`

| File | KB | Main types | What it is |
|---|---|---|---|
| `Endoscope.cs` | 8.1 | Endoscope | The picture of a laparoscope: the desktop camera moves to the lens at the scope's tip and shows what a |
| `LapInstrument.cs` | 11.9 | LapTool, LapInstrument | A laparoscopic instrument: a long shaft along its local +Z (handle at the origin, the working point Tip at the |
| `MeshBlend.cs` | 10.4 | MeshBlend, Entry, BlendJob | Moves static meshes between two shapes: every entry has the mesh at weight 0 (From) and at weight 1 (To), with the |
| `OrganGive.cs` | 122.9 | OrganGive, Basis, Contact | The static tissue gives way to the laparoscopic instruments: where a shaft (or the jaws) would pass into an organ, |
| `ScopeClearance.cs` | 26.6 | ScopeClearance, Build | How far a point inside the body is from the nearest tissue surface, for keeping the laparoscope's lens clear of |
| `Trocar.cs` | 5.6 | Trocar | A laparoscopic port (trocar): a cannula with a valve head, placed through the abdominal wall. The transform sits |
| `WallDent.cs` | 24.7 | WallDent, IMeshPush, Dent | Dents in static meshes of the abdominal wall where a needle or a trocar presses on it: before the point goes |

### `Assets/Surgeo/Runtime/PhysicalInteraction/Grabbing/`

| File | KB | Main types | What it is |
|---|---|---|---|
| `GrabEvents.cs` | 1.9 | GraspType, GrabReleaseReason, GrabEvents |  |
| `GrabbableRigid.cs` | 1.1 | GrabbableRigid | Optional marker on a rigid object. Rigid bodies without it are still grabbable when they have a non kinematic |
| `GraspDetector.cs` | 14.4 | GraspDetector, RigidCandidate, SoftCandidate | Pure grasp logic for one hand, evaluated every physics step by `PhysicsGrabConstraint`. |
| `PhysicsGrabConstraint.cs` | 12.3 | JointBreakRelay, PhysicsGrabConstraint |  |
| `SoftBodyLookup.cs` | 4.5 | SoftBodyLookup | Scene registry of soft bodies and cuttables for hands and tools (soft bodies have no Unity collider by |

### `Assets/Surgeo/Runtime/PhysicalInteraction/Hands/`

| File | KB | Main types | What it is |
|---|---|---|---|
| `ConfigurableJointMath.cs` | 2.8 | ConfigurableJointMath | The target rotation helper from Unity's ConfigurableJoint examples (SetTargetRotationLocal), split into a pure |
| `HandContactTracker.cs` | 7.7 | HandContactTracker, Contact | Sits on every rigidbody of a physics hand (wrist with its palm box, each phalanx) and keeps the list of |
| `HandVisual.cs` | 6.5 | HandVisual | Optional: draws the physical hand with scaled primitive meshes (a capsule per phalanx, a box for the palm) |
| `PhysicsFinger.cs` | 2.5 | PhysicsFinger | One finger of a `PhysicsHand`: a chain of phalanx rigidbodies connected by ConfigurableJoints whose |
| `PhysicsHand.cs` | 12.2 | PhysicsHand | A physical hand: a wrist rigidbody that follows the tracked wrist with a velocity controller and five finger |
| `PhysicsHandBuilder.cs` | 17.3 | HandLayers, PhysicsHandBuilder |  |
| `PhysicsHandSettings.cs` | 5.1 | PhysicsHandSettings |  |

### `Assets/Surgeo/Runtime/PhysicalInteraction/Tools/`

| File | KB | Main types | What it is |
|---|---|---|---|
| `ForcepsTool.cs` | 12.5 | ForcepsTool | Forceps: two jaw rigidbodies hinged to the handle body. The squeeze of the holding hand (index and thumb curl, |
| `ProbeTool.cs` | 1.4 | ProbeTool |  |
| `ScalpelTool.cs` | 14.8 | ScalpelTool | Scalpel: every physics step builds the world `BladeSweep` from the blade segment (BladeBase to |
| `SurgicalTool.cs` | 5.3 | CollisionRelay, SurgicalTool |  |

### `Assets/Surgeo/Runtime/PhysicalInteraction/Tracking/`

| File | KB | Main types | What it is |
|---|---|---|---|
| `HandTrackingHub.cs` | 4.3 | HandTrackingHub | Picks the first available provider every frame and exposes it as `Current`. Hands and tools read |
| `HandTrackingTypes.cs` | 11.6 | Handedness, FingerId, HandJointId | Joint layout used by every tracking provider. Same order as the OpenXR / Unity XR Hands layout |
| `IHandTrackingProvider.cs` | 0.6 | IHandTrackingProvider | Source of hand tracking samples in world space. Providers copy into the caller's `HandTrackingData` |
| `OpenXRHandTrackingProvider.cs` | 6.7 | OpenXRHandTrackingProvider | Hand tracking through Unity XR Hands (OpenXR hand tracking on Quest). Finds the running XRHandSubsystem, |
| `SimulatedHandLayout.cs` | 5.2 | SimulatedHandLayout | Procedural hand skeleton of an average adult hand. Fills a `HandTrackingData` from a wrist pose and |
| `SimulatedHandTrackingProvider.cs` | 7.7 | SimulatedHandTrackingProvider | Desktop and editor stand in for hand tracking. The right hand follows the mouse on a plane in front of the |

### `Assets/Surgeo/Runtime/Rendering/`

| File | KB | Main types | What it is |
|---|---|---|---|
| `DesktopViewController.cs` | 7.4 | DesktopViewController, View | Flat screen camera for the desktop build (DLSS 5 capture, demos, recordings) when no headset is active. |
| `FrameCost.cs` | 3.5 | FrameCost | Where a frame's main thread time went: components add the milliseconds of their own work under a name (Begin, then |
| `FrameCostProbe.cs` | 1.0 | FrameCostProbe | Adds the main thread's span from the first Update to the last LateUpdate of each frame (the scripts and the |
| `FrameCostProbeEnd.cs` | 0.3 | FrameCostProbeEnd |  |
| `ISurgeoScriptedRun.cs` | 1.0 | ISurgeoScriptedRun | A scene component that can play a scripted procedure on its own (the full body appendectomy's ScriptedSurgeon). |
| `PlayerLoopCost.cs` | 2.5 | PlayerLoopCost, LoopCostMark | Adds the main thread time of each phase of the engine's player loop (Loop: FixedUpdate, Loop: PostLateUpdate, ...) |
| `SurgeoCameraQuality.cs` | 2.6 | SurgeoCameraQuality | Per camera render options that follow the quality tier. Desktop: post processing (tone mapping, bloom) on, |
| `SurgeoDesktopDisplay.cs` | 2.7 | SurgeoDesktopDisplay | Windows player only: starts in a borderless full screen window at the native resolution of its display. Unity |
| `SurgeoHdrpLight.cs` | 2.3 | SurgeoHdrpLight | Keeps a light's intensity at the value the scene builder chose. The number is the URP intensity; on the PC ray |
| `SurgeoInput.cs` | 6.9 | SurgeoKey, SurgeoInput |  |
| `SurgeoPlayerAutomation.cs` | 33.9 | SurgeoPlayerAutomation | Command line automation for builds, used to check a desktop build without anyone at the keyboard: |
| `SurgeoRenderSettings.cs` | 1.0 | SurgeoRenderSettings | Records the render pipeline assets and the post processing profile that Surgeo > Rendering > Setup Realistic |
| `SurgeoRenderingProfile.cs` | 4.5 | SurgeoRenderingProfile, SurgeoCommandLine | Picks the shader quality tier before the first scene loads. Android (Quest) gets the SURGEO_QUALITY_LOW shader |

### `Assets/Surgeo/Runtime/Rendering/HDRP/`

| File | KB | Main types | What it is |
|---|---|---|---|
| `BloodStainDecals.cs` | 8.0 | BloodStainDecals | Draws the stains of a `BloodStains` with HDRP decal projectors: one per stain, centred on it, facing |
| `EndoscopeCameraHeadPass.cs` | 2.0 | EndoscopeCameraHeadPass | The camera head pass of `EndoscopeCameraLook`, after post processing: copies the finished picture and |
| `EndoscopeCameraLook.cs` | 8.5 | EndoscopeCameraLook | What a laparoscope's optics and camera head add to the scope picture, on top of the scope volume |
| `EndoscopeHdrp.cs` | 2.0 | EndoscopeHdrp | HDRP side of the `Endoscope`: in the scope view the camera reads only the volumes on the scope layer |
| `RestFieldDraw.cs` | 31.3 | RestFieldDraw, DrawMode, PointRec | Surgeo v2 phase 1 (draw bake-off, no cutting): draws the gall bladder from a fine rest-space distance field bound |
| `SurgeoHdrpCamera.cs` | 9.2 | SurgeoHdrpCamera, DlssMode | The camera side of the PC ray tracing path (HDRP, see SurgeoHdrpSetup in the editor). It |
| `SurgeoLookOverrides.cs` | 12.2 | SurgeoLookOverrides | Player flags to check variants of the look without a rebuild (PC, HDRP). Each change is logged. |

### `Assets/Surgeo/Runtime/Research/`

| File | KB | Main types | What it is |
|---|---|---|---|
| `ResearchSessionLogger.cs` | 26.4 | ResearchSessionLogger, Record | Records a research session: tracked and physical hand poses (wrist and five tips), hand contacts, grasp |

### `Assets/Surgeo/Runtime/Tissue/`

| File | KB | Main types | What it is |
|---|---|---|---|
| `BloodSplatTextures.cs` | 6.5 | BloodSplatTextures, Look | Textures of blood stains for drawing `BloodStains`: a 2 x 2 atlas of four different splats (sRGB colour, |
| `BloodStains.cs` | 16.1 | BloodStains, ClothSurface, ClothMesh | Where the blood that leaves the bleeding tissue goes (every `TissueBleeding` in the scene): each point's |
| `BurstCutGeometry.cs` | 2.7 | BurstCutGeometry |  |
| `CuttingFrameProfiler.cs` | 8.3 | CuttingFrameProfiler, Row, GpuRow |  |
| `DissectSplatRenderer.cs` | 38.4 | DissectSplatRenderer, SplatRest, SplatBind | Draws a `VolumetricOrganBody` the way the Dissectible Anatomy demo does (McGraw and Myers 2026, |
| `DissectWorld.cs` | 151.4 | DissectWorld, Organ, BodyRef | The organs simulated the Dissectible Anatomy way (McGraw and Myers; github.com/temcgraw/dissectible_anatomy): every |
| `InstrumentBlood.cs` | 6.6 | InstrumentBlood, Part | Blood on an instrument, for drawing. Each part (a renderer with a Surgeo/TissueHDRP material) gets blood from its |
| `LayeredTissueBody.cs` | 15.6 | LayeredTissueBody, WoundRetraction | A cuttable patch of layered tissue (skin, fat, fascia, muscle) in the scene. On Build it extrudes a surface patch |
| `LayeredTissueRenderer.cs` | 16.3 | LayeredTissueRenderer | Draws a `LayeredTissueBody`: the skin on top (submesh 0), the walls of every layer (submesh 1 + layer: |
| `Ligature.cs` | 13.0 | Ligature | A tied loop round a tube of soft tissue (an endoloop round the appendix): the particles of a thin band across the |
| `SheetAnchors.cs` | 14.6 | SheetAnchors, Link | Holds a soft sheet (a mesentery-like fold) where it is fixed and where it meets another body: the particles near |
| `SoftBodySplatRenderer.cs` | 31.8 | SoftBodySplatRenderer, SplatRest, SplatBind | The Dissectible Anatomy way of drawing (see `DissectSplatRenderer`) for an ordinary XPBD soft body |
| `SoftBodySurfaceContact.cs` | 37.5 | SoftBodySurfaceContact, StaticSurface, Topology | Soft body to soft body contact, one way: the particles of this body collide with the surface triangles of other |
| `SolidTissueBody.cs` | 4.4 | SolidTissueBody | A cuttable solid organ (kidney, liver) in the scene: a `SolidTissueModel` (a closed surface with |
| `SolidTissueRenderer.cs` | 10.0 | SolidTissueRenderer | Draws a `SolidTissueBody`: the organ's outer surface (the capsule, submesh 0) and the cut surfaces |
| `StaticSplatRenderer.cs` | 27.2 | StaticSplatRenderer, StaticSplat, Attacher | The Dissectible Anatomy way of drawing (see `DissectSplatRenderer`) for the static organs of a scene |
| `Swab.cs` | 3.0 | Swab | A gauze swab that soaks up the blood it touches: points over its contact face (`Face`, a child whose |
| `TissueBed.cs` | 39.4 | TissueBed, Item, Bind | An organ held in its bed on another organ (the gall bladder in its fossa on the liver): the particles of the body |
| `TissueBleeding.cs` | 30.8 | TissueBleeding, Drop | Bleeding of a `LayeredTissueBody`, for drawing. Every particle on a wound wall (the cut surface of |
| `VolumetricOrganBody.cs` | 7.5 | VolumetricOrganBody | A cuttable solid organ (kidney, liver) in the scene, as a tetrahedral mesh with the virtual node algorithm |
| `VolumetricOrganRenderJobs.cs` | 16.1 | VolumetricOrganRenderJobs, DeformedVertex, StaticVertex | Burst jobs for `VolumetricOrganRenderer`: the same numbers as VolumetricOrganRender.Evaluate (Core), |
| `VolumetricOrganRenderer.cs` | 16.6 | VolumetricOrganRenderer | Draws a `VolumetricOrganBody` through `VolumetricOrganRender`: the organ's outer surface |
| `VolumetricOrganRendererBatched.cs` | 8.7 | VolumetricOrganRenderer |  |
| `VolumetricOrganRendererGpu.cs` | 13.4 | VolumetricOrganRenderer, GpuBindingBoundsJob |  |
| `VolumetricOrganWorker.cs` | 17.6 | VolumetricOrganBody, Command, TraceRow |  |

### `Assets/Surgeo/SurgeryDemo/Audit/`

| File | KB | Main types | What it is |
|---|---|---|---|
| `AnatomyFieldBaker.cs` | 10.1 | AnatomyFieldBaker | The anatomy field bake (player flag -surgeo-anatomy-bake folder [-surgeo-anatomy-bake-cell m]): once the scene is |
| `ClipAudit.cs` | 47.0 | ClipAudit, Tally, SoftDrawn | The clip audit (player flag -surgeo-clip-audit [folder]): what the picture shows passing through what, in any |

### `Assets/Surgeo/SurgeryDemo/Patient/`

| File | KB | Main types | What it is |
|---|---|---|---|
| `AnatomyLayers.cs` | 3.4 | AnatomyLayers, Mode | Shows the full body patient in layers (key L cycles): the surgical view with the drape, the whole skin without |
| `BlendFollow.cs` | 11.2 | BlendFollow | Moves the places where a soft body is held (its rest support, the pinned root of a fold) with the static anatomy |
| `PatientAssembly.cs` | 6.6 | PatientAssembly | The parts of the demo patient in one place: the skin patch (cuttable), the soft organ under it, the rigid rib, |
| `SkinnedSoftBodyDriver.cs` | 6.6 | SkinnedSoftBodyDriver, Pair | Lets an animated (skinned) mesh drive a soft body: a sample of the skinned vertices is bound to the nearest |
| `SoftBodyPieces.cs` | 7.3 | SoftBodyPieces | The separate pieces of a soft body after cuts: particles are in one piece when any constraint joins them |
| `SoftBodyRegionAnchor.cs` | 3.2 | SoftBodyRegionAnchor | Pins the particles of a soft body whose rest position lies inside a sphere (or outside it, with Outside), given |
| `SoftBodyRestSupport.cs` | 18.2 | SoftBodyRestSupport | Holds every particle of a soft body loosely at the place it had when the body started, standing in for the tissue |
| `SoftBodyRimAnchor.cs` | 2.4 | IPatientPartReset, SoftBodyRimAnchor |  |
| `VolumetricOrganSupport.cs` | 6.1 | VolumetricOrganSupport | Holds a `VolumetricOrganBody` loosely where it lies, standing in for the ligaments, vessels and |

### `Assets/Surgeo/SurgeryDemo/Procedures/`

| File | KB | Main types | What it is |
|---|---|---|---|
| `AppendectomyProcedure.cs` | 17.5 | AppendectomyStep, AppendectomyProcedure | Tracks a simplified open appendectomy through what happens to the tissue, not through who did it (the scripted |
| `ClippingProbe.cs` | 48.9 | ClippingProbe, ToolPart, Body | Measures clipping during the scripted appendectomy (player flag -surgeo-clip-check [folder]). Every |
| `CuttingLab.cs` | 25.4 | CuttingLab | The layered cutting lab: a scripted test of the layered tissue on a patch of abdominal wall. Steps (each ends |
| `GallbladderCensus.cs` | 8.3 | GallbladderCensus | Diagnostic (-surgeo-gb-census): the gall bladder's damage and stretch, once a second and at every step, as the soft |
| `HollowOrganLab.cs` | 28.8 | HollowOrganLab | The hollow organ lab: a scripted test of a hollow organ wall (`LayeredTissueSpec.Shell`) on an |
| `LapAppendectomyProcedure.cs` | 2.7 | LapAppendectomyProcedure | The steps of a laparoscopic appendectomy (`LapProcedure`): the appendix exposed (the terminal ileum |
| `LapCholeSurgeon.cs` | 67.5 | LapCholeSurgeon, DecalProjectorFade | Plays a laparoscopic cholecystectomy on the full body patient (`LapSurgeonBase` for the opening, the |
| `LapCholecystectomyProcedure.cs` | 4.3 | LapCholecystectomyProcedure | The steps of a laparoscopic cholecystectomy (`LapProcedure`), from the scene's state: the fundus |
| `LapDirector.cs` | 25.2 | LapDirector, ScopeShot | The laparoscopy scene's state and the scope's views: the abdomen flat or filled with gas, the table tilted for the |
| `LapJumpProbe.cs` | 34.4 | LapJumpProbe, Tally, Drawn | What the picture shows jumping (with the tool probe, player flag -surgeo-lap-tool-check [folder]): |
| `LapProcedure.cs` | 6.6 | LapProcedure | Recognises the steps of a laparoscopic operation from the state of the scene, not from the script. Every |
| `LapSurfaceProbe.cs` | 63.2 | LapSurfaceProbe, Tally, Capsule | What the picture shows passing through what (with the tool probe, player flag -surgeo-lap-tool-check [folder]). |
| `LapSurgeon.cs` | 26.5 | LapSurgeon | Plays a laparoscopic appendectomy on the full body patient (`LapSurgeonBase` for the opening, the |
| `LapSurgeonBase.Fuzz.cs` | 10.4 | LapSurgeonBase, FuzzHand | The fuzz driver (player flag -surgeo-fuzz SEED, with -surgeo-demo-surgery): for any lap case, once the case's own |
| `LapSurgeonBase.cs` | 237.0 | LapSurgeonBase, Hold | What every scripted laparoscopic operation shares: the ports (the camera port at the umbilicus and the working |
| `LapToolProbe.cs` | 18.3 | LapToolProbe, Tally | Measures where the laparoscopic instruments go during the scripted operation (player flag -surgeo-lap-tool-check |
| `OperativeSweep.cs` | 5.7 | OperativeSweep | The space an operation uses: a voxel set (bits) on an axis aligned grid in the patient's catalog frame (the |
| `OrganCuttingLab.cs` | 38.5 | OrganCuttingLab | The organ cutting lab: a scripted test of `VolumetricOrganModel` (tetrahedra, virtual node algorithm) |
| `ProcedureHud.cs` | 3.9 | ProcedureHud | Small on screen panel for the full body appendectomy: the steps the procedure has recognised (ticked in |
| `ScriptedSurgeon.cs` | 108.9 | ScriptedSurgeon, Hold, WallGrip | Plays a simplified open appendectomy on the full body patient with visible instruments: skin incision, the |
| `SolidOrganLab.cs` | 26.3 | SolidOrganLab | The solid organ lab: a scripted test of `SolidTissueModel` on a kidney and a piece of liver (both |
| `StretchTrace.cs` | 10.0 | StretchTrace, Point | Diagnostic (-surgeo-trace-stretch): which writer stretches a soft body's edges. The body's particles are |
| `StretchTraceLateEnd.cs` | 0.5 | StretchTraceLateEnd |  |
| `StretchTraceLateStart.cs` | 0.5 | StretchTraceLateStart |  |
| `StretchTracePost.cs` | 0.9 | StretchTracePost |  |
| `StretchTracePre.cs` | 0.5 | StretchTracePre |  |
| `SurgeryProcedure.cs` | 8.4 | ProcedureStep, SurgeryProcedure | Tracks the demo procedure through events only: an incision on the skin (cut events whose polylines add up to |

### `Assets/Surgeo/SurgeryDemo/`

| File | KB | Main types | What it is |
|---|---|---|---|
| `SurgeoNote.cs` | 0.8 | SurgeoNote | A text note attached to a scene object (controls, what the scene shows, known limitations). The editor draws it |

### `Assets/Surgeo/SurgeryDemo/Tools/`

| File | KB | Main types | What it is |
|---|---|---|---|
| `ToolRack.cs` | 5.6 | ToolRack, Slot | Keeps the instruments available: every registered tool has a rest pose (its anchor transform, or where it was |

### `Assets/Surgeo/Tests/Core/`

| File | KB | Main types | What it is |
|---|---|---|---|
| `AnatomyFieldTests.cs` | 5.2 | AnatomyFieldTests | AnatomyField (the baked per-part field): negative inside and positive outside a sphere whichever way its |
| `BiliaryTreeTests.cs` | 3.3 | BiliaryTreeTests |  |
| `BloodFilmTests.cs` | 16.4 | BloodFilmTests | BloodFilm (the blood drawn on cut tissue): sources bleed and then ooze, blood runs downhill and collects at the |
| `CutProfilingTests.cs` | 3.2 | CutProfilingTests |  |
| `CutSearchTests.cs` | 6.4 | CutSearchTests |  |
| `CutWorkerTests.cs` | 12.2 | CutWorkerTests |  |
| `CuttingPlaneTests.cs` | 18.6 | CuttingPlaneTests |  |
| `CuttingPrimitiveTests.cs` | 16.2 | CuttingPrimitiveTests |  |
| `CuttingShapeTests.cs` | 15.5 | CuttingShapeTests |  |
| `CuttingTearAndRenderTests.cs` | 12.6 | CuttingTearAndRenderTests |  |
| `CuttingTestUtil.cs` | 8.0 | CuttingTestUtil |  |
| `FoundationTests.cs` | 5.0 | FoundationTests |  |
| `GapFillTests.cs` | 4.9 | GapFillTests | GapFill (tissue between the organs): an exact distance transform, a closing that fills narrow gaps between parts |
| `GenerationBindingTests.cs` | 19.1 | GenerationBindingTests |  |
| `GenerationProxyAndMassTests.cs` | 9.0 | GenerationProxyAndMassTests |  |
| `GenerationSurfaceTests.cs` | 17.8 | GenerationSurfaceTests |  |
| `GenerationTestUtil.cs` | 6.8 | GenerationTestUtil |  |
| `GenerationVolumeTests.cs` | 20.3 | GenerationVolumeTests |  |
| `HollowOrganTests.cs` | 29.2 | HollowOrganTests | The layered model as the wall of a hollow organ (LayeredTissueSpec.Shell, a tube of bowel): wall thickness per |
| `InstrumentPathTests.cs` | 12.9 | InstrumentPathTests | The way a laparoscopic instrument goes inside the abdomen (InstrumentPath) and the cavity the clearance knows |
| `LaparoscopyGeometryTests.cs` | 29.8 | LaparoscopyGeometryTests | The geometry of the laparoscopy scene: the nearest-site distance transform, voxels of a mesh, the lining of a |
| `LayeredTissueTests.cs` | 44.2 | LayeredTissueTests | The layered tissue model (skin, fat, fascia, muscle as prisms of tetrahedra under a cuttable surface): build |
| `MeshInsideTestTests.cs` | 5.4 | MeshInsideTestTests | MeshInsideTest (the clip audit's inside test, and the sign of the baked fields to come): the winding number of a |
| `MeshRegionExtractorTests.cs` | 6.5 | MeshRegionExtractorTests | MeshRegionExtractor: only triangles whose centroid lies inside the box survive, the result is compact and keeps |
| `MeshSubdivisionTests.cs` | 6.3 | MeshSubdivisionTests | MeshSubdivision.Midpoint keeps the surface where it was (area, border, winding), shares edge midpoints between |
| `ModelProcessingAnalysisTests.cs` | 9.2 | ModelProcessingAnalysisTests |  |
| `ModelProcessingRepairTests.cs` | 13.6 | ModelProcessingRepairTests |  |
| `ModelProcessingSimplifyTests.cs` | 9.5 | ModelProcessingSimplifyTests |  |
| `ModelProcessingTestUtil.cs` | 4.0 | ModelProcessingTestUtil |  |
| `ModelProcessingValidatorTests.cs` | 7.2 | ModelProcessingValidatorTests |  |
| `NativeCutGeometryTests.cs` | 8.1 | NativeCutGeometryTests |  |
| `OrganCorridorsTests.cs` | 3.4 | OrganCorridorsTests |  |
| `PhysicsBehaviourTests.cs` | 15.8 | PhysicsBehaviourTests | Behaviour found by the stability benchmark (drop tests over every preset, shape and quality level) and kept |
| `RigidFitTests.cs` | 6.5 | RigidFitTests, Hold | RigidFit (the best rigid move of a set of particles from rest) and what SoftBodyRestSupport.FollowShape does with |
| `SerializerTests.cs` | 18.7 | SerializerTests | Round trips built assets through `SoftBodyAssetSerializer` and compares every array element for |
| `ShapeQueryTests.cs` | 2.3 | ShapeQueryTests | The one sided triangle contact (a static organ's or the lining's triangle with its front): a particle in front is |
| `SolidOrganTests.cs` | 10.9 | SolidOrganTests | Solid organs (`SolidTissueModel`): the wrapped organ surface, the internal links, cuts that stop in |
| `SurgicalPlannerTests.cs` | 8.8 | SurgicalPlannerTests | The planning of an instrument's work from the anatomy (PivotPathPlanner: the tip's way over every pose the port |
| `VolumetricAllocationTests.cs` | 2.4 | VolumetricAllocationTests |  |
| `VolumetricOrganTests.cs` | 23.8 | VolumetricOrganTests | Volumetric solid organs (`VolumetricOrganModel`): the tetrahedral mesh from isosurface stuffing, and |
| `WoundBladeContactTests.cs` | 32.3 | WoundBladeContactTests, Wall | Retractor blades in a wound of the layered tissue: the one sided plane contact and the plane hold kernels and |
| `WoundGripTests.cs` | 9.6 | WoundGripTests | Wound edge grips of the layered tissue model as the full body appendectomy uses them: a field with a flat part in |
| `XpbdKernelTests.cs` | 16.4 | XpbdKernelTests |  |
| `XpbdRuntimeTests.cs` | 21.3 | XpbdRuntimeTests | Runtime edits and robustness: tearing, attachments that break, constraint lists that change size between |
| `XpbdSolverTests.cs` | 14.1 | XpbdSolverTests | Whole solver behaviour on procedural bodies: hanging cloth, ground contact and friction, dropped volume body, |
| `XpbdTestUtil.cs` | 5.1 | XpbdTestUtil |  |

### `Assets/Surgeo/Tests/Editor/`

| File | KB | Main types | What it is |
|---|---|---|---|
| `EditorToolTests.cs` | 13.3 | EditorToolTests | EditMode tests of the editor tools. They work in a temporary folder under Assets that is deleted afterwards: |
| `FullBodySurgeryTests.cs` | 8.3 | FullBodySurgeryTests | Geometry of the full body appendectomy scene builder: the supine turn puts the head at +x, the back down and the |
| `TissueLookTests.cs` | 8.6 | TissueLookTests | The look of the operating field: the HDRP surface of the tissue looks (skin dry with pores and furrows, moist |

### `Assets/Surgeo/Tests/Runtime/`

| File | KB | Main types | What it is |
|---|---|---|---|
| `BakedAnatomyTests.cs` | 5.4 | BakedAnatomyTests | BakedAnatomy: a sphere's baked field read where the sphere is drawn now, after it was turned and moved (the rigid |
| `BatchedCutGeometryRuntimeTests.cs` | 12.3 | BatchedCutGeometryRuntimeTests |  |
| `BloodRuntimeTests.cs` | 8.0 | BloodRuntimeTests | PlayMode tests of the drawn blood: an uncut patch stays dry; a cut opens wound walls that bleed (TissueBleeding), |
| `BloodStainRuntimeTests.cs` | 5.0 | BloodStainRuntimeTests | PlayMode tests of where blood that leaves the tissue goes (BloodStains): a drop from the underside of a wall cut |
| `ClippingTests.cs` | 9.3 | ClippingTests | PlayMode tests of the parts that keep tissue from passing through other things in the full body appendectomy: |
| `HandTrackingTests.cs` | 14.3 | HandTrackingTests | Pure math of the hand tracking layer: finger curl, pinch strength, hand scale, the procedural layout, the |
| `HoldTargetJobTests.cs` | 3.9 | HoldTargetJobTests | HoldTargetJob: a hold's target inside a sphere's field is put out of it (Extra past its surface), and one that would |
| `LaparoscopyRuntimeTests.cs` | 37.8 | LaparoscopyRuntimeTests | PlayMode tests of the laparoscopy tissue tools on a small hollow tube (a layered wall swept along a straight line, |
| `LayeredTissueRuntimeTests.cs` | 9.4 | LayeredTissueRuntimeTests | PlayMode tests of the layered tissue in Unity: LayeredTissueBody builds the model and hands it to a |
| `SoftBodyObjectTests.cs` | 11.8 | SoftBodyObjectTests | PlayMode tests of the Unity runtime layer: a generated icosphere dropped on a box collider settles above it with a |
| `SurgeryPartsTests.cs` | 23.3 | SurgeryPartsTests | PlayMode tests of the parts the full body appendectomy is made of: a cut across a sheet leaves two pieces |
| `VolumetricWorkerRuntimeTests.cs` | 8.6 | VolumetricWorkerRuntimeTests |  |

### `Tools/ClipAudit/`

| File | KB | Main types | What it is |
|---|---|---|---|
| `anatomy_bake.ps1` | 1.1 |  |  |
| `clip_autobake.ps1` | 1.7 |  |  |
| `clip_baked.ps1` | 2.4 |  |  |
| `clip_baseline.ps1` | 1.9 |  |  |
| `clip_gate.py` | 5.8 |  |  |
| `clip_run.ps1` | 2.7 |  |  |

### `Tools/CuttingValidation/`

| File | KB | Main types | What it is |
|---|---|---|---|
| `Run.ps1` | 14.9 |  |  |
| `analyze.py` | 3.2 |  |  |
| `evaluate.py` | 11.0 |  |  |
| `test_evaluator.py` | 3.4 | EvaluationTests |  |

### `Tools/DotnetTests/Bench/`

| File | KB | Main types | What it is |
|---|---|---|---|
| `Program.cs` | 8.6 | Program | Stability benchmark. Every combination of material preset, shape, quality level and drop height (2 cm and |

### `Tools/DotnetTests/Cli/`

| File | KB | Main types | What it is |
|---|---|---|---|
| `Program.cs` | 9.2 | Program | Command line runner: physicalizes an OBJ (or a built in validation shape), prints the build report, |

### `Tools/LapScore/`

| File | KB | Main types | What it is |
|---|---|---|---|
| `lapscore.py` | 5.6 |  |  |
| `sheet.py` | 0.8 |  |  |

### `Tools/RestField/`

| File | KB | Main types | What it is |
|---|---|---|---|
| `field.py` | 9.4 | RestField |  |
| `gbmesh.py` | 6.6 | Shell |  |
| `rest_field_bake.py` | 3.9 |  |  |
| `skin.py` | 2.4 |  |  |
