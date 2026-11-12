# Tissue cutting: evaluation and way forward

Date: 23 September 2026. Scope: realistic scalpel incisions through skin and the layers under it, local organ
interaction, at 60 fps or more on the desktop build (RTX 4090 class PC). Status on 23 September: evaluation only.
Update 24 September: stages 0 to 5 are implemented as a prototype on a test patch, with some deviations from this
plan (2 mm refinement instead of a 0.5 to 1 mm fine surface, walls from the split prism faces, illustrative layer
thicknesses, a few inverted tetrahedra remain); see `Docs/LayeredTissueCutting.md`.

## 1. Short answer

We do not need to invent a new system, and we do not need to adopt another one. Surgeo already has the architecture
that the research points to: a high resolution render surface bound to a coarser XPBD soft body, cut by swept blade
quads, with attachment constraints for forceps and retractors (published examples of the same family: Pan et al.
2015, Sifakis et al. 2007). The bad look of the current incision comes from four specific gaps, not from the
architecture:

1. The skin is a zero thickness sheet. There is no dermis, no fat and no wound wall to see.
2. The cut follows (and snaps to) 2.5 mm simulation triangles, and the render mesh in the full body scene is the
   simulation mesh, so the edge is jagged.
3. The volume cutter only removes constraints. It does not duplicate interior nodes or make cut faces (its own TODO).
4. The organs around the incision are static and nothing collides with them.

The plan is to close these four gaps in the existing code, in a separate test scene first, and to measure 60 fps at
every stage.

## 2. The existing project (what we build on)

* Unity 6000.0.80f1, URP, OpenXR with XR Hands; desktop build on Direct3D 11 for DLSS 5.
* Physics: own XPBD solver in pure C# (`Assets/Surgeo/Core`), with a Burst job backend that matches the managed
  solver. Distance, bending, volume (tets), shape matching, attachments, tearing, collisions against Unity colliders.
* Representation: a soft body is a simulation mesh (surface mode: triangles; volume mode: voxel lattice plus tets)
  and a render mesh bound to it (`RenderMeshBinder`). The render mesh can be finer than the simulation.
* Cutting: `BladeSweep` (a quad from the previous and current blade edge, so fast strokes do not tunnel),
  `BladeIntersectionDetector` with a spatial hash, `SurfaceCutter` (edge split or snap, vertex duplication along the
  path, constraints moved to the correct side, continuation of an existing incision), `RenderMeshCutter` (splits the
  bound render mesh and rebinds it), `VolumeCutter` (first version: removes crossing interior constraints only).
* Tools: physics hands, scalpel, forceps, attachment based grabs, a scripted surgeon, `SoftBodyRestSupport` and
  `SoftBodyRimAnchor` to hold a skin window in place, `AppendectomyProcedure` to recognise steps from the state.
* Anatomy: BodyParts3D 4.0 (2,234 parts). It has skin, the external oblique, the appendix, parts of the terminal
  ileum and caecum, and the mesoappendix, but no subcutaneous fat, rectus abdominis, internal oblique or transversus
  abdominis.
* Measured now: the full body scene with 5 soft bodies runs at a mean frame of 17.0 ms (60 Hz display, so the frame
  is capped by vsync). The share of physics in that frame has not been measured yet.

## 3. Research findings

Checked on 23 September 2026. "Verified" means the source or abstract was read; other details come from abstracts or
project pages and are marked as reported.

