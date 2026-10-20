using System;
using System.Collections.Generic;
using System.Threading.Tasks;
using Surgeo.Core;
using Surgeo.Core.Deformable;
using Surgeo.Core.Geometry;
using Unity.Burst;
using Unity.Collections;
using Unity.Jobs;
using Unity.Mathematics;

namespace Surgeo.Runtime
{
    /// <summary>
    /// Lattice shape matching on a particle grid (-surgeo-lsm NAMES), after the solver of McGraw and Myers, "Real-Time
    /// Dissectible Deformable Models Using High-Performance Breakable Shape Constraints" (HPG 2026; code
    /// github.com/temcgraw/dissectible_anatomy, shaders xpbd_3d_lsm_compact_region_subgroup_update_cs.glsl and
    /// xpbd_3d_lsm_compact_skinning_update_cs.glsl). Only the deformation solver: no splats, no breaking, no cutting.
    ///
    /// The body's rest volume (the closed surface of its state, generalized winding number) is filled with lattice
    /// nodes at spacing H, chosen so there are about TargetNodes of them; nodes outside the surface that a state
    /// particle's cell needs are ghosts (mass 0.1, as the paper's). Regions are 4x4x4 node blocks at stride 2, so an
    /// inside node is in 8 regions. Each substep: predict the nodes; Iterations times (every region's best fit
    /// F = beta A + (1 - beta) R, R by the warm started rotation extraction; every node pulled AE of the way to the
    /// mean of its regions' goals, plus a whole body rigid goal of weight AC); then the state particles, each embedded
    /// trilinearly in its rest cell, take their holds, the instrument shapes and the static fields as corrections that
    /// go back to their cell's corners (each node the mean of the corrections it gets, Rounds times); velocities last.
    /// The state's particles are written from the lattice in Finish, so the renderer, the holds, the probes, the clip
    /// audit and the lap chole layers all see an ordinary body; a layer that moves state particles after the step moves
    /// the lattice the same way at the next Begin (no velocity change). The state's own constraints are not solved.
    /// </summary>
    public sealed partial class LsmSolverBackend : ISoftBodySolverBackend
    {
        public static readonly string Bodies = SurgeoCommandLine.Value("-surgeo-lsm");
        public static int TargetNodes = ReadInt("-surgeo-lsm-particles", 20000);
        /// <summary>Substeps a step (0: the body's own).</summary>
        public static int SubstepsOverride = ReadInt("-surgeo-lsm-substeps", 0);
        public static int Iterations = ReadInt("-surgeo-lsm-iters", 2);
        public static int Rounds = ReadInt("-surgeo-lsm-rounds", 2);
        public static float AE = ReadFloat("-surgeo-lsm-ae", 0.5f);
        public static float Beta = ReadFloat("-surgeo-lsm-beta", 0.5f);
        public static float AC = ReadFloat("-surgeo-lsm-ac", 0.001f);
        public static float GhostMass = ReadFloat("-surgeo-lsm-ghost", 0.1f);
        public static readonly bool RestFromState = SurgeoCommandLine.Value("-surgeo-lsm-rest") == "rest";
        const int BatchSize = 64;

        /// <summary>True when -surgeo-lsm names this body ("all", or a comma separated list of parts of names).</summary>
        public static bool Wants(string bodyName)
        {
            if (string.IsNullOrEmpty(Bodies) || string.IsNullOrEmpty(bodyName)) return false;
            if (Bodies == "all") return true;
            string n = bodyName.ToLowerInvariant();
            foreach (string part in Bodies.Split(',')) if (part.Length > 0 && n.Contains(part.Trim())) return true;
            return false;
        }

        static int ReadInt(string flag, int fallback) => int.TryParse(SurgeoCommandLine.Value(flag), out int v) ? v : fallback;
        static float ReadFloat(string flag, float fallback)
        {
            string v = SurgeoCommandLine.Value(flag);
            return v != null && float.TryParse(v, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out float f) ? f : fallback;
        }

        public readonly string BodyName;
        public LsmSolverBackend(string bodyName) { BodyName = bodyName; }

        // ------------------------------------------------------------------ what the body sets before Begin
        public StaticFieldBinding Field, Field2;
        /// <summary>World metres a sim unit (logs only).</summary>
        public float WorldScale = 1f;

        // ------------------------------------------------------------------ ISoftBodySolverBackend
        public string Name => "LSM";
        public bool IsSleeping => false;
        static readonly List<int> s_NoOwners = new List<int>();
        static readonly List<DistanceConstraintData> s_NoTorn = new List<DistanceConstraintData>();
        public IReadOnlyList<int> BrokenAttachmentOwners => s_NoOwners;
        public IReadOnlyList<DistanceConstraintData> TornConstraintsThisStep => s_NoTorn;
        public float LastEnclosedVolume => 0f;

        /// <summary>The last step from Begin to its last job done (ms), and the lattice's size, for the bench.</summary>
        public double LastChainMs { get; private set; }
        public int NodeCount => _nodes;
        public int RegionCount => _regions;
        public float Spacing => _h;

        // ------------------------------------------------------------------ lattice
        int _nodes, _regions, _points, _builtParticleVersion = int.MinValue;
        float _h;
        NativeArray<float3> _rest, _x, _prev, _v;
        NativeArray<float> _mass;
        NativeArray<int> _nodeReg;      // 8 a node, -1 none
        NativeArray<float> _nodeRegW;   // 8 a node
        NativeArray<int> _regNodes;     // 64 a region, -1 none
        NativeArray<float3> _regRestMean, _regXMean;
        NativeArray<float3x3> _regInvAqq, _regF;
        NativeArray<quaternion> _regQ;
        NativeArray<float> _regMass;
        NativeArray<float3> _comp;      // 0 rest mean, 1 x mean
        NativeArray<quaternion> _compQ;
        float _compMass;
        float3x3 _compInvAqq;
        // state particles in the lattice
        NativeArray<int> _embN;        // 8 a point
        NativeArray<float> _embW;      // 8 a point
        NativeArray<float> _embInvW2;  // 1 / sum w^2, 0 for a point with no corner
        NativeArray<int> _nodePtStart, _nodePtItems; // per node: point*8+corner
        NativeArray<float3> _dp, _outPos, _outVel, _kin, _ptPos;
        NativeArray<byte> _ptKind;     // 1 kinematic (inverse mass 0)
        NativeArray<int> _attStart, _attItems;
        NativeArray<AttachmentConstraintData> _att;
        NativeArray<CollisionShape> _shapes;
        NativeArray<float> _dummyF;
        NativeArray<long> _stamps;
        Vec3[] _lastOut = Array.Empty<Vec3>();
        int[] _attCount = Array.Empty<int>();

