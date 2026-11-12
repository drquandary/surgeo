---
name: soft-contact
description: Soft-on-soft contact in the Burst solver (design Rule 6), the soft-in-soft audit count, and the CT gall bladder import crease fix; flags, files, run tags
metadata:
  type: project
  modified: 2026-10-21T15:10:16.056Z
---

Started 2026-10-21 after the user asked again why layers pass through each other and why meshes look jagged (wants it solved for every surgery).

- Audit: ClipAudit counts soft drawn vertices inside another closed soft body (`soft_in_soft`, `soft_in_soft_new`; `-surgeo-clip-audit-no-soft` off). clip_gate.py gates soft_in_soft_new and skips counts a baseline lacks. Open sheets have no inside, so sheet-through-sheet is not counted yet.
- Solver: Runtime/DeformablePhysics/Burst/SoftContact.cs. SoftContactWorld.Build (SoftBodyManager, before bodies begin) hashes every SoftContact body's surface triangles (world space, 4 mm cells, 2^18 buckets, counting sort). SoftContactJob runs per body after the substeps and before the field last word. It keeps each particle on the side it was last seen of the nearest other body's triangle, at least 1 mm off. It is two way (share 0.5), lagged a step, and removes velocity into the surface. As-built nearness is allowed and grows 0.1 mm a step.
- Flags: `-surgeo-soft-contact` (LapSurgeonBase sets SoftContact on field bodies, not on leaving ones), `-surgeo-soft-contact-mm`, `-reach-mm`, `-share`. Logged in the "[Surgeo] Solver step caps" line.
- CT import crease: OutOfOrgans in FullBodySurgerySceneBuilder.LapCholecystectomy.cs moved 1414 of 3169 gall bladder vertices alone, up to 11.9 mm, which folded the wall. The press now spreads to neighbours (SquashSpread rounds). 24 rounds doubled CT late-step clipping (ct8, ct9: behind-lining 250k vs ct7 116k); 6 rounds (ct11) gave 145k, kept.
- Audit for open sheets: `soft_through_soft` (ClipAudit, gated) counts vertices that changed side of another body's nearest triangle within 5 mm.
- sk2 (contact) vs sk1 (none), app: soft_through_soft 179k vs 96k, worse before tools touch anything (appendix through mesoappendix 10 to 50x). Cause: the fold is joined to the appendix as built and two-way pushes fight. Fix (2026-10-21): particles within Join (-surgeo-soft-contact-join-mm, 3) of another body on the first contact step are left out for good (Side -1), logged as "left out as joined". Also fixed: the first hash build dropped 250k entries (now sized exactly when the last build overflowed), so the joined marking saw few triangles.
- Results (chole vs sp0, soft_through_soft / behind_lining_new): sk3 two-way 463k/45k vs 272k/35k; sk5 one-way (-surgeo-soft-contact-one-way, smaller body yields) 391k/34k; sk6 one-way with grid fix 288k/51k, jumps 10; sk4 tracking only (share 0) 270k/40k with only 14 back-through, while pushes give 12 to 45 % back-through. Contact stays off. Open question: the audit's soft_through_soft may be mostly side flips of its own (contact's tracker sees almost none), so validate it before chasing it further.
- Tool shoving: see [[lap-tool-press]].

- 2026-10-23 user asked again (layers through each other, app wide). mv1 video (build sd11, lining reach 8 mm) showed bare purple veins by the cystic duct: SoftOpensWall opened the lining over wall vessels near soft bodies. Fix: CavityLining.Build keepCover (builder KeepCover: wall parts with Look Artery/Vein/Bile never opened, by nearest wall voxel label). Test sd14 + video mv14. Worst soft pairs: Calot's peritoneum through cystic duct (steps 10-15), artery through duct, appendix through mesoappendix.

Related: [[general-collision-design]], [[surgeo-pc-workflow]]
