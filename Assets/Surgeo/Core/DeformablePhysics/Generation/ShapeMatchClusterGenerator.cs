using System;
using System.Collections.Generic;

namespace Surgeo.Core.Deformable
{
    /// <summary>
    /// Builds overlapping shape matching clusters for volume bodies from a regular grid of blocks over the rest bounds.
    /// Each block is enlarged by half a block on every side, so neighbouring clusters share particles and the whole body
    /// is covered. Block size is chosen so a cluster holds about settings.ShapeMatchingClusterSize particles.
    /// Surface bodies get no clusters (a thin shell has to bend freely).
    /// </summary>
    public static class ShapeMatchClusterGenerator
    {
        public const string Stage = "clusters";
        public const int MinClusterParticles = 8;

        public static void Generate(SoftBodyAssetData asset, BuildSettings settings, BuildReport report)
        {
            asset.ShapeMatchIndices = Array.Empty<int>();
            asset.ShapeMatchClusters = Array.Empty<ShapeMatchClusterData>();
            if (settings == null || settings.ShapeMatchingClusterSize <= 0) return;
            if (asset.InteriorParticleCount <= 0) return;
            int n = asset.ParticleCount;
            if (n < MinClusterParticles * 2) return;

            Bounds3 b = asset.ComputeBounds();
            Vec3 size = Vec3.Max(b.Size, new Vec3(1e-4f));
            // Particles per unit volume of the bounds, then the block edge holding the target count (before overlap).
            float boxVolume = size.x * size.y * size.z;
            float target = Math.Max(MinClusterParticles, settings.ShapeMatchingClusterSize);
            // An enlarged block is (2x)^3 = 8 times its core, so the core holds target / 8.
            float edge = MathF.Pow(boxVolume * (target / 8f) / n, 1f / 3f);
            edge = MathF.Max(edge, asset.ParticleSpacing);
            int nx = Math.Max(1, (int)MathF.Ceiling(size.x / edge));
            int ny = Math.Max(1, (int)MathF.Ceiling(size.y / edge));
            int nz = Math.Max(1, (int)MathF.Ceiling(size.z / edge));
            Vec3 block = new Vec3(size.x / nx, size.y / ny, size.z / nz);

            var indices = new List<int>(n * 8);
            var clusters = new List<ShapeMatchClusterData>(nx * ny * nz);
            for (int x = 0; x < nx; x++)
                for (int y = 0; y < ny; y++)
                    for (int z = 0; z < nz; z++)
                    {
                        Vec3 lo = b.Min + new Vec3((x - 0.5f) * block.x, (y - 0.5f) * block.y, (z - 0.5f) * block.z);
                        Vec3 hi = b.Min + new Vec3((x + 1.5f) * block.x, (y + 1.5f) * block.y, (z + 1.5f) * block.z);
                        int start = indices.Count;
                        for (int i = 0; i < n; i++)
                        {
                            Vec3 p = asset.RestPositions[i];
                            if (p.x < lo.x || p.y < lo.y || p.z < lo.z || p.x > hi.x || p.y > hi.y || p.z > hi.z) continue;
                            if (asset.InverseMass[i] <= 0f) continue;
                            indices.Add(i);
                        }
                        int count = indices.Count - start;
                        if (count >= MinClusterParticles) clusters.Add(new ShapeMatchClusterData { Start = start, Count = count, Stiffness = 0f });
                        else indices.RemoveRange(start, count);
                    }
            asset.ShapeMatchIndices = indices.ToArray();
            asset.ShapeMatchClusters = clusters.ToArray();
            report?.Info(Stage, "Shape matching: " + clusters.Count + " overlapping clusters (" + nx + "x" + ny + "x" + nz + " blocks), " + indices.Count + " memberships.");
        }

        /// <summary>
        /// Splits every cluster that a cut passes through into one cluster per side, so shape matching does not pull the
        /// two sides of a cut back together. side(p) is the signed distance of a particle to the cut plane; crosses(a, b)
        /// says whether the segment between two points crosses the cut. Returns the number of clusters split.
        /// </summary>
        public static int SplitAcrossCut(SoftBodyState state, Func<Vec3, float> side, Func<Vec3, Vec3, bool> crosses)
        {
            var clusters = state.ShapeClusters;
            var idx = state.ShapeMatchIndices;
            if (clusters.Count == 0) return 0;
            Vec3[] pos = state.Positions;
            int split = 0;
            int originalCount = clusters.Count;
            var neg = new List<int>(64);
            var posList = new List<int>(64);
            for (int k = originalCount - 1; k >= 0; k--)
            {
                var cl = clusters.Items[k];
                neg.Clear(); posList.Clear();
                Vec3 cNeg = Vec3.Zero, cPos = Vec3.Zero;
                for (int i = cl.Start; i < cl.Start + cl.Count; i++)
                {
                    int p = idx.Items[i];
                    if (p < 0 || p >= state.ParticleCount) continue;
                    if (side(pos[p]) < 0f) { neg.Add(p); cNeg += pos[p]; } else { posList.Add(p); cPos += pos[p]; }
                }
                if (neg.Count == 0 || posList.Count == 0) continue;
                cNeg /= neg.Count; cPos /= posList.Count;
                if (!crosses(cNeg, cPos)) continue;
                // Replace the cluster by one cluster per side (sides too small to rotate reliably are dropped).
                clusters.RemoveAtSwapBack(k);
                AddCluster(state, neg);
                AddCluster(state, posList);
                split++;
            }
            if (split > 0) state.ConstraintVersion++;
            return split;
        }

        private static void AddCluster(SoftBodyState state, List<int> members)
        {
            if (members.Count < 4) return;
            int start = state.ShapeMatchIndices.Count;
            for (int i = 0; i < members.Count; i++) state.ShapeMatchIndices.Add(members[i]);
            var cluster = new ShapeMatchClusterData { Start = start, Count = members.Count };
            // A smaller cluster has a different size and member count, so its stiffness is computed again.
            state.SetClusterStiffness(ref cluster);
            state.ShapeClusters.Add(cluster);
        }
    }
}
