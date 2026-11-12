---
name: general-collision-design
description: Design (2026-10-19) to replace lap chole's collision fix-up layers with general in-solver rules for every surgery; plan, what is built, harness flags, gate results
metadata:
  type: project
  modified: 2026-10-20T14:32:57.083Z
---

Design at /mnt/project-files/design/general-collision-design.md. The user wants no-clipping to just work for every surgery, built into the harness.

Harness (integrate, not pushed): `-surgeo-clip-audit DIR`, `-surgeo-fuzz SEED`, `-surgeo-anatomy-bake DIR`; gate Tools/ClipAudit/clip_gate.py RUN [BASE]. Scripts in C:\Users\jeffr\SurgeoTest: clip_baked.ps1 / clip_def.ps1 TAG SEED CASES "EXTRA"; tests `unity_run.ps1 TAG tests-play -testFilter X`.

Gate: baseline bf1 now (was cb2); fuzz against [BASE_X_fuzz, BASE_X]. Noise is large (app step 11 jumps 37k to 49k on same code).

Findings:
- Step 4 part 1 (2026-10-20, ec122e2c): HoldTargetJob (StaticDistanceField.cs) puts point-hold targets out of the body's two fields before the substeps, on the solver's copy (no restore needed), hand-over to the particle past 4 mm (-surgeo-hold-far). Holds that tie on purpose are skipped via SoftBodyObject.AnatomyTieOwners: embed (joined ends), Ligature loops/clips, SheetAnchors root pins. Squeezed targets are left. On for the chole's four bodies only (app got +25 % jumps at step 11); -surgeo-hold-project does all.
- Step 5 part 1: SolverStrainLimit runs LapStrainLimit's jobs in the last substep before collide/fields; default with -surgeo-lap-field in chole (-surgeo-lap-strain-post-step for the old).
- Baked organ field bug (fixed 2026-10-20, 9be46586): organ and lining composes shared one brick list, so the organ field was a copy of the lining's in every baked run before that. OverlapCensus ("[Surgeo] As built overlaps") now shows them differ. bf1 (fix) is the new baseline: chole passes vs cb2, app within noise.
- Lattice field push (LSM trial idea) in XPBD, tried and dropped (fs1, fs2): pushes spread to rest-grid neighbours (4 mm) after the field jobs. App drawn jumps up 3x after cuts. Code in SurgeoTest\field_spread_trial.
- Defaults (bdda0bba, 2026-10-20): the gated field flags are now the defaults in both lap surgeries; -surgeo-lap-legacy gives the old path, -surgeo-step-no-overlap the old FixedUpdate step. clip_def.ps1 TAG SEED CASES runs with no field flags. Back to back app: defaults 37.8 ms vs flags 37.3 ms. Same-config runs at other times of day were 52 ms: compare frames only back to back.
- As-built "behind the lining" tubes (artery to 12 mm, duct 5.5, Calot sheet 8.6) are anatomy under the peritoneum, not data errors: keep Base for them; Rule 3 settling only matters for the small organ overlaps (1 to 4 mm).
- TissueBedHolds test fixed with tb.LetGoSeconds = 0 (2ccdd5db).
- Deleted (f3ed1dc1, 2026-10-20): LapStaticBoundary, LapHoldGuard, LapStrainLimit, LapBoundaryStep and -surgeo-lap-legacy. ns1 is the baseline after it. Chole still needs LapSpeedLimit's step caps: without them and the field last word (ns2) its jumps exploded.
- Solver step caps (2027ab52, 2026-10-21, default): FieldPairJob last word then StepCapJob after the substeps (SoftBodyObject.LastWordInStep, StepMoveCap/StepChangeCap 1 mm and 0.5 mm per 20 ms, MaxVelocity 0.3), set for every field body (leaving ones too) in LapSurgeonBase.BindFields; LapSpeedLimit and managed FieldLastWord deleted. sc5 vs ns1: drawn jumps 0 in all runs (app was 80.7k), clipping down, about 3 ms a frame off the main thread. sc5 is the new baseline. -surgeo-solver-no-step-cap opts out.
- The per-case SoftBodySurfaceContact (StaticContactBodies) is still needed: with -surgeo-lap-no-static-contact behind-lining went 4x and jumps came back (sc4).
- CT case s1086 runs on the shared harness with no case code (ct2 on 2027ab52, merged into ct-patient-import as e8ec0d51): script in_organ_new 142k, behind_lining_new 151k (template chole 102k and 45k), fuzz in-organ 20 % under ct1, jumps 0. Its behind-lining excess is the open item.
- Not yet done: settle overlaps at import (no rest-rebuild API).

Related: [[lap-chole-realtime-budget]], [[lap-chole-static-field]], [[surgeo-pc-workflow]]
