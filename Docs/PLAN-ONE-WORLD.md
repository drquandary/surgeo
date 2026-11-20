# One world: finish the Dissectible Anatomy method, for any CT scan and any surgery

Plan, 2026-11-19 (revised the same day: fix, don't rebuild). Branch `one-world` (worktree `D:\SurgeoWork\Surgeo-world`),
from `surgeo-full` ceba03d3. Defects referred to by number are in `Docs/OPEN-DEFECTS.md`.

## Decision, 2026-11-20: option C (a clean particle path in this repo)

After waves 10-19 a review (Fable 5.2 advisor) found the old soft bodies load-bearing under the world (TryBuild needed
one, every call took one as its handle, cuts came through CuttableObject) and most seam defects in that hybrid (the
drawn duct piece after the specimen is out, grasps blind to what they hold, cut ends snapped back onto a sheet). The
owner chose **C, built fast**: a clean path where tissue is the world's particles alone, behind a boundary the code
checks, with the surgeon's layers moved onto it one by one. Nothing is deleted; the old path is frozen (no new flags or
fixes) and keeps running the existing scenes as the reference.

| Piece | State |
|---|---|
| `ITissue` (points at rest/now, grasp, release, clip, cut sweep, pieces, bag, take out, release bed) | done (be87ce1a, 1ffcea6d) |
| `WorldTissue`: a tissue from data (closed rest mesh, main/fine, pins) | done (be87ce1a, e4c6ca62, 3f46a5ae) |
| DissectWorld built from data, no old body (data mode); Grasp/Clip by organ; Cut, TissuePieces, BagTissue (hold on the bag bit), ReleaseGlueAlong | done, compiled, not yet run |
| Plan verbs on the handle (`LapSurgeonBase.PlanWorld.cs`): grasp, clip, divide, divide_sheet, dissect_off, bag, look, suction; release, PlanNow, checks | done (5d0192ce, 1ffcea6d), not yet run |
| Boundary: `Tools/Regress/boundary_check.py` over `clean_path.txt` | done |
| Jump probe on world tissues | done (614f1e52) |
| Data builders emit WorldTissues (`-surgeo-world-clean` at the scene build) | in progress |
| First run: the splenectomy from case.json with no old body (w23) | queued |
| Surface probe on world tissues; the Calot bench (the chole from data); CT patients on the clean path | next |

Kill or switch: thin tissue as pure particles not acceptable on the bench by the end of week 3 (keep one adapter for
sheets and tubes); the splenectomy not playing on the clean path by the end of week 4 (back to A with benches and three
runs a test).

## Goal

Load any CT scan and play any surgery on it without writing new C# for the patient or the operation. A patient is a
data folder and a surgery is a procedure file. All tissue is particles in one GPU solver, done the Dissectible Anatomy
way (McGraw and Myers, Purdue, SIGGRAPH 2026 Real-Time Live!; code `temcgraw/dissectible_anatomy`, built on the PC at
`D:\DissectAnatomy`). Real time is judged at every phase. The budget is a median of 33.3 ms a step on the 4090.

## Fix, don't rebuild

The particle world is close. Drawn jumps fell from about 7,900 (dw18) to 342 (dw54), and the chole runs all 19 steps.
This plan finishes that work. It does not start over.

**Stays as it is (working, the base for everything below):**

- The DissectWorld solver: lattice shape matching (Region/Goal kernels), splats bound to particles, the shell and
  inside splats, cut-face splats and kerf.
- Cuts on particles (blocks split along the sweep, worked off within 10 ms a step), bagging and the specimen logic
  (dw28 to dw50).
- Every jitter fix since dw18: the speed cap, the fine-vs-world contact distance, the lagged sheet links and clip holds
  left out, the origin skip, and the long-frame fixes.
- The CT world: `DissectWorld.Ct.cs`, `CtWorldColours.cs`, `CtSplatOrgan.cs`, and patient s1086 on the solver
  (10 organs, 809k particles, about 3 ms of solver a step).
- The CT tools: `ct2splat.py`, `ct_body.py`, `vessels.py`, `ct_case_to_surgeo.py`, `Tools/CtPatient`.
- The procedure runner: ProcedureScript, the verbs and the port planner (ag5 played 19 of 19 actions).
- The scenes, the scene builders and the regression gate (`Tools/Regress`, baseline fs1+fs2).

**How a change goes in:**

