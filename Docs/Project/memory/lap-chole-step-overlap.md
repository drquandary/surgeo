---
name: lap-chole-step-overlap
description: Surgeo soft body step overlapped with drawing (-surgeo-step-overlap), and an exact active-set strain limit that was tried and reverted (2026-10-18)
metadata:
  type: project
  modified: 2026-10-18T02:43:02.151Z
---

`-surgeo-step-overlap` (SoftBodyManager, commits 6049fece and b3e867ee): moves the engine's FixedUpdate scripts system to just after LateUpdate, begins the soft body step there, finishes it at the start of PreUpdate, then runs the post-step scripts (order over 1000: LapStrainLimit, LapJumpProbeMidStep, StretchTracePost, GallbladderCensus, LapBoundaryStep, LapStepCapAfter, LapJumpProbeAfterStep, LapHoldGuardRestore) through SoftBodyManager.AddAfterStep. One step a frame. A new post-step FixedUpdate script must register with AddAfterStep or it runs before the step in overlap mode. WaitForFixedUpdate coroutines (the surgeon's cuts, SealCut) must run after the finish too: in p62 they ran mid-solve and broke the checks; ScriptRunDelayedFixedFrameRate now runs in PreUpdate after the finish hook. p68 (checks on) matched p58 within noise and was 1 to 4 ms faster a frame.

p61 (checks off, overlap, plus the active strain limit): main thread solver wait 12 to 2.4 ms (step 7), steps 4 to 9 2 to 6 ms faster, step 10 same (62.8), 11 to 14 1 to 5 ms slower; Lap surgeon field refresh grew 2.5 to 7.4 ms in step 10 (cause not found; suspected worker contention). 8 cores, 16 threads (i7-11700KF).

Active-set strain limit (only links/tets that can act, bit for bit equal: p59, 67,800 projections, 0 particles different): faster in light steps, slower in step 10 (distances 2.3 to 4.3 ms) plus 0.8 ms adjacency build; reverted, code kept at C:\Users\jeffr\SurgeoTest\StrainLimitJobs_active.cs.txt.

Run flags: checks off = OFF list `LapStaticBoundary,LapBoundaryStep,LapJumpProbe,LapSurfaceProbe,LapToolProbe,GallbladderCensus` with `-surgeo-lap-field -surgeo-lap-field-only -surgeo-perf-loop`; without the field flags the static contact path runs (7 ms more, p60, not comparable).

Runs are not deterministic (body particle counts differ by run); surface probe counts vary by about 1 to 2 between identical runs. Step 10 "behind the lining" was 18 to 19 (p53, p55) and 27 to 28 (p58, p59) with no code cause found, most depth unchanged (5 mm).

p69 to p72 (checks off, overlap): steps 3 to 19 2 to 5 ms faster than p56, step 10 3 to 4 ms slower (65.8). PhysX's fixed update moved after the finish (495fc62a): its 7.8 ms at the frame start only moved into the finish wait, no net gain. StepOverlapFinish includes the after-step scripts (strain limit 7.5 ms), not only the job wait. `-surgeo-solver-timeline` (p72, step 10): gall bladder chain 22 ms from scheduling (5 ms alone), 417-particle body 9.5 ms (1 ms alone), suspected job queueing behind rendering's jobs; main thread waits about 10 ms in all. OrganGive ways: first-hit exit kept (6ed287b4, tiny gain); a gather box sized to the asked push gave nothing (p71), reverted.

Related: [[lap-chole-realtime-budget]], [[lap-chole-fixed-step]]
