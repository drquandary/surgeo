using System;
using System.Collections.Generic;
using Surgeo.Core;
using Surgeo.Core.Deformable;
using Surgeo.Core.Geometry;
using Surgeo.Core.Tissue;
using UnityEngine;

namespace Surgeo.Runtime
{
    /// <summary>
    /// A cuttable patch of layered tissue (skin, fat, fascia, muscle) in the scene. On Build it extrudes a surface patch
    /// (a grid, optionally curved, or a given mesh) into a <see cref="LayeredTissueModel"/>, hands the simulation data to
    /// the <see cref="SoftBodyObject"/> on the same GameObject (which steps it with the usual XPBD solvers and collides
    /// it with the scene), and takes over that body's cutting (SoftBodyObject.CutHandler) and drawing
    /// (<see cref="LayeredTissueRenderer"/>). Any tool that calls SoftBodyObject.ApplyCut (the scalpel tool, scripts)
    /// therefore cuts layer by layer, as deep as its blade reaches.
    ///
    /// Small blade steps are gathered until the blade has moved MinCutAdvance (Spec), so one cut covers about a
    /// millimetre of travel however high the physics rate is. A retractor grips one wound edge through
    /// <see cref="GripWoundEdge"/>: the wall and the tissue behind it on that side, down to the depth of the incision,
    /// each particle taking a share of the retractor's displacement that fades out with distance.
    /// The patch lives in the GameObject's local space (simulation space = local space).
    /// With a Shell spec (LayeredTissueSpec.BowelWall) and a closed or tube shaped SurfaceMesh the body is the wall of a
    /// hollow organ: cuts can go through the wall, through both walls and all the way round.
    /// </summary>
    [DisallowMultipleComponent]
    [RequireComponent(typeof(SoftBodyObject))]
    [DefaultExecutionOrder(-200)] // built before helpers that read the state in their Start (rest support, procedures)
    public sealed class LayeredTissueBody : MonoBehaviour, ISoftBodyCutHandler
    {
        [Header("Patch (local space, metres)")]
        public float Width = 0.10f;
        public float Length = 0.08f;
        public float Spacing = 0.004f;
        [Tooltip("Radius of the cylinder the patch is wrapped on (0: flat). The patch centre stays at the origin.")]
        public float CurvatureRadius = 0f;
        [Tooltip("Optional surface patch (triangles wound with the normal out of the body) instead of the grid.")]
        public Mesh SurfaceMesh;

        [Header("Tissue")]
        public LayeredTissueSpec Spec = LayeredTissueSpec.AbdominalWall();
        [Tooltip("Optional: thickness of every column (per SurfaceMesh vertex) as a factor of the spec's total thickness (all layers scale). Ignored for a Shell (its wall is fitted to the lumen).")]
        public float[] ThicknessScale;
        public bool BuildOnStart = true;

        public LayeredTissueModel Model { get; private set; }
        public SoftBodyObject Body { get; private set; }
        public LayeredTissueRenderer TissueRenderer { get; private set; }
        public LayeredCutResult LastCut { get; } = new LayeredCutResult();
        public int CutCount { get; private set; }
        public double MaxCutMilliseconds { get; private set; }
        public double TotalCutMilliseconds { get; private set; }
        public double BuildMilliseconds { get; private set; }
        /// <summary>Raised after every blade step that cut or deepened.</summary>
        public event Action<LayeredTissueBody, LayeredCutResult> Incised;

        private bool _hasAnchor;
        private Vec3 _anchorBase, _anchorTip;
        private readonly List<int> _columns = new List<int>(256);

        private void Start()
        {
            if (BuildOnStart && Model == null) Build();
        }

