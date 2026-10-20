using System;
using System.IO;
using System.Threading.Tasks;

namespace Surgeo.Core.Geometry
{
    /// <summary>
    /// One anatomy part's signed distance field, baked once in the part's own mesh space (its rest shape), never built
    /// at run time: negative inside, positive outside, on a grid of Cell. The sign is the generalized winding number
    /// (<see cref="MeshInsideTest"/>: |winding| over 0.5 is inside, so it holds for meshes with holes and slivers and
    /// whichever way the triangles face; for the lining, Gas says which side is the gas, which then counts as outside).
    /// The size is the exact distance to the nearest triangle within Band, and beyond it a chamfer distance from the
    /// band (a true gradient out from any depth). Values are kept as shorts of 0.01 mm (to 327 mm).
    /// </summary>
    public sealed class AnatomyField
    {
        public const int Magic = 0x46414753; // "SGAF"
        public const int FormatVersion = 3;
        public const float Unit = 1e-5f;

        public Vec3 Origin;
        public float Cell;
        public int Nx, Ny, Nz;
        public short[] Values = Array.Empty<short>();
        public string Name = "";
        /// <summary>A hash of the mesh it was baked from (vertex count, triangle count, a sample of positions): a changed mesh needs a new bake.</summary>
        public long MeshHash;
        /// <summary>The mesh's vertex count and triangles, hashed: the drawn mesh must have these for its vertices to be the rest ones moved.</summary>
        public long TopologyHash;
        /// <summary>The rest vertices it was baked from (its own space): what a fit of the drawn mesh starts from.</summary>
        public Vec3[] Rest = Array.Empty<Vec3>();
        /// <summary>The lining: the gas (the cavity it faces) counts as outside.</summary>
        public bool Lining;
        /// <summary>
        /// An open sheet (a mesentery, a fold: many of its edges have one triangle), not a closed volume: its field is the
        /// distance from it less Shell, unsigned (it has no inside; the winding number round an open sheet is about a half
        /// and flips across it, so read as a solid it put wrong insides about it).
        /// </summary>
        public bool Sheet;
        /// <summary>The length of the mesh's open edges (one triangle) over the root of its area (bake only, not stored).</summary>
        public float OpenEdges;
        /// <summary>A sheet's half thickness (m).</summary>
        public const float Shell = 0.0015f;
        /// <summary>
        /// A mesh whose open edges are this long over the root of its area is baked as a sheet: a disc is 3.5, a half
        /// sphere 2.5, a sphere with a tenth of it cut away 1.1 (an organ with a hole stays a volume).
        /// </summary>
        public const float SheetOpenEdges = 2f;
        /// <summary>From the bake, not stored: the points in the band, and how many of them the old sign (the nearest triangle's front) puts on the wrong side.</summary>
        public int BandCount, FrontDisagree;

        public int Count => Nx * Ny * Nz;
        public float At(int x, int y, int z) => Values[x + Nx * (y + Ny * z)] * Unit;