        JobHandle _handle;
        bool _scheduled;
        long _tBegin;
        SolverSettings _settings;
        float _dt;

        public void Begin(SoftBodyState state, SolverSettings settings, float dt, CollisionShape[] shapes, int shapeCount)
        {
            if (_scheduled) { _handle.Complete(); _scheduled = false; }
            _tBegin = System.Diagnostics.Stopwatch.GetTimestamp();
            if (state == null || settings == null || !(dt > 0f)) return;
            _settings = settings; _dt = dt;
            if (state.ParticleVersion != _builtParticleVersion || _points != state.ParticleCount) Build(state);
            if (_nodes == 0) return;
            int n = _points;
            state.Contacts.Clear();
            state.TornThisStep.Clear();

            // What the layers did to the state since the last Finish, and kinematic particles' places.
            bool fed = false;
            for (int p = 0; p < n; p++)
            {
                Vec3 s = state.Positions[p], o = _lastOut[p];
                float3 d = new float3(s.x - o.x, s.y - o.y, s.z - o.z);
                bool kin = state.InvMass[p] <= 0f;
                _ptKind[p] = (byte)(kin ? 1 : 0);
                _kin[p] = new float3(s.x, s.y, s.z);
                if (!kin && math.lengthsq(d) > 1e-14f) { _dp[p] = d * _embInvW2[p]; fed = true; }
                else _dp[p] = 0f;
                _lastOut[p] = s; // fed once: on the GPU, Finish may leave the state as it is for a step
            }

            // Holds by particle.
            int na = state.Attachments.Count;
            if (_attCount.Length < n + 1) _attCount = new int[n + 1];
            Array.Clear(_attCount, 0, n + 1);
            Grow(ref _att, na); Grow(ref _attItems, na);
            for (int i = 0; i < na; i++) { var a = state.Attachments.Items[i]; _att[i] = a; if ((uint)a.Particle < (uint)n) _attCount[a.Particle + 1]++; }
            for (int p = 0; p < n; p++) _attCount[p + 1] += _attCount[p];
            for (int p = 0; p <= n; p++) _attStart[p] = _attCount[p];
            for (int i = 0; i < na; i++) { int p = state.Attachments.Items[i].Particle; if ((uint)p < (uint)n) _attItems[_attCount[p]++] = i; }

            if (shapes == null) shapeCount = 0;
            Grow(ref _shapes, shapeCount);
            for (int i = 0; i < shapeCount; i++) _shapes[i] = shapes[i];

            int substeps = Math.Max(1, SubstepsOverride > 0 ? SubstepsOverride : settings.Substeps);
            float h = dt / substeps;
            float damping = settings.DampingOverride >= 0f ? settings.DampingOverride : state.Material.Damping;
            float dampFactor = math.max(0f, 1f - damping * h);
            float contactRadius = state.ParticleRadius + settings.CollisionMargin;
            Vec3 g = settings.Gravity;

            bool fa = Field != null && Field.Active, fb = Field2 != null && Field2.Active;
            if (fa) { Field.Stats[0] = 0; Field.Stats[1] = 0; }
            if (fb) { Field2.Stats[0] = 0; Field2.Stats[1] = 0; }

            if (_gpuReady)
            {
                BeginGpu(state, n, fed, na, shapeCount, substeps, h, dampFactor, contactRadius, g, fa, fb, settings);
                LastBeginMs = (System.Diagnostics.Stopwatch.GetTimestamp() - _tBegin) * 1000.0 / System.Diagnostics.Stopwatch.Frequency;
                return;
            }
            JobHandle handle = default;
            if (fed) handle = new GatherJob { X = _x, Prev = _prev, AlsoPrev = true, Dp = _dp, Start = _nodePtStart, Items = _nodePtItems, EmbW = _embW }.Schedule(_nodes, BatchSize, handle);

            var embed = new EmbedJob
            {
                X = _x, EmbN = _embN, EmbW = _embW, EmbInvW2 = _embInvW2, Kind = _ptKind, Kin = _kin, Dp = _dp, Pos = _ptPos,
                Att = _att, AttStart = _attStart, AttItems = _attItems, InvH2 = 1f / (h * h),
                Shapes = _shapes, ShapeCount = shapeCount, ContactRadius = contactRadius,
                HasA = fa, DistA = fa ? Field.Field.Dist : _dummyF, BaseA = fa ? Field.Base : _dummyF,
                OriginA = fa ? Field.Field.Origin : 0f, DimsA = fa ? Field.Field.Dims : 0, CellA = fa ? Field.Field.Cell : 1f, TolA = fa ? Field.Tolerance : 0f, MaxStepA = fa ? Field.MaxStep : 0f,
                HasB = fb, DistB = fb ? Field2.Field.Dist : _dummyF, BaseB = fb ? Field2.Base : _dummyF,
                OriginB = fb ? Field2.Field.Origin : 0f, DimsB = fb ? Field2.Field.Dims : 0, CellB = fb ? Field2.Field.Cell : 1f, TolB = fb ? Field2.Tolerance : 0f, MaxStepB = fb ? Field2.MaxStep : 0f,
                SimToWorld = fa ? (float4x4)Field.SimToWorld : fb ? (float4x4)Field2.SimToWorld : float4x4.identity,
                WorldToSim = fa ? (float4x4)Field.WorldToSim : fb ? (float4x4)Field2.WorldToSim : float4x4.identity
            };
            var gather = new GatherJob { X = _x, Prev = _prev, AlsoPrev = false, Dp = _dp, Start = _nodePtStart, Items = _nodePtItems, EmbW = _embW };

            for (int s = 0; s < substeps; s++)
            {
                handle = new PredictJob { X = _x, Prev = _prev, V = _v, GravityH = new float3(g.x, g.y, g.z) * h, H = h }.Schedule(_nodes, BatchSize, handle);
                for (int it = 0; it < Iterations; it++)
                {
                    if (AC > 0f)
                        handle = new ComponentJob { X = _x, Rest = _rest, Mass = _mass, Comp = _comp, CompQ = _compQ, InvAqq = _compInvAqq, Count = _nodes }.Schedule(handle);
                    handle = new RegionJob
                    {
                        X = _x, Rest = _rest, Mass = _mass, RegNodes = _regNodes, RegRestMean = _regRestMean, RegMass = _regMass, RegInvAqq = _regInvAqq,
                        RegXMean = _regXMean, RegF = _regF, RegQ = _regQ, Beta = Beta
                    }.Schedule(_regions, 16, handle);
                    handle = new GoalJob
                    {
                        X = _x, Rest = _rest, NodeReg = _nodeReg, NodeRegW = _nodeRegW, RegRestMean = _regRestMean, RegXMean = _regXMean, RegF = _regF,
                        Comp = _comp, CompQ = _compQ, AC = AC, AE = AE
                    }.Schedule(_nodes, BatchSize, handle);
                }
                for (int r = 0; r < Rounds; r++)
                {
                    embed.Last = s == substeps - 1 && r == Rounds - 1;
                    handle = embed.Schedule(n, BatchSize, handle);
                    handle = gather.Schedule(_nodes, BatchSize, handle);
                }
                handle = new VelocityJob { X = _x, Prev = _prev, V = _v, InvH = 1f / h, Damp = dampFactor, MaxV = settings.MaxVelocity }.Schedule(_nodes, BatchSize, handle);
            }
            handle = new OutputJob { X = _x, V = _v, EmbN = _embN, EmbW = _embW, Kind = _ptKind, Kin = _kin, Pos = _outPos, Vel = _outVel }.Schedule(n, BatchSize, handle);
            handle = new StampJob { Out = _stamps }.Schedule(handle);
            _handle = handle;
            _scheduled = true;
            JobHandle.ScheduleBatchedJobs();
            LastBeginMs = (System.Diagnostics.Stopwatch.GetTimestamp() - _tBegin) * 1000.0 / System.Diagnostics.Stopwatch.Frequency;
        }

