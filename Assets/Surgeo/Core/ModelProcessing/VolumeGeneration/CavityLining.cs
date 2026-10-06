using System;
using System.Collections.Generic;
using Surgeo.Core.Geometry;

namespace Surgeo.Core.Processing
{
    /// <summary>Settings of <see cref="CavityLining.Build"/> (metres).</summary>
    public sealed class CavityLiningSettings
    {
        /// <summary>The lining lies about this far in front of the wall parts, so it covers them (voxel errors included).</summary>
        public float CoverRadius = 0.004f;
        /// <summary>Gaps narrower than about twice this between parts (wall or organ) are closed: no lining goes into them.</summary>
        public float CloseRadius = 0.007f;
        /// <summary>A seed that lies in a part is moved to the nearest open voxel within this distance.</summary>
        public float SeedSearch = 0.03f;
        public int BlurPasses = 1;
        public int SmoothPasses = 4;
        /// <summary>Pieces of the lining with fewer triangles are left out.</summary>
        public int MinPieceTriangles = 200;
        /// <summary>Passes of smoothing along the free edges of the lining (where it runs under an organ).</summary>
        public int EdgeSmoothPasses = 6;
        /// <summary>The free edges and the vertices next to them sink this far (m) away from the cavity, under the organ.</summary>
        public float EdgeTuck = 0.002f;
        /// <summary>The lining keeps this far (m) from the bodies that move (soft bodies at rest).</summary>
        public float SoftClearance = 0.0015f;
        /// <summary>Boundary within this distance (m) of an organ is the organ's own surface: left out.</summary>
        public float OrganContact = 0.0045f;
        /// <summary>
        /// Boundary over a closed gap between the wall and an organ (no part under it, nearer the organ than the wall)
        /// is kept while the wall is within this distance (m): the lining reaches over the gap to the organ, so the gap
        /// does not show the wall's raw parts behind it. About the widest closed gap (2 CloseRadius) and the cover: the
        /// gap between the ascending colon and the iliac fossa lay 13 to 17 mm from the wall.
        /// </summary>
        public float BridgeReach = 0.02f;
    }

    /// <summary>What <see cref="CavityLining.Build"/> made.</summary>
    public sealed class CavityLiningResult
    {
        /// <summary>The lining, its triangles facing into the cavity; null when there is no cavity.</summary>
        public MeshData Mesh;
        /// <summary>Per lining vertex: the label of the nearest wall voxel (what lies under the lining there), -1 none.</summary>
        public int[] VertexLabel;
        /// <summary>Per lining vertex: distance (m) from the vertex to the nearest wall voxel centre.</summary>
        public float[] VertexDepth;
        /// <summary>The cavity voxels (open space reached from the seeds).</summary>
        public bool[] Cavity;
        public int CavityVoxels;
        public int SeedsUsed;
        public int DroppedTriangles;
        public int SmallPiecesRemoved;
        /// <summary>Vertices moved back to keep the clearance from the moving bodies.</summary>
        public int SoftCleared;
        public string Note = "";
    }

