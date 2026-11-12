using System;
using System.Collections.Generic;
using Surgeo.Core;
using Surgeo.Core.Deformable;
using Surgeo.Core.Geometry;
using Surgeo.Core.Spatial;
using UnityEngine;
// UnityEngine also declares a SimulationMode (Physics.simulationMode); the alias keeps the Surgeo enum unambiguous.
using SimulationMode = Surgeo.Core.Deformable.SimulationMode;

namespace Surgeo.Runtime
{
    /// <summary>
    /// A mesh that behaves as a soft body. Holds the generation settings, the generated <see cref="SoftBodyAsset"/>,
    /// and at runtime the live Core <see cref="SoftBodyState"/> (particles in simulation space), the render mesh
    /// binding, the collision bridge and the solver backend. <see cref="SoftBodyManager"/> steps every registered
    /// body in FixedUpdate; this component only converts between world space (hands, tools, queries) and simulation
    /// space and owns the cutting entry point.
    ///
    /// Spaces: the asset's particles live in the source mesh's local space scaled by SourceToSimulation (uniform).
    /// SimToWorld = transform.localToWorldMatrix * inverse(SourceToSimulation), WorldToSim its inverse. A non uniform
    /// transform scale is not supported (radii use the largest axis).
    ///
    /// Rigid mode assets (no particles) get a MeshCollider and a Rigidbody instead of a simulation.
    /// </summary>
    [RequireComponent(typeof(MeshFilter), typeof(MeshRenderer))]
    [AddComponentMenu("Surgeo/Soft Body Object")]
    [DisallowMultipleComponent]
    public class SoftBodyObject : MonoBehaviour
    {
        // ---------------- source
        [Header("Source")]
        [Tooltip("Mesh to physicalize. Empty takes the MeshFilter's mesh at generation time.")]
        public Mesh SourceMesh;
        public SimulationMode Mode = SimulationMode.Auto;
        public ResolutionPreset Resolution = ResolutionPreset.Medium;
        public QualityPreset Quality = QualityPreset.QuestBalanced;
        [Tooltip("Full custom settings, used when Resolution is Custom.")]
        public BuildSettings BuildSettings = new BuildSettings();
        [Tooltip("One role per material slot of the renderer (hybrid models). Empty = all deformable.")]
        public SubMeshRole[] SubMeshRoles;

        // ---------------- material
        [Header("Material")]
        [Tooltip("Empty = the GenericSoft preset (or the preset name stored in the asset).")]
        public SoftBodyMaterialPreset MaterialPreset;
        public float ComplianceMultiplier = 1f;
        [Tooltip("Velocity damping per second; negative keeps the preset value.")]
        public float DampingOverride = -1f;
        [Tooltip("Coulomb friction; negative keeps the preset value.")]
        public float FrictionOverride = -1f;
        [Tooltip("Strain above which structural constraints tear (0 disables); negative keeps the preset value.")]
        public float TearThresholdOverride = -1f;

        // ---------------- rendering
        [Header("Rendering")]
        [Tooltip("Shade like the source mesh at rest (keeps its authored normals and adds the bending on top). Use for a patch cut out of a larger scan so the seam does not show.")]
        public bool KeepSourceNormals = false;

        // ---------------- cutting
        [Header("Cutting")]
        public bool Cuttable = true;
        [Tooltip("Material cut resistance 0..1; negative keeps the preset value.")]
        public float CutResistance = -1f;
        [Tooltip("Blade tip speed (m/s) below which the blade only touches.")]
        public float MinimumCutSpeed = 0.05f;
        [Tooltip("Contact force (N) below which no cut happens; 0 ignores force.")]
        public float MinimumCutForce = 0f;

        // ---------------- performance
        [Header("Performance")]
        public int Substeps = 4;
        public int SolverIterations = 1;
        [Tooltip("Hard cap on generated particles.")]
        public int MaxParticles = 6000;
        [Tooltip("Burst backend: solve distance and volume constraints in parallel by colour (see SolverSettings.ParallelConstraints).")]
        public bool ParallelConstraints = false;
        public SoftBodySolverBackend Backend = SoftBodySolverBackend.Auto;
        [Tooltip("Particle versus particle repulsion (costly). Forces the managed solver path.")]
        public bool SelfCollision = false;
        public LayerMask CollisionLayers = ~0;
        /// <summary>
        /// Colliders this body does not collide with although their layer is in CollisionLayers (an instrument whose
        /// contact with this body is handled another way, for example a retractor blade in a wound, WoundBladeContact).
        /// Runtime only.
        /// </summary>
        [NonSerialized] public readonly HashSet<Collider> IgnoredColliders = new HashSet<Collider>();
        [Tooltip("Rest gap between particles and colliders (metres).")]
        public float CollisionMargin = 0.001f;
        [Tooltip("Speed clamp (m/s).")]
        public float MaxVelocity = 10f;
        [Tooltip("Sleep when every particle is slower than this for 60 steps; 0 never sleeps.")]
        public float SleepVelocity = 0f;
        public bool SimulateWhenInvisible = false;
        [Tooltip("Read only: the solver put the body to sleep.")]
        public bool Sleeping;
        [Tooltip("Bodies step in ascending order (ties by registration order).")]
        public int SimulationOrder = 0;

        // ---------------- generated
        [Header("Generated")]
        public SoftBodyAsset Asset;

        // ---------------- debug
        [Tooltip("Debug drawing toggles read by SoftBodyDebugDrawer.")]
        public SoftBodyDebugOptions DebugOptions = new SoftBodyDebugOptions();