        public void Finish(SoftBodyState state)
        {
            if (_gpuReady) { FinishGpu(state); return; }
            if (!_scheduled) return;
            _handle.Complete();
            _scheduled = false;
            LastChainMs = (_stamps[0] - _tBegin) * 1000.0 / System.Diagnostics.Stopwatch.Frequency;
            int n = Math.Min(_points, state.ParticleCount);
            for (int p = 0; p < n; p++)
            {
                float3 x = _outPos[p], v = _outVel[p];
                var xp = new Vec3(x.x, x.y, x.z);
                state.Positions[p] = xp;
                state.Velocities[p] = new Vec3(v.x, v.y, v.z);
                state.PrevPositions[p] = new Vec3(x.x - v.x * _dt, x.y - v.y * _dt, x.z - v.z * _dt);
                _lastOut[p] = xp;
            }
            state.UpdateBounds();
            state.StepCount++;
        }

        public void Wake() { }

        public void Dispose()
        {
            if (_scheduled) { _handle.Complete(); _scheduled = false; }
            ReleaseGpu();
            FreeAll();
            if (_dummyF.IsCreated) _dummyF.Dispose();
            if (_stamps.IsCreated) _stamps.Dispose();
        }

        // ------------------------------------------------------------------ building

        void Build(SoftBodyState state)
        {
            var sw = System.Diagnostics.Stopwatch.StartNew();
            FreeAll();
            if (!_dummyF.IsCreated) _dummyF = new NativeArray<float>(1, Allocator.Persistent);
            if (!_stamps.IsCreated) _stamps = new NativeArray<long>(8, Allocator.Persistent);
            _builtParticleVersion = state.ParticleVersion;
            int n = state.ParticleCount;
            _points = n;
            if (n == 0) { _nodes = 0; return; }
            // The lattice's rest shape: the body as it is at the first step (default), or its RestPositions
            // (-surgeo-lsm-rest rest). The lap chole gall bladder is conformed to its bed after it is made, so its
            // RestPositions are not the shape its own constraints hold (logged below).
            Vec3[] rest = new Vec3[n];
            if (RestFromState) Array.Copy(state.RestPositions, rest, n); else Array.Copy(state.Positions, rest, n);
            double moved = 0; float movedMost = 0f;
            for (int p = 0; p < n; p++) { float d = (state.Positions[p] - state.RestPositions[p]).Length; moved += d; movedMost = Math.Max(movedMost, d); }
            double restRatio = 0; int restCount = 0;
            for (int i = 0; i < state.Distance.Count; i++)
            {
                var c = state.Distance.Items[i];
                if (c.RestLength <= 1e-9f || c.A >= n || c.B >= n) continue;
                restRatio += Math.Abs((state.RestPositions[c.A] - state.RestPositions[c.B]).Length / c.RestLength - 1f); restCount++;
            }

            // The closed surface and its volume.
            var tris = new List<int>(state.Surface.AliveTriangleCount * 3);
            int[] raw = state.Surface.RawTriangles;
            double vol = 0;
            for (int t = 0; t < state.Surface.TriangleSlotCount; t++)
            {
                int a = raw[t * 3], b = raw[t * 3 + 1], c = raw[t * 3 + 2];
                if (a < 0 || b < 0 || c < 0 || a >= n || b >= n || c >= n) continue;
                tris.Add(a); tris.Add(b); tris.Add(c);
                vol += Vec3.Dot(rest[a], Vec3.Cross(rest[b], rest[c])) / 6.0;
            }
            vol = Math.Abs(vol);
            Vec3 lo = rest[0], hi = rest[0];
            for (int p = 1; p < n; p++) { lo = Vec3.Min(lo, rest[p]); hi = Vec3.Max(hi, rest[p]); }
            Vec3 ext = hi - lo;
            var inside = new MeshInsideTest { Cell = Math.Max(1e-4f, Math.Max(ext.x, Math.Max(ext.y, ext.z)) / 24f) };
            int[] triArr = tris.ToArray();
            inside.Build(rest, n, triArr, triArr.Length);
            if (!(vol > 0)) vol = ext.x * ext.y * ext.z * 0.1;

            float h = (float)Math.Pow(vol / Math.Max(1000, TargetNodes), 1.0 / 3.0);
            int[] grid = null; bool[] ghost = null; int3 dims = default; float3 origin = default; int count = 0;
            for (int attempt = 0; attempt < 5; attempt++)
            {
                origin = new float3(lo.x, lo.y, lo.z) - 2f * h;
                dims = new int3((int)math.ceil(ext.x / h) + 5, (int)math.ceil(ext.y / h) + 5, (int)math.ceil(ext.z / h) + 5);
                long cells = (long)dims.x * dims.y * dims.z;
                if (cells > 16_000_000) { h *= 1.5f; continue; }
                count = Fill(state, inside, h, origin, dims, out grid, out ghost);
                float ratio = count / (float)Math.Max(1, TargetNodes);
                if (ratio > 0.87f && ratio < 1.15f) break;
                if (attempt < 4) h *= (float)Math.Pow(ratio, 1.0 / 3.0);
            }
            _h = h;
            _nodes = count;

            // Nodes.
            _rest = new NativeArray<float3>(count, Allocator.Persistent);
            _x = new NativeArray<float3>(count, Allocator.Persistent);
            _prev = new NativeArray<float3>(count, Allocator.Persistent);
            _v = new NativeArray<float3>(count, Allocator.Persistent);
            _mass = new NativeArray<float>(count, Allocator.Persistent);
            var nodeCoord = new int3[count];
            int ghosts = 0;
            for (int z = 0, gi = 0; z < dims.z; z++)
                for (int y = 0; y < dims.y; y++)
                    for (int x = 0; x < dims.x; x++, gi++)
                    {
                        int k = grid[gi];
                        if (k < 0) continue;
                        float3 r = origin + new float3(x, y, z) * h;
                        _rest[k] = r; _x[k] = r; _prev[k] = r;
                        _mass[k] = ghost[gi] ? GhostMass : 1f;
                        if (ghost[gi]) ghosts++;
                        nodeCoord[k] = new int3(x, y, z);
                    }
            int Node(int x, int y, int z) => (x < 0 || y < 0 || z < 0 || x >= dims.x || y >= dims.y || z >= dims.z) ? -1 : grid[(z * dims.y + y) * dims.x + x];

            // Regions: 4x4x4 blocks at stride 2.
            var regNodes = new List<int>(count);
            var regRestMean = new List<float3>(); var regMass = new List<float>(); var regInvAqq = new List<float3x3>();
            int3 rd = (dims + 1) / 2;
            var regionAt = new int[rd.x * rd.y * rd.z];
            var block = new int[64];
            for (int rz = 0; rz < rd.z; rz++)
                for (int ry = 0; ry < rd.y; ry++)
                    for (int rx = 0; rx < rd.x; rx++)
                    {
                        regionAt[(rz * rd.y + ry) * rd.x + rx] = -1;
                        float m = 0f; float3 c = 0f; int real = 0;
                        for (int i = 0; i < 4; i++) for (int j = 0; j < 4; j++) for (int k = 0; k < 4; k++)
                                {
                                    int node = Node(2 * rx + i, 2 * ry + j, 2 * rz + k);
                                    block[(i * 4 + j) * 4 + k] = node;
                                    if (node < 0) continue;
                                    m += _mass[node]; c += _mass[node] * _rest[node];
                                    if (_mass[node] >= 1f) real++;
                                }
                        if (m <= 0f || real == 0) continue;
                        c /= m;
                        float3x3 aqq = float3x3.zero;
                        for (int q = 0; q < 64; q++)
                        {
                            int node = block[q];
                            if (node < 0) continue;
                            float3 d = _rest[node] - c;
                            aqq += _mass[node] * Outer(d, d);
                        }
                        // Too flat to fit (fewer than four nodes off one plane): left out, as the paper dissolves them.
                        if (math.abs(math.determinant(aqq)) < 1e-6f * h * h * h * h * h * h * m * m * m) continue;
                        regionAt[(rz * rd.y + ry) * rd.x + rx] = regMass.Count;
                        regNodes.AddRange(block);
                        regRestMean.Add(c); regMass.Add(m); regInvAqq.Add(math.inverse(aqq));
                    }
            _regions = regMass.Count;
            _regNodes = new NativeArray<int>(regNodes.ToArray(), Allocator.Persistent);
            _regRestMean = new NativeArray<float3>(regRestMean.ToArray(), Allocator.Persistent);
            _regMass = new NativeArray<float>(regMass.ToArray(), Allocator.Persistent);
            _regInvAqq = new NativeArray<float3x3>(regInvAqq.ToArray(), Allocator.Persistent);
            _regXMean = new NativeArray<float3>(regRestMean.ToArray(), Allocator.Persistent);
            _regF = new NativeArray<float3x3>(_regions, Allocator.Persistent);
            _regQ = new NativeArray<quaternion>(_regions, Allocator.Persistent);
            for (int r = 0; r < _regions; r++) { _regF[r] = float3x3.identity; _regQ[r] = quaternion.identity; }

            // A node's regions (up to 8) and weights exp(-d^2 / 4 H^2), d from the region's rest centroid.
            _nodeReg = new NativeArray<int>(count * 8, Allocator.Persistent);
            _nodeRegW = new NativeArray<float>(count * 8, Allocator.Persistent);
            int orphans = 0;
            for (int k = 0; k < count; k++)
            {
                int3 c = nodeCoord[k];
                int used = 0;
                for (int ox = 0; ox < 2; ox++) for (int oy = 0; oy < 2; oy++) for (int oz = 0; oz < 2; oz++)
                        {
                            // Region rx covers nodes 2rx..2rx+3: rx in {c/2 - 1, c/2}.
                            int rx = c.x / 2 - ox, ry = c.y / 2 - oy, rz = c.z / 2 - oz;
                            int r = (rx < 0 || ry < 0 || rz < 0 || rx >= rd.x || ry >= rd.y || rz >= rd.z) ? -1 : regionAt[(rz * rd.y + ry) * rd.x + rx];
                            float w = 0f;
                            if (r >= 0) { float d2 = math.distancesq(_rest[k], _regRestMean[r]); w = math.exp(-d2 / (4f * h * h)); }
                            _nodeReg[k * 8 + used] = r; _nodeRegW[k * 8 + used] = r >= 0 ? w : 0f;
                            used++;
                        }
                bool any = false;
                for (int i = 0; i < 8; i++) if (_nodeReg[k * 8 + i] >= 0) any = true;
                if (!any) orphans++;
            }

            // The whole body's rest moments.
            _comp = new NativeArray<float3>(2, Allocator.Persistent);
            _compQ = new NativeArray<quaternion>(1, Allocator.Persistent);
            {
                float m = 0f; float3 c = 0f;
                for (int k = 0; k < count; k++) { m += _mass[k]; c += _mass[k] * _rest[k]; }
                c /= m;
                float3x3 aqq = float3x3.zero;
                for (int k = 0; k < count; k++) { float3 d = _rest[k] - c; aqq += _mass[k] * Outer(d, d); }
                _compMass = m; _compInvAqq = math.inverse(aqq); _comp[0] = c; _comp[1] = c; _compQ[0] = quaternion.identity;
            }

            // State particles: trilinear in their rest cell (corners that exist; the cell's corners were made nodes).
            _embN = new NativeArray<int>(n * 8, Allocator.Persistent);
            _embW = new NativeArray<float>(n * 8, Allocator.Persistent);
            _embInvW2 = new NativeArray<float>(n, Allocator.Persistent);
            var perNode = new int[count + 1];
            int unembedded = 0;
            for (int p = 0; p < n; p++)
            {
                float3 r = new float3(rest[p].x, rest[p].y, rest[p].z);
                float3 f = (r - origin) / h;
                int3 c0 = (int3)math.floor(f);
                float3 t = f - c0;
                float w2 = 0f;
                for (int q = 0; q < 8; q++)
                {
                    int ox = q & 1, oy = (q >> 1) & 1, oz = (q >> 2) & 1;
                    int node = Node(c0.x + ox, c0.y + oy, c0.z + oz);
                    float w = (ox == 1 ? t.x : 1f - t.x) * (oy == 1 ? t.y : 1f - t.y) * (oz == 1 ? t.z : 1f - t.z);
                    if (node < 0) w = 0f;
                    _embN[p * 8 + q] = node; _embW[p * 8 + q] = w;
                    w2 += w * w;
                }
                float wsum = 0f;
                for (int q = 0; q < 8; q++) wsum += _embW[p * 8 + q];
                if (wsum <= 1e-6f) { _embInvW2[p] = 0f; unembedded++; continue; }
                for (int q = 0; q < 8; q++) _embW[p * 8 + q] /= wsum;
                w2 = 0f;
                for (int q = 0; q < 8; q++) { float w = _embW[p * 8 + q]; w2 += w * w; if (w > 0f) perNode[_embN[p * 8 + q] + 1]++; }
                _embInvW2[p] = 1f / w2;
            }
            for (int k = 0; k < count; k++) perNode[k + 1] += perNode[k];
            _nodePtStart = new NativeArray<int>(perNode, Allocator.Persistent);
            _nodePtItems = new NativeArray<int>(Math.Max(1, perNode[count]), Allocator.Persistent);
            var fill = (int[])perNode.Clone();
            for (int p = 0; p < n; p++)
                for (int q = 0; q < 8; q++)
                    if (_embW[p * 8 + q] > 0f) _nodePtItems[fill[_embN[p * 8 + q]]++] = p * 8 + q;

            _dp = new NativeArray<float3>(n, Allocator.Persistent);
            _outPos = new NativeArray<float3>(n, Allocator.Persistent);
            _outVel = new NativeArray<float3>(n, Allocator.Persistent);
            _kin = new NativeArray<float3>(n, Allocator.Persistent);
            _ptPos = new NativeArray<float3>(n, Allocator.Persistent);
            _ptKind = new NativeArray<byte>(n, Allocator.Persistent);
            _attStart = new NativeArray<int>(n + 1, Allocator.Persistent);
            _lastOut = new Vec3[n];

            // The lattice follows where the state is now (a body built moved off its rest pose): each node the mean of
            // its points' displacements, then the step starts from there.
            var lift = new float3[count]; var liftN = new int[count];
            for (int p = 0; p < n; p++)
            {
                Vec3 s = state.Positions[p];
                float3 d = new float3(s.x - rest[p].x, s.y - rest[p].y, s.z - rest[p].z);
                for (int q = 0; q < 8; q++) { int node = _embN[p * 8 + q]; if (node >= 0 && _embW[p * 8 + q] > 0f) { lift[node] += d; liftN[node]++; } }
            }
            float3 meanLift = 0f; int lifted = 0;
            for (int k = 0; k < count; k++) if (liftN[k] > 0) { meanLift += lift[k] / liftN[k]; lifted++; }
            if (lifted > 0) meanLift /= lifted;
            for (int k = 0; k < count; k++) { float3 d = liftN[k] > 0 ? lift[k] / liftN[k] : meanLift; _x[k] = _rest[k] + d; _prev[k] = _x[k]; }
            for (int p = 0; p < n; p++)
            {
                float3 x = 0f;
                for (int q = 0; q < 8; q++) { int node = _embN[p * 8 + q]; if (node >= 0) x += _embW[p * 8 + q] * _x[node]; }
                _lastOut[p] = _embInvW2[p] > 0f ? new Vec3(x.x, x.y, x.z) : state.Positions[p];
            }

            UnityEngine.Debug.Log("[Surgeo] LSM: " + BodyName + ", " + n + " state particles (" + unembedded + " outside the lattice), surface " + (triArr.Length / 3) + " triangles, rest volume " +
                (vol * WorldScale * WorldScale * WorldScale * 1e6).ToString("0.0") + " cm3; lattice spacing " + (h * WorldScale * 1000f).ToString("0.00") + " mm, " + count + " nodes (" + ghosts + " ghosts, " + orphans +
                " in no region), " + _regions + " regions of 4x4x4 at stride 2; built in " + sw.ElapsedMilliseconds + " ms; rest shape " + (RestFromState ? "RestPositions" : "the state now") + " (state now off RestPositions: mean " + (moved / n * WorldScale * 1000).ToString("0.0") + " mm, most " + (movedMost * WorldScale * 1000).ToString("0.0") + " mm; RestPositions edge length off the constraints' rest length: mean " + (restCount > 0 ? restRatio / restCount * 100 : 0).ToString("0.0") + " %). Iterations " + Iterations + ", rounds " + Rounds + ", ae " + AE + ", beta " + Beta + ", ac " + AC + ".");
            GpuBuild();
        }

