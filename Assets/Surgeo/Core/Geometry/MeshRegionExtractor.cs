using System;
using System.Collections.Generic;

namespace Surgeo.Core.Geometry
{
    /// <summary>
    /// Cuts a region out of a large mesh by geometry alone: a triangle belongs to the region when its centroid lies
    /// inside the box. Used by the surgery demo to lift an abdomen patch out of the whole body skin, and by anyone who
    /// wants to physicalize only part of a scan. Pure <see cref="MeshData"/> work: the result is a compact copy
    /// (<see cref="MeshData.ExtractTriangles"/>), the source is never modified.
    /// </summary>
    public static class MeshRegionExtractor
    {
        /// <summary>Appends the indices of the triangles whose centroid is inside the box (in triangle order). Returns how many were added.</summary>
        public static int CollectTrianglesInBounds(MeshData source, Bounds3 box, List<int> result)
        {
            if (source == null) throw new ArgumentNullException(nameof(source));
            if (result == null) throw new ArgumentNullException(nameof(result));
            int start = result.Count;
            if (!box.IsValid || source.Positions == null || source.Triangles == null) return 0;
            int vertexCount = source.Positions.Length;
            int triangleCount = source.TriangleCount;
            for (int t = 0; t < triangleCount; t++)
            {
                int a = source.Triangles[t * 3], b = source.Triangles[t * 3 + 1], c = source.Triangles[t * 3 + 2];
                if (a < 0 || b < 0 || c < 0 || a >= vertexCount || b >= vertexCount || c >= vertexCount) continue;
                Vec3 centroid = (source.Positions[a] + source.Positions[b] + source.Positions[c]) * (1f / 3f);
                if (!centroid.IsFinite) continue;
                if (box.Contains(centroid)) result.Add(t);
            }
            return result.Count - start;
        }

        /// <summary>
        /// A new mesh holding only the triangles whose centroid lies inside the box. Vertices are compacted, normals,
        /// UVs and TriangleSubMeshIds survive, and the submesh ranges are rebuilt from the ids when the source had several
        /// submeshes. An empty region gives a mesh with zero triangles (never null).
        /// </summary>
        public static MeshData ExtractByBounds(MeshData source, Bounds3 box, string name = null)
        {
            if (source == null) throw new ArgumentNullException(nameof(source));
            var keep = new List<int>();
            CollectTrianglesInBounds(source, box, keep);
            string resultName = name ?? (source.Name + "_region");
            if (keep.Count == 0)
            {
                var empty = new MeshData(Array.Empty<Vec3>(), Array.Empty<int>(), resultName);
                return empty;
            }
            bool hadIds = source.TriangleSubMeshIds != null && source.TriangleSubMeshIds.Length == source.TriangleCount;
            if (!hadIds && source.SubMeshCount > 1) source.ComputeTriangleSubMeshIds();
            MeshData region = source.ExtractTriangles(keep, resultName);
            if (region.TriangleSubMeshIds != null && source.SubMeshCount > 1)
            {
                var materials = new int[source.SubMeshCount];
                for (int s = 0; s < materials.Length; s++) materials[s] = source.SubMeshes[s].MaterialIndex;
                region.RebuildSubMeshesFromIds(source.SubMeshCount, materials);
            }
            if (!hadIds && source.SubMeshCount > 1) source.TriangleSubMeshIds = null; // leave the source exactly as it was
            return region;
        }

        /// <summary>
        /// Splits a mesh in two by a test on each triangle's centroid: <paramref name="inside"/> gets the triangles the
        /// test accepts, <paramref name="outside"/> all the others. Both are compact single submesh copies with the
        /// source normals and UVs; the vertices on the border between them have the same positions in both, so the two
        /// parts meet without a gap (a window cut out of a skin and the skin with the hole). Returns the inside count.
        /// </summary>
        public static int Split(MeshData source, Func<Vec3, bool> centroidInside, out MeshData inside, out MeshData outside, string insideName = null, string outsideName = null)
        {
            if (source == null) throw new ArgumentNullException(nameof(source));
            if (centroidInside == null) throw new ArgumentNullException(nameof(centroidInside));
            return SplitTriangles(source, t =>
            {
                Vec3 centroid = source.TriangleCentroid(t);
                return centroid.IsFinite && centroidInside(centroid);
            }, out inside, out outside, insideName, outsideName);
        }

