using System;
using System.Collections.Generic;
using Surgeo.Core.Geometry;
using Surgeo.Core.Topology;

namespace Surgeo.Core.Tissue
{
    /// <summary>
    /// Outer surfaces for hollow organ walls (<see cref="LayeredTissueSpec.Shell"/>). Anatomy meshes of tubular organs
    /// (BodyParts3D) are coarse and often not closed, so the wall is not built on them directly: their centre line and
    /// radius along it are measured (<see cref="Centreline"/>) and a clean tube with even triangles is swept along that
    /// line (<see cref="Sweep"/>). The organ keeps its course, length and calibre; the surface detail of the source is
    /// not kept.
    /// </summary>
    public static class HollowOrganMesh
    {
        /// <summary>
        /// Centre line of a tube shaped mesh, from its end nearest startNear to the other end. The vertices are grouped by
        /// their distance along the surface (edge paths) from the start vertex into slices; each slice gives a centre
        /// point (its mean) and a radius (the mean distance of its vertices from that point). The line is then smoothed.
        /// Works for a tube that does not branch; the first and last slices (the caps) are dropped.
        /// </summary>
        public static void Centreline(MeshData mesh, Vec3 startNear, int slices, int smoothing, out Vec3[] points, out float[] radii)
        {
            if (mesh == null || mesh.VertexCount < 4) throw new ArgumentException("The mesh is empty.");
            slices = Math.Max(4, slices);
            int n = mesh.VertexCount;
            var topo = TopologyMesh.Build(n, mesh.Triangles);
            int start = 0;
            for (int i = 1; i < n; i++)
                if (Vec3.DistanceSq(mesh.Positions[i], startNear) < Vec3.DistanceSq(mesh.Positions[start], startNear)) start = i;
            float[] dist = Geodesic(mesh, topo, start);
            float max = 0f;
            foreach (float d in dist) if (d < float.PositiveInfinity) max = Math.Max(max, d);
            var sum = new Vec3[slices];
            var count = new int[slices];
            var slice = new int[n];
            for (int i = 0; i < n; i++)
            {
                if (float.IsPositiveInfinity(dist[i])) { slice[i] = -1; continue; }
                int s = Math.Min(slices - 1, (int)(dist[i] / max * slices));
                slice[i] = s;
                sum[s] += mesh.Positions[i];
                count[s]++;
            }
            var centre = new List<Vec3>();
            var radius = new List<float>();
            for (int s = 1; s < slices - 1; s++)
            {
                if (count[s] == 0) continue;
                Vec3 c = sum[s] * (1f / count[s]);
                double r = 0;
                for (int i = 0; i < n; i++) if (slice[i] == s) r += Vec3.Distance(mesh.Positions[i], c);
                centre.Add(c);
                radius.Add((float)(r / count[s]));
            }
            points = centre.ToArray();
            radii = radius.ToArray();
            for (int it = 0; it < smoothing; it++)
            {
                var p2 = (Vec3[])points.Clone();
                var r2 = (float[])radii.Clone();
                for (int i = 1; i + 1 < points.Length; i++)
                {
                    p2[i] = (points[i - 1] + points[i] * 2f + points[i + 1]) * 0.25f;
                    r2[i] = (radii[i - 1] + radii[i] * 2f + radii[i + 1]) * 0.25f;
                }
                points = p2;
                radii = r2;
            }
        }

        private static float[] Geodesic(MeshData mesh, TopologyMesh topo, int start)
        {
            int n = mesh.VertexCount;
            var dist = new float[n];
            for (int i = 0; i < n; i++) dist[i] = float.PositiveInfinity;
            dist[start] = 0f;
            var queue = new SortedSet<(float d, int v)>();
            queue.Add((0f, start));
            var nb = new List<int>(16);
            while (queue.Count > 0)
            {
                var (d, v) = queue.Min;
                queue.Remove(queue.Min);
                if (d > dist[v]) continue;
                topo.GetVertexNeighbours(v, nb);
                foreach (int w in nb)
                {
                    float nd = d + Vec3.Distance(mesh.Positions[v], mesh.Positions[w]);
                    if (nd >= dist[w]) continue;
                    if (!float.IsPositiveInfinity(dist[w])) queue.Remove((dist[w], w));
                    dist[w] = nd;
                    queue.Add((nd, w));
                }
            }
            return dist;
        }

