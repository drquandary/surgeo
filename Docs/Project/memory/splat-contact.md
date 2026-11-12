---
name: splat-contact
description: 2026-11-10 splat contact in the XPBD solver (gall bladder surface splats vs static fields), flags, runs sc0-sc3, why the paper's anatomy doesn't interpenetrate
metadata:
  type: project
---

User (2026-11-10) wants splat organs to be what physics collides with, like the Dissectible Anatomy paper; "stop everything else".

- Code (worktree Surgeo-dissect, uncommitted): Runtime/DeformablePhysics/Burst/SplatFieldContact.cs (points from SoftBodySplatRenderer outer shell, 1 mm, tet + bary; SplatFieldJob checks organ+lining fields, push back to the 4 particles by w*invm, Jacobi gather; end-of-step check; ScheduleHolds moves stiff point hold targets with the points). Hooked in BurstSolverBackend (substeps after field jobs, after last word, end check) and SoftBodyObject.SplatContact.
- Flags: -surgeo-splat-contact [measure], -mm, -last. Log "Surgeo: splat contact ..." every 300 frames incl. "deepest now" (field, inverse masses, holds/owner).
- Player rebuild with only script changes takes ~2 min (lap_splat.ps1 TAG player); recording ~14 min.
- sc0 (measure) vs sc1 (on), GB 4992 points: past allowance 74 -> 48 a step, past 3 mm 9 -> 6, worst ~9 mm both; ~0.25 ms a pass x 11 passes on workers; frame medians equal; gate identical. Residual deep points all under the step 8 fundus grasp (owners 18/19, compliance 1e-5) pushing the GB 35 mm cranial into the diaphragm lining. sc3 = hold target shift.
- Paper's collision (shaders/xpbd_3d_compact_collision_ugrid_cs.glsl): every organ is particles in one solver, all particles collide pairwise (radius r, uniform grid), only a box is static; picked particle skips collision. So nothing static to sink into. Ours: liver/lining static + scripted stiff grasp. Told user next = liver + GB in one particle solver with particle collision, grasp yields.

Related: [[dissectible-splat-unity]], [[soft-contact]], [[lap-chole-static-field]]
