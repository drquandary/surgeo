---
name: unity-normalized-zero-small-triangles
description: Unity Vector3.normalized/Normalize() returns zero under magnitude 1e-5, which zeroed normals of triangles under 5 square mm in Surgeo (found 2026-10-17, p24)
metadata:
  type: project
---

Unity's `Vector3.normalized` and `Normalize()` return (0,0,0) when the magnitude is under 1e-5. A raw triangle cross product (twice the area, in m²) is under 1e-5 for any triangle under 5 mm², which is most of the lap chole anatomy near Calot's triangle.

Found in p24: the lining static field's front for the triangle beside the cystic artery was (0,0,0), so the field read the artery 6.9 mm in front where it really lay 6.9 mm behind by the winding. GasSide with a zero normal also always returned 0, which is suspected to explain the many "lining faces with no gas" counts since p13.

Fixed (uncommitted at time of writing, run p25 to verify) by dividing by `.magnitude`:
- LapSurgeonBase FieldTriangles, FieldTrianglesNow, LiningExplain, SideOf sampling.
- SoftBodySurfaceContact static triangle normals (two places): the solver's static contact also had zero normals for small triangles.
- WallDent vertex normals.

The surface probe already used its own Unit() and was right.

**Why:** a silent zero normal makes sides, signs and contact pushes vanish without any error.
**How to apply:** never call `.normalized` on a raw cross product or a sum of them in this codebase; divide by `.magnitude` after a `sqrMagnitude > 1e-20f` check. Related: [[lap-chole-static-field]], [[lap-chole-gate-findings]]
