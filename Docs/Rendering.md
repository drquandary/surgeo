# Realistic rendering and the DLSS 5 desktop build

This page describes the tissue shader, the procedural textures, the operating room lighting, the two render tiers
(desktop and Quest) and the Windows desktop build that is set up for DLSS 5 Autopilot.

## Quick start

1. **Surgeo > Rendering > Setup Realistic Rendering.** Creates the two URP pipeline assets, the post processing
   profile, the procedural textures and every material in `Assets/Surgeo/Generated/Rendering`, and assigns the
   pipeline assets to the quality levels. Safe to run again.
2. **Surgeo > Create Surgery Demo Scene** (or **Create Validation Scene**). The scene builders now use the tissue
   materials and add the operating room around the table.
3. **Surgeo > Build > Windows Desktop Build (DLSS 5 ready)** for the flat screen build.

For your own scene: **Surgeo > Rendering > Add Operating Room to Open Scene** (it looks for an object named `Table`),
and give soft bodies a material from `Assets/Surgeo/Generated/Rendering/Materials` (`Tissue_*.mat`).

## Before this change

The project had no render pipeline asset. The Universal Render Pipeline package was installed, but Unity ran the
built in pipeline, so every URP material rendered with the error shader. The setup step fixes that.

## Tissue shader (`Surgeo/Tissue`)

Files: `Assets/Surgeo/Rendering/Shaders/SurgeoTissue.shader`, `SurgeoTissueInput.hlsl`, `SurgeoTissueForward.hlsl`.

* **Mapping without UVs.** BodyParts3D meshes have no texture coordinates, and soft bodies stretch and get cut. The
  shader samples its textures in the body's rest space: `SoftBodyRenderer` writes the rest position of every render
  vertex to UV2 and the rest normal to UV3 (mesh local space), and the shader blends three planar projections
  (triplanar mapping) with weights from the rest normal. The pattern stays attached to the tissue when it deforms,
  and a cut surface shows the same tissue as the outside. Meshes without a rest frame (rigid parts, props) use their
  object space position.
* **Relief without tangents.** The mask texture's height channel is turned into a normal with screen space
  derivatives (Mikkelsen 2010, "Bump Mapping Unparametrized Surfaces on the GPU"). This needs no tangents and follows
  the deformed surface.
