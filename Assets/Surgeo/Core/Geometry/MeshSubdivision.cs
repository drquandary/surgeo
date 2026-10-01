using System;
using System.Collections.Generic;

namespace Surgeo.Core.Geometry
{
    /// <summary>
    /// Flat midpoint subdivision: every triangle becomes four, with one new vertex in the middle of each edge (shared
    /// by the two triangles of the edge). The surface does not move: new vertices lie exactly on the old edges, so an
    /// open border still matches the border of the mesh it was cut from (no gap at a seam). Normals and UVs of the new
    /// vertices are the normalized mean and the mean of the edge ends, so shading stays that of the source mesh.
    /// Used to give a coarse scan patch (BodyParts3D skin, about 1 cm edges) enough vertices for a clean incision.
    /// </summary>
    public static class MeshSubdivision
    {
        /// <summary>A new mesh after <paramref name="levels"/> rounds (each multiplies the triangle count by four). levels 0 returns a clone.</summary>
        public static MeshData Midpoint(MeshData source, int levels = 1, string name = null)
        {
            if (source == null) throw new ArgumentNullException(nameof(source));
            if (levels < 0) throw new ArgumentOutOfRangeException(nameof(levels));
            MeshData mesh = source.Clone();
            for (int l = 0; l < levels; l++) mesh = MidpointOnce(mesh);
            if (name != null) mesh.Name = name;
            return mesh;
        }

        private static MeshData MidpointOnce(MeshData s)
        {
            bool hasNormals = s.HasNormals, hasUVs = s.HasUVs;
            var positions = new List<Vec3>(s.Positions);
            var normals = hasNormals ? new List<Vec3>(s.Normals) : null;
            var uvs = hasUVs ? new List<Vec2>(s.UVs) : null;
            var midpoints = new Dictionary<long, int>(s.TriangleCount * 2);

            int Mid(int a, int b)
            {
                long key = a < b ? ((long)a << 32) | (uint)b : ((long)b << 32) | (uint)a;
                if (midpoints.TryGetValue(key, out int v)) return v;
                v = positions.Count;
                positions.Add((s.Positions[a] + s.Positions[b]) * 0.5f);
                if (hasNormals)
                {
                    Vec3 n = s.Normals[a] + s.Normals[b];
                    float len = n.Length;
                    normals.Add(len > 1e-12f ? n * (1f / len) : s.Normals[a]);
                }
                if (hasUVs) uvs.Add((s.UVs[a] + s.UVs[b]) * 0.5f);
                midpoints[key] = v;
                return v;
            }

            int triCount = s.TriangleCount;
            var tris = new int[triCount * 12];
            for (int t = 0; t < triCount; t++)
            {
                int a = s.Triangles[t * 3], b = s.Triangles[t * 3 + 1], c = s.Triangles[t * 3 + 2];
                int ab = Mid(a, b), bc = Mid(b, c), ca = Mid(c, a);
                int o = t * 12;
                // Same winding as (a, b, c) for all four.
                tris[o] = a; tris[o + 1] = ab; tris[o + 2] = ca;
                tris[o + 3] = ab; tris[o + 4] = b; tris[o + 5] = bc;
                tris[o + 6] = ca; tris[o + 7] = bc; tris[o + 8] = c;
                tris[o + 9] = ab; tris[o + 10] = bc; tris[o + 11] = ca;
            }

            var result = new MeshData(positions.ToArray(), tris, s.Name);
            if (hasNormals) result.Normals = normals.ToArray();
            if (hasUVs) result.UVs = uvs.ToArray();
            if (s.SubMeshes != null && s.SubMeshes.Length > 0)
            {
                // Triangles stay in source order (four per source triangle), so every range simply scales by four.
                var ranges = new SubMeshRange[s.SubMeshes.Length];
                for (int i = 0; i < ranges.Length; i++)
                    ranges[i] = new SubMeshRange(s.SubMeshes[i].IndexStart * 4, s.SubMeshes[i].IndexCount * 4, s.SubMeshes[i].MaterialIndex);
                result.SubMeshes = ranges;
            }
            if (s.TriangleSubMeshIds != null && s.TriangleSubMeshIds.Length == triCount)
            {
                var ids = new int[triCount * 4];
                for (int t = 0; t < triCount; t++) ids[t * 4] = ids[t * 4 + 1] = ids[t * 4 + 2] = ids[t * 4 + 3] = s.TriangleSubMeshIds[t];
                result.TriangleSubMeshIds = ids;
            }
            return result;
        }
    }
}
