# Surgeo master open-defect list

One list for the whole project. It lives in the repo next to the code, so it moves with every commit.
Last full audit: 2026-11-14, from every thread's latest report (to 2026-11-13 evening), the project notes in
`Docs/Project/memory`, and the newest logs on the PC. Combined-build check: regression run `fs1`
(`Tools/Regress/regress.ps1`), results in the "Verified in the combined build" column once it lands.

How to read the status column:
- **Open**: seen in the latest run of the branch that owns it, not fixed.
- **Fix written, not merged**: code exists on the PC but is not in this tree.
- **Claimed fixed**: fixed in a thread's own run; still to be confirmed in the combined build.
- **Paused**: stopped on the person's say-so.

Real-time rule (2026-10-17): every fix is judged by its frame cost too. Budget: 33.3 ms median per step (30 fps).

## Verified in the combined build (regression runs fs1 + fs2, 2026-11-14)

All three scenes build from this tree and play to the end (chole 19/19 steps, CT body 19/19, appendectomy 17/17).
Numbers are now the locked floor in `Tools/Regress/baseline.json`.

| Scene | Clipping (soft in static / behind lining / cannula in soft) | Drawn jumps | Gall bladder stretch | Frame median, worst step (warm) | Filled organs (inside splats) |
|---|---|---|---|---|---|
| Chole | 207-236 / 271 / **14 (new: 0 in dw54)** | 324-358 (dw54 342) | 31-38 mm | 41.8 ms step 7, 34.6 ms step 8, rest <= 33.4 | 382,290 |
| CT body | 265 / 270 / 0; wall past cannula 75 | 148 | 28 mm | **41.7 ms in every step (not real time)** | 704,737 |
| Appendectomy | 0-197 / 113-137 / 0 | 3,613-4,757 | n/a | 33.3 ms | 374,780 |

- The merges did not break anything the threads had fixed: chole clipping, jumps and filled-organ counts match dw54.
- **New in the combined build:** chole "cannula in a soft body" 14 (dw54: 0). Likely from the agent thread's port siting
  (merged in); not yet traced.
- The first run after a fresh build is much slower in the early steps (chole step 2: 100 ms cold, 33 ms warm). The
  check now does a warm-up run first.
- Appendectomy numbers swing a lot between identical runs (soft in static 0 vs 197, jumps 3,613 vs 4,757), so its
  floor is the worse of the two.
- Stills show no hole or dark wedge at any step in the three scenes (largest black patch 502 px). The dark wedge
  (A3) may still flash between stills; the check only looks at one frame per step.

## One-world plan, Phase 0 (2026-11-19, run w0 from D:\SurgeoWork\Surgeo-world)

Chole rebuilt from a fresh D: tree (Library seeded from Surgeo-ctworld) reproduces the fs1+fs2 floor: every clipping,
jump, fill and hole number within its slack; gall bladder stretch 30.5 mm (floor 38.1). The gate's one "worse" line,
steps 2 and 7 at 50.0 ms, is vsync rounding (frame costs land on 16.7 ms steps and a step near 33 ms flips to 50 run to
run); timing runs now turn vsync off (`-surgeo-vsync 0`, regress_run.py). New numbers in regress.py from the solver's
own stats: `world_overlap_half` 276, `world_overlap_one` 1.4, `world_deepest_mm` 1.27 (chole w0).

Findings while doing it:
- **B3 happens only in recorded runs.** aw3's 10 to 14 s frames at step 10 come before the first cut sweep, in the
  recorded run only (lvid_aw3); the same build without recording cuts the mesoappendix at a 31.6 ms median (lperf_aw3,
  sweeps 28 to 73 ms each). It is the recording path, not the solver's cut.
- **A8's "soft in static" is partly a measuring artifact.** LapSurfaceProbe finds the old soft bodies inside the static
  organs' meshes as built; in the particle world those organs move (the tilt slides them), so a body can count as
  inside where the organ no longer is. All w0 rows are from step 15 on: the bagged duct piece drawn crossing stomach,
  colon and liver segment V on its way out. The world's own overlap numbers above are what A8 means in the paper's
  method.
- **A15 (new): an orange cone of tissue rises round the cystic duct and artery** to the gall bladder's neck from step 8
  (w0 stills 08a to 13). Probably the lining over the portal triad: CavityLining keeps its cover over the hilum's
  vessels and ducts (`KeepCover`: Artery, Vein, Bile looks) while it opens 4 mm round the soft bodies, so it forms a
  band from the duodenum up to the hilum. That is the hepatoduodenal ligament, real anatomy, but drawn as a smooth
  cone in the wall's orange. Check what it is before changing anything (a fatty yellow-white colour and a flatter fold
  would read right).

