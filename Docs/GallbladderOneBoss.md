# Gall bladder: no weird stretching, no clipping (cholecystectomy)

The gall bladder in the full-body laparoscopic cholecystectomy stretched to many times its length in places (seen in
the videos at steps 10 and 12) and parts of it turned inside out. These changes fix that in the legacy step (the soft
body solver and the late rules). They were found and measured in the coupled candidate project (see
`CoupledGallbladderIntegration.md` there, phases 1 and 2) and then ported here without the coupled backend.

## The rule behind the fixes: one boss per particle

The stretch trace (below) showed what stretched the worst edges: two rules asking for two places for the same particle,
every frame. A grasp held fundus particles 16 mm behind the lining while the gall bladder's lining contact pushed them
out; a bed held particles on a liver the boundary pushed them out of; the rest support held particles a grasp drew away.
Each fix gives one rule the last word.

* Built clear (`OutOfOrgans`, chole scene builder): the gall bladder wall is built at least 2.3 mm off every static
  organ near it.
* Thin static contact (`LapCholeSurgeon.TuneStaticContact`): 0.2 mm thick, no reach behind a face; particles inside an
  organ, or within 2.3 mm of one, as built stay out of the contact (`ExemptInsideAsBuilt`).
* Rest support (`SoftBodyRestSupport.FollowShape`): follows the body as a whole; lets go within 12 mm of a grasp
  (`GraspSupportRelease`).
* Hold guard (`LapHoldGuard`): no grasp or bed target lies where the static boundary would put the particle out
  (`LapStaticBoundary.HoldPlace`); a grasp's guard offset is taken off before the next look, so its cloud keeps its shape.
  A target is looked for as deep as it lies from its particle (an organ the instruments pushed over a held place), and a
  kept answer is looked at again when the anatomy near the target (`LapStaticBoundary.MovedSince`) or its particle moved.
  A bed whose place lies more than 5 mm deep holds its particle where it is (`HoldWhereFar`, `-surgeo-lap-bed-far`
  metres, 0 off). Found at step 12 (runs m7, m8): the clip applier pushed the hilum's vessels and liver segment IV over
  held places; the grasp and the bed drew their particles 18 to 31 mm into them while the boundary put them out.
* Lining: the gall bladder does not meet the lining in its own solver step; the static boundary alone keeps it out of
  the lining (`LapCholeSurgeon.LiningContactFor`; `-surgeo-lap-gb-lining-contact` gives the contact back).
