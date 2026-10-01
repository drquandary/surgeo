# Automated cutting checks

Current desktop player: SurgeoGpuDrawLab with GPU drawing and CPU physics. See gpu-drawing-results.md for measured results and remaining budgets. Previous players and the frozen synchronous reference remain preserved.

Quick runs 13 focused core checks. Full runs 250 core tests, 15 selected Unity checks, a fresh build and five sequential rendered replays with bracketing frozen controls. Benchmark measures an existing executable without test certification. Analyze reuses saved evidence. The runner checks source and baseline hashes, uses a project mutex, refuses to compete with this project's editor, and preserves XML, traces, captures and source/player receipts in a new evidence folder.

GPU geometry tests verify the actual vertex buffer through repeated cuts and negative detail bindings; runtime drawing performs no readback. Candidate flag -surgeo-gpu-deformation applies only to worker replays. Use a separate custom policy with -surgeo-reference-deformation for same-player CPU comparisons. Keep the PC awake and avoid heavy work during rendered measurements.

Validation: 20261001-090314-e25cbe1c. Comparison: regression_review. The evaluator keeps the existing 90 Hz, one-frame publication and drift/regression budgets; review findings do not certify a release. Captures still require visual review. The tools never automatically change code, accept candidates, promote baselines, revert files or schedule recurring work. No recurring automation is installed.
