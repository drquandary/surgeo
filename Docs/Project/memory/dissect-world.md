---
name: dissect-world
description: 2026-11-10 DissectWorld: liver + gall bladder as one GPU particle lattice (paper's way) in the lap chole harness; files, flags, harness hooks, run tags dw1..
metadata:
  type: project
---

Built after the user's "do it right, stop skipping steps" (see [[feedback-no-shortcuts-paper-way]]): organs as particles in ONE solver with particle-to-particle collision, splats on the same particles. Worktree C:\Users\jeffr\SurgeoTest\Surgeo-dissect (branch dissectible-splats), copies in /mnt/project-files/dissect/unity.

- Files: Resources/Surgeo/DissectWorld.compute (Predict, Region, Goal, Embed, Gather, NodeShapes, GridClear/Insert, Collide, Apply, Velocity, Output, NodeF, SkinWorld), Runtime/Tissue/DissectWorld.cs. Flag -surgeo-dissect-world [mm, default 3] (+ -substeps 6 -iters 1 -collide 3 -ae -beta -omega -damp -gravity (0) -splat -body-splat -field-every -organs "name;name").
- Milestone 1 = liver segments (OrganGive.Organs named "Hepatovenous segment"/"Caudate lobe of liver") + SoftBodyObject "Gall bladder..." on one world lattice. dw1: 54,871 particles at 3 mm (GB only 854), 9,788 blocks, 156 shared blocks = the glue, 1,522 liver particles pinned (free side behind the lining), build 6.7 s at load.
- Harness hooks: GB body.ExternallyStepped = true; its state particles ride in the lattice (holds go in via Embed/Gather, state read back async, 1 step behind, 1.2 ms main thread). TissueBed.Suspended (new field): bed holds off, TissueBed.Released breaks shared blocks band by band. StaticSplatRenderer / SoftBodySplatRenderer skip DissectWorld.ClaimsStatic/ClaimsBody. LiverLift blend still runs on the hidden liver mesh as a planning proxy (old fields, tool planner); the physical liver is the lattice. Not-in-world organs = own StaticDistanceField (others + lining) with per-particle as-built depth.
- Lessons: HLSL `q < 4 ? a[q] : b[q-4]` fails ("out of bounds array access"): unpack to arrays. A diagonal term on a block's Aqq made every fit a few % small: organs shrank at rest (GB 19-25 mm off, grid cells over full); use a pseudo-inverse (eigen, drop directions under 1e-3 of the largest). CustomSampler GPU time reads n/a in a player.
- Killing my own running player was refused by the permission layer; wait for a run to end (about 15 min) before rebuilding (the build needs the exe unlocked).
- Run: lap_splat.ps1 dwN player "-surgeo-body-splats 0.3 -surgeo-body-splat-size 1.15 -surgeo-body-splat-band 1.6 -surgeo-static-splats 1.0 -surgeo-static-splat-max 4000000 -surgeo-dissect-world". Logs "[Surgeo] Dissect world: ..." every 150 steps (pairs of two organs overlapping, deepest, main thread ms).
- Still to do (user wants all of it): ducts, vessels, Calot, stomach, duodenum, colon, lining into the world; tools/grasps as contacts; cutting by splat distances; GPU cost numbers; finer lattice for the GB.

Related: [[dissectible-splat-port]], [[dissectible-splat-unity]], [[splat-contact]], [[lsm-gpu-trial]], [[surgeo-pc-workflow]]


Run results and fixes: [[dissect-world-runs]].
