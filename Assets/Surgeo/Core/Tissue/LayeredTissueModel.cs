using System;
using System.Collections.Generic;
using System.Diagnostics;
using Surgeo.Core.Deformable;
using Surgeo.Core.Geometry;
using Surgeo.Core.Spatial;
using Surgeo.Core.Topology;

namespace Surgeo.Core.Tissue
{
    /// <summary>What one call of <see cref="LayeredTissueModel.Cut"/> did.</summary>
    public sealed class LayeredCutResult
    {
        public bool Cut;
        public string Reason = "";
        public int IncisionId = -1;
        public bool Continued;
        public int PathColumns;
        public int NewColumns;
        public int DuplicatedColumns;
        public int DeepenedColumns;
        public int RefinedEdges;
        public int DeepestLevel;
        public int MovedColumns;
        /// <summary>Incisions this call made or extended (a hollow organ can be cut in several places by one stroke).</summary>
        public int Incisions;
        /// <summary>Of those, closed loops (a hollow organ cut all the way round).</summary>
        public int Loops;
        /// <summary>The blade crossed the surface but the path was too short or too shallow to cut (it may be on the next step).</summary>
        public bool PathTooShort;
        public double Milliseconds;
        /// <summary>Time spent refining the surface near the path (part of Milliseconds).</summary>
        public double RefineMilliseconds;
        /// <summary>Time spent rebuilding the constraints, masses and surface of the changed columns (part of Milliseconds).</summary>
        public double RebuildMilliseconds;

        public void Clear()
        {
            Cut = false; Reason = ""; IncisionId = -1; Continued = false; PathColumns = 0; NewColumns = 0;
            DuplicatedColumns = 0; DeepenedColumns = 0; RefinedEdges = 0; DeepestLevel = 0; MovedColumns = 0; Milliseconds = 0;
            Incisions = 0; Loops = 0; PathTooShort = false;
            RefineMilliseconds = 0; RebuildMilliseconds = 0;
        }

        public override string ToString() =>
            (Cut ? "cut" : "no cut (" + Reason + ")") + ": incision " + IncisionId + (Continued ? " continued" : "") +
            (Incisions > 1 || Loops > 0 ? " (" + Incisions + " incisions, " + Loops + " loops)" : "") + ", path " + PathColumns +
            ", new columns " + NewColumns + ", split " + DuplicatedColumns + ", deepened " + DeepenedColumns + ", refined " + RefinedEdges +
            ", moved " + MovedColumns + ", deepest level " + DeepestLevel + ", " + Milliseconds.ToString("0.00") + " ms (refine " +
            RefineMilliseconds.ToString("0.00") + ", rebuild " + RebuildMilliseconds.ToString("0.00") + ")";
    }

    /// <summary>
    /// A patch of layered soft tissue (skin, fat, fascia, muscle) that a scalpel can cut. The top surface (a triangle
    /// mesh) is extruded inward along its normals into levels; every surface vertex becomes a column of particles, one per
    /// level, and every surface triangle a stack of prisms, each split into three tetrahedra with the diagonals chosen by
    /// column id so neighbouring prisms always share their faces. Distance constraints on the 12 prism edges and a volume
    /// constraint per tetrahedron take the material of their layer (SoftBodyState.LayerMaterials), so skin, fat, fascia
    /// and muscle keep their own stiffness and density in one XPBD body.
    ///
    /// Cutting works on the columns. The blade sweep is intersected with the top surface. Edges near the crossings are
    /// first refined to RefineEdgeLength by longest edge bisection (Rivara), which keeps the triangle shapes bounded. Each
    /// crossing then becomes a path column: a column within SnapFraction x RefineEdgeLength is moved onto the crossing
    /// (every level by the same barycentric weights, rest state included, so volume and mass stay the same), else the
    /// crossed edge or triangle is split there. No new column comes closer than half the snap distance to an old one, and
    /// a run of crossings around one vertex becomes that vertex, so the cut leaves no slivers. The incision therefore
    /// follows the blade itself, not the old triangle edges: exactly where a column could move, else within half the snap
    /// distance (0.12 mm by default).
    ///
    /// Each path column is then split in two down to the depth the blade reached there: the levels above the depth get
    /// duplicated particles for the other wound edge, the levels below stay shared, so the wound has a bottom and the
    /// tissue under it stays whole. The prisms on the blade's left move to the duplicates, and the constraints of every
    /// changed column are rebuilt locally. The faces that were inside the tissue and are now on the wound become the wound
    /// walls, one band per layer (<see cref="BuildRenderTopology"/>). A stroke that starts at the closed tip of an incision
    /// continues it (no bridge of tissue between strokes); a stroke along an existing wound deepens it. Node masses always
    /// come from the tetrahedra (rest volume times layer density), updated incrementally, so the total mass is conserved.
    ///
    /// Related work: the hybrid of a fine cut surface on a coarser volume follows Pan et al. 2015 and Sifakis et al. 2007;
    /// column splitting down to a depth is a special case of element duplication (virtual node algorithm, Molino et al.
    /// 2004) for cuts across the surface; snapping and moving vertices onto the cut follows Steinemann et al. 2006; the pre
    /// tension that makes wounds gape follows Naveed et al. 2018.
    /// </summary>
    public sealed class LayeredTissueModel
    {
        public LayeredTissueSpec Spec { get; }
        public int LevelCount { get; }
        public int IntervalCount => LevelCount - 1;
        /// <summary>Rest depth of each level below the top surface (metres).</summary>
        public float[] LevelDepth { get; }
        /// <summary>Layer index of each element layer (between level l and l + 1).</summary>
        public int[] IntervalLayer { get; }
        public MaterialPresetData[] LayerMaterials { get; }
        /// <summary>The top surface over column ids (the columns are its vertices).</summary>
        public TopologyMesh Mesh2D { get; private set; }
        public SoftBodyState State { get; private set; }
        public IncisionGraph Incisions { get; } = new IncisionGraph();
        /// <summary>Increments whenever the particles, constraints or the rendered surface changed topology.</summary>
        public int Version { get; private set; }
        public int ColumnCount => _colNodes.Count;
        public int LayerCount => Spec.Layers.Count;
        /// <summary>Submesh ids of <see cref="BuildRenderTopology"/>: 0 top, 1..LayerCount walls of layer i - 1, then bottom.</summary>
        public int SubMeshCount => LayerCount + 2;
        public int BottomSubMesh => LayerCount + 1;

        private readonly float[] _levelPrestretch;
        private readonly int[] _levelLayer;
        private readonly List<int[]> _colNodes = new List<int[]>();
        private readonly List<Vec3> _colNormal = new List<Vec3>();
        private readonly List<int> _colTwin = new List<int>();
        private readonly List<int> _colCut = new List<int>();
        private readonly List<int> _nodeLevel = new List<int>();
        private readonly List<bool> _nodePinned = new List<bool>();
        private Vec3[] _topPos = new Vec3[64];
        private Vec3[] _topRest = new Vec3[64];
        private bool[] _dirtyColumn = new bool[64];
        private bool[] _dirtyNode = new bool[64];
        private readonly List<int> _dirtyColumns = new List<int>(256);
        private readonly BladeIntersectionDetector _detector = new BladeIntersectionDetector();
        private readonly CutChainBuilder _chains = new CutChainBuilder();
        private readonly List<TriangleCut> _cuts = new List<TriangleCut>(64);
        private readonly List<CutPathNode> _nodes = new List<CutPathNode>(64);
        private readonly List<int> _tris = new List<int>(32);
        private readonly List<int> _scratch = new List<int>(32);
        private readonly HashSet<long> _addedEdges = new HashSet<long>(EdgeKeyComparer.Instance);
        private readonly Dictionary<long, int> _splitCache = new Dictionary<long, int>(EdgeKeyComparer.Instance);
        private readonly HashSet<long> _woundEdges = new HashSet<long>(EdgeKeyComparer.Instance);
        // Every surface edge between consecutive points of an incision, also where both points are still closed (the
        // first stroke of an incision can leave no opening). Refinement must not split them, or the record would list
        // two columns that are no longer neighbours.
        private readonly HashSet<long> _pathEdges = new HashSet<long>(EdgeKeyComparer.Instance);
        // Every column an incision record lists (open or closed). A new path must not use or move one (except the tip it
        // continues): splitting or moving it would break that record.
        private readonly HashSet<int> _recordColumns = new HashSet<int>();

        /// <summary>A column of a wound (split) or of an incision record: not available to a new path.</summary>
        private bool IsTaken(int col) => _colTwin[col] >= 0 || _recordColumns.Contains(col);
        private readonly HashSet<int> _snapSeen = new HashSet<int>();
        // Hollow organs: the closed ends of incisions (not loops) a path may end at and join (empty for a patch).
        private readonly HashSet<int> _joinable = new HashSet<int>();
        // Of those, the columns of open wound points inside an incision (a path running into the side of a wound joins
        // it there, a T): the record and the point.
        private readonly Dictionary<int, (IncisionRecord rec, int index)> _woundJoin = new Dictionary<int, (IncisionRecord, int)>();
        private readonly List<int> _hubRunEnd = new List<int>(64);
        private readonly List<int> _hubOf = new List<int>(64);
        private readonly List<Vec3> _hubPoint = new List<Vec3>(64);
        private double[] _nodeMass = new double[64];
        private bool[] _massFlag = new bool[64];
        private readonly List<int> _massTouched = new List<int>(1024);
        private bool _trackMass;
        private bool _surfaceOutOfStep;
        private int[] _assetDistanceLayers, _assetVolumeLayers;

        private LayeredTissueModel(LayeredTissueSpec spec)
        {
            if (spec == null || spec.Layers.Count == 0) throw new ArgumentException("The tissue needs at least one layer.");
            Spec = spec;
            LevelCount = spec.LevelCount;
            LevelDepth = new float[LevelCount];
            IntervalLayer = new int[LevelCount - 1];
            int level = 0;
            float depth = 0f;
            for (int li = 0; li < spec.Layers.Count; li++)
            {
                TissueLayerSpec layer = spec.Layers[li];
                int div = Math.Max(1, layer.Divisions);
                float step = Math.Max(1e-5f, layer.Thickness) / div;
                for (int d = 0; d < div; d++)
                {
                    IntervalLayer[level] = li;
                    depth += step;
                    level++;
                    LevelDepth[level] = depth;
                }
            }
            // In plane edges on a level take the layer above it (the top level takes the first layer): the skin's lower
            // face belongs to the skin.
            _levelLayer = new int[LevelCount];
            _levelPrestretch = new float[LevelCount];
            for (int l = 0; l < LevelCount; l++)
            {
                _levelLayer[l] = IntervalLayer[Math.Max(0, l - 1)];
                float p = spec.Layers[_levelLayer[l]].InPlanePrestretch;
                _levelPrestretch[l] = p > 0f ? p : 1f;
            }
            LayerMaterials = spec.BuildMaterials();
        }

        // ================================================================== build

        /// <summary>
        /// Extrudes a surface patch (triangles wound so their normal points out of the body) into the layers of the spec.
        /// Returns the model and, in asset, the simulation data to create the SoftBodyState from; call
        /// <see cref="Attach"/> with that state before cutting.
        /// </summary>
        public static LayeredTissueModel Build(MeshData surface, LayeredTissueSpec spec, out SoftBodyAssetData asset) =>
            Build(surface, spec, out asset, null);

        /// <summary>
        /// As <see cref="Build(MeshData, LayeredTissueSpec, out SoftBodyAssetData)"/>, with the thickness of every column
        /// scaled by thicknessScale (per surface vertex, null for 1): a hollow organ's wall must stay thinner than half
        /// the lumen (<see cref="ShellThicknessScale"/>).
        /// </summary>
        public static LayeredTissueModel Build(MeshData surface, LayeredTissueSpec spec, out SoftBodyAssetData asset, float[] thicknessScale)
        {
            if (surface == null || surface.VertexCount < 3 || surface.TriangleCount < 1) throw new ArgumentException("The tissue surface is empty.");
            var model = new LayeredTissueModel(spec);
            int cols = surface.VertexCount;
            int levels = model.LevelCount;
            model.Mesh2D = TopologyMesh.Build(cols, surface.Triangles);

            // Outward vertex normals from the triangle winding (area weighted).
            var normals = new Vec3[cols];
            int[] tri = surface.Triangles;
            for (int t = 0; t + 2 < tri.Length; t += 3)
            {
                Vec3 a = surface.Positions[tri[t]], b = surface.Positions[tri[t + 1]], c = surface.Positions[tri[t + 2]];
                Vec3 fn = Vec3.Cross(b - a, c - a);
                normals[tri[t]] += fn; normals[tri[t + 1]] += fn; normals[tri[t + 2]] += fn;
            }
            var rest = new List<Vec3>(cols * levels);
            for (int c = 0; c < cols; c++)
            {
                Vec3 nrm = normals[c].Normalized;
                if (!(nrm.LengthSq > 0.5f)) nrm = Vec3.UnitY;
                bool rim = model.Mesh2D.IsBoundaryVertex(c) && model.Mesh2D.VertexValence(c) > 0;
                float scale = thicknessScale != null && c < thicknessScale.Length && thicknessScale[c] > 0f ? thicknessScale[c] : 1f;
                var nodes = new int[levels];
                for (int l = 0; l < levels; l++)
                {
                    nodes[l] = rest.Count;
                    rest.Add(surface.Positions[c] - nrm * (model.LevelDepth[l] * scale));
                    model._nodeLevel.Add(l);
                    model._nodePinned.Add((spec.PinRim && rim) || (spec.PinBottom && l == levels - 1));
                }
                model._colNodes.Add(nodes);
                model._colNormal.Add(nrm);
                model._colTwin.Add(-1);
                model._colCut.Add(0);
            }

            var dist = new DynamicArray<DistanceConstraintData>(cols * levels * 8);
            var vol = new DynamicArray<VolumeConstraintData>(surface.TriangleCount * levels * 3);
            Vec3[] restArray = rest.ToArray();
            model._addedEdges.Clear();
            for (int t = 0; t < model.Mesh2D.TriangleSlotCount; t++)
                if (model.Mesh2D.IsAlive(t)) model.AddPrismConstraints(t, restArray, null, dist, vol, null);

            int n = restArray.Length;
            var invMass = new float[n];
            var flags = new ParticleFlags[n];
            model.ComputeMasses(restArray, vol, invMass, n);
            for (int i = 0; i < n; i++)
            {
                flags[i] = model._nodeLevel[i] == 0 ? ParticleFlags.Surface : ParticleFlags.Interior;
                if (model._nodePinned[i]) flags[i] |= ParticleFlags.Pinned;
            }
            // Mean top edge length.
            double sum = 0; int count = 0;
            foreach (long key in model.Mesh2D.EdgeKeys)
            {
                TopologyMesh.DecodeEdgeKey(key, out int ea, out int eb);
                sum += Vec3.Distance(surface.Positions[ea], surface.Positions[eb]);
                count++;
            }
            float spacing = count > 0 ? (float)(sum / count) : 0.003f;

            var topTris = new List<int>(surface.Triangles.Length);
            for (int t = 0; t + 2 < tri.Length; t += 3)
            {
                topTris.Add(model._colNodes[tri[t]][0]);
                topTris.Add(model._colNodes[tri[t + 1]][0]);
                topTris.Add(model._colNodes[tri[t + 2]][0]);
            }
            asset = new SoftBodyAssetData
            {
                SourceName = "LayeredTissue",
                Mode = SimulationMode.Volume,
                Classification = GeometryClass.ClosedSolid,
                MaterialPresetName = spec.Layers[0].Preset,
                RestPositions = restArray,
                InverseMass = invMass,
                Flags = flags,
                SurfaceParticleCount = n,
                ParticleSpacing = spacing,
                ParticleRadius = spacing * 0.5f,
                SurfaceTriangles = topTris.ToArray(),
                SurfaceTriangleSubMesh = new int[topTris.Count / 3],
                DistanceConstraints = dist.ToArray(),
                VolumeConstraints = vol.ToArray()
            };
            // The Layer field is runtime only (the asset serializer does not keep it): remember it for Attach.
            model._assetDistanceLayers = new int[dist.Count];
            for (int i = 0; i < dist.Count; i++) model._assetDistanceLayers[i] = dist.Items[i].Layer;
            model._assetVolumeLayers = new int[vol.Count];
            for (int i = 0; i < vol.Count; i++) model._assetVolumeLayers[i] = vol.Items[i].Layer;
            return model;
        }

        /// <summary>
        /// Per vertex thickness scale for the wall of a hollow organ (or any closed surface): a ray from every vertex
        /// inward finds the opposite wall at distance D, and the wall there may take at most maxFraction of D (0.4: the
        /// two walls leave a fifth of the lumen open), so the inner surface never crosses itself. Rays that find no wall
        /// (an open end) keep scale 1. The scales are then smoothed over the surface neighbours (never raised).
        /// </summary>
        public static float[] ShellThicknessScale(MeshData surface, float wallThickness, float maxFraction = 0.4f, int smoothing = 2)
        {
            int n = surface.VertexCount;
            var scale = new float[n];
            var normals = new Vec3[n];
            int[] tri = surface.Triangles;
            for (int t = 0; t + 2 < tri.Length; t += 3)
            {
                Vec3 a = surface.Positions[tri[t]], b = surface.Positions[tri[t + 1]], c = surface.Positions[tri[t + 2]];
                Vec3 fn = Vec3.Cross(b - a, c - a);
                normals[tri[t]] += fn; normals[tri[t + 1]] += fn; normals[tri[t + 2]] += fn;
            }
            var bvh = new TriangleBVH(surface.Positions, surface.Triangles);
            var mesh = TopologyMesh.Build(n, surface.Triangles);
            var nb = new List<int>(16);
            for (int i = 0; i < n; i++)
            {
                scale[i] = 1f;
                Vec3 nrm = normals[i].Normalized;
                if (!(nrm.LengthSq > 0.5f) || !(wallThickness > 0f)) continue;
                // Start a little inside so the ray does not hit the triangles around the vertex itself.
                float start = 1e-3f * wallThickness;
                Vec3 origin = surface.Positions[i] - nrm * start;
                if (bvh.Raycast(origin, -nrm, out float hit, 50f * wallThickness) < 0)
                {
                    // From a vertex on an open rim the ray grazes the rim: try again from a little inside the surface,
                    // toward the middle of the vertex's neighbours.
                    mesh.GetVertexNeighbours(i, nb);
                    Vec3 ring = Vec3.Zero;
                    foreach (int j in nb) ring += surface.Positions[j];
                    Vec3 toRing = nb.Count > 0 ? ring * (1f / nb.Count) - surface.Positions[i] : Vec3.Zero;
                    toRing -= nrm * Vec3.Dot(toRing, nrm);
                    start = 0.05f * wallThickness;
                    origin = surface.Positions[i] - nrm * start + toRing * 0.1f;
                    if (bvh.Raycast(origin, -nrm, out hit, 50f * wallThickness) < 0) continue;
                }
                float d = hit + start;
                scale[i] = Math.Min(1f, maxFraction * d / wallThickness);
            }
            if (smoothing > 0)
            {
                var next = new float[n];
                for (int it = 0; it < smoothing; it++)
                {
                    for (int i = 0; i < n; i++)
                    {
                        mesh.GetVertexNeighbours(i, nb);
                        float sum = scale[i];
                        foreach (int j in nb) sum += scale[j];
                        next[i] = Math.Min(scale[i], sum / (nb.Count + 1));
                    }
                    Array.Copy(next, scale, n);
                }
            }
            return scale;
        }

        /// <summary>Connects the model to the live state made from the asset of <see cref="Build"/>.</summary>
        public void Attach(SoftBodyState state)
        {
            State = state ?? throw new ArgumentNullException(nameof(state));
            if (state.ParticleCount != _nodeLevel.Count) throw new ArgumentException("The state does not belong to this tissue model.");
            if (_assetDistanceLayers == null || state.Distance.Count != _assetDistanceLayers.Length || state.Volume.Count != _assetVolumeLayers.Length)
                throw new ArgumentException("The state's constraints do not match the tissue model.");
            // A state made from a serialized copy of the asset lost the layers; they come back in the same order.
            for (int i = 0; i < state.Distance.Count; i++) state.Distance.Items[i].Layer = _assetDistanceLayers[i];
            for (int i = 0; i < state.Volume.Count; i++) state.Volume.Items[i].Layer = _assetVolumeLayers[i];
            state.LayerMaterials = LayerMaterials;
            state.ApplyMaterialCompliance();
            if (state.Surface == null || state.Surface.TriangleSlotCount != Mesh2D.TriangleSlotCount) RebuildStateSurface();
            RefreshTop();
            Version++;
        }

        private static bool _warmedUp;

