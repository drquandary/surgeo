# Realtime cutting progress: 30 September 2026

Allocation reuse, wound-side indexing and local searches are installed. An opt-in isolated cut-and-surface worker is now implemented and tested; see [RealtimeCuttingWorker.md](RealtimeCuttingWorker.md). Full native/Burst cutting remains pending. The 90 Hz frame and latency budgets are still release gates.

Step 1 profiling is now complete. See [RealtimeCuttingProfiling.md](RealtimeCuttingProfiling.md): full searches dominate cut/reset time, repeated wound-side queries cause 126-152 ms stalls, and cut-surface synchronization can take 28-30 ms. The background design must include changed-surface construction and query indexing. CPU physics remains the initial backend.

## Measured results

Two rendered Windows Mono runs at 1600 x 900, RTX 4090, VSync off:

| Measurement | Original runs | Updated runs |
|---|---:|---:|
| Mean cut call, ms | 10.59, 10.67 | 8.16, 7.95 |
| Cutting-frame median, ms | 18.46, 18.52 | 16.06, 16.14 |
| Cutting-frame p95, ms | 49.54, 49.41 | 37.57, 32.03 |
| Whole-run garbage collections | 25, 25 | 18, 20 |

The updated lab still produces 3 kidney pieces and 2 liver pieces, a 6.4 mm opening, valid models and no inverted tetrahedra. Particle, tetrahedron and drawing counts match the original player.

In a separate .NET 8 ball replay, average cut allocation fell from 264,201-264,210 bytes to 91,437-91,460 bytes per call. Final model and drawing counts match, with zero invalid steps and zero final drawing gaps. Storage growth can still allocate about 3.15 MB in one call. This is not a zero-allocation kernel.

Hidden-window frame runs were rejected because captures were black. Unity Mono's thread allocation counter returned no usable values, so the lab reports it as unavailable. Allocation savings are measured on .NET only.

## Implementation

`VnCopy` and its inline four-particle record are value types. Cut/refinement workspaces, hull scratch data, constraint-share lists and drawing pieces are reused. Refinement drops dead node adjacency. Material logs and operation-local edge counts are cached. Drawing avoids empty interior pieces and a duplicate vertex update on topology-change frames.

No anatomy-specific cutting rules were added. Geometry, refinement, virtual-node separation and constraint formulas remain the same.

## Verification

- Core baseline: 234 passed.
- Updated Core after record conversion: 236 passed.
- Final .NET volumetric checks after constraint changes: 13 passed.
- Allocation-counter guard on .NET: both allocation tests passed.
- Unity EditMode: 10 passed.
- Full Unity PlayMode before the counter guard: 266 passed.
- Final Unity volumetric rerun: 11 passed, 2 allocation assertions ignored because the Mono counter is unavailable.
- Final Windows build: zero errors and zero warnings.
- Two rendered updated player runs completed and their images were inspected.

## Next stages

1. Replace remaining managed topology and scratch storage, avoid full slot scans, and measure capacity growth.
2. Run cuts against isolated worker data. Publish versioned changes and map new particles through current solver positions when committing. Preserve reset order, completion events, drawing consistency and safe disposal. Do not run the current live `Model.Cut` concurrently with the solver.
3. Compile the complete native kernel with Burst, check parity with the managed path, then measure desktop and Quest. A 1-3 ms cut target has not been established by measurement.

The existing drawing and solver jobs already use Burst. The topology cutting kernel remains managed C#, on the isolated worker when BackgroundCutting is enabled and on the main thread in the synchronous reference. No Quest performance claim is made. The historical allocation-stage results above remain separate from subsequent local-search and worker measurements.
