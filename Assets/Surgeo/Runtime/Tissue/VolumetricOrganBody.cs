using System;
using Surgeo.Core;
using Surgeo.Core.Deformable;
using Surgeo.Core.Geometry;
using Surgeo.Core.Tissue;
using UnityEngine;

namespace Surgeo.Runtime
{
    /// <summary>
    /// A cuttable solid organ (kidney, liver) in the scene, as a tetrahedral mesh with the virtual node algorithm
    /// (<see cref="VolumetricOrganModel"/>): built from SurfaceMesh (a closed surface wound outward, see
    /// OrganSurface.ShrinkWrap), simulated by the <see cref="SoftBodyObject"/> on the same GameObject. It takes over that
    /// body's cutting (SoftBodyObject.CutHandler) and drawing (<see cref="VolumetricOrganRenderer"/>), so any tool that
    /// calls SoftBodyObject.ApplyCut cuts it. Cuts may stop inside, go deeper along an earlier cut, meet or cross earlier
    /// cuts, or pass the organ more than once on one blade line. The organ lives in the GameObject's local space.
    /// </summary>
    [DisallowMultipleComponent]
    [RequireComponent(typeof(SoftBodyObject))]
    [DefaultExecutionOrder(-200)]
    public sealed partial class VolumetricOrganBody : MonoBehaviour, ISoftBodyCutHandler
    {
        [Tooltip("Closed outer surface of the organ (local space, triangles wound outward).")]
        public Mesh SurfaceMesh;
        [Tooltip("Optional: the organ's original surface (local space, same frame as SurfaceMesh; need not be closed). The outer skin is drawn onto it, so edges a wrapped SurfaceMesh rounds off stay sharp.")]
        public Mesh DetailMesh;
        public VolumetricOrganSpec Spec = VolumetricOrganSpec.Kidney();
        public bool BuildOnStart = true;
        [Tooltip("Prepare cutting and cut surfaces on an isolated worker; commit finished results without waiting.")]
        public bool BackgroundCutting = false;

        public VolumetricOrganModel Model { get; private set; }
        public SoftBodyObject Body { get; private set; }
        public VolumetricOrganRenderer TissueRenderer { get; private set; }
        public VolumetricCutResult LastCut { get; } = new VolumetricCutResult();
        public int CutCount { get; private set; }
        /// <summary>
        /// True while no blade has reached the organ since the last build: the model and the state still have the built
        /// topology, so a reset only has to put the particles back at rest (<see cref="ResetUncut"/>), not rebuild.
        /// </summary>
        public bool IsUncut => Model != null && Body != null && Body.State != null && !_cutTried;
        private bool _cutTried;

        /// <summary>
        /// Puts an uncut organ back at rest without rebuilding it (a build takes seconds for a large organ). False when
        /// the organ was cut (or a cut was asked for) since the last build: then call <see cref="Build"/>.
        /// </summary>
        public bool ResetUncut()
        {
            if (!IsUncut) return false;
            Body.ResetToRest();
            return true;
        }
        public double MaxCutMilliseconds { get; private set; }
        public double TotalCutMilliseconds { get; private set; }
        public double BuildMilliseconds { get; private set; }
        /// <summary>Totals over all cuts of the parts of a blade step (refinement, cutting, constraint update), ms.</summary>
        public double TotalRefineMilliseconds { get; private set; }
        public double TotalCutPartMilliseconds { get; private set; }
        public double TotalUpdateMilliseconds { get; private set; }
        public long TotalCutAllocatedBytes { get; private set; }
        public long MaxCutAllocatedBytes { get; private set; }
        public event Action<VolumetricOrganBody, VolumetricCutResult> Incised;

        private void Start()
        {
            if (BuildOnStart && Model == null) Build();
        }