        /// <summary>
        /// Builds and cuts a tiny patch once, so the first real cut does not pay for just in time compilation of the
        /// cutting code (about 15 ms measured on .NET 8). Cheap to call again (does nothing after the first time).
        /// </summary>
        public static void WarmUp()
        {
            if (_warmedUp) return;
            _warmedUp = true;
            var model = Build(TissuePatchMesh.Grid(0.02f, 0.02f, 0.004f), LayeredTissueSpec.AbdominalWall(), out SoftBodyAssetData asset);
            var state = SoftBodyState.FromAsset(asset, MaterialPresetData.ByName(model.Spec.Layers[0].Preset));
            model.Attach(state);
            var result = new LayeredCutResult();
            var up = new Vec3(0f, 1f, 0f);
            for (int k = 0; k < 3; k++)
            {
                var p0 = new Vec3(-0.004f + k * 0.002f, 0f, 0.0003f);
                var p1 = new Vec3(-0.002f + k * 0.002f, 0f, 0.0003f);
                model.Cut(BladeSweep.FromSegments(p0 + up * 0.01f, p0 - up * 0.01f, p1 + up * 0.01f, p1 - up * 0.01f, 1f / 60f), result);
            }
            var tris = new List<int>();
            model.BuildRenderTopology(tris, new List<int>(), new List<bool>());
            model.Validate();
        }

        // ================================================================== queries

        public int Node(int column, int level) => _colNodes[column][level];
        public int ColumnTwin(int column) => _colTwin[column];
        public int ColumnCutLevels(int column) => _colCut[column];
        public int NodeLevel(int node) => _nodeLevel[node];
        public bool NodePinned(int node) => _nodePinned[node];
        public Vec3 ColumnRestNormal(int column) => _colNormal[column];
        public int ParticleCount => _nodeLevel.Count;

        /// <summary>Current top position of a column (level 0 particle).</summary>
        public Vec3 TopPosition(int column) => State.Positions[_colNodes[column][0]];

        /// <summary>Sum of the rest volumes of all tetrahedra (m^3).</summary>
        public double TotalRestVolume()
        {
            double v = 0;
            var vol = State.Volume;
            for (int i = 0; i < vol.Count; i++) v += Math.Abs(vol.Items[i].RestVolume);
            return v;
        }

        /// <summary>Sum of the masses of all particles, pinned ones included (kg).</summary>
        public double TotalMass()
        {
            var mass = new double[State.ParticleCount];
            AccumulateMasses(State.Volume, mass);
            double m = 0;
            for (int i = 0; i < mass.Length; i++) m += mass[i];
            return m;
        }

        /// <summary>Tetrahedra whose current signed volume has the opposite sign of the rest volume or is under minFraction of it.</summary>
        public int CountInvertedTets(float minFraction = 0f)
        {
            int bad = 0;
            var vol = State.Volume;
            Vec3[] p = State.Positions;
            for (int i = 0; i < vol.Count; i++)
            {
                ref var t = ref vol.Items[i];
                float v = MathUtil.TetVolume(p[t.A], p[t.B], p[t.C], p[t.D]);
                if (v * Math.Sign(t.RestVolume) <= Math.Abs(t.RestVolume) * minFraction) bad++;
            }
            return bad;
        }

        /// <summary>Median distance (current positions) between the two top particles of the open points of an incision.</summary>
        public float WoundSeparation(IncisionRecord rec, out float max)
        {
            max = 0f;
            if (rec == null) return 0f;
            var d = new List<float>(rec.Count);
            for (int i = 0; i < rec.Count; i++)
            {
                if (!rec.IsOpen(i)) continue;
                float v = Vec3.Distance(TopPosition(rec.SideA[i]), TopPosition(rec.SideB[i]));
                d.Add(v);
                max = Math.Max(max, v);
            }
            if (d.Count == 0) return 0f;
            d.Sort();
            return d[d.Count / 2];
        }

        // ================================================================== cutting

        /// <summary>
        /// Cuts along one blade sweep (simulation space). The blade edge runs from Base to Tip; the cut reaches as deep as
        /// the tip is below the surface. Returns whether anything was cut or deepened.
        /// </summary>
        public bool Cut(in BladeSweep sweepIn, LayeredCutResult result)
        {
            result.Clear();
            var sw = Stopwatch.StartNew();
            bool did = CutInternal(sweepIn, result);
            sw.Stop();
            result.Milliseconds = sw.Elapsed.TotalMilliseconds;
            result.Cut = did;
            return did;
        }

        private bool CutInternal(BladeSweep sweep, LayeredCutResult result)
        {
            if (State == null) { result.Reason = "not attached"; return false; }
            if (sweep.IsDegenerate) { result.Reason = "degenerate sweep"; return false; }
            BeginEdit();
            RefreshTop();

            // Hollow organs: the depth a column is cut to is measured in the quad swept since the stroke began, not only in
            // this step's: the flank of a tube is cut through as the blade travels along it, a millimetre per step.
            UpdateStroke(in sweep);
            IncisionRecord cont = FindContinuation(ref sweep);
            int deepened = DeepenAlong(in sweep);
            result.DeepenedColumns = deepened;

            int contTip = cont != null ? cont.Tip : -1;
            FindCuts(in sweep, contTip);
            if (_cuts.Count > 0 && Spec.RefineRounds > 0 && Spec.RefineEdgeLength > 0f)
            {
                long t0 = Stopwatch.GetTimestamp();
                result.RefinedEdges = Refine();
                if (result.RefinedEdges > 0)
                {
                    RefreshTop();
                    FindCuts(in sweep, contTip);
                }
                result.RefineMilliseconds = Ms(t0);
            }
            // Columns close to the blade plane move onto it first; the path then runs through them instead of past them
            // at a sliver's distance.
            if (_cuts.Count > 0)
            {
                int snapped = SnapColumnsToBlade(in sweep, cont != null ? cont.Tip : -1);
                result.MovedColumns += snapped;
                if (snapped > 0)
                {
                    RefreshTop();
                    FindCuts(in sweep, contTip);
                }
            }

            bool cutAny = false;
            if (_cuts.Count > 0)
            {
                // Exact features only (ApplyChain snaps in metres and never backwards), except for rounding: a crossing
                // within 1e-4 of an edge's end is that vertex, so the two triangles on either side of a vertex that lies
                // on the blade plane join into one chain.
                _chains.Build(_topPos, Mesh2D, _cuts, 1e-4f);
                // A scalpel makes one line per stroke: the open chains, each oriented along the travel, joined in the
                // order of travel. Where the blade passes within micrometres of a vertex the crossings of the triangles
                // around it do not always share a feature, and the line falls apart into short chains; joined, the
                // columns they resolve to are neighbours again. Pieces that do not join up (the blade crossing the
                // surface in two places) are separated by KeepLongestConnectedRun.
                if (Spec.Shell) cutAny = ApplyShell(in sweep, cont, result);
                else
                {
                    StrokeNodes(in sweep);
                    if (_nodes.Count >= 2) cutAny = ApplyChain(in sweep, cont, result);
                }
            }
            if (Spec.Shell && cutAny) SanitizeRecords();
            if (_dirtyColumns.Count > 0)
            {
                long t1 = Stopwatch.GetTimestamp();
                EndEdit(); // also when only refinement or a rejected path changed the mesh
                result.RebuildMilliseconds = Ms(t1);
            }
            if (!cutAny && deepened == 0)
            {
                if (string.IsNullOrEmpty(result.Reason)) result.Reason = _cuts.Count == 0 ? "blade does not cross the surface" : "no cut path";
                return false;
            }
            return true;
        }

        private readonly List<CutPathNode> _chainNodes = new List<CutPathNode>(64);
        private readonly List<(float key, int chain)> _chainOrder = new List<(float, int)>(8);

        /// <summary>The nodes of all open chains of the last FindCuts, chain after chain in the order of the blade travel.</summary>
        private void StrokeNodes(in BladeSweep sweep)
        {
            _nodes.Clear();
            _chainOrder.Clear();
            Vec3 travel = sweep.TravelDirection;
            for (int ch = 0; ch < _chains.ChainCount; ch++)
            {
                if (_chains.IsClosed(ch)) continue;
                _chains.Nodes(ch, in sweep, _chainNodes);
                if (_chainNodes.Count < 2) continue;
                _chainOrder.Add((Vec3.Dot(_chainNodes[0].P, travel), ch));
            }
            _chainOrder.Sort((x, y) => x.key.CompareTo(y.key));
            foreach (var (_, ch) in _chainOrder)
            {
                _chains.Nodes(ch, in sweep, _chainNodes);
                foreach (CutPathNode node in _chainNodes)
                {
                    if (_nodes.Count > 0 && Vec3.DistanceSq(_nodes[_nodes.Count - 1].P, node.P) < 1e-14f) continue;
                    _nodes.Add(node);
                }
            }
        }

        private static double Ms(long start) => (Stopwatch.GetTimestamp() - start) * 1000.0 / Stopwatch.Frequency;

        private void FindCuts(in BladeSweep sweep, int contTip)
        {
            _cuts.Clear();
            _detector.Find(_topPos, Mesh2D, in sweep, null, _cuts);
            if (Incisions.Count == 0) return;
            // Drop crossings that lie along an existing wound (the blade passing through a cut it already made). A
            // crossing that starts at the closed tip of a wound and runs on is new tissue and stays; so does any crossing
            // of a triangle of the tip this stroke continues from (the sweep starts exactly at that tip), also when the
            // gaping wound edge beside it happens to lie within the tolerance.
            float tol = Math.Max(1e-4f, Spec.RefineEdgeLength * 0.35f);
            float atTip = 0.05f * Math.Max(1e-5f, Spec.RefineEdgeLength);
            for (int i = _cuts.Count - 1; i >= 0; i--)
            {
                TriangleCut c = _cuts[i];
                if (contTip >= 0 && Mesh2D.IsAlive(c.Slot))
                {
                    Mesh2D.GetTriangle(c.Slot, out int ta, out int tb, out int tc);
                    Vec3 tp = _topPos[contTip];
                    if ((ta == contTip || tb == contTip || tc == contTip) && Math.Min(Vec3.Distance(c.P0, tp), Vec3.Distance(c.P1, tp)) <= atTip) continue;
                }
                if (AlongWound((c.P0 + c.P1) * 0.5f, tol, true) && AlongWound(c.P0, tol, false) && AlongWound(c.P1, tol, false)) _cuts.RemoveAt(i);
            }
        }

        /// <summary>
        /// True when p lies within tol of the line of a wound (either edge). With strict, only points beside a segment
        /// count, not points beyond its ends.
        /// </summary>
        private bool AlongWound(Vec3 p, float tol, bool strict)
        {
            float t2 = tol * tol;
            foreach (IncisionRecord rec in Incisions.Incisions)
            {
                for (int side = 0; side < 2; side++)
                {
                    List<int> cols = side == 0 ? rec.SideA : rec.SideB;
                    for (int i = 0; i + 1 < cols.Count; i++)
                    {
                        Vec3 q = MathUtil.ClosestPointOnSegment(p, _topPos[cols[i]], _topPos[cols[i + 1]], out float s);
                        if (Vec3.DistanceSq(p, q) > t2) continue;
                        // Strict: the point must lie beside a segment, not beyond one of its ends (a point past the tip is
                        // within tol of the last open point too, but it is new tissue).
                        if (strict && (s <= 1e-3f || s >= 1f - 1e-3f)) continue;
                        return true;
                    }
                }
            }
            return false;
        }

        /// <summary>
        /// When the start of the blade is close to the open tip of an incision, moves the start of the sweep so it passes
        /// exactly through the tip; the stroke then continues that incision instead of leaving a bridge of tissue.
        /// </summary>
        private IncisionRecord FindContinuation(ref BladeSweep sweep)
        {
            IncisionRecord best = null;
            bool bestAtStart = false;
            float bestD = Spec.ContinueRadius;
            Vec3 shift = Vec3.Zero;
            foreach (IncisionRecord rec in Incisions.Incisions)
            {
                // Either closed end can be continued: the tip, or the start (the record is then turned around).
                for (int end = 0; end < 2; end++)
                {
                    int col = end == 0 ? rec.Tip : (rec.Count > 1 && !rec.IsOpen(0) ? rec.SideA[0] : -1);
                    if (col < 0) continue;
                    Vec3 p = _topPos[col];
                    Vec3 q = MathUtil.ClosestPointOnSegment(p, sweep.Base0, sweep.Tip0, out _);
                    float d = Vec3.Distance(p, q);
                    if (d >= bestD) continue;
                    // The stroke must end ahead of the end it continues (along the travel). Not "farther from the end
                    // than it started": the tissue moves while the blade travels, and the end can lie inside the sweep.
                    Vec3 q1 = MathUtil.ClosestPointOnSegment(p, sweep.Base1, sweep.Tip1, out _);
                    Vec3 travelNow = ((sweep.Base1 + sweep.Tip1) - (sweep.Base0 + sweep.Tip0)) * 0.5f;
                    if (Vec3.Dot(q1 - p, travelNow) <= 0f) continue;
                    // ... and away from the wound, not back along it: the travel must not point within 60 degrees of the
                    // incision's last segment turned back. The segment is taken in the rest shape: near the tip of a
                    // gaping wound the current shape is distorted (a wound edge point can move past the tip).
                    int nextIndex = end == 0 ? rec.Count - 2 : 1;
                    if (nextIndex >= 0 && nextIndex < rec.Count)
                    {
                        Vec3 back = State.RestPositions[_colNodes[rec.SideA[nextIndex]][0]] - State.RestPositions[_colNodes[col][0]];
                        Vec3 travel = ((sweep.Base1 + sweep.Tip1) - (sweep.Base0 + sweep.Tip0)) * 0.5f;
                        if (Vec3.Dot(back, travel) > 0.5f * back.Length * travel.Length) continue;
                    }
                    best = rec;
                    bestAtStart = end == 1;
                    bestD = d;
                    shift = p - q;
                }
            }
            if (best != null)
            {
                if (bestAtStart) best.Reverse();
                // Through the tip, and a little behind it: a quad edge that runs exactly through a vertex gives
                // numerically arbitrary crossings (the tip's own triangles can be missed); crossings just behind the tip
                // resolve to the tip (ApplyChain).
                Vec3 back = sweep.TravelDirection * (-0.02f * Math.Max(1e-5f, Spec.RefineEdgeLength));
                sweep.Base0 += shift + back;
                sweep.Tip0 += shift + back;
            }
            return best;
        }

        private bool _hasStroke;
        private BladeSweep _depthSweep;
        private Vec3 _lastBase1, _lastTip1;

        /// <summary>Hollow organs: the quad from the start of this stroke to the blade now (a new stroke when the blade jumped or turned).</summary>
        private void UpdateStroke(in BladeSweep sweep)
        {
            if (!Spec.Shell) { _depthSweep = sweep; return; }
            float tol = 1e-4f + 0.1f * Math.Max(1e-5f, Spec.RefineEdgeLength);
            // Joined: this step starts where the last one ended, or (a step whose start was held back because the step
            // before it was too short to cut, LayeredTissueBody) on the line the stroke has swept so far.
            bool joined = _hasStroke &&
                ((Vec3.Distance(sweep.Base0, _lastBase1) <= tol && Vec3.Distance(sweep.Tip0, _lastTip1) <= tol) ||
                 (Vec3.Distance(sweep.Base0, MathUtil.ClosestPointOnSegment(sweep.Base0, _depthSweep.Base0, _lastBase1, out _)) <= tol &&
                  Vec3.Distance(sweep.Tip0, MathUtil.ClosestPointOnSegment(sweep.Tip0, _depthSweep.Tip0, _lastTip1, out _)) <= tol));
            if (joined)
            {
                Vec3 first = _depthSweep.TravelDirection, now = sweep.TravelDirection;
                if (Vec3.Dot(first, now) < 0.87f) joined = false; // turned more than 30 degrees
                // The blade must stay on the straight line of the stroke so far (a stroke that follows a curved organ up
                // and down would make the quad from its start cut deeper than the blade went).
                float straight = 0.2f * Math.Max(1e-5f, Spec.RefineEdgeLength);
                if (Vec3.Distance(sweep.Tip1, MathUtil.ClosestPointOnSegment(sweep.Tip1, _depthSweep.Tip0, _lastTip1 + (_lastTip1 - _depthSweep.Tip0) * 10f, out _)) > straight ||
                    Vec3.Distance(sweep.Base1, MathUtil.ClosestPointOnSegment(sweep.Base1, _depthSweep.Base0, _lastBase1 + (_lastBase1 - _depthSweep.Base0) * 10f, out _)) > straight)
                    joined = false;
            }
            _depthSweep = joined
                ? new BladeSweep(_depthSweep.Base0, _depthSweep.Tip0, sweep.Base1, sweep.Tip1, sweep.Normal, sweep.Speed, sweep.Force, sweep.ToolId)
                : sweep;
            _hasStroke = true;
            _lastBase1 = sweep.Base1;
            _lastTip1 = sweep.Tip1;
        }

        /// <summary>
        /// Hollow organs, at the end of a stroke: closes the small gaps a stroke left between incision ends it made. Where
        /// the blade crosses a tube, its front and back wall cuts meet at the flanks; a coarse blade step can end each
        /// wall cut one or two columns short of the other (or of its own start, round the tube), so the organ stays joined
        /// by a strand the blade passed through. For every pair of incision ends (an open tip, or a closed start) within
        /// maxGap of each other whose columns both lie inside the quad swept by this stroke (within tol), the wall is cut
        /// from one end to the other (a short through cut that continues the first incision and joins the second), as a
        /// surgeon would finish a cut with a snip. Ends the stroke did not pass between are left alone. Returns the
        /// number of gaps closed; result accumulates the cuts.
        /// </summary>
        /// <summary>How far a gap snip runs past each end, as a fraction of RefineEdgeLength.</summary>
        public static float GapSnipOverrun = 0.25f;

        /// <summary>Why the last gap snip of <see cref="CloseStrokeGaps"/> did not cut (null when none failed), for logs and tests.</summary>
        public string LastGapFailure { get; private set; }

        public int CloseStrokeGaps(float maxGap, float tol, LayeredCutResult result)
        {
            LastGapFailure = null;
            if (!Spec.Shell || !_hasStroke || State == null) return 0;
            BladeSweep stroke = _depthSweep;
            stroke.Quad(out Vec3 qa, out Vec3 qb, out Vec3 qc, out Vec3 qd);
            int closed = 0;
            var scratch = new LayeredCutResult();
            for (int round = 0; round < 8; round++)
            {
                RefreshTop();
                // Incision ends inside the stroke's quad: (record, column).
                var ends = new List<(IncisionRecord rec, int col)>();
                foreach (IncisionRecord rec in Incisions.Incisions)
                {
                    if (rec.Closed || rec.Count < 2) continue;
                    if (rec.Tip >= 0) ends.Add((rec, rec.Tip));
                    if (!rec.IsOpen(0)) ends.Add((rec, rec.SideA[0]));
                }
                bool Inside(int col)
                {
                    Vec3 p = _topPos[col];
                    float d1 = Vec3.Distance(p, MathUtil.ClosestPointOnTriangle(p, qa, qb, qc, out _));
                    float d2 = Vec3.Distance(p, MathUtil.ClosestPointOnTriangle(p, qa, qc, qd, out _));
                    return Math.Min(d1, d2) <= tol;
                }
                int bestA = -1, bestB = -1;
                float bestD = maxGap;
                for (int i = 0; i < ends.Count; i++)
                    for (int j = i + 1; j < ends.Count; j++)
                    {
                        int a = ends[i].col, b = ends[j].col;
                        if (a == b) continue;
                        // The two ends of one incision close it into a loop only when it is long enough to go round.
                        if (ReferenceEquals(ends[i].rec, ends[j].rec) && ends[i].rec.Count < MinLoopColumns) continue;
                        float d = Vec3.Distance(_topPos[a], _topPos[b]);
                        if (d > bestD || !Inside(a) || !Inside(b)) continue;
                        bestD = d; bestA = a; bestB = b;
                    }
                if (bestA < 0) break;
                // A blade along the wall's normal, from well outside to well inside, moved from one end to the other.
                // One normal for both ends (their mean, made square to the gap): the snip's quad is then flat and holds the
                // columns between the ends from top to bottom.
                Vec3 pa = _topPos[bestA], pb = _topPos[bestB];
                Vec3 gap = (pb - pa).Normalized;
                Vec3 n = ColumnCurrentNormal(bestA) + ColumnCurrentNormal(bestB);
                n = (n - gap * Vec3.Dot(n, gap)).Normalized;
                if (!(n.LengthSq > 0.5f)) break;
                float reach = 2f * Math.Max(ColumnThickness(bestA), ColumnThickness(bestB)) + Spec.RefineEdgeLength;
                // The snip starts and ends a little past the two ends, so both lie inside its quad.
                Vec3 sa = pa - gap * (GapSnipOverrun * Spec.RefineEdgeLength), sb = pb + gap * (GapSnipOverrun * Spec.RefineEdgeLength);
                var snip = new BladeSweep(sa + n * reach, sa - n * reach, sb + n * reach, sb - n * reach, stroke.Normal, Math.Max(stroke.Speed, 0.01f), stroke.Force, stroke.ToolId);
                _hasStroke = false; // its own stroke: the depth is measured in the snip's quad
                bool did = Cut(in snip, scratch);
                if (!did) { LastGapFailure = scratch.ToString() + " (gap " + (Vec3.Distance(pa, pb) * 1000f).ToString("0.00") + " mm)"; _hasStroke = true; _depthSweep = stroke; break; }
                closed++;
                result.DuplicatedColumns += scratch.DuplicatedColumns;
                result.PathColumns += scratch.PathColumns;
                result.Loops += scratch.Loops;
                result.Milliseconds += scratch.Milliseconds;
                _hasStroke = true;
                _depthSweep = stroke;
            }
            return closed;
        }

