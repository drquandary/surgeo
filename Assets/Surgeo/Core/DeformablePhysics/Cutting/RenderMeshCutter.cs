using System;
using System.Collections.Generic;
using System.Diagnostics;
using Surgeo.Core.Geometry;
using Surgeo.Core.Spatial;
using Surgeo.Core.Topology;

namespace Surgeo.Core.Deformable
{
    /// <summary>
    /// Growable copy of a bound render mesh that cutting edits in place: vertex attributes as dynamic arrays, an editable
    /// topology with stable slot ids (the Unity layer uploads <see cref="RawSlotTriangles"/> or the compact
    /// <see cref="ExportTo"/> result) and the binding entries, one per vertex, that <see cref="RenderMeshBinder.Apply"/>
    /// reads every frame.
    /// </summary>
    public sealed class RenderMeshState
    {
        public string Name = "mesh";
        public readonly DynamicArray<Vec3> Positions = new DynamicArray<Vec3>(1024);
        public readonly DynamicArray<Vec3> Normals = new DynamicArray<Vec3>(1024);
        public readonly DynamicArray<Vec2> UVs = new DynamicArray<Vec2>(1024);
        /// <summary>Submesh id per triangle slot.</summary>
        public readonly DynamicArray<int> TriangleSubMesh = new DynamicArray<int>(2048);
        public TopologyMesh Topology;
        public RenderBindingData Binding;
        public bool HasNormals, HasUVs;
        public int SubMeshCount = 1;
        public int[] MaterialIndices = Array.Empty<int>();
        /// <summary>Increments on every cut.</summary>
        public int Version;

        public int VertexCount => Positions.Count;
        public int[] RawSlotTriangles => Topology.RawTriangles;
        public int TriangleSlotCount => Topology.TriangleSlotCount;

        public static RenderMeshState FromMesh(MeshData mesh, RenderBindingData binding)
        {
            if (mesh == null) throw new ArgumentNullException(nameof(mesh));
            var s = new RenderMeshState { Name = mesh.Name, HasNormals = mesh.HasNormals, HasUVs = mesh.HasUVs };
            s.Positions.AddRange(mesh.Positions);
            if (s.HasNormals) s.Normals.AddRange(mesh.Normals);
            if (s.HasUVs) s.UVs.AddRange(mesh.UVs);
            s.Topology = TopologyMesh.Build(mesh.VertexCount, mesh.Triangles);
            int[] ids = SimulationMeshGeneratorIds(mesh);
            s.TriangleSubMesh.AddRange(ids);
            int maxId = 0;
            for (int i = 0; i < ids.Length; i++) maxId = Math.Max(maxId, ids[i]);
            s.SubMeshCount = Math.Max(1, Math.Max(maxId + 1, mesh.SubMeshCount));
            s.MaterialIndices = new int[s.SubMeshCount];
            for (int k = 0; k < s.SubMeshCount; k++) s.MaterialIndices[k] = mesh.SubMeshes != null && k < mesh.SubMeshes.Length ? mesh.SubMeshes[k].MaterialIndex : k;
            s.Binding = new RenderBindingData();
            var entries = new RenderBindingEntry[mesh.VertexCount];
            if (binding != null && binding.Entries != null)
            {
                Array.Copy(binding.Entries, entries, Math.Min(entries.Length, binding.Entries.Length));
                s.Binding.BindingTets = binding.BindingTets;
            }
            for (int i = binding?.Entries?.Length ?? 0; i < entries.Length; i++) entries[i].Kind = BindingKind.Unbound;
            s.Binding.Entries = entries;
            return s;
        }

