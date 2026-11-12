# Surgeo platform and laparoscopy

Implementation started 4 October 2026 from the latest PC project, baseline commit `8a9c302`.

This extension is opt-in. Existing scenes, scene GUIDs, controls, materials, shader defaults, physics and rendering settings remain the source baseline. The launcher is a new scene, not an automatic runtime bootstrap injected into existing surgery builds.

## Launch and inventory

Open **Surgeo > Platform > Demo Catalog**, or the new `Assets/Surgeo/ScenarioPacks/Platform/Scenes/SurgeoLauncher.unity` scene. The prepared Windows player includes the launcher, eight existing scenes and three new laparoscopic scenes. Five further laparoscopic procedures remain planned and cannot launch. F12 returns to the catalog; its reset button reloads the current demo.

The single runtime inventory is `Assets/Surgeo/ScenarioPacks/Platform/Resources/SurgeoDemoRegistry.asset`. Its JSON export is generated from the same asset. Stable IDs, scene GUIDs, versions, controls, implementation readiness, limitations and validation evidence belong there. Scene existence, interaction validation, visual review, performance and clinical validation are separate states.

## Initial demos

* `lap.skills`: a generic physical target and two instruments. This is a mechanics lab.
* `lap.liver-cutting`: BodyParts3D liver segment FJ2824, port tools and background volumetric cutting. A cutting slice, not a complete biopsy workflow.
* `lap.cholecystectomy`: catalog gallbladder/duct/liver anatomy and internal optics. This is a visual preview, not a completed operation; its tools cannot cut the preview.

Desktop controls: **1** scope, **2** grasper, **3** scissors; **right mouse drag/WASD** aim; **wheel/R/F** insert/withdraw; **Q/E** roll; **hold Space** close the selected jaws; **O** switch 0/30 degree optics; **P** run the physical input replay; **Backspace** reset; **H** hide the panel. The input adapter writes the same `PortInput` samples a future controller/physical handle adapter can supply. Real XR/device calibration has not been completed.

The camera belongs to the scope tip. The oblique optical angle is independent of field of view. Illumination, volume, cavity envelope and material copies belong to the new demo pack. The enclosure/fat are authored preview geometry, not a clinically reviewed complete abdominal cavity. The new shaft visuals currently do not implement a calibrated shaft/trocar/tissue contact solver.

Scissors cut only while closing, tracking is valid and the blade contacts a permitted tissue target. The grasper uses existing particle attachment constraints. Opening, pose jumps, tracking loss and closing a session invalidate interaction state. Closing the new scene disables inputs, releases the grasp and stops its cut worker; ordinary legacy scene lifecycle remains unchanged.

## Creating another sandbox

Use **Surgeo > Platform > New Scenario from Mesh**. Select a readable mesh, a stable new demo ID, units, one of the supported physical presets and attribution. The compiler repairs a copy, verifies a closed manifold solid, prepares the scene and registers it. Source vertices remain unchanged. Repeated preparation uses the saved fingerprint/cache when source/settings/dependencies match.

The initial template supports solids spanning 8–200 mm within a 12,000 estimated lattice-node preparation budget. Open sheets, hollow walls, threads and implants need dedicated templates; the existing Surgeo tools still support their existing representations. A new solid sandbox does not infer anatomical relationships or claim to be a named procedure. Runtime volumetric model generation still occurs at activation; prepared mesh/scene caching does not yet cache all mutable simulation state.

## Build and validation isolation

Use **Surgeo > Platform > Build Prepared Windows Platform** for prepared scenes. It does not call the legacy desktop builder, run global HDRP setup, save converted source scenes or disable XR. The platform-only build callback adds missing HDRP components to build instances of legacy scenes and is inactive for other builds. Frame-timing configuration is restored after the build.

Develop and validate in a copy/worktree taken from the current PC source. Promote additive files after checking original-source hashes. Do not copy older scene/material/settings files over ongoing surgery work. Preserve the existing packaged open-surgery builds.

