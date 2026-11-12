---
name: surgeo-v2-plan
description: Plan (2026-11-08) for Surgeo v2: volumetric SDF organs bound to XPBD tets plus video-derived materials; phases, gates, budgets, opinion
metadata:
  type: project
  modified: 2026-11-08T14:53:07.426Z
---

User (2026-11-08) asked about a second, volumetric version of Surgeo (Dissectible Anatomy style cut/tear) plus 3D from surgery video via Gaussians for realism.

Plan: Claude Doc https://claude.ai/artifact/7T5fLwZtekfAANrrEb9kdx, copy /mnt/project-files/design/v2/surgeo-v2-volumetric-plan.md.

Position taken: not a new app. Keep XPBD (LSM lost, see [[lsm-dissectible-trial]], [[lsm-gpu-trial]]). Add rest-space sparse SDF bricks (0.5 to 1 mm) embedded in XPBD tets as a draw-only layer on the GPU; cuts = SDF stamp of BladeSweep volume + existing virtual node cut (Burst rewrite) for physics, one frame late; no GPU read backs. Thin sheets/tubes (peritoneum, Calot, duct, artery) stay meshes. Phase 1 bake-off: surfel splats vs GPU dual-contour mesh from the same SDF (risk: splats blobby at 2 to 7 cm scope distance; mesh keeps HDRP, DLSS motion vectors, TissueHDRP, ClipAudit). Video Gaussians offline only (Endoscapes -> masks -> mono depth -> Deform3DGS -> baked albedo/spec/detail into TissueHDRP overrides), gated by look_compare ([[real-surgery-look-match]]); run-time Gaussian skin only if bake misses wet look. Budgets: GPU draw 3 ms, stamp 1 ms/blade step, main thread +0.5 ms total ([[lap-chole-realtime-budget]]).

Open questions put to user: first case (lap chole bed dissection vs liver wedge resection); commercial or research (Endoscapes is NC).
