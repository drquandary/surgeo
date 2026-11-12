---
name: dissect-world-next
description: DissectWorld plan after milestone 2 (2026-11-10): Calot soft bodies into the lattice (multi-body embedding), then cuts on particles via CuttableObject.TryCut sweeps; harness facts needed for both
metadata:
  type: project
---

State 2026-11-10 evening: commits 3fd6f710 (liver + GB) and e6dab4f7 (stomach, duodenum, colon as separate bodies, tilt drive) on branch dissectible-splats in Surgeo-dissect, not pushed. See [[dissect-world]], [[dissect-world-runs]]. User was told what is still old style: cystic duct, cystic artery, peritoneum over Calot's triangle, vessels, wall lining, cutting.

Milestone 3 (next): the three Calot soft bodies as particles.
- They are LayeredTissueBody SoftBodyObjects like the gall bladder: 'Cystic duct (hollow organ wall)' 1,173 particles, 'Cystic artery' 723, "Peritoneum over Calot's triangle" 1,287. DissectWorld has ONE _bodyOrgan (organ index 0, owner id 1, Group 1; code tests `(_info & 255) == 1`, `here == 1`, `oi = 1..` for statics). Needed: a list of bodies, points arrays concatenated with per-body offsets (embedding, kinds, attachments, readback, ExternallyStepped each), all in class 1 so shared blocks fuse them (continuous tissue) until cut.
- Use 2 mm particles (dw7: 325k particles cost nothing visible in a recording frame). The artery is then a one-particle chain, the sheet one layer.
- Without cuts the fused blocks would stop the gall bladder leaving (duct and artery are divided in steps 12, 13), so cuts must come with it.

Milestone 4: cuts on the particles.
- Every harness cut goes through CuttableObject.TryCut(in BladeSweep worldSweep, force, out CutResult) (event Cut): LapSurgeonBase.SealCut (hook on the peritoneum, sweep quad a +- normal * 8 mm to b +- normal * 8 mm, 10 steps) and LapCholeSurgeon.Divide -> CutAcross (scissors across a tube). The bed is Bed.Release(t) (already mapped to shared blocks).
- Plan: on each sweep, blocks with particles on both sides of the quad (within its extent) split into two regions, permanently (like the glue's alt regions but made at run time: needs spare region capacity and nodeReg rewrite); splats bound across the cut rebind to their side; new cut-face splats on both sides (spare splat capacity); embedded state particles made by the old cutter are embedded on their side.
- After that: tools and grasps as contacts on particles (now sphere/capsule/box shapes pushing nodes, grasps = holds through the embedded state particles), ducts/vessels in the hilum, wall lining.

Progress 2026-11-10 night (uncommitted on the PC until dw10 checks out; local master /mnt/project-files/dissect/unity):
- Multi-body done: BodyRef list (_bodies, organs [0,_bodyCount) are bodies, points concatenated with spare Cap for particles a cut makes), flag -surgeo-dissect-world-bodies "Cystic_duct;Cystic_artery;Peritoneum_over_Calot" (_ for space; default = gall bladder only). Thin bodies take only the cells nearest their particles.
- Cuts done, first version: CuttableObject.AnySweep (new static event in TryCut) -> DissectWorld.OnSweep queues the quad; CutUpkeep reads _gX back, ApplySweep removes from each nearby block the particles across the sweep from the block's centroid (recomputes rest mean, mass, pinv), splats and embedded points drop node weights across the sweep; FlushCut uploads ranges. No cut-face splats yet; rim particles the old cutter duplicates ride on both sides.
- dw8: 2 mm run broke because GridClear dispatch passed 65,535 groups (4.4M cells): now cleared in rows (_ClearRow). device_commit_files sent a stale file twice tonight: always check MD5 and push again.
- dw9 (2 mm, all four bodies, cuts): operation completes, gall bladder comes away after 155 sweeps, but quality is poor: duct 75, artery 97, peritoneum 176 lattice particles (too coarse), crumbs of loose splats, gate much worse (jumps 8,166, behind lining 1,081, GB stretch 15 mm), each sweep cost 50 to 75 ms on the main thread. dw10 = managed position copy for speed + a particle keeps its last block. Video /mnt/project-files/dissect/videos/dissect_world_dw9.mp4.
- Next: real frame time without recording (lap_perf style run) to size a 1 mm lattice for Calot's triangle; cut-face splats; side choice for rim particles.