        // ---------------- runtime (valid after Awake when the asset has data)
        public SoftBodyState State { get; private set; }
        public MaterialPresetData EffectiveMaterial { get; private set; }
        public bool IsReady => State != null && (_renderer != null || ExternalRenderer);
        public bool IsRigid { get; private set; }
        public event Action<SoftBodyObject> TopologyChanged;

        public Matrix4x4 SimToWorld => transform.localToWorldMatrix * _simToLocal;
        public Matrix4x4 WorldToSim => _localToSim * transform.worldToLocalMatrix;
        /// <summary>Rotation part of WorldToSim (SourceToSimulation carries no rotation).</summary>
        public Quaternion WorldToSimRotation => Quaternion.Inverse(transform.rotation);
        /// <summary>World metres per simulation unit (uniform).</summary>
        public float SimToWorldScale => CoreConvert.UniformScale(SimToWorld);
        public float WorldToSimScale => CoreConvert.UniformScale(WorldToSim);

        // Cut plumbing overrides set by CuttableObject before ApplyCut (not serialized).
        [NonSerialized] public bool CutRenderMesh = true;
        /// <summary>
        /// Another component draws this body (for example a layered tissue renderer that also draws the wound walls):
        /// no render mesh, no binding, and the MeshFilter is left alone. Set before the runtime is initialized.
        /// </summary>
        [NonSerialized] public bool ExternalRenderer;
        /// <summary>Another owner advances this body; the manager does not step it (the static boundary, the hold guard and the strain limit leave it alone too).</summary>
        [NonSerialized] public bool ExternallyStepped;
        /// <summary>Replaces the built in surface cutter (a layered tissue body sets itself here).</summary>
        [NonSerialized] public ISoftBodyCutHandler CutHandler;
        [NonSerialized] public int MaxTrianglesPerCut = 64;
        [NonSerialized] public float ExtraCutForce = 0f;

        /// <summary>Statistics of the last step (milliseconds for gather + solve + post processing + render upload).</summary>
        public float LastStepMilliseconds { get; private set; }
        /// <summary>The static anatomy as a distance field kept out of in every substep (Burst backend only; none: not used).</summary>
        [System.NonSerialized] public StaticFieldBinding StaticField;
        /// <summary>The lining's field, kept apart from the organs' (see BurstSolverBackend.Field2).</summary>
        [System.NonSerialized] public StaticFieldBinding StaticLiningField;
        /// <summary>Contact points from the body's splats, kept out of both fields in the solver (SoftBodySplatRenderer sets it; none: not used).</summary>
        [System.NonSerialized] public SplatFieldContact SplatContact;
        /// <summary>The strain and inversion limit in the solver's last substep (Burst backend only; none: not used).</summary>
        [System.NonSerialized] public SolverStrainLimit StrainLimit;
        /// <summary>Owners of holds that tie particles into or against the anatomy on purpose (a tube's joined end in the organ it goes on into, a loop or clip): their targets are not put out of the static fields (the first 8).</summary>
        [System.NonSerialized] public readonly List<int> AnatomyTieOwners = new List<int>();
        /// <summary>Before the substeps the solver puts this body's hold targets out of its static fields (HoldTargetJob; -surgeo-hold-project does it for every body).</summary>
        [System.NonSerialized] public bool ProjectHoldTargets;
        /// <summary>
        /// The step caps (world metres; 0: off): no particle that moves moves more than StepMoveCap in one physics step, nor
        /// does its move differ by more than StepChangeCap from its move in the step before (Burst backend: StepCapJob after
        /// the substeps). Given for a 20 ms step: a longer step scales the move cap by the ratio and the change cap by its
        /// square (the same speed and the same change of speed).
        /// </summary>
        [System.NonSerialized] public float StepMoveCap, StepChangeCap;
        /// <summary>Particle moves the step caps cut, and of them by the change, since the counts were last zeroed.</summary>
        public int StepCapCut => _solver is BurstSolverBackend b ? b.CapCut : 0;
        public int StepCapChanged => _solver is BurstSolverBackend b ? b.CapChanged : 0;
        public void ClearStepCapCounts() { if (_solver is BurstSolverBackend b) { b.CapCut = 0; b.CapChanged = 0; b.LastWordMovedA = 0; b.LastWordMovedB = 0; } }
        /// <summary>Soft against soft in the solver (SoftContactWorld): this body's surface is in the step's hash and its particles are kept off the other bodies' surfaces.</summary>
        [System.NonSerialized] public bool SoftContact;
        /// <summary>This body's place in the step's soft contact hash (-1: not in it).</summary>
        [System.NonSerialized] public int ContactIndex = -1;
        private SoftContactBinding _contact;
        /// <summary>Particle pushes by the soft contact, and of them back through a surface, since the counts were last zeroed.</summary>
        public int SoftContactPushed => _contact != null ? _contact.Pushed : 0;
        public int SoftContactCrossed => _contact != null ? _contact.Crossed : 0;
        public int SoftContactJoined => _contact != null ? _contact.Joined : 0;
        public void ClearSoftContactCounts() { if (_contact != null) { _contact.Pushed = 0; _contact.Crossed = 0; } }
        /// <summary>After the substeps, before the step caps: a last push out of both static fields (Burst backend; the field last word, once a managed pass after the step).</summary>
        [System.NonSerialized] public bool LastWordInStep;
        /// <summary>Particle moves out of the organs' and the lining's fields by that push since the counts were last zeroed.</summary>
        public int LastWordMovedOrgans => _solver is BurstSolverBackend b ? b.LastWordMovedA : 0;
        public int LastWordMovedLining => _solver is BurstSolverBackend b ? b.LastWordMovedB : 0;
        /// <summary>Time of the last step's collision gather (colliders and shape providers) and the shapes it gave.</summary>
        public float LastGatherMilliseconds { get; private set; }
        public int LastShapeCount { get; private set; }
        public string BackendName => _solver != null ? _solver.Name : "none";
        public SoftBodyRenderer Renderer => _renderer;
        public SoftBodyCollisionSystem Collision => _collision;
        /// <summary>
        /// Extra collision shapes gathered every step after the Unity colliders (simulation space; the source list gets a
        /// null entry per shape). Components add themselves in OnEnable and remove themselves in OnDisable.
        /// </summary>
        public readonly List<ISoftBodyShapeProvider> ShapeProviders = new List<ISoftBodyShapeProvider>();
        public ISoftBodySolverBackend Solver => _solver;
        public RenderMeshState RenderState => _renderState;
        public CutResult LastCutResult => _cutResult;
        public CutResult LastTearResult => _tearResult;
        public IReadOnlyList<CollisionShape> LastShapes => _shapes;
        public IReadOnlyList<Collider> LastShapeSources => _shapeSources;
        public SpatialHash ParticleHash { get { RebuildHashIfDirty(); return _hash; } }

