using System;
using System.Collections.Generic;
using Surgeo.Core.Geometry;
using Surgeo.Core.Spatial;
using Surgeo.Core.Topology;

namespace Surgeo.Core.Processing
{
    /// <summary>
    /// Helpers shared by the analysis, repair, simplification and validation stages.
    /// Everything here tolerates garbage input (out of range indices, NaN positions, repeated indices).
    /// </summary>
    internal static class ProcessingUtil
    {
        /// <summary>Triangles with quality below this (but above the degenerate threshold) are reported as thin.</summary>
        public const float ThinTriangleQuality = 0.05f;

        /// <summary>Returns true when every index of triangle t is inside the vertex range and every corner position is finite.</summary>
        public static bool IsIndexValid(int[] tris, int t, Vec3[] positions)
        {
            int i = t * 3;
            int vc = positions.Length;
            int a = tris[i], b = tris[i + 1], c = tris[i + 2];
            if (a < 0 || b < 0 || c < 0 || a >= vc || b >= vc || c >= vc) return false;
            return positions[a].IsFinite && positions[b].IsFinite && positions[c].IsFinite;
        }

        /// <summary>Bounds over the finite positions only, plus the number of non finite vertices.</summary>
        public static Bounds3 FiniteBounds(Vec3[] positions, out int nonFiniteCount)
        {
            var b = Bounds3.Empty;
            nonFiniteCount = 0;
            for (int i = 0; i < positions.Length; i++)
            {
                if (positions[i].IsFinite) b.Encapsulate(positions[i]);
                else nonFiniteCount++;
            }
            if (!b.IsValid) b = new Bounds3(Vec3.Zero, Vec3.Zero);
            return b;
        }

        /// <summary>
        /// Position only weld map. map[i] is the representative vertex of i (itself when unique). Representatives
        /// always have a lower or equal index than the vertices mapped to them, so "first occurrence" attributes win.
        /// Non finite vertices are never merged.
        /// </summary>
        public static int[] BuildWeldMap(Vec3[] positions, float tolerance, out int weldedCount)
        {
            int n = positions.Length;
            var map = new int[n];
            for (int i = 0; i < n; i++) map[i] = i;
            weldedCount = 0;
            if (n < 2) return map;

            Bounds3 bounds = FiniteBounds(positions, out _);
            float diag = bounds.Size.Length;

            if (tolerance <= 0f)
            {
                // Exact duplicates only.
                var exact = new Dictionary<Vec3, int>(n);
                for (int i = 0; i < n; i++)
                {
                    Vec3 p = positions[i];
                    if (!p.IsFinite) continue;
                    if (exact.TryGetValue(p, out int rep)) { map[i] = rep; weldedCount++; }
                    else exact[p] = i;
                }
                return map;
            }

            // Hash positions relative to the bounds minimum so cell coordinates stay small even for far away meshes.
            float cellSize = MathF.Max(tolerance * 2f, diag * 1e-6f);
            if (cellSize <= 0f) cellSize = 1e-6f;
            var shifted = new Vec3[n];
            Vec3 origin = bounds.Min;
            for (int i = 0; i < n; i++) shifted[i] = positions[i].IsFinite ? positions[i] - origin : Vec3.Zero;
            var hash = new SpatialHash(cellSize, n);
            hash.BuildPoints(shifted);
            var candidates = new List<int>(16);
            float tolSq = tolerance * tolerance;
            Vec3 ext = new Vec3(tolerance);
            for (int i = 0; i < n; i++)
            {
                if (!positions[i].IsFinite) continue;
                Vec3 p = shifted[i];
                candidates.Clear();
                hash.QueryBox(p - ext, p + ext, candidates);
                int best = -1;
                float bestSq = tolSq;
                for (int k = 0; k < candidates.Count; k++)
                {
                    int j = candidates[k];
                    if (j >= i || !positions[j].IsFinite) continue;
                    float d = Vec3.DistanceSq(p, shifted[j]);
                    if (d <= bestSq) { bestSq = d; best = j; }
                }
                if (best >= 0) { map[i] = map[best]; weldedCount++; }
            }
            return map;
        }

        /// <summary>
        /// Topology built from the structurally valid triangles of a mesh (in range, finite, distinct corners after the optional weld map).
        /// Keeps the mapping between mesh triangle indices and topology triangle ids.
        /// </summary>
        public sealed class TopologyBuild
        {
            public TopologyMesh Topo;
            /// <summary>Mesh triangle index to topology triangle id, -1 when the triangle was skipped.</summary>
            public int[] MeshToTopo;
            /// <summary>Topology triangle id to mesh triangle index.</summary>
            public int[] TopoToMesh;
            /// <summary>Triangle corner indices as used by the topology (welded), 3 per topology triangle.</summary>
            public int[] Corners;
            public int SkippedTriangles;
            public int TriangleCount => TopoToMesh.Length;
        }

