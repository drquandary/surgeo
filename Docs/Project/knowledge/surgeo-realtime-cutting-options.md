# Real time organ cutting: options (2026-09-30)

Problem: in the Unity player, one blade step of the volumetric cut takes about 11 ms (Mono) and 9 to 12 ms (IL2CPP). The same code takes about 3 to 4.5 ms in .NET 8. Frames while cutting have a median of about 20 ms (budget 16.7 ms; Quest 3 needs 13.9 or 11.1 ms).

## Measured in this project
* IL2CPP gives no clear gain (round 8b; see claude/surgeo-progress.md).
* Allocation per blade step (.NET replay of the lab incision and deepening, 86 cut steps): mean 391 KB, median 330 KB, max 1.6 MB. Render sync allocated 25.7 MB in total. .NET ran 8 gen 2 collections in this short run.
* Code to port: VirtualNodeMesh.cs (1,021 lines) and VolumetricOrganModel.cs (756 lines) hold the cut; VolumetricOrganRender.cs (1,194 lines) holds the draw sync. Together they have about 63 new List, 23 new Dictionary and 17 new HashSet sites.

## Why Unity is slower (sources checked)
* Unity uses the Boehm collector for Mono and IL2CPP: not generational, it scans the whole heap per collection (Unity manual, dotnet-garbage-collection, 6000.1).
* Mono code generation is weak: the same simulation ran 30 s in Mono and 12 s in .NET (Fiser 2025, https://marekfiser.com/blog/mono-vs-dot-net-in-unity/).
* CoreCLR player: experimental in Unity 6.7 Alpha 2, "not supported"; fully supported player targeted for Unity 7.0; Android not mentioned (https://discussions.unity.com/t/coreclr-scripting-and-serialization-update-june-2026/1723299). Quest must use IL2CPP.
* Burst plus Unity.Collections (i9-12900K): HashMap Contains 1M, Dictionary 9.07 ms against UnsafeHashMap 1.91 ms; List Add 1M, List 1.53 ms against UnsafeList 0.50 ms (https://docs.unity3d.com/Packages/com.unity.collections@2.3/manual/performance-comparison-containers.html).

## How other simulators do it
* Cutting topology on CPU threads, overlapped with the solve: Jia et al. 2015 (doi 10.1007/s11548-014-1147-0), Jia et al. 2017 (doi 10.1111/cgf.13162), Wang et al. 2023 (doi 10.1016/j.cag.2023.05.013).
* Mobile VR (Quest class) accepts a short delay after each cut and runs the geometry on threads: Kamarianakis et al. 2021 (arXiv 2108.05281).
* Survey: Wu, Westermann, Dick 2015 (doi 10.1111/cgf.12528).

## Recommendation
Rewrite the cut kernel as Burst code on flat arrays with no managed allocations, and run it as a job that overlaps the frame; apply the result one frame later. Estimate (not measured): 1 to 3 ms per step, off the main thread; works on Quest (Burst compiles for ARM64 under IL2CPP). Do it in stages and measure after each: (1) flat data and pooled containers in C#, (2) job with a one frame delayed apply, (3) Burst.
