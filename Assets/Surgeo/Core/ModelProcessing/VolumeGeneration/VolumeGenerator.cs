using System;
using System.Collections.Generic;
using Surgeo.Core.Deformable;
using Surgeo.Core.Geometry;
using Surgeo.Core.Spatial;
using Surgeo.Core.Topology;

namespace Surgeo.Core.Processing
{
    /// <summary>
    /// Volume mode generation: surface particles and constraints from <see cref="SimulationMeshGenerator"/>, then an
    /// interior lattice of particles at voxel centres, lattice and shear distance constraints between lattice
    /// neighbours, surface to interior links, tetrahedral volume constraints (five tets per full lattice cube plus
    /// one skin tet per surface triangle). Interior particles are appended after the surface particles.
    ///
    /// Objects too thin for any interior particle fall back to surface mode with the global volume constraint.
    /// When surface + interior would exceed BuildSettings.MaxParticles the lattice is coarsened and retried.
    /// </summary>
    public static class VolumeGenerator
    {
        private const string Stage = "volume";
        public const int MaxCoarsenRetries = 4;
        /// <summary>Surface particles link to interior particles within this many cells.</summary>
        public const float SurfaceLinkRadiusCells = 2.5f;
        public const int SurfaceLinksPerParticle = 2;

        public static void GenerateVolume(MeshData simSurface, MaterialPresetData material, BuildSettings settings, SoftBodyAssetData asset, BuildReport report)
        {
            if (asset == null) throw new ArgumentNullException(nameof(asset));
            settings ??= new BuildSettings();
            material ??= MaterialPresetData.GenericSoft();
            report ??= new BuildReport();

            SimulationMeshGenerator.GenerateSurface(simSurface, material, settings, asset, report);
            int surfaceCount = asset.SurfaceParticleCount;
            if (surfaceCount == 0) return;
            bool closed = asset.GlobalVolume.RestVolume > 0f;
            // Tets take over volume preservation; the pressure constraint only returns in the thin fallback.
            asset.GlobalVolume.Enabled = false;

            Vec3[] surfPos = asset.RestPositions;
            int[] surfTris = asset.SurfaceTriangles;
            var bvh = new TriangleBVH(surfPos, surfTris);
            Bounds3 bounds = Bounds3.FromPoints(surfPos);
            float multiplier = MathF.Max(0.1f, settings.InteriorSpacingMultiplier);
            float cell = MathF.Max(1e-6f, bounds.MaxDimension / Math.Max(1, settings.VoxelResolution)) * multiplier;
            int budget = settings.MaxParticles - surfaceCount;
            if (budget <= 0)
            {
                report.Warn(Stage, "Surface particles (" + surfaceCount + ") already reach MaxParticles (" + settings.MaxParticles + "); no interior lattice, using surface mode with global volume constraint.");
                Fallback(asset, closed, report);
                return;
            }

            // ---- voxelize, coarsening until the interior fits the particle budget
            VoxelGrid grid = null;
            List<Vec3i> interiorCells = null;
            var notes = new List<string>();
            for (int attempt = 0; attempt <= MaxCoarsenRetries; attempt++)
            {
                notes.Clear();
                grid = Voxelizer.VoxelizeWithCellSize(surfPos, surfTris, bvh, cell, notes);
                for (int i = 0; i < notes.Count; i++) report.Warn(Stage, notes[i]);
                interiorCells = SelectInteriorCells(grid, bvh);
                if (interiorCells.Count == 0 || interiorCells.Count <= budget) break;
                if (attempt == MaxCoarsenRetries)
                {
                    report.Warn(Stage, "Interior lattice still has " + interiorCells.Count + " particles for a budget of " + budget + " after " + MaxCoarsenRetries + " coarsening retries; using surface mode with global volume constraint.");
                    interiorCells = null;
                    break;
                }
                float factor = MathF.Pow(interiorCells.Count / (float)budget, 1f / 3f) * 1.15f;
                float grown = cell * factor;
                report.Warn(Stage, "Interior lattice of " + interiorCells.Count + " particles exceeds the budget of " + budget + " (MaxParticles " + settings.MaxParticles + "); cell size coarsened from " + cell.ToString("0.#####") + " to " + grown.ToString("0.#####") + ".");
                cell = grown;
            }
            StoreVoxelDebug(asset, grid, settings);
            if (interiorCells == null || interiorCells.Count == 0)
            {
                if (interiorCells != null) report.Warn(Stage, "Object too thin for interior lattice, using surface mode with global volume constraint.");
                Fallback(asset, closed, report);
                return;
            }
            cell = grid.CellSize;

            // ---- interior particles
            int interiorCount = interiorCells.Count;
            int total = surfaceCount + interiorCount;
            var cellToParticle = new int[grid.CellCount];
            for (int i = 0; i < cellToParticle.Length; i++) cellToParticle[i] = -1;
            var interiorPos = new Vec3[interiorCount];
            for (int i = 0; i < interiorCount; i++)
            {
                Vec3i c = interiorCells[i];
                interiorPos[i] = grid.CellCenter(c.x, c.y, c.z);
                cellToParticle[grid.Index(c.x, c.y, c.z)] = surfaceCount + i;
            }
            var rest = new Vec3[total];
            var flags = new ParticleFlags[total];
            var invMass = new float[total];
            Array.Copy(surfPos, rest, surfaceCount);
            Array.Copy(asset.Flags, flags, surfaceCount);
            Array.Copy(interiorPos, 0, rest, surfaceCount, interiorCount);
            for (int i = surfaceCount; i < total; i++) flags[i] = ParticleFlags.Interior;

            // ---- masses: interior cells carry density * cell^3, the rest of the enclosed volume goes onto the surface by area
            float enclosedVolume = closed ? asset.GlobalVolume.RestVolume : grid.InsideVolume;
            float cellMass = MassCalculator.CellMass(material.Density, cell);
            float[] areas = MassCalculator.VertexAreas(surfPos, surfTris, surfaceCount, out _);
            var masses = new float[total];
            for (int i = 0; i < surfaceCount; i++) masses[i] = MathF.Max(MassCalculator.MinMass, areas[i] * material.Density * material.Thickness);
            for (int i = surfaceCount; i < total; i++) masses[i] = cellMass;
            float remaining = MassCalculator.VolumeMass(material.Density, enclosedVolume) - MassCalculator.Total(masses);
            MassCalculator.DistributeProportionally(masses, areas, surfaceCount, remaining);
            MassCalculator.ToInverseMass(masses, flags, invMass);

            // ---- constraints
            var distance = new List<DistanceConstraintData>(asset.DistanceConstraints);
            float stretch = material.StretchCompliance, shear = material.ShearCompliance, volumeCompliance = material.VolumeCompliance;
            int latticeCount = 0, shearCount = 0, linkCount = 0;
            var edgeSet = new HashSet<long>(EdgeKeyComparer.Instance);
            for (int i = 0; i < interiorCount; i++)
            {
                Vec3i c = interiorCells[i];
                int p = surfaceCount + i;
                for (int axis = 0; axis < 3; axis++)
                {
                    int q = Neighbour(grid, cellToParticle, c, axis == 0 ? 1 : 0, axis == 1 ? 1 : 0, axis == 2 ? 1 : 0);
                    if (q < 0) continue;
                    if (!edgeSet.Add(TopologyMesh.EdgeKey(p, q))) continue;
                    distance.Add(new DistanceConstraintData(p, q, Vec3.Distance(rest[p], rest[q]), stretch, DistanceConstraintType.Lattice));
                    latticeCount++;
                }
                if (!settings.LatticeShearConstraints) continue;
                // Three faces per cell in the positive directions; both diagonals when all four corners exist.
                for (int face = 0; face < 3; face++)
                {
                    int f = face * 3;
                    int p10 = Neighbour(grid, cellToParticle, c, FaceU[f], FaceU[f + 1], FaceU[f + 2]);
                    int p01 = Neighbour(grid, cellToParticle, c, FaceV[f], FaceV[f + 1], FaceV[f + 2]);
                    int p11 = Neighbour(grid, cellToParticle, c, FaceU[f] + FaceV[f], FaceU[f + 1] + FaceV[f + 1], FaceU[f + 2] + FaceV[f + 2]);
                    if (p10 < 0 || p01 < 0 || p11 < 0) continue;
                    if (edgeSet.Add(TopologyMesh.EdgeKey(p, p11)))
                    {
                        distance.Add(new DistanceConstraintData(p, p11, Vec3.Distance(rest[p], rest[p11]), shear, DistanceConstraintType.Shear));
                        shearCount++;
                    }
                    if (edgeSet.Add(TopologyMesh.EdgeKey(p10, p01)))
                    {
                        distance.Add(new DistanceConstraintData(p10, p01, Vec3.Distance(rest[p10], rest[p01]), shear, DistanceConstraintType.Shear));
                        shearCount++;
                    }
                }
            }

            // Surface to interior links: the nearest interior particles within a few cells, or the single nearest.
            var hash = new SpatialHash(cell, interiorCount);
            hash.BuildPoints(interiorPos);
            var candidates = new List<int>(64);
            float linkRadius = SurfaceLinkRadiusCells * cell;
            var best = new int[SurfaceLinksPerParticle];
            var bestD = new float[SurfaceLinksPerParticle];
            for (int s = 0; s < surfaceCount; s++)
            {
                int found = NearestInterior(rest[s], interiorPos, hash, linkRadius, candidates, best, bestD, SurfaceLinksPerParticle);
                if (found == 0) { best[0] = BruteForceNearest(rest[s], interiorPos); found = 1; }
                for (int k = 0; k < found; k++)
                {
                    int q = surfaceCount + best[k];
                    if (!edgeSet.Add(TopologyMesh.EdgeKey(s, q))) continue;
                    distance.Add(new DistanceConstraintData(s, q, Vec3.Distance(rest[s], rest[q]), stretch * 2f, DistanceConstraintType.SurfaceToInterior));
                    linkCount++;
                }
            }

            // Tetrahedra: five per full lattice cube with alternating split parity, plus one skin tet per surface triangle.
            var tets = new List<VolumeConstraintData>();
            int cubeTets = 0, skinTets = 0;
            if (settings.GenerateVolumeConstraints)
            {
                var corner = new int[8];
                for (int i = 0; i < interiorCount; i++)
                {
                    Vec3i c = interiorCells[i];
                    bool full = true;
                    for (int k = 0; k < 8 && full; k++)
                    {
                        corner[k] = Neighbour(grid, cellToParticle, c, k & 1, (k >> 1) & 1, (k >> 2) & 1);
                        if (corner[k] < 0) full = false;
                    }
                    if (!full) continue;
                    int parity = (c.x + c.y + c.z) & 1;
                    int[] split = parity == 0 ? CubeSplitEven : CubeSplitOdd;
                    for (int k = 0; k < 5; k++)
                    {
                        if (AddTet(tets, rest, corner[split[k * 4]], corner[split[k * 4 + 1]], corner[split[k * 4 + 2]], corner[split[k * 4 + 3]], volumeCompliance, cell)) cubeTets++;
                    }
                }
                for (int t = 0; t < surfTris.Length; t += 3)
                {
                    int a = surfTris[t], b = surfTris[t + 1], cc = surfTris[t + 2];
                    Vec3 centroid = (rest[a] + rest[b] + rest[cc]) * (1f / 3f);
                    int found = NearestInterior(centroid, interiorPos, hash, linkRadius, candidates, best, bestD, 1);
                    int q = found > 0 ? best[0] : BruteForceNearest(centroid, interiorPos);
                    if (AddTet(tets, rest, a, b, cc, surfaceCount + q, volumeCompliance, cell)) skinTets++;
                }
            }

            // ---- write the asset
            asset.Mode = SimulationMode.Volume;
            asset.RestPositions = rest;
            asset.Flags = flags;
            asset.InverseMass = invMass;
            asset.DistanceConstraints = distance.ToArray();
            asset.VolumeConstraints = tets.ToArray();

            report.InteriorParticles = interiorCount;
            report.TotalParticles = total;
            report.DistanceConstraints = distance.Count;
            report.VolumeConstraints = tets.Count;
            if (report.EnclosedVolume <= 0f) report.EnclosedVolume = enclosedVolume;
            report.Info(Stage, "Volume: " + interiorCount + " interior particles (cell " + cell.ToString("0.####") + ", grid " + grid.Dims + "), " + latticeCount + " lattice, " + shearCount + " shear, " + linkCount + " surface links, " + cubeTets + " cube tets, " + skinTets + " skin tets. Total mass " + MassCalculator.Total(masses).ToString("0.####") + " kg for " + enclosedVolume.ToString("0.######") + " m3.");
        }

