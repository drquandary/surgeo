using System;
using System.Collections.Generic;

namespace Surgeo.Core.Geometry
{
    /// <summary>
    /// Test and validation shapes. The same pipeline must process every one of these plus real scans.
    /// All shapes are centred at the origin unless stated. Winding is counter clockwise seen from outside.
    /// </summary>
    public static class ProceduralMeshes
    {
        /// <summary>Open surface in the XZ plane, normal +Y.</summary>
        public static MeshData Plane(float width, float depth, int segX, int segZ, string name = "plane")
        {
            var pos = new List<Vec3>((segX + 1) * (segZ + 1));
            var uv = new List<Vec2>();
            for (int z = 0; z <= segZ; z++)
                for (int x = 0; x <= segX; x++)
                {
                    float fx = (float)x / segX, fz = (float)z / segZ;
                    pos.Add(new Vec3((fx - 0.5f) * width, 0f, (fz - 0.5f) * depth));
                    uv.Add(new Vec2(fx, fz));
                }
            var tris = new List<int>(segX * segZ * 6);
            for (int z = 0; z < segZ; z++)
                for (int x = 0; x < segX; x++)
                {
                    int i = z * (segX + 1) + x;
                    // Alternate diagonal direction so the mesh is not biased.
                    if (((x + z) & 1) == 0)
                    {
                        tris.Add(i); tris.Add(i + segX + 1); tris.Add(i + 1);
                        tris.Add(i + 1); tris.Add(i + segX + 1); tris.Add(i + segX + 2);
                    }
                    else
                    {
                        tris.Add(i); tris.Add(i + segX + 1); tris.Add(i + segX + 2);
                        tris.Add(i); tris.Add(i + segX + 2); tris.Add(i + 1);
                    }
                }
            var m = MeshData.FromLists(pos, tris, name);
            m.UVs = uv.ToArray();
            m.RecalculateNormals();
            return m;
        }

        /// <summary>Closed box. Each face is a grid; vertices on shared edges are welded.</summary>
        public static MeshData Cube(float size, int segments = 4, string name = "cube")
        {
            var pos = new List<Vec3>();
            var tris = new List<int>();
            var lookup = new Dictionary<Vec3i, int>();
            float half = size * 0.5f;
            int n = Math.Max(1, segments);
            // Build on an integer lattice to weld exactly.
            Vec3i[] axes = { new Vec3i(1, 0, 0), new Vec3i(0, 1, 0), new Vec3i(0, 0, 1) };
            for (int face = 0; face < 6; face++)
            {
                int axis = face / 2;
                int sign = (face % 2 == 0) ? 1 : -1;
                Vec3i normal = axes[axis] * sign;
                Vec3i u = axes[(axis + 1) % 3], v = axes[(axis + 2) % 3];
                if (sign < 0) { var tmp = u; u = v; v = tmp; }
                int Index(int i, int j)
                {
                    Vec3i key = normal * n + (u * (2 * i - n)) + (v * (2 * j - n));
                    // key is in [-n..n] lattice scaled by 2 for u/v, n for normal.
                    if (!lookup.TryGetValue(key, out int idx))
                    {
                        idx = pos.Count;
                        lookup[key] = idx;
                        pos.Add(new Vec3(key.x, key.y, key.z) * (half / n));
                    }
                    return idx;
                }
                for (int i = 0; i < n; i++)
                    for (int j = 0; j < n; j++)
                    {
                        int a = Index(i, j), b = Index(i + 1, j), c = Index(i + 1, j + 1), d = Index(i, j + 1);
                        tris.Add(a); tris.Add(c); tris.Add(b);
                        tris.Add(a); tris.Add(d); tris.Add(c);
                    }
            }
            var m = MeshData.FromLists(pos, tris, name);
            // Fix winding so normals point outward (lattice orientation may vary per face).
            for (int t = 0; t < m.TriangleCount; t++)
            {
                m.GetTriangle(t, out int a, out int b, out int c);
                Vec3 nrm = MathUtil.TriangleNormalRaw(m.Positions[a], m.Positions[b], m.Positions[c]);
                Vec3 centroid = (m.Positions[a] + m.Positions[b] + m.Positions[c]) * (1f / 3f);
                if (Vec3.Dot(nrm, centroid) < 0f) { m.Triangles[t * 3 + 1] = c; m.Triangles[t * 3 + 2] = b; }
            }
            m.RecalculateNormals();
            return m;
        }

