# Surgeo vs real lap chole: first look check and organ textures (2026-10-31)

Real reference: Endoscapes2023 (58,585 frames from 201 lap chole videos at 1 fps, 854x480; CC BY-NC-SA 4.0, non-commercial research only), at `D:\RefData\endoscapes\`. It covers the dissection phase only, so it has no frames with clips on the duct and none of the gall bladder off the liver bed. It has gall bladder masks (class 5) but no liver class.

Surgeo shots: `C:\Users\jeffr\SurgeoTest\look_lk8` (Oct 24 look run, no captions).
All outputs: `C:\Users\jeffr\SurgeoTest\look-match\deliver\` (9 pair images, report.md, textures).

## What differs (Surgeo vs the real range from 585 frames)

| Step | Surgeo shot | Outside the real range |
|---|---|---|
| a Fundus retracted | 08_fundus_retracted | yellower (b* 19.5 vs 0.3 to 10.3), more saturated (chroma 30.8 vs 9.6 to 24.2), softer (detail 1.23 vs 2.03 to 4.26), hue more orange, redder |
| b Triangle dissection | 09_triangle_opened | yellower (19.2), more saturated (31.2), softer (1.14), redder, more orange |
| c Critical view | 11_critical_view | yellower (18.5), more saturated (30.8), softer (1.20), redder, more orange |
| d Clip applier at duct* | 12a_first_clip | yellower (17.7), more saturated (29.6), softer (1.28), redder, more orange |
| e Off the bed** | 14a_half_off_the_bed | brighter (L* 42.4 vs 22.3 to 39.2), yellower, softer, more orange, more saturated |

\* No clipped frames exist in the dataset, so (d) uses frames just before the first clip.
\** This is a stand-in: late dissection with the gall bladder lifted.

The same pattern shows at every step:
- **Colour:** Surgeo is salmon-orange, while real lap chole is magenta-purple. The fix is a grade toward magenta and less yellow, with saturation down about 25 %.
- **Gall bladder:** the real one is pink-mauve, with b* about -5 (slightly blue). Surgeo's is olive-grey because the Bile look's tint is (0.66, 0.80, 0.72).
- **Wet glints:** real frames have glints on 0.2 to 1 % of pixels; Surgeo has 0.00 to 0.03 %.
- **Detail:** Surgeo is softer than every real frame measured, with about half the fine detail.
- **Ignore the "edge falloff" flag.** It comes from the dark liver in the middle of Surgeo shots, not from the lens.

## Textures from real frames

- **Gall bladder** (400 patches from 466 masked frames, 64 px): no seams, glints or tool bits leaked in, and the colour is right (pink-mauve). But it reads as a mushy mottle, because blending the patches loses the vessels and the smooth wall. Use it as a low-strength colour-variation layer, not as the main albedo.
- **Liver** (56 patches from 26 hand-picked boxes): almost flat pink with no lobule pattern, and about twice too bright as it stands. It needs many more boxes or frames.
- **Real mean colours,** with the scope lighting still in: gall bladder about sRGB (132, 92, 97), liver about (101, 62, 69).

## Can they go into Surgeo?

Yes, cheaply. The tissue shader (Surgeo/TissueHDRP) is triplanar in the rest frame, so cut soft bodies need no UVs.

To try it (nothing has been changed yet):
1. Copy the albedos to `Assets/Surgeo/TextureOverrides/Bile_Albedo.png` and `Liver_Albedo.png`, darkened first (about 0.5x for liver).
2. Set the Bile tint to white in `LookFor("Bile")`. This is the only code change needed.
3. Run Surgeo > Rendering > Regenerate Textures and Materials.

The cystic duct shares the Bile look, so it would change too. A detail map would need a few lines in `HdrpMaterials.Tissue()` plus repacking detail.png into the HDRP detail layout.

The cost per frame is zero: a texture swap and a grade add no solver or C# work.

## Suggested next steps, cheapest first
1. **Grade:** shift the scope volume toward magenta, cut yellow, and lower saturation about 25 %. Then re-run look_compare on the same five spots.
2. **Bile tint:** set it to pink-mauve, about sRGB (200, 140, 146) as albedo, instead of grey-green.
3. **Wetness:** raise specular and wetness so glints reach about 0.2 % of pixels.
4. **Sharpen:** raise the scope look's sharpen setting, or check whether DLSS or motion blur softens the picture.
5. **Textures:** treat them as optional; the colour fixes above matter more.
