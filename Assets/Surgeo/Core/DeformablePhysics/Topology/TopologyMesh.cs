using System;
using System.Collections.Generic;

namespace Surgeo.Core.Topology
{
    /// <summary>
    /// Hash for packed edge keys. long.GetHashCode xors the two halves, so edges between nearby vertex indices
    /// (the common case in any spatially coherent mesh) all land in a handful of buckets and dictionary
    /// operations degrade to O(n). Multiplying by a large odd constant spreads them properly.
    /// </summary>
    public sealed class EdgeKeyComparer : IEqualityComparer<long>
    {
        public static readonly EdgeKeyComparer Instance = new EdgeKeyComparer();
        public bool Equals(long a, long b) => a == b;
        public int GetHashCode(long key)
        {
            unchecked
            {
                ulong h = (ulong)key * 0x9E3779B97F4A7C15UL;
                return (int)(h >> 32) ^ (int)h;
            }
        }
    }

    /// <summary>
    /// Editable triangle connectivity (the "half edge or equivalent" structure of the framework).
    /// Stores triangle corner indices, per vertex incident triangle lists and an edge map that tolerates
    /// non manifold input (an edge may have any number of incident triangles). Vertex positions live
    /// elsewhere (MeshData or particle arrays); this class only tracks connectivity so cutting can
    /// split triangles, insert vertices and duplicate vertices locally without rebuilding the whole mesh.
    ///
    /// Triangle ids are stable: removed triangles are marked dead and never reused until <see cref="Compact"/>.
    /// </summary>
    public sealed class TopologyMesh
    {
        private int[] _tris;          // 3 ints per triangle, -1 when dead
        private int _triCount;        // number of allocated triangle slots (alive + dead)
        private int _aliveCount;
        private List<int>[] _vertexTris; // incident alive triangles per vertex
        private int _vertexCount;
        private readonly Dictionary<long, EdgeRecord> _edges = new Dictionary<long, EdgeRecord>(EdgeKeyComparer.Instance);

        /// <summary>Incident triangles of an edge. Up to two inline, more spill into a list (non manifold).</summary>
        private sealed class EdgeRecord
        {
            public int T0 = -1, T1 = -1;
            public List<int> Extra;
            public int Count => (T0 >= 0 ? 1 : 0) + (T1 >= 0 ? 1 : 0) + (Extra?.Count ?? 0);
            public void Add(int t)
            {
                if (T0 < 0) T0 = t;
                else if (T1 < 0) T1 = t;
                else (Extra ??= new List<int>(2)).Add(t);
            }
            public bool Remove(int t)
            {
                if (T0 == t) { T0 = T1; T1 = -1; PullFromExtra(); return true; }
                if (T1 == t) { T1 = -1; PullFromExtra(); return true; }
                if (Extra != null && Extra.Remove(t)) return true;
                return false;
            }
            private void PullFromExtra()
            {
                if (Extra != null && Extra.Count > 0)
                {
                    int last = Extra[Extra.Count - 1];
                    Extra.RemoveAt(Extra.Count - 1);
                    if (T0 < 0) T0 = last; else T1 = last;
                }
            }
            public void CopyTo(List<int> result)
            {
                if (T0 >= 0) result.Add(T0);
                if (T1 >= 0) result.Add(T1);
                if (Extra != null) result.AddRange(Extra);
            }
        }

        public int VertexCount => _vertexCount;
        /// <summary>Allocated triangle slots including dead ones. Iterate 0..TriangleSlotCount and test <see cref="IsAlive"/>.</summary>
        public int TriangleSlotCount => _triCount;
        /// <summary>
        /// Backing corner array: 3 ints per slot, -1 for dead slots. Only [0, TriangleSlotCount*3) is meaningful.
        /// Slot ids are stable across edits, so bindings and native copies reference slots, not compact indices.
        /// Read only use; the array object may be replaced when the mesh grows or compacts.
        /// </summary>
        public int[] RawTriangles => _tris;
        public int AliveTriangleCount => _aliveCount;
        public int EdgeCount => _edges.Count;

