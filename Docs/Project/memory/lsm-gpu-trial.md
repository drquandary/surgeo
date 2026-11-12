---
name: lsm-gpu-trial
description: GPU (compute shader) port of the Dissectible Anatomy lattice shape matching solver, 2026-10-20: flags, benches, scripts, measured costs and why it still loses to XPBD
metadata:
  type: project
---

Follow-up to [[lsm-dissectible-trial]], same branch lsm-dissectible / worktree C:\Users\jeffr\SurgeoTest\Surgeo-lsm, commit c7d4c569 (not pushed).
- Code: Resources/Surgeo/LsmSolver.compute + Runtime/DeformablePhysics/LsmSolverBackend.Gpu.cs (partial of LsmSolverBackend). Flags: -surgeo-lsm-gpu; -surgeo-lsm-gpu-wait (Finish waits for this step's read back), -surgeo-lsm-gpu-sync (wait in Begin = latency bench), -surgeo-lsm-gpu-repeat K.
- Default reads back without waiting: Finish takes the newest AsyncGPUReadback that is in (state 1 to 2 steps behind). Waiting cost 3 to 80 ms a step (g1) because the render thread runs a frame behind, so the wait is for the last frame's drawing.
- No GPU timer in the release player (Recorder needs a development build; FrameTimingManager gpuFrameTime does not include the compute). Measure latency with -surgeo-lsm-gpu-sync, kernel cost by the repeat delta.
- Solo bench: LsmSoloBench.cs, -surgeo-lsm-solo MESH.obj; lsm_solo.ps1 TAG MESH wait "args"; meshes SurgeoTest\lsm_meshes.
- Measured: GPU latency 2.5 ms 20k nodes, 3.7 ms 200k, 8.5 ms 1M (4 substeps 2 iterations); ~1.5 ms a step at 200k from the repeat delta.
- Quality: finer lattice is WORSE (gall bladder rest strain p99 119 % at 0.96 mm, 303 % at 0.44 mm; liver at 1M nodes distorts with no load). With the paper's settings the hanging liver falls apart at every size (moves of 1 to 11 m). Iterations help little (30: p99 207 %); substeps help most (8 substeps 30 iterations: p99 53 %, XPBD 19.5 %). Shape matching stiffness falls with lattice resolution at fixed passes. CPU and GPU results match.

Update 2026-10-21: substeps, not lattice size, fix distortion (liver hang p99: 60x1 7.5 %, 120x1 2.7 %, XPBD 19.5 %). Lap chole gall bladder 60x1 22.6k nodes deferred (g5): frame 32.3 ms, main thread 2.2 ms, fails clip gate on 3 behind-lining lines (steps 8, 9, 14). Wait mode (g7) fixes lining (3.7 mm vs XPBD 4.2) but +7 ms; lag1 (g10) 4.8 ms but strain p99 253 %. Verdict: XPBD stays default; GPU LSM is a branch option. Next idea: move field/lining push into GPU substeps to hide lag. g11 (g5 rerun) fails the same way: behind lining steps 8 and 15, 10-15 % over allowance; chain 3.3 ms; frame 61.8 ms was PC contention (g9 55.3). Commit c6cfdd5d adds lag1/replay flags. Report: https://claude.ai/artifact/EWcqLsRUXJhuSa76dDNkmL

Update 2026-10-21 evening: lag is NOT the gate failure cause (g7 wait mode fails the same step 8/14 lining lines). Fix -surgeo-lsm-gpu-project N (commit 176e0d28): written particles take shapes+fields N times after the step. p1 N2 fails steps 8, 15; p3 N8 passes step 8, fails only step 15 (bag out through port, 13004 vs 8716). rounds 4 (p2) worse. XPBD c2 passes clipping. XPBD stays default. lsm_run runs take ~6 min each; the anti-clipping thread's clip_* runs keep the PC busy for hours, so lsm_run "wait" can stall up to 3 h.
Final 2026-10-22: step 15 cause = bag packs gall bladder to 0.45 size, lattice resists. -surgeo-lsm-gpu-hold-out C (6bb2f9af) writes stiff-held particles at target: h1 passes 15 but fails 8, 9 (noise-level). XPBD c4 passes all at 33.0 ms clean. Every GPU run fails 1-3 lining lines by 5-50 %, moving between runs. Decision: XPBD default, LSM GPU stays a branch option. Don't keep tuning on single runs.
WARNING 2026-10-23: the Surgeo-lsm worktree's generated scene is stale (branched Oct 20): its build (D:\SurgeoBuilds\SurgeoLsm) has no liver/bowel and raw red skin, so all lsm_* gate runs and videos v1/v2 used an incomplete scene. Rebase on integrate before any further LSM work. Current main-line video: SurgeoTest\Surgeo_lap_cholecystectomy_mv1.mp4.
