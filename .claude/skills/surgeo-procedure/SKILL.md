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
- A sheet with `Through` (a ligament between two organs, e.g. the gastrosplenic ligament) must end in two pieces or
  more when divided: `divide_sheet` goes along its line again (1.5 mm to each side) while it is whole, and the plan
  check counts it under "divided but not through" if it stays whole. A sheet only opened along its lines (the
  peritoneum over Calot's triangle) leaves `Through` off.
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

Places (`FromNear`, `AcrossFrom`) are a scene object's name (or part of it), or a point on a structure listed
earlier in the file, `name@share` (`appendix@1` is the appendix's tip, `appendix@0` its base). More fields:

- `FromNear` also picks the body when several are named like `Body` (the ileum is in parts): the one nearest the place.
  On a sheet it orients each line across it too.
- `AcrossFrom` (sheets): `line_1` is the line nearest this place, `line_N` the farthest.
- `From`, `To`: the part of the centre line the structure covers (shares), e.g. the 30 % of an ileum nearest the appendix.
- `CutHalfMm`, `CutSteps`: the blade's half length and sweeps when the tube is divided.

Without a `Tools` list, every instrument of the scene is named by kind: `grasper_1`, `grasper_2`, `hook_1`,
`clip_applier_1`, `scissors_1`, `bag_1`, `suction_1`, `sealer_1`, `loop_applier_1`. With one, each tool names a scene
instrument by `Object` (part of its name). The base knows the effect `table_tilt`. Worked examples:
`Tools/Harness/cases/cholecystectomy/` and `Tools/Harness/cases/appendectomy/` (anatomy.json and procedure.json).

## Judging a play

- The run finished (`player exit 0`), and the stills show each step done.
- The log's `Plan check` lines (one per structure, then a total) and the gate's four plan metrics are all 0:
  `plan_not_done` (actions the runner could not do), `plan_not_through` (divided but still in one piece),
  `plan_unclosed` (divided without its clips or ties), `plan_collateral` (incisions in a structure the procedure never
  set out to cut).
- For numbers (clipping, jumps, stretch, frame cost) run `regress` on the case instead; `gate(tag, case)` reads them.
- Don't change C# to make one surgery work. If a verb or structure is missing, report it: that's a gap in the
  generic layer (see `Docs/PLAN-ONE-WORLD.md`, Phase 4).
