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

## A. What you see: hollow organs, holes, glitches (fix first)

| # | Defect | Scene | Latest evidence | Status | Owner thread |
|---|--------|-------|-----------------|--------|--------------|
| A1 | **Small bowel and omentum are hollow meshes, not solid particles.** They are not in the particle world, so they are drawn as shells, fill the view and let tools pass through them | Chole, appendectomy | Agent runs ag13, ap2; organs-thread list 2026-11-13 | Open | Organs |
| A2 | **Gall bladder neck looks shredded; wall overstretches** (6 mm steps 11-14, 31 mm from step 16; 7,074 inverted elements after bagging) | Chole | dw54 gate | Open (next on organs thread's list) | Organs |
| A3 | **Dark wedge / black hole at the view edge.** Step 7 wedge reproducible with the world off; full world runs clean at steps 7 and 13; a 7-frame black flash at step 17 (ports out). Splat facing ruled out. Two diagnostic runs (organs as meshes, lining as mesh) never ran: PC went offline | Chole | Dark wedge thread 2026-11-13 22:06 | Open, cause unknown | Dark wedge |
| A4 | **Mesoappendix grainy and coarse**: separate discs with gaps up close on the 2 mm lattice; on the fine lattice the recorded run stalls (5-12 s frames) at the step 10 cut and quits | Appendectomy | aw2, aw3 | Open | Appendectomy |
| A5 | **Tools pass through the small bowel** (endoloop up to 69 mm) in the agent-played appendectomy | Appendectomy | ap2 | Open, waits on A6 | Agent / Organs |
| A6 | **Table tilt does not move the particle bowel**, so colon, stomach and small bowel lie on the operating field after the tilt | Chole, appendectomy | ag13, ap2, dw50 | Open; organs thread said it is fixing it in the solver, no commit yet | Organs |
| A7 | **Twitching / jumps**: drawn jumps 342 (dw54), worst 80.7 mm at the cystic duct as the bag leaves (step 15), duct stump steps 16-17; appendectomy 3,781 (aw2), ileum jitter from frame 1 | Chole, appendectomy | dw54 gate, aw2 | Open | Organs / Appendectomy |
| A8 | **Organs drawn inside other organs**: soft body inside a static organ 239 (cystic duct 16 mm into stomach), behind the lining 271 (38 mm) in the chole; 375 / 384 in the appendectomy; 274 in the CT body. Liver edge passes through tissue near the clips | All | dw54, aw2, cw6 | Open | Organs / Appendectomy / CT |
| A9 | **Appendectomy: tissue 12-25 mm behind the lining after the gas goes out** (steps 15-17) | Appendectomy | aw2 | Fix written, NOT committed (scene builder edits in D:\SurgeoWork\Surgeo-appworld, uncommitted) | Appendectomy |
| A10 | Mesoappendix strip dragged toward the bag into the descending colon | Appendectomy | aw2 | Open (bag-the-strip change approved, not made) | Appendectomy |
| A11 | Clips sit loose on artery and duct; grasper pulls tissue it is not touching (grasps still through the old hold points) | Chole | organs list 2026-11-13 | Open | Organs |
| A12 | Patch on the liver in step 16 | Chole | organs list | Open | Organs |
| A13 | CT body: dark picture; gall bladder stretches 13 mm in the bag | CT | cw7 | Open | CT |
| A14 | Hook brushes the liver for 18 frames in step 10; wide tools look large in the picture | Chole | ag15 | Open | Agent |
| A15 | Orange cone rises round the cystic duct and artery to the gall bladder's neck from step 8 | Chole | w0 stills 08a-13 | Open; probably the lining over the portal triad (hepatoduodenal ligament) drawn as a cone in wall colour | Organs |

Fixed in a thread's own runs (watch for these coming back; the regression check guards the numbers):
yellow Calot sheet hollow/blotchy (dw54), holes where the duct meets the gall bladder (dw54), artery not joined to the
hepatic artery (dw53), floating pink flecks and holes (dw24), dark picture from lining splats (dw26), two-state flicker
(dw27), freezes over 1 s (dw36-dw45), scope jerks (ag3, rate limit), CT two-colour patches and specks (87981cb9).

## B. Real time (per-frame cost)

| # | Defect | Latest evidence | Status |
|---|--------|-----------------|--------|
| B1 | Chole steps 2 (50 ms), 7 (44 ms), 8 (37 ms) over the 33.3 ms budget; 31 frames over 100 ms, 2 over 250 ms (OrganGive seam weights 300 ms in step 4) | p47 | Open |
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