        private static int[] SimulationMeshGeneratorIds(MeshData mesh)
        {
            int n = mesh.TriangleCount;
            if (mesh.TriangleSubMeshIds != null && mesh.TriangleSubMeshIds.Length == n) return mesh.TriangleSubMeshIds;
            var ids = new int[n];
            if (mesh.SubMeshes != null)
                for (int s = 0; s < mesh.SubMeshes.Length; s++)
                {
                    var r = mesh.SubMeshes[s];
                    int t0 = Math.Max(0, r.TriangleStart), t1 = Math.Min(n, t0 + r.TriangleCount);
                    for (int t = t0; t < t1; t++) ids[t] = s;
                }
            return ids;
        }

        /// <summary>Adds a vertex with an Unbound entry (rebound by the cutter). Returns its index.</summary>
        public int AddVertex(Vec3 position, Vec3 normal, Vec2 uv)
        {
            int v = Positions.Add(position);
            if (HasNormals) Normals.Add(normal);
            if (HasUVs) UVs.Add(uv);
            while (Topology.VertexCount <= v) Topology.AddVertex();
            if (Binding.Entries.Length <= v) Array.Resize(ref Binding.Entries, Math.Max(v + 1, Binding.Entries.Length * 2));
            Binding.Entries[v] = new RenderBindingEntry { Kind = BindingKind.Unbound, Element = -1, Element2 = -1, Element3 = -1 };
            return v;
        }

        /// <summary>Shrinks the binding entry array to the vertex count (it grows by doubling during a cut).</summary>
        public void TrimBinding()
        {
            if (Binding.Entries.Length != Positions.Count) Array.Resize(ref Binding.Entries, Positions.Count);
        }

        public int DuplicateVertex(int src)
        {
            int v = AddVertex(Positions[src], HasNormals ? Normals[src] : Vec3.Zero, HasUVs ? UVs[src] : Vec2.Zero);
            Binding.Entries[v] = Binding.Entries[src];
            return v;
        }

        /// <summary>Writes the alive triangles compactly (submesh ranges rebuilt); vertex order is unchanged.</summary>
        public void ExportTo(MeshData mesh)
        {
            mesh.Name = Name;
            mesh.Positions = Positions.ToArray();
            mesh.Normals = HasNormals ? Normals.ToArray() : null;
            mesh.UVs = HasUVs ? UVs.ToArray() : null;
            mesh.Triangles = Topology.ToTriangleArray(out int[] slotToCompact);
            var ids = new int[Topology.AliveTriangleCount];
            for (int t = 0; t < slotToCompact.Length; t++)
            {
                int c = slotToCompact[t];
                if (c >= 0) ids[c] = t < TriangleSubMesh.Count ? TriangleSubMesh[t] : 0;
            }
            mesh.TriangleSubMeshIds = ids;
            mesh.RebuildSubMeshesFromIds(SubMeshCount, MaterialIndices);
        }

        public MeshData ToMesh()
        {
            var m = new MeshData();
            ExportTo(m);
            return m;
        }
    }

    /// <summary>
    /// Applies an incision to the high resolution render mesh bound to a simulation surface: the same sweep is cut
    /// through the render topology with the same <see cref="LocalTopologyEditor"/> steps (edge splits with interpolated
    /// attributes, interior splits, vertex duplication with the sideDir rule), then every render vertex within
    /// <see cref="RebindRadiusInSpacings"/> particle spacings of the simulation cut polyline (plus every new vertex) is
    /// rebound to the closest alive simulation triangle on its own side of the cut: candidate slots are the alive slots
    /// near the vertex whose centroid lies on the same side (sign against the sideDir at the closest polyline point;
    /// vertices created by the split know their side from the topology). Runs only when a cut happened; a few
    /// milliseconds on a 5000 triangle mesh.
    /// </summary>
    public sealed class RenderMeshCutter
    {
        public const float RebindRadiusInSpacings = 2f;

