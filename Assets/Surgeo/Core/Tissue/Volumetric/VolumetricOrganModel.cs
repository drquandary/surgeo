using System;
using System.Collections.Generic;
using System.Diagnostics;
using Surgeo.Core.Deformable;
using Surgeo.Core.Geometry;
using Surgeo.Core.Topology;

namespace Surgeo.Core.Tissue
{
    /// <summary>Settings of a <see cref="VolumetricOrganModel"/>.</summary>
    [Serializable]
    public sealed class VolumetricOrganSpec
    {
        /// <summary>Material preset (Young's modulus, Poisson ratio, density).</summary>
        public string Preset = "Kidney";
        /// <summary>Lattice spacing of the tetrahedral mesh (cube edge, metres).</summary>
        public float Spacing = 0.006f;
        /// <summary>Longest edge of the tetrahedra near the blade (the mesh is refined there before each cut).</summary>
        public float CutResolution = 0.0025f;
        /// <summary>Tetrahedra within this distance of the blade are refined.</summary>
        public float RefineRadius = 0.0015f;
        /// <summary>Blade travel gathered before a cut step (metres).</summary>
        public float MinCutAdvance = 0.0008f;
        /// <summary>Longest blade travel of one cut step (longer sweeps are cut in steps).</summary>
        public float StepLength = 0.002f;
        /// <summary>At most this many edge bisections per blade step (keeps a step inside the frame budget).</summary>
        public int MaxBisectionsPerStep = 32;
        /// <summary>
        /// A new cut this close (metres, rest frame) beside an existing cut surface, and over it, is taken as the same cut:
        /// a blade run again down an open wound (deepening) then follows the wound instead of shaving a sliver off its
        /// wall. 0 turns it off.
        /// </summary>
        public float SheetSnap = 0.001f;

        public static VolumetricOrganSpec Kidney() => new VolumetricOrganSpec { Preset = "Kidney", Spacing = 0.006f };
        public static VolumetricOrganSpec Liver() => new VolumetricOrganSpec { Preset = "Liver", Spacing = 0.008f };
    }

    /// <summary>What one call of <see cref="VolumetricOrganModel.Cut"/> did.</summary>
    public sealed class VolumetricCutResult
    {
        public bool Cut;
        public string Reason = "";
        public int Steps;
        public int Bisections;
        public int CopiesAdded, CopiesRemoved;
        public int NewParticles, RetiredParticles;
        public double Milliseconds, RefineMilliseconds, CutMilliseconds, UpdateMilliseconds;
        public long AllocatedBytes;

        public void Clear()
        {
            Cut = false; Reason = ""; Steps = Bisections = CopiesAdded = CopiesRemoved = NewParticles = RetiredParticles = 0;
            Milliseconds = RefineMilliseconds = CutMilliseconds = UpdateMilliseconds = 0;
            AllocatedBytes = 0;
        }

        public override string ToString() =>
            (Cut ? "cut" : "no cut (" + Reason + ")") + ": steps " + Steps + ", bisections " + Bisections + ", copies +" + CopiesAdded + " -" + CopiesRemoved +
            ", particles +" + NewParticles + " -" + RetiredParticles + ", " + Milliseconds.ToString("0.00") + " ms (refine " + RefineMilliseconds.ToString("0.00") +
            ", cut " + CutMilliseconds.ToString("0.00") + ", update " + UpdateMilliseconds.ToString("0.00") + ")";
    }

    /// <summary>
    /// A solid organ (kidney, liver) as a tetrahedral mesh that can be cut anywhere, with the virtual node algorithm
    /// (<see cref="VirtualNodeMesh"/>): the organ is filled with tetrahedra by isosurface stuffing
    /// (<see cref="IsoStuffing"/>), refined locally near the blade, and every tetrahedron the blade separates is
    /// duplicated, one copy per side. Cuts that stop inside, deepen an earlier cut, meet or cross it, or pass the organ
    /// several times on one blade line all follow from the same rule.
    ///
    /// Elasticity: a distance constraint on every edge (k = E L, the project's convention for solids) and a volume
    /// constraint on every tetrahedron copy (compliance 36 V / K). A copy that holds only part of its tetrahedron's
    /// material gets that fraction of the stiffness and mass (the fraction is its volume share); edges shared by copies
    /// add up. The fractions go through <see cref="SoftBodyState.LayerMaterials"/> (a few scaled copies of the
    /// material), so SoftBodyState.ApplyMaterialCompliance keeps them.
    /// </summary>
    public sealed partial class VolumetricOrganModel
    {
        public VolumetricOrganSpec Spec { get; }
        public VirtualNodeMesh Mesh { get; private set; }
        public SoftBodyState State { get; private set; }
        public MaterialPresetData Material { get; private set; }
        /// <summary>Surface the organ was made from (rest frame); the renderer projects the boundary onto it.</summary>
        public MeshData SourceSurface { get; private set; }
        public float RestVolume { get; private set; }
        public int Version { get; private set; }
        public Action<string> Trace;
        /// <summary>Time the parts of each blade step (refine, cut, update) into the result (a few clock reads per step).</summary>
        public bool Timing;
        /// <summary>Some Unity Mono versions expose this GC API but return a constant zero.</summary>
        public static readonly bool AllocationCounterAvailable = CheckAllocationCounter();
        private static bool CheckAllocationCounter()
        {
            long before = GC.GetAllocatedBytesForCurrentThread();
            var probe = new byte[32];
            long after = GC.GetAllocatedBytesForCurrentThread();
            GC.KeepAlive(probe);
            return after > before;
        }

