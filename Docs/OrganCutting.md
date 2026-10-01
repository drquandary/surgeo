# Organ cutting (prototype)

Three models for cutting organs, all on the CPU XPBD solver (managed or Burst), all tested in plain .NET and in
Unity labs:

* Hollow organs (appendix, bowel): the wall is a thin shell of tetrahedra built on the layered tissue model
  (`LayeredTissueSpec.Shell`). A blade can cut into the wall, through it into the lumen, through both walls at once,
  and all the way round (a transection that leaves two pieces).
* Solid organs (kidney, liver): a closed surface of particles held in shape by internal links
  (`SolidTissueModel`, after the internal shape preserving constraints, "ISPC", of Lee, Kim, Choi et al. 2022). A
  cut inserts the cut faces (wound walls) into the closed surface, so a cut that stops inside the organ leaves a
  wound with walls, and a cut through the organ leaves two closed pieces (the walls are the caps).
* Volumetric solid organs (kidney, liver; the default for solid organs from round 8): a coarse tetrahedral mesh cut
  with the virtual node algorithm (`VolumetricOrganModel`). It lifts the limits of the surface model: cuts can be
  deepened, can join or cross earlier cuts, and one blade line may pass the organ more than once (the renal hilum).
  The surface model stays as a lighter option.

The evaluation that chose these models is in the project notes (`claude/surgeo-cutting-evaluation.md`).

## Hollow organs

### How it works

The wall is the layered tissue model (`Docs/LayeredTissueCutting.md`) with `Shell = true`: the top surface is the
serosa, the bottom level the mucosa, and each surface vertex has a column of particles through the wall.
`LayeredTissueSpec.BowelWall()` gives three element layers (0.5, 0.7 and 0.8 mm, 2 mm in all). These thicknesses
and the presets (Muscle, GenericSoft) are placeholders, not measurements. What changes for a shell:

* Wall thickness per column: taken from the rest shape, so a thin tube gets a thinner wall
  (`HollowOrganMesh.ShellThicknessScale` limits it to a fraction of the radius). The cut depth is scaled per column;
  a depth past the wall (plus a small margin) cuts through it.
* Depth along the column in the blade quad: a blade that passes sideways through the flank of the tube still cuts
  it. Within one straight stroke the depth is measured against the quad swept since the start of the stroke, so a
  slow stroke in small steps cuts as deep as the same stroke in one step. The sweep restarts when the blade jumps,
  turns more than 30 degrees or leaves its straight line.
* Several cuts per stroke: one stroke may cut the front and back wall (two incisions) or go all the way round (a
  closed loop). Each run of cut columns is resolved on its own, loops in a path are erased, runs are joined to an
  open end of an existing incision, and gaps between closed ends near the blade are closed so that a stepped
  transection ends as one loop.
* Surfaces: `HollowOrganMesh.Centreline` measures the centre line and radius of a tube shaped anatomy mesh;
  `HollowOrganMesh.Sweep` builds a clean tube with even triangles along it (closed hemispherical tip for the
  appendix). `TissuePatchMesh.Tube` builds a straight test tube.

### Verification (hollow)

* Plain .NET: 25 tests in `Tests/Core/HollowOrganTests.cs`: a shallow cut stays in the wall; a deep cut opens the
  lumen through one wall; a blade through both walls makes two incisions; transection in one stroke (6 blade
  angles) and in small steps (6 step sizes and angles) gives two pieces; two half strokes close the ring; a
  longitudinal cut in small steps is one incision; the BodyParts3D appendix is transected at its base and its tip
  comes off free; a transected tube stays stable and the ends part under gravity (median gap 26.7 mm after the
  run); 40 random cases (78 cuts, 20 of them in several places at once, 6 closing a loop) keep the wall consistent.
* Random stroke runs outside the tests (single sweep and in steps): 0 invalid models in 1,200 cases.
* Unity lab (desktop build, 1600 x 900, RTX 4090): seromuscular cut (0 columns through), enterotomy (25 of 29 open
  columns through), wound held open, transection (2 pieces, one loop), the free piece lifted 41.5 mm by the grasper
  (272 particles held). Inverted tetrahedra: 8 of 24,066 at the end. Mean frame 1.89 ms (528 fps), 3 frames over
  16.7 ms; cuts 3.1 ms mean, 6.2 ms slowest.