        /// <summary>Marks the lattice nodes: inside the surface, or a corner of a cell a state particle rests in (a ghost when outside).</summary>
        int Fill(SoftBodyState state, MeshInsideTest inside, float h, float3 origin, int3 dims, out int[] grid, out bool[] ghost)
        {
            int total = dims.x * dims.y * dims.z;
            var isIn = new bool[total];
            Parallel.For(0, dims.z, z =>
            {
                for (int y = 0; y < dims.y; y++)
                    for (int x = 0; x < dims.x; x++)
                    {
                        float3 r = origin + new float3(x, y, z) * h;
                        isIn[(z * dims.y + y) * dims.x + x] = inside.Inside(new Vec3(r.x, r.y, r.z));
                    }
            });
            var need = new bool[total];
            for (int p = 0; p < state.ParticleCount; p++)
            {
                Vec3 rp = state.RestPositions[p];
                int3 c0 = (int3)math.floor((new float3(rp.x, rp.y, rp.z) - origin) / h);
                for (int q = 0; q < 8; q++)
                {
                    int x = c0.x + (q & 1), y = c0.y + ((q >> 1) & 1), z = c0.z + ((q >> 2) & 1);
                    if (x < 0 || y < 0 || z < 0 || x >= dims.x || y >= dims.y || z >= dims.z) continue;
                    need[(z * dims.y + y) * dims.x + x] = true;
                }
            }
            grid = new int[total];
            ghost = new bool[total];
            int count = 0;
            for (int i = 0; i < total; i++)
            {
                if (isIn[i] || need[i]) { grid[i] = count++; ghost[i] = !isIn[i]; }
                else grid[i] = -1;
            }
            return count;
        }