        /// <summary>Deepens the open points of existing incisions the blade passes through.</summary>
        private int DeepenAlong(in BladeSweep stepSweep)
        {
            int count = 0;
            float tol = Math.Max(Spec.RefineEdgeLength, 1e-4f);
            BladeSweep sweep = Spec.Shell ? _depthSweep : stepSweep;
            sweep.Quad(out Vec3 qa, out Vec3 qb, out Vec3 qc, out Vec3 qd);
            int maxLevel = MaxCutLevel;
            foreach (IncisionRecord rec in Incisions.Incisions)
            {
                for (int i = 0; i < rec.Count; i++)
                {
                    if (!rec.IsOpen(i)) continue;
                    int a = rec.SideA[i], b = rec.SideB[i];
                    Vec3 mid = (_topPos[a] + _topPos[b]) * 0.5f;
                    Vec3 c1 = MathUtil.ClosestPointOnTriangle(mid, qa, qb, qc, out _);
                    Vec3 c2 = MathUtil.ClosestPointOnTriangle(mid, qa, qc, qd, out _);
                    float d = Math.Min(Vec3.Distance(mid, c1), Vec3.Distance(mid, c2));
                    if (d > tol + 0.5f * Vec3.Distance(_topPos[a], _topPos[b])) continue;
                    // A patch: the depth below the wound's own surface normal, the two edges' normals together. A wound
                    // edge held open turns its columns' surface (up to sideways, facing the other edge), and the depth
                    // along one edge's normal alone then falls short: the stroke did not deepen there.
                    Vec3 wn = Spec.Shell ? Vec3.Zero : WoundNormal(a, b);
                    int level = Spec.Shell ? Math.Min(maxLevel, CutLevel(a, mid, in sweep)) : Math.Min(maxLevel, LevelForDepth(a, DepthBelow(mid, wn, in sweep)));
                    DeepenTrace?.Invoke(rec.Id, i, Spec.Shell ? 0f : DepthBelow(mid, wn, in sweep), Vec3.Dot(ColumnCurrentNormal(a), _colNormal[a]), level, _colCut[a]);
                    if (level <= _colCut[a]) continue;
                    Deepen(a, b, level);
                    rec.Levels[i] = level;
                    count++;
                }
            }
            return count;
        }

        /// <summary>
        /// Diagnostics: called for every open incision point a stroke along the wound reaches (incision id, point, depth of
        /// the blade tip below the point along the column's current normal, cosine between that normal and the column's
        /// rest normal, the level the blade reaches, the level the point was cut to). Null in normal use.
        /// </summary>
        public static Action<int, int, float, float, int, int> DeepenTrace;

        /// <summary>
        /// When 1 or more, no cut goes deeper than this level, whatever the blade reaches (a surgeon who cuts down to a
        /// layer and stops there: through the skin and fat to the aponeurosis, say). A cut to level L separates the
        /// node levels above L; the level L nodes stay joined (the bottom of the wound). -1 (the default) leaves the
        /// depth to the blade and the spec.
        /// </summary>
        public int CutLevelLimit = -1;

        private int MaxCutLevel
        {
            get
            {
                int max = Spec.Shell || Spec.AllowThroughCut ? LevelCount :
                    (Spec.MaxCutLevel >= 1 ? Math.Min(Spec.MaxCutLevel, LevelCount - 1) : Math.Max(1, LevelCount - 2));
                return CutLevelLimit >= 1 ? Math.Min(max, CutLevelLimit) : max;
            }
        }

        private void Deepen(int a, int b, int level)
        {
            int from = _colCut[a];
            int[] nb = _colNodes[b];
            for (int l = from; l < level; l++)
            {
                if (nb[l] != _colNodes[a][l]) continue;
                nb[l] = DuplicateNode(_colNodes[a][l]);
            }
            _colCut[a] = level;
            _colCut[b] = level;
            MarkColumnAndFan(a);
            MarkColumnAndFan(b);
        }

        /// <summary>Converts a chain of crossings into path columns, splits them and records the incision.</summary>
        private bool ApplyChain(in BladeSweep sweep, IncisionRecord cont, LayeredCutResult result)
        {
            var path = new List<int>(_nodes.Count);
            var levels = new List<int>(_nodes.Count);
            _splitCache.Clear();
            ResolvePath(in sweep, cont != null ? cont.Tip : -1, false, false, result, path, levels);
            KeepLongestConnectedRun(path, levels);
            return ApplyRun(in sweep, cont, path, levels, false, result);
        }

        /// <summary>
        /// Steps 1 and 2 of a cut: the crossings in _nodes to columns (-1 where the path breaks), with the gaps a turned
        /// over triangle left bridged. With localDirection, "ahead" means along the chain itself (the local direction
        /// from the node before to the node after) instead of along the blade travel: the crossings of a hollow organ run
        /// round the tube, across the travel and back. loop: the nodes form a closed loop.
        /// </summary>
        private void ResolvePath(in BladeSweep sweep, int tip, bool localDirection, bool loop, LayeredCutResult result, List<int> path, List<int> levels)
        {
            // 1. Crossings to columns. A crossing that cannot become a column (a wound edge, a column already split)
            // breaks the path (-1). See ResolveNode for the snapping.
            path.Clear(); levels.Clear();
            int maxLevel = MaxCutLevel;
            Vec3 planeNormal = sweep.PlaneNormal;
            Vec3 travel = sweep.TravelDirection;
            float snapDist = Math.Max(0f, Spec.SnapFraction) * Math.Max(1e-5f, Spec.RefineEdgeLength);
            // Edge crossings at the very end of their edge are that vertex; a continued stroke starts at the tip.
            for (int k = 0; k < _nodes.Count; k++)
            {
                CutPathNode nd = _nodes[k];
                if (nd.Vertex >= 0 || nd.A < 0) continue;
                int at = Vec3.Distance(nd.P, _topPos[nd.A]) <= 1e-3f * snapDist ? nd.A : (Vec3.Distance(nd.P, _topPos[nd.B]) <= 1e-3f * snapDist ? nd.B : -1);
                if (at < 0) continue;
                nd.Vertex = at; nd.A = nd.B = -1; nd.P = _topPos[at];
                _nodes[k] = nd;
            }
            if (tip >= 0 && _nodes.Count > 0 && _nodes[0].Vertex != tip)
            {
                float d0 = Vec3.Distance(_nodes[0].P, _topPos[tip]);
                if (d0 <= 0.25f * snapDist)
                {
                    // The tip's own crossing (the sweep starts just behind the tip): it is the tip.
                    CutPathNode nd = _nodes[0];
                    nd.Vertex = tip; nd.A = nd.B = -1; nd.P = _topPos[tip];
                    _nodes[0] = nd;
                }
                else if (TouchesTip(tip, _nodes[0], snapDist))
                {
                    // The first point is one step from the tip, but the piece from the tip to it is missing (it ran along
                    // a surface edge of the tip, which is no crossing, or it fell into another chain): the path starts at
                    // the tip. Replacing that point by the tip would drop it and leave the path without a link to the tip.
                    _nodes.Insert(0, new CutPathNode { P = _topPos[tip], Vertex = tip, A = -1, B = -1, T = 0f, Slot = -1 });
                }
                else if (d0 <= snapDist)
                {
                    CutPathNode nd = _nodes[0];
                    nd.Vertex = tip; nd.A = nd.B = -1; nd.P = _topPos[tip];
                    _nodes[0] = nd;
                }
            }
            MarkHubRuns(0.5f * snapDist);
            int count = _nodes.Count;
            for (int k = 0; k < _nodes.Count; k++)
            {
                CutPathNode node = _nodes[k];
                int prev = path.Count > 0 ? path[path.Count - 1] : -1;
                Vec3 dir = travel;
                if (localDirection && count >= 2)
                {
                    int kb = k > 0 ? k - 1 : (loop ? count - 1 : 0);
                    int ka = k < count - 1 ? k + 1 : (loop ? 0 : count - 1);
                    Vec3 d = _nodes[ka].P - _nodes[kb].P;
                    if (d.LengthSq > 1e-18f) dir = d.Normalized;
                }
                int col = -1;
                bool resolved = false;
                if (_hubRunEnd[k] >= 0)
                {
                    col = ResolveHub(_hubOf[k], _hubPoint[k], prev, dir, tip, result);
                    if (col != -1) { resolved = true; k = _hubRunEnd[k]; }
                }
                if (!resolved) col = ResolveNode(in node, prev, dir, planeNormal, tip, result);
                if (col == -2) continue; // behind the path so far: skipped
                if (col < 0)
                {
                    if (prev >= 0) { path.Add(-1); levels.Add(0); }
                    continue;
                }
                if (col == prev) continue;
                if (localDirection)
                {
                    // Along the chain, a column is used once. A crossing that resolves to a column the path already has
                    // (the chain running along a surface edge, zigzagging between its ends) is skipped; a loop may come
                    // back to its first column at its end only.
                    if (path.Count > 0 && col == path[0] && loop && path.Count >= 3) { path.Add(col); levels.Add(levels[0]); break; }
                    if (path.Contains(col)) continue;
                }
                path.Add(col);
                levels.Add(Math.Min(maxLevel, CutLevel(col, node.P, in sweep)));
            }
            // 2. Join neighbours that are not joined by a surface edge through a common neighbour near the blade plane.
            BridgeGaps(path, levels, planeNormal, sweep.Base0, snapDist);
        }

        /// <summary>
        /// Steps 3 to 6 of a cut: trims the ends the blade did not reach deep enough, splits the columns of one connected
        /// run of path columns and records the incision (a closed loop when loop is set: the path then returns to its
        /// first column, which is not repeated in path).
        /// </summary>
        private bool ApplyRun(in BladeSweep sweep, IncisionRecord cont, List<int> path, List<int> levels, bool loop, LayeredCutResult result)
        {
            // 3. Trim the ends the blade did not reach deep enough; fill shallow gaps inside with one level. The open tip
            // of the incision this stroke continues is always cut, or a bridge of tissue would stay there.
            if (loop)
            {
                if (path.Count < 3) { result.Reason = "loop too short"; return false; }
                for (int i = 0; i < levels.Count; i++) if (levels[i] < 1) levels[i] = 1;
            }
            else
            {
                if (cont != null && path.Count > 0 && path[0] == cont.Tip && levels[0] < 1) levels[0] = 1;
                // Hollow organs: an end at the closed end of an incision (continued or joined) is always cut, or a bridge
                // of tissue stays between the two (the blade meets the wall there at a graze, so its depth is small).
                if (Spec.Shell && path.Count > 1)
                {
                    if (levels[0] < 1 && (ClosedEndOwner(path[0]) != null || _joinable.Contains(path[0]))) levels[0] = Math.Max(1, levels[1]);
                    int e = path.Count - 1;
                    if (levels[e] < 1 && (ClosedEndOwner(path[e]) != null || _joinable.Contains(path[e]))) levels[e] = Math.Max(1, levels[e - 1]);
                }
                while (path.Count > 0 && levels[0] < 1) { path.RemoveAt(0); levels.RemoveAt(0); }
                while (path.Count > 0 && levels[levels.Count - 1] < 1) { path.RemoveAt(path.Count - 1); levels.RemoveAt(levels.Count - 1); }
                if (path.Count < 2) { result.Reason = "path too short or too shallow"; result.PathTooShort = true; return false; }
                for (int i = 0; i < levels.Count; i++) if (levels[i] < 1) levels[i] = 1;
            }

            // 4. The incision this stroke belongs to.
            IncisionRecord rec = null;
            if (!loop)
            {
                if (cont != null && cont.Tip == path[0]) rec = cont;
                else
                {
                    foreach (IncisionRecord r in Incisions.Incisions) if (r.Tip == path[0]) { rec = r; break; }
                }
            }
            bool continued = rec != null;
            if (rec == null) rec = Incisions.Create();

            // 5. Split the columns along the path.
            int n = path.Count;
            var sideB = new int[n];
            // A continued stroke starts at the closed tip of the incision: the tip becomes an inner point of the path,
            // with the incision's previous point before it.
            int recLast = continued ? rec.Count - 1 : -1;
            bool tipIsLast = continued && recLast >= 1 && rec.SideA[recLast] == path[0];
            for (int i = 0; i < n; i++)
            {
                int p = path[i];
                bool interior = loop || ((i > 0 || tipIsLast) && i < n - 1);
                // An end on the rim of the surface is open (the cut runs off the tissue). The closed end of another
                // incision lies on a boundary too (its wound): that end is joined by JoinEnd instead.
                bool open = interior || (Mesh2D.IsBoundaryVertex(p) && !_joinable.Contains(p));
                int prevA = i > 0 ? path[i - 1] : (loop ? path[n - 1] : (tipIsLast ? rec.SideA[recLast - 1] : -1));
                int prevB = i > 0 ? sideB[i - 1] : (tipIsLast && !loop ? rec.SideB[recLast - 1] : -1);
                int next = i < n - 1 ? path[i + 1] : (loop ? path[0] : -1);
                int nextB = loop && i == n - 1 ? sideB[0] : -1;
                // After an open point (the previous point of this path, or the continued tip's point behind it) the duplicate
                // goes to the side of that point's SideB half, so the record stays consistent however sharply the path turns
                // (a stroke that continues an incision back the way it came).
                bool byPrevHalf = prevA >= 0 && prevB >= 0 && prevA != prevB;
                sideB[i] = open ? SplitColumn(p, levels[i], prevA, prevB, next, nextB, false, byPrevHalf) : p;
                if (sideB[i] != p) result.DuplicatedColumns++;
                // Hollow organs: incisions that list p (a closed end, a wound column, the end of an open record) list the half
                // their neighbours join now. Not the incision continued from p: p becomes an inner point of its path and is
                // recorded below.
                if (sideB[i] != p && Spec.Shell) FixEndsAt(p, sideB[i], i == 0 && tipIsLast ? rec : null);
            }

            // 6. Record.
            if (continued)
            {
                int last = rec.Count - 1;
                if (last >= 0 && rec.SideA[last] == path[0])
                {
                    rec.SideB[last] = sideB[0];
                    rec.Levels[last] = levels[0];
                }
                else
                {
                    rec.SideA.Add(path[0]); rec.SideB.Add(sideB[0]); rec.Levels.Add(levels[0]);
                }
            }
            else
            {
                rec.SideA.Add(path[0]); rec.SideB.Add(sideB[0]); rec.Levels.Add(levels[0]);
            }
            for (int i = 1; i < n; i++)
            {
                rec.SideA.Add(path[i]); rec.SideB.Add(sideB[i]); rec.Levels.Add(levels[i]);
                rec.RestLength += Vec3.Distance(State.RestPositions[_colNodes[path[i - 1]][0]], State.RestPositions[_colNodes[path[i]][0]]);
            }
            if (loop)
            {
                // A loop returns to its first point (listed twice, so consecutive points always share a surface edge).
                rec.SideA.Add(path[0]); rec.SideB.Add(sideB[0]); rec.Levels.Add(levels[0]);
                rec.RestLength += Vec3.Distance(State.RestPositions[_colNodes[path[n - 1]][0]], State.RestPositions[_colNodes[path[0]][0]]);
                rec.Closed = true;
                rec.Tip = -1;
            }
            else rec.Tip = sideB[n - 1] == path[n - 1] ? path[n - 1] : -1;
            if (!loop && n >= 2 && _joinable.Contains(path[n - 1]) && sideB[n - 1] == path[n - 1]) JoinEnd(rec, levels[n - 1], result);
            rec.Strokes++;
            if (result.IncisionId < 0) result.IncisionId = rec.Id;
            result.Continued |= continued;
            result.PathColumns += n;
            result.Incisions++;
            if (loop) result.Loops++;
            int deepest = 0;
            foreach (int l in levels) deepest = Math.Max(deepest, l);
            result.DeepestLevel = Math.Max(result.DeepestLevel, deepest);
            if (Spec.Shell) RefreshJoinable();
            return true;
        }

        /// <summary>
        /// True when a path node lies one step from the tip: a vertex joined to it by a surface edge (or an edge crossing
        /// within snap of such a vertex, which ResolveNode turns into it), or a crossing on the far edge of a triangle of
        /// the tip.
        /// </summary>
        private bool TouchesTip(int tip, in CutPathNode node, float snap)
        {
            if (node.Vertex >= 0) return node.Vertex != tip && Mesh2D.HasEdge(tip, node.Vertex);
            if (node.A < 0 || node.B < 0 || node.A == tip || node.B == tip) return false;
            bool a = Mesh2D.HasEdge(tip, node.A), b = Mesh2D.HasEdge(tip, node.B);
            if (a && b) return true;
            if (a && Vec3.Distance(node.P, _topPos[node.A]) <= snap) return true;
            return b && Vec3.Distance(node.P, _topPos[node.B]) <= snap;
        }

        private readonly List<int> _bridgeScratch = new List<int>(16);

        /// <summary>
        /// Where two consecutive path columns share no surface edge, inserts their common neighbour nearest to the blade
        /// plane when it lies within maxDistance of it and is not on a wound. This happens where the tissue moved while
        /// the blade travelled so that a small surface triangle turned over in the current shape (for example at the tip
        /// of a gaping incision): the crossings then skip a column the path must pass through.
        /// </summary>
        private void BridgeGaps(List<int> path, List<int> levels, Vec3 planeNormal, Vec3 planePoint, float maxDistance)
        {
            if (planeNormal.LengthSq < 0.5f) return;
            for (int i = 0; i + 1 < path.Count; i++)
            {
                int a = path[i], b = path[i + 1];
                if (a < 0 || b < 0 || a == b || Mesh2D.HasEdge(a, b)) continue;
                Mesh2D.GetVertexNeighbours(a, _bridgeScratch);
                int best = -1;
                float bestD = maxDistance;
                foreach (int c in _bridgeScratch)
                {
                    if (c == b || !Mesh2D.HasEdge(c, b) || IsTaken(c) || _colCut[c] > 0 || path.Contains(c)) continue;
                    float d = Math.Abs(Vec3.Dot(_topPos[c] - planePoint, planeNormal));
                    if (d <= bestD) { bestD = d; best = c; }
                }
                if (best < 0) continue;
                path.Insert(i + 1, best);
                levels.Insert(i + 1, Math.Max(levels[i], levels[i + 1]));
                i++;
            }
        }

        /// <summary>
        /// Keeps the longest part of path whose consecutive columns share a surface edge (with avoidRim, an edge of two
        /// triangles: not on the rim or a wound); entries of -1 break it.
        /// </summary>
        private const int MinLoopColumns = 6;

        private void KeepLongestConnectedRun(List<int> path, List<int> levels, bool avoidRim = false)
        {
            int bestStart = 0, bestLen = path.Count > 0 && path[0] >= 0 ? 1 : 0;
            int start = 0;
            for (int i = 1; i <= path.Count; i++)
            {
                bool joined = i < path.Count && path[i] >= 0 && path[i - 1] >= 0 && Mesh2D.HasEdge(path[i - 1], path[i]) && !(avoidRim && Mesh2D.IsBoundaryEdge(path[i - 1], path[i]));
                if (joined) continue;
                int runStart = path[start] >= 0 ? start : start + 1;
                if (i - runStart > bestLen) { bestLen = i - runStart; bestStart = runStart; }
                start = i;
            }
            if (bestStart == 0 && bestLen == path.Count) return;
            path.RemoveRange(bestStart + bestLen, path.Count - bestStart - bestLen);
            levels.RemoveRange(bestStart + bestLen, levels.Count - bestStart - bestLen);
            path.RemoveRange(0, bestStart);
            levels.RemoveRange(0, bestStart);
        }