## Solid organs

### How it works

* Surface: `OrganSurface.ShrinkWrap` wraps an icosphere onto the anatomy mesh (star shaped start from the centre,
  then alternate pulls to the nearest source point and tangential relaxation). The result is closed, manifold,
  genus 0 and has even triangles. Kidney FJ3147 at 4 mm: 2,562 vertices, source to wrap mean 0.22 mm, largest
  0.97 mm, smallest triangle quality 0.77. Liver segment FJ2824: mean 0.53 mm, largest 4.8 mm (at its sharp edges,
  which the wrap rounds), smallest quality 0.92.
* Body: distance constraints on the surface edges and bends, one internal link per surface particle (an inward ray
  links it to the nearest vertex of the triangle it hits; compliance from length and the area it stands for), and
  a global volume constraint over the closed surface.
* Cut, per blade step (at most `WallSpacing` of travel): the blade line inside the organ is the new front (from
  the entry point down to the blade tip, or to the exit on the far surface for a through cut). The region swept
  since the last front (bounded by both fronts and the surface paths the blade cut) is triangulated in the blade
  plane. Its particles split into a side A and a side B copy, except on the current front and on the crack bottom
  (the tip line), where the tissue is still whole. The region becomes two walls, one facing each side. Links that
  cross the region are cut, links of split particles go to the copy on their side, and new wall particles get
  anchor links to the nearest surface particles on each side, never through an earlier wall.
* Which outer triangles go to which side: along the region's boundary on the outer surface, the triangle that runs
  a boundary edge forward is always on the same side. One choice settles them all; it is taken by vote, first from
  the particles whose side earlier walls decide, then from the local geometry. (Choosing per particle from a plane
  failed for large curved regions: 2 of 30 random cases tore the surface before this.)
* Steps that cannot be done safely are refused (the model is left valid and the blade moves on): a region that
  folds or crosses itself in the blade plane, a blade running into an earlier wound, and a region whose boundary
  runs along an existing wound edge.

### Verification (solid)

* Plain .NET: 14 tests in `Tests/Core/SolidOrganTests.cs`: the wrap follows the kidney (numbers above); the body
  builds closed with internal links; 6 mm and 15 mm cuts stop inside; the lower pole comes off in 6 cases (3 cut
  positions x 2 step sizes) with the rest volume kept; a sphere cuts in half (1 mm and 3 mm steps); the cut kidney
  rests without drifting (largest move 0.003 mm in 2 s without gravity); 30 random strokes on the kidney and a
  sphere (461 blade steps, 7 cases cut through) keep the surface closed, manifold and consistently wound after
  every step.
* Random stroke runs outside the tests (the same setup, 3 x 200 cases on the kidney and a sphere, 1 or 2 strokes
  each, random tilt, direction, length, depth and step): 0 invalid surfaces and 0 unstable bodies in 600 cases,
  8,511 blade steps that cut, 90 cases cut through; mean cut 3.1 to 4.4 ms, slowest 61.7 ms (plain .NET, one core).
  These runs found two faults that are fixed: sides chosen per particle (see above) and surface paths that got lost
  and refined the surface at every later blade step (a surface path is now planned first and only then made, with
  a limit on its length).
* Unity lab (desktop build, 1600 x 900, RTX 4090), kidney and a liver segment: a 5 mm and a 15 mm incision, the 15
  mm incision held open (median gap 5.3 mm), the lower pole cut through and lifted away, the end of the liver cut
  through and lifted away. The model is valid after every step. Mean frame 3.03 ms (330 fps), 39 of 10,540 frames
  over 16.7 ms (cut frames); 144 cuts, 6.5 ms mean, slowest cut 35.3 ms (a step that makes a large region).

## Volumetric solid organs

### How it works

