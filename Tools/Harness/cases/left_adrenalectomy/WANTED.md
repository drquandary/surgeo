# WANTED: code or rule changes this case would like (none made; JSON only)

Case: left transperitoneal adrenalectomy. `case_check.py left_adrenalectomy --clean` passes; `--patient s1233` also passes
(no refusal); without `--clean` it fails by design (old path, soft-body names), as expected for a clean-path case.

1. Sheet far-side part for attachments with no atlas mesh. A sheet needs `Parts` (the far side). The atlas has no Gerota
   fascia, splenorenal ligament or adrenal peritoneal reflection. Workaround: the kidney FJ3145 stands in as far side for
   both sheets. Wanted: a sheet that is "between structure A and structure B" (Of + OtherOf a structure of the case, or a
   Parts-free sheet spanning the gap to the nearest bed part), so no fake part is chosen.
2. Sheet far side that is large costs the fine lattice. The diaphragm FJ3131 as far side gave 76.7 million fine cells
   (limit 40). Wanted: the fine lattice sized by the sheet's band around its Of structure, not by the whole far-side part's
   bounding box (case_check's lattice() and the builder both use the whole box).
3. Vessel junction with a non-case part. The suprarenal vein drains into the left renal vein (FJ3478) and the artery comes
   from the aorta; neither is a structure. Workaround: renal vein in Bed; anatomy `FromNear` names the part by Body text
   ("Left renal vein", "Abdominal aorta"). Wanted: a tube end (`RootAt` / `EndAt` on the far end) pinned to a catalog part
   as a free-root anchor, to be clipped against, not just a Bed part.
4. Multi-segment vessels. Left renal vein is two parts (FJ3477 and FJ3478), the renal artery has trunk plus about 10
   branches (FJ3476, 3458-3463, 3473-3475). A single `Parts` tube takes one part; chaining several parts into one tube
   is not available (kidney/renal-hilum work for a nephrectomy needs it, which is why this case is an adrenalectomy).
5. Verb: `retract` has no structure and no "hold by fat, not by the organ". The adrenal is friable and is lifted by its
   periadrenal fat; here `grasp` is on the gland itself (Share 0.3). Wanted: a grasp mode "by the sheet" (`Structure` =
   the attachment sheet) or a `Gentle` flag with a low grip force.
6. Verb: `retract` while a second tool divides is fine, but there is no explicit "drop the spleen medially" (gravity
   with the tilt does it in reality). Workaround: spleen grasped and lifted for the ligament, released only at the end.
   Wanted: `release` with `Fall: true` or a tilt effect that moves a named organ (Tilt.Slides is a name list, not per-case
   organ list of the case's own structures).
   Done behind -surgeo-data-moves 1 (scene build: fast_replay --scene-add; play: --add): case.json `Moves` (label
   colon_falls: the transverse colon and its mesocolon, 90 mm down and to the patient's right), taken from the tilt, run by the
   step "Splenic flexure freed" after the tilt. Why: in run lining_adrenal the transverse colon filled the view of steps 9-15;
   with the camera's logged lens and target points of steps 9-13 the tilt alone left 191 (15 degree cone) and 1654 (30 degree)
   colon and mesocolon vertices in view, a slide to the right only more, this move none.
7. Check: case_check cannot say whether a `seam_<structure>` line exists for a sheet that touches nothing of that
   structure ("seam_suprarenal_vein" on the attachments sheet is accepted for any earlier structure; measured only at
   the build). Wanted: a catalog-box test (sheet part box must overlap the named structure's box).
8. Rule: left-sided mirror. Port sites, Tilt Direction and the `BedSide` / `StrokeDraw` vectors were copied from the
   splenectomy (same left upper quadrant) rather than derived. Wanted: a `Side` flag on the case (or derived from the
   Target part's `side` column in the catalog) that mirrors default ports, tilt direction and bed vectors.
9. Anatomy rule: `Frees` is only an ordering rule for `bag` (all freed structures must be divided first). Adrenal
   `Frees` lists the two vessels and the attachments sheet, but nothing forces the vein to be divided last or the
   artery before the vein (surgeons often take the vein first on the left; the order here is a choice). Wanted: an
   `After` list on a verb or a step precondition, as an ordering rule in data.
10. Tools: no `bipolar`/`ultrasonic` kind; the sealer stands in for the harmonic scalpel; no lap ultrasound probe to look
    at the gland. `look` is the only inspection verb. Wanted: an `inspect` verb (probe) and an extra tool kind.
11. Verb gap: no "identify and preserve" (the ureter / pancreas tail / splenic vessels are at risk and should be a
    structure that must NOT be cut). Wanted: a `Protect` flag on a structure, tripping the score if touched.
12. Nephrectomy variant (the alternative considered): needs 1, 4, plus a ureter tube (FJ3144 is in the atlas, whole
    organ-length, so a clip-and-divide on it works), a hilum "pedicle" (artery + vein in one stapler fire, `staple`
    verb exists), and a kidney bed (Gerota) as a sheet; blocked by 4 mostly.