        /// <summary>UV sphere.</summary>
        public static MeshData Sphere(float radius, int rings = 12, int segments = 24, string name = "sphere")
        {
            var pos = new List<Vec3>();
            var uv = new List<Vec2>();
            var tris = new List<int>();
            for (int r = 0; r <= rings; r++)
            {
                float phi = MathUtil.PI * r / rings;
                float y = MathF.Cos(phi), s = MathF.Sin(phi);
                for (int q = 0; q <= segments; q++)
                {
                    float theta = MathUtil.TwoPI * q / segments;
                    pos.Add(new Vec3(s * MathF.Cos(theta), y, s * MathF.Sin(theta)) * radius);
                    uv.Add(new Vec2((float)q / segments, 1f - (float)r / rings));
                }
            }
            int stride = segments + 1;
            for (int r = 0; r < rings; r++)
                for (int q = 0; q < segments; q++)
                {
                    int a = r * stride + q, b = a + stride;
                    if (r != 0) { tris.Add(a); tris.Add(a + 1); tris.Add(b); }
                    if (r != rings - 1) { tris.Add(a + 1); tris.Add(b + 1); tris.Add(b); }
                }
            var m = MeshData.FromLists(pos, tris, name);
            m.UVs = uv.ToArray();
            // The seam and poles have duplicate vertices on purpose: the repair stage must weld them.
            m.RecalculateNormals();
            return m;
        }

        /// <summary>Icosphere with welded vertices (a clean closed manifold).</summary>
        public static MeshData IcoSphere(float radius, int subdivisions = 3, string name = "icosphere")
        {
            float t = (1f + MathF.Sqrt(5f)) / 2f;
            var pos = new List<Vec3>
            {
                new Vec3(-1, t, 0), new Vec3(1, t, 0), new Vec3(-1, -t, 0), new Vec3(1, -t, 0),
                new Vec3(0, -1, t), new Vec3(0, 1, t), new Vec3(0, -1, -t), new Vec3(0, 1, -t),
                new Vec3(t, 0, -1), new Vec3(t, 0, 1), new Vec3(-t, 0, -1), new Vec3(-t, 0, 1)
            };
            for (int i = 0; i < pos.Count; i++) pos[i] = pos[i].Normalized;
            var tris = new List<int>
            {
                0,11,5, 0,5,1, 0,1,7, 0,7,10, 0,10,11, 1,5,9, 5,11,4, 11,10,2, 10,7,6, 7,1,8,
                3,9,4, 3,4,2, 3,2,6, 3,6,8, 3,8,9, 4,9,5, 2,4,11, 6,2,10, 8,6,7, 9,8,1
            };
            var mid = new Dictionary<long, int>();
            int Mid(int a, int b)
            {
                long k = a < b ? ((long)a << 32) | (uint)b : ((long)b << 32) | (uint)a;
                if (mid.TryGetValue(k, out int i)) return i;
                i = pos.Count;
                pos.Add(((pos[a] + pos[b]) * 0.5f).Normalized);
                mid[k] = i;
                return i;
            }
            for (int s = 0; s < subdivisions; s++)
            {
                var next = new List<int>(tris.Count * 4);
                for (int i = 0; i < tris.Count; i += 3)
                {
                    int a = tris[i], b = tris[i + 1], c = tris[i + 2];
                    int ab = Mid(a, b), bc = Mid(b, c), ca = Mid(c, a);
                    next.AddRange(new[] { a, ab, ca, b, bc, ab, c, ca, bc, ab, bc, ca });
                }
                tris = next;
            }
            for (int i = 0; i < pos.Count; i++) pos[i] = pos[i] * radius;
            var m = MeshData.FromLists(pos, tris, name);
            m.RecalculateNormals();
            return m;
        }

