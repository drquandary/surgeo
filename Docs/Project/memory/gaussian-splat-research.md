---
name: gaussian-splat-research
description: Survey (2026-11-08) of surgical video to Gaussian splat papers (SurgicalGS 2410.09292 etc.) and splat cutting/dissection work, fit for Surgeo
metadata:
  type: project
  modified: 2026-11-08T14:46:25.676Z
---

User (2026-11-08) asked about arXiv 2410.09292 for converting surgery video to Gaussians, and for a "cutting and dissection with splats" paper they could not find.

- SurgicalGS (2410.09292, Chen et al., Imperial/UCL, arXiv preprint Oct 2024): needs STEREO video (depth from stereo), tissue + tool masks, camera params. Deform3DGS-style per-Gaussian temporal basis deformation, normalised depth loss. EndoNeRF and StereoMIS only. ~200 FPS render on RTX 3090. Replays the recorded clip only; no interaction, no cutting. Code "will be released" (none found).
- Splat + physics papers, none with cutting, none with code: SimEndoGS 2405.00956 (MPM on Gaussians, 20-25 FPS, forces only), 2509.17027 (MPM on sparse control nodes skinning Gaussians, ~57 FPS), EndoGSim 2605.16022 (MLS-MPM, GPT-4o material priors, tearing only in equations), EH-SurGS 2501.01101 (Gaussian life cycle for irreversible change, no physics), G-SHARP 2512.02482 (NVIDIA, gsplat, Holoscan, no physics), Instrument-Splatting++ 2603.22792 (tool only).
- The only splat dissection paper found is McGraw & Myers 2026 (doi 10.1145/3820013), the same one already trialed as [[lsm-dissectible-trial]]; it renders the PBD lattice as textured volumetric splats from Visible Human cryosections, not from video. User may have meant this one; asked them.
- Fit: Endoscapes/Cholec80 are monocular, so SurgicalGS as written does not apply without monocular depth. Splats from video only cover the visible surface, so cut faces need interior from elsewhere. Realistic Surgeo use: skin Gaussians to the XPBD soft body (like 2509.17027 control nodes) or bake splat appearance into textures for [[real-surgery-look-match]]. Hard real-time rule applies: [[lap-chole-realtime-budget]].
- EndoNeRF (Wang et al., MICCAI 2022, github.com/med-air/EndoNeRF, no LICENSE): one viewpoint per frame, identity poses, depth from STTR-Light on the stereo pair, tool masks; data layout images/ depth/ masks/ pose_bounds.npy (LLFF). Renders ~0.04 FPS (NeRF), so only useful as the data format the 3DGS methods (Deform3DGS, EndoGaussian, SurgicalGS) read. Sample data via Google Form. Path for mono lap chole video: fill depth/ with a mono depth model instead of stereo (untested).