## One-world A/B runs (2026-11-19 evening; each switch alone against the same build's baseline)

Frame costs now without vsync (real costs): chole steps 29 to 40 ms, step 2 58 ms (the insufflation blend, 16 ms on
the CPU); appendectomy 22 to 27 ms, step 2 42.6 ms.

| Switch | Scene, run | Result | Keep? |
|---|---|---|---|
| `-surgeo-dissect-world-grid count` (paper's grid) | chole w1grid | over-full cells 0; overlaps past a radius 0.4 (w0 1.4); rest level; no extra cost | yes |
| same, with the ileum back on the fine lattice | app w2grid | jumps 8,570 (base 2,591), behind lining 1,267 (112): the fine solid ileum is worse even with no overflow | keep the ileum coarse |
| small bowel (proximal ileum, jejunum) into the world | app w2bowel | the hollow-mesh bowel's see-through lattice and stripes gone (stills 07, 09); clipping level; frame level; pairs overlapping 1,165 (base 235: loops touching at rest) | yes (A1) |
| same | chole w1bowel | clipping level or better, attached gall bladder stretch 8.4 mm (w0 13.4) | yes |
| `-surgeo-dissect-world-tilt-gravity 0.2` | chole w1tilt | jumps 310 (355), overlaps 244 (276), level elsewhere; the bowel moves a little more, not off the field yet | yes; try more force (A6 open) |
| `-surgeo-dissect-world-clip-squeeze` | chole w1clip | 6 clips on the tubes' particles; numbers level; clips sit tighter on the duct (still 13) | yes (A11) |
| `-surgeo-dissect-world-grasp` (first version, 7 to 10 mm held rigidly) | app w2grasp, chole w1grasp | jumps and overlap a little better, but held tissue swung through the lining (app behind lining 451, chole 1,087; chole attached stretch 22 mm) | no; revised (4 mm, held tissue still kept out of the lining), rerun w3 |
| `ct:PATIENT` (Phase 3 test) | four unseen CT patients, w1pat | every one plays the whole operation; at rest 0 pairs overlapping, 0.1 mm drift; the atlas cystic duct sits by the CT gall bladder's centre, not its neck, so the critical view shows little duct (3b) | — |
| cut timing (w2base) | app | 55 ms a sweep: splats 30 (all of the tissue's splats walked), parting 17 (every particle tested against the blade) | `-surgeo-dissect-world-cut-fast` written, run w3 |
| `-surgeo-dissect-world-cut-fast` | chole w3cutchole, app w3cutapp | the same cut (blocks and splats parted within run-to-run noise); chole 29 to 15 ms a sweep (p90 35 to 17), app 97 to 40 (splats 57 to 25); frames over 100 ms 131 to 5 | yes |
| `-surgeo-blend-step 0.02` (insufflation blend in steps) | chole w3blendchole | worst step median 50 to 33.4 ms (step 2); every step at or under 33.4 ms | yes (B1) |
| grasp v2 (4 mm, fields still push) | chole w3graspchole, app w3graspapp | the fundus held 11 mm behind the lining from step 8 to 14 (behind lining 987): the scripted jaw went into the wall, past the lining field's 7.5 mm band, where its push no longer reads | no; v3 (held particles move at most 0.8 mm a substep to their place, `-surgeo-dissect-world-grasp-slip`), run w4 |
| `-surgeo-dissect-world-tilt-gravity 0.5` | chole w3tilt05 | level with 0.2; overlaps 320 (0.2: 244); stills 07-08: the bowel no further off the field | keep 0.2; A6 is not a matter of force |
| procedure from data only | chole w3data | 4 structures and 8 tools bound from anatomy.json; 10 steps, 19 actions played, all 19 steps; lining in a shaft 13 mm at step 12 (3 samples: the clip applier's line ran along the artery) | yes (4a) |
| grasp v3 (fixed holds that slip 0.8 mm a substep) | chole w4graspchole, app w4graspapp | **app: PASS and better than the new defaults** (behind lining 117 vs 126, soft in static 94 vs 323, organ in shaft 11 mm, lining in shaft 0, jumps 3,209 vs 4,463, worst step 28.0 ms). **Chole: behind lining 998** (most 11 mm, steps 8-14) though the graspers' tips stay out of the wall: the fixed held patch carries the fundus through the lining by shape matching when it is pushed up over the liver | app yes once v4 is compared; chole no. v4 (soft holds in the solver, `-surgeo-dissect-world-grasp-soft K`) runs in w8 |
| `-surgeo-dissect-world-cut-fine-reach` (near-the-blade margins by each particle's own lattice) | app w11appfr vs w11app (same player) | step 10 p95 57.7 to 47.6 ms, p99 86.8 to 57.2, frames over 100 ms 3 to 0, longest 105 to 67; cuts 4.3 to 1.7 ms a step at their worst; the same free piece (3,780 vs 3,776 particles). Gate FAIL on behind the lining 222 (114), all of it in steps 8-9 (the terminal ileum 6-14 mm behind it as it is moved aside, 110 samples) before the first sweep: the ileum's own sporadic dip (w6appplan 96, w8app 10 there) | yes for the app once w13, w15 and w21 (all against w11app) are in; chole untried |
| `-surgeo-lap-held-particles` (HeldPoints from the particles a grasp holds) | chole w13graspheld (with `-surgeo-dissect-world-grasp`) vs w12chole and w4graspchole; app w13appheld vs w11app | chole: the grasps' lining fault is gone (behind the lining 272, w4graspchole 998, the default 272): the held fundus's march now sees what it carries. But the attached gall bladder stretches 16.5 mm (default 8.1) and the whole run 46.6 (29.4). App: the appendix divided as a 24-particle sliver (free piece 3,776 in w11app; the scissors stopped 8 mm back instead of 10), soft in static 72 (11) | no: the chole's particle grasps need the stretch fixed first; the app's cut is fragile to the lifted pose |
| `-surgeo-lining-flat-clears-soft` (scene; A9 from app-world) | app w15appa9 vs w11app | held 0 vertices (16 met a soft body, all starting at it); steps 15-17 unchanged. The gate's soft in static 80 (11) and behind the lining 219 (114) are the terminal ileum's dip in steps 8-9, before anything this changes: 2 of the last 3 appendectomy runs have it (w11appfr, w15appa9), so w11app's 114 is a lucky run | no (does nothing here) |
| `-surgeo-dissect-world-drive-gpu` (the blends' drives summed on the GPU) | chole w18choledrive vs w12chole (same player) | the tilt (step 7) median 40.6 to 31.4 ms (p99 58 to 48; 77 % to 33 % of frames over 33.3 ms), solver commands at their worst 14.4 to 2.6 ms a step; the worst step's median 34.3 (40.6). Gate FAIL on a cannula in soft tissue 61 (15): 48 of them in step 16, the epigastric cannula in the drifting duct stump (A7/A8's bag fault, which lands differently each run) | **yes: default** (args_world.txt) |
| `-surgeo-dissect-world-clip-turn-max 10` | chole w19choleclip vs w12chole (same player) | step 17's drawn jumps 60; six runs of one build gave 296, 80, 185, 76, 94 and 60 there, so no effect shows above the noise; a shaft and a cannula in soft tissue 48 and 65 are the drifting duct stump (steps 15-17) | no (not shown to help) |
| all switches (with grasp v2) | chole w3allchole, app w3allapp | app: worst step median 27.9 ms (33.3), longest frame 124 ms (645), jumps 2,992 (4,757), soft in static 11 (197); chole: grasp's behind lining 997 | the set without grasp becomes the default, w4 |

## New defaults (2026-11-20, wave 4; Tools/Regress/args_world.txt and regress_run.py)

The paper's grid (`grid count`), the tilt as a force (0.2), clips as squeezed groups, the faster cut, the stepped
insufflation blend, and the small bowel in the world in both scenes. Baselines re-made from w4chole and w4app; their
frame numbers are re-based (`regress.py --rebase`: timing runs have no vsync now, the fs1+fs2 frame costs were rounded
up to 16.7 ms steps).

| | chole w4chole (vs fs1+fs2) | app w4app (vs fs1+fs2) |
|---|---|---|
| gate | PASS | FAIL on soft in static (below) |
| gall bladder stretch while attached | **8.4 mm** (13.4): under the Phase 1 exit's 10 mm | n/a |
| frame median, worst step | 43.4 ms, step 7 (the tilt); every other step 30-37 ms | **30.6 ms**: every step real time (33.3) |
| frames over 100 ms / longest | 5 / 274 ms (112 / 517) | 7 / 146 ms (514 / 645) |
| drawn jumps | 360 (358) | 4,463 (4,757) |
| world particles | 479,445 (409,558) | 222,801 (178,658) |

- **App soft in static 323 (floor 197): the mesoappendix 3 to 5 mm inside the ascending colon's mesh as built**, steps
  9 to 17. Shallow, and the colon's surface lies up to a lattice spacing (2 mm) outside its outermost particles, so
  part of it is the lattice; it also showed in single-switch runs (w2bowel 13, w3cutapp 47). The baseline keeps 197 so
  the gate flags it until it is fixed (A8).
- The stills (`compare_app_13`): the old default draws the small bowel as a lattice with stripes (A1); the bowel in the
  world alone buries the field; with the new defaults the field shows between the loops.
- **CT patients (w4pat, vsync off):** all four play the whole operation (19/19); the median step 28.6-31.4 ms, the
  tilt (step 7) 34-39 ms in every one, the Calot cut (step 10) 30-36 ms. Baselines per patient (`ct_s1233` and so on).
- **CT gall bladder by its neck (w5neck, `--anchor-at neck`, the same four patients):** all four 19/19. The cystic
  duct 15, 13, 15, 14 mm (centres together: 11, 15, 11, 11). At the critical view (11_critical_view) s1233n and
  s1336n show a neck tapering into a duct with the artery beside it; with the centres together a round sac and a
  stub in fat. Drawn jumps 437, 290, 574, 287 (433, 2,920, 451, 793). But in s1233n and s1336n the fundus lies in
  the wall under the right costal margin from the first look (8.6 and 6.9 mm behind the lining, every step):
  behind the lining 1,416 and 1,436 (311 and 246); in s0461n and s0912n 271 (886 and 581). The centre line itself is
  that near the wall, so the wall's squash in towards it (OutOfOrgans) cannot clear it. Fix written: the gall
  bladder past its neck turns about the neck towards the scope until its fundal half is out of the wall parts
  (FundusOffWall; nothing moves when none of it is in them). The neck anchor stays opt-in until it wins.
- **The fundus turned towards the scope (w10neck):** s1233n turned 30 degrees (91 vertices in the diaphragm and
  intercostals, 17 left), s1336n 20 (70, none left); s0461n and s0912n as built. Behind the lining 272 and 270 (1,416
  and 1,436); all four 19/19, the attached stretch 6.8, 8.0, 13.8, 11.6 mm (w4pat: 12.2, 18.7, 17.8, 20.6). Against
  w4pat (centres together) the gate still finds worse numbers: soft in static 265, 272, 338, 270 (257, 220, 277, 232),
  a cannula in soft tissue 60 and 740 in s1233n and s0461n (0 and 0). Drawn jumps and the bag's stretch swing as much
  between w5neck and w10neck in the two patients the turn left alone (290 and 545; 24 and 41 mm), so they decide
  nothing. And s1336n's critical view is dark: turned towards the scope, its fundus came 25 mm nearer the scope's
  line to the neck, the retraction lifts it from where it starts, and the gall bladder hung between the scope and
  Calot's triangle from step 9 (3 stills with holes, 13,389 px). Fix: twelve axes round the gall bladder's own,
  each turned until out of the wall; the fewest left, then the least turn plus a degree per mm nearer the scope's
  line (c10d7660). Run w20 (s1336n, s1233n).
- **The turn that least hides the triangle (w20neck):** s1336n turned 20 degrees, 30 round from towards the scope,
  none left in the wall: its critical view is clear again (holes 412 px in no still, w10neck 13,389 in 3), behind the
  lining 232 + 38 after the gas leak (270), the attached stretch 6.3 mm (8.0). s1233n turned 30 degrees, 330 round, 15
  left: a still with a 2,566 px hole, a shaft in soft tissue 26 (9). Drawn jumps 1,125 and 404 (341 and 585): within
  this case's run-to-run spread (290-1,125 over w5-w20). The neck anchor with this turn is the better CT setup for the
  critical view; it becomes the default when the CT patients move to the clean path (option C).
- **Where the tilt's time goes (w9chole, the world's main thread by part, 150-step means):** holds 1.1-1.5 ms,
  checks 0.1-0.4, cuts up to 4.6 during the Calot cut, everything else under 0.4; the solver's commands 1.4-1.8 ms
  except two windows of 5-11 ms (the gas in and the table's tilt). They are the drives: each step a blend moves, the
  CPU summed every moved particle's offset and uploaded _Drive and _Fall over their whole index range. Fix written:
  `-surgeo-dissect-world-drive-gpu` (the offsets uploaded once, summed by a kernel at the blends' weights); run w18.
  w9chole failed the gate on drawn jumps 651 (358): the cystic duct's stump in step 17 (gas out) 296 jumps (w8chole
  71, w4chole 20), so A7, not the timing code (it only counts).
- **CT body scene (w4ct, s1086, 3 million splats):** worst step 47.2 ms (59.3), longest frame 204 ms (1,842), but about
  41 ms in every step (B2: GPU bound). Fails on drawn jumps 207 (148): steps 15-16, the cystic duct's stump jumping as
  the bag leaves, up to 89 mm (A7); not accepted.
- **Surgery from data, the splenectomy (w7spl):** built by LapDataCase from case.json (spleen 893 particles; the splenic
  artery a 41 mm tube; the gastrosplenic ligament a 98 mm fold) and played by LapDataSurgeon: 10 of 10 actions, the
  artery 3 clips and 2 pieces, the spleen bagged, the generic checks all 0, to the operation's end. Seen in the
  stills: the stomach crowds the field; the epigastric port's line runs 78-87 mm through the stomach; the bed strokes
  found no clear turn; the ligament stayed one piece (its division line stopped short of its ends: fixed). On CT
  patient s1233 the scene built but went to the atlas case's path and the player had an empty scene (fixed); rerun w9.
- **The splenectomy again (w9spl):** the same as w7spl (10 of 10, checks 0; cavity outside a port 5,301, wall past
  the cannula 919, drawn jumps 2,422; the spleen 21 mm in the stomach and 34 mm behind the lining only while it is
  freed and carried to the bag, steps 10 and 11; the ligament still one piece after 9 incisions). The tool probe's
  rows show why the ports fail: the case's ports were the cholecystectomy's mirrored, the epigastric port's lines
  cross 112 to 214 mm of stomach and the lateral ports lie so near the spleen's height that their shafts run along
  the wall (98 to 127 degrees off its inward normal): the handles lay in the abdomen. New sites chosen offline
  against the organs on each tool's line (every line clear but the sealer's, 18 mm of stomach; entry 50 to 71
  degrees); run w14. A general port choice for data cases (AccessPlanner.ChooseSites at the scene's build) is the
  next step for "any surgery".
- **The splenectomy's new ports (w14spl, against w9spl):** no handle in the abdomen any more (cavity outside a port 0,
  was 5,301), behind the lining 448 (1,368), organ in a shaft 8 mm (29), the worst step's median 33.9 ms (46.1), frames
  over 100 ms 7 (27). Worse: the grasper through the left lateral port (x 0.100) to the lower pole runs up along the
  inside of the flank: wall past its cannula 5,539 (919; up to 10 mm, steps 7-11), lining in a shaft 32 mm, its shaft
  in tissue for 66 mm (the offline scorer weighed the organs on each line, not the wall). Soft in static 401 (305),
  and the ligament still not through (plan_not_through 1). w17 (the builder's own choice, which also weighs the
  entry's angle) is next. Why the ligament stays whole: the `Through` re-passes ran (27, 46, 65 cuts; 9, 18, 23
  incisions) and every stroke still stopped 1-2 mm short of both edges. The line runs 2 mm past them, but each stroke's
  end went through CurrentNear (the mean of the places of the particles near it), which puts a point past an edge
  back on the sheet. The re-passes now place the ends by the tissue's move (MovedWith, feb59ba3); in w16 and w17.
- **The same ports on CT s1233 (w16splct, against w9splct):** no handle in the abdomen (4,594 to 0), but the sealer from the
  right paraumbilical port goes through 15 mm of the CT stomach and never reaches the ligament (0 cuts in all three
  passes; the bag then refused, 9 of 10 actions), the lateral port runs in the wall (wall past its cannula 5,431), and
  step 8 runs at 290-340 ms frames (98 over 100 ms; the splenic artery's soft body the slowest). Ports set in the
  atlas's frame do not carry over to another body: w17 (the builder's own choice per body) is the test.
- **Ports chosen by the builder (w17, `--scene-extra -surgeo-data-auto-ports`):** atlas (against w14spl): no shaft in
  the wall (wall past a cannula 5,539 to 0), the world's overlaps 673 (1,161), 10 of 10 actions; worse: soft in static
  1,011 (401), a shaft in soft tissue 28 (9), lining in a shaft 40 mm (32). CT s1233 (against w16splct): the worst
  step's median 38.1 ms (59.8), frames over 100 ms 9 (98), drawn jumps 0 (479), wall past a cannula 1,647 (5,431).
  **The ligament still stays whole:** on the atlas the re-passes with the ends past the edges (feb59ba3) still leave
  it in one piece (63 cuts, 21 incisions), so the snapped ends were not the whole cause; on CT the sealer still makes
  0 cuts (bag refused, 9 of 10).
- **Found by the generic checks (4c): the appendix was not cut off.** Played from its description or from data
  (w6appplan, w6appdata: 13 of 13 actions, `plan_not_through 1`) the appendix stayed one piece after 32 cuts; the
  scripted run w4app reported 2 pieces, but its free piece was a 20-particle sliver (the old default cut off 3,760).
  It happens with the paper's grid and the old hold-point grasps (w2grid 52, w4app 20, w6 none); with grasps on the
  world's particles it is cut off whole (w3allapp 3,760, w4graspapp 3,820). New gate number `app_free_piece`.
  **Grasp v3 is now the appendectomy's default** and its baseline is w4graspapp (PASS against w4app; soft in static
  94, lining in shaft 0, jumps 3,209, the appendix 3,820 particles, worst step 28.0 ms).
- **Grasp v4, soft holds (K 0.25; w8softchole, w8softapp):** the appendectomy level with v3 (soft in static 0, jumps
  3,137, overlaps past a radius 12.1; lining in shaft 4 mm against v3's 0, a number that reads 0-8 mm in identical
  builds); v3 stays its default. The chole's fundus still lies behind the lining (983) and its attached stretch is 17 mm:
  so it is not the hold's stiffness. With holds on the world's particles the scripted retraction (35 mm cranially, the
  fundus pushed up over the liver) really moves the tissue that far; the old hold points' spring took most of it up.
  The chole keeps the old grasps; the fix is a retraction that stops where the held tissue meets the wall.
- **Bag phase (A7) is now what fails the chole's gate** (w8chole: jumps 465, cannula in soft 38, all in steps 15-17):
  at 231.4 s the bagged cystic duct piece is drawn 67 mm in one step in every run (w4chole, w8chole), then a varying
  number of smaller jumps. Narrowed: the duct's free piece is packed and marked bagged (`Pack` calls
  `DissectWorld.Bagged`), and the drawn-jump probe already leaves bagged particles out (`LeavingParticles`), so what
  jumps is duct that stays: the stump side, about a second after the world takes the specimen's 10,889 particles away
  (step 6,899). At bagging the world logs 374 old particles that "rode on both the specimen and tissue that stays";
  the likely fault is stump riders still tied to world particles that are then taken away. Next: log, at
  `SpecimenOut`, the stump particles whose riders lose a lattice particle.
- **The cholecystectomy and the appendectomy from data (w6choledata, w6appdata):** 19 of 19 and 13 of 13 actions,
  structures bound from anatomy.json by name; the chole's checks all 0 (duct in 2 pieces, bed released 100 %).
- `organ_in_shaft_mm` slack 4 mm (was 1): the endoloop's path runs through 85 mm of organs to its goal at step 11,
  6 to 16 mm left in the shaft in identical builds. `gb_stretch_mm` slack 10 mm: bimodal from the bag step (29-32 or
  39-48 mm); the attached stretch is the guarded one.

## A. What you see: hollow organs, holes, glitches (fix first)

| # | Defect | Scene | Latest evidence | Status | Owner thread |
|---|--------|-------|-----------------|--------|--------------|
| A1 | **Small bowel and omentum are hollow meshes, not solid particles.** They are not in the particle world, so they are drawn as shells, fill the view and let tools pass through them | Chole, appendectomy | Agent runs ag13, ap2; organs-thread list 2026-11-13 | **Small bowel fixed** (in the world by default since wave 4: no lattice or stripes, w2bowel, w4app); omentum still a mesh | Organs |
| A2 | **Gall bladder neck looks shredded; wall overstretches** (6 mm steps 11-14, 31 mm from step 16; 7,074 inverted elements after bagging) | Chole | dw54 gate | Stretch while attached **8.4 mm** with the bowel in the world (w4chole; 13.4 before): under the 10 mm target. The whole-run figure is the bagged specimen (bimodal 29-48 mm) | Organs |
| A3 | **Dark wedge / black hole at the view edge.** Step 7 wedge reproducible with the world off; full world runs clean at steps 7 and 13; a 7-frame black flash at step 17 (ports out). Splat facing ruled out. Two diagnostic runs (organs as meshes, lining as mesh) never ran: PC went offline | Chole | Dark wedge thread 2026-11-13 22:06 | Open, cause unknown | Dark wedge |
| A4 | **Mesoappendix grainy and coarse**: separate discs with gaps up close on the 2 mm lattice; on the fine lattice the recorded run stalls (5-12 s frames) at the step 10 cut and quits | Appendectomy | aw2, aw3 | Open | Appendectomy |
| A5 | **Tools pass through the small bowel** (endoloop up to 69 mm) in the agent-played appendectomy | Appendectomy | ap2 | Open, waits on A6 | Agent / Organs |
| A6 | **Table tilt does not move the particle bowel**, so colon, stomach and small bowel lie on the operating field after the tilt | Chole, appendectomy | ag13, ap2, dw50 | **Chole: fixed** with the bowel in the world (wave 4) and the tilt's gravity (0.2): in w9chole the bowel fills still 06 and is off the field in 07, the jejunum's particles 50-116 mm from rest, and the scope's sight in step 7 is blocked by the colon in 9 of 235 frames. **Appendectomy: open.** The bowel still fills stills 07-08 (w8app): the tilt's slide leaves the ileocaecal junction (none within 3 cm, all from 9 cm), the proximal ileum's loop FJ2596 lies about 5 cm from it and 5 cm in front of the appendix, slides 13 of 50 mm, and hides the target in every aimed frame of steps 9-11. Scene flag `-surgeo-lap-app-anchor-mm 15,45` (96e39c83), A/B w21 against w11app | Organs |
| A7 | **Twitching / jumps**: drawn jumps 342 (dw54), worst 80.7 mm at the cystic duct as the bag leaves (step 15), duct stump steps 16-17; appendectomy 3,781 (aw2), ileum jitter from frame 1 | Chole, appendectomy | dw54 gate, aw2 | (1) Not the cause: the specimen's particles made loose in blocks shared with the stump. SpecimenOut finds 0 such blocks (w12chole) and `-surgeo-dissect-world-specimen-unblock` changes nothing (w12choleub: step 17's jumps 296, 80 and 185 in three runs of one build, noise). The real one: **the duct's stump goes out with the bag** (step 15). At the specimen out, 868 of the duct's particles that stay lie 0.5 m from rest (83 of the artery's), none in a block with a bagged one; the duct's rest support then draws them back through the abdomen. That is the duct in the stomach and the colon in steps 15-19 of every chole run, atlas and CT (24/76/124/25/9 samples, about 258 of soft in static's 260), the suction's shaft in it in step 16 (shaft in soft 5-11 against a baseline of 0), and its jumps in steps 16-17. **Not the clips (w22):** at the bag only one group held both sides (an artery clip, 28 bagged and 65 staying); the duct's three were each on one side. Yet 822-863 of the duct's staying particles still went out (mean 634 mm from rest at the specimen out), with none in a block or a clip's group with a bagged particle; the only holds on their riders are the duct's ligatures (left out of the solver) and owner 8 on all 651 of them (its rest support). With the mixed clip parted (`-surgeo-dissect-world-bag-clips`, w22cholebc) the same: 886 out, mean 602 mm. The old path's cause stays unknown; it is frozen (option C). The clean path keeps the stump by construction instead: a piece still reaching a pin or the bed's glue stays in the patient, and the specimen check's torn joins gate it (effa1eb6); (2) from the gas out (step 17) the stump's two clips flip their particles between two places 2 mm apart on alternate frames: a clip's squeezed shape is all but flat and half a turn fits it as well (`-surgeo-dissect-world-clip-turn-max 10`; A/B w19) | Organs / Appendectomy |
| A8 | **Organs drawn inside other organs**: soft body inside a static organ 239 (cystic duct 16 mm into stomach), behind the lining 271 (38 mm) in the chole; 375 / 384 in the appendectomy; 274 in the CT body. Liver edge passes through tissue near the clips | All | dw54, aw2, cw6 | Open | Organs / Appendectomy / CT |
| A9 | **Appendectomy: tissue 12-25 mm behind the lining after the gas goes out** (steps 15-17) | Appendectomy | aw2 | Fix (LiningFlatClearsSoft; it was kept only in app-world's pre-push snapshot ae22fcb0) brought into one-world, opt-in by the scene flag `-surgeo-lining-flat-clears-soft`. **It does nothing here (w15appa9):** of the flat lining's vertices whose way meets a soft body, all 16 start at one (one-world's domed lining opens round the soft bodies and touches them) and are left; steps 15-17 the same as w11app (54/35/15 samples, the ileocaecal junction 25.4 mm behind it, constant: its 21 particles fixed at their place in the caecum). **And the samples are not tissue behind the lining:** that point is the junction at rest (moved 1.5 mm); the flat lining moved at most 4.2 mm within 40 mm of it (0.3 on average) and a ray from it to the umbilicus crosses the flat lining once (inside the cavity). The probe reads "behind" from the scope clearance grid, whose flood leaks out of the body when the lining goes flat (22 l against 2 to 3.4 in every case at the gas out), so its sides are lost. The probe now counts those samples apart (e3fb0d19, behind_lining_gas_lost); the chole's steps 17-19 (193 samples in w12chole) are the same artifact | Appendectomy |
| A10 | Mesoappendix strip dragged toward the bag into the descending colon | Appendectomy | aw2 | Not seen in one-world: in w8app and w8softapp the mesoappendix is at most 0.6 to 2.0 mm in an organ in every step (bag step 13 included). The bag-the-strip change (approved, not made) is not needed unless it comes back | Appendectomy |
| A11 | Clips sit loose on artery and duct; grasper pulls tissue it is not touching (grasps still through the old hold points) | Chole | organs list 2026-11-13 | Open | Organs |
| A12 | Patch on the liver in step 16 | Chole | organs list | Open | Organs |
| A13 | CT body: dark picture; gall bladder stretches 13 mm in the bag | CT | cw7 | Open | CT |
| A14 | Hook brushes the liver for 18 frames in step 10; wide tools look large in the picture | Chole | ag15 | Open | Agent |
| A15 | Orange cone rises round the cystic duct and artery to the gall bladder's neck from step 8 | Chole | w0 stills 08a-13 | Cause found: the lining as built. Rendered from w9chole's critical-view camera with the soft bodies at rest (`Tools/Regress/render_obj.py` on the builder's `Logs/*_lining.obj` and `*_soft.obj`; `D:/SurgeoArchive/a15`), the static lining rises as a broad fold from the hepatoduodenal ligament to the porta hepatis behind the cystic artery and duct; the retraction lifts the neck from step 8 and the fold shows round them, and through the opened triangle (where the liver should show). The fold is the lining over the covered vessels (`LapCovered`: hepatic artery, hepatic ducts, portal vein) and `KeepCover` round the soft bodies. Partly real anatomy (the ligament is there), so the fix is a choice: a tighter sleeve over those vessels, or no cover behind the triangle (the vessels then bare, as in mv1) | Organs |

Fixed in a thread's own runs (watch for these coming back; the regression check guards the numbers):
yellow Calot sheet hollow/blotchy (dw54), holes where the duct meets the gall bladder (dw54), artery not joined to the
hepatic artery (dw53), floating pink flecks and holes (dw24), dark picture from lining splats (dw26), two-state flicker
(dw27), freezes over 1 s (dw36-dw45), scope jerks (ag3, rate limit), CT two-colour patches and specks (87981cb9).

## B. Real time (per-frame cost)

| # | Defect | Latest evidence | Status |
|---|--------|-----------------|--------|
| B1 | Chole steps 2 (50 ms), 7 (44 ms), 8 (37 ms) over the 33.3 ms budget; 31 frames over 100 ms, 2 over 250 ms (OrganGive seam weights 300 ms in step 4) | p47 | Step 2 fixed (stepped insufflation blend, 16 ms a frame saved). With the new defaults (vsync off) step 7, the tilt, is 43 ms; the rest 30-37 ms; 5 frames over 100 ms. The appendectomy is real time in every step (30.6 ms worst) |
| B2 | **CT body runs at ~50 ms (20 fps)**: CPU 19 ms, then ~31 ms waiting on the GPU (3 million splats with ray tracing) | cw7t | Open; next step was timing the GPU parts |
| B3 | Appendectomy fine-lattice mesoappendix: 5-12 s frames at the step 10 cut | aw3 | Recorded runs only (lperf_aw3: median 31.6 ms through the cut); the recording path, not the cut |

## C. Unfinished work and paused items

| # | Item | Status |
|---|------|--------|
| C1 | Diagnostic laparoscopy on the particle world (branch dx-world, in this tree): edit-mode tests pass, scene built; **never had its load check, recorded run, gate or timing run** | Open |
| C2 | v2-sdf mesh organ path (749a0d02, dark blotches explained) | Paused by the person (2026-11-09: organs as particles, not meshes) |
| C3 | Robotic surgeon: AI writes the procedure description | No key needed: Claude Code is the writer through the Surgeo MCP server (Tools/Harness, .mcp.json) and the surgeo-procedure skill; procedures can bind anatomy from data (-surgeo-agent-anatomy) |
| C4 | Robotic surgeon: hold tissue aside with a tool (needs a soft push from the organs thread); camera sight line remade as a soft push; spread path search over frames; name organs in the picture tally | Open |
| C5 | Lining still drawn partly as a mesh; the paper method in full (all organs particles, grasps as particle contacts) | Open |

## D. Project health

| # | Item | Status |
|---|------|--------|
| D1 | Nothing pushed to GitHub; everything lives on one PC | In progress: waiting on the person's OK to create the private repo |
| D2 | Seven worktrees and branches drift apart; fixes get lost and come back | Plan: one `main`, every thread branches from it and merges back only after `Tools/Regress/regress.ps1` passes |
| D3 | Drive C: low on space | 78 GB free on 2026-11-14 (92 % used); was down to ~12 GB on 2026-11-12. Watch it |
| D4 | Uncommitted source edits in worktrees: only Surgeo-appworld (scene builder, A9). Others hold only generated assets | Open |
| D5 | Flags used by runs lived in an untracked file (SurgeoTest\dw_args.txt) | Fixed: pinned in `Tools/Regress/args_world.txt` |
