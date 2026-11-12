---
name: lap-chole-deterministic-runs
description: Lap chole run-to-run variance sources and the opt-in fixed-time test mode (e6503b2b); runs still drift from step 4
metadata:
  type: project
  modified: 2026-10-19T17:48:11.113Z
---

Scripted steps are counted in frames, but MeshBlend blends advance by Time.deltaTime (real frame time), ScopeClearance rebuilt by realtimeSinceStartup, background static fields swapped in whenever their jobs finished, and the cavity master gather was sliced by Stopwatch. So the same build and flags gave different anatomy run to run.

Opt-in test flags (e6503b2b): `-surgeo-lap-fixed-frame-time` (Time.captureDeltaTime = fixed step; ScopeClearance uses game time under a capture time) and `-surgeo-lap-field-deterministic` (StaticDistanceField.FinishFrames: organs 120, lining 15; master gather 700 triangles per ms of budget). Needs `-surgeo-lap-burst-gather` with field ahead. Fields waited for at fixed frames make long frames, so these are for checks, not perf numbers. Fixed game time also changes blend speed per frame, so its checks are a different baseline from real-time runs.

p96 and p97 (both flags): identical through step 3; first difference step 4 at 38.6 s, OrganGive line of sight need 5.4 vs 5.3 mm (cause not found). p96 ended under the segment V gate, p97 over it.

Related: [[lap-chole-freezes-p88]]

Segment V trace (3f9306fd): `-surgeo-owner-log` (p98: owner 9 SoftBodyRestSupport, 10 to 12 LapCholeSurgeon, 13 to 24 TissueBed bands) and `-surgeo-lap-particle-trace Gall_bladder:3498`. p99: that particle's bed hold target moved 7.6 to 21.6 mm away in step 9 (at times 5 to 7 mm inside the organ field) and it sat 2.2 to 4.2 mm in the organs from step 9 on. The probe CSV x, y, z are in PATIENT space (LapSurfaceProbe.Row uses patient.InverseTransformPoint), so they differ from the trace's world positions; the numbering matches (p100: particles 3495 and 3498, holds o9 and o22). The commit message of 3f9306fd wrongly suspects a mismatch. The bed holding the gall bladder into segment V is an older issue (TissueBed tooltips c39 to c47).

Cause found (9a30afd7, 2026-10-19): from step 10 the particle sat frozen 2.8 mm in the liver and 3.7 mm behind the lining. LapStrainLimit (AfterStep 1001) runs after the solver's field jobs and nothing pushes out after it in field-only mode (suspected cause). `-surgeo-lap-field-pair N` (one in-solver job, extra rounds where both fields push): p101 no change. `-surgeo-lap-field-last` (FieldLastWord after the strain limit, 0.17 ms a body step): p102 static organ probe 0 in steps 9 to 14 (p97 5 to 283), but inverted elements about 25 % higher in steps 10 to 16 and extension 9 vs 7.5 mm. One run; repeat before making it default. Next idea: keep the strain limit from moving particles deeper into the fields.
