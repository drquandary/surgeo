---
name: soft-contact-2
description: Lap chole step 8 to 15 soft layers crossing (Calot sheet, duct, artery, gall bladder): when it starts, post-solve contact variants that failed (sd20 to sd23), joint-solve plan
metadata:
  type: project
  modified: 2026-10-23T23:12:36.438Z
---

2026-10-23, user: "we cant have any shit passing through each other". Follows [[soft-contact]].

- Crossing starts at step 8, before any cut, as the liver lift carries the gall bladder up while the Calot sheet's root pins stay put. The audit counts are in clip_*/clip_audit.csv (time, step, kind, body, in). The CSV caps at 3000 rows a step, so use the json for counts.
- Things tried, against sd19 or sd21 (sd21 is the baseline with the 32 by 12 sheet):
  - sd20: the root pins rode the liver lift (TissueBed.Lifted). Steps 12 and 13 through halved, but behind_lining_new went 5x because the lining doesn't lift. Reverted.
  - sd22: contact with per-pair ties (SoftBodyObject.ContactTies, set by SheetAnchors; -join-mm 0) plus sheets-yield. No change.
  - sd23: -surgeo-soft-contact-held-stays (a free particle yields to a held one). soft_through 2.2x worse, with step-cap jitter.
- sd24: -surgeo-soft-contact-substeps (contact inside every substep, before the velocities). soft_through 1.5x worse, frame median 94 vs 55 ms.
- The mv22 video (sd22 flags) against jg5 (control) looks the same by eye. In the step 12 close-up the visible crossing is the pale cystic artery, pulled by the clip applier down into the duct near the neck. The audit has no artery-duct pair there, so check it by eye.
- Uncommitted on the device: the tie and held-stays code (opt-in).
- Conclusion: contact applied after each body's own solve is undone by the anchors and bed holds on the next step. Plan (user card 2026-10-23): solve the touching bodies together so contact is a constraint inside the substeps.
- sd25 baseline: 137k through, 24.4k behind_new, 47 ms. sd26 -surgeo-soft-coupled (lockstep joint substeps, SoftCoupling in SoftContact.cs): 3.3x through, 109 ms. sd27 coupled+front: worse, 115 ms. sd28 -surgeo-soft-contact-front post-step: 257k, 56 ms. All opt-in, uncommitted, none kept.
- Real step 12 cause (by eye, jg7 frames): cystic artery built 12.3 mm and duct 5.5 mm behind the static lining (keepCover keeps lining over them, near hepatic artery/portal vein), so they emerge through it.
- sd29 lining deep-open (CavityLining SoftDeepReach, LapCholecystectomy LiningDeepReach 0.013, -surgeo-lining-no-deep off; chole scene on PC regenerated with it): behind_new steps 10-13 halved, total 18.5k, 54 ms; but mv29 shows purple vein shards through ragged holes. Not keepable; LiningDeepReach set back to 0.
- Build-time fix (uncommitted, 2026-10-23): FullBodySurgerySceneBuilder.InFrontOfCover (Laparoscopy.cs) moves soft line/sheet points toward -z (front) past LapCovered vessels' front surface (clearance 4 mm, reach 20 mm, smoothed; -surgeo-lap-no-front off). sd30 (artery+duct): artery fixed but Calot sheet root behind lining, behind_new 3.5x. sd31 (+Calot sheet, moved up to 25 mm): step 12/13 behind_lining 52k/48k -> 22k/29k, artery 0, in_organ_new -37%, behind_new 42k vs 24k (tissue now pressed just in front of lining), median 52 vs 47 ms. mv31: sheet a ragged clump. FIX sd33 (commit 001d8bf3): push along the ray to the domed umbilicus (scope) past all lining wall parts (not just LapCovered, not -z; lining near the artery faces -y). Behind_lining 277k->5.7k, step 12 52k->541, in_organ 105k->22k, soft_through 137k->91k, median 49 vs 47 ms. Offline check: Logs/*_soft.obj vs *_lining.obj (scratch depth.py, nearest-plane sign). The grey blur in step 12 was the clip applier's shaft by the lens: d01ac7a6 scope 7 cm in PlaceClip, 6.5 cm at step 11 (sd34: behind_lining 3.3k, median 48 ms). lap_video2 does not rebuild the player; run clip_def first after runtime script edits.
- The jagged-meshes thread shares the PC. It queues chains that wait on each other's *_done.txt.
