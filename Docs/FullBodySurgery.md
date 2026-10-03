# Full body appendectomy scene

**Surgeo > BodyParts3D > Create Full Body Appendectomy Scene** puts the whole BodyParts3D body (all 2,234 parts,
each with its tissue material) on the operating table and adds a simplified open appendectomy. A scripted surgeon
plays the operation with visible instruments. The tissue response is the Surgeo soft body simulation.

The scene is `Assets/Surgeo/Scenes/FullBodyAppendectomy.unity`. Generated meshes go to
`Assets/Surgeo/Generated/FullBodySurgery` (git ignores `Generated`). It needs the full BodyParts3D download and the
catalog (`Docs/BodyParts3D.md`).

This is a demonstration of the framework, not a validated surgical training model. The steps are simplified and the
tissue parameters come from the material presets (`Docs/MaterialPresets.md`), not from measurements on this anatomy.

## What is simulated, what is scripted, what is static

Simulated (soft bodies):

* The abdominal wall under the incision. A window of the real skin (FJ2810) becomes one layered tissue body
  (`LayeredTissueBody`, `LayeredTissueSpec.AbdominalWall`): skin, fat, fascia and muscle in columns under each skin
  vertex. Each column is as thick as the body there, from the skin to the back of the right external oblique
  (FJ1452), measured by a ray from the skin vertex inward (`WallThicknessScale`). The rim of the window is pinned to
  the static skin (same vertices, so there is no seam), and a rest support holds the wall softly in place
  (`SoftBodyRestSupport`). A blade can cut through every level of the wall (`AllowThroughCut`).
* The appendix (FJ2565) as a hollow organ: a layered wall (`LayeredTissueSpec.BowelWall`, a shell) swept along the
  centre line of the BodyParts3D appendix (`HollowOrganMesh.Centreline`, `HollowOrganMesh.Sweep`). The open end at the
  caecum is pinned; the tip is closed. A cut can go into the wall, through it, or across the whole tube.
* The terminal ileum (FJ2598, distal part of ileum, and FJ2599, ileocecal junction). These are volume soft bodies,
  held at their far ends so the part in front of the appendix can move.
* The right kidney (FJ3147) and a liver segment (FJ2824, hepatovenous segment VIII) as cuttable volumetric organs
  (`VolumetricOrganBody`, the model of `Docs/OrganCutting.md`), held where they lie by a soft support on every
  particle (`VolumetricOrganSupport`). The scripted operation does not cut them; the hands (mouse) can.