        /// <summary>(Re)builds the model, the simulation and the drawing from the surface.</summary>
        public void Build()
        {
            StopCutWorker();
            if (SurfaceMesh == null) { Debug.LogError("Surgeo: organ '" + name + "' has no surface mesh."); return; }
            double warm = VolumetricOrganModel.WarmUp();
            if (warm > 0) Debug.Log("Surgeo: volumetric organ cutting warmed up in " + warm.ToString("0") + " ms.");
            var clock = System.Diagnostics.Stopwatch.StartNew();
            Body = GetComponent<SoftBodyObject>();
            MeshData surface = CoreConvert.ToMeshData(SurfaceMesh, SurfaceMesh.name);
            Model = VolumetricOrganModel.Build(surface, Spec, out SoftBodyAssetData asset);
            asset.SourceName = name;
            Body.ExternalRenderer = true;
            Body.CutHandler = this;
            Body.TearThresholdOverride = 0f;
            Body.Asset = SoftBodyAsset.CreateRuntime(asset, name + "_organ");
            Body.InitializeRuntime();
            Model.Attach(Body.State);
            Model.Timing = true;
            TissueRenderer = GetComponent<VolumetricOrganRenderer>();
            if (TissueRenderer == null) TissueRenderer = gameObject.AddComponent<VolumetricOrganRenderer>();
            TissueRenderer.Bind(this, DetailMesh != null ? CoreConvert.ToMeshData(DetailMesh, DetailMesh.name) : null);
            StartCutWorker();
            _cutTried = false;
            CutCount = 0;
            MaxCutMilliseconds = 0;
            TotalCutMilliseconds = 0;
            TotalRefineMilliseconds = TotalCutPartMilliseconds = TotalUpdateMilliseconds = 0;
            TotalCutAllocatedBytes = MaxCutAllocatedBytes = 0;
            BuildMilliseconds = clock.Elapsed.TotalMilliseconds;
            Debug.Log("Surgeo: organ '" + name + "': " + Model.Mesh.AliveTetCount + " tetrahedra, " + Body.State.ParticleCount + " particles, rest volume " +
                      (Model.RestVolume * 1e6f).ToString("0.0") + " cm3 (simulation space), drawn with " + TissueRenderer.VertexCount + " vertices, built in " +
                      BuildMilliseconds.ToString("0") + " ms.");
            DissectSplatRenderer.AttachIfRequested(this);
        }

        /// <summary>
        /// Forget the last blade position (call when the blade leaves the organ or jumps): the mesh is refined where the
        /// blade stopped so the cut opens up to its end.
        /// </summary>
        public void ResetBlade()
        {
            if(_cutWorker!=null) QueueReset(); else Model?.ResetBlade();
        }

        public bool Cut(SoftBodyObject body, in BladeSweep simSweep, CutResult result)
        {
            if (Model == null) { result.Reason = "not built"; return false; }
            _cutTried = true;
            if(_cutWorker!=null) return QueueSweep(simSweep,result);
            int before = body.State.ParticleCount;
            bool did = Model.Cut(in simSweep, LastCut, Time.fixedDeltaTime);
            result.Milliseconds = LastCut.Milliseconds;
            if (!did) { result.Reason = LastCut.Reason; return false; }
            CutCount++;
            MaxCutMilliseconds = Math.Max(MaxCutMilliseconds, LastCut.Milliseconds);
            TotalCutMilliseconds += LastCut.Milliseconds;
            TotalRefineMilliseconds += LastCut.RefineMilliseconds;
            TotalCutPartMilliseconds += LastCut.CutMilliseconds;
            TotalUpdateMilliseconds += LastCut.UpdateMilliseconds;
            if (LastCut.AllocatedBytes >= 0)
            {
                TotalCutAllocatedBytes += LastCut.AllocatedBytes;
                MaxCutAllocatedBytes = Math.Max(MaxCutAllocatedBytes, LastCut.AllocatedBytes);
            }
            for (int i = before; i < body.State.ParticleCount; i++) result.NewParticles.Add(i);
            result.Reason = LastCut.ToString();
            Incised?.Invoke(this, LastCut);
            return true;
        }
    }
}
