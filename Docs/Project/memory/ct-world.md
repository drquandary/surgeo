---
name: ct-world
description: 2026-11-11 CT torso patient s1086 moved onto the dissect world particle solver: worktree ct-world, CT colour hook, chain script, runs
metadata:
  type: project
  modified: 2026-11-11T15:17:44.081Z
---

User (2026-11-11) wants the CT torso on the paper's method (splats = solver particles, organs collide particle to particle in DissectWorld), not the old XPBD mesh physics. Follows [[ct-splat-body]], solver from [[dissect-world-final-runs]].

- Worktree D:\SurgeoWork\Surgeo-ctworld, branch ct-world: from 5a3c6206, merged ct-splat (93f24e66) and dissect commit 84616cb7, then ffac36fe (Jeffrey Vadala, not pushed).
- Hook kept in its own file for clean merges: Runtime/Tissue/DissectWorld.Ct.cs (partial class) + CtWorldColours.cs. DissectWorld.cs edits are only: `partial`, calls CtBuild/CtRelease/CtDraw/CtFlush/CtBind/CtSkinParams, and `_` for spaces in -organs/-more lists. Compute: _SplatCol/_UseCol, static g_Col in WriteVertex. Colours are tints (_SurgeoSplat 2, _SurgeoTint (1, gain)) so CT organs lose the blood/coag vertex colour.
- Flag -surgeo-dissect-world-ct CASE (default s1086_body). Fit volume to organ mesh bounds in organ local frame; rejected over 6 mm.
- Chain C:\Users\jeffr\SurgeoTest\ctworld_chain.ps1 TAG scene|player|nobuild: waits for pc_busy_dissect.txt and Surgeo.exe to clear, writes pc_busy_ctbody.txt, dw_args.txt + -surgeo-agent + CT organ lists (Liver_(CT; Stomach_(CT*+Duodenum_(CT*; Colon, Small bowel, Pancreas, Spleen, kidneys), player D:\SurgeoBuilds\SurgeoCtWorld, status ctworld_TAG_done.txt, video D:\SurgeoArchive\ctsplat.
- cw1 crashed out of memory (PC commit: other apps ~42 of 62 GB; our player flat 8.4 GB). cw2 full run OK: deepest overlap 1.7 mm, solver ~3 ms/step, recorded frames median 145 ms; CT colours blotchy (sub-surface bile/vessels). cw3 (799a27a0): pancreas+kidneys via LapIsOrgan CT rule, surfaces primary colour, 10 organs 809k particles; inside splats poking through still made patches. cw4 (9e90d2f5): insides primary too, CT tissue only on cut faces. Chain modes scene|player|nobuild|timing (timing = no recording). Videos /mnt/project-files/ctsplat/videos.
- device_commit_files only writes into connected folders (SurgeoTest, ct2mesh, instasurg): commit to SurgeoTest\ctsplat_stage then Copy-Item into D:.
