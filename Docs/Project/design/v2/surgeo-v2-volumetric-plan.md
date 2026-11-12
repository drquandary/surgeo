# Surgeo v2: volumetric cutting and tearing, with appearance from surgery video

Plan written 2026-11-08. Builds on the October and November work recorded in project memory (lsm-dissectible-trial, lsm-gpu-trial, jagged-meshes, lap-chole-realtime-budget, soft-contact, general-collision-design, real-surgery-look-match, endoscope-camera-look, gaussian-splat-research).

## 1. Short answer and frank opinion

**Yes to the idea, no to a second app.** Half of this idea is the best next step Surgeo has. The other half is a trap if we build it the way the papers do.

What is good:

- **A volumetric signed distance field (SDF) for solid organs, drawn at a finer resolution than the physics.** This is the real lesson of Dissectible Anatomy (McGraw and Myers 2026). A cut becomes "subtract the blade's swept volume from the field". There is no triangle re-meshing, so there are no saw teeth along the rim and no zero-thickness cut faces, and the inside of an organ finally exists to be seen. This attacks the two things we never fully fixed: jagged cut rims and hollow, paper-thin cut faces.
- **Using surgery video to set how tissue looks.** Our look-match runs showed Surgeo is too yellow, too saturated, too soft and nearly dry next to real lap chole frames. Video is the right source of truth for that.

What is a trap:

