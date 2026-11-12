---
name: dissect-world-all
description: DissectWorld one-pass build 2026-11-10 late: cut faces/kerf, cuts limited to the cut tissue, hilum vessels, wall lining particles, flags, PC scripts dw_build/dw_run/dw_final, first no-recording frame costs
metadata:
  type: project
---

Built in one pass after [[feedback-batch-build-few-runs]]; continues [[dissect-world-fine]]. Local master /mnt/project-files/dissect/unity (DissectWorld.cs, .compute), same files on the PC worktree Surgeo-dissect, all uncommitted since e6dab4f7.

- Cuts: a sweep carries the body it was made in (Sweep.Organ); only that tissue's particles leave blocks, only its splats and riding particles rebind. Splats within the kerf (-surgeo-dissect-world-kerf mm, default 0.2) are removed. Cut faces: each body organ has 4,096 spare splats; a particle of the cut tissue within 0.75 spacing of the sweep gets splats on the sweep plane over its cell, carried by it alone (rest place through its F, read back from _gNodeF with _gX).
- Vessels (-surgeo-dissect-world-vessels, no value): wide ones (Hepatic portal vein, Pre-hepatic portal vein, Trunk of right/left portal vein) join the liver's class on the world lattice; thin ones (Common/Right/Left hepatic duct, Hepatic artery proper, Common hepatic artery, Trunk of right/left hepatic artery, Trunk of gastroduodenal artery) go on the fine lattice; fine static particles with no liver-class particle within 2 spacings are pinned.
- Lining (-surgeo-dissect-world-lining): shell of pinned particles (group 3, own class) on the lining mesh inside the lattice box, driven by the lining's MeshBlends (skipped with a warning if no blend moves it); organs collide with them, never pushed farther than as built. The lining field stays on too; the lining is still drawn as its mesh.
- Region kernel: a block under 7 particles turns only (no stretch fit), columns capped at 2.5. Goal skips a block whose goal is over 3 h away. ApplyReadback skips points over 3 m off.
- Tools/grasps: instruments push particles as shapes; grasps still reach particles through the old bodies' hold points (Embed/Gather). Not re-plumbed.
- PC scripts: dw_build.ps1 TAG (player build only, about 3.5 min, run_lsTAG.log, dw_build_TAG_done.txt); dw_run.ps1 TAG FRAMES "args" (no recording, -surgeo-fixed-fps 30 -surgeo-demo-limit, log lperf_TAG.log with "Surgeo: frame cost, step N: median" lines; 600 frames = quick load check); dw_final.ps1 N (waits idle, lap_splat dwN player then dw_run pN 14400, args from dw_args.txt).
- Load check s1 (all on, 2 mm + fine 4): 406,191 particles (359,075 world incl. 33,693 lining; 47,116 fine, 19,320 of them pinned), build 15.5 s, at rest 0 overlaps and 0.1 mm drift. Frame cost without recording: step 1 median 50 ms, step 2 66.7, step 3 33.4 (values are multiples of 16.7: vsync), so NOT inside 33.3 ms yet. Blend drive summed all particles every frame (9 to 14 ms): now per-blend index lists.
- dw16 was closed from outside at step 8 (no result). dw17 = full recorded run of everything, p17 = full run without recording (started 2026-11-10 about 10:20 PM PC time).
