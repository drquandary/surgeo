using System;
using Surgeo.Core;
using Surgeo.Core.Deformable;
using Surgeo.Core.Geometry;
using Surgeo.Core.Tissue;
using UnityEngine;

namespace Surgeo.Runtime
{
    /// <summary>
    /// A cuttable solid organ (kidney, liver) in the scene: a <see cref="SolidTissueModel"/> (a closed surface with
    /// internal shape preserving links) built on SurfaceMesh (a closed surface wound outward, see
    /// OrganSurface.ShrinkWrap), simulated by the <see cref="SoftBodyObject"/> on the same GameObject. It takes over that
    /// body's cutting (SoftBodyObject.CutHandler) and drawing (<see cref="SolidTissueRenderer"/>), so any tool that calls
    /// SoftBodyObject.ApplyCut cuts it: the cut opens as the blade moves, as deep as the blade reaches, and a cut through
    /// the whole organ leaves two closed pieces. The organ lives in the GameObject's local space.
    /// </summary>
    [DisallowMultipleComponent]
    [RequireComponent(typeof(SoftBodyObject))]
    public sealed class SolidTissueBody : MonoBehaviour, ISoftBodyCutHandler
    {
        [Tooltip("Closed outer surface of the organ (local space, triangles wound outward).")]
        public Mesh SurfaceMesh;
        public SolidTissueSpec Spec = SolidTissueSpec.Kidney();
        public bool BuildOnStart = true;

        public SolidTissueModel Model { get; private set; }
        public SoftBodyObject Body { get; private set; }
        public SolidTissueRenderer TissueRenderer { get; private set; }
        public SolidCutResult LastCut { get; } = new SolidCutResult();
        public int CutCount { get; private set; }
        public double MaxCutMilliseconds { get; private set; }
        public double TotalCutMilliseconds { get; private set; }
        public double BuildMilliseconds { get; private set; }
        public event Action<SolidTissueBody, SolidCutResult> Incised;

        private void Start()
        {
            if (BuildOnStart && Model == null) Build();
        }

        /// <summary>(Re)builds the model and the simulation from the surface.</summary>
        public void Build()
        {
            if (SurfaceMesh == null) { Debug.LogError("Surgeo: solid organ '" + name + "' has no surface mesh."); return; }
            var clock = System.Diagnostics.Stopwatch.StartNew();
            Body = GetComponent<SoftBodyObject>();
            MeshData surface = CoreConvert.ToMeshData(SurfaceMesh, SurfaceMesh.name);
            Model = SolidTissueModel.Build(surface, Spec, out SoftBodyAssetData asset);
            asset.SourceName = name;
            Body.ExternalRenderer = true;
            Body.CutHandler = this;
            Body.TearThresholdOverride = 0f;
            Body.Asset = SoftBodyAsset.CreateRuntime(asset, name + "_solid");
            Body.InitializeRuntime();
            Model.Attach(Body.State);
            TissueRenderer = GetComponent<SolidTissueRenderer>();
            if (TissueRenderer == null) TissueRenderer = gameObject.AddComponent<SolidTissueRenderer>();
            TissueRenderer.Bind(this);
            CutCount = 0;
            MaxCutMilliseconds = 0;
            TotalCutMilliseconds = 0;
            BuildMilliseconds = clock.Elapsed.TotalMilliseconds;
            Debug.Log("Surgeo: solid organ '" + name + "': " + Body.State.ParticleCount + " particles, " + Body.State.Distance.Count + " links (" +
                      Model.CountLinks() + " internal), rest volume " + (Model.RestVolume * 1e6f).ToString("0.0") + " cm3 (simulation space), built in " +
                      BuildMilliseconds.ToString("0") + " ms.");
        }

        /// <summary>Forget the last blade position (call when the blade leaves the organ or jumps).</summary>
        public void ResetBlade() => Model?.ResetBlade();

        public bool Cut(SoftBodyObject body, in BladeSweep simSweep, CutResult result)
        {
            if (Model == null) { result.Reason = "not built"; return false; }
            int before = body.State.ParticleCount;
            bool did = Model.Cut(in simSweep, LastCut);
            result.Milliseconds = LastCut.Milliseconds;
            if (!did) { result.Reason = LastCut.Reason; return false; }
            CutCount++;
            MaxCutMilliseconds = Math.Max(MaxCutMilliseconds, LastCut.Milliseconds);
            TotalCutMilliseconds += LastCut.Milliseconds;
            for (int i = before; i < body.State.ParticleCount; i++) result.NewParticles.Add(i);
            result.Reason = LastCut.ToString();
            Incised?.Invoke(this, LastCut);
            return true;
        }
    }
}
