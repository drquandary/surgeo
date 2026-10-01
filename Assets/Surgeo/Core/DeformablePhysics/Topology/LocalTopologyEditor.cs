using System;
using System.Collections.Generic;

namespace Surgeo.Core.Topology
{
    /// <summary>
    /// Local edits on a <see cref="TopologyMesh"/> used by cutting and tearing, for the simulation surface (vertices are
    /// particles) and for render meshes alike: split an edge in every triangle that shares it, insert a vertex inside a
    /// triangle, and duplicate the vertices along a path so the triangles on one side re point to the copies. The editor
    /// only touches connectivity; the caller allocates vertices (particles, render vertices) through callbacks and keeps
    /// the per slot attribute array (<see cref="SlotAttributes"/>, for example submesh ids) in sync automatically.
    /// Every operation keeps TopologyMesh.Validate() null and records the slots it removed and added.
    /// </summary>
    public sealed class LocalTopologyEditor
    {
        public TopologyMesh Mesh { get; }
        /// <summary>Per slot attribute (submesh id) copied from the parent slot to every child slot. May be null.</summary>
        public DynamicArray<int> SlotAttributes;
        /// <summary>Called as (parentSlot, childSlot) for every triangle created by a split, after the attribute copy.</summary>
        public Action<int, int> OnSlotDerived;
        public readonly List<int> RemovedSlots = new List<int>(64);
        public readonly List<int> AddedSlots = new List<int>(128);
        /// <summary>Triangles assigned to side 1 by the last vertex split (re pointed to the duplicate).</summary>
        public readonly List<int> LastSide1Triangles = new List<int>(16);

        private readonly List<int> _edgeTris = new List<int>(4);
        private readonly List<int> _fan = new List<int>(16);
        private readonly List<int> _arc = new List<int>(16);
        private readonly List<int> _tmp = new List<int>(4);

        public LocalTopologyEditor(TopologyMesh mesh, DynamicArray<int> slotAttributes = null)
        {
            Mesh = mesh ?? throw new ArgumentNullException(nameof(mesh));
            SlotAttributes = slotAttributes;
        }

        public void Clear()
        {
            RemovedSlots.Clear();
            AddedSlots.Clear();
            LastSide1Triangles.Clear();
        }

        // ------------------------------------------------------------------ edge split

        /// <summary>Inserts a new vertex (allocated by the callback) on edge (a, b) at parameter t (informational) in every triangle sharing it. Returns the vertex.</summary>
        public int SplitEdge(int a, int b, float t, Func<int> allocateVertex)
        {
            int v = allocateVertex();
            SplitEdge(a, b, v);
            return v;
        }

        /// <summary>
        /// Inserts vertex v on edge (a, b): every triangle (a, b, c) (in either traversal direction) becomes (a, v, c) and
        /// (v, b, c) with the same winding. Works for boundary (1 triangle), manifold (2) and non manifold (n) edges.
        /// Returns the number of triangles split (0 when the edge does not exist).
        /// </summary>
        public int SplitEdge(int a, int b, int v)
        {
            if (v == a || v == b) return 0;
            Mesh.GetEdgeTriangles(a, b, _edgeTris);
            int n = _edgeTris.Count;
            for (int k = 0; k < n; k++)
            {
                int t = _edgeTris[k];
                Mesh.GetTriangle(t, out int p, out int q, out int r);
                int c = Mesh.OppositeVertex(t, a, b);
                if (c < 0) continue;
                bool forward = (p == a && q == b) || (q == a && r == b) || (r == a && p == b);
                int attr = SlotAttributes != null && t < SlotAttributes.Count ? SlotAttributes[t] : 0;
                Mesh.RemoveTriangle(t);
                RemovedSlots.Add(t);
                int t0 = forward ? Mesh.AddTriangle(a, v, c) : Mesh.AddTriangle(b, v, c);
                int t1 = forward ? Mesh.AddTriangle(v, b, c) : Mesh.AddTriangle(v, a, c);
                Derived(t, t0, attr);
                Derived(t, t1, attr);
            }
            return n;
        }

        // ------------------------------------------------------------------ interior split

        public int SplitTriangleInterior(int slot, Func<int> allocateVertex)
        {
            int v = allocateVertex();
            SplitTriangleInterior(slot, v);
            return v;
        }

        /// <summary>Replaces triangle (a, b, c) by (a, b, v), (b, c, v) and (c, a, v). Returns false when the slot is dead.</summary>
        public bool SplitTriangleInterior(int slot, int v)
        {
            if (!Mesh.IsAlive(slot)) return false;
            Mesh.GetTriangle(slot, out int a, out int b, out int c);
            if (v == a || v == b || v == c) return false;
            int attr = SlotAttributes != null && slot < SlotAttributes.Count ? SlotAttributes[slot] : 0;
            Mesh.RemoveTriangle(slot);
            RemovedSlots.Add(slot);
            Derived(slot, Mesh.AddTriangle(a, b, v), attr);
            Derived(slot, Mesh.AddTriangle(b, c, v), attr);
            Derived(slot, Mesh.AddTriangle(c, a, v), attr);
            return true;
        }

