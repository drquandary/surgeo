# Collisions that work for every surgery

Design, 2026-10-19. No code changed. Read from `C:\Users\jeffr\SurgeoTest\Surgeo` at commit 9a30afd7 and the lap chole
memory notes. Cost numbers marked *measured* come from run logs (p54 checks off, p102 checks on). Numbers marked
*estimate* are worked out from the code and particle counts and still need a run to confirm.

## The goal in one paragraph

A new surgery should get correct collisions from its anatomy data alone. No tissue drawn inside an organ, behind the
abdominal lining or through an instrument, with no procedure-specific code and no opt-in flags. The whole collision
system must fit in a real-time frame: 33 ms on the desktop and 11 ms in VR, rendering included.

## Why today's system cannot get there

Lap chole now has a solver-side static field plus nine C# layers after the step, wired up by name in
`LapCholeSurgeon` and `LapSurgeonBase`. There are 76 `-surgeo-lap-*` flags. Each layer was added to fix a failure
that an earlier layer caused. Five root causes sit under almost all of them.

1. **The "static" anatomy moves, so its distance field keeps going stale.** The organs and lining are meshes moved by
   MeshBlend (gas, table tilt, liver lift), OrganGive (pushed off shafts) and WallDent (trocars). The field is built
   from the drawn triangles, so every move means a rebuild: 0.35 to 1.7 s builds, 6.9 s in the background in p102.
   Making that rebuild fit is where the field-ahead, master gather, Burst gather, pending slices, field workers,
   field-cavity and field-deterministic flags came from. While a rebuild runs the field lags the drawn mesh, and when
   the new one is swapped in particles jump. The swap timing is also a main source of run-to-run variance
   (lap-chole-deterministic-runs). ScopeClearance keeps a second voxel field of the same anatomy and has the same
   problem (13 rebuilds a run, 255 to 770 ms each).
2. **Inside and outside come from triangle fronts.** The sign is taken from each nearest triangle's winding or gas
   side. That is fragile on BodyParts3D meshes that are not closed and on triangles under 5 mm² (the `.normalized`
   bug). In p102 step 10, **103k of 158k organ push-outs (65 %) happened at a sign seam.** The field was pushing on a
   guess two times out of three.
3. **Penetration is measured against "as built", not against zero.** Each particle may stay as deep as it started
   (`StaticFieldBinding.Base`), because the anatomy data overlaps (the gall bladder in its fossa, tube ends inside
   vessels). So an overlap in the data is allowed forever. Once the organs move, the stored depth belongs to a shape
   that no longer exists, and held particles can be kept inside. The segment V failure is this case.
4. **Many writers per particle, and the last one is not the collision.** In one step a particle is moved by the
   solver, then the strain limit (moved 1.75 M times in step 10), the boundary step, the step caps, the hold guard
   restore and the late caps. Each post-step writer can undo the field. Each fight showed up as a jump, and each jump
   got a cap. "One boss per particle" was found again and again: LapHoldGuard, the gall bladder's lining contact
   turned off, FieldLastWord.
5. **The push-out is capped and split.** `MaxStep` is 1 mm a substep, and the organ and lining fields run as
   separate jobs that undo each other where a particle is squeezed between them (`FieldPairJob` was the patch).
   Anatomy moving faster than 1 mm a substep (gives at up to 200 mm/s) outruns the push.

These are properties of the architecture, not of lap chole. A new surgery would hit all five and start its own pile
of layers. That is the thing to stop.

## The design: five rules, all inside the solver

### Rule 1. One anatomy, one shape function, shared by the renderer and the collider

Each non-simulated anatomy part (organ, vessel, the cavity lining) is baked once, in the editor, into a **signed
distance field in its own rest frame**. At runtime it is never rebuilt. Everything that moves it is a
**displacement function** that is cheap to evaluate at any point:

- `shape(x) = SDF_rest( T_organ⁻¹ · x − residual(x) − Σ give_c(x) − Σ dent_d(x) )`
- **Blends** (gas, tilt, lift) are split per organ at bake time into a best-fit rigid transform (Kabsch over its
  vertices) plus a small residual displacement grid (5 mm cells). The liver lift is mostly a rotation, so the rigid
  part carries it exactly. The residual stays small, which keeps the inverse lookup valid: one or two fixed-point
  rounds, and it converges whenever the residual does not fold.
- **Give** (OrganGive) becomes a few analytic contacts a frame: a shaft segment, a push vector, Core and Reach. Today
  OrganGive works out these numbers and then writes vertices. It would keep working them out and publish them.
- **Dents** (WallDent) are already analytic (axis, radius, depth, profile). They are published the same way.

The renderer moves its vertices with the **same** function (Burst on vertices, or a vertex shader later).
So what is drawn and what is collided with are the same shape, and they cannot lag each other. Nothing is gathered,
sliced or swapped at runtime.

### Rule 2. Inside is decided by topology, not by the nearest triangle

The bake signs each organ's field with the **generalized winding number** (Barill et al. 2018, "fast winding
numbers"). It gives a correct inside/outside for meshes that are not closed, have holes or have tiny triangles. The
lining's field is signed the same way with its gas side counted as inside, then flipped, so "behind the lining" is a
region and not a guess. Beyond the narrow band, distances come from an exact distance transform at bake time, so a
particle 20 mm deep still has a true gradient out. The 8 mm and 16 mm band limits and the carried sign go away.

Storage is sparse: 1 mm bricks in a band round each surface, 4 mm dense cells elsewhere, fp16. An *estimate* is 2 to
6 MB an organ, about 40 MB for an abdomen on PC. Quest needs only the band bricks.

The bake checks itself. On a million random points per organ the field's sign must match the exact winding number
on at least 99.99 % of them, or the case fails import with the organ named.

### Rule 3. Zero is zero: overlaps in the data are settled at import

`Base` goes away. At bake time each soft body's rest particles are tested against every anatomy field, and each one
inside an organ deeper than 0.5 mm is sorted into one of three kinds:

