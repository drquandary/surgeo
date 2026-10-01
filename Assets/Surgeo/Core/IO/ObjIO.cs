using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Text;
using Surgeo.Core.Geometry;

namespace Surgeo.Core.IO
{
    /// <summary>
    /// Minimal Wavefront OBJ reader/writer. Used by the command line tool, tests and runtime loading of
    /// downloaded models (for example BodyParts3D). Triangulates polygons with a fan. Groups (g/usemtl) become submeshes.
    /// </summary>
    public static class ObjIO
    {
        public static MeshData Load(string path)
        {
            using (var reader = new StreamReader(path))
            {
                var m = Parse(reader);
                m.Name = Path.GetFileNameWithoutExtension(path);
                return m;
            }
        }

        public static MeshData ParseText(string text, string name = "obj")
        {
            using (var reader = new StringReader(text))
            {
                var m = Parse(reader);
                m.Name = name;
                return m;
            }
        }

        public static MeshData Parse(TextReader reader)
        {
            var positions = new List<Vec3>();
            var normalsIn = new List<Vec3>();
            var uvsIn = new List<Vec2>();
            // OBJ faces reference position/uv/normal independently. We unify per unique (p,t,n) tuple.
            var tupleToIndex = new Dictionary<long, int>();
            var outPos = new List<Vec3>();
            var outNrm = new List<Vec3>();
            var outUv = new List<Vec2>();
            var tris = new List<int>();
            var subMeshes = new List<SubMeshRange>();
            int currentMaterial = 0;
            int currentStart = 0;
            var materialNames = new Dictionary<string, int>();
            bool anyNormals = false, anyUvs = false;
            var inv = CultureInfo.InvariantCulture;
            var faceVerts = new List<int>(8);

            string line;
            while ((line = reader.ReadLine()) != null)
            {
                if (line.Length == 0 || line[0] == '#') continue;
                var parts = line.Split((char[])null, StringSplitOptions.RemoveEmptyEntries);
                if (parts.Length == 0) continue;
                switch (parts[0])
                {
                    case "v":
                        if (parts.Length >= 4)
                            positions.Add(new Vec3(ParseF(parts[1], inv), ParseF(parts[2], inv), ParseF(parts[3], inv)));
                        break;
                    case "vn":
                        if (parts.Length >= 4)
                            normalsIn.Add(new Vec3(ParseF(parts[1], inv), ParseF(parts[2], inv), ParseF(parts[3], inv)));
                        break;
                    case "vt":
                        if (parts.Length >= 3)
                            uvsIn.Add(new Vec2(ParseF(parts[1], inv), ParseF(parts[2], inv)));
                        break;
                    case "usemtl":
                    case "g":
                    case "o":
                        {
                            string key = parts.Length > 1 ? parts[1] : "default";
                            if (parts[0] != "usemtl") break; // groups/objects do not change material on their own
                            if (!materialNames.TryGetValue(key, out int mat))
                            {
                                mat = materialNames.Count;
                                materialNames[key] = mat;
                            }
                            if (mat != currentMaterial)
                            {
                                if (tris.Count > currentStart)
                                    subMeshes.Add(new SubMeshRange(currentStart, tris.Count - currentStart, currentMaterial));
                                currentStart = tris.Count;
                                currentMaterial = mat;
                            }
                            break;
                        }
                    case "f":
                        {
                            faceVerts.Clear();
                            for (int i = 1; i < parts.Length; i++)
                            {
                                var comp = parts[i].Split('/');
                                int pi = ParseIndex(comp[0], positions.Count);
                                int ti = comp.Length > 1 && comp[1].Length > 0 ? ParseIndex(comp[1], uvsIn.Count) : -1;
                                int ni = comp.Length > 2 && comp[2].Length > 0 ? ParseIndex(comp[2], normalsIn.Count) : -1;
                                if (pi < 0 || pi >= positions.Count) continue;
                                long key = ((long)pi << 42) ^ ((long)(ti + 1) << 21) ^ (long)(ni + 1);
                                if (!tupleToIndex.TryGetValue(key, out int idx))
                                {
                                    idx = outPos.Count;
                                    tupleToIndex[key] = idx;
                                    outPos.Add(positions[pi]);
                                    if (ni >= 0 && ni < normalsIn.Count) { outNrm.Add(normalsIn[ni]); anyNormals = true; } else outNrm.Add(Vec3.Zero);
                                    if (ti >= 0 && ti < uvsIn.Count) { outUv.Add(uvsIn[ti]); anyUvs = true; } else outUv.Add(Vec2.Zero);
                                }
                                faceVerts.Add(idx);
                            }
                            for (int i = 1; i + 1 < faceVerts.Count; i++)
                            {
                                tris.Add(faceVerts[0]); tris.Add(faceVerts[i]); tris.Add(faceVerts[i + 1]);
                            }
                            break;
                        }
                }
            }
            if (tris.Count > currentStart || subMeshes.Count == 0)
                subMeshes.Add(new SubMeshRange(currentStart, tris.Count - currentStart, currentMaterial));

            var mesh = new MeshData
            {
                Positions = outPos.ToArray(),
                Triangles = tris.ToArray(),
                SubMeshes = subMeshes.ToArray(),
                Normals = anyNormals ? outNrm.ToArray() : null,
                UVs = anyUvs ? outUv.ToArray() : null
            };
            return mesh;
        }

