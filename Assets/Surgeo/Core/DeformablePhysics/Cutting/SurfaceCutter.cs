using System;
using System.Collections.Generic;
using System.Diagnostics;
using Surgeo.Core.Spatial;
using Surgeo.Core.Topology;

namespace Surgeo.Core.Deformable
{
    /// <summary>
    /// Cuts the simulation surface of a <see cref="SoftBodyState"/> along a <see cref="BladeSweep"/>:
    ///   1. every alive triangle the swept quad crosses is found (<see cref="BladeIntersectionDetector"/>),
    ///   2. the crossings are chained into polylines by their shared edges (a chain breaks where the sweep crosses an
    ///      existing incision or misses a triangle; every chain of at least one triangle is cut, longest first),
    ///   3. each crossing becomes a vertex: an edge split (or the nearest endpoint when within MinEdgeSplitFraction), an
    ///      interior split for a chain end inside a triangle (or the nearest corner / edge when close),
    ///   4. the path vertices are duplicated (<see cref="LocalTopologyEditor.SplitVertexAlongPath"/>) and every constraint
    ///      touching them moves to the side it belongs to, is copied for a shared end, or is removed when it straddles.
    /// Side rule: at path vertex i the tangent is the direction from path[i-1] to path[i+1] (one sided at the ends), the
    /// normal is the area weighted normal of the fan, sideDir = cross(tangent, normal). Side 1 (the duplicates) is the
    /// arc of the fan whose centroids lie along sideDir; the path is oriented in the blade's direction of travel so
    /// consecutive sweeps label the sides consistently. Chain ends on a boundary edge are split too (the rim opens);
    /// interior ends stay shared unless CutSettings.KeepCutEndsShared is false. A chain end within half a particle
    /// spacing of an existing cut end (a Boundary + CutGenerated particle adjacent to it) extends that incision.
    /// Mass: an edge split takes a quarter of the endpoint masses for the new particle (a quarter of each), a duplicate
    /// takes half of its source, so the total mass never changes.
    /// One instance per body or shared; all scratch is reused, so a cut allocates only for the particles it creates.
    /// </summary>
    public sealed class SurfaceCutter
    {
        /// <summary>A chain end within this many particle spacings of an existing cut end continues that incision.</summary>
        public const float ContinueCutRadiusInSpacings = 0.5f;

        /// <summary>Optional broad phase built by BladeIntersectionDetector.BuildTriangleHash for the current positions. Null scans every slot.</summary>
        public SpatialHash TriangleHash;

        private readonly BladeIntersectionDetector _detector = new BladeIntersectionDetector();
        private readonly List<TriangleCut> _cuts = new List<TriangleCut>(64);
        private readonly CutChainBuilder _chainBuilder = new CutChainBuilder();
        private readonly List<CutPathNode> _nodes = new List<CutPathNode>(64);
        private readonly List<int> _path = new List<int>(64);
        private readonly List<Vec3> _sideDirs = new List<Vec3>(64);
        private readonly List<int> _dups = new List<int>(64);
        private readonly List<int> _neighbours = new List<int>(16);
        private readonly Dictionary<long, int> _splitVertexByEdge = new Dictionary<long, int>(EdgeKeyComparer.Instance);
        private readonly CutConstraintOps _ops = new CutConstraintOps();
        private LocalTopologyEditor _editor;
        private TopologyMesh _editorMesh;
        private SoftBodyState _state;
        private Func<int, int> _duplicate;
        private Func<int, Vec3> _position;

        public bool Cut(SoftBodyState state, in BladeSweep sweep, CutSettings settings, CutResult result)
        {
            result.Clear();
            var sw = Stopwatch.StartNew();
            bool ok = CutInternal(state, in sweep, settings, result);
            sw.Stop();
            result.Milliseconds = sw.Elapsed.TotalMilliseconds;
            return ok;
        }

