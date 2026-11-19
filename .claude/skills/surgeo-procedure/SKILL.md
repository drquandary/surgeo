---
name: surgeo-procedure
description: Write, check and play a laparoscopic procedure file for the Surgeo sim (any surgery as data, no new C#). Use when asked to make the sim perform an operation, write or fix a procedure description, or try a new surgery on a patient.
---

# Writing and playing a Surgeo procedure

A procedure is a JSON file (`ProcedureScript`, `Assets/Surgeo/Core/Tissue/ProcedureScript.cs`). The sim's runner
plays it on a case's anatomy: it picks ports, tool paths and the camera itself. You only say what is done to what,
with which tool, in what order. Use the `surgeo` MCP tools.

## Steps

1. `status` — is the PC free? Runs wait for each other (one GPU).
2. `cases` — which cases have a built player. If none: `regress(tag, case, "buildonly")` and wait.
3. `inventory(case)` — the names you may use. If missing: `dump_inventory(case)`, wait (`run_status("inventory_<case>")`),
   then `inventory(case)` again. It also returns the case's own procedure (`case_own_procedure`), the best example.
4. `verbs` — the verbs, the structure kind each needs, the tool kind each needs.
5. Write the file. Then `validate_procedure(json, case)` and fix every problem it lists. Repeat until `playable`.
6. `run_procedure(case, json, tag)` — then `run_status(tag)` until it stops running. `plan_not_done` lists actions the
   runner could not do (no port, blocked path, refused). Read the stills (`stills(tag)`) to see each step.

## The file

```json
{"Name": "Laparoscopic cholecystectomy",
 "Steps": [
  {"Title": "Table tilted", "Actions": [{"Verb": "effect", "Effect": "table_tilt"}]},
  {"Title": "Fundus retracted", "Actions": [
     {"Verb": "grasp", "Tool": "grasper_lateral", "Structure": "gall_bladder", "Share": 0.92},
     {"Verb": "effect", "Effect": "liver_lift"},
     {"Verb": "retract", "Tool": "grasper_lateral", "Move": [-6, 35, 12]}]},
  {"Title": "Artery divided", "Actions": [
     {"Verb": "clip", "Tool": "clip_applier", "Structure": "cystic_artery", "Shares": [0.32, 0.46, 0.72]},
     {"Verb": "divide", "Tool": "scissors", "Structure": "cystic_artery", "Share": 0.59}]}
 ]}
```

- `Share` (0..1) is a place along the structure's centre line; the inventory says what the line runs from and to.
- `Move` is mm: patient's left, cranial, anterior. At most 60 mm.
- `divide_sheet` needs a `Line` the sheet lists. `dissect_off` takes an organ off its bed from `Share` to `ShareTo`
  in `Strokes` (1..40).
- A tube with `NeedsClosure` must have a clip or tie on each side of where it is divided.
- `bag` only after every structure in its `Frees` list is divided.
- Every grasper that grasps must be released by the end.
- `effect` names come from the inventory's `Effects` (e.g. `table_tilt`, `liver_lift`).

## Anatomy as data (a surgery the case's C# does not know)

A case binds structure names in C#. For anything else, pass an anatomy file (`anatomy_json` to `dump_inventory` and
`run_procedure`; flag `-surgeo-agent-anatomy`). Each structure names a soft body of the scene. Its centre line is found
from the body itself, and `FromNear` says which end the line starts at:

```json
{"Structures": [
  {"Name": "cystic_duct", "Kind": "tube", "Body": "Cystic duct", "LineFrom": "junction with the common hepatic duct",
   "LineTo": "gall bladder neck", "FromNear": "Common hepatic duct", "NeedsClosure": true, "HalfWidthMm": 1.2, "ReachMm": 5},
  {"Name": "calot_peritoneum", "Kind": "sheet", "Body": "Peritoneum over Calot", "SheetLines": 2}],
 "Effects": ["table_tilt"]}
```

Without a `Tools` list, every instrument of the scene is named by kind: `grasper_1`, `grasper_2`, `hook_1`,
`clip_applier_1`, `scissors_1`, `bag_1`, `suction_1`, `sealer_1`, `loop_applier_1`. The base knows the effect
`table_tilt`. A worked example: `Tools/Harness/cases/cholecystectomy/` (anatomy.json and procedure.json).

## Judging a play

- `plan_not_done` empty, the run finished (`player exit 0`), and the stills show each step done.
- For numbers (clipping, jumps, stretch, frame cost) run `regress` on the case instead; `gate(tag, case)` reads them.
- Don't change C# to make one surgery work. If a verb or structure is missing, report it: that's a gap in the
  generic layer (see `Docs/PLAN-ONE-WORLD.md`, Phase 4).
