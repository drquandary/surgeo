# Surgeo

Surgeo is an open source Unity 6 framework that turns arbitrary 3D meshes into physically interactive VR objects:
deformable (XPBD soft bodies), cuttable (scalpel incisions that split the simulation surface and the render mesh),
grabbable with physically simulated hands (OpenXR hand tracking on Meta Quest 3 / 3S), and loggable for research.
Nothing in it knows what a liver is: a liver is a mesh with the Liver material preset, a skin patch is a mesh with
the Skin preset in surface mode, a rib is a mesh in rigid mode.

* Engine independent core (`Assets/Surgeo/Core`, pure C#, no UnityEngine): mesh analysis and repair, simplification,
  simulation mesh and volume generation, render binding, the XPBD solver with collisions, tearing, attachments,
  surface and volume cutting. It compiles and is tested with plain .NET as well as inside Unity.
* Unity runtime (`Assets/Surgeo/Runtime`): `SoftBodyObject` (one component per object), a Burst job solver backend,
  the collision bridge to Unity colliders, cutting through `CuttableObject`, grabs, debug drawing, runtime loading.
* Physical interaction (`Assets/Surgeo/Runtime/PhysicalInteraction`): XR Hands provider plus a mouse and keyboard
  stand in, physics hands (rigidbodies and configurable joints), grasp detection, a scalpel, forceps, a probe, and a
  research session logger (CSV and JSON).
* Editor tools (`Assets/Surgeo/Editor`): inspector with Analyze, Validate, Generate, Clear; the Soft Body Builder
  window; the Physics Model Validator with one click repairs; a sidecar driven importer; the validation scene and the
  surgery demo scene builders; project setup.
* Demo (`Assets/Surgeo/SurgeryDemo`): patient assembly, tool rack, a procedure tracker (incision, wound opened,
  foreign object removed) driven by events only, and a skinned mesh driver for animated tissue.

## Status (read this first)

What is verified, and how:

* Core (`Assets/Surgeo/Core`, pure C#): 322 NUnit tests pass with plain .NET 8
  (`Tools/DotnetTests/Tests`). They cover analysis, repair, simplification, mesh subdivision, surface and volume generation,
  render binding, the XPBD solver (hanging cloth, ground contact, friction, volume retention, tearing,
  attachments, held places that follow a body's rigid fit, shape matching, self collision, determinism, momentum and energy, presets that differ) and cutting
  (plane, sphere, torus, blob, organ like shape, a BodyParts3D gallbladder, render mesh cutting, tearing) and the
  layered tissue (build, exact incision paths, depth, continued strokes, deepening, gaping, retraction), the hollow
  organ wall (25 tests), the solid organs (14 tests), the wound grips (3 tests), the blood film and its stains (14
  tests), the retraction by the blades (8 tests), the gap fill between the organs (5 tests) and the laparoscopy geometry
  (the gas filled dome, the bowel slide, the lining of the cavity, its bridges over closed gaps, its smooth cut and
  its edges into the organs, the lining behind moving bodies, the umbilicus, folds, instrument shapes, the gall bladder
  and duct line: 17 tests) and the instruments' ways in it (a move across an organ goes round it, the sides of the
  tissue in the cavity: 4 tests).
* Unity: the project was opened in Unity 6000.0.80f1 (batch mode, Windows) and compiles with 0 errors. The Unity
  Test Runner (7 October 2026) passes 23 of 23 EditMode tests (editor tools) and 388 of 391 PlayMode tests (3 skipped,
  0 failed: the Core tests plus the Runtime tests: drop, cut, grabbing, rigid mode, runtime loader, the parts of the
  full body appendectomy, the layered tissue body, the surface contact and operative sweep of the clipping work, the
  drawn bleeding and where it lands, the laparoscopy clips, loops, tissue bed, mesh blend, a rest hold that follows the body, the scope clearance, an organ that gives way to a shaft, the lining that gives way, the line of sight, the seams, the shaft collider and the cannula's depth, and
  the Burst job backend, which matched the managed solver to 0.16 micrometres after 40 steps). It
  has NOT yet been run with a headset in Play mode or built for a Quest.
* Layered tissue cutting (`Docs/LayeredTissueCutting.md`): a patch of skin, fat, fascia and muscle that a scalpel
  cuts layer by layer, in a test scene. In the desktop build the scripted lab (incision, gaping, deepening,
  retraction, curved incision) gives one incision per stroke, 0 inverted tetrahedra before retraction and 9 of
  32,130 at the end; it ran at a mean frame time of 4.7 ms (213 fps, 1024 x 768 window, RTX 4090), with 0.9 % of
  the frames (cut frames) over 16.7 ms. Under heavy load from other programs (1600 x 900) the mean was 80 to 85 fps
  with the parallel constraint solve and 53 to 54 fps without it.
* Organ cutting (`Docs/OrganCutting.md`): a hollow organ wall (the BodyParts3D appendix as a 2 mm shell) that is
  cut into, opened and transected into two pieces, and solid organs (BodyParts3D kidney and a liver segment as a
  closed surface with internal links) with incisions that stop inside, a wound held open, and cuts through that
  take the kidney pole and the end of the liver off as closed pieces. Both labs ran in the desktop build (hollow
  528 fps mean, solid 330 fps mean, 1600 x 900, RTX 4090) with a valid model after every step.
* Full body appendectomy (`Docs/FullBodySurgery.md`): with the layered abdominal wall, the hollow appendix and the
  volumetric kidney and liver segment, the scripted operation in the HDRP desktop build completes all 8 steps the
  simulation recognises (52 s run; mean frame 27.6 ms with ray tracing, 13.3 ms without; 1600 x 900, RTX 4090).
  Clipping (round 10): a probe in the build counts instrument points inside tissue and particles inside instruments
  or static anatomy every 0.25 s. In the final run every count is 0 (instruments in static anatomy, the wall, the
  appendix, the ileum or each other; tissue in instruments; the appendix or the ileum in the wall or in static
  anatomy), except 1 wall particle in a static vein that runs in the wall; before the round the largest counts were
  1,087 to 2,100 points.
  Blood (round 11): the cut wall and appendix bleed for the picture (a film model on the surface, drawn by the HDRP
  tissue shader); the blood runs down the wound walls, pools at the lower lip and drips off the bottom of the wall,
  and the instruments that touched it are bloody. Same clipping counts; mean frame 29.0 to 31.9 ms in three runs
  (28.7 to 29.7 ms before); the blood step takes 0.3 to 0.55 ms per body per frame.
  Realism (round 12): no clear coat on the tissue (wet film patches with fine ripples instead), skin pores, furrows
  and colour variation, iodine prepped skin, a fenestrated drape with an anaesthesia screen, surgical field lamps,
  and retractor blades that move only the wound edges they touch (they go into the cut, stay in for the wall split
  and follow the edges). White highlight spots on the skin 0 (81 to 256 per picture before); clipping probe 0 in
  every count; mean frame 30.3 to 31.9 ms.
  Round 13: the retractor blades move the wound edges themselves, by contact plus a spread into the tissue behind
  the wall (nothing moves before a blade touches it; the cut opens where a blade goes into it; a lens shaped wound);
  more blood, which also lands where it goes (drops on the organs under the wound, runs off the skin into the drape,
  a gauze swab that blots the incision and soaks it up), and fat filling the gaps between the organs near the field.
  Clipping probe 0 in every count (the blades' contacts look one physics step ahead: the paths place the
  instruments after the step).
* Burst and managed backends: besides the Unity test, a stand in harness runs the Burst job code outside Unity in
  three job orders over 12 scenarios (drops, grabs off a floor, a rolling stiff ball, squeezing, tearing,
  attachments, cutting cloth and solids while simulating); both backends give bitwise identical particles.
* Stability benchmark (`Tools/DotnetTests/Bench`): all 13 presets x 5 shapes (sphere, lumpy blob, organ like shape,
  BodyParts3D kidney, cloth) x 3 quality levels x 2 drop heights, 5 s each (390 drops; the Kidney preset added in round
  8 was run on its own). 309 pass. No run explodes, jitters at rest or loses volume. 72 of the 81 failures are bodies
  still rolling or rocking after 5 s (mostly the lumpy blob); 8 runs tear a few links (mostly the Brain preset, and Foam dropped 20 cm at QuestLow); see Limitations.
* End to end with the CLI: all 13 validation shapes and 6 BodyParts3D models (stomach, right kidney,
  gallbladder, a liver segment, first rib, and the 203,382 triangle whole body skin) go through repair,
  classification, generation, a 2 second drop onto a ground plane, and one cut through the middle that splits the
  body into separate pieces with valid topology.
* Rendering (Unity 6000.0.80f1, RTX 4090, Windows): the realistic rendering setup, the tissue shader (both tiers) and
  the operating room compile and render; batch mode render checks of the surgery demo and validation scenes were
  looked at image by image. The Windows desktop build (105 MB) runs on Direct3D 11 (checked windowed at 1600 x 900
  and as a borderless window at the display's native 2560 x 1440);
  in it a scripted 8 cm incision cut in 16 of 16 blade steps. `dlss5-autopilot.exe <build> --check` reports API DX11,
  route feeder, status ready. Later, for the full body scene, DLSS 5 Autopilot was installed into a copy of the build
  and pictures with and without DLSS 5 were compared (`Docs/FullBodySurgery.md`, DLSS 5 preview).
* Performance: measured only in plain .NET on a desktop CPU without Burst (for example 1.7 ms per 72 Hz step for
  the 2,000 particle skin, 3.0 to 4.8 ms for the organs). Frame rate on a Quest 3 has not been measured.
* Material presets use Young's moduli from the literature where one exists (`Docs/MaterialPresets.md`, with
  sources). The simulated stiffness has not been compared with finite element results or experiments.

## Requirements

* Unity 6000.0 (Unity 6) with the Universal Render Pipeline.
* Packages (already listed in `Packages/manifest.json`): OpenXR 1.13, XR Hands 1.5, XR Management 4.5,
  XR Core Utils 2.5, Input System 1.11, Burst 1.8, Collections 2.5, Mathematics 1.3, Test Framework 1.4,
  glTFast 6.9 (optional, for GLB models).
* Meta Quest 3 or 3S for hand tracking; the editor works without a headset through the simulated hands.
* For the plain .NET tests and the CLI: .NET SDK 8.

## Install

1. Clone the repository and open the folder as a Unity 6 project (URP). Let Unity import the packages.
2. Run **Surgeo > Setup Project**. It adds the `PhysicsHand`, `SurgicalTool` and `SoftBody` layers, sets the fixed
   time step to 1/72 s and raises the physics solver iterations.
3. Run **Surgeo > Create Material Presets** to get the thirteen material preset assets in `Assets/Surgeo/Presets`.
4. Optional: **Surgeo > Create Validation Scene** builds a scene with the 13 test shapes, hands and tools;
   **Surgeo > Create Surgery Demo Scene** builds the demo from the BodyParts3D samples in `SampleModels/BodyParts3D`.

## Realistic rendering and DLSS 5

**Surgeo > Rendering > Setup Realistic Rendering** creates the URP pipeline assets (desktop and Quest), a wet,
subsurface scattering tissue shader with procedural textures for ten tissues, and the operating room materials. The
scene builders add an operating room with surgical lamps, reflections and filmic tone mapping. **Surgeo > Build >
Windows Desktop Build (DLSS 5 ready)** makes a flat screen Windows build set up for DLSS 5 Autopilot's feeder route
(Direct3D 11, no MSAA, borderless window, render scale 100 %). The Quest keeps a lighter tier of the same look. Details,
controls and limits: `Docs/Rendering.md`.

**PC ray tracing (RTX).** **Surgeo > Rendering > Use HDRP Ray Tracing (PC)** switches the desktop half of the project to
HDRP on Direct3D 12: ray traced reflections, global illumination, ambient occlusion and soft shadows, subsurface
scattering diffusion profiles per tissue, and NVIDIA DLSS. Soft bodies are dynamic ray tracing geometry, so the
reflections and shadows follow cut and deforming tissue. Desktop builds use it by default (`-surgeo-urp` for the
Direct3D 11 URP build); the Quest stays on URP. Details, measured frame times and limits: `Docs/RayTracingHDRP.md`.

## Full body anatomy (BodyParts3D)

With the full BodyParts3D 4.0 download in `SampleModels/BodyParts3D/BP3D_4.0` (not in the repository),
**Surgeo > BodyParts3D > Build Catalog** indexes all 2,234 parts with name, side, tissue material and physics preset;
the **Part Browser** adds parts by name or FJ id (visual or as soft bodies); **Create Anatomy Overview Scene** shows
the whole body. Scripts load parts by FJ id from the catalog asset. Details and the side and handedness checks:
`Docs/BodyParts3D.md`.

## Full body surgery (appendectomy)

**Surgeo > BodyParts3D > Create Full Body Appendectomy Scene** puts all 2,234 parts, textured, on the operating
table and adds a simplified open appendectomy. P plays it: a scripted surgeon cuts the skin, holds the wound open,
splits the abdominal wall, moves the terminal ileum aside, grasps the appendix, divides it at the base and puts it
in a kidney dish. The abdominal wall under the incision is layered tissue (skin, fat, fascia, muscle, as thick as
the body there), the appendix is a hollow organ wall, the terminal ileum is a pair of volume soft bodies, and the
right kidney and a liver segment are cuttable volumetric organs; the cuts, grasps and the fall into the dish are
simulated; the instrument paths are scripted (the instruments are solid: the tissue is pushed by them); the other
parts are static and are moved out of the space the operation uses when the scene is built. The cut tissue bleeds
for the picture (blood runs down the wound walls, pools and drips; the instruments that touched it are bloody; a film
model, not fluid dynamics). The patient is draped up to an anaesthesia screen, the skin of the field is painted with
iodine and two surgical lamps light it. A step panel shows what the simulation
recognised. Desktop only (HDRP ray tracing by default). Details, keys, command line options and limits:
`Docs/FullBodySurgery.md`.

## Laparoscopic surgery (appendectomy, cholecystectomy)

**Surgeo > BodyParts3D > Create Laparoscopic Appendectomy Scene** and **Create Laparoscopic Cholecystectomy Scene**
put the full body patient on the table for a whole laparoscopic operation, seen through a 30 degree laparoscope: skin
incision at the umbilicus, Veress needle with its two clicks, the abdomen filled with gas (the wall rises), the
camera trocar twisted in, the scope in and a survey, the working ports placed under vision (the peritoneum tents),
the table tilted (the bowel slides away), the operation itself, the specimen in a bag and out through a port, the
ports out under vision, the gas out and the skin closed. Appendectomy: the ileum lifted off the appendix, the
appendix grasped and lifted, the mesoappendix sealed and cut, three endoloops tied, the appendix divided between them.
Cholecystectomy: the fundus pushed up over the liver (the liver's edge lifts), Hartmann's pouch drawn out, the
peritoneum over Calot's triangle divided with the hook, the critical view of safety, the cystic artery and the cystic
duct clipped (each clip squeezes the tube flat) and divided, the gall bladder taken off its bed on the liver. The
tissue the operation works on is soft (hollow organ walls, folds of fat and peritoneum, a tissue bed); the
instrument paths are scripted and every instrument moves as a lever about its port. A new operation is a `LapCase`
plus a surgeon and a step recogniser; everything else is shared. Details: `Docs/Laparoscopy.md`.

## Layered tissue cutting (prototype)

**Surgeo > Tissue > Create Layered Cutting Lab Scene** builds a test scene with a 100 x 80 mm patch of abdominal
wall (skin, fat, fascia, muscle as XPBD tetrahedra) on the table, a scalpel and two retractors. P plays the script:
an incision that follows the blade exactly and stops at the blade depth, the pre tensioned skin pulling the wound
open, a deeper pass, retraction of both wound edges, a curved incision. The wound walls show each layer.
Constraints are solved on all cores (graph colouring, `SolverSettings.ParallelConstraints`). Design, measurements
and limits: `Docs/LayeredTissueCutting.md`; the evaluation that led to it: `Docs/TissueCuttingEvaluation.md`.

## Organ cutting (prototype)

**Surgeo > Tissue > Create Hollow Organ Lab Scene** builds an appendix (BodyParts3D course and calibre, a 2 mm
wall of three layers) with a scalpel and a grasper: a seromuscular cut, an enterotomy, the wound held open, a
transection and removal of the free piece. **Create Solid Organ Lab Scene** builds a kidney and a liver segment:
two incisions, one held open, the lower pole and the end of the liver cut off and lifted away. Design,
measurements and limits: `Docs/OrganCutting.md`.

## Quest build settings

See `Docs/QuestBuildChecklist.md` for the full list. In short: Android, ARM64, IL2CPP, Vulkan, OpenXR as the XR
plugin with the Meta Quest feature group and Hand Tracking enabled, Burst on, fixed time step 1/72 s.

## Physicalize a model in five steps

1. Put the model under `Assets` (FBX, OBJ, GLB) or drag any Mesh. Make sure Read/Write is enabled in its import settings.
2. Open **Surgeo > Soft Body Builder**, drop the mesh or model, pick a material preset (Skin, Muscle, Fat, Liver,
   Brain, Tendon, Cartilage, GenericSoft, Rubber, Foam, Cloth, Rope), a quality (QuestLow to Desktop), a mode
   (Auto picks surface or volume from the geometry) and press **Generate**.
3. You get a prefab with `SoftBodyObject` + `CuttableObject` and a `SoftBodyAsset` saved beside it. Drag the prefab
   into a scene that has the XR rig and the physics hands (the scene builders create both).
4. Press Play: the object drops, deforms, can be grabbed with the physics hands and cut with the scalpel.
5. Tune on the `SoftBodyObject` inspector: compliance multiplier, damping, friction, tear threshold, cut resistance,
   substeps and iterations, sleeping. Use the debug toggles (particles, constraints, contacts, cuts) to see what the
   solver does. **Regenerate** rebuilds after changing the mesh, mode or resolution.

Alternatives: put a `model.surgeo.json` sidecar next to a model (or give it the `Surgeo` label) and the importer
generates the prefab on import; call `RuntimeMeshLoader.CreateFromMesh` or `CreateFromObjText` at runtime; or use
`SoftBodyObject.Generate()` from your own code. The **Physics Model Validator** (Surgeo menu) explains what is wrong
with a model (open rims, non manifold edges, duplicate vertices, scale) and repairs it with single click fixes.

## Running the tests

* Plain .NET (Core only, no Unity needed):
  `cd Tools/DotnetTests && dotnet test Tests/Surgeo.Core.Tests.csproj`
* Stability benchmark (about 40 minutes, plain .NET): `cd Tools/DotnetTests && dotnet run -c Release --project Bench/Surgeo.Bench.csproj`.
  Arguments narrow it down, for example `-- Liver,Tendon sphere,kidney QuestBalanced`.
* Unity Test Runner: the same Core tests plus the Runtime tests (PlayMode: drop, cut, Burst versus managed
  agreement, grabbing, rigid mode, runtime loader), the hand tracking math tests and the editor tool tests (EditMode).

## CLI

`Tools/DotnetTests/Cli` physicalizes an OBJ, prints the build report, drops it on a ground plane and cuts it in two,
without Unity: `dotnet run --project Tools/DotnetTests/Cli/Surgeo.Cli.csproj -- model.obj --material Liver`.
Use it to check a model before importing it.

## Architecture in one paragraph

A mesh goes through `SoftBodyBuildPipeline`: analysis (closed or open, thin or thick, components), repair (weld,
degenerate triangles, fins, winding, tiny islands, small holes, scale), simplification to a triangle budget, then a
simulation surface with particles and distance and bending constraints, and for solids a voxel lattice of interior
particles with tetrahedral volume constraints. The full detail render mesh is bound to the simulation elements
(barycentric on triangles, tetrahedra inside). At runtime `XPBDSolverCore` (or the Burst job copy of it) steps the
particles with substepping, collides them with Unity colliders converted to shapes, tears over strained
constraints and pulls grabbed particles toward the hands through attachment constraints. A scalpel sweep is a quad
in space; `SurfaceCutter` splits the simulation surface along it, `VolumeCutter` breaks the interior constraints it
crosses, `RenderMeshCutter` splits the render mesh and rebinds it. `Docs/ArchitectureOverview.md` has the details,
`Docs/UnityLayerContracts.md` the component APIs, `Docs/CoreConventions.md` the coding rules.

## Limitations

* Volume cutting splits the surface and breaks interior constraints; interior particles are not duplicated, so a
  deep cut through a solid closes again under the neighbouring tetrahedra (see the TODO in `VolumeCutter`). The
  layered tissue (`Docs/LayeredTissueCutting.md`) does duplicate them, but so far only on a test patch, not in the
  full body scene; its own limits are listed in that document.
* Soft bodies have no Unity collider of their own: rigid objects push them through the collision bridge, but the
  reaction on rigid bodies is a penalty force, not a full two way contact solve.
* Self collision is a particle repulsion (managed path only, costly). Mesh colliders are sampled per triangle near the body.
* Quest budget: not yet measured on a device. The presets cap one body at 2,500 (QuestLow), 6,000 (QuestBalanced) or
  12,000 (QuestHigh) particles; start with QuestLow or QuestBalanced and profile on the headset.
* Stiffness at Quest substep counts: stiff presets still give a little. A 10 cm Tendon ball resting on a floor loses
  about 6 percent of its height at QuestBalanced, most of it a flattened contact patch (contacts are solved once per
  substep). More substeps reduce it. `SolverSettings.ContactMassScale` (default 0.3) already removes about a quarter of it.
* No rolling resistance model: a stiff lumpy body dropped on a flat floor can keep rolling or rocking for several
  seconds. `DeformationDamping` slows soft bodies; tune friction or add damping if it matters for your scene.
* The softest preset (Brain) can tear a few links under its own weight when dropped, and Foam dropped 20 cm at
  QuestLow tore 25 links in the benchmark. Raise the preset's TearThreshold or use more substeps if this shows.
* Fast spins lose angular momentum (a property of position based dynamics with few substeps): a body spinning at
  10 rad/s in empty space (a stiff lumpy test body) lost about 17 percent of its angular momentum in the first second at QuestHigh.
* Hand tracking needs the Quest hand tracking feature; controllers are not used.
* Non uniform scale on a `SoftBodyObject` transform is not supported.

## Sample models and attribution

`SampleModels/BodyParts3D` holds seven organ meshes from BodyParts3D, (c) The Database Center for Life Science,
licensed under CC Attribution 4.0 International (see `SampleModels/BodyParts3D/ATTRIBUTION.txt`). Keep the
attribution with any redistribution of those files.

## License

The code is released under the MIT License (see `LICENSE`), except the parts derived from the Dissectible Anatomy
code (McGraw and Myers 2026), which keep their authors' copyright: see `NOTICE`. The BodyParts3D sample models
keep their own license.