        private bool CutInternal(SoftBodyState state, in BladeSweep sweep, CutSettings settings, CutResult result)
        {
            if (state == null) { result.Reason = "no state"; return false; }
            settings ??= new CutSettings();
            if (!settings.Enabled) { result.Reason = "cutting disabled"; return false; }
            if (sweep.IsDegenerate) { result.Reason = "degenerate sweep"; return false; }
            if (sweep.Speed < settings.MinSpeed) { result.Reason = "speed " + sweep.Speed.ToString("0.###") + " below MinSpeed " + settings.MinSpeed.ToString("0.###"); return false; }
            if (!settings.ForceAllows(sweep.Force)) { result.Reason = "force " + sweep.Force.ToString("0.###") + " below the cut threshold"; return false; }

            _cuts.Clear();
            _detector.Find(state, in sweep, TriangleHash, _cuts);
            // Segments along one edge (a graze along a corner) are not cuts.
            for (int i = _cuts.Count - 1; i >= 0; i--)
                if (_cuts[i].Edge0 >= 0 && _cuts[i].Edge0 == _cuts[i].Edge1) _cuts.RemoveAt(i);
            result.IntersectedTriangles = _cuts.Count;
            if (_cuts.Count == 0) { result.Reason = "the sweep misses the surface"; return false; }
            if (_cuts.Count > settings.MaxTrianglesPerCut) { result.Reason = _cuts.Count + " triangles exceed MaxTrianglesPerCut " + settings.MaxTrianglesPerCut; return false; }

            Bind(state);
            _chainBuilder.Build(state.Positions, state.Surface, _cuts, settings.MinEdgeSplitFraction);
            if (_chainBuilder.ChainCount == 0) { result.Reason = "no chain"; return false; }

            int before = state.ParticleCount;
            for (int c = 0; c < _chainBuilder.ChainCount; c++) CutChain(state, c, in sweep, settings, result);
            if (!result.DidCut) { result.Reason ??= "no chain produced a path"; return false; }
            for (int p = before; p < state.ParticleCount; p++) result.NewParticles.Add(p);
            state.MarkTopologyChanged();
            state.UpdateBounds();
            result.Reason = null;
            return true;
        }

        private void Bind(SoftBodyState state)
        {
            _state = state;
            if (_editor == null || !ReferenceEquals(_editorMesh, state.Surface))
            {
                _editorMesh = state.Surface;
                _editor = new LocalTopologyEditor(state.Surface, state.SurfaceTriangleSubMesh);
            }
            _editor.SlotAttributes = state.SurfaceTriangleSubMesh;
            _duplicate ??= DuplicateParticle;
            _position ??= PositionOf;
        }

        private Vec3 PositionOf(int p) => _state.Positions[p];

        // ------------------------------------------------------------------ one chain

