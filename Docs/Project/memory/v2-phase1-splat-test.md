---
name: v2-phase1-splat-test
description: v2 phase 1 (2026-11-09, cloud): fine rest field on the XPBD gall bladder; mesh draw beats splats; PC build on branch v2-sdf times inside budget; blotch bug cause found 2026-11-12 (transposed Dm^-1)
metadata:
  type: project
  modified: 2026-11-12T14:44:57.660Z
---

Phase 1 of [[surgeo-v2-plan]] was run in the cloud container on 2026-11-09. Everything is in /mnt/project-files/v2splat: RESULTS.md, prototype/, unity/ and images/.

- **Verdict:** draw the field as a mesh, not as splats (jagged silhouettes, flakes and holes at the crushed grasp; Unity splat path only hard alpha-clipped disks).
- **Required for either draw:** SDF from a Loop-smoothed rest surface; skin with smooth F (per-particle volume-mean F of its tets); skinned normals cof(F)·n0.
- **Wall thickness:** 0.9 mm physics wall needs 0.25 mm voxels: 174k mesh vertices, 90k surfels, 8 MB bricks.
- **PC:** branch v2-sdf in C:\Users\jeffr\SurgeoTest\Surgeo (main repo tree), commits 90f63446, 749a0d02, not pushed. Scripts v2_chain.ps1 / v2_mesh.ps1 / v2_dbg.ps1 in SurgeoTest (v2_dbg waits for any other pc_busy_*.txt, writes pc_busy_v2sdf.txt). Main thread 0.08 to 0.26 ms a frame. Flag `-surgeo-sdf-max-off` (mm, default 0.5) caps the bind offset.
- **Blotch bug cause (found 2026-11-12):** RestFieldDraw writes Dm^-1 row major into a StructuredBuffer<float3x3>; HLSL reads structured-buffer matrices column major, so TetF used Dm^-T: F at rest = Dm·Dm^-T, not I. Bake check: normals median 21° off, 19 % flipped (dark brown blotches with pale spots), offsets off up to 2.7 mm (likely the neck shards the offset cap hid). Fix (uncommitted): transpose(_TetDmInv[t]) in RestFieldSkin.compute TetF. Confirmed by run d2 (2026-11-12): blotches gone (images v2look_d2_*.jpg in v2splat/images). Ruled out by run d1: vertex colour blood/coag (`-surgeo-sdf-debug notint`) and lumen material on outer wall (`outer`); the outer/lumen vote split is 99.4 % right. Debug flag `-surgeo-sdf-debug` added to RestFieldDraw (uncommitted).
- **Splat organs (dissect world):** not affected, DissectWorld.compute uses struct M3 {c0,c1,c2}. General rule: never put float3x3/float4x4 in a StructuredBuffer filled row major from C#.
- **User-flagged in d2 step 12 shot (2026-11-12), not from the shader fix, present in v7 too:** liver edge passes through neighbouring soft tissue; a duct/vessel ends in the open. Left to the dissect thread (particle version); no more work on the mesh branch.
- **Known gaps:** deformation motion vectors missing (DLSS smear risk); ClipAudit audits the old surface.
- **Mini XPBD caveat:** the mini XPBD in prototype/ is not the game's solver.