        public TopologyMesh(int vertexCount, int triangleCapacity = 0)
        {
            _vertexCount = vertexCount;
            _vertexTris = new List<int>[Math.Max(vertexCount, 1)];
            _tris = new int[Math.Max(triangleCapacity, 4) * 3];
        }

        public static TopologyMesh Build(int vertexCount, int[] triangles)
        {
            var tm = new TopologyMesh(vertexCount, triangles.Length / 3 + 16);
            for (int i = 0; i + 2 < triangles.Length; i += 3) tm.AddTriangle(triangles[i], triangles[i + 1], triangles[i + 2]);
            return tm;
        }

        public static TopologyMesh Build(Geometry.MeshData mesh) => Build(mesh.VertexCount, mesh.Triangles);

        public static long EdgeKey(int a, int b)
        {
            return a < b ? ((long)a << 32) | (uint)b : ((long)b << 32) | (uint)a;
        }

        public static void DecodeEdgeKey(long key, out int a, out int b)
        {
            a = (int)(key >> 32);
            b = (int)(key & 0xFFFFFFFF);
        }

        // ---------------------------------------------------------------- vertices

        /// <summary>Adds an isolated vertex and returns its index. The caller appends matching position data.</summary>
        public int AddVertex()
        {
            if (_vertexCount >= _vertexTris.Length)
                Array.Resize(ref _vertexTris, Math.Max(8, _vertexTris.Length * 2));
            return _vertexCount++;
        }

        public IReadOnlyList<int> GetVertexTriangles(int v)
        {
            var l = _vertexTris[v];
            return l ?? (IReadOnlyList<int>)Array.Empty<int>();
        }

        public int VertexValence(int v) => _vertexTris[v]?.Count ?? 0;

        /// <summary>Distinct neighbour vertices connected by an alive triangle edge.</summary>
        public void GetVertexNeighbours(int v, List<int> result)
        {
            result.Clear();
            var l = _vertexTris[v];
            if (l == null) return;
            for (int i = 0; i < l.Count; i++)
            {
                int t = l[i] * 3;
                for (int j = 0; j < 3; j++)
                {
                    int o = _tris[t + j];
                    if (o != v && !result.Contains(o)) result.Add(o);
                }
            }
        }

        // ---------------------------------------------------------------- triangles

        public bool IsAlive(int t) => t >= 0 && t < _triCount && _tris[t * 3] >= 0;

        public void GetTriangle(int t, out int a, out int b, out int c)
        {
            int i = t * 3;
            a = _tris[i]; b = _tris[i + 1]; c = _tris[i + 2];
        }

        public int GetCorner(int t, int corner) => _tris[t * 3 + corner];

        public int AddTriangle(int a, int b, int c)
        {
            if (a == b || b == c || a == c) throw new ArgumentException("Degenerate triangle indices (" + a + "," + b + "," + c + ").");
            if (a >= _vertexCount || b >= _vertexCount || c >= _vertexCount || a < 0 || b < 0 || c < 0)
                throw new ArgumentOutOfRangeException("Triangle index outside vertex range.");
            if ((_triCount + 1) * 3 > _tris.Length) Array.Resize(ref _tris, Math.Max(12, _tris.Length * 2));
            int t = _triCount++;
            int i = t * 3;
            _tris[i] = a; _tris[i + 1] = b; _tris[i + 2] = c;
            _aliveCount++;
            (_vertexTris[a] ??= new List<int>(6)).Add(t);
            (_vertexTris[b] ??= new List<int>(6)).Add(t);
            (_vertexTris[c] ??= new List<int>(6)).Add(t);
            AddEdge(a, b, t); AddEdge(b, c, t); AddEdge(c, a, t);
            return t;
        }

        public void RemoveTriangle(int t)
        {
            if (!IsAlive(t)) return;
            int i = t * 3;
            int a = _tris[i], b = _tris[i + 1], c = _tris[i + 2];
            _vertexTris[a]?.Remove(t);
            _vertexTris[b]?.Remove(t);
            _vertexTris[c]?.Remove(t);
            RemoveEdge(a, b, t); RemoveEdge(b, c, t); RemoveEdge(c, a, t);
            _tris[i] = _tris[i + 1] = _tris[i + 2] = -1;
            _aliveCount--;
        }

