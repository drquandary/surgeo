using System;
using System.Collections.Generic;

namespace Surgeo.Core.Geometry
{
    /// <summary>A contiguous range of triangle indices that shares one material.</summary>
    [Serializable]
    public struct SubMeshRange
    {
        /// <summary>First index into Triangles (multiple of 3).</summary>
        public int IndexStart;
        /// <summary>Number of indices (multiple of 3).</summary>
        public int IndexCount;
        /// <summary>Material slot of the source renderer.</summary>
        public int MaterialIndex;
        public int TriangleStart => IndexStart / 3;
        public int TriangleCount => IndexCount / 3;
        public SubMeshRange(int indexStart, int indexCount, int materialIndex)
        {
            IndexStart = indexStart; IndexCount = indexCount; MaterialIndex = materialIndex;
        }
    }

    /// <summary>
    /// Engine independent triangle mesh container. This is the representation every stage of the
    /// pipeline works with. Positions are always in the mesh's own local space.
    /// </summary>
    [Serializable]
    public class MeshData
    {
        public string Name = "mesh";
        public Vec3[] Positions = Array.Empty<Vec3>();
        /// <summary>May be null when the source had no normals.</summary>
        public Vec3[] Normals;
        /// <summary>May be null when the source had no UVs.</summary>
        public Vec2[] UVs;
        public int[] Triangles = Array.Empty<int>();
        /// <summary>At least one range covering all triangles. Ranges must be contiguous and in order.</summary>
        public SubMeshRange[] SubMeshes = Array.Empty<SubMeshRange>();

        /// <summary>
        /// Optional per triangle material/submesh id (length = TriangleCount). Filled on demand by <see cref="ComputeTriangleSubMeshIds"/>.
        /// Kept as a separate array so topology edits can carry material ids along without rebuilding ranges every time.
        /// </summary>
        public int[] TriangleSubMeshIds;

        public MeshData() { }

        public MeshData(Vec3[] positions, int[] triangles, string name = "mesh")
        {
            Name = name;
            Positions = positions;
            Triangles = triangles;
            SubMeshes = new[] { new SubMeshRange(0, triangles.Length, 0) };
        }

        public int VertexCount => Positions.Length;
        public int TriangleCount => Triangles.Length / 3;
        public bool HasNormals => Normals != null && Normals.Length == Positions.Length;
        public bool HasUVs => UVs != null && UVs.Length == Positions.Length;
        public int SubMeshCount => SubMeshes == null ? 0 : SubMeshes.Length;

        public void GetTriangle(int t, out int a, out int b, out int c)
        {
            int i = t * 3;
            a = Triangles[i]; b = Triangles[i + 1]; c = Triangles[i + 2];
        }

        public Vec3 TriangleNormal(int t)
        {
            GetTriangle(t, out int a, out int b, out int c);
            return MathUtil.TriangleNormal(Positions[a], Positions[b], Positions[c]);
        }

        public float TriangleArea(int t)
        {
            GetTriangle(t, out int a, out int b, out int c);
            return MathUtil.TriangleArea(Positions[a], Positions[b], Positions[c]);
        }

        public Vec3 TriangleCentroid(int t)
        {
            GetTriangle(t, out int a, out int b, out int c);
            return (Positions[a] + Positions[b] + Positions[c]) * (1f / 3f);
        }

        public Bounds3 ComputeBounds() => Bounds3.FromPoints(Positions);

        public float TotalArea()
        {
            float sum = 0f;
            int n = TriangleCount;
            for (int t = 0; t < n; t++) sum += TriangleArea(t);
            return sum;
        }

        /// <summary>Signed volume via divergence theorem. Only meaningful for closed meshes with consistent winding.</summary>
        public float SignedVolume()
        {
            double sum = 0.0;
            int n = TriangleCount;
            for (int t = 0; t < n; t++)
            {
                GetTriangle(t, out int a, out int b, out int c);
                sum += MathUtil.TetVolume(Vec3.Zero, Positions[a], Positions[b], Positions[c]);
            }
            return (float)sum;
        }

