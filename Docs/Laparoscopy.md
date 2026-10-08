# Laparoscopic surgery on the full body patient

Surgeo plays whole laparoscopic operations on the full body BodyParts3D patient (every part on the table), with the
laparoscope's picture as the main view. Two operations are built: a laparoscopic appendectomy and a laparoscopic
cholecystectomy. Both share everything that every laparoscopy shares; what one operation needs is a `LapCase`.

Scenes (Surgeo > BodyParts3D):

* Create Laparoscopic Appendectomy Scene: `Assets/Surgeo/Scenes/FullBodyLapAppendectomy.unity`
* Create Laparoscopic Cholecystectomy Scene: `Assets/Surgeo/Scenes/FullBodyLapCholecystectomy.unity`

Batch mode: `-executeMethod Surgeo.Editor.BodyParts3D.FullBodySurgerySceneBuilder.BuildLapFromCommandLine
-surgeo-lap-case appendectomy|cholecystectomy`.

Keys in the player: P plays and pauses the operation, Backspace resets, V switches between the room camera and the
laparoscope, F1 to F4 room views, F5 to F7 scope views.

## What every laparoscopy shares

`FullBodySurgerySceneBuilder.BuildLaparoscopic(LapCase)` makes, for any case:

* The patient: every BodyParts3D part as a static mesh (the case's soft parts and the clipped pubic hair excepted),
  kept under the skin, the skin painted with iodine over the case's prep area.
* Insufflation: the abdominal wall parts (skin, muscles, the vessels in the wall) get a second, domed shape
  (`Pneumoperitoneum`: a dome LapLift = 50 mm high at its middle, fading towards its edges and with depth under the
  skin), blended by the "Insufflation" `MeshBlend` from 0 (flat) to 1 (12 mmHg).
* The table tilt: the case's organs that slide when the table is tilted for the operation (`OrganSlide`: a direction,
  a distance and a region), blended by the "Table tilt" `MeshBlend`. A case may add other organ moves (the
  cholecystectomy's "Liver lift").
* The lining of the gas filled cavity (parietal peritoneum, `CavityLining`): voxels of the domed wall and the tilted
  organs, flooded from points in the cavity, its surface smoothed and tinted by what lies under it. The scope sees a
  closed cavity instead of the gaps and muscles of the model. Where an organ lies within the closing radius of the
  wall, the lining reaches over the closed gap to within `OrganContact` (4.5 mm) of the organ (`BridgeReach` 20 mm
  from the wall), so the gap does not open onto the wall's muscles. Where it ends at an organ, the lining is cut along
  a smooth line (`SmoothClip`: the zero line of a keep value at its vertices, read between the voxels and smoothed over
  the surface) and its edge goes 1 mm into the organ, the three rings of vertices next to it part of the way
  (`EdgeSink`): cut triangle by triangle, its edges had saw teeth one triangle wide and stood off the organ (up to
  3.9 mm in the Core test), and through that slit the scope saw the dark gap behind (the teeth and slits of the first
  videos). Under the moving
  bodies the cover thins (`SoftCoverMin`), and the lining moves back from them smoothly (a move vertex by vertex had
  left a stepped crease). The vessels and ducts of the hepatoduodenal ligament and the hilum count as wall here
  (`LapCovered`), as under a real peritoneum, and so does the mesocolon where the operation does not move it
  (`LapCoveredSheet`: BodyParts3D has it as a coarse flat plate with straight cut edges, a yellow plate in the
  appendectomy's field). The editor writes the lining as an OBJ (catalog frame) to the project's `Logs` folder
  (`<scene>_lining.obj`).
* What the model has bare and a laparoscope does not see bare is left out inside the abdomen (`BehindPeritoneum`):
  nerves, ureters, deferent ducts, the colon's taeniae (bands standing off the colon in BodyParts3D), and the omental,
  gastric, colic and marginal vessels (they run in fat BodyParts3D does not have).
* The laparoscope (30 degrees, 10 mm) on the main camera (`Endoscope`): round field, its own lamp, room lights off,
  its own volume (automatic exposure, +1 EV, bloom, vignette, grain). The round mask is drawn over everything.
* The director (`LapDirector`): command line states (`-surgeo-lap-state flat|insufflated|ready`), scope views
  (`-surgeo-scope N`, `-surgeo-lap-shots folder`) and the scope's aim (`AimScope`): the shaft through the camera
  port's pivot, its 30 degree view turned towards the target, the shaft kept within 70 degrees of the port's axis and
  the lens at least 25 mm past the pivot along it (`MinDepth`: in the cavity, never in the wall, which the clearance
  field does not know), and with `ScopeClearance` the lens kept at least 15 mm from any tissue surface and its line of
  sight to the target, but for its last third (the target's surroundings), 3 mm clear of the static surfaces (the
  organs, the lining; the soft bodies round the target are what the work is on, so the camera comes close past them). When the first pose is not clear, the shaft is tried on
  every side of the line to the target (the light post turns the oblique view any way round), 30, 20 and 10 degrees
  off that line (nearer the line the lens can come closer, the target a little off the middle of the picture), turned
  back towards the port's axis and drawn back; of the clear poses the one with the lens nearest the wanted distance
  from the target is taken. The scope moves to a new pose smoothly (`PoseSmoothing`,
  3 per second), to a preset view at once; when it finds no clear pose it logs where the line of sight is blocked.
* The laparoscopic set: a tray of instruments by the table (scalpel, Veress needle, scope, the case's instruments),
  the camera port at the umbilicus and the case's working ports (trocars with obturators), the wall dents round a
  needle or trocar (`WallDent`), port incision and closure decals that ride on the rising wall, the gas tubing, the
  energy device's smoke.
* The cannulas show in the gas (`LapSurgeonBase.FitCannulaDepths`, `Trocar.Deeper`): a placed working port's cannula
  goes in until 18 mm of it lies past where its axis leaves the wall (from the clearance field), at most 3 cm more than
  its 4 cm past the pivot and never less, sliding there at 50 cm/s as its axis turns with the instrument (at 2 and 6 cm/s
  the suprapubic grasper, drawn back and turned round tissue, had its tip in the wall 18 to 19 mm past its cannula); a port going in
  or out keeps its depth. With 4 cm past the pivot the subcostal cannulas of the cholecystectomy ended in the wall, and
  the graspers seemed to come straight out of the lining. `-surgeo-lap-short-cannulas` keeps the 4 cm.
* The surgeon (`LapSurgeonBase`): every instrument moves as a lever about its port; graspers hold soft tissue with
  attachment constraints that follow their jaws; the scope follows the work (the camera assistant). The opening
  (skin incision, Veress needle with its two clicks, insufflation with the needle riding on the rising wall, the
  camera trocar twisted in with the wall tenting and giving, the scope in and a survey) and the closing (working ports
  out under vision, the scope out, the gas out, the camera port out, the skin closed) are the same for every case.
* Where the instruments go (`LapSurgeonBase`). In and out of a port an instrument slides along the port's axis turned
  the same way all the way: placed through the pivot while its tip was still outside, it pointed out of the body with
  its handle 30 cm in the patient until the tip passed the pivot (0.6 to 0.8 s at every insertion and withdrawal: the
  large grey shape that popped into the scope's picture). Between the tray and a port it goes straight up until its
  lowest point is 15 cm above the highest port site (`ClearAbove`), across, and straight down (`Transit`; the scope
  goes back to the tray the same way instead of vanishing from its port). Inside, a move whose shaft would pass tissue
  is drawn back along the shaft, turned about the pivot in the gas and pushed in along the new line (Core
  `InstrumentPath`), unless the instrument holds tissue (the tissue goes with it); a goal whose own shaft passes tissue
  is logged ("no clear way"). The retrieval bag unfolds out of its introducer instead of appearing whole.
* The tissue gives way to the instruments (`OrganGive`): where a shaft or the jaws would pass into a static organ, the
  part of it round the shaft is pushed off it, the way that needs the least push, as a column along the push: fully
  within 8 mm of the pressed stretch across the push and out to the push and 8 mm along it, fading over 3 cm beyond, at
  most 45 mm; it follows fast (60 per second) and comes back slowly (4 per second) when the instrument goes. The ways
  are twelve across the shaft (the organ leaves the shaft through its nearest side) and one along it, past the tip (a
  tent: a shaft end on to a surface would have to slide the whole surface off it across; the tent is whole from 8 mm
  behind the pressed stretch on, so the shaft's way in stays). What it presses:
  * every instrument's shaft and jaws from where it leaves the wall (its first point that is not wall: in the gas, on a
    surface or in an organ; it had been the first point in the gas, and an organ right behind the wall, the liver's
    segment IV under the epigastric port, was taken for the wall and the shaft went through it untouched), and every
    placed port's cannula past the wall (its own radius);
  * the lining of the cavity too, where a shaft dips under it within 12 mm of it (the peritoneum over the portal vein
    and the bile ducts, the diaphragm's under the fundus grasper's jaws), at most 25 mm, leaving out the shaft's first
    12 mm (the port's own way through it); what lies behind the lining within 3 cm of it in the same column (the wall's
    parts, the covered vessels, an organ's back) moves with it, so the dent shows nothing that lay behind the lining.
    The lining's mesh is written by the wall dents round the ports (`WallDent`, one writer; this push is added there:
    two writers took turns copying it, 28 ms in a frame);
  * the organs that touch a pushed organ (the next section of the bowel, a liver segment, a vessel on it or in it) move
    with it where they touch, fully within 2 mm of it and less out to 6 mm (seams: else a gap opened between the parts);
  * the camera's line of sight: when the line from the lens to the target passes a static organ (`ScopeClearance`), the
    organ is put off the line as off a shaft of 6 mm (across only), short of the target's own surroundings (the last
    15 % of the line, at least 1 cm), as the team would hold a loop of bowel aside (`LapDirector`;
    `-surgeo-lap-no-sight-give` to leave it).
  A mesh's vertices are kept in 2 cm cells (only those near a shaft are looked at), a shaft that has not moved is not
  looked at again, and a mesh is written again only when a push on it moved more than 0.4 mm; the bases of the wall's
  parts and the organs are made ahead, about 1 ms a frame, once the cavity is known (a first push that made many at once
  took 75 ms in a frame). A pushed organ shows a copy of its mesh, dynamic for ray tracing while it is pushed; the
  wall's parts behind the lining stay static for ray tracing (they are not seen). The clearance field (below) is made
  from the meshes as built, not as pushed. `-surgeo-lap-no-lining-give` leaves the lining, `-surgeo-lap-give-rt-static`
  keeps every pushed mesh static for ray tracing.
* The soft bodies keep off the shafts: every instrument (not the scalpel, the Veress needle or the scope) has a capsule
  collider round its shaft, from 10 cm along it to 3 mm short of its working end (4 mm short of the jaws' hinge, the
  hook's wire, a tube's tip), the shaft's radius and 0.8 mm, on a kinematic body; the gall bladder, the ducts, the
  artery, Calot's peritoneum, the appendix, the mesoappendix and the soft ileum collide with it
  (`LapInstrument.AddShaftCollider`; `-surgeo-lap-no-shaft-colliders` to leave it). Before, the shafts went through them
  (the Hartmann's pouch grasper's shaft through the gall bladder).
* Which side of the tissue a point is on (`ScopeClearance.Where`, Core `CavityGrid`): inside a closed organ (what a
  flood from outside the organ's own box cannot reach), behind the lining (the side its nearest lining voxel does not
  face, found from the lens), on a surface, or in the gas. The lining is open at the back, where the organs close the
  cavity, so a flood of the free voxels from the lens leaked out (50 litres in the offline check) and the side of the
  nearest surface of any kind put the inside of organs lying against each other into the gas; this way the gas came
  to 3.1 litres (cholecystectomy) and 2.1 litres (appendectomy) offline, 2.5 to 3.2 litres in the player.
* The tool probe (`-surgeo-lap-tool-check folder`, `LapToolProbe`): every physics step each instrument is sampled
  every 5 mm from the handle to the tip and counted when a point past the wall and more than 8 mm from the tip is in
  tissue (with the organ's name), when a point more than 15 mm from the tip is within the skin of a soft body, and
  when a point of an instrument outside a port (or of the outside part of one in a port) is in the gas; with
  `OrganGive` also the pushes and the tissue left in a shaft after them (organs and lining apart: what the picture
  shows), the steps the line of sight put an organ aside, a shaft deep under the lining (farther than 12 mm from it: in
  a closed gap within 6 mm of an organ, where the organs round it give way and no lining is there to see, or in the
  wall), a shaft in the wall past its cannula's end by more than 5 mm (it would come out of the lining away from
  the cannula), and an instrument out of a cannula that shows less than 10 mm in the gas (it seems to come out of the
  lining; with the least shown). It writes `lap_tool_check.csv` and logs every step. `-surgeo-lap-straight-paths`
  plays the old paths (and no organ give) for comparison.
* The surface probe (`LapSurfaceProbe`, started with the tool probe): at the end of a frame (after the static boundary
  and the renderers: what the picture shows) once 5 physics steps have passed, it measures the drawn surfaces, not the
  simulation's particles (in a physics step it had read the generic renderer's bodies as their step left them, a state
  never drawn when a frame takes two steps). Each instrument is a set of capsules (the cannula past the wall, the shaft
  to where its working end starts, each jaw or the working end); for every drawn soft body it finds the least distance
  from each capsule's axis to the body's drawn triangles and counts the samples where a surface comes inside a capsule
  by more than 1 mm (2 mm for jaws in the tissue they hold; for a body the jaws hold, the shaft is checked up to 6 mm
  short of the jaws' hinge, where the held tissue bunches at the jaws' root). Every drawn vertex of the soft bodies that the clearance
  field puts in tissue is measured against the nearest drawn triangle of that organ, or of the lining: how far behind
  it the vertex lies (where triangles share the nearest point, an edge or a corner, by their normals summed: by the
  first one's alone, a point beside a convex edge read as inside; a reading deeper than the organ can hold a point, 3
  times its volume over its area and 2 mm, is not counted but counted apart: 7.6 mm in the left portal vein's trunk,
  whose volume over area is 1.5 mm, read the far wall of a tube a push had sheared), less how far its material point lay there as built (its rest place, which the renderers keep
  in a uv channel, against the organ's shape with the gas in, the table flat, nothing lifted and nothing pushed), counted
  over 3 mm. Kept by rest place, the baseline follows the material point whatever the drawn vertex's number and
  wherever it has moved (kept by the first look's place, a vertex that moved 0.5 mm lost it). It writes
  `lap_surface_check.csv` (with how deep a flagged point lies in the organ as built, without the pushes off the shafts,
  its baseline, how far it is from its rest place, and the particle it draws with what holds it) and logs every step
  and a total.
* The no clipping rule: `lap_gate.ps1 TAG` (on the build PC) reads the probes' totals of a steps run and passes only
  when the run finished and no shaft or cannula is in a soft body's drawn surface, no soft body is drawn inside a
  static organ or behind the lining, no jaws are more than 3 mm in tissue they do not hold, no organ or lining is left
  in a shaft more than 3 mm, and no instrument is in the gas outside its port or in the wall past its cannula. No video
  is made of a build that does not pass. It also writes, not as a check, how many particles the static boundary put
  back and the deepest.
* The causes the probe found, and what keeps them out:
  * A grasper's jaws go to the body's surface where the shaft reaches it from the port (`SurfaceGrip`, `GripSurface`):
    aimed at a point inside the gall bladder, the shaft went through it.
  * A goal the shaft reaches only through a soft body is stopped 5 mm short of it (`SoftClearGoal`; a working end may
    be up to 6 mm in its tissue). Every step of a move is held to the same (`SoftGuard`: drawn back along the shaft
    when it would go farther in than at the move's start; `-surgeo-lap-no-guard` to leave it): the bag's introducer
    had swept 5 mm through the gall bladder on its way to a clear goal and pushed it onto a cannula. Nor may the shaft
    press a soft body onto the static anatomy (drawn back while a soft particle against its collider lies within 2 mm of
    the static anatomy): the shaft's collider pushes the soft body away, so the shaft never met its surface, and the clip
    applier pressed the gall bladder 12 mm into the liver. Jaws going to take hold may reach the surface (their length
    past the tip and 0.5 mm: at 2 mm the shaft's end at the hinge went 1.5 to 2.5 mm into the tissue about to be
    taken); held short of it, the grasper had taken the pouch from 12 mm away. The hook's strokes off the bed run on the gall bladder's rim, turned towards its port
    until the shaft reaches them clear of every soft body; the loop's pusher goes beside the appendix; the suction
    sweeps in the gas in front of the stump; the specimen goes into the bag's mouth and is packed inside the pouch.
  * The cannulas and the shafts, up to where the working end starts, have colliders the soft bodies are pushed off
    (2.6 mm over the cannula's bore, 1.5 mm over the shaft: a drawn triangle between two particles held off a shaft
    sags towards it).
  * Jaws that hold tissue stop 10 mm from the static anatomy on their way (or as near as they start; in the
    appendectomy with the static boundary on 4 mm: at 10 mm the grasper carrying the appendix to the bag went 3 of
    58 mm), and no held point of the tissue goes into it (`HeldGoal`, `HeldTissueClearance` 0: it may touch; kept
    1.5 mm off in 3 mm voxels, the fundus went 8 of 28 mm): the tissue goes with the jaws, and with the jaws kept clear
    the held fundus still went 10 mm behind the lining. With the static boundary on only the jaws are kept off: the
    boundary puts the held tissue back out of the anatomy (held points on the liver from the start, the pouch could
    not be drawn out at all). A move stopped early
    slides along what stopped it, or turns up to 40 degrees, whichever goes farthest the way it was asked. The liver's
    edge lifts before the fundus is pushed up over it, so the fundus's way is checked against the liver as lifted.
  * The main soft bodies (the gall bladder; the appendix, the mesoappendix and the soft ileum; not the cystic artery
    and duct, which the contact pushed through the hilum's thin two sided vessels, 10 to 19 mm off their places and
    into the liver, so the first clip took none of the artery; `-surgeo-lap-tube-contact` for the old way) collide with
    the static organs and the lining near them as drawn (`SoftBodySurfaceContact`
    static surfaces, read again when the organ give pushes them): an organ whose mesh is closed is one sided (its front
    from its signed volume), the lining triangle by triangle (its front the side the gas is on); a particle that got
    behind a triangle, straight behind it or beside it by up to 30 % of its depth, is pushed out to its front from up
    to half as deep as the anatomy goes behind it (`CollisionShapeType.TriangleFront`); vessels buried in the liver are
    left out.
  * The static meshes are coarsened for the contact (vertices clustered in 3 mm cells): the drawn organs have 1 to 2 mm
    triangles, and near the gall bladder they filled the step's cap of triangles, which left out its ends.
  * A body that goes on into a static organ as built (the soft ileum into the bowel next to it, the appendix into the
    caecum) keeps its particles that lie in that organ out of the contact until they move 1.5 mm; the gall bladder,
    which only lies against the liver, meets it with every particle.
  * Where such a body is held (its rest support, a fold's pinned root) moves with the organs it goes on into, as the
    blends move them (`BlendFollow`): held where it was built, the soft ileum sank into the bowel the table tilt slid.
    Taken from every organ the body touched, it went with the wrong ones (the ileocaecal junction with the sliding bowel,
    20 mm behind the lining). A body in a bed (the gall bladder) goes with its bed instead (below).
  * The organ give never carries a surface into tissue when another way is free (`OrganGive.Press`): the lining gives
    way only into the wall, within 37 degrees of its side away from the gas (from the clearance field round the lining
    where the shaft meets it; pushed the least way it had come out into the cavity, over the held fundus, the gall
    bladder 15 mm behind it; at 60 to 70 degrees off, the push along the wall swept it over the gall bladder), and an organ is not pushed a way that covers a soft body's particles (a particle that, moved back by the push
    it would get there, lies in the organ as built and does not now; the ascending colon had gone 10 mm over the
    mesoappendix). When every way would, the least push is taken, as before. A pushed surface follows its push at once
    (`MaxPushRate` 0): capped at 120 mm/s and 6 mm a frame, where segment IV had come 13 mm over the gall bladder in one
    frame, the organs and the lining were left up to 10 and 19 mm in the shafts; the static boundary (below) puts back
    what a push carries a surface over.
  * A body in a bed (the gall bladder on the liver) rides on the bed's organs as they are drawn, with their blends and
    pushes (`TissueBed.Surfaces`; `-surgeo-lap-no-bed-surface` to keep the rest places and the lift): each held place
    keeps its place on its nearest triangle (its shares along two edges and its height off it), lifted out to 1 mm
    where the bed lay in the liver as built (3.6 mm), and is put in front of any other triangle of the bed it lies
    behind (a place on segment IV's surface could lie in segment V next to it). A face against another organ (the liver
    segments' faces against each other, which meet at the gall bladder's fossa: 296 of them) is no boundary: no place
    is put on it and the static contact leaves it out (held 1 mm off such a face, the gall bladder lay 12 mm inside
    segment V).
  * An organ and the lining may be pushed up to 60 mm (at 45 mm the hook's and the clip applier's shafts were left 15
    to 18 mm in the hilum's vessels and under its peritoneum; at 25 mm for the lining, 13 to 19 mm), and a push grows
    at once (at 60 per second the epigastric cannula going in left segment IV 6 mm in it for a frame or two); it comes
    back at 4 per second. With the static boundary on, a way that carries a surface over a soft body (or the lining out
    into the cavity) counts 5 mm more than its push (`OrganGive.TissuePenalty`), not 1 m: the boundary puts back what a
    push carries a surface over.
  * A move's guard keeps a working end no deeper in a soft body than it may go (6 mm, and 2 mm more), even when the
    move began deeper (a hook stroke that began 10 to 15 mm past the surface it first met kept the hook there, its shaft
    across the cystic duct).
  * The lining's front where no gas is near it (the organs pack the back of the cavity) is its winding, which faces the
    gas for 98 % of the triangles that have gas near; the contact reaches 14 mm behind it. The organ give tells the
    lining's wall side from the field, else from the lining's own normals.
  * A body's particles that lie in an organ as built (where it goes on into it: the appendix's base and the
    mesoappendix's root in the caecum, the ileum's ends in the bowel) are held at their place (`-surgeo-lap-no-embed`
    to leave them to the soft rest support, under which the soft ileum sank 9 mm deeper into the bowel it joins). Where a
    soft body goes on into a static part of the same organ (the soft ileum into the static ileum) the particles 6 mm
    round the joint are held too, so the soft tube bends a little way from the static one.
  * The retrieval bag opens at 60 % of its size with its mouth drawn up until its pouch lies in the gas (the 9 cm pouch
    hung into the liver; in the appendectomy into the bowel), and the specimen is packed inside it after the graspers
    have let go and drawn back. The specimen on its way out through the wall in the bag (the gall bladder; the divided
    appendix's particles the bag holds, `LeavingHolds`, its stump stays) is left out of the surface probe's static
    check and of the static boundary.
  * The jaws do not take particles a bed or a joint holds stiffly (pulled by the pouch's grasper, the bed came 17 mm off
    the liver); when too few are left, the free ones up to 2.25 times as far, at the last all near the jaws. The gall
    bladder's bed leaves the first 20 % of it from the neck free (at 8 % all 49 particles at the pouch's grasp lay in the
    bed, the jaws took none, Calot's triangle stayed shut and the clip applier went for the artery through the left
    portal vein).
  * The last rule (`LapStaticBoundary`, `-surgeo-lap-no-boundary` to turn it off): every frame after the physics and
    after the organ give and the wall dents (at the same order as `WallDent`, the lining a push had just moved over the
    divided cystic artery was read a frame late), a soft body's particle that lies more than 1 mm deeper in a closed static organ, or behind
    the lining, than it lay there as built is put back on the surface (0.3 mm short of its as built depth) along the
    outward normal at its nearest point, its velocity into the surface is taken away, and the body is drawn again. The
    organs are taken as drawn now (pushed, blended), each by its own nearest triangles (triangles within 2.5 mm of a
    particle from 5 mm cells; deeper, ring by ring, where the clearance field puts the particle in that organ or the
    organ or the particle moved that far in the frame; where triangles tie for nearest at an edge or a corner, the
    deepest reading counts and the way out is their normals summed); the lining only where the clearance field puts
    the particle in the wall's tissue, its front the gas side when first asked, else the winding: one answer the surgeon
    keeps for both the boundary and the surface probe (each had kept its own, asked at different times, and as the field
    was made again a triangle by Calot's triangle came out the other way: the probe read the peritoneum there 8.1 mm
    behind the lining and the boundary 8.1 mm in front of it). A reading deeper than the
    organ can hold a point (3 times its volume over its area, and 2 mm: a caudate lobe duct 0.8 mm across read 35.7 mm)
    is not taken, nor one deeper than the particle and the surface near it can have gone since they were last kept
    apart, unless the clearance field puts the particle in that organ too (taken as the deepest of the triangles at the
    nearest point, a point beyond the transverse mesocolon's rim read 45 mm in it and the gall bladder was thrown that
    far). The as built depth is the
    particle's rest place against the organ's shape with the gas in, the table flat and nothing lifted or pushed (the
    surface probe's baseline), kept by rest place (0.5 mm) as the probe keeps it: kept by particle number it outlived a
    cut that moved rest places, and the divided mesoappendix lay 9 to 12 mm behind the lining. A particle is looked at
    again when it and the surfaces near it moved more, together, than it was from the nearest surface, when the
    clearance field puts it in tissue where it did not at its last look (the field is made again when the static
    surfaces move), after a cut, and after the field is made again (what the field says of a point decides where the
    lining counts and how deep an organ is looked in: a mesoappendix particle held at its root stayed 15.4 mm behind the
    lining, looked at last when the field put it in an organ); one in tissue is looked at again as soon as it moves at
    all. A shape the field puts the particle in is looked for even outside the box of its triangles near the bodies
    (the soft ileum 13.9 mm in the descending colon lay 26 mm from the colon's nearest triangle). After the boundary
    moves a body's particles its particle hash and bounds are made again (a body asleep keeps both from its last step,
    and the search near a shaft found its particles where they had been). A particle looked at
    for the first time (a new one from a cut) is looked for as deep as the organ can hold a point (new particles of the
    cut mesoappendix born inside the ileum had stayed there). A particle between two surfaces (the hepatic artery under
    the lining) that is put out of one into the other goes out along the crease between them, up to 8 rounds, and is
    left where the rounds found it least deep; one still deeper after them is counted and logged. The instruments' shafts (their colliders, 0.5 mm over the shaft; for a body
    the jaws hold, up to 6 mm short of the working end) and the inserted ports' cannulas (their wall and 1 mm) are kept
    clear of the soft particles, and of the generic renderer's drawn vertices, the same way, along the crease where the
    static anatomy lies behind (put out of segment IV, the cystic duct had gone through the hook's shaft; the suprapubic
    cannula came 4 mm into the soft ileum); so are the capsules the surface probe checks (the shaft up to where the
    working end starts: the collider stops short of the clip applier's hinge, where the cystic duct lay 2.4 mm in it).
    The drawn triangles too are kept out of those capsules, to 0.5 mm inside their radius: particles kept out of a
    shaft leave the triangle between them lying across it (the coarse soft ileum over the suprapubic grasper's shaft,
    the mesoappendix on the suction's). Each such triangle goes off the axis at right angles on the side its nearest
    point is, all its corners past that distance. One the axis goes through within 1 cm of where the working end starts
    goes off the end of the shaft along it, all its corners past the end by the radius (a sheet a rod goes through
    cannot be shoved off it sideways: pushed ahead of the shaft it tents over it; the endoloop's pusher had stayed
    through the mesoappendix); one the axis goes through farther back goes to the one side the body is shoved to off
    that shaft (the way most of the body near the axis lies, turned toward the gas: shoved each to the side of its own
    middle, the triangles round one coarse tetrahedron pulled it both ways and the ileum stayed threaded on the
    suprapubic grasper). Each corner goes by the most any of its triangles needs, kept per particle (a tetrahedron's
    drawn vertices had each moved it again), up to eight passes; a particle this puts in the static anatomy goes out
    of it along the crease of the two ways, or round the shaft along the surface where they are opposed (the clip
    applier pressed the peritoneum 5.3 mm into the portal vein), and a generic body's drawn vertices are looked at
    again. A body the generic renderer draws (the soft ileum, the ileocaecal
    junction: drawn vertices bound to the simulation's triangles or tetrahedra) has its drawn vertices kept out too,
    each put back by moving the particles it is bound to: all of them by the same way when all are free; where some are
    fixed (the ileocaecal junction's joined end), the free ones by that way over their weights' sum, so that the vertex
    still goes all the way (moved by the same way, it went only part of it and stayed 15 mm behind the lining). The
    contacts, beds and holds still do the work; what they miss (the contact had pushed the cystic artery's end, linked
    to the gall bladder, 9.7 mm through into segment V; the bed's bands pulled the gall bladder into the lifted liver)
    is never drawn. Every move is counted per step (`Static boundary step N`) and the deep ones logged with what held
    the particle; each point the surface probe still flags is explained from the boundary's side (the particle, how far
    it could move unlooked at, the field's word, what a look now finds), so what goes wrong underneath stays in the
    open. The static look, the shafts and the drawn triangles run in turns, again while the shafts or the triangles
    moved something after the look (at most three turns): each can put back what another moved. A particle the
    clearance field puts in tissue is looked at every frame, as the probe reads every vertex the field puts in tissue.
    Triangle normals are made unit by their own length: Unity's normalized gives zero under 1e-5, so a triangle with
    sides under about 3 mm had no normal and the depth in it read 0 (for the probe too).
  * The instruments stop at the soft tissue: an instrument the surgeon moved this frame so that its shaft or cannula
    (the probe's capsules) lies more than 1 mm into a soft body's drawn surface, and deeper than where it was, is put
    back where it was (moving out, or along with what lies on it, goes on). A rod through a sheet cannot be undone by
    moving the sheet: shoved off sideways or slid off the end, the cystic duct stayed threaded on the hook and the
    mesoappendix on the endoloop's pusher; so the shaft is not let in. Counted (`instrument moves held back at the soft
    tissue`) and the first 30 logged.
* The step recogniser (`LapProcedure`): the opening and closing steps from the scene's state (blend weights, the
  pressure, ports inserted, the scope's tip past the camera port, the specimen out, ports out, closed), plus the case's
  own steps.

## The appendectomy (`LapAppendectomyCase`, `LapSurgeon`)

Ports: umbilicus 12 mm (scope), left lower quadrant 12 mm, suprapubic 5 mm. Table head down, left side down: the small
bowel slides 50 mm out of the right lower quadrant. Soft bodies: the appendix wall (hollow organ, swept along the
BodyParts3D appendix's centre line), the mesoappendix (a fold of fat pinned at its root, its free edge following the
appendix; the BodyParts3D appendicular artery, bare over the fat, goes with it), the terminal ileum (volume bodies on
a soft rest support).

Steps: 1 to 4 opening; 5 left lower port and 6 suprapubic port under vision; 7 table tilted; 8 the terminal ileum
lifted out of the way; 9 the appendix grasped near its tip and lifted; 10 the mesoappendix divided with the vessel
sealer (coagulation whitens the tissue in the jaws, smoke); 11 three endoloops (two at the base, one on the specimen
side), each tied as a `Ligature` that squeezes the appendix to a waist; 12 the appendix divided between the loops; 13
into the bag and out through the left lower port (the mesoappendix lets go of the specimen there,
`SheetAnchors.LetGoOf`: its free edge had followed the specimen out through the port and the fold stretched into long
pale strips across the picture in steps 13 and 14); 14 irrigation and suction; 15 to 17 closing.

## The cholecystectomy (`LapCholecystectomyCase`, `LapCholeSurgeon`)

Ports: umbilicus 12 mm (scope), epigastric 10 mm (the working hand, right of the falciform ligament), right subcostal
5 mm in the midclavicular line (Hartmann's pouch) and in the anterior axillary line (the fundus). They sit lower than
the usual marks (catalog x, y: epigastric -0.012, 1.07; midclavicular -0.071, 1.015; anterior axillary -0.116, 0.99):
the BodyParts3D liver hangs low (its edge about 9 cm under the xiphoid), and from the higher sites first used (1.13,
1.075, 1.01) the shafts went through its segments IV and V (offline, over the 52 goals of the epigastric instruments in
a run: 17 mm of shaft in the liver on average, 46 goals with more than 4 mm; from 1.07, 0 mm and 2 goals; the
midclavicular grasper's 8 goals 7 mm and 8, now 0 mm and 1). The dome reaches
higher (centre 0.975 m, 0.17 m up). Table head up, left side down: the transverse colon, the small bowel, the stomach
and the duodenum slide 45 mm down and to the left. "Liver lift": the liver's lower right edge lifts 20 mm when the
fundus is pushed up over it.

Soft bodies (`BiliaryTree` gives the centre line from the junction with the common hepatic duct along the duct, laid
as a gentle curve, to the neck and along the BodyParts3D gall bladder to the fundus): the gall bladder, a hollow organ
from just before the neck (open, round the duct's end) to the fundus (closed), held in its bed on the liver
(`TissueBed`: the particles within 4.5 mm of the liver's surface under it, in 12 bands from the neck to the fundus,
following the liver lift) and on a soft hold on its rest shape until it comes off the bed; the cystic duct, its own fine
tube (3.6 mm across, rings 0.9 mm apart: one tube for both had the same number of vertices on every ring, so the duct's
triangles were long slivers the scissors could not divide), its open end held at the junction, its closed end inside
the neck following the gall bladder; the cystic artery (from the top of the hepatic artery proper to the neck, its end
following the gall bladder); the peritoneum over Calot's triangle (a sheet of peritoneum and fat from the duct up to
the hilum, its edge following the duct). What follows the gall bladder keeps its rest offset in a frame of three of its
particles (`SheetAnchors.Turn`), so it turns with it.

The table tilt moves what would cover the gall bladder: the small bowel, the transverse colon with its mesocolon, the
hepatic flexure (the top of the ascending colon), the duodenum and the stomach. The vessels and ducts of
the hepatoduodenal ligament and the hilum (portal vein, common hepatic artery, hepatic artery proper, hepatic ducts,
gastroduodenal and pancreaticoduodenal vessels; `LapCovered`) lie under the lining, as under a real peritoneum, and the
omental, gastric, colic and marginal vessels, bare tubes in BodyParts3D, are left out.

Steps: 1 to 4 opening; 5 epigastric port and 6 the two subcostal ports under vision; 7 table tilted; 8 the fundus
grasped and pushed up over the liver (the liver's edge lifts); 9 Hartmann's pouch drawn out and down (Calot's triangle
opens); 10 the peritoneum over the triangle divided with the hook in short strokes (it whitens and smokes); 11 the
critical view of safety; 12 the cystic artery clipped twice on the patient's side and once on the gall bladder's and
divided; 13 the cystic duct clipped and divided the same way, close to the gall bladder (each clip squeezes the tube flat,
`Ligature.TieClip`; the pieces of the duct and of the artery on the gall bladder's side let go of their rest hold and
follow the gall bladder whole: when only their last millimetres followed, they stretched into long strips and red rods
as the gall bladder came off its bed); 14 the gall bladder dissected off its bed from the neck up (the bed released band
by band, the liver's raw bed shown; the divided peritoneum over the triangle leaves the picture with the specimen as
the scope turns to the bed; off the bed, its rest hold moves with it, `SoftBodyRestSupport.FollowShape`: the held places
follow the best rigid fit of the gall bladder, `RigidFit`, so the graspers carry it whole and in shape, where with no
hold at all its hollow wall crumpled into a ribbon);
15 into the bag and out through the epigastric port; 16 the bed checked, irrigation and suction; 17 to 19 closing.

## Checking a view offline

Every step picture's log line ends with the scope camera's pose in the catalog frame (`view from (x, y, z) along (dx,
dy, dz) up (...)`; the preset views log `lens at ... looking at ...`). With the lining OBJ and the BodyParts3D parts
the same view can be drawn outside Unity with each part's share of the picture and what the central ray crosses
(the cloud session's census tool did this for this round: it found the transverse mesocolon and the colon's taeniae
over the gall bladder, the open gaps between the lining and the colon, and the appendicular artery as the pale cord
on the mesentery).

The player's long frame log (over 250 ms) lists the slowest soft body steps and the main thread costs that
components measured (`FrameCost`: mesh blends, wall dents, the clearance field, the scope's aim; "Update to
LateUpdate" for the span of the scripts). It showed the insufflation blend applied 13 to 17 times in a slow frame
(once per physics step of a coroutine that followed the physics, about 90 ms each): `MeshBlend.SetWeight` now
applies at once only outside a physics step, otherwise in the next Update, and blends only the vertices that move.

## Adding an operation

A new laparoscopic operation is a `LapCase` (editor: its soft bodies, ports, tilt, organ moves, scope views, survey,
drape window, prep area, instruments, surgeon and recogniser), a `LapSurgeonBase` subclass (its titles and its Run:
`OpenAbdomen`, working ports with `PlaceWorkingPort`, the operation itself, `CloseAbdomen`) and a `LapProcedure`
subclass (its steps measured from the scene). The shared tools: grasping (`Grab`, `LetGo`), moving instruments
(`InsertInto`, `MoveTip`, `MoveTipOriented`, `Withdraw`), energy (`Coagulate`, `SealCut`), scissors (`CutAcross`),
tubes (`TubePoint`, `TubeRadius`), loops and clips (`Ligature.Tie`, `Ligature.TieClip`), beds (`TissueBed`), sheets
(`MesoSheet` with `SheetAnchors`).

## The look, checked against real laparoscopic frames

The scope pictures are scored inside the round field against 27 frames of a real laparoscopic operation (a nephrectomy
teaching video; the frames and their statistics come from the user's earlier instasurg project): mean luminance (real
0.26 to 0.43, median 0.36, gamma encoded), saturation (0.47 to 0.75), hue (red to orange), the share of near white
wet highlights (0 to 2.3 %, median 0.17 %), the share in blobs of 4 pixels or more, and the fine detail. The scorer is
`Tools/LapScore/lapscore.py` (`python3 lapscore.py tissue_real.json frame.png ...`; the real measurements
`tissue_real.json` are in the instasurg project, `out/tissue_real.json`). The tissue shader draws the fine net of
small serosal vessels on fat, peritoneum, serosa and fascia (`_SurgeoVessels`), as on every real frame.

Dark recesses: the share of the field darker than 24 of 255 (gamma encoded) is at most 5.9 % in the 27 real frames
(median 0.2 %; measured from the frames on the PC, statistics only). Under the room's ACES curve the scope pictures had
39 % (cholecystectomy views) and 16 % (appendectomy views). The scope's volume now has a neutral tone curve with the
mid tones lifted, little ambient occlusion and vignette, and +0.25 EV (`EndoscopeSetup`); tried first without a
rebuild with `-surgeo-volume-set` (any volume component's parameter from the command line).

## Verified (6 October 2026)

Desktop builds (HDRP, Direct3D 12, ray tracing, 1280 x 720 window, RTX 4090), the scripted operations played with a
picture per step and per mid step moment, the logs read and the pictures looked at one by one; the views checked
offline against the BodyParts3D parts and the lining (see "Checking a view offline").

* Appendectomy: all 17 steps recognised, in 176 s of real time (6,629 frames, mean 26.5 ms, median 16.7 ms, worst
  884 ms; before the mesh blend fix 232 s and a worst frame of 1,768 ms). Three endoloops tied on 224 to 236 particles
  each (5.3 to 5.5 mm radius to 1.6 mm); the appendix divided by 7 scissor cuts into 2 pieces; the free piece (3,720
  particles) in the bag and out.
* Cholecystectomy: all 19 steps recognised, in 215 s (6,698 frames, mean 32.1 ms, median 33.4 ms, worst 767 ms; before
  273 s and 2,335 ms). Gall bladder bed: 1,410 particles in 12 bands, all released from the neck up. Fundus held at
  595 particles, Hartmann's pouch at 106. Calot's peritoneum: 10 incisions (30 hook cuts). Cystic artery: 3 clips (36
  particles each, 2.1 to 2.2 mm closed flat), divided by 3 scissor cuts. Cystic duct: 3 clips (89 to 117 particles,
  3.6 to 3.9 mm closed flat), divided by 10 scissor cuts (3 pieces; the stump on the gall bladder's side 540
  particles; in the round's first run, as one tube with the gall bladder, 10 cuts left it whole). 5,673 particles of
  the gall bladder in the bag.
* Views: in the preset view of Calot's triangle the lens is 66 mm from it (it stayed 127 mm away, near the port,
  until the search took the clear pose nearest the wanted distance). Real frame scoring (`Tools/LapScore`) of 11 operative step
  pictures (6 cholecystectomy, 5 appendectomy): 5 to 9 of the 8 or 9 criteria inside the bands of the real frames;
  outside them: brightness (4 cholecystectomy pictures darker than the darkest real frame, 1 appendectomy close up
  brighter), saturation a little high (3 to 5 pictures), hue (3), and the share of small white wet highlights, 0.00 to
  0.10 % in every step picture against a 0.17 % median in the real frames.
* Videos (recorded from the build, 1280 x 720, 30 frames per second, a caption per step): appendectomy 175.7 s with
  17 step captions, cholecystectomy 214.8 s with 19 step captions; frames looked at every 10 to 15 s, every step in
  order, nothing outside the operating room. When the laparoscope first enters, the lens is close to the tissue for
  a moment (a blurred bright field). The scope logged "no clear pose" 5 times in the cholecystectomy video run (all
  in steps 4 to 7: survey, port and tilt views; lens 11 to 15 mm from the tissue, sight open), 3 times in the
  cholecystectomy step run and 5 times in the appendectomy step run.
* Tests: Core .NET 8 313 of 313 (14 laparoscopy geometry and biliary line tests); Unity EditMode 23 of 23 and
  PlayMode 371 of 374 (3 skipped, 0 failed) on git 3aa0bb9 (PlayMode includes the clip, loop, tissue bed and mesh blend tests: a clip took a 6.0 x 6.0 mm
  band of a 3 mm tube to 0.3 x 8.0 mm, a loop to a 1.18 mm waist).

## Verified (7 October 2026): lining edges, dark recesses, the gall bladder carried whole

Builds: appendectomy l13 (git 2c09568), cholecystectomy c10 (git bee43ef; the later commit changes only the gall
bladder's hold after step 14 and adds tests). Measured from the builds' own outputs (the lining OBJ, the step runs, the
videos); frames looked at one by one.

* Lining edges (the lining OBJ each build writes; free edge vertices whose inner angle is under 70 degrees, and
  triangles with two or three free edges): cholecystectomy 192 of 2,068 free edge vertices and 317 such triangles
  before, 41 of 3,384 and 0 now; appendectomy 93 of 1,028 and 171 before, 44 of 2,028 and 0 now. Every free edge
  vertex has two free edges (no fans); the cholecystectomy lining has 3 edges shared by more than two triangles.
* Dark recesses (share of the scope field darker than 24 of 255, one frame every 5 s of the video, scope frames only;
  the real frames: at most 5.9 %, median 0.2 %): cholecystectomy video 27.4 % before (c7), 3.9 % now (c10), largest dark
  patch 22.5 % to 3.0 % of the field, mean brightness 0.258 to 0.354; appendectomy 12.7 % (l11) to 4.2 % (l13), largest
  patch 10.8 % to 3.2 %, brightness 0.333 to 0.390.
* Cholecystectomy run (c10): all 19 steps in 213.9 s (7,938 frames, mean 26.9 ms, worst 434 ms); 3 artery and 3 duct
  clips, the artery's piece on the gall bladder's side (258 particles) and the peritoneum over the triangle (2,075
  points) go with the gall bladder; 5,976 particles of it in the bag. In the video run (214.4 s) the gall bladder keeps
  its shape from the end of step 14 until it goes into the bag (frames at 150 to 168 s); in c9, with no hold after step
  14, it had crumpled into a ribbon at 163.5 to 166 s.
* Appendectomy run (l13): all 17 steps in 174.7 s (worst frame 317 ms); video 175.7 s.
* Tests: Core .NET 8 318 of 318 (new: `RigidFitTests`: a turn of up to 179 degrees found for a flat sheet and a blob to
  10 micrometres; a 4 cm hollow body gripped at one side and carried 44.7 mm: held at rest its far half comes 1.5 mm and
  is 8.5 mm out of shape, with no hold it sags 6.4 mm out of shape, following the fit it comes 43.1 mm and stays 0.6 mm
  out of shape); Unity EditMode 23 of 23 and PlayMode 377 of 380 (3 skipped, 0 failed) on git bee43ef
  (new: `RestSupportFollowShapeCarriesTheBodyWhole`, the same carry with the component in Unity: held at rest the far
  half came 0.0 mm and was 3.7 mm out of shape, following the fit it came 35.8 mm and stayed 1.3 mm out of shape).

## Verified (7 October 2026): the instruments keep out of the patient

Builds: appendectomy l20 and cholecystectomy c17 (git 00847e1), played with the tool probe (`-surgeo-lap-tool-check`);
the old paths are builds l18 and c15 (git 9112a68) played with `-surgeo-lap-straight-paths` (the old inserts and
withdrawals, no organ give). Counts are physics steps (50 per second) with at least one instrument in the class;
"most" is the longest stretch of one shaft in it.

| | appendectomy old | appendectomy now | cholecystectomy old | cholecystectomy now |
|---|---|---|---|---|
| instrument in the gas outside its port (turned round in its port) | 632 (175 mm) | 0 | 699 (170 mm) | 0 |
| shaft in an organ or behind the lining, against the organs as built | 2,599 (65 mm) | 2,250 (40 mm) | 5,687 (70 mm) | 5,973 (30 mm) |
| organs pushed aside by a shaft | | 2,803 (17 mm) | | 3,966 (21 mm) |
| tissue left in a shaft after the push, more than 1 mm | | 7 (2 mm) | | 35 (5 mm) |
| run; mean and median frame | 176.9 s; 23.0, 16.7 ms | 186.6 s; 30.6, 33.4 ms | 216.5 s; 26.5, 16.7 ms | 228.2 s; 35.4, 33.4 ms |

* The pop-ins: in the cholecystectomy video before this (c10) a large grey shape filled 25 to 40 % of the scope's
  field in one frame and left it 0.6 to 0.8 s later, 9 times (2 times in the appendectomy, l13); found frame by frame
  (the share of grey pixels in the field jumping with the tissue still). It was the instrument turned round in its port
  (its handle in the patient), counted by the probe as an instrument in the gas outside its port: 632 and 699 steps
  before, 0 now.
* The videos (appendectomy l20, 186.0 s; cholecystectomy c17, 226.5 s), by the same frame by frame count: a change of
  more than 5 % of the field in grey pixels with the tissue still happened 25 times in c10 and 6 times in l13; in c17
  2 times (the scope going in at 30.8 s, and hook smoke at 88.9 s, seen frame by frame), in l20 once (the scope going
  in at 31.0 s).
* Against the organs as built the shafts still cross organs (the paths are the same lines; a goal whose shaft passes
  tissue is logged: 17 times in the appendectomy, 33 in the cholecystectomy; 3 moves went round tissue): the organs
  give way instead, and the tissue left in a shaft after the push is what the picture shows.
* Behind the lining (not pushed: the lining is the wall, `WallDent` works on it): appendectomy 1,278 csv rows, a
  median 20 mm of shaft about 7 cm from the tip (most from the endoloop, the bag and the suction), across the lower
  midline next to the small bowel, where the side of the nearest lining is not certain (near the lining's edges at the
  organs); cholecystectomy 5,917 rows, a median 10 mm of shaft 15 mm from the tip (5,598 of them the fundus grasper):
  its jaws against the peritoneum under the diaphragm while they hold the fundus up over the liver.
* Frame time: the mean frame was 23.0 and 26.5 ms with the old paths and no organ give, 23.8 and 28.6 ms with the
  organ give before the column push (l18, c15), and 30.6 and 35.4 ms now; the median frame went from 16.7 to 33.4 ms
  (more frames just over 16.7 ms, so they wait for the next one). OrganGive's own work was at most 0.2 ms in the long
  frames; where the rest goes is not located yet (it may be the ray tracing structures of the moved organs, which are
  rebuilt while they are pushed). The first organ give, which looked at every vertex near a shaft every frame and
  copied the lining in turn with the wall dents, took the appendectomy to 41.1 ms.
* Tests: Core 322 of 322 (plain .NET 8); Unity EditMode 23 of 23 and PlayMode 383 of 386 (3 skipped, 0 failed) on
  git 00847e1, with the organ give test (a 6 cm sphere and a shaft 8 mm off its centre: the centre of its vertices moved 21 mm, its
  least distance from the shaft 4.0 mm, the shaft's radius and gap, nothing left in the shaft, and its mesh given back
  after 3 s) and the scope clearance test (the gas, an organ and the wall told apart).

## Verified (7 October 2026): the lining and the soft bodies give way to the shafts, the cannulas show

Builds: appendectomy l25 and cholecystectomy c22 (git 50541e4), played with the tool probe; "base" is the same build
played with `-surgeo-lap-no-lining-give -surgeo-lap-no-shaft-colliders -surgeo-lap-no-sight-give` (the lining, the
soft bodies and the line of sight as in c17). Counts are physics steps (50 per second); "most" is the longest stretch
of one shaft.

| | appendectomy base | appendectomy l25 | cholecystectomy base | cholecystectomy c22 |
|---|---|---|---|---|
| shaft within 2 mm of a soft body's surface (more than 15 mm from the tip) | 338 (10 mm) | 0 | 1,071 (10 mm) | 0 |
| lining pushed off a shaft | 0 | 1,984 (13 mm) | 0 | 5,877 (16 mm) |
| lining left in a shaft after the push, more than 1 mm | (no push) | 3 (1 mm) | (no push) | 4 (1 mm) |
| organs put off the camera's line of sight | 0 | 2,319 | 0 | 2,172 |
| organs pushed aside; tissue left in a shaft, more than 1 mm | 6,186 (20 mm); 231 (7 mm) | 6,188 (20 mm); 230 (7 mm) | 4,368 (16 mm); 205 (5 mm) | 4,360 (16 mm); 172 (5 mm) |
| shaft more than 12 mm under the lining: in a closed gap; in the wall | 1,284 (20 mm); 87 (10 mm) | 1,284 (20 mm); 87 (10 mm) | 46 (5 mm); 8 (5 mm) | 55 (5 mm); 8 (5 mm) |
| mean, median and 95th percentile frame | 23.9, 16.7, 50.0 ms | 25.6, 16.7, 50.0 ms | 27.3, 21.0, 50.3 ms | 32.4, 16.7, 83.4 ms |

* The videos, frame by frame in steps 12 to 17 against c17 (the one before): in c17 the clip applier's shaft was hidden
  in the pink fold below the gall bladder's neck while the cystic artery was clipped (102 to 110 s), and the suction's
  shaft went through the fold in the bed check (192 to 196 s: the fold's surface crossed the shaft); in c22 and c23
  both pass in front of it. The black specks over the pushed liver (c21, when the pushed vertices' normals were worked
  out again) are gone in c22, with the normals as built. The
  mesoappendix's long pale strips in the appendectomy's steps 13 and 14 (it followed the specimen out through the port)
  are gone in l25. The pop-in count (a change of more than 5 % of the field in grey pixels with the tissue still): c22
  once (the scope going in), l25 twice (the scope going in, the vessel sealer's smoke).
* The cholecystectomy's ports, lower (offline, as above): the epigastric instruments' shafts in the liver from 17 mm
  on average (46 of 52 goals with more than 4 mm) to 0 mm (2 of 52).
* The cannulas: appendectomy l26 and cholecystectomy c23 (git 227231e, the cannulas fitted to the wall) against the
  same builds with `-surgeo-lap-short-cannulas` (4 cm past the pivot): an instrument out of a cannula that shows less
  than 10 mm in the gas, cholecystectomy 5,723 physics steps with 4 cm cannulas (steps 8 to 15; the least 5 mm, the
  fundus grasper's anterior axillary cannula: the grasper seemed to come out of the lining) and 0 now (the least 15 mm
  while the first cannula slid to its depth, then 18 mm); appendectomy 0 and 0 (its cannulas showed 25 mm or more
  already). The rest of the probe as in l25 and c22 (organs left in a shaft 215 and 161 steps; lining left 1 and 3;
  mean frame 25.8 and 31.2 ms; the same builds with 4 cm cannulas 29.1 and 37.9 ms: the frame times vary that much
  from run to run). The pop-in count: c23 once (the hook's smoke), l26 twice (the scope going in, the vessel sealer's
  smoke).
* Tests: Unity EditMode 23 of 23 and PlayMode 387 of 390 (3 skipped, 0 failed) on git 50541e4, with the new tests (the
  lining gives way to a shaft end on and what lies behind goes with it; an organ that hides the target is put off the
  line of sight; an organ next to a pushed one moves with it at the seam; the shaft collider stops short of the jaws);
  EditMode 23 of 23 and PlayMode 388 of 391 (3 skipped, 0 failed) on git 227231e (with the cannula's depth: 12 mm
  deeper, and still from the skin at Insertion 0). Core 322 of 322 (plain .NET 8).

## Limits

* The instrument paths are scripted (the tissue they act on is simulated); the camera assistant is a search over
  poses, not a person: some survey and preset views still find no clear pose (logged).
* BodyParts3D has no omentum and no fat round the hepatoduodenal ligament or the colon's vessels; the lining stands
  in for the peritoneum over them. The gall bladder is the model's (small) gall bladder. Small pale fins of lining can
  show where two organs meet near the wall.
* The bowel round the soft terminal ileum slides with the table tilt while the soft ileum does not, so the end of the
  soft part can show for a moment.
* The look is checked against statistics of real frames of another operation (a nephrectomy), not of these two.
* A few frames per run still take 0.4 to 0.9 s. The measured parts (scope aim, clearance grid, wall dents, blends)
  explain only a few milliseconds of them; the rest is not located yet.
* The step pictures have fewer small white wet highlights than the real frames; the instruments are simple shapes;
  the smoke is soft blobs; the bag is a plain white cylinder. In the appendectomy the mesoappendix fat shows a few
  straight polygon edges where it meets the lining.
* What the organ give does not mend: a shaft more than 12 mm under the lining is not given room (in the
  appendectomy 1,280 physics steps, most 20 mm, in gaps between the loops that the lining's voxels closed, where the
  organs round it give way instead; the suction's in step 14 lies 6 to 9 cm from its tip, across the lower midline,
  not at its tip), and the soft bodies are kept off the shafts only: a grasper's jaws sink a little into the tissue
  they hold (the gall bladder, the appendix). The organ give and the line of sight cost frame time, by an amount the
  run to run spread hides (the cholecystectomy's mean frame 27.3 ms with the lining give, the shaft colliders and the
  line of sight off; 31.2 to 37.9 ms with them on); the cause of the long frames is not located yet.
* In the cholecystectomy, while the gall bladder comes off the liver bed (about 163 to 168 s in c17, the same in c15),
  it is lumpy where the grasper holds it and a pale strip stretches from it down to the clips.
