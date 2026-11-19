# Shared instrument contact engine — candidate

The installed PC project is preserved. This implementation is a candidate, and is not a released correction for the entire platform. A complete procedure must pass its contact audit and workflow replay before promotion.

## Implemented foundation

One instrument contact world supplies current world-space tissue queries. Volumetric tissue uses the rendered outer and wound triangles and their particle bindings. A query must not rebuild the cut worker's source topology. Static readable anatomy uses its actual mesh, with reusable BVH refits.

Port instruments resolve complete shaft and jaw motion, including fast insertion, rotation and closure, to an accepted pose. The accepted pose drives visual geometry and actions. A held body couples to its jaws before physics; strict checks after physics and before rendering remain enabled. A declared cutting edge permits only bounded working contact against a compatible cuttable body. A shaft remains solid.

Rigid instruments have a reusable adapter. A guard runs before ordinary interaction callbacks, after the soft-body solver, and before rendering. A fault suppresses the visual and interaction, rather than showing an instrument passing through tissue. A declared active scalpel blade is treated separately from its handle.

Invalid tool numbers, unreadable meshes, singular anatomy transforms, invalid bindings, nonfinite vertices and missing solid tool geometry cannot silently become pass-through geometry. Unsupported recipe capabilities are rejected during preparation.

Curved hollow tubes share a tapered mesh generator, complete tissue texture coordinates, and clip compression that follows the same local frame. Flexible connectors keep their attachments until legitimate division. Material copies limit the wet-film override that caused excessively metallic highlights.

## Validation and current blocker

The focused contact suite covers shafts, jaws, fast movement, rotational arcs, moving anatomy, overlapping spawns, mirrored solids, wound cavities, invalid geometry and real grasp traction. Receipts must name the exact source/build and distinguish unit tests from scene replays and visual inspection.

The full cholecystectomy candidate currently fails its required procedure replay. Recent checks have exposed inaccessible grasp/exposure positions, including the neck grasp after fundus retraction. Consult the newest player receipt for the exact current stop, rather than an older receipt. Its authored connection points and current port/exposure arrangement do not yet provide validated access for the full workflow. Keep this failure visible. Do not disable organ contact, increase action distance to trigger remote releases, or remove unreleased attachments to advance the replay. Bind procedural relations to reachable live surfaces and validate exposure and support geometry before declaring the case complete.

Either grasper jaw can initiate real nearby-particle contact; the scissors contact probe remains attached to its declared swept blade. Grasp approach search and motion now use the same outside-surface tip target. Tracking loss hides the tool, and reacquisition must resolve a safe pose before showing it. A conservative envelope can accept a complete free-space motion in one query; motions near anatomy retain path sampling and boundary bisection. The engine evidence fingerprint includes platform build adapters as well as runtime physics and rendering.

Main-thread contact query cost remains a release blocker. Live-surface refits, containment tests and repeated blocked motions need profiling and optimization. Hidden validation-player timings and audit overhead are not production frame-rate measurements. The curved tube generator improves geometry but does not establish surgical visual realism or calibrated vessel mechanics.

The opt-in player audit samples final tool poses after all motion and mesh updates. A run with instruments and no samples fails. Audit overhead and fixed-rate recordings are excluded from production FPS claims.

## Release gates

1. Compile and run focused contact tests, the editor tests, and the affected physics/cutting regressions.
2. Visit all registered scenes, inspect final poses, and replay the existing laparoscopic demos.
3. Complete the 19-stage procedure through actual contact, without any replay collision exemption.
4. Inspect the recorded endoscope output and tube/clip geometry.
5. Measure uncapped frame times and contact/physics/cut/render costs on the target hardware.
6. Verify preserved original files and source fingerprints. Promote only the owned platform additions after every required gate passes.

Shared engine changes invalidate evidence for every affected demo, including legacy scenes. Keep prior accepted source, builds, receipts and media as history. Display untested or unsupported mechanics truthfully.

## Further platform work

Add validated generic mechanics for layered contact pressure, grip and slip, hollow walls, fluids, energy effects, suturing and retrieval. Store tissue and tool parameters in data. Compile requested procedures against those supported mechanics and check anatomical relationships, instrument reachability, protected structures and prerequisites. New requested mechanics require implementation and validation; a powerful GPU does not supply missing physics or clinical knowledge.

Expert surgical review and hardware testing remain separate from software regression results. No current prototype establishes clinical correctness for every possible surgery.