        /// <summary>
        /// A blade passing close to a vertex with many edges crosses several of them right next to each other; splitting
        /// each would leave slivers a few micrometres wide. Marks every run of consecutive edge crossings that all share
        /// one vertex (the hub) and has two crossings closer than minGap: _hubRunEnd[k] is the last node of the run
        /// starting at k (else -1), _hubOf[k] its hub, _hubPoint[k] the crossing nearest the hub. The path stays
        /// connected when the run is replaced by its hub: the crossings before and after the run lie on triangles of it.
        /// </summary>
        private void MarkHubRuns(float minGap)
        {
            _hubRunEnd.Clear(); _hubOf.Clear(); _hubPoint.Clear();
            for (int i = 0; i < _nodes.Count; i++) { _hubRunEnd.Add(-1); _hubOf.Add(-1); _hubPoint.Add(default); }
            int k = 0;
            while (k + 1 < _nodes.Count)
            {
                CutPathNode first = _nodes[k], second = _nodes[k + 1];
                int hub = -1;
                if (first.Vertex < 0 && first.A >= 0 && second.Vertex < 0 && second.A >= 0)
                {
                    if (first.A == second.A || first.A == second.B) hub = first.A;
                    else if (first.B == second.A || first.B == second.B) hub = first.B;
                }
                if (hub < 0) { k++; continue; }
                int m = k + 1;
                while (m + 1 < _nodes.Count && _nodes[m + 1].Vertex < 0 && _nodes[m + 1].A >= 0 && (_nodes[m + 1].A == hub || _nodes[m + 1].B == hub)) m++;
                float gap = float.MaxValue, nearest = float.MaxValue;
                Vec3 point = first.P;
                for (int j = k; j <= m; j++)
                {
                    if (j > k) gap = Math.Min(gap, Vec3.Distance(_nodes[j].P, _nodes[j - 1].P));
                    float d = Vec3.Distance(_nodes[j].P, _topPos[hub]);
                    if (d < nearest) { nearest = d; point = _nodes[j].P; }
                }
                if (gap < minGap)
                {
                    _hubRunEnd[k] = m;
                    _hubOf[k] = hub;
                    _hubPoint[k] = point;
                }
                k = m;
            }
        }

        /// <summary>
        /// Tries to replace a marked run by its hub: the hub moves onto the crossing nearest to it, or is already within
        /// minDist of it. Returns the hub column, -2 when it would take the path backwards, or -1 when the run must be
        /// cut crossing by crossing (the hub cannot move and is too far from the path).
        /// </summary>
        private int ResolveHub(int hub, Vec3 point, int prev, Vec3 travel, int tip, LayeredCutResult result)
        {
            if (hub == prev) return prev;
            if (hub != tip && IsTaken(hub) && !_joinable.Contains(hub)) return -1;
            float snap = Math.Max(0f, Spec.SnapFraction) * Math.Max(1e-5f, Spec.RefineEdgeLength);
            float minDist = 0.5f * snap;
            if (hub != tip && !_joinable.Contains(hub) && Vec3.Distance(_topPos[hub], point) > 1e-3f * snap)
            {
                if (MoveColumnTo(hub, point, minDist)) result.MovedColumns++;
                else if (Vec3.Distance(_topPos[hub], point) >= minDist) return -1;
            }
            if (prev >= 0 && Vec3.Dot(_topPos[hub], travel) <= Vec3.Dot(_topPos[prev], travel)) return -2;
            return hub;
        }

        /// <summary>
        /// Turns one crossing into a column. A column within SnapFraction x RefineEdgeLength of the crossing is used and
        /// moved onto it (<see cref="MoveColumnTo"/>), unless it is a wound column or lies behind the path so far; else the
        /// crossed edge is split where the blade plane meets it, or the triangle is split at the point (or its nearest
        /// edge when the point is that close to it). Returns the column, -1 when the crossing cannot become one (breaks
        /// the path), -2 when it would take the path backwards (skipped).
        /// </summary>
        private int ResolveNode(in CutPathNode node, int prev, Vec3 travel, Vec3 planeNormal, int tip, LayeredCutResult result)
        {
            float snap = Math.Max(0f, Spec.SnapFraction) * Math.Max(1e-5f, Spec.RefineEdgeLength);
            float eps = 1e-3f * snap;
            float prevProgress = prev >= 0 ? Vec3.Dot(_topPos[prev], travel) : float.NegativeInfinity;

            // Where the crossing is now. An edge crossing is recomputed on the current edge: a column moved onto the path
            // earlier in this stroke may have changed where the blade plane meets the edge (up to its very end).
            Vec3 point = node.P;
            int exact = node.Vertex;
            // The chain builder also maps a point just outside its triangle to a corner; that is no exact vertex.
            if (exact >= 0 && Vec3.Distance(_topPos[exact], node.P) > eps) exact = -1;
            float edgeT = 0f;
            bool edge = exact < 0 && node.A >= 0;
            if (edge)
            {
                // A hollow organ is cut chain by chain; a crossing on an edge an earlier chain of this stroke split is
                // that split.
                if (Spec.Shell && _splitCache.TryGetValue(TopologyMesh.EdgeKey(node.A, node.B), out int earlier)) return earlier == prev ? prev : earlier;
                if (!Mesh2D.HasEdge(node.A, node.B)) return -1;
                edgeT = PlaneParameter(node.A, node.B, node.P, planeNormal, node.T);
                point = _topPos[node.A] + (_topPos[node.B] - _topPos[node.A]) * edgeT;
            }
            if (prev >= 0)
            {
                // The same point as the last path column, or behind it. (A crossing merely near the last column is not
                // merged into it unless that column is a corner of the crossing's own edge or triangle, see Consider:
                // otherwise the next column might not share an edge with it.)
                if (Vec3.Distance(point, _topPos[prev]) <= eps) return prev;
                if (Vec3.Dot(point, travel) <= prevProgress + eps) return -2;
            }

            // Snap candidates: the crossing's own vertex, the ends of its edge, or the corners of its triangle. A candidate
            // is moved onto the crossing, so it may lie a little behind the last column; wound and record columns (IsTaken)
            // are no candidates, and a crossing right next to one is at the wound and breaks the path.
            float minDist = 0.5f * snap;
            int best = -1;
            float bestD = snap, woundD = float.MaxValue;
            void Consider(int v)
            {
                if (v < 0 || v >= _colNodes.Count) return;
                float d = Vec3.Distance(_topPos[v], point);
                if (v != tip && v != prev && IsTaken(v) && !_joinable.Contains(v)) { woundD = Math.Min(woundD, d); return; }
                if (d <= bestD) { bestD = d; best = v; }
            }
            int triangle = -1;
            Vec3 bary = default;
            if (exact >= 0)
            {
                if (exact != tip && exact != prev && IsTaken(exact) && !_joinable.Contains(exact)) return -1;
                if (prev >= 0 && exact != prev && Vec3.Dot(_topPos[exact], travel) <= prevProgress + eps) return -2;
                return exact;
            }
            if (edge)
            {
                Consider(node.A);
                Consider(node.B);
            }
            else
            {
                triangle = LocateTriangle(point, node.Slot, prev, out bary);
                if (triangle < 0) return -1;
                Mesh2D.GetTriangle(triangle, out int a, out int b, out int c);
                Consider(a); Consider(b); Consider(c);
            }
            if (woundD < minDist) return -1;
            if (best >= 0)
            {
                if (best == prev) return prev;
                bool ahead = prev < 0 || Vec3.Dot(_topPos[best], travel) > prevProgress + eps;
                if (best == tip) return ahead ? best : -2;
                // The closed end of another incision (a hollow organ only): the path ends there, where it is.
                if (_joinable.Contains(best)) return ahead ? best : -2;
                if (Vec3.Distance(_topPos[best], point) <= eps) return ahead ? best : -2;
                if (MoveColumnTo(best, point, minDist)) { result.MovedColumns++; return best; }
                // It cannot move onto the path without spoiling its triangles. Very close, use it where it is (a small
                // error, better than a sliver); farther away, split so the path stays exact.
                if (bestD < 0.2f * snap) return ahead ? best : -2;
            }
            if (edge)
            {
                long key = TopologyMesh.EdgeKey(node.A, node.B);
                // A wound, or a closed stretch of an incision (its record must keep its points neighbours): the path breaks.
                if (IsWoundEdge(node.A, node.B) || _pathEdges.Contains(key)) return -1;
                if (_splitCache.TryGetValue(key, out int done)) return done;
                int w = SplitEdge(node.A, node.B, Math.Min(0.98f, Math.Max(0.02f, edgeT)));
                _splitCache[key] = w;
                result.NewColumns++;
                return w;
            }
            {
                // Inside a triangle: split the nearest edge when a face split would make a sliver along it.
                Mesh2D.GetTriangle(triangle, out int a, out int b, out int c);
                int ea = -1, eb = -1;
                float et = 0f, ed = minDist;
                for (int e = 0; e < 3; e++)
                {
                    int u = e == 0 ? a : (e == 1 ? b : c);
                    int v = e == 0 ? b : (e == 1 ? c : a);
                    Vec3 q = MathUtil.ClosestPointOnSegment(point, _topPos[u], _topPos[v], out float tq);
                    float d = Vec3.Distance(q, point);
                    if (d > ed) continue;
                    if (IsWoundEdge(u, v) || _pathEdges.Contains(TopologyMesh.EdgeKey(u, v))) return -1; // at a wound or an incision
                    ed = d; ea = u; eb = v; et = tq;
                }
                if (ea >= 0)
                {
                    // Split the edge beside the point, then move the new column onto the point (exact path).
                    int w = SplitEdge(ea, eb, Math.Min(0.98f, Math.Max(0.02f, et)));
                    result.NewColumns++;
                    if (MoveColumnTo(w, point, minDist)) result.MovedColumns++;
                    return w;
                }
                int f = SplitFace(triangle, bary);
                result.NewColumns++;
                return f;
            }
        }

        /// <summary>True when the surface edge between two columns lies along a wound (a wound wall hangs from it).</summary>
        public bool IsWoundEdge(int a, int b) => _woundEdges.Contains(TopologyMesh.EdgeKey(a, b));

        /// <summary>The surface edges along the two wound edges of every incision (both ends of a segment on one side).</summary>
        private void RebuildWoundEdges()
        {
            _woundEdges.Clear();
            _pathEdges.Clear();
            _recordColumns.Clear();
            foreach (IncisionRecord rec in Incisions.Incisions)
            {
                foreach (int c in rec.SideA) _recordColumns.Add(c);
                foreach (int c in rec.SideB) _recordColumns.Add(c);
                for (int i = 0; i + 1 < rec.Count; i++)
                {
                    _pathEdges.Add(TopologyMesh.EdgeKey(rec.SideA[i], rec.SideA[i + 1]));
                    _pathEdges.Add(TopologyMesh.EdgeKey(rec.SideB[i], rec.SideB[i + 1]));
                    if (!rec.IsOpen(i) && !rec.IsOpen(i + 1)) continue;
                    _woundEdges.Add(TopologyMesh.EdgeKey(rec.SideA[i], rec.SideA[i + 1]));
                    _woundEdges.Add(TopologyMesh.EdgeKey(rec.SideB[i], rec.SideB[i + 1]));
                }
            }
        }

        /// <summary>
        /// Duplicates column p for the other wound edge. The triangles around p are grouped by the edges they share, with
        /// the path edges as barriers; the group on the blade's left gets the duplicate (with leftByPrevHalf and two
        /// groups: the group of the previous point's SideB half, prevB, when the wound behind p is open). Levels above depth get new
        /// particles, the others stay shared.
        /// </summary>
        private int SplitColumn(int p, int depth, int prevA, int prevB, int next, int nextB = -1, bool leftByPrev = false, bool leftByPrevHalf = false)
        {
            Mesh2D.GetVertexTriangles(p).CopyToList(_tris);
            int m = _tris.Count;
            if (m < 2) return p;
            var label = new int[m];
            for (int i = 0; i < m; i++) label[i] = -1;
            int groups = 0;
            for (int i = 0; i < m; i++)
            {
                if (label[i] >= 0) continue;
                var stack = new Stack<int>();
                stack.Push(i);
                label[i] = groups;
                while (stack.Count > 0)
                {
                    int cur = stack.Pop();
                    int t = _tris[cur];
                    Mesh2D.GetTriangle(t, out int a, out int b, out int c);
                    for (int e = 0; e < 3; e++)
                    {
                        int x = e == 0 ? a : (e == 1 ? b : c);
                        if (x == p || x == prevA || x == prevB || x == next || x == nextB) continue;
                        for (int j = 0; j < m; j++)
                        {
                            if (label[j] >= 0) continue;
                            if (Mesh2D.TriangleHasVertex(_tris[j], x)) { label[j] = groups; stack.Push(j); }
                        }
                    }
                }
                groups++;
            }
            if (groups < 2) return p;
            int leftGroup = -1;
            for (int i = 0; i < m && leftGroup < 0; i++)
            {
                if (leftByPrevHalf && groups == 2) { if (Mesh2D.TriangleHasVertex(_tris[i], prevB) && !Mesh2D.TriangleHasVertex(_tris[i], prevA)) leftGroup = label[i]; }
                else if (leftByPrev) { if (prevB >= 0 && HasDirectedEdge(_tris[i], prevB, p)) leftGroup = label[i]; }
                else if (nextB >= 0 && HasDirectedEdge(_tris[i], p, nextB)) leftGroup = label[i];
                else if (nextB < 0 && next >= 0 && HasDirectedEdge(_tris[i], p, next)) leftGroup = label[i];
                else if (next < 0 && prevB >= 0 && HasDirectedEdge(_tris[i], prevB, p)) leftGroup = label[i];
            }
            if (leftGroup < 0) return p;
            // More than two groups: the path runs through the closed end of another wound, whose gap splits one side of
            // the path in two. Both parts on the blade's left get the duplicate: the group at the path's next edge and
            // the group at its previous edge.
            int leftGroup2 = leftGroup;
            if (groups > 2 && !leftByPrev)
            {
                int before = prevB >= 0 ? prevB : prevA;
                for (int i = 0; i < m && before >= 0; i++)
                    if (HasDirectedEdge(_tris[i], before, p)) { leftGroup2 = label[i]; break; }
            }

            int q = NewColumn(_colNormal[p]);
            int[] src = _colNodes[p];
            int[] dst = _colNodes[q];
            for (int l = 0; l < LevelCount; l++) dst[l] = l < depth ? DuplicateNode(src[l]) : src[l];
            for (int i = 0; i < m; i++)
                if (label[i] == leftGroup || label[i] == leftGroup2) ReplaceCornerMirrored(_tris[i], p, q);
            // A column split a second time (a hollow organ path through the end of another wound) keeps its first twin;
            // the new copy is listed by the records only.
            if (_colTwin[p] < 0) { _colTwin[p] = q; _colTwin[q] = p; }
            else _colTwin[q] = -1;
            _colCut[p] = depth; _colCut[q] = depth;
            MarkColumnAndFan(p);
            MarkColumnAndFan(q);
            return q;
        }

        /// <summary>
        /// Moves a column whose vertex a crossing snapped to onto the crossing point (the blade path). Every level moves by
        /// the same barycentric weights in the triangle of its fan that holds the point, in the current and the rest state
        /// alike, so the column stays a column; then along the column so that the volume under each level's surface stays
        /// the same (on a curved shell the flat placement would cut the corner off). Refused for rim, pinned, wound and record columns
        /// and when a triangle of the fan would lose more than three quarters of its area.
        /// </summary>
        private bool MoveColumnTo(int col, Vec3 target, float minEdge)
        {
            if (Vec3.DistanceSq(_topPos[col], target) < 1e-14f) return false;
            if (IsTaken(col) || _colCut[col] > 0 || Mesh2D.IsBoundaryVertex(col)) return false;
            int[] nodes = _colNodes[col];
            if (_nodePinned[nodes[0]]) return false;
            Mesh2D.GetVertexTriangles(col).CopyToList(_scratch);
            int best = -1;
            float bestScore = -1e-4f;
            Vec3 w = default;
            foreach (int t in _scratch)
            {
                Mesh2D.GetTriangle(t, out int a, out int b, out int c);
                Vec3 bw = MathUtil.Barycentric(target, _topPos[a], _topPos[b], _topPos[c]);
                float score = Math.Min(bw.x, Math.Min(bw.y, bw.z));
                if (score > bestScore) { bestScore = score; best = t; w = bw; }
            }
            if (best < 0) return false;
            w = new Vec3(Math.Max(0f, w.x), Math.Max(0f, w.y), Math.Max(0f, w.z));
            float sum = w.x + w.y + w.z;
            if (!(sum > 0f)) return false;
            w *= 1f / sum;
            Mesh2D.GetTriangle(best, out int ta, out int tb, out int tc);
            Vec3 newRest = _topRest[ta] * w.x + _topRest[tb] * w.y + _topRest[tc] * w.z;
            Vec3 normal = _colNormal[col];
            foreach (int t in _scratch)
            {
                Mesh2D.GetTriangle(t, out int x, out int y, out int z);
                Vec3 ox = _topRest[x], oy = _topRest[y], oz = _topRest[z];
                Vec3 px = x == col ? newRest : ox, py = y == col ? newRest : oy, pz = z == col ? newRest : oz;
                float before = Vec3.Dot(Vec3.Cross(oy - ox, oz - ox), normal);
                float after = Vec3.Dot(Vec3.Cross(py - px, pz - px), normal);
                if (!(after > 0.25f * before)) return false;
                // Shape: no triangle of the fan may end up worse than 0.25 (1 is equilateral), or lose more than 30 % of
                // its quality when it was already worse than that.
                float qBefore = MathUtil.TriangleQuality(ox, oy, oz), qAfter = MathUtil.TriangleQuality(px, py, pz);
                if (qAfter < Math.Min(0.25f, 0.7f * qBefore)) return false;
                // No edge from the moved column shorter than minEdge.
                if (Vec3.Distance(px, py) < minEdge || Vec3.Distance(py, pz) < minEdge || Vec3.Distance(pz, px) < minEdge)
                {
                    bool touches = (x == col && (Vec3.Distance(px, py) < minEdge || Vec3.Distance(pz, px) < minEdge)) ||
                                   (y == col && (Vec3.Distance(px, py) < minEdge || Vec3.Distance(py, pz) < minEdge)) ||
                                   (z == col && (Vec3.Distance(py, pz) < minEdge || Vec3.Distance(pz, px) < minEdge));
                    if (touches) return false;
                }
            }
            int[] na = _colNodes[ta], nb = _colNodes[tb], nc = _colNodes[tc];
            SoftBodyState s = State;
            for (int l = 0; l < LevelCount; l++)
            {
                int ia = na[l], ib = nb[l], ic = nc[l], i = nodes[l];
                Vec3 pos = s.Positions[ia] * w.x + s.Positions[ib] * w.y + s.Positions[ic] * w.z;
                Vec3 prev = s.PrevPositions[ia] * w.x + s.PrevPositions[ib] * w.y + s.PrevPositions[ic] * w.z;
                Vec3 vel = s.Velocities[ia] * w.x + s.Velocities[ib] * w.y + s.Velocities[ic] * w.z;
                Vec3 rest = s.RestPositions[ia] * w.x + s.RestPositions[ib] * w.y + s.RestPositions[ic] * w.z;
                // Keep the volume: the flat placement cuts the corner off a curved surface. The volume the level's surface
                // encloses is linear in the node's position (p . G, G from the fan's other corners), so a shift along the
                // column restores it exactly, in the rest and the current shape alike.
                Vec3 oldRest = s.RestPositions[i], oldPos = s.Positions[i];
                s.RestPositions[i] = rest + KeepFanVolume(col, l, s.RestPositions, oldRest, rest, normal);
                Vec3 shift = KeepFanVolume(col, l, s.Positions, oldPos, pos, normal);
                s.Positions[i] = pos + shift; s.PrevPositions[i] = prev + shift; s.Velocities[i] = vel;
            }
            MarkColumnAndFan(col);
            SetTop(col);
            return true;
        }

        /// <summary>
        /// Moves every column within the snap distance of the blade's path on the surface (the crossing segments found
        /// by FindCuts) onto the blade plane, so the incision passes exactly through it. Without this, a path passing
        /// a vertex at a fraction of an edge length leaves long thin triangles beside the wound, whose prisms invert when
        /// the wound opens. Rim, pinned and wound columns and the continued tip stay. Returns the columns moved.
        /// </summary>
        private int SnapColumnsToBlade(in BladeSweep sweep, int tip)
        {
            Vec3 n = sweep.PlaneNormal;
            if (!(n.LengthSq > 0.5f)) return 0;
            float snap = Math.Max(0f, Spec.SnapFraction) * Math.Max(1e-5f, Spec.RefineEdgeLength);
            float eps = 1e-3f * snap;
            int moved = 0;
            _snapSeen.Clear();
            foreach (TriangleCut cut in _cuts)
            {
                if (!Mesh2D.IsAlive(cut.Slot)) continue;
                Mesh2D.GetTriangle(cut.Slot, out int a, out int b, out int c);
                for (int k = 0; k < 3; k++)
                {
                    int v = k == 0 ? a : (k == 1 ? b : c);
                    if (!_snapSeen.Add(v) || v == tip || IsTaken(v)) continue;
                    Vec3 p = _topPos[v];
                    Vec3 q = MathUtil.ClosestPointOnSegment(p, cut.P0, cut.P1, out _);
                    if (Vec3.Distance(p, q) > snap) continue;
                    float off = Vec3.Dot(p - cut.P0, n);
                    if (Math.Abs(off) <= eps) continue;
                    if (MoveColumnTo(v, p - n * off, 0.5f * snap)) moved++;
                }
            }
            return moved;
        }

        /// <summary>Where the plane through p with the given normal crosses the surface edge (a, b), from a, in [0, 1].</summary>
        private float PlaneParameter(int a, int b, Vec3 p, Vec3 planeNormal, float fallback)
        {
            Vec3 pa = _topPos[a], pb = _topPos[b];
            float den = Vec3.Dot(pb - pa, planeNormal);
            float t = fallback;
            if (Math.Abs(den) > 1e-4f * Vec3.Distance(pa, pb)) t = Vec3.Dot(p - pa, planeNormal) / den;
            return MathUtil.Saturate(t);
        }