        /// <summary>
        /// Bakes the field round the mesh (vertices in its own space) with pad beyond its bounds. gasSign: for the lining,
        /// the sign of the winding number in the gas (+1 or -1); 0 for an organ (inside is |winding| over 0.5).
        /// </summary>
        public static AnatomyField Bake(string name, Vec3[] vertices, int[] triangles, float cell, float pad, float band, float gasSign, int threads = 0)
        {
            var test = new MeshInsideTest { Cell = Math.Max(0.004f, 4f * cell) };
            test.Build(vertices, vertices.Length, triangles, triangles.Length);
            float open = OpenEdgeLength(vertices, triangles);
            bool sheet = gasSign == 0f && open > SheetOpenEdges;
            var f = new AnatomyField { Sheet = sheet, OpenEdges = open, Name = name, Cell = cell, Lining = gasSign != 0f, MeshHash = Hash(vertices, triangles), TopologyHash = Topology(vertices.Length, triangles), Rest = (Vec3[])vertices.Clone() };
            f.Origin = test.Min - new Vec3(pad);
            Vec3 extent = test.Max - test.Min + new Vec3(2f * pad);
            f.Nx = Math.Max(2, (int)MathF.Ceiling(extent.x / cell) + 1);
            f.Ny = Math.Max(2, (int)MathF.Ceiling(extent.y / cell) + 1);
            f.Nz = Math.Max(2, (int)MathF.Ceiling(extent.z / cell) + 1);
            int n = f.Count;
            var dist = new float[n];
            var options = new ParallelOptions { MaxDegreeOfParallelism = threads > 0 ? threads : Environment.ProcessorCount };
            int bandCount = 0, frontDisagree = 0;
            // Everywhere: the sign from the winding number; in the band: the exact distance (beyond it, the chamfer below).
            // In the band it also counts how often the old sign (the nearest triangle's front) says otherwise.
            Parallel.For(0, f.Nz, options, z =>
            {
                int band0 = 0, disagree0 = 0;
                for (int y = 0; y < f.Ny; y++)
                    for (int x = 0; x < f.Nx; x++)
                    {
                        Vec3 p = f.Origin + new Vec3(x, y, z) * cell;
                        float w = sheet ? 0f : test.Winding(p);
                        bool inside = gasSign != 0f ? !(w * gasSign > 0.5f) : MathF.Abs(w) > 0.5f;
                        float d = test.Nearest(p, band, out Vec3 near, out int tri);
                        if (sheet) inside = d != float.MaxValue && d < Shell;
                        if (!sheet && d != float.MaxValue && tri >= 0 && d > 1e-5f)
                        {
                            Vec3 a = vertices[triangles[3 * tri]], b = vertices[triangles[3 * tri + 1]], c = vertices[triangles[3 * tri + 2]];
                            bool behindFront = Vec3.Dot(p - near, Vec3.Cross(b - a, c - a)) < 0f;
                            band0++;
                            if (behindFront != inside) disagree0++;
                        }
                        float size = d == float.MaxValue ? float.PositiveInfinity : sheet ? MathF.Abs(d - Shell) : d;
                        dist[x + f.Nx * (y + f.Ny * z)] = inside ? -size : size;
                    }
                System.Threading.Interlocked.Add(ref bandCount, band0);
                System.Threading.Interlocked.Add(ref frontDisagree, disagree0);
            });
            Chamfer(dist, f.Nx, f.Ny, f.Nz, cell, band);
            f.Values = new short[n];
            for (int i = 0; i < n; i++) f.Values[i] = (short)Math.Clamp((int)MathF.Round(dist[i] / Unit), short.MinValue + 1, short.MaxValue);
            f.BandCount = bandCount;
            // Which way the triangles face does not matter to the winding number; for the old sign, the better facing.
            f.FrontDisagree = Math.Min(frontDisagree, bandCount - frontDisagree);
            return f;
        }