        private readonly BladeIntersectionDetector _detector = new BladeIntersectionDetector();
        private readonly List<TriangleCut> _cuts = new List<TriangleCut>(256);
        private readonly CutChainBuilder _chains = new CutChainBuilder();
        private readonly List<CutPathNode> _nodes = new List<CutPathNode>(128);
        private readonly List<int> _path = new List<int>(128);
        private readonly List<Vec3> _sideDirs = new List<Vec3>(128);
        private readonly List<int> _dups = new List<int>(128);
        private readonly List<int> _candidates = new List<int>(64);
        private readonly List<int> _sameSide = new List<int>(64);
        private readonly Dictionary<long, int> _splitVertexByEdge = new Dictionary<long, int>(EdgeKeyComparer.Instance);
        private int[] _vertexSide = new int[0];
        private int[] _slotSide = new int[0];
        private int[] _compactToSlot = new int[0];
        private RenderMeshState _render;
        private LocalTopologyEditor _editor;
        private Func<int, Vec3> _position;
        private Func<int, int> _duplicate;

        /// <summary>Render side result of the last Cut (polyline in render vertices, new vertices as NewParticles).</summary>
        public readonly CutResult LastResult = new CutResult();
        public int LastReboundVertices { get; private set; }
        public double LastDetectMilliseconds { get; private set; }
        public double LastTopologyMilliseconds { get; private set; }
        public double LastRebindMilliseconds { get; private set; }

        /// <summary>
        /// Cuts the render mesh with the sweep and rebinds the vertices near the incision to the (already cut) simulation
        /// state. simResult is the SurfaceCutter result for the same sweep; its polyline and side directions define the
        /// sides for rebinding (the render polyline is used when it is null). Returns true when the render topology changed.
        /// </summary>
        public bool Cut(RenderMeshState render, SoftBodyState state, in BladeSweep sweep, CutSettings settings, CutResult simResult)
        {
            var result = LastResult;
            result.Clear();
            var sw = Stopwatch.StartNew();
            settings ??= new CutSettings();
            if (render == null || state == null) { result.Reason = "no render state"; return false; }
            if (!settings.CutRenderMesh) { result.Reason = "render cutting disabled"; return false; }
            if (sweep.IsDegenerate) { result.Reason = "degenerate sweep"; return false; }
            _render = render;
            _position ??= PositionOf;
            _duplicate ??= Duplicate;
            if (_editor == null || !ReferenceEquals(_editor.Mesh, render.Topology)) _editor = new LocalTopologyEditor(render.Topology, render.TriangleSubMesh);
            _editor.SlotAttributes = render.TriangleSubMesh;

            _cuts.Clear();
            _detector.Find(render.Positions.Items, render.Topology, in sweep, null, _cuts);
            for (int i = _cuts.Count - 1; i >= 0; i--)
                if (_cuts[i].Edge0 >= 0 && _cuts[i].Edge0 == _cuts[i].Edge1) _cuts.RemoveAt(i);
            result.IntersectedTriangles = _cuts.Count;
            if (_cuts.Count == 0) { result.Reason = "the sweep misses the render mesh"; return false; }
            _chains.Build(render.Positions.Items, render.Topology, _cuts, settings.MinEdgeSplitFraction);
            LastDetectMilliseconds = sw.Elapsed.TotalMilliseconds;

            int before = render.VertexCount;
            EnsureVertexSide(render.VertexCount + _cuts.Count * 4);
            for (int i = 0; i < render.VertexCount; i++) _vertexSide[i] = -1;
            for (int c = 0; c < _chains.ChainCount; c++) CutChain(render, c, in sweep, settings, result);
            if (!result.DidCut) { result.Reason ??= "no chain produced a path"; return false; }
            for (int v = before; v < render.VertexCount; v++) result.NewParticles.Add(v);
            LastTopologyMilliseconds = sw.Elapsed.TotalMilliseconds - LastDetectMilliseconds;

            // Rebind around the incision.
            IList<Vec3> polyline = simResult != null && simResult.DidCut && simResult.CutPolyline.Count > 0 ? simResult.CutPolyline : result.CutPolyline;
            IList<Vec3> sideDirs = simResult != null && simResult.DidCut && simResult.CutPolyline.Count > 0 ? simResult.SideDirections : result.SideDirections;
            LastReboundVertices = Rebind(render, state, polyline, sideDirs, RebindRadiusInSpacings * state.ParticleSpacing, before);
            render.TrimBinding();
            render.Version++;
            sw.Stop();
            LastRebindMilliseconds = sw.Elapsed.TotalMilliseconds - LastDetectMilliseconds - LastTopologyMilliseconds;
            result.Milliseconds = sw.Elapsed.TotalMilliseconds;
            return true;
        }

