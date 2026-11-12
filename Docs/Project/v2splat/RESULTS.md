# v2 phase 1 in the cloud: fine field on the XPBD gall bladder, splats against mesh (2026-11-09)

## Verdict

**Draw the field as a mesh, not as splats.** At scope distance (2 to 7 cm, 1080p) the two shade almost the same over the
body of the gall bladder, but splats lose on three counts the mesh does not have:

- jagged, saw-toothed silhouettes;
- loose flakes and pin holes where the grasper crushes the wall (0.15 to 0.21 % of the organ's pixels open at the
  fundus grasp, against 0 for the mesh);
- no blending in stock HDRP. The Unity splat path is alpha-clipped hard disks, which look worse than the blended splats in
  these CPU renders.

The mesh also keeps HDRP, the gall bladder's own materials (rest-space UVs, as SoftBodyRenderer writes them) and a
normal mesh renderer. This matches the plan's guess.

Two things the test showed are required, whichever draw is used:

1. **Build the field from a smoothed rest surface.** A field built from the 1.7 mm physics triangles copies their facets
   exactly. Loop subdivision ×2 before the SDF fixed this.
2. **Skin with a smooth deformation gradient,** the per-particle volume-weighted mean F of its tets, blended by
   barycentric weight. With each tet's own F every tet shows as a flat facet once the wall is pulled. For the mesh, use
   skinned normals, cof(F_smooth)·n0, rather than recomputing them from the triangles. They remove the tet-layer creases
   (image f60_2cm_B_normals.png, right) and cost nothing extra.

Frank point: for the gall bladder, phase 1 buys only a slightly smoother surface than today's mesh (bake_path_f60_2cm.png).
The physics wall is 0.9 mm thick (2 element layers), so a 0.5 mm field barely resolves it, and 0.25 mm is needed. The
payoff is in phase 2: cut faces and rims.

## What was built (all in /mnt/project-files/v2splat)

| | |
|---|---|
| prototype/gbmesh.py | Parses GallbladderWall_Mesh.asset (from the PC, integrate 02f0dadd). Rebuilds the layered wall exactly like LayeredTissueModel.Build: 1,711 columns × 3 levels = 5,133 particles, 20,250 tets, ShellThicknessScale ported (49 columns thinned). |
| prototype/xpbd.py, run_sim.py | Small XPBD (distance + tet volume, 8 substeps, strain limit). Fundus lifted 24 mm and infundibulum pulled 8 mm over 40 frames. **Not the game's solver**: it over-stretches at the jaws (371 inverted tets there). Used only to get realistic deformed poses. |
| prototype/field.py | Rest-space narrow-band SDF. Every voxel and point is bound to a tet by particle ids, clamped barycentrics and an offset carried by F. Iso-surface (marching cubes here; per-brick on the GPU later) and surfels. |
| prototype/render.py, bakeoff.py | CPU 1080p renderer: z-buffered mesh and perspective-correct deformed-disk splats (two-pass, Gaussian weights), scope light at the camera with a wet highlight. |
| unity/Tools/RestField/rest_field_bake.py | Writes the .bytes bake (0.25 mm: 22 MB, takes 8 min in Python). |
| unity/Assets/Surgeo/Resources/Surgeo/RestFieldSkin.compute | TetF, NodeF, SkinMesh and SkinSplat kernels. They write straight into the mesh vertex buffer, and nothing is read back. |
| unity/Assets/Surgeo/Runtime/Rendering/HDRP/RestFieldDraw.cs | `-surgeo-sdf-draw mesh\|splat` (`-surgeo-sdf-field PATH`). Attaches to "Gall bladder (hollow organ wall)", hides the old MeshRenderer and leaves physics and audits alone. It puts the old drawing back on a cut or tear, and logs main-thread ms and skinning GPU ms every 300 frames. |
| prototype/check_bake.py | Runs RestFieldDraw's load math and the compute shader's math in float32 on the bake file. |

## Checks run here

- **Bake shape against the rebuilt wall:** 0.00006 mm.
- **Shader math under an affine motion of every particle,** including a 2× sim-space scale against the bake: position
  error under 0.0005 mm and normal error under 0.05°, for both mesh and splat.
