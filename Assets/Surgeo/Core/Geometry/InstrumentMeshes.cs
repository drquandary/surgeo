using System;
using System.Collections.Generic;

namespace Surgeo.Core.Geometry
{
    /// <summary>
    /// Shapes of laparoscopic instruments and ports, built along +Z (the shaft axis, towards the tip), metres:
    /// surfaces of revolution (shafts, trocar cannulas and valve heads, needles), hollow tubes (the cannula a scope looks
    /// through) and jaws (half of a rounded rod with a flat closing face, an ogive tip and a sideways curve, as on a
    /// Maryland dissector). Triangles face outwards (counter clockwise seen from outside, right handed); caps and the
    /// flat jaw face have their own vertices, so their edges stay sharp when the normals are averaged.
    /// </summary>
    public static class InstrumentMeshes
    {
        /// <summary>
        /// The surface made by turning the profile (x: z along the axis, y: radius) about the Z axis, with segments
        /// around. Flat caps close the ends where the radius there is above zero (capStart at the first point,
        /// capEnd at the last). inward = true turns the faces to the inside (the inner wall of a tube).
        /// </summary>
        public static MeshData Lathe(IList<Vec2> profile, int segments, bool capStart, bool capEnd, bool inward = false, string name = "lathe")
        {
            if (profile == null || profile.Count < 2) throw new ArgumentException("the profile needs two points");
            segments = Math.Max(3, segments);
            var pos = new List<Vec3>();
            var tris = new List<int>();
            int rings = profile.Count;
            for (int k = 0; k < rings; k++)
                for (int s = 0; s < segments; s++)
                {
                    double a = 2.0 * Math.PI * s / segments;
                    pos.Add(new Vec3((float)(profile[k].y * Math.Cos(a)), (float)(profile[k].y * Math.Sin(a)), profile[k].x));
                }
            for (int k = 0; k + 1 < rings; k++)
                for (int s = 0; s < segments; s++)
                {
                    int s1 = (s + 1) % segments;
                    int a = k * segments + s, b = k * segments + s1, c = (k + 1) * segments + s, d = (k + 1) * segments + s1;
                    // Outward for a profile running towards +z: (a, c, b) and (b, c, d) are counter clockwise seen from outside.
                    if (!inward) { tris.Add(a); tris.Add(b); tris.Add(c); tris.Add(b); tris.Add(d); tris.Add(c); }
                    else { tris.Add(a); tris.Add(c); tris.Add(b); tris.Add(b); tris.Add(c); tris.Add(d); }
                }
            void Cap(int k, bool atStart)
            {
                float r = profile[k].y;
                if (r <= 1e-7f) return;
                int centre = pos.Count;
                pos.Add(new Vec3(0f, 0f, profile[k].x));
                int first = pos.Count;
                for (int s = 0; s < segments; s++) pos.Add(pos[k * segments + s]);
                // The start cap faces -z, the end cap +z (outwards); inward flips both.
                bool facePlus = !atStart ^ inward;
                for (int s = 0; s < segments; s++)
                {
                    int s1 = (s + 1) % segments;
                    if (facePlus) { tris.Add(centre); tris.Add(first + s); tris.Add(first + s1); }
                    else { tris.Add(centre); tris.Add(first + s1); tris.Add(first + s); }
                }
            }
            if (capStart) Cap(0, true);
            if (capEnd) Cap(rings - 1, false);
            return new MeshData(pos.ToArray(), tris.ToArray(), name);
        }

        /// <summary>A hollow tube from z0 to z1 (outer wall facing out, inner wall facing in, flat rings at both ends).</summary>
        public static MeshData Tube(float z0, float z1, float outer, float inner, int segments, string name = "tube")
        {
            MeshData o = Lathe(new[] { new Vec2(z0, outer), new Vec2(z1, outer) }, segments, false, false, false);
            MeshData i = Lathe(new[] { new Vec2(z0, inner), new Vec2(z1, inner) }, segments, false, false, true);
            MeshData a = Annulus(z0, inner, outer, segments, false);
            MeshData b = Annulus(z1, inner, outer, segments, true);
            return Combine(name, o, i, a, b);
        }