        private SoftBodyRenderer _renderer;
        private SoftBodyCollisionSystem _collision;
        private ISoftBodySolverBackend _solver;
        private RenderMeshState _renderState;
        private Mesh _runtimeMesh;
        private MeshFilter _meshFilter;
        private MeshRenderer _meshRenderer;
        private Matrix4x4 _simToLocal = Matrix4x4.identity;
        private Matrix4x4 _localToSim = Matrix4x4.identity;
        private readonly SolverSettings _solverSettings = new SolverSettings();
        private readonly List<CollisionShape> _shapes = new List<CollisionShape>(64);
        private readonly List<Collider> _shapeSources = new List<Collider>(64);
        private CollisionShape[] _shapeArray = new CollisionShape[64];
        private SurfaceCutter _surfaceCutter;
        private RenderMeshCutter _renderCutter;
        private CutSettings _cutSettings;
        private readonly CutResult _cutResult = new CutResult();
        private readonly CutResult _tearResult = new CutResult();
        private readonly List<int> _tornEdges = new List<int>(32);
        private SpatialHash _hash;
        private bool _hashDirty = true;
        private readonly List<int> _hashQuery = new List<int>(256);
        private Func<Vector3, Vector3> _pendingWorldMap;
        private Matrix4x4 _mapSimToWorld, _mapWorldToSim;
        private Func<Vec3, Vec3> _simMap;
        private readonly System.Diagnostics.Stopwatch _stopwatch = new System.Diagnostics.Stopwatch();
        private bool _awake;
        private bool _steppedThisFrame;
        private Mesh _sourceMeshUsed;
        internal int RegistrationSequence;

        // ------------------------------------------------------------------ lifecycle

        private void Awake()
        {
            _awake = true;
            _meshFilter = GetComponent<MeshFilter>();
            _meshRenderer = GetComponent<MeshRenderer>();
            if (Asset != null && Asset.HasData) InitializeRuntime();
        }

        private void OnEnable()
        {
            if (IsReady) SoftBodyManager.Instance?.Register(this);
        }

        private void OnDisable()
        {
            if (SoftBodyManager.HasInstance) SoftBodyManager.Instance.Unregister(this);
        }

        private void OnDestroy()
        {
            TeardownRuntime();
        }

        /// <summary>Creates the live state from the asset (called from Awake, and from Generate at runtime).</summary>
        public void InitializeRuntime()
        {
            TeardownRuntime();
            if (_meshFilter == null) _meshFilter = GetComponent<MeshFilter>();
            if (_meshRenderer == null) _meshRenderer = GetComponent<MeshRenderer>();
            SoftBodyAssetData data = Asset != null ? Asset.Data : null;
            if (data == null) return;
            EffectiveMaterial = BuildEffectiveMaterial(data);
            _localToSim = CoreConvert.ToMatrix4x4(data.SourceToSimulation);
            _simToLocal = CoreConvert.ToMatrix4x4(data.SourceToSimulation.Inverse);

            if (data.Mode == SimulationMode.Rigid || !data.IsValid)
            {
                SetupRigid(data);
                return;
            }

            State = SoftBodyState.FromAsset(data, EffectiveMaterial);
            if (ExternalRenderer)
            {
                _collision = new SoftBodyCollisionSystem(this);
                _solver = CreateBackend();
                _cutSettings = CutSettings.ForMaterial(EffectiveMaterial, data.SettingsUsed);
                _hash = null;
                _hashDirty = true;
                IsRigid = false;
                Sleeping = false;
                if (_awake && isActiveAndEnabled) SoftBodyManager.Instance?.Register(this);
                return;
            }
            MeshData renderMesh = data.RenderMesh ?? data.SurfaceAsMesh();
            _renderState = RenderMeshState.FromMesh(renderMesh, data.Binding);
            if (data.RenderMesh == null) BindSurfaceAsRender(data);
            _runtimeMesh = new Mesh();
            _renderer = new SoftBodyRenderer(_renderState, _runtimeMesh, _simToLocal) { KeepSourceNormals = KeepSourceNormals };
            _meshFilter.sharedMesh = _runtimeMesh;
            _collision = new SoftBodyCollisionSystem(this);
            _solver = CreateBackend();
            _surfaceCutter = new SurfaceCutter();
            _renderCutter = new RenderMeshCutter();
            _cutSettings = CutSettings.ForMaterial(EffectiveMaterial, data.SettingsUsed);
            _hash = null;
            _hashDirty = true;
            IsRigid = false;
            Sleeping = false;
            _renderer.Apply(State);
            if (_awake && isActiveAndEnabled) SoftBodyManager.Instance?.Register(this);
        }