        private void CutChain(SoftBodyState state, int chainIndex, in BladeSweep sweep, CutSettings settings, CutResult result)
        {
            bool closed = _chainBuilder.Nodes(chainIndex, in sweep, _nodes);
            if (_nodes.Count < 2) return;

            _editor.Clear();
            _splitVertexByEdge.Clear();
            int removedConstraints = 0, addedConstraints = 0;
            float snapFrac = MathUtil.Clamp(settings.MinEdgeSplitFraction, 0f, 0.49f);

            // 1. interior ends first (they use the original slots), then the edge crossings in order.
            _path.Clear();
            for (int k = 0; k < _nodes.Count; k++) _path.Add(-1);
            for (int k = 0; k < _nodes.Count; k++)
            {
                if (_nodes[k].Vertex >= 0) _path[k] = _nodes[k].Vertex;
                else if (_nodes[k].IsInterior) _path[k] = RealizeInteriorNode(state, _nodes[k], snapFrac, ref removedConstraints, ref addedConstraints);
            }
            for (int k = 0; k < _nodes.Count; k++)
            {
                if (_nodes[k].Vertex >= 0 || _nodes[k].IsInterior) continue;
                _path[k] = RealizeEdgeNode(state, _nodes[k], snapFrac, ref removedConstraints, ref addedConstraints);
            }
            // Drop failures and consecutive duplicates.
            for (int k = _path.Count - 1; k >= 0; k--)
            {
                if (_path[k] < 0 || (k > 0 && _path[k] == _path[k - 1])) _path.RemoveAt(k);
            }
            if (closed && _path.Count > 2 && _path[0] == _path[_path.Count - 1]) _path.RemoveAt(_path.Count - 1);
            // Consecutive path vertices must share an edge (snapping can fold the path onto a corner); keep the longest run.
            KeepLongestConnectedRun(state, ref closed);
            if (_path.Count < 2) return;

            // 2. continue an existing incision when the chain ends next to a cut end.
            if (!closed)
            {
                int ext = FindCutEndNear(state, _path[0], _path[1], _nodes[0].P);
                if (ext >= 0) _path.Insert(0, ext);
                int last = _path.Count - 1;
                ext = FindCutEndNear(state, _path[last], _path[last - 1], _nodes[_nodes.Count - 1].P);
                if (ext >= 0) _path.Add(ext);
            }

            // 3. side directions, then the vertex split.
            ComputeSideDirections(state, closed);
            bool splitStart = closed || !settings.KeepCutEndsShared || state.Surface.IsBoundaryVertex(_path[0]);
            bool splitEnd = closed || !settings.KeepCutEndsShared || state.Surface.IsBoundaryVertex(_path[_path.Count - 1]);
            _ops.Begin(state, _editor);
            if (closed)
            {
                // Closed loop: every vertex is interior; run it as the open path [v0 .. vn v0] and reuse v0's duplicate.
                _path.Add(_path[0]);
                _sideDirs.Add(_sideDirs[0]);
                _editor.SplitVertexAlongPath(_path, _sideDirs, _position, _duplicate, false, false, _dups);
                // v0 was skipped as an end: split it now between vn and v1.
                int d0 = _editor.SplitVertex(_path[0], _path[_path.Count - 2], _path[1], _sideDirs[0], _position, _duplicate);
                _dups[0] = d0;
                _dups[_dups.Count - 1] = d0;
                _path.RemoveAt(_path.Count - 1);
                _sideDirs.RemoveAt(_sideDirs.Count - 1);
                _dups.RemoveAt(_dups.Count - 1);
            }
            else
            {
                _editor.SplitVertexAlongPath(_path, _sideDirs, _position, _duplicate, splitStart, splitEnd, _dups);
            }
            for (int k = 0; k < _path.Count; k++)
            {
                int v = _path[k], d = _dups[k];
                state.Flags[v] |= ParticleFlags.Boundary | ParticleFlags.CutGenerated;
                if (d >= 0)
                {
                    state.Flags[d] |= ParticleFlags.Boundary | ParticleFlags.CutGenerated;
                    if (state.InvMass[v] > 0f) { state.InvMass[v] *= 2f; state.InvMass[d] = state.InvMass[v]; }
                    _ops.RegisterSplit(v, d, _sideDirs[k]);
                }
            }
            _ops.RedirectConstraints(settings, ref removedConstraints, ref addedConstraints);

            // 4. report
            result.DidCut = true;
            result.RemovedConstraints += removedConstraints;
            result.AddedConstraints += addedConstraints;
            for (int k = 0; k < _editor.RemovedSlots.Count; k++) result.RemovedTriangleSlots.Add(_editor.RemovedSlots[k]);
            for (int k = 0; k < _editor.AddedSlots.Count; k++) if (state.Surface.IsAlive(_editor.AddedSlots[k])) result.NewTriangleSlots.Add(_editor.AddedSlots[k]);
            var side0 = new CutBoundary(0);
            var side1 = new CutBoundary(1);
            for (int k = 0; k < _path.Count; k++)
            {
                int v = _path[k];
                result.CutPolyline.Add(state.Positions[v]);
                result.SideDirections.Add(_sideDirs[k]);
                result.PathParticles.Add(v);
                side0.Particles.Add(v);
                side1.Particles.Add(_dups[k] >= 0 ? _dups[k] : v);
            }
            side0.ComputeLength(state.Positions);
            side1.ComputeLength(state.Positions);
            result.Boundaries.Add(side0);
            result.Boundaries.Add(side1);
        }

        private void KeepLongestConnectedRun(SoftBodyState state, ref bool closed)
        {
            int n = _path.Count;
            if (n < 2) return;
            var topo = state.Surface;
            int bestStart = 0, bestLen = 1, runStart = 0;
            for (int k = 1; k <= n; k++)
            {
                bool connected = k < n && topo.HasEdge(_path[k - 1], _path[k]);
                if (!connected)
                {
                    int len = k - runStart;
                    if (len > bestLen) { bestLen = len; bestStart = runStart; }
                    runStart = k;
                }
            }
            if (bestLen == n)
            {
                if (closed && !topo.HasEdge(_path[n - 1], _path[0])) closed = false;
                return;
            }
            // A loop with a gap is an open chain.
            closed = false;
            _path.RemoveRange(bestStart + bestLen, n - bestStart - bestLen);
            _path.RemoveRange(0, bestStart);
        }

        // ------------------------------------------------------------------ node realization