`Tools/PlatformValidation/Run.ps1` (PowerShell 7) runs core/Unity checks, prepares a platform player from existing scenes, visits every implemented demo, captures images, replays skills/liver interactions, checks measured events/finite particles and compares protected source hashes. Use a fresh output directory for each cycle. Supply a .NET SDK executable with `-Dotnet` if the system dotnet installation has no SDK. Runs produce dated receipts.

Hidden Windows players can suppress ordinary camera rendering. The runner uses `-surgeo-lap-benchmark`, which explicitly renders a 1280x720 offscreen camera each frame with VSync disabled. Its timings cover that rendered workload, after tissue readiness and three seconds of warm-up. They do not measure display presentation, VR stereo/headset cadence or input hardware latency. GPU timing samples may be unavailable; a zero with `gpuSamples=0` means unavailable. Receipts without an explicit rendered workload must be excluded from FPS claims. `fixedRateCapture=true` similarly excludes video runs from performance evidence.

`Surgeo.Editor.Platform.PlatformEvidenceImport.ImportFromCommandLine` accepts `-surgeo-evidence-dir` pointing to a successful player receipt folder. It checks recipe fingerprints, finite particles, valid volume models, real grasp/cut events, camera render counts and clean scene transitions. `-surgeo-images-reviewed` records a human/agent still review only after those images have been inspected. The importer updates the new registry and its JSON export. Regenerating a pack clears stale evidence when its fingerprint changes.

The interactive demos implement `ISurgeoScriptedRun`, so the existing app-owned recorder can capture real port inputs with `-surgeo-demo-id lap.skills -surgeo-demo-surgery -surgeo-record <folder> -surgeo-quit`. Recording fixes simulation time for video and adds render/encode work. This is a demonstration video, not an FPS measurement.

For ordinary iteration, `Tools/PlatformValidation/Run.ps1 -Fast` runs all editor checks, the focused laparoscopic runtime tests, a prepared player build, every scene transition and rendered replays. Omit `-Fast` for the full core/Unity regression pass before release. The receipt states which scope ran; protected-file verification still runs after a failed phase.

## Wound appearance and longer recordings

The laparoscopic solid scenes now have a `VolumetricWoundFilm` adapter. Sources come from published cut triangles; uncut tissue has no bleeding sources. It reuses the existing particle blood-film model for oozing, downhill spreading and retained film. An opt-in four-byte colour stream uses the existing tissue blood shader while preserving the optimized deformation and rest-data streams and draw calls. Blood graph faces are deduplicated before flow preparation. A scene-owned overlay remains as a reference-renderer fallback; the optional GPU-deformation blood path is unverified. Blood transfers to a jaw only when its sampled contact reaches wet particles. The new pack's material copies have wetter surface shading; original surgery materials are unchanged. This is a visual film model, not a validated fluid or vascular simulation. Suction, vessel control, coagulation and connective strands remain future capabilities.

Add `-surgeo-lap-showcase` to a recording command for a longer, simulation-timed replay: scope inspection, gentle traction, several contacts/closures, wound observation and tool withdrawal. The preview uses an extended camera inspection only. Example: `-surgeo-demo-id lap.liver-cutting -surgeo-demo-surgery -surgeo-lap-showcase -surgeo-record <new-folder> -surgeo-lap-results <receipt.json> -surgeo-quit`. Normal P/replay and benchmark commands retain the short regression sequence.

The clean D3D12 player is recorded without the external DLSS 5 Autopilot injector. Its normal Unity DLSS libraries and the external injection layer are different pieces. Autopilot can be applied separately to a copy of the finished player. Retain a clean copy for repeatable physics/appearance measurements and compare actual injected frames separately; this recording does not demonstrate the external layer.

## Next capability work

The full roadmap remains the source for future phases: calibrated operative appearance and shaft contact; tracked controls; hollow/layered scenario templates and dissection relations; gallbladder clipping/control, tissue planes and retrieval; laparoscopic appendix; thread/needle and implant mechanics. Anatomy/task review is required before calling a pack a clinical training module. Neither this preview nor automated test success establishes clinical effectiveness or stable 90 Hz on a headset.
