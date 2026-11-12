---
name: dissectible-splat-port
description: 2026-11-09 thread porting Dissectible Anatomy's volumetric splat rendering + SDF cut (not just solver) to Surgeo; how the repo draws; demo build on PC
metadata:
  type: project
  modified: 2026-11-10T02:15:00.000Z
---

User (2026-11-09, angry) wants the full temcgraw/dissectible_anatomy approach, not meshes: believes spiky/clipping/ugly deformation and cuts come from triangle meshes. Earlier [[lsm-dissectible-trial]] / [[lsm-gpu-trial]] ported only the solver; [[v2-phase1-splat-test]] chose a mesh. Do not default back to meshes.

How the repo draws (shaders/xpbd_3d_quad_splat_{ts,ms,fs}.glsl, NV mesh shaders): each lattice particle cell owns 4x4x4 splats (Splat: mDist signed distance in cell units, mNormal rest). Task shader culls cells with |dist|>2 cells, dedups shared cells, backface culls. Mesh shader: each splat = 8 subsplat quads (half size 0.35*radius), rest pos p0 pushed along normal by 0.85*d*radius onto the zero set, deformed by trilinear mix of the 8 corner nodes' affine F (Fsplat from skinning pass), normal via inverse-transpose. Colour = 3D colour volume sampled at rest pos (Visible Human cryosections; mesh dataset = flat red). Frag: round disk alpha smoothstep(1,0.65,r) * smoothstep(-0.08,0.08,dist). Cuts: xpbd_3d_lsm_set_cut_dist_cs.glsl sdfCut writes cut distances; region_cut / fracture split regions.

Demo build: D:\DissectAnatomy (repo + standalone vcpkg, build.ps1, build.log). VS2022 Community, cmake, gh, ffmpeg present on PC. Mesh demo loads armadillo.obj hardcoded in src/SdfGridBuilder.h CreateMesh (512^3 voxelize, fill).

Built OK 2026-11-09 (first vcpkg build ~20 min): D:\DissectAnatomy\repo\bin\DissectDemo.exe (run with cwd bin). Patched src/SdfGridBuilder.h: env SURGEO_MESH (obj in bin\assets: liver_gallbladder.obj = CT s1086 liver+gb merged, gallbladder.obj) and SURGEO_MESH_COLOR r,g,b; load via Demo panel "Meshes > Start". Visible Human data in repo\virtual dissection data (public release dissection-data-v1, curl works).

Unity port details: [[dissectible-splat-unity]].