- **Replacing XPBD with the Dissectible Anatomy lattice solver.** We already tried it on CPU and GPU. It lost on frame time, distorted the gall bladder wall at rest (strain p99 108 to 300 % against XPBD's 0.06 to 20 %), got worse with a finer lattice, and failed lining gates in every GPU run. XPBD stays. The splats or SDF get bound to XPBD tets instead of to a lattice.
- **Gaussians from video as the runtime tissue.** Video Gaussians are a surface skin of one recorded moment. Our footage is mono (Endoscapes, Cholec80), so depth is guessed; tools hide part of every frame; there is nothing inside; and no published method cuts Gaussians. Use video Gaussians offline to make materials (colour, wetness, detail), and only bind Gaussians to the physics at run time if the baked materials fail their gates.
- **Starting a new app.** The expensive, hard-won parts of Surgeo are the harness and gates (clip audit, fuzz, clip_gate.py, lap_perf), the scene builder, the scripted surgeons, the in-solver fields and step caps. A new app would throw those away and re-learn every lesson in memory. v2 should be a new organ representation inside the same repo, on a branch, behind a flag, that replaces (not adds to) the old drawing and cut path for the organs it covers.

A real risk I want to name up front: **scope distance**. McGraw's demo views whole bodies. Our scope sits 2 to 7 cm from tissue at 1080p, where one pixel is about 0.05 mm. A 1 mm splat covers 20 or more pixels and can look blobby. So phase 1 is a bake-off between drawing the SDF as splats and drawing it as a mesh extracted from the same SDF on the GPU. The SDF is the idea worth keeping. Splats are only one way to draw it, and I expect the extracted mesh to win at scope distance (it also keeps HDRP lighting, motion vectors for DLSS, the TissueHDRP shader and the clip audit working unchanged). That is a guess until phase 1 measures it.

A second risk: **thin structures**. The peritoneum, Calot's sheet, the cystic artery (about 2 mm) and the cystic duct (about 3 mm) are at or below a 1 mm SDF voxel. They stay as the current XPBD sheets and tubes. v2 covers solid and thick-walled organs first: liver, gall bladder, then kidney, spleen and bowel wall.

## 2. What we already learned that shapes this plan

| Lesson (memory note) | What it means for v2 |
|---|---|
| Hard real time, 33 ms a frame (11 ms for VR); fix-up layers in C# after each step made Surgeo slow (lap-chole-realtime-budget) | Every phase has a per-frame cost target. v2 replaces old paths for the organs it covers; it never stacks on top of them. |
| CPU main thread is the bottleneck (30 to 35 ms); GPU sits at about 12 ms (endoscope-camera-look) | There is about 15 to 20 ms of GPU headroom at 30 fps. Put SDF stamping, skinning and drawing on the GPU. Add at most 0.5 ms to the main thread. |
| LSM lattice lost to XPBD; finer lattice was worse; substeps, not resolution, fix distortion (lsm-dissectible-trial, lsm-gpu-trial) | Keep XPBD tets at today's resolution. Get visual detail from the render field, never by refining physics. |
| GPU read back waits cost 3 to 80 ms because the render thread runs a frame behind (lsm-gpu-trial) | The GPU SDF is draw only. Physics, fields, collision and audits never wait on a GPU read back. Cut topology for physics stays a CPU Burst job, applied one frame late. |
| Jagged Calot rims came from cutting an over-stretched sheet (incisions 2 to 15 times rest length); draw smoothing cost 3 ms and did not help; the strain limit fixed most of it (jagged-meshes) | An SDF cut stamped in rest space and carried by the tet deformation is continuous, so it should not form teeth. But sheets stay meshes, so the Calot strain limit stays. Measure teeth with the existing LogIncisionTeeth metric. |
| Contact applied after each body's solve gets undone; coupled solves were 2 to 3 times slower (soft-contact, soft-contact-2) | v2 does not touch contact. Collision keeps using the physics tets and the static fields, not the render SDF. |
| Baked organ fields and in-solver step caps are the working collision design (general-collision-design) | Reuse StaticDistanceField's brick layout for the render SDF bricks where it fits. Do not invent a second field system. |
| Real frames: Surgeo is yellower, more saturated, softer, drier; colour fixes mattered more than patch textures, which came out mushy (real-surgery-look-match) | Video work targets colour, wet specular and fine detail, scored by look_compare.py against Endoscapes ranges. Do colour first. |
| Volumetric organ cutting already exists (VirtualNodeMesh, Rivara refinement); the Burst rewrite plan targets 1 to 3 ms a blade step off the main thread (knowledge/claude/surgeo-handoff-realtime-cut.md) | The physics side of a cut is that system. v2 adds the SDF side and moves draw ownership across the cut. Finish the Burst cut rewrite as part of phase 2. |
| Single runs are noisy; compare back to back, same flags (general-collision-design, lap-chole-deterministic-runs) | Every gate is two back to back runs against a baseline on the same build. |

## 3. Architecture

```
XPBD tets (unchanged solver, today's resolution)
   │  per-tet deformation (corner positions)
   ▼
Render field: sparse SDF bricks in REST space, ~0.5 to 1 mm voxels, narrow band only
   │  each voxel/brick embedded in a tet (barycentric), carries material id
   │  cut  = GPU stamp of the blade's swept volume (min/max SDF ops), in rest space
   │  tear = tet constraints broken by strain → fracture surface stamped with noise
   │  burn = char attribute + small removal along the hook path
   ▼
Draw (decided in phase 1)
   A. surfel splats from the shell voxels, skinned by tet F
   B. GPU dual contouring per dirty brick → mesh in rest space, skinned by tets
   ▼
HDRP: GBuffer like any opaque, motion vectors, TissueHDRP triplanar in rest space,
      materials from video (phase 4), interior materials (liver parenchyma, GB wall layers)
```

Ownership across a cut: when the virtual node cut duplicates tet nodes, each render voxel is assigned to the side of the blade surface it lies on, so it follows the right copy. This is what McGraw means by "a cut just moves splats from one region to another".

Inside the organ: video never shows it. Interior colour comes from Visible Human cryosection colour (as McGraw does; check the NLM licence terms) or procedural materials (liver lobule texture, bile-stained mucosa under the gall bladder wall's muscle layer). Phase 3 picks one.

## 4. Phases, gates and cost targets

All costs at 1080p on the RTX desktop player, measured with lap_perf or the organ cutting lab, two back to back runs against a same-build baseline. "Main thread" means added main thread time.

### Phase 0: groundwork (small)

- Branch `v2-sdf` off integrate in its own worktree (as Surgeo-lsm was), and rebase rather than reuse the stale Surgeo-lsm scene.
- Add a GPU timer path that works in the player (the LSM trial had none in release builds): timestamp queries around the new passes, logged per step.
- Gate: baseline runs logged (lap_perf and the organ cutting lab) on the new branch with no v2 code active.

### Phase 1: SDF organ, no cutting, draw bake-off

- Build rest-space SDF bricks for the liver and gall bladder from their meshes at 1 mm and 0.5 mm, embed in the existing tets.
- Draw A (surfels) and B (dual contour mesh) both, behind `-surgeo-sdf-draw splat|mesh`.
- Gates:
  - Look: at step 4, 8 and 12 scope views, look_compare detail and noise inside the real Endoscapes 10 to 90 % range, no visible blobs or holes at 2 cm (by eye on step shots).
  - Cost: GPU skin plus draw at most 3 ms for both organs; main thread at most 0.3 ms; no frame over 50 ms added.
  - Compatibility: motion vectors right (no DLSS smearing in the 240 s look run), camera look pass works, clip audit can count the new drawing (port ClipAudit to read the drawn surface).
- Kill rule: if neither draw passes look and cost, stop v2 drawing and keep today's meshes. The SDF can still be kept for cut faces only.

### Phase 2: volumetric cutting

- GPU SDF stamp of the blade's swept quad volume (BladeSweep already gives the quads), rest-space mapping through the tets it touches.
- Physics cut: finish the Burst virtual node cut from the 2026-09-30 handoff (flat arrays, no managed allocation, job overlapped with the frame, applied one frame late).
- Ownership move of voxels across the cut; re-extract only dirty bricks (mesh draw) or update shell flags (splat draw).
- Bench: the organ cutting lab (expected result today: 3 kidney pieces, 2 liver pieces, opening 6.4 mm).
- Gates:
  - Same piece counts and opening as today; no inverted tets added.
  - Cut frames: median at most 33 ms and p95 at most 40 ms in the player; main thread added at most 0.5 ms a blade step; GPU stamp plus re-extract at most 1 ms a blade step.
  - Rim quality: largest tooth at most 0.5 mm (LogIncisionTeeth on the rim, measured against the drawn surface), cut faces have thickness and interior colour.
  - No managed allocation per blade step.

### Phase 3: tearing and cautery

- Tearing: tet constraints that pass a strain threshold break (XPBD already has tearing); the new fracture face is stamped into the SDF with a noise-roughened surface, so a tear looks torn, not sliced.
- Cautery: the hook's path writes a char attribute and removes a thin layer (gall bladder off the liver bed in steps 13 to 16).
- Gates: a scripted tear and a scripted bed dissection in the lab; same costs as phase 2; clip audit no worse than phase 2; by-eye review of tear and burn against real Endoscapes dissection frames.

### Phase 4: appearance from surgery video (runs in parallel with phases 1 to 3)

Offline pipeline on the PC, nothing at run time:

1. Clips from Endoscapes2023 (already on the PC at D:\RefData\endoscapes) and Cholec80 if the request form comes back.
2. Tool masks: Endoscapes Seg50 where present, otherwise a promptable video segmenter.
3. Depth: a monocular depth model in place of stereo (untested; scale is unknown, so geometry is rough, which is fine because we only want appearance).
4. Fit Deform3DGS (public code, the base SurgicalGS builds on) in the EndoNeRF folder layout.
5. Bake per organ: albedo with the scope light removed, specular strength and roughness from the Gaussians' view-dependent colour, fine normal detail. Write them as TissueHDRP texture overrides (Assets/Surgeo/TextureOverrides/<Look>_Albedo.png, the unused _DetailMap slot).
- Gates (look_compare.py with --ref-dir, per step):
  - b* and chroma inside the real 10 to 90 % range (today b* is about 18 against real 0 to 10).
  - Detail 2 to 4 (today about 1.2), wet glints 0.2 to 1 % (today 0.03 %).
  - Zero run-time cost beyond today's texture sampling.
- Licensing: Endoscapes is CC BY-NC-SA, EndoNeRF has no licence file, check Deform3DGS's licence. Anything baked from them is research only. A commercial Surgeo needs our own or licensed video.

### Phase 5: into the lap chole

- Turn the v2 liver and gall bladder on in the full lap chole, with phase 4 materials.
- Gates (clip_def against the current baseline, two runs each, plus lap_perf):
  - clip_gate.py passes; behind_lining, in_organ and soft_through no worse than baseline.
  - Frame median no more than 2 ms over baseline; frames over 100 ms no more than baseline.
  - mv video review side by side with real frames (look_compare pairs).
- When it passes, delete the old render mesh binder path for those organs. Keeping both is how the fix-up layers piled up last time.

### Phase 6 (only if phase 4 fails its wet look gates): run-time Gaussian skin

- Bind a thin layer of video Gaussians to the drawn surface (per arXiv 2509.17027's control points idea, with the XPBD tets as the control points), drawn after the opaque pass for view-dependent wetness.
- Gates: GPU at most 2 ms; no tearing artefacts at cuts (Gaussians on a cut face are dropped, the SDF interior shows instead); glints in range.

### Later: other organs and VR

Kidney, spleen, bowel wall (needs 0.5 mm voxels or stays a sheet), then the VR budget (11 ms), where the GPU headroom shrinks and splat or mesh counts must be cut.

## 5. Per-frame budget summary

| Item | Target | Where |
|---|---|---|
| XPBD solve | unchanged (about 10 ms chain, off main thread) | CPU jobs |
| Physics cut topology | at most 1 to 3 ms a blade step, off main thread, applied one frame late | Burst job |
| SDF stamp + re-extract | at most 1 ms a blade step | GPU compute |
| Skin + draw, liver and gall bladder | at most 3 ms | GPU |
| Main thread added, whole v2 | at most 0.5 ms | CPU |
| Run-time Gaussian skin (phase 6 only) | at most 2 ms | GPU |
| GPU read back waits | none | - |

## 6. Order and effort

Phases 0 and 1 are the decision point, roughly one to two weeks of agent sessions plus PC run time. Phase 4 can start at once on the PC because it touches nothing in the app. If phase 1 passes, phases 2 and 3 are the bulk of the work (several weeks, most of it the Burst cut rewrite). Phase 5 is about a week of gate runs.

## 7. Open questions for you

- Which surgery should v2 serve first: the lap chole bed dissection (gall bladder off the liver), or a solid-organ cut case such as a liver wedge resection, which shows volumetric cutting far better?
- Is Surgeo meant to be commercial? That decides whether Endoscapes-derived materials are a stopgap or the real thing.

## Sources

- McGraw and Myers 2026, "Real-Time Dissectible Deformable Models Using High-Performance Breakable Shape Constraints", doi 10.1145/3820013; code github.com/temcgraw/dissectible_anatomy (no licence file); SIGGRAPH 2026 Real-Time Live, doi 10.1145/3799821.3820908.
- SurgicalGS, arXiv 2410.09292 (stereo, no code released). EndoNeRF, github.com/med-air/EndoNeRF (data format). Gaussians driven by physics control nodes, arXiv 2509.17027. Endo-GSG (IJCAI 2026) and EH-SurGS (arXiv 2501.01101) rebuild cut tissue from video but simulate nothing.
- Project notes: /mnt/project-files/knowledge/claude/surgeo-handoff-realtime-cut.md, /mnt/project-files/look-match/RESULTS.md, /mnt/project-files/design/general-collision-design.md.