- **Joined** (a tube going on into the vessel or organ it belongs to, found as today's EmbedJoined does). It gets an
  exemption bit for that one organ, plus an attachment expressed in that organ's rest frame, so it follows the organ
  through the shape function.
- **Bedded** (lying in a fossa, like the gall bladder on the liver). The rest place is projected onto the surface,
  and a **bed tie** is made to the organ's rest-frame surface point. TissueBed's ties, BedSurfaces and BlendFollow
  become data the bake writes.
- **Data error** (CT segmentation overlap). The rest place is projected out, and the soft body's rest shape is
  rebuilt. It is logged in the import report.

After import, every non-exempt particle has a target depth of exactly 0 plus its skin (Rule 5). "Inside" then has one
meaning everywhere: in the solver, in the probes and in the user's eyes.

### Rule 4. One boss: every position change happens inside the substep, collision last

The substep order becomes fixed for every body in every surgery:

1. predict
2. material constraints (distance, volume, bending, clusters), colours in parallel as now
3. holds: grasp, bed tie, rest support and sheet anchors, as compliant attachments
4. strain and inversion limit, as inequality constraints (only past 1 + MaximumStrain, or under MinVolumeShare), in
   the last iteration of each substep, using the same colours
5. instrument shapes (the existing CollideJob), with each tool's pose blended across the substeps so a fast tool
   sweeps instead of jumping
6. soft against soft (Rule 6)
7. **anatomy, last word**: every field near the particle in one job, a few Gauss–Seidel rounds over the fields, a full
   projection with no MaxStep cap (the field no longer swaps, so a full push cannot make a jump)
8. velocities, with the body's MaxVelocity in world units

Two more rules make "one boss" hold:

- **Hold targets are made legal before the substeps.** A Burst job over the attachments projects each target out of
  the anatomy with the same shape function. A hold can then never ask for a place the collision forbids. This
  replaces LapHoldGuard and its Restore. Beds and supports are defined in organ rest frames (Rule 3), so they already
  move with the organ.
- **No script writes particle positions after the step.** SoftBodyManager counts the bodies whose positions changed
  between the solver's finish and drawing. In dev and test builds a nonzero count fails the run, so a new layer cannot
  creep back in.

**Squeezes.** A particle inside two fields whose ways out are more than 90° apart is in a gap thinner than itself.
The rounds in step 7 settle it when they can. When they cannot, the order is: the lining first (never draw tissue
behind the wall), then the organ that is giving way now, then the larger organ. Every squeeze is counted, because a
squeeze means the scene asked for something impossible, and the test reports it.

### Rule 5. The drawn surface is protected, not only the particles

The soft bodies are drawn with a render mesh bound to the particles (RenderMeshBinder). A drawn triangle between two
particles that are both outside can still sag into an organ or across a shaft. That is why the shaft colliders got
1.5 mm extra and LapStaticBoundary checks drawn triangles. Instead, the bake measures, per body, the largest distance
from the drawn surface to the particle hull (its chordal deviation). The body's collision skin is that distance plus
0.5 mm. The skin is data, worked out once, and the same for every surgery.

### Rule 6. Soft against soft in the solver too

SoftBodySurfaceContact gathers the other bodies' triangles on the main thread every step. Instead, once a step, a
Burst job builds one spatial hash of every soft body's surface triangles and lists the particle–triangle pairs within
skin plus one step of travel. Each substep then resolves only those pairs, two-way and mass weighted, or one-way where
the case marks one body as the holder. The same pair list can later carry self collision for a folding gall bladder,
which today falls back to the managed solver.

## How a new surgery gets correct collisions from its anatomy alone

The case's manifest (the CT `surgeo_patient.tsv`, or the BodyParts3D scene list) gains one column, **role**:
`soft` (simulated), `anatomy` (kinematic, may give) or `wall` (the lining). Everything else is worked out:

| Step | What the bake does | Output |
|---|---|---|
| 1 | Per `anatomy` and `wall` part: winding-number sign, exact distance, sparse bricks | one SDF per part |
| 2 | Per blend: per-organ rigid fit and residual grid | blend tracks |
| 3 | Per `soft` body: rest particles against every field; joined, bedded or error | exemptions, bed ties, fixed rest shape |
| 4 | Per `soft` body: chordal deviation of the drawn mesh | collision skin |
| 5 | Checks: sign agreement, residual inversion error under 0.5 mm, no rest particle inside, no part with no gas seed | import report; failing it blocks the case |

A procedure script then only says what the surgeon does (ports, instruments, grasps, cuts, which bed ties a
dissection releases). It has no say in collision. Today's lap appendectomy (`LapSurgeon`) and lap chole
(`LapCholeSurgeon`) would both run on exactly the same rules.

## What to keep and what to drop

| Piece | Verdict | Why |
|---|---|---|
| Burst XPBD solver, colours, step overlap, 33 ms fixed step | **Keep** | It is cheap (soft body step 2.8 to 4.3 ms a frame, *measured* p102) and correct |
| CollideJob with tool capsules and cannulas | **Keep**, add tool pose blending across substeps | Already in the solver |
| StaticDistanceField's build jobs | **Keep as bake code**; signing changes to winding number | Good builder, wrong runtime role |
| FieldConstraintJob and FieldPairJob | **Merge** into one N-field anatomy job (Rule 4, step 7) | The pair job was the right idea |
| OrganGive's choice of push direction | **Keep**; it publishes contacts instead of writing meshes | The decision is sound; the writing costs 7.3 ms |
| WallDent, MeshBlend | **Keep** as displacement sources | They become inputs to the shape function |
| TissueBed, SoftBodyRestSupport, SheetAnchors | **Keep the holds**, made from bake data, in organ rest frames | The holds are needed; the hand placement is not |
| LapStrainLimit (post-step) | **Move into the solver** (Rule 4, step 4) | 3.5 to 10.1 ms on the main thread, and it undoes the field |
| LapStaticBoundary, LapBoundaryStep | **Drop** | 2,448 lines; a post-step fix-up that fights the step |
| LapHoldGuard, LapHoldGuardRestore, StaticFieldPlaces | **Drop**; target projection job | 3.1 to 4.4 ms; replaced by Rule 4 |
| LapSpeedLimit step caps (Before, After, Late) | **Drop**; keep only MaxVelocity | They capped jumps caused by fighting writers |
| FieldLastWord | **Drop** | Collision is already last in the substep |
| RefreshField rebuilds, master gather, field-ahead, Burst gather, workers, field-cavity, deterministic swap | **Drop** | Nothing is rebuilt at runtime |
| SoftBodySurfaceContact's static triangles, BlendFollow | **Drop** | Fields and rest-frame holds cover them |
| ScopeClearance's static voxel field | **Drop**; query the anatomy SDFs | Removes the 255 to 770 ms freezes |
| LapSurfaceProbe, LapToolProbe, LapJumpProbe, GallbladderCensus | **Fold into the audit** below, off the main thread | Today 19 to 24 ms a frame when on, which skews checks-on timings |
| 76 `-surgeo-lap-*` flags | **Remove** all but a few diagnostics (owner log, particle trace, fixed time) | No behaviour should depend on a flag |

## The test that catches clipping in any procedure

**The clip audit.** It is an independent check, and it does not use the solver's fields, so the fields are not
grading their own work. It looks at what is actually drawn.

- **Inputs, every Nth frame:** the drawn vertices of every soft body, every anatomy mesh as drawn (blends, give and
  dents applied) and every tool capsule. They are copied and checked in a background job, so the run's timing stays
  honest.
- **Checks**, each with a per-step count and the worst depth:
  1. a soft vertex, or a sample point inside a soft triangle, inside an anatomy mesh by more than 1 mm (exact winding
     number on the drawn mesh with a BVH)
  2. the same behind the lining
  3. a soft triangle crossing a tool capsule or a cannula
  4. an anatomy mesh crossing a tool shaft (the give failed)
  5. a drawn jump: a vertex moving more than 3 mm in a frame beyond its neighbours' motion
  6. tissue health: inverted elements and edges over 1 + MaximumStrain
  7. squeezes and post-step writers, from the solver's counters
  8. frame time: median and p99 per step, frames over 33 ms and over 100 ms, longest frame (11 ms targets in VR mode)
- **Two ways to drive it:**
  - **Scripted:** every procedure that exists, run with fixed game time. Gate: zero failures from checks 1 to 5, and
    the frame targets met. This replaces lap_gate.ps1's procedure-specific list.
  - **Fuzz:** works for any case with no script at all. It inserts every instrument through every port and drives it
    on seeded random paths through the cavity: sweeping through organs, grasping and pulling random surface particles
    hard, and running every blend at full speed both ways. It runs for N minutes per seed. Any failure is saved with
    its seed and frame so it can be replayed. A new CT patient can therefore be tested for clipping before anyone
    writes its procedure.
- **Import gate:** the bake checks in Rule 2 and the table above, run as EditMode tests for every case in the catalog.

## Cost per frame

Current figures are *measured* in lap chole (p54 checks off; p102 step 10 checks on). New figures are *estimates*
for about 10k soft particles (the four lap chole bodies, 1,000 to 5,100 particles each in p102) and 10 substeps.
"Worker" is time on job threads, which overlaps with drawing under step overlap. "Main" is time on the main thread.

| Piece | Now | New (estimate) |
|---|---|---|
| Soft body solver | 2.8 to 4.3 ms main wait | same |
| Anatomy fields in the solver | inside the solver time; rebuilds of 0.35 to 6.9 s; swaps | 0.6 to 2 ms worker (about 100 ns per particle per substep for 1 to 2 organs; particles more than a step's travel from any surface skip substeps); **no rebuilds** |
| Strain and inversion limit | 3.5 to 10.1 ms main | 0.3 to 0.8 ms worker (one coloured pass a substep, only over-limit edges act) |
| Hold guard | 3.1 to 4.4 ms main | under 0.1 ms worker (one job over the attachments) |
| Step caps, boundary step, field last word | 1 to 2 ms main, plus 0.17 ms per body step | 0 |
| OrganGive | 11 to 13.8 ms main (press 6.5, write 7.3) | 1 to 2 ms main for push choice; vertex write 1 to 2 ms worker (0 if moved to a vertex shader) |
| MeshBlend writes | up to 14 ms main (step 2, gas) | 1 to 2 ms worker (same function as the collider) |
| ScopeClearance static field | 255 to 770 ms freezes, 13 a run | 0; queries the anatomy fields |
| Soft against soft | 0.6 to 1.1 ms main ("static contacts") | 0.5 to 1 ms worker |
| Audit (test runs only) | 19 to 24 ms main (probes) | about 0.5 ms main for copies; checks in background |
| **Collision total, main thread** | **about 25 to 45 ms in steps 10 and 12, plus freezes** | **about 2 to 4 ms** |

**VR.** The substep length (3.3 ms) stays the same, so at 90 Hz a frame runs about 3.3 substeps instead of 10, and
the per-frame physics cost drops to about a third. The estimate is about 1 ms main and 2 to 3 ms worker for
collision, leaving most of the 11 ms for drawing. VR should run an 11.1 ms step with 3 or 4 substeps of the same
length, so it needs no interpolated drawing (a 33 ms step at 90 Hz would).

## Risks and open questions

- **Large blends.** If a blend's residual (after the rigid fit) folds, the inverse lookup fails. The bake detects
  this and splits the blend into stages. This needs checking on the liver lift first.
- **Ray tracing.** Moving the anatomy write to a vertex shader hides it from the ray tracing structures. Keep the
  Burst vertex write until that is solved.
- **Bake time and size.** These are editor costs (an *estimate* of tens of seconds a case), not frame costs. Quest
  memory needs the band-only bricks.
- **Squeezes the scene really asks for** (a tool pressing tissue into the liver) will show up as counted squeezes, not
  hidden clipping. Then a procedure or a give rule must change, and the audit will say where.
- **Results so far do not carry over one to one.** The segment V and behind-the-lining numbers were tuned under the
  old rules. Compare against the audit's baseline, not against old gate numbers.

## Recommended plan

Each step is merged only when the audit is no worse than the baseline and the frame cost is no higher.

1. **Build the clip audit and fuzz driver first**, then run them on today's code for lap chole and lap appendectomy.
   This gives a baseline that works for every procedure, and it shows how the appendectomy fares with fewer layers.
2. **Bake per-organ fields with winding-number signs** and have the existing field job read them (rest pose only).
   Success means sign-seam pushes drop from 65 % to about 0.
3. **Add the shape function**: rigid plus residual blend tracks, give and dents as published contacts, and the
   renderer using the same function. Then delete the RefreshField rebuild machinery and the ScopeClearance field.
4. **Settle overlaps at import** (Base = 0) and add the hold-target projection job. Then delete LapHoldGuard,
   StaticFieldPlaces, BlendFollow and the static triangle contacts.
5. **Move the strain and inversion limit into the substep**, with collision last, and turn on the post-step writer
   check. Then delete LapStrainLimit, LapBoundaryStep, FieldLastWord, the step caps and LapStaticBoundary, and remove
   the flags.
6. **Acceptance:** lap chole and lap appendectomy pass the audit with no collision code in their procedure scripts,
   and a CT patient case passes the fuzz audit before its procedure is written.

Steps 1 and 2 can start while the VR hand thread is using the PC, since the bake and the audit are new code paths.
They need Unity runs only when the PC is free.