        /// <summary>(Re)builds the model and the simulation from the settings.</summary>
        public void Build()
        {
            var clock = System.Diagnostics.Stopwatch.StartNew();
            LayeredTissueModel.WarmUp(); // compile the cutting code now, not in the middle of the first cut
            double warm = clock.Elapsed.TotalMilliseconds;
            Body = GetComponent<SoftBodyObject>();
            MeshData surface = SurfaceMesh != null ? CoreConvert.ToMeshData(SurfaceMesh, SurfaceMesh.name) : TissuePatchMesh.Grid(Width, Length, Spacing, CurvatureRadius);
            // A hollow organ wall grows inward from the outer surface: keep it thinner than half the lumen.
            float[] thickness = Spec.Shell ? LayeredTissueModel.ShellThicknessScale(surface, Spec.TotalThickness)
                : (ThicknessScale != null && ThicknessScale.Length == surface.VertexCount ? ThicknessScale : null);
            Model = LayeredTissueModel.Build(surface, Spec, out SoftBodyAssetData asset, thickness);
            asset.SourceName = name;
            Body.ExternalRenderer = true;
            Body.CutHandler = this;
            // Tens of thousands of constraints: solve them on all cores (Burst backend).
            Body.ParallelConstraints = true;
            // Cuts open this tissue, not tears: a retracted wound must not tear its ends into strips.
            Body.TearThresholdOverride = 0f;
            Body.Asset = SoftBodyAsset.CreateRuntime(asset, name + "_layered");
            Body.InitializeRuntime();
            Model.Attach(Body.State);
            TissueRenderer = GetComponent<LayeredTissueRenderer>();
            if (TissueRenderer == null) TissueRenderer = gameObject.AddComponent<LayeredTissueRenderer>();
            TissueRenderer.Bind(this);
            _hasAnchor = false;
            CutCount = 0;
            MaxCutMilliseconds = 0;
            TotalCutMilliseconds = 0;
            BuildMilliseconds = clock.Elapsed.TotalMilliseconds;
            Debug.Log("Surgeo: layered tissue '" + name + "': " + Model.ColumnCount + " columns, " + Body.State.ParticleCount + " particles, " +
                      Body.State.Distance.Count + " links, " + Body.State.Volume.Count + " tetrahedra, " + Model.LevelCount + " levels, built in " +
                      BuildMilliseconds.ToString("0") + " ms (warm up " + warm.ToString("0") + " ms).");
        }

        // ------------------------------------------------------------------ cutting (SoftBodyObject.CutHandler)

        [Tooltip("Hollow organ: at the end of a stroke (ResetBlade), incision ends this close (metres) that the blade passed between are cut through to each other (LayeredTissueModel.CloseStrokeGaps). 0 turns it off.")]
        public float CloseStrokeGap = 0.006f;
        /// <summary>Gaps closed at the end of the last stroke (hollow organs).</summary>
        public int LastGapsClosed { get; private set; }
        private readonly LayeredCutResult _gapResult = new LayeredCutResult();

        /// <summary>
        /// Forget the last blade position (call when the blade leaves the tissue or jumps, and at the end of a stroke).
        /// For a hollow organ it first closes the small gaps the stroke left between its cuts (see CloseStrokeGap).
        /// </summary>
        public void ResetBlade()
        {
            _hasAnchor = false;
            LastGapsClosed = 0;
            if (Model == null || !Spec.Shell || CloseStrokeGap <= 0f || Body == null || Body.State == null) return;
            _gapResult.Clear();
            int before = Body.State.ParticleCount;
            LastGapsClosed = Model.CloseStrokeGaps(CloseStrokeGap, Math.Max(0.001f, Spec.RefineEdgeLength), _gapResult);
            if (LastGapsClosed > 0)
            {
                CutCount += LastGapsClosed;
                Body.NotifyTopologyChanged();
                Debug.Log("Surgeo: '" + name + "': " + LastGapsClosed + " gap(s) between the cuts of the stroke closed (" + (Body.State.ParticleCount - before) + " new particles).");
            }
        }

