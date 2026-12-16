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
        // Keep the gas mask intact for volume measurements. Only the enclosing
        // surface includes adjacent organs and deformable tissue.
        public bool ClosedEnvelope;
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
        /// <summary>
        /// The moving bodies are cavity even where wall parts overlap them (an appendix in the iliac fossa's fat): the lining
        /// runs behind them. Off, it ran through them along the wall's surface, and they lay partly behind the lining as built.
        /// </summary>
        public bool SoftOpensWall = true;
        /// <summary>The cavity reaches this far (m) round the moving bodies (SoftOpensWall), so the lining lies behind a thin sheet (a mesoappendix), not through it. 8 mm left 43 % less soft behind it in the appendectomy, but the cholecystectomy went 49 % more into the organs (fuzz).</summary>
        public float SoftOpenReach = 0.004f;
        /// <summary>
        /// The cavity reaches this far (m) round the deep soft bodies (Build's softDeep: the cystic artery and duct, which
        /// lay up to 12 and 5.5 mm behind the lining as built and came out through it when clipped, mv22), past the wall
        /// vessels keepCover names except those keepCoverDeep names (the veins). 0: off.
        /// </summary>
        public float SoftDeepReach = 0f;
        /// <summary>Boundary within this distance (m) of an organ is the organ's own surface: left out.</summary>
        public float OrganContact = 0.0045f;
        /// <summary>
        /// Boundary over a closed gap between the wall and an organ (no part under it, nearer the organ than the wall)
        /// is kept while the wall is within this distance (m): the lining reaches over the gap to the organ, so the gap
        /// does not show the wall's raw parts behind it. About the widest closed gap (2 CloseRadius) and the cover: the
        /// gap between the ascending colon and the iliac fossa lay 13 to 17 mm from the wall.
        /// </summary>
        public float BridgeReach = 0.02f;
        /// <summary>
        /// Where the moving bodies (soft) lie the cover thins to this (m): the lining runs behind them, not over the parts
        /// of them that lie within the cover of the wall (an organ that slides or lifts would otherwise be lined where it
        /// lay on the wall).
        /// </summary>
        public float SoftCoverMin = 0.0015f;
        /// <summary>Distance (m) from the moving bodies over which the cover grows back to CoverRadius (smoothly).</summary>
        public float SoftCoverFade = 0.008f;
        /// <summary>
        /// The kept part of the boundary is cut along a smooth line: the zero line of a keep value at the vertices
        /// (the rules of OrganContact and BridgeReach as distances, read between the voxels and smoothed over the surface)
        /// instead of triangle by triangle (which left saw teeth one triangle wide along the free edges).
        /// </summary>
        public bool SmoothClip = true;
        /// <summary>Passes of smoothing along the free edges after the smooth cut (EdgeSmoothPasses after a cut by triangle).</summary>
        public int ClipEdgeSmoothPasses = 3;
        /// <summary>Passes of smoothing of the keep value over the surface before the cut.</summary>
        public int KeepSmoothPasses = 6;
        /// <summary>
        /// Free edges within SinkReach (m) of an organ go this far (m) into it, and the SinkRings rings of vertices next
        /// to them part of the way, so the lining meets the organ without a slit into the gap behind the edge.
        /// </summary>
        public float EdgeSink = 0.001f;
        public float SinkReach = 0.009f;
        public int SinkRings = 3;
    }

    /// <summary>What <see cref="CavityLining.Build"/> made.</summary>
    public sealed class CavityLiningResult
    {
        /// <summary>Voxels opened round the deep soft bodies (SoftDeepReach).</summary>
        public int DeepOpened;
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
        /// <summary>Free edge vertices that went into an organ (EdgeSink).</summary>
        public int EdgesSunk;
        public string Note = "";
    }

    /// <summary>
    /// The lining of a body cavity, made from the parts around it: the wall parts (W, which the lining covers, as the
    /// parietal peritoneum covers the abdominal wall, the retroperitoneal organs and the pelvis) and the organs in the
    /// cavity (O, which have their own surface). The cavity is the open space reached from seed points, once W is grown
    /// by CoverRadius and the gaps narrower than about 2 CloseRadius between any parts are closed. Its boundary
    /// (surface nets) is the lining; the parts of that boundary on an organ, or nearer an organ than the wall and not
    /// near the wall, are left out (the organ's own surface shows there), so the lining runs from the wall up to where an
    /// organ lies on it (over a closed gap between them too). The part left out is cut along a smooth line (SmoothClip)
    /// and the free edges there go into the organ (EdgeSink), so the lining meets the organ without a saw edge or a slit.
    /// An optional predicate (allowed) limits where the cavity may be
    /// (voxels it rejects count as wall). Bodies that move (soft: the voxels of every shape they take) do not block the
    /// cavity: the lining runs on under them (the wall they lie on, the cover thinned there), moved back to keep
    /// SoftClearance from them, so a body that moves away shows the lining under it, not an edge. Where wall parts overlap
    /// a moving body the cavity opens round it (SoftOpensWall), except near the wall parts keepCover names (by label).
    /// </summary>
    public static class CavityLining
    {
        public static CavityLiningResult Build(VoxelSpace s, bool[] wall, int[] wallLabel, bool[] organ, IList<Vec3> seeds, CavityLiningSettings settings = null, Func<Vec3, bool> allowed = null, bool[] soft = null, Func<int, bool> keepCover = null, bool[] softDeep = null, Func<int, bool> keepCoverDeep = null)
        {
            settings = settings ?? new CavityLiningSettings();
            var result = new CavityLiningResult();
            int n = s.Count;
            if (wall == null || wall.Length != n || organ == null || organ.Length != n) throw new ArgumentException("wall and organ must have one entry per voxel");
            float v = s.Voxel;

            // W grown by the cover radius (thinner where the moving bodies lie); the distance field also gives the
            // nearest wall voxel (its label).
            float[] dW = GapFill.DistanceSquaredNearest(wall, s.Nx, s.Ny, s.Nz, out int[] nearestW);
            bool hasSoft = soft != null && soft.Length == n;
            float[] dS = hasSoft ? GapFill.DistanceSquared(soft, s.Nx, s.Ny, s.Nz) : null;
            var coverAt = new float[n];
            float coverMin = Math.Min(settings.SoftCoverMin, settings.CoverRadius);
            for (int i = 0; i < n; i++)
            {
                float c = settings.CoverRadius;
                if (hasSoft && dS[i] < float.MaxValue && settings.SoftCoverFade > 0f)
                {
                    float t = Math.Min(1f, (float)Math.Sqrt(dS[i]) * v / settings.SoftCoverFade);
                    c = coverMin + (settings.CoverRadius - coverMin) * t * t * (3f - 2f * t);
                }
                coverAt[i] = c;
            }
            var solid = new bool[n];
            for (int i = 0; i < n; i++) solid[i] = organ[i] || (dW[i] < float.MaxValue && Math.Sqrt(dW[i]) * v <= coverAt[i]);
            bool[] closed = GapFill.Closing(solid, s.Nx, s.Ny, s.Nz, settings.CloseRadius / v);
            if (hasSoft && settings.SoftOpensWall)
                for (int i = 0; i < n; i++)
                {
                    if (organ[i] || dS[i] >= float.MaxValue || Math.Sqrt(dS[i]) * v > settings.SoftOpenReach) continue;
                    // The wall parts that keep their cover (the vessels): the lining stays over them, so they never show bare.
                    int w = nearestW[i];
                    if (keepCover != null && wallLabel != null && w >= 0 && wallLabel[w] >= 0 && keepCover(wallLabel[w])) continue;
                    closed[i] = false;
                }
            if (softDeep != null && softDeep.Length == n && settings.SoftDeepReach > 0f)
            {
                float[] dD = GapFill.DistanceSquared(softDeep, s.Nx, s.Ny, s.Nz);
                int opened = 0;
                for (int i = 0; i < n; i++)
                {
                    if (organ[i] || !closed[i] || dD[i] >= float.MaxValue || Math.Sqrt(dD[i]) * v > settings.SoftDeepReach) continue;
                    int w = nearestW[i];
                    if (keepCoverDeep != null && wallLabel != null && w >= 0 && wallLabel[w] >= 0 && keepCoverDeep(wallLabel[w])) continue;
                    closed[i] = false;
                    opened++;
                }
                result.DeepOpened = opened;
            }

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
            if (settings.ClosedEnvelope)
            {
                // Extend only through tissue connected to the gas space. Unrelated
                // anatomy elsewhere in the voxel box must not become a second shell.
                for (int i = 0; i < n; ++i)
                    if (cavity[i]) stack.Push(i);
                while (stack.Count > 0)
                {
                    int i = stack.Pop();
                    s.Coords(i, out int x, out int y, out int z);
                    void Extend(int a, int b, int c)
                    {
                        if (a <= 0 || b <= 0 || c <= 0 || a >= s.Nx-1 || b >= s.Ny-1 || c >= s.Nz-1) return;
                        int k = s.Index(a,b,c);
                        if (!outside[k] || !(organ[k] || (hasSoft && soft[k]))) return;
                        if (allowed != null && !allowed(s.Centre(k))) return;
                        outside[k] = false;
                        stack.Push(k);
                    }
                    Extend(x-1,y,z); Extend(x+1,y,z); Extend(x,y-1,z);
                    Extend(x,y+1,z); Extend(x,y,z-1); Extend(x,y,z+1);
                }
            }
            float[] field = GapFill.Blur(outside, s.Nx, s.Ny, s.Nz, Math.Max(0, settings.BlurPasses));
            MeshData surface = GapFill.SurfaceNets(field, s.Nx, s.Ny, s.Nz, 0.5f, s.Origin, v, settings.SmoothPasses);

            // Leave out the triangles on an organ (within OrganContact of it) and those nearer an organ than the grown
            // wall unless the wall is within BridgeReach (over a closed gap between the wall and an organ: kept, so
            // the lining reaches to the organ and the gap's far side does not show).
            float[] dO = GapFill.DistanceSquared(organ, s.Nx, s.Ny, s.Nz);
            // The distances in metres: to the nearest organ voxel, and past the (thinned) cover of the wall.
            const float Far = 1f;
            var distOm = new float[n];
            var distWm = new float[n];
            for (int i = 0; i < n; i++)
            {
                distOm[i] = dO[i] >= float.MaxValue ? Far : Math.Min(Far, (float)Math.Sqrt(dO[i]) * v);
                distWm[i] = dW[i] >= float.MaxValue ? Far : Math.Min(Far, Math.Max(0f, (float)Math.Sqrt(dW[i]) * v - coverAt[i]));
            }
            float contactM = settings.OrganContact, reachM = settings.BridgeReach;
            Vec3[] spos = surface.Positions;
            int[] stris = surface.Triangles;
            int dropped = 0;
            if (settings.ClosedEnvelope) { /* keep the complete isosurface */ }
            else if (settings.SmoothClip)
            {
                // The keep value at the vertices (> 0 kept): on no organ, and nearer the wall than an organ or within
                // the bridge's reach of the wall.
                var f = new float[spos.Length];
                for (int k = 0; k < spos.Length; k++)
                {
                    float dOk = s.Sample(distOm, spos[k]), dWk = s.Sample(distWm, spos[k]);
                    f[k] = Math.Min(dOk - contactM, Math.Max(dOk - dWk, reachM - dWk));
                }
                SmoothValues(f, stris, settings.KeepSmoothPasses);
                for (int t = 0; t + 2 < stris.Length; t += 3) if (f[stris[t]] < 0f || f[stris[t + 1]] < 0f || f[stris[t + 2]] < 0f) dropped++;
                ClipByValue(spos, stris, f, out spos, out stris);
            }
            else
            {
                float contact = settings.OrganContact / v, reach = settings.BridgeReach / v;
                var keepTris = new List<int>(stris.Length);
                for (int t = 0; t + 2 < stris.Length; t += 3)
                {
                    Vec3 c = (spos[stris[t]] + spos[stris[t + 1]] + spos[stris[t + 2]]) * (1f / 3f);
                    int i = s.IndexOf(c);
                    if (i < 0) { dropped++; continue; }
                    float distO = dO[i] >= float.MaxValue ? float.MaxValue : (float)Math.Sqrt(dO[i]);
                    float distW = dW[i] >= float.MaxValue ? float.MaxValue : Math.Max(0f, (float)Math.Sqrt(dW[i]) - coverAt[i] / v);
                    if (distO < contact || (distO < distW && distW > reach)) { dropped++; continue; }
                    keepTris.Add(stris[t]); keepTris.Add(stris[t + 1]); keepTris.Add(stris[t + 2]);
                }
                stris = keepTris.ToArray();
            }
            result.DroppedTriangles = dropped;
            int[] tris = stris;
            result.SmallPiecesRemoved = RemoveSmallPieces(ref tris, spos.Length, settings.MinPieceTriangles);

            // Compact the vertices.
            var map = new int[spos.Length];
            for (int i = 0; i < map.Length; i++) map[i] = -1;
            var pos = new List<Vec3>();
            for (int k = 0; k < tris.Length; k++)
            {
                int a = tris[k];
                if (map[a] < 0) { map[a] = pos.Count; pos.Add(spos[a]); }
                tris[k] = map[a];
            }
            if (tris.Length == 0) { result.Note = "the cavity boundary lies on organs only"; return result; }
            Vec3[] verts = pos.ToArray();
            // The free edges smoothed along themselves (a cut triangle by triangle needs more), then those near an
            // organ go into it and the others tuck back from the cavity.
            SmoothFreeEdges(verts, tris, settings.SmoothClip ? settings.ClipEdgeSmoothPasses : settings.EdgeSmoothPasses);
            bool[] sunk = settings.EdgeSink > 0f ? SinkEdges(verts, tris, s, distOm, settings, out result.EdgesSunk) : null;
            TuckEdges(verts, tris, settings, sunk);
            if (hasSoft && settings.SoftClearance > 0f)
            {
                // The distance to the soft bodies' surface (the voxel centre distance less half a voxel), read between
                // the voxels, and the move it asks for smoothed over the surface: a move vertex by vertex from the
                // nearest voxel left a stepped crease where it began.
                var distSm = new float[n];
                for (int i = 0; i < n; i++) distSm[i] = dS[i] >= float.MaxValue ? Far : Math.Min(Far, (float)Math.Sqrt(dS[i]) * v);
                Vec3[] nrm = Normals(verts, tris);
                var push = new float[verts.Length];
                for (int k = 0; k < verts.Length; k++) push[k] = Math.Max(0f, settings.SoftClearance - (s.Sample(distSm, verts[k]) - 0.5f * v));
                SmoothValues(push, tris, 3);
                for (int k = 0; k < verts.Length; k++)
                {
                    if (push[k] < 1e-5f) continue;
                    verts[k] = verts[k] - nrm[k] * push[k];
                    result.SoftCleared++;
                }
            }
            if (settings.ClosedEnvelope)
            {
                var edges = new Dictionary<long, (int count, int balance)>();
                for (int i = 0; i < tris.Length; i += 3)
                    for (int j = 0; j < 3; j++)
                    {
                        int a = tris[i+j], b = tris[i+(j+1)%3];
                        long key = ((long)Math.Min(a,b) << 32) | (uint)Math.Max(a,b);
                        edges.TryGetValue(key, out var edge);
                        edges[key] = (edge.count + 1, edge.balance + (a < b ? 1 : -1));
                    }
                foreach (var edge in edges.Values)
                    if (edge.count != 2 || edge.balance != 0)
                        throw new InvalidOperationException("Closed lining failed edge incidence or winding. Scene build stopped.");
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
                          result.SeedsUsed + " seeds; boundary " + surface.TriangleCount + " triangles, " + dropped + " on organs left out (" + (settings.SmoothClip ? "or cut, along a smooth line" : "by triangle") + "), " + result.SmallPiecesRemoved +
                          " small pieces removed; lining " + mesh.TriangleCount + " triangles, " + result.EdgesSunk + " free edge vertices into the organs" + (hasSoft ? ", " + result.SoftCleared + " vertices moved back from the moving bodies" : "");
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

        /// <summary>The free edges of a triangle list: per vertex on one, its neighbours along the free edges.</summary>
        public static Dictionary<int, List<int>> FreeEdgeNeighbours(int[] tris)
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
            return along;
        }

        /// <summary>The vertex neighbours of a triangle list (each vertex's edge neighbours, no repeats).</summary>
        public static List<int>[] Neighbours(int vertexCount, int[] tris)
        {
            var nbr = new List<int>[vertexCount];
            for (int i = 0; i < vertexCount; i++) nbr[i] = new List<int>(6);
            for (int t = 0; t + 2 < tris.Length; t += 3)
                for (int e = 0; e < 3; e++)
                {
                    int a = tris[t + e], b = tris[t + (e + 1) % 3];
                    if (!nbr[a].Contains(b)) nbr[a].Add(b);
                    if (!nbr[b].Contains(a)) nbr[b].Add(a);
                }
            return nbr;
        }

        /// <summary>Passes of smoothing of a value per vertex over the surface (half way to the neighbours' mean).</summary>
        public static void SmoothValues(float[] f, int[] tris, int passes)
        {
            if (passes <= 0 || f.Length == 0) return;
            List<int>[] nbr = Neighbours(f.Length, tris);
            var next = new float[f.Length];
            for (int pass = 0; pass < passes; pass++)
            {
                for (int i = 0; i < f.Length; i++)
                {
                    if (nbr[i].Count == 0) { next[i] = f[i]; continue; }
                    float m = 0f;
                    foreach (int j in nbr[i]) m += f[j];
                    next[i] = 0.5f * f[i] + 0.5f * m / nbr[i].Count;
                }
                Array.Copy(next, f, f.Length);
            }
        }

        /// <summary>
        /// The part of a triangle list where a value per vertex is not negative, cut along the value's zero line: a
        /// triangle with some vertices below zero keeps its part above, with new vertices where its edges cross zero
        /// (one per edge, shared by the triangles on it). The winding stays. The kept vertices keep their indices (the
        /// new ones follow them; unused ones stay in the list).
        /// </summary>
        public static void ClipByValue(Vec3[] positions, int[] tris, float[] value, out Vec3[] outPositions, out int[] outTris)
        {
            var f = (float[])value.Clone();
            // A value of exactly zero would put a crossing on the vertex (a triangle of no area).
            for (int i = 0; i < f.Length; i++) if (Math.Abs(f[i]) < 1e-7f) f[i] = 1e-7f;
            var pos = new List<Vec3>(positions);
            var cross = new Dictionary<long, int>();
            int Cross(int a, int b)
            {
                long key = a < b ? ((long)a << 32) | (uint)b : ((long)b << 32) | (uint)a;
                if (cross.TryGetValue(key, out int idx)) return idx;
                float t = f[a] / (f[a] - f[b]);
                idx = pos.Count;
                pos.Add(positions[a] + (positions[b] - positions[a]) * t);
                cross[key] = idx;
                return idx;
            }
            var outList = new List<int>(tris.Length);
            for (int t = 0; t + 2 < tris.Length; t += 3)
            {
                int a = tris[t], b = tris[t + 1], c = tris[t + 2];
                bool ka = f[a] >= 0f, kb = f[b] >= 0f, kc = f[c] >= 0f;
                int kept = (ka ? 1 : 0) + (kb ? 1 : 0) + (kc ? 1 : 0);
                if (kept == 3) { outList.Add(a); outList.Add(b); outList.Add(c); continue; }
                if (kept == 0) continue;
                // Turn the triangle (keeping its winding) so that the odd vertex is first.
                bool odd(int x, bool kx) => kept == 1 ? kx : !kx;
                int p0 = a, p1 = b, p2 = c;
                if (odd(b, kb)) { p0 = b; p1 = c; p2 = a; }
                else if (odd(c, kc)) { p0 = c; p1 = a; p2 = b; }
                int x01 = Cross(p0, p1), x02 = Cross(p0, p2);
                if (kept == 1) { outList.Add(p0); outList.Add(x01); outList.Add(x02); }
                else
                {
                    // p0 left out: the quad x01, p1, p2, x02.
                    outList.Add(x01); outList.Add(p1); outList.Add(p2);
                    outList.Add(x01); outList.Add(p2); outList.Add(x02);
                }
            }
            outPositions = pos.ToArray();
            outTris = outList.ToArray();
        }

        /// <summary>
        /// The free edge vertices within SinkReach of an organ go along the organ distance's descent to the organ and
        /// EdgeSink into it; the SinkRings rings of vertices next to them follow part of the way (the move spread
        /// smoothly from the edge to nothing). Returns which vertices are on a free edge that went in.
        /// </summary>
        public static bool[] SinkEdges(Vec3[] v, int[] tris, VoxelSpace s, float[] distOm, CavityLiningSettings settings, out int count)
        {
            count = 0;
            var sunk = new bool[v.Length];
            Dictionary<int, List<int>> along = FreeEdgeNeighbours(tris);
            if (along.Count == 0) return sunk;
            var move = new Vec3[v.Length];
            var ring = new int[v.Length];
            for (int i = 0; i < ring.Length; i++) ring[i] = int.MaxValue;
            float h = 0.5f * s.Voxel;
            foreach (int b in along.Keys)
            {
                ring[b] = 0;
                Vec3 p = v[b];
                float d = s.Sample(distOm, p);
                if (d > settings.SinkReach) continue;
                var g = new Vec3(s.Sample(distOm, p + new Vec3(h, 0f, 0f)) - s.Sample(distOm, p - new Vec3(h, 0f, 0f)),
                                 s.Sample(distOm, p + new Vec3(0f, h, 0f)) - s.Sample(distOm, p - new Vec3(0f, h, 0f)),
                                 s.Sample(distOm, p + new Vec3(0f, 0f, h)) - s.Sample(distOm, p - new Vec3(0f, 0f, h))) * (0.5f / h);
                float gl = g.Length;
                if (gl < 0.3f) continue;
                move[b] = g * (-(d + settings.EdgeSink) / gl);
                sunk[b] = true;
                count++;
            }
            if (count == 0) return sunk;
            List<int>[] nbr = Neighbours(v.Length, tris);
            int rings = Math.Max(0, settings.SinkRings);
            for (int r = 1; r <= rings; r++)
                for (int i = 0; i < v.Length; i++)
                {
                    if (ring[i] != r - 1) continue;
                    foreach (int j in nbr[i]) if (ring[j] > r) ring[j] = r;
                }
            // The rings between the edge (fixed) and the ring past the last (still): the mean of the neighbours.
            var next = new Vec3[v.Length];
            for (int it = 0; it < 4 * (rings + 1) * (rings + 1); it++)
            {
                for (int i = 0; i < v.Length; i++)
                {
                    if (ring[i] < 1 || ring[i] > rings) continue;
                    Vec3 m = Vec3.Zero;
                    foreach (int j in nbr[i]) m += move[j];
                    next[i] = nbr[i].Count > 0 ? m * (1f / nbr[i].Count) : Vec3.Zero;
                }
                for (int i = 0; i < v.Length; i++) if (ring[i] >= 1 && ring[i] <= rings) move[i] = next[i];
            }
            for (int i = 0; i < v.Length; i++) v[i] = v[i] + move[i];
            return sunk;
        }

        /// <summary>Passes of smoothing of the free edges along themselves (each vertex half way to its two edge neighbours' mean).</summary>
        public static void SmoothFreeEdges(Vec3[] v, int[] tris, int passes)
        {
            if (passes <= 0) return;
            Dictionary<int, List<int>> along = FreeEdgeNeighbours(tris);
            if (along.Count == 0) return;
            var next = new Dictionary<int, Vec3>();
            for (int pass = 0; pass < passes; pass++)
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
        }

        /// <summary>
        /// The free edges that did not go into an organ (sunk), and two rings in from them, moved back from the cavity
        /// (against the normal) by EdgeTuck, less with each ring.
        /// </summary>
        public static void TuckEdges(Vec3[] v, int[] tris, CavityLiningSettings settings, bool[] sunk = null)
        {
            if (settings.EdgeTuck <= 0f) return;
            Dictionary<int, List<int>> along = FreeEdgeNeighbours(tris);
            if (sunk != null)
                foreach (int k in new List<int>(along.Keys)) if (sunk[k]) along.Remove(k);
            if (along.Count == 0) return;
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
                if (ring[i] <= 2 && (sunk == null || !sunk[i]) && nrm[i].LengthSq > 0.5f) v[i] = v[i] - nrm[i] * (settings.EdgeTuck * (1f - ring[i] / 3f));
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