        /// <summary>
        /// A tube swept along a centre line (points, with a radius at each): rings about spacing apart along the line,
        /// the same number of vertices on every ring (from the largest radius and spacing), the frames carried along the
        /// line without twist (rotation minimizing, double reflection). The start is open (where the organ joins the
        /// next one; its rim is pinned by the tissue model), the end is closed by a hemisphere when closedEnd is set.
        /// Triangles are wound with the normal out; the diagonals alternate.
        /// </summary>
        public static MeshData Sweep(IList<Vec3> points, IList<float> radii, float spacing, bool closedEnd, string name = "HollowOrgan")
        {
            if (points == null || points.Count < 2 || radii == null || radii.Count != points.Count) throw new ArgumentException("The centre line needs two points and a radius at each.");
            if (!(spacing > 0f)) throw new ArgumentException("Spacing must be positive.");
            // Arc length along the line.
            int m = points.Count;
            var arc = new float[m];
            for (int i = 1; i < m; i++) arc[i] = arc[i - 1] + Vec3.Distance(points[i - 1], points[i]);
            float length = arc[m - 1];
            float rMax = 0f;
            foreach (float r in radii) rMax = Math.Max(rMax, r);
            int seg = Math.Max(6, (int)Math.Round(2f * MathF.PI * rMax / spacing));
            int rings = Math.Max(1, (int)Math.Round(length / spacing));
            // Sample centre, tangent and radius at even arc length.
            var c = new Vec3[rings + 1];
            var t = new Vec3[rings + 1];
            var rad = new float[rings + 1];
            int k = 0;
            for (int j = 0; j <= rings; j++)
            {
                float s = length * j / rings;
                while (k < m - 2 && arc[k + 1] < s) k++;
                float span = Math.Max(1e-9f, arc[k + 1] - arc[k]);
                float f = Math.Max(0f, Math.Min(1f, (s - arc[k]) / span));
                c[j] = points[k] + (points[k + 1] - points[k]) * f;
                rad[j] = radii[k] + (radii[k + 1] - radii[k]) * f;
            }
            for (int j = 0; j <= rings; j++)
            {
                Vec3 d = c[Math.Min(rings, j + 1)] - c[Math.Max(0, j - 1)];
                t[j] = d.LengthSq > 1e-18f ? d.Normalized : (j > 0 ? t[j - 1] : new Vec3(1f, 0f, 0f));
            }
            // Rotation minimizing frames (Wang et al. 2008, double reflection).
            var u = new Vec3[rings + 1];
            Vec3 any = Math.Abs(t[0].x) < 0.9f ? new Vec3(1f, 0f, 0f) : new Vec3(0f, 1f, 0f);
            u[0] = (any - t[0] * Vec3.Dot(any, t[0])).Normalized;
            for (int j = 0; j < rings; j++)
            {
                Vec3 v1 = c[j + 1] - c[j];
                float c1 = Vec3.Dot(v1, v1);
                if (c1 < 1e-20f) { u[j + 1] = u[j]; continue; }
                Vec3 rL = u[j] - v1 * (2f / c1 * Vec3.Dot(v1, u[j]));
                Vec3 tL = t[j] - v1 * (2f / c1 * Vec3.Dot(v1, t[j]));
                Vec3 v2 = t[j + 1] - tL;
                float c2 = Vec3.Dot(v2, v2);
                Vec3 r1 = c2 < 1e-20f ? rL : rL - v2 * (2f / c2 * Vec3.Dot(v2, rL));
                r1 -= t[j + 1] * Vec3.Dot(r1, t[j + 1]);
                u[j + 1] = r1.Normalized;
            }
            var pos = new List<Vec3>((rings + 1) * seg + seg * 8);
            var tris = new List<int>();
            for (int j = 0; j <= rings; j++)
            {
                Vec3 w = Vec3.Cross(t[j], u[j]);
                for (int q = 0; q < seg; q++)
                {
                    float th = 2f * MathF.PI * q / seg;
                    pos.Add(c[j] + (u[j] * MathF.Cos(th) + w * MathF.Sin(th)) * rad[j]);
                }
            }
            void Quad(int a, int b, int cc, int d, bool flip)
            {
                if (!flip) { tris.Add(a); tris.Add(b); tris.Add(d); tris.Add(a); tris.Add(d); tris.Add(cc); }
                else { tris.Add(a); tris.Add(b); tris.Add(cc); tris.Add(b); tris.Add(d); tris.Add(cc); }
            }
            for (int j = 0; j < rings; j++)
                for (int q = 0; q < seg; q++)
                    Quad(j * seg + q, j * seg + (q + 1) % seg, (j + 1) * seg + q, (j + 1) * seg + (q + 1) % seg, ((j + q) & 1) == 1);
            // Centres the triangles are wound away from: the ring centres, and the hemisphere's centre.
            var axisPoints = new List<Vec3>(c);
            if (closedEnd)
            {
                Vec3 te = t[rings], ue = u[rings], we = Vec3.Cross(te, ue);
                float re = rad[rings];
                int capRings = Math.Max(2, (int)Math.Round(0.5f * MathF.PI * re / spacing));
                int prev = rings * seg;
                for (int r = 1; r < capRings; r++)
                {
                    float phi = 0.5f * MathF.PI * r / capRings;
                    float rr = re * MathF.Cos(phi);
                    Vec3 cc = c[rings] + te * (re * MathF.Sin(phi));
                    int startIndex = pos.Count;
                    for (int q = 0; q < seg; q++)
                    {
                        float th = 2f * MathF.PI * q / seg;
                        pos.Add(cc + (ue * MathF.Cos(th) + we * MathF.Sin(th)) * rr);
                    }
                    for (int q = 0; q < seg; q++)
                        Quad(prev + q, prev + (q + 1) % seg, startIndex + q, startIndex + (q + 1) % seg, ((r + q) & 1) == 1);
                    prev = startIndex;
                }
                int pole = pos.Count;
                pos.Add(c[rings] + te * re);
                for (int q = 0; q < seg; q++) { tris.Add(prev + q); tris.Add(prev + (q + 1) % seg); tris.Add(pole); }
            }
            for (int i = 0; i + 2 < tris.Count; i += 3)
            {
                Vec3 a = pos[tris[i]], b = pos[tris[i + 1]], d = pos[tris[i + 2]];
                Vec3 centroid = (a + b + d) * (1f / 3f);
                Vec3 axis = NearestOnPolyline(axisPoints, centroid);
                if (Vec3.Dot(Vec3.Cross(b - a, d - a), centroid - axis) < 0f) { int tmp = tris[i + 1]; tris[i + 1] = tris[i + 2]; tris[i + 2] = tmp; }
            }
            return new MeshData(pos.ToArray(), tris.ToArray(), name);
        }

        private static Vec3 NearestOnPolyline(List<Vec3> line, Vec3 p)
        {
            Vec3 best = line[0];
            float bestD = float.MaxValue;
            for (int i = 0; i + 1 < line.Count; i++)
            {
                Vec3 q = MathUtil.ClosestPointOnSegment(p, line[i], line[i + 1], out _);
                float d = Vec3.DistanceSq(p, q);
                if (d < bestD) { bestD = d; best = q; }
            }
            return best;
        }
    }
}