        /// <summary>Stiffness and mass fractions a copy or an edge can have (layer k uses the material scaled by Factors[k]).</summary>
        public static readonly float[] Factors = { 1f, 0.8f, 0.65f, 0.5f, 0.4f, 0.3f, 0.22f, 0.16f, 0.11f, 0.08f, 0.05f, 0.03f, 0.02f, 0.01f };

        private readonly Func<int, bool> _nearSegment;
        private Bounds3 _refineBox;
        private Vec3 _refineA, _refineB;
        private float _refineRadius;
        private VolumetricOrganModel(VolumetricOrganSpec spec)
        {
            Spec = spec ?? new VolumetricOrganSpec();
            _nearSegment = NearRefineSegment;
        }
        private bool NearRefineSegment(int t) => NearSegment(t, _refineBox, _refineA, _refineB, _refineRadius);

        // ================================================================== build

        public static VolumetricOrganModel Build(MeshData surface, VolumetricOrganSpec spec, out SoftBodyAssetData asset)
        {
            if (surface == null || surface.TriangleCount < 4) throw new ArgumentException("The organ surface is empty.");
            var model = new VolumetricOrganModel(spec);
            model.SourceSurface = surface;
            model.Material = MaterialPresetData.ByName(model.Spec.Preset);
            TetMeshData tm = IsoStuffing.Build(surface, model.Spec.Spacing);
            if (tm.TetCount == 0) throw new ArgumentException("The organ is thinner than the lattice spacing.");
            model.RestVolume = (float)tm.Volume();
            model.Mesh = VirtualNodeMesh.Build(tm, null);
            model.Mesh.SheetSnap = spec.SheetSnap;
            int n = tm.NodeCount;
            float density = model.Material.Density;
            var mass = new float[n];
            var vol = new List<VolumeConstraintData>(tm.TetCount);
            var edges = new HashSet<long>(EdgeKeyComparer.Instance);
            var dist = new List<DistanceConstraintData>(tm.TetCount * 2);
            double edgeSum = 0;
            for (int t = 0; t < tm.TetCount; t++)
            {
                int a = tm.Tets[4 * t], b = tm.Tets[4 * t + 1], c = tm.Tets[4 * t + 2], d = tm.Tets[4 * t + 3];
                float v = MathUtil.TetVolume(tm.Nodes[a], tm.Nodes[b], tm.Nodes[c], tm.Nodes[d]);
                vol.Add(new VolumeConstraintData(a, b, c, d, v, 0f));
                float m4 = density * v * 0.25f;
                mass[a] += m4; mass[b] += m4; mass[c] += m4; mass[d] += m4;
                int[] q = { a, b, c, d };
                for (int i = 0; i < 4; i++)
                    for (int j = i + 1; j < 4; j++)
                        if (edges.Add(TopologyMesh.EdgeKey(q[i], q[j])))
                        {
                            float len = Vec3.Distance(tm.Nodes[q[i]], tm.Nodes[q[j]]);
                            dist.Add(new DistanceConstraintData(q[i], q[j], len, 0f, DistanceConstraintType.Structural));
                            edgeSum += len;
                        }
            }
            int[] boundary = tm.BoundaryFaces();
            var flags = new ParticleFlags[n];
            for (int i = 0; i < n; i++) flags[i] = ParticleFlags.Interior;
            foreach (int v in boundary) flags[v] = ParticleFlags.Surface;
            var invMass = new float[n];
            for (int i = 0; i < n; i++) invMass[i] = mass[i] > 0f ? 1f / mass[i] : 0f;
            float spacing = (float)(edgeSum / Math.Max(1, dist.Count));
            asset = new SoftBodyAssetData
            {
                SourceName = "VolumetricOrgan",
                Mode = SimulationMode.Volume,
                Classification = GeometryClass.ClosedSolid,
                MaterialPresetName = model.Material.Name,
                RestPositions = (Vec3[])tm.Nodes.Clone(),
                InverseMass = invMass,
                Flags = flags,
                SurfaceParticleCount = n,
                ParticleSpacing = spacing,
                ParticleRadius = spacing * 0.3f,
                SurfaceTriangles = boundary,
                SurfaceTriangleSubMesh = new int[boundary.Length / 3],
                DistanceConstraints = dist.ToArray(),
                VolumeConstraints = vol.ToArray(),
                GlobalVolume = new GlobalVolumeConstraintData { RestVolume = model.RestVolume, Pressure = 1f, Enabled = false }
            };
            return model;
        }

        // ================================================================== attach

