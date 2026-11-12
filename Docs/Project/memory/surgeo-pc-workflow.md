---
name: surgeo-pc-workflow
description: How Surgeo lap chole test runs are built, recorded and gated on the user's PC (scripts, file names, timings, gate checks)
metadata:
  type: reference
  modified: 2026-10-17T02:42:08.517Z
---

Surgeo (Unity 6 HDRP) lives at C:\Users\jeffr\SurgeoTest\Surgeo on the user's PC; device_bash sees it as $HOME/mnt/SurgeoTest.

- `lap_chain_jv.ps1 TAG` (start via Windows-MCP PowerShell Start-Process) builds to D:\SurgeoBuilds\SurgeoLapChole2 and records.
- Files: build log run_lbTAG.log (check "error CS"), recording log lvid_TAG.log, probe_TAG\lap_jump_check.csv (kind "drawn" rows are the visible jumps), gate lap_gate_TAG.txt (written only when the run finishes), video Surgeo_lap_cholecystectomy_TAG.mp4.
- Gate (lap_gate.ps1) fails on: run not finished, drawn jumps, shown/hidden in view, surface probe counts (shaft in soft body, cannula in soft body, inside a static organ >3 mm, behind the lining >3 mm, jaws >3 mm), tool probe (organ or lining left in a shaft >3 mm, cavity outside a port, wall past cannula).
- Since 2026-10-17 the gate also fails on the gall bladder census (any step: a stretch edge more than 5 mm past rest, or more than 100 inverted elements that are not slivers; no census lines fails unless LAP_GATE_NOCENSUS=1) and, in lap_perf logs, on any step's median frame over 33.3 ms. Gate a perf log with `$env:LAP_GATE_LOG="...\lperf_TAG.log"`. Census lines said step PhaseIndex (one less than every other line) until 54e03575.
- Build about 2 min; a recorded run reaches step 10 in about 35 min; steps 10 to 13 run at 2 to 5 min per game second (2026-10-17).
- Start long runs with `Invoke-CimMethod Win32_Process -MethodName Create` (detached), not Start-Process: when the device tools reconnect, children of the MCP shell are killed with it (run sa1 died mid-chole, 2026-10-20). A device call returns after 60 s, so wait with a background `sleep` in the container and poll.
- Clip gate runs (2026-10-20): `clip_baked.ps1 TAG SEED CASES "EXTRA FLAGS"`, about 10 min a run, 40 min for both cases scripted and fuzzed; gate with clip_gate.py against cb2. Run-to-run noise is large (appendectomy step 11 jumps varied 37k to 49k on similar code).
- Only one player at a time: the build overwrites the running player's folder, so stop the run first. Stop processes only by exact path/PID: [[kill-processes-by-exact-path]].
- Commits as Jeffrey Vadala (jeffrey.vadala@pennmedicine.upenn.edu); do not push unless asked.
- Older run m17v (before the jump fixes) had all penetration gates at 0 but had jumps; the anti-jump layers (OrganGive easing, step caps) can cause tissue left in shafts or behind the lining, so check those gates too.
- The LSM thread's GPU chains (lsm_gpu_chain*.ps1) share the PC: frame medians of the same build swing 38 to 52 ms between hours. Compare frames only against a control run back to back.
- Edit device files with [IO.File]::WriteAllText (LF kept); PowerShell Set-Content rewrites the whole file as CRLF (a 2-line change showed as 346 lines, c73a062f, fixed by amend).
- CT patient case: worktree Surgeo-ct (branch ct-patient-import, integrate merged in 2026-10-20), case SampleModels/CtPatients/s1086, scene FullBodyLapCholecystectomy_CT_s1086.unity. `ct_clip.ps1 TAG SEED [regen]` rebuilds the scene, builds D:\SurgeoBuilds\SurgeoCtChole, bakes, fuzzes and plays it.
- Never push source files while a clip_def run with several cases is going: each case builds again, and a change between them fails the build with "script class layout is incompatible" (sk3 app, 2026-10-21). Push only while no Unity batch build of that project runs. `-testFilter InstrumentPathTests` matched 0 tests; use the full name Surgeo.Tests.InstrumentPathTests.
- Don't edit a stage file and device_commit_files it in the same parallel tool batch: the push can send the old file (ct10 ran the old dent, 2026-10-21). Edit first, push in the next call.
- E: is a USB stick, about 100x slower than C:/D: for small files; don't put worktrees there (noted 2026-11-10).
