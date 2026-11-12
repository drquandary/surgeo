---
name: ct-splat-body
description: 2026-11-10 thread "Build CT to splat body with interiors": CT s1086 straight to filled volumetric splats, tools, worktree, findings
metadata:
  type: project
  modified: 2026-11-10T12:13:39.522Z
---

User (2026-11-10) asked why our splat organs have no interiors (paper's do), wants the whole body splatted with filled interiors, ideally CT to splat (not CT to mesh), organs glued where they attach, then a robo-surgeon run. Separate experiment, integrate later only if good. Must be real time.

- Why no interiors (told user): StaticSplatRenderer/SoftBodySplatRenderer draw only a ~1.5 spacing shell round the old surface; physics still on meshes. Paper: drawing and solver share one voxel volume; demo is one organ in open space.
- Input: C:\Users\jeffr\instasurg\cases\s1086 (ct.nii.gz 271x271x443 at 1.5 mm, RAS, plus 117 TotalSegmentator labels in segmentations/). Vessels not separable by contrast, so portal/hepatic trees are grown (space colonisation).
- Tools (container, copies in /mnt/project-files/ctsplat/tools): ct2splat.py (every body voxel -> material id + shade; walls/lumens, gas = empty, glue = soft tissue with 2+ organs within 6 mm), vessels.py, preview.py. Images /mnt/project-files/ctsplat/images.
- RAS to Surgeo BodyParts3D mm: negate x,y then + shift (38.096, -116.421, 1455.517); catalog frame = (x, z, y) * 0.001 (BodyPartCatalog.SourceToCatalog).
- Worktree D:\SurgeoWork\Surgeo-ctsplat, branch ct-splat from d17025d4 (splat renderers commit) merged with ct-patient-import. C: ~11 GB free; big things on D; never E: (USB stick, 100x slower).
- Long git ops through the device time out at 80 s and a killed `git worktree add` rolls back; run them detached (Invoke-CimMethod Win32_Process Create).

- Unity: Runtime/Tissue/CtSplatOrgan.cs + Resources/Surgeo/CtSplat.compute + Resources/Surgeo/CtSplat/s1086/CT_*.bytes. Flag -surgeo-ct-splats [case] (+ -sub -size -band -lattice -iters -cut-mm). StaticSplatRenderer skips CtSplatOrgan organs. Staged in ctsplat/unity, script SurgeoTest\ctsplat_chain.ps1 TAG scene|player|nobuild "args" -> D:\SurgeoBuilds\SurgeoCtSplat.

- Runs 2026-11-10 (lap chole, -surgeo-agent, static splats 1.0/4M): cs1 5 organs (name mismatch), cs2 10/10 organs 694k splats, main thread ~0.08 ms, 121 cut stamps ~3.3 ms each; frame median 87 vs 75 ms control cs0 (noisy, recording). Shots: -surgeo-ct-splat-shots DIR -surgeo-ct-splat-shots-quit. Commits 130f4d99, 525366c3, 12994176 (torso, not pushed). ON HOLD 2026-11-10 18:20Z: user stopped this for splat-driven physics; size 1.6 default and control cb4c not done.
- Gate: GB in CT liver >3 mm 707. RESOLVED as run noise: repeats cs0b 20, cs3 (CT splats) 8, cs0c (control) 709.

- Round 2 (2026-11-10, user chose "rebuild the wall from the CT"): case s1086_body = whole CT torso (BP3D head/limbs kept, BP3D parts whose centre is inside torso_mask.bin removed; BP3D hilum ducts/vessels within 70 mm of FJ2817 kept, shifted). CT is offset from BP3D: spine at x+35, so DX=-35 (SHIFT x 3.096). Tools ct_body.py, bowel_meshes.py, export_unity.py (CT_DX env) in /mnt/project-files/ctsplat/tools; case files ctsplat/body_case, volumes ctsplat/unity2/Resources/s1086_body (23: 12 organs, 10 glue_A_B, abdominal_wall). CtSplatOrgan kinds Organ/Glue (tears past -surgeo-ct-splat-tear 2.5)/Wall (cut-only). Chain SurgeoTest\ctbody_chain.ps1 TAG -> D:\SurgeoBuilds\SurgeoCtBody. CT skin must be a thin shell (solid skin killed the cavity, 0.14 L). cb3 vs control cb3c: chole completes, splats 0.2 ms/frame, gates equal; GB maze stripes = holes in surface splats onto darker ones below (at rest too, not glue/stretch): -surgeo-ct-splat-size 1.6 closes them (cb5 test). Skin = two closed sheets, outer 54 L + inner inverted 3 mm in (cb4 OK).
- device_commit_files: over 25 MB refused (split, rejoin, MD5); re-check MD5 on PC, a fresh /mnt/project-files write can commit stale.

Related: [[dissectible-splat-unity]], [[surgery-agent-planner]], [[surgeo-pc-workflow]]