        private int RealizeEdgeNode(SoftBodyState state, CutPathNode node, float snapFrac, ref int removed, ref int added)
        {
            int a = node.A, b = node.B;
            if (node.T <= snapFrac) return a;
            if (node.T >= 1f - snapFrac) return b;
            long key = TopologyMesh.EdgeKey(a, b);
            if (_splitVertexByEdge.TryGetValue(key, out int existing)) return existing;
            if (!state.Surface.HasEdge(a, b)) return NearestOf(state, node.P, a, b);
            // The split also creates an edge from v to the opposite corner of every triangle sharing (a, b).
            state.Surface.GetEdgeTriangles(a, b, _neighbours);
            int opposites = _neighbours.Count;
            for (int k = 0; k < opposites; k++) _neighbours[k] = state.Surface.OppositeVertex(_neighbours[k], a, b);
            int v = AddInterpolated(state, a, b, node.T);
            _splitVertexByEdge[key] = v;
            _editor.SplitEdge(a, b, v);
            removed += state.RemoveDistanceConstraintsBetween(a, b);
            state.AddDistanceConstraint(a, v, DistanceConstraintType.Structural);
            state.AddDistanceConstraint(v, b, DistanceConstraintType.Structural);
            added += 2;
            for (int k = 0; k < opposites; k++)
            {
                int c = _neighbours[k];
                if (c < 0 || state.FindDistanceConstraint(v, c) >= 0) continue;
                state.AddDistanceConstraint(v, c, DistanceConstraintType.Structural);
                added++;
            }
            return v;
        }

        private static int NearestOf(SoftBodyState state, Vec3 p, int a, int b)
        {
            return Vec3.DistanceSq(p, state.Positions[a]) <= Vec3.DistanceSq(p, state.Positions[b]) ? a : b;
        }

        private int RealizeInteriorNode(SoftBodyState state, CutPathNode node, float snapFrac, ref int removed, ref int added)
        {
            int slot = LocateSlot(state, node.Slot, node.P);
            if (slot < 0) return -1;
            state.Surface.GetTriangle(slot, out int a, out int b, out int c);
            Vec3 pa = state.Positions[a], pb = state.Positions[b], pc = state.Positions[c];
            Vec3 bary = MathUtil.Barycentric(node.P, pa, pb, pc);
            // Near a corner: reuse it. Near an edge: treat as an edge crossing. Else split the interior.
            if (bary.x >= 1f - snapFrac) return a;
            if (bary.y >= 1f - snapFrac) return b;
            if (bary.z >= 1f - snapFrac) return c;
            float min = MathF.Min(bary.x, MathF.Min(bary.y, bary.z));
            if (min < snapFrac)
            {
                int p, q; float t;
                if (bary.z == min) { p = a; q = b; t = bary.y / MathF.Max(1e-12f, bary.x + bary.y); }
                else if (bary.x == min) { p = b; q = c; t = bary.z / MathF.Max(1e-12f, bary.y + bary.z); }
                else { p = c; q = a; t = bary.x / MathF.Max(1e-12f, bary.z + bary.x); }
                var en = new CutPathNode { P = node.P, Slot = slot };
                if (p < q) { en.A = p; en.B = q; en.T = t; } else { en.A = q; en.B = p; en.T = 1f - t; }
                en.T = MathUtil.Saturate(en.T);
                return RealizeEdgeNode(state, en, snapFrac, ref removed, ref added);
            }
            int v = AddInterpolated(state, a, b, c, bary);
            _editor.SplitTriangleInterior(slot, v);
            state.AddDistanceConstraint(a, v, DistanceConstraintType.Structural);
            state.AddDistanceConstraint(b, v, DistanceConstraintType.Structural);
            state.AddDistanceConstraint(c, v, DistanceConstraintType.Structural);
            added += 3;
            return v;
        }

        /// <summary>The alive slot containing p: the original slot, or the child it was split into.</summary>
        private int LocateSlot(SoftBodyState state, int originalSlot, Vec3 p)
        {
            if (state.Surface.IsAlive(originalSlot)) return originalSlot;
            int best = -1;
            float bestMin = float.MinValue;
            var added = _editor.AddedSlots;
            for (int k = 0; k < added.Count; k++)
            {
                int t = added[k];
                if (!state.Surface.IsAlive(t)) continue;
                state.Surface.GetTriangle(t, out int a, out int b, out int c);
                Vec3 bary = MathUtil.Barycentric(p, state.Positions[a], state.Positions[b], state.Positions[c]);
                float min = MathF.Min(bary.x, MathF.Min(bary.y, bary.z));
                if (min > bestMin) { bestMin = min; best = t; }
            }
            return bestMin > -0.05f ? best : -1;
        }

