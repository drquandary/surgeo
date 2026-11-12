---
name: lap-tool-press
description: Tool press limit, camera push cap and goal search for lap instruments (user's "tools pass through everything"): flags, results, why scripted goals need tissue clearing
metadata:
  type: project
  modified: 2026-10-22T03:04:23.098Z
---

User (2026-10-21): instruments must not plough through tissue or shove organs; wants planning of open paths so nothing gets smushed. Committed opt-in in 40cc02bd (integrate, not merged to ct yet).

- `-surgeo-tool-press` (LapInstrument.PressOnGive): draws a tool back along its shaft while OrganGive.NeedOf it is over 6 mm (`-surgeo-tool-press-mm`), 2 mm a frame, 30 mm at most. Spares tools at work (Holding, Active, Jaw > 0.05) and MustReach (set in LapSurgeonBase.Way when the plan is Blocked); `-surgeo-tool-press-working` presses them too. Never re-places a tool moved by other code (InsertInto/Withdraw set transforms directly; re-placing snapped it back into the body).
- Results vs no press: without the MustReach rule the appendix improved a lot (anatomy_in_tool 486 vs 2370, in_organ_new -15 %) but the chole's behind-lining tripled: the hook (Calot's), clip applier and scissors were held 20 to 30 mm short of their work. With MustReach (sq3) scripted runs are at baseline because every pressing tool was on a blocked goal; app fuzz better on in_organ and anatomy_in_tool but soft_in_soft_new doubled. Left off by default.
- `-surgeo-give-sight-mm 8` (camera line of sight push cap): no measurable gain (sp4, sp6). `-surgeo-lap-clear-goals` (InstrumentPath.ClearGoal, moves a blocked goal up to 12 mm): raised chole behind-lining, appendix never found a goal. Both off.
- Shaft in tissue per blocked goal (sq4 log, "mm of its shaft in or near tissue; from the other ports"): app endoloop/sealer/scissors 40 to 88 mm through bowel from their port, other ports 8 to 36 mm; chole hook 12 to 32 mm, clip applier 4 to 16 mm. OrganGive pushes at most 60 mm, so the rest stays in the shaft (anatomy_in_tool).
- Broad push (-surgeo-give-core-mm 20 -surgeo-give-reach-mm 80, sr1): worse everywhere (app in_organ_new +24 %, chole behind-lining +34 %) and +9 ms a frame. Dropped.
- Root cause: the scripts send tools to goals whose straight line from their port passes 12 to 36 mm of tissue (chole 23 blocked vs 8 around; app all 19 blocked). Next step is planning that gives a clear line: another port, or tissue retracted first.
- OrganCorridors (Core/Tissue, not committed; builder skips with -surgeo-no-corridors): at the table tilt moves bowel out of 2 cm ways from each working port to LapCase.CorridorTargets. Pushing each vertex radially out of the line (sd1) opened bowel round the shaft, so shafts still ran inside ileum. Moving each connected piece to one side (sd2) mostly cleared ileum from the shafts (in_organ_new -12 %, anatomy_in_tool -20 % vs sc0), but behind_lining_new went 5x: the cleared space let the lining reach the posterior wall, and it ran through the soft appendix and mesoappendix, which lie in wall fat. Fix committed 9427dc14 (integrate): CavityLining.SoftOpensWall + SoftOpenReach 4 mm (cavity opens round soft bodies; old lining with -surgeo-lining-through-soft). Appendix sd6 vs sc0: behind_lining_new -30/-47 % (scripted/fuzz), scripted in_organ_new +11 %. Chole sd7 vs sd8: behind new -74/-14 %, in_organ_new +34/+7 %, soft_through -64 % fuzz. 5890f365: LapCase.LiningSoftReach, appendix 8 mm (behind new another -43/-36 % vs 4 mm), chole 4 mm (8 mm gave fuzz in_organ_new +49 %). Corridors now opt in (-surgeo-corridors); at 8 mm corridors still doubled fuzz behind-lining and soft_in_soft (sd9 vs sd10); with the new lining (sd5 vs sd6) anatomy_in_tool -23/-12 %, behind_lining_new +18/+55 %.
- Shafts still pass 30 to 60 mm within 4.5 mm of unnamed "organ surfaces" after clearing; not yet identified.

Related: [[soft-contact]], [[general-collision-design]], [[surgeo-pc-workflow]]
