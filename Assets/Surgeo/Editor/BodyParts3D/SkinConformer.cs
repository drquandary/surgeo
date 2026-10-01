using System;
using System.Collections.Generic;
using UnityEngine;
using Surgeo.Core;
using Surgeo.Core.Geometry;
using Surgeo.Runtime;

namespace Surgeo.Editor.BodyParts3D
{
    /// <summary>
    /// Keeps the parts under the skin. In BodyParts3D some parts reach through the outer skin surface by a few
    /// millimetres (superficial veins on the abdomen, the front of the sternum, neck muscles), which shows as coloured
    /// flecks on a skin covered patient. The conformer finds the outer skin sheet (the skin is two closed sheets, the
    /// outer one encloses the larger volume), and moves any vertex of another part that lies outside it, or less than
    /// a given depth under it, along the local skin normal to that depth. Parts inside the body are untouched.
    /// Signed height: distance from the nearest outer skin vertex along its outward normal (vertex spacing is about 1 cm,
    /// so the height is good to about a millimetre on the body's curvature). Body openings lined by the skin (the eye
    /// sockets, the nose, the mouth) count as outside, so the caller leaves the head alone and skips any part that lies
    /// far "outside": that part sits in such an opening rather than reaching through the skin.
    /// </summary>
    public sealed class SkinConformer
    {
        public const float Cell = 0.01f;
        private readonly Vector3[] _pos;
        private readonly Vector3[] _nrm;
        private readonly Dictionary<long, List<int>> _grid = new Dictionary<long, List<int>>();

        public int OuterVertexCount => _pos.Length;
        public float OuterVolume { get; }

        private SkinConformer(Vector3[] pos, Vector3[] nrm, float volume)
        {
            _pos = pos;
            _nrm = nrm;
            OuterVolume = volume;
            for (int i = 0; i < pos.Length; i++)
            {
                long key = Key(pos[i]);
                if (!_grid.TryGetValue(key, out List<int> list)) _grid[key] = list = new List<int>(4);
                list.Add(i);
            }
        }

        /// <summary>The outer sheet of a skin mesh: the connected component with the largest enclosed volume, normals pointing out.</summary>
        public static SkinConformer FromSkin(MeshData skin)
        {
            int n = skin.VertexCount;
            var parent = new int[n];
            for (int i = 0; i < n; i++) parent[i] = i;
            int Find(int i) { while (parent[i] != i) { parent[i] = parent[parent[i]]; i = parent[i]; } return i; }
            void Union(int a, int b) { a = Find(a); b = Find(b); if (a != b) parent[Math.Max(a, b)] = Math.Min(a, b); }
            int[] t = skin.Triangles;
            for (int k = 0; k < t.Length; k += 3) { Union(t[k], t[k + 1]); Union(t[k], t[k + 2]); }
            var volume = new Dictionary<int, double>();
            for (int k = 0; k < t.Length; k += 3)
            {
                Vec3 a = skin.Positions[t[k]], b = skin.Positions[t[k + 1]], c = skin.Positions[t[k + 2]];
                double v = Vec3.Dot(a, Vec3.Cross(b, c)) / 6.0;
                int r = Find(t[k]);
                volume.TryGetValue(r, out double s);
                volume[r] = s + v;
            }
            int best = -1;
            double bestAbs = 0;
            foreach (var kv in volume) if (Math.Abs(kv.Value) > bestAbs) { bestAbs = Math.Abs(kv.Value); best = kv.Key; }
            double sign = best >= 0 && volume[best] < 0 ? -1.0 : 1.0; // winding inward: flip the normals
            var normals = new Vec3[n];
            for (int k = 0; k < t.Length; k += 3)
            {
                if (Find(t[k]) != best) continue;
                Vec3 a = skin.Positions[t[k]], b = skin.Positions[t[k + 1]], c = skin.Positions[t[k + 2]];
                Vec3 fn = Vec3.Cross(b - a, c - a) * (float)sign;
                normals[t[k]] += fn; normals[t[k + 1]] += fn; normals[t[k + 2]] += fn;
            }
            var pos = new List<Vector3>();
            var nrm = new List<Vector3>();
            for (int i = 0; i < n; i++)
            {
                if (Find(i) != best || normals[i].LengthSq < 1e-20f) continue;
                pos.Add(CoreConvert.ToVector3(skin.Positions[i]));
                nrm.Add(CoreConvert.ToVector3(normals[i].Normalized));
            }
            return new SkinConformer(pos.ToArray(), nrm.ToArray(), (float)bestAbs);
        }

        private static long Key(Vector3 p) => Key(Mathf.FloorToInt(p.x / Cell), Mathf.FloorToInt(p.y / Cell), Mathf.FloorToInt(p.z / Cell));
        private static long Key(int x, int y, int z) => ((long)(x + 100000) << 42) | ((long)(y + 100000) << 21) | (long)(z + 100000);

        /// <summary>Height of p above the outer skin (negative inside) and the skin normal there; NaN when no skin vertex lies within about a centimetre.</summary>
        public float SignedHeight(Vector3 p, out Vector3 normal)
        {
            normal = Vector3.zero;
            int cx = Mathf.FloorToInt(p.x / Cell), cy = Mathf.FloorToInt(p.y / Cell), cz = Mathf.FloorToInt(p.z / Cell);
            int nearest = -1;
            float best = float.MaxValue;
            for (int x = cx - 1; x <= cx + 1; x++)
                for (int y = cy - 1; y <= cy + 1; y++)
                    for (int z = cz - 1; z <= cz + 1; z++)
                    {
                        if (!_grid.TryGetValue(Key(x, y, z), out List<int> list)) continue;
                        for (int i = 0; i < list.Count; i++)
                        {
                            float d = (_pos[list[i]] - p).sqrMagnitude;
                            if (d < best) { best = d; nearest = list[i]; }
                        }
                    }
            if (nearest < 0) return float.NaN;
            normal = _nrm[nearest];
            return Vector3.Dot(p - _pos[nearest], normal);
        }

        /// <summary>Largest signed height of the vertices (negative infinity when none is near the skin); vertices above maxY are ignored.</summary>
        public float MaxHeight(Vector3[] vertices, float maxY = float.PositiveInfinity)
        {
            float maxHeight = float.NegativeInfinity;
            for (int i = 0; i < vertices.Length; i++)
            {
                if (vertices[i].y > maxY) continue;
                float h = SignedHeight(vertices[i], out _);
                if (!float.IsNaN(h) && h > maxHeight) maxHeight = h;
            }
            return maxHeight;
        }

        /// <summary>
        /// Moves every vertex higher than -depth to -depth (along the skin normal), except vertices above maxY. Returns how
        /// many moved; maxHeight is the largest height found.
        /// </summary>
        public int Conform(Vector3[] vertices, float depth, out float maxHeight, float maxY = float.PositiveInfinity)
        {
            int moved = 0;
            maxHeight = float.NegativeInfinity;
            for (int i = 0; i < vertices.Length; i++)
            {
                if (vertices[i].y > maxY) continue;
                float h = SignedHeight(vertices[i], out Vector3 normal);
                if (float.IsNaN(h)) continue;
                if (h > maxHeight) maxHeight = h;
                if (h <= -depth) continue;
                vertices[i] -= normal * (h + depth);
                moved++;
            }
            return moved;
        }
    }
}
