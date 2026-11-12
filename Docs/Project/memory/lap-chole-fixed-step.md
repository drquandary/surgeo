---
name: lap-chole-fixed-step
description: Surgeo lap chole fixed step: 20 ms project default ran 1.67 fixed updates a 30 fps frame; the 33 ms option, its checks, and the OrganGive ease bug it exposed
metadata:
  type: project
  modified: 2026-10-18T01:05:29.287Z
---

TimeManager fixed step is 20 ms, so at 30 fps every fix-up layer ran 1.67 times a frame. `-surgeo-fixed-step-ms 33.3333` (SurgeoPlayerAutomation, commit 412fb072) gives one fixed update a frame and raises soft body substeps by the ratio (6 to 10, same substep). Steps 5 to 12 got 7 to 17 ms faster (p45 vs p43, checks off). One 33 ms step a frame is the lap chole default (LapCholeSurgeon.Awake, commit e8381662; -surgeo-lap-fixed-step-ms N overrides, 0 keeps the project's 20 ms); the user confirmed this choice on 2026-10-18. For VR or 60 Hz display a 33 ms step would need interpolation.

LapSpeedLimit caps scale with the step (ReferenceStep 0.02 s: move cap times the ratio, change cap times its square). Unscaled, the 1 mm cap held tissue to 30 mm/s at 33 ms.

The longer step exposed a latent OrganGive bug: the ease skipped a vertex still at its drawn place without keeping it in Off, so when its push ended it snapped to its basis (liver segments V and VIII 1.9 mm in a frame, 2 drawn jumps, step 12, runs p47 to p52). Fixed in 5cfdb2e5; p53 checks-on with 33 ms: jumps 0, other checks as p50. Found with `-surgeo-organ-trace FJ2821 -surgeo-organ-trace-vertex 5762 -surgeo-organ-trace-from 121`.

Checks-on comparison script: C:\Users\jeffr\SurgeoTest\lap_compare.py LOG_A LOG_B (per step ms, drawn jumps, surface probe counts, census worst).

Related: [[lap-chole-realtime-budget]], [[lap-chole-gate-findings]]