        // Corner bit k: x = k & 1, y = (k >> 1) & 1, z = (k >> 2) & 1. Even parity cubes keep the corners 0,3,5,6 as the central tet,
        // odd parity cubes use 1,2,4,7, so faces shared by neighbouring cubes are split along the same diagonal.
        private static readonly int[] CubeSplitEven = { 0, 3, 5, 6, 1, 0, 3, 5, 2, 0, 3, 6, 4, 0, 5, 6, 7, 3, 5, 6 };
        private static readonly int[] CubeSplitOdd = { 1, 2, 4, 7, 0, 1, 2, 4, 3, 1, 2, 7, 5, 1, 4, 7, 6, 2, 4, 7 };
        // The three cube faces touching the cell's minimum corner: XY, XZ and YZ, as (u, v) direction pairs.
        private static readonly int[] FaceU = { 1, 0, 0, 1, 0, 0, 0, 1, 0 };
        private static readonly int[] FaceV = { 0, 1, 0, 0, 0, 1, 0, 0, 1 };

        /// <summary>Cells whose centre is inside, that are not surface cells and lie at least half a cell away from the surface.</summary>
        public static List<Vec3i> SelectInteriorCells(VoxelGrid grid, TriangleBVH bvh)
        {
            var result = new List<Vec3i>(grid.InsideCount);
            float minDistance = grid.CellSize * 0.5f;
            for (int z = 0; z < grid.Dims.z; z++)
                for (int y = 0; y < grid.Dims.y; y++)
                    for (int x = 0; x < grid.Dims.x; x++)
                    {
                        int idx = grid.Index(x, y, z);
                        if (grid.Occupancy[idx] == 0 || grid.SurfaceMask[idx] != 0) continue;
                        // ClosestPoint with a max distance returns -1 when nothing is that close.
                        if (bvh.ClosestPoint(grid.CellCenter(x, y, z), out _, out _, minDistance) >= 0) continue;
                        result.Add(new Vec3i(x, y, z));
                    }
            return result;
        }