        static float3x3 Outer(float3 a, float3 b) => new float3x3(a * b.x, a * b.y, a * b.z);

        static void Grow<T>(ref NativeArray<T> a, int count) where T : struct
        {
            if (a.IsCreated && a.Length >= Math.Max(1, count)) return;
            if (a.IsCreated) a.Dispose();
            a = new NativeArray<T>(Math.Max(16, count + count / 4), Allocator.Persistent);
        }

        void FreeAll()
        {
            void F<T>(ref NativeArray<T> a) where T : struct { if (a.IsCreated) a.Dispose(); a = default; }
            F(ref _rest); F(ref _x); F(ref _prev); F(ref _v); F(ref _mass); F(ref _nodeReg); F(ref _nodeRegW); F(ref _regNodes);
            F(ref _regRestMean); F(ref _regXMean); F(ref _regInvAqq); F(ref _regF); F(ref _regQ); F(ref _regMass); F(ref _comp); F(ref _compQ);
            F(ref _embN); F(ref _embW); F(ref _embInvW2); F(ref _nodePtStart); F(ref _nodePtItems); F(ref _dp); F(ref _outPos); F(ref _outVel);
            F(ref _kin); F(ref _ptPos); F(ref _ptKind); F(ref _attStart); F(ref _attItems); F(ref _att); F(ref _shapes);
            _nodes = 0; _regions = 0;
        }

