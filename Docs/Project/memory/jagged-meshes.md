---
name: jagged-meshes
description: Why lap chole Calot cut strips looked saw toothed (sheet over-stretched up to 12x where cut), what failed, and the fix: Calot solver strain limit fda6487f (2026-10-23)
metadata:
  type: project
  modified: 2026-10-23T18:11:52.786Z
---

Started 2026-10-23 after the user asked to fix jagged meshes (layers passing through belongs to [[general-collision-design]] / anti-clipping thread).

- mv1 purple flat shards near the duct were the lining baring the portal vein, fixed by 82d4a19b. GPU LSM video's crumpled gall bladder is that solver only.
- What stays jagged (mv19 on): the cut Calot peritoneum strips, a 1 to 3 mm sawtooth along the cut rims, steps 10 to 14.
- jg1 (82a34542, committed, not pushed): Calot sheet 32x12 instead of 16x6 (429 columns). About +0.5 ms a frame. Look barely changed; kept (helps anti-clipping).
- jg2: draw-only Taubin smoothing in LayeredTissueRenderer (-surgeo-layered-smooth): teeth stayed, renderer 1.2 -> 4.1 ms a frame. Reverted; copy in SurgeoTest\jagframes\LayeredTissueRenderer.smooth.cs.
- c8458c3d: LapCholeSurgeon.LogIncisionTeeth logs "[Surgeo] Lap surgeon: incision teeth" after step 10 and the duct's peritoneum. sd23: paths zigzag at rest already (mean 0.2 to 0.4 mm, points 0.1 to 0.4 mm apart), now 1 to 2.8 mm. So the cause is the cut path in rest space (blade crossing a stretched or crumpled strip), not the drawing.
- jg4: straightening the cut path in rest (-surgeo-cut-straighten, script jagframes\apply_straighten.py) did not help; reverted.
- Real cause (c30bde4b log, jg5): incisions are 0.3 to 6 mm at rest but 2 to 15x longer now. The Calot sheet is hugely over-stretched where it is cut (likely from step 8: root pins stay while the liver lift raises gall bladder and duct).
- FIX fda6487f (committed, not pushed): LapCholeSurgeon gives Calot.Body its own SolverStrainLimit, MaximumStrain 0.5 default (-surgeo-lap-calot-strain-limit, below 0 off). jg6 vs jg7: longest incision 11.7x -> 1.7x rest, largest tooth 15.3 -> 1.4 mm, frame costs unchanged. Frames jagframes\pair_jg76_*.jpg; strips look somewhat cleaner, not a dramatic change.
- LayeredTissueRenderer draws particles directly; "Script LayeredTissueRenderer LateUpdate" about 1.1 ms a frame for all four layered bodies. lap_chain_jv adds probes (LapJumpProbe about 17 ms), so compare frame costs only between lap_video2 runs.
- Device folder grants were refused by auto mode; desktop-commander (PowerShell) on the PC works for reading, ffmpeg frames, writing scripts.

Related: [[surgeo-pc-workflow]], [[soft-contact]], [[lap-chole-realtime-budget]]