| Candidate | Year, status | Approach | Good for us | Problems | Use |
|---|---|---|---|---|---|
| [SurgeonMaster](https://github.com/Unity-Technologies/DOTS-training-samples) (Unity DOTS training samples) | about 2019 to 2020; listed as deprecated in the repo | Flat triangle sheet, mass springs; cut by triangle intersection, snap or edge split or face split, vertex duplication with StartCut / ExtendCut / ConnectCuts cases; stitches are springs | Clear rules for duplication cases; loose piece flood fill | Plain MonoBehaviour code (no ECS), scans every triangle, allocates heavily, no thickness, no wall geometry | Ideas only. Our `SurfaceCutter` already does the same and more |
| [SkinFlapSimulation](https://github.com/EsteBran/SkinFlapSimulation) | about 2021, student project, no licence | MLS-MPM with Burst jobs, 16 cubed grid in the 3D branch, particles drawn as instances | None for incisions | "Cutting" zeroes particle mass along a ray; no surface mesh; no licence | Reject |
| [CRESSim-MPM](https://github.com/yafei-ou/CRESSim-MPM), [paper](https://arxiv.org/abs/2502.18437) | 2025, BSD-3, CUDA | GPU MPM with cutting and suturing, Unity integration | Cutting and suturing without remeshing | Needs CUDA; authors say rendering is not highly realistic; thin skin needs very fine grids | Reference only |
| [SkinFlaps](https://github.com/uwgraphics/SkinFlaps), Wang, Cutting, Sifakis 2025, [doi](https://doi.org/10.1097/GOX.0000000000006820) | 2025, BSD-2, C++ | Projective dynamics on tets; only the operated region is recut at high resolution, then merged back | The local refinement idea is exactly what our strips need | C++ desktop app, not a library for Unity | Borrow the idea |
| [SOFA](https://www.sofa-framework.org) with [SofaUnity](https://github.com/InfinyTech3D/SofaUnity) | active (SOFA v25.12, reported) | Implicit FEM; carving removes tets; plane based tet subdivision; tearing plugin | Most complete open topology tools; accurate FEM | Native Windows DLL, SofaUnity is proprietary, no Quest, replaces our solver; carving is element removal, not a clean incision | Accuracy reference, not the runtime |
| [iMSTK](https://github.com/Kitware/iMSTK) | discontinued 2 May 2025, archived (verified), Apache 2.0 | XPBD; discrete cuts of surface and line meshes, tearing, suturing | Readable XPBD cutting and suturing code | No new work; no continuous tet cutting | Code reference |
| Plane slicers: [EzySlice](https://github.com/DavidArayan/ezy-slice), [OpenFracture](https://github.com/dgreenheck/OpenFracture), Asset Store slicers | various | Split a whole mesh by a plane, fill the cap | Cap triangulation (OpenFracture uses constrained Delaunay) and attribute interpolation | Wrong model: a scalpel does not cut the whole body along a plane | Reuse cap code ideas only |
| PhysX 5 FEM soft bodies | GPU source open since 5.6 | GPU corotated FEM | Fast | Not in Unity 6 (Unity ships PhysX 4); NVIDIA says arbitrary cutting is not supported (reported) | Reject |
| Obi Softbody | active | Particle shape matching, Burst or GPU | Fast, mature | No runtime cutting (the developer says splitting needs a rebuild) | Reject |
| Commercial: FundamentalVR patents, PrecisionOS, VirtaMed | various | Voxel tissue with rule based damage (FundamentalVR patents); animation and morph targets (PrecisionOS, inferred); own engine inside Unity (VirtaMed) | Shows that many products fake incisions | Not open; methods mostly unpublished | Context |

Papers (all DOIs checked; none has a retraction notice):

* Molino, Bao, Fedkiw 2004, virtual node algorithm, [doi](https://doi.org/10.1145/1015706.1015734). An element cut
  by the path is replicated, and each copy holds one side's material. No slivers.
* Sifakis, Der, Fedkiw 2007, arbitrary cutting of tetrahedralized objects,
  [pdf](https://pages.cs.wisc.edu/~sifakis/papers/cutting.pdf). The cut is made exactly on a fine embedded surface;
  coarse tets are duplicated per connected fragment. This is the pattern for us.
* Steinemann, Harders, Szekely 2006, hybrid cutting, [doi](https://doi.org/10.1109/VR.2006.74). Snap nodes to the cut
  when close, split elements otherwise.
* Wu, Westermann, Dick 2015, survey of cuts in deformable bodies, [doi](https://doi.org/10.1111/cgf.12528).
* Pan et al. 2015, cutting of hybrid soft tissue models by extended PBD, [doi](https://doi.org/10.1002/cav.1655).
  A fine textured triangle surface over a coarse tet mesh, PBD, real time cutting in a laparoscopy simulator. This
  is the closest published match to Surgeo.
* Berndt, Torchelsen, Maciel 2017, efficient surgical cutting with PBD, [doi](https://doi.org/10.1109/MCG.2017.45).
  Mesh free PBD cutting, oriented particle skinning, electrocautery heat model.
* Zeng, Courtecuisse 2025, cutting with elastic snapping, [doi](https://doi.org/10.1111/cgf.70005). The boundary is
  snapped onto a smooth cut path by a small auxiliary elastic solve, so few new elements are needed (9 to 20 % more
  vertices against over 200 % for remeshing, as reported).
* Li, Liu, Kavan et al. 2021, cutting in projective dynamics with progressive Cholesky updates,
  [doi](https://doi.org/10.1145/3478513.3480505). Clean cuts with local remeshing.
* Mitchell, Cutting, Sifakis 2015, GRIDiron, [doi](https://doi.org/10.1145/2766918). Grid embedded elasticity plus an
  explicit mesh where thin incisions need it.
* Naveed et al. 2018, BaSSiS, [doi](https://doi.org/10.1186/s41077-018-0074-5). A two tier triangular prism
  mass spring model that mirrors skin layers; splitting the top prisms reveals the fat. Setting the epidermis spring
  rest length to 90 % of the initial distance makes the wound open like real skin (verified in the full text).

Frameworks: GPU PBD or XPBD dominates recent real time training simulators; accuracy research mostly uses FEM in
SOFA. No published real time system was found that cuts a full skin, fat, fascia and muscle stack with textured
wound walls. SkinFlaps and Pan et al. come closest.

## 4. Architecture comparison

| Approach | Cut quality | Deformation | 60 fps cost | Fits Surgeo | Verdict |
|---|---|---|---|---|---|
| Plane slicing | Wrong model | None | Low | No | Reject |
| Surface only topology cutting (SurgeonMaster style) | Good line, no walls | Shell only | Low | Already have it | Keep as the Quest tier |
| MLS-MPM | Separation is natural, edges blurry | Good for large deformation | Very high at mm scale (a 0.5 mm grid over a 10 x 10 x 1 cm patch is about 800,000 cells, as estimated by the research agent) | No | Reject |
| FEM (SOFA, projective dynamics) | Good with remeshing or snapping | Most accurate | Solver updates after each cut; CPU or CUDA | Would replace our solver | Use as offline reference |
| Volumetric tets only | Cut detail tied to tet size | Good | Medium | Partly (volume mode) | Not alone |
| Hybrid: fine surface cut exactly, coarse XPBD volume duplicated by fragment, walls embedded | Best | Good | Medium, localised | Yes, it extends what we have | Recommended |

## 5. Recommended architecture

A local "surgical site" module inside the existing XPBD soft body system:

```
scalpel blade (edge segment, previous and current pose)
  -> BladeSweep (swept quad, speed, force, depth gate)       exists
  -> IncisionGraph: ordered cut points, depth, layer, left and right edge ids    new
  -> fine surface: local refinement ahead of the blade, exact polyline insertion   new
  -> coarse layered volume: virtual node duplication of the cut tets              new (VolumeCutter TODO 1 to 5)
  -> wound walls: swept surface clipped at the layer boundaries, per layer material, embedded in the tets   new
  -> binding: render surface and walls follow the tets (RenderMeshBinder)          exists, extended
  -> tools: forceps and retractors grab edge regions (weighted attachments)       exists, extended
```

The parts, in plain terms:

1. **Layered tissue slab.** Only the operating area (for example 15 x 12 cm) becomes a volume. It is built by
   extruding the skin surface inward in layers: dermis, subcutaneous fat, fascia, muscle. The fat thickness comes
   from the real distance between the BodyParts3D skin and the external oblique at each point; missing layers use
   literature values set in data. Prisms are split into tets (3 per prism). Each layer has its own material preset.
2. **Exact cut on a fine surface.** The render surface near the planned site is about 0.5 to 1 mm. Ahead of the blade
   the surface is refined locally (the SkinFlaps idea), then the blade polyline is inserted exactly, with snapping
   only within a small tolerance (Steinemann). The coarse tets are duplicated per fragment (virtual node algorithm),
   so both wound sides move independently.
3. **Wound walls.** From the blade's swept surface we make wall triangles, cut them at the layer boundaries and
   give each band its layer's look: thin epidermis line, white dermis, yellow lobulated fat, silver fascia, red
   muscle. They are embedded in the duplicated tets, so they open with the wound.
4. **Wound mechanics.** Pre tension in the dermis (rest length a little shorter, as in BaSSiS) so a cut gapes by
   itself. Retractors and forceps hold a weighted region of the edge, not single particles, so the pull spreads.
   Tearing only where tissue really tears (fat under strong pull), never the wound ends by default.
5. **Local organs.** Only organs in the active region are soft bodies (appendix, caecum, terminal ileum,
   mesoappendix). They get body to body contact. The static organs around them become signed distance field
   colliders, so nothing passes through them any more.
6. **Rendering.** Layered wall shader, wet highlights, a simple bleeding effect along fresh edges. DLSS 5 stays an
   optional final filter; it does not fix geometry and it adds made up fine detail (see `Docs/FullBodySurgery.md`).

Performance budget at 60 fps (16.7 ms per frame): physics at most 6 ms, cutting at most 2 ms per blade step, the
rest for rendering. A first estimate (to be measured, not a result): a 15 x 12 x 3 cm slab at 3 to 4 mm spacing is
about 7,000 to 17,000 particles, which is in the range the Burst backend should handle. If it is not, the XPBD
solve moves to compute shaders (GPU XPBD reaches thousands of fps in recent training simulators, as reported).

## 6. Implementation plan

Each stage ends with a test and a measurement. Nothing replaces the full body scene until stage 7 passes.

| Stage | Work | Pass criteria |
|---|---|---|
| 0 | Profiler markers for solve, cut and binding; measure the current scene | Physics time per frame known |
| 1 | Cutting test scene: flat and curved layered slab, debug views (sweep, cut points, duplicated nodes, edge ids, layers) | Builds and runs at 60 fps before any cut |
| 2 | IncisionGraph plus exact polyline insertion with local refinement on the surface | Straight and curved cuts with no zig zag larger than 0.3 mm; no slivers below a set angle |
| 3 | Layered slab generator from the skin and muscle surfaces | Layer thickness matches the input at sampled points |
| 4 | Virtual node volume cutting (VolumeCutter TODO 1 to 5) and wound walls | Wound opens with visible layers; mass conserved; no inverted tets after 60 s |
| 5 | Pre tension, weighted grabs, retractors | Gape and retraction look right to a surgeon; no strips |
| 6 | Local organ contact and SDF colliders | Appendix no longer passes through static tissue |
| 7 | Rendering: wall shader, wetness, bleeding | Side by side review against surgical video stills |
| 8 | Put the site module into the full body scene; retire the window hack | All 8 appendectomy steps still pass; 60 fps held |
| 9 | Suturing on the IncisionGraph (distance constraints between edges) | Wound closes and stays closed |

## 7. Risks

* **Robustness of volume topology changes.** Crossing cuts, repeated passes and tiny fragments can make unstable or
  inverted tets. Mitigation: minimum fragment volume, snapping tolerance, fail safe with a logged diagnosis, many
  unit tests in plain .NET like the existing 159.
* **Performance.** Fine surfaces and more particles cost time. Mitigation: localised updates only, measure every
  stage, GPU solve as a fallback.
* **Missing anatomy data.** BodyParts3D has no fat, rectus sheath or deep abdominal muscles. Mitigation: procedural
  layers with values from the literature, clearly labelled as such.
* **Realism is judged by eye.** There is no ground truth. Mitigation: review by a surgeon, comparison with video;
  optional comparison of deformation against SOFA FEM runs.
* **Scope.** The Quest cannot run this level of detail. Mitigation: keep the current surface cutting as the Quest
  tier.

## 8. Smallest useful prototype

Stages 0 to 4 on a flat and a curved slab in the test scene: one clean 5 cm cut, visible dermis and fat walls,
retracted with two retractors, at 60 fps with the numbers logged. That prototype answers the main question (does
it look like an incision at this frame rate) before we touch the full body scene.

## 9. Alternative considered

Switching to SOFA through SofaUnity. It gives accurate FEM and mature topology tools, and a project named
SofaUnityProject6 already exists on the test PC. But it is a native Windows plugin with a proprietary Unity layer, it would replace
our solver, tools and tests, and its cutting is element removal or plane subdivision, so clean incisions would still
be custom work. Recommended use: an offline accuracy reference, not the runtime.
