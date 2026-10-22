using System;
using System.Collections.Generic;

namespace Surgeo.Core.Tissue
{
    /// <summary>
    /// The ways the instruments and the scope take from their ports to the work, kept clear of the organs that can be moved
    /// aside (the small bowel when the table tilts): each connected piece of an organ's mesh in a way is moved out of it to
    /// one side, square to it (moving each vertex straight out of the line opened a loop round the shaft), and the move
    /// spreads over the organ's mesh (Spread rounds, each vertex at least the mean of its neighbours'), so a loop
    /// is moved aside as a whole, not dented where a shaft passes. Without it the appendectomy's endoloop, sealer and scissors
    /// went 4 to 9 cm through small bowel from their ports, and OrganGive dented it there as each shaft passed.
    /// </summary>
    public sealed class OrganCorridors
    {
        public readonly List<(Vec3 a, Vec3 b)> Ways = new List<(Vec3 a, Vec3 b)>();
        /// <summary>How far (m) from a way's line the organs are kept.</summary>
        public float Radius = 0.015f;
        /// <summary>The most (m) a vertex is moved.</summary>
        public float MaxShift = 0.05f;
        public int Spread = 12;
        /// <summary>The way out for a vertex on a way's line (square to the line).</summary>
        public Vec3 Fallback = new Vec3(0.75f, 0.6f, 0.1f).Normalized;

        /// <summary>The move out of the ways for a point (the largest of the ways'), zero when clear of them all.</summary>
        public Vec3 Need(Vec3 p)
        {
            Vec3 best = Vec3.Zero;
            float bestLen = 0f;
            foreach (var (a, b) in Ways)
            {
                Vec3 ab = b - a;
                float l2 = ab.LengthSq;
                float t = l2 > 1e-12f ? Math.Max(0f, Math.Min(1f, Vec3.Dot(p - a, ab) / l2)) : 0f;
                Vec3 q = a + ab * t;
                Vec3 off = p - q;
                float d = off.Length;
                if (d >= Radius) continue;
                Vec3 dir;
                if (d > 1e-5f) dir = off / d;
                else
                {
                    Vec3 axis = l2 > 1e-12f ? ab / (float)Math.Sqrt(l2) : Vec3.Zero;
                    dir = (Fallback - axis * Vec3.Dot(Fallback, axis)).Normalized;
                }
                float need = Radius - d;
                if (need > bestLen) { bestLen = need; best = dir * need; }
            }
            return best;
        }

        /// <summary>
        /// The move along u (unit, square to the way) that takes p out to Radius from the way's line (0 when clear or past
        /// the way's ends): a whole loop moved one way, so a tube across the way is pushed aside, not opened round it.
        /// </summary>
        float AlongToClear(Vec3 p, Vec3 a, Vec3 b, Vec3 u)
        {
            Vec3 ab = b - a;
            float l2 = ab.LengthSq;
            if (l2 < 1e-12f) return 0f;
            float t = Vec3.Dot(p - a, ab) / l2;
            if (t < 0f || t > 1f) return 0f;
            Vec3 o = p - (a + ab * t);
            float d2 = o.LengthSq;
            if (d2 >= Radius * Radius) return 0f;
            float ou = Vec3.Dot(o, u);
            return -ou + (float)Math.Sqrt(Math.Max(0f, Radius * Radius - d2 + ou * ou));
        }

        /// <summary>Moves the mesh's vertices out of the ways (in place); returns the vertices moved, most the largest move (m).</summary>
        public int Clear(Vec3[] v, int[] triangles, out float most)
        {
            most = 0f;
            int n = v.Length;
            var near = new bool[n];
            bool any = false;
            for (int i = 0; i < n; i++) if (Need(v[i]).LengthSq > 0f) { near[i] = true; any = true; }
            if (!any) return 0;
            var nbrs = new List<int>[n];
            for (int i = 0; i < n; i++) nbrs[i] = new List<int>(6);
            for (int k = 0; k + 2 < triangles.Length; k += 3)
                for (int e = 0; e < 3; e++)
                {
                    int a = triangles[k + e], b = triangles[k + (e + 1) % 3];
                    if ((uint)a >= (uint)n || (uint)b >= (uint)n) continue;
                    if (!nbrs[a].Contains(b)) nbrs[a].Add(b);
                    if (!nbrs[b].Contains(a)) nbrs[b].Add(a);
                }
            // Connected pieces of the mesh (each loop), each moved out of each way in one direction: from the way's line to
            // the middle of the piece's vertices in the way (the short way out), square to the line.
            var piece = new int[n];
            for (int i = 0; i < n; i++) piece[i] = -1;
            int pieces = 0;
            var stack = new Stack<int>();
            for (int i = 0; i < n; i++)
            {
                if (piece[i] >= 0) continue;
                piece[i] = pieces;
                stack.Push(i);
                while (stack.Count > 0)
                {
                    int k = stack.Pop();
                    foreach (int j in nbrs[k]) if (piece[j] < 0) { piece[j] = pieces; stack.Push(j); }
                }
                pieces++;
            }
            var need = new Vec3[n];
            for (int w = 0; w < Ways.Count; w++)
            {
                var (a, b) = Ways[w];
                Vec3 ab = b - a;
                float l2 = ab.LengthSq;
                if (l2 < 1e-12f) continue;
                Vec3 axis = ab / (float)Math.Sqrt(l2);
                var sum = new Vec3[pieces];
                var count = new int[pieces];
                for (int i = 0; i < n; i++)
                {
                    if (!near[i]) continue;
                    float t = Vec3.Dot(v[i] - a, ab) / l2;
                    if (t < 0f || t > 1f) continue;
                    Vec3 o = v[i] - (a + ab * t);
                    if (o.LengthSq >= Radius * Radius) continue;
                    sum[piece[i]] += o;
                    count[piece[i]]++;
                }
                var dir = new Vec3[pieces];
                for (int q = 0; q < pieces; q++)
                {
                    if (count[q] == 0) continue;
                    Vec3 m = sum[q] / count[q];
                    m -= axis * Vec3.Dot(m, axis);
                    if (m.Length < 1e-4f) m = Fallback - axis * Vec3.Dot(Fallback, axis);
                    dir[q] = m.Normalized;
                }
                for (int i = 0; i < n; i++)
                {
                    if (!near[i] || count[piece[i]] == 0) continue;
                    float s = AlongToClear(v[i], a, b, dir[piece[i]]);
                    if (s * s > need[i].LengthSq) need[i] = dir[piece[i]] * s;
                }
            }
            var share = (Vec3[])need.Clone();
            var next = new Vec3[n];
            for (int round = 0; round < Spread; round++)
            {
                for (int i = 0; i < n; i++)
                {
                    if (nbrs[i].Count == 0) { next[i] = need[i]; continue; }
                    Vec3 sum = Vec3.Zero;
                    foreach (int j in nbrs[i]) sum += share[j];
                    Vec3 mean = sum / nbrs[i].Count;
                    next[i] = mean.LengthSq > need[i].LengthSq ? mean : need[i];
                }
                (share, next) = (next, share);
            }
            int moved = 0;
            for (int i = 0; i < n; i++)
            {
                Vec3 s = share[i];
                float l = s.Length;
                if (l < 1e-5f) continue;
                if (l > MaxShift) { s *= MaxShift / l; l = MaxShift; }
                v[i] += s;
                most = Math.Max(most, l);
                moved++;
            }
            return moved;
        }
    }
}