        // ------------------------------------------------------------------ jobs

        /// <summary>Writes the time it runs (not Burst compiled: the stopwatch).</summary>
        struct StampJob : IJob
        {
            public NativeArray<long> Out;
            public void Execute() { Out[0] = System.Diagnostics.Stopwatch.GetTimestamp(); }
        }

        [BurstCompile]
        struct PredictJob : IJobParallelFor
        {
            public NativeArray<float3> X, Prev;
            [ReadOnly] public NativeArray<float3> V;
            public float3 GravityH;
            public float H;
            public void Execute(int i)
            {
                Prev[i] = X[i];
                X[i] = X[i] + (V[i] + GravityH) * H;
            }
        }

        /// <summary>One region's best fit (the paper's region update): A = Apq inv(Aqq), R warm started from last time, F = beta A + (1 - beta) R.</summary>
        [BurstCompile]
        struct RegionJob : IJobParallelFor
        {
            [ReadOnly] public NativeArray<float3> X, Rest;
            [ReadOnly] public NativeArray<float> Mass, RegMass;
            [ReadOnly] public NativeArray<int> RegNodes;
            [ReadOnly] public NativeArray<float3> RegRestMean;
            [ReadOnly] public NativeArray<float3x3> RegInvAqq;
            public NativeArray<float3> RegXMean;
            public NativeArray<float3x3> RegF;
            public NativeArray<quaternion> RegQ;
            public float Beta;