- **Render through the shader math:** bake_path_f60_2cm.png (today, field mesh, field splats).

Image metrics (bakeoff.json) use the 0.25 mm smoothed-source mesh with recomputed normals as the reference:

| view | draw | holes % | normal error mean / p95 (°) |
|---|---|---|---|
| rest 2 cm | today's mesh | 0.17 | 3.0 / 14.1 |
| rest 2 cm | splats 0.25 mm | 0.001 | 0.75 / 2.4 |
| pulled 4 cm | splats 0.25 mm, smooth F | 0.06 | 3.2 / 7.8 |
| pulled 4 cm | splats 0.25 mm, tet F | 0.001 | 1.5 / 4.9 (the reference has the same tet facets) |
| fundus grasp 3 cm | splats 0.25 mm, smooth F | 0.21 | 4.8 / 17 |
| fundus grasp 3 cm | mesh 0.5 mm | 0.01 | 1.9 / 6.2 |

Field sizes:

| | 0.5 mm | 0.25 mm |
|---|---|---|
| band voxels | 82k | 428k |
| 8³ bricks | 460 (1.9 MB) | 2,013 (8.2 MB) |
| mesh | 43k vertices / 87k tris | 174k vertices / 348k tris |
| surfels | 22k | 90k |

## Per-frame cost

**CPU** (numba, 4 cores in the container; this is why the work goes on the GPU):

| step | time |
|---|---|
| tet F + node F | 3.0 ms |
| 0.25 mm mesh skin | 3.5 ms (frames) + 8.2 ms (positions) |
| 0.25 mm splats | 2.7 ms + 5.4 ms |
| recomputing mesh normals | 86 ms (numpy) |

**Unity design:** the main thread only uploads 5,133 positions (60 KB) and records three dispatches. That should be well
under the 0.3 ms budget, but it has not been measured.

**GPU:** not measured. My estimate is under 0.1 ms for skinning (about 45 MB of memory traffic a frame), plus whatever
348k triangles cost in the HDRP GBuffer and shadow passes.

## Needs the PC (did not block on it)

1. Copy unity/ into the Surgeo repo on a `v2-sdf` branch. Bake GallbladderWall_RestField.bytes into
   Resources/Surgeo/RestField/, or run the bake tool with `--h 0.5` for a 5 MB file. Then compile. **None of the C# or
   HLSL has been compiled.**
2. Run lap chole three ways: `-surgeo-sdf-draw mesh`, then `splat`, then without the flag. Read the "rest field draw"
   log lines for main-thread and skinning GPU ms. Compare whole-frame GPU time against the run without the flag to get
   the draw cost. The gate is GPU ≤ 3 ms, main thread ≤ 0.3 ms, and no frame over 50 ms added.
3. Look at step 4, 8 and 12 shots by eye, and run look_compare.
4. **Known gap: motion vectors.** HDRP sees a still object, so DLSS may smear the pulled gall bladder. The fix is to write
   the previous position into a uv stream and turn on "Add precomputed velocity".
5. ClipAudit still audits the old surface, which is at most about 0.7 mm from the drawn one (the p99 offset outside the
   tets).

## PC runs (2026-11-09, branch v2-sdf)

- Main thread cost of the field draw: 0.08 to 0.17 ms a frame. GPU time per step stays within the run-to-run noise of the off run (about 11 to 33 ms at 1080p, fixed 30 fps).
- The bake matches the game body's rest shape (scale 1.0000, worst particle 0.000 mm). Setting up the draw takes 860 ms at load.
- The neck shards are fixed by capping the bind offset at 0.5 mm (`-surgeo-sdf-max-off`). 3,146 of 174k points are capped.
- **Open bug:** the field mesh draws dark blotches that look like blood or char (images/pc_v7_off_vs_fieldmesh.png, off on the left, field mesh on the right).
  - Run v7 tried the following, and the blotches look the same:
    - one interleaved vertex stream (logged layout: stride 84, colour at 40, first colour 255,128,64,191, which is neutral)
    - UV0 = rest (x, z)
  - So it is not the vertex colour layout. The cause is not found.
  - All of this is committed as 749a0d02 on v2-sdf (not pushed).
- The splat material comes out green. Splats are dropped.