        public static TopologyBuild BuildTopology(MeshData mesh, int[] weldMap = null)
        {
            int[] tris = mesh.Triangles;
            Vec3[] pos = mesh.Positions;
            int n = tris.Length / 3;
            var meshToTopo = new int[n];
            var topoToMesh = new List<int>(n);
            var corners = new List<int>(n * 3);
            int skipped = 0;
            for (int t = 0; t < n; t++)
            {
                meshToTopo[t] = -1;
                if (!IsIndexValid(tris, t, pos)) { skipped++; continue; }
                int a = tris[t * 3], b = tris[t * 3 + 1], c = tris[t * 3 + 2];
                if (weldMap != null) { a = weldMap[a]; b = weldMap[b]; c = weldMap[c]; }
                if (a == b || b == c || a == c) { skipped++; continue; }
                meshToTopo[t] = topoToMesh.Count;
                topoToMesh.Add(t);
                corners.Add(a); corners.Add(b); corners.Add(c);
            }
            var cornerArr = corners.ToArray();
            var result = new TopologyBuild
            {
                Topo = TopologyMesh.Build(pos.Length, cornerArr),
                MeshToTopo = meshToTopo,
                TopoToMesh = topoToMesh.ToArray(),
                Corners = cornerArr,
                SkippedTriangles = skipped
            };
            return result;
        }

        /// <summary>True when triangle t (corners array) traverses edge (a,b) in the direction a to b.</summary>
        public static bool TraversesForward(int[] corners, int t, int a, int b)
        {
            int i = t * 3;
            int p = corners[i], q = corners[i + 1], r = corners[i + 2];
            return (p == a && q == b) || (q == a && r == b) || (r == a && p == b);
        }

        /// <summary>Sum of signed tetrahedron volumes against the origin over the given triangles.</summary>
        public static double SignedVolume(Vec3[] pos, int[] corners, int triCount)
        {
            double sum = 0.0;
            for (int t = 0; t < triCount; t++)
            {
                int i = t * 3;
                sum += MathUtil.TetVolume(Vec3.Zero, pos[corners[i]], pos[corners[i + 1]], pos[corners[i + 2]]);
            }
            return sum;
        }

        public static double TotalArea(Vec3[] pos, int[] corners, int triCount)
        {
            double sum = 0.0;
            for (int t = 0; t < triCount; t++)
            {
                int i = t * 3;
                sum += MathUtil.TriangleArea(pos[corners[i]], pos[corners[i + 1]], pos[corners[i + 2]]);
            }
            return sum;
        }

        /// <summary>Weighted median of values (weights must be non negative). Returns 0 for empty input.</summary>
        public static float WeightedMedian(List<float> values, List<float> weights)
        {
            int n = values.Count;
            if (n == 0) return 0f;
            var order = new int[n];
            for (int i = 0; i < n; i++) order[i] = i;
            var v = values;
            Array.Sort(order, (x, y) => v[x].CompareTo(v[y]));
            double total = 0.0;
            for (int i = 0; i < n; i++) total += weights[i];
            if (total <= 0.0) return values[order[n / 2]];
            double acc = 0.0;
            for (int i = 0; i < n; i++)
            {
                acc += weights[order[i]];
                if (acc >= total * 0.5) return values[order[i]];
            }
            return values[order[n - 1]];
        }

        /// <summary>Copies the submesh material slots (index = submesh id) so ranges can be rebuilt after edits.</summary>
        public static int[] MaterialIndices(MeshData mesh, out int subMeshCount)
        {
            mesh.EnsureSubMeshes();
            subMeshCount = Math.Max(1, mesh.SubMeshes.Length);
            var mats = new int[subMeshCount];
            for (int s = 0; s < subMeshCount; s++) mats[s] = s < mesh.SubMeshes.Length ? mesh.SubMeshes[s].MaterialIndex : s;
            if (mesh.TriangleSubMeshIds != null)
            {
                int maxId = 0;
                for (int i = 0; i < mesh.TriangleSubMeshIds.Length; i++) maxId = Math.Max(maxId, mesh.TriangleSubMeshIds[i]);
                if (maxId + 1 > subMeshCount)
                {
                    Array.Resize(ref mats, maxId + 1);
                    for (int s = subMeshCount; s <= maxId; s++) mats[s] = s;
                    subMeshCount = maxId + 1;
                }
            }
            return mats;
        }

        /// <summary>Makes sure TriangleSubMeshIds exists and matches the triangle count.</summary>
        public static void EnsureTriangleSubMeshIds(MeshData mesh)
        {
            if (mesh.TriangleSubMeshIds == null || mesh.TriangleSubMeshIds.Length != mesh.TriangleCount)
                mesh.ComputeTriangleSubMeshIds();
        }
    }
}