        private int AddInterpolated(SoftBodyState state, int a, int b, float t)
        {
            float wa = state.InvMass[a], wb = state.InvMass[b];
            float inv = SplitMass(state, a, b, -1, 1f - t, t, 0f);
            int v = state.AddParticle(Vec3.Lerp(state.Positions[a], state.Positions[b], t), Vec3.Lerp(state.PrevPositions[a], state.PrevPositions[b], t),
                Vec3.Lerp(state.Velocities[a], state.Velocities[b], t), Vec3.Lerp(state.RestPositions[a], state.RestPositions[b], t), inv, ParticleFlags.Surface | ParticleFlags.CutGenerated);
            return v;
        }

        private int AddInterpolated(SoftBodyState state, int a, int b, int c, Vec3 w)
        {
            float inv = SplitMass(state, a, b, c, w.x, w.y, w.z);
            Vec3 pos = state.Positions[a] * w.x + state.Positions[b] * w.y + state.Positions[c] * w.z;
            Vec3 prev = state.PrevPositions[a] * w.x + state.PrevPositions[b] * w.y + state.PrevPositions[c] * w.z;
            Vec3 vel = state.Velocities[a] * w.x + state.Velocities[b] * w.y + state.Velocities[c] * w.z;
            Vec3 rest = state.RestPositions[a] * w.x + state.RestPositions[b] * w.y + state.RestPositions[c] * w.z;
            return state.AddParticle(pos, prev, vel, rest, inv, ParticleFlags.Surface | ParticleFlags.CutGenerated);
        }

        /// <summary>
        /// Mass for a particle inserted between free particles: a quarter of their (weighted) mass sum, taken from them in the
        /// same proportion, so the total is conserved. Pinned neighbours (inverse mass 0) give nothing; a particle between only
        /// pinned neighbours is pinned too. Returns the inverse mass.
        /// </summary>
        private static float SplitMass(SoftBodyState state, int a, int b, int c, float wa, float wb, float wc)
        {
            float mass = 0f, weight = 0f;
            if (state.InvMass[a] > 0f) { mass += wa / state.InvMass[a]; weight += wa; }
            if (state.InvMass[b] > 0f) { mass += wb / state.InvMass[b]; weight += wb; }
            if (c >= 0 && state.InvMass[c] > 0f) { mass += wc / state.InvMass[c]; weight += wc; }
            if (weight <= 0f || mass <= 0f) return 0f;
            float taken = 0.25f * mass / weight;
            // Each contributing neighbour gives its share of the new mass.
            float share = taken / weight;
            if (state.InvMass[a] > 0f) state.InvMass[a] = 1f / MathF.Max(MassCalculator.MinMass, 1f / state.InvMass[a] - share * wa);
            if (state.InvMass[b] > 0f) state.InvMass[b] = 1f / MathF.Max(MassCalculator.MinMass, 1f / state.InvMass[b] - share * wb);
            if (c >= 0 && state.InvMass[c] > 0f) state.InvMass[c] = 1f / MathF.Max(MassCalculator.MinMass, 1f / state.InvMass[c] - share * wc);
            return 1f / MathF.Max(MassCalculator.MinMass, taken);
        }

        private int DuplicateParticle(int src) => _state.DuplicateParticle(src);

        /// <summary>A Boundary + CutGenerated neighbour of w (other than the path neighbour) within half a spacing of the chain end, or -1.</summary>
        private int FindCutEndNear(SoftBodyState state, int w, int pathNeighbour, Vec3 endPoint)
        {
            const ParticleFlags mark = ParticleFlags.Boundary | ParticleFlags.CutGenerated;
            if ((state.Flags[w] & ParticleFlags.Boundary) != 0) return -1;
            float radius = ContinueCutRadiusInSpacings * state.ParticleSpacing;
            state.Surface.GetVertexNeighbours(w, _neighbours);
            int best = -1;
            float bestD = radius * radius;
            for (int k = 0; k < _neighbours.Count; k++)
            {
                int x = _neighbours[k];
                if (x == pathNeighbour || (state.Flags[x] & mark) != mark) continue;
                if (!state.Surface.IsBoundaryVertex(x)) continue;
                float d = Vec3.DistanceSq(state.Positions[x], endPoint);
                if (d < bestD) { bestD = d; best = x; }
            }
            return best;
        }

        // ------------------------------------------------------------------ side directions