        private sealed class StateParticles : IVnMappedParticles
        {
            private readonly VolumetricOrganModel _m;
            public StateParticles(VolumetricOrganModel m) { _m = m; }
            public Vec3 Position(int p) => _m.State.Positions[p];
            public Vec3[] PositionArray => _m.State.Positions;
            public Vec3 Velocity(int p) => _m.State.Velocities[p];
            public int Add(Vec3 rest, Vec3 position, Vec3 velocity)
            {
                SoftBodyState s = _m.State;
                int i = s.AddParticle(position, position - velocity * _m._lastDt, velocity, rest, 0f, ParticleFlags.Interior | ParticleFlags.CutGenerated);
                while (_m._mass.Count <= i) _m._mass.Add(0f);
                _m._newParticles++;
                _m.RecordBirth(i,rest);
                return i;
            }
            public int AddMapped(Vec3 rest,Vec3 position,Vec3 velocity,ParticleQuad parents,float w0,float w1,float w2,float w3)
            {
                int p=Add(rest,position,velocity);
                _m.RecordOrigin(parents,w0,w1,w2,w3);
                return p;
            }
            public void Retire(int p)
            {
                SoftBodyState s = _m.State;
                s.InvMass[p] = 0f;
                s.Velocities[p] = Vec3.Zero;
                _m._retiredSet.Add(p);
                _m._retired++;
                _m._cutPatch?.Particles.Add(new CutWorkerPatch.ParticleEdit { Particle=p });
            }
        }

        private readonly List<float> _mass = new List<float>();
        private readonly HashSet<int> _retiredSet = new HashSet<int>();
        private readonly List<int> _renderRemoved = new List<int>();
        private readonly List<VnCopy> _renderAdded = new List<VnCopy>();
        private readonly HashSet<int> _renderAddedIds = new HashSet<int>();

        /// <summary>
        /// Copies removed (ids) and added since the last clear, for the renderer. A copy added and removed again in between
        /// is in neither list. Call with clear true after using them.
        /// </summary>
        public void RenderChanges(out List<int> removed, out List<VnCopy> added, bool clear)
        {
            if (clear) { _renderRemoved.Clear(); _renderAdded.Clear(); _renderAddedIds.Clear(); }
            removed = _renderRemoved;
            int write = 0;
            for (int i = 0; i < _renderAdded.Count; i++)
                if (_renderAddedIds.Contains(_renderAdded[i].Id)) _renderAdded[write++] = _renderAdded[i];
            if (write < _renderAdded.Count) _renderAdded.RemoveRange(write, _renderAdded.Count - write);
            added = _renderAdded;
        }
        private struct PairShare { public int Id; public float Fraction; }
        // A pair only needs each copy's id and fraction, not another full copy record.
        private readonly Dictionary<long, List<PairShare>> _pairCopies = new Dictionary<long, List<PairShare>>(EdgeKeyComparer.Instance);
        private readonly Dictionary<long, long> _pairNodes = new Dictionary<long, long>(EdgeKeyComparer.Instance);
        private readonly Stack<List<PairShare>> _pairPool = new Stack<List<PairShare>>();
        private readonly HashSet<int> _touched = new HashSet<int>();
        private readonly HashSet<long> _pairs = new HashSet<long>(EdgeKeyComparer.Instance);
        private readonly Dictionary<long, int> _edgeCounts = new Dictionary<long, int>(EdgeKeyComparer.Instance);
        private static readonly float[] FactorLogs = Array.ConvertAll(Factors, f => MathF.Log(f));
        // Where each constraint is: distance constraints by particle pair, volume constraints by copy id, and the owner of
        // every array slot (kept in step with RemoveAtSwapBack).
        private readonly Dictionary<long, int> _distIndex = new Dictionary<long, int>(EdgeKeyComparer.Instance);
        private readonly List<long> _distOwner = new List<long>();
        private readonly Dictionary<int, int> _volIndex = new Dictionary<int, int>();
        private readonly List<int> _volOwner = new List<int>();
        private bool _surfaceStale;
        private int _newParticles, _retired;
        private float _lastDt = 1f / 60f;

        /// <summary>Connects the model to the live state made from the asset of <see cref="Build"/>.</summary>
        public void Attach(SoftBodyState state)
        {
            State = state ?? throw new ArgumentNullException(nameof(state));
            Mesh.Particles = new StateParticles(this);
            var layers = new MaterialPresetData[Factors.Length];
            for (int k = 0; k < layers.Length; k++)
            {
                MaterialPresetData m = MaterialPresetData.ByName(Material.Name);
                m.YoungsModulus = m.EffectiveYoungsModulus * Factors[k];
                layers[k] = m;
            }
            state.LayerMaterials = layers;
            state.ApplyMaterialCompliance();
            _mass.Clear();
            _retiredSet.Clear();
            for (int i = 0; i < state.ParticleCount; i++) _mass.Add(0f);
            for (int t = 0; t < Mesh.TetSlotCount; t++)
                if (Mesh.IsAlive(t))
                    foreach (VnCopy c in Mesh.Copies(t))
                    {
                        float m4 = Material.Density * Math.Abs(Mesh.RestVolume(t)) * MassShare(c.Frac) * 0.25f;
                        for (int k = 0; k < 4; k++) _mass[c.P[k]] += m4;
                    }
            _pairCopies.Clear();
            _pairNodes.Clear();
            for (int t = 0; t < Mesh.TetSlotCount; t++)
                if (Mesh.IsAlive(t))
                    foreach (VnCopy c in Mesh.Copies(t)) IndexPairs(c, true);
            RebuildConstraintIndex();
            _surfaceStale = false;
            Version++;
        }