        private bool HasDirectedEdge(int t, int from, int to)
        {
            Mesh2D.GetTriangle(t, out int a, out int b, out int c);
            return (a == from && b == to) || (b == from && c == to) || (c == from && a == to);
        }

        /// <summary>Finds the triangle containing p (current top positions): the hint slot, then the fan of a column, then all.</summary>
        private int LocateTriangle(Vec3 p, int hintSlot, int nearColumn, out Vec3 bary)
        {
            bary = default;
            int best = -1;
            float bestScore = float.NegativeInfinity;
            void Test(int t, ref Vec3 bb)
            {
                if (!Mesh2D.IsAlive(t)) return;
                Mesh2D.GetTriangle(t, out int a, out int b, out int c);
                Vec3 w = MathUtil.Barycentric(p, _topPos[a], _topPos[b], _topPos[c]);
                float score = Math.Min(w.x, Math.Min(w.y, w.z));
                if (score > bestScore) { bestScore = score; best = t; bb = w; }
            }
            Vec3 found = default;
            if (hintSlot >= 0) Test(hintSlot, ref found);
            if (bestScore < -1e-3f && nearColumn >= 0)
            {
                Mesh2D.GetVertexTriangles(nearColumn).CopyToList(_scratch);
                foreach (int t in _scratch) Test(t, ref found);
            }
            if (bestScore < -1e-3f)
                for (int t = 0; t < Mesh2D.TriangleSlotCount; t++) Test(t, ref found);
            bary = found;
            if (bestScore < -0.05f) return -1;
            bary = new Vec3(Math.Max(0f, bary.x), Math.Max(0f, bary.y), Math.Max(0f, bary.z));
            float s = bary.x + bary.y + bary.z;
            bary = s > 0f ? bary * (1f / s) : new Vec3(1f / 3f, 1f / 3f, 1f / 3f);
            return best;
        }

        // ================================================================== hollow organs

        private readonly List<List<CutPathNode>> _shellChains = new List<List<CutPathNode>>(8);
        private readonly List<bool> _shellClosed = new List<bool>(8);

        private sealed class Run
        {
            public readonly List<int> Path = new List<int>();
            public readonly List<int> Levels = new List<int>();
            public bool Loop;
            public int First => Path[0];
            public int Last => Path[Path.Count - 1];
            public void Reverse() { Path.Reverse(); Levels.Reverse(); }
        }

        /// <summary>
        /// Hollow organs: the columns a path may run into and join there: the closed ends of incisions and the columns of
        /// their open wounds. Made again after every run of a stroke, so a later run of the same stroke joins what an
        /// earlier one made (an end it closed, a wound it opened) instead of treating it as uncut tissue or the rim.
        /// </summary>
        private void RefreshJoinable()
        {
            _joinable.Clear();
            foreach (IncisionRecord rec in Incisions.Incisions)
            {
                if (rec.Closed || rec.Count < 2) continue;
                if (rec.Tip >= 0) _joinable.Add(rec.Tip);
                if (!rec.IsOpen(0)) _joinable.Add(rec.SideA[0]);
            }
            _woundJoin.Clear();
            foreach (IncisionRecord rec in Incisions.Incisions)
            {
                int points = rec.Closed ? rec.Count - 1 : rec.Count;
                for (int i = rec.Closed ? 0 : 1; i < (rec.Closed ? points : points - 1); i++)
                {
                    if (!rec.IsOpen(i)) continue;
                    foreach (int col in new[] { rec.SideA[i], rec.SideB[i] })
                    {
                        if (_joinable.Contains(col)) continue;
                        _woundJoin[col] = (rec, i);
                        _joinable.Add(col);
                    }
                }
            }
        }

        /// <summary>
        /// Cuts a hollow organ (Spec.Shell). One stroke can cross the outer surface in several places: the front and the
        /// back wall of a tube, or all the way round it. Every chain of crossings becomes columns on its own (in its own
        /// direction); the connected runs of columns are joined where their ends meet, a run that comes back to its start
        /// is a loop, and every run is cut and recorded as an incision of its own.
        /// </summary>
        private bool ApplyShell(in BladeSweep sweep, IncisionRecord cont, LayeredCutResult result)
        {
            _splitCache.Clear();
            int tip = cont != null ? cont.Tip : -1;
            // An incision that opened nothing (a first step of two columns, both closed) changed no tissue: it is dropped,
            // so the next steps of the stroke, whose paths run over the same columns, start the incision afresh.
            bool dropped = false;
            for (int i = Incisions.Incisions.Count - 1; i >= 0; i--)
            {
                IncisionRecord r = Incisions.Incisions[i];
                bool open = false;
                for (int k = 0; k < r.Count && !open; k++) open = r.IsOpen(k);
                if (open) continue;
                Incisions.Incisions.RemoveAt(i);
                if (r == cont) { cont = null; tip = -1; }
                dropped = true;
            }
            if (dropped) RebuildWoundEdges();
            RefreshJoinable();
            try { return ApplyShellRuns(in sweep, cont, tip, result); }
            finally { _joinable.Clear(); _woundJoin.Clear(); }
        }

        private bool ApplyShellRuns(in BladeSweep sweep, IncisionRecord cont, int tip, LayeredCutResult result)
        {
            // The chains refer to the surface before this stroke changed it: copy them all first.
            _shellChains.Clear(); _shellClosed.Clear();
            for (int ch = 0; ch < _chains.ChainCount; ch++)
            {
                bool closed = _chains.Nodes(ch, in sweep, _chainNodes);
                if (_chainNodes.Count < 2) continue;
                _shellChains.Add(new List<CutPathNode>(_chainNodes));
                _shellClosed.Add(closed);
            }
            var runs = new List<Run>();
            var path = new List<int>(64);
            var levels = new List<int>(64);
            for (int c = 0; c < _shellChains.Count; c++)
            {
                _nodes.Clear();
                _nodes.AddRange(_shellChains[c]);
                bool closed = _shellClosed[c];
                ResolvePath(in sweep, tip, true, closed, result, path, levels);
                // The last crossing of a loop can resolve to the first column again.
                bool wraps = false;
                if (path.Count > 1 && path[path.Count - 1] >= 0 && path[path.Count - 1] == path[0])
                {
                    path.RemoveAt(path.Count - 1); levels.RemoveAt(levels.Count - 1);
                    wraps = true;
                }
                int before = runs.Count;
                SplitIntoRuns(path, levels, runs);
                int made = runs.Count - before;
                if (made <= 0) continue;
                Run first = runs[before], last = runs[runs.Count - 1];
                bool joins = wraps || (closed && last.Path.Count > 0 && Mesh2D.HasEdge(last.Last, first.First));
                if (!joins) continue;
                if (made == 1)
                {
                    if (first.Path.Count >= 3) first.Loop = true;
                }
                else
                {
                    // The run that crosses the start of the loop: the last run continues into the first.
                    last.Path.AddRange(first.Path); last.Levels.AddRange(first.Levels);
                    runs.RemoveAt(before);
                }
            }
            MergeRuns(runs);

            // A column may be split only once per stroke: a run that meets a column an earlier run used keeps its longest
            // part without it.
            var used = new HashSet<int>();
            bool any = false;
            foreach (Run r in runs)
            {
                if (r.Path.Count < 2) continue;
                // A loop round a triangle or two (the blade grazing the wall) encloses no tissue to cut out: it is an
                // open run. A ring round an organ has many more columns.
                if (r.Loop && r.Path.Count < MinLoopColumns) r.Loop = false;
                // A run never goes along an edge on the rim or on a wound (an edge of one triangle): the blade grazing
                // along an earlier incision cuts nothing new there, and a split column could keep that edge on one side
                // only. The run keeps its longest part without such edges.
                // Likewise consecutive columns must share an edge (runs joined end to end by MergeRuns may not).
                bool alongRim = false;
                for (int i = 1; i < r.Path.Count && !alongRim; i++) alongRim = Mesh2D.IsBoundaryEdge(r.Path[i - 1], r.Path[i]) || !Mesh2D.HasEdge(r.Path[i - 1], r.Path[i]);
                if (r.Loop && r.Path.Count > 1 && !Mesh2D.HasEdge(r.Path[r.Path.Count - 1], r.Path[0])) r.Loop = false;
                if (alongRim)
                {
                    r.Loop = false;
                    KeepLongestConnectedRun(r.Path, r.Levels, true);
                    if (r.Path.Count < 2) continue;
                }
                if (!r.Loop)
                {
                    // A run continues the incision whose closed end it starts at (every run of the stroke, not only the one
                    // FindContinuation lined the blade up with): an end near such an end is joined to it first, then a
                    // run that only ends at one is turned round, and an incision continued from its start is turned round.
                    AttachToOpenEnd(r, true);
                    AttachToOpenEnd(r, false);
                    bool startsAtEnd = ClosedEndOwner(r.First) != null, endsAtEnd = ClosedEndOwner(r.Last) != null;
                    if (!startsAtEnd && endsAtEnd) r.Reverse();
                    IncisionRecord owner = ClosedEndOwner(r.First);
                    if (owner != null && owner.Tip != r.First) owner.Reverse();
                    // A run that continues an incision must not come back onto it (the blade travelling at a slant
                    // along its own wound): it stops before the first column of that incision, except its closed start.
                    if (owner != null)
                    {
                        var own = new HashSet<int>(owner.SideA);
                        own.UnionWith(owner.SideB);
                        int start = owner.Count >= 2 && !owner.IsOpen(0) ? owner.SideA[0] : -1;
                        for (int i = 1; i < r.Path.Count; i++)
                        {
                            if (!own.Contains(r.Path[i]) || r.Path[i] == start) continue;
                            r.Path.RemoveRange(i, r.Path.Count - i);
                            r.Levels.RemoveRange(i, r.Levels.Count - i);
                            break;
                        }
                        if (r.Path.Count < 2) continue;
                    }
                    // A run that comes round to the closed start of the incision it continues ends there: the incision
                    // closes into a loop (JoinEnd), it does not run on past its own start.
                    if (owner != null && owner.Count >= 2 && !owner.IsOpen(0))
                    {
                        int at = r.Path.IndexOf(owner.SideA[0], 1);
                        if (at > 0 && at < r.Path.Count - 1)
                        {
                            r.Path.RemoveRange(at + 1, r.Path.Count - at - 1);
                            r.Levels.RemoveRange(at + 1, r.Levels.Count - at - 1);
                        }
                    }
                }
                bool clash = false;
                foreach (int col in r.Path) if (used.Contains(col)) { clash = true; break; }
                if (clash)
                {
                    for (int i = 0; i < r.Path.Count; i++) if (used.Contains(r.Path[i])) r.Path[i] = -1;
                    r.Loop = false;
                    KeepLongestConnectedRun(r.Path, r.Levels);
                    if (r.Path.Count < 2 || r.Path[0] < 0) continue;
                }
                if (r.Loop)
                {
                    // A loop the blade did not cut deep enough everywhere opens where it is shallow.
                    int shallow = -1;
                    for (int i = 0; i < r.Levels.Count && shallow < 0; i++) if (r.Levels[i] < 1) shallow = i;
                    if (shallow >= 0)
                    {
                        var p2 = new List<int>(r.Path.Count + 1);
                        var l2 = new List<int>(r.Path.Count + 1);
                        for (int k = 0; k <= r.Path.Count; k++) { int i = (shallow + k) % r.Path.Count; p2.Add(r.Path[i]); l2.Add(r.Levels[i]); }
                        r.Path.Clear(); r.Path.AddRange(p2);
                        r.Levels.Clear(); r.Levels.AddRange(l2);
                        r.Loop = false;
                        // The run now starts and ends at the same (shallow) column; trimming removes both ends.
                    }
                }
                IncisionRecord c = cont != null && !r.Loop && r.First == cont.Tip ? cont : null;
                var p = new List<int>(r.Path);
                var l = new List<int>(r.Levels);
                if (ApplyRun(in sweep, c, p, l, r.Loop, result))
                {
                    any = true;
                    foreach (int col in p) used.Add(col);
                }
            }
            if (CloseGaps(in sweep, result, used)) any = true;
            return any;
        }

        /// <summary>
        /// Hollow organs: closed ends of incisions that face each other across one or two surface edges near the blade
        /// (the last steps of a transection, where the blade leaves the organ and crosses no new tissue) are joined: the
        /// tip is continued to the other end, which closes a loop or joins two incisions. used: the columns this stroke's
        /// runs cut.
        /// </summary>
        private bool CloseGaps(in BladeSweep sweep, LayeredCutResult result, HashSet<int> used)
        {
            bool any = false;
            _depthSweep.Quad(out Vec3 qa, out Vec3 qb, out Vec3 qc, out Vec3 qd);
            float tol = Math.Max(Spec.RefineEdgeLength, 1e-4f);
            for (int guard = 0; guard < 8; guard++)
            {
                var ends = new List<(int col, IncisionRecord rec)>();
                foreach (IncisionRecord r in Incisions.Incisions)
                {
                    if (r.Closed || r.Count < 2) continue;
                    if (r.Tip >= 0) ends.Add((r.Tip, r));
                    if (!r.IsOpen(0) && r.SideA[0] != r.Tip) ends.Add((r.SideA[0], r));
                }
                bool done = false;
                for (int i = 0; i < ends.Count && !done; i++)
                {
                    for (int j = i + 1; j < ends.Count && !done; j++)
                    {
                        var (e1, r1) = ends[i];
                        var (e2, r2) = ends[j];
                        if (e1 == e2) continue;
                        // An incision closes on itself only when it went a long way round (a ring round a tube), not
                        // when a short, steep cut has its two ends close together.
                        if (r1 == r2 && (r1.Count < 5 || r1.RestLength < 6f * Spec.RefineEdgeLength)) continue;
                        if (Vec3.Distance(_topPos[e1], _topPos[e2]) > Math.Max(Spec.ContinueRadius, 2.5f * Spec.RefineEdgeLength)) continue;
                        // Ends already joined by an incision (one runs along the other's path) leave no gap to close. Two ends
                        // this stroke's runs just made are where the blade crossed the wall in several places at once (a
                        // graze along a thin tube): not a gap it left behind.
                        if (RecordsJoin(e1, e2) || (used.Contains(e1) && used.Contains(e2))) continue;
                        Vec3 mid = (_topPos[e1] + _topPos[e2]) * 0.5f;
                        float d = Math.Min(Vec3.Distance(mid, MathUtil.ClosestPointOnTriangle(mid, qa, qb, qc, out _)), Vec3.Distance(mid, MathUtil.ClosestPointOnTriangle(mid, qa, qc, qd, out _)));
                        if (d > tol) continue;
                        var path = new List<int> { e1 };
                        if (!Mesh2D.HasEdge(e1, e2))
                        {
                            Mesh2D.GetVertexNeighbours(e1, _bridgeScratch);
                            int via = -1;
                            float viaD = float.MaxValue;
                            foreach (int c in _bridgeScratch)
                            {
                                if (c == e2 || !Mesh2D.HasEdge(c, e2) || IsTaken(c) || _colCut[c] > 0) continue;
                                float dc = Vec3.Distance(_topPos[c], mid);
                                if (dc < viaD) { viaD = dc; via = c; }
                            }
                            if (via < 0) continue;
                            path.Add(via);
                        }
                        path.Add(e2);
                        // Continue from e1: turn its incision round when e1 is its start.
                        if (r1.Tip != e1) r1.Reverse();
                        int level = Math.Max(1, Math.Max(r1.Levels[r1.Count - 1], r2 == r1 ? r1.Levels[0] : (r2.Tip == e2 ? r2.Levels[r2.Count - 1] : r2.Levels[0])));
                        var levels = new List<int>();
                        for (int k = 0; k < path.Count; k++) levels.Add(level);
                        if (ApplyRun(in sweep, r1, path, levels, false, result)) { any = true; done = true; }
                    }
                }
                if (!done) break;
            }
            return any;
        }

        /// <summary>Whether some incision lists columns a and b as consecutive points (on either side).</summary>
        private bool RecordsJoin(int a, int b)
        {
            foreach (IncisionRecord r in Incisions.Incisions)
                for (int i = 0; i + 1 < r.Count; i++)
                {
                    bool ha = r.SideA[i] == a || r.SideB[i] == a, hb = r.SideA[i + 1] == b || r.SideB[i + 1] == b;
                    bool ha2 = r.SideA[i] == b || r.SideB[i] == b, hb2 = r.SideA[i + 1] == a || r.SideB[i + 1] == a;
                    if ((ha && hb) || (ha2 && hb2)) return true;
                }
            return false;
        }

        /// <summary>
        /// The run just recorded in rec ends at the closed end J of an incision (another one, or rec's own start): J is
        /// split with both wounds as barriers, so the two incisions meet without a bridge of tissue. Both records then
        /// list J open; rec's own start makes rec a closed loop.
        /// </summary>
        private void JoinEnd(IncisionRecord rec, int level, LayeredCutResult result)
        {
            int last = rec.Count - 1;
            int j = rec.SideA[last];
            if (_woundJoin.ContainsKey(j))
            {
                // Found again: an earlier run of this stroke may have changed the records.
                foreach (IncisionRecord r in Incisions.Incisions)
                {
                    if (r == rec) continue;
                    int points = r.Closed ? r.Count - 1 : r.Count;
                    for (int i = r.Closed ? 0 : 1; i < (r.Closed ? points : points - 1); i++)
                        if (r.IsOpen(i) && (r.SideA[i] == j || r.SideB[i] == j)) { JoinWound(rec, level, r, i, result); return; }
                }
                return;
            }
            IncisionRecord other = null;
            int at = -1;
            foreach (IncisionRecord r in Incisions.Incisions)
            {
                if (r == rec || r.Closed || r.Count < 2) continue;
                if (r.Tip == j && r.SideA[r.Count - 1] == j) { other = r; at = r.Count - 1; break; }
                if (!r.IsOpen(0) && r.SideA[0] == j) { other = r; at = 0; break; }
            }
            bool self = false;
            if (other == null)
            {
                if (last >= 3 && !rec.IsOpen(0) && rec.SideA[0] == j) { other = rec; at = 0; self = true; }
                else return;
            }
            int nbr = at == 0 ? 1 : at - 1;
            int depth = Math.Max(1, Math.Max(level, other.Levels[nbr]));
            int q = SplitColumn(j, depth, rec.SideA[last - 1], rec.SideB[last - 1], other.SideA[nbr], other.SideB[nbr], true);
            if (q == j) return;
            result.DuplicatedColumns++;
            // Each record lists J and its duplicate on the sides their neighbours share an edge with.
            void Assign(IncisionRecord r, int i, int neighbour)
            {
                bool aIsJ = Mesh2D.HasEdge(r.SideA[neighbour], j);
                r.SideA[i] = aIsJ ? j : q;
                r.SideB[i] = aIsJ ? q : j;
                r.Levels[i] = depth;
            }
            Assign(rec, last, last - 1);
            Assign(other, at, nbr);
            if (self)
            {
                // rec's first point is listed again at its end: a closed loop.
                rec.Closed = true;
                rec.Tip = -1;
                result.Loops++;
            }
            else
            {
                rec.Tip = -1;
                if (other.Tip == j) other.Tip = -1;
            }
        }

        /// <summary>
        /// Column j, listed by incisions (a closed end, or a column of an open wound), was split into j and q by a path
        /// running through it or starting there: every point that lists j now lists, per side, the one of the two its
        /// neighbours on that side share an edge with (a closed end opens when its two sides differ). Record skip (the
        /// incision the path continues) is left as it is.
        /// </summary>
        private void FixEndsAt(int j, int q, IncisionRecord skip = null)
        {
            foreach (IncisionRecord r in Incisions.Incisions)
            {
                if (r.Count < 2 || r == skip) continue;
                bool changed = false;
                for (int i = 0; i < r.Count; i++)
                {
                    for (int side = 0; side < 2; side++)
                    {
                        List<int> list = side == 0 ? r.SideA : r.SideB;
                        if (list[i] != j) continue;
                        // Neighbours on this side (a loop's first and last points are the same point).
                        int before = i > 0 ? list[i - 1] : (r.Closed ? list[r.Count - 2] : -1);
                        int after = i + 1 < r.Count ? list[i + 1] : (r.Closed ? list[1] : -1);
                        bool keep = (before < 0 || Mesh2D.HasEdge(before, j)) && (after < 0 || Mesh2D.HasEdge(after, j));
                        if (keep) continue;
                        bool move = (before < 0 || Mesh2D.HasEdge(before, q)) && (after < 0 || Mesh2D.HasEdge(after, q));
                        if (!move) continue;
                        list[i] = q;
                        changed = true;
                    }
                }
                if (!changed) continue;
                if (r.Closed) { r.SideA[r.Count - 1] = r.SideA[0]; r.SideB[r.Count - 1] = r.SideB[0]; }
                else
                {
                    int e = r.Count - 1;
                    r.Tip = r.SideA[e] == r.SideB[e] ? r.SideA[e] : -1;
                }
            }
        }

