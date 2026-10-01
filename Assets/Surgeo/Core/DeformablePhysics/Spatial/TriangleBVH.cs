using System;
using System.Collections.Generic;
using Surgeo.Core.Geometry;

namespace Surgeo.Core.Spatial
{
    /// <summary>
    /// Binary bounding volume hierarchy over triangles. Built once (median split on the longest axis),
    /// refitted in place when vertices move. Supports closest point, ray cast, box overlap and
    /// inside/outside tests (by ray parity) for voxelization and binding.
    /// </summary>
    public sealed class TriangleBVH
    {
        public struct Node
        {
            public Bounds3 Bounds;
            public int Left;      // child index or -1
            public int Right;
            public int Start;     // leaf: first index into TriangleOrder
            public int Count;     // leaf: number of triangles (0 for interior)
            public bool IsLeaf => Count > 0;
        }

        private Node[] _nodes;
        private int _nodeCount;
        private int[] _order;        // triangle ids grouped per leaf
        private Vec3[] _positions;
        private int[] _triangles;
        private int _triangleCount;
        private const int LeafSize = 4;

        public int NodeCount => _nodeCount;
        public Node GetNode(int i) => _nodes[i];
        public int[] TriangleOrder => _order;
        public Bounds3 RootBounds => _nodeCount > 0 ? _nodes[0].Bounds : Bounds3.Empty;
        public int TriangleCount => _triangleCount;

        public TriangleBVH(Vec3[] positions, int[] triangles, int triangleCount = -1)
        {
            _positions = positions;
            _triangles = triangles;
            _triangleCount = triangleCount < 0 ? triangles.Length / 3 : triangleCount;
            Build();
        }

        public TriangleBVH(MeshData mesh) : this(mesh.Positions, mesh.Triangles) { }

        private void Build()
        {
            int n = _triangleCount;
            _order = new int[n];
            var centroids = new Vec3[n];
            var triBounds = new Bounds3[n];
            for (int t = 0; t < n; t++)
            {
                _order[t] = t;
                int i = t * 3;
                Vec3 a = _positions[_triangles[i]], b = _positions[_triangles[i + 1]], c = _positions[_triangles[i + 2]];
                centroids[t] = (a + b + c) * (1f / 3f);
                triBounds[t] = Bounds3.FromTriangle(a, b, c);
            }
            _nodes = new Node[Math.Max(1, 2 * n)];
            _nodeCount = 0;
            if (n == 0)
            {
                _nodes[0] = new Node { Bounds = Bounds3.Empty, Left = -1, Right = -1, Start = 0, Count = 0 };
                _nodeCount = 1;
                return;
            }
            BuildRecursive(0, n, centroids, triBounds);
        }

        private int BuildRecursive(int start, int end, Vec3[] centroids, Bounds3[] triBounds)
        {
            int nodeIndex = _nodeCount++;
            if (nodeIndex >= _nodes.Length) Array.Resize(ref _nodes, _nodes.Length * 2);
            var bounds = Bounds3.Empty;
            var cb = Bounds3.Empty;
            for (int i = start; i < end; i++)
            {
                bounds.Encapsulate(triBounds[_order[i]]);
                cb.Encapsulate(centroids[_order[i]]);
            }
            int count = end - start;
            if (count <= LeafSize)
            {
                _nodes[nodeIndex] = new Node { Bounds = bounds, Left = -1, Right = -1, Start = start, Count = count };
                return nodeIndex;
            }
            int axis = cb.Size.MaxAxis;
            float split = cb.Center[axis];
            // Partition by centroid around the split plane.
            int mid = start;
            for (int i = start; i < end; i++)
            {
                if (centroids[_order[i]][axis] < split)
                {
                    int tmp = _order[i]; _order[i] = _order[mid]; _order[mid] = tmp; mid++;
                }
            }
            if (mid == start || mid == end)
            {
                // All centroids equal along axis: fall back to median split.
                mid = start + count / 2;
                Array.Sort(_order, start, count, Comparer<int>.Create((x, y) => centroids[x][axis].CompareTo(centroids[y][axis])));
            }
            int left = BuildRecursive(start, mid, centroids, triBounds);
            int right = BuildRecursive(mid, end, centroids, triBounds);
            _nodes[nodeIndex] = new Node { Bounds = bounds, Left = left, Right = right, Start = start, Count = 0 };
            return nodeIndex;
        }