        private Vec3 PositionOf(int v) => _render.Positions[v];
        private int Duplicate(int v)
        {
            int d = _render.DuplicateVertex(v);
            EnsureVertexSide(d + 1);
            _vertexSide[d] = 1;
            _vertexSide[v] = 0;
            return d;
        }

        private void EnsureVertexSide(int n)
        {
            if (_vertexSide.Length >= n) return;
            int old = _vertexSide.Length;
            Array.Resize(ref _vertexSide, Math.Max(n, old * 2));
            for (int i = old; i < _vertexSide.Length; i++) _vertexSide[i] = -1;
        }

        // ------------------------------------------------------------------ topology

        private void CutChain(RenderMeshState render, int chainIndex, in BladeSweep sweep, CutSettings settings, CutResult result)
        {
            bool closed = _chains.Nodes(chainIndex, in sweep, _nodes);
            if (_nodes.Count < 2) return;
            _editor.Clear();
            _splitVertexByEdge.Clear();
            float snapFrac = MathUtil.Clamp(settings.MinEdgeSplitFraction, 0f, 0.49f);
            _path.Clear();
            for (int k = 0; k < _nodes.Count; k++) _path.Add(-1);
            for (int k = 0; k < _nodes.Count; k++)
            {
                if (_nodes[k].Vertex >= 0) _path[k] = _nodes[k].Vertex;
                else if (_nodes[k].IsInterior) _path[k] = RealizeInterior(render, _nodes[k], snapFrac);
            }
            for (int k = 0; k < _nodes.Count; k++) if (_nodes[k].Vertex < 0 && !_nodes[k].IsInterior) _path[k] = RealizeEdge(render, _nodes[k], snapFrac);
            for (int k = _path.Count - 1; k >= 0; k--)
                if (_path[k] < 0 || (k > 0 && _path[k] == _path[k - 1])) _path.RemoveAt(k);
            if (closed && _path.Count > 2 && _path[0] == _path[_path.Count - 1]) _path.RemoveAt(_path.Count - 1);
            KeepLongestConnectedRun(render.Topology, ref closed);
            if (_path.Count < 2) return;

            ComputeSideDirections(render, closed);
            var topo = render.Topology;
            bool splitStart = closed || !settings.KeepCutEndsShared || topo.IsBoundaryVertex(_path[0]);
            bool splitEnd = closed || !settings.KeepCutEndsShared || topo.IsBoundaryVertex(_path[_path.Count - 1]);
            if (closed)
            {
                _path.Add(_path[0]);
                _sideDirs.Add(_sideDirs[0]);
                _editor.SplitVertexAlongPath(_path, _sideDirs, _position, _duplicate, false, false, _dups);
                int d0 = _editor.SplitVertex(_path[0], _path[_path.Count - 2], _path[1], _sideDirs[0], _position, _duplicate);
                _dups[0] = d0;
                _path.RemoveAt(_path.Count - 1);
                _sideDirs.RemoveAt(_sideDirs.Count - 1);
                _dups.RemoveAt(_dups.Count - 1);
            }
            else _editor.SplitVertexAlongPath(_path, _sideDirs, _position, _duplicate, splitStart, splitEnd, _dups);

            result.DidCut = true;
            for (int k = 0; k < _editor.RemovedSlots.Count; k++) result.RemovedTriangleSlots.Add(_editor.RemovedSlots[k]);
            for (int k = 0; k < _editor.AddedSlots.Count; k++) if (topo.IsAlive(_editor.AddedSlots[k])) result.NewTriangleSlots.Add(_editor.AddedSlots[k]);
            var side0 = new CutBoundary(0);
            var side1 = new CutBoundary(1);
            for (int k = 0; k < _path.Count; k++)
            {
                int v = _path[k];
                _vertexSide[v] = 0;
                result.CutPolyline.Add(render.Positions[v]);
                result.SideDirections.Add(_sideDirs[k]);
                result.PathParticles.Add(v);
                side0.Particles.Add(v);
                side1.Particles.Add(_dups[k] >= 0 ? _dups[k] : v);
            }
            result.Boundaries.Add(side0);
            result.Boundaries.Add(side1);
        }