        /// <summary>Replaces one corner of a triangle with another vertex (used to peel a triangle off onto a duplicated vertex).</summary>
        public void ReplaceCorner(int t, int oldVertex, int newVertex)
        {
            if (!IsAlive(t) || oldVertex == newVertex) return;
            int i = t * 3;
            int a = _tris[i], b = _tris[i + 1], c = _tris[i + 2];
            if (a != oldVertex && b != oldVertex && c != oldVertex) return;
            RemoveEdge(a, b, t); RemoveEdge(b, c, t); RemoveEdge(c, a, t);
            _vertexTris[oldVertex]?.Remove(t);
            if (a == oldVertex) a = newVertex;
            if (b == oldVertex) b = newVertex;
            if (c == oldVertex) c = newVertex;
            _tris[i] = a; _tris[i + 1] = b; _tris[i + 2] = c;
            (_vertexTris[newVertex] ??= new List<int>(6)).Add(t);
            AddEdge(a, b, t); AddEdge(b, c, t); AddEdge(c, a, t);
        }

        /// <summary>Returns the vertex of triangle t that is not a or b, or -1.</summary>
        public int OppositeVertex(int t, int a, int b)
        {
            int i = t * 3;
            for (int j = 0; j < 3; j++)
            {
                int v = _tris[i + j];
                if (v != a && v != b) return v;
            }
            return -1;
        }

        public bool TriangleHasVertex(int t, int v)
        {
            int i = t * 3;
            return _tris[i] == v || _tris[i + 1] == v || _tris[i + 2] == v;
        }

        // ---------------------------------------------------------------- edges

        private void AddEdge(int a, int b, int t)
        {
            long k = EdgeKey(a, b);
            if (!_edges.TryGetValue(k, out var rec)) { rec = new EdgeRecord(); _edges[k] = rec; }
            rec.Add(t);
        }

        private void RemoveEdge(int a, int b, int t)
        {
            long k = EdgeKey(a, b);
            if (_edges.TryGetValue(k, out var rec))
            {
                rec.Remove(t);
                if (rec.Count == 0) _edges.Remove(k);
            }
        }

        public bool HasEdge(int a, int b) => _edges.ContainsKey(EdgeKey(a, b));

        public int EdgeTriangleCount(int a, int b) => _edges.TryGetValue(EdgeKey(a, b), out var rec) ? rec.Count : 0;

        public void GetEdgeTriangles(int a, int b, List<int> result)
        {
            result.Clear();
            if (_edges.TryGetValue(EdgeKey(a, b), out var rec)) rec.CopyTo(result);
        }

        /// <summary>The triangle across edge (a,b) from triangle t, or -1 when boundary or non manifold.</summary>
        public int AdjacentTriangle(int t, int a, int b)
        {
            if (!_edges.TryGetValue(EdgeKey(a, b), out var rec)) return -1;
            if (rec.Count != 2) return -1;
            return rec.T0 == t ? rec.T1 : (rec.T1 == t ? rec.T0 : -1);
        }

        public bool IsBoundaryEdge(int a, int b) => EdgeTriangleCount(a, b) == 1;
        public bool IsNonManifoldEdge(int a, int b) => EdgeTriangleCount(a, b) > 2;

        public bool IsBoundaryVertex(int v)
        {
            var l = _vertexTris[v];
            if (l == null) return false;
            for (int i = 0; i < l.Count; i++)
            {
                int t = l[i] * 3;
                for (int j = 0; j < 3; j++)
                {
                    int p = _tris[t + j], q = _tris[t + (j + 1) % 3];
                    if ((p == v || q == v) && IsBoundaryEdge(p, q)) return true;
                }
            }
            return false;
        }

        /// <summary>Enumerates all edge keys. Decode with <see cref="DecodeEdgeKey"/>.</summary>
        public IEnumerable<long> EdgeKeys => _edges.Keys;

        public void CountEdgeTypes(out int boundary, out int manifold, out int nonManifold)
        {
            boundary = manifold = nonManifold = 0;
            foreach (var kv in _edges)
            {
                int c = kv.Value.Count;
                if (c == 1) boundary++;
                else if (c == 2) manifold++;
                else nonManifold++;
            }
        }