        /// <summary>As <see cref="Split(MeshData, Func{Vec3, bool}, out MeshData, out MeshData, string, string)"/> with a test on the triangle index (centroid, normal, anything).</summary>
        public static int SplitTriangles(MeshData source, Func<int, bool> triangleInside, out MeshData inside, out MeshData outside, string insideName = null, string outsideName = null)
        {
            if (source == null) throw new ArgumentNullException(nameof(source));
            if (triangleInside == null) throw new ArgumentNullException(nameof(triangleInside));
            var inList = new List<int>();
            var outList = new List<int>();
            int vertexCount = source.VertexCount;
            for (int t = 0; t < source.TriangleCount; t++)
            {
                int a = source.Triangles[t * 3], b = source.Triangles[t * 3 + 1], c = source.Triangles[t * 3 + 2];
                if (a < 0 || b < 0 || c < 0 || a >= vertexCount || b >= vertexCount || c >= vertexCount) continue;
                if (triangleInside(t)) inList.Add(t); else outList.Add(t);
            }
            inside = Compact(source, inList, insideName ?? (source.Name + "_inside"));
            outside = Compact(source, outList, outsideName ?? (source.Name + "_outside"));
            return inList.Count;
        }

        private static MeshData Compact(MeshData source, List<int> triangles, string name)
        {
            if (triangles.Count == 0) return new MeshData(Array.Empty<Vec3>(), Array.Empty<int>(), name);
            MeshData m = source.ExtractTriangles(triangles, name);
            m.TriangleSubMeshIds = null;
            m.SubMeshes = new[] { new SubMeshRange(0, m.Triangles.Length, 0) };
            return m;
        }

        /// <summary>
        /// A box that spans the full extent of the mesh on every axis except that a band of <paramref name="bandSize"/>
        /// around <paramref name="bandCenter"/> is kept on <paramref name="bandAxis"/> (0 = x, 1 = y, 2 = z), and only the
        /// half toward <paramref name="halfSign"/> (the sign of the kept side, 0 keeps both halves) on <paramref name="halfAxis"/>.
        /// Convenience for "a 300 mm tall band around this height, front half only".
        /// </summary>
        public static Bounds3 BandBox(Bounds3 full, int bandAxis, float bandCenter, float bandSize, int halfAxis, float halfSign)
        {
            if (!full.IsValid) return full;
            Vec3 min = full.Min, max = full.Max;
            float half = MathF.Abs(bandSize) * 0.5f;
            SetAxis(ref min, bandAxis, MathF.Max(GetAxis(min, bandAxis), bandCenter - half));
            SetAxis(ref max, bandAxis, MathF.Min(GetAxis(max, bandAxis), bandCenter + half));
            if (halfSign != 0f && halfAxis >= 0 && halfAxis <= 2)
            {
                float mid = (GetAxis(full.Min, halfAxis) + GetAxis(full.Max, halfAxis)) * 0.5f;
                if (halfSign > 0f) SetAxis(ref min, halfAxis, mid); else SetAxis(ref max, halfAxis, mid);
            }
            return new Bounds3(min, max);
        }

        private static float GetAxis(Vec3 v, int axis) => axis == 0 ? v.x : (axis == 1 ? v.y : v.z);

        private static void SetAxis(ref Vec3 v, int axis, float value)
        {
            if (axis == 0) v.x = value; else if (axis == 1) v.y = value; else v.z = value;
        }
    }
}