* Mesh: isosurface stuffing (Labelle and Shewchuk 2007) fills the closed organ surface with tetrahedra from a body
  centred cubic lattice (`IsoStuffing`, 6 mm for the kidney, 8 mm for the liver piece). The signed distance comes
  from a triangle BVH; lattice points near the surface are warped onto it (alpha 0.21509 long, 0.35900 short
  edges). Kidney FJ3147: 1,644 nodes, 6,858 tetrahedra, dihedral angles 16.7 to 146.9 degrees, volume 98.7 % of the
  surface, closed boundary. A 25 mm ball: dihedral angles 19.9 to 138.9 degrees.
* Cutting: the virtual node algorithm (Molino, Bao and Fedkiw 2004; Sifakis, Der and Fedkiw 2007). Each blade step
  sweeps a quad; tetrahedron edges it crosses get one cut point each (kept away from the ends by 3 % of the edge).
  Near the blade tip line the mesh is refined first by longest edge bisection (Rivara), conforming (every tetrahedron
  on a split edge is split), so the cut ends close to where the blade stopped. In each tetrahedron the corners
  joined by uncut edges form a piece; each piece becomes a copy of the tetrahedron with its own particles for its
  real corners and virtual particles for the others. Copies share particles across faces where both have the
  shared corners real, so pieces stay joined until the cut surface separates them. Cutting an edge again (deepening
  along a cut, crossing a cut) only adds cut points, so all cases use the same code.
* Physics: distance constraints per particle pair and one volume constraint per copy; stiffness and mass scale with
  the copy's volume fraction (the convex hull of its real corners and cut points), so small slivers are weak and
  light. Kidney preset E 14.7 kPa (MR elastography, Rouviere et al. 2011), liver 4.8 kPa.
* Drawing (`VolumetricOrganRender`): the boundary faces get a sample grid (16 triangles each) laid onto the
  organ's source surface (along the interpolated normal, or the nearest point where the normal misses at a sharp
  edge); with `VolumetricOrganBody.DetailMesh` that is the original BodyParts3D surface, so the drawn skin lies on
  it. A cut face of a tetrahedron is split along the line through its two cut points (or, when its three corners are
  in three pieces, into corner quadrilaterals round the mean of its three cut points); the cut surface of a copy is a
  fan from the mean of its tetrahedron's cut points over those lines. Both sides of every line use the same points in
  the same order, so the drawn surface is closed: at rest, after cuts, and with pieces moved apart. Every vertex is
  bound to its copy's four particles by barycentric weights.

### Verification (volumetric)

* Plain .NET: 11 tests in `Tests/Core/VolumetricOrganTests.cs`: the stuffed ball (volume, dihedral angles within the
  stuffing bounds, all tetrahedra positive); the stuffed kidney (closed boundary, volume); a 4 mm incision stays in
  the organ and a deepening pass to 12 mm too; a cut through the lower pole makes two pieces and the pole falls
  freely (1,209 mm in 0.5 s against 1,226 mm free fall); two crossing cuts through a ball make four pieces; a cut
  that runs into an earlier cut takes off the corner only when it meets it; one blade line through two balls cuts
  both in halves; random strokes keep the model valid after every blade step and the drawing closed; the drawn skin
  lies on the BodyParts3D surface (largest distance 0.0001 mm) and is closed; the drawing is closed at rest, after an
  incision, after the pole cut and with the pole moved 3 cm away.
* Random runs outside the tests (kidney and a 25 mm ball, 1 to 4 strokes, random tilt, direction, length, depth,
  step): 60 cases, 1,711 cutting steps, 0 invalid models, 14 cases cut through; drawing gaps at rest: 0 in 58 cases,
  one edge a few micrometres wide in 2 (a cut line next to a grid sample). Mean blade step 8.6 to 9.7 ms including
  checks; steady state 1 to 3 ms (plain .NET, one core).


## How to run

* Menu **Surgeo > Tissue > Create Hollow Organ Lab Scene**, **Create Solid Organ Lab Scene** or **Create Organ
  Cutting Lab Scene** (volumetric), then Play and press P for the script (Backspace rebuilds, H hides the panel, F1
  to F5 switch views).
* Command line: `SurgeoRenderCheck.RenderFromCommandLine -surgeo-build-scene organlab` (or `solidlab`,
  `organcutlab`) builds the scene in batch mode.
