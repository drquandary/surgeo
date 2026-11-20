---
name: surgeo-run
description: Build, run and gate the Surgeo sim on the 4090 PC (compile check, regression check, A/B a flag, read stills and reports). Use when changing Surgeo code or flags and checking the result, or when asked whether something got better or worse.
---

# Building, running and gating Surgeo

Use the `surgeo` MCP tools. The rules come from `Docs/WORKFLOW.md` and `Docs/PLAN-ONE-WORLD.md`.

## The loop

1. Change code behind a flag; the old path stays the default.
2. `compile_check()` — C# with Unity's Roslyn and every solver kernel with fxc, about 20 s. Fix everything first.
3. Commit. Don't edit the tree's `Assets` while a build of it runs (`status` shows batch Unity): the build would take
   half-edited files. Edit a second worktree instead and merge between builds.
4. `regress(tag, "chole,ct,app", "build", extra="-your-flag")` builds and runs every case with the flag on. Or build
   once with `"buildonly"` and then A/B with `"nobuild"` runs, `extra` set and not set.
5. `run_status(tag)` until done (20 to 45 min a case). `gate(tag, case)` gives each number against
   `Tools/Regress/baseline.json`: soft in static, behind lining, drawn jumps, gall bladder stretch, inverted
   elements, black holes in view, filled organs, frame cost per step.
6. Look at the stills (`stills(tag, case)`) — numbers miss what the picture shows.
7. A fix is a fix when the gate passes and the number it targets got better. Then make the flag the default in
   `Tools/Regress/args_world.txt`, run `regress(..., accept=True)` to lock in the better floor, and update
   `Docs/OPEN-DEFECTS.md` in the same commit.

## Cases

- `chole`, `app`, `ct`: the cholecystectomy, the appendectomy and the CT-body cholecystectomy (C# cases).
- `ct:PATIENT`: the cholecystectomy on a CT patient made by `Tools/Patient/build_patient.py SCAN` (SampleModels/CtPatients).
- `data:CASE` and `data:CASE@PATIENT`: a surgery made from data only, `Tools/Harness/cases/CASE/case.json` with its
  anatomy.json and procedure.json (LapDataCase builds the scene: organ, tube and sheet builders; LapDataSurgeon plays
  the description). On a patient, its CT organs take the atlas parts' places. Build with mode `"build"` (scene, bake,
  player); `"nobuild"` reruns the player. The case file's `World` (`WorldCt` on a patient) carries its dissect world
  flags.
- Timing numbers are with vsync off (`-surgeo-vsync 0`); a baseline whose way of measuring changed is re-made with
  `regress.py --accept --rebase=KEYS`, never by loosening a slack silently.

## Rules

- One GPU: every run waits for the others (`pc_busy_*.txt`); never start a player or Unity outside these tools.
- Nothing runs on E: (a USB drive that stalls the PC).
- Real time: the budget is a median of 33.3 ms a step. A fix that costs frame time must say so.
- Keep the paper's method (Dissectible Anatomy, McGraw and Myers): finish it, don't replace its solver.
- Stop only your own runs (`stop(tag)`); kill processes by exact id only.