        private int RealizeEdge(RenderMeshState render, CutPathNode node, float snapFrac)
        {
            int a = node.A, b = node.B;
            if (node.T <= snapFrac) return a;
            if (node.T >= 1f - snapFrac) return b;
            long key = TopologyMesh.EdgeKey(a, b);
            if (_splitVertexByEdge.TryGetValue(key, out int existing)) return existing;
            if (!render.Topology.HasEdge(a, b)) return Vec3.DistanceSq(node.P, render.Positions[a]) <= Vec3.DistanceSq(node.P, render.Positions[b]) ? a : b;
            float t = node.T;
            int v = render.AddVertex(Vec3.Lerp(render.Positions[a], render.Positions[b], t),
                render.HasNormals ? Vec3.Lerp(render.Normals[a], render.Normals[b], t).Normalized : Vec3.Zero,
                render.HasUVs ? Vec2.Lerp(render.UVs[a], render.UVs[b], t) : Vec2.Zero);
            EnsureVertexSide(v + 1);
            _splitVertexByEdge[key] = v;
            _editor.SplitEdge(a, b, v);
            return v;
        }

        private int RealizeInterior(RenderMeshState render, CutPathNode node, float snapFrac)
        {
            int slot = LocateSlot(render, node.Slot, node.P);
            if (slot < 0) return -1;
            render.Topology.GetTriangle(slot, out int a, out int b, out int c);
            Vec3 bary = MathUtil.Barycentric(node.P, render.Positions[a], render.Positions[b], render.Positions[c]);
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
                return RealizeEdge(render, en, snapFrac);
            }
            int v = render.AddVertex(render.Positions[a] * bary.x + render.Positions[b] * bary.y + render.Positions[c] * bary.z,
                render.HasNormals ? (render.Normals[a] * bary.x + render.Normals[b] * bary.y + render.Normals[c] * bary.z).Normalized : Vec3.Zero,
                render.HasUVs ? render.UVs[a] * bary.x + render.UVs[b] * bary.y + render.UVs[c] * bary.z : Vec2.Zero);
            EnsureVertexSide(v + 1);
            _editor.SplitTriangleInterior(slot, v);
            return v;
        }

        private int LocateSlot(RenderMeshState render, int originalSlot, Vec3 p)
        {
            var topo = render.Topology;
            if (topo.IsAlive(originalSlot)) return originalSlot;
            int best = -1;
            float bestMin = float.MinValue;
            var added = _editor.AddedSlots;
            for (int k = 0; k < added.Count; k++)
            {
                int t = added[k];
                if (!topo.IsAlive(t)) continue;
                topo.GetTriangle(t, out int a, out int b, out int c);
                Vec3 bary = MathUtil.Barycentric(p, render.Positions[a], render.Positions[b], render.Positions[c]);
                float min = MathF.Min(bary.x, MathF.Min(bary.y, bary.z));
                if (min > bestMin) { bestMin = min; best = t; }
            }
            return bestMin > -0.05f ? best : -1;
        }