        private void Derived(int parent, int child, int attr)
        {
            AddedSlots.Add(child);
            if (SlotAttributes != null)
            {
                while (SlotAttributes.Count <= child) SlotAttributes.Add(0);
                SlotAttributes[child] = attr;
            }
            OnSlotDerived?.Invoke(parent, child);
        }

        // ------------------------------------------------------------------ fan walks

        /// <summary>
        /// Walks the fan of v starting at triangle start, leaving it across the edge of v that is not (v, awayFrom), and
        /// continues across manifold edges until reaching edge (v, stopAt), a boundary or non manifold edge, or a triangle
        /// already visited. Appends the visited triangles to arc. Returns true when the walk ended at (v, stopAt).
        /// </summary>
        public bool WalkFan(int v, int start, int awayFrom, int stopAt, List<int> arc)
        {
            int t = start, from = awayFrom;
            int guard = Mesh.VertexValence(v) + 2;
            while (guard-- > 0)
            {
                if (arc.Contains(t)) return false;
                arc.Add(t);
                Mesh.GetTriangle(t, out int a, out int b, out int c);
                // The two other corners of t; leave across the one we did not enter through.
                int o1, o2;
                if (a == v) { o1 = b; o2 = c; }
                else if (b == v) { o1 = a; o2 = c; }
                else { o1 = a; o2 = b; }
                int exit = o1 == from ? o2 : o1;
                if (exit == stopAt) return true;
                int next = Mesh.AdjacentTriangle(t, v, exit);
                if (next < 0) return false;
                from = exit;
                t = next;
            }
            return false;
        }

        // ------------------------------------------------------------------ vertex splits

        /// <summary>
        /// Duplicates the interior vertices of a path (and the ends when asked) so the triangles on side 1 of the path use
        /// the copies. For each vertex the incident triangles are partitioned topologically: the fan is walked from one
        /// triangle of the outgoing path edge away from it until the incoming path edge (or a boundary) is reached; those
        /// triangles form one arc and the remaining ones the other. Which arc is side 1 is decided by sideDirs: the arc
        /// whose centroids lie farther along sideDirs[i] (the cut side direction, cross(tangent, normal)) is side 1. When
        /// the fan cannot be split topologically (a closed fan around a path end that is split anyway) the triangles are
        /// classified by the sign of dot(centroid - vertex, sideDir) instead.
        /// duplicates receives one entry per path vertex: the duplicate or -1 when the vertex was not split.
        /// </summary>
        public void SplitVertexAlongPath(IList<int> path, IList<Vec3> sideDirs, Func<int, Vec3> position, Func<int, int> duplicateVertex,
            bool splitStart, bool splitEnd, List<int> duplicates)
        {
            duplicates.Clear();
            int n = path.Count;
            for (int i = 0; i < n; i++) duplicates.Add(-1);
            if (n == 0) return;
            for (int i = 0; i < n; i++)
            {
                int v = path[i];
                int prev = i > 0 ? path[i - 1] : -1;
                int next = i < n - 1 ? path[i + 1] : -1;
                bool isEnd = prev < 0 || next < 0;
                if (isEnd && !((prev < 0 && splitStart) || (next < 0 && splitEnd))) continue;
                if (prev < 0 && next < 0) continue;
                Vec3 sideDir = sideDirs != null && i < sideDirs.Count ? sideDirs[i] : Vec3.Zero;
                int dup = SplitVertex(v, prev, next, sideDir, position, duplicateVertex);
                duplicates[i] = dup;
            }
        }