* Tests: `cd Tools/DotnetTests && dotnet test Tests/Surgeo.Core.Tests.csproj --filter "FullyQualifiedName~HollowOrgan|FullyQualifiedName~SolidOrgan|FullyQualifiedName~VolumetricOrgan"`.

## Files

* `Core/Tissue/LayeredTissueSpec.cs` (`Shell`, `BowelWall`), `Core/Tissue/LayeredTissueModel.cs` (shell cutting),
  `Core/Tissue/IncisionGraph.cs` (closed loops), `Core/Tissue/HollowOrganMesh.cs`, `Core/Tissue/TissuePatchMesh.cs` (`Tube`).
* `Core/Tissue/SolidTissueModel.cs`, `Core/Tissue/OrganSurface.cs`.
* `Core/Tissue/Volumetric/` (`IsoStuffing`, `VirtualNodeMesh`, `VolumetricOrganModel`, `VolumetricOrganRender`,
  `SmallHull`), `Runtime/Tissue/VolumetricOrganBody.cs`, `Runtime/Tissue/VolumetricOrganRenderer.cs`,
  `SurgeryDemo/Procedures/OrganCuttingLab.cs`, `Editor/Tissue/OrganCuttingLabSceneBuilder.cs`.
* `Runtime/Tissue/SolidTissueBody.cs`, `Runtime/Tissue/SolidTissueRenderer.cs`, `Runtime/Tissue/LayeredTissueBody.cs`.
* `SurgeryDemo/Procedures/HollowOrganLab.cs`, `SurgeryDemo/Procedures/SolidOrganLab.cs`.
* `Editor/Tissue/HollowOrganLabSceneBuilder.cs`, `Editor/Tissue/SolidOrganLabSceneBuilder.cs`.
* `SampleModels/BodyParts3D/appendix_FJ2565.obj` (BodyParts3D, CC BY 4.0).

## Limits

* Materials: kidney and liver stiffness come from elastography (see `Docs/MaterialPresets.md`); the bowel wall is
  2.2 mm (CT, Willekens et al. 2014) in three illustrative layers with the Muscle and GenericSoft presets. Nothing has
  been compared with measured cutting behaviour.
