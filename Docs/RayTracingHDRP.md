# PC ray tracing path (HDRP, DXR, DLSS)

Surgeo has two rendering paths in one project:

* **PC (RTX)**: the High Definition Render Pipeline (HDRP 17.0.4) on Direct3D 12 with hardware ray tracing and NVIDIA DLSS. Desktop builds use it by default.
* **Quest and the earlier desktop build**: the Universal Render Pipeline (URP 17.0.4), Direct3D 11 on Windows. `-surgeo-urp` builds the desktop player this way (the DLSS 5 Autopilot feeder route of `Docs/Rendering.md`).

The simulation, the cutting and the scenes are the same on both paths. Only materials, lights, cameras and the volume differ, and the editor converts them.

## How to switch

* **Surgeo > Rendering > Use HDRP Ray Tracing (PC)** (batch mode: `-executeMethod Surgeo.Editor.Rendering.SurgeoHdrpSetup.SetupFromCommandLine`). It does the following:
  * creates `Assets/Surgeo/Generated/Rendering/Pipeline/Surgeo_DesktopHDRP.asset`;
  * makes it the editor's pipeline and the pipeline of the desktop half of the quality levels (the Quest half keeps its URP asset);
  * sets Direct3D 12 for Windows;
  * makes the diffusion profiles and the volume;
  * converts the Surgeo materials.
  
  Restart the editor once afterwards, so that it runs on Direct3D 12. Ray tracing needs Direct3D 12 in the editor too.
* **Surgeo > Rendering > Convert Open Scene to HDRP**: adds the HDRP light, camera and volume data to a scene. The desktop build does this to the scene it builds.
* **Surgeo > Rendering > Use URP (Quest and Direct3D 11)**: switches back. It reconverts the materials, and the scenes keep working because their URP parts were left in place.

## What is ray traced

| Effect | Setting (`Surgeo_HDRP_Volume.asset`, `SurgeoHdrpScene`) |
| --- | --- |
| Reflections | Screen Space Reflection set to ray tracing, quality mode, 1 sample, 1 bounce |
| Global illumination | Global Illumination set to ray tracing, performance mode |
| Ambient occlusion | Screen Space Ambient Occlusion with ray tracing |
| Shadows | Ray traced soft shadows on every light that casts shadows, 2 samples per pixel with the denoiser. Lamp heads have a 12 mm radius; the ceiling light has an 8 degree angular diameter. |
| Subsurface scattering | HDRP diffusion profiles, one per tissue family: skin, fat, muscle, organ, vessel and pale tissue |

Soft bodies are marked as dynamic geometry for the ray tracing acceleration structure (`SurgeoHdrpCamera`). Every frame it follows the deforming and cut tissue, and also new pieces that a cut makes.

## Tissue materials on HDRP

`Surgeo/TissueHDRP` (`Assets/Surgeo/Rendering/HDRP`) is a copy of HDRP 17.0.4's `Lit.shader` with two changes, in `SurgeoTissueLitData.hlsl`:

* The triplanar texture mapping reads the body's rest frame: UV2 is the rest position and UV3 the rest normal. The Surgeo soft body renderers write these. HDRP passes UV2 and UV3 on to its shaders with two components only, so the renderers also write UV1 = (rest position z, rest normal z) and the shader takes the z from there. (Elsewhere the shader then fell back to the current position, so the texture slid over deforming tissue.)
* HDRP's Lit sets UV1 to zero when no texture map uses it; the Surgeo copy keeps it. The first HDRP builds lost the z of the rest frame twice (2D UV2/UV3, then UV1 set to zero): where the tissue faces sideways (the side of the abdomen), the texture was mapped with z = 0 and showed as stripes.
* Static anatomy has no rest frame and uses its object space.
* The fine surface (`SurgeoSurface.hlsl`, called just before the blood): a moist surface is not one smooth layer, so
  wet film patches (smoothness 0.86, about 2 mm across, over 70 % of the look's wetness share of the surface, at most
  90 %; blood, fluid and the eye all over) carry a fine ripple relief (20 micrometres, two octaves), and the
  highlights break into small spots. The skin has no film; it has pores (in 70 % of the cells of a 0.7 mm
  grid, where the surface passes them; 40 micrometres deep, duller), furrows (two crossing families of lines about 0.4 mm wide where a value noise crosses one
  half, a few millimetres apart, 12 micrometres deep) and colour variation over centimetres and millimetres. The
  prepped skin of the operating field (`Tissue_SkinPrepped`, `TissueMaterialLibrary.PreppedSkin`) is multiplied by
  an orange brown (linear 0.62, 0.27, 0.09), uneven in streaks, the dried film a little smoother, within a radius of
  a centre (`_SurgeoPrepArea`, rest frame) with a ragged edge. The relief is a bump from the analytic gradient of the height through the screen space
  derivatives of the rest position (Mikkelsen 2010), and fades out where a feature is under about two pixels. The
  ray traced passes get the colour and smoothness, not the relief.