            public void Execute(int r)
            {
                int b = r * 64;
                float3 xs = 0f;
                for (int q = 0; q < 64; q++) { int k = RegNodes[b + q]; if (k >= 0) xs += Mass[k] * X[k]; }
                float3 xm = xs / RegMass[r];
                float3 rm = RegRestMean[r];
                float3x3 apq = float3x3.zero;
                for (int q = 0; q < 64; q++)
                {
                    int k = RegNodes[b + q];
                    if (k < 0) continue;
                    float3 dx = Mass[k] * (X[k] - xm), dr = Rest[k] - rm;
                    apq.c0 += dx * dr.x; apq.c1 += dx * dr.y; apq.c2 += dx * dr.z;
                }
                float3x3 a = math.mul(apq, RegInvAqq[r]);
                quaternion qr = ExtractRotation(a, RegQ[r], 5);
                RegQ[r] = qr;
                float3x3 rot = new float3x3(qr);
                RegF[r] = Beta * a + (1f - Beta) * rot;
                RegXMean[r] = xm;
            }
        }

        /// <summary>Rotation of A by the torque iteration (Mueller et al. 2016), warm started.</summary>
        static quaternion ExtractRotation(float3x3 a, quaternion q, int iterations)
        {
            for (int i = 0; i < iterations; i++)
            {
                float3x3 r = new float3x3(q);
                float3 omega = math.cross(r.c0, a.c0) + math.cross(r.c1, a.c1) + math.cross(r.c2, a.c2);
                float denom = math.abs(math.dot(r.c0, a.c0) + math.dot(r.c1, a.c1) + math.dot(r.c2, a.c2)) + 1e-9f;
                omega /= denom;
                float w = math.length(omega);
                if (w < 1e-9f) break;
                q = math.normalize(math.mul(quaternion.AxisAngle(omega / w, w), q));
            }
            return q;
        }

        /// <summary>The whole body's rigid fit (the paper's component transform), one serial pass.</summary>
        [BurstCompile]
        struct ComponentJob : IJob
        {
            [ReadOnly] public NativeArray<float3> X, Rest;
            [ReadOnly] public NativeArray<float> Mass;
            public NativeArray<float3> Comp;
            public NativeArray<quaternion> CompQ;
            public float3x3 InvAqq;
            public int Count;
            public void Execute()
            {
                float m = 0f; float3 xs = 0f;
                for (int k = 0; k < Count; k++) { m += Mass[k]; xs += Mass[k] * X[k]; }
                float3 xm = xs / m, rm = Comp[0];
                float3x3 apq = float3x3.zero;
                for (int k = 0; k < Count; k++)
                {
                    float3 dx = Mass[k] * (X[k] - xm), dr = Rest[k] - rm;
                    apq.c0 += dx * dr.x; apq.c1 += dx * dr.y; apq.c2 += dx * dr.z;
                }
                CompQ[0] = ExtractRotation(math.mul(apq, InvAqq), CompQ[0], 5);
                Comp[1] = xm;
            }
        }

        /// <summary>Each node to the weighted mean of its regions' goals (and the body's rigid goal): the paper's skinning update.</summary>
        [BurstCompile]
        struct GoalJob : IJobParallelFor
        {
            public NativeArray<float3> X;
            [ReadOnly] public NativeArray<float3> Rest;
            [ReadOnly] public NativeArray<int> NodeReg;
            [ReadOnly] public NativeArray<float> NodeRegW;
            [ReadOnly] public NativeArray<float3> RegRestMean, RegXMean;
            [ReadOnly] public NativeArray<float3x3> RegF;
            [ReadOnly] public NativeArray<float3> Comp;
            [ReadOnly] public NativeArray<quaternion> CompQ;
            public float AC, AE;

            public void Execute(int i)
            {
                float3 r = Rest[i];
                float3 goal = 0f; float ws = 0f;
                for (int j = 0; j < 8; j++)
                {
                    int reg = NodeReg[i * 8 + j];
                    if (reg < 0) continue;
                    float w = NodeRegW[i * 8 + j];
                    goal += w * (math.mul(RegF[reg], r - RegRestMean[reg]) + RegXMean[reg]);
                    ws += w;
                }
                if (AC > 0f)
                {
                    goal += AC * (math.mul(CompQ[0], r - Comp[0]) + Comp[1]);
                    ws += AC;
                }
                if (ws <= 0f) return;
                float3 x = X[i];
                X[i] = x + AE * (goal / ws - x);
            }
        }