        /// <summary>Closed cylinder along Y with capped ends.</summary>
        public static MeshData Cylinder(float radius, float height, int segments = 24, int heightSegments = 4, string name = "cylinder")
        {
            var pos = new List<Vec3>();
            var tris = new List<int>();
            float h2 = height * 0.5f;
            for (int y = 0; y <= heightSegments; y++)
            {
                float fy = -h2 + height * y / heightSegments;
                for (int q = 0; q < segments; q++)
                {
                    float th = MathUtil.TwoPI * q / segments;
                    pos.Add(new Vec3(MathF.Cos(th) * radius, fy, MathF.Sin(th) * radius));
                }
            }
            for (int y = 0; y < heightSegments; y++)
                for (int q = 0; q < segments; q++)
                {
                    int a = y * segments + q, b = y * segments + (q + 1) % segments;
                    int c = a + segments, d = b + segments;
                    tris.Add(a); tris.Add(c); tris.Add(b);
                    tris.Add(b); tris.Add(c); tris.Add(d);
                }
            int bottomCenter = pos.Count; pos.Add(new Vec3(0, -h2, 0));
            int topCenter = pos.Count; pos.Add(new Vec3(0, h2, 0));
            for (int q = 0; q < segments; q++)
            {
                int a = q, b = (q + 1) % segments;
                tris.Add(bottomCenter); tris.Add(b); tris.Add(a);
                int ta = heightSegments * segments + q, tb = heightSegments * segments + (q + 1) % segments;
                tris.Add(topCenter); tris.Add(ta); tris.Add(tb);
            }
            var m = MeshData.FromLists(pos, tris, name);
            FixWindingOutward(m);
            m.RecalculateNormals();
            return m;
        }

        /// <summary>Torus in the XZ plane (genus 1, closed, manifold).</summary>
        public static MeshData Torus(float majorRadius, float minorRadius, int majorSegments = 32, int minorSegments = 16, string name = "torus")
        {
            var pos = new List<Vec3>();
            var tris = new List<int>();
            for (int i = 0; i < majorSegments; i++)
            {
                float u = MathUtil.TwoPI * i / majorSegments;
                Vec3 ring = new Vec3(MathF.Cos(u), 0f, MathF.Sin(u));
                for (int j = 0; j < minorSegments; j++)
                {
                    float v = MathUtil.TwoPI * j / minorSegments;
                    Vec3 p = ring * (majorRadius + minorRadius * MathF.Cos(v)) + new Vec3(0f, minorRadius * MathF.Sin(v), 0f);
                    pos.Add(p);
                }
            }
            for (int i = 0; i < majorSegments; i++)
                for (int j = 0; j < minorSegments; j++)
                {
                    int a = i * minorSegments + j;
                    int b = i * minorSegments + (j + 1) % minorSegments;
                    int c = ((i + 1) % majorSegments) * minorSegments + j;
                    int d = ((i + 1) % majorSegments) * minorSegments + (j + 1) % minorSegments;
                    tris.Add(a); tris.Add(b); tris.Add(c);
                    tris.Add(b); tris.Add(d); tris.Add(c);
                }
            var m = MeshData.FromLists(pos, tris, name);
            FixWindingOutward(m, true);
            m.RecalculateNormals();
            return m;
        }

        /// <summary>Irregular closed blob: an icosphere displaced by low frequency noise. Seed changes the shape.</summary>
        public static MeshData Blob(float radius, int subdivisions = 3, float noise = 0.25f, int seed = 1, string name = "blob")
        {
            var m = IcoSphere(radius, subdivisions, name);
            for (int i = 0; i < m.Positions.Length; i++)
            {
                Vec3 p = m.Positions[i] / radius;
                float n = 0f;
                n += MathF.Sin(p.x * 2.1f + seed) * MathF.Cos(p.y * 1.7f - seed * 0.5f) * 0.5f;
                n += MathF.Sin(p.z * 3.3f + p.x * 1.1f + seed * 0.3f) * 0.3f;
                n += MathF.Cos(p.y * 2.9f - p.z * 1.9f) * 0.2f;
                float s = 1f + noise * n;
                m.Positions[i] = p * (radius * s);
            }
            m.RecalculateNormals();
            return m;
        }

        /// <summary>Cloth sheet: a plane with finer resolution (open surface).</summary>
        public static MeshData ClothSheet(float size = 0.5f, int segments = 30) => Plane(size, size, segments, segments, "cloth");

        /// <summary>Two disconnected spheres in one mesh (multi component test).</summary>
        public static MeshData TwoSpheres(float radius = 0.1f, float separation = 0.35f)
        {
            var a = IcoSphere(radius, 2, "twoSpheres");
            var b = IcoSphere(radius, 2);
            return Merge(new[] { a, b }, new[] { new Vec3(-separation * 0.5f, 0, 0), new Vec3(separation * 0.5f, 0, 0) });
        }