Scripted: the paths of the instruments, like a recording of a surgeon's hands. The instruments act on the tissue only
through the simulation. The scalpel cuts with blade sweeps (`BladeSweep`, `CuttableObject.TryCut`). The two Langenbeck
retractors move the wound edges of the wall themselves (`BladeDrivenRetraction`, see "Retraction by the blades"
below): each blade's face holds the wound wall in front of it (`WoundBladeContact`: no tissue goes into the steel)
and its push spreads into the tissue behind the wall (`WoundSpread`), driven by where the blade is. Nothing moves
before a blade touches it, and no edge moves further than its blade has gone. (With `BladeDrivenRetraction` off, the
earlier way: a field of attachments moves each whole edge, `LayeredTissueBody.GripWoundEdge`, and each blade follows
its edge, `RetractorContact` and `DeepContact` inside it.) The
Deaver retractor moves the ileum aside: the ileum in front of its blade face (as wide as the blade plus 15 mm each
side, from 8 mm behind the face to 25 mm in front of it and from 12 mm under the blade's lower end up) moves with the
blade, the rest follows through the tissue. The forceps hold appendix particles with
attachment constraints that move with the jaws. After the division, the free piece of the appendix is released and
the forceps carry it to the kidney dish.

Solid instruments: every instrument part except the scalpel blade has a collider (box or capsule, at least 2 mm
thick) on the `SurgicalTool` layer, the forceps on the `GraspingTool` layer. The abdominal wall and the ileum collide
with both layers, so a handle or blade that touches them pushes the tissue aside. The appendix collides with the
`SurgicalTool` layer only (the forceps hold it). The appendix also collides with the surfaces of the wall (skin, wound
walls, bottom) and of the static parts around it (`SoftBodySurfaceContact`), so it rests on the psoas instead of
falling through it and slides past the wound walls when it is taken out.

Instrument paths: an instrument goes from the tray up to a safe height 20 cm over the wound (`SafeHeight`) plus its
own reach (the distance from the point that leads it to its farthest part, so no part of it comes under the safe
height while it turns in the air), across, and down to a start point. An instrument going into the wound comes down
its own line from the safe height: a line from a point of the incision to the target, so it passes through the
opened wound and not over another instrument's line. The forceps' line passes the skin 3 mm medial of the grasp point and
3 mm across the incision towards the appendix, the scalpel's 14 mm lateral of the start of its stroke and 8 mm
across; the scalpel turns about that
point while it divides the appendix (it does not move sideways in the wound), goes back through the cut to the start
of the stroke and leaves along the line it came in on. On the way back to the tray an instrument leaves the wound
along the skin normal, rises to the safe height (plus its reach) and flies across.

Static: all other parts (bones, organs, vessels, nerves, the rest of the skin and muscles). They do not move during
the run. When the scene is built, the parts in the space the operation uses are moved out of it (see "Operative field"
below), as bowel is packed away in a real operation.

## The operation

The plan is computed from the anatomy when the scene is built:

* Incision: 56 mm long, centred over the base of the appendix at BodyParts3D source (x -82 mm, z 876 mm), a low right
  iliac (Lanz type) incision. The line follows the skin surface.
* Muscle split: 80 % of the skin incision, centred. The depth is the deepest external oblique surface under the
  line (measured from the skin) plus 6 mm.
* Appendix: the base is its most lateral end (next to the caecum). The axis is the main direction of the vertices
  within 26 mm of that end (power iteration). The cut point is on the axis 10 mm from the base end, the grasp point
  19 mm from it, each at the centre of the cross section there.
* Ileum: the push point is the most lateral ileum vertex at the height of the grasp point (within 8 mm). The push
  goes towards the midline.

The scripted surgeon (`ScriptedSurgeon`) plays these steps. At `Speed = 1` the full run is about 50 s:

1. Skin incision: one stroke along the line, in blade steps of about 1.5 mm, through the whole skin into the fat:
   8.7 mm deep (deep enough to reach level 2 of the wall model in the thickest column under the line), and the model's
   cut level limit (`SkinCutLevel` 2, `LayeredTissueModel.CutLevelLimit`) separates only the skin's two levels, so the
   fat under the skin stays joined. (With `BladeDrivenRetraction` off: to the bottom of the skin layer, the skin share
   of the median wall thickness under the line plus 1.5 mm.)
2. The two Langenbeck retractor blades come down over the cut back to back (their centres 1.05 mm either side of the
   line, `BladeEntryHalf`; both come down along the skin normal, so the second does not cross the first) and go
   straight into it from 12 mm above (`BladeEntryHeight`) until their lower edges are 0.2 mm above the bottom of the
   skin (`SkinTipAbove`). Each blade opens its own side of the cut as it goes in: the skin in front of it moves with it
   down to 3 mm under its lower edge (`OpenLead`), fading out over 3 mm more (`OpenRamp`), as a blade pushed into a
   closed cut opens it. Then the blades go out until each face is 12 mm from the line (`SkinHalfOpening`), the skin
   edges with them. The handles rise out of the wound at 45 degrees (`RetractorHandleAngle`).
3. Abdominal wall split, with the blades in the wound holding the skin edges 12 mm from the line: two strokes along
   80 % of the line between the blades, the first to 55 % of the full depth and the second to the full depth (the
   thickest column under the line plus 5 mm), cut through the wall (the model takes the depth along both edges'
   normals together, so the strokes deepen the whole line with the skin held open). Then the blades come back to the
   line (the skin edges with them), take the split layers under the skin too, go straight down until their lower edges
   are 1.5 mm under the wall (`RetractorLipUnder`), each opening its side of the split as it goes in, and out until
   each face is 22.5 mm from the line (`WoundHalfOpening` 18 mm plus `DeepContact` 4.5 mm), every layer with them.
   Until 2 October 2026 the edges were drawn apart before the blades went in, the blades left the wound for the split
   (the skin edges came back over the line by themselves) and each blade stayed 3 mm inside its edge, so the skin
   moved with nothing touching it; until 3 October a field moved the edges and the blades followed them.
4. A Deaver retractor comes down lateral of the ileum (clear of every part of it its blade would meet), holds the
   ileum in front of its blade (see above) and moves it 20 mm towards the midline.
5. Babcock forceps grasp the appendix particles within 7 mm of the grasp point and lift them 12 mm.
6. Division at the base: one stroke of 40 blade steps across the appendix, then up to two more passes 1 mm to each side
   when the pieces are still joined. At the end of each stroke, gaps between the cuts of the stroke are closed
   (`LayeredTissueModel.CloseStrokeGaps`). The largest piece without base anchor particles is the free piece. It is
   released from the rest support.
7. The forceps lift the free piece 16 cm (`RemovalLift`, so the hanging piece clears the drape), carry it across
   to above the kidney dish, lower it and open. The piece falls into the dish.
8. The Deaver retractor lets the ileum go and goes back to the tray. The two Langenbeck retractors stay in the wound
   and hold it open.

`AppendectomyProcedure` recognises the steps from the simulation state only (cut edges, particle distances, piece
labels). It does not listen to the script. The steps must complete in order:

| Step | Recognised when |
| --- | --- |
| Skin incised | the incision lines cut at least through the skin layer add up to at least 30 mm |
| Muscle split | the incision lines cut at least to the bottom of the muscle layer add up to at least 25 mm |
| Wound opened | the median distance between the two wound edges of the longest incision is at least 15 mm |
| Ileum retracted | an ileum particle moved at least 10 mm from its rest position |
| Appendix grasped | an appendix particle moved at least 6 mm from its rest position |
| Appendix divided | the appendix is in two or more pieces and a piece without base anchors holds at least 30 % of the particles |
| Appendix removed | the centre of that free piece is at least 90 mm from the rest centre of the appendix |
| Completed | all of the above |

Each condition is checked on its own. A step shows as done when it and all steps before it are done, so "wound
opened" (true while the retractors hold the skin edges apart) shows together with "muscle split".

## Retraction by the blades

A real retractor moves the wound edge by pushing on it: the steel touches the cut face and the tissue behind follows.
The two Langenbeck retractors do the same here (`ScriptedSurgeon.BladeDrivenRetraction`, on by default). Nothing in
it is specific to the appendectomy: it works on any incision of a layered tissue (`LayeredTissueModel`) and any flat
blade (`BladeShape`, taken from the plate's transform every physics step).

Contact alone does not work in this solver. With only a one sided contact on the blade's face, the tissue next to the
blade is crushed flat against the steel: several millimetres of the edge collapse onto the face, hundreds of
tetrahedra turn inside out, and the tissue behind barely moves. The XPBD tissue does not carry a push from the wound
wall into the tissue behind it within a step; more solver passes, a sliding rest support, a soft layer under the fat,
friction, shape matching clusters and volume weighted link stiffness did not change that
(`WoundBladeContactTests.ContactAloneCrushesTheTissueNextToTheBlade`, run by hand). So each blade has two parts:

* The contact (`WoundBladeContact`). Every particle of the blade's own side of the incision within 45 mm
  (`RetractRadius`) carries a one sided plane contact (`AttachmentMode.PlaneContact`, solved after all other
  attachments, so nothing pulls a particle back into the steel), set every physics step from the blade's pose: the
  plane of the face 0.5 mm in front of the steel (`BladeGap`), or, for a particle inside the plate near an end, the
  plane of that end. A particle up to 1.5 mm behind the plate (`BladeInside`) is still pushed out in front of it (a
  blade goes into a closed cut on the line between the two faces), and up to 1.5 mm past each end (`BladeEndReach`) a
  particle is kept in front of the face's plane: tissue just past the end of a blade goes with the edge it holds.
  Without that, a corner of the plate showed through the tissue that wraps round its end for half a second while the
  blades went out (14 instrument points in the wall in the scene). The particles the other side's contact also has
  (the uncut tissue under the incision) are left out. The contact only pushes: a particle in front of the face is
  free.
* The spread (`WoundSpread`). The tissue of the blade's side near it is held by attachments whose targets follow the
  blade. The share each particle takes is a lens along the incision and even across it
  (`LayeredTissueModel.WoundSpreadField`): 1 within 12 mm of the blade's centre along the incision
  (`SpreadHalfWidth`, the blade's 10 mm half width plus its gap plus `BladeEndReach`), falling linearly to 0 at the
  ends of the incision; across, 1 minus the distance from the line over 45 mm; only the levels the cut separated.
  Each particle moves by its share of how far the blade's face has gone past where the wound wall was when the blade
  took it, so nothing moves before the face reaches the wall and nothing further than the face has gone; when the
  blade goes back towards the line, the tissue comes back with it. Particles more than 3 mm under the blade's lower
  edge (`OpenLead`) do not move yet, fading out over 3 mm (`OpenRamp`): the cut opens where the blade has gone into
  it.

The wall does not collide with the two plates through the ordinary collision (`SoftBodyObject.IgnoredColliders`): its
particles rest a particle radius (3 mm here) from a collider, so the edge could not touch the steel. The blades' own
contact holds the walls 0.5 mm from it instead. The ileum still collides with them. The skin is held by its own pair
of spreads from step 2, the deeper layers by a second pair from step 3; the wall's rest support lets go of what the
spreads hold (two attachments on one particle fight).

## Blood

The cut tissue bleeds, for the picture only (it does not change the simulation). Three parts:

* **Where blood is and how it moves** (`BloodFilm`, Core, and `TissueBleeding` on the abdominal wall and the appendix).
  Every particle has an amount of blood (about the film depth in millimetres: 0.1 a red film, 1 a pool, at most 2).
  Every particle on a wound wall bleeds from the moment it is cut: `BleedRate` (0.22 per second) times its layer's
  share (muscle 1, skin 0.8, mucosa 0.6, fat 0.4, bowel serosa 0.4, fascia 0.1), times a variation over the tissue
  (patches of 4 mm from 0.35 to 1, and 4 % of the points small vessels that bleed 5 times more), falling over 12 s to
  0.2 of it (a fresh cut bleeds, then oozes). The blood moves on the wound walls and on the skin (or serosa) within
  3 mm of them, with the particles' current positions and gravity: what is more than a particle holds runs to its
  lower neighbours, most of it down the steepest way (shares in proportion to slope cubed), so it runs in streaks; a
  pool widens slowly on the flat; at the lowest point of an open edge (the bottom of the wall, cut through) more than
  0.6 drips off. A wound wall holds a coat of 0.3 and the skin 0.15 (each 0.3 to 1.7 times that in 3 mm patches, so
  the cut tissue and the skin edge show through in places); blood that runs past the 3 mm band leaves it (and
  runs on to the drape, see below). Blood is not drawn on the skin
  farther away (its triangles are large there, and a run across them showed their straight edges; in an operation
  that skin is swabbed or under drapes), under the wall or in the lumen of the appendix. Flow and spreading only move
  blood: blood comes only from the cut surfaces and leaves only by drips and by a swab.
* **How it looks** (`Surgeo/TissueHDRP`, `SurgeoBlood.hlsl`). The amount per particle goes to the vertex colours
  (`LayeredTissueRenderer.ApplyBlood`; red = 1 - amount / 2, the other channels a fixed signature, so a mesh without
  vertex colours shows no blood). The shader treats blood as a film on the tissue: it scatters back its own dark red
  (darker in deep pools) in the share 1 - exp(-6 x amount), which hides what is under it, and what still comes from
  under it is absorbed per colour channel (Beer-Lambert, much more in green and blue than in red: a thin film tints
  the tissue red). Under blood the surface is smooth and wet (smoothness 0.86 to 0.92), a pool fills the texture
  relief, metal turns dielectric and subsurface scattering is reduced. The thickness varies with a value noise in the
  rest shape (4.5 and 1.5 mm features; it stays on the tissue as it moves), which also makes the film edge ragged,
  and in the raster passes the film edge has a small relief, so a pool shows its rim in the highlights. Every pass,
  the ray traced ones included, draws it.
* **Blood on the instruments** (`InstrumentBlood`). The scalpel blade, the forceps jaws and the retractor blades
  use the same steel on `Surgeo/TissueHDRP`. Each gets a film (up to 0.3) from its tip back to the farthest point of
  it that came within 3 mm (the wound retractors 5.5 mm: the edge they hold lies about 2.5 mm from the blade's centre
  plane) of bloody tissue (amount over 0.05); it stays (nothing wipes it).
* **Where the blood that leaves goes** (`BloodStains`, `BloodStainField` in Core, drawn by `BloodStainDecals` with
  HDRP decal projectors). The film's drips (`BloodFilm.Drips`) gather per point until they make a drop (0.25
  units). A drop from the underside of a wall cut through falls straight down onto the first static part of the
  operative field under it (its collider) and makes a glossy pool there (one unit covers 45 mm2); a drop from the
  edge of the skin band runs on downhill over the skin (the skin's plane where it left) until it reaches the drape
  (looked for straight down under the run, up to 20 cm) and soaks in there (90 mm2 a unit, wicking out from half of
  that over 15 s): the dark spots on a drape at the edge of its window below a wound. A drop from a cut that does
  not go through stays in the wound (counted, not drawn). A landing within 4 mm of a stain of the same surface joins
  it. The stains are round splats (a 2 by 2 atlas made in code, `BloodSplatTextures`): a pool is dark where it is
  thick and brighter at its thin edge, with a few satellite drops, and smooths the surface it covers; a soaked stain
  is fresh red with a ragged, darker rim and keeps the cloth's weave.
* **A gauze swab** (`Swab`). After the skin incision the surgeon blots the incision with a folded cotton gauze pad
  (60 mm, 6 mm thick, an open weave texture made in code) in three dabs along it and lays it on the drape beside
  the window, on the side away from the ileum retractor, where it stays. Points over its face take the blood within
  6 mm off the film (`TissueBleeding.TakeNear`, `BloodFilm.Take`, at most 60 units a second over the face) and the
  blood stays in the gauze as stains in its own frame, soaked through it.

`-surgeo-blood-set Name=value,...` sets fields of every `TissueBleeding` (for example `BleedRate=0.3,WallHold=0.2`),
`-surgeo-instrument-blood-set` those of every `InstrumentBlood`, `-surgeo-stains-set` those of `BloodStains`, and `-surgeo-blood-look Name=value,...` the blood
look of every tissue material (`Color=r:g:b` in sRGB, `Absorb=r:g:b:scatter`, `Smoothness`, `Bump`, `EdgeNoise`,
`Noise=coarse:fine:weight`, `Cover=start:full`). The surgeon logs the blood after every step
(`Scripted surgeon blood after ...`). The values were chosen by comparing step pictures of runs with different
settings (for example `WallHold` 0.12 and 0.18, blood colour 0.44 and 0.36). Under the surgical field lamps
(3 October 2026) the blood at 0.44 looked bright and jelly like; it is 0.36, 0.03, 0.04 (sRGB) since then
(`HdrpMaterials.BloodColor`, set by `ResetBloodLook` over the shader's default).

This is a drawing model, not fluid dynamics: no inertia, no surface tension, no mixing, no clotting, no suction.
A stain on a static part stays where it landed (the ileum carries none: a drop falls through it to the static parts
under it), the static anatomy does not bleed, and the colours and rates are chosen by eye, not measured. Since 3
October 2026 (round 13) the wound bleeds more (`BleedRate` 0.22 instead of 0.15, `WallHold` 0.3 instead of 0.18,
instruments up to 0.3 instead of 0.12), chosen from step pictures of both settings after the comparison with photos
of open appendectomies (blood on the wound walls, the instruments, the swabs and in spots on the drape; the skin
around the wound mostly clean).

## The look of the operating field

Four parts make the operating field look like a real one (3 October 2026). All values are chosen by eye; none is a
measured optical property.

* **Shine** (`HdrpMaterials.SurfaceFor`, `SurgeoSurface.hlsl`). The tissue materials have no clear coat: HDRP's coat
  is a fixed, very smooth layer (perceptual smoothness 0.9) over the whole surface, and with it the organs looked
  wrapped in plastic and the skin had white sparkles. A moist surface is wet in patches with fine ripples instead:
  film patches about 2 mm across (smoothness 0.86) over a share of the surface (70 % of the look's wetness, at most
  90 %: bowel 63 %, muscle 53 %, fat 42 %), each with a ripple relief of 20 micrometres, on a base 0.12 less smooth
  than before. The highlights break into small spots, as on real tissue. Blood keeps its own smooth film on top.
* **Skin.** Dry (no film): pores (small dull dips, 40 micrometres deep, in a 0.7 mm grid), furrows (lines about
  0.4 mm wide in two crossing families a few millimetres apart, 12 micrometres deep) and colour variation over
  centimetres and millimetres (redder and darker spots). The skin of the operating field (the simulated wall) is
  painted with povidone iodine within 15 cm of the incision (`Tissue_SkinPrepped` on the wall and on the static skin,
  which share the catalog frame, so the stain runs on across the wall's pinned rim): orange brown, uneven in streaks,
  with a ragged edge, the dried film a little smoother. The relief fades out where a feature is under about two
  pixels, so it does not shimmer.
* **Drape.** The patient is covered from the feet to the anaesthesia screen; only a window of 60 x 90 mm around the
  incision shows the prepped skin (see How the scene is made).
* **Light** (`OperatingRoomBuilder.Build` with `surgicalField`). One strong lamp almost straight above the field (a
  little towards the head and the surgeon's side, 12 units), a weaker one from the other side (5), both with lamp heads
  of 25 cm radius (very soft shadows, ray traced) and a light field about 20 cm across (spot angle 28 and 30 degrees,
  inner cone 35 and 30 %); the ceiling light and the panel lights at 0.6, the sky 0.8 EV darker, and the exposure set
  for the field (EV100 0.5, from -1.91; `SurgeoHdrpSetup.EnsureSurgicalFieldProfile`, a volume over the Surgeo HDRP
  volume). The field is bright and the room is dim, as in an operating room.

## Controls

* P: start the scripted surgeon, pause, resume. Backspace: reset the patient and the instruments.
* L: anatomy layers (surgical view with drape, skin without drape, muscles, organs and skeleton).
* H: hide or show the step panel.
* F1 surgeon view, F2 close up, F3 full body, F4 room. Middle mouse drag orbits, W and S move closer or farther.
  During the run the camera follows the work. Moving the view by hand stops that.

## Command line (desktop build)

* `-surgeo-demo-surgery`: play the scripted surgeon 2 s after start. The log gets "demo surgery finished after X s"
  with frame times.
* `-surgeo-step-shots DIR`: a screenshot for each step (01_skin_incision.png to 08_done.png).
* `-surgeo-view N`: start view (1 to 4 as the F keys, 5 right flank).
* `-surgeo-no-director`: keep the start view during the run.
* `-surgeo-layers N`: start layer (1 surgical view with drape, 2 skin, 3 muscles, 4 organs and skeleton).
* `-surgeo-hud 0`: start with the panel hidden (for clean DLSS 5 captures).
* `-surgeo-screenshot FILE`, `-surgeo-shot-delay S`, `-surgeo-quit`: as in the other scenes.
* `-surgeo-clip-check DIR`: the clipping probe (`ClippingProbe`). Every 0.25 s of the run it counts instrument surface
  points (1.5 mm apart) inside static anatomy, the wall, the appendix, the ileum and other instruments, soft body
  particles inside instruments, soft body particles inside static anatomy that were not inside it at rest, and
  appendix particles inside the wall. The scalpel blade in the tissue it cuts and the forceps jaws in the appendix are
  counted apart as expected contact (the blade in the mesoappendix and the appendicular vessels too: they are divided with
  the appendix in the operation, static here), appendix particles in the parts it is attached to as well, and ileum particles in the mesentery of the small
  intestine (the ileum's own mesentery, static here, while in a patient it moves with the bowel it holds). It writes
  `clipping.csv` to DIR and logs the largest values of every step at the end, and for every instrument part with
  points in the wall where they are (along the incision from its middle, across from the line, depth below the skin
  plane, in mm), the layers of the tetrahedra that hold them and how many of those are stretched (a tetrahedron the
  cut did not separate stretches across the opening).
* `-surgeo-surgeon-set Name=value,Name=value`: set public fields of the scripted surgeon (float, int, bool) for a
  check of the choreography, for example `RetractorContact=0.0022`. Each setting is logged.
* `-surgeo-light-set "Name:I=12,R=0.25,O=28,P=35;Name2:I=0.6"`, `-surgeo-exposure EV100`,
  `-surgeo-sky-exposure EV`, `-surgeo-material-set "Name:_Prop=a/b/c/d|_Prop2=x;Name2:..."`: variants of the lights
  (intensity, shape radius, spot angle, inner spot percent), the exposure, the sky and material properties, for
  comparisons without a rebuild (`SurgeoLookOverrides`, HDRP). Each change is logged.
* `-surgeo-sweep-out FILE`: record the operative sweep of the run (see Packing).
* `-surgeo-no-tool-colliders`, `-surgeo-no-soft-contact`: turn the instrument colliders or the appendix's surface
  contact off, for comparisons.
* `-surgeo-close-view`: the camera director looks down into the wound at every step (for checking).

Batch mode build of the scene: `-executeMethod Surgeo.Editor.Rendering.SurgeoRenderCheck.RenderFromCommandLine
-surgeo-build-scene fullbody -surgeo-out DIR` (builds and renders the check images), or
`Surgeo.Editor.BodyParts3D.FullBodySurgerySceneBuilder.BuildFromCommandLine`. Desktop build:
`Surgeo.Editor.Rendering.SurgeoDesktopBuild.BuildFromCommandLine -surgeo-scene
Assets/Surgeo/Scenes/FullBodyAppendectomy.unity -surgeo-build-path DIR`.

## How the scene is made

* Supine pose: the patient root has the rotation `Quaternion.LookRotation(Vector3.down, Vector3.right)`. The root's
  local space stays the catalog frame (X patient's left, Y up, Z posterior, metres), so the head is at +x and the
  patient's left at -z. The surgeon stands on the patient's right (+z side).
* Skin and muscle windows: BodyParts3D skin and muscles are thin closed shells (two sheets). The window keeps only
  the front sheet (triangle normal towards -Z) in the largest connected piece inside the window box. The back sheet
  under the window is left out. Other front slivers stay in the static mesh (`WindowClasses`). The skin window is
  subdivided once (`MeshSubdivision.Midpoint`, columns about 4.5 mm apart; the layered model refines its triangles
  near the blade by itself) and becomes the top of the layered abdominal wall. The external oblique window is cut out
  of the static muscle; the wall's muscle layer takes its place.
* Wall thickness: for every skin window vertex, a ray goes inward against the vertex normal through the external
  oblique mesh (`WallThicknessScale`). The distance to the back of the muscle sets the column thickness, as a factor
  of the spec thickness (31.5 mm), clamped to 0.4 to 2.5. A column whose ray finds only the front of the muscle gets
  that distance plus 10 mm; a column whose ray misses the muscle takes the mean of its measured neighbours.
* Appendix wall: `HollowOrganMesh.Centreline` finds the centre line and radius of the BodyParts3D appendix from its
  base (the end nearest the caecum); `HollowOrganMesh.Sweep` builds an even tube along it (rings 1.5 mm apart, closed
  tip). The muscle coat of the wall has an in plane prestretch of 0.97 (illustrative), so an opened wall gapes.
* Kidney and liver segment: `OrganSurface.ShrinkWrap` makes a clean closed surface (2.5 mm edges) around the
  BodyParts3D mesh; `VolumetricOrganBody` fills it with tetrahedra when the scene starts.
* Skin conformer: some BodyParts3D parts reach through the skin (neck muscles, sternum, superficial veins).
  `SkinConformer` pushes their vertices 1.5 mm under the outer skin sheet. The head (above 1.43 m) and parts that
  stand out more than 12 mm (they lie in a body opening such as the orbit or the nose) are left alone. The build log
  lists every part it moved.
* Drape (`BuildFenestratedDrape`): one sheet over the table from the foot end to the anaesthesia screen 36 cm towards
  the head from the incision, lying on the body (a height field of the skin, 1 cm cells, lifted 4 mm, spread like
  cloth so it tents over edges, smoothed), open over a window around the incision (`DrapeWindow`: 17 mm beyond each
  end of the incision and 30 mm either side of it, in whole cells, with the grid lines through its edges so the
  opening has straight edges; 60 x 90 mm). The window lies inside the skin patch, so the drape hides the patch's pinned
  rim, and only the prepped skin shows. Skirts hang down the table sides and the foot end, and the anaesthesia screen
  is a sheet across the table from 40 cm under the table top to 45 cm over it. Until 3 October 2026 a sheet covered
  only the legs and the pelvis, and the whole abdomen and chest were bare skin.
* Instruments: a Mayo tray over the legs with a scalpel, Babcock forceps, two Langenbeck retractors, a Deaver
  retractor, a folded gauze swab and a kidney dish. The retractor blades are built at the handle angle the script holds them at (45 degrees
  for the Langenbecks, 60 for the Deaver), so they hang straight down into the wound; the Langenbecks have plain blades
  (a lip would have to go into tissue that is not cut). Colliders as in "Solid instruments" above.
* Tissue between the organs (`BuildGapFill`, `GapFill` in Core): the BodyParts3D organs float in empty space, where a
  patient has fat, omentum and mesentery, so the wound showed dark gaps between them. Near the operative field (a 130
  mm box round the middle of the way from the incision to the appendix base, 2.5 mm voxels) every voxel inside a part
  is marked (the static parts except skin and hair, by ray parity; the soft bodies at rest; the abdominal wall's slab
  under the skin window), and the parts are closed with a 7 mm ball (an exact distance transform twice): what the
  closing adds is the narrow gaps between the parts (up to about 14 mm wide). The fill is that, minus the wall's slab,
  minus the operative sweep grown by 3 mm (the space the operation uses), minus everything within 4 mm of the soft
  bodies at rest (they move), minus pieces under 40 voxels; its surface (surface nets over the set blurred once, three
  passes of smoothing) is a static part with the fat look, with a field collider like the other parts. General: it
  needs only the parts and the space the operation uses.
* Operative field: every static part within 70 mm of the line from the incision to the appendix tip (127 parts) gets
  a mesh collider (a readable copy of its mesh) on the `OperativeField` layer. No soft body collides with that layer;
  the colliders are what the clipping probe measures against, and the appendix's static contact surfaces.
* Packing (`PackOperativeField`): the space the operation uses is recorded once from the scripted run in the desktop
  build (`-surgeo-sweep-out`, file `Assets/Surgeo/Generated/FullBodySurgery/OperativeSweep.bytes`: every 1.5 mm voxel
  an instrument, the appendix or a moved soft body particle (more than 3 mm from rest) went through). The builder
  grows it by 3 mm and adds the appendix at rest plus 2.5 mm (for the parts the appendix is not attached to), then
  moves each static part that reaches into it: one direction of 26 (none towards the skin) with the least total push,
  every point in the space pushed until it leaves the space for good, the push fading with distance (0.5 mm per mm) so
  the part bends instead of tearing. Bones are never moved. A part that would have to move more than 25 mm (the
  mesentery of the small intestine, under the ileum the Deaver moves) is pushed 25 mm, and the points still in the
  space are reported. Static parts do not collide with anything, so this is what
  keeps the instruments and the appendix out of them.
* Appendix floor: the field colliders of the static parts within 40 mm of the appendix, except the ones it is attached
  to (the part that holds its base, the caecum, and the mesoappendix and appendicular vessels), are the static
  surfaces of the appendix's `SoftBodySurfaceContact` (simplified to about 3 mm edges). Each step the contact adds the
  triangles within 6 mm of a particle that moved from rest, plus the farthest a particle travels in that step. Its
  particles are limited to 0.25 m/s, so none crosses a surface within a solver substep.

## Verification

Measured on the test PC (Unity 6000.0.80f1, RTX 4090, Windows 11) on 1 October 2026, with the PC ray tracing path
(HDRP, `Docs/RayTracingHDRP.md`).

Scene build (batch mode, 105 s): 2,229 static parts and 6 soft bodies. Skin window: 224 front triangles (232 back
triangles left out, no slivers), 896 triangles after one subdivision. Abdominal wall thickness (skin to the back of the
external oblique): 12.6 mm smallest, 16.5 mm median, 30.3 mm largest (403 columns measured to the back of the muscle,
1 to its front, 97 filled from neighbours). Wall depth along the incision: 25 mm. Appendix wall: 1,101 surface
vertices, centre line 77 mm, radius 3.4 to 4.9 mm. Kidney and liver segment: wrapped surfaces of 10,242 vertices each.
Ileum: 414 and 172 particles. Desktop build: 360 MB, 0 errors, 0 warnings.

At start: abdominal wall 501 columns, 3,006 particles, 13,440 tetrahedra, 6 levels; appendix wall 1,101 columns,
4,404 particles, 19,620 tetrahedra; kidney 6,878 tetrahedra (1,645 particles, 3.3 s to build); liver segment 9,359
tetrahedra (2,157 particles, 3.8 s to build).

Scripted run in the desktop build (1600 x 900 window, `-surgeo-demo-surgery`), the same in every run on this day:
all 8 steps recognised, in order, at 4.7 s (skin incised), 14.9 s (muscle split and wound opened), 28.8 s (ileum
retracted), 34.3 s (appendix grasped), 39.9 s (appendix divided) and 43.9 s (appendix removed, completed), in
simulation time. With the final instrument paths (higher carry to the dish) the run on the final build gave 4.7 s,
14.8 s, 28.7 s, 34.3 s, 39.9 s and 43.6 s. Skin incision: 38 cuts in 38 blade steps along a 57 mm line, 2.8 mm deep; 56 mm cut through the skin.
Retractors: 260 and 275 particles on the skin edges, wound gap median 20.7 mm (largest 35.2 mm). Wall split: 22 cuts
in 62 blade steps, 24.7 mm deep; 50 mm of incision cut to the bottom of the muscle layer (55 of 61 incision points
through the wall); the wall stays in one piece; then 1,541 and 1,631 particles held through the wall. Ileum: 135
particles moved 20 mm. Appendix: 591 particles grasped and lifted 12 mm; one stroke of 40 blade steps (10 cuts) divides
it into 2 pieces, the free piece 4,232 particles (84 %), which ends in the kidney dish 506 to 507 mm from where the
appendix lay. No abdominal wall particle is more than 30 mm from its rest position at any step (largest 18 mm, at the
retracted edges).

Cut cost in that run: the slowest whole cut call (model, simulation update and drawing data) 23.7 ms on the wall and
25.3 ms on the appendix. Before two fixes of this round, a wall cut call took 100 to 1,300 ms: the rest support
sorted every particle near each new particle by distance (quadratic in the count; it now asks for the set only), and
the start of the run rebuilt the uncut kidney and liver (7 to 11 s; an uncut volumetric organ now only goes back to
rest, `VolumetricOrganBody.ResetUncut`). The frame times are in `Docs/RayTracingHDRP.md`.

Tests on the same day: Unity EditMode 12 of 12, PlayMode 309 of 311 (2 skipped, 0 failed); the Core tests with plain
.NET 8, 269 of 269.

What was looked at by eye: the step screenshots of the runs (close up view) with ray tracing on and off. Lighting,
the wet skin, the fat and muscle in the wound and the steel are as intended.

### Clipping (2 October 2026)

The clipping probe (`-surgeo-clip-check`, see Command line) counted, every 0.25 s of the scripted run, instrument
surface points (1.5 mm apart) inside tissue and soft body particles inside instruments or static anatomy. The table
gives the largest count of one check over the whole run (1280 x 720, close view). "Before" is the first probe run:
the round 9 instrument paths, with the new instrument colliders and the appendix surface contact turned off
(`-surgeo-no-tool-colliders -surgeo-no-soft-contact`). "After" is the final run: the operative sweep recorded in a
first run of the same build, the static anatomy packed out of it, then measured in a second run.

| Count (largest in one check) | Before | After |
| --- | --- | --- |
| Instrument points in static anatomy | 1,087 | 0 |
| Instrument points in the abdominal wall | 2,074 | 0 |
| Instrument points in the appendix (not the blade or the jaws) | 108 | 0 |
| Instrument points in the ileum | 440 | 0 |
| Instrument points in another instrument | 604 | 0 |
| Wall, appendix and ileum particles inside instruments | 503, 178, 37 | 0, 0, 0 |
| Appendix particles newly inside static anatomy | 2,100 | 0 (0 in the parts it is attached to as well) |
| Appendix particles inside the wall | 503 | 0 |
| Ileum particles newly inside static anatomy | 8 | 0 (0 in its own mesentery as well) |
| Wall particles newly inside static anatomy | 2 | 1 (in the right superficial epigastric vein, a static vessel that runs in the wall) |
| Expected contact (scalpel blade in the tissue it cuts, jaws in the appendix) | 202 | 200 |

What changed, found with the probe's own diagnostics (where the points lie in the wound frame, which layer, how
stretched the tetrahedra that hold them are, and the instrument's pose): the blades were inside tetrahedra that the
wall split had not separated (the split went through only 31 of 61 incision points while the skin was held open; the
strokes now run with the skin back over the line, 54 of 61, and the model takes the depth along both edges'
normals, 55 of 61 even with the skin held open); a deep grip made under held skin moved the edges by half (grips are
now measured in the rest shape); the blades went to the bottom of the skin cut while only the skin was cut (the cut
skin edges slope down to the line); the scalpel's handle, offset from its blade, crossed a retractor blade and the
forceps (the edge now leads, the scalpel turns about its point at the skin, goes back through the cut and leaves on
its way in); instruments turning in the air swept through the forceps' rings (they now fly at the safe height plus
their own reach and come down their own lines); the Deaver's blade lay inside the ileum where the ileum wrapped round
its edges (the block it holds is larger); the ileum went 37 particles deep into its own mesentery, a static sheet
that would have to move 43 mm (it is now pushed 25 mm, and the ileum stays out of it). Packing moved 31 static parts:
the mesentery of the small intestine 25 mm, the middle and distal parts of the ileum up to 21.8 mm, the mesoappendix
18.0 mm, the right inferior epigastric artery 15.8 mm, the appendicular artery 13.5 mm, the psoas 12.8 mm, the
ascending colon 10.5 mm, the others less.

Frame time without the probe (1280 x 720, ray tracing on), on an intermediate build, two runs each: 35.1 and 37.9 ms mean with the
instrument colliders and the appendix surface contact, 30.4 and 33.0 ms without them. The difference came mostly from
the removal of the appendix (step 7): with up to 2,000 contact triangles the appendix's collision step took 16 to 19
ms, the fixed step fell behind and frames reached 300 to 480 ms for about 3 s. After two changes (the wall triangles
far from the appendix are rejected before any transform; the Burst collision step tests each particle only against
the shapes in its cell of a grid when a body has 64 or more shapes) the appendix's step took 8.5 to 12 ms and the
mean frame was 30.4 ms, with 4 frames of 270 to 390 ms left, in 61.5 s of real time for the 62 s of the operation.
The scripted surgeon now limits the catch up (`MaxFrameTime`, `Time.maximumDeltaTime`; the cutting labs use 50 ms):
in a heavy moment the simulation runs slower for a moment instead of the frames growing. Final build (the contact also
takes in the triangles a particle can reach within the step), timing runs in one session: with the default 100 ms,
three runs of 61.3 to 63.9 s of real time for the 62 s of the operation, mean frame 28.7 to 29.7 ms, worst frame 122
to 275 ms (at most one frame over 250 ms); with 50 ms, 63.4 s, 27.0 ms, worst 150 ms; with the project's 1/3 s, 61.4
s, 30.9 ms and 9 frames over 250 ms (worst 367 ms). In an earlier session, while other programs on the PC used CPU
time, five runs with 50 ms took 68.8 to 85.6 s (mean frame 26.1 to 32.4 ms), and two without the instrument colliders
and the appendix contact 63.1 and 69.4 s (29.4 and 29.9 ms).

Tests on 2 October: Unity EditMode 12 of 12, PlayMode 316 of 318 (2 skipped, 0 failed; new: the surface contact on a
static mesh, on a fine static mesh (the shape grid) and on another soft body, the operative sweep file); the Core
tests with plain .NET 8, 272 of 272 (new: the flat retraction field, the skin grip through the split, a stroke along
a wound with turned edges).

### Blood (2 October 2026)

Five builds were tuned by step pictures (close view, 1280 x 720), looked at one by one. What was seen and what changed:

| Build | Seen in the pictures | Change for the next build |
| --- | --- | --- |
| 1 | the blood ran off the wound walls and the bottom edge (Hold 0.05: 763 of 908 units dripped) and spread over the skin as a pale, speckled sheet; the incision line orange | per surface hold (walls 0.15, skin 0.3), runs down the steepest way (slope cubed), no blood in the lumen, larger noise features |
| 2 | red at the lips and a pool at the lower lip, but an orange red flag with straight edges on the lateral skin (the large skin triangles away from the cut); no blood on the retractor blades | blood on the skin only within 3 mm of the wound; colour as absorption plus scattering (darker, less orange); wall coat 0.12, fat share 0.4; retractors reach 5.5 mm (their edge is held 3 mm in front of the blade) |
| 3 | blood confined to the wound and its edges, deep red; the scalpel blade a flat red block (film 0.4); the retractor blades a pink mirror (a Unity cube's lightmap UV1 was read as a rest frame, so the band was mapped wrong) | instrument film 0.12; instrument band in object space |
| 4 | the retractor blades with a red face; three settings compared (wall coat 0.12 and 0.18, blood colour 0.44 and 0.36) | wall coat 0.18, skin coat in patches |
| 5 | final (the video) | |

Final build, end of the scripted run: the abdominal wall had 681 bleeding points and 858 wet points, 241 units of
blood on it, 974 bled and 732 dripped off the bottom of the wall (blood made minus blood dripped equals blood on the
surface, as the Core tests check); the appendix 320 bleeding points, 126 units, 247 bled, 121 dripped. Blood on the
instruments: scalpel blade 18 mm from the tip, one forceps jaw 9 mm, the Langenbeck blades 17 and 19 to 25 mm, the
Deaver blade 0 to 11 mm (it differs between runs). The blood step took 0.3 to 0.55 ms per body
per frame (film, wet grid and vertex colours). Clipping probe in all five builds: every count 0, except the 1 wall
particle in the static vein, as before. Frame time without the probe (1280 x 720, ray tracing on): 29.0, 31.9 and
30.3 ms mean (63.2, 63.4 and 63.7 s of real time for the 62 s of the operation; before the blood, 28.7 to 29.7 ms);
one more run of the same build gave 33.3 ms with the median frame at 33.3 ms (8.3 ms in the other runs), which
looks like a frame pacing change on the PC, not the blood.

Tests on 2 October (after the blood): Unity EditMode 12 of 12, PlayMode 327 of 329 (2 skipped, 0 failed; new: an
uncut patch stays dry, a cut wound bleeds, the blood runs down and reaches the vertex colours with the signature, an
instrument dipped into the wound picks up blood from its tip); the Core tests with plain .NET 8, 281 of 281 (new: 9
blood film tests: runs downhill and pools, a flat pool spreads but does not run, a low point on the open edge
drips, a source bleeds then oozes, topology changes keep the blood, the open edge is found in linear time, the
steepest way takes most, a particle keeps its own hold, clear starts dry).

### Realism pass (3 October 2026)

Request: "why does the skin move on its own? also the organs look to shiny, how can we make it all look more
realistic?", then option A (the look first: shine, skin, drape, light; then the motion). Builds r12 to r16, each
looked at step picture by step picture (close view, 1280 x 720), with variants run without a rebuild
(`-surgeo-exposure`, `-surgeo-material-set`, `-surgeo-blood-look`, `-surgeo-surgeon-set`).

| Measure | Round 11 | Round 12 |
| --- | --- | --- |
| Small white highlight spots on the skin left of the wound (step pictures; connected bright, colourless areas up to 300 pixels) | 81 to 256 per picture (0.12 to 0.49 % of the area) | 0 |
| Small highlight spots around the wound, steps 3 to 6 | 51 to 88 | 1 to 5 |
| Wall split strokes through the wall (of 61 incision points) | 54 | 60 |
| Clipping probe, whole run | every count 0 except 1 wall particle in a static vein | every count 0 (the vein particle too) |
| Mean frame time without the probe (1280 x 720) | 29.0 to 31.9 ms | 30.3 to 31.9 ms (three builds) |

What was compared and chosen:

* Exposure EV100 0, 0.5 and 0.8 with the surgical field lamps: 0 washed the skin and the iodine out under ACES, 0.8
  was dark; 0.5.
* Iodine: the first colour (linear 0.75, 0.38, 0.14 at 0.9) read as orange skin; 0.62, 0.27, 0.09 at full strength
  reads orange brown. The first build stained only the wall's skin, and where the window passed the wall's pinned rim
  unstained static skin showed as light triangles; the stain now covers the skin within 15 cm on both.
* Skin furrows 25 micrometres deep looked like crumpled paper; 12 micrometres, in two crossing families.
* Blood colour 0.44 and 0.36 (sRGB red): 0.44 looked bright and jelly like under the lamps; 0.36.
* The drape window edge was a paper edge; a flat roll along it (4 mm wide, 1.6 mm high) shows the cloth.
* Retractors: with every edge followed at 2.5 mm, 167 to 281 instrument points were in the wall from step 3 on (the
  blades in stretched tetrahedra of fat and muscle 2 to 13 mm under the skin plane: the deeper layers' cut faces lie
  a few millimetres nearer the line than the mean of the particles the grip moves fully). Deep edges at 3.5 mm: 108
  to 144 and 126; at 4.5, 5.0 and 5.5 mm: 0 from step 3 on. The wedge's lead and margin did not remove them (lead 0.4
  of the way down: 170; 0.05, 0.15 and 0.3 with a 1.5 to 2 mm margin: 279 to 281). Skin edges at 3.0 mm left 0 points at step 2 but 80 from step 3 on with any deep setting
  (the skin settles differently and the end of a blade goes into the deeper layers during the wedge), and a skin entry
  of 7 mm instead of 5 gave 50 to 81. With skin 2.5 mm, deep 4.5 mm and entry 5 mm the only points left were 3 of
  one blade at step 2 (in four runs): its end, 10 mm from the middle of the incision, at the skin surface, in a
  stretched skin tetrahedron where the held edge (12 mm either side of the middle, `RetractorFlat`) began to fade.
  With the held edge 14 mm either side every count is 0 (two runs, deep 4.5 and 5.0 mm); 13 and 15 mm gave 175 and
  140 (other blade and instrument positions later in the run), so the zero holds for this scripted run, not for any
  path, as the packing does.

### Retraction by the blades (3 October 2026)

Request: "we need to get the skin so its actually moved by the tools", option A (contact plus spread). Builds r17
to r20, each run with the clipping probe (1280 x 720, close view).

Core test of a wall like the patient's (`BladesOpenTheSkinThenEveryLayer`: 17 mm, rest supported, rim pinned; plain
.NET): the skin edges at 12.0 mm from the line with the blades' faces, the bottom of the skin too (12.0 mm); the gap
between the edges 24.0 mm in front of the blades and 12 mm along, 14.5 mm at 18 mm and 3.6 mm at 24 mm (a lens); 15
tetrahedra inside out. After the split and the deep spread: every level at 22.5 mm on both sides, gaps 45.0, 44.2,
27.3 and 6.8 mm at 0, 12, 18 and 24 mm along, 44 tetrahedra inside out, no blade point in tissue and no particle in a
plate at the end. Checked every 4 steps while the blades moved: 0 blade points in tissue with the opening 3 mm under
the lower edge (`OpenLead`), 42 with 1.5 mm (34 at the lower edge, 8 at the ends, at the bottom of the descent).

In the scene (final build r20): all 8 steps recognised; skin held open with the faces 12.0 and 12.0 mm from the line
(29 wall tetrahedra inside out); wound held open with the faces 22.5 and 22.5 mm from the line, the skin edges 22.5
and 22.5 mm and the deep edges 22.4 and 22.6 mm, 730 and 707 live contacts, none pushing at rest, the walls 1.3 mm
from the steel on average (the 0.5 mm gap plus the drawn surface), 201 wall tetrahedra inside out, wound median 45.0
mm. Clipping probe, whole run: every count 0. On the way there: 14 instrument points in the wall at step 3 (at 30.6
s, for half a second, at one end of each blade while the blades went out); `OpenLead` 3 and 5 mm and a 14 mm spread
did not change it. The probe's new note on the tetrahedron that held the point showed why: its particles lay up to
0.6 mm inside the face's plane, about one step of the plate. The instrument paths place the instruments after the
physics step, so the tissue was solved against where the plate had been, and the plate was drawn one step
on. The contacts and spreads now use where the plate will be at the end of the step (its last step
repeated, `BladeLookAhead`): 0 (8 without it in the same build; 14 without it and without `BladeEndReach`).

Frame time without the probe: 61.4 and 61.6 s of real time for the whole run (completed at 50.4 s), mean frame 36.4 and 37.1 ms
(worst 184 and 719 ms; the long frame at 30.3 s, while the blades took the deeper layers). In the same session the
earlier grips (`BladeDrivenRetraction` off) gave 40.7 and 36.5 ms and the blades before the look ahead 38.9 and 43.9
ms: the blades cost no more than the grips. The median frame was 33.4 ms in every run of this day (8.3 ms in most runs
of round 12): the PC paced frames at 30 per second this day, so these means are not comparable with round 12's.

### Blood where it lands, the gauze, the tissue between the organs (3 October 2026)

Request: after the comparison with photos of open appendectomies ("there should be way more blood no? ... there
seems to be empty space between the organs?"), item 3 (blood on the surfaces) and item 4 (fill the gaps), general for
any operation. Builds r21 to r27, each run with the clipping probe and looked at step picture by step picture (close
view, 1280 x 720).

What was seen and changed: the first stains fell through the wall (drops from the bottom of the skin cut, which does
not go through, were let fall: now only drops from the underside of a wall cut through fall, the rest stay in the
wound); the first run of the first stain build stalled one frame for 5.2 s at 12.8 s, as the first stains appeared,
and the second run of the same build did not (the decal shaders are now warmed up before the run: in the first runs of the
later builds the worst frame was 234 to 250 ms); the gauze
read as paper (a cotton weave texture made in code, a puffier pad) and soaked up only 1.9 units (it soaks faster now:
18 units in three dabs); the soaked stains were brown on the gauze and bright red on the drape (a fresh red atlas for
the gauze, a dark one for the drape, where blood on blue green cloth reads maroon); decal boxes of 8 mm painted the
ileum and the appendix where they lay near a stained static part, and the stains stayed when they moved (boxes of 3
mm, a pool hidden while a soft body lies over it, and a drop that meets the appendix on its way down joins its film);
the gap fill first touched the appendix (3 and then 4 appendix particles in it from step 5: it now keeps 4 mm from the
soft bodies); with the fill among the appendix's contact surfaces, one new particle of the division ended in a
static vein (in two runs of that build), and with the fill left out of them, 0. Blood amount: `WallHold` 0.18 and 0.3 with `BleedRate` 0.15 and 0.22 compared; 0.3 and
0.22 chosen (more blood on the walls, and the skin band overflows into the drape as in the photos).

Final build (r27): all 8 steps; clipping probe, whole run: every count 0. At the end: the wall 704 bleeding points,
360 units on it, 1,532 bled, 1,154 dripped; the appendix 206.8 units; 36 stains (993 units): 2,383 drops fell on
static parts, 113 onto the appendix, 77 soaked into the drape, 849 (319 units) stayed in the wound, 0 lost; the gauze
soaked up 18.1 units in its three dabs and lies on the drape 81 mm from the middle of the incision; instruments: the
scalpel 18 mm, the Langenbeck blades 21 mm, a forceps jaw 11 mm, the Deaver 16 mm. Gap fill: 85 parts in the box,
7,450 voxels to fill, 154 left out in the operative sweep, 540 within 4 mm of a soft body, 6,662 kept (104 cm3),
15,264 triangles, built in 0.6 s. Frame time without the probe: 67.1 and 67.2 s of real time for the whole run
(the blot makes it 6.3 s longer: completed at 56.7 s of simulation time instead of 50.4 s), mean frame 33.7 and 35.6
ms, worst 134 and 184 ms (median 33.4 ms: the 30 per second pacing of this day).

Comparison pictures: `Surgeo_round13_before_after.png` (round 12 and 13, steps 2, 3, 6, 8) and
`Surgeo_round13_vs_real.png` (round 13 above the photos).

Tests on 3 October (round 13): the Core tests with plain .NET 8, 299 of 299 (new: the blade's shape and planes, the
plane contact and hold solve order, the wound spread field, the cut level limit, the blades opening a wall like the
patient's, drips recorded, surface normals, take, the stain field, the gap fill's distance transform, closing, small
pieces and surface nets); Unity EditMode 16 of 16, PlayMode 349 of 352 (3 skipped: two as before and the explicit
evidence that contact alone crushes the tissue; new: where a drop lands, a drop that stays in the wound, a run off
the skin into the cloth, a swab's stains in its own frame).

## DLSS 5 preview

This section is about the earlier URP desktop build of this scene (before the layered wall, the hollow appendix and
the organs; today `-surgeo-urp`). Done on the test PC on 23 September 2026 with DLSS 5 Autopilot, installed into a copy of the desktop build
(`SurgeoFullBody_DLSS5`), so the build itself stays unchanged. `dlss5-autopilot.exe <copy> --check` reported
DirectX 11, route feeder, status ready (RTX 4090, driver 616.56). The install (`--route feeder`) wrote 18 files
into the copy: ReShade 6.8.0 as `dxgi.dll`, DLSS5-Feeder v1.17.0-beta.1, LumeniteFX Kernel 2.0 for the motion
vectors, the renodx DLSS 5 add-on (a local build), `nvngx_dlssnr.dll` 310.8.0-RTX40 (a community build for RTX 40)
and `nvngx_dlss.dll` 310.9.1. Neural rendering was on after the install (`NeuralUplift=1` in `ReShade.ini`); the
add-on panel reported DLSSNR 310.8.0 active.

The display of that PC was a remote desktop virtual monitor (3024 x 1898). Started without options, the build
chose 1024 x 768 there; the frame was upscaled into the window and the feed saw a flat depth buffer. Started with
`-screen-width 3024 -screen-height 1898 -screen-fullscreen 1`, ReShade found the 3024 x 1898 depth buffer and the
feed log showed depth and, while the camera moved, motion vectors (99 % of the probe non-zero). The build now takes
the largest of the sizes Unity reports for the display (see `SurgeoDesktopDisplay`).

Result at 3024 x 1898 (60 Hz display): the feed took about 10 ms of GPU time per frame (about 60 % of the frame);
the frame interval stayed at 16.9 to 17.2 ms. The scripted operation ran the same with and without DLSS 5 (all 8
steps, completed at 38.0 s); mean frame 17.5 ms with DLSS 5 and 17.0 ms without, worst frame 283 ms and 169 ms.

The look: pictures were taken from the desktop (DLSS 5 output is not in Unity's own screenshots) with and without
DLSS 5, in the same views and at the same steps. DLSS 5 makes the skin warmer and more even (red up by 6 to 10
levels of 255, blue down by 2 to 5), softens the finest skin texture a little, and brightens the highlights on the
steel. The mean pixel difference is 6 to 8 levels of 255. The step pictures were taken when each step's screenshot
file appeared, so the two runs can be a fraction of a second apart in the camera flight; small camera differences
(clearest at the kidney dish) are not from DLSS 5. This is a visual preview only; DLSS 5
is a neural image filter and adds no anatomical or physical accuracy.

### DLSS 5 on the HDRP build (2 October 2026)

The HDRP build (Direct3D 12, ray tracing, its own DLSS 3.7.20) was copied twice and DLSS 5 Autopilot installed into
each copy; the build itself stays unchanged. `dlss5-autopilot.exe <build> --check` reported DX12, ships its own DLSS,
status ready, recommended route OptiScaler (RTX 4090, driver 616.56).

* **Route A, the feeder overlay used in September** (ReShade 6.8.0, DLSS5-Feeder v1.18.0-beta.1, LumeniteFX Kernel
  for the motion vectors, renodx-dlss5 8.5.0-rc10, `nvngx_dlssnr.dll` 310.8.0-RTX40; the build's DLSS off): it did
  not work. With the build's `nvngx_dlss.dll` 3.7.20 the DLSS feature create crashed inside the DLSS module under the
  add-on's hooks (access violation, caught by the feeder). With the 310.9.1 DLSS module of the September install in
  its place, the feeder found the depth buffer (reversed) and the motion vectors and created the 2560 x 1440 DLAA
  feature, but every frame's command list with the evaluate failed to close (`Close()` returned E_INVALIDARG), so
  nothing was submitted and the feeder stopped after a few frames; the game drew its own frames, with the add-on's
  note "NR can't reach this game's DLSS". The first of these runs then hung on exit. The September run was Direct3D
  11; here, on Direct3D 12, the feeder works on the game's own device (its log: "same-device D3D12 session"), and
  that path failed.
* **Route B, OptiScaler** (OptiScaler DLSS-NR build 0.2.0 as `dxgi.dll`, the same `nvngx_dlssnr.dll`; the build's
  DLSS on, Quality): it works. OptiScaler takes the build's DLSS calls, runs DLSS (3.7.20) and then the DLSS 5 model
  over its output (log: "DLSS-NR reached through the game's DLSS input"). Because the pass runs inside the game's
  DLSS call, its result is in the frame the game shows, and the build's recorder can record it from the back buffer
  (`-surgeo-record-screen`, added for this; the screen itself could not be captured at that time: desktop
  duplication was refused). The copy's executable is renamed (`SurgeoB.exe`), because the installer will not write
  while any `Surgeo.exe` runs.

Result (1920 x 1080, close view, the same scripted run with and without DLSS 5, frames compared by number): DLSS 5
makes the picture warmer (red up 3 to 6 levels of 255, blue down 3 to 6) with a mean pixel difference of 4.6 to 5.4
levels and fuller colour in the wound and on the bowel, about what the September URP test showed. The two runs are
not exactly in step (an instrument can be a few millimetres apart in the same frame). Frame time with the window
hidden (1920 x 1080, DLSS Quality): 30.0 ms mean without DLSS 5, 31.4 ms with it; both runs had a median of 33.4 ms
(the frames were paced at 30 per second), so this does not give the full GPU cost of the model. Videos:
`Surgeo_DLSS5_routeB.mp4` (with DLSS 5) and `Surgeo_DLSS5_compare.mp4` (centre of the frame, without on the left,
with on the right).

Stronger settings (3 October 2026; `[DlssNr]` in the copy's `OptiScaler.ini`, defaults restored after the runs). The
defaults are transfer strength 1.0 (the frame becomes the model's picture), intensity 1.0, local structure, local tone
1.0 and skin structure following local structure. Each setting was recorded once (2560 x 1440, the same scripted run)
and compared with a run without DLSS 5 at the same size, frames 300, 900 and 1500:

| Setting | Mean difference (of 255) | Largest 1 % of pixels | Colour |
| --- | --- | --- | --- |
| defaults (1920 x 1080 runs) | 4.6 to 5.4 | 21 to 34 | red up 3 to 6, blue down 3 to 7 |
| strength 1.5, intensity 1.5 | 7.8 to 8.6 | 45 to 51 | blue down 5 to 10 |
| strength 2.0, intensity 1.5, skin structure 1.0 | 8.1 to 9.7 | 50 to 53 | blue down 6 to 11 |
| strength 3.0, intensity 2, local tone 2, local structure 2, skin structure 2 | 17.8 to 24.6 | 61 to 87 | red up 13 to 20, blue down 2 to 19 |

The test view (`DebugView=3`, the change times twenty) is not flat grey anywhere: the model changes the whole frame.
What it changes here is mostly colour and tone (warmer, deeper skin, more contrast in the wound); it
adds little new fine detail. At strength 3.0 the change is clear but reads as a strong warm colour grade. Videos:
`Surgeo_DLSS5_strength15.mp4`, `Surgeo_DLSS5_strength20.mp4`, `Surgeo_DLSS5_strength30.mp4` (without on the left)
and `Surgeo_DLSS5_testview.mp4`.

## Limits

* Only the abdominal wall under the incision, the appendix, the terminal ileum, the right kidney and the liver segment
  are soft bodies. The other parts do not move during the run. They are moved out of the operative sweep when the
  scene is built (packing), so the result holds for the scripted run that was recorded; an instrument the hands
  (mouse) move somewhere else can still pass through static anatomy. The appendix does collide with the static
  parts around it (except the ones it is attached to), the ileum does not: when the Deaver moves it, up to 37
  ileum particles went into its own mesentery, a large static sheet, until packing pushed the sheet 25 mm (107 of
  its vertices are still in the recorded space, where the ileum did not go in the final run). Static vessels inside
  the wall (the superficial epigastric vessels) do not move with it: one wall particle ends inside a vein.
* Packing moves static parts away from where the operation went (up to 25 mm), for example the appendicular artery
  and the mesoappendix away from the appendix (13.5 and 18.0 mm), since neither is divided in this simplified
  operation.
* With the catch up limit (`MaxFrameTime`, 100 ms) the operation runs slower than real time where a frame needs more
  physics steps than the limit allows (62 s of operation in 61 to 64 s of real time on the test PC, up to 86 s with a
  50 ms limit while other programs used the CPU); `-surgeo-surgeon-set MaxFrameTime=0` keeps the project's 1/3 s.
* The BodyParts3D 4.0 part list has no rectus abdominis, internal oblique or transversus abdominis (and no rectus
  sheath or aponeurosis). The wall model has the layers of `LayeredTissueSpec.AbdominalWall` (skin, fat, fascia,
  muscle) with illustrative thicknesses, scaled per column to the measured depth of the external oblique. The
  mesoappendix (FJ3397) is a static part: it is not divided, and the appendix is not tied off. The bleeding is
  drawn only (see "Blood"); there is no suturing.
* The wall is cut through to the bottom of its muscle layer; there is no peritoneum, so the wound opens straight onto
  the static bowel.
* The retractor blades move the wound edges by contact plus a prescribed spread (see "Retraction by the blades"): how
  far the tissue behind the wound wall moves is a set share (a lens along the incision, falling linearly across),
  not the outcome of the tissue's own mechanics, which in this solver crush the tissue next to the steel instead.
  Each blade's contact is solved last, so the wall never goes into the steel, but the spread is held hard (no
  compliance): the edge does not slip on the steel or tear.
* The tissue between the organs is a static fill shaped by the gaps (a closing of the parts), not an anatomical
  omentum or mesentery: it does not move when the ileum is pushed aside (it keeps 4 mm from the soft bodies and stays
  out of the space the operation uses) and has no vessels of its own.
* Blood stains on static parts and the drape stay where they landed; a drop falls straight down (no splash), and the
  ileum (no film) lets drops through to the parts under it. Stains are drawn with decals, which also paint any surface
  inside their thin box (3 mm on a smooth surface, 5 mm on the drape).
* Instrument contact is one way: the soft tissue is pushed by the instruments, the instruments (kinematic, scripted)
  do not feel it. The scalpel blade has no collider (it cuts). Particles collide with instrument shapes, but a thin
  plate can still lie inside the tissue's tetrahedra where the tissue wraps round its edge; the clipping probe counts
  these points.
* The instruments are visual and scripted. The simulated hands (mouse) are hidden from the start of the script
  until Backspace. After a reset they can grab and cut, but the script does not react to what they did.
* The full body scene is for desktop only. A Quest cannot run 2,234 parts with these materials.
