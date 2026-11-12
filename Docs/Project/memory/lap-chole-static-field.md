---
name: lap-chole-static-field
description: In-solver static distance field replacing LapStaticBoundary for Surgeo lap chole (runs p13 to p18, 2026-10-17): design, what failed, flags
metadata:
  type: project
---

Goal: replace LapStaticBoundary (about 330 ms a frame, fights physics) with a constraint inside the Burst solver ([[lap-chole-realtime-budget]]).

- Flag `-surgeo-lap-field` (LapSurgeonBase.RefreshField). Run with `lap_perf.ps1 TAG build LapStaticBoundary,LapBoundaryStep 10800 nophases '"-surgeo-lap-field -surgeo-perf-loop -surgeo-gb-census -surgeo-lap-tool-check C:\Users\jeffr\SurgeoTest\probe_TAG"'`.
- StaticDistanceField.cs: two fields, organs (Band 8 mm, chamfer past band) and lining (Band LiningBackReach+2 mm, gas past band). Rebuilt in the background when BlendVersion changes. Each particle keeps its first as built depth (Base).
- Bound to every drawn soft body (gall bladder, cystic duct, cystic artery, Calot peritoneum), not just _staticContacts (that is only the gall bladder).
- With the boundary off, LapHoldGuard did nothing (it needs boundary.HoldPlace), so stiff holds pinned the cystic artery 9.5 mm behind the lining in step 8 (identical p14 to p16). Now it places targets out of the fields (StaticFieldPlaces, Burst).
- p17: the fields saw nothing past 3 mm where the probe saw 9.5 mm behind the lining; suspected the 8 mm band plus carried sign. p18 tests the 16 mm lining band.
- Results so far: p14 cut "gall bladder in segment V" at step 12 from 36 samples to 1; behind-the-lining at steps 8 to 12 not fixed yet.

- Sign seams (p36, 2026-10-17): gall bladder particles 7 to 14 mm behind the lining sat where the lining field's gradient was 2.5 to 7.3 long (a seam, or the gas set beyond the 16 mm band); the push went the wrong way. Fixed in 0da11fa6 (unsigned distance and nearest cube's sign when the gradient is over 1.5). Field-only behind-lining samples: step 9 60 to 0, step 10 61 to 22, step 12 80 to 67.
- Runs are not deterministic (p33 and p36, same build and flags, differ by tens of samples): compare several runs or large effects only.
- Step 8 (liver lift) overstretches the gall bladder in every run (census: 400 to 900 inverted elements, an edge 3 to 29 mm over rest) and no gate checks it.

**Why:** each run costs about 20 min to reach step 12; these were the dead ends.
**How to apply:** read the "[Surgeo] Static field look" lines (what the field sees) before changing the field again.