        /// <summary>Maps every distance constraint to its particle pair and every volume constraint to its copy.</summary>
        private void RebuildConstraintIndex()
        {
            _distIndex.Clear(); _distOwner.Clear(); _volIndex.Clear(); _volOwner.Clear();
            var dist = State.Distance;
            for (int i = 0; i < dist.Count; i++)
            {
                long key = TopologyMesh.EdgeKey(dist.Items[i].A, dist.Items[i].B);
                _distOwner.Add(key);
                _distIndex[key] = i;
            }
            // Volume constraints in copy order (the asset made one per tetrahedron, in tetrahedron order, as Build did).
            var byTuple = new Dictionary<(int, int, int, int), List<int>>();
            var vol = State.Volume;
            for (int i = 0; i < vol.Count; i++)
            {
                var k = (vol.Items[i].A, vol.Items[i].B, vol.Items[i].C, vol.Items[i].D);
                if (!byTuple.TryGetValue(k, out var l)) byTuple[k] = l = new List<int>(1);
                l.Add(i);
                _volOwner.Add(-1);
            }
            for (int t = 0; t < Mesh.TetSlotCount; t++)
            {
                if (!Mesh.IsAlive(t)) continue;
                foreach (VnCopy c in Mesh.Copies(t))
                {
                    var k = (c.P[0], c.P[1], c.P[2], c.P[3]);
                    if (!byTuple.TryGetValue(k, out var l) || l.Count == 0) continue;
                    int i = l[l.Count - 1];
                    l.RemoveAt(l.Count - 1);
                    _volOwner[i] = c.Id;
                    _volIndex[c.Id] = i;
                }
            }
        }

        private void RemoveDistance(long key)
        {
            if (!_distIndex.TryGetValue(key, out int i)) return;
            _cutPatch?.Constraints.Add(new CutWorkerPatch.ConstraintEdit { Kind=0,Key=key });
            var dist = State.Distance;
            int last = dist.Count - 1;
            dist.RemoveAtSwapBack(i);
            _distIndex.Remove(key);
            if (i != last)
            {
                long moved = _distOwner[last];
                _distOwner[i] = moved;
                _distIndex[moved] = i;
            }
            _distOwner.RemoveAt(last);
        }

        private void RemoveVolume(int copyId)
        {
            if (!_volIndex.TryGetValue(copyId, out int i)) return;
            _cutPatch?.Constraints.Add(new CutWorkerPatch.ConstraintEdit { Kind=2,CopyId=copyId });
            var vol = State.Volume;
            int last = vol.Count - 1;
            vol.RemoveAtSwapBack(i);
            _volIndex.Remove(copyId);
            if (i != last)
            {
                int moved = _volOwner[last];
                _volOwner[i] = moved;
                if (moved >= 0) _volIndex[moved] = i;
            }
            _volOwner.RemoveAt(last);
        }

        /// <summary>
        /// Rebuilds State.Surface from the copies: every face used by one copy (debug drawing and checks; cutting does not
        /// keep it up to date on its own).
        /// </summary>
        public void RebuildSurface()
        {
            if (State == null) return;
            var count = new Dictionary<(int, int, int), int>();
            var faces = new List<(int, int, int)>();
            for (int t = 0; t < Mesh.TetSlotCount; t++)
            {
                if (!Mesh.IsAlive(t)) continue;
                foreach (VnCopy c in Mesh.Copies(t))
                {
                    int a = c.P[0], b = c.P[1], cc = c.P[2], d = c.P[3];
                    foreach (var f in new[] { (a, cc, b), (a, b, d), (a, d, cc), (b, cc, d) })
                    {
                        var key = TetMeshData.SortedKey(f.Item1, f.Item2, f.Item3);
                        count[key] = count.TryGetValue(key, out int n) ? n + 1 : 1;
                        faces.Add(f);
                    }
                }
            }
            var tris = new List<int>();
            foreach (var f in faces)
                if (count[TetMeshData.SortedKey(f.Item1, f.Item2, f.Item3)] == 1) { tris.Add(f.Item1); tris.Add(f.Item2); tris.Add(f.Item3); }
            State.Surface = TopologyMesh.Build(State.ParticleCount, tris.ToArray());
            State.SurfaceTriangleSubMesh.Clear();
            for (int i = 0; i < tris.Count / 3; i++) State.SurfaceTriangleSubMesh.Add(0);
            State.MarkTopologyChanged();
            _surfaceStale = false;
        }

        /// <summary>Whether State.Surface lags behind the cuts (call RebuildSurface when it is needed).</summary>
        public bool SurfaceStale => _surfaceStale;

        // ================================================================== cutting

        private bool _hasAnchor;
        private Vec3 _anchorBase, _anchorTip;

        private bool _hasFront;
        private Vec3 _frontBase, _frontTip;

        /// <summary>
        /// Forget the last blade position (call when the blade leaves the tissue or jumps). The mesh is refined around
        /// where the blade stopped, so the cut opens up to its end (the stored blade triangles cut the new edges).
        /// </summary>
        public void ResetBlade()
        {
            if(WorkerMirror) throw new InvalidOperationException("Queue blade resets through the cut worker");
            LastFinish=null;
            using var profile = CutProfiling.Measure(CutPhase.BladeReset);
            CutProfiling.Count(CutCounter.BladeResets);
            _hasAnchor = false;
            if (!_hasFront || State == null) return;
            _hasFront = false;
            var r = new VolumetricCutResult();
            _newParticles = _retired = 0;
            if (RefineAlong(_frontBase, _frontTip, r, 8)) Version++;
            LastFinish = r;
        }

        /// <summary>What the refinement at the end of the last stroke did.</summary>
        public VolumetricCutResult LastFinish { get; private set; }

