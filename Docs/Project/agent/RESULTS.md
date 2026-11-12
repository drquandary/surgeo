# Surgery agent: planning from the anatomy (first results, 2026-11-09)

Offline check on the lap chole anatomy (the baked fields from the PC, with the gas dome put on; before the table
tilt and the liver lift, no soft bodies; tools counted 5 mm thick). Nothing has been compiled in Unity or run in the sim yet.

## Why the scripted surgeon runs into things

1. Each tool has a fixed port and a fixed point to go to. When the straight line from that port to that point passes an
   organ, no way of moving the tip helps, and the script then goes straight through. As built, 7 of the 8 lap chole
   tasks are blocked from the script's ports (109 mm of shaft in tissue, mostly liver segment IV from the epigastric port).
2. The path check treats the shaft as a line with 0.5 mm to spare. A 5 or 10 mm shaft that "passes" is in tissue.
3. The check forgives the first 6 cm of every shaft as "abdominal wall". The wall is 2 to 3 cm, so an organ lying under
   the port is forgiven too. With the wall measured per port, no planned way passed tissue; with 6 cm, 5 of 73 old ways did.
4. The only way round an obstacle it knows is: draw back, one turn, push in. It never goes round the side.

## What the new code does

| | Script | Planner |
|---|---|---|
| Tasks blocked, same four ports | 7 of 8 (109 mm) | 6 of 8 (102 mm) |
| Tasks blocked, planner picks 3 port sites out of 126 on the wall | | 0 of 8 |
| Moves between reachable points that are not straight (82) | 34 give up and go through | 10 give up |
| Least distance of the shaft's axis from tissue on the ways found | 0.1 mm | 2.9 mm |

- `AccessPlanner`: from a task list (hold this, clip that, no coordinates of how to get there) it picks the port for each
  tool, moves the contact point a few mm when that clears the line, keeps a holding grasper in its port, and can choose
  the port sites themselves. What stays blocked comes back with the organ in the way, which is the cue to retract it first.
- `PivotPathPlanner`: searches every pose the port allows (sideways and in depth at once). Cost: about 1,400 to 5,000
  clearance samples for a move (median), once per move, and it can be spread over frames (`Begin`/`Step`). Nothing per frame.
- 8 unit tests pass (`SurgicalPlannerTests`).

Correction (same day): the first version of this table said 3 of 8 for the same four ports. That let the 10 mm clip
applier use a 5 mm port. With the port width as a hard rule it is 6 of 8: with the script's four ports, two of them held by
graspers, there is almost nothing to reassign. The gain comes from where the ports are put (0 of 8), not from swapping tools.

## Not done yet

- Wiring into the sim (LapSurgeonBase.Way and the port set-up), behind a flag, then a gated run on the PC.
- Planning on the live anatomy (tilted, liver lifted, soft bodies), and planning the retraction when every port is blocked.
- The step runner that turns a procedure description into actions for any surgery. Today's code is the part that decides
  where to enter, what to touch and how to move; the steps themselves are still the lap chole script.
- The planner's own port sites are not checked for surgical sense (it put the fundus grasper left of the midline).

Raw output: offline/out.txt. Code: Assets/Surgeo/Core/Tissue/, tests in Assets/Surgeo/Tests/Core/.

## In the sim (2026-11-10)

Planner wired into the lap chole surgeon behind `-surgeo-agent` (worktree `E:\SurgeoWork\Surgeo-agent`, branch `surgery-agent`, commit 1d8e1942, not pushed). One full recorded run each; the PC was shared with other builds, so frame times are noisy.

| | Original ports, script | Original ports, planner | Planner's port site, script | Planner's port site, planner |
|---|---|---|---|---|
| Moves with "no clear way" | 44 | 1 | 44 | 6 |
| Anatomy inside a tool (samples) | 281 | 0 | 17 | 0 |
| Soft tissue behind the lining | 19,332 | 3,843 | 31,112 | 3,206 |
| Soft through another soft surface | 238,719 | 102,792 | 272,617 | 91,483 |
| Longest tissue stretch | 73 mm | 21 mm | 63 mm | 20 mm |
| Soft tissue inside an organ | 9,829 | 17,206 | 11,076 | 13,803 |
| Frame median | 49 ms | 57 ms | 50 ms | 48 ms |

- Planner cost: 47 plans a run, most under 1 ms, 8 to 10 needed a search; worst single plan 114 ms (original ports) and 31 ms (new site). The search can be spread over frames (Begin/Step) but is not yet.
- Worse with the planner: soft tissue inside an organ in steps 9 to 13, shallow (at most 1.8 mm). Cause not yet found.
- Moving the port did not help on its own, and with the planner it gave more fallbacks (6 vs 1). The offline site choice used a rough skin model.
- 8 unit tests pass in Unity play mode.