* Strain limit and volume correction (`LapStrainLimit`): after each soft body step, no stretch edge is left longer than
  1.5 times its rest length where its ends can move (grasped particles stay), and no volume element is left turned over
  or under 10 % of its rest volume (corners moved along the volume gradient, at most 0.5 mm a pass); the two take turns
  (4 rounds, the volume correction last). Again after the late rules on what is drawn (every particle may move), then
  the static boundary once more (`LapStaticBoundary.KeepAgain`), which has the last word. Tried after it and reverted,
  both worse: the particles that look put out held there while the late pass and the boundary ran again, twice (run
  m11: step 12 2,212 inverted, 29.6 mm); a follow pass round them, its moves into the anatomy taken back (runs m12, m13:
  step 12 1,066 and 581 inverted). The 1.5 is a model choice: the gall bladder wall stiffens with stretch and is
  damaged past its stiffest point in uniaxial tests (Li 2019, Biomed Eng Lett 9:189,
  https://doi.org/10.1007/s13534-019-00098-9); its failure stretch was not read from that paper.
  `-surgeo-lap-gb-strain-limit S`, `-surgeo-lap-gb-no-inversion SHARE` (negative: that part off),
  `-surgeo-lap-gb-no-strain-limit` (both off).
* Squeezed particles (`LapStaticBoundary.Search`, on by default for the cholecystectomy, `-surgeo-lap-no-boundary-search`):
  a particle the boundary's rounds leave more than 2 mm deeper than as built goes to the least deep place within 5 mm.
  The peritoneum over Calot's triangle squeezed between the lining and liver segment IV was the clipping sample that
  kept coming back.
* The static boundary rechecks interior points every frame (from the candidate's contact work, `20aa4e9`).
* Out the way it came in (`LapStaticBoundary.WayIn`, on for the cholecystectomy, `-surgeo-lap-no-way-in`): where a
  static shape's nearest side faces away from where a particle came in (against its motion relative to the shape since
  its last look; the shape's own motion at its nearest triangle, `Shape.Old`, counted at the particle's first look in a
  frame), that side is the shape's far side, and the particle goes out the way it came in instead; a hold's target goes
  toward its particle where the nearest side faces away from the particle. Elsewhere out of the nearest side, as before.
  Out of the nearest side, a particle or a target an organ was pushed over could go out of the organ's far side: the
  boundary moved a gall bladder particle 28.9 mm out of liver segment IV, pushed 4 to 8 mm by the clip applier (run m7,
  step 12), and the guard put targets up to 40 mm out (run m8). Right after the solver step, step 12 then reached at
  most 5.7 mm instead of 22.4 mm (runs m14, m16).
* An instrument the tissue came onto (`LapStaticBoundary.YieldTools`) is drawn back along its axis up to 1 cm and, when
  that leaves it more than 1 mm in, its tip also goes up to 1 cm to one side about the port's pivot (eight ways), to where
  it is out or least in. Run m9, step 10: drawn back 1 cm, the hook was still 1.6 mm in the cystic duct, which lay along
  its shaft (the one sample the no clipping gate failed on).

## Measuring

* `-surgeo-gb-census` (`GallbladderCensus`): once a second and at every step, inverted volume elements (split by the
  stiffest hold on a corner) and the longest edge extension with its particles' holds; `Gall bladder census only` after
  the step (and the strain limit), `Gall bladder census drawn` after the late rules.
* `-surgeo-trace-stretch` (`StretchTrace`): which writer (solver, scripts, late rules) stretched the edges.
* No clipping gate: `lap_gate.ps1 TAG` on the PC, unchanged.

Pass mark used: in every step, as drawn, fewer than 500 inverted elements and no edge more than 10 mm over its rest
length; the no clipping gate passes on a quick run and on a recorded run.

## Results

Quick runs of this project (`lap_quick2`-style chain on the PC, `-surgeo-gb-census -surgeo-trace-stretch`), as drawn,
the largest value in each step, inverted volume elements / longest extension (20,250 volume elements, 28,847 stretch
edges):

| Step | m7 (`a91a143`) | m10 (`757defd`) | m16 (`2492b1c`) |
| --- | --- | --- | --- |
| 0 to 3 | 0 / 0.00 mm | 0 / 0.00 mm | 0 / 0.00 mm |
| 4 to 7 | 0 to 29 / 1.91 to 3.55 mm | 0 to 29 / 1.91 to 3.55 mm | 0 to 8 / 1.91 to 2.27 mm |
| 8 | 10 / 1.92 mm | 9 / 1.92 mm | 8 / 1.83 mm |
| 9 | 43 / 2.83 mm | 35 / 2.83 mm | 42 / 2.83 mm |
| 10 (hook on Calot's peritoneum) | 83 / 6.07 mm | 87 / 6.11 mm | 105 / 7.03 mm |
| 11 | 77 / 5.22 mm | 79 / 5.17 mm | 72 / 7.19 mm |
| 12 (artery clipped and divided) | 432 / 21.03 mm | 87 / 5.10 mm | 89 / 8.31 mm |
| 13 | 94 / 5.18 mm | 93 / 5.29 mm | 97 / 5.75 mm |
| 14 | 158 / 6.16 mm | 133 / 5.36 mm | 137 / 5.53 mm |
| 15 | 149 / 2.86 mm | 142 / 2.86 mm | 148 / 2.86 mm |
| 16 to 19 | 1 / 0.10 mm | 0 / 0.10 mm | 0 / 0.10 mm |

Right after the solver step (before the late rules), the largest extension in any step: m7 24.4 mm, m10 22.4 mm (both
step 12), m16 7.83 mm (step 8). The no clipping gate passes on m7, m10 and m16.

What each run showed:

* m7: the clip applier pushed the hilum's vessels and liver segment IV over held places at step 12 (108.4 to 109.4 s).
* m8 (`3b9083b`, the guard's deeper look, kept answers looked at again): step 12 93 inverted, 13.45 mm; beds' places
  were put up to 40 mm out.
* m9 (`feb7d8b`, a bed whose place is deep holds its particle where it is): every step under the pass mark, but the gate
  failed on one sample (the hook 1.6 mm in the cystic duct at step 10).
* m10 (`757defd`, the instrument's move to one side): every step under the pass mark, gate PASS. Its recorded run m10v
  failed at step 10 (93.2 s, 268 inverted, 10.94 mm as drawn, 6.05 mm right after the step); stopped there.
* m11 to m13 (late pass changes, reverted): worse (step 12 up to 2,212 inverted and 29.6 mm). Step 12 had passed in m9
  and m10 on one course of the run; on other courses the clip applier's window at 108 s failed again.
* m14 and m15 (out the way in at every look, then at the first look only): m14 right after the solver step at most 5.7 mm
  at step 12, but as drawn an edge stayed 8.9 mm over rest from step 10 to step 12; m15 step 10 1,144 inverted, 46.5 mm.
* m16 (`2492b1c`, out the way in only where the nearest side is a far side): every step under the pass mark, as drawn
  (most 148 inverted, 8.31 mm) and right after the step (most 7.83 mm); gate PASS. An edge between two particles only the
  rest support holds stayed 6.6 to 7.2 mm over rest as drawn from 88 s to 107 s.

Recorded runs (every frame at 30 fps, `lap_video2.ps1`, `-surgeo-gb-census -surgeo-lap-tool-check`): m16v (`2492b1c`)
stopped at step 13 after 3,637 s, the player's time limit for a recorded demo then (1 hour, now 4 hours, `09bde3d`);
as drawn, steps 0 to 13, most 131 inverted and 6.07 mm; the probes found nothing the gate counts in those steps. m17v
(`09bde3d`, the same simulation; a recorded run does not repeat another exactly): it finished (5,650 s, 6,927 frames,
the video `Surgeo_lap_cholecystectomy_m17v.mp4`, 232 s); as drawn, every step under the pass mark, most 211 inverted
and 9.73 mm (step 12, 108.2 s, two bed particles' edge, their beds' targets 21.7 and 29.2 mm off); right after the
solver step at most 6.71 mm; the no clipping gate passes.

| Step | m17v inverted / longest extension, as drawn |
| --- | --- |
| 0 to 3 | 0 / 0.00 mm |
| 4 to 7 | 0 to 15 / 2.09 to 2.77 mm |
| 8 | 1 / 1.82 mm |
| 9 | 34 / 2.83 mm |
| 10 | 96 / 6.47 mm |
| 11 | 87 / 6.76 mm |
| 12 | 211 / 9.73 mm |
| 13 | 85 / 4.85 mm |
| 14 | 73 / 4.85 mm |
| 15 | 101 / 2.94 mm |
| 16 to 19 | 1 / 0.10 mm |

The pass mark is met on the quick run (m16) and on the recorded run (m17v). The margin is small at step 12 in the
recorded run (9.73 mm against 10): the clip applier's window at 108 s is still where the gall bladder is stretched
most, and where a bed's place and its particle lie 20 to 30 mm apart.

For scale, the control census before any of this work (run g12, legacy rules, not the drawn state): step 12 3,971
inverted, 57.8 mm; steps 4 to 14 2,236 to 4,919 inverted, step 15 693.

## Cost

Long frames only (an upper estimate): the step's strain limit and volume correction about 27 ms a call, the late pass
about 115 ms a call in the frames that were long. A quick run took 1,311 s (m7), 1,767 s (m10) and 1,769 s (m16): the
guard looks again at the held places near the moving anatomy. The recorded run m17v took 5,650 s. Fine for recorded runs;
not yet for 90 fps.