        /// <summary>Sphere with a hole cut out (open but mostly closed, tests NearlyClosed handling).</summary>
        public static MeshData SphereWithHole(float radius = 0.1f, float holeAngleDeg = 25f)
        {
            var s = IcoSphere(radius, 3, "sphereWithHole");
            var keep = new List<int>();
            float cosLimit = MathF.Cos(holeAngleDeg * MathUtil.Deg2Rad);
            for (int t = 0; t < s.TriangleCount; t++)
            {
                Vec3 c = s.TriangleCentroid(t).Normalized;
                if (Vec3.Dot(c, Vec3.UnitY) < cosLimit) keep.Add(t);
            }
            return s.ExtractTriangles(keep, "sphereWithHole");
        }

        /// <summary>Sphere with a second material band around the equator (multi submesh test).</summary>
        public static MeshData TwoMaterialSphere(float radius = 0.1f)
        {
            var s = IcoSphere(radius, 3, "twoMaterialSphere");
            var ids = new int[s.TriangleCount];
            for (int t = 0; t < s.TriangleCount; t++) ids[t] = MathF.Abs(s.TriangleCentroid(t).y) < radius * 0.3f ? 1 : 0;
            s.TriangleSubMeshIds = ids;
            s.RebuildSubMeshesFromIds(2);
            return s;
        }

        /// <summary>Deliberately broken mesh: duplicate vertices, degenerate triangles, flipped triangles, a stray non manifold fin.</summary>
        public static MeshData BrokenScan(int seed = 7)
        {
            var s = IcoSphere(0.1f, 3, "brokenScan");
            var pos = new List<Vec3>(s.Positions);
            var tris = new List<int>(s.Triangles);
            // Duplicate 10% of vertices and re point some triangles at the copies.
            int dupCount = pos.Count / 10;
            for (int i = 0; i < dupCount; i++)
            {
                int src = (i * 7919 + seed) % s.Positions.Length;
                pos.Add(s.Positions[src] + new Vec3(1e-6f, -1e-6f, 1e-6f));
                int dup = pos.Count - 1;
                for (int t = 0; t < tris.Count; t += 3)
                {
                    if (tris[t] == src) { tris[t] = dup; break; }
                }
            }
            // Degenerate triangles (repeated index and zero area).
            tris.AddRange(new[] { 0, 0, 1 });
            tris.AddRange(new[] { 2, 3, 2 });
            pos.Add(pos[4]); pos.Add(pos[4]); // exact duplicates
            tris.AddRange(new[] { 4, pos.Count - 2, pos.Count - 1 });
            // Flip winding of every 13th triangle.
            for (int t = 0; t < s.TriangleCount; t += 13)
            {
                int tmp = tris[t * 3 + 1]; tris[t * 3 + 1] = tris[t * 3 + 2]; tris[t * 3 + 2] = tmp;
            }
            // Non manifold fin: a triangle attached to an existing edge, sticking out.
            int fa = tris[0], fb = tris[1];
            pos.Add((pos[fa] + pos[fb]) * 0.5f + new Vec3(0f, 0.05f, 0f));
            tris.AddRange(new[] { fa, fb, pos.Count - 1 });
            // Jitter positions slightly like a noisy scan.
            for (int i = 0; i < s.Positions.Length; i++)
                pos[i] += new Vec3(MathUtil.Hash01(i + seed) - 0.5f, MathUtil.Hash01(i * 3 + seed) - 0.5f, MathUtil.Hash01(i * 5 + seed) - 0.5f) * 0.0015f;
            var m = MeshData.FromLists(pos, tris, "brokenScan");
            return m;
        }

        /// <summary>Non uniformly scaled and rotated copy (tests scale/orientation independence).</summary>
        public static MeshData ScaledRotated(MeshData src, Vec3 scale, Vec3 axis, float angleDeg)
        {
            var m = src.Clone();
            var xf = Transform3.TRS(Vec3.Zero, Quat.AxisAngle(axis, angleDeg * MathUtil.Deg2Rad), scale);
            m.Transform(xf);
            return m;
        }