        /// <summary>
        /// Refines the tetrahedra within RefineRadius of segment (a, b) (current frame) and applies the changes; at most
        /// MaxBisectionsPerStep times budgetScale bisections (the end of a stroke, once, gets more).
        /// </summary>
        private bool RefineAlong(Vec3 a, Vec3 b, VolumetricCutResult result, int budgetScale = 1)
        {
            if (!(Spec.CutResolution > 0f) || Spec.CutResolution >= Spec.Spacing) return false;
            Bounds3 qb = Bounds3.Empty;
            qb.Encapsulate(a); qb.Encapsulate(b);
            qb.Expand(Spec.RefineRadius + Spec.Spacing);
            _refineBox = qb; _refineA = a; _refineB = b; _refineRadius = Spec.RefineRadius;
            int bis = Mesh.Refine(qb, _nearSegment, Spec.CutResolution, Math.Max(1, Spec.MaxBisectionsPerStep * budgetScale));
            result.Bisections += bis;
            if (bis > 0) ApplyChanges(result);
            return bis > 0;
        }

        /// <summary>Whether a copy of tetrahedron t lies within r of segment (a, b) (current frame).</summary>
        private bool NearSegment(int t, Bounds3 qb, Vec3 a, Vec3 b, float r)
        {
            Vec3[] p = State.Positions;
            foreach (VnCopy c in Mesh.Copies(t))
            {
                Bounds3 cb = Bounds3.Empty;
                for (int k = 0; k < 4; k++) cb.Encapsulate(p[c.P[k]]);
                if (!cb.Intersects(qb)) continue;
                Vec3 centre = (p[c.P[0]] + p[c.P[1]] + p[c.P[2]] + p[c.P[3]]) * 0.25f;
                float size = 0f;
                for (int k = 0; k < 4; k++) size = Math.Max(size, Vec3.Distance(p[c.P[k]], centre));
                Vec3 q = MathUtil.ClosestPointOnSegment(centre, a, b, out _);
                if (Vec3.Distance(q, centre) <= size + r) return true;
            }
            return false;
        }

        /// <summary>
        /// Cuts along one blade sweep (simulation space; the edge runs from Base to Tip). Blade travel is gathered until it
        /// reaches MinCutAdvance; longer sweeps are cut in steps of at most StepLength.
        /// </summary>
        public bool Cut(in BladeSweep sweep, VolumetricCutResult result, float dt = 1f / 60f)
        {
            if(WorkerMirror) throw new InvalidOperationException("Queue cuts through the cut worker");
            using var profile = CutProfiling.Measure(CutPhase.CutRequest);
            CutProfiling.Count(CutCounter.CutCalls);
            result.Clear();
            long started = Stopwatch.GetTimestamp();
            long allocationStart = Timing && AllocationCounterAvailable ? GC.GetAllocatedBytesForCurrentThread() : 0;
            bool did = false;
            _lastDt = Math.Max(1e-4f, dt);
            _newParticles = _retired = 0;
            try { did = CutInternal(sweep, result); }
            finally
            {
                result.Milliseconds = (Stopwatch.GetTimestamp() - started) * (1000.0 / Stopwatch.Frequency);
                if (Timing) result.AllocatedBytes = AllocationCounterAvailable ? GC.GetAllocatedBytesForCurrentThread() - allocationStart : -1;
                result.Cut = did;
                result.NewParticles = _newParticles;
                result.RetiredParticles = _retired;
                if (did) Version++;
            }
            return did;
        }

        private bool CutInternal(BladeSweep sweep, VolumetricCutResult result)
        {
            if (State == null) { result.Reason = "not attached"; return false; }
            var accumulator=CaptureBladeTravel(); var prepared=sweep; string reason=null;
            bool ready=_travelPrepared || accumulator.Prepare(sweep,Spec.MinCutAdvance,out prepared,out reason);
            if(_travelPrepared) { accumulator.HasAnchor=true; accumulator.Base=sweep.Base1; accumulator.Tip=sweep.Tip1; }
            _hasAnchor=accumulator.HasAnchor; _anchorBase=accumulator.Base; _anchorTip=accumulator.Tip;
            if(!ready) { result.Reason=reason; return false; }
            Vec3 b0=prepared.Base0,t0=prepared.Tip0;
            float travel = Math.Max(Vec3.Distance(b0, sweep.Base1), Vec3.Distance(t0, sweep.Tip1));
            int steps = Math.Max(1, (int)Math.Ceiling(travel / Math.Max(1e-5f, Spec.StepLength)));
            bool any = false;
            for (int s = 0; s < steps; s++)
            {
                float f0 = (float)s / steps, f1 = (float)(s + 1) / steps;
                if (Step(Vec3.Lerp(b0, sweep.Base1, f0), Vec3.Lerp(t0, sweep.Tip1, f0), Vec3.Lerp(b0, sweep.Base1, f1), Vec3.Lerp(t0, sweep.Tip1, f1), result)) { any = true; result.Steps++; }
            }
            if (!any && string.IsNullOrEmpty(result.Reason)) result.Reason = "the blade separates nothing";
            return any;
        }

        public BladeTravelAccumulator CaptureBladeTravel() => new BladeTravelAccumulator { HasAnchor=_hasAnchor,Base=_anchorBase,Tip=_anchorTip };

        private readonly List<Vec3> _quad = new List<Vec3>(6);