* Blood (`SurgeoBlood.hlsl`, called in `GetSurfaceAndBuiltinData` after the normal is set): an amount of blood per
  vertex in the vertex colour (layered tissue), or a band of an instrument part (material properties), changes the
  colour, smoothness, metallic, occlusion, scattering and normal. Its properties are added at the end of Lit's
  `UnityPerMaterial` buffer in `SurgeoTissueLitProperties.hlsl` (a copy of `LitProperties.hlsl`), so every material
  of the shader keeps one layout (SRP Batcher). The look is in the shader's property defaults;
  `HdrpMaterials.ResetBloodLook` writes them into a material. See `Docs/FullBodySurgery.md`, Blood.

Everything else is HDRP's own Lit code, including every ray tracing and path tracing pass. When the HDRP version in `Packages/manifest.json` changes, copy the shader, `LitData.hlsl` and `LitProperties.hlsl` again and apply the changes.

`HdrpMaterials` turns each Surgeo tissue look into this material:

* **Base colour**: the albedo, with the vessels baked in.
* **Mask map**: the cavity becomes ambient occlusion, and the smoothness variation becomes the smoothness.
* **Normal map**: made from the height channel.
* **No coat**: HDRP's clear coat is a fixed, very smooth layer (perceptual smoothness 0.9, `Lit.hlsl`) over the whole
  surface. With the wet film as that coat (strength 0.6 to 0.9 on the organs, 0.12 on the skin) the organs looked
  wrapped in plastic and the skin had white sparkles, so the coat is off (since 3 October 2026; `_CoatMask` 0, the
  keyword goes off with it). The base smoothness is the look's minus 0.12 (`HdrpMaterials.SurfaceFor`).
* **Wet film and skin** (`SurgeoSurface.hlsl`): see below.
* **Subsurface scattering**: uses the look's diffusion profile.

Room materials become HDRP Lit with the same colours, maps, metallic and smoothness. The values are artistic and tuned by eye. They are not measured tissue optics, and the diffusion profile distances are also artistic, in the range of HDRP's skin preset.

## Light units and exposure

The scenes were tuned with URP light intensities. On HDRP, point and spot lights use candela and the ceiling light uses lux, with the same numbers. HDRP puts its own defaults on a light that gets HDRP light data for the first time (600 lumen for point and spot lights, 100,000 lux for a directional light), so the scene builders keep each intensity in `SurgeoHdrpLight`, which sets it again when the light wakes up. Without it the first HDRP build was white (the ceiling light at 100,000 lux). A fixed exposure of EV100 = -1.91 gives about the URP brightness. URP has no 1/pi in its diffuse term; an exposure multiplier of pi means 1 / (1.2 x 2^EV100) = pi. This is not measured operating room photometry.

The full body scene uses the surgical field lighting (`OperatingRoomBuilder.Build` with `surgicalField`, 3 October 2026): a main lamp almost straight above the field at 12 candela and a fill lamp at 5 (spot 28 and 30 degrees, HDRP inner cone 35 and 30 %, lamp head radius 0.25 m for very soft ray traced shadows; HDRP ignores `Light.innerSpotAngle`, so `SurgeoHdrpLight.InnerSpotPercent` and `ShapeRadius` carry these into the HDRP light data), the ceiling and panel lights at 0.6, and a global volume over the Surgeo HDRP volume (priority 20) with EV100 0.5 and the gradient sky 0.8 EV darker (`SurgeoHdrpSetup.EnsureSurgicalFieldProfile`). The field is bright and the room dim, as on a camera set for the field. `-surgeo-light-set`, `-surgeo-exposure`, `-surgeo-sky-exposure` and `-surgeo-material-set` change these in a build for comparisons (`SurgeoLookOverrides`).

