---
name: video-gaussian-materials-test
description: Deform3DGS on CholecSeg8k lap chole clips (2026-11-08): runs on the PC in 1.5 min, but no use for materials (wetness baked in, mono-depth de-light fails)
metadata:
  type: project
  modified: 2026-11-08T21:39:04.694Z
---

Phase "video Gaussians to materials" from [[surgeo-v2-plan]] was tested 2026-11-08. Results are in /mnt/project-files/vid2mat/RESULTS.md, with the scripts rank_clips.py, prep_endonerf.py, eval_gs.py and images/.

- **Verdict:** do not derive materials from Deform3DGS.
  - The view-dependent colour is about 1 %, so glints stay baked into the base colour. A static scope gives no way to separate specular.
  - Normals from Depth Anything V2 are too lumpy to de-light the colour.
  - Splat colour equals the raw frame colour, so it adds nothing over organ_patches.py ([[real-surgery-look-match]]).
- **What it does well:** tools are removed and the scene holds together for views up to ±8 degrees.
- **Fallback:** if the wetness tuned by hand misses, try endoscopic Gaussian SLAM, which needs a moving camera.
- **Data:** CholecSeg8k (Kaggle newslab/cholecseg8k, 25 fps 80-frame clips with tool, gall bladder and liver masks; watershed mask values: 21 liver, 22 gall bladder, 31/32 tools, 50 background). The PC has a kaggle.json. Endoscapes is 1 fps only, and the D: drive holding it was not mounted on 2026-11-08.
- **PC setup:** C:\Users\jeffr\SurgeoTest\vid2mat has a .venv (Python 3.11, torch 2.11 cu128) and a patched Deform3DGS. The CUDA extensions build with VS2022 and TORCH_CUDA_ARCH_LIST=8.9.
  - mmengine replaces mmcv.
  - One line of the venv's torch compiled_autograd.h is disabled to fix "std ambiguous".
  - simple-knn must be installed without -e.
  - Re-run with run.bat CLIP.
- Patient colour varies a lot. The gall bladder is cream-yellow in Cholec80 video01 and pink-mauve on average in Endoscapes, so materials should come from many-video statistics.