        /// <summary>One blade step: refine near the swept quad, then cut with it.</summary>
        private bool Step(Vec3 b0, Vec3 t0, Vec3 b1, Vec3 t1, VolumetricCutResult result)
        {
            _quad.Clear();
            _quad.Add(b0); _quad.Add(t0); _quad.Add(t1);
            _quad.Add(b0); _quad.Add(t1); _quad.Add(b1);
            // Refinement along the blade tip line (where a cut that stops in the tissue ends); where the blade passes
            // right through the tissue, the coarse tetrahedra separate without refinement.
            long c0 = Timing ? Stopwatch.GetTimestamp() : 0;
            RefineAlong(t0, t1, result);
            _hasFront = true; _frontBase = b1; _frontTip = t1;
            long c1 = Timing ? Stopwatch.GetTimestamp() : 0;
            bool changed = Mesh.Cut(_quad);
            long c2 = Timing ? Stopwatch.GetTimestamp() : 0;
            if (changed) ApplyChanges(result);
            if (Timing)
            {
                long c3 = Stopwatch.GetTimestamp();
                double ms = 1000.0 / Stopwatch.Frequency;
                result.RefineMilliseconds += (c1 - c0) * ms;
                result.CutMilliseconds += (c2 - c1) * ms;
                result.UpdateMilliseconds += (c3 - c2) * ms;
            }
            return changed;
        }

        /// <summary>Whether a copy of tetrahedron t lies within r of the blade quad (current frame).</summary>
        private bool NearBlade(int t, Bounds3 qb, float r)
        {
            Vec3[] p = State.Positions;
            foreach (VnCopy c in Mesh.Copies(t))
            {
                Bounds3 cb = Bounds3.Empty;
                for (int k = 0; k < 4; k++) cb.Encapsulate(p[c.P[k]]);
                if (!cb.Intersects(qb)) continue;
                // Distance from the tetrahedron to the quad: its centroid and corners against both triangles.
                Vec3 centre = (p[c.P[0]] + p[c.P[1]] + p[c.P[2]] + p[c.P[3]]) * 0.25f;
                float size = 0f;
                for (int k = 0; k < 4; k++) size = Math.Max(size, Vec3.Distance(p[c.P[k]], centre));
                for (int tri = 0; tri < 2; tri++)
                {
                    Vec3 q = MathUtil.ClosestPointOnTriangle(centre, _quad[3 * tri], _quad[3 * tri + 1], _quad[3 * tri + 2], out _);
                    if (Vec3.Distance(q, centre) <= size + r) return true;
                }
            }
            return false;
        }

        // ================================================================== state updates

        /// <summary>Brings constraints, masses and the surface up to date with the mesh's last change set.</summary>
        private void ApplyChanges(VolumetricCutResult result)
        {
            using var profile = CutProfiling.Measure(CutPhase.ConstraintUpdate);
            List<VnCopy> removed = Mesh.Removed, added = Mesh.Added;
            if (removed.Count == 0 && added.Count == 0) return;
            result.CopiesAdded += added.Count;
            result.CopiesRemoved += removed.Count;
            foreach (VnCopy c in removed) { if (!_renderAddedIds.Remove(c.Id)) _renderRemoved.Add(c.Id); }
            foreach (VnCopy c in added) { _renderAdded.Add(c); _renderAddedIds.Add(c.Id); }
            SoftBodyState s = State;
            float density = Material.Density;
            // Masses.
            var touched = _touched;
            touched.Clear();
            foreach (VnCopy c in removed) { float m4 = density * Math.Abs(Mesh.RestVolume(c.Tet)) * MassShare(c.Frac) * 0.25f; for (int k = 0; k < 4; k++) { _mass[c.P[k]] -= m4; touched.Add(c.P[k]); } }
            foreach (VnCopy c in added) { float m4 = density * Math.Abs(Mesh.RestVolume(c.Tet)) * MassShare(c.Frac) * 0.25f; for (int k = 0; k < 4; k++) { while (_mass.Count <= c.P[k]) _mass.Add(0f); _mass[c.P[k]] += m4; touched.Add(c.P[k]); } }
            foreach (int p in touched)
            {
                if(_cutPatch!=null) _patchMasses.Add(p);
                // A particle pinned by the author (Pinned flag) keeps its infinite mass; a retired one has none.
                if ((s.Flags[p] & ParticleFlags.Pinned) != 0 || _retiredSet.Contains(p) || _mass[p] <= 1e-12f) { s.InvMass[p] = 0f; continue; }
                s.InvMass[p] = 1f / _mass[p];
            }
            // Edge constraints of the particle pairs involved.
            if (_distOwner.Count != s.Distance.Count || _volOwner.Count != s.Volume.Count) RebuildConstraintIndex();
            var pairs = _pairs;
            pairs.Clear(); _edgeCounts.Clear();
            foreach (VnCopy c in removed) { IndexPairs(c, false); AddPairs(c, pairs); }
            foreach (VnCopy c in added) { IndexPairs(c, true); AddPairs(c, pairs); }
            var dist = s.Distance;
            foreach (long key in pairs)
            {
                RemoveDistance(key);
                if (!_pairCopies.TryGetValue(key, out var list) || list.Count == 0) continue;
                TopologyMesh.DecodeEdgeKey(key, out int pa, out int pb);
                // Every share of a particle pair belongs to the same rest-node edge.
                TopologyMesh.DecodeEdgeKey(_pairNodes[key], out int na, out int nb);
                long nodeKey = VirtualNodeMesh.EdgeKey(na, nb);
                if (!_edgeCounts.TryGetValue(nodeKey, out int around)) _edgeCounts[nodeKey] = around = Mesh.EdgeTetCount(na, nb);
                float sum = 0f;
                foreach (PairShare share in list) sum += share.Fraction;
                float factor = Math.Min(1f, sum / Math.Max(1, around));
                var dc = new DistanceConstraintData(pa, pb, Vec3.Distance(Mesh.Rest[na], Mesh.Rest[nb]), 0f, DistanceConstraintType.Structural) { Layer = Layer(factor) };
                dc.Compliance = s.ComplianceForDistance(dc.Type, dc.RestLength, s.MaterialForLayer(dc.Layer));
                _distIndex[key] = dist.Count;
                _distOwner.Add(key);
                dist.Add(dc);
                _cutPatch?.Constraints.Add(new CutWorkerPatch.ConstraintEdit { Kind=1,Key=key,Distance=dc });
            }
            // Volume constraints: one per copy.
            var vol = s.Volume;
            foreach (VnCopy c in removed) RemoveVolume(c.Id);
            foreach (VnCopy c in added)
            {
                var vc = new VolumeConstraintData(c.P[0], c.P[1], c.P[2], c.P[3], Mesh.RestVolume(c.Tet), 0f) { Layer = Layer(c.Frac) };
                vc.Compliance = s.ComplianceForTet(vc.RestVolume, s.MaterialForLayer(vc.Layer));
                _volIndex[c.Id] = vol.Count;
                _volOwner.Add(c.Id);
                vol.Add(vc);
                _cutPatch?.Constraints.Add(new CutWorkerPatch.ConstraintEdit { Kind=3,CopyId=c.Id,Volume=vc });
            }
            _surfaceStale = true;
            s.ConstraintVersion++;
            s.ParticleVersion++;
        }