        private static int Neighbour(VoxelGrid grid, int[] cellToParticle, Vec3i c, int dx, int dy, int dz)
        {
            int x = c.x + dx, y = c.y + dy, z = c.z + dz;
            if (!grid.InRange(x, y, z)) return -1;
            return cellToParticle[grid.Index(x, y, z)];
        }

        /// <summary>Adds the tet with positive orientation (swaps c and d when the signed volume is negative). Skips near degenerate tets.</summary>
        private static bool AddTet(List<VolumeConstraintData> tets, Vec3[] pos, int a, int b, int c, int d, float compliance, float cell)
        {
            if (a == b || a == c || a == d || b == c || b == d || c == d) return false;
            float v = MathUtil.TetVolume(pos[a], pos[b], pos[c], pos[d]);
            if (v < 0f) { int tmp = c; c = d; d = tmp; v = -v; }
            if (v <= cell * cell * cell * 1e-6f) return false;
            tets.Add(new VolumeConstraintData(a, b, c, d, v, compliance));
            return true;
        }

        /// <summary>Up to k nearest interior particles within radius (sorted by distance). Returns how many were found.</summary>
        private static int NearestInterior(Vec3 p, Vec3[] interiorPos, SpatialHash hash, float radius, List<int> candidates, int[] best, float[] bestD, int k)
        {
            candidates.Clear();
            hash.QuerySphere(p, radius, candidates);
            int found = 0;
            float r2 = radius * radius;
            for (int i = 0; i < candidates.Count; i++)
            {
                int q = candidates[i];
                float d = Vec3.DistanceSq(p, interiorPos[q]);
                if (d > r2) continue;
                bool dup = false;
                for (int j = 0; j < found; j++) if (best[j] == q) { dup = true; break; }
                if (dup) continue;
                // Insertion into the small sorted list.
                int slot = found < k ? found : k - 1;
                if (found == k && d >= bestD[slot]) continue;
                while (slot > 0 && bestD[slot - 1] > d) { best[slot] = best[slot - 1]; bestD[slot] = bestD[slot - 1]; slot--; }
                best[slot] = q; bestD[slot] = d;
                if (found < k) found++;
            }
            return found;
        }

