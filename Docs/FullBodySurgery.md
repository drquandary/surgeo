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
through the simulation. The scalpel cuts with blade sweeps (`BladeSweep`, `CuttableObject.TryCut`). The retractors grip
the wound edges of the wall (`LayeredTissueBody.GripWoundEdge`); the Deaver retractor and the forceps hold particles
with attachment constraints that move with the instrument. After the division, the free piece of the appendix is
released and falls into the kidney dish under gravity.

Static: all other parts (bones, organs, vessels, nerves, the rest of the skin and muscles). They do not move and
nothing collides with them.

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

1. Skin incision: one stroke along the line, in blade steps of about 1.5 mm. The blade tip goes to the bottom of the
   skin layer (the skin share of the median wall thickness under the line, plus 1.5 mm).
2. Two Langenbeck retractors grip the two skin edges of the incision and pull them apart.
3. Abdominal wall split: two more strokes along 80 % of the line, the first to 55 % of the full depth and the second to
   the full depth (the thickest column under the line plus 5 mm), so the cut goes through the wall. The retractors then grip the wound
   edges through the whole wall.
4. A Deaver retractor holds the ileum particles within 12 mm of the push point and moves them 20 mm aside.
5. Babcock forceps grasp the appendix particles within 7 mm of the grasp point and lift them 12 mm.
6. Division at the base: one stroke of 40 blade steps across the appendix, then up to two more passes 1 mm to each side
   when the pieces are still joined. At the end of each stroke, gaps between the cuts of the stroke are closed
   (`LayeredTissueModel.CloseStrokeGaps`). The largest piece without base anchor particles is the free piece. It is
   released from the rest support.
7. The forceps lift the free piece 10 cm, carry it to the kidney dish and open. The piece falls into the dish.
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
* Drape: a sheet over the pelvis and legs up to 6 mm below the window, made from a height field over the skin.
* Instruments: a Mayo tray over the legs with a scalpel, Babcock forceps, two Langenbeck retractors, a Deaver
  retractor and a kidney dish. The instruments are visual. They act through the script, not through colliders.

## Verification

Measured on the test PC (Unity 6000.0.80f1, RTX 4090, Windows 11), on 23 September 2026.

Scene build (batch mode): 2,231 static parts and 5 soft bodies in 37 to 68 s. Skin window: 224 front triangles
(232 back triangles left out, no slivers), 3,584 triangles after subdivision, 1,897 particles at 2.5 mm. Muscle
window: 4,045 front triangles (57 triangles in 25 slivers kept static), 2,176 particles at 2.6 mm. Appendix: 351
particles (128 inside). Ileum: 414 and 172 particles. Skin conformer: 117 parts came within 1.5 mm of the outer
skin or went through it; 29,081 vertices were moved under it. Muscle depth under the incision: 24 mm. Desktop
build: 248 MB, 0 errors, 0 warnings.

Scripted run in the desktop build (1600 x 900 window, `-surgeo-demo-surgery`), the same in two runs with different
camera views: all 8 steps recognised, in order, at 3.9 s (skin incised), 14.6 s (muscle split and wound opened),
23.8 s (ileum retracted), 29.3 s (appendix grasped), 34.0 s (appendix divided) and 38.0 s (appendix removed,
completed); the run ends after 46.4 s, 2,730 frames, mean frame 17.0 ms, worst 172 ms. Skin incision 26 of 26
blade steps cut, muscle split 22 of 22. Wound edge pairs 77, median separation 25 mm while the retractors hold it.
Ileum: 135 particles held and moved 20 mm. Appendix: 28 particles grasped and lifted 12 mm; divided in 3 passes into
2 pieces, the free piece 457 particles (80 %), which ends in the kidney dish 504 mm from where the appendix lay. No
skin or muscle window particle is more than 30 mm from its rest position at any step (a check for strips hanging
down; before the fix below, some went 220 mm down).

Tests: Unity EditMode 10 of 10 and PlayMode 186 of 186 pass (including the new tests for mesh subdivision, the
scene helpers, pieces after a cut, the rest support, the region anchor, KeepSourceNormals and the appendectomy
steps); the Core tests pass with plain .NET 8, 159 of 159.

What was looked at by eye: the step screenshots of every run from the close up and from the right flank, and the
render check images of the five views. The incision is continuous with the skin texture (no seam at the window).

## DLSS 5 preview

Done on the test PC on 23 September 2026 with DLSS 5 Autopilot, installed into a copy of the desktop build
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

## Limits

* Only the skin window, the muscle window, the appendix and the terminal ileum are soft bodies. The other parts do
  not move and do not collide, so the appendix passes through static tissue when it is lifted.
* The BodyParts3D 4.0 part list has no rectus abdominis, internal oblique or transversus abdominis (and no rectus
  sheath or aponeurosis), so the operation splits the external oblique only. The mesoappendix (FJ3397) is a static
  part: it is not divided, and the appendix is not tied off. There is no bleeding and no suturing.
* The skin is a zero thickness surface in the simulation. The wound edges look like thin strips, not like a cut
  through skin and fat.
* Tearing is off for the skin and muscle windows. With tearing on, the 16 mm retraction tore the 2.5 mm triangles
  at the wound ends into loose strips, and those strips hung down through the body (nothing collides with the static
  parts). The rest support also holds narrow strips that the blade passes leave (cut edge particles with no inside
  neighbour, `SoftBodyRestSupport`), so they stay in place instead of hanging.
* The instruments are visual and scripted. The simulated hands (mouse) are hidden from the start of the script
  until Backspace. After a reset they can grab and cut, but the script does not react to what they did.
* The full body scene is for desktop only. A Quest cannot run 2,234 parts with these materials.
