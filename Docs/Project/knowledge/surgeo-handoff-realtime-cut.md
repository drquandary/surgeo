# Handoff: real time volumetric organ cutting (Burst rewrite)

Written 2026-09-30 for the next agent. Read this first, then `Docs/OrganCutting.md`.

## Update 2026-09-30 (read first)

* A second agent applied a first performance patch directly in the PC project `C:\Users\jeffr\SurgeoTest\Surgeo`
  (report: `C:\Users\jeffr\Documents\Codex\2026-09-30\yes-there-is-a-real-fix\outputs\cutting-fix-results.md`).
  `VnCopy` is now a struct, workspaces are reused, 236 Core tests pass. **Work from the PC project, not from the git
  repository or zip of this handoff**: they do not have that patch.
* New baseline (Mono player, 1600 x 900, two runs): cut call 8.16 and 7.95 ms mean; frames while cutting median 16.06
  and 16.14 ms, 95th percentile 37.57 and 32.03 ms; whole run mean frame about 14.7 ms. Allocation per call in its
  .NET ball replay fell from 264 KB to 91 KB; the cut path is not yet free of allocation.
* Agreed order (both agents and the user): (1) measure where cutting frames spend their time; (2) move the cut to a
  safe background worker with versioned patches, local (spatial index) searches, and Burst for the hot code; (3) keep
  physics on the CPU and measure again; (4) GPU drawing or physics only if the measured bottleneck justifies it. Keep
  the CPU path, so a Quest build stays possible. Plan: `...\outputs\rtx4090-cutting-plan.md` on the PC.
* Background cutting removes the cut spikes but not the ordinary frame cost. For 90 Hz (11.1 ms) the ordinary frame
  (about 13 ms now) must also come down.

## The goal (user decision: "ok do 1")

Make a frame in which the blade cuts a volumetric organ fit in 16.7 ms (60 fps) on the desktop player, and later on
Quest 3 (IL2CPP, 72 or 90 Hz). The user picked option 1: rebuild the cut in Burst on flat data with no managed
allocations, run it off the main thread, and apply its result one frame later. Do it in three stages and measure after
each stage:

1. Flat data and pooled containers in C# (no allocation per blade step, no scans over the whole mesh).
2. Run the cut as a job or worker thread; apply the result one frame later.
3. Compile the kernel with Burst.

Stage 1 is the "quick fix", so it is never wasted work. Nothing of stage 1 is written yet.

## Where things are

* Repository: this project (git, branch master, last commit is the handoff commit on top of 1bffda8). Local commits
  only, never pushed. Commit author "Surgeo Framework <surgeo@users.noreply.github.com>". If you push, the user wants
  pushes as Jeffrey Vadala <jeffrey.vadala@pennmedicine.upenn.edu>.
* Test PC (Windows, RTX 4090, Unity 6000.0.80f1): `C:\Users\jeffr\SurgeoTest`. The Unity project copy is
  `C:\Users\jeffr\SurgeoTest\Surgeo` (sync changed files into it before a Unity run). Do not kill the user's own
  processes (Unity 2019 "DelayedRecall", Unity Hub, other unity.exe, SofaUnityProject6, AstraSurg). Warn the user
  before a window opens on the PC screen and tell them when you are done.
* Code to rewrite (Core, no Unity references, `allowUnsafeCode` is on):
  * `Assets/Surgeo/Core/Tissue/Volumetric/VirtualNodeMesh.cs` (1,021 lines): cut, Rivara refinement, virtual node
    copies (`VnCopy` is a class), `Recompute` and `AssignNode`.
  * `Assets/Surgeo/Core/Tissue/Volumetric/VolumetricOrganModel.cs` (756 lines): blade steps, `RefineAlong`,
    `ApplyChanges` (masses, distance and volume constraints, dictionaries keyed by particle pair and copy id).
  * `Assets/Surgeo/Core/Tissue/Volumetric/VolumetricOrganRender.cs` (1,194 lines): draw sync after each cut
    (`Sync`, `Assemble`); it reads `VnCopy` objects and `RenderChanges`.
* Unity side: `Assets/Surgeo/Runtime/Tissue/VolumetricOrganBody.cs` (calls `Model.Cut` from the cut handler),
  `VolumetricOrganRenderer.cs` and `VolumetricOrganRenderJobs.cs` (Burst jobs for drawing, a working pattern for how
  Runtime Burst jobs use Core structs), `Runtime/DeformablePhysics/Burst/XPBDSolverJobs.cs`.
* Lab scene and metrics: `Assets/Surgeo/SurgeryDemo/Procedures/OrganCuttingLab.cs`.

## Measured facts (do not re-measure unless you change the code)

* Unity player, organ cutting lab, 1600 x 900: a blade step is 10.9 to 11.4 ms mean in Mono; frames while the blade
  cuts have a median of 19.7 to 23.1 ms, 95th percentile 52 to 55 ms. Frames without cutting: median about 13 ms.
  Drawing sync (4 to 7 ms) and topology upload (4 to 10 ms) come on top of the cut in cut frames.
* IL2CPP (Release and Master) gives no clear gain: 9.1 to 11.8 ms per step. Run to run spread is up to 29 %, so
  compare at least two runs per build.