        /// <summary>
        /// The run just recorded in rec ends on the side of the wound of incision other, at its open point index (a T).
        /// The wound column there is split between the two halves of that wound edge, so the new wound opens into the
        /// old one; other is split into two records at the point (a loop is opened there instead).
        /// </summary>
        private void JoinWound(IncisionRecord rec, int level, IncisionRecord other, int index, LayeredCutResult result)
        {
            int last = rec.Count - 1;
            int t = rec.SideA[last];
            int side = other.SideA[index] == t ? 0 : 1;
            List<int> own = side == 0 ? other.SideA : other.SideB;
            int points = other.Closed ? other.Count - 1 : other.Count;
            int before = other.Closed ? (index - 1 + points) % points : index - 1;
            int after = other.Closed ? (index + 1) % points : index + 1;
            int depth = Math.Max(1, Math.Max(level, other.Levels[index]));
            int twin = _colTwin[t], cutLevels = _colCut[t];
            int q = SplitColumn(t, depth, rec.SideA[last - 1], rec.SideB[last - 1], -1, -1, true);
            if (q == t) return;
            // t keeps its twin across the old wound; the duplicate has none (it is listed by the records).
            _colTwin[t] = twin; _colTwin[q] = -1;
            _colCut[t] = Math.Max(cutLevels, depth);
            result.DuplicatedColumns++;
            bool aIsT = Mesh2D.HasEdge(rec.SideA[last - 1], t);
            rec.SideA[last] = aIsT ? t : q;
            rec.SideB[last] = aIsT ? q : t;
            rec.Levels[last] = depth;
            rec.Tip = -1;
            int toBefore = Mesh2D.HasEdge(own[before], t) ? t : q;
            int toAfter = toBefore == t ? q : t;
            // The old record, cut in two at the point: [0 .. index] ends with the column joined to the point before,
            // [index .. end] starts with the column joined to the point after. A loop becomes one open record from the
            // point round to the point.
            var a = new List<int>(); var b = new List<int>(); var l = new List<int>();
            if (other.Closed)
            {
                for (int k = 0; k <= points; k++)
                {
                    int i = (index + k) % points;
                    a.Add(other.SideA[i]); b.Add(other.SideB[i]); l.Add(other.Levels[i]);
                }
                if (side == 0) { a[0] = toAfter; a[points] = toBefore; } else { b[0] = toAfter; b[points] = toBefore; }
                SetRecord(other, a, b, l);
                other.Closed = false;
                other.Tip = -1;
                return;
            }
            IncisionRecord second = Incisions.Create();
            for (int i = index; i < other.Count; i++) { second.SideA.Add(other.SideA[i]); second.SideB.Add(other.SideB[i]); second.Levels.Add(other.Levels[i]); }
            if (side == 0) second.SideA[0] = toAfter; else second.SideB[0] = toAfter;
            second.Tip = other.Tip;
            second.Strokes = other.Strokes;
            SetRecord(second, new List<int>(second.SideA), new List<int>(second.SideB), new List<int>(second.Levels));
            for (int i = 0; i <= index; i++) { a.Add(other.SideA[i]); b.Add(other.SideB[i]); l.Add(other.Levels[i]); }
            if (side == 0) a[index] = toBefore; else b[index] = toBefore;
            SetRecord(other, a, b, l);
            other.Tip = -1;
        }

        private void SetRecord(IncisionRecord r, List<int> a, List<int> b, List<int> levels)
        {
            r.SideA.Clear(); r.SideA.AddRange(a);
            r.SideB.Clear(); r.SideB.AddRange(b);
            r.Levels.Clear(); r.Levels.AddRange(levels);
            r.RestLength = 0f;
            for (int i = 1; i < a.Count; i++) r.RestLength += Vec3.Distance(State.RestPositions[_colNodes[a[i - 1]][0]], State.RestPositions[_colNodes[a[i]][0]]);
        }

        /// <summary>How often SanitizeRecords had to repair a record (a safety net: rare after the fixes of round 8).</summary>
        public int RecordRepairs { get; private set; }

        /// <summary>
        /// Hollow organs: keeps every incision record consistent after a stroke that cut in several places. A record whose
        /// consecutive points no longer share a surface edge on both sides, or that lists a point twice (other than a
        /// loop's closing point), is cut there into two records (a loop is opened there); records of one point are
        /// dropped. The tissue is not changed, only the bookkeeping the tools use.
        /// </summary>
        private void SanitizeRecords()
        {
            var list = Incisions.Incisions;
            for (int ri = 0; ri < list.Count; ri++)
            {
                IncisionRecord r = list[ri];
                int n = r.Count;
                int bad = -1;
                var seen = new HashSet<long>();
                for (int i = 0; i < n && bad < 0; i++)
                {
                    bool closingPoint = r.Closed && i == n - 1;
                    if (!closingPoint && !seen.Add(((long)r.SideA[i] << 32) | (uint)r.SideB[i])) { bad = i; break; }
                    if (i + 1 < n && (!Mesh2D.HasEdge(r.SideA[i], r.SideA[i + 1]) || !Mesh2D.HasEdge(r.SideB[i], r.SideB[i + 1]))) bad = i + 1;
                }
                if (r.Closed && n > 1 && (r.SideA[0] != r.SideA[n - 1] || r.SideB[0] != r.SideB[n - 1]) && bad < 0) bad = n - 1;
                if (bad < 0) continue;
                RecordRepairs++;
                // Points [0, bad) stay in r; [bad, n) go to a new record (a loop is opened instead).
                var a = new List<int>(r.SideA); var b = new List<int>(r.SideB); var l = new List<int>(r.Levels);
                bool wasClosed = r.Closed;
                r.Closed = false;
                r.SideA.Clear(); r.SideB.Clear(); r.Levels.Clear();
                if (wasClosed)
                {
                    // Rotate so the break is at the ends.
                    int m = n - 1; // the closing point repeats the first
                    for (int k = 0; k < m; k++) { int i = (bad + k) % m; r.SideA.Add(a[i]); r.SideB.Add(b[i]); r.Levels.Add(l[i]); }
                }
                else
                {
                    for (int i = 0; i < bad; i++) { r.SideA.Add(a[i]); r.SideB.Add(b[i]); r.Levels.Add(l[i]); }
                    if (bad < n)
                    {
                        IncisionRecord rest = Incisions.Create();
                        for (int i = bad; i < n; i++) { rest.SideA.Add(a[i]); rest.SideB.Add(b[i]); rest.Levels.Add(l[i]); }
                        int last = rest.Count - 1;
                        rest.Tip = rest.SideA[last] == rest.SideB[last] ? rest.SideA[last] : -1;
                        rest.Strokes = r.Strokes;
                    }
                }
                int e = r.Count - 1;
                r.Tip = e >= 0 && r.SideA[e] == r.SideB[e] ? r.SideA[e] : -1;
                ri--; // check r again (and the new record in its turn)
            }
            for (int i = list.Count - 1; i >= 0; i--) if (list[i].Count < 2) list.RemoveAt(i);
            foreach (IncisionRecord r in list)
            {
                r.RestLength = 0f;
                for (int i = 1; i < r.Count; i++) r.RestLength += Vec3.Distance(State.RestPositions[_colNodes[r.SideA[i - 1]][0]], State.RestPositions[_colNodes[r.SideA[i]][0]]);
            }
        }

        /// <summary>The incision (not a loop) whose closed tip or closed start is column col, or null.</summary>
        private IncisionRecord ClosedEndOwner(int col)
        {
            foreach (IncisionRecord r in Incisions.Incisions)
            {
                if (r.Closed || r.Count < 2) continue;
                if (r.Tip == col) return r;
                if (!r.IsOpen(0) && r.SideA[0] == col) return r;
            }
            return null;
        }

        /// <summary>
        /// When an end of a run lies within ContinueRadius of the closed end of an incision but is not that end (the
        /// blade step before left the path a little aside), the run is extended to it: over a surface edge, or through a
        /// common neighbour of the two.
        /// </summary>
        private void AttachToOpenEnd(Run r, bool atStart)
        {
            int e = atStart ? r.First : r.Last;
            if (ClosedEndOwner(e) != null) return;
            int best = -1;
            float bestD = Spec.ContinueRadius;
            foreach (IncisionRecord rec in Incisions.Incisions)
            {
                if (rec.Closed || rec.Count < 2) continue;
                foreach (int end in new[] { rec.Tip, !rec.IsOpen(0) ? rec.SideA[0] : -1 })
                {
                    if (end < 0 || r.Path.Contains(end)) continue;
                    float d = Vec3.Distance(_topPos[end], _topPos[e]);
                    if (d < bestD) { bestD = d; best = end; }
                }
            }
            if (best < 0) return;
            int level = atStart ? r.Levels[0] : r.Levels[r.Levels.Count - 1];
            var add = new List<int>();
            if (Mesh2D.HasEdge(best, e)) add.Add(best);
            else
            {
                Mesh2D.GetVertexNeighbours(e, _bridgeScratch);
                int via = -1;
                float viaD = float.MaxValue;
                foreach (int c in _bridgeScratch)
                {
                    if (c == best || !Mesh2D.HasEdge(c, best) || IsTaken(c) || _colCut[c] > 0 || r.Path.Contains(c)) continue;
                    float d = Vec3.Distance(_topPos[c], (_topPos[e] + _topPos[best]) * 0.5f);
                    if (d < viaD) { viaD = d; via = c; }
                }
                if (via < 0) return;
                add.Add(via); add.Add(best);
                if (atStart) add.Reverse(); // best first
                else { } // via then best
            }
            if (atStart)
            {
                if (add.Count == 1) { r.Path.Insert(0, add[0]); r.Levels.Insert(0, level); }
                else { r.Path.InsertRange(0, add); r.Levels.InsertRange(0, new[] { level, level }); }
            }
            else
            {
                r.Path.AddRange(add);
                for (int i = 0; i < add.Count; i++) r.Levels.Add(level);
            }
        }

        /// <summary>Splits a path with breaks (-1, or neighbours without a surface edge) into its connected runs.</summary>
        private void SplitIntoRuns(List<int> path, List<int> levels, List<Run> runs)
        {
            Run cur = null;
            for (int i = 0; i < path.Count; i++)
            {
                int col = path[i];
                if (col < 0) { cur = null; continue; }
                if (cur != null && !Mesh2D.HasEdge(cur.Last, col)) cur = null;
                if (cur == null) { cur = new Run(); runs.Add(cur); }
                cur.Path.Add(col); cur.Levels.Add(levels[i]);
                // A column of an open wound ends the run: the path joins that wound there (a T). A path that runs on
                // through it (crossing the wound) starts a new run on the far side. A path may run through the closed
                // end of an incision (split there, see FixEndsAt).
                if (_woundJoin.ContainsKey(col) && cur.Path.Count > 1) cur = null;
            }
            for (int i = runs.Count - 1; i >= 0; i--)
            {
                if (runs[i].Path.Count == 0) runs.RemoveAt(i);
                else EraseLoops(runs[i]);
            }
        }

        /// <summary>
        /// Loop erasure: a run that comes back to a column it already has (resolving crossings that run along a surface
        /// edge can zigzag between its ends) is cut back to its first visit, so every column is split once. Coming back
        /// to its first column after at least three columns closes the run into a loop instead.
        /// </summary>
        private void EraseLoops(Run r)
        {
            var at = new Dictionary<int, int>();
            var p = new List<int>(r.Path.Count);
            var l = new List<int>(r.Path.Count);
            for (int k = 0; k < r.Path.Count; k++)
            {
                int col = r.Path[k], lev = r.Levels[k];
                if (at.TryGetValue(col, out int i))
                {
                    if (i == 0 && p.Count >= 3 && !r.Loop) { r.Loop = true; break; }
                    for (int j = p.Count - 1; j > i; j--) { at.Remove(p[j]); p.RemoveAt(j); l.RemoveAt(j); }
                    l[i] = Math.Max(l[i], lev);
                    continue;
                }
                at[col] = p.Count;
                p.Add(col); l.Add(lev);
            }
            r.Path.Clear(); r.Path.AddRange(p);
            r.Levels.Clear(); r.Levels.AddRange(l);
        }

        /// <summary>
        /// Joins open runs whose ends meet (the same column, or neighbours on the surface): the pieces a blade crossing
        /// near a vertex splits a line into. A joined run that comes back to its start is a loop.
        /// </summary>
        private void MergeRuns(List<Run> runs)
        {
            bool changed = true;
            while (changed)
            {
                changed = false;
                for (int i = 0; i < runs.Count && !changed; i++)
                {
                    Run a = runs[i];
                    if (a.Loop) continue;
                    for (int j = 0; j < runs.Count && !changed; j++)
                    {
                        if (i == j) continue;
                        Run b = runs[j];
                        if (b.Loop) continue;
                        if (Meets(a.Last, b.Last) && !Meets(a.Last, b.First)) b.Reverse();
                        else if (Meets(a.First, b.First) && !Meets(a.Last, b.First)) a.Reverse();
                        else if (Meets(a.First, b.Last) && !Meets(a.Last, b.First)) { a.Reverse(); b.Reverse(); }
                        if (!Meets(a.Last, b.First)) continue;
                        int skip = a.Last == b.First ? 1 : 0;
                        for (int k = skip; k < b.Path.Count; k++) { a.Path.Add(b.Path[k]); a.Levels.Add(b.Levels[k]); }
                        runs.RemoveAt(j);
                        changed = true;
                    }
                }
            }
            foreach (Run r in runs)
            {
                if (r.Loop || r.Path.Count < 3) continue;
                EraseLoops(r);
                if (!r.Loop && r.Path.Count >= 3 && Meets(r.Last, r.First)) r.Loop = true;
            }

            // A column of an open wound ends a run (it joins that wound there, a T): runs never join through it.
            bool Meets(int x, int y) => !_woundJoin.ContainsKey(x) && !_woundJoin.ContainsKey(y) && (x == y || Mesh2D.HasEdge(x, y));
        }

        /// <summary>
        /// Splits the particles into connected pieces (particles joined by a distance constraint are in one piece).
        /// pieceOfParticle, when given, gets the piece of every particle. Returns the number of pieces.
        /// </summary>
        public int CountPieces(List<int> pieceOfParticle = null)
        {
            int n = State.ParticleCount;
            var parent = new int[n];
            for (int i = 0; i < n; i++) parent[i] = i;
            int Find(int x) { while (parent[x] != x) { parent[x] = parent[parent[x]]; x = parent[x]; } return x; }
            var dist = State.Distance;
            for (int i = 0; i < dist.Count; i++)
            {
                int ra = Find(dist.Items[i].A), rb = Find(dist.Items[i].B);
                if (ra != rb) parent[ra] = rb;
            }
            var id = new Dictionary<int, int>();
            pieceOfParticle?.Clear();
            for (int i = 0; i < n; i++)
            {
                int r = Find(i);
                if (!id.TryGetValue(r, out int k)) { k = id.Count; id[r] = k; }
                pieceOfParticle?.Add(k);
            }
            return id.Count;
        }

        // ================================================================== depth

        /// <summary>
        /// The surface normal at an open wound point: the sum of its two edge columns' current normals (the sideways parts
        /// of edges turned towards each other cancel; a wound turned as a whole keeps its turn), or the rest normal when
        /// they cancel out almost completely.
        /// </summary>
        private Vec3 WoundNormal(int a, int b)
        {
            Vec3 n = ColumnCurrentNormal(a) + ColumnCurrentNormal(b);
            float len = n.Length;
            return len > 0.3f ? n * (1f / len) : _colNormal[a];
        }

        private Vec3 ColumnCurrentNormal(int col)
        {
            Mesh2D.GetVertexTriangles(col).CopyToList(_scratch);
            Vec3 n = Vec3.Zero;
            foreach (int t in _scratch)
            {
                Mesh2D.GetTriangle(t, out int a, out int b, out int c);
                n += Vec3.Cross(_topPos[b] - _topPos[a], _topPos[c] - _topPos[a]);
            }
            float len = n.Length;
            return len > 1e-12f ? n * (1f / len) : _colNormal[col];
        }

        /// <summary>How far the blade tip is below the surface point p along its inward normal (negative when above).</summary>
        public static float DepthBelow(Vec3 p, Vec3 outwardNormal, in BladeSweep sweep)
        {
            Vec3 m0 = (sweep.Base0 + sweep.Tip0) * 0.5f, m1 = (sweep.Base1 + sweep.Tip1) * 0.5f;
            Vec3 d = m1 - m0;
            float len2 = d.LengthSq;
            float s = len2 > 1e-14f ? MathUtil.Saturate(Vec3.Dot(p - m0, d) / len2) : 0f;
            Vec3 tip = sweep.Tip0 + (sweep.Tip1 - sweep.Tip0) * s;
            return Vec3.Dot(p - tip, outwardNormal);
        }

        /// <summary>The deepest level a blade tip at this depth reaches (0 when it does not reach the first level).</summary>
        public int LevelForDepth(float depth)
        {
            int level = 0;
            for (int l = 1; l < LevelCount; l++)
            {
                float need = LevelDepth[l] - Spec.DepthTolerance * (LevelDepth[l] - LevelDepth[l - 1]);
                if (depth >= need) level = l;
            }
            return level;
        }

        /// <summary>Rest thickness of a column: the distance from its top to its bottom particle (metres).</summary>
        public float ColumnThickness(int column)
        {
            int[] nodes = _colNodes[column];
            return Vec3.Distance(State.RestPositions[nodes[0]], State.RestPositions[nodes[LevelCount - 1]]);
        }

        /// <summary>
        /// The deepest level a blade reaching depth below the top of this column cuts. The levels of a column scale with
        /// its thickness (a hollow organ wall can be thinner in places). In a hollow organ (Spec.Shell) a blade that
        /// passes the inner surface cuts every level (LevelCount): the wall is cut through.
        /// </summary>
        public int LevelForDepth(int column, float depth)
        {
            float full = LevelDepth[LevelCount - 1];
            float thickness = ColumnThickness(column);
            float scale = full > 0f && thickness > 0f ? thickness / full : 1f;
            if (Spec.Shell || Spec.AllowThroughCut)
            {
                float last = (LevelDepth[LevelCount - 1] - LevelDepth[LevelCount - 2]) * scale;
                if (depth >= thickness + 0.05f * last) return LevelCount;
            }
            return LevelForDepth(depth / scale);
        }

        /// <summary>The level the blade of this sweep cuts column col to, at its crossing p.</summary>
        private int CutLevel(int col, Vec3 p, in BladeSweep sweep)
        {
            // A patch of tissue is cut from above: the depth is how far the tip is below the surface.
            // The column's own thickness scales its levels (a patch built with per column thickness).
            if (!Spec.Shell) return LevelForDepth(col, DepthBelow(p, ColumnCurrentNormal(col), in sweep));
            // A hollow organ is crossed from any side (the blade enters one wall and leaves through the other, or passes
            // sideways through the flank of a tube): the depth is how far the column, from its top inward, runs inside
            // the quad swept since the stroke began.
            float thickness = ColumnThickness(col);
            float depth = SweptDepth(p, ColumnCurrentNormal(col), in _depthSweep, 1.5f * thickness + 1e-5f);
            return LevelForDepth(col, depth);
        }

        /// <summary>
        /// How far the line from surface point p inward (along -outwardNormal) stays inside the quad swept by the blade,
        /// both taken in the plane of the quad; up to maxDepth. 0 when p itself is not inside the quad.
        /// </summary>
        public static float SweptDepth(Vec3 p, Vec3 outwardNormal, in BladeSweep sweep, float maxDepth)
        {
            Vec3 n = sweep.PlaneNormal;
            Vec3 u = sweep.Tip0 - sweep.Base0;
            u -= n * Vec3.Dot(u, n);
            if (u.LengthSq < 1e-18f) return 0f;
            u = u.Normalized;
            Vec3 v = Vec3.Cross(n, u);
            Vec3 o = sweep.Base0;
            // The quad Base0, Tip0, Tip1, Base1 in plane coordinates, made counter clockwise.
            var qx = new float[4]; var qy = new float[4];
            Vec3[] corners = { sweep.Base0, sweep.Tip0, sweep.Tip1, sweep.Base1 };
            for (int i = 0; i < 4; i++) { Vec3 d = corners[i] - o; qx[i] = Vec3.Dot(d, u); qy[i] = Vec3.Dot(d, v); }
            float area = 0f;
            for (int i = 0; i < 4; i++) { int j = (i + 1) & 3; area += qx[i] * qy[j] - qx[j] * qy[i]; }
            if (Math.Abs(area) < 1e-14f) return 0f;
            if (area < 0f) { Array.Reverse(qx); Array.Reverse(qy); }
            Vec3 dp = p - o;
            float px = Vec3.Dot(dp, u), py = Vec3.Dot(dp, v);
            Vec3 inward = -outwardNormal;
            float dx = Vec3.Dot(inward, u), dy = Vec3.Dot(inward, v);
            float dlen = MathF.Sqrt(dx * dx + dy * dy);
            // The column runs across the blade plane (the surface lies along the plane): all of it is at the blade.
            if (dlen < 1e-3f) return maxDepth;
            float size = MathF.Sqrt(Math.Abs(area) * 0.5f);
            float tol = 1e-4f * size + 1e-7f;
            float tExit = float.PositiveInfinity;
            for (int i = 0; i < 4; i++)
            {
                int j = (i + 1) & 3;
                float ex = qx[j] - qx[i], ey = qy[j] - qy[i];
                float elen = MathF.Sqrt(ex * ex + ey * ey);
                if (elen < 1e-12f) continue;
                // Inside is on the left of every edge: s = cross(edge, point - start) / |edge| >= 0.
                float s0 = (ex * (py - qy[i]) - ey * (px - qx[i])) / elen;
                if (s0 < -tol) return 0f;
                float ds = (ex * dy - ey * dx) / elen;
                if (ds < 0f) tExit = Math.Min(tExit, Math.Max(0f, s0 + tol) / -ds);
            }
            // (dx, dy) is the step in the plane per metre along the column, so tExit is already a length along it.
            return Math.Min(maxDepth, tExit);
        }