        private static void AddPairs(VnCopy c, HashSet<long> pairs)
        {
            for (int i = 0; i < 4; i++) for (int j = i + 1; j < 4; j++) pairs.Add(TopologyMesh.EdgeKey(c.P[i], c.P[j]));
        }

        private void IndexPairs(VnCopy c, bool add)
        {
            for (int i = 0; i < 4; i++)
                for (int j = i + 1; j < 4; j++)
                {
                    long key = TopologyMesh.EdgeKey(c.P[i], c.P[j]);
                    if (!_pairCopies.TryGetValue(key, out var list))
                    {
                        if (!add) continue;
                        _pairCopies[key] = list = _pairPool.Count > 0 ? _pairPool.Pop() : new List<PairShare>(6);
                        _pairNodes[key] = TopologyMesh.EdgeKey(Mesh.Node(c.Tet, i), Mesh.Node(c.Tet, j));
                    }
                    if (add) list.Add(new PairShare { Id = c.Id, Fraction = c.Frac });
                    else { for (int k = list.Count - 1; k >= 0; k--) if (list[k].Id == c.Id) { list.RemoveAt(k); break; } if (list.Count == 0) { _pairCopies.Remove(key); _pairNodes.Remove(key); _pairPool.Push(list); } }
                }
        }

        /// <summary>Layer (index into Factors) nearest to a stiffness or mass fraction.</summary>
        public static int Layer(float fraction)
        {
            fraction = MathUtil.Clamp(fraction, Factors[Factors.Length - 1], 1f);
            int best = 0;
            float bestD = float.MaxValue;
            float lf = MathF.Log(fraction);
            for (int k = 0; k < Factors.Length; k++)
            {
                float d = Math.Abs(FactorLogs[k] - lf);
                if (d < bestD) { bestD = d; best = k; }
            }
            return best;
        }

        // ================================================================== queries

        public int CountPieces() => Mesh.CountPieces();

        /// <summary>
        /// Piece of every particle (pieceOf[i], -1 for particles no copy uses): copies with at least minFrac of their
        /// tetrahedron join their four particles. Returns the number of pieces.
        /// </summary>
        public int PieceLabels(List<int> pieceOf, float minFrac = 0.02f)
        {
            using var profile = CutProfiling.Measure(CutPhase.PieceQuery);
            int n = State.ParticleCount;
            var parent = new int[n];
            for (int i = 0; i < n; i++) parent[i] = i;
            int Find(int i) { while (parent[i] != i) i = parent[i] = parent[parent[i]]; return i; }
            var used = new bool[n];
            for (int t = 0; t < Mesh.TetSlotCount; t++)
            {
                if (!Mesh.IsAlive(t)) continue;
                foreach (VnCopy c in Mesh.Copies(t))
                {
                    for (int k = 0; k < 4; k++) used[c.P[k]] = true;
                    if (c.Frac < minFrac) continue;
                    int r0 = Find(c.P[0]);
                    for (int k = 1; k < 4; k++) { int r = Find(c.P[k]); if (r != r0) parent[r] = r0; }
                }
            }
            pieceOf.Clear();
            var label = new Dictionary<int, int>();
            for (int i = 0; i < n; i++)
            {
                if (!used[i]) { pieceOf.Add(-1); continue; }
                int r = Find(i);
                if (!label.TryGetValue(r, out int l)) { l = label.Count; label[r] = l; }
                pieceOf.Add(l);
            }
            return label.Count;
        }

