# Surgeo progress (updated 2026-10-07)

Status: seventeenth version: the lining and the soft bodies give way to the shafts, the cannulas show (git ad39bd0, branch integrate, same on the PC project C:\Users\jeffr\SurgeoTest\Surgeo and in the cloud session). Videos: C:\Users\jeffr\SurgeoTest\Surgeo_lap_cholecystectomy_c23.mp4 and Surgeo_lap_appendectomy_l26.mp4 (git 227231e). Laparoscopy desktop builds: D:\SurgeoBuilds\SurgeoLap\Surgeo.exe and D:\SurgeoBuilds\SurgeoLapChole\Surgeo.exe (git 227231e). Round 13 deliverables unchanged (Surgeo_round13.zip, git 8a9c302). Nothing pushed to any remote.

## Round 17: the lining and the soft bodies give way, the cannulas show (2026-10-07)
Request: "still the tools are clipping through organs and organ walls like step 12-17".
* Found in c17 frame by frame: the clip applier's shaft hidden in the pink fold below the gall bladder's neck (102 to 110 s), the suction's shaft through it (192 to 196 s); shafts through the soft bodies (Hartmann's pouch grasper through the gall bladder: base 1,071 physics steps within 2 mm of a soft surface, appendectomy 338); the epigastric instruments through liver segment IV; the fundus grasper out of a cannula that showed only 5 mm in the gas (it seemed to come out of the lining).
* Fixes: the lining gives way to a shaft (OrganGive, at most 12 mm under it, at most 25 mm push; wall parts behind it within 3 cm move with it; written through WallDent.Extra); seams (an organ touching a pushed one moves with it, 2 to 6 mm); the ports' cannulas press the organs; the camera's line of sight puts organs aside (6 mm, last 15 % / 1 cm left out); capsule colliders on every shaft (LapInstrument.AddShaftCollider) so the soft bodies keep off; chole ports lower (epigastric -0.012, 1.07; midclavicular -0.071, 1.015; anterior axillary -0.116, 0.99: shafts in the liver offline 17 mm -> 0 mm); the mesoappendix lets go of the specimen in the bag (SheetAnchors.LetGoOf); the clearance field from the meshes as built (ScopeClearance.MeshOf); the cannulas go in until 18 mm shows in the gas (LapSurgeonBase.FitCannulaDepths, Trocar.Deeper, at most 3 cm more; -surgeo-lap-short-cannulas for the old 4 cm). Normals recompute of pushed vertices tried and reverted (black specks on the liver in c21).
* Probe (same build, new parts off -> on): soft surface 338 / 1,071 -> 0 / 0; lining pushed 0 -> 1,984 / 5,877, lining left in a shaft more than 1 mm 3 / 4 (most 1 mm); cannulas showing less than 10 mm in the gas (chole) 5,723 -> 0 (least 5 -> 15 mm); organs left in a shaft more than 1 mm about the same (230 / 172, most 7 / 5 mm).
* Videos: c23 (cholecystectomy, 227.9 s) and l26 (appendectomy, 185.9 s), git 227231e. Frame checks of steps 12 to 17: clip applier and suction pass in front of the pink fold; the fundus grasper comes out of a visible cannula. Pop-ins: c23 1 (hook smoke), l26 2 (scope in, sealer smoke).
* Tests: Core .NET 8 322/322; Unity EditMode 23/23, PlayMode 388 of 391 (3 skipped, 0 failed) on 227231e. Docs/Laparoscopy.md "Verified (7 October 2026): the lining and the soft bodies give way to the shafts, the cannulas show". Git ad39bd0 (PC and cloud).
* Frame time: mean 25.6 to 37.9 ms over the runs (run to run spread larger than the cost of the new parts); median 16.7 ms in most runs.

## Known limitations (round 17)
* A shaft more than 12 mm under the lining is not given room: appendectomy 1,280 steps (most 20 mm) in gaps between loops the lining's voxels closed, 6 to 9 cm from the tip across the lower midline (organs round it give way).
* Soft bodies are kept off the shafts only, not the jaws: a grasper's jaws sink a little into the tissue they hold (gall bladder, appendix). The cut appendix shows a dark lumen (about 134 to 138 s in l26).
* Organs left in a shaft spikes during the table tilt (appendectomy, most 7 mm); a few 0.3 to 0.9 s frames (insufflation blend about 90 ms in some).

