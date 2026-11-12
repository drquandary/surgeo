---
name: lap-diagnostic-case
description: Diagnostic laparoscopy + peritoneal biopsy case (2026-10-24): worktree, scripts, how the biopsy is cut, cutter limits found
metadata:
  type: project
  modified: 2026-10-24T20:26:15.251Z
---

Third lap case, built 2026-10-24 on branch dx-laparoscopy in worktree C:\Users\jeffr\SurgeoTest\Surgeo-dx (made so the uncommitted soft contact work in the main Surgeo tree stays untouched; Library, SampleModels and untracked Assets copied in with robocopy).

- Case key `diagnostic` (-surgeo-lap-case diagnostic), scene Assets/Surgeo/Scenes/FullBodyLapDiagnostic.unity, player D:\SurgeoBuilds\SurgeoLapDx. Files: FullBodySurgerySceneBuilder.LapDiagnostic.cs, LapDiagnosticSurgeon.cs, LapDiagnosticProcedure.cs, Tests/Core/BiopsyRingCutTests.cs. New hook LapCase.AfterLining (soft bodies made on the lining after it is built).
- Scripts: dx_unity.ps1 (unity_run for the worktree), `dx_chain.ps1 TAG [noscene] [novideo]` (scene, player, timing run lperf_TAG.log, recorded run lvid_TAG.log + Surgeo_lap_diagnostic_TAG.mp4, lap_gate with LAP_GATE_NOCENSUS=1). The gate's frame median check is meant for lperf logs; on a recorded log it always fails.
- Site: lining point seen from under the umbilicus that both ports reach through the gas; 633 of ~770 rays meet an organ first (BP3D bowel fills the abdomen). Site ended at left lateral wall (0.102, 0.958, -0.136).
- Layered cutter limit (standalone check in the container: dotnet-sdk-8.0, ~/dxcore/cli): in a flat (non shell) patch incisions never join: a ring, an octagon of crossing cuts or a # of cuts leave it whole; one straight cut from beyond the rim to beyond the rim separates. So the nodule patch is held only at its lower rim arc (SheetAnchors) and cut once across its base, flat (cut on a tent the stroke broke into 3 to 11 incisions). SheetNormal has no sign: orient it out of the tissue or the blade tip sits above it.
- The patch must not get BlendFollow (it followed the colon and drifted 6 to 17 mm); the surgeon destroys it in Start.
- device_commit_files from /mnt/project-files can push a STALE copy (the mount lags): dx10 to dx12 ran old code. After every commit, compare MD5 of the staged and PC files before launching a run.
- Final (dx16, commit 601069b1 on dx-laparoscopy, not pushed): the base is cut on the patch's BUILT shape: particles set to RestPositions for the one-step cut, then their moves given back (new particles take the nearest old one's move). Cut on the moving tissue it broke into 2 to 10 incisions and freed the nodule in some runs only (dx7 to dx14); on rest shape: 1 incision, freed on pass 0 in both runs.
- After gas out the held edge sat 3.6 to 4.4 mm behind the lining (the site moves 3.2 mm with the gas); fixed by shifting the pin and rest support targets by the lining's gas move times (1 - insufflation weight) in the surgeon's FixedUpdate. A stricter gas filter (1.5 mm) left no reachable site; a bigger PatchGap did not help.
- Survey must not aim at the nodule: the line of sight pushed the jejunum 7 mm into the patch.
- dx16: all clipping checks pass (gate fails only the frame median lines of the recorded log); timing run median 16.7 ms every step but step 2 (33.4), worst 350 ms.

Related: [[surgeo-pc-workflow]], [[lap-chole-realtime-budget]]
