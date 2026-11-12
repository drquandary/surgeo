# Continuous laparoscopic cholecystectomy workflow prototype

The named case is `lap.cholecystectomy.procedure`, separate from the existing `lap.cholecystectomy` camera preview and the protected open appendectomy. Its scene is `Assets/Surgeo/ScenarioPacks/Laparoscopy/Scenes/LaparoscopicCholecystectomy.unity`. The versioned workflow is `CholecystectomyWorkflow.asset` next to the scenario recipes.

This implements one uncomplicated authored scenario with 19 stages, rather than a collection of cutting exercises. It is an engineering procedure prototype, not a clinically validated operation or a claim that all anatomy variants and complications are supported.

| Stage | Interaction and evidence | Representation |
|---|---|---|
| 1. Position / access | Position confirmation; four-port activation; insufflation state and exterior overview | Explicit workflow abstraction; no entry needle, pressure or abdominal-wall puncture simulation |
| 2. Endoscopic survey | Tracked port-constrained scope; operative neck inside image | Existing live endoscope geometry and light |
| 3. Fundus retraction | Real surface grasp plus measured deformation | Existing CPU/Burst soft body and XPBD attachment |
| 4. Infundibulum exposure | Second grasp maintained on the same body | Two independently owned grasps |
| 5. Anterior plane | Closing dissector contact releases four connections | Generic spatial interfaces; live particle-linked membrane visuals |
| 6. Posterior-side plane | Four additional contacted interfaces release | Authored relationship approximation |
| 7. Lower cystic plate | Six of eighteen bed interfaces release | Lower-third mechanical release |
| 8. Critical view / pause | Cleared exposure groups, lower-third release, two entering conduits, two oblique scope views, explicit confirmation | Geometric/state predicates; does not establish clinician-validated CVS recognition |
| 9. Duct control | Three distinct contacted clip stations | Persistent clips and local occlusion state; station count is this scenario's authoring choice |
| 10. Duct division | Contacted scissors, prior seals and safety check | Hollow connector split into two separated pieces; attachment removed |
| 11. Artery control | Three distinct contacted clip stations | Authored cystic artery, persistent clip states |
| 12. Artery division | Contact, seals and safety check | Separated proximal/specimen segments |
| 13. Bed release | Remaining twelve attachments release under two-grasper traction | Actual generic XPBD support constraints removed by dissection |
| 14. Hemostasis | Energy tool touches all active local wound sources | Local effect-state approximation; no calibrated thermal or vascular model |
| 15. Suction | Sustained local contact reduces remaining film | Local film removal; no bulk CFD |
| 16. Containment | Every live specimen particle inside deployed bag | Whole-body bounded containment predicate and XPBD bag grasp |
| 17. Extraction | Constrained shaft withdraws; bag and specimen reach port threshold | Live specimen follows bag; port dilation/contact and bag fabric are simplified |
| 18. Final inspection | Sealed stumps, no active sources, low residual film, removed specimen, scope visibility | Actual scene-state checks |
| 19. Desufflation / closure | Insufflation state ends; four distinct closure markers | Explicit workflow abstraction; no needle or thread solver |

The gallbladder and liver mesh sources are BodyParts3D (CC BY 4.0). The gallbladder uses the existing deformable solid representation as a surrogate for an intact hollow organ. The cystic artery, connector geometry, connective interfaces and external access envelope are authored approximations. No anatomy-specific branches were added to the Core solver.

The intact surrogate uses `IntactShapeSupport`, a generic corotational shape-matching cluster from the existing solver, plus additional constraint iterations. This bounds the collapse observed under gravity in the initial solid representation while preserving live grasp/retrieval attachments. Its stiffness is an engineering setting, not a measured gallbladder wall modulus. Use it only for an intact surrogate; a cluster must never couple newly cut fragments. This case divides the separate conduits and releases interfaces rather than incising the gallbladder wall. A settled-shape regression checks the supported specimen before interaction; a proper hollow-wall representation remains fidelity work.

The safety checkpoint draws from the [SAGES Safe Cholecystectomy Program](https://www.sages.org/safe-cholecystectomy-program/) and [multi-society practice guideline](https://www.sages.org/publications/guidelines/safe-cholecystectomy-multi-society-practice-guideline/). In this prototype the three modeled prerequisites are triangle clearance, lower-third release, and exactly two structures entering the gallbladder. The two oblique camera checks approximate exposure review and must not be presented as validated anterior/posterior CVS classification. Unexpected or uncertain anatomy should stop the case; alternative operations and intraoperative imaging are future scenario capabilities, not simulated by a success button.

## Interaction

`P` plays the entire case through the same instrument/port inputs used manually. It does not award completion by elapsed time. The HUD shows the active objective, all 19 stages, tool exchange and optional aiming assistance. Aiming assistance moves the constrained instrument to the next live contact target; the user still applies the action with jaw closure. Setup, the safety pause, final inspection and closure have explicit confirmation controls.

`1` scope, `2` neck grasper, `3` working instrument, `4` fundus grasper. Right-drag/WASD aims; wheel/R/F inserts; Q/E rolls; Space closes. Choose dissector, clipper, scissors, energy, suction or retrieval in the tool panel. Hold suction while contacting residual film. Keep both grasps during dissection and structure control. Reset restores a fresh scenario; F12 returns to the catalog. "Stop / request assistance" stops the case without awarding completion.

## Validation and continuation

Receipts contain the 19 ordered completion events, actual grasp/clip/release counts, conduit seals/divisions, whole-specimen containment, physical extraction distance, local bleeding state, final inspection and closure. Fixed-rate recording is documentation, not FPS evidence. Tests cover premature/wrong-target control, distinct clip stations, missing seals, missing traction/contact, invalid containment, final-inspection prerequisites, complete replay, session cleanup and fresh reset.

Build through the prepared platform builder in the isolated checkout. Preserve the eight original scene GUIDs, every original file hash, old accepted binaries and the separate preview. Import proof must match the exact recipe fingerprint. The external DLSS 5 Autopilot injector is a separate user-controlled post-build layer; the clean recording and checks do not demonstrate injected rendering.

Next fidelity work: review anatomy and operative appearance with a surgeon, replace the solid gallbladder surrogate with a validated hollow wall/lumen, refine real tissue planes, calibrated shaft contact, thermal/vascular effects, deformable bag/port passage, entry mechanics, needle/thread closure and uncertain-anatomy/imaging/bailout variants. Those are fidelity and clinical-validation gaps, not hidden completion conditions in this authored case.
