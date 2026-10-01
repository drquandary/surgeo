using System;
using System.Collections.Generic;

namespace Surgeo.Core.Spatial
{
    /// <summary>
    /// Uniform grid hash for points and for axis aligned boxes (triangles). Rebuilt in O(n) with no
    /// per query allocations (results are written into caller supplied lists). Used for particle
    /// neighbour queries, welding, blade broad phase and local collision lookups.
    /// </summary>
    public sealed class SpatialHash
    {
        private readonly float _cellSize;
        private readonly float _invCellSize;
        private int[] _cellStart;   // size tableSize + 1
        private int[] _entries;     // item ids sorted by cell
        private int _tableSize;
        private int _itemCount;
        // Scratch for build
        private int[] _itemCell;
        private int[] _boxItemCells; // for boxes: flattened list of (cell, item) pairs
        private int _pairCount;

        public float CellSize => _cellSize;
        public int ItemCount => _itemCount;

        public SpatialHash(float cellSize, int expectedItems = 1024)
        {
            if (cellSize <= 0f) throw new ArgumentException("cellSize must be positive");
            _cellSize = cellSize;
            _invCellSize = 1f / cellSize;
            _tableSize = Math.Max(64, MathUtil.NextPowerOfTwo(expectedItems * 2));
            _cellStart = new int[_tableSize + 1];
            _entries = new int[Math.Max(16, expectedItems)];
            _itemCell = new int[Math.Max(16, expectedItems)];
        }

        public int CellCoord(float v) => MathUtil.FloorToInt(v * _invCellSize);

        public int HashCell(int x, int y, int z)
        {
            unchecked
            {
                int h = (x * 73856093) ^ (y * 19349663) ^ (z * 83492791);
                return h & (_tableSize - 1);
            }
        }

        public int HashPoint(Vec3 p) => HashCell(CellCoord(p.x), CellCoord(p.y), CellCoord(p.z));

        // --------------------------------------------------------------- points

        /// <summary>Builds the hash for the first count points. Item id = array index.</summary>
        public void BuildPoints(Vec3[] points, int count = -1)
        {
            int n = count < 0 ? points.Length : count;
            _itemCount = n;
            EnsureTable(n);
            if (_itemCell.Length < n) _itemCell = new int[n];
            if (_entries.Length < n) _entries = new int[n];
            Array.Clear(_cellStart, 0, _cellStart.Length);
            for (int i = 0; i < n; i++)
            {
                int h = HashPoint(points[i]);
                _itemCell[i] = h;
                _cellStart[h]++;
            }
            // Prefix sum
            int acc = 0;
            for (int c = 0; c < _tableSize; c++) { int v = _cellStart[c]; _cellStart[c] = acc; acc += v; }
            _cellStart[_tableSize] = acc;
            // Fill (use cellStart as cursor, then shift)
            for (int i = 0; i < n; i++) _entries[_cellStart[_itemCell[i]]++] = i;
            for (int c = _tableSize; c > 0; c--) _cellStart[c] = _cellStart[c - 1];
            _cellStart[0] = 0;
            _pairCount = 0;
        }

        /// <summary>Appends ids of all items whose cell intersects the sphere's cell range. Caller filters by distance.</summary>
        public void QuerySphere(Vec3 center, float radius, List<int> result)
        {
            QueryBox(center - new Vec3(radius), center + new Vec3(radius), result);
        }

        /// <summary>Appends ids of all items in cells overlapping the box. May contain duplicates for box items.</summary>
        public void QueryBox(Vec3 min, Vec3 max, List<int> result)
        {
            int x0 = CellCoord(min.x), y0 = CellCoord(min.y), z0 = CellCoord(min.z);
            int x1 = CellCoord(max.x), y1 = CellCoord(max.y), z1 = CellCoord(max.z);
            // Guard against giant queries hashing the whole table repeatedly.
            long cells = (long)(x1 - x0 + 1) * (y1 - y0 + 1) * (z1 - z0 + 1);
            if (cells > _tableSize)
            {
                for (int c = 0; c < _tableSize; c++)
                    for (int i = _cellStart[c]; i < _cellStart[c + 1]; i++) result.Add(_entries[i]);
                return;
            }
            for (int x = x0; x <= x1; x++)
                for (int y = y0; y <= y1; y++)
                    for (int z = z0; z <= z1; z++)
                    {
                        int h = HashCell(x, y, z);
                        for (int i = _cellStart[h]; i < _cellStart[h + 1]; i++) result.Add(_entries[i]);
                    }
        }

