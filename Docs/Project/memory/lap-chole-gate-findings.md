---
name: lap-chole-gate-findings
description: What fixed or did not fix Surgeo lap chole gate failures (behind the lining, step 12 clips), runs j34v to j38v, 2026-10-17
metadata:
  type: project
  modified: 2026-10-17T12:53:03.867Z
---

Findings from the lap chole gate work (see [[surgeo-pc-workflow]]):

- Samples "behind the lining" with "field 2 ''" and "0.0 mm from where it was last kept" mean the static boundary's 1 mm per look limit (MaxMove) held the particle in the wall. MaxMoveWall = 4 mm (commit 542e951f) cleared step 8 (artery 4.2 to 1.4 mm) and step 10 (gall bladder 9.0 to 1.1 mm) in j36v with 0 drawn jumps.
- Slowing the step 8 liver lift (2 s, 5 s, 9 s) did not help.
- Step 12: from the epigastric port, no share of the cystic artery from 22 to 76 % has the clip applier's shaft clear of the static anatomy (PoseClear), so a clear-place search is useless. The lining's give need grew 5 mm a frame as the applier came up, the lining (given at up to 200 mm/s) went over Calot's sheet, and the static boundary then took 13 s a frame (the run all but stalled). Fix tried in j38v: applier approach 4x slower (commit 63e31d88).
- Steps 13 to 19 had not been observed with current code as of j38v.

- Step 9 tear (p39, 2026-10-17): the hold guard put each pouch grasp target out of the static fields on its own, one 29.6 mm onto the lining, and the wall between neighbours stretched 29 mm. GraspFar 4 mm (54e03575): 29 to 7.75 mm. Left: bed holds (o22, 1e-5) 24 mm from their particle while the pouch is drawn; 215 bed-held elements invert at 45 s in step 6.
- LapSpeedLimit (step move cap) is not behind the tear and costs about 1 ms; with it off (p38) drawn jumps stayed 0.

**Why:** each recorded run costs about 75 min to reach step 12, so knowing what failed saves whole runs.
**How to apply:** check these before trying lift timing or clip placement again.
