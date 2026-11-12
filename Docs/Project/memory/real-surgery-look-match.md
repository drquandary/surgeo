---
name: real-surgery-look-match
description: Side-by-side look checks of Surgeo vs real lap chole frames and organ textures made from real frames (look_compare.py, organ_patches.py, Endoscapes2023)
metadata:
  type: project
  modified: 2026-10-31T15:25:56.605Z
---

User (2026-10-31) reviewed github.com/lovisdotio/video-to-game (agent skill: AI video -> Three.js game with fal assets). Verdict: no help for physics or real time; user chose to borrow (1) its side-by-side look routine against REAL surgery frames and (3) organ textures from real scope frames.

- Scripts in /mnt/project-files/look-match/: look_compare.py (pairs.csv label,surgeo,ref[,ref_mask]; image or VIDEO@SEC; measures inside the lit scope circle: L*, shadows, highlights, a*/b*, chroma, hue, glints, detail, noise, vignette; --ref-dir gives a real 10-90 pct range; writes pair jpgs + report.md) and organ_patches.py (patches from masks or boxes, de-lit, per-patch colour normalised, rejects glints/tools/folds, cos-window quilting so it tiles; writes albedo.png, detail.png, tiled_preview.jpg, stats.json).
- Surgeo recordings have caption text burned in, which skews measurements; use caption-free step shots (lap_look.ps1 look_TAG folders).
- Reference data: Endoscapes2023 (CC BY-NC-SA 4.0, non-commercial research), https://s3.unistra.fr/camma_public/datasets/endoscapes/endoscapes.zip, Seg50 has gall bladder masks. Not reachable from the cloud container (proxy 403); download on the PC. Cholec80 needs a request form.
- Organ looks come from TissueMaterialLibrary on the PC (procedural _SurgeoVessels/_SurgeoTint params), not in the shared files.

- Results 2026-10-31 (look_lk8 vs Endoscapes, /mnt/project-files/look-match/RESULTS.md; outputs C:\Users\jeffr\SurgeoTest\look-match\deliver): at every step Surgeo is yellower (b* ~18 vs real 0-10), more saturated, softer (detail ~1.2 vs 2-4), salmon-orange vs real magenta-purple; few wet glints (0.03% vs 0.2-1%). Edge-falloff flag is content-driven, ignore. Real gall bladder pink-mauve; Surgeo Bile look tint (0.66,0.80,0.72) makes it olive-grey.
- Endoscapes at D:\RefData\endoscapes: dissection phase only (no clipped or off-bed frames), semseg class 5 = gall bladder, no liver class. With --ref-dir, look_compare text ignores ref_mask (masked numbers only on the image strip).
- Tissue shader Surgeo/TissueHDRP is triplanar in the rest frame (UV2/UV3), so overrides need no UVs: Assets/Surgeo/TextureOverrides/<Look>_Albedo.png + Regenerate Textures and Materials. _DetailMap slot exists, unused. Patch textures came out mushy (gall bladder) / flat (liver); colour fixes matter more.

Related: [[endoscope-camera-look]], [[surgeo-pc-workflow]]