        /// <summary>Unique undirected edges as index pairs (a,b) flattened.</summary>
        public int[] GetUniqueEdges()
        {
            var arr = new int[_edges.Count * 2];
            int i = 0;
            foreach (var k in _edges.Keys)
            {
                DecodeEdgeKey(k, out int a, out int b);
                arr[i++] = a; arr[i++] = b;
            }
            return arr;
        }

        // ---------------------------------------------------------------- global queries

        /// <summary>
        /// Labels each vertex with a connected component id (through alive triangles). Isolated vertices get -1.
        /// Returns the number of components.
        /// </summary>
        public int ConnectedComponents(int[] vertexLabels)
        {
            if (vertexLabels.Length < _vertexCount) throw new ArgumentException("label array too small");
            for (int i = 0; i < _vertexCount; i++) vertexLabels[i] = -1;
            int comp = 0;
            var stack = new Stack<int>();
            for (int seed = 0; seed < _vertexCount; seed++)
            {
                if (vertexLabels[seed] >= 0) continue;
                if (_vertexTris[seed] == null || _vertexTris[seed].Count == 0) continue;
                vertexLabels[seed] = comp;
                stack.Push(seed);
                while (stack.Count > 0)
                {
                    int v = stack.Pop();
                    var l = _vertexTris[v];
                    if (l == null) continue;
                    for (int i = 0; i < l.Count; i++)
                    {
                        int t = l[i] * 3;
                        for (int j = 0; j < 3; j++)
                        {
                            int o = _tris[t + j];
                            if (vertexLabels[o] < 0) { vertexLabels[o] = comp; stack.Push(o); }
                        }
                    }
                }
                comp++;
            }
            return comp;
        }

        /// <summary>Labels alive triangles with a component id (through shared edges). Dead triangles get -1.</summary>
        public int TriangleComponents(int[] triLabels)
        {
            for (int i = 0; i < _triCount; i++) triLabels[i] = -1;
            int comp = 0;
            var stack = new Stack<int>();
            var tmp = new List<int>(4);
            for (int seed = 0; seed < _triCount; seed++)
            {
                if (!IsAlive(seed) || triLabels[seed] >= 0) continue;
                triLabels[seed] = comp;
                stack.Push(seed);
                while (stack.Count > 0)
                {
                    int t = stack.Pop();
                    GetTriangle(t, out int a, out int b, out int c);
                    for (int e = 0; e < 3; e++)
                    {
                        int p = e == 0 ? a : (e == 1 ? b : c);
                        int q = e == 0 ? b : (e == 1 ? c : a);
                        GetEdgeTriangles(p, q, tmp);
                        for (int i = 0; i < tmp.Count; i++)
                        {
                            int o = tmp[i];
                            if (triLabels[o] < 0) { triLabels[o] = comp; stack.Push(o); }
                        }
                    }
                }
                comp++;
            }
            return comp;
        }

        /// <summary>
        /// Extracts boundary loops as ordered vertex lists. Each loop follows boundary edges. Non manifold
        /// boundary vertices (touched by more than two boundary edges) may split loops; that is acceptable.
        /// </summary>
        public List<List<int>> BoundaryLoops()
        {
            // Directed boundary half edges: for a boundary edge in triangle (a,b,c) with edge (a,b), direction a->b.
            var next = new Dictionary<int, List<int>>();
            var visited = new HashSet<long>(EdgeKeyComparer.Instance);
            var boundaryDirected = new List<(int, int)>();
            for (int t = 0; t < _triCount; t++)
            {
                if (!IsAlive(t)) continue;
                GetTriangle(t, out int a, out int b, out int c);
                if (IsBoundaryEdge(a, b)) boundaryDirected.Add((a, b));
                if (IsBoundaryEdge(b, c)) boundaryDirected.Add((b, c));
                if (IsBoundaryEdge(c, a)) boundaryDirected.Add((c, a));
            }
            foreach (var (a, b) in boundaryDirected)
            {
                if (!next.TryGetValue(a, out var l)) { l = new List<int>(2); next[a] = l; }
                l.Add(b);
            }
            var loops = new List<List<int>>();
            foreach (var (start, first) in boundaryDirected)
            {
                long k = ((long)start << 32) | (uint)first;
                if (visited.Contains(k)) continue;
                var loop = new List<int>();
                int cur = start, nxt = first;
                int guard = 0;
                while (guard++ < _vertexCount * 4)
                {
                    long dk = ((long)cur << 32) | (uint)nxt;
                    if (visited.Contains(dk)) break;
                    visited.Add(dk);
                    loop.Add(cur);
                    if (!next.TryGetValue(nxt, out var outs)) break;
                    int pick = -1;
                    for (int i = 0; i < outs.Count; i++)
                    {
                        long ck = ((long)nxt << 32) | (uint)outs[i];
                        if (!visited.Contains(ck)) { pick = outs[i]; break; }
                    }
                    cur = nxt;
                    if (pick < 0) { if (cur != start) loop.Add(cur); break; }
                    nxt = pick;
                    if (cur == start) break;
                }
                if (loop.Count >= 2) loops.Add(loop);
            }
            return loops;
        }