        /// <summary>Surface only assets without a render mesh: bind the simulation surface to itself (identity triangle binding).</summary>
        private void BindSurfaceAsRender(SoftBodyAssetData data)
        {
            var entries = _renderState.Binding.Entries;
            int[] tris = data.SurfaceTriangles;
            for (int t = 0; t + 2 < tris.Length; t += 3)
            {
                int slot = t / 3;
                entries[tris[t]] = new RenderBindingEntry { Kind = BindingKind.Triangle, Element = slot, Element2 = -1, Element3 = -1, Weights = new Vec3(1f, 0f, 0f) };
                entries[tris[t + 1]] = new RenderBindingEntry { Kind = BindingKind.Triangle, Element = slot, Element2 = -1, Element3 = -1, Weights = new Vec3(0f, 1f, 0f) };
                entries[tris[t + 2]] = new RenderBindingEntry { Kind = BindingKind.Triangle, Element = slot, Element2 = -1, Element3 = -1, Weights = new Vec3(0f, 0f, 1f) };
            }
        }

        private void SetupRigid(SoftBodyAssetData data)
        {
            IsRigid = true;
            if (data.RenderMesh != null)
            {
                MeshData local = data.RenderMesh.Clone();
                local.Transform(data.SourceToSimulation.Inverse);
                _runtimeMesh = CoreConvert.ToUnityMesh(local);
                _meshFilter.sharedMesh = _runtimeMesh;
            }
            Mesh colliderMesh = _meshFilter.sharedMesh;
            bool convex = true;
            if (colliderMesh != null)
            {
                var mc = GetComponent<MeshCollider>();
                if (mc == null) mc = gameObject.AddComponent<MeshCollider>();
                mc.sharedMesh = colliderMesh;
                convex = colliderMesh.triangles.Length / 3 < 256;
                mc.convex = convex;
            }
            if (GetComponent<Rigidbody>() == null)
            {
                var rb = gameObject.AddComponent<Rigidbody>();
                rb.mass = Mathf.Max(0.01f, EstimateRigidMass(data));
                // PhysX refuses a non convex mesh collider on a dynamic rigidbody; large rigid parts stay kinematic (a rib, a table).
                rb.isKinematic = !convex;
            }
        }

        private float EstimateRigidMass(SoftBodyAssetData data)
        {
            float density = EffectiveMaterial != null ? EffectiveMaterial.Density : 1000f;
            float volume = data.Report != null ? Mathf.Abs(data.Report.EnclosedVolume) : 0f;
            if (volume <= 0f && data.RenderMesh != null) volume = Mathf.Abs(data.RenderMesh.SignedVolume());
            return density * volume;
        }

        private void TeardownRuntime()
        {
            if (SoftBodyManager.HasInstance) SoftBodyManager.Instance.Unregister(this);
            _solver?.Dispose();
            _contact?.Dispose();
            _contact = null;
            _solver = null;
            _renderer = null;
            _collision = null;
            _renderState = null;
            State = null;
            _surfaceCutter = null;
            _renderCutter = null;
            _hash = null;
            if (_runtimeMesh != null)
            {
                if (Application.isPlaying) Destroy(_runtimeMesh); else DestroyImmediate(_runtimeMesh);
                _runtimeMesh = null;
            }
            IsRigid = false;
        }

        private ISoftBodySolverBackend CreateBackend()
        {
            // Lattice shape matching for the bodies -surgeo-lsm names (the trial of the dissectible anatomy solver).
            if (LsmSolverBackend.Wants(name)) return new LsmSolverBackend(name);
            switch (Backend)
            {
                case SoftBodySolverBackend.Managed: return new ManagedSolverBackend();
                case SoftBodySolverBackend.Burst: return new BurstSolverBackend();
                default:
                    // Auto: Burst unless the body needs self collision, which only the managed solver has. Shape matching
                    // clusters run in the Burst jobs (every volume body has them, so they must not force the managed path).
                    if (SelfCollision) return new ManagedSolverBackend();
                    return new BurstSolverBackend();
            }
        }

        // ------------------------------------------------------------------ material

        private MaterialPresetData BuildEffectiveMaterial(SoftBodyAssetData data)
        {
            MaterialPresetData m = MaterialPreset != null && MaterialPreset.Data != null ? MaterialPreset.Data.Clone() : MaterialPresetData.ByName(data != null ? data.MaterialPresetName : "GenericSoft");
            m.Compliance *= Mathf.Max(1e-6f, ComplianceMultiplier);
            if (DampingOverride >= 0f) m.Damping = DampingOverride;
            if (FrictionOverride >= 0f) m.Friction = FrictionOverride;
            if (TearThresholdOverride >= 0f) m.TearThreshold = TearThresholdOverride;
            if (CutResistance >= 0f) m.CutResistance = CutResistance;
            return m;
        }

        /// <summary>Re reads the preset and the override fields into the live state (call after changing them at runtime).</summary>
        public void RefreshMaterial()
        {
            SoftBodyAssetData data = Asset != null ? Asset.Data : null;
            EffectiveMaterial = BuildEffectiveMaterial(data);
            if (State == null) return;
            State.Material = EffectiveMaterial;
            State.ApplyMaterialCompliance();
            _cutSettings = CutSettings.ForMaterial(EffectiveMaterial, data != null ? data.SettingsUsed : null);
            _solver?.Wake();
        }

        // ------------------------------------------------------------------ stepping (called by SoftBodyManager)

