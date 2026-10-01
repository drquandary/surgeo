# BodyParts3D anatomy catalog

Surgeo can use the full BodyParts3D 4.0 data set: 2,234 OBJ meshes of an adult male body, one per anatomical part.
Every part gets a name, a side, a tissue material and a physics preset, and scenes or scripts load parts by their
element file id (FJ number, for example FJ3147 for the right kidney).

## Files

The download goes to `SampleModels/BodyParts3D/BP3D_4.0/` (outside `Assets`, so Unity does not import 2,234 models
on its own; git ignores it, see the README there):

| Item | Content |
| --- | --- |
| `isa_BP3D_4.0_obj_99/` | 2,234 OBJ files, one per part (IS-A tree, polygon reduction 99 %), 457 MB. 241 ids end in `M`; for 237 of them a file without the `M` exists and its bounds are the mirror image across x = 0 (within 2 cm), so they are the other side of a paired part. 4 have no partner (FJ1449M, FJ1453M, FJ1457M, FJ1458M). |
| `partof_BP3D_4.0_obj_99/` | 1,258 OBJ files with the same ids as IS-A files. All 1,258 were compared: the geometry lines are identical, only the comment headers differ (build-up logic, representation id). |
| `isa_element_parts.txt` | For each element file, every FMA concept that includes it (its IS-A ancestors). |
| `isa_parts_list_e.txt` | English parts list. |
| other lists, `README_e.html`, `release_4.0_e.html`, `coordinate_system.png` | As in the download. |

Each OBJ starts with a header: file id, FMA concept id, English name, bounds (mm) and volume (cm3). 17 files have
no English name; they get the name of the most specific concept that includes them (the concept with the fewest
element files), for example FJ1451 "External intercostal muscle".

## Frame and handedness

BodyParts3D coordinates are millimetres with x > 0 on the patient's left, y > 0 posterior and z superior
(`coordinate_system.png`). That frame is right handed; Unity's is left handed. Reading the numbers straight into
Unity gives a mirror image (left and right swapped) even though every face still looks correct.

The catalog frame fixes that: X = x (patient's left), Y = z (up), Z = y (posterior), in metres, with the triangle
order reversed so the faces stay outward. The patient stands with the soles about 8 cm below Y = 0 and faces -Z. A
camera at -Z looking along +Z sees the front, with the patient's right (liver) on the left of the picture.

The surgery demo had this mirror problem: its patient transform kept a determinant of +1 on right handed data, so
the demo patient was mirrored. `SurgeryDemoSceneBuilder.PatientToScene` now maps the patient's left to Unity -z (the
left of a supine patient with the head at +x) with determinant -1, and `ApplyToScene` reverses the triangles.
Meshes imported by Unity's own OBJ importer (which negates x) are turned back to the source frame first. The editor
test `PatientToSceneMapsBodyAxesToTheTable` checks the axes and that faces stay outward.

## Sides

The side comes from the bounds: centre x > 0 is left, < 0 is right, midline when the centre is within 5 mm of
x = 0 or the part spans x = 0 with its centre in the middle 30 % of its width. The name decides only for parts the
bounds call midline. Result: 1,058 left, 1,019 right, 157 midline.

Check against the names: 1,744 parts have "left" or "right" in the name. The bounds agree for 1,608, call 72
midline, and disagree for 64. Most of the 64 use left and right as anatomical names, not body sides: the right
ventricle, right coronary artery branches and right heart valve cusps lie left of the midline, and "left hepatic"
structures belong to the left liver lobe near the midline. A few look like naming errors in the source data:
FJ1469 "Left flexor pollicis brevis" lies on the patient's right and its mirror FJ1469M "Right flexor pollicis
brevis" on the left; FJ2190 "Right fibular vein" lies on the left. All 64 are listed in the catalog log.

## Tissue looks

`BodyParts3DClassifier` picks a look from the part's name and the names of its IS-A ancestors, with rules tried in
order (each result records its rule, for review). Every one of the 2,234 parts matches a rule:

| Look | Parts | Look | Parts | Look | Parts |
| --- | --- | --- | --- | --- | --- |
| Artery | 639 | Cartilage | 56 | Liver | 10 |
| Muscle | 428 | Nerve | 42 | Heart | 8 |
| Vein | 395 | Tooth | 28 | Blood (heart chambers) | 4 |
| Bone | 206 | Gland | 23 | Hair | 3 |
| Airway (bronchial trees) | 101 | Mucosa | 19 | Fat (mesenteries) | 3 |
| Brain | 94 | Eye | 18 | Skin | 2 |
| Bowel | 63 | Bile | 18 | Kidney | 2 |
| Tendon (ligaments, valves, dura) | 58 | Fluid (ventricles, eye chambers) | 13 | Spleen | 1 |

The data set has no lung parenchyma (only the bronchial trees), the liver comes as nine hepatovenous segments plus
the caudate lobe, and the heart as wall pieces, papillary muscles, valves and blood filled chambers.

The 24 looks are Surgeo/Tissue materials (`TissueMaterialLibrary.LookNames`) built on 15 procedural texture sets:
the ten from the rendering work plus Vessel (arteries, veins), Nerve, Bowel, Spleen and Gland. Looks that share a
set differ in tint and shading (a vein is the vessel set tinted blue purple with dark blood as its inside colour,
the gallbladder and bile ducts are the mucosa set tinted green). All textures are generated by Surgeo's own code,
so no texture licence has to be tracked. The looks are artistic choices, not measured tissue optics.

Physics presets per look (used when a part is added as a soft body): Skin, Muscle (muscle and heart), Fat, Liver
(liver, kidney, spleen, gland), Brain, Tendon, Cartilage (cartilage, airway, eye); bones and teeth become rigid
bodies; the rest GenericSoft.

## Own textures (for example free CC0 flesh textures)

Put `<Look>_Albedo.png` (or `<TextureSet>_Albedo.png`) into `Assets/Surgeo/TextureOverrides/` and run
**Surgeo > Rendering > Regenerate Textures and Materials**. Optional: `_Mask.png` in Surgeo's mask layout (R height,
G smoothness variation, B cavity occlusion, A vessels), or the `_Height.png` (displacement) and `_AO.png` maps of a
PBR texture set, which are packed into a mask. The textures are mapped in the part's own space (triplanar), so any
tileable image works without UVs. A look name wins over a texture set name, so `Liver_Albedo.png` changes only the
liver while `Vessel_Albedo.png` changes arteries and veins.

## Unity tools

* **Surgeo > BodyParts3D > Build Catalog**: reads the headers and lists (about 30 s), writes
  `Assets/Surgeo/Generated/BodyParts3D/BodyPartCatalog.asset` and the report `BodyPartCatalog.tsv` (one line per
  part: id, concept, name, sides, look, rule, preset, bounds, volume).
* **Part Browser**: search by name or FJ id, filter by look and side, add the selected parts to the scene as visual
  meshes or as soft bodies. Missing meshes are imported on the way.
* **Import All Meshes**: imports every part (one mesh asset per part in `Generated/BodyParts3D/Meshes`). Measured on
  the test PC (Unity 6000.0.80f1): catalog plus all 2,234 meshes in 74 s; 4,209,773 vertices, 6,681,030 triangles,
  285 MB of mesh assets (Unity text serialization). Git ignores the mesh folder.
* **Create Anatomy Overview Scene**: all parts in the operating room, grouped by look; skin, hair, muscle and tendon
  start hidden.
* **Create Full Body Appendectomy Scene**: all parts on the operating table with a simulated, scripted appendectomy
  (`Docs/FullBodySurgery.md`).

At runtime, `BodyPartCatalog.Find("FJ3147")` returns the entry and `Instantiate("FJ3147", parent)` a visual object
with its material, like AstraSurg's catalog lookup by FJ id. Meshes load with the catalog, so a build that references
the catalog carries every imported mesh.

## Licence

The README of the download (updated 2025-02-25) and the licence page give CC Attribution 4.0 International; the
headers inside the OBJ files still name CC Attribution-Share Alike 2.1 Japan. Attribution:
"BodyParts3D, (c) The Database Center for Life Science licensed under CC Attribution 4.0 International".