        // ================================================================== refinement

        private int Refine()
        {
            int splits = 0;
            float maxLen = Spec.RefineEdgeLength;
            float radius = Spec.RefineRadius;
            var candidates = new List<(float len, int a, int b)>(64);
            var seen = new HashSet<long>(EdgeKeyComparer.Instance);
            Bounds3 box = Bounds3.Empty;
            foreach (TriangleCut cut in _cuts) { box.Encapsulate(cut.P0); box.Encapsulate(cut.P1); }
            box.Expand(radius);
            for (int round = 0; round < Spec.RefineRounds; round++)
            {
                candidates.Clear();
                seen.Clear();
                for (int t = 0; t < Mesh2D.TriangleSlotCount; t++)
                {
                    if (!Mesh2D.IsAlive(t)) continue;
                    Mesh2D.GetTriangle(t, out int a, out int b, out int c);
                    if (!Bounds3.FromTriangle(_topPos[a], _topPos[b], _topPos[c]).Intersects(box)) continue;
                    for (int e = 0; e < 3; e++)
                    {
                        int u = e == 0 ? a : (e == 1 ? b : c);
                        int v = e == 0 ? b : (e == 1 ? c : a);
                        long key = TopologyMesh.EdgeKey(u, v);
                        if (!seen.Add(key)) continue;
                        float len = Vec3.Distance(_topRest[u], _topRest[v]);
                        if (len <= maxLen) continue;
                        if (IsWoundEdge(u, v) || _pathEdges.Contains(key)) continue;
                        if (!NearCuts(_topPos[u], _topPos[v], radius)) continue;
                        candidates.Add((len, u, v));
                    }
                }
                if (candidates.Count == 0) break;
                candidates.Sort((x, y) => y.len.CompareTo(x.len));
                foreach (var cand in candidates)
                {
                    if (!Mesh2D.HasEdge(cand.a, cand.b)) continue;
                    splits += SplitLongestEdgeFirst(cand.a, cand.b, 0);
                }
                RefreshTop();
            }
            return splits;
        }

        /// <summary>
        /// Halves edge (a, b), after first halving (the same way, recursively) the longest edge of every triangle on it
        /// whose longest edge is a longer one. Refinement then only ever bisects the longest edge of a triangle, which
        /// keeps the triangle shapes bounded (longest edge bisection, Rivara 1984). Returns the number of splits.
        /// </summary>
        private int SplitLongestEdgeFirst(int a, int b, int depth)
        {
            int splits = 0;
            var tris = new List<int>(2);
            for (int guard = 0; guard < 6 && depth < 24; guard++)
            {
                if (!Mesh2D.HasEdge(a, b)) return splits;
                float len = Vec3.Distance(_topRest[a], _topRest[b]);
                Mesh2D.GetEdgeTriangles(a, b, tris);
                int ua = -1, ub = -1;
                foreach (int t in tris)
                {
                    Mesh2D.GetTriangle(t, out int x, out int y, out int z);
                    float lxy = Vec3.Distance(_topRest[x], _topRest[y]), lyz = Vec3.Distance(_topRest[y], _topRest[z]), lzx = Vec3.Distance(_topRest[z], _topRest[x]);
                    int u = x, v = y; float lmax = lxy;
                    if (lyz > lmax) { u = y; v = z; lmax = lyz; }
                    if (lzx > lmax) { u = z; v = x; lmax = lzx; }
                    if (lmax > len * 1.0001f && !IsWoundEdge(u, v) && !_pathEdges.Contains(TopologyMesh.EdgeKey(u, v))) { ua = u; ub = v; break; }
                }
                if (ua < 0) break;
                splits += SplitLongestEdgeFirst(ua, ub, depth + 1);
            }
            if (!Mesh2D.HasEdge(a, b)) return splits;
            SplitEdge(a, b, 0.5f);
            return splits + 1;
        }

        private bool NearCuts(Vec3 a, Vec3 b, float radius)
        {
            foreach (TriangleCut c in _cuts)
            {
                MathUtil.ClosestPtSegmentSegment(a, b, c.P0, c.P1, out _, out _, out Vec3 p1, out Vec3 p2);
                if (Vec3.Distance(p1, p2) <= radius) return true;
            }
            return false;
        }

        // ================================================================== topology primitives

        private int NewColumn(Vec3 normal)
        {
            int col = _colNodes.Count;
            _colNodes.Add(new int[LevelCount]);
            _colNormal.Add(normal);
            _colTwin.Add(-1);
            _colCut.Add(0);
            while (Mesh2D.VertexCount <= col) Mesh2D.AddVertex();
            EnsureColumnCapacity(col + 1);
            MarkColumn(col);
            return col;
        }

        private int NewNode(Vec3 pos, Vec3 prev, Vec3 vel, Vec3 rest, int level, bool pinned, ParticleFlags flags)
        {
            int i = State.AddParticle(pos, prev, vel, rest, 0f, flags | (pinned ? ParticleFlags.Pinned : ParticleFlags.None));
            _nodeLevel.Add(level);
            _nodePinned.Add(pinned);
            return i;
        }

        private int LerpNode(int a, int b, float t, int level)
        {
            SoftBodyState s = State;
            return NewNode(
                Vec3.Lerp(s.Positions[a], s.Positions[b], t), Vec3.Lerp(s.PrevPositions[a], s.PrevPositions[b], t),
                Vec3.Lerp(s.Velocities[a], s.Velocities[b], t), Vec3.Lerp(s.RestPositions[a], s.RestPositions[b], t),
                level, _nodePinned[a] && _nodePinned[b], ParticleFlags.CutGenerated | (level == 0 ? ParticleFlags.Surface : ParticleFlags.Interior));
        }

        /// <summary>
        /// The shift along n that keeps the volume enclosed by level l's surface when the node of column col at that level
        /// moves from oldP to newP (positions in arr): the fan's triangles (col, x, y) enclose p . G / 6 with
        /// G = sum of x cross y, linear in p. Zero when the column lies along the fan (n . G near zero).
        /// </summary>
        private Vec3 KeepFanVolume(int col, int l, Vec3[] arr, Vec3 oldP, Vec3 newP, Vec3 n)
        {
            Vec3 g = Vec3.Zero;
            float area = 0f;
            foreach (int t in _scratch)
            {
                Mesh2D.GetTriangle(t, out int a, out int b, out int c);
                int x, y;
                if (a == col) { x = b; y = c; } else if (b == col) { x = c; y = a; } else { x = a; y = b; }
                Vec3 px = arr[_colNodes[x][l]], py = arr[_colNodes[y][l]];
                g += Vec3.Cross(px, py);
                area += Vec3.Cross(px - newP, py - newP).Length;
            }
            float ng = Vec3.Dot(n, g);
            if (!(Math.Abs(ng) > 0.1f * area)) return Vec3.Zero; // n . G is about twice the fan area when n is its normal
            float delta = Vec3.Dot(oldP - newP, g) / ng;
            return n * delta;
        }

        private int DuplicateNode(int a)
        {
            SoftBodyState s = State;
            return NewNode(s.Positions[a], s.PrevPositions[a], s.Velocities[a], s.RestPositions[a], _nodeLevel[a], _nodePinned[a],
                (s.Flags[a] | ParticleFlags.CutGenerated | ParticleFlags.Boundary) & ~ParticleFlags.Pinned);
        }

        /// <summary>Splits the surface edge (a, b) at t (from a) with a new column; both triangles on the edge are split.</summary>
        private int SplitEdge(int a, int b, float t)
        {
            Mesh2D.GetEdgeTriangles(a, b, _tris);
            int w = NewColumn((_colNormal[a] * (1f - t) + _colNormal[b] * t).Normalized);
            int[] na = _colNodes[a], nb = _colNodes[b], nw = _colNodes[w];
            for (int l = 0; l < LevelCount; l++) nw[l] = na[l] == nb[l] ? na[l] : LerpNode(na[l], nb[l], t, l);
            MarkColumnAndFan(a);
            MarkColumnAndFan(b);
            var tris = _tris.ToArray();
            foreach (int tri in tris)
            {
                Mesh2D.GetTriangle(tri, out int x, out int y, out int z);
                int opp = Mesh2D.OppositeVertex(tri, a, b);
                RemoveTri(tri);
                // Keep the winding: the triangle holds a -> b or b -> a as one of its directed edges.
                bool forward = (x == a && y == b) || (y == a && z == b) || (z == a && x == b);
                if (forward) { AddTri(a, w, opp); AddTri(w, b, opp); }
                else { AddTri(b, w, opp); AddTri(w, a, opp); }
                MarkColumn(opp);
            }
            SetTop(w);
            return w;
        }

        /// <summary>Splits triangle t at barycentric point bary with a new column.</summary>
        private int SplitFace(int t, Vec3 bary)
        {
            Mesh2D.GetTriangle(t, out int a, out int b, out int c);
            Vec3 n = (_colNormal[a] * bary.x + _colNormal[b] * bary.y + _colNormal[c] * bary.z).Normalized;
            int w = NewColumn(n);
            int[] na = _colNodes[a], nb = _colNodes[b], nc = _colNodes[c], nw = _colNodes[w];
            SoftBodyState s = State;
            for (int l = 0; l < LevelCount; l++)
            {
                int ia = na[l], ib = nb[l], ic = nc[l];
                Vec3 P(Vec3[] arr) => arr[ia] * bary.x + arr[ib] * bary.y + arr[ic] * bary.z;
                bool pinned = _nodePinned[ia] && _nodePinned[ib] && _nodePinned[ic];
                nw[l] = NewNode(P(s.Positions), P(s.PrevPositions), P(s.Velocities), P(s.RestPositions), l, pinned,
                    ParticleFlags.CutGenerated | (l == 0 ? ParticleFlags.Surface : ParticleFlags.Interior));
            }
            MarkColumnAndFan(a); MarkColumnAndFan(b); MarkColumnAndFan(c);
            RemoveTri(t);
            AddTri(a, b, w); AddTri(b, c, w); AddTri(c, a, w);
            SetTop(w);
            return w;
        }

        // The state's Surface (the top of the tissue over particle ids) mirrors every change of Mesh2D slot for slot (both
        // only ever append slots), so it never needs a full rebuild.
        private void AddTri(int a, int b, int c)
        {
            int t = Mesh2D.AddTriangle(a, b, c);
            if (State == null) return;
            int u = State.Surface.AddTriangle(_colNodes[a][0], _colNodes[b][0], _colNodes[c][0]);
            if (u != t) _surfaceOutOfStep = true;
            while (State.SurfaceTriangleSubMesh.Count < State.Surface.TriangleSlotCount) State.SurfaceTriangleSubMesh.Add(0);
        }

        private void RemoveTri(int t)
        {
            Mesh2D.RemoveTriangle(t);
            State?.Surface.RemoveTriangle(t);
        }

        private void ReplaceCornerMirrored(int t, int oldColumn, int newColumn)
        {
            Mesh2D.ReplaceCorner(t, oldColumn, newColumn);
            State?.Surface.ReplaceCorner(t, _colNodes[oldColumn][0], _colNodes[newColumn][0]);
        }

        private void SetTop(int col)
        {
            EnsureColumnCapacity(col + 1);
            int node = _colNodes[col][0];
            _topPos[col] = State.Positions[node];
            _topRest[col] = State.RestPositions[node];
        }

        private void RefreshTop()
        {
            int n = _colNodes.Count;
            EnsureColumnCapacity(n);
            for (int c = 0; c < n; c++)
            {
                int node = _colNodes[c][0];
                _topPos[c] = State.Positions[node];
                _topRest[c] = State.RestPositions[node];
            }
        }

        private void EnsureColumnCapacity(int n)
        {
            if (_topPos.Length >= n) return;
            int cap = Math.Max(n, _topPos.Length * 2);
            Array.Resize(ref _topPos, cap);
            Array.Resize(ref _topRest, cap);
            Array.Resize(ref _dirtyColumn, cap);
        }

        // ================================================================== local rebuild

        private void BeginEdit()
        {
            _dirtyColumns.Clear();
        }

        private void MarkColumn(int col)
        {
            EnsureColumnCapacity(col + 1);
            if (_dirtyColumn[col]) return;
            _dirtyColumn[col] = true;
            _dirtyColumns.Add(col);
        }

        private void MarkColumnAndFan(int col)
        {
            MarkColumn(col);
            Mesh2D.GetVertexTriangles(col).CopyToList(_scratch);
            foreach (int t in _scratch)
            {
                Mesh2D.GetTriangle(t, out int a, out int b, out int c);
                MarkColumn(a); MarkColumn(b); MarkColumn(c);
            }
        }

        /// <summary>
        /// Rebuilds the constraints of every changed column: removes every distance and volume constraint touching one of
        /// their particles, then adds the prisms of every triangle around them again (edges between two unchanged particles
        /// are kept as they are). Masses are recomputed from the tetrahedra.
        /// </summary>
        private void EndEdit()
        {
            SoftBodyState s = State;
            int n = s.ParticleCount;
            if (_dirtyNode.Length < n) _dirtyNode = new bool[Math.Max(n, _dirtyNode.Length * 2)];
            Array.Clear(_dirtyNode, 0, _dirtyNode.Length);
            // A particle below a partial cut belongs to both wound edges (and to more columns after crossing cuts). Every
            // column holding a dirty particle is rebuilt as a whole, or the prisms around it would lose tetrahedra.
            int marked = 0;
            while (true)
            {
                for (; marked < _dirtyColumns.Count; marked++)
                    foreach (int node in _colNodes[_dirtyColumns[marked]]) _dirtyNode[node] = true;
                int before = _dirtyColumns.Count;
                for (int c = 0; c < _colNodes.Count; c++)
                {
                    if (_dirtyColumn[c]) continue;
                    int[] nodes = _colNodes[c];
                    for (int l = 0; l < nodes.Length; l++)
                        if (_dirtyNode[nodes[l]]) { MarkColumn(c); break; }
                }
                if (_dirtyColumns.Count == before) break;
            }
            bool[] dirty = _dirtyNode;
            // Remove every constraint touching a dirty particle: a scan that only writes where it removes (the last item
            // fills the hole), so a local edit costs a read of the arrays, not a copy. Order does not matter to the solver.
            {
                var items = s.Distance.Items;
                int count = s.Distance.Count;
                for (int r = 0; r < count;)
                {
                    ref DistanceConstraintData c = ref items[r];
                    if (dirty[c.A] || dirty[c.B]) { items[r] = items[--count]; items[count] = default; }
                    else r++;
                }
                s.Distance.Count = count;
            }
            // Node masses change only where tetrahedra go and come: subtract the removed ones, add the new ones.
            EnsureMassCapacity(n);
            _massTouched.Clear();
            {
                var items = s.Volume.Items;
                int count = s.Volume.Count;
                for (int r = 0; r < count;)
                {
                    ref VolumeConstraintData c = ref items[r];
                    if (dirty[c.A] || dirty[c.B] || dirty[c.C] || dirty[c.D])
                    {
                        AddTetMass(in c, -1.0);
                        items[r] = items[--count];
                        items[count] = default;
                    }
                    else r++;
                }
                s.Volume.Count = count;
            }

            var prisms = new HashSet<int>();
            foreach (int col in _dirtyColumns)
            {
                Mesh2D.GetVertexTriangles(col).CopyToList(_scratch);
                foreach (int t in _scratch) prisms.Add(t);
            }
            _addedEdges.Clear();
            _trackMass = true;
            foreach (int t in prisms) AddPrismConstraints(t, s.RestPositions, dirty, s.Distance, s.Volume, s);
            _trackMass = false;
            foreach (int i in _massTouched)
            {
                _massFlag[i] = false;
                double m = _nodeMass[i];
                s.InvMass[i] = _nodePinned[i] || !(m > 1e-12) ? 0f : (float)(1.0 / m);
            }
            _massTouched.Clear();
            foreach (int col in _dirtyColumns) _dirtyColumn[col] = false;
            _dirtyColumns.Clear();

            // The simulation surface of the state is the top of the tissue, kept in step by AddTri, RemoveTri and
            // ReplaceCornerMirrored. Rebuilt only if that ever failed.
            if (_surfaceOutOfStep) RebuildStateSurface();
            s.Distance.Version++;
            s.Volume.Version++;
            // Rest positions of existing particles may have moved (MoveColumnTo): solvers that cache them re-read on this.
            s.ParticleVersion++;
            s.MarkTopologyChanged();
            s.UpdateBounds();
            RefreshTop();
            RebuildWoundEdges();
            Version++;
        }

        /// <summary>Rebuilds the state's Surface from Mesh2D with the same slot for every triangle (dead slots included).</summary>
        private void RebuildStateSurface()
        {
            SoftBodyState s = State;
            int slots = Mesh2D.TriangleSlotCount;
            var surface = new TopologyMesh(Math.Max(3, s.ParticleCount), slots);
            for (int t = 0; t < slots; t++)
            {
                if (Mesh2D.IsAlive(t))
                {
                    Mesh2D.GetTriangle(t, out int a, out int b, out int c);
                    surface.AddTriangle(_colNodes[a][0], _colNodes[b][0], _colNodes[c][0]);
                }
                else surface.RemoveTriangle(surface.AddTriangle(0, 1, 2)); // keeps the slot numbering
            }
            s.Surface = surface;
            s.SurfaceTriangleSubMesh.Clear();
            for (int t = 0; t < slots; t++) s.SurfaceTriangleSubMesh.Add(0);
            _surfaceOutOfStep = false;
        }

        /// <summary>
        /// Adds the three tetrahedra and the distance constraints of every element layer of triangle t. With dirty given,
        /// an edge is only added when one of its particles is dirty (the others were never removed) and only once per call.
        /// </summary>
        private void AddPrismConstraints(int t, Vec3[] rest, bool[] dirty, DynamicArray<DistanceConstraintData> dist, DynamicArray<VolumeConstraintData> vol, SoftBodyState state)
        {
            Mesh2D.GetTriangle(t, out int c0, out int c1, out int c2);
            // Sort the columns by id: the diagonal of every quad face then runs from the smaller id at the top to the
            // larger id at the bottom, the same from both prisms that share the face.
            int ca = c0, cb = c1, cc = c2;
            if (ca > cb) (ca, cb) = (cb, ca);
            if (cb > cc) (cb, cc) = (cc, cb);
            if (ca > cb) (ca, cb) = (cb, ca);
            int[] na = _colNodes[ca], nb = _colNodes[cb], nc = _colNodes[cc];
            for (int l = 0; l + 1 < LevelCount; l++)
            {
                int layer = IntervalLayer[l];
                int A = na[l], B = nb[l], C = nc[l], A2 = na[l + 1], B2 = nb[l + 1], C2 = nc[l + 1];
                AddTet(A, B, C, C2, layer, rest, vol, state);
                AddTet(A, B, B2, C2, layer, rest, vol, state);
                AddTet(A, A2, B2, C2, layer, rest, vol, state);
                // Top face edges on level l, bottom face edges on level l + 1.
                AddEdge(A, B, DistanceConstraintType.Structural, _levelLayer[l], _levelPrestretch[l], rest, dirty, dist, state);
                AddEdge(B, C, DistanceConstraintType.Structural, _levelLayer[l], _levelPrestretch[l], rest, dirty, dist, state);
                AddEdge(A, C, DistanceConstraintType.Structural, _levelLayer[l], _levelPrestretch[l], rest, dirty, dist, state);
                AddEdge(A2, B2, DistanceConstraintType.Structural, _levelLayer[l + 1], _levelPrestretch[l + 1], rest, dirty, dist, state);
                AddEdge(B2, C2, DistanceConstraintType.Structural, _levelLayer[l + 1], _levelPrestretch[l + 1], rest, dirty, dist, state);
                AddEdge(A2, C2, DistanceConstraintType.Structural, _levelLayer[l + 1], _levelPrestretch[l + 1], rest, dirty, dist, state);
                // Vertical edges and the three face diagonals.
                AddEdge(A, A2, DistanceConstraintType.Structural, layer, 1f, rest, dirty, dist, state);
                AddEdge(B, B2, DistanceConstraintType.Structural, layer, 1f, rest, dirty, dist, state);
                AddEdge(C, C2, DistanceConstraintType.Structural, layer, 1f, rest, dirty, dist, state);
                AddEdge(A, B2, DistanceConstraintType.Shear, layer, 1f, rest, dirty, dist, state);
                AddEdge(B, C2, DistanceConstraintType.Shear, layer, 1f, rest, dirty, dist, state);
                AddEdge(A, C2, DistanceConstraintType.Shear, layer, 1f, rest, dirty, dist, state);
            }
        }