        public bool Cut(SoftBodyObject body, in BladeSweep simSweep, CutResult result)
        {
            if (Model == null) { result.Reason = "not built"; return false; }
            float advance = Math.Max(0f, Spec.MinCutAdvance);
            // Gather blade steps: the sweep runs from the last position that cut (the anchor) to the blade now. A blade
            // that jumped (a new stroke elsewhere) starts a new anchor.
            if (!_hasAnchor || Vec3.Distance(simSweep.Tip0, _anchorTip) > Math.Max(advance * 2f, 0.002f) + Vec3.Distance(simSweep.Tip0, simSweep.Tip1))
            {
                _anchorBase = simSweep.Base0;
                _anchorTip = simSweep.Tip0;
                _hasAnchor = true;
            }
            Vec3 mid0 = (_anchorBase + _anchorTip) * 0.5f, mid1 = (simSweep.Base1 + simSweep.Tip1) * 0.5f;
            if (Vec3.Distance(mid0, mid1) < advance) { result.Reason = "gathering blade travel"; return false; }
            var sweep = new BladeSweep(_anchorBase, _anchorTip, simSweep.Base1, simSweep.Tip1, simSweep.Normal, simSweep.Speed, simSweep.Force, simSweep.ToolId);
            int before = body.State.ParticleCount;
            bool did = Model.Cut(in sweep, LastCut);
            // A hollow organ step whose crossing was too short to cut (the blade just touching the flank of a tube) keeps
            // its anchor: the next step cuts from there, so the start of the stroke is not skipped.
            if (did || !(Spec.Shell && LastCut.PathTooShort))
            {
                _anchorBase = simSweep.Base1;
                _anchorTip = simSweep.Tip1;
            }
            result.Milliseconds = LastCut.Milliseconds;
            if (!did) { result.Reason = LastCut.Reason; return false; }

            CutCount++;
            MaxCutMilliseconds = Math.Max(MaxCutMilliseconds, LastCut.Milliseconds);
            TotalCutMilliseconds += LastCut.Milliseconds;
            for (int i = before; i < body.State.ParticleCount; i++) result.NewParticles.Add(i);
            IncisionRecord rec = LastCut.IncisionId >= 0 ? Model.Incisions.Find(LastCut.IncisionId) : null;
            if (rec != null)
            {
                int from = Math.Max(0, rec.Count - Math.Max(LastCut.PathColumns, 1));
                for (int i = from; i < rec.Count; i++)
                {
                    int node = Model.Node(rec.SideA[i], 0);
                    result.CutPolyline.Add(body.State.Positions[node]);
                    result.PathParticles.Add(node);
                }
            }
            result.IntersectedTriangles = LastCut.PathColumns;
            result.Reason = LastCut.ToString();
            Incised?.Invoke(this, LastCut);
            return true;
        }

        // ------------------------------------------------------------------ retracting a wound edge

        /// <summary>A retractor's hold on one wound edge (see <see cref="GripWoundEdge"/>).</summary>
        public sealed class WoundRetraction
        {
            public int Owner;
            public int Side;
            /// <summary>Particle, its simulation space position when gripped, and the share of the displacement it takes.</summary>
            public readonly List<(int particle, Vec3 start, float scale)> Held = new List<(int, Vec3, float)>();
            public int Count => Held.Count;
        }

        private readonly List<(int particle, float scale)> _field = new List<(int, float)>(512);

        /// <summary>
        /// Grips one wound edge of an incision near a world point: the particles of that side within worldRadius
        /// (LayeredTissueModel.RetractionField: the wall and the tissue behind it down to the depth of the incision,
        /// each taking (1 - r / radius)^2 of the displacement). Move it with <see cref="SetRetraction"/>, let go with
        /// <see cref="ReleaseRetraction"/>. side 0 is the incision's SideA (right of its direction), 1 its SideB.
        /// </summary>
        public WoundRetraction GripWoundEdge(IncisionRecord incision, int side, Vector3 worldCenter, float worldRadius, int owner) =>
            GripWoundEdge(incision, side, worldCenter, worldRadius, owner, Vector3.zero, 0f, false);