        private void ComputeSideDirections(SoftBodyState state, bool closed)
        {
            _sideDirs.Clear();
            int n = _path.Count;
            for (int i = 0; i < n; i++)
            {
                int v = _path[i];
                int prev = i > 0 ? _path[i - 1] : (closed ? _path[n - 1] : -1);
                int next = i < n - 1 ? _path[i + 1] : (closed ? _path[0] : -1);
                Vec3 pv = state.Positions[v];
                Vec3 tangent = Vec3.Zero;
                if (prev >= 0) tangent += (pv - state.Positions[prev]).Normalized;
                if (next >= 0) tangent += (state.Positions[next] - pv).Normalized;
                Vec3 normal = Vec3.Zero;
                var tris = state.Surface.GetVertexTriangles(v);
                for (int k = 0; k < tris.Count; k++)
                {
                    state.Surface.GetTriangle(tris[k], out int a, out int b, out int c);
                    normal += MathUtil.TriangleNormalRaw(state.Positions[a], state.Positions[b], state.Positions[c]);
                }
                Vec3 side = Vec3.Cross(tangent, normal).Normalized;
                if (side.LengthSq < 0.5f && i > 0) side = _sideDirs[i - 1];
                _sideDirs.Add(side);
            }
        }
    }

    /// <summary>
    /// Moves, copies or removes the constraints that touch duplicated vertices, keeps structural constraints in sync with the
    /// edges that exist after a split, drops dihedral constraints whose triangles are gone, and regenerates Bend distance
    /// constraints around the edited region. Shared by SurfaceCutter and TearProcessor.
    /// Classification of a particle x against a split vertex v (duplicate d): side 1 when x is a corner of a triangle of d,
    /// side 0 when of a triangle of v, "both" when of both (a shared path end), otherwise by the sign of
    /// dot(position(x) - position(v), sideDir) (interior particles, second ring neighbours).
    /// </summary>
    internal sealed class CutConstraintOps
    {
        private SoftBodyState _state;
        private LocalTopologyEditor _editor;
        private int[] _splitIndex = new int[0];    // particle -> index into the split lists, -1 none, -2 a duplicate
        private readonly List<int> _splitV = new List<int>(32);
        private readonly List<int> _splitD = new List<int>(32);
        private readonly List<Vec3> _splitDir = new List<Vec3>(32);
        private readonly List<int> _affected = new List<int>(128);
        private readonly HashSet<int> _affectedSet = new HashSet<int>();
        private readonly HashSet<long> _edgesDone = new HashSet<long>(EdgeKeyComparer.Instance);
        private readonly List<int> _edgeTris = new List<int>(4);
        private readonly List<DistanceConstraintData> _pendingDistance = new List<DistanceConstraintData>(64);
        private readonly List<VolumeConstraintData> _pendingVolume = new List<VolumeConstraintData>(16);
        private readonly int[] _members = new int[4];
        private const int SideBoth = 2, SideNone = 3;

        public void Begin(SoftBodyState state, LocalTopologyEditor editor)
        {
            Reset();
            _state = state;
            _editor = editor;
            _affected.Clear(); _affectedSet.Clear();
            EnsureSplitIndex(state.ParticleCapacity);
            // Corners of removed slots are gone from the raw array; the added slots hold the same vertices.
            var raw = state.Surface.RawTriangles;
            var added = editor.AddedSlots;
            for (int k = 0; k < added.Count; k++)
            {
                int t = added[k];
                if (!state.Surface.IsAlive(t)) continue;
                for (int j = 0; j < 3; j++) Affect(raw[t * 3 + j]);
            }
        }

        private void EnsureSplitIndex(int capacity)
        {
            if (_splitIndex.Length >= capacity) return;
            int old = _splitIndex.Length;
            Array.Resize(ref _splitIndex, capacity + 64);
            for (int i = old; i < _splitIndex.Length; i++) _splitIndex[i] = -1;
        }

        private void Affect(int p)
        {
            if (p < 0 || !_affectedSet.Add(p)) return;
            _affected.Add(p);
        }

        private void AffectTrianglesOf(int v)
        {
            var tris = _state.Surface.GetVertexTriangles(v);
            var raw = _state.Surface.RawTriangles;
            for (int k = 0; k < tris.Count; k++)
            {
                int i = tris[k] * 3;
                Affect(raw[i]); Affect(raw[i + 1]); Affect(raw[i + 2]);
            }
        }

        /// <summary>Registers a duplicated vertex (after the topology re pointed the side 1 triangles to dup).</summary>
        public void RegisterSplit(int v, int dup, Vec3 sideDir)
        {
            EnsureSplitIndex(_state.ParticleCapacity);
            _splitIndex[v] = _splitV.Count;
            _splitIndex[dup] = -2;
            _splitV.Add(v); _splitD.Add(dup); _splitDir.Add(sideDir);
            Affect(v); Affect(dup);
            AffectTrianglesOf(v);
            AffectTrianglesOf(dup);
        }

