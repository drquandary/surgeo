---
name: lsm-dissectible-trial
description: Trial (2026-10-20) of the Dissectible Anatomy lattice shape matching solver on the lap chole gall bladder; code, worktree, flags, scripts
metadata:
  type: project
  modified: 2026-10-20T13:17:11.529Z
---

Paper: McGraw and Myers 2026, "Real-Time Dissectible Deformable Models Using High-Performance Breakable Shape Constraints" (doi 10.1145/3820013). Code: github.com/temcgraw/dissectible_anatomy (C++/GLSL, NVIDIA only, no LICENSE file). Solver = lattice shape matching: particles on a grid, 4x4x4 regions at stride 2, per substep one region fit (F = beta A + (1-beta) R, warm started rotation) and one node skinning pass (x += a_e (goal - x)), plus 3 particle collision passes; defaults beta 0.5, a_e 0.5, a_c 0.001, 7 substeps.

Port (user asked for the solver only, Unity mesh rendering, no splats): branch `lsm-dissectible` in its own worktree C:\Users\jeffr\SurgeoTest\Surgeo-lsm (Library copied from Surgeo), so the main line (integrate) is untouched.
- Runtime/DeformablePhysics/LsmSolverBackend.cs: an ISoftBodySolverBackend (Burst jobs). The body's state particles are embedded trilinearly in the lattice; holds, instrument shapes and the static fields act on them and go back to the cell corners. Flags: -surgeo-lsm NAMES (e.g. gall), -surgeo-lsm-particles N, -surgeo-lsm-iters, -rounds, -ae, -beta, -ac, -substeps, -ghost.
- SurgeryDemo/Audit/LsmBench.cs: -surgeo-lsm-bench [name] logs "Solver bench step ..." (physics chain ms, penetration past as built depth in organ and lining fields, strain from the body's distance constraints, frame ms) for either backend; BurstSolverBackend.BenchStamps/LastChainMs added for XPBD.
- Scripts: C:\Users\jeffr\SurgeoTest\lsm_unity.ps1 (batch Unity on Surgeo-lsm at below normal priority), lsm_run.ps1 TAG build|nobuild wait|nowait "extra args" (player D:\SurgeoBuilds\SurgeoLsm, clip audit + bench; "wait" waits for other Surgeo players/batch Unity to finish).
- Start-Process -ArgumentList needs the extra args wrapped in embedded double quotes, or they split.

Splat side (from 80.lv interview 2026-09-17 with McGraw; SIGGRAPH 2026 Real-Time Live, audience choice, doi 10.1145/3799821.3820908): volumetric splats, NOT Gaussian splats. Particles on a coarse grid, splats on a 4x finer grid, each splat stores a signed distance updated at runtime; only the outer shell of splats is drawn. Cuts are SDF subtract/intersect; a cut just moves splats from one region to another (no connectivity). Compute shaders only. Not yet tried in Surgeo (only the solver was ported).

Related: [[lap-chole-realtime-budget]], [[general-collision-design]], [[surgeo-pc-workflow]]

Results (2026-10-20, one full lap chole run each, gall bladder only, main-line field flags): physics chain median/p95 ms and frame median ms: XPBD 9.3/21.8, frame 33.5; LSM 10k 11.5/36.3, 35.9; 20k 16.3/46.8, 42.0; 25k 18.1/56.2, 42.6. Lining penetration mean frame most: XPBD 4.2 mm, LSM 0.4-0.6 mm (but steps 14-15 worse). LSM distorts the wall at rest (edge strain p99 108-126% vs XPBD 0.06%; rest shape verified 0.0 mm off, cause unconfirmed, likely lattice coarser than the hollow wall). Bench organ penetration reads 0 for every solver (not measured for the gall bladder). Verdict: keep XPBD; the field-push-through-embedding idea is the one thing worth trying in XPBD. Write-up: https://claude.ai/code/artifact/bc5090b7-aa12-4279-ba62-69ac9a6c6c35. Commits 369d4e98, 228dab2f (not pushed).