        // --------------------------------------------------------------- boxes

        /// <summary>Builds the hash for boxes (for example triangle AABBs). Each box is inserted into every cell it overlaps.</summary>
        public void BuildBoxes(Bounds3[] boxes, int count = -1)
        {
            int n = count < 0 ? boxes.Length : count;
            _itemCount = n;
            // First pass: count pairs.
            int pairs = 0;
            for (int i = 0; i < n; i++) pairs += CellSpan(boxes[i]);
            EnsureTable(Math.Max(n, pairs / 2));
            if (_boxItemCells == null || _boxItemCells.Length < pairs * 2) _boxItemCells = new int[Math.Max(32, pairs * 2)];
            if (_entries.Length < pairs) _entries = new int[pairs];
            Array.Clear(_cellStart, 0, _cellStart.Length);
            int k = 0;
            for (int i = 0; i < n; i++)
            {
                var b = boxes[i];
                int x0 = CellCoord(b.Min.x), y0 = CellCoord(b.Min.y), z0 = CellCoord(b.Min.z);
                int x1 = CellCoord(b.Max.x), y1 = CellCoord(b.Max.y), z1 = CellCoord(b.Max.z);
                for (int x = x0; x <= x1; x++)
                    for (int y = y0; y <= y1; y++)
                        for (int z = z0; z <= z1; z++)
                        {
                            int h = HashCell(x, y, z);
                            _boxItemCells[k++] = h; _boxItemCells[k++] = i;
                            _cellStart[h]++;
                        }
            }
            _pairCount = k / 2;
            int acc = 0;
            for (int c = 0; c < _tableSize; c++) { int v = _cellStart[c]; _cellStart[c] = acc; acc += v; }
            _cellStart[_tableSize] = acc;
            for (int p = 0; p < _pairCount; p++) _entries[_cellStart[_boxItemCells[p * 2]]++] = _boxItemCells[p * 2 + 1];
            for (int c = _tableSize; c > 0; c--) _cellStart[c] = _cellStart[c - 1];
            _cellStart[0] = 0;
        }

        private int CellSpan(Bounds3 b)
        {
            int sx = CellCoord(b.Max.x) - CellCoord(b.Min.x) + 1;
            int sy = CellCoord(b.Max.y) - CellCoord(b.Min.y) + 1;
            int sz = CellCoord(b.Max.z) - CellCoord(b.Min.z) + 1;
            return sx * sy * sz;
        }

        private void EnsureTable(int items)
        {
            int want = Math.Max(64, MathUtil.NextPowerOfTwo(Math.Max(1, items) * 2));
            if (want != _tableSize)
            {
                _tableSize = want;
                _cellStart = new int[_tableSize + 1];
            }
        }

        /// <summary>Appends unique ids from a box query using a caller supplied stamp array (length >= item count).</summary>
        public void QueryBoxUnique(Vec3 min, Vec3 max, List<int> result, int[] stamps, int stamp)
        {
            int start = result.Count;
            QueryBox(min, max, result);
            int w = start;
            for (int i = start; i < result.Count; i++)
            {
                int id = result[i];
                if (stamps[id] == stamp) continue;
                stamps[id] = stamp;
                result[w++] = id;
            }
            result.RemoveRange(w, result.Count - w);
        }

        /// <summary>Suggested cell size: about twice the average edge length so a query touches few cells.</summary>
        public static float SuggestCellSize(Geometry.MeshData mesh, float multiplier = 2f)
        {
            int n = mesh.TriangleCount;
            if (n == 0) return 0.05f;
            double sum = 0; int cnt = 0;
            int step = Math.Max(1, n / 2000);
            for (int t = 0; t < n; t += step)
            {
                mesh.GetTriangle(t, out int a, out int b, out int c);
                sum += Vec3.Distance(mesh.Positions[a], mesh.Positions[b]);
                sum += Vec3.Distance(mesh.Positions[b], mesh.Positions[c]);
                sum += Vec3.Distance(mesh.Positions[c], mesh.Positions[a]);
                cnt += 3;
            }
            float avg = cnt > 0 ? (float)(sum / cnt) : 0.05f;
            return Math.Max(1e-4f, avg * multiplier);
        }
    }
}