        /// <summary>Recomputes bounds bottom up after vertex positions changed (topology unchanged).</summary>
        public void Refit(Vec3[] positions = null)
        {
            if (positions != null) _positions = positions;
            RefitNode(0);
        }

        private Bounds3 RefitNode(int n)
        {
            ref Node node = ref _nodes[n];
            if (node.IsLeaf)
            {
                var b = Bounds3.Empty;
                for (int i = node.Start; i < node.Start + node.Count; i++)
                {
                    int t = _order[i] * 3;
                    b.Encapsulate(_positions[_triangles[t]]);
                    b.Encapsulate(_positions[_triangles[t + 1]]);
                    b.Encapsulate(_positions[_triangles[t + 2]]);
                }
                node.Bounds = b;
                return b;
            }
            var l = RefitNode(node.Left);
            var r = RefitNode(node.Right);
            l.Encapsulate(r);
            node.Bounds = l;
            return l;
        }

        // ------------------------------------------------------------------ queries

        /// <summary>Closest point on the surface to p. Returns triangle index or -1.</summary>
        public int ClosestPoint(Vec3 p, out Vec3 closest, out Vec3 bary, float maxDistance = float.PositiveInfinity)
        {
            closest = p; bary = Vec3.Zero;
            if (_triangleCount == 0) return -1;
            float bestSq = maxDistance * maxDistance;
            int best = -1;
            var stack = StackPool.Rent();
            stack.Push(0);
            while (stack.Count > 0)
            {
                int ni = stack.Pop();
                ref Node node = ref _nodes[ni];
                if (node.Bounds.DistanceSqToPoint(p) > bestSq) continue;
                if (node.IsLeaf)
                {
                    for (int i = node.Start; i < node.Start + node.Count; i++)
                    {
                        int t = _order[i];
                        int k = t * 3;
                        Vec3 c = MathUtil.ClosestPointOnTriangle(p, _positions[_triangles[k]], _positions[_triangles[k + 1]], _positions[_triangles[k + 2]], out Vec3 b);
                        float d = Vec3.DistanceSq(c, p);
                        if (d < bestSq) { bestSq = d; best = t; closest = c; bary = b; }
                    }
                }
                else
                {
                    // Visit nearer child first.
                    float dl = _nodes[node.Left].Bounds.DistanceSqToPoint(p);
                    float dr = _nodes[node.Right].Bounds.DistanceSqToPoint(p);
                    if (dl < dr) { stack.Push(node.Right); stack.Push(node.Left); }
                    else { stack.Push(node.Left); stack.Push(node.Right); }
                }
            }
            StackPool.Return(stack);
            return best;
        }

        /// <summary>Appends ids of triangles whose bounds overlap the box.</summary>
        public void QueryBox(Bounds3 box, List<int> result)
        {
            if (_triangleCount == 0) return;
            var stack = StackPool.Rent();
            stack.Push(0);
            while (stack.Count > 0)
            {
                int ni = stack.Pop();
                ref Node node = ref _nodes[ni];
                if (!node.Bounds.Intersects(box)) continue;
                if (node.IsLeaf)
                {
                    for (int i = node.Start; i < node.Start + node.Count; i++)
                    {
                        int t = _order[i];
                        int k = t * 3;
                        var tb = Bounds3.FromTriangle(_positions[_triangles[k]], _positions[_triangles[k + 1]], _positions[_triangles[k + 2]]);
                        if (tb.Intersects(box)) result.Add(t);
                    }
                }
                else { stack.Push(node.Left); stack.Push(node.Right); }
            }
            StackPool.Return(stack);
        }

        /// <summary>Nearest ray hit. Returns triangle id or -1.</summary>
        public int Raycast(Vec3 origin, Vec3 dir, out float tHit, float maxT = float.PositiveInfinity)
        {
            tHit = maxT;
            int best = -1;
            if (_triangleCount == 0) return -1;
            Vec3 invDir = new Vec3(1f / (dir.x == 0f ? 1e-20f : dir.x), 1f / (dir.y == 0f ? 1e-20f : dir.y), 1f / (dir.z == 0f ? 1e-20f : dir.z));
            var stack = StackPool.Rent();
            stack.Push(0);
            while (stack.Count > 0)
            {
                int ni = stack.Pop();
                ref Node node = ref _nodes[ni];
                if (!RayBox(origin, invDir, node.Bounds, tHit)) continue;
                if (node.IsLeaf)
                {
                    for (int i = node.Start; i < node.Start + node.Count; i++)
                    {
                        int t = _order[i];
                        int k = t * 3;
                        if (MathUtil.RayTriangle(origin, dir, _positions[_triangles[k]], _positions[_triangles[k + 1]], _positions[_triangles[k + 2]], out float tt, out _, out _) && tt < tHit)
                        {
                            tHit = tt; best = t;
                        }
                    }
                }
                else { stack.Push(node.Left); stack.Push(node.Right); }
            }
            StackPool.Return(stack);
            return best;
        }