1. Every change is behind a run flag. The old path stays the default.
2. The new path becomes the default only when it beats the old one on the gate.
3. Old code is not removed in this plan. Removing anything needs the user's OK first.
4. Git keeps every branch and commit, on the PC and on github.com/drquandary/surgeo.

**Work in other branches, not in one-world (checked 2026-11-20).** Each branch has one commit one-world lacks: the
snapshot of its worktree's uncommitted edits made before the GitHub push (2026-11-18 and 19).
- app-world `ae22fcb0`: A9's fix (LiningFlatClearsSoft). Brought over, opt-in; A/B w15.
- ct-patient-import `0f30b186`: already in one-world (the squash spread, the field tolerance flags, ClipAudit's soft
  checks; one-world's ClipAudit is newer).
- v2-sdf `fae90ca8`: XPBD soft contact in every substep with held particles kept (SoftContact.cs +228,
  XPBDSolverJobs, SoftBodyManager, SoftBodyObject, SheetAnchors, RestFieldSkin.compute). Not in one-world; it
  conflicts in XPBDSolverJobs and SheetAnchors. The old soft bodies still ride on the world, so it may matter for
  their contact; to merge behind its flag (`-surgeo-soft-contact-held-stays`) with the user's say.
- surgeo-platform-20261004 `d845712e`: InstrumentContactRuntimeTests.cs and Docs/InstrumentContactEngine.md (tests
  and notes only).
- dx-world: two performance-test settings files. ct-world, ct-splat, lsm-dissectible, surgery-agent-2: no source.

Each item below is marked **fix** (repairs a working piece), **add** (something that does not exist yet) or **swap**
(a second way to do a working thing, kept only if it wins).

## Where the port is not the paper yet

| The paper | Ours today | Defects |
|---|---|---|
| Collision grid built by count, prefix sum and fill, with no cell limit | 8 slots a cell (`GS 8` since dw24; the chole's over-full cells went from 55,000 to 0). The cap still bites on the fine lattice for solid bodies (appendectomy ileum: 2.5 to 4 million over 150 steps), worked around with `-surgeo-dissect-world-coarse-bodies` | A7 (appendectomy) |
| Every organ is particles; only a box is static | Small bowel, omentum and mesentery are meshes, not in the world. Some organs are static fields | A1, A5, A6, A8 |
| Gravity moves tissue | World gravity is 0; the tilt is a drive (`_Info` bit 9) that does not reach the bowel | A6 |
| Grabbing moves the particle directly | Grasps go through the old XPBD bodies' hold points (Embed/Gather), read back 1 to 2 steps late: the same lag bug already fixed for sheet links (dw27) and clip holds (dw32) | A7, A11 |
| Cutting, fracture and peeling on the GPU | Cutting on the CPU: fine on the coarse lattice, but 5 to 12 s frames on the fine lattice. No tearing or peeling | A2, A4, B3 |
| One resolution of bulk tissue | A second, fine lattice for thin tissue, coupled one way | A2, A7, A8 |

## Progress (updated as work lands)

| Item | State (2026-11-20) |
|---|---|
| 0 Base on D: | Worktree `Surgeo-world` (build) and `Surgeo-dev` (edit). Chole reproduces the fs1+fs2 floor (w0); ct, app running. `regress_run.py` (Python; PowerShell hangs on the PC), `csc_check.py`, `hlsl_check.py`, `compare_runs.py`. Timing runs without vsync. New metrics: the world's own overlap of two organs |
| 1a Collision grid | **Default** (`grid count`): no cell cap, over-full cells 0, deep overlaps fewer, no extra cost (w1grid). Solid bodies on the fine lattice are still worse (w2grid), so the ileum stays coarse |
| 1b Tilt | **Default** `tilt-gravity 0.2` (slightly fewer jumps and overlaps). 0.5 adds nothing: the bowel still lies on the field after the tilt (A6 open; not a matter of force). Since the bowel went into the world (wave 4) the chole's bowel is off the field after the tilt (w9chole stills 06-07). The appendectomy's is not: the slide's anchor at the ileocaecal junction leaves the proximal ileum on the scope's line; `-surgeo-lap-app-anchor-mm 15,45`, run w21 |
| 1c Grasps and clips | Clips: **default** `clip-squeeze` (clips tighter on the tubes, A11). Grasps on particles: v1 swung held tissue through the lining, v2 took the fundus 11 mm behind it (the scripted jaw goes into the wall past the lining field's band); v3 slips at 0.8 mm a substep (run w4) |
| 1d Cut, tear, peel | **Default** `cut-fast`: the same cut in half the time (chole 29 to 15 ms a sweep, app 97 to 40), from a splat index and a plane test before the quad test. The app's sweeps still cost 24 to 73 ms during the mesoappendix bites (the search grows; to look at). No tearing or peeling yet |
| 1e Thin tissue | Not started |
| 2 Missing tissue | **Default**: the small bowel in the world in both scenes (A1 fixed: no lattice or stripes). Gall bladder stretch while attached 8.4 mm (A2's target). Omentum and mesentery still meshes |
| 3a One command | Done: `Tools/Patient/build_patient.py` (ct2mesh with the dataset's masks or TotalSegmentator, then the Surgeo frame, QA report and preview). Four unseen TotalSegmentator patients built (s1233, s0461, s1336, s0912; 10 organs each, all usable); all four played the whole cholecystectomy (19/19) with no hand edits, at rest 0 overlapping pairs and 0.1 mm drift (w1pat). Timing runs with vsync off: w4pat |
| 3b-3d | 3b: `--anchor-at neck` (the CT gall bladder's neck onto the atlas's, so the cystic duct has the atlas's 21 mm; with the centres together it came out 11 to 15 mm). A/B on the four patients (w5neck): ducts 13 to 15 mm and a real neck and duct at the critical view, but two fundi in the wall under the costal margin (behind the lining 1,416 and 1,436). Fix: FundusOffWall in the chole builder. w10: behind the lining 272 and 270, but s1336n's turn towards the scope hid the critical view; turned the way that least hides the triangle (c10d7660), run w20; then the default if it wins. `build_patient --reuse` re-anchors without ct2mesh |
| 4a Procedures as data | Done for two surgeries: the chole (w3data: 10 steps, 19 actions, all played) and the appendectomy (`Tools/Harness/cases/appendectomy`, run w6). The binder takes places on structures (`appendix@1`), picks the nearest of several bodies, orders a sheet's lines |
| 4b Setup from data | Written: `LapDataCase` (`-surgeo-lap-case data:PATH/case.json`, editor) with three builders (organ, tube, sheet) and `LapDataSurgeon` (plays only the description; generic clips, ties, bag). First case: a laparoscopic splenectomy no C# knows (`Tools/Harness/cases/splenectomy`), on the atlas and on CT patient s1233: run w7. Atlas 10/10 with checks 0 (w7, w9); CT s1233 9/10 (w9: the bag refused, the ligament not parted). Ports were the chole's mirrored and ran through the stomach and along the wall: new sites (w14, w16) and ports chosen at the scene's build against the anatomy, `-surgeo-data-auto-ports` (w17). Sheets marked `Through` (a ligament) are gone over until they part |
| 4c Generic checks | Written: after a played description, per structure pieces, incisions, divided, closed; totals gated by regress.py (`plan_not_done`, `plan_not_through`, `plan_unclosed`, `plan_collateral`). A tube no case knows is cut until it is in two |
| 4d Harness | Done: Surgeo MCP server (14 tools) in `.mcp.json`, skills `surgeo-procedure` and `surgeo-run`, offline validator ProcCheck |

## Phases

### Phase 0: base on D: (start)

- Worktree `D:\SurgeoWork\Surgeo-world`, branch `one-world` (done 2026-11-19).
- Copy the ignored data from `D:\SurgeoWork\Surgeo-ctworld`: BodyParts3D meshes (293 MB), `SampleModels/CtPatients`
  (53 MB) and `Generated/Patients` (58 MB). Seed `Library` from there too, which saves about 30 minutes on the first
  import.
- Build the three scenes and run `regress.ps1 TAG chole,ct,app build`. The result must reproduce the fs1+fs2 baseline
  from a D: tree.
- Two **benches** cut from the existing scenes for fast loops (minutes, not 40 minutes a scene), scored by the same
  metrics as `regress.py`:
  - **Calot bench:** liver bed, gall bladder, cystic duct, cystic artery, peritoneum and one bowel loop, with tilt,
    fundus grasp and pull, clip, cut, and peel off the bed.
  - **Bowel bench:** the appendectomy's ileum and caecum under tilt, and a grasper running the bowel.

**Exit:** the baseline is reproduced, and both benches run and log their metrics.

### Phase 1: finish the paper's core in the current scenes

- **1a Collision grid (fix, small).** Port the paper's count, prefix sum and fill grid in place of the slot cap. One
  kernel and one buffer change; the collision loop reads a range instead of slots. Then solid bodies can go back on the
  fine lattice without overflowing.
- **1b The tilt moves the bowel (fix, A6).** Give the tilt to the stomach, colon and bowel particles. Try rotated
  gravity (the paper's way) behind a flag; the tilt drive stays the default until gravity beats it on the bench.
- **1c Grasps and clips on particles (fix, A7, A11).** The jaws take the particles inside them directly, inside the
  substeps, with no read-back lag. Clips squeeze particles again (they stopped when their lagged holds were left out in
  dw32). The hold-point path stays behind a flag.
- **1d Cut, tear and peel (add).** The CPU cut stays for the coarse lattice. Port the paper's GPU cut
  (`set_cut_dist`, `region_cut`) for the fine lattice, where the CPU cut stalls (A4, B3). Add the paper's fracture
  (tissue tears past its limit) and delaminate (release the gall bladder from its bed as a peel, A2). Those two don't
  exist today.
- **1e Thin tissue (fix first).** First try making the current fine lattice two-way, so it pushes back on the coarse
  tissue. Only if that fails on the Calot bench, try sheets and tubes as particles with XPBD distance and bending
  constraints.

**Exit** (gate on all three scenes):

- soft in static, behind lining and drawn jumps below the baseline;
- gall bladder stretch under 10 mm, with no spike in inverted elements (A2);
- appendectomy step 10 under 33 ms (A4, B3);
- nothing else worse, and the frame median no worse than the baseline.

**Addresses:** A2, A4, A6, A7, A11 and B3, plus part of A8.

### Phase 2: add the missing tissue to the world (add)

- Put small bowel, omentum and mesentery into the world as particle bodies, the same way stomach, duodenum and colon
  went in (e6dab4f7), with their attachments as shared blocks (A1, A5, A6).
- Today the lining exists three times: a mesh, a field and a pinned particle shell. Only if the "behind lining" count
  stays high after Phase 1, make the particle shell the one that collides.
- Dark wedge (A3): the camera clear colour shows through a hole in the lining as organs fall away in the tilt. It is
  gone in the CT world, where the CT torso closes the cavity. Fix it as its own rendering item.

**Exit:** tools pass through the bowel 0 times (A5), and bowel, colon and stomach leave the field in the tilt (A6).

### Phase 3: any CT scan (builds on the CT world; Python, offline, runs alongside Phase 1)

- **3a One command:** `Tools/Patient/build_patient.py SCAN` (NIfTI or DICOM) runs TotalSegmentator (total,
  tissue_types, body) and the existing `ct_body.py`, `ct2splat.py`, `vessels.py` and `ct_case_to_surgeo.py`. It writes
  the case folder that `DissectWorld.Ct.cs` already loads. Today s1086 was made by running those steps by hand.
- **3b Completion,** for what a CT does not show:
  - peritoneum as a shell on the cavity boundary;
  - omentum and mesentery from the fat inside the cavity (tissue_types);
  - attachments from label contact faces, typed by a pair table (liver/gall bladder = bed, colon/wall = Toldt's
    fascia, and so on); `ct2splat.py` already makes glue where two organs touch;
  - vessel trees grown (`vessels.py`, as for s1086);
  - small structures (cystic duct and artery, CBD, appendicular artery, ureters): today these come from BodyParts3D,
    shifted to the CT. Make that fit automatic, from anchor organs.
- **3c QA:** a report and preview images per patient. Anything filled from a template or rule is marked, so it's
  clear what is the patient's own anatomy.
- **3d Setup from the patient:** the anchor, port sites and starting camera are derived from the patient. Today they
  are constants: 8 to 23 hard-coded vectors per scene builder.

**Exit:** at least three public TotalSegmentator cases never used before build with no hand edits, load at rest with
0 overlaps and under 0.1 mm drift, and run in real time at rest.

### Phase 4: any surgery, with Claude Code as the harness

- **4a Procedure file:** it names anatomy by structure (resolved through the patient's structure table) and uses the
  existing verbs: grasp, retract, release, divide sheet, clip/ligate, divide, dissect off, bag, suction and look. Add
  dissect plane (peel A from B) and energy seal. Today 12 case hooks (`PlanClip`, `PlanBag` and so on) are C# per
  surgery. Make each generic, with the chole's own code kept as the reference until the generic one matches it.
- **4b Setup from the procedure and the patient:** patient position, port triangulation to the target, a tool per
  port, and the camera. Today each case is C# (`FullBodySurgerySceneBuilder.Lap*`, 270 to 636 lines), and most of it
  is the case's soft bodies made by its own geometry code (`AppendixWallSurface`, the Calot sheet, the duct and artery
  lines). The way to data:
  1. lift that code into three reusable builders: a tube's wall from an atlas or CT part (with its centre line), a
     solid organ from a part, a sheet between two parts (a fold of peritoneum: mesoappendix, Calot's peritoneum, the
     gastrosplenic ligament);
  2. a `DataCase` that reads a case file (target structures and their builders, which organs the tilt moves and which
     way, port count and sizes) and calls them, with ports placed by triangulation to the target (3d) and the scope's
     views from the target's place;
  3. the same file then serves as the procedure's anatomy file (4a: names, kinds, lines), so one case file per surgery
     plus one procedure file is the whole surgery.
- **4c Generic checks for every procedure:**
  - structure divided (particle graph connectivity);
  - specimen free;
  - collateral damage (cuts or grasps on tissue that isn't the target);
  - a vessel cut without a clip;
  - tissue torn past its limit;
  - tools in tissue;
  - frame cost.

  `regress.py` reads these as well as the chole-only lines (the gall bladder census).
- **4d The Claude Code harness.** No API key and no model call inside the game: Claude Code is the writer and the
  operator.
  - **Surgeo MCP server** on the PC. Tools: list patients; a patient's inventory (structures, tools, ports; from
    `-surgeo-agent-plan-dump`); validate a procedure; build; run a patient and procedure with or without recording;
    run status; the gate result; step stills (`-surgeo-step-shots`). It wraps the scripts that exist now
    (`dw_build.ps1`, `dw_run.ps1`, `regress.ps1`) and keeps the PC lock (`pc_busy_*.txt`).
  - **Surgeo skills:** how to write a procedure file (verbs, structure names, the checks), and how to build, run and
    read a gate.
  - **A mod:** a panel beside the chat with the PC lock, the run in progress and its gate lines.

  This can start now: the MCP server only wraps scripts that already work. The same harness speeds the build, run and
  gate loops of every other phase.

**Exit:** lap chole, lap appendectomy and diagnostic laparoscopy (C1) run from procedure files with no case C#, and
each passes the gate. A procedure written by Claude Code through the harness from a one-line description passes too.

### Phase 5: proof of generality

- **5a Blind test:** a CT never seen plus a surgery never coded (for example lap splenectomy or lap left nephrectomy),
  with only a patient folder and a procedure file. It must finish, pass the generic checks, and run in real time.
- **5b Docs:** regression baselines per patient and procedure made automatically, and the docs and OPEN-DEFECTS
  updated. Old code paths that lost on the gate are listed for the user to decide on; none are removed without the
  user's OK.

**Exit:** the blind test passes with no code change.

## Order and parallel tracks

| Track | Work | Needs |
|---|---|---|
| A, solver | 0, then 1a to 1e, then 2 | the PC's GPU for runs |
| B, CT pipeline | 3a to 3c now; 3d after Phase 2 | Python, offline |
| C, harness and procedures | 4d (MCP server, skills, mod) now; 4a to 4c after 1c settles grasps and clips | the csc compile check, no Unity |

The PC has one GPU, so runs go one at a time (`pc_busy_*.txt` locks). Code can be written in parallel.

## Speed rules

- Benches first (minutes). Full scenes only at the end of a phase, following the user's rule: batch the build, few full
  runs.
- Compile without Unity (the csc script) before every build.
- Timing runs without recording. The recorded run is only for the end-of-phase video.
- Each sub-phase is one branch off `one-world`, merged after its gate (`Docs/WORKFLOW.md`).
- OPEN-DEFECTS is updated in the same commit as the fix.
- Nothing runs on E:.

## Risks

- **Cost:** more tissue in the world raises the particle count. The CT world ran 809k particles at about 3 ms of solver
  a step (cw2). Use the coarse lattice where tissue is bulky.
- **Thin tissue** is settled on the Calot bench in 1e, not guessed.
- **What a CT cannot see** is filled from rules and templates. It is plausible, not the patient's own anatomy, and QA
  marks it.
- **Not physically validated.** The paper's author says the same of his work. It is good for practising the motions,
  not for force numbers.