        private void AddTet(int a, int b, int c, int d, int layer, Vec3[] rest, DynamicArray<VolumeConstraintData> vol, SoftBodyState state)
        {
            if (a == b || a == c || a == d || b == c || b == d || c == d) return;
            float v = MathUtil.TetVolume(rest[a], rest[b], rest[c], rest[d]);
            if (v < 0f) { (c, d) = (d, c); v = -v; }
            if (!(v > 1e-18f)) return;
            var tet = new VolumeConstraintData(a, b, c, d, v, 0f) { Layer = layer };
            if (state != null) tet.Compliance = state.ComplianceForTet(v, state.MaterialForLayer(layer));
            vol.Add(tet);
            if (_trackMass) AddTetMass(in tet, 1.0);
        }

        private void AddEdge(int a, int b, DistanceConstraintType type, int layer, float prestretch, Vec3[] rest, bool[] dirty, DynamicArray<DistanceConstraintData> dist, SoftBodyState state)
        {
            if (a == b) return;
            if (dirty != null && !dirty[a] && !dirty[b]) return;
            if (!_addedEdges.Add(TopologyMesh.EdgeKey(a, b))) return;
            float len = Vec3.Distance(rest[a], rest[b]) * prestretch;
            if (!(len > 1e-9f)) return;
            var c = new DistanceConstraintData(a, b, len, 0f, type) { Layer = layer };
            if (state != null) c.Compliance = state.ComplianceForDistance(type, len, state.MaterialForLayer(layer));
            dist.Add(c);
        }

        private void ComputeMasses(Vec3[] rest, DynamicArray<VolumeConstraintData> vol, float[] invMass, int n)
        {
            _nodeMass = new double[Math.Max(64, n + n / 2)];
            _massFlag = new bool[_nodeMass.Length];
            AccumulateMasses(vol, _nodeMass);
            for (int i = 0; i < n; i++)
                invMass[i] = _nodePinned[i] || !(_nodeMass[i] > 1e-12) ? 0f : (float)(1.0 / _nodeMass[i]);
        }

        private void EnsureMassCapacity(int n)
        {
            if (_nodeMass.Length >= n) return;
            int cap = Math.Max(n, _nodeMass.Length * 2);
            Array.Resize(ref _nodeMass, cap);
            Array.Resize(ref _massFlag, cap);
        }

        private void AddTetMass(in VolumeConstraintData t, double sign)
        {
            MaterialPresetData m = t.Layer >= 0 && t.Layer < LayerMaterials.Length ? LayerMaterials[t.Layer] : LayerMaterials[0];
            double q = sign * Math.Abs(t.RestVolume) * m.Density * 0.25;
            TouchMass(t.A, q); TouchMass(t.B, q); TouchMass(t.C, q); TouchMass(t.D, q);
        }

        private void TouchMass(int i, double q)
        {
            _nodeMass[i] += q;
            if (_massFlag[i]) return;
            _massFlag[i] = true;
            _massTouched.Add(i);
        }

        private void AccumulateMasses(DynamicArray<VolumeConstraintData> vol, double[] mass)
        {
            for (int i = 0; i < vol.Count; i++)
            {
                ref var t = ref vol.Items[i];
                MaterialPresetData m = t.Layer >= 0 && t.Layer < LayerMaterials.Length ? LayerMaterials[t.Layer] : LayerMaterials[0];
                double q = Math.Abs(t.RestVolume) * m.Density * 0.25;
                mass[t.A] += q; mass[t.B] += q; mass[t.C] += q; mass[t.D] += q;
            }
        }

        // ================================================================== render topology

        /// <summary>
        /// The visible surface: the top (submesh 0), the walls of every layer (submesh 1 + layer) on the outer rim and in
        /// every wound, and the bottom (BottomSubMesh). A wall is a side face of a prism that no other prism shares: on the
        /// rim, and in a wound down to the depth the two edges were split. Indices are particle ids; cutWall tells per
        /// triangle whether it lies in a wound (true) or on the outer rim (false).
        /// </summary>
        public void BuildRenderTopology(List<int> triangles, List<int> subMesh, List<bool> cutWall)
        {
            triangles.Clear(); subMesh.Clear(); cutWall?.Clear();
            int top = LevelCount - 1;
            for (int t = 0; t < Mesh2D.TriangleSlotCount; t++)
            {
                if (!Mesh2D.IsAlive(t)) continue;
                Mesh2D.GetTriangle(t, out int a, out int b, out int c);
                Emit(_colNodes[a][0], _colNodes[b][0], _colNodes[c][0], 0, false);
                Emit(_colNodes[a][top], _colNodes[c][top], _colNodes[b][top], BottomSubMesh, false);
            }
            // Side faces on the boundary edges of the surface, counted by their particle set: a face both sides of a
            // wound still share (below the cut) appears twice and is inside the tissue.
            var faces = new List<(int u, int v, int l, bool cut)>(256);
            var counts = new Dictionary<(long, long), int>();
            foreach (long key in Mesh2D.EdgeKeys)
            {
                TopologyMesh.DecodeEdgeKey(key, out int ea, out int eb);
                if (!Mesh2D.IsBoundaryEdge(ea, eb)) continue;
                Mesh2D.GetEdgeTriangles(ea, eb, _scratch);
                if (_scratch.Count != 1) continue;
                int tri = _scratch[0];
                // Direct the edge as in its triangle (the triangle lies on its left).
                int u = ea, v = eb;
                if (!HasDirectedEdge(tri, u, v)) (u, v) = (v, u);
                bool cut = IsWoundEdge(u, v);
                for (int l = 0; l + 1 < LevelCount; l++)
                {
                    var fk = FaceKey(_colNodes[u][l], _colNodes[v][l], _colNodes[v][l + 1], _colNodes[u][l + 1]);
                    counts.TryGetValue(fk, out int k);
                    counts[fk] = k + 1;
                    faces.Add((u, v, l, cut));
                }
            }
            foreach (var f in faces)
            {
                int[] nu = _colNodes[f.u], nv = _colNodes[f.v];
                int u0 = nu[f.l], v0 = nv[f.l], u1 = nu[f.l + 1], v1 = nv[f.l + 1];
                if (counts[FaceKey(u0, v0, v1, u1)] > 1) continue;
                int sm = 1 + IntervalLayer[f.l];
                // Outward (away from the triangle): quad (u0, u1, v1, v0), split on the same diagonal as the tetrahedra.
                if (f.u < f.v) { Emit(u0, u1, v1, sm, f.cut); Emit(u0, v1, v0, sm, f.cut); }
                else { Emit(u0, u1, v0, sm, f.cut); Emit(u1, v1, v0, sm, f.cut); }
            }

            void Emit(int a, int b, int c, int sm, bool cut)
            {
                if (a == b || b == c || a == c) return;
                triangles.Add(a); triangles.Add(b); triangles.Add(c);
                subMesh.Add(sm);
                cutWall?.Add(cut);
            }
        }

        private static (long, long) FaceKey(int a, int b, int c, int d)
        {
            // Sort four ids.
            if (a > b) (a, b) = (b, a);
            if (c > d) (c, d) = (d, c);
            if (a > c) (a, c) = (c, a);
            if (b > d) (b, d) = (d, b);
            if (b > c) (b, c) = (c, b);
            return (((long)a << 32) | (uint)b, ((long)c << 32) | (uint)d);
        }

        // ================================================================== side selection (tools)

        /// <summary>
        /// Columns on one side of an incision near a point: a flood over the surface from the path columns of that side
        /// within radius (top rest positions: a wound edge already held open still counts from the line), never through the
        /// other side's path columns. side 0 = SideA, 1 = SideB.
        /// </summary>
        public void CollectSideColumns(IncisionRecord rec, int side, Vec3 center, float radius, List<int> result)
        {
            result.Clear();
            if (rec == null) return;
            RefreshTop();
            List<int> own = side == 0 ? rec.SideA : rec.SideB;
            List<int> other = side == 0 ? rec.SideB : rec.SideA;
            var blocked = new HashSet<int>();
            for (int i = 0; i < rec.Count; i++) if (rec.IsOpen(i)) blocked.Add(other[i]);
            var seen = new HashSet<int>();
            var queue = new Queue<int>();
            float r2 = radius * radius;
            for (int i = 0; i < own.Count; i++)
            {
                int c = own[i];
                if (!rec.IsOpen(i) || Vec3.DistanceSq(_topRest[c], center) > r2 || !seen.Add(c)) continue;
                queue.Enqueue(c);
            }
            var nb = new List<int>(16);
            // The flood must not go round the closed ends of the incision onto the other side: every column it takes
            // must lie on this side of the incision line (in the rest shape) and beside the line, not beyond its ends.
            float sideSign = OwnSideSign(rec, side, nb);
            while (queue.Count > 0)
            {
                int c = queue.Dequeue();
                result.Add(c);
                Mesh2D.GetVertexNeighbours(c, nb);
                foreach (int x in nb)
                {
                    if (blocked.Contains(x) || Vec3.DistanceSq(_topRest[x], center) > r2 || seen.Contains(x)) continue;
                    if (sideSign != 0f && !_recordColumns.Contains(x))
                    {
                        float sx = SideOfIncision(_topRest[x], rec, out bool beyond);
                        if (beyond || sx * sideSign < 0f) continue;
                    }
                    seen.Add(x);
                    queue.Enqueue(x);
                }
            }
        }

        /// <summary>
        /// Which side of the incision line a rest point lies on (the sign; the line is the incision's path in the rest
        /// shape, where both wound edges of an open point share one position), and whether its nearest point on the line
        /// is an end of the line with the point beyond it.
        /// </summary>
        private float SideOfIncision(Vec3 restPoint, IncisionRecord rec, out bool beyondEnd)
        {
            beyondEnd = false;
            float best = float.MaxValue, sign = 0f;
            for (int i = 0; i + 1 < rec.Count; i++)
            {
                Vec3 a = _topRest[rec.SideA[i]], b = _topRest[rec.SideA[i + 1]];
                Vec3 q = MathUtil.ClosestPointOnSegment(restPoint, a, b, out float t);
                float d = Vec3.DistanceSq(restPoint, q);
                if (d >= best) continue;
                best = d;
                sign = Vec3.Dot(Vec3.Cross(b - a, restPoint - q), _colNormal[rec.SideA[i]]);
                beyondEnd = (i == 0 && t <= 0f) || (i + 2 == rec.Count && t >= 1f);
            }
            return sign;
        }

        /// <summary>The sign SideOfIncision gives on this side: from the neighbours of the side's open path columns.</summary>
        private float OwnSideSign(IncisionRecord rec, int side, List<int> scratch)
        {
            List<int> own = side == 0 ? rec.SideA : rec.SideB;
            float sum = 0f;
            for (int i = 0; i < rec.Count; i++)
            {
                if (!rec.IsOpen(i)) continue;
                Mesh2D.GetVertexNeighbours(own[i], scratch);
                foreach (int x in scratch)
                {
                    if (_recordColumns.Contains(x)) continue;
                    sum += SideOfIncision(_topRest[x], rec, out bool beyond) > 0f ? 1f : -1f;
                }
            }
            return Math.Sign(sum);
        }

        /// <summary>
        /// The particles a retractor on one wound edge moves, with how much of the retractor's displacement each takes:
        /// every column on that side within radius of the centre (a flood from the wound edge, see CollectSideColumns),
        /// scaled by (1 - r / radius)^2, and in each column the levels above the local depth of the incision (the wound
        /// wall and the tissue behind it at the same depth). A smooth field instead of a hard grip on the wall alone: the
        /// solver cannot push a compression through the many small elements next to the wound fast enough, so moving
        /// only the wall crushed and inverted the first row of elements behind it (hundreds of tetrahedra at 3 mm, see
        /// Docs/LayeredTissueCutting.md), while this field kept it to a few at 8 mm. Pinned particles are left out.
        /// </summary>
        public void RetractionField(IncisionRecord rec, int side, Vec3 center, float radius, List<(int particle, float scale)> result) =>
            RetractionField(rec, side, center, radius, result, Vec3.Zero, 0f, null);

        /// <summary>
        /// As above, with a flat part along the incision for a retractor blade of a given width: with along (the
        /// incision's direction, unit) and flat (half the blade width) set, a column takes
        /// (1 - min(1, max(0, |a| - flat) / (radius - flat)))^2 * (1 - min(1, |p| / radius))^2 of the displacement, a and
        /// p its offsets from the centre along the incision and across it: every column of the wound edge in front of the
        /// blade moves with the blade, and the tissue behind and beyond fades as before. skip leaves out particles
        /// (those another grip holds). Distances are taken in the rest shape: a second grip made while a first one holds
        /// the edge open (the deeper layers under held skin) still moves the edge columns by the whole displacement.
        /// </summary>
        public void RetractionField(IncisionRecord rec, int side, Vec3 center, float radius, List<(int particle, float scale)> result, Vec3 along, float flat, Func<int, bool> skip)
        {
            result.Clear();
            if (rec == null || !(radius > 0f)) return;
            var cols = new List<int>(128);
            CollectSideColumns(rec, side, center, radius, cols);
            // The incision's depth near the centre: the deepest open point within the radius.
            int depth = 1;
            for (int i = 0; i < rec.Count; i++)
                if (rec.IsOpen(i) && Vec3.Distance(_topRest[rec.SideA[i]], center) <= radius) depth = Math.Max(depth, rec.Levels[i]);
            bool flatAlong = flat > 0f && along.LengthSq > 1e-12f && flat < radius;
            foreach (int col in cols)
            {
                float scale;
                if (flatAlong)
                {
                    Vec3 d = _topRest[col] - center;
                    float a = Vec3.Dot(d, along);
                    float across = (d - along * a).Length;
                    float ra = Math.Min(1f, Math.Max(0f, Math.Abs(a) - flat) / (radius - flat));
                    float rp = Math.Min(1f, across / radius);
                    scale = (1f - ra) * (1f - ra) * (1f - rp) * (1f - rp);
                }
                else
                {
                    float r = Math.Min(1f, Vec3.Distance(_topRest[col], center) / radius);
                    scale = (1f - r) * (1f - r);
                }
                if (!(scale > 1e-4f)) continue;
                int levels = _colCut[col] > 0 ? _colCut[col] : depth;
                int[] nodes = _colNodes[col];
                for (int l = 0; l < levels && l < LevelCount; l++)
                {
                    int p = nodes[l];
                    if (_nodePinned[p]) continue;
                    if (skip != null && skip(p)) continue;
                    result.Add((p, scale));
                }
            }
        }

        /// <summary>
        /// How a retractor blade's push on one wound edge spreads into the tissue behind it: every column on that side
        /// within radius of the centre (CollectSideColumns), each taking a share of the blade's displacement, and in each
        /// column the levels the incision separated there (path columns) or the incision's depth near the centre (the
        /// tissue behind the wound wall). The share is the product of two parts, both from rest positions:
        ///   along the incision (a, from the centre along along): 1 within halfWidth of the centre (the edge in front of
        ///     the blade), then falling linearly to 0 at the end of the incision on that side (the edge between the blade
        ///     and the closed end of the wound stays a straight, taut line: a retracted wound is a lens, widest at the
        ///     blades);
        ///   across (p, from the line through the centre along along): 1 - p / radius, the displacement of an elastic band
        ///     held at radius (the tissue between the wound edge and the rim takes an even share of the compression).
        /// Pinned particles and those skip says are left out. Unlike <see cref="RetractionField"/> the share falls to 0 at
        /// the ends of the wound, so the edge does not move where no blade is near it.
        /// </summary>
        public void WoundSpreadField(IncisionRecord rec, int side, Vec3 center, Vec3 along, float halfWidth, float radius, List<(int particle, float scale)> result, Func<int, bool> skip = null)
        {
            result.Clear();
            if (rec == null || !(radius > 0f) || along.LengthSq < 1e-12f) return;
            along = along.Normalized;
            var cols = new List<int>(256);
            CollectSideColumns(rec, side, center, radius, cols);
            // The incision's ends on either side of the centre (open points, rest top positions) and its depth near the centre.
            float endPlus = 0f, endMinus = 0f;
            int depth = 1;
            for (int i = 0; i < rec.Count; i++)
            {
                if (!rec.IsOpen(i)) continue;
                float a = Vec3.Dot(_topRest[rec.SideA[i]] - center, along);
                endPlus = Math.Max(endPlus, a);
                endMinus = Math.Min(endMinus, a);
                if (Math.Abs(a) <= halfWidth + 1e-4f) depth = Math.Max(depth, rec.Levels[i]);
            }
            foreach (int col in cols)
            {
                Vec3 d = _topRest[col] - center;
                float a = Vec3.Dot(d, along);
                float p = (d - along * a).Length;
                float end = a >= 0f ? endPlus : -endMinus;
                float absA = Math.Abs(a);
                float sa = absA <= halfWidth ? 1f : (end > halfWidth ? Math.Max(0f, 1f - (absA - halfWidth) / (end - halfWidth)) : 0f);
                float sp = Math.Max(0f, 1f - p / radius);
                float scale = sa * sp;
                if (!(scale > 1e-4f)) continue;
                int levels = _colCut[col] > 0 ? _colCut[col] : depth;
                int[] nodes = _colNodes[col];
                for (int l = 0; l < levels && l < LevelCount; l++)
                {
                    int q = nodes[l];
                    if (_nodePinned[q]) continue;
                    if (skip != null && skip(q)) continue;
                    result.Add((q, scale));
                }
            }
        }

        /// <summary>Checks the model for internal consistency (tests). Returns null when consistent.</summary>
        public string Validate()
        {
            string topo = Mesh2D.Validate();
            if (topo != null) return "surface topology: " + topo;
            if (_nodeLevel.Count != State.ParticleCount) return "node bookkeeping out of step with the particles";
            for (int c = 0; c < _colNodes.Count; c++)
            {
                int[] nodes = _colNodes[c];
                for (int l = 0; l < LevelCount; l++)
                {
                    int i = nodes[l];
                    if (i < 0 || i >= State.ParticleCount) return "column " + c + " level " + l + " has no particle";
                    if (_nodeLevel[i] != l) return "column " + c + " level " + l + " points at a particle of level " + _nodeLevel[i];
                }
                int twin = _colTwin[c];
                if (twin >= 0 && _colTwin[twin] != c) return "twin of column " + c + " does not point back";
            }
            TopologyMesh surf = State.Surface;
            if (surf.TriangleSlotCount != Mesh2D.TriangleSlotCount) return "state surface has " + surf.TriangleSlotCount + " slots, the tissue top " + Mesh2D.TriangleSlotCount;
            for (int t = 0; t < Mesh2D.TriangleSlotCount; t++)
            {
                if (Mesh2D.IsAlive(t) != surf.IsAlive(t)) return "state surface slot " + t + " alive state differs";
                if (!Mesh2D.IsAlive(t)) continue;
                Mesh2D.GetTriangle(t, out int a, out int b, out int c);
                surf.GetTriangle(t, out int x, out int y, out int z);
                if (x != _colNodes[a][0] || y != _colNodes[b][0] || z != _colNodes[c][0]) return "state surface slot " + t + " does not match the tissue top";
            }
            var vol = State.Volume;
            for (int i = 0; i < vol.Count; i++)
            {
                ref var t = ref vol.Items[i];
                if (!(t.RestVolume > 0f)) return "tetrahedron " + i + " has a rest volume of " + t.RestVolume;
                float v = MathUtil.TetVolume(State.RestPositions[t.A], State.RestPositions[t.B], State.RestPositions[t.C], State.RestPositions[t.D]);
                if (Math.Abs(v - t.RestVolume) > 1e-6f * Math.Max(1f, Math.Abs(v)) + 1e-15f) return "tetrahedron " + i + " rest volume does not match its rest positions";
            }
            foreach (IncisionRecord rec in Incisions.Incisions)
            {
                for (int i = 0; i + 1 < rec.Count; i++)
                {
                    if (!Mesh2D.HasEdge(rec.SideA[i], rec.SideA[i + 1]) || !Mesh2D.HasEdge(rec.SideB[i], rec.SideB[i + 1]))
                        return "incision " + rec.Id + ": points " + i + " and " + (i + 1) + " are not joined by a surface edge";
                }
            }
            return null;
        }
    }

    internal static class ReadOnlyListExtensions
    {
        public static void CopyToList(this IReadOnlyList<int> source, List<int> target)
        {
            target.Clear();
            if (source == null) return;
            for (int i = 0; i < source.Count; i++) target.Add(source[i]);
        }
    }
}
