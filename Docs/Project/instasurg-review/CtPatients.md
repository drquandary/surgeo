# CT patients

Surgeo's anatomy is the BodyParts3D body (one adult male). A CT patient puts the organs of a real scan in its place:
the same scene builders, the same operation, a different liver, gall bladder, kidneys and so on.

## From a scan to a patient

1. **ct2mesh** (https://github.com/drquandary/ct2mesh, from the InstaSurg project) turns a CT scan (NIfTI or DICOM)
   into one closed surface per organ with TotalSegmentator, plus `manifest.json` (units mm, frame RAS+, density per
   organ from its Hounsfield units, a QA verdict per organ). Use InstaSurg's surgical overlay
   (`C:\Users\jeffr\instasurg\ct2mesh_surgical.yaml`, merged with `make_surgical_config.py`), which keeps every organ
   on its own layer (ct2mesh's default puts liver, gall bladder, stomach and bowel in one mesh).
2. **`Tools/CtPatient/ct_case_to_surgeo.py CASE_DIR`** converts the case:
   * RAS (x to the patient's right, y anterior) to BodyParts3D (x to the left, y posterior): x and y negated, a half
     turn about z, so nothing is mirrored and the triangles keep their order. Checked on case s1086: liver on the
     right, stomach on the left.
   * One translation puts the anchor organ's centre on the same BodyParts3D part's centre (default the gall bladder
     on FJ2817, read from `Assets/Surgeo/Generated/BodyParts3D/BodyPartCatalog.tsv`). No scaling.
   * Each organ keeps its largest piece (ct2mesh fails a liver or kidney on a stray island) and is marked usable when
     the result is closed.
   * Writes `SampleModels/CtPatients/CASE/`: one OBJ per organ with the BodyParts3D header, `surgeo_patient.tsv`
     and `conversion_report.json`. The folder is not in git (like the BodyParts3D download).
3. **Surgeo > Patient > Use CT Patient...** in the editor (or `-surgeo-patient SampleModels/CtPatients/CASE` in batch
   mode) picks the case. **Surgeo > Patient > Use BodyParts3D** goes back.

## What the scene builders get

`PatientSource.SceneCatalog` gives the laparoscopic builders a patient catalog
(`Assets/Surgeo/Generated/Patients/CASE/PatientCatalog.asset`, with `PatientCatalog.txt` saying what was replaced):

* An organ that replaces one BodyParts3D part keeps its id, look, physics preset and side (`Surgeo.Core.Anatomy.
  CtAnatomyMap.Rules`): gall bladder FJ2817, stomach, duodenum, pancreas, spleen, kidneys, adrenal glands.
* The liver replaces the ten BodyParts3D liver parts (look Liver) as one part `CT_liver`; the BodyParts3D vessels and
  ducts inside the liver go with them (56 parts, `CtAnatomyMap.IsInsideLiver`). The hilum stays: portal vein, hepatic
  artery proper, common hepatic duct, cystic duct.
* Organs not usable after the conversion keep their BodyParts3D parts.
* Scenes and generated assets go to their own paths (`..._CT_CASE.unity`, `Generated/FullBodyLapChole_CT_CASE`), so
  the BodyParts3D scenes are not overwritten.

## Limits (first version)

* CT segmentation has no cystic duct, cystic artery or common bile duct; the BodyParts3D ones stay where the anchor
  puts the CT gall bladder, which lines up the gall bladder's centre, not its neck.
* The skin, wall, bones and bowel are still BodyParts3D: the CT organs sit in the BodyParts3D body.
* Port positions, scope shots and the liver lift are constants tuned for the BodyParts3D liver and gall bladder. A
  different patient needs them derived from its anatomy.
* Density from Hounsfield units is in the case table but not yet used (the physics preset sets the mass).
* Case s1086 (TotalSegmentator dataset, CC BY 4.0): CT gall bladder 69 cm3 against 16.7 cm3 for BodyParts3D, kidneys
  about 2.5 times the BodyParts3D ones, liver about the same.
