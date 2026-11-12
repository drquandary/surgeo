---
name: dark-wedge-view-edge
description: Dark wedge at the right edge of the scope view: which videos show it, pixel signature, likely cause (lining hole under organs that fall away in the tilt) (2026-11-12)
metadata:
  type: project
  modified: 2026-11-12T14:03:43.974Z
---

Thread "Fix dark wedge at view edge" (2026-11-12) scanned videos from the Library frame by frame (script idea: pixels with max channel <= 4 inside 0.96 R of the scope circle, circle centre 639,360 R 397 at 1280x720; dark tissue is about (20,0,0), the wedge is (1,1,1), the same as the black outside the circle, so it is the camera clear colour showing through a hole, not shading).

- Shows: sp6 steps 7 to 8 (58 to 74 s) and 13 (173 to 179 s); dw3 same times; dw24 213 to 236 s; still in the latest dissect world runs dw42, dw45, dw50 but only briefly, upper right in step 16 to 17 (about 236 s and 253 s).
- Gone or never: sp1, dw9, dw18, dw36 at those steps; CT world cw2 to cw6 (the CT torso closes the cavity).
- Starts at step 7 (table tilt, "colon and bowel fall away"). Straight smooth edge = a free edge of the cavity lining. Likely cause: CavityLining leaves the lining out where an organ touches the wall (OrganContact, SmoothClip), and organs that only move with the tilt are not treated as moving bodies (SoftOpensWall), so the hole under them is exposed when they slide away. Not yet confirmed in PC code.
- Instrument shafts are also near black; ignore hits that are tool shapes.

Related: [[endoscope-camera-look]], [[dissect-world]], [[general-collision-design]]
