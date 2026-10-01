using System;
using System.Collections.Generic;
using Surgeo.Core.Geometry;
using Surgeo.Core.Spatial;

namespace Surgeo.Core.Processing
{
    /// <summary>
    /// Uniform voxel grid over a closed (or nearly closed) surface. Occupancy marks cells whose centre is inside
    /// the surface, SurfaceMask marks cells whose box touches a triangle. The grid keeps one padding cell on every
    /// side, so the outer shell of cells is always outside.
    /// </summary>
    public sealed class VoxelGrid
    {
        public Vec3i Dims;
        public Vec3 Origin;
        public float CellSize;
        /// <summary>1 when the cell centre is inside the surface, else 0. Length = Dims.x * Dims.y * Dims.z.</summary>
        public byte[] Occupancy;
        /// <summary>1 when the cell box intersects at least one triangle bounding box, else 0.</summary>
        public byte[] SurfaceMask;
        public int InsideCount;
        public int SurfaceCount;
        /// <summary>Bounds of the voxelized surface (without padding).</summary>
        public Bounds3 Bounds;

        public int CellCount => Dims.x * Dims.y * Dims.z;
        public int Index(int x, int y, int z) => (z * Dims.y + y) * Dims.x + x;
        public bool InRange(int x, int y, int z) => x >= 0 && y >= 0 && z >= 0 && x < Dims.x && y < Dims.y && z < Dims.z;
        public Vec3 CellCenter(int x, int y, int z) => Origin + new Vec3((x + 0.5f) * CellSize, (y + 0.5f) * CellSize, (z + 0.5f) * CellSize);
        public Vec3 CellMin(int x, int y, int z) => Origin + new Vec3(x * CellSize, y * CellSize, z * CellSize);
        public bool IsInside(int x, int y, int z) => InRange(x, y, z) && Occupancy[Index(x, y, z)] != 0;
        public bool IsSurface(int x, int y, int z) => InRange(x, y, z) && SurfaceMask[Index(x, y, z)] != 0;

        /// <summary>Cell coordinates containing a point (may be out of range).</summary>
        public Vec3i CellOf(Vec3 p)
        {
            float inv = 1f / CellSize;
            return new Vec3i(MathUtil.FloorToInt((p.x - Origin.x) * inv), MathUtil.FloorToInt((p.y - Origin.y) * inv), MathUtil.FloorToInt((p.z - Origin.z) * inv));
        }

        /// <summary>Volume represented by the inside cells.</summary>
        public float InsideVolume => InsideCount * CellSize * CellSize * CellSize;
    }

    /// <summary>
    /// Centre sampling voxelizer. Inside tests use the BVH parity majority vote so small holes and a few
    /// non manifold triangles do not flip whole regions.
    /// </summary>
    public static class Voxelizer
    {
        /// <summary>Hard cap on the number of cells; the cell size grows until the grid fits.</summary>
        public const int MaxCells = 2_000_000;

        /// <summary>Voxelizes with resolutionAlongMaxAxis cells along the largest bounds dimension (plus one padding cell per side).</summary>
        public static VoxelGrid Voxelize(MeshData closedSurface, TriangleBVH bvh, int resolutionAlongMaxAxis, out List<string> notes)
        {
            notes = new List<string>();
            if (closedSurface == null || closedSurface.VertexCount == 0) { notes.Add("Voxelizer: empty mesh."); return EmptyGrid(); }
            Bounds3 bounds = closedSurface.ComputeBounds();
            int res = Math.Max(1, resolutionAlongMaxAxis);
            float cell = MathF.Max(1e-6f, bounds.MaxDimension / res);
            return VoxelizeWithCellSize(closedSurface.Positions, closedSurface.Triangles, bvh, cell, notes);
        }

        /// <summary>Voxelizes with an explicit cell size (used by the volume generator when coarsening to meet a particle budget).</summary>
        public static VoxelGrid VoxelizeWithCellSize(MeshData closedSurface, TriangleBVH bvh, float cellSize, List<string> notes)
        {
            if (closedSurface == null || closedSurface.VertexCount == 0) { notes?.Add("Voxelizer: empty mesh."); return EmptyGrid(); }
            return VoxelizeWithCellSize(closedSurface.Positions, closedSurface.Triangles, bvh, cellSize, notes);
        }

