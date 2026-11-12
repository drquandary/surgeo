---
name: lap-chole-freezes-p88
description: Lap chole long frames from p88 on (2026-10-19): no-physx flag, field worker cap, step 17 blend regather, step 8 surface probe cost
metadata:
  type: project
  modified: 2026-10-19T12:23:36.428Z
---

Follows [[lap-chole-freezes]]. Flags in use for perf runs: `-surgeo-lap-field-ahead -surgeo-lap-no-physx -surgeo-lap-field-workers 3` (all opt-in).

- `-surgeo-lap-no-physx` (1dea835d): Physics.simulationMode Script (all rigidbodies kinematic, 7 primitive colliders). p88: PhysX spikes gone, frames over 250 ms 202 (p87) to 54.
- `-surgeo-lap-field-workers N` (8d701f95): background organ field build jobs batched to use about N workers (StaticDistanceField.BackgroundWorkers; sync Build ignores it). p89: over 250 ms 54 to 37, step 17 30 to 12, checks equal or better than p88.
- p89 step 8 long frames (about 15, 230 to 270 ms): LapSurfaceProbe "Surface probe organs", a check only (runs with -surgeo-lap-tool-check), not sim cost.
- p89 step 17 (ports out, gas out) long frames: blend branch of RefreshField regathered triangles at once (FieldTrianglesNow) 166 ms on the main thread, 9 times; the lining alone also rebuilt 50 times at 40.5 ms main thread each. Fixed (98ad8889): with FieldAhead and the master ready the blend rebuild goes through StartPending (3 ms slices). p90: step 17 over 250 ms 12 to 2, checks equal p89. Left in step 17: one OrganGive ScopeClearance rebuild 287 ms, 153 frames over 100 ms, lining-only regather 37.6 ms a time 61 times (not sliced). p90 steps 1 to 10 timings quantized to 8.3 ms again (PC state).
- p91: slicing the steps 7 and 8 blend regathers through the whole cavity's triangles doubled step 9 gall bladder inverted elements (1161 vs about 630); kept only for _fieldWhole without BurstGather.
- `-surgeo-lap-burst-gather` (eedda0ca, opt-in): TriangleGather Burst jobs for the field triangles and the lining moved check (MovedLining was 25 of 41 ms). p93: lining rebuilds 2.3 to 5 ms (was 9 to 11), step 17 13 ms (was 41); blend regathers 16 to 19 ms (was 45 to 54). p93 hit the known bad static organ mode; p94 (same build and flags) matched p90 on every check, so variance. p94 vs p89: frames over 250 ms 37 to 24, step 17 12 to 2.
- `-surgeo-lap-field-first-ahead` (eedda0ca): first fields from the whole cavity's triangles in the background. p95: step 4 longest frame 1150 to 325 ms (the rest are frames with small measured costs); p95 was in the bad mode too.
- CORRECTED 2026-10-19: the "bad static organ mode" is not a separate outcome. Every run has the drawn gall bladder in FJ2821 segment V from step 8 to 14 (vertices near 2330, base 0): good runs most 2.5 to 2.9 mm, the others 2.8 to 3.6 mm, past the probe's 3 mm gate (p89 to p97). Steps 7 and 8 set which. See [[lap-chole-deterministic-runs]].
- Frame timings were quantized again through most of p90 to p93 (PC state); compare checks, and main thread ms from the Static field lines, not frame times.

Related: [[lap-chole-realtime-budget]]
