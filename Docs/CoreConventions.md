# Surgeo Core conventions (read before writing code)

Surgeo is an open source Unity framework that turns arbitrary 3D meshes into physically interactive VR objects
(deformable, cuttable, grabbable with physical hands) for Meta Quest 3 / 3S.

## Two layers

* `Assets/Surgeo/Core/` is pure C# (asmdef `Surgeo.Core`, `noEngineReferences: true`). No `UnityEngine`, no `Unity.*`.
  It compiles with plain .NET (`Tools/DotnetTests/Core/Surgeo.Core.csproj`, netstandard2.1, C# 9) and inside Unity unchanged.
  Every algorithm (analysis, repair, simplification, generation, binding, XPBD solver, collision, cutting) lives here.
* `Assets/Surgeo/Runtime/`, `Editor/`, `SurgeryDemo/` are the Unity layers. They convert Unity types to Core types and back.

## Language rules for Core

* Target netstandard2.1 API surface only: `MathF`, `Span<T>`, `System.Collections.Generic`, `System.Numerics` is NOT used.
  Use `Surgeo.Core.Vec3`, `Vec2`, `Vec3i`, `Bounds3`, `Mat3`, `Quat`, `Pose3`, `Transform3` from `Assets/Surgeo/Core/Math/`.
* C# 9. No `record`, no `init` accessors (Unity is fine with them but keep it simple), no `required`.
* Per frame code (solver, collision, cutting hot paths) must not allocate: no LINQ, no `foreach` over `List<T>` of structs
  in hot loops, no closures, no `new` inside step functions. Preallocate scratch buffers and reuse them.
* Constraint math kernels must be Burst compatible: `public static` methods on plain floats/`Vec3` with `ref` parameters,
  no managed objects, no exceptions. The Unity layer calls them from Burst jobs.
* Determinism: no `System.Random` without a seed. Use `MathUtil.Hash01(seed)` for jitter.
* No em dashes anywhere (code, comments, docs). Use commas, periods or parentheses.
* Comments explain why, not what. Keep them short.

## Shared contracts (already written, do not change signatures without a strong reason)

* `Geometry/MeshData` : positions, normals, uvs, triangles, submesh ranges, `TriangleSubMeshIds`, helpers.
* `Topology/TopologyMesh` : editable triangle connectivity (edge map tolerant of non manifold input), boundary loops, components.
* `Spatial/SpatialHash`, `Spatial/TriangleBVH` : broad phase and closest point / inside queries.
* `Deformable/Enums`, `MaterialPresetData`, `BuildSettings`, `BuildReport`, `ConstraintData` structs, `RenderBindingData`,
  `SoftBodyAssetData` (generated asset), `SoftBodyState` (runtime mutable state), `CollisionShape`, `ContactRecord`.
* `Geometry/ProceduralMeshes` : the 13 shape validation set plus helpers (broken scan, two materials, scaled/rotated).
* `IO/ObjIO` : OBJ read/write. Real organ meshes live in `SampleModels/BodyParts3D/*.obj` (millimetre units, whole body frame).

Particle indexing rule: surface particles come first (`0 .. SurfaceParticleCount-1`), interior particles after.
`SoftBodyAssetData.SurfaceTriangles` index particles directly. Render vertices are bound through `RenderBindingData`.

## Tests

* Tests are NUnit and live in `Assets/Surgeo/Tests/Core/`. They run with
  `cd Tools/DotnetTests && dotnet test Tests/Surgeo.Core.Tests.csproj` (dotnet is at `/home/claude/.dotnet/dotnet`,
  add it to PATH) and inside Unity's Test Runner unchanged. Use only NUnit 3 API that exists in Unity (Assert, TestCase).
* Every module ships tests on several unrelated procedural shapes (never only one model). Include a real
  BodyParts3D model where it makes sense (the small ones: stomach, kidney, gallbladder, rib). Paths: tests locate the
  repo root by walking up from `TestContext.CurrentContext.TestDirectory` until a `SampleModels` folder is found; skip
  (Assert.Ignore) when not found so Unity test runs without the folder still pass.
* A test must assert real geometric facts (counts, Euler characteristic, volume preserved within tolerance,
  no NaN, separation into components after a cut), not just "did not throw".

## Reporting

When done, run the full test suite, make sure everything passes, commit with a clear message, and report:
the public API you added (class names + key method signatures), what each test proves, known limitations.