        public static VoxelGrid VoxelizeWithCellSize(Vec3[] positions, int[] triangles, TriangleBVH bvh, float cellSize, List<string> notes)
        {
            if (positions == null || positions.Length == 0 || bvh == null) { notes?.Add("Voxelizer: empty mesh."); return EmptyGrid(); }
            Bounds3 bounds = Bounds3.FromPoints(positions);
            // Respect the cell cap by growing the cell size (cells scale with 1/cell^3).
            Vec3i dims = PlanGrid(bounds, cellSize, out float cell, notes);
            var grid = new VoxelGrid
            {
                CellSize = cell,
                Bounds = bounds,
                Origin = bounds.Min - new Vec3(cell),
                Dims = dims
            };
            int count = grid.CellCount;
            grid.Occupancy = new byte[count];
            grid.SurfaceMask = new byte[count];

            // Surface cells: any triangle bounds overlapping the cell box (conservative, cheap). Tested cell by cell so
            // the per cell query stays local; padding cells can be surface cells only through the bounds epsilon.
            var hits = new List<int>(16);
            var half = new Vec3(cell * 0.5f);
            int inside = 0, surface = 0;
            for (int z = 0; z < grid.Dims.z; z++)
                for (int y = 0; y < grid.Dims.y; y++)
                    for (int x = 0; x < grid.Dims.x; x++)
                    {
                        Vec3 c = grid.CellCenter(x, y, z);
                        int idx = grid.Index(x, y, z);
                        hits.Clear();
                        bvh.QueryBox(new Bounds3(c - half, c + half), hits);
                        if (hits.Count > 0) { grid.SurfaceMask[idx] = 1; surface++; }
                        // Padding cells and cells whose centre lies outside the bounds are outside by construction.
                        if (!bounds.Contains(c)) continue;
                        if (bvh.IsInside(JitteredSample(c, cell, idx))) { grid.Occupancy[idx] = 1; inside++; }
                    }
            grid.InsideCount = inside;
            grid.SurfaceCount = surface;
            if (inside == 0) notes?.Add("Voxelizer: no cell centre is inside the surface (open or very thin mesh).");
            return grid;
        }

        /// <summary>Fraction of a cell by which inside test sample points are displaced from the cell centre.</summary>
        public const float SampleJitter = 0.02f;

        /// <summary>
        /// Cell centres of a regular grid line up with the edges and vertices of axis aligned or symmetric meshes, and
        /// the fixed parity ray directions then graze shared edges (double hits). A tiny deterministic offset breaks
        /// those coincidences without changing which cells count as inside.
        /// </summary>
        public static Vec3 JitteredSample(Vec3 center, float cell, int cellIndex)
        {
            float s = cell * SampleJitter;
            return center + new Vec3((MathUtil.Hash01(cellIndex * 3 + 1) - 0.5f) * s, (MathUtil.Hash01(cellIndex * 3 + 2) - 0.5f) * s, (MathUtil.Hash01(cellIndex * 3 + 3) - 0.5f) * s);
        }

        /// <summary>Grid dimensions (with padding) for a cell size, and the cell size after the cell cap was applied.</summary>
        public static Vec3i PlanGrid(Bounds3 bounds, float requestedCellSize, out float cellSize, List<string> notes)
        {
            Vec3 size = bounds.Size;
            float cell = MathF.Max(1e-6f, requestedCellSize);
            for (int guard = 0; guard < 8; guard++)
            {
                long cells = (long)(CeilCells(size.x, cell) + 2) * (CeilCells(size.y, cell) + 2) * (CeilCells(size.z, cell) + 2);
                if (cells <= MaxCells) break;
                float factor = MathF.Pow(cells / (float)MaxCells, 1f / 3f) * 1.02f;
                float grown = cell * factor;
                notes?.Add("Voxelizer: " + cells + " cells exceed the cap of " + MaxCells + "; cell size increased from " + cell.ToString("0.######") + " to " + grown.ToString("0.######") + ".");
                cell = grown;
            }
            cellSize = cell;
            return new Vec3i(CeilCells(size.x, cell) + 2, CeilCells(size.y, cell) + 2, CeilCells(size.z, cell) + 2);
        }

        private static int CeilCells(float extent, float cell) => Math.Max(1, MathUtil.CeilToInt(extent / cell - 1e-4f));

        private static VoxelGrid EmptyGrid() => new VoxelGrid
        {
            Dims = Vec3i.Zero, Origin = Vec3.Zero, CellSize = 1f, Occupancy = Array.Empty<byte>(), SurfaceMask = Array.Empty<byte>(), Bounds = Bounds3.Empty
        };
    }
}
