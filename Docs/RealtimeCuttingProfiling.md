# Realtime cutting profiling completed: 30 September 2026

Work was performed on this patched PC project. The earlier allocation improvements remain installed. This pass adds measurement; background cutting and a complete native/Burst cut kernel are still pending.

Update: query indexing and conservative local search are now installed and validated. See `RealtimeCuttingLocalSearch.md` and the Codex task's `outputs/local-cutting-results.md` for the new replay comparison. Measurements below describe the earlier profiling baseline.

## Measured priorities

- About 71% of cut/reset time was in refinement search and blade scan/intersection phases. The blade scan visited 9,637,209 live copies per replay; only 24,312 passed the blade bounding box.
- Two batches of wound-side queries took 125.89 ms and 152.23 ms. `SideOf` repeats full slot searches; a maintained particle-to-copy index is required, preserving opposite wound-side classification and first-copy semantics.
- Drawing synchronization reached 28.12-30.01 ms in two clean captures. Move changed cut-surface construction into the isolated worker along with cutting, then apply a small patch.
- Three fixed steps in slow frames amplified physics cost. Ordinary frames with one fixed step averaged 6.71-6.81 ms in the soft-body manager and 4.88-4.89 ms in CPU drawing updates.
- Ordinary-frame medians were 13.16-13.35 ms. The 11.1 ms budget for 90 Hz is not met. GPU frame p95 was about 13.1-13.3 ms in the same clean captures, so later rendering profiling is also needed if those tails persist.

## Validation

Seven sequential rendered 4090/DX11/1600x900/VSync-off replays completed. All retained 269 cuts, 3 kidney pieces, 2 liver pieces, 6.4 mm opening, valid models and zero inverted tetrahedra. The existing 236 .NET tests passed; the new profiling parity test passed on .NET and Unity PlayMode. Final profiling/allocation checks passed all 3 targeted .NET tests. The Windows profiling build had zero errors and warnings.

Unity allocation bytes were unavailable in these release captures and are reported as -1. Do not claim zero managed allocation. The native thread allocation tests remain validated on .NET.

## Next work

Next implement an isolated/versioned cut-and-surface worker and native/Burst worker kernels, building on the installed query index and local candidate search. Retain CPU physics and remeasure. Add GPU drawing only if needed; GPU physics remains a separate, larger decision. Do not run the current live model concurrently with physics, and do not replace this patched project with an old handoff archive.

## Evidence and reproduction

Full report, profiling player, raw CSVs, analysis and source package are in:

`C:\Users\jeffr\Documents\Codex\2026-09-30\yes-there-is-a-real-fix\outputs`

Read `cutting-profiling-results.md`. The `SurgeoProfilingLab` player accepts `-surgeo-cut-profile ABSOLUTE_OUTPUT_PREFIX`; `-surgeo-profile-minimal-diagnostics` removes intermediate full geometry checks while preserving the final summary validation. These flags are optional. The normal player path leaves probes disabled.

Spans are inclusive. Do not sum parent/child timings. Frame deltas are matched to completed phase buckets. GPU timings are delayed, separate samples. The analysis retains non-boundary spikes, including wound queries; it does not certify 90 Hz or Quest performance.