        private int SideOf(int x, int k)
        {
            int v = _splitV[k], d = _splitD[k];
            bool in1 = InTriangles(x, d), in0 = InTriangles(x, v);
            if (in0 && in1) return SideBoth;
            if (in1) return 1;
            if (in0) return 0;
            return SideNone;
        }

        private bool InTriangles(int x, int v)
        {
            var tris = _state.Surface.GetVertexTriangles(v);
            for (int i = 0; i < tris.Count; i++) if (_state.Surface.TriangleHasVertex(tris[i], x)) return true;
            return false;
        }

        private int GeometricSide(int x, int k)
        {
            Vec3 d = _state.Positions[x] - _state.Positions[_splitV[k]];
            return Vec3.Dot(d, _splitDir[k]) > 0f ? 1 : 0;
        }

        /// <summary>Decides one constraint over its members: 0 keep, 1 re point, 2 keep and copy, -1 remove, 3 untouched.</summary>
        private int Decide(int count, out int firstSplit)
        {
            firstSplit = -1;
            int splits = 0;
            for (int i = 0; i < count; i++)
            {
                int p = _members[i];
                if (p >= 0 && p < _splitIndex.Length && _splitIndex[p] >= 0) { if (firstSplit < 0) firstSplit = _splitIndex[p]; splits++; }
            }
            if (splits == 0) return 3;
            if (splits == count) return 0;          // only split vertices: handled by the edge sync
            int c0 = 0, c1 = 0, cb = 0;
            for (int i = 0; i < count; i++)
            {
                int p = _members[i];
                if (p >= 0 && p < _splitIndex.Length && _splitIndex[p] >= 0) continue;
                int s = SideOf(p, firstSplit);
                if (s == SideNone) s = GeometricSide(p, firstSplit);
                if (s == 0) c0++; else if (s == 1) c1++; else cb++;
            }
            if (c0 > 0 && c1 > 0) return -1;
            if (c1 == 0 && cb == 0) return 0;
            if (c0 == 0 && cb == 0) return 1;
            if (c0 == 0 && c1 == 0) return 2;
            return c1 > 0 ? 1 : 0;
        }

        private int Repointed(int p) => p >= 0 && p < _splitIndex.Length && _splitIndex[p] >= 0 ? _splitD[_splitIndex[p]] : p;

