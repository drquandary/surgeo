---
name: feedback-no-shortcuts-paper-way
description: User (2026-11-10) wants the Dissectible Anatomy approach implemented in full, not partial patches on the old XPBD/static-field physics
metadata:
  type: feedback
---

Do the paper's method in full: all organs in the surgical field as particles in ONE solver, particle-to-particle collision every substep, splats bound to the same particles, tools/grasps as contacts, on GPU. Do not offer or ship partial patches (e.g. splat points pushed out of static fields, grasp tweaks) as the answer.

**Why:** user said "i want you to do it right, idk why you keep skipping steps" after being told splats were draw-only, then that contact was only splat points vs static fields (sc0-sc3, a third less sinking). Repeated partial steps read as skipping.

**How to apply:** when the user names a reference method, port all of it (solver, collision, drawing, cutting) before reporting; don't offer a "quicker, smaller" option. Still measure per-frame cost (real time is a hard requirement). See [[splat-contact]], [[lsm-gpu-trial]].