    /// <summary>
    /// The lining of a body cavity, made from the parts around it: the wall parts (W, which the lining covers, as the
    /// parietal peritoneum covers the abdominal wall, the retroperitoneal organs and the pelvis) and the organs in the
    /// cavity (O, which have their own surface). The cavity is the open space reached from seed points, once W is grown
    /// by CoverRadius and the gaps narrower than about 2 CloseRadius between any parts are closed. Its boundary
    /// (surface nets) is the lining; the parts of that boundary on an organ, or nearer an organ than the wall and not
    /// near the wall, are left out (the organ's own surface shows there), so the lining runs from the wall up to where an
    /// organ lies on it (over a closed gap between them too); its free edges there are smoothed and sink a little under
    /// the organ. An optional predicate (allowed) limits where the cavity may be
    /// (voxels it rejects count as wall). Bodies that move (soft, the voxels of their rest shape) do not block the
    /// cavity: the lining runs on under them (the wall they lie on), moved back to keep SoftClearance from them.
    /// </summary>
    public static class CavityLining
    {
        public static CavityLiningResult Build(VoxelSpace s, bool[] wall, int[] wallLabel, bool[] organ, IList<Vec3> seeds, CavityLiningSettings settings = null, Func<Vec3, bool> allowed = null, bool[] soft = null)
        {
            settings = settings ?? new CavityLiningSettings();
            var result = new CavityLiningResult();
            int n = s.Count;
            if (wall == null || wall.Length != n || organ == null || organ.Length != n) throw new ArgumentException("wall and organ must have one entry per voxel");
            float v = s.Voxel;

            // W grown by the cover radius; the distance field also gives the nearest wall voxel (its label).
            float[] dW = GapFill.DistanceSquaredNearest(wall, s.Nx, s.Ny, s.Nz, out int[] nearestW);
            float cover = settings.CoverRadius / v;
            float cover2 = cover * cover;
            var solid = new bool[n];
            for (int i = 0; i < n; i++) solid[i] = organ[i] || dW[i] <= cover2;
            bool[] closed = GapFill.Closing(solid, s.Nx, s.Ny, s.Nz, settings.CloseRadius / v);

            // The cavity: open voxels reached from the seeds (6 connected); the border of the box is never cavity, so
            // the boundary is closed inside the box.
            var cavity = new bool[n];
            var stack = new Stack<int>();
            int search = Math.Max(1, (int)Math.Ceiling(settings.SeedSearch / v));
            // Where the cavity may be at all (for example not in the thighs, not under the skin): voxels outside are walls.
            if (allowed != null)
                for (int i = 0; i < n; i++)
                    if (!closed[i] && !allowed(s.Centre(i))) closed[i] = true;
            bool Open(int x, int y, int z) => x > 0 && y > 0 && z > 0 && x < s.Nx - 1 && y < s.Ny - 1 && z < s.Nz - 1 && !closed[s.Index(x, y, z)];
            if (seeds != null)
                foreach (Vec3 seed in seeds)
                {
                    int sx = (int)Math.Floor((seed.x - s.Origin.x) / v), sy = (int)Math.Floor((seed.y - s.Origin.y) / v), sz = (int)Math.Floor((seed.z - s.Origin.z) / v);
                    int best = -1;
                    float bestD = float.MaxValue;
                    for (int dx = -search; dx <= search; dx++)
                        for (int dy = -search; dy <= search; dy++)
                            for (int dz = -search; dz <= search; dz++)
                            {
                                float d2 = dx * dx + dy * dy + dz * dz;
                                if (d2 >= bestD || d2 > search * search) continue;
                                int x = sx + dx, y = sy + dy, z = sz + dz;
                                if (!Open(x, y, z)) continue;
                                best = s.Index(x, y, z);
                                bestD = d2;
                            }
                    if (best < 0 || cavity[best]) { if (best >= 0) result.SeedsUsed++; continue; }
                    result.SeedsUsed++;
                    cavity[best] = true;
                    stack.Push(best);
                    while (stack.Count > 0)
                    {
                        int i = stack.Pop();
                        s.Coords(i, out int x, out int y, out int z);
                        void Visit(int xx, int yy, int zz)
                        {
                            if (!Open(xx, yy, zz)) return;
                            int j = s.Index(xx, yy, zz);
                            if (cavity[j]) return;
                            cavity[j] = true;
                            stack.Push(j);
                        }
                        Visit(x - 1, y, z); Visit(x + 1, y, z); Visit(x, y - 1, z); Visit(x, y + 1, z); Visit(x, y, z - 1); Visit(x, y, z + 1);
                    }
                }
            int cavityCount = 0;
            foreach (bool c in cavity) if (c) cavityCount++;
            result.Cavity = cavity;
            result.CavityVoxels = cavityCount;
            if (cavityCount == 0) { result.Note = "no cavity reached from the seeds"; return result; }

            // The boundary of the cavity, facing into it (the field is 1 outside the cavity; surface nets face the lower
            // field).
            var outside = new bool[n];
            for (int i = 0; i < n; i++) outside[i] = !cavity[i];
            float[] field = GapFill.Blur(outside, s.Nx, s.Ny, s.Nz, Math.Max(0, settings.BlurPasses));
            MeshData surface = GapFill.SurfaceNets(field, s.Nx, s.Ny, s.Nz, 0.5f, s.Origin, v, settings.SmoothPasses);

            // Leave out the triangles on an organ (within OrganContact of it) and those nearer an organ than the grown
            // wall unless the wall is within BridgeReach (over a closed gap between the wall and an organ: kept, so
            // the lining reaches to the organ and the gap's far side does not show).
            float[] dO = GapFill.DistanceSquared(organ, s.Nx, s.Ny, s.Nz);
            float contact = settings.OrganContact / v, reach = settings.BridgeReach / v;
            var keep = new List<int>(surface.Triangles.Length);
            int dropped = 0;
            for (int t = 0; t + 2 < surface.Triangles.Length; t += 3)
            {
                Vec3 c = (surface.Positions[surface.Triangles[t]] + surface.Positions[surface.Triangles[t + 1]] + surface.Positions[surface.Triangles[t + 2]]) * (1f / 3f);
                int i = s.IndexOf(c);
                if (i < 0) { dropped++; continue; }
                float distO = dO[i] >= float.MaxValue ? float.MaxValue : (float)Math.Sqrt(dO[i]);
                float distW = dW[i] >= float.MaxValue ? float.MaxValue : Math.Max(0f, (float)Math.Sqrt(dW[i]) - cover);
                if (distO < contact || (distO < distW && distW > reach)) { dropped++; continue; }
                keep.Add(surface.Triangles[t]); keep.Add(surface.Triangles[t + 1]); keep.Add(surface.Triangles[t + 2]);
            }
            result.DroppedTriangles = dropped;
            int[] tris = keep.ToArray();
            result.SmallPiecesRemoved = RemoveSmallPieces(ref tris, surface.VertexCount, settings.MinPieceTriangles);

            // Compact the vertices.
            var map = new int[surface.VertexCount];
            for (int i = 0; i < map.Length; i++) map[i] = -1;
            var pos = new List<Vec3>();
            for (int k = 0; k < tris.Length; k++)
            {
                int a = tris[k];
                if (map[a] < 0) { map[a] = pos.Count; pos.Add(surface.Positions[a]); }
                tris[k] = map[a];
            }
            if (tris.Length == 0) { result.Note = "the cavity boundary lies on organs only"; return result; }
            Vec3[] verts = pos.ToArray();
            FinishEdges(verts, tris, settings);
            if (soft != null && soft.Length == n && settings.SoftClearance > 0f)
            {
                float[] dS = GapFill.DistanceSquared(soft, s.Nx, s.Ny, s.Nz);
                Vec3[] nrm = Normals(verts, tris);
                for (int k = 0; k < verts.Length; k++)
                {
                    int i = s.IndexOf(verts[k]);
                    if (i < 0 || dS[i] >= float.MaxValue) continue;
                    // Distance to the soft body's surface: from the voxel centre distance, less half a voxel.
                    float d = (float)Math.Sqrt(dS[i]) * v - 0.5f * v;
                    if (d >= settings.SoftClearance) continue;
                    verts[k] = verts[k] - nrm[k] * (settings.SoftClearance - d);
                    result.SoftCleared++;
                }
            }
            var mesh = new MeshData(verts, tris, "cavity lining");
            result.Mesh = mesh;
            result.VertexLabel = new int[mesh.VertexCount];
            result.VertexDepth = new float[mesh.VertexCount];
            for (int k = 0; k < mesh.VertexCount; k++)
            {
                int i = s.IndexOf(mesh.Positions[k]);
                int w = i >= 0 ? nearestW[i] : -1;
                result.VertexLabel[k] = w >= 0 && wallLabel != null ? wallLabel[w] : -1;
                result.VertexDepth[k] = w >= 0 ? Vec3.Distance(mesh.Positions[k], s.Centre(w)) : float.MaxValue;
            }
            result.Note = cavityCount + " cavity voxels (" + (cavityCount * v * v * v * 1000f).ToString("0.00", System.Globalization.CultureInfo.InvariantCulture) + " litres) from " +
                          result.SeedsUsed + " seeds; boundary " + surface.TriangleCount + " triangles, " + dropped + " on organs left out, " + result.SmallPiecesRemoved +
                          " small pieces removed; lining " + mesh.TriangleCount + " triangles" + (soft != null ? ", " + result.SoftCleared + " vertices moved back from the moving bodies" : "");
            return result;
        }