* **Wet film.** A clear coat layer on the geometric normal (URP's clear coat model) stands for the fluid film that
  makes living tissue glossy. `_Wetness` sets how much; skin is almost dry, organs are wet. (The PC HDRP path has no
  coat since 3 October 2026: HDRP's coat is fixed at a very smooth 0.9 and looked like plastic wrap; there the film
  is patches with fine ripples, see `Docs/RayTracingHDRP.md`.)
* **Light under the surface.** A per channel wrapped diffuse term (red wraps furthest) and a little light bleeding
  into shadow edges stand in for subsurface scattering; thin parts get back light transmission. These are real time
  approximations, not a physical scattering model.
* **Inside of a cut.** Back faces use `_InteriorColor` (deep red for organs, yellow subcutaneous fat for skin) with
  their own wet film, so an opened incision in a surface mode skin patch shows a red or yellow interior.
* **Large scale variation.** A second, much coarser sample of the same textures breaks up the tiling.

Parameters per tissue are set in `TissueMaterialLibrary.LookFor`. The values are artistic choices tuned by eye under
the operating room lights, not measured optical properties of tissue.

## Procedural textures

`ProceduralTextures.cs` (tileable noise: gradient noise, Worley cells, vessel networks) and
`TissueTextureRecipes.cs` (one recipe per tissue) are plain C#: no image files from third parties, so there is no
texture licence to track. Every tissue gets an sRGB albedo and a linear mask (R height, G smoothness variation,
B cavity occlusion, A vessels), 512 x 512, one tile per 7 cm. The room gets brushed steel, a woven drape and a
speckled vinyl floor. **Surgeo > Rendering > Regenerate Textures and Materials** rebuilds them.

Texture sets: Liver, Kidney, Skin, Muscle, Fat, Brain, Mucosa, Tendon, Cartilage, Bone, Vessel, Nerve, Bowel,
Spleen, Gland. On them sit 24 material looks (`TissueMaterialLibrary.LookNames`): the ten base tissues plus Hair,
Heart, Tooth, Artery, Vein, Nerve, Spleen, Gland, Bowel, Bile, Airway, Eye, Blood and Fluid, enough for every part of
BodyParts3D (`Docs/BodyParts3D.md`). Physics presets map to looks as follows: Skin, Muscle, Fat, Liver, Brain, Tendon
and Cartilage to the look of the same name, Rope to Tendon, GenericSoft to Mucosa. Rubber, Foam and Cloth get plain
URP Lit materials. Own textures (for example CC0 photo textures) go into `Assets/Surgeo/TextureOverrides`; see
`Docs/BodyParts3D.md`.

## Operating room

`OperatingRoomBuilder` adds, with no colliders (the physics of the scene does not change):

* a 6 m x 6 m x 3 m room with light panels, a laminar flow field over the table and a wall monitor,
* two surgical lamps: spot lights at about 4800 K with soft shadows, aimed at the operating site,
* a ceiling light (a directional light with soft shadows) and four point lights under the ceiling panels that light
  the walls,
* three colour ambient light and a box projected reflection probe baked to a cubemap asset,
* a global post processing volume (ACES tone mapping, a little bloom),
* a drape over the table. In the surgery demo it is a fenestrated drape: a sheet laid over the patient (the skin and
  liver meshes are rasterised into a 1 cm height field, lifted 4 mm, spread with a limited slope so it tents over
  edges like cloth, then smoothed) with an opening of up to 20 cm x 14 cm over the top of the patient. Real surgery
  drapes everything but the operating field the same way; here it also hides the cut edges of the skin patch.
  The opening is the operating site: the lamps aim at it and the camera views orbit it.
* the desktop camera setup (see below).

Generated room assets (the drape mesh, the reflection cubemap) go to `Assets/Surgeo/Generated/Rendering/Rooms/<scene>`.

## Two tiers

| | Desktop (Windows, editor) | Quest (Android) |
| --- | --- | --- |
| Pipeline asset | `Surgeo_Desktop` | `Surgeo_Quest` |
| Quality levels | High, Very High, Ultra (not in Android builds) | Very Low, Low, Medium (not in Windows builds) |
| Rendering path | Forward+ | Forward |
| HDR, post processing | on (ACES, bloom) | off |
| MSAA | off | 4x |
| Main light shadows | 4 cascades, 4096, soft (high) | 1 cascade, 1024, hard |
| Lamp (spot) shadows | on, 4096 atlas | off |
| SSAO | on | off |
| Tissue shader | full | `SURGEO_QUALITY_LOW`: no second texture octave, no relief, no transmission |

The quality levels choose the asset per platform, the standard Unity way. URP strips shader variants per build
target from exactly these assets, so each build keeps what its own asset needs. `SurgeoRenderingProfile` sets the
`SURGEO_QUALITY_LOW` keyword on Android; `-surgeo-quality low` previews the Quest shader tier on a PC.

## Desktop build and DLSS 5 Autopilot

DLSS 5 runs on a Windows PC with an NVIDIA RTX card, not on a Quest. Unity 6000.0 URP has no DLSS of its own, so
DLSS 5 Autopilot uses its **feeder** route for Surgeo: a ReShade add-on builds the DLSS 5 input from the finished
frame, ReShade's depth buffer and shader motion vectors. The Autopilot README asks for MSAA and SSAA off, a
borderless or full screen window at the display's own resolution, a render scale of 100 %, and the resolution set
before neural rendering is turned on. Its feeder "work area" dial is listed for 64-bit Direct3D 11.

`SurgeoDesktopBuild` therefore builds: Windows x64, Direct3D 11 only, borderless full screen window at native
resolution, linear colour, the desktop pipeline asset (MSAA off, render scale 1), no anti aliasing on the camera, and
XR not started on Windows (so a connected Quest Link headset does not take over the camera). Unity copies the
Direct3D 12 Agility SDK folder (`D3D12`) next to every Windows player; Autopilot read it as "the real renderer is
D3D12", so the build step removes it when Direct3D 12 is not in the API list (Autopilot then reports DX11). At start
the player sets a borderless full screen window at the display's native resolution (`SurgeoDesktopDisplay`),
because Unity otherwise reuses the window size of the last run; Unity's `-screen-*` options or
`-surgeo-keep-window` skip that. It writes `README_DLSS5.txt` next to `Surgeo.exe` with the steps.

Check the route first (this only detects, it installs nothing):

    dlss5-autopilot.exe "C:\path\to\SurgeoDesktop" --check

Desktop controls (no headset): F1 surgeon view, F2 close up, F3 assistant view, F4 room view; middle mouse drag
orbits, Shift + middle drag pans, W/S move closer or farther, A/D/R/F move the view; the mouse moves the simulated
right hand as in the editor; F8 turns SMAA on or off (keep it off while DLSS 5 is on). The keys avoid the ones
Autopilot and ReShade use (Home, Insert, F5, F6, F10).

Command line options of the build: `-surgeo-view 1..4`, `-surgeo-aa smaa|fxaa|none`, `-surgeo-quality low|high`,
`-surgeo-screenshot file.png`, `-surgeo-shot-delay seconds`, `-surgeo-quit`, and `-surgeo-demo-incision` (after 1.5 s
a scripted scalpel cuts an 8 cm incision through the middle of the drape opening in 16 blade steps and holds the
edges 1.2 cm apart, to show the cut and what lies under it). For example:

    Surgeo.exe -screen-fullscreen 0 -screen-width 1600 -screen-height 900 -surgeo-view 2 -surgeo-demo-incision
      -surgeo-screenshot C:\shots\incision.png -surgeo-shot-delay 8 -surgeo-quit

## Surgery demo in Play mode

Running the desktop build showed a problem the edit mode renders could not: the skin patch (a curved shell cut out
of the whole body skin, with nothing modelled under it) collapsed onto the liver within a second, folded and tore
into 19 pieces, and the soft liver flattened on the table and pushed out from under the drape. Real skin rests on the
abdominal wall and a liver is held by ligaments and the organs around it. The demo now adds `SoftBodyRestSupport`
(`Assets/Surgeo/SurgeryDemo/Patient`) to both: one soft attachment per particle at its rest position (skin
0.1 m/N, liver 0.05 m/N), so the tissue keeps its shape and still deforms under hands and instruments. Within 2 cm
of a cut the support is five times softer, so the wound edges open with a light pull. After the change the skin
kept its shape in the build and a scripted 8 cm incision cut in all 16 blade steps.

## Checking the look without a person at the editor

`SurgeoRenderCheck` renders the preset views of a scene to PNG files (plus one image of the Quest shader tier):

    Unity.exe -batchmode -quit -projectPath PROJECT
      -executeMethod Surgeo.Editor.Rendering.SurgeoRenderCheck.RenderFromCommandLine
      -surgeo-build-scene demo -surgeo-out C:\shots

`-surgeo-build-scene demo|validation` rebuilds that scene first; `-surgeo-rebuild-room` rebuilds only the room of the
scene (fast when tuning lights). Batch mode needs a graphics device here (do not pass `-nographics`). The desktop
build in batch mode:

    Unity.exe -batchmode -quit -projectPath PROJECT -buildTarget Win64
      -executeMethod Surgeo.Editor.Rendering.SurgeoDesktopBuild.BuildFromCommandLine
      -surgeo-build-path C:\Builds\SurgeoDesktop [-surgeo-rebuild-scene]

## Limitations

* The shading is a real time approximation tuned by eye. It has not been compared with photographs or measured
  tissue reflectance.
* The textures are procedural patterns, not scans. Up close they read as tissue like, not as a specific patient.
* No fluid simulation. On the URP tiers a cut shows the interior colour and does not bleed. On the HDRP path the
  layered tissue bleeds for the picture (a film model on the surface, `Docs/FullBodySurgery.md`, Blood).
* The skin patch is a surface (zero thickness) soft body, so an incision has no wall of tissue: an opened wound shows
  the back of the skin sheet in the interior colour, and the scripted demo incision opens with folded, torn looking
  bits (4 to 6 surface pieces after the retraction in the runs so far). A thick skin layer would need a volume skin.
* The ceiling panels are a directional light plus emissive panels, not area lights.
* DLSS 5 itself was not run by Surgeo's tests. What was checked: `dlss5-autopilot.exe <build> --check` reports
  "API: DX11", "route: feeder", "status: ready" on an RTX 4090 (driver 616.56), and the build runs on Direct3D 11
  as a borderless window at the display's native 2560 x 1440. Installing and turning on neural rendering is a step
  for the person at the PC (it downloads third party components).
