# BodyParts3D 4.0 (full set)

Put the full BodyParts3D 4.0 download here. It is not in the repository (about 665 MB), so this folder is
ignored by git except for this file.

Expected layout (as in the download):

    BP3D_4.0/
      isa_BP3D_4.0_obj_99/        2,234 OBJ files, one per part (IS-A tree, polygon reduction 99 %)
      partof_BP3D_4.0_obj_99/     1,258 OBJ files (PART-OF tree; the same meshes, other headers)
      isa_element_parts.txt       element file id -> every FMA concept that includes it
      isa_parts_list_e.txt        English parts list
      partof_*.txt, isa_*.txt     the other lists
      README_e.html, release_4.0_e.html, coordinate_system.png

Download: https://dbarchive.biosciencedbc.jp/en/bodyparts3d/download.html (the two *_obj_99.zip archives and the
lists). Unzip so that the two OBJ folders sit directly in this folder.

Coordinates: millimetres, x > 0 is the patient's left, y > 0 posterior, z superior (see coordinate_system.png).
This frame is right handed. Surgeo converts it to Unity without mirroring (see Docs/BodyParts3D.md).

Then in Unity: **Surgeo > BodyParts3D > Build Catalog** (index, names, sides, tissue materials), **Part Browser**
(add parts), or **Create Anatomy Overview Scene** (all parts).

License: the README of the download (updated 2025-02-25) and the license page give CC Attribution 4.0
International; the headers inside the OBJ files still name CC Attribution-Share Alike 2.1 Japan. Attribute as:
"BodyParts3D, (c) The Database Center for Life Science licensed under CC Attribution 4.0 International".