        /// <summary>
        /// Each state particle at its lattice place takes its holds, the instrument shapes and the static fields (in that
        /// order, collision last); its correction goes to Dp, already divided by its sum of squared weights.
        /// </summary>
        [BurstCompile]
        struct EmbedJob : IJobParallelFor
        {
            [ReadOnly] public NativeArray<float3> X;
            [ReadOnly] public NativeArray<int> EmbN;
            [ReadOnly] public NativeArray<float> EmbW, EmbInvW2;
            [ReadOnly] public NativeArray<byte> Kind;
            [ReadOnly] public NativeArray<float3> Kin;
            public NativeArray<float3> Dp, Pos;
            [ReadOnly] public NativeArray<AttachmentConstraintData> Att;
            [ReadOnly] public NativeArray<int> AttStart, AttItems;
            public float InvH2;
            [ReadOnly] public NativeArray<CollisionShape> Shapes;
            public int ShapeCount;
            public float ContactRadius;
            public bool HasA, HasB, Last;
            [ReadOnly] public NativeArray<float> DistA, BaseA, DistB, BaseB;
            public float3 OriginA, OriginB;
            public int3 DimsA, DimsB;
            public float CellA, CellB, TolA, TolB, MaxStepA, MaxStepB;
            public float4x4 SimToWorld, WorldToSim;

            public void Execute(int p)
            {
                float inv = EmbInvW2[p];
                if (inv <= 0f) { Dp[p] = 0f; return; }
                float3 x = 0f;
                for (int q = 0; q < 8; q++) { int k = EmbN[p * 8 + q]; if (k >= 0) x += EmbW[p * 8 + q] * X[k]; }
                float3 y = x;
                if (Kind[p] == 1) y = Kin[p];
                else
                {
                    for (int a = AttStart[p], e = AttStart[p + 1]; a < e; a++)
                    {
                        AttachmentConstraintData c = Att[AttItems[a]];
                        Vec3 v = new Vec3(y.x, y.y, y.z);
                        float lambda = 0f;
                        if (c.Mode == AttachmentMode.PlaneContact) BurstKernels.SolvePlaneContact(ref v, 1f, c.Target, c.Normal, c.Compliance, c.Weight, InvH2, ref lambda);
                        else if (c.Mode == AttachmentMode.PlaneHold) BurstKernels.SolvePlaneHold(ref v, 1f, c.Target, c.Normal, c.Compliance, c.Weight, InvH2, ref lambda);
                        else BurstKernels.SolveAttachment(ref v, 1f, c.Target, c.Compliance, c.Weight, InvH2, ref lambda, out _);
                        y = new float3(v.x, v.y, v.z);
                    }
                    for (int s = 0; s < ShapeCount; s++)
                    {
                        if (BurstKernels.Penetrates(Shapes[s], new Vec3(y.x, y.y, y.z), ContactRadius, out Vec3 nrm, out float depth))
                            y += new float3(nrm.x, nrm.y, nrm.z) * depth;
                    }
                    if (HasA || HasB)
                    {
                        float3 w = math.transform(SimToWorld, y);
                        bool moved = false;
                        if (HasA && p < BaseA.Length) moved |= Push(DistA, OriginA, DimsA, CellA, -(BaseA[p] + TolA), MaxStepA, ref w);
                        if (HasB && p < BaseB.Length) moved |= Push(DistB, OriginB, DimsB, CellB, -(BaseB[p] + TolB), MaxStepB, ref w);
                        if (moved) y = math.transform(WorldToSim, w);
                    }
                }
                Pos[p] = y;
                Dp[p] = (y - x) * inv;
            }

            static bool Push(in NativeArray<float> dist, float3 origin, int3 dims, float cell, float limit, float maxStep, ref float3 w)
            {
                if (!StaticDistanceField.SampleGradient(dist, origin, dims, cell, w, out float d, out float3 g)) return false;
                if (d >= limit) return false;
                float gl = math.length(g);
                if (gl < 1e-4f) return false;
                w += g / gl * math.min(limit - d, maxStep);
                return true;
            }
        }

        /// <summary>Each node moved by the mean of the corrections of the particles in its cells (Jacobi), weighted by the particle's corner weight.</summary>
        [BurstCompile]
        struct GatherJob : IJobParallelFor
        {
            public NativeArray<float3> X, Prev;
            public bool AlsoPrev;
            [ReadOnly] public NativeArray<float3> Dp;
            [ReadOnly] public NativeArray<int> Start, Items;
            [ReadOnly] public NativeArray<float> EmbW;
            public void Execute(int k)
            {
                float3 sum = 0f; int c = 0;
                for (int i = Start[k], e = Start[k + 1]; i < e; i++)
                {
                    int item = Items[i];
                    float3 d = Dp[item >> 3];
                    if (d.x == 0f && d.y == 0f && d.z == 0f) continue;
                    sum += EmbW[item] * d; c++;
                }
                if (c == 0) return;
                float3 move = sum / c;
                X[k] = X[k] + move;
                if (AlsoPrev) Prev[k] = Prev[k] + move;
            }
        }

        [BurstCompile]
        struct VelocityJob : IJobParallelFor
        {
            [ReadOnly] public NativeArray<float3> X, Prev;
            public NativeArray<float3> V;
            public float InvH, Damp, MaxV;
            public void Execute(int i)
            {
                float3 v = (X[i] - Prev[i]) * InvH * Damp;
                float l2 = math.lengthsq(v);
                if (MaxV > 0f && l2 > MaxV * MaxV) v *= MaxV / math.sqrt(l2);
                V[i] = v;
            }
        }

        [BurstCompile]
        struct OutputJob : IJobParallelFor
        {
            [ReadOnly] public NativeArray<float3> X, V, Kin;
            [ReadOnly] public NativeArray<int> EmbN;
            [ReadOnly] public NativeArray<float> EmbW;
            [ReadOnly] public NativeArray<byte> Kind;
            public NativeArray<float3> Pos, Vel;
            public void Execute(int p)
            {
                float3 x = 0f, v = 0f; float ws = 0f;
                for (int q = 0; q < 8; q++)
                {
                    int k = EmbN[p * 8 + q];
                    if (k < 0) continue;
                    float w = EmbW[p * 8 + q];
                    x += w * X[k]; v += w * V[k]; ws += w;
                }
                if (ws <= 0f || Kind[p] == 1) { Pos[p] = Kin[p]; Vel[p] = 0f; return; }
                Pos[p] = x; Vel[p] = v;
            }
        }
    }
}