        /// <summary>
        /// The side of particle p relative to a plane through point o with normal n (rest frame): the sign of the offset of
        /// the real corners of a copy that uses p (so the two particles of a cut, at the same rest position, get opposite
        /// sides). 0 when p is not used.
        /// </summary>
        public int SideOf(int p, Vec3 o, Vec3 n)
        {
            using var profile = CutProfiling.Measure(CutPhase.SideQuery);
            CutProfiling.Count(CutCounter.SideQueries);
            return Mesh.SideOf(p, o, n);
        }

        /// <summary>Consistency of the mesh and of the solver state; null when consistent.</summary>
        public string Validate()
        {
            string v = Mesh.Validate();
            if (v != null) return v;
            SoftBodyState s = State;
            if (s == null) return null;
            var used = new HashSet<int>();
            for (int t = 0; t < Mesh.TetSlotCount; t++)
                if (Mesh.IsAlive(t)) foreach (VnCopy c in Mesh.Copies(t)) for (int k = 0; k < 4; k++) used.Add(c.P[k]);
            foreach (int p in used)
            {
                if (p >= s.ParticleCount) return "copy uses particle " + p + " beyond the state";
                if (_retiredSet.Contains(p)) return "used particle " + p + " is retired";
                if (!(s.InvMass[p] > 0f) && (s.Flags[p] & ParticleFlags.Pinned) == 0) return "used particle " + p + " has no mass";
                if (!float.IsFinite(s.Positions[p].x + s.Positions[p].y + s.Positions[p].z)) return "particle " + p + " is not finite";
            }
            for (int i = 0; i < s.Distance.Count; i++) { var d = s.Distance.Items[i]; if (!used.Contains(d.A) || !used.Contains(d.B)) return "distance constraint on an unused particle"; }
            for (int i = 0; i < s.Volume.Count; i++) { var d = s.Volume.Items[i]; if (!used.Contains(d.A) || !used.Contains(d.B) || !used.Contains(d.C) || !used.Contains(d.D)) return "volume constraint on an unused particle"; }
            int copies = 0;
            for (int t = 0; t < Mesh.TetSlotCount; t++) if (Mesh.IsAlive(t)) copies += Mesh.Copies(t).Count;
            if (copies != s.Volume.Count) return "volume constraints " + s.Volume.Count + " for " + copies + " copies";
            return null;
        }

        /// <summary>Number of inverted copies (current volume at most zero) among copies with at least minFrac material.</summary>
        /// <summary>
        /// The mass share of a copy: its volume fraction, but at least MinMassFraction. A sliver's particles would
        /// otherwise be thousands of times lighter than their neighbours, which a single XPBD iteration cannot hold
        /// (they jitter and invert their copies); the extra mass is small (slivers are thin) and sits at the cut.
        /// </summary>
        public static float MassShare(float frac) => Math.Max(frac, MinMassFraction);

        public const float MinMassFraction = 0.1f;

        private static bool _warmedUp;

        /// <summary>
        /// Runs every cutting and drawing path once on a small ball (a partial cut, a deepening pass, a cut through, the
        /// drawing rebuilt and evaluated), so the first cut on a real organ does not pay for compiling them (tens of
        /// milliseconds in one frame otherwise). Once per process; returns the time taken (ms), 0 when done before.
        /// </summary>
        public static double WarmUp()
        {
            if (_warmedUp) return 0;
            _warmedUp = true;
            var clock = Stopwatch.StartNew();
            var spec = new VolumetricOrganSpec { Preset = "Kidney", Spacing = 0.006f };
            VolumetricOrganModel m = Build(ProceduralMeshes.IcoSphere(0.012f, 2, "warm up"), spec, out SoftBodyAssetData asset);
            SoftBodyState s = SoftBodyState.FromAsset(asset, MaterialPresetData.ByName(spec.Preset));
            m.Attach(s);
            var render = new VolumetricOrganRender(m);
            render.RebuildAll();
            render.Assemble();
            var r = new VolumetricCutResult();
            void Stroke(float z, float tipY)
            {
                for (int i = 0; i < 12; i++)
                {
                    float x0 = -0.018f + 0.003f * i, x1 = x0 + 0.003f;
                    m.Cut(BladeSweep.FromSegments(new Vec3(x0, 0.03f, z), new Vec3(x0, tipY, z), new Vec3(x1, 0.03f, z), new Vec3(x1, tipY, z), 1f / 60f), r);
                    if (render.Sync()) render.Assemble();
                }
                m.ResetBlade();
                if (render.Sync()) render.Assemble();
            }
            Stroke(0.001f, 0.006f);
            Stroke(0.001f, -0.002f);
            Stroke(-0.004f, -0.03f);
            var pos = new Vec3[render.VertexCount];
            render.Evaluate(s.Positions, pos, new Vec3[render.VertexCount], new Mat3[render.CopyCount + 8]);
            return clock.Elapsed.TotalMilliseconds;
        }

        public int InvertedCopies(float minFrac = 0.2f)
        {
            int n = 0;
            Vec3[] p = State.Positions;
            for (int t = 0; t < Mesh.TetSlotCount; t++)
                if (Mesh.IsAlive(t))
                    foreach (VnCopy c in Mesh.Copies(t))
                        if (c.Frac >= minFrac && MathUtil.TetVolume(p[c.P[0]], p[c.P[1]], p[c.P[2]], p[c.P[3]]) <= 0f) n++;
            return n;
        }
    }
}