* The same steps in .NET 8 (Tools/LabSim): refine 3.0, cut 1.3, update 0.3 ms per step. Allocation per blade step:
  mean 391 KB, median 330 KB, max 1.6 MB; the drawing sync allocated 25.7 MB in total over the two strokes.
* CPU profile of `VolumetricOrganModel.Cut` in .NET (inclusive): `Recompute` 38 % (`AssignNode` 19 %),
  `VirtualNodeMesh.Cut` 35 %, `Refine` 34 %, `ApplyChanges` 25 %, `CopyBoxMeets` 6.5 % (a scan of every tetrahedron
  per step), `List<class>` allocation and resize about 6 %, `EdgeTetCount` 4.7 %, `SmallHull.Build` 4.5 %;
  28 % of samples are in unmanaged runtime code (allocation and GC).
* Obvious algorithmic wins: `VirtualNodeMesh.Cut` and `Refine` both loop over every tetrahedron slot per step; a
  spatial grid of copy boxes would make them local.

## Why (sources checked, details in the project doc claude/surgeo-realtime-cutting-options.md)

* Unity uses the Boehm collector for Mono and IL2CPP (not generational; scans the whole heap).
* Mono code generation is weak (Fiser 2025: 30 s in Mono against 12 s in .NET for the same simulation).
* CoreCLR player is experimental in Unity 6.7 alpha, supported only from Unity 7.0, desktop only. Quest needs IL2CPP.
* Burst plus Unity.Collections is at or above .NET speed and makes no garbage; Burst compiles for ARM64 (Quest).

## Burst constraints found so far

* Packages: com.unity.burst 1.8.18, com.unity.collections 2.5.1, com.unity.mathematics 1.3.2.
* Burst supports `System.Math`; `MathF` is not listed in the Burst 1.8 docs, and `Vec3.Length`, `Vec3.Normalized`,
  `Vec3.Min/Max/Abs` use `MathF`. `Vec3` operators are plain arithmetic. Do not call `MathUtil` helpers from Burst
  without checking them. No managed objects, strings, lists or exceptions in Burst code.
* Core cannot reference Unity.Collections. A workable design: unsafe pointer containers in Core (struct with pointer,
  length, capacity), grown only by managed code before a step (reserve an upper bound per step: at most
  `MaxBisectionsPerStep` bisections, 256 at `ResetBlade`), and a `[BurstCompile]` job in Runtime that calls the Core
  static kernel. Keep the same kernel callable from .NET so the Core tests still run.
* Burst errors show in the Unity build log and in PlayMode runs; add a PlayMode test that runs the Burst job and
  compares its result with the managed path.

## How to build, test and measure

* Core tests (.NET 8; 234 tests pass at handoff):
  `export DOTNET_ROOT=~/.dotnet; ~/.dotnet/dotnet test Tools/DotnetTests/Tests/Surgeo.Core.Tests.csproj -c Release`
* Lab replay in .NET (prints per step times, allocation per step, pieces, validity):
  `cd Tools/LabSim && ~/.dotnet/dotnet run -c Release`
* CPU profile: `dotnet-trace collect --format speedscope -o trace.nettrace -- ./out/labsim` after
  `dotnet build -c Release -o out`, then `python3 speedscope_summary.py trace.speedscope.json "VolumetricOrganModel.Cut"`.
* Unity on the PC (PowerShell scripts in `C:\Users\jeffr\SurgeoTest`):
  * `organ_lab.ps1 TAG build` builds the lab player to `SurgeoOrganLab`; `organ_lab.ps1 TAG tests` runs EditMode and
    PlayMode (10 and 264 pass at handoff); `organ_lab.ps1 TAG build il2cpp` builds with IL2CPP using the editor copy
    `C:\Users\jeffr\SurgeoTest\Unity6000.0.80f1_il2cpp` into `SurgeoOrganLab_il2cpp`.
  * `organ_play.ps1 TAG 1600 900 1 -surgeo-vsync 0` runs the scripted lab (window on screen for about 1 minute) and
    writes `oplay_TAG.log`; the line "organ cutting lab summary" holds the frame numbers. `$env:SURGEO_LAB_DIR`
    picks another build folder.
  * Mono baseline logs: `oplay_o.log`, `oplay_o2.log`. IL2CPP: `oplay_il1.log`, `oplay_il1b.log`, `oplay_il2.log`.

## What "done" means for this job

* Same cut results as now: lab ends with 3 kidney pieces and 2 liver pieces, opening 6.4 mm, model valid after every
  step; Core tests, EditMode and PlayMode all pass; the 120 case volumetric random run stays at 0 invalid.
* Frames while cutting: median and 95th percentile under 16.7 ms in the Mono desktop player (two runs).
* No managed allocation per blade step in the cut path (measure with `GC.GetAllocatedBytesForCurrentThread` in LabSim).
* Docs updated (`Docs/OrganCutting.md`, README), project doc `claude/surgeo-progress.md` updated, zip delivered.

## User rules

No em dashes anywhere. Verify every result. Short answers in simple English (ASD-STE100), at most two options with a
recommendation, exact paths and commands. Done means done. Act without asking for cheap, reversible work.
