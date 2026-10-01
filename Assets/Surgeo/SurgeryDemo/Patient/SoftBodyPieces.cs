using System.Collections.Generic;
using Surgeo.Core;
using Surgeo.Core.Deformable;

namespace Surgeo.Demo
{
    /// <summary>
    /// The separate pieces of a soft body after cuts: particles are in one piece when any constraint joins them
    /// (distance, bending, tetrahedra, surface triangles, shape matching clusters). Attachments are not counted: a
    /// pinned piece and a free piece are two pieces. Union find over the live constraint arrays, no allocation beyond
    /// the label array the caller passes.
    /// </summary>
    public static class SoftBodyPieces
    {
        /// <summary>Writes a piece label (0..count-1, largest piece first) for every particle and returns the piece count.</summary>
        public static int Label(SoftBodyState state, int[] labels, int[] scratchParent = null)
        {
            if (state == null || labels == null) return 0;
            int n = state.ParticleCount;
            int[] parent = scratchParent != null && scratchParent.Length >= n ? scratchParent : new int[n];
            for (int i = 0; i < n; i++) parent[i] = i;

            var dist = state.Distance;
            for (int i = 0; i < dist.Count; i++) Union(parent, dist.Items[i].A, dist.Items[i].B, n);
            var bend = state.Bending;
            if (bend != null)
                for (int i = 0; i < bend.Count; i++)
                {
                    ref var b = ref bend.Items[i];
                    Union(parent, b.A, b.B, n); Union(parent, b.A, b.C, n); Union(parent, b.A, b.D, n);
                }
            var vol = state.Volume;
            if (vol != null)
                for (int i = 0; i < vol.Count; i++)
                {
                    ref var t = ref vol.Items[i];
                    Union(parent, t.A, t.B, n); Union(parent, t.A, t.C, n); Union(parent, t.A, t.D, n);
                }
            if (state.Surface != null)
            {
                int[] raw = state.Surface.RawTriangles;
                int slots = state.Surface.TriangleSlotCount;
                for (int s = 0; s < slots; s++)
                {
                    int a = raw[s * 3];
                    if (a < 0) continue;
                    Union(parent, a, raw[s * 3 + 1], n); Union(parent, a, raw[s * 3 + 2], n);
                }
            }
            if (state.ShapeClusters != null && state.ShapeMatchIndices != null)
            {
                int[] idx = state.ShapeMatchIndices.Items;
                for (int c = 0; c < state.ShapeClusters.Count; c++)
                {
                    ref var cl = ref state.ShapeClusters.Items[c];
                    if (cl.Count < 2) continue;
                    int first = idx[cl.Start];
                    for (int k = 1; k < cl.Count; k++) Union(parent, first, idx[cl.Start + k], n);
                }
            }

            // Roots to labels, largest piece first.
            var sizes = new Dictionary<int, int>();
            for (int i = 0; i < n; i++)
            {
                int r = Find(parent, i);
                sizes.TryGetValue(r, out int c);
                sizes[r] = c + 1;
            }
            var roots = new List<int>(sizes.Keys);
            roots.Sort((x, y) => sizes[y] != sizes[x] ? sizes[y].CompareTo(sizes[x]) : x.CompareTo(y));
            var labelOfRoot = new Dictionary<int, int>(roots.Count);
            for (int k = 0; k < roots.Count; k++) labelOfRoot[roots[k]] = k;
            for (int i = 0; i < n; i++) labels[i] = labelOfRoot[Find(parent, i)];
            return roots.Count;
        }

        /// <summary>
        /// For diagnosis: how many constraints of each kind still join particles that lie on opposite sides of a plane
        /// (positions: the current or the rest positions, sim space; members closer than eps to the plane are ignored).
        /// </summary>
        public static string CrossingSummary(SoftBodyState state, Vec3[] positions, Vec3 point, Vec3 normal, float eps)
        {
            if (state == null) return "no state";
            Vec3[] rest = positions ?? state.RestPositions;
            int n = state.ParticleCount;
            int Side(int p) { if (p < 0 || p >= n) return 0; float d = Vec3.Dot(rest[p] - point, normal); return d > eps ? 1 : (d < -eps ? -1 : 0); }
            bool Cross(int a, int b) { int sa = Side(a), sb = Side(b); return sa * sb < 0; }
            var byType = new Dictionary<DistanceConstraintType, int>();
            for (int i = 0; i < state.Distance.Count; i++)
            {
                ref var c = ref state.Distance.Items[i];
                if (!Cross(c.A, c.B)) continue;
                byType.TryGetValue(c.Type, out int k);
                byType[c.Type] = k + 1;
            }
            int bend = 0, tets = 0, tris = 0, clusters = 0;
            if (state.Bending != null)
                for (int i = 0; i < state.Bending.Count; i++) { ref var b = ref state.Bending.Items[i]; if (Cross(b.A, b.B) || Cross(b.A, b.C) || Cross(b.A, b.D) || Cross(b.B, b.C) || Cross(b.B, b.D) || Cross(b.C, b.D)) bend++; }
            if (state.Volume != null)
                for (int i = 0; i < state.Volume.Count; i++) { ref var t = ref state.Volume.Items[i]; if (Cross(t.A, t.B) || Cross(t.A, t.C) || Cross(t.A, t.D) || Cross(t.B, t.C) || Cross(t.B, t.D) || Cross(t.C, t.D)) tets++; }
            if (state.Surface != null)
            {
                int[] raw = state.Surface.RawTriangles;
                for (int s = 0; s < state.Surface.TriangleSlotCount; s++)
                {
                    int a = raw[s * 3];
                    if (a < 0) continue;
                    int b = raw[s * 3 + 1], c = raw[s * 3 + 2];
                    if (Cross(a, b) || Cross(b, c) || Cross(c, a)) tris++;
                }
            }
            if (state.ShapeClusters != null)
                for (int c = 0; c < state.ShapeClusters.Count; c++)
                {
                    ref var cl = ref state.ShapeClusters.Items[c];
                    bool neg = false, pos = false;
                    for (int k = cl.Start; k < cl.Start + cl.Count; k++) { int sd = Side(state.ShapeMatchIndices.Items[k]); neg |= sd < 0; pos |= sd > 0; }
                    if (neg && pos) clusters++;
                }
            var sb = new System.Text.StringBuilder();
            foreach (var kv in byType) sb.Append(kv.Key).Append(' ').Append(kv.Value).Append(", ");
            sb.Append("bending ").Append(bend).Append(", tets ").Append(tets).Append(", surface triangles ").Append(tris).Append(", clusters ").Append(clusters);
            return sb.ToString();
        }

        /// <summary>Particles per label (index = label).</summary>
        public static int[] Sizes(int[] labels, int count, int particleCount)
        {
            var sizes = new int[count];
            for (int i = 0; i < particleCount; i++) if (labels[i] >= 0 && labels[i] < count) sizes[labels[i]]++;
            return sizes;
        }

        private static int Find(int[] parent, int i)
        {
            while (parent[i] != i)
            {
                parent[i] = parent[parent[i]];
                i = parent[i];
            }
            return i;
        }

        private static void Union(int[] parent, int a, int b, int n)
        {
            if (a < 0 || b < 0 || a >= n || b >= n) return;
            int ra = Find(parent, a), rb = Find(parent, b);
            if (ra == rb) return;
            if (ra < rb) parent[rb] = ra; else parent[ra] = rb;
        }
    }
}
