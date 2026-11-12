# What to bring from InstaSurg into Surgeo

Reviewed 2026-10-16: the harness at `C:\Users\jeffr\instasurg` (Python, scenarios, knowledge), the ct2mesh tool at
`C:\Users\jeffr\ct2mesh`, and the Unity project at `C:\Users\jeffr\SofaUnityProject6` (`Assets\InstaSurg`,
`Assets\InstaSurg~\scenes`). Compared against Surgeo as it stands in `C:\Users\jeffr\SurgeoTest\Surgeo`.

InstaSurg ran on SOFA (FEM through SofaUnity). Surgeo has its own XPBD engine, so none of the SOFA scenes, the
`surgctl` control plane or the SofaUnity workarounds carry over. What does carry over is the patient data pipeline,
the way procedures were described and tested, and a set of hard-won measurement rules.

## Ranked: worth bringing

| # | What | Where it lives in InstaSurg | Value for Surgeo |
|---|---|---|---|
| 1 | **ct2mesh: CT scan to per-organ meshes** with density from Hounsfield units and a QA gate | `ct2mesh\` + `instasurg\ct2mesh_surgical.yaml`, `make_surgical_config.py` | Patient-specific anatomy instead of the one BodyParts3D male. Real variation (this patient's gallbladder is 4x the BP3D one). |
| 2 | **CT-derived companions**: body wall seen from inside, peritoneal wall depth, perirenal fat, bowel split | `ct2skin.py`, `harness\cavity.py`, `ct2fat.py`, `ct2envelope.py`, `ct2bowel.py` | Fills the gaps TotalSegmentator leaves (no fat, no peritoneum). |
| 3 | **Attachments derived from geometry** ("the gallbladder fossa is wherever the gallbladder meets the liver") | `harness\anatomy.py` (proximity rank), `knowledge\procedures\*.yaml` | Needed the moment the patient is not BP3D: hand-placed anchors and port coordinates do not transfer between patients. |
| 4 | **Correct run vs sabotage run** | `procedure.py`, `control_leaves_intact` in the procedure YAMLs | Proves the attachments hold anything. If the gallbladder comes off equally with the fossa left intact, the attachment is decorative. |
| 5 | **Measurement rules** (53 recorded constraints) | `knowledge\constraints.json`, `findings.md`, `OPEN_FINDINGS.md` | A shortlist below applies directly to Surgeo's probes and checks. |
| 6 | **Void probe**: render with a pure green background and fog off; any green inside the scope circle is a hole | `Assets\InstaSurg\InstaSurgVoidProbe.cs`, `harness\field_metrics.py` | Cheap check Surgeo's laparoscopy runs do not have yet. |
| 7 | **Bleeding as loss of the field**, not fluid | `harness\bleeding.py` | Severity rises while a vessel is open and uncontrolled, suction clears the view without fixing the source. Fits Surgeo's existing blood film. |
| 8 | **Draft an operation from anatomy** | `harness\propose.py` | Later step: given a CT target organ, list its pedicles and planes as a reviewable draft. |

## 1. ct2mesh into Surgeo

### What ct2mesh does

CT (NIfTI or DICOM) goes through TotalSegmentator (117 structures), the classes are grouped into layers, each layer
is meshed (marching cubes, Taubin smoothing, decimation, hole repair) and gated by QA (watertight, valid solid, one
component, volume within tolerance of the voxels), with automatic retries. Output is one STL per layer plus a
`manifest.json` that states units (mm), frame (RAS+), density per layer (nominal and from mean HU) and the QA verdict.
It has a local web GUI (`ct2mesh gui`), a self-contained HTML viewer, and a backend for the Penn Betty GPU cluster.

InstaSurg added `ct2mesh_surgical.yaml`, an overlay that splits the default grouped layers into one organ per layer
(liver separate from gallbladder, aorta separate from cava, portal and splenic veins on their own). Surgery needs
that split; ct2mesh's default "digestive" layer is liver, gallbladder, stomach and bowel as a single mesh.

### What I checked today

* The frame mapping. ct2mesh is RAS+ (x toward the patient's right, y anterior). BodyParts3D is x toward the
  patient's left, y posterior, z superior, also mm. So RAS to BP3D is x and y negated, which is a 180 degree turn
  about z: no mirroring, triangle winding is kept. After that the meshes go through Surgeo's existing BP3D-to-catalog
  conversion unchanged. Verified on case s1086: the liver lands on the patient's right, the stomach on the left, the
  right kidney on the right.
* Registration onto the BP3D body. Moving the CT gallbladder's centre onto the BP3D gallbladder's centre (one
  translation, no scaling) lands the CT liver within about 1 to 2 cm of the BP3D liver's bounds on every axis.
* Seven organs from s1086 written as BP3D-format OBJ files with the header Surgeo's catalog reader parses:
  [ct_s1086_chole/](/mnt/project-files/instasurg-review/ct_s1086_chole/) (liver, gallbladder, stomach, duodenum,
  pancreas, colon, right kidney) with a
  [conversion_report.json](/mnt/project-files/instasurg-review/ct_s1086_chole/conversion_report.json). All are
  watertight after keeping the largest piece.
* Size comparison: the CT liver (1,921 cm3) is close to the BP3D liver; the CT gallbladder is 69 cm3 against 16.7 cm3
  for BP3D FJ2817, so this patient's gallbladder is about four times larger.

The converter is [ct_case_to_bp3d.py](/mnt/project-files/instasurg-review/ct_case_to_bp3d.py) (60 lines); it belongs in the Surgeo repo as a tool (see the plan).

### Caveats that change the plan

* **No Calot structures in CT segmentation.** TotalSegmentator has no cystic duct, cystic artery or common bile duct.
  InstaSurg's own cholecystectomy model said so and modelled the cystic pedicle as one tether. For Surgeo's
  cholecystectomy, keep the BP3D biliary tree and hepatic arteries (FJ3080 cystic duct, FJ3079 common hepatic duct,
  FJ3081 hepatic artery proper) and fit them to the CT gallbladder neck and porta, rather than dropping them.
* **ct2mesh QA failed on 6 of 15 layers in s1086.** Liver (2 pieces) and kidneys (4 pieces) fail only on piece count
  and are fixed by keeping the largest piece, which the surgical overlay already asks for. Bowel and skeleton were not
  watertight. Surgeo's `SoftBodyMeshRepair` and `MeshValidator` should run on every CT mesh, and the manifest's
  `qa.passed` should be honoured: a failed layer is refused or downgraded, never used silently.
* **s1086 was run in mock mode** (masks from the TotalSegmentator dataset, CC-BY-4.0). Running a new scan needs
  TotalSegmentator installed (`pip install -e ".[seg]"`, GPU recommended). The fat and muscle model (`tissue_types`)
  needs a free academic licence key; without it ct2mesh falls back to a body-fill proxy.
* **Density from HU** is a generic curve, not calibrated. Good enough to feed `MassCalculator`; not a measurement.
* **ct2tet.py is not needed.** It built SOFA tet meshes. Surgeo builds its own volume (`VolumeGenerator`,
  `IsoStuffing`) from a closed surface, which is what ct2mesh gives.

### Integration plan

1. **Tool**: add the converter to `Tools/` (Python, next to the existing CLIs) as `ct_case_to_bp3d.py`: reads a
   ct2mesh case, applies the RAS to BP3D mapping and an optional registration, writes BP3D-format OBJs and a report.
2. **Editor importer**: a `CtCaseImporter` beside `BodyParts3DCatalogBuilder` that reads `manifest.json`, imports each
   layer through the same catalog-frame conversion, assigns the look and physics preset from the layer name (the
   classifier already maps "liver", "gallbladder" and so on), sets density from the manifest, and refuses layers with
   `qa.passed: false` unless repair makes them pass.
3. **Patient swap**: a `PatientSource` choice in the scene builders (BP3D or a CT case). For a CT case, organs the
   CT has replace their BP3D parts; parts the CT lacks (biliary tree, small vessels, peritoneal sheets) stay BP3D and
   are moved with the nearest CT organ.
4. **Derived anchors and ports**: the moment the patient changes, hand-placed numbers stop matching. Surgeo's
   cholecystectomy ports are tuned constants (epigastric -0.012, 1.07 and so on, round 17). These need to be derived
   from the anatomy (`SkinLandmarks` already finds the umbilicus; InstaSurg derived the scope port from the target and
   the body surface). Attachments such as the gallbladder fossa should come from proximity to the liver, as in
   `harness\anatomy.py`.
5. **Body wall**: build the lining from the CT (item 2 below) rather than from BP3D voxels when the patient is a CT.
6. **First milestone**: the cholecystectomy run with s1086's liver and gallbladder, all existing checks green, plus
   one sabotage run (item 4 below).

## 2. CT-derived companions

* **`ct2skin.py`**: the body surface from HU above -500, largest piece only, and then **flipped inward on purpose**:
  a camera inside a shell with outward faces sees nothing under single-sided rendering. InstaSurg measured 23% of
  scope rays hitting no geometry before this existed.
* **`harness\cavity.py`**: the scope sees the peritoneum, not the skin. Wall thickness is measured per vertex by
  walking inward and finding the fat band then the muscle band in HU, median over vertices, rays without the pattern
  discarded and counted. Insufflation is kept as a separate authored term that lifts only the anterior wall. This is
  the CT equivalent of Surgeo's `CavityLining` and `Pneumoperitoneum`.
* **`ct2fat.py` / `ct2envelope.py`**: perirenal fat from the fat window (-190 to -30 HU) and a carvable fat shell
  between kidney and Gerota's fascia. Only relevant if Surgeo does a nephrectomy; the lesson for any thin layer is
  that thin, patchy CT fat cannot be meshed to a budget, so it is built as a labelled proxy and its volume reported
  beside the CT-measured one.
* **`ct2bowel.py`**: keeps colon, small bowel and oesophagus separate. Merged, nothing can tell you which organ is in
  the scope's way.

## 3 and 4. Procedures and the sabotage test

InstaSurg procedure files (`knowledge\procedures\cholecystectomy.yaml` and others) describe an operation with almost
no geometry: pedicles named by what they touch (`interface_with: [liver]`) or by a direction on the free surface,
an order, clips, an extraction, and expectations. `harness\anatomy.py` turns that into particle sets by proximity
rank (the part of the organ nearest the named neighbour, capped at a share of its surface), which works across organ
sizes where a fixed distance did not.

The test that mattered most: run the operation twice, once correctly and once with one attachment deliberately left
intact (`control_leaves_intact: gallbladder_fossa`). Computed attachments gave a 5.7x separation between freed and
held specimens; hand boxes gave 2.0x, because boxes catch tissue that is not pedicle. For Surgeo this is a cheap
PlayMode test: the gallbladder must stay on the liver when the bed is not dissected. Measure the anchored particles
themselves, not the organ's centre (a soft organ tents locally and the centre barely moves).

## 5. Measurement rules that apply to Surgeo

From `knowledge\constraints.json`, the ones that are about method rather than SOFA:

* **Ask whether the check could report a change.** InstaSurg declared carving dead for days because the element
  count was a cached value that never updated. Every new check should be shown to fail once on a deliberate fault.
* **Settle is measured, not timed.** Step until the specimen stops moving.
* **Vessels avulse, planes stretch.** A structure you clip tears past a travel limit; a fascial plane only stretches.
* **Equal-duration acts invert the operation.** Scheduling every act at the same interval over-weights clips and
  under-weights dissection.
* **A hand-driven instrument cannot also carry a scripted path constraint.** The constraint overwrites the hand every
  solve. Relevant to the VR hand work.
* **Peak stress is a boundary artefact.** Report a percentile, not the maximum.
* **One video cannot validate itself.** Matching timing or look to one reference video is calibration, not evidence.
* **Anatomical directions are derived from the anatomy, not from a frame label.**

## 6. Unity and rendering pieces

Most of `Assets\InstaSurg` already has a Surgeo equivalent (endoscope camera, port pivot, fixed-rate capture,
triplanar tissue shader, HDRP exposure). Worth taking:

* `InstaSurgVoidProbe.cs`: the green-background hole check, plus the dark-pixel pass, with `field_metrics.py`'s rule
  that rays and pixels are both reported and their disagreement is itself the finding.
* `InstaSurgAutoExposure.cs`: lamp intensity held at a luminance setpoint taken from real footage (0.35, median of 27
  reference frames). Note its own warning: once converged, matching brightness is true by construction.
* `harness\tissue_score.py` and the frozen appearance bands from 27 real frames: a way to score Surgeo frames against
  real laparoscopy without fitting to them.
* `reference\nephrectomy_video\skill\video-to-surgical-simulation-annotation`: a skill for annotating a real
  operation video into steps, camera states and visible tissue. Could be pointed at real cholecystectomy footage.

## Not worth bringing

SOFA scenes (`.scn`), `scnbuild.py`, `surgctl.py`, `ct2tet.py`, `organgen.py` (parametric organs, superseded by
BP3D and CT), the mirror driver (it replays one annotated video), and all SofaUnity workarounds.

## Ties to the other thread

The thread working on the cholecystectomy (flicker, Calot sheet, jump check) owns the cholecystectomy scene files, so
nothing here touches them. The CT importer would be a new editor tool and an option on the scene builder. Two items
can go into that thread's checks whenever it suits: the sabotage run (fossa left intact, gallbladder must stay) and
the void probe. The hand-driven instrument rule applies to the VR hand physics: a grasp the hand drives must not also
be driven by a scripted path.