* Volumetric organs: a thin margin (the liver's sharp edge) thinner than about one lattice spacing is not filled with
  tetrahedra, so the drawn skin stops short of its tip: on the liver piece at 8 mm the original surface is 0.38 mm
  from the drawing on average but up to 7 mm at the margin tips (5 mm spacing: 0.22 mm mean, 5 mm largest, with
  about 4 times the tetrahedra). Graded stuffing near thin parts would fix this.
* Volumetric organs: the cut ends within one refined edge of the blade tip; cut faces are drawn flat per
  tetrahedron. A drawing gap a few micrometres wide can occur where a cut line passes next to a grid sample.
* Surface solid model (`SolidTissueModel`): still refuses deepening, joining and crossing, and a blade line that
  passes the organ twice; use the volumetric model for these.
* Hollow organs: the incision record repair (`SanitizeRecords`) now runs in about 1 of 400 random stepped strokes
  (was about 1 in 5); the causes found and fixed are listed in the round 8 notes below. It fixes records, not
  geometry.
* The swept appendix keeps the course, length and calibre of the BodyParts3D mesh, not its surface detail.
* Not yet run on a Quest; the lab numbers are desktop numbers.

### Round 8 fixes (hollow organs)

* Joinable columns (closed ends, wound columns) are made again after every run of a stroke, so a later run joins
  what an earlier run of the same stroke made.
* A run never goes along a rim or wound edge, and consecutive columns of a run always share an edge.
* A column split by a path updates every record that lists it (not only closed ends), except the incision the path
  continues from.
* After an open point, the new duplicate goes to the side of the previous point's second half, so a stroke that
  continues an incision back the way it came keeps its record consistent.
* Gap closing skips ends already joined by a record and ends that this stroke's runs just made; loops of fewer than
  6 columns (a graze round one or two triangles) are open runs.
* Volume: a column moved onto the blade path is shifted along the column so the volume under each level's surface
  stays the same (the flat placement cut the corner off a curved wall). Largest rest volume change in 1,050 random
  cases: 0.06 % (was 0.38 %).

### Round 9 fixes (hollow organs and the layered wall)

* A shell stroke step that is too short to make a path (`LayeredCutResult.PathTooShort`) no longer moves the start
  of the stroke. `LayeredTissueBody` keeps the old start, so the next step makes a longer path that crosses the
  wall. Before this, the first step into a wall and the last step out of it could both be lost when the blade
  moved in coarse steps, and the wall cuts of one stroke did not join.
* At the end of a stroke (`LayeredTissueBody.ResetBlade`), `LayeredTissueModel.CloseStrokeGaps` closes the gaps
  between incision ends that lie inside the quad that the stroke swept and are closer than
  `LayeredTissueBody.CloseStrokeGap` (6 mm). It makes one short cut across each gap. Gaps outside the stroke quad
  stay closed. A gap whose snip finds no path (for example when an open point of one incision lies between the two
  ends) is left; `LayeredTissueModel.LastGapFailure` says why.
* A step that starts behind the last blade position on the line of the stroke (its start was held back because the
  step before it was too short) stays part of the stroke (`UpdateStroke`). Before, it started a new stroke quad, and
  columns cut early in the stroke were not deepened through the wall later.
* Measured with plain .NET 8, a tube (radius 5 mm, rings 1.5 mm apart) crossed by one stepped stroke at 315 positions
  (3 heights, each moved in 21 steps of 0.05 mm, and 5 step counts from 24 to 140): 310 divide it in one stroke. The 5
  that stay joined lie next to a ring of columns (heights 15.45, 25.45 and 25.50 mm); each was divided by one or two
  more strokes 1 mm to either side, which is what the scripted surgeon of the full body scene does. No model was
  invalid. The cases depend on float rounding: in Unity (Mono), 3 of the 15 cases of the unit test
  `CoarseStepsAcrossATubeStillDivideIt` need the second stroke, while .NET 8 divides all 15 in one.
* Layered patch (not a shell): `LayeredTissueSpec.AllowThroughCut` lets a blade cut through every level of a patch
  (before, a patch cut stopped at `Spec.MaxCutLevel`, by default above the bottom level, so a patch could not be
  cut in two). `LayeredTissueBody.ThicknessScale` gives each column its
  own thickness, as a factor of the spec thickness, and the cut depth uses the column's own levels
  (`LevelForDepth(column, depth)`; before, it used the spec thickness, so a thick column was cut too shallow).
  The full body scene uses both for the abdominal wall (`Docs/FullBodySurgery.md`).

## References

* Lee, D., Kim, T., Choi, Y.-J., et al. (2022). Volumetric object modeling using internal shape preserving
  constraint in Unity 3D. Intelligent Automation & Soft Computing, 32(3), 1541-1556.
  https://doi.org/10.32604/iasc.2022.020674 (the internal links of the solid model).
* Labelle, F., & Shewchuk, J. R. (2007). Isosurface stuffing: fast tetrahedral meshes with good dihedral angles.
  ACM Transactions on Graphics, 26(3), 57. https://doi.org/10.1145/1276377.1276448
* Molino, N., Bao, Z., & Fedkiw, R. (2004). A virtual node algorithm for changing mesh topology during simulation.
  ACM Transactions on Graphics, 23(3), 385-392. https://doi.org/10.1145/1015706.1015734
* Sifakis, E., Der, K. G., & Fedkiw, R. (2007). Arbitrary cutting of deformable tetrahedralized objects. Proceedings
  of the ACM SIGGRAPH/Eurographics Symposium on Computer Animation, 73-80. https://doi.org/10.2312/SCA/SCA07/073-080
* Rivara, M.-C. (1984). Algorithms for refining triangular grids suitable for adaptive and multigrid techniques.
  International Journal for Numerical Methods in Engineering, 20(4), 745-756. https://doi.org/10.1002/nme.1620200412
* Khan, L., Choi, Y.-J., Hong, M. (2026). Hybrid CPU-GPU cutting simulation using position-based dynamics and
  internal shape-preserving constraints in Unity 3D. Electronics, 15(17), 3796.
  https://doi.org/10.3390/electronics15173796 (cutting surface models with these links; not used for the code).