        /// <summary>Ensures SubMeshes covers all triangles. Creates a single range when missing.</summary>
        public void EnsureSubMeshes()
        {
            if (SubMeshes == null || SubMeshes.Length == 0)
            {
                SubMeshes = new[] { new SubMeshRange(0, Triangles.Length, 0) };
                return;
            }
            int covered = 0;
            for (int i = 0; i < SubMeshes.Length; i++) covered += SubMeshes[i].IndexCount;
            if (covered != Triangles.Length)
            {
                // Last range absorbs the difference; keeps material assignments of earlier ranges intact.
                var last = SubMeshes[SubMeshes.Length - 1];
                last.IndexCount = Math.Max(0, Triangles.Length - last.IndexStart);
                SubMeshes[SubMeshes.Length - 1] = last;
            }
        }

        /// <summary>Fills TriangleSubMeshIds from SubMeshes (index of the range, not the material slot).</summary>
        public int[] ComputeTriangleSubMeshIds()
        {
            EnsureSubMeshes();
            var ids = new int[TriangleCount];
            for (int s = 0; s < SubMeshes.Length; s++)
            {
                var r = SubMeshes[s];
                int t0 = r.TriangleStart, t1 = t0 + r.TriangleCount;
                for (int t = t0; t < t1 && t < ids.Length; t++) ids[t] = s;
            }
            TriangleSubMeshIds = ids;
            return ids;
        }

        /// <summary>
        /// Rebuilds contiguous SubMeshes ranges from TriangleSubMeshIds by stable sorting triangles by submesh id.
        /// Call after topology edits that added triangles with ids. Preserves material index of each submesh.
        /// </summary>
        public void RebuildSubMeshesFromIds(int subMeshCount, int[] materialIndices = null)
        {
            if (TriangleSubMeshIds == null || TriangleSubMeshIds.Length != TriangleCount)
            {
                SubMeshes = new[] { new SubMeshRange(0, Triangles.Length, 0) };
                return;
            }
            int n = TriangleCount;
            var counts = new int[subMeshCount];
            for (int t = 0; t < n; t++) counts[MathUtil.Clamp(TriangleSubMeshIds[t], 0, subMeshCount - 1)]++;
            var starts = new int[subMeshCount];
            int acc = 0;
            for (int s = 0; s < subMeshCount; s++) { starts[s] = acc; acc += counts[s]; }
            var newTris = new int[Triangles.Length];
            var newIds = new int[n];
            var cursor = (int[])starts.Clone();
            for (int t = 0; t < n; t++)
            {
                int s = MathUtil.Clamp(TriangleSubMeshIds[t], 0, subMeshCount - 1);
                int dst = cursor[s]++;
                newTris[dst * 3] = Triangles[t * 3];
                newTris[dst * 3 + 1] = Triangles[t * 3 + 1];
                newTris[dst * 3 + 2] = Triangles[t * 3 + 2];
                newIds[dst] = s;
            }
            Triangles = newTris;
            TriangleSubMeshIds = newIds;
            SubMeshes = new SubMeshRange[subMeshCount];
            for (int s = 0; s < subMeshCount; s++)
            {
                int mat = materialIndices != null && s < materialIndices.Length ? materialIndices[s] : s;
                SubMeshes[s] = new SubMeshRange(starts[s] * 3, counts[s] * 3, mat);
            }
        }

        /// <summary>Area weighted smooth vertex normals.</summary>
        public void RecalculateNormals()
        {
            var n = new Vec3[Positions.Length];
            int tc = TriangleCount;
            for (int t = 0; t < tc; t++)
            {
                GetTriangle(t, out int a, out int b, out int c);
                Vec3 fn = MathUtil.TriangleNormalRaw(Positions[a], Positions[b], Positions[c]);
                n[a] += fn; n[b] += fn; n[c] += fn;
            }
            for (int i = 0; i < n.Length; i++) n[i] = n[i].Normalized;
            Normals = n;
        }

        public MeshData Clone()
        {
            var m = new MeshData
            {
                Name = Name,
                Positions = (Vec3[])Positions.Clone(),
                Normals = Normals == null ? null : (Vec3[])Normals.Clone(),
                UVs = UVs == null ? null : (Vec2[])UVs.Clone(),
                Triangles = (int[])Triangles.Clone(),
                SubMeshes = SubMeshes == null ? null : (SubMeshRange[])SubMeshes.Clone(),
                TriangleSubMeshIds = TriangleSubMeshIds == null ? null : (int[])TriangleSubMeshIds.Clone()
            };
            return m;
        }