## Round 16: the instruments keep out of the patient (2026-10-07)
Request: "the tools appear to weirdly pass through organs, and pop in and out of appearance, wtf?"
* Pop-ins (cause): InsertInto and Withdraw put the instrument through the port pivot while its tip was still outside, so it turned round in its port and its handle (a large grey shape) was in the patient for 0.6 to 0.8 s (c10: 9 times, l13: 2 times). Fix: instruments go in and out along their own axis (fixed rotation) and move between tray and port by a transit (up to the highest port site + 0.15 m, across, down); scalpel, Veress needle and scope the same. Probe: instrument in the gas outside its port 632 and 699 physics steps -> 0 and 0.
* Pass through organs: OrganGive (Runtime/Endoscopy) pushes the static organs off the shafts (12 directions, least push, a column along the push: full within 8 mm, fading over 30 mm; at most 45 mm; follows at 60/s, comes back at 4/s; 2 cm vertex cells, cached poses; the lining is left to WallDent). Tissue left in a shaft after the push (more than 1 mm): appendectomy 7 steps (most 2 mm), cholecystectomy 35 (most 5 mm). The paths go round tissue where they can (Core InstrumentPath: straight, retract-turn-advance, blocked, logged).
* Which side of the tissue (Core CavityGrid, ScopeClearance): surface voxels, inside of each closed organ by a flood from its own box, other voxels by the side of the nearest lining voxel (oriented from the lens). Gas 2.5 to 3.2 L in the player.
* Tool probe (-surgeo-lap-tool-check DIR): per physics step counts, CSV with the tissue part, organ give stats.
* Videos (pops counted frame by frame: grey change over 5 % of the field with the tissue still): c10 25 -> c17 2 (scope in, hook smoke), l13 6 -> l20 1 (scope in).
* Cost: mean frame 23.0 / 26.5 ms (old paths, no give) -> 30.6 / 35.4 ms; median 16.7 -> 33.4 ms. OrganGive CPU at most 0.2 ms in the long frames; the rest not located (maybe the RT structures of the pushed organs).
* Verified: l20 (git 00847e1) 17 steps 186.6 s, c17 19 steps 228.2 s. Tests: Core .NET 8 322/322; Unity EditMode 23/23, PlayMode 383 of 386 (3 skipped, 0 failed).
* Deliverables: C:\Users\jeffr\SurgeoTest\Surgeo_lap_appendectomy_l20.mp4 (186.0 s), Surgeo_lap_cholecystectomy_c17.mp4 (226.5 s). Docs/Laparoscopy.md "Verified (7 October 2026): the instruments keep out of the patient". PC script lap_final2.ps1 (BUNDLE TAG_A TAG_C).

## Known limitations (round 16)
* Shafts behind the lining are not pushed (appendectomy lower midline, about 20 mm of shaft; chole fundus grasper jaws under the diaphragm, about 10 mm). Soft bodies (gall bladder, ducts, appendix, soft ileum) are not pushed off a shaft.
* Frame time cost of OrganGive (median frame 16.7 -> 33.4 ms).
* Chole step 14 (about 163 to 168 s): the gall bladder is lumpy where the grasper holds it and a pale strip stretches to the clips (also in c15).
* Mesoappendix polygon edges; smoke is soft blobs; the bag is a plain cylinder.

## Round 15: no glitchy edges, no dark spots (2026-10-06 to 10-07)
Request: "is there a perfected video of this?" (answered: no), then "Yeah I'm more worried about glitchy polygons and dark spots".
* Lining edges (CavityLining): cut along a smooth line (SmoothClip: zero line of a keep value at the vertices, read between voxels, smoothed over the surface; ClipByValue), edge sunk 1 mm into the organ over 3 rings (EdgeSink), soft cover thins under moving bodies (SoftCoverMin), smooth move back from soft bodies (no stepped crease). Mesocolon the operation does not move is covered (LapCoveredSheet; it was a yellow plate). Free edge vertices with an inner angle under 70 degrees: chole 192 of 2,068 -> 41 of 3,384, triangles with 2+ free edges 317 -> 0; appendectomy 93 of 1,028 -> 44 of 2,028, 171 -> 0. Core tests (3 new).
* Dark recesses: scope volume with a neutral tone curve, mid tones lifted (LiftGammaGain 0.15), SSAO 0.3, vignette 0.12, +0.25 EV (EndoscopeSetup); tried first without a rebuild with -surgeo-volume-set. Real frames: dark (<24/255) at most 5.9 %, median 0.2 %. Videos, one frame per 5 s: chole 27.4 % (c7) -> 3.9 % (c10), appendectomy 12.7 % (l11) -> 4.2 % (l13); largest dark patch 22.5 -> 3.0 % and 10.8 -> 3.2 %.
* Chole glitches: duct and artery pieces and Calot's peritoneum follow the gall bladder whole and turn with it (SheetAnchors.Turn, a frame of three particles; no stretched strips or red rods); Calot's peritoneum hidden at step 14 as the scope turns to the bed; bed decal over body and fundus only. The gall bladder off its bed crumpled into a ribbon (c9, 163.5 to 166 s) when its rest hold was switched off: now SoftBodyRestSupport.FollowShape moves the held places with the body's best rigid fit (Core RigidFit, Mueller et al. 2016 rotation extraction, works for flat sets); it keeps its shape until the bag (c10 frames 150 to 168 s).
* Verified: appendectomy l13 (git 2c09568) all 17 steps 174.7 s, worst frame 317 ms; chole c10 (git bee43ef) all 19 steps 213.9 s, worst 434 ms, 5,976 particles bagged. Tests: Core .NET 8 318/318; Unity EditMode 23/23, PlayMode 377/380 (3 skipped, 0 failed). FollowShape test: Core carry of 44.7 mm, far half 43.1 mm and 0.6 mm out of shape (rest hold 1.5 mm and 8.5 mm, no hold 6.4 mm out of shape); Unity 35.8 mm and 1.3 mm (rest hold 0.0 mm, 3.7 mm).
* Deliverables: C:\Users\jeffr\SurgeoTest\Surgeo_lap_appendectomy_l13.mp4 (175.7 s), Surgeo_lap_cholecystectomy_c10.mp4 (214.4 s). Docs/Laparoscopy.md "Verified (7 October 2026)". Git dfe6377 (PC and cloud). PC script lap_one.ps1 (BUNDLE TAG CASE TITLE: build, steps, video, tests).

## Known limitations (round 15)
* Instruments are simple shapes; one passes close in front of the lens for a moment (large grey shape); smoke is soft blobs; the bag is a plain white cylinder.
* Appendectomy: the mesoappendix fat shows a few straight polygon edges where it meets the lining. Chole lining has 3 edges shared by more than two triangles.
* Too few small white wet highlights; scope entry lens close to the tissue for a moment; 3 to 5 "no clear pose" logs per run.