## DLSS and command line

`SurgeoHdrpCamera` is on every camera.

| Option | Effect |
| --- | --- |
| `-surgeo-dlss off\|performance\|balanced\|quality\|ultra` | DLSS mode (default: quality). F9 cycles off, quality and performance. |
| `-surgeo-rt off` | Turns the ray traced effects back to their screen space versions, for comparisons. |
| `-surgeo-rt-skip reflections,gi,ao,shadows` | Turns single ray traced effects back, to measure what each costs. |
| `-surgeo-aa taa\|smaa\|fxaa\|none` | Anti aliasing when DLSS is off (default: TAA). |

On the first frame the player log says what the GPU supports and what is in use: graphics API, ray tracing, DLSS detected, and the number of dynamic ray tracing renderers.

DLSS here is the DLSS that Unity integrates through HDRP's dynamic resolution (`com.unity.modules.nvidia`). DLSS 5 can be added to a copy of the build with DLSS 5 Autopilot's OptiScaler route (the feeder route did not work on Direct3D 12); see `Docs/FullBodySurgery.md`, DLSS 5 on the HDRP build.

## Limits

* PC only. HDRP and ray tracing do not run on Quest; the Quest build uses URP.
* The soft body meshes are updated on the CPU or written on the GPU, but they give HDRP no previous-frame vertex positions. So per-pixel motion vectors on deforming tissue come only from the object transform, and TAA and DLSS can smear fast-moving tissue a little.
* The editor must run on Direct3D 12 to show ray tracing in the Scene and Game views. Batch builds do not need that.

## Measured

Test PC: RTX 4090, Windows 11, Unity 6000.0.80f1, 1 October 2026. Full body appendectomy desktop build
(`Docs/FullBodySurgery.md`), 1600 x 900 window, the scripted operation (`-surgeo-demo-surgery`), 52 s per run. The
first line of every run logs Direct3D 12, ray tracing supported, DLSS detected, and 6 renderers marked as dynamic ray
tracing geometry (the 6 soft bodies).

Frame time over the whole operation (normal build). The medians and percentiles are multiples of 8.3 ms, which
points to vertical sync on a 120 Hz display, so compare the means:

| Setting | Mean frame | Median | 95th percentile |
| --- | --- | --- | --- |
| Ray tracing on, DLSS quality, ray traced shadows 2 samples | 27.6 ms | 25.0 ms | 41.7 ms |
| Ray tracing on, DLSS quality, ray traced shadows 4 samples | 32.9 ms | 33.3 ms | 50.0 ms |
| Ray tracing on, DLSS off (TAA), 4 samples | 32.2 ms | 33.3 ms | 50.0 ms |
| Ray tracing off (`-surgeo-rt off`), DLSS quality | 13.3 ms | 16.7 ms | 16.7 ms |

What each ray traced effect costs (build with frame timing stats, `-surgeo-profile-build`; shadows at 4 samples;
median GPU time per frame; one run each, so differences of 1 to 2 ms are within the run to run spread):

| Run | GPU median | CPU main thread median |
| --- | --- | --- |
| All ray traced effects on | 27.6 ms | 32.9 ms |
| Reflections skipped | 27.0 ms | 37.6 ms |
| Global illumination skipped | 25.0 ms | 33.2 ms |
| Ambient occlusion skipped | 28.5 ms | 36.4 ms |
| Shadows skipped | 19.3 ms | 25.9 ms |
| All off (`-surgeo-rt off`) | 7.7 ms | 16.9 ms |

The ray traced shadows were the largest single cost (about 8 ms), so they now use 2 samples. With 2 samples, the same
profiling build gave a GPU median of 21.1 ms (CPU main thread 23.0 ms, mean frame 31.7 ms). DLSS did not change the
frame time at this window size: the cost is not in the pixel count. About 8 ms of GPU time stays when every single
effect is skipped in turn; that is the ray tracing set up (the acceleration structure over 2,229 static parts and the
6 deforming meshes, rebuilt every frame) and the effects together. With frame timing stats on, every frame was
slower (an earlier run with all effects on gave a GPU median of 38.7 ms), so use these numbers to compare effects,
not as absolute costs.

The operation itself was the same in every run: all 8 steps, completed at 43.9 s of simulation time.