        private void KeepLongestConnectedRun(TopologyMesh topo, ref bool closed)
        {
            int n = _path.Count;
            if (n < 2) return;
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
            closed = false;
            _path.RemoveRange(bestStart + bestLen, n - bestStart - bestLen);
            _path.RemoveRange(0, bestStart);
        }

        private void ComputeSideDirections(RenderMeshState render, bool closed)
        {
            _sideDirs.Clear();
            int n = _path.Count;
            var topo = render.Topology;
            for (int i = 0; i < n; i++)
            {
                int v = _path[i];
                int prev = i > 0 ? _path[i - 1] : (closed ? _path[n - 1] : -1);
                int next = i < n - 1 ? _path[i + 1] : (closed ? _path[0] : -1);
                Vec3 pv = render.Positions[v];
                Vec3 tangent = Vec3.Zero;
                if (prev >= 0) tangent += (pv - render.Positions[prev]).Normalized;
                if (next >= 0) tangent += (render.Positions[next] - pv).Normalized;
                Vec3 normal = Vec3.Zero;
                var tris = topo.GetVertexTriangles(v);
                for (int k = 0; k < tris.Count; k++)
                {
                    topo.GetTriangle(tris[k], out int a, out int b, out int c);
                    normal += MathUtil.TriangleNormalRaw(render.Positions[a], render.Positions[b], render.Positions[c]);
                }
                Vec3 side = Vec3.Cross(tangent, normal).Normalized;
                if (side.LengthSq < 0.5f && i > 0) side = _sideDirs[i - 1];
                _sideDirs.Add(side);
            }
        }

        // ------------------------------------------------------------------ rebinding

