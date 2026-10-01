# Quest build checklist

Settings for a Meta Quest 3 / 3S build of a Surgeo project (Unity 6000.0, URP). Work through the list top to bottom
once per project; most entries only need to be set once.

## Project

1. **Surgeo > Setup Project** (adds the `PhysicsHand`, `SurgicalTool`, `SoftBody` layers, fixed time step 1/72 s,
   physics solver iterations 12 / 4).
2. Project Settings > Time: Fixed Timestep 0.0138889 (1/72), Maximum Allowed Timestep 0.0416 (3 steps) so a slow
   frame cannot spiral.
3. Project Settings > Physics: Default Solver Iterations 12, Default Solver Velocity Iterations 4, Contact Offset
   0.005, Gravity -9.81. Keep Auto Sync Transforms off.
4. Project Settings > Player (Android):
   * Minimum API level 29 (Android 10), target the highest installed.
   * Scripting Backend IL2CPP, Target Architectures ARM64 only, Api Compatibility Level .NET Standard 2.1.
   * Graphics API Vulkan (remove OpenGL ES 3 unless you need it), Multithreaded Rendering on, Color Space Linear.
   * Texture compression ASTC.
   * Write Permission Internal; the research logger writes to `Application.persistentDataPath/SurgeoLogs`.
5. Project Settings > XR Plug-in Management (Android tab): enable **OpenXR**. Under OpenXR:
   * Interaction Profiles: Oculus Touch Controller Profile (for the system menu), plus **Hand Interaction Profile**.
   * OpenXR Feature Groups: **Meta Quest Support** checked, and inside it **Hand Tracking Subsystem** (XR Hands)
     and **Meta Quest: Hand Tracking** (the runtime feature). Set Render Mode to Single Pass Instanced.
   * Depth Submission Mode: Depth 16 bit is enough.
6. Project Settings > Burst AOT Settings (Android): Enable Burst Compilation on. Target ARMV8A_AARCH64.
   Turn Safety Checks off for release builds (they are editor only by default anyway).
7. URP asset used on Android: MSAA 4x, HDR off, Render Scale 1.0, no SSAO, shadows Hard, one cascade, shadow distance
   about 5 m. Foveated rendering (Quest) in the OpenXR Meta feature if available.

## Scene

8. The scene needs an XR Origin (Floor tracking origin), a Camera with a TrackedPoseDriver, a `HandTrackingHub` with
   the `OpenXRHandTrackingProvider` first and the `SimulatedHandTrackingProvider` second, and two `PhysicsHand`
   objects. The scene builders (Surgeo menu) create all of it.
9. Every `SoftBodyObject` should use `Backend = Auto` or `Burst`, `Substeps` 4 (QuestBalanced) and `SolverIterations`
   1. Enable `SleepVelocity` (for example 0.01) on bodies that rest most of the time.
10. Keep the total particle count of the scene under about 6000 and the render vertex count of soft bodies under
    about 60000. The inspector shows the estimated per frame cost of each asset; the sum should stay under 8 ms.
11. Soft body meshes need Read/Write enabled (the importer sets it for opted in models). Tools and hands live on the
    `SurgicalTool` and `PhysicsHand` layers; leave the layer collision matrix at its defaults.
12. Disable `DrawInPlayer` in every `SoftBodyObject` debug options before a release build.

## Build and run

13. Build Settings: Android, switch platform, add the scene, Development Build for the first tests (Burst timings in
    the profiler), then a release build.
14. Connect the headset (Developer Mode on), Build And Run. First start: accept the hand tracking permission in
    the headset.
15. Profile with the Unity Profiler over USB: `SoftBodyManager.FixedUpdate` should sit around 2 to 6 ms per step;
    `PhysicsHand` and the joint solver are visible under Physics.Processing.

## Troubleshooting

* Hands do not appear: hand tracking is off in the headset settings, or the Hand Tracking Subsystem feature is not
  enabled for Android. The `HandTrackingHub` prints the provider it picked in the log.
* Objects fall through the table: the table needs a static collider (BoxCollider); soft bodies collide with
  colliders only, not with plain meshes.
* Cutting never triggers: the blade must move faster than `ScalpelTool.MinSpeed` (0.05 m/s) in a slicing motion
  (not along the blade edge, not along the blade normal), and the object needs `CuttableObject` with the scalpel
  in `AllowedTools`.
* Low frame rate: reduce `Substeps`, use QuestLow, lower `MaxParticles`, and check that Burst compiled (the
  `SoftBodyObject.BackendName` reads "Burst").