        /// <summary>Area weighted vertex normals (the direction the triangles face).</summary>
        public static Vec3[] Normals(Vec3[] v, int[] tris)
        {
            var n = new Vec3[v.Length];
            for (int t = 0; t + 2 < tris.Length; t += 3)
            {
                Vec3 f = Vec3.Cross(v[tris[t + 1]] - v[tris[t]], v[tris[t + 2]] - v[tris[t]]);
                n[tris[t]] += f; n[tris[t + 1]] += f; n[tris[t + 2]] += f;
            }
            for (int i = 0; i < n.Length; i++) n[i] = n[i].Normalized;
            return n;
        }

        /// <summary>
        /// The free edges (edges of one triangle) smoothed along themselves, then the edges and two rings in from them
        /// moved back from the cavity (against the normal) by EdgeTuck, less with each ring.
        /// </summary>
        public static void FinishEdges(Vec3[] v, int[] tris, CavityLiningSettings settings)
        {
            var edgeUse = new Dictionary<long, int>();
            long Key(int a, int b) => a < b ? ((long)a << 32) | (uint)b : ((long)b << 32) | (uint)a;
            for (int t = 0; t + 2 < tris.Length; t += 3)
                for (int e = 0; e < 3; e++)
                {
                    long k = Key(tris[t + e], tris[t + (e + 1) % 3]);
                    edgeUse.TryGetValue(k, out int c);
                    edgeUse[k] = c + 1;
                }
            var along = new Dictionary<int, List<int>>();
            foreach (var kv in edgeUse)
            {
                if (kv.Value != 1) continue;
                int a = (int)(kv.Key >> 32), b = (int)(kv.Key & 0xffffffff);
                if (!along.TryGetValue(a, out var la)) along[a] = la = new List<int>(2);
                if (!along.TryGetValue(b, out var lb)) along[b] = lb = new List<int>(2);
                la.Add(b); lb.Add(a);
            }
            if (along.Count == 0) return;
            var next = new Dictionary<int, Vec3>();
            for (int pass = 0; pass < settings.EdgeSmoothPasses; pass++)
            {
                next.Clear();
                foreach (var kv in along)
                {
                    Vec3 m = Vec3.Zero;
                    foreach (int j in kv.Value) m += v[j];
                    next[kv.Key] = v[kv.Key] * 0.5f + m * (0.5f / kv.Value.Count);
                }
                foreach (var kv in next) v[kv.Key] = kv.Value;
            }
            if (settings.EdgeTuck <= 0f) return;
            // Rings in from the edge (0 on it).
            var ring = new int[v.Length];
            for (int i = 0; i < ring.Length; i++) ring[i] = int.MaxValue;
            foreach (int b in along.Keys) ring[b] = 0;
            for (int r = 1; r <= 2; r++)
                for (int t = 0; t + 2 < tris.Length; t += 3)
                {
                    int a = tris[t], b = tris[t + 1], c = tris[t + 2];
                    int m = Math.Min(ring[a], Math.Min(ring[b], ring[c]));
                    if (m != r - 1) continue;
                    if (ring[a] > r) ring[a] = r;
                    if (ring[b] > r) ring[b] = r;
                    if (ring[c] > r) ring[c] = r;
                }
            Vec3[] nrm = Normals(v, tris);
            for (int i = 0; i < v.Length; i++)
                if (ring[i] <= 2) v[i] = v[i] - nrm[i] * (settings.EdgeTuck * (1f - ring[i] / 3f));
        }