        /// <summary>
        /// Rebinds every render vertex within radius of the polyline (and every vertex from firstNewVertex on) to the closest
        /// alive simulation slot on its side of the cut. Returns the number of vertices rebound.
        /// </summary>
        public int Rebind(RenderMeshState render, SoftBodyState state, IList<Vec3> polyline, IList<Vec3> sideDirs, float radius, int firstNewVertex)
        {
            if (polyline == null || polyline.Count == 0) return 0;
            int slots = state.Surface.TriangleSlotCount;
            if (_slotSide.Length < slots) _slotSide = new int[Math.Max(slots, _slotSide.Length * 2)];
            int[] raw = state.Surface.RawTriangles;
            Vec3[] particles = state.Positions;
            bool haveDirs = sideDirs != null && sideDirs.Count == polyline.Count;
            // Side of every alive simulation slot, computed once (a polyline scan per candidate was the hot spot).
            for (int t = 0; t < slots; t++)
            {
                int i = t * 3;
                if (raw[i] < 0 || !haveDirs) { _slotSide[t] = -1; continue; }
                Vec3 centroid = (particles[raw[i]] + particles[raw[i + 1]] + particles[raw[i + 2]]) * (1f / 3f);
                int cj = ClosestPolylinePoint(centroid, polyline, out _);
                Vec3 cd = sideDirs[cj];
                _slotSide[t] = cd.LengthSq < 0.5f ? -1 : (Vec3.Dot(centroid - polyline[cj], cd) > 0f ? 1 : 0);
            }
            // Exact closest triangle first (BVH over the alive triangles); a box query on the same BVH serves vertices whose
            // closest triangle lies on the other side of the cut.
            int[] compact = state.Surface.ToTriangleArray(out int[] slotToCompact);
            if (_compactToSlot.Length < compact.Length / 3) _compactToSlot = new int[compact.Length / 3];
            for (int t = 0; t < slotToCompact.Length; t++) if (slotToCompact[t] >= 0) _compactToSlot[slotToCompact[t]] = t;
            var bvh = new TriangleBVH(particles, compact);
            Bounds3 region = Bounds3.Empty;
            for (int i = 0; i < polyline.Count; i++) region.Encapsulate(polyline[i]);
            region.Expand(radius);
            float r2 = radius * radius;
            float query = MathF.Max(1e-5f, state.ParticleSpacing * 0.75f);
            int rebound = 0;
            int n = render.VertexCount;
            var entries = render.Binding.Entries;
            for (int v = 0; v < n; v++)
            {
                Vec3 p = render.Positions[v];
                bool deadSlot = entries[v].Kind == BindingKind.Triangle && (entries[v].Element < 0 || entries[v].Element >= slots || raw[entries[v].Element * 3] < 0);
                bool isNew = v >= firstNewVertex;
                if (!isNew && !deadSlot && !region.Contains(p)) continue;
                int j = ClosestPolylinePoint(p, polyline, out float d2);
                if (!(d2 <= r2 || isNew || deadSlot)) continue;
                if (entries[v].Kind == BindingKind.Unbound && !isNew) continue; // ignored / rigid submesh
                int side = v < _vertexSide.Length ? _vertexSide[v] : -1;
                Vec3 dir = haveDirs ? sideDirs[j] : Vec3.Zero;
                if (side < 0 && dir.LengthSq > 0.5f) side = Vec3.Dot(p - polyline[j], dir) > 0f ? 1 : 0;
                // An existing vertex still bound to an alive triangle on its own side keeps that binding: the triangle
                // did not change, so the barycentric relation is intact and nothing is gained by churning it.
                if (!isNew && !deadSlot && entries[v].Kind == BindingKind.Triangle && (side < 0 || _slotSide[entries[v].Element] < 0 || _slotSide[entries[v].Element] == side)) continue;
                if (!isNew && !deadSlot && entries[v].Kind != BindingKind.Triangle) continue;
                int closest = bvh.ClosestPoint(p, out _, out _);
                if (closest >= 0)
                {
                    int cslot = _compactToSlot[closest];
                    if (side < 0 || _slotSide[cslot] < 0 || _slotSide[cslot] == side)
                    {
                        int ci = cslot * 3;
                        entries[v] = RenderMeshBinder.MakeTriangleEntry(p, cslot, particles[raw[ci]], particles[raw[ci + 1]], particles[raw[ci + 2]]);
                        rebound++;
                        continue;
                    }
                }
                float q = query;
                for (int attempt = 0; attempt < 6; attempt++, q *= 2f)
                {
                    _candidates.Clear();
                    bvh.QueryBox(new Bounds3(p - new Vec3(q), p + new Vec3(q)), _candidates);
                    _sameSide.Clear();
                    for (int k = 0; k < _candidates.Count; k++)
                    {
                        int t = _compactToSlot[_candidates[k]];
                        if (side < 0 || _slotSide[t] < 0 || _slotSide[t] == side) _sameSide.Add(t);
                    }
                    if (_sameSide.Count > 0) break;
                }
                if (_sameSide.Count == 0)
                {
                    if (closest < 0) continue;
                    _sameSide.Add(_compactToSlot[closest]);
                }
                var e = RenderMeshBinder.BindVertex(p, particles, raw, _sameSide, null);
                if (e.Kind == BindingKind.Unbound) continue;
                entries[v] = e;
                rebound++;
            }
            return rebound;
        }

        private static int ClosestPolylinePoint(Vec3 p, IList<Vec3> polyline, out float bestD2)
        {
            int best = 0;
            bestD2 = float.MaxValue;
            for (int i = 0; i < polyline.Count; i++)
            {
                float d = Vec3.DistanceSq(p, polyline[i]);
                if (d < bestD2) { bestD2 = d; best = i; }
            }
            // Distance to the segments, not only the points, for the radius test.
            for (int i = 1; i < polyline.Count; i++)
            {
                Vec3 c = MathUtil.ClosestPointOnSegment(p, polyline[i - 1], polyline[i], out _);
                float d = Vec3.DistanceSq(p, c);
                if (d < bestD2) bestD2 = d;
            }
            return best;
        }
    }
}