        /// <summary>
        /// Beyond the band (infinite): the chamfer distance on from the band, a forward and a backward sweep over the 26
        /// neighbours (steps of a cube, a cube times root 2 and root 3, so the size grows at most 8 % faster than the true
        /// distance and its gradient stays under the solver's seam test), the sign kept.
        /// </summary>
        static void Chamfer(float[] d, int nx, int ny, int nz, float cell, float band)
        {
            var size = new float[d.Length];
            for (int i = 0; i < d.Length; i++) size[i] = MathF.Abs(d[i]);
            float c1 = cell, c2 = cell * 1.41421356f, c3 = cell * 1.7320508f;
            for (int pass = 0; pass < 2; pass++)
            {
                int s = pass == 0 ? 1 : -1;
                for (int zi = 0; zi < nz; zi++)
                {
                    int z = pass == 0 ? zi : nz - 1 - zi;
                    for (int yi = 0; yi < ny; yi++)
                    {
                        int y = pass == 0 ? yi : ny - 1 - yi;
                        for (int xi = 0; xi < nx; xi++)
                        {
                            int x = pass == 0 ? xi : nx - 1 - xi;
                            int i = x + nx * (y + ny * z);
                            float m = size[i];
                            // The 13 neighbours already swept: the row before (dx), the plane row before (dy) and the plane before (dz).
                            for (int dz = -1; dz <= 0; dz++)
                                for (int dy = -1; dy <= 1; dy++)
                                    for (int dx = -1; dx <= 1; dx++)
                                    {
                                        if (dz == 0 && (dy > 0 || (dy == 0 && dx >= 0))) continue;
                                        int qx = x + s * dx, qy = y + s * dy, qz = z + s * dz;
                                        if (qx < 0 || qy < 0 || qz < 0 || qx >= nx || qy >= ny || qz >= nz) continue;
                                        int k = Math.Abs(dx) + Math.Abs(dy) + Math.Abs(dz);
                                        float v = size[qx + nx * (qy + ny * qz)] + (k == 1 ? c1 : k == 2 ? c2 : c3);
                                        if (v < m) m = v;
                                    }
                            size[i] = m;
                        }
                    }
                }
            }
            for (int i = 0; i < d.Length; i++)
            {
                float s = float.IsInfinity(size[i]) ? 0.3f : size[i];
                d[i] = d[i] < 0f ? -s : s;
            }
        }

        /// <summary>Trilinear value at a point in the part's own space; false outside the grid.</summary>
        public bool Sample(Vec3 p, out float value)
        {
            value = 0f;
            float fx = (p.x - Origin.x) / Cell, fy = (p.y - Origin.y) / Cell, fz = (p.z - Origin.z) / Cell;
            if (fx < 0f || fy < 0f || fz < 0f || fx > Nx - 1 || fy > Ny - 1 || fz > Nz - 1) return false;
            int x = Math.Min((int)fx, Nx - 2), y = Math.Min((int)fy, Ny - 2), z = Math.Min((int)fz, Nz - 2);
            float tx = fx - x, ty = fy - y, tz = fz - z;
            float c00 = Lerp(At(x, y, z), At(x + 1, y, z), tx), c10 = Lerp(At(x, y + 1, z), At(x + 1, y + 1, z), tx);
            float c01 = Lerp(At(x, y, z + 1), At(x + 1, y, z + 1), tx), c11 = Lerp(At(x, y + 1, z + 1), At(x + 1, y + 1, z + 1), tx);
            value = Lerp(Lerp(c00, c10, ty), Lerp(c01, c11, ty), tz);
            return true;
        }

        static float Lerp(float a, float b, float t) => a + (b - a) * t;

        public static long Hash(Vec3[] v, int[] t)
        {
            unchecked
            {
                long h = 1469598103934665603L;
                h = (h ^ v.Length) * 1099511628211L;
                h = (h ^ t.Length) * 1099511628211L;
                int step = Math.Max(1, v.Length / 64);
                for (int i = 0; i < v.Length; i += step)
                {
                    h = (h ^ BitConverter.SingleToInt32Bits(v[i].x)) * 1099511628211L;
                    h = (h ^ BitConverter.SingleToInt32Bits(v[i].y)) * 1099511628211L;
                    h = (h ^ BitConverter.SingleToInt32Bits(v[i].z)) * 1099511628211L;
                }
                return h;
            }
        }

