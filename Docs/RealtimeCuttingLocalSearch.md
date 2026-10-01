# Local cutting and wound-side indexing: 30 September 2026

Installed in the patched PC project, `C:\Users\jeffr\SurgeoTest\Surgeo`. The allocation patch and profiling probes remain installed.

## Implementation

`VirtualNodeMesh` maintains particle-to-rest-node membership counts while copies are replaced. Wound-side queries search only the node's live adjacency and cache the real-corner centroid of the first qualifying copy. The first tetrahedron and copy follow the original ascending full-scan convention. Invalid and unused particle IDs return zero. Copy replacement invalidates affected cached centroids, independently of `VolumetricOrganModel.Version`. Changing the query plane does not invalidate the centroid.

`RestTetIndex` stores rest-space tetrahedron boxes in a balanced initial tree and balanced chunks of 256 newly appended slots. Refinement appends in constant time; queries build complete pending chunks and always scan the smaller tail. Retired slots can remain in the tree; the existing alive checks exclude them. This avoids repeated whole-tree rebuilds and degenerate insertion chains.

Before each bounded search, the mesh computes a conservative componentwise displacement interval over live particles, including virtual nodes. A world-space query box `[min,max]` becomes a rest-space query box `[min-maxDisplacement,max-minDisplacement]`, with a roundoff margin. No intersecting current copy may be excluded by that bound. Non-finite poses fall back to exhaustive candidate enumeration. Strong nonuniform deformation can make the bound loose and reduce the benefit, while retaining correctness.

Candidates are sorted by tetrahedron ID. The original copy bounding-box, refinement predicate, plane, volume, edge and triangle tests are unchanged. Longest-edge propagation still reaches neighboring tetrahedra outside the initial candidate set. Unbounded refinement uses exhaustive enumeration. `Mesh.UseLocalSearch = false` selects that reference search for comparisons.

`SearchIndex` is an inclusive child timing within `RefineSearch` or `CutScan`. Do not add it again to those parent timings. `CutCopiesVisited` measures the narrowed scan; `CutBoxesPassed` still measures the original exact bounding test.

## Validation

The final implementation passed all 239 .NET core tests and both new Unity PlayMode tests. Tests compare local and exhaustive models after shallow, deep and crossing cuts in translated, rotated, sheared and retracted poses. They compare copy IDs, masks, fractions, particle IDs, particle positions and masses after every cut. Wound classifications are compared against a full scan for every particle and multiple planes, including invalid IDs, a warm cache, refinement through the mesh-only API and blade resets. Existing allocation tests pass. The final Windows build succeeded with zero errors and warnings.

Rendered replay results and raw evidence are saved under the Codex task's `outputs/local-cut-data` directory, with the user report `outputs/local-cutting-results.md`. The first insertion-tree prototype is retained separately under `outputs/indexed-cut-data` for diagnosis; it is superseded by the balanced implementation and player `outputs/SurgeoLocalCuttingLab`.

## Remaining work

Cutting and cut-surface construction still run on the main thread. The next architecture checkpoint is an isolated, versioned worker that publishes both topology and changed surface data together. CPU physics must continue using committed state; do not run the current mutable model concurrently with physics or rendering.

The worker needs ordered sweep/reset commands, stable particle IDs, stale-result rejection, explicit completion, pose snapshots and a commit that initializes new particles from current live parent particles. Pinning, grabbing and tool interactions must survive a commit. Measure snapshot cost, commit cost, queue depth and request-to-visible latency, not only worker execution time. Migrate its hot loops and storage to native/Burst after that contract passes synchronous-reference comparisons. Keep CPU physics and remeasure before any GPU stage.

This stage still allocates when managed arrays, candidate capacity or tree chunks grow. It does not claim zero Unity allocation, guaranteed 90 Hz, Quest performance or unlimited growth. Index memory follows total historical tetrahedron slots; long-session capacity and compaction remain required.