        private static float ParseF(string s, CultureInfo inv)
        {
            return float.TryParse(s, NumberStyles.Float, inv, out float v) ? v : 0f;
        }

        private static int ParseIndex(string s, int count)
        {
            if (!int.TryParse(s, NumberStyles.Integer, CultureInfo.InvariantCulture, out int i)) return -1;
            return i > 0 ? i - 1 : count + i; // negative indices are relative
        }

        public static void Save(MeshData mesh, string path)
        {
            File.WriteAllText(path, ToText(mesh));
        }

        public static string ToText(MeshData mesh)
        {
            var inv = CultureInfo.InvariantCulture;
            var sb = new StringBuilder();
            sb.Append("# Surgeo export: ").Append(mesh.Name).Append('\n');
            for (int i = 0; i < mesh.Positions.Length; i++)
            {
                var p = mesh.Positions[i];
                sb.Append("v ").Append(p.x.ToString("R", inv)).Append(' ').Append(p.y.ToString("R", inv)).Append(' ').Append(p.z.ToString("R", inv)).Append('\n');
            }
            bool n = mesh.HasNormals, t = mesh.HasUVs;
            if (t) for (int i = 0; i < mesh.UVs.Length; i++) sb.Append("vt ").Append(mesh.UVs[i].x.ToString("R", inv)).Append(' ').Append(mesh.UVs[i].y.ToString("R", inv)).Append('\n');
            if (n) for (int i = 0; i < mesh.Normals.Length; i++) { var v = mesh.Normals[i]; sb.Append("vn ").Append(v.x.ToString("R", inv)).Append(' ').Append(v.y.ToString("R", inv)).Append(' ').Append(v.z.ToString("R", inv)).Append('\n'); }
            mesh.EnsureSubMeshes();
            for (int s = 0; s < mesh.SubMeshes.Length; s++)
            {
                var r = mesh.SubMeshes[s];
                sb.Append("usemtl mat").Append(r.MaterialIndex).Append('\n');
                for (int i = r.IndexStart; i + 2 < r.IndexStart + r.IndexCount; i += 3)
                {
                    sb.Append("f");
                    for (int j = 0; j < 3; j++)
                    {
                        int v = mesh.Triangles[i + j] + 1;
                        sb.Append(' ').Append(v);
                        if (t || n) { sb.Append('/'); if (t) sb.Append(v); }
                        if (n) sb.Append('/').Append(v);
                    }
                    sb.Append('\n');
                }
            }
            return sb.ToString();
        }
    }
}
