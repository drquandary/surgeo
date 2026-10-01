using System;
using System.Collections.Generic;
using Surgeo.Core.Geometry;
using Surgeo.Core.Spatial;
using Surgeo.Core.Topology;

namespace Surgeo.Core.Tissue
{
    /// <summary>
    /// A clean closed surface for a solid organ (<see cref="SolidTissueModel"/>). Anatomy meshes (BodyParts3D) are
    /// coarse, have small holes and very uneven triangles; a cuttable surface needs a closed manifold with even
    /// triangles. <see cref="ShrinkWrap"/> wraps an icosphere onto the source: first along rays from the centre
    /// (a star shaped start), then alternately pulled to the nearest point of the source and relaxed along the surface
    /// (tangential smoothing keeps the triangles even). The result has sphere topology (genus 0): a concave notch such
    /// as the renal hilum is bridged where it is narrower than the triangles, and holes in the source are closed.
    /// <see cref="Distance"/> measures how closely the wrap follows the source.
    /// </summary>
    public static class OrganSurface
    {
        /// <summary>Wraps a closed icosphere with edges about edgeLength onto source. The result is wound outward.</summary>
        public static MeshData ShrinkWrap(MeshData source, float edgeLength, int iterations = 80)
        {
            if (source == null || source.VertexCount < 4 || source.TriangleCount < 4) throw new ArgumentException("The source mesh is empty.");
            if (!(edgeLength > 0f)) throw new ArgumentException("Edge length must be positive.");
            var bvh = new TriangleBVH(source.Positions, source.Triangles);
            // Area weighted centre and area of the source.
            Vec3 centre = Vec3.Zero;
            double area = 0;
            int[] tri = source.Triangles;
            for (int t = 0; t + 2 < tri.Length; t += 3)
            {
                Vec3 a = source.Positions[tri[t]], b = source.Positions[tri[t + 1]], c = source.Positions[tri[t + 2]];
                float ar = 0.5f * Vec3.Cross(b - a, c - a).Length;
                centre += (a + b + c) * (ar / 3f);
                area += ar;
            }
            centre *= (float)(1.0 / Math.Max(area, 1e-20));
            float radius = 0f;
            foreach (Vec3 p in source.Positions) radius = Math.Max(radius, Vec3.Distance(p, centre));
            // Enough vertices for triangles of about edgeLength on the source's area: 10 * 4^k + 2 vertices.
            double wantTriangles = area / (0.433 * edgeLength * edgeLength);
            int k = 0;
            while (20.0 * Math.Pow(4, k) < wantTriangles && k < 7) k++;
            MeshData ico = ProceduralMeshes.IcoSphere(1f, k, "wrap");
            int n = ico.VertexCount;
            var pos = new Vec3[n];
            var dirs = new Vec3[n];
            // Star shaped start: along each direction from the centre, the farthest crossing of the source.
            for (int i = 0; i < n; i++)
            {
                Vec3 d = ico.Positions[i].Normalized;
                dirs[i] = d;
                float far = 0f;
                Vec3 o = centre;
                float travelled = 0f;
                for (int hop = 0; hop < 16; hop++)
                {
                    if (bvh.Raycast(o, d, out float t, 4f * radius) < 0) break;
                    travelled += t;
                    far = travelled;
                    float eps = 1e-4f * radius;
                    o = centre + d * (travelled + eps);
                    travelled += eps;
                }
                pos[i] = centre + d * (far > 0f ? far : radius * 0.5f);
            }
            var topo = TopologyMesh.Build(n, ico.Triangles);
            var nb = new List<int>[n];
            for (int i = 0; i < n; i++) { nb[i] = new List<int>(8); topo.GetVertexNeighbours(i, nb[i]); }
            var next = new Vec3[n];
            var normals = new Vec3[n];
            for (int it = 0; it < iterations; it++)
            {
                VertexNormals(pos, ico.Triangles, normals);
                float pull = it < iterations / 2 ? 0.5f : 1f;
                for (int i = 0; i < n; i++)
                {
                    // Tangential relaxation toward the centroid of the neighbours.
                    Vec3 c = Vec3.Zero;
                    foreach (int j in nb[i]) c += pos[j];
                    c *= 1f / nb[i].Count;
                    Vec3 move = c - pos[i];
                    Vec3 nrm = normals[i];
                    move -= nrm * Vec3.Dot(move, nrm);
                    Vec3 p = pos[i] + move * 0.6f;
                    // Pull to the source.
                    if (bvh.ClosestPoint(p, out Vec3 q, out _) >= 0) p += (q - p) * pull;
                    next[i] = p;
                }
                Array.Copy(next, pos, n);
            }
            var result = new MeshData(pos, (int[])ico.Triangles.Clone(), (source.Name ?? "organ") + "_wrap");
            // Wind outward: the signed volume must be positive.
            double vol = 0;
            int[] rt = result.Triangles;
            for (int t = 0; t + 2 < rt.Length; t += 3) vol += Vec3.Dot(pos[rt[t]] - centre, Vec3.Cross(pos[rt[t + 1]] - centre, pos[rt[t + 2]] - centre));
            if (vol < 0) for (int t = 0; t + 2 < rt.Length; t += 3) { int tmp = rt[t + 1]; rt[t + 1] = rt[t + 2]; rt[t + 2] = tmp; }
            return result;
        }

        private static void VertexNormals(Vec3[] pos, int[] tris, Vec3[] normals)
        {
            Array.Clear(normals, 0, normals.Length);
            for (int t = 0; t + 2 < tris.Length; t += 3)
            {
                Vec3 a = pos[tris[t]], b = pos[tris[t + 1]], c = pos[tris[t + 2]];
                Vec3 fn = Vec3.Cross(b - a, c - a);
                normals[tris[t]] += fn; normals[tris[t + 1]] += fn; normals[tris[t + 2]] += fn;
            }
            for (int i = 0; i < normals.Length; i++) normals[i] = normals[i].LengthSq > 0f ? normals[i].Normalized : Vec3.UnitY;
        }

        /// <summary>
        /// How closely surface a follows surface b: mean and largest distance from the vertices of a to b, and from the
        /// vertices of b to a (the larger of the two largest is the Hausdorff distance measured on the vertices).
        /// </summary>
        public static void Distance(MeshData a, MeshData b, out float meanAB, out float maxAB, out float meanBA, out float maxBA)
        {
            One(a, new TriangleBVH(b.Positions, b.Triangles), out meanAB, out maxAB);
            One(b, new TriangleBVH(a.Positions, a.Triangles), out meanBA, out maxBA);
        }

        private static void One(MeshData from, TriangleBVH to, out float mean, out float max)
        {
            double sum = 0;
            max = 0f;
            foreach (Vec3 p in from.Positions)
            {
                to.ClosestPoint(p, out Vec3 q, out _);
                float d = Vec3.Distance(p, q);
                sum += d;
                max = Math.Max(max, d);
            }
            mean = (float)(sum / Math.Max(1, from.VertexCount));
        }

        /// <summary>Smallest triangle quality (1 equilateral) and the number of triangles below 0.2.</summary>
        public static float MinQuality(MeshData m, out int poor)
        {
            float min = 1f;
            poor = 0;
            int[] t = m.Triangles;
            for (int i = 0; i + 2 < t.Length; i += 3)
            {
                float q = MathUtil.TriangleQuality(m.Positions[t[i]], m.Positions[t[i + 1]], m.Positions[t[i + 2]]);
                min = Math.Min(min, q);
                if (q < 0.2f) poor++;
            }
            return min;
        }
    }
}