        /// <summary>Counts ray crossings (all hits along the ray). Used for inside tests by parity.</summary>
        public int CountRayHits(Vec3 origin, Vec3 dir, float maxT = float.PositiveInfinity)
        {
            if (_triangleCount == 0) return 0;
            int hits = 0;
            Vec3 invDir = new Vec3(1f / (dir.x == 0f ? 1e-20f : dir.x), 1f / (dir.y == 0f ? 1e-20f : dir.y), 1f / (dir.z == 0f ? 1e-20f : dir.z));
            var stack = StackPool.Rent();
            stack.Push(0);
            while (stack.Count > 0)
            {
                int ni = stack.Pop();
                ref Node node = ref _nodes[ni];
                if (!RayBox(origin, invDir, node.Bounds, maxT)) continue;
                if (node.IsLeaf)
                {
                    for (int i = node.Start; i < node.Start + node.Count; i++)
                    {
                        int k = _order[i] * 3;
                        if (MathUtil.RayTriangle(origin, dir, _positions[_triangles[k]], _positions[_triangles[k + 1]], _positions[_triangles[k + 2]], out float tt, out _, out _) && tt <= maxT && tt > 1e-6f)
                            hits++;
                    }
                }
                else { stack.Push(node.Left); stack.Push(node.Right); }
            }
            StackPool.Return(stack);
            return hits;
        }

        /// <summary>
        /// Inside test by majority vote of ray parity along several directions. Robust to a few
        /// non manifold triangles or small holes. Only meaningful for mostly closed meshes.
        /// </summary>
        public bool IsInside(Vec3 p)
        {
            int inside = 0;
            for (int d = 0; d < 3; d++)
            {
                if ((CountRayHits(p, InsideRayDirections[d]) & 1) == 1) inside++;
            }
            return inside >= 2;
        }

        /// <summary>
        /// Ray directions with no equal or zero components, so rays from lattice aligned points do not graze
        /// shared edges of axis aligned meshes (which would make the parity vote fail). Unit length.
        /// </summary>
        private static readonly Vec3[] InsideRayDirections =
        {
            new Vec3(0.6187f, 0.5433f, -0.5677f).Normalized,
            new Vec3(-0.3491f, 0.8712f, 0.3450f).Normalized,
            new Vec3(0.2764f, -0.4979f, 0.8220f).Normalized
        };

        private static bool RayBox(Vec3 o, Vec3 invDir, Bounds3 b, float maxT)
        {
            float t1 = (b.Min.x - o.x) * invDir.x, t2 = (b.Max.x - o.x) * invDir.x;
            float tmin = MathF.Min(t1, t2), tmax = MathF.Max(t1, t2);
            t1 = (b.Min.y - o.y) * invDir.y; t2 = (b.Max.y - o.y) * invDir.y;
            tmin = MathF.Max(tmin, MathF.Min(t1, t2)); tmax = MathF.Min(tmax, MathF.Max(t1, t2));
            t1 = (b.Min.z - o.z) * invDir.z; t2 = (b.Max.z - o.z) * invDir.z;
            tmin = MathF.Max(tmin, MathF.Min(t1, t2)); tmax = MathF.Min(tmax, MathF.Max(t1, t2));
            return tmax >= MathF.Max(tmin, 0f) && tmin <= maxT;
        }

        /// <summary>Signed distance: negative inside (parity test), positive outside.</summary>
        public float SignedDistance(Vec3 p)
        {
            ClosestPoint(p, out Vec3 c, out _);
            float d = Vec3.Distance(p, c);
            return IsInside(p) ? -d : d;
        }

        /// <summary>Small pool so queries do not allocate stacks each call. Not thread safe across threads sharing a BVH.</summary>
        private static class StackPool
        {
            [ThreadStatic] private static Stack<Stack<int>> _pool;
            public static Stack<int> Rent()
            {
                _pool ??= new Stack<Stack<int>>();
                return _pool.Count > 0 ? _pool.Pop() : new Stack<int>(64);
            }
            public static void Return(Stack<int> s) { s.Clear(); _pool.Push(s); }
        }
    }
}
