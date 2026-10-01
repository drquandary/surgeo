# Isolated cutting and cut-surface worker

30 September 2026. Installed in the authoritative patched PC project. This checkpoint moves the managed cut algorithm and changed-surface construction into a persistent, isolated CPU thread. The native/Burst cutting rewrite remains pending. Physics and Unity mesh uploads remain on the CPU.

## Ownership and publication

`VolumetricCutWorker` forks the committed model once. The worker owns its mesh, particle arrays, constraint arrays, surface caches and reusable transaction packet. Immutable source geometry is shared. It never calls Unity APIs or writes the live simulation state.

The Unity thread captures committed particle poses only while the worker is idle. One transaction can be outstanding per organ. Once computation and surface assembly finish, the producer freezes its packet and buffers until acknowledgment. `VolumetricOrganBody` commits in LateUpdate, after SoftBodyManager has completed its FixedUpdate jobs and before VolumetricOrganRenderer uploads its mesh. It never waits for a running cut.

A transaction checks mesh, particle, structural-constraint and topology versions before mutation. It replays particle births/retirements and constraint edits in their original order, publishes changed tetrahedra and rest nodes, applies final mass shares and exchanges prepared render buffers. Existing particle poses, previous positions and attachments stay live. New particles interpolate the **current** parent positions and velocities through recorded birth weights. Current pinning is respected. The topology and its prepared drawing become visible together.

Disposal cancels publication without joining a running geometry calculation. Old worker storage remains isolated until its thread exits. Rebuild clears the queue and creates a fresh model and worker. Stale topology or worker exceptions halt the worker visibly; they do not commit an obsolete result or silently run the heavy cut on the main thread. Releasing the worker restores derived indices for synchronous cutting. A renderer that resumes synchronous construction reconstructs its mutable piece cache from the committed model.

## Requests and completion

`SoftBodyObject.ApplyCut` returns false for a queued request and sets `CutResult.Pending` and `RequestId`. Acceptance is not an incision. `CutCommitted` reports completion; `Incised` fires for successful cuts after commit. Callers that need final geometry must wait for completion or `CuttingPending` to clear. The scripted lab drains pending work before wound measurements and piece lifting.

CuttableObject retains the submitting tool's sweep metadata and publishes its Cut event after commit. ScalpelTool forwards matching committed events to its cut/procedure and haptic hooks. Positive CutEvent.RequestId identifies asynchronous completion and prevents duplicate reporting when the synchronous path is used. Queuing alone does not advance cut counts or emit successful-cut feedback.

Sweeps and blade resets use one FIFO ring of 256 entries. Full queues reject requests with an explicit error and overflow counter. A reset that cannot be accepted raises an error. Inputs are not silently dropped.

The original blade-travel gate is shared through `BladeTravelAccumulator`. Travel-only or degenerate requests stay in FIFO order but are acknowledged together when prior work completes, without a worker round trip per request. A cutting request carries the same accumulated starting blade segment the synchronous algorithm uses. Actual cutting sweeps and reset refinement remain ordered worker operations. This removes the artificial queue caused by spending one rendered frame on every sub-threshold input.

## Measurement

Enable the lab worker with `-surgeo-background-cutting`. Force the reference with `-surgeo-sync-cutting`. The general component remains opt-in while release gates are evaluated.

`-surgeo-cut-profile <prefix>` records main-thread frame phases and separate `<prefix>.<organ>.worker.csv` files. The latter include request IDs, reset/incision/geometry flags, enqueue/dispatch/commit/mesh-upload frames, queue wait, pose snapshot, worker cutting, worker surface preparation, commit and request-to-mesh-upload latency. Metadata reports trace overflow, maximum queue depth and faults. A trace can fill without stopping cutting; its overflow flag makes incomplete evidence explicit.

Main-thread `CutSnapshot` and `CutCommit` measure live handoff work. Worker phase callbacks are thread-local, so they cannot contaminate the frame profiler. Worker execution and request latency are reported in the worker CSV; the reserved WorkerCut/WorkerSurface/CutLatency frame columns remain zero. Inclusive phases must not be summed with their children. WorkerQueueDepth in frame CSV is a sum of per-organ pump samples; use per-organ traces for depth maxima. Mesh-upload frame timing is not headset compositor presentation timing.

This stage still uses managed lists, dictionaries, arrays and capacity growth. Pose capture clones material descriptions, and render publication currently copies complete flattened buffers on the worker. It does not claim zero allocations. Future native storage should preserve this ownership and current-parent commit contract while reducing computation, copying and GC pauses.

## Release gates still required

Measure actual request-to-visible latency and queue pressure with the rendered replay, fast tool motion, simultaneous deformation/grabbing and multiple organs. Convert the hot cut and surface loops to native/Burst storage, then repeat parity and timing tests. A one-frame result is a target, not a property of merely using a background thread. Ordinary-frame physics, CPU drawing and GPU rendering also need to fit the 11.1 ms budget for 90 Hz. Desktop checks do not establish Quest or headset performance.