        /// <summary>
        /// As above, for a retractor blade of half width worldFlat along the incision direction worldAlong: the wound edge
        /// in front of the whole blade moves with it (LayeredTissueModel.RetractionField). skipHeld leaves out particles
        /// another attachment already holds (a second grip deeper in the same wound).
        /// </summary>
        public WoundRetraction GripWoundEdge(IncisionRecord incision, int side, Vector3 worldCenter, float worldRadius, int owner, Vector3 worldAlong, float worldFlat, bool skipHeld)
        {
            var grip = new WoundRetraction { Owner = owner, Side = side };
            if (Model == null || Body == null || incision == null) return grip;
            Vec3 c = CoreConvert.ToVec3(Body.WorldToSim.MultiplyPoint3x4(worldCenter));
            Vec3 along = worldAlong.sqrMagnitude > 1e-12f ? CoreConvert.ToVec3(Body.WorldToSim.MultiplyVector(worldAlong).normalized) : Vec3.Zero;
            Func<int, bool> skip = null;
            if (skipHeld)
            {
                _heldScratch.Clear();
                var att = Body.State.Attachments;
                for (int i = 0; i < att.Count; i++) _heldScratch.Add(att.Items[i].Particle);
                skip = p => _heldScratch.Contains(p);
            }
            Model.RetractionField(incision, side, c, worldRadius * Body.WorldToSimScale, _field, along, worldFlat * Body.WorldToSimScale, skip);
            SoftBodyState s = Body.State;
            foreach (var (p, scale) in _field)
            {
                s.AddAttachment(p, s.Positions[p], 0f, 1f, owner);
                grip.Held.Add((p, s.Positions[p], scale));
            }
            Body.Solver?.Wake();
            return grip;
        }

        /// <summary>Moves a grip: every held particle's target is its start plus its share of worldOffset.</summary>
        public void SetRetraction(WoundRetraction grip, Vector3 worldOffset)
        {
            if (grip == null || Body == null || Body.State == null) return;
            Vec3 offset = CoreConvert.ToVec3(Body.WorldToSim.MultiplyVector(worldOffset));
            _targets.Clear();
            foreach (var (p, start, scale) in grip.Held) _targets[p] = start + offset * scale;
            var list = Body.State.Attachments;
            for (int i = 0; i < list.Count; i++)
            {
                ref AttachmentConstraintData a = ref list.Items[i];
                if (a.Owner == grip.Owner && _targets.TryGetValue(a.Particle, out Vec3 t)) a.Target = t;
            }
            Body.Solver?.Wake();
        }

        public void ReleaseRetraction(WoundRetraction grip)
        {
            if (grip == null || Body == null) return;
            Body.RemoveAttachments(grip.Owner);
            grip.Held.Clear();
        }

        private readonly Dictionary<int, Vec3> _targets = new Dictionary<int, Vec3>();
        private readonly HashSet<int> _heldScratch = new HashSet<int>();

        /// <summary>The incision nearest to a world point (by its path on the top surface), or null.</summary>
        public IncisionRecord NearestIncision(Vector3 worldPoint)
        {
            if (Model == null) return null;
            Vec3 p = CoreConvert.ToVec3(Body.WorldToSim.MultiplyPoint3x4(worldPoint));
            IncisionRecord best = null;
            float bestD = float.MaxValue;
            foreach (IncisionRecord rec in Model.Incisions.Incisions)
            {
                for (int i = 0; i < rec.Count; i++)
                {
                    float d = Vec3.DistanceSq(Model.TopPosition(rec.SideA[i]), p);
                    if (d < bestD) { bestD = d; best = rec; }
                }
            }
            return best;
        }

        /// <summary>Median and largest distance between the two wound edges of an incision (world metres).</summary>
        public float WoundGap(IncisionRecord incision, out float max)
        {
            max = 0f;
            if (Model == null || incision == null) return 0f;
            float median = Model.WoundSeparation(incision, out float m);
            float scale = Body.SimToWorldScale;
            max = m * scale;
            return median * scale;
        }
    }
}
