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

`Surgeo/TissueHDRP` (`Assets/Surgeo/Rendering/HDRP`) is a copy of HDRP 17.0.4's `Lit.shader` with one change, in `SurgeoTissueLitData.hlsl`:

* The triplanar texture mapping reads the body's rest frame: UV2 is the rest position and UV3 the rest normal. The Surgeo soft body renderers write these. So the tissue pattern stays attached to tissue that stretches, is cut or falls apart.
* Static anatomy has no rest frame and uses its object space.

Everything else is HDRP's own Lit code, including every ray tracing and path tracing pass. When the HDRP version in `Packages/manifest.json` changes, copy the shader again.

`HdrpMaterials` turns each Surgeo tissue look into this material:

* **Base colour**: the albedo, with the vessels baked in.
* **Mask map**: the cavity becomes ambient occlusion, and the smoothness variation becomes the smoothness.
* **Normal map**: made from the height channel.
* **Coat**: the wet film becomes Lit's coat.
* **Subsurface scattering**: uses the look's diffusion profile.

Room materials become HDRP Lit with the same colours, maps, metallic and smoothness. The values are artistic and tuned by eye. They are not measured tissue optics, and the diffusion profile distances are also artistic, in the range of HDRP's skin preset.

## Light units and exposure

The scenes were tuned with URP light intensities. On HDRP, point and spot lights use candela and the ceiling light uses lux, with the same numbers. HDRP puts its own defaults on a light that gets HDRP light data for the first time (600 lumen for point and spot lights, 100,000 lux for a directional light), so the scene builders keep each intensity in `SurgeoHdrpLight`, which sets it again when the light wakes up. Without it the first HDRP build was white (the ceiling light at 100,000 lux). A fixed exposure of EV100 = -1.91 gives about the URP brightness. URP has no 1/pi in its diffuse term; an exposure multiplier of pi means 1 / (1.2 x 2^EV100) = pi. This is not measured operating room photometry.

## DLSS and command line

`SurgeoHdrpCamera` is on every camera.

| Option | Effect |
| --- | --- |
| `-surgeo-dlss off\|performance\|balanced\|quality\|ultra` | DLSS mode (default: quality). F9 cycles off, quality and performance. |
| `-surgeo-rt off` | Turns the ray traced effects back to their screen space versions, for comparisons. |
| `-surgeo-rt-skip reflections,gi,ao,shadows` | Turns single ray traced effects back, to measure what each costs. |
| `-surgeo-aa taa\|smaa\|fxaa\|none` | Anti aliasing when DLSS is off (default: TAA). |

On the first frame the player log says what the GPU supports and what is in use: graphics API, ray tracing, DLSS detected, and the number of dynamic ray tracing renderers.

DLSS here is the DLSS that Unity integrates through HDRP's dynamic resolution (`com.unity.modules.nvidia`), not the DLSS 5 Autopilot feeder route.

## Limits

* PC only. HDRP and ray tracing do not run on Quest; the Quest build uses URP.
* The soft body meshes are updated on the CPU or written on the GPU, but they give HDRP no previous-frame vertex positions. So per-pixel motion vectors on deforming tissue come only from the object transform, and TAA and DLSS can smear fast-moving tissue a little.
* The editor must run on Direct3D 12 to show ray tracing in the Scene and Game views. Batch builds do not need that.

## Measured

See the section added after the round 9 runs.