        internal bool ShouldStep()
        {
            if (!IsReady || IsRigid || !isActiveAndEnabled || ExternallyStepped) return false;
            if (!SimulateWhenInvisible && _meshRenderer != null && !_meshRenderer.isVisible) return false;
            return true;
        }

        internal bool SteppedThisFrame => _steppedThisFrame;

        /// <summary>Collision gather, solver settings and solver Begin (scheduled for the Burst backend).</summary>
        internal void BeginStep(float dt, Collider[] colliderScratch)
        {
            _steppedThisFrame = false;
            if (!ShouldStep()) return;
            _stopwatch.Restart();
            int shapeCount;
            using (CutProfiling.Measure(CutPhase.CollisionGather))
            {
                shapeCount = _collision.Gather(CollisionLayers, colliderScratch, _shapes, _shapeSources);
                // Shapes that are not Unity colliders (another soft body's surface, see SoftBodySurfaceContact).
                for (int i = 0; i < ShapeProviders.Count; i++)
                {
                    ISoftBodyShapeProvider provider = ShapeProviders[i];
                    if (provider == null || !provider.ProvidesShapes) continue;
                    provider.AppendShapes(this, _shapes, _shapeSources);
                }
                shapeCount = _shapes.Count;
            }
            LastGatherMilliseconds = (float)_stopwatch.Elapsed.TotalMilliseconds;
            LastShapeCount = shapeCount;
            if (_shapeArray.Length < shapeCount) _shapeArray = new CollisionShape[Mathf.Max(shapeCount, _shapeArray.Length * 2)];
            _shapes.CopyTo(_shapeArray);
            FillSolverSettings();
            if (_solver is BurstSolverBackend burst)
            {
                if (StaticField != null) StaticField.Refresh(State, SimToWorld, WorldToSim);
                burst.Field = StaticField;
                if (StaticLiningField != null) StaticLiningField.Refresh(State, SimToWorld, WorldToSim);
                burst.Field2 = StaticLiningField;
                burst.SplatContact = SplatContact;
                burst.Strain = StrainLimit;
                burst.TieOwners = AnatomyTieOwners;
                burst.ProjectHolds = ProjectHoldTargets;
                burst.StrainScale = WorldToSimScale;
                burst.LastWord = LastWordInStep;
                if (SoftContact && ContactIndex >= 0)
                {
                    _contact ??= new SoftContactBinding();
                    _contact.SimToWorld = SimToWorld; _contact.WorldToSim = WorldToSim;
                    burst.Contact = _contact; burst.ContactBody = this;
                }
                else { burst.Contact = null; burst.ContactBody = null; }
                float ratio = Mathf.Max(1e-6f, dt) / 0.02f;
                burst.CapMove = StepMoveCap > 0f ? StepMoveCap * ratio * WorldToSimScale : 0f;
                burst.CapChange = StepChangeCap > 0f ? StepChangeCap * ratio * ratio * WorldToSimScale : 0f;
            }
            else if (_solver is LsmSolverBackend lsm)
            {
                if (StaticField != null) StaticField.Refresh(State, SimToWorld, WorldToSim);
                lsm.Field = StaticField;
                if (StaticLiningField != null) StaticLiningField.Refresh(State, SimToWorld, WorldToSim);
                lsm.Field2 = StaticLiningField;
                lsm.WorldScale = SimToWorldScale;
            }
            using (CutProfiling.Measure(CutPhase.SolverBegin))
                _solver.Begin(State, _solverSettings, dt, _shapeArray, shapeCount);
            _steppedThisFrame = true;
        }

        /// <summary>Solver Finish (job completion and read back), rigidbody reactions, tearing, render upload.</summary>
        internal void FinishStep(float dt)
        {
            if (!_steppedThisFrame) return;
            _solver.Finish(State);
            using var postProfile = CutProfiling.Measure(CutPhase.BodyPostprocess);
            Sleeping = _solver.IsSleeping;
            if (State.Contacts.Count > 0) _collision.ApplyReactions(State.Contacts, _shapeSources, dt);
            if (State.TornThisStep.Count > 0) ProcessTears();
            _hashDirty = true;
            _renderer?.Apply(State);
            _stopwatch.Stop();
            LastStepMilliseconds = (float)_stopwatch.Elapsed.TotalMilliseconds;
        }

        private void FillSolverSettings()
        {
            var s = _solverSettings;
            s.Substeps = Mathf.Max(1, Substeps);
            s.Iterations = Mathf.Max(1, SolverIterations);
            s.Gravity = CoreConvert.ToVec3(WorldToSim.MultiplyVector(Physics.gravity));
            s.MaxVelocity = Mathf.Max(0.01f, MaxVelocity);
            s.CollisionMargin = Mathf.Max(0f, CollisionMargin);
            s.FrictionMultiplier = 1f;
            s.EnableTearing = EffectiveMaterial != null && EffectiveMaterial.TearThreshold > 0f;
            s.SelfCollision = SelfCollision;
            s.SleepVelocity = Mathf.Max(0f, SleepVelocity);
            s.DampingOverride = -1f; // baked into EffectiveMaterial
            s.ParallelConstraints = ParallelConstraints;
        }

        private void ProcessTears()
        {
            var torn = _solver.TornConstraintsThisStep;
            _tornEdges.Clear();
            for (int i = 0; i < torn.Count; i++)
            {
                _tornEdges.Add(torn[i].A);
                _tornEdges.Add(torn[i].B);
            }
            int opened = TearProcessor.ProcessTears(State, _tornEdges, _tearResult);
            if (opened <= 0) return;
            _solver.Wake();
            // Render vertices stay bound to their slots (slot ids survive a tear); only the sim surface changed.
            TopologyChanged?.Invoke(this);
        }