        public void RedirectConstraints(CutSettings settings, ref int removed, ref int added)
        {
            if (_splitV.Count == 0 && _affected.Count == 0) return;
            var state = _state;
            var topo = state.Surface;
            _pendingDistance.Clear();
            _pendingVolume.Clear();
            bool distanceBending = settings.Bending == BendingMode.Distance || HasBendType(state);

            // ---- distance constraints
            var dist = state.Distance;
            for (int i = dist.Count - 1; i >= 0; i--)
            {
                ref var c = ref dist.Items[i];
                bool aSplit = IsSplit(c.A), bSplit = IsSplit(c.B);
                if (!aSplit && !bSplit) continue;
                if (c.Type == DistanceConstraintType.Bend && distanceBending) continue; // regenerated below
                if (aSplit && bSplit)
                {
                    if (c.Type == DistanceConstraintType.Structural)
                    {
                        // Keep the constraint on every combination of originals and duplicates that is an edge now.
                        int a = c.A, b = c.B, da = Repointed(a), db = Repointed(b);
                        float rest = c.RestLength; float comp = c.Compliance;
                        if (topo.HasEdge(da, b)) { _pendingDistance.Add(new DistanceConstraintData(da, b, rest, comp, c.Type)); added++; }
                        if (topo.HasEdge(a, db)) { _pendingDistance.Add(new DistanceConstraintData(a, db, rest, comp, c.Type)); added++; }
                        if (topo.HasEdge(da, db)) { _pendingDistance.Add(new DistanceConstraintData(da, db, rest, comp, c.Type)); added++; }
                        if (!topo.HasEdge(a, b)) { dist.RemoveAtSwapBack(i); removed++; }
                    }
                    continue;
                }
                _members[0] = c.A; _members[1] = c.B;
                int decision = Decide(2, out _);
                if (decision == 3 || decision == 0) continue;
                if (decision == -1) { dist.RemoveAtSwapBack(i); removed++; continue; }
                if (decision == 1) { c.A = Repointed(c.A); c.B = Repointed(c.B); continue; }
                _pendingDistance.Add(new DistanceConstraintData(Repointed(c.A), Repointed(c.B), c.RestLength, c.Compliance, c.Type));
                added++;
            }
            for (int i = 0; i < _pendingDistance.Count; i++) dist.Add(_pendingDistance[i]);

            // ---- tetrahedra
            var vol = state.Volume;
            for (int i = vol.Count - 1; i >= 0; i--)
            {
                ref var c = ref vol.Items[i];
                _members[0] = c.A; _members[1] = c.B; _members[2] = c.C; _members[3] = c.D;
                int decision = Decide(4, out _);
                if (decision == 3 || decision == 0) continue;
                if (decision == -1) { vol.RemoveAtSwapBack(i); removed++; continue; }
                if (decision == 1) { c.A = Repointed(c.A); c.B = Repointed(c.B); c.C = Repointed(c.C); c.D = Repointed(c.D); continue; }
                _pendingVolume.Add(new VolumeConstraintData(Repointed(c.A), Repointed(c.B), Repointed(c.C), Repointed(c.D), c.RestVolume, c.Compliance));
                added++;
            }
            for (int i = 0; i < _pendingVolume.Count; i++) vol.Add(_pendingVolume[i]);

            // ---- dihedral bending: keep only constraints whose two triangles still exist.
            var bend = state.Bending;
            for (int i = bend.Count - 1; i >= 0; i--)
            {
                ref var c = ref bend.Items[i];
                if (!IsAffected(c.A) && !IsAffected(c.B) && !IsAffected(c.C) && !IsAffected(c.D)) continue;
                if (_editor.HasTriangle(c.A, c.B, c.C) && _editor.HasTriangle(c.B, c.A, c.D)) continue;
                bend.RemoveAtSwapBack(i);
                removed++;
            }

            // ---- Bend distance constraints: regenerate around the affected vertices.
            if (distanceBending)
            {
                int before = dist.Count;
                dist.RemoveAll(c => c.Type == DistanceConstraintType.Bend && (IsAffected(c.A) || IsAffected(c.B)));
                removed += before - dist.Count;
                _edgesDone.Clear();
                float compliance = state.Material.BendingCompliance;
                for (int k = 0; k < _affected.Count; k++)
                {
                    int v = _affected[k];
                    var tris = topo.GetVertexTriangles(v);
                    for (int i = 0; i < tris.Count; i++)
                    {
                        topo.GetTriangle(tris[i], out int a, out int b, out int c);
                        added += RegenerateBend(a, b, compliance);
                        added += RegenerateBend(b, c, compliance);
                        added += RegenerateBend(c, a, compliance);
                    }
                }
            }
            state.ConstraintVersion++;
        }

        private int RegenerateBend(int a, int b, float compliance)
        {
            long key = TopologyMesh.EdgeKey(a, b);
            if (!_edgesDone.Add(key)) return 0;
            var topo = _state.Surface;
            topo.GetEdgeTriangles(a, b, _edgeTris);
            if (_edgeTris.Count != 2) return 0;
            int c = topo.OppositeVertex(_edgeTris[0], a, b);
            int d = topo.OppositeVertex(_edgeTris[1], a, b);
            if (c < 0 || d < 0 || c == d) return 0;
            if (!IsAffected(c) && !IsAffected(d)) return 0;
            float rest = Vec3.Distance(_state.RestPositions[c], _state.RestPositions[d]);
            _state.Distance.Add(new DistanceConstraintData(c, d, rest, _state.ComplianceForDistance(DistanceConstraintType.Bend, rest), DistanceConstraintType.Bend));
            return 1;
        }

        private bool IsSplit(int p) => p >= 0 && p < _splitIndex.Length && _splitIndex[p] >= 0;
        private bool IsAffected(int p) => _affectedSet.Contains(p);

        private static bool HasBendType(SoftBodyState state)
        {
            var dist = state.Distance;
            for (int i = 0; i < dist.Count; i++) if (dist.Items[i].Type == DistanceConstraintType.Bend) return true;
            return false;
        }

        /// <summary>Resets the split index entries used so far (call before reuse).</summary>
        public void Reset()
        {
            for (int k = 0; k < _splitV.Count; k++) { _splitIndex[_splitV[k]] = -1; _splitIndex[_splitD[k]] = -1; }
            _splitV.Clear(); _splitD.Clear(); _splitDir.Clear();
        }
    }
}
