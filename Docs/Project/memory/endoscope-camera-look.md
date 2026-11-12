---
name: endoscope-camera-look
description: Filmic laparoscope camera look (lens, focus, camera head pass) in HDRP and DLSS / DLSS 5 status for Surgeo (2026-10-24)
metadata:
  type: project
  modified: 2026-10-24T16:04:03.808Z
---

User asked (2026-10-24) for a "filmic, camera quality" endoscope picture that works with DLSS 5 neural rendering.

- Code (branch integrate, uncommitted at first): Runtime/Rendering/HDRP/EndoscopeCameraLook.cs (added at runtime by EndoscopeHdrp, so no scene rebuild), EndoscopeCameraHeadPass.cs (custom pass after post: copies colour, then draws), Resources/Surgeo/EndoscopeCameraHead.shader (luma unsharp mask + shot/read sensor noise). Adds LensDistortion, manual DepthOfField, MotionBlur, saturation to a runtime copy of the scope volume profile; HDRP film grain off while the pass runs.
- Flags: `-surgeo-scope-look off`, `-surgeo-scope-look-set "Sharpen=0.6,ShotNoise=0.01,DepthOfField=false"` (public fields).
- Gotcha: a FullScreenCustomPass at AfterPostProcess that reads the camera colour gives a black picture on D3D12 (reads the buffer it draws into). Copy first.
- Look runs: `lap_look.ps1 TAG wallsec "args"` (1920x1080, no build, step shots in look_TAG, log llook_TAG.log with per step CPU/GPU medians). 240 s wall reaches step 15.
- GPU cost measured back to back (lk2 off vs lk3 on): median 12.2 vs 12.3 ms, scope steps +0 to 0.5 ms. GPU is not the bottleneck (CPU main thread 30 to 35 ms).
- DLSS: HDRP asset DLSSInjectionPoint 0 (before post), so all camera look effects run after DLSS at output res. HDRP 17.0.4 ships DLSS 3.7.20; HDRP 17.3 (Unity 6000.3) has DLSS 4.5 SR presets K/L/M.
- DLSS 5 (3D-guided neural rendering, RTX 50 only, shipped in NBA 2K27 / Hogwarts Legacy / RTX Remix Oct 2026): no public SDK and no Unity integration as of 2026-10-24. Only route here is the unofficial OptiScaler DLSS-NR hook on HDRP's DLSS call (route B, round 11b in knowledge/claude/surgeo-progress.md), which sits before post, so it sees the clean frame and the camera look goes on top.

Related: [[lap-chole-realtime-budget]], [[surgeo-pc-workflow]]