        /// <summary>Merges meshes with offsets. Each input becomes its own submesh.</summary>
        public static MeshData Merge(MeshData[] meshes, Vec3[] offsets)
        {
            var pos = new List<Vec3>();
            var tris = new List<int>();
            var subs = new List<SubMeshRange>();
            for (int k = 0; k < meshes.Length; k++)
            {
                int start = tris.Count;
                int baseV = pos.Count;
                for (int i = 0; i < meshes[k].Positions.Length; i++) pos.Add(meshes[k].Positions[i] + (offsets != null ? offsets[k] : Vec3.Zero));
                for (int i = 0; i < meshes[k].Triangles.Length; i++) tris.Add(meshes[k].Triangles[i] + baseV);
                subs.Add(new SubMeshRange(start, tris.Count - start, k));
            }
            var m = MeshData.FromLists(pos, tris, meshes[0].Name);
            m.SubMeshes = subs.ToArray();
            m.RecalculateNormals();
            return m;
        }

        /// <summary>Makes every triangle face away from the centroid of the shape. Only valid for star shaped or torus like shapes.</summary>
        public static void FixWindingOutward(MeshData m, bool torusMode = false)
        {
            Vec3 center = Vec3.Zero;
            for (int i = 0; i < m.Positions.Length; i++) center += m.Positions[i];
            center /= Math.Max(1, m.Positions.Length);
            for (int t = 0; t < m.TriangleCount; t++)
            {
                m.GetTriangle(t, out int a, out int b, out int c);
                Vec3 centroid = (m.Positions[a] + m.Positions[b] + m.Positions[c]) * (1f / 3f);
                Vec3 outward;
                if (torusMode)
                {
                    // Outward = away from the tube centreline (ring in XZ).
                    Vec3 ring = new Vec3(centroid.x, 0f, centroid.z).Normalized;
                    float major = 0f;
                    for (int i = 0; i < m.Positions.Length; i++) major = MathF.Max(major, new Vec3(m.Positions[i].x, 0, m.Positions[i].z).Length);
                    // Use average of max and min radial distance as the major radius estimate.
                    float minR = float.MaxValue;
                    for (int i = 0; i < m.Positions.Length; i++) minR = MathF.Min(minR, new Vec3(m.Positions[i].x, 0, m.Positions[i].z).Length);
                    Vec3 tubeCenter = ring * ((major + minR) * 0.5f);
                    outward = centroid - tubeCenter;
                }
                else outward = centroid - center;
                Vec3 n = MathUtil.TriangleNormalRaw(m.Positions[a], m.Positions[b], m.Positions[c]);
                if (Vec3.Dot(n, outward) < 0f) { m.Triangles[t * 3 + 1] = c; m.Triangles[t * 3 + 2] = b; }
            }
        }

        /// <summary>Names of the standard validation set, in order.</summary>
        public static readonly string[] ValidationSetNames =
        {
            "plane", "cube", "sphere", "cylinder", "torus", "blob", "cloth", "highres", "brokenScan", "organLike", "twoMaterials", "openSurface", "closedSurface"
        };

        /// <summary>The standard 13 shape validation set from the specification.</summary>
        public static MeshData ValidationShape(string name)
        {
            switch (name)
            {
                case "plane": return Plane(0.3f, 0.3f, 12, 12);
                case "cube": return Cube(0.15f, 4);
                case "sphere": return Sphere(0.1f, 12, 24);
                case "cylinder": return Cylinder(0.05f, 0.2f, 20, 4);
                case "torus": return Torus(0.1f, 0.035f, 32, 14);
                case "blob": return Blob(0.1f, 3, 0.3f, 3);
                case "cloth": return ClothSheet(0.4f, 24);
                case "highres": return Blob(0.12f, 5, 0.2f, 11, "highres");
                case "brokenScan": return BrokenScan();
                case "organLike": return OrganLike();
                case "twoMaterials": return TwoMaterialSphere();
                case "openSurface": return SphereWithHole();
                case "closedSurface": return IcoSphere(0.1f, 3, "closedSurface");
                default: throw new ArgumentException("unknown validation shape " + name);
            }
        }

        /// <summary>A liver like lobed shape: stretched blob with a notch.</summary>
        public static MeshData OrganLike()
        {
            var m = Blob(0.1f, 4, 0.18f, 5, "organLike");
            for (int i = 0; i < m.Positions.Length; i++)
            {
                Vec3 p = m.Positions[i];
                p.x *= 1.6f; p.z *= 1.1f; p.y *= 0.7f;
                // Notch on one side.
                float notch = MathF.Exp(-((p.x - 0.08f) * (p.x - 0.08f) + p.z * p.z) * 400f);
                p.y -= notch * 0.03f * MathF.Sign(p.y + 1e-3f);
                m.Positions[i] = p;
            }
            m.RecalculateNormals();
            return m;
        }
    }
}