        /// <summary>Applies an affine transform to positions (and rotates normals).</summary>
        public void Transform(Transform3 xf)
        {
            for (int i = 0; i < Positions.Length; i++) Positions[i] = xf.TransformPoint(Positions[i]);
            if (HasNormals)
            {
                // Normals transform with the inverse transpose of the linear part.
                if (xf.Linear.TryInverse(out Mat3 inv))
                {
                    Mat3 it = inv.Transposed;
                    for (int i = 0; i < Normals.Length; i++) Normals[i] = (it * Normals[i]).Normalized;
                }
            }
        }

        /// <summary>
        /// Reverses the order of every triangle and keeps the normals. Use after <see cref="Transform"/> with a linear
        /// part whose determinant is negative (a mirror, or a change between right and left handed axes): the
        /// transformed normals already point the right way, only the winding needs to follow.
        /// </summary>
        public void FlipTriangleOrder()
        {
            for (int i = 0; i < Triangles.Length; i += 3)
            {
                int tmp = Triangles[i + 1]; Triangles[i + 1] = Triangles[i + 2]; Triangles[i + 2] = tmp;
            }
        }

        /// <summary>Flips winding of every triangle (and negates normals).</summary>
        public void FlipWinding()
        {
            for (int i = 0; i < Triangles.Length; i += 3)
            {
                int tmp = Triangles[i + 1]; Triangles[i + 1] = Triangles[i + 2]; Triangles[i + 2] = tmp;
            }
            if (HasNormals) for (int i = 0; i < Normals.Length; i++) Normals[i] = -Normals[i];
        }

        /// <summary>Returns true when every index is inside the vertex range and the index count is a multiple of 3.</summary>
        public bool ValidateIndices(out string error)
        {
            error = null;
            if (Triangles.Length % 3 != 0) { error = "Index count " + Triangles.Length + " is not a multiple of 3."; return false; }
            int vc = Positions.Length;
            for (int i = 0; i < Triangles.Length; i++)
            {
                if (Triangles[i] < 0 || Triangles[i] >= vc) { error = "Index " + Triangles[i] + " at position " + i + " is outside vertex range 0.." + (vc - 1) + "."; return false; }
            }
            for (int i = 0; i < Positions.Length; i++)
            {
                if (!Positions[i].IsFinite) { error = "Vertex " + i + " has a NaN or infinite coordinate."; return false; }
            }
            return true;
        }

        /// <summary>Builds a mesh from lists (helper for generators).</summary>
        public static MeshData FromLists(List<Vec3> positions, List<int> triangles, string name = "mesh")
        {
            return new MeshData(positions.ToArray(), triangles.ToArray(), name);
        }

        /// <summary>Extracts a subset of triangles into a new mesh (compacts vertices).</summary>
        public MeshData ExtractTriangles(IList<int> triangleIndices, string name = null)
        {
            var remap = new Dictionary<int, int>();
            var pos = new List<Vec3>();
            var nrm = HasNormals ? new List<Vec3>() : null;
            var uv = HasUVs ? new List<Vec2>() : null;
            var tris = new List<int>(triangleIndices.Count * 3);
            var ids = TriangleSubMeshIds != null ? new List<int>() : null;
            for (int k = 0; k < triangleIndices.Count; k++)
            {
                int t = triangleIndices[k];
                for (int j = 0; j < 3; j++)
                {
                    int v = Triangles[t * 3 + j];
                    if (!remap.TryGetValue(v, out int nv))
                    {
                        nv = pos.Count;
                        remap[v] = nv;
                        pos.Add(Positions[v]);
                        nrm?.Add(Normals[v]);
                        uv?.Add(UVs[v]);
                    }
                    tris.Add(nv);
                }
                ids?.Add(TriangleSubMeshIds[t]);
            }
            var m = new MeshData(pos.ToArray(), tris.ToArray(), name ?? Name);
            if (nrm != null) m.Normals = nrm.ToArray();
            if (uv != null) m.UVs = uv.ToArray();
            if (ids != null) m.TriangleSubMeshIds = ids.ToArray();
            return m;
        }

        public override string ToString() => Name + " (" + VertexCount + " verts, " + TriangleCount + " tris, " + SubMeshCount + " submeshes)";
    }
}