        private static int BruteForceNearest(Vec3 p, Vec3[] pts)
        {
            int best = 0;
            float bestD = float.MaxValue;
            for (int i = 0; i < pts.Length; i++)
            {
                float d = Vec3.DistanceSq(p, pts[i]);
                if (d < bestD) { bestD = d; best = i; }
            }
            return best;
        }

        private static void StoreVoxelDebug(SoftBodyAssetData asset, VoxelGrid grid, BuildSettings settings)
        {
            if (grid == null) return;
            asset.VoxelDimensions = grid.Dims;
            asset.VoxelOrigin = grid.Origin;
            asset.VoxelSize = grid.CellSize;
            asset.VoxelOccupancy = settings.BuildDebugData ? (byte[])grid.Occupancy.Clone() : Array.Empty<byte>();
        }

        private static void Fallback(SoftBodyAssetData asset, bool closed, BuildReport report)
        {
            asset.Mode = SimulationMode.Surface;
            asset.GlobalVolume.Enabled = closed && asset.GlobalVolume.RestVolume > 0f;
            if (!asset.GlobalVolume.Enabled) report.Warn(Stage, "Surface is open, so no global volume constraint is available for the fallback.");
            report.InteriorParticles = 0;
            report.TotalParticles = asset.SurfaceParticleCount;
            report.VolumeConstraints = 0;
        }
    }
}