        internal bool AttachmentsBrokenThisStep(int owner)
        {
            if (_solver == null) return false;
            var owners = _solver.BrokenAttachmentOwners;
            for (int i = 0; i < owners.Count; i++) if (owners[i] == owner) return true;
            return false;
        }

        // ------------------------------------------------------------------ queries

        /// <summary>Particles within worldRadius of worldPoint, closest first, appended to result. Returns how many were added.</summary>
        public int FindParticlesNear(Vector3 worldPoint, float worldRadius, List<int> result, bool boundaryOnly = false, bool sortByDistance = true)
        {
            if (State == null || result == null) return 0;
            RebuildHashIfDirty();
            Vec3 p = CoreConvert.ToVec3(WorldToSim.MultiplyPoint3x4(worldPoint));
            float r = worldRadius * WorldToSimScale;
            float r2 = r * r;
            int start = result.Count;
            _hashQuery.Clear();
            _hash.QuerySphere(p, r, _hashQuery);
            Vec3[] pos = State.Positions;
            ParticleFlags[] flags = State.Flags;
            int n = State.ParticleCount;
            for (int k = 0; k < _hashQuery.Count; k++)
            {
                int i = _hashQuery[k];
                if (i < 0 || i >= n) continue;
                if (boundaryOnly && (flags[i] & ParticleFlags.Boundary) == 0) continue;
                if (Vec3.DistanceSq(pos[i], p) > r2) continue;
                result.Add(i);
            }
            // Insertion sort by distance (results are short). Callers that only need the set skip it: with a large
            // radius in a dense body the sort is quadratic in the result count.
            if (!sortByDistance) return result.Count - start;
            for (int i = start + 1; i < result.Count; i++)
            {
                int v = result[i];
                float d = Vec3.DistanceSq(pos[v], p);
                int j = i - 1;
                while (j >= start && Vec3.DistanceSq(pos[result[j]], p) > d) { result[j + 1] = result[j]; j--; }
                result[j + 1] = v;
            }
            return result.Count - start;
        }

        private void RebuildHashIfDirty()
        {
            if (State == null) return;
            float cell = Mathf.Max(1e-4f, State.ParticleSpacing * 2f);
            if (_hash == null || Mathf.Abs(_hash.CellSize - cell) > cell * 0.25f) { _hash = new SpatialHash(cell, Mathf.Max(256, State.ParticleCapacity)); _hashDirty = true; }
            if (!_hashDirty) return;
            _hash.BuildPoints(State.Positions, State.ParticleCount);
            _hashDirty = false;
        }

        public Vector3 GetParticleWorldPosition(int particle)
        {
            if (State == null || particle < 0 || particle >= State.ParticleCount) return transform.position;
            return SimToWorld.MultiplyPoint3x4(CoreConvert.ToVector3(State.Positions[particle]));
        }

        public Vector3 GetParticleWorldVelocity(int particle)
        {
            if (State == null || particle < 0 || particle >= State.ParticleCount) return Vector3.zero;
            return SimToWorld.MultiplyVector(CoreConvert.ToVector3(State.Velocities[particle]));
        }

        /// <summary>World space AABB of the particles (rigid mode: the renderer bounds).</summary>
        public Bounds WorldBounds
        {
            get
            {
                if (State == null)
                {
                    if (_meshRenderer == null) _meshRenderer = GetComponent<MeshRenderer>();
                    return _meshRenderer != null ? _meshRenderer.bounds : new Bounds(transform.position, Vector3.zero);
                }
                Bounds3 b = State.Bounds;
                if (!b.IsValid) return new Bounds(transform.position, Vector3.zero);
                Matrix4x4 m = SimToWorld;
                Vector3 min = new Vector3(float.MaxValue, float.MaxValue, float.MaxValue), max = new Vector3(float.MinValue, float.MinValue, float.MinValue);
                for (int k = 0; k < 8; k++)
                {
                    Vector3 c = new Vector3((k & 1) == 0 ? b.Min.x : b.Max.x, (k & 2) == 0 ? b.Min.y : b.Max.y, (k & 4) == 0 ? b.Min.z : b.Max.z);
                    Vector3 w = m.MultiplyPoint3x4(c);
                    min = Vector3.Min(min, w); max = Vector3.Max(max, w);
                }
                var result = new Bounds();
                result.SetMinMax(min, max);
                return result;
            }
        }

        /// <summary>Connected components of the simulation surface (allocates one int per particle; use after cuts, not per frame).</summary>
        public int CountSurfaceComponents()
        {
            if (State == null) return 0;
            var labels = new int[State.ParticleCount];
            return State.Surface.ConnectedComponents(labels);
        }

        // ------------------------------------------------------------------ attachments

        public int AddAttachment(int particle, Vector3 worldTarget, float compliance, float weight, int owner, float breakForce = 0f)
        {
            if (State == null || particle < 0 || particle >= State.ParticleCount) return -1;
            _solver?.Wake();
            return State.AddAttachment(particle, CoreConvert.ToVec3(WorldToSim.MultiplyPoint3x4(worldTarget)), compliance, weight, owner, breakForce);
        }

        /// <summary>Maps every target of the owner: old world target in, new world target out.</summary>
        public void MoveAttachments(int owner, Func<Vector3, Vector3> mapWorldTarget)
        {
            if (State == null || mapWorldTarget == null) return;
            _simMap ??= SimMap; // one delegate for the lifetime of the component: no closure per call
            _pendingWorldMap = mapWorldTarget;
            _mapSimToWorld = SimToWorld;
            _mapWorldToSim = WorldToSim;
            State.MoveAttachments(owner, _simMap);
            _pendingWorldMap = null;
            _solver?.Wake();
        }