        /// <summary>A flat ring at z between two radii, facing +z (facePlus) or -z.</summary>
        public static MeshData Annulus(float z, float inner, float outer, int segments, bool facePlus, string name = "annulus")
        {
            var pos = new Vec3[segments * 2];
            var tris = new List<int>();
            for (int s = 0; s < segments; s++)
            {
                double a = 2.0 * Math.PI * s / segments;
                float c = (float)Math.Cos(a), sn = (float)Math.Sin(a);
                pos[2 * s] = new Vec3(inner * c, inner * sn, z);
                pos[2 * s + 1] = new Vec3(outer * c, outer * sn, z);
            }
            for (int s = 0; s < segments; s++)
            {
                int s1 = (s + 1) % segments;
                int i0 = 2 * s, o0 = 2 * s + 1, i1 = 2 * s1, o1 = 2 * s1 + 1;
                if (facePlus) { tris.Add(i0); tris.Add(o0); tris.Add(o1); tris.Add(i0); tris.Add(o1); tris.Add(i1); }
                else { tris.Add(i0); tris.Add(o1); tris.Add(o0); tris.Add(i0); tris.Add(i1); tris.Add(o1); }
            }
            return new MeshData(pos, tris.ToArray(), name);
        }

        /// <summary>
        /// One jaw along +Z from z 0 (the hinge) to length: the half of a rod of the given radius on the +y side (its back
        /// round), the flat closing face on y 0 facing -y (towards the other jaw), the last tipLength rounded off to a
        /// point (ogive), the centre line curving sideways (+x) by bend at the tip (quadratic, as a Maryland jaw).
        /// </summary>
        public static MeshData Jaw(float length, float radius, float tipLength, float bend, int segments = 12, int rings = 16, string name = "jaw")
        {
            segments = Math.Max(4, segments);
            rings = Math.Max(3, rings);
            tipLength = Math.Max(0f, Math.Min(length, tipLength));
            var pos = new List<Vec3>();
            var tris = new List<int>();
            float R(float z)
            {
                float start = length - tipLength;
                if (z <= start || tipLength <= 0f) return radius;
                float t = (z - start) / tipLength;
                return radius * (float)Math.Sqrt(Math.Max(0.0, 1.0 - t * t));
            }
            float X(float z) => bend * (z / length) * (z / length);
            // The round back: half circles (angle 0 to pi, y >= 0) at every ring.
            for (int k = 0; k <= rings; k++)
            {
                float z = length * k / rings, r = R(z), x0 = X(z);
                for (int s = 0; s <= segments; s++)
                {
                    double a = Math.PI * s / segments;
                    pos.Add(new Vec3(x0 + (float)(r * Math.Cos(a)), (float)(r * Math.Sin(a)), z));
                }
            }
            int row = segments + 1;
            for (int k = 0; k < rings; k++)
                for (int s = 0; s < segments; s++)
                {
                    int a = k * row + s, b = k * row + s + 1, c = (k + 1) * row + s, d = (k + 1) * row + s + 1;
                    tris.Add(a); tris.Add(b); tris.Add(c); tris.Add(b); tris.Add(d); tris.Add(c);
                }
            // The flat face (y = 0): a strip between the two edges of the half circles, facing -y.
            int f0 = pos.Count;
            for (int k = 0; k <= rings; k++)
            {
                pos.Add(pos[k * row]);             // angle 0: +x edge
                pos.Add(pos[k * row + segments]);  // angle pi: -x edge
            }
            for (int k = 0; k < rings; k++)
            {
                int a = f0 + 2 * k, b = f0 + 2 * k + 1, c = f0 + 2 * (k + 1), d = f0 + 2 * (k + 1) + 1;
                tris.Add(a); tris.Add(c); tris.Add(b); tris.Add(b); tris.Add(c); tris.Add(d);
            }
            // The hinge end (z = 0): a half disc facing -z.
            int h = pos.Count;
            pos.Add(new Vec3(X(0f), 0f, 0f));
            for (int s = 0; s <= segments; s++) pos.Add(pos[s]);
            for (int s = 0; s < segments; s++) { tris.Add(h); tris.Add(h + 1 + s + 1); tris.Add(h + 1 + s); }
            return new MeshData(pos.ToArray(), tris.ToArray(), name);
        }

        /// <summary>The meshes in one (submesh 0), transformed by nothing.</summary>
        public static MeshData Combine(string name, params MeshData[] parts)
        {
            var pos = new List<Vec3>();
            var tris = new List<int>();
            foreach (MeshData m in parts)
            {
                if (m == null) continue;
                int o = pos.Count;
                pos.AddRange(m.Positions);
                foreach (int t in m.Triangles) tris.Add(t + o);
            }
            return new MeshData(pos.ToArray(), tris.ToArray(), name);
        }

        /// <summary>A copy moved by offset (and turned by the rotation about the origin first).</summary>
        public static MeshData Moved(MeshData m, Vec3 offset, Quat rotation)
        {
            var pos = new Vec3[m.VertexCount];
            for (int i = 0; i < pos.Length; i++) pos[i] = rotation.Rotate(m.Positions[i]) + offset;
            return new MeshData(pos, (int[])m.Triangles.Clone(), m.Name);
        }
    }
}