        /// <summary>Removes the edge connected pieces of a triangle list with fewer than minTriangles; returns how many.</summary>
        public static int RemoveSmallPieces(ref int[] tris, int vertexCount, int minTriangles)
        {
            int tc = tris.Length / 3;
            if (tc == 0 || minTriangles <= 1) return 0;
            // Union-find over vertices.
            var parent = new int[vertexCount];
            for (int i = 0; i < vertexCount; i++) parent[i] = i;
            int Find(int a) { while (parent[a] != a) { parent[a] = parent[parent[a]]; a = parent[a]; } return a; }
            for (int t = 0; t < tc; t++)
            {
                int a = Find(tris[3 * t]), b = Find(tris[3 * t + 1]), c = Find(tris[3 * t + 2]);
                parent[b] = a;
                parent[Find(c)] = Find(a);
            }
            var size = new Dictionary<int, int>();
            for (int t = 0; t < tc; t++)
            {
                int r = Find(tris[3 * t]);
                size.TryGetValue(r, out int cnt);
                size[r] = cnt + 1;
            }
            int removed = 0;
            foreach (var kv in size) if (kv.Value < minTriangles) removed++;
            if (removed == 0) return 0;
            var keep = new List<int>(tris.Length);
            for (int t = 0; t < tc; t++)
            {
                if (size[Find(tris[3 * t])] < minTriangles) continue;
                keep.Add(tris[3 * t]); keep.Add(tris[3 * t + 1]); keep.Add(tris[3 * t + 2]);
            }
            tris = keep.ToArray();
            return removed;
        }
    }
}