## Round 14: laparoscopy for any operation, two full operations (2026-10-06)
Request: "ok we need to continue working on this [round 13 message] focusing on doing laproscopic full surgeries that look real, right now they look pretty shity and un real and dont have full steps, insertion etc", and earlier "after this, we need to get the simulator so it can do any kind of laproscopic surgery simulation". The user pointed to the earlier instasurg project (C:\Users\jeffr\instasurg, C:\Users\jeffr\SofaUnityProject6; read only): its statistics of 27 real laparoscopic frames (tissue_real.json, a nephrectomy teaching video) are the look reference (statistics only; the frames are never delivered).
* Any laparoscopy: a LapCase (soft bodies, ports, table tilt, organ moves, prep, drape window, views, survey, surgeon) plus a LapSurgeonBase subclass and a LapProcedure subclass; everything else shared (BuildLaparoscopic; opening: skin incision, Veress with two clicks, insufflation, camera trocar with tenting, scope in and survey; working ports under vision; closing: ports out under vision, scope out, gas out, camera port out, skin closed and dressed). Docs/Laparoscopy.md.
* Laparoscopic appendectomy (17 steps) and laparoscopic cholecystectomy (19 steps) on the full body HDRP patient. Chole: gall bladder in a TissueBed on the liver (12 bands released neck to fundus), cystic duct as its own fine tube (one shared tube had sliver triangles; 10 scissor cuts left it whole), cystic artery, Calot's peritoneum (hooked, then it goes with the gall bladder), liver lift with the fundus, clips (Ligature.TieClip), bag.
* Look and anatomy fixes found with an offline view census (step pictures log the camera pose; the editor writes the lining as an OBJ; the BodyParts3D parts are drawn from that pose with each part's share): transverse mesocolon and colon taeniae over the gall bladder (tilt list; taeniae hidden), bare omental, gastric, colic and marginal vessels hidden, hepatoduodenal vessels and ducts under the lining (LapCovered), the pale cord on the mesentery was the bare appendicular artery (goes with the soft mesoappendix), a hole above the ascending colon showed the wall's muscles (CavityLining bridges closed gaps: OrganContact 4.5 mm, BridgeReach 20 mm; lining borders more than 5 mm from organs 866 -> 483; Core test).
* Scope: lens at least 25 mm past the pivot (it had gone into the wall), line of sight against static surfaces only, shaft tried round the target line at 30/20/10 degrees, the clear pose nearest the wanted distance taken (Calot view 127 -> 66 mm), smooth moves, a log when no clear pose exists.
* Performance: the insufflation blend ran 13 to 17 times per slow frame (90 ms each): MeshBlend defers in physics steps and blends only moving vertices (PlayMode test); FrameCost probe in the long frame log. Appendectomy 232 -> 176 s, worst frame 1,768 -> 884 ms; chole 273 -> 215 s, worst 2,335 -> 767 ms.
* Verified (final builds l11/c7, git 3aa0bb9): all 17 and 19 steps; loops 224 to 236 particles to 1.6 mm; appendix 2 pieces, 3,720 particles bagged; chole clips 36 / 89 to 117 particles, duct 3 pieces, 5,673 particles bagged. Real frame scoring of 11 step pictures: 5 to 9 of 8 or 9 criteria in band; too few small white wet highlights (0.00 to 0.10 % vs 0.17 % median), dark chole frames. Videos: appendectomy 175.7 s, 17 step captions; cholecystectomy 214.8 s, 19 step captions; frames checked every 10 to 15 s. Tests: Core .NET 8 313/313; Unity EditMode 23/23, PlayMode 371/374 (3 skipped, 0 failed).
* Deliverables: C:\Users\jeffr\SurgeoTest\Surgeo_lap_appendectomy_l11.mp4, Surgeo_lap_cholecystectomy_c7.mp4, Surgeo_lap_appendectomy_steps.jpg, Surgeo_lap_cholecystectomy_steps.jpg. PC scripts: lap_case.ps1, lap_chain.ps1 (BUNDLE TAG_A TAG_C [tests]), lap_final.ps1, lap_restart.ps1, lap_video.ps1. Offline view tools in the cloud session (/home/claude/lapgeo: proto Census, census/steps.py, holes.py, border_wall.py, los.py, pose.py); Tools/LapScore/lapscore.py in the repo.

## Known limitations (round 14)
* Instrument paths are scripted (the tissue they act on is simulated); the camera assistant is a pose search: 3 to 5 "no clear pose" logs per run (survey, port and tilt views); at scope entry the lens is close to the tissue for a moment.
* Look: chole step pictures darker than the darkest real frame; too few small white wet highlights; saturation a little high; instruments are simple shapes; the gall bladder is the small BodyParts3D one (pale).
* BodyParts3D has no omentum and no fat round the hepatoduodenal ligament or colon vessels; the lining stands in for the peritoneum; small pale lining fins where organs meet near the wall.
* A few frames per run still take 0.4 to 0.9 s; the measured parts explain only a few ms of them.
* The look reference is a nephrectomy video, not these two operations.

## Next steps (after round 14)
1. Wet highlights and brightness to the real frame bands (specular, exposure per view).
2. Real instrument shapes (Maryland grasper, hook, clip applier, scissors, bag) and a camera assistant that keeps the target centred like a person.
3. A third operation from the same parts (for example a laparoscopic inguinal hernia or a nephrectomy, which matches the reference video).
4. Find the remaining 0.4 to 0.9 s frames.
5. Surgeon review of the two videos.

## Round 13: blades push the tissue, blood lands, gaps filled (2026-10-03)
Request: "ok yeah we need to get the skin so its actually moved by the tools, also there should be way more blood no? ... also there seems to be empty space between the organs? ... find a real picture of the surgery and compare, and we need this to be general so it could work for any surgery", then "ok yeah we gotta do A and then 3 and 4" and "fopcus on A 3 and 4, ill have another agent work on laproscopic". Real photos compared (Wikimedia Commons: Blinddarm-01.jpg by Ralf Roletschek, GFDL 1.2; an appendix surgery close up by Amitabha Gupta, CC BY 4.0).
* A, retraction by the blades (contact plus spread): WoundBladeContact (one sided plane contacts, AttachmentMode.PlaneContact, solved after all other attachments; face plane 0.5 mm in front of the steel, ends, BladeInside 1.5 mm for a closed cut, BladeEndReach 1.5 mm past the ends) and WoundSpread (attachments whose targets follow the blade: LayeredTissueModel.WoundSpreadField, a lens along the incision, 1 within 12 mm, linear to 0 at the incision ends, 1 - d/45 mm across; nothing moves before the face reaches the wall; OpenLead 3 mm under the lower edge, OpenRamp 3 mm). Contact alone crushes the tissue in this XPBD solver (evidence test, explicit). Skin incision through the skin into the fat (CutLevelLimit, SkinCutLevel 2). The wall ignores the plate colliders (SoftBodyObject.IgnoredColliders). ScriptedSurgeon.BladeDrivenRetraction (on; off = the round 12 grips). Key fix: the instrument paths place instruments after the physics step, so the blades' contacts and spreads now look one step ahead (BladeLookAhead): clipping at the blade ends 14 -> 8 (EndReach) -> 0.
* 3, blood on surfaces: BloodFilm.Drips (Core) and TissueBleeding.TakeDrops: drops from the underside of a wall cut through fall (onto bleeding tissue in the way, the appendix serosa now carries a film; else the first operative field collider: a glossy pool); drops from the skin band edge run downhill to the drape and soak in (dark maroon stains at the window edge); drops from cuts that do not go through stay in the wound. BloodStainField (Core: join within 4 mm, area per unit, cloth wicks and dries), BloodStains (Runtime), BloodStainDecals (HDRP decal projectors, splat atlases made in code: pool, drape, gauze; thin boxes; a pool hidden while a soft body lies over it; shaders warmed up). Gauze swab (Swab; TissueBleeding.TakeNear, BloodFilm.Take): blots the incision in three dabs (18 units) and is laid on the drape beside the window. More blood: BleedRate 0.22 (was 0.15), WallHold 0.3 (0.18), instruments 0.3 (0.12).
* 4, gaps filled: GapFill (Core: exact distance transform, closing, small pieces, surface nets) and BuildGapFill: closing of the parts near the field with a 7 mm ball, minus the parts, the wall slab, the operative sweep (+3 mm) and 4 mm round the soft bodies; 6,662 voxels of 2.5 mm (104 cm3), 15,264 triangles with the fat look, a field collider, not an appendix contact surface.
* Verified (final build r27): all 8 steps (completed at 56.7 s; the blot adds 6.3 s); every clipping probe count 0; wound faces 22.5/22.5 mm, wound median 45 mm; frame time 67.1 and 67.2 s real time, mean 33.7 and 35.6 ms (frames paced at 30 per second on the PC this day, median 33.4 ms; same session the old grips gave 36.5 to 40.7 ms). Tests: Core .NET 8 299/299 (new: blade contact and spread, wound spread field, cut level limit, drips, normals, stains, take, gap fill); Unity EditMode 16/16, PlayMode 349/352 (3 skipped, 0 failed).
* Docs: FullBodySurgery.md "Retraction by the blades", Blood (where it goes, the gauze), "Tissue between the organs", Verification "Retraction by the blades (3 October 2026)" and "Blood where it lands, the gauze, the tissue between the organs (3 October 2026)", Limits; README.

## Known limitations (round 13)
* The spread is a prescribed field (lens, linear across), not the tissue's own mechanics; held hard (no slip, no tearing).
* The gap fill is a static shape, not an anatomical omentum: it does not move when the ileum is pushed and has no vessels; a dark space stays where the instruments work (the operative sweep).
* Stains stay where they land; drops fall straight down (no splash); the ileum has no film (drops go through it to the static parts); decals paint whatever lies in their thin box. The gauze is a flat folded pad, not a crumpled lap sponge.
* Instruments are still boxes and cylinders.

## Next steps (after round 13)
1. Laparoscopic surgery (another agent).
2. Real instrument shapes; a crumpled lap sponge; hands or gloves with blood.
3. The ileum and the fill moving together (fill as a soft layer); omentum as a draped sheet.
4. Surgeon review of the look against operation video.

## Round 12: realism pass (2026-10-03)
Request: "why does the skin move on its own? also the organs look to shiny, how can we make it all look more realistic?" (answered: invisible grips opened the cut before the blades, closed it while the blades were out, blades 3 mm inside the edges; HDRP clear coat fixed at smoothness 0.9 at strength 0.6 to 0.9 on organs, 0.12 on skin made glitter), then "Ok do a" (look first: shine, skin, drape, light; then motion).
* Shine: no clear coat on any tissue material (HDRP coat is a fixed 0.9 smooth layer); new SurgeoSurface.hlsl in Surgeo/TissueHDRP: wet film patches (smoothness 0.86, about 2 mm, 70 % of the look's wetness, at most 90 %; blood, fluid, eye all over) with 20 micrometre ripples; base smoothness 0.12 lower (HdrpMaterials.SurfaceFor). Bump from analytic noise gradients through screen derivatives of the rest position, faded under about two pixels; gradients checked against finite differences (0 of 3000 points over 1 %).
* Skin: pores (40 micrometres), two crossing families of furrows (12 micrometres), colour variation; iodine prep (linear 0.62, 0.27, 0.09) within 15 cm of the incision on the wall and the static skin (Tissue_SkinPrepped, _SurgeoPrepArea), so no seam at the wall's rim.
* Drape: fenestrated sheet from the feet to an anaesthesia screen 36 cm towards the head, window 60 x 90 mm (whole 1 cm cells, inside the skin patch), a flat folded edge (4 mm wide). Replaces the lower body drape.
* Light (OperatingRoomBuilder.Build surgicalField): main lamp 12 cd almost overhead, fill 5 cd, spot 28/30 degrees, HDRP inner cone 35/30 % (HDRP ignores Light.innerSpotAngle), lamp radius 0.25 m; ceiling and panels 0.6; field volume EV100 0.5 (was -1.91), sky -0.8 EV. Blood colour 0.36, 0.03, 0.04 (HdrpMaterials.BloodColor; 0.44 looked like jelly under the lamps).
* Motion (ScriptedSurgeon): blades come down over the cut back to back and go into it while the skin edges open in front of their lower ends; edges and blades go out together, each blade following its edge (RetractorContact 2.5 mm inside the skin edge mean, DeepContact 4.5 mm for deeper layers); blades stay in for the wall split (skin held at 12 mm); skin comes back to 5 mm with the blades, blades go down while the deep edges open, all out to 18 mm + DeepContact. RetractorFlat 14 mm. Blade steel 2 mm (= collider).
* Tuning without rebuilds: -surgeo-light-set (name with underscores), -surgeo-exposure, -surgeo-sky-exposure, -surgeo-material-set "Mat:_Prop=a/b/c/d|...;..." (SurgeoLookOverrides). PC scripts: look.ps1 (BUNDLE|none|nobuild TAG variants "suffix=ARG^ARG"), look_video.ps1, make_ass3.py, views.ps1.
* Verified (final build r16): every clipping probe count 0 (round 11: 1 wall particle in a vein); wall split through 60 of 61 points (54 before); all 8 steps; white highlight spots on the skin 0 per step picture (81 to 256 before); highlight spots around the wound steps 3 to 6: 1 to 5 (51 to 88 before); mean frame without probe 30.3, 31.3, 31.9 ms (round 11: 29.0 to 31.9). Retractor contact was the clipping lever: 2.5 mm for all edges gave 167 to 281 points, deep 3.5 gave 108 to 144, deep 4.5/5.0/5.5 gave 0 from step 3; skin 3.0 gave 80; RetractorFlat 12 mm left 3 points at step 2, 14 mm 0 (13 and 15 gave 175 and 140: the zero holds for this scripted run).
* Tests: Unity EditMode 16/16 (4 new in TissueLookTests), PlayMode 327/329 (2 skipped, 0 failed). Core unchanged (281/281 in round 11).
* Deliverables: C:\Users\jeffr\SurgeoTest\Surgeo_round12.zip (git d967dfe), video C:\Users\jeffr\SurgeoTest\Surgeo_round12.mp4 (60 s, captions), C:\Users\jeffr\SurgeoTest\Surgeo_round12_before_after.png, build C:\Users\jeffr\SurgeoTest\SurgeoFullBody\Surgeo.exe. Docs: FullBodySurgery.md "The look of the operating field" and "Realism pass (3 October 2026)", RayTracingHDRP.md, Rendering.md, README.

## Known limitations (round 12)
* Instruments are still plain boxes and cylinders (the most artificial part of the picture now).
* The retractor grips are still an attachment field that moves the edge in front of each blade; the blades now touch the edges they move, but the field, not contact forces, moves the tissue. The zero clipping count holds for the scripted path.
* Skin detail and the wet film are procedural noise, tuned by eye; the room is dim because the exposure is set for the lit field.

## Next steps (after round 12)
1. Real instrument shapes (Langenbeck blade with a curved lip and a ribbed handle, Deaver curve, Babcock jaws, scalpel handle) instead of boxes and cylinders.
2. Retraction by contact forces of the blades instead of the attachment field (the field now follows the blades and touches the edges).
3. Blood that drips from the wall lands on the bowel and static parts below.
4. Surgeon review of the look (skin, iodine, wet film, light) against real operation video.

## Round 11: drawn bleeding (2026-10-02)
Request: "can we make it look bloody? also, will all this carry over to any surgery?" (answered: option A painted blood vs option B flowing fluid; the general parts carry over, the per operation setup does not), then "option a but yeah its gotta look real".
* BloodFilm (Core): blood amount per particle on the drawn surface (about mm of film); sources (cut wall particles) bleed then ooze (fade 12 s to 0.2); excess above a per particle hold runs to lower neighbours, shared by slope cubed (streaks); wet blood spreads on the flat; low points of an open edge drip above a limit; blood is only made by sources and only lost by drips. Topology build is linear (no global sort).
* TissueBleeding (Runtime) on the abdominal wall and the appendix: sources from the renderer's drawn wound wall triangles, layer shares (muscle 1, skin 0.8, mucosa 0.6, fat 0.4, bowel serosa 0.4, fascia 0.1), rest shape variation (4 mm patches, 4 % small vessels x5); wall coat 0.18 and skin coat 0.15 in 3 mm patches (0.3 to 1.7x); blood on the skin only within 3 mm of the wound (runs across the large skin triangles showed straight edges); none in the appendix lumen or under the wall. Writes vertex colours (r = 1 - amount/2, signature g,b,a = 128,64,191).
* Shader (Surgeo/TissueHDRP, SurgeoBlood.hlsl, properties at the end of UnityPerMaterial in SurgeoTissueLitProperties.hlsl): absorb (0.8,16,18 per unit) plus scatter (1 - exp(-6 x amount)) colour, darker pools, smoothness 0.86 to 0.92, pools flatten the normal, metal turns dielectric, less SSS, rest frame noise (4.5 and 1.5 mm), raster edge relief. All passes incl. ray tracing. HdrpMaterials.ResetBloodLook writes the shader defaults into materials.
* InstrumentBlood: scalpel blade, forceps jaws, retractor blades on the same steel with the tissue shader; blood band from the tip back to where they came within 3 mm (retractors 5.5 mm) of wet tissue; film 0.12. The band is mapped in object space (a Unity cube's lightmap UV1 read as a rest frame broke it in build 3).
* Tuning without rebuilds: -surgeo-blood-set (TissueBleeding fields), -surgeo-instrument-blood-set, -surgeo-blood-look (Color=r:g:b sRGB, Absorb=r:g:b:scatter, Smoothness, Bump, EdgeNoise, Noise, Cover). Shader changes cost about 30 min of variant compiling per build.
* Verified: five builds looked at step picture by step picture (Docs/FullBodySurgery.md "Blood (2 October 2026)" lists what was seen and changed). Final run: wall 681 bleeding points, 241 units on it, 974 bled, 732 dripped; appendix 320 points, 126 units; scalpel 18 mm, forceps jaw 9 mm, Langenbeck blades 17 and 19 to 25 mm. Blood step 0.3 to 0.55 ms per body per frame. Clipping probe unchanged in all builds (all 0, 1 wall particle in the static vein). Frame time without probe 29.0, 31.9, 30.3 ms mean (round 10: 28.7 to 29.7); one run 33.3 ms with a 33.3 ms median (frame pacing on the PC).
* Tests: Core .NET 8 281/281 (9 new blood film tests); Unity EditMode 12/12, PlayMode 327/329 (2 skipped, 0 failed; 2 new blood runtime tests).

## Round 11b: DLSS 5 on the HDRP build (2026-10-02)
Request: "the dlss5 was just an overlay, with dlss autopilot, why cant we do it that way again?", then "yeah try a then b i guess and give me a video".
* Route A (feeder overlay, as in September, in copy SurgeoFullBody_D5A): fails on Direct3D 12. With the build's DLSS 3.7.20 the feature create crashed; with DLSS 310.9.1 the feeder found depth and motion vectors and created the DLAA feature, but every evaluate command list failed to close (E_INVALIDARG) and the feeder stopped. The first A run hung on exit (Surgeo.exe from SurgeoFullBody_D5A, pid 134512); the agent was not allowed to end it, the user was asked to.
* Route B (OptiScaler DLSS-NR 0.2.0, copy SurgeoFullBody_D5B, exe renamed SurgeoB.exe so the installer runs while another Surgeo.exe is open): works ("DLSS-NR reached through the game's DLSS input"). Recorded from the back buffer with the new -surgeo-record-screen (desktop duplication was refused at the time). Warmer picture (red +3 to 6, blue -3 to 6 of 255, mean difference 4.6 to 5.4). Frame time hidden window 1920x1080 DLSS Quality: 30.0 ms without, 31.4 ms with (frames paced at 30 per s).
* Videos: C:\Users\jeffr\SurgeoTest\Surgeo_DLSS5_routeB.mp4 and Surgeo_DLSS5_compare.mp4. Docs: FullBodySurgery.md "DLSS 5 on the HDRP build". Git 90ca744.
* Stronger settings (2026-10-03, request "i cant barelt see the dlss5, is it high enough?" then "ok do it"): defaults are strength 1.0, intensity 1.0. Mean difference to no DLSS 5: defaults 4.6 to 5.4 of 255; strength 1.5 + intensity 1.5: 7.8 to 8.6; strength 2.0 + intensity 1.5 + skin 1.0: 8.1 to 9.7; strength 3.0 + intensity/tone/structure/skin 2: 17.8 to 24.6 (clearly visible, reads as a strong warm colour grade, little new detail). Test view (DebugView=3) shows the model changes the whole frame. Videos Surgeo_DLSS5_strength15/20/30.mp4 and Surgeo_DLSS5_testview.mp4; copy's OptiScaler.ini back on defaults. Git 1370c2d.

## Known limitations (round 11)
* Drawing model, not fluid dynamics: no inertia, surface tension, clotting, suction or swabs. Blood that drips off the bottom of the wall is gone (not drawn on the bowel); static anatomy and the ileum do not bleed or carry blood. Colours and rates chosen by eye, not measured.
* The deep fat walls stay mostly yellow (thin coat); the instrument film is a band from the tip, not a smear pattern.

## Next steps (after round 11)
1. Blood that drips from the wall lands on the bowel and static parts below (decals or a film on static meshes).
2. Static vessels inside the wall moving with it; the ileum colliding with static anatomy.
3. Divide the mesoappendix and appendicular artery as operation steps.
4. Real time cutting: volumetric cut on a worker thread without per step allocations.
5. Ray tracing cost; graded isosurface stuffing for thin organ parts; surgeon review of the look.

## Round 10: clipping solved and measured (2026-10-01 to 10-02)
Request: "wtf there is still clipping everywhere, the removed organ clips, the tools, clip through the wound, wtf, we need to get this solved", then "can you loop on this tll about 4am to get it good?".
* ClippingProbe in the build (-surgeo-clip-check DIR): every 0.25 s it counts instrument points (1.5 mm apart) inside static anatomy, the wall, the appendix, the ileum and other instruments; tissue particles inside instruments; appendix particles inside the wall or static anatomy; ileum particles in static anatomy and in its own mesentery. It logs where the points lie (wound frame, layer, tetrahedron stretch) and the instrument pose. -surgeo-surgeon-set Name=value sets surgeon fields for experiments without a rebuild.
* Final run (git a79f824, packed field): every count 0, except 1 wall particle inside the right superficial epigastric vein (a static vessel that runs in the wall). Before the round (round 9 paths, no instrument colliders, no contact): 1,087 points in static anatomy, 2,074 in the wall, 604 instrument in instrument, 2,100 appendix particles in static anatomy, 503 appendix particles in the wall.
* Causes and fixes: the wall split did not go through while the skin was held open (the edge columns' surface turns sideways; LayeredTissueModel now measures the depth along both edges' normals, and the surgeon lets the skin come back over the line for the split: 54 of 61 points through); a deep grip under held skin moved the edges by half (RetractionField in the rest shape); blades below the sloped skin cut (SkinBladeDepth 0.3 mm); scalpel handle offset into a blade and the forceps (edge leads, pivot at the skin, back through the cut, out on its way in); instruments turning in the air through the forceps rings (safe height plus their reach, down their own lines); Deaver blade inside the ileum (larger held block); static parts in the operative sweep (packing moved 31 parts, the mesentery 25 mm).
* Performance: Burst collision shape grid when a body has 64 or more shapes; contact rejects far triangles before transforms and adds the triangles a particle can reach in the step; ScriptedSurgeon.MaxFrameTime 100 ms (Time.maximumDeltaTime). Timing (1280 x 720, RT on, no probe): 61.3 to 63.9 s real time for 62 s of operation, mean frame 28.7 to 29.7 ms, worst 122 to 275 ms. Runs vary about 10 % with other programs on the PC.
* Tests: Unity EditMode 12/12, PlayMode 316/318 (2 skipped, 0 failed); Core .NET 8 272/272. Four Runtime tests had never run in Unity and failed at first (test sheets fell through: no speed limit; sweep test points on voxel faces); fixed.
* Deliverables: C:\Users\jeffr\SurgeoTest\Surgeo_round10.zip (git a79f824), video C:\Users\jeffr\SurgeoTest\Surgeo_round10.mp4 (62 s, captions), build C:\Users\jeffr\SurgeoTest\SurgeoFullBody\Surgeo.exe. PC scripts: clipmulti.ps1 (one build, several -surgeon-set variants with the probe), clipfinal.ps1 (sweep, packed rebuild, probe, timing, video), cliptime3.ps1, cliptests.ps1. Nothing pushed.

## Known limitations (round 10)
* Packing holds for the recorded scripted run; instruments moved by the hands can still pass through static anatomy.
* The ileum does not collide with static anatomy; the mesentery is pushed 25 mm (would need 43 mm), 107 of its vertices stay in the recorded space.
* Static vessels inside the wall do not move with it (1 particle). The mesoappendix and appendicular artery are pushed away from the appendix (18.0 and 13.5 mm) instead of being divided.
* With MaxFrameTime the simulation runs slower than real time in heavy moments (up to 86 s for the 62 s run when the PC was loaded).

## Next steps (after round 10)
1. Static vessels inside the wall moving with it (skin them to the layered wall), and the ileum colliding with static anatomy like the appendix.
2. Divide the mesoappendix and appendicular artery as steps of the operation instead of packing them away.
3. Real time cutting: volumetric cut on a worker thread without per step allocations.
4. Ray tracing cost (about 14 ms at 1600 x 900): fewer RT effects at higher resolutions, or RT culling of hidden static parts.
5. Graded isosurface stuffing for thin organ parts (liver margin); wall shader and bleeding; surgeon review.

## Round 9: everything together, PC ray tracing (2026-10-01)
Request: "i want to integrate all of it together, so that cut, the soft body physics, and skin, and the full body that we had, and also rtx ray tracing dlss5 graphics". User choices: HDRP PC version (Quest stays URP); this agent took over the PC project from Codex. Later: "so i see a tun of clipping issues, with the instruments and stuff".
* Full body appendectomy now uses the new tissue models: layered abdominal wall on the skin window (skin, fat, fascia, muscle; per column thickness 12.6 to 30.3 mm measured to the back of the external oblique; AllowThroughCut), hollow appendix wall (swept along the BodyParts3D centre line), right kidney and liver segment as cuttable volumetric organs, ileum as volume soft bodies. All 8 steps recognised in every run.
* PC rendering: HDRP 17.0.4 on Direct3D 12, ray traced reflections, GI, AO and soft shadows, diffusion profiles per tissue family, NVIDIA DLSS (Unity's HDRP integration, not DLSS 5). Surgeo/TissueHDRP = HDRP Lit with the rest frame triplanar mapping. Docs/RayTracingHDRP.md.
* Fixes found in the full body runs: lights white (HDRP default intensities; SurgeoHdrpLight keeps them); 0.1 to 1.3 s hitch on every wall cut (rest support sorted neighbours quadratically); 7 to 11 s hitch at the start (uncut organs rebuilt; now ResetUncut); rest normals lost on mm triangles (Vector3.normalized threshold); stripes on the flank (HDRP passes UV2/UV3 as 2D and Lit set UV1 to zero, so the rest frame z was lost; the Surgeo shader now reads z from UV1 and keeps it); hollow organ strokes (held back step stays in the stroke; division test follows the surgeon's extra strokes); runtime division test now simulates without a camera.
* Instruments: retractor handles at 45 degrees, instruments rise 10 cm before going home, the appendix is carried 16 cm high to the dish.

## Verified round 9
* Final build (HDRP, D3D12, 360 MB, 0 errors, 0 warnings). Scripted run: all 8 steps at 4.7, 14.8, 28.7, 34.3, 39.9 and 43.6 s; the free appendix piece (84 % of the particles) ends in the kidney dish 507 mm away. Flank stripes gone (checked by picture).
* Frame time (1600 x 900, RTX 4090): ray tracing on with 2 shadow samples, mean 27.6 ms (median 25.0 ms); off, mean 13.3 ms. Profiling build: GPU median 21.1 ms with ray tracing; ray traced shadows at 4 samples cost about 8 ms. Slowest wall cut call about 24 ms (was up to 1.3 s).
* Tests: Unity EditMode 12/12, PlayMode 309/311 (2 skipped, 0 failed); Core .NET 8 269/269. Hollow organ grid: 310 of 315 single strokes divide the tube; 315 of 315 with up to two more strokes 1 mm away.
* Deliverable: C:\Users\jeffr\SurgeoTest\Surgeo_round9.zip (git c2cd9f7, branch integrate, PC and cloud the same). Nothing pushed.

## Known limitations (round 9)
* Ray tracing costs about 14 ms per frame at 1600 x 900; DLSS did not change it at this size.
* DLSS here is Unity's HDRP DLSS, not the DLSS 5 Autopilot route (that stays with the URP build).

## Round 8b: IL2CPP measured (2026-09-30)
Request: "ok do 1" (install IL2CPP, rebuild, measure). The IL2CPP module was installed into a copy of the editor: C:\Users\jeffr\SurgeoTest\Unity6000.0.80f1_il2cpp (7.3 GB; the user's own Unity install is unchanged). Build flag -surgeo-il2cpp.
* Result: no clear gain. Blade step mean (269 steps): Mono 10.86 and 11.39 ms; IL2CPP Release 9.11 and 11.79 ms; IL2CPP Master 11.43 ms. Run to run spread (up to 29 %) is larger than the backend difference.

## Round 8: organ cutting limits removed (2026-09-30)
* Solid organs (VolumetricOrganModel): isosurface stuffing (Labelle and Shewchuk 2007, doi 10.1145/1276377.1276448) at 6 mm (kidney) / 8 mm (liver); virtual node algorithm (Molino et al. 2004, doi 10.1145/1015706.1015734; Sifakis et al. 2007, doi 10.2312/SCA/SCA07/073-080) with longest edge refinement (Rivara 1984, doi 10.1002/nme.1620200412). Cuts stop inside, deepen, meet, cross, pass the organ twice (hilum).
* Hollow organs: incision record repairs 5 in 2,086 random stepped strokes (was 124 in 595); moved columns keep volume (largest drift 0.06 %).
* Tissue values: Kidney preset E 14.7 kPa (Rouviere 2011, doi 10.1002/jmri.22670); bowel wall 2.2 mm (Willekens 2014, doi 10.1371/journal.pone.0096476); liver MRE note (Obrzut 2019, doi 10.20452/pamw.4456).
* Verified: Core 234/234; EditMode 10/10, PlayMode 264/264; organ cutting lab all 8 steps, model valid throughout.

## Round 7: organ cutting (2026-09-29)
* Hollow organs as a shell on the layered tissue model; solid organs as a surface with internal links (Lee, Kim, Choi et al. 2022, doi 10.32604/iasc.2022.020674). Labs for both. Core 221/221, PlayMode 251/251.

## Round 6: layered tissue cutting prototype (2026-09-24)
* LayeredTissueModel (prisms, 3 tets each, per layer materials; skin 2.5 mm, fat 18 mm, fascia 1 mm, muscle 10 mm, illustrative), exact incision path with refinement, depth limited splitting, wound walls, retraction, parallel constraint solve, lab scene, video recording flag. Core 182/182, PlayMode 212/212.

## Round 5 (2026-09-23)
* Full body appendectomy scene: all 2,234 BodyParts3D parts, simplified open appendectomy, 8 steps recognised from the simulation. DLSS 5 preview in Docs/FullBodySurgery.md (URP build).
* Tissue cutting evaluation (Docs/TissueCuttingEvaluation.md, project doc claude/surgeo-cutting-evaluation.md).

## Round 4 and earlier (short)
* Round 4: BodyPartCatalog (2,234 parts), 24 tissue looks, part browser, anatomy overview scene.
* Round 3: URP pipeline assets, Surgeo/Tissue shader, operating room lighting, DLSS 5 ready desktop build (D3D11), player automation.

## Known limitations (general)
* Shading and textures are artistic, not validated against photos or measured tissue optics.
* No lung parenchyma in BP3D (only bronchial trees). Liver is 9 hepatovenous segments + caudate lobe.
* Licence mismatch in the source: README says CC BY 4.0, OBJ headers say CC BY-SA 2.1 JP.

## Data
BodyParts3D, (c) The Database Center for Life Science, CC Attribution 4.0 International.
