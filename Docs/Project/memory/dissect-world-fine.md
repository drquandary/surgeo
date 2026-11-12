---
name: dissect-world-fine
description: DissectWorld fine lattice for thin tissues (2026-11-10 night): why cut Calot tissue looked ragged, flag -surgeo-dissect-world-fine D, design, _Info bits, runs dw11 to dw13
metadata:
  type: project
---

User 2026-11-10 8 PM: "get rid of all these glitches, sharp edges, polygonal glitch things, really fix it" (after the dw9 video). Continues [[dissect-world-next]], [[dissect-world-runs]].

- Cause found in dw9 frames: ragged yellow peritoneum patch, white shards, dotted trails, ragged stump all come from duct/artery/peritoneum having 75/97/176 lattice particles at 2 mm (thinner than a particle), so cuts tear in particle-sized steps, plus loose crumbs. Told the user this.
- dw11 was invalid: my "loose sliver" bit was 1024 = the class-1 bit, so the whole liver/GB body was neither drawn nor collided. Now Loose = 1<<30. `_Info` bits: 0-7 group, 8 pinned, 9 tilt driven, 10-15 class, 16-27 organ, 29 fine lattice, 30 loose.
- Fine lattice (flag -surgeo-dissect-world-fine D, 0 off; bodies other than the gall bladder go on a second lattice of spacing h/D over their own box): class Lat + Use(lat) swaps _origin/_lh/_nx/_owner/_nodeAt; fine particles numbered after the world's (_nodesC); cells = inside the closed surface (all surface triangles, parity, so a tube keeps its bore) or within 0.6 cell of it (MarkNear). Blocks per lattice. Coupling: each class-1 block of the world lattice takes up to 16 fine particles lying in its cube into its free slots (two way, cut the same way); a particle lists NR = 12 blocks (was 8) in C# and the compute. Glue the bed releases = only blocks holding gall bladder (organ 0) particles and a static organ.
- Collision: fine particles have radius h/2D and their own grid (cells appended to the same grid buffers, _GridDimsF.w = first cell, _GridTotal for the clear); fine against world particles is one way (the fine one takes all), never pushed farther apart than at rest.
- Cut cost: nodes are stamped near only inside a slab round the sweep plane (was 40 to 140 ms a batch of sweeps in dw11).
- Runs: dw12 = dw11 with the bit fixed (2 mm, no fine). dw13 = fine 4 (0.5 mm), script SurgeoTest\dw_next13.ps1. Backups of the pre-fine sources: scratchpad DissectWorld.dw12.cs/.compute (session scratch, may be gone).
- dw14 (fine 4, first good build): 6,651 fine particles (artery 1,991, duct 2,588, peritoneum 2,072), GB stretch 5.2 to 7.3 mm in steps 11 to 15 (dw9 15 mm), but the fine tissue shredded into spikes and streaks, a liver particle was dragged 449 mm (mixed block followed the specimen). dw12 (no fine): dotted crumb trails gone, ragged patch and shards remain.
- dw15 added: -surgeo-dissect-world-fine-iters 4 (Region/Goal/Embed/Gather again for fine particles, _FineOnly), SkinWorld hides a splat whose particles disagree by 1.5 spacings and caps drawn stretch at 2, Goal ignores a block whose goal is over 3 h away (_Break). Fine particles then flew kilometres and the player HUNG at the end (not responding, one core busy; lap_splat.ps1 only times out after 5 h). Suspected cause: blocks left with a few particles after cuts give a huge fit F. Fixes pushed for dw16 (script dw_next16.ps1 is waiting for the PC to be idle): Region uses rotation only under 7 particles and caps columns at 2.5; ApplyReadback skips points over 3 m from the box. User asked 2026-11-10 ~9:40 PM to close the hung Surgeo player (I may not kill it).
- About 30,000 particles in over-full cells and 680 overlapping pairs from the table tilt on (step 7) exist in dw12 too: the driven colon/stomach pile up; not from the fine lattice.
- Still open: gall bladder itself is 2 mm (stump edge), cut faces not drawn, real frame time without recording, vessels, lining, tools as particle contacts.