        private Vec3 SimMap(Vec3 simTarget)
        {
            Vector3 world = _mapSimToWorld.MultiplyPoint3x4(CoreConvert.ToVector3(simTarget));
            return CoreConvert.ToVec3(_mapWorldToSim.MultiplyPoint3x4(_pendingWorldMap(world)));
        }

        public void RemoveAttachments(int owner)
        {
            if (State == null) return;
            State.RemoveAttachmentsOfOwner(owner);
        }

        // ------------------------------------------------------------------ generation

        /// <summary>
        /// Runs the build pipeline on the mesh (argument, SourceMesh, or the MeshFilter mesh) and fills <see cref="Asset"/>
        /// (creating an in memory asset when none is assigned). In play mode the runtime state is rebuilt immediately.
        /// Runtime generation is allowed to be slow (tens to hundreds of milliseconds).
        /// </summary>
        public BuildReport Generate(Mesh mesh = null)
        {
            var report = new BuildReport();
            if (_meshFilter == null) _meshFilter = GetComponent<MeshFilter>();
            Mesh src = mesh != null ? mesh : SourceMesh;
            if (src == null && _meshFilter != null && _meshFilter.sharedMesh != null && _meshFilter.sharedMesh != _runtimeMesh) src = _meshFilter.sharedMesh;
            if (src == null) src = _sourceMeshUsed;
            if (src == null)
            {
                report.Error("unity", "No source mesh: assign SourceMesh or a MeshFilter mesh.");
                return report;
            }
            MeshData data;
            try { data = CoreConvert.ToMeshData(src, src.name); }
            catch (Exception ex)
            {
                report.Error("unity", "Mesh conversion failed: " + ex.Message);
                return report;
            }
            BuildSettings settings = BuildSettingsForGeneration();
            MaterialPresetData material = MaterialPreset != null && MaterialPreset.Data != null ? MaterialPreset.Data : MaterialPresetData.GenericSoft();
            SoftBodyAssetData asset = SoftBodyBuildPipeline.Build(data, settings, material, report);
            if (Asset == null) Asset = SoftBodyAsset.CreateRuntime(asset, name + "_softbody");
            else Asset.SetData(asset);
            SourceMesh = src;
            _sourceMeshUsed = src;
            if (Application.isPlaying && _awake) InitializeRuntime();
            return report;
        }

        /// <summary>The settings Generate uses: the quality preset, the resolution (Custom takes BuildSettings), the mode and the roles.</summary>
        public BuildSettings BuildSettingsForGeneration()
        {
            BuildSettings s = Resolution == ResolutionPreset.Custom ? (BuildSettings != null ? BuildSettings.Clone() : new BuildSettings()) : BuildSettings.ForQuality(Quality);
            s.Quality = Quality;
            s.Resolution = Resolution;
            if (Resolution != ResolutionPreset.Custom) s.ApplyResolutionPreset();
            s.Mode = Mode;
            if (SubMeshRoles != null && SubMeshRoles.Length > 0) s.SubMeshRoles = (SubMeshRole[])SubMeshRoles.Clone();
            if (MaxParticles > 0) s.MaxParticles = Mathf.Min(s.MaxParticles, MaxParticles);
            return s;
        }

        /// <summary>Drops the generated data and shows the source mesh again.</summary>
        public void ClearGenerated()
        {
            TeardownRuntime();
            if (Asset != null) Asset.Clear();
            if (_meshFilter == null) _meshFilter = GetComponent<MeshFilter>();
            if (_meshFilter != null && SourceMesh != null) _meshFilter.sharedMesh = SourceMesh;
        }

        public void ResetToRest()
        {
            if (State == null) return;
            State.ResetToRest();
            State.UpdateBounds();
            _solver?.Wake();
            _hashDirty = true;
            _renderer?.Apply(State);
        }

        /// <summary>
        /// Call after changing the topology of the state from outside (a custom cutter): refreshes the bounds, wakes the
        /// solver (which re uploads the changed constraints), marks the particle hash dirty and fires TopologyChanged.
        /// </summary>
        /// <summary>
        /// Particles were moved from outside the solver (a rule that puts them back out of the static anatomy): the
        /// particle hash and the bounds are made again (a body asleep keeps both from its last step, and a search near a
        /// shaft found its particles where they had been, not where they were).
        /// </summary>
        public void NotifyPositionsMoved()
        {
            if (State == null) return;
            _hashDirty = true;
            State.UpdateBounds();
        }

        public void NotifyTopologyChanged()
        {
            if (State == null) return;
            long t0 = System.Diagnostics.Stopwatch.GetTimestamp();
            State.UpdateBounds();
            _solver?.Wake();
            _hashDirty = true;
            if (_renderer != null)
            {
                _renderer.RebuildTopology();
                _renderer.Apply(State);
            }
            long t1 = System.Diagnostics.Stopwatch.GetTimestamp();
            string slowest = null;
            double slowestMs = 0;
            Action<SoftBodyObject> handlers = TopologyChanged;
            if (handlers != null)
                foreach (Delegate d in handlers.GetInvocationList())
                {
                    long h0 = System.Diagnostics.Stopwatch.GetTimestamp();
                    ((Action<SoftBodyObject>)d)(this);
                    double ms = TicksToMs(System.Diagnostics.Stopwatch.GetTimestamp() - h0);
                    if (ms > slowestMs) { slowestMs = ms; slowest = (d.Target != null ? d.Target.GetType().Name : "static") + "." + d.Method.Name; }
                }
            double total = TicksToMs(System.Diagnostics.Stopwatch.GetTimestamp() - t0);
            // A topology change that takes long is logged with its parts (the first 30), to find slow listeners.
            if (total > SlowTopologyMs && _slowTopologyLogs++ < 30)
                Debug.Log("Surgeo: '" + name + "' topology change took " + total.ToString("0.0") + " ms: drawing data " + TicksToMs(t1 - t0).ToString("0.0") +
                          " ms, slowest listener " + (slowest ?? "none") + " " + slowestMs.ToString("0.0") + " ms.");
        }