        /// <summary>The length of the mesh's edges that have only one triangle, over the root of its area.</summary>
        public static float OpenEdgeLength(Vec3[] v, int[] t)
        {
            double area = 0;
            for (int i = 0; i + 2 < t.Length; i += 3) area += 0.5 * Vec3.Cross(v[t[i + 1]] - v[t[i]], v[t[i + 2]] - v[t[i]]).Length;
            // Vertices at one place (split at a seam of the texture or the normals) are one: welded at 0.01 mm.
            var weld = new int[v.Length];
            var at = new System.Collections.Generic.Dictionary<(int, int, int), int>(v.Length);
            for (int i = 0; i < v.Length; i++)
            {
                var k = ((int)MathF.Round(v[i].x * 1e5f), (int)MathF.Round(v[i].y * 1e5f), (int)MathF.Round(v[i].z * 1e5f));
                if (!at.TryGetValue(k, out int w)) at[k] = w = i;
                weld[i] = w;
            }
            var count = new System.Collections.Generic.Dictionary<long, int>(t.Length);
            for (int i = 0; i + 2 < t.Length; i += 3)
                for (int e = 0; e < 3; e++)
                {
                    int a = weld[t[i + e]], b = weld[t[i + (e + 1) % 3]];
                    if (a == b) continue;
                    long key = a < b ? ((long)a << 32) | (uint)b : ((long)b << 32) | (uint)a;
                    count.TryGetValue(key, out int c);
                    count[key] = c + 1;
                }
            double open = 0;
            foreach (var kv in count)
                if (kv.Value == 1) open += (v[(int)(kv.Key >> 32)] - v[(int)(kv.Key & 0xFFFFFFFF)]).Length;
            return area > 1e-12 ? (float)(open / Math.Sqrt(area)) : 0f;
        }

        public static long Topology(int vertexCount, int[] t)
        {
            unchecked
            {
                long h = 1469598103934665603L;
                h = (h ^ vertexCount) * 1099511628211L;
                for (int i = 0; i < t.Length; i++) h = (h ^ t[i]) * 1099511628211L;
                return h;
            }
        }

        public byte[] ToBytes()
        {
            using var ms = new MemoryStream(32 + Values.Length * 2);
            using var w = new BinaryWriter(ms);
            w.Write(Magic); w.Write(FormatVersion); w.Write(Name ?? ""); w.Write(MeshHash); w.Write(Lining);
            w.Write(Origin.x); w.Write(Origin.y); w.Write(Origin.z); w.Write(Cell); w.Write(Nx); w.Write(Ny); w.Write(Nz);
            var raw = new byte[Values.Length * 2];
            Buffer.BlockCopy(Values, 0, raw, 0, raw.Length);
            w.Write(raw);
            w.Write(TopologyHash);
            w.Write(Sheet);
            w.Write(Rest.Length);
            foreach (Vec3 v in Rest) { w.Write(v.x); w.Write(v.y); w.Write(v.z); }
            return ms.ToArray();
        }

        public static AnatomyField FromBytes(byte[] bytes)
        {
            using var ms = new MemoryStream(bytes);
            using var r = new BinaryReader(ms);
            if (r.ReadInt32() != Magic) throw new InvalidDataException("not an anatomy field");
            int version = r.ReadInt32();
            if (version != FormatVersion) throw new InvalidDataException("anatomy field format " + version + ", expected " + FormatVersion);
            var f = new AnatomyField { Name = r.ReadString(), MeshHash = r.ReadInt64(), Lining = r.ReadBoolean() };
            f.Origin = new Vec3(r.ReadSingle(), r.ReadSingle(), r.ReadSingle());
            f.Cell = r.ReadSingle(); f.Nx = r.ReadInt32(); f.Ny = r.ReadInt32(); f.Nz = r.ReadInt32();
            f.Values = new short[f.Count];
            byte[] raw = r.ReadBytes(f.Count * 2);
            Buffer.BlockCopy(raw, 0, f.Values, 0, raw.Length);
            f.TopologyHash = r.ReadInt64();
            f.Sheet = r.ReadBoolean();
            f.Rest = new Vec3[r.ReadInt32()];
            for (int i = 0; i < f.Rest.Length; i++) f.Rest[i] = new Vec3(r.ReadSingle(), r.ReadSingle(), r.ReadSingle());
            return f;
        }
    }
}
