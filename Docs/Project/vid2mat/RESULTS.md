# Surgery video to tissue materials: Deform3DGS test (2026-11-08)

## Verdict

Deform3DGS runs well on the PC, but it does not give better materials than taking colour straight from the frames. It cannot separate wetness from base colour, and mono depth is too rough to remove the scope light. Do not build the material path on it. Keep the cheaper route: colour statistics and patches from many real frames (look-match/), with wetness tuned to the measured glint fraction.

## What was run

- **Data:** CholecSeg8k (Kaggle `newslab/cholecseg8k`, CC BY-NC-SA 4.0, from Cholec80). It has 80-frame clips at 25 fps, with masks for tools, gall bladder and liver. Endoscapes was not used: it has only 1 frame a second, and the D: drive that held it is not mounted.
- **Clips:** chosen by `rank_clips.py`, which favours lots of gall bladder and liver, few tools and little motion.
  - Clip A, video01 frames 160 to 239: gall bladder fundus held up, liver, grasper. Median motion 1.9 px.
  - Clip B, video01 frames 15019 to 15098: Calot dissection with a hook. Median motion 0.55 px.
- **Prep:** `prep_endonerf.py` crops and resizes to 640x512 and masks tools (dilated 9 px), plus the black outside the scope. Depth comes from Depth Anything V2 Large as relative values, smoothed over time and mapped to 40 to 140 mm. The camera is static (EndoNeRF layout), with focal length 480.
- **Training:** Deform3DGS with its default settings (3000 iterations) on the RTX 4090 took about 1.5 min a clip. The test frames scored 37.9 dB PSNR (clip B).
- **Checking:** `eval_gs.py` renders novel views, splits the colour into its view-independent and view-dependent parts, de-lights the colour using the rendered depth, and measures colour and detail on the gall bladder and liver.

## Results

| | Clip A | Clip B |
|---|---|---|
| PSNR on tissue, frame 40 | 30.0 dB | 36.9 dB |
| Fine detail kept (render / frame) | 55 % | 87 % |
| Gaussians / median size | 48k / 1.0 mm | 55k / 0.5 mm |
| View-dependent share of colour (RMS) | 0.009 | 0.007 |
| Gall bladder sRGB: frame / splat / de-lit | 196,155,140 / 195,154,138 / 243,217,201 | 193,146,131 / 191,145,130 / 211,167,151 |
| Liver sRGB: frame / splat / de-lit | 97,49,52 / 95,48,50 / 127,62,66 |  64,20,22 / 63,19,21 / 91,27,31 |

**What works**
- Tools vanish. The grasper and hook are filled in from other frames, so you get tool-free plates.
- Views turned 8 degrees or shifted 6 mm still hold together. At 15 degrees the edges smear (images/clip*_novel_views.jpg).
- Clips that hold still keep almost all the fine detail and vessels. A moving clip loses about half of it.

**What fails for materials**
1. **Wetness stays baked into the colour.** The view-dependent part is about 1 % of the signal, and every glint sits in the base colour (images/clip*_wetness_split.jpg, right panel). With the scope held still, nothing tells the model which highlights are specular, so it cannot give a separate specular or wetness map.
2. **De-lighting does not work with mono depth.** Normals from Depth Anything are lumpy and wrong at edges, so the de-lit "albedo" gets bright halos, and its level shifts with how the depth was mapped (gall bladder 243 vs 211) (images/clip*_delight.jpg).
3. **Colour adds nothing.** Splat colour matches the raw frame within 2 sRGB levels. organ_patches.py already gets that from the frames, more cheaply.
4. **Patients vary more than the method can fix.** This gall bladder is cream-yellow (about 195,150,135), while the Endoscapes masked mean is pink-mauve (132,92,97). One reconstruction cannot set a material. Statistics over many videos can.

## What would change the verdict

Specular can only be separated if the camera moves around the same tissue. That needs a method with camera poses (endoscopic Gaussian SLAM), not Deform3DGS, which assumes a fixed camera. It is worth trying only if the wetness tuning done by hand misses the real glint look.

## Files

- On this share: `rank_clips.py`, `prep_endonerf.py`, `eval_gs.py`, `images/`
- On the PC, `C:\Users\jeffr\SurgeoTest\vid2mat\`:
  - `.venv` (torch 2.11 cu128)
  - `Deform3DGS\` (patched; see below)
  - `data\` (CholecSeg8k, 3 GB unzipped plus the 3.1 GB zip)
  - `clip_rank.csv`
  - `Deform3DGS\output\chole\<clip>\`
- Re-run with `run.bat <clip>`, then `eval_gs.py`.
- **Windows patches:**
  - `mmcv` changed to `mmengine` in train.py and render.py.
  - A float cast in `getProjectionMatrix2`.
  - A CUDA sync after `iter_end.record()`.
  - glm cloned into the rasterizer's third_party.
  - One `::std::string` line in the venv's `torch/.../compiled_autograd.h` disabled. The original is in `.orig`.