        /// <summary>Topology changes slower than this (ms) are logged with their parts.</summary>
        public static double SlowTopologyMs = 50.0;
        private int _slowTopologyLogs;
        private static double TicksToMs(long ticks) => ticks * 1000.0 / System.Diagnostics.Stopwatch.Frequency;

        // ------------------------------------------------------------------ cutting

        /// <summary>
        /// Cuts the simulation surface (and the render mesh when CutRenderMesh) with a world space blade sweep, rebinds
        /// and rebuilds the Unity mesh and fires TopologyChanged. result is the reusable per body CutResult (read it
        /// before the next cut). Speed stays in world m/s (MinimumCutSpeed is world m/s too); Force in newtons.
        /// </summary>
        public bool ApplyCut(in BladeSweep worldSweep, out CutResult result)
        {
            result = _cutResult;
            if (!IsReady || IsRigid) { _cutResult.Clear(); _cutResult.Reason = "body not ready"; return false; }
            if (!Cuttable) { _cutResult.Clear(); _cutResult.Reason = "not cuttable"; return false; }
            BladeSweep sweep = TransformSweep(in worldSweep, WorldToSim);
            RefreshCutSettings();
            if (CutHandler != null)
            {
                _cutResult.Clear();
                bool cut = CutHandler.Cut(this, in sweep, _cutResult);
                _cutResult.DidCut = cut;
                if (cut) NotifyTopologyChanged();
                return cut;
            }
            if (_surfaceCutter == null) { _cutResult.Clear(); _cutResult.Reason = "no cutter"; return false; }
            bool did = _surfaceCutter.Cut(State, in sweep, _cutSettings, _cutResult);
            if (!did) return false;
            SoftBodyAssetData data = Asset != null ? Asset.Data : null;
            bool volume = State.Volume.Count > 0 || (data != null && (data.Mode == SimulationMode.Volume || data.VolumeConstraints.Length > 0));
            if (volume) VolumeCutter.CutInteriorConstraints(State, in sweep, _cutSettings);
            if (_cutSettings.CutRenderMesh) _renderCutter.Cut(_renderState, State, in sweep, _cutSettings, _cutResult);
            State.UpdateBounds();
            _solver?.Wake();
            _hashDirty = true;
            _renderer.RebuildTopology();
            _renderer.Apply(State);
            TopologyChanged?.Invoke(this);
            return true;
        }

        /// <summary>Raised for an asynchronous request when its result has been committed on the Unity thread.</summary>
        public event Action<SoftBodyObject,CutResult> CutCommitted;
        public void NotifyCutCommitted(CutResult result,bool topologyChanged)
        {
            if(topologyChanged) NotifyTopologyChanged();
            CutCommitted?.Invoke(this,result);
        }

        private void RefreshCutSettings()
        {
            if (_cutSettings == null) _cutSettings = CutSettings.ForMaterial(EffectiveMaterial, Asset != null && Asset.Data != null ? Asset.Data.SettingsUsed : null);
            _cutSettings.Enabled = Cuttable;
            _cutSettings.MinSpeed = Mathf.Max(0f, MinimumCutSpeed);
            _cutSettings.MinForce = MinimumCutForce > 0f || ExtraCutForce > 0f ? Mathf.Max(0f, MinimumCutForce) + Mathf.Max(0f, ExtraCutForce) : 0f;
            _cutSettings.CutResistance = EffectiveMaterial != null ? EffectiveMaterial.CutResistance : 0f;
            _cutSettings.CutRenderMesh = CutRenderMesh;
            _cutSettings.MaxTrianglesPerCut = Mathf.Max(1, MaxTrianglesPerCut);
        }

        /// <summary>World sweep to simulation space: points through the affine matrix, the normal through its linear part (renormalized).</summary>
        public static BladeSweep TransformSweep(in BladeSweep sweep, Matrix4x4 worldToSim)
        {
            Vec3 P(Vec3 v) => CoreConvert.ToVec3(worldToSim.MultiplyPoint3x4(CoreConvert.ToVector3(v)));
            Vec3 n = CoreConvert.ToVec3(worldToSim.MultiplyVector(CoreConvert.ToVector3(sweep.Normal))).Normalized;
            return new BladeSweep(P(sweep.Base0), P(sweep.Tip0), P(sweep.Base1), P(sweep.Tip1), n, sweep.Speed, sweep.Force, sweep.ToolId);
        }

        // ------------------------------------------------------------------ editor helpers

        private void OnValidate()
        {
            Substeps = Mathf.Max(1, Substeps);
            SolverIterations = Mathf.Max(1, SolverIterations);
            MaxParticles = Mathf.Max(0, MaxParticles);
            CollisionMargin = Mathf.Max(0f, CollisionMargin);
            MinimumCutSpeed = Mathf.Max(0f, MinimumCutSpeed);
            MinimumCutForce = Mathf.Max(0f, MinimumCutForce);
            if (DebugOptions == null) DebugOptions = new SoftBodyDebugOptions();
        }
    }
}