        /// <summary>
        /// Writes alive triangles to a flat index array. oldToNew maps triangle slot to compact index (-1 for dead).
        /// </summary>
        public int[] ToTriangleArray(out int[] oldToNew)
        {
            oldToNew = new int[_triCount];
            var result = new int[_aliveCount * 3];
            int n = 0;
            for (int t = 0; t < _triCount; t++)
            {
                if (!IsAlive(t)) { oldToNew[t] = -1; continue; }
                oldToNew[t] = n;
                int i = t * 3;
                result[n * 3] = _tris[i]; result[n * 3 + 1] = _tris[i + 1]; result[n * 3 + 2] = _tris[i + 2];
                n++;
            }
            return result;
        }

        public int[] ToTriangleArray() => ToTriangleArray(out _);

        /// <summary>Rebuilds the structure without dead slots. Triangle ids change; use the returned map.</summary>
        public int[] Compact()
        {
            var tris = ToTriangleArray(out int[] map);
            var fresh = Build(_vertexCount, tris);
            _tris = fresh._tris; _triCount = fresh._triCount; _aliveCount = fresh._aliveCount;
            _vertexTris = fresh._vertexTris; _edges.Clear();
            foreach (var kv in fresh._edges) _edges[kv.Key] = kv.Value;
            return map;
        }

        /// <summary>Checks internal consistency (for tests). Returns null when consistent.</summary>
        public string Validate()
        {
            int alive = 0;
            for (int t = 0; t < _triCount; t++)
            {
                if (!IsAlive(t)) continue;
                alive++;
                GetTriangle(t, out int a, out int b, out int c);
                if (a == b || b == c || a == c) return "triangle " + t + " is degenerate";
                if (_vertexTris[a] == null || !_vertexTris[a].Contains(t)) return "vertex " + a + " missing incidence of triangle " + t;
                if (_vertexTris[b] == null || !_vertexTris[b].Contains(t)) return "vertex " + b + " missing incidence of triangle " + t;
                if (_vertexTris[c] == null || !_vertexTris[c].Contains(t)) return "vertex " + c + " missing incidence of triangle " + t;
                var tmp = new List<int>();
                GetEdgeTriangles(a, b, tmp); if (!tmp.Contains(t)) return "edge (" + a + "," + b + ") missing triangle " + t;
                GetEdgeTriangles(b, c, tmp); if (!tmp.Contains(t)) return "edge (" + b + "," + c + ") missing triangle " + t;
                GetEdgeTriangles(c, a, tmp); if (!tmp.Contains(t)) return "edge (" + c + "," + a + ") missing triangle " + t;
            }
            if (alive != _aliveCount) return "alive count mismatch";
            foreach (var kv in _edges)
            {
                var tmp = new List<int>(); kv.Value.CopyTo(tmp);
                DecodeEdgeKey(kv.Key, out int a, out int b);
                for (int i = 0; i < tmp.Count; i++)
                    if (!IsAlive(tmp[i]) || !TriangleHasVertex(tmp[i], a) || !TriangleHasVertex(tmp[i], b))
                        return "edge (" + a + "," + b + ") references bad triangle " + tmp[i];
            }
            return null;
        }
    }
}
