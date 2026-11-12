---
name: lap-chole-realtime-budget
description: Real-time is a hard requirement for Surgeo lap chole; current frame costs by step, what was sped up, and what is left (2026-10-18)
metadata:
  type: project
  modified: 2026-10-18T01:05:22.638Z
---

The user said (2026-10-17) the goal is real time; a physics fix that is slow is useless. Budget 33 ms a frame (30 fps), 11 ms for VR.

Tool: `lap_perf.ps1 TAG build|nobuild OFFLIST wallsec phases|nophases '"flags"'` (no recording, game time fixed at 1/30 s a frame). Compare only runs with the same checks on or off: worker threads are shared with rendering, so solver wait times differ by config (checks-off p54 soft body 14 to 16 ms, checks-on p50 10 ms, same code).

Checks-off medians, p54 (2026-10-18, with -surgeo-fixed-step-ms 33.3333): steps 1 to 9 23 to 40 ms (step 2 39.5), step 10 61.6, 11 32.9, 12 52.9, 13 43.3, 14 36.0, 15 31.3, 16 29.6. p1 (start) was 92 to 642.
Step 12 now: soft body 14 (job wait 10), OrganGive 11 (press 5.6, ways 3.5, write 5.3), rendering main thread 10, strain limit 5.7 (16 passes always run, never feasible), hold guard 4.4, LapSurgeonBase LateUpdate 3.1, TissueBed 1.9. Render thread 20 to 24 ms, GPU 11 to 25 ms.

Done so far: Burst strain limit, OrganGive, TissueBed place, MeshBlend; contact caches; late strain pass off; small solver colours in serial runs (412fb072); ScopeClearance soft grid 3.2 to 1.0 ms (5cfdb2e5). Solving every colour serially was slower (p44). See [[lap-chole-fixed-step]] for the fixed step.

**Why:** the fix-up layers (C# after each step) were added one per jump or clip fix and they, not only the solver, make it slow.
**How to apply:** judge any new anti-jump or anti-clip fix by its frame cost too. Related: [[lap-chole-gate-findings]], [[surgeo-pc-workflow]]