        /// <summary>
        /// Splits one vertex between path neighbours prev and next (either may be -1 for a path end). Returns the duplicate
        /// or -1 when nothing was split (non manifold fan, or nothing on side 1).
        /// </summary>
        public int SplitVertex(int v, int prev, int next, Vec3 sideDir, Func<int, Vec3> position, Func<int, int> duplicateVertex)
        {
            LastSide1Triangles.Clear();
            _fan.Clear();
            var incident = Mesh.GetVertexTriangles(v);
            for (int k = 0; k < incident.Count; k++) _fan.Add(incident[k]);
            if (_fan.Count < 2) return -1;
            int startEdge = next >= 0 ? next : prev;
            int stopEdge = next >= 0 ? prev : -1;
            Mesh.GetEdgeTriangles(v, startEdge, _edgeTris);
            if (_edgeTris.Count == 0 || _edgeTris.Count > 2) return -1;
            _arc.Clear();
            WalkFan(v, _edgeTris[0], startEdge, stopEdge, _arc);
            // The walk ended at the other path edge or at a boundary: the arc is one side, the rest the other. When it
            // went all the way round (closed fan, single path edge) the fan cannot be split by walking; use the side test.
            bool topological = _arc.Count < _fan.Count;
            Vec3 pv = position(v);
            if (topological)
            {
                // Side 1 is the arc lying along sideDir (when known), else the remainder.
                float arcScore = 0f, restScore = 0f;
                int restCount = 0;
                for (int k = 0; k < _fan.Count; k++)
                {
                    int t = _fan[k];
                    float s = sideDir.LengthSq > 0.5f ? Vec3.Dot(Centroid(t, position) - pv, sideDir) : 0f;
                    if (_arc.Contains(t)) arcScore += s; else { restScore += s; restCount++; }
                }
                if (restCount == 0) return -1;
                bool arcIsSide1 = sideDir.LengthSq > 0.5f ? arcScore / _arc.Count > restScore / restCount : false;
                for (int k = 0; k < _fan.Count; k++)
                {
                    int t = _fan[k];
                    bool inArc = _arc.Contains(t);
                    if (inArc == arcIsSide1) LastSide1Triangles.Add(t);
                }
            }
            else
            {
                if (sideDir.LengthSq < 0.5f) return -1;
                for (int k = 0; k < _fan.Count; k++)
                {
                    int t = _fan[k];
                    if (Vec3.Dot(Centroid(t, position) - pv, sideDir) > 0f) LastSide1Triangles.Add(t);
                }
                if (LastSide1Triangles.Count == 0 || LastSide1Triangles.Count == _fan.Count) { LastSide1Triangles.Clear(); return -1; }
            }
            int dup = duplicateVertex(v);
            for (int k = 0; k < LastSide1Triangles.Count; k++) Mesh.ReplaceCorner(LastSide1Triangles[k], v, dup);
            return dup;
        }

        /// <summary>
        /// Tearing helper: opens vertex v along edge (v, other). The fan is walked from the first triangle of the edge away
        /// from it until a boundary; the remaining triangles (the other side of the edge, including the second triangle of
        /// (v, other)) move to the duplicate. Requires an open fan (v is a boundary vertex) and a two triangle edge; returns
        /// the duplicate or -1.
        /// </summary>
        public int SplitOpenFanAtEdge(int v, int other, Func<int, int> duplicateVertex)
        {
            LastSide1Triangles.Clear();
            Mesh.GetEdgeTriangles(v, other, _edgeTris);
            // One triangle is fine: the other endpoint was split first and took the second triangle with its duplicate.
            if (_edgeTris.Count < 1 || _edgeTris.Count > 2) return -1;
            _arc.Clear();
            WalkFan(v, _edgeTris[0], other, -1, _arc);
            var incident = Mesh.GetVertexTriangles(v);
            if (_arc.Count >= incident.Count) return -1;
            for (int k = 0; k < incident.Count; k++) if (!_arc.Contains(incident[k])) LastSide1Triangles.Add(incident[k]);
            if (LastSide1Triangles.Count == 0) return -1;
            int dup = duplicateVertex(v);
            for (int k = 0; k < LastSide1Triangles.Count; k++) Mesh.ReplaceCorner(LastSide1Triangles[k], v, dup);
            return dup;
        }

        /// <summary>Tearing helper for a closed fan: peels the single triangle t off v onto a duplicate. Returns the duplicate.</summary>
        public int PeelTriangle(int v, int t, Func<int, int> duplicateVertex)
        {
            LastSide1Triangles.Clear();
            if (!Mesh.IsAlive(t) || !Mesh.TriangleHasVertex(t, v)) return -1;
            int dup = duplicateVertex(v);
            Mesh.ReplaceCorner(t, v, dup);
            LastSide1Triangles.Add(t);
            return dup;
        }

        public Vec3 Centroid(int t, Func<int, Vec3> position)
        {
            Mesh.GetTriangle(t, out int a, out int b, out int c);
            return (position(a) + position(b) + position(c)) * (1f / 3f);
        }

        /// <summary>True when (a, b, c) in any rotation (same winding) is an alive triangle.</summary>
        public bool HasTriangle(int a, int b, int c)
        {
            Mesh.GetEdgeTriangles(a, b, _tmp);
            for (int k = 0; k < _tmp.Count; k++)
            {
                int t = _tmp[k];
                Mesh.GetTriangle(t, out int p, out int q, out int r);
                if ((p == a && q == b && r == c) || (q == a && r == b && p == c) || (r == a && p == b && q == c)) return true;
            }
            return false;
        }
    }
}
