---
name: instasurg-legacy
description: Where the old InstaSurg (SOFA) project and ct2mesh live, and what from them is worth reusing in Surgeo
metadata:
  type: project
  modified: 2026-10-16T17:07:17.389Z
---

InstaSurg = previous SOFA-based version. Harness `C:\Users\jeffr\instasurg`, ct2mesh tool `C:\Users\jeffr\ct2mesh`, Unity `C:\Users\jeffr\SofaUnityProject6` (Assets\InstaSurg, Assets\InstaSurg~\scenes). Review written 2026-10-16: /mnt/project-files/instasurg-review/InstaSurg-lessons-for-Surgeo.md.

- ct2mesh output is RAS+ mm; BodyParts3D frame is x=patient left, y=posterior, z=superior mm, so RAS->BP3D = negate x and y (no mirror, winding kept). Verified on case s1086 (liver right, stomach left). Converter: /mnt/project-files/instasurg-review/ct_case_to_bp3d.py; sample OBJs in ct_s1086_chole/.
- TotalSegmentator has no cystic duct/artery/CBD: keep BP3D biliary tree for chole on a CT patient.
- SOFA scenes, surgctl, ct2tet are not reusable (Surgeo has its own XPBD + volume gen).
- CT import code: branch ct-patient-import (local, not pushed), worktree C:\Users\jeffr\SurgeoTest\Surgeo-ct, Library/Temp junctioned to D:\SurgeoCt. Commits 2aeaa42f (import) + 57646770 (gall bladder wall fit sped up via ray grid). Compiled and built 2026-10-16: scene FullBodyLapCholecystectomy_CT_s1086.unity in 214 s; player D:\SurgeoBuilds\SurgeoCtChole. Demo plays through ports and scope survey, then 1-7 s frames: CT gall bladder is 4x BP3D so wall has 3169 vs 1711 vertices; static boundary pushes 572 wall particles out of CT_liver. Next: coarser sweep spacing for large GB, better GB/liver fit. Use PowerShell (Windows-MCP) for git in the worktree. PC has no dotnet SDK; Core tests run in container (apt dotnet-sdk-8.0).
**Why:** user wants ct2mesh (CT patient anatomy) brought into Surgeo.
**How to apply:** read the review doc before planning CT import; don't re-survey the old folders.
