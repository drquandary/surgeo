using System;
using System.Collections.Generic;
using Surgeo.Core.Geometry;
using Surgeo.Core.Spatial;

namespace Surgeo.Core.Tissue
{
    /// <summary>
    /// The drawn surface of a <see cref="VolumetricOrganModel"/>, embedded in the tetrahedron copies: every copy draws the
    /// part of the organ's outer surface that lies in its material, and its cut faces. So the drawing opens exactly where
    /// the material is separated and stays closed at a crack tip.
    ///
    /// Outer surface: every boundary face of the tetrahedral mesh is subdivided (SubdivisionLevel, the same on every
    /// face so neighbouring faces sample their shared edge alike) and each sample is moved along the interpolated node
    /// normal onto the surface the organ was made from, which brings back the detail (and sharp edges) the lattice
    /// resolution lost. A copy that holds only part of its tetrahedron clips those triangles to its material (the convex
    /// hull of its real corners and cut points). Cut faces: the faces of that hull that do not lie on the tetrahedron's
    /// faces; their rim is moved like the outer surface so both meet.
    ///
    /// Every drawn vertex is bound to its copy's four particles by barycentric weights of its rest position (outside the
    /// tetrahedron the weights extrapolate); normals of the outer surface follow the copy's deformation (F^-T), cut faces
    /// are shaded flat. Submesh 0 is the outer surface, 1 the cut surface.
    /// </summary>
    public sealed partial class VolumetricOrganRender
    {
        public int SubdivisionLevel = 2;
        /// <summary>Increments when the drawn topology changes (Assemble must run again).</summary>
        public int Version { get; private set; }

        private readonly VolumetricOrganModel _model;
        private readonly TriangleBVH _bvh;
        private readonly Vec3[] _srcNormals;
        private readonly MeshData _src;
        private readonly float _maxDisplace;

        private sealed class Piece
        {
            public VnCopy Copy;
            public int Siblings;
            public readonly List<Vec3> Rest = new List<Vec3>();
            public readonly List<Vec3> RestNormal = new List<Vec3>();
            public readonly List<float> W = new List<float>();
            public readonly List<int> Outer = new List<int>();
            public readonly List<int> Cut = new List<int>();
            public int[] OffsetIndices=Array.Empty<int>();
            public int OffsetStart=int.MinValue;
            public readonly ArraySlice<int> OffsetOuter=new ArraySlice<int>(),OffsetCut=new ArraySlice<int>();
        }

        private readonly Dictionary<int, Piece> _pieces = new Dictionary<int, Piece>();
        private readonly Stack<Piece> _piecePool = new Stack<Piece>();
        private readonly Dictionary<(int, int, int), FaceGrid> _grids = new Dictionary<(int, int, int), FaceGrid>();
        private readonly Dictionary<int, Vec3> _nodeNormal = new Dictionary<int, Vec3>();

        /// <summary>Displaced samples of one boundary face (nodes sorted by id: A &lt; B &lt; C).</summary>
        private sealed class FaceGrid
        {
            public int A, B, C, N;
            public Vec3[] P;   // displaced rest position per sample
            public Vec3[] Nr;  // rest normal per sample
            public int Index(int i, int j) => i * (N + 1) - i * (i - 1) / 2 + j; // i along A->B, j along A->C, i + j <= N
        }

        /// <summary>
        /// Drawing of model. detail: the surface the outer skin is laid onto (rest frame of the model); by default the
        /// surface the model was built from. Pass the original organ surface when the model was built from a smoothed or
        /// wrapped copy of it, so its sharp edges (a liver's margin) are drawn sharp; it need not be closed.
        /// </summary>
        public VolumetricOrganRender(VolumetricOrganModel model, MeshData detail = null)
        {
            _model = model ?? throw new ArgumentNullException(nameof(model));
            _src = detail ?? model.SourceSurface;
            _bvh = new TriangleBVH(_src.Positions, _src.Triangles);
            _srcNormals = new Vec3[_src.VertexCount];
            int[] tri = _src.Triangles;
            for (int t = 0; t + 2 < tri.Length; t += 3)
            {
                Vec3 fn = Vec3.Cross(_src.Positions[tri[t + 1]] - _src.Positions[tri[t]], _src.Positions[tri[t + 2]] - _src.Positions[tri[t]]);
                for (int k = 0; k < 3; k++) _srcNormals[tri[t + k]] += fn;
            }
            for (int i = 0; i < _srcNormals.Length; i++) { Vec3 u = Unit(_srcNormals[i]); _srcNormals[i] = u.LengthSq > 0f ? u : Vec3.UnitY; }
            _maxDisplace = model.Spec.Spacing * 0.6f;
        }

        // ================================================================== building

        /// <summary>Builds the pieces of every copy (call once after Attach).</summary>
        public void RebuildAll()
        {
            _publishedSpare=null;
            foreach (Piece p in _pieces.Values) _piecePool.Push(p);
            _pieces.Clear();
            VirtualNodeMesh mesh = _model.Mesh;
            for (int t = 0; t < mesh.TetSlotCount; t++)
                if (mesh.IsAlive(t))
                    foreach (VnCopy c in mesh.Copies(t)) AddPiece(c);
            _model.RenderChanges(out _, out _, true);
            _needsFullAssemble = true;
            Version++;
        }

        /// <summary>Brings the pieces up to date with the cuts since the last call. Returns whether anything changed.</summary>
        public bool Sync()
        {
            // Published frames contain flattened drawing buffers, not the producer's mutable piece cache.
            // Reconstruct that cache once when resuming synchronous surface construction.
            if(_publishedSpare!=null) { RebuildAll(); return true; }
            _model.RenderChanges(out List<int> removed, out List<VnCopy> added, false);
            if (removed.Count == 0 && added.Count == 0) return false;
            // A copy the model made again unchanged (same tetrahedron, real corners and particles, and the same pieces
            // beside it in its tetrahedron) keeps its drawing: most copies a blade step replaces are such.
            _reuse.Clear();
            foreach (int id in removed)
                if (_pieces.TryGetValue(id, out Piece p)) { _reuse[KeyOf(p.Copy)] = p; _pieces.Remove(id); }
            foreach (VnCopy c in added)
            {
                if (!_model.Mesh.IsAlive(c.Tet)) continue;
                if (_reuse.TryGetValue(KeyOf(c), out Piece p) && p.Siblings == SiblingsOf(c.Tet))
                {
                    _reuse.Remove(KeyOf(c));
                    p.Copy = c;
                    _pieces[c.Id] = p;
                    Reused++;
                }
                else AddPiece(c);
            }
            foreach (Piece p in _reuse.Values) _piecePool.Push(p);
            _reuse.Clear();
            _model.RenderChanges(out _, out _, true);
            Version++;
            return true;
        }

        private readonly Dictionary<(int, int, int, int, int, int), Piece> _reuse = new Dictionary<(int, int, int, int, int, int), Piece>();

        /// <summary>Drawings kept by Sync because their copy was made again unchanged (a counter, for measurements).</summary>
        public int Reused { get; private set; }

        private static (int, int, int, int, int, int) KeyOf(VnCopy c) => (c.Tet, c.Real, c.P[0], c.P[1], c.P[2], c.P[3]);

        /// <summary>The real-corner masks of all copies of tetrahedron t, as a set (bit m for mask m).</summary>
        private int SiblingsOf(int t)
        {
            int bits = 0;
            foreach (VnCopy c in _model.Mesh.Copies(t)) bits |= 1 << c.Real;
            return bits;
        }

        // Per node: 0 unknown, 1 inside, 2 on the boundary (never changes for a node; new nodes are asked once).
        private byte[] _nodeSide = new byte[256];

        /// <summary>Whether node n lies on the organ's boundary (on some boundary face), cached.</summary>
        private bool BoundaryNode(int n)
        {
            if (n >= _nodeSide.Length) Array.Resize(ref _nodeSide, Math.Max(n + 1, _nodeSide.Length * 2));
            if (_nodeSide[n] != 0) return _nodeSide[n] == 2;
            VirtualNodeMesh mesh = _model.Mesh;
            bool on = false;
            foreach (int t in mesh.TetsOf(n))
            {
                if (on || !mesh.IsAlive(t)) continue;
                for (int f = 0; f < 4 && !on; f++)
                {
                    int a = mesh.Node(t, FaceSlots[f, 0]), b = mesh.Node(t, FaceSlots[f, 1]), c = mesh.Node(t, FaceSlots[f, 2]);
                    if ((a == n || b == n || c == n) && mesh.IsBoundaryFace(a, b, c)) on = true;
                }
            }
            _nodeSide[n] = (byte)(on ? 2 : 1);
            return on;
        }

        /// <summary>Whether face (a, b, c) is on the boundary (the node test first: most faces are inside).</summary>
        private bool BoundaryFace(int a, int b, int c) => BoundaryNode(a) && BoundaryNode(b) && BoundaryNode(c) && _model.Mesh.IsBoundaryFace(a, b, c);

        private bool TouchesBoundary(int t)
        {
            VirtualNodeMesh mesh = _model.Mesh;
            return BoundaryNode(mesh.Node(t, 0)) || BoundaryNode(mesh.Node(t, 1)) || BoundaryNode(mesh.Node(t, 2)) || BoundaryNode(mesh.Node(t, 3));
        }

        private static readonly int[,] FaceSlots = { { 0, 2, 1 }, { 0, 1, 3 }, { 0, 3, 2 }, { 1, 2, 3 } };
        private int[] _gridVertex = new int[64];
        private readonly SmallHull _hull = new SmallHull();
        private readonly List<Vec3> _poly = new List<Vec3>(12), _tmp = new List<Vec3>(12);

        private void AddPiece(VnCopy c)
        {
            VirtualNodeMesh mesh = _model.Mesh;
            int t = c.Tet;
            bool partial = c.Real != 0xF;
            if (!partial && !TouchesBoundary(t)) return;
            Piece piece = _piecePool.Count > 0 ? _piecePool.Pop() : new Piece();
            piece.Copy = c; piece.Siblings = SiblingsOf(t);
            piece.Rest.Clear(); piece.RestNormal.Clear(); piece.W.Clear(); piece.Outer.Clear(); piece.Cut.Clear();
            piece.OffsetStart=int.MinValue;
            Vec3 r0 = mesh.Rest[mesh.Node(t, 0)], r1 = mesh.Rest[mesh.Node(t, 1)], r2 = mesh.Rest[mesh.Node(t, 2)], r3 = mesh.Rest[mesh.Node(t, 3)];
            float tol = 1e-4f * (float)Math.Cbrt(Math.Abs(mesh.RestVolume(t)) * 6.0 + 1e-30);
            if (partial) Owners(t);
            // Outer surface: the tetrahedron's faces on the organ's boundary, the part of each on this copy's side.
            for (int f = 0; f < 4; f++)
            {
                int sa = FaceSlots[f, 0], sb = FaceSlots[f, 1], sc = FaceSlots[f, 2];
                int na = mesh.Node(t, sa), nb = mesh.Node(t, sb), nc = mesh.Node(t, sc);
                if (!BoundaryFace(na, nb, nc)) continue;
                int realCount = (c.IsReal(sa) ? 1 : 0) + (c.IsReal(sb) ? 1 : 0) + (c.IsReal(sc) ? 1 : 0);
                if (realCount == 0) continue;
                FaceGrid g = Grid(na, nb, nc);
                // Orientation: outward from the tetrahedron.
                int nd = mesh.Node(t, 6 - sa - sb - sc);
                Vec3 ra = mesh.Rest[g.A], rb = mesh.Rest[g.B], rc = mesh.Rest[g.C];
                bool flip = Vec3.Dot(Vec3.Cross(rb - ra, rc - ra), mesh.Rest[nd] - ra) > 0f;
                Vec3 fn = Vec3.Cross(rb - ra, rc - ra); // from the sorted nodes: the same for every tetrahedron and copy
                if (realCount == 3) { EmitGrid(piece, g, flip, 0, r0, r1, r2, r3); continue; }
                // The part of the face that is this copy's: see FaceParts. Both sides of a split use the same planes.
                int parts = FaceParts(c, t, sa, sb, sc, fn);
                for (int k = 0; k < parts; k++)
                {
                    _clipN[0] = _partN[2 * k]; _clipD[0] = _partD[2 * k];
                    _clipN[1] = _partN[2 * k + 1]; _clipD[1] = _partD[2 * k + 1];
                    EmitGrid(piece, g, flip, _partPlanes[k], r0, r1, r2, r3);
                }
            }
            // The cut surface: a fan from the tetrahedron's cut centre over this copy's cut lines on the four faces.
            if (partial) AddCutSurface(piece, c, t, tol, r0, r1, r2, r3);
            if (piece.Outer.Count > 0 || piece.Cut.Count > 0) _pieces[c.Id] = piece;
            else _piecePool.Push(piece);
        }

        private void EmitGrid(Piece piece, FaceGrid g, bool flip, int planes, Vec3 r0, Vec3 r1, Vec3 r2, Vec3 r3)
        {
            int n = g.N;
            if (_gridVertex.Length < g.P.Length) _gridVertex = new int[g.P.Length * 2];
            for (int q = 0; q < g.P.Length; q++) _gridVertex[q] = -1;
            for (int i = 0; i < n; i++)
                for (int j = 0; i + j < n; j++)
                {
                    EmitGridTriangle(piece, g, i, j, i + 1, j, i, j + 1, flip, planes, r0, r1, r2, r3);
                    if (i + j + 1 < n) EmitGridTriangle(piece, g, i + 1, j, i + 1, j + 1, i, j + 1, flip, planes, r0, r1, r2, r3);
                }
        }

        // Owner (index in the tetrahedron's copy list) of each corner slot of the tetrahedron of the last Owners call.
        private readonly int[] _own = new int[4];
        private readonly Vec3[] _clipN = new Vec3[2], _partN = new Vec3[4];
        private readonly float[] _clipD = new float[2], _partD = new float[4];
        private readonly int[] _partPlanes = new int[2];

        private void Owners(int t)
        {
            List<VnCopy> copies = _model.Mesh.Copies(t);
            for (int k = 0; k < 4; k++)
            {
                _own[k] = -1 - k; // no copy: its own
                for (int q = 0; q < copies.Count; q++) if (copies[q].IsReal(k)) { _own[k] = q; break; }
            }
        }

        /// <summary>
        /// The cut point on edge (a, b), the same float values from any tetrahedron (made from the lower node).
        /// False when the edge is not cut.
        /// </summary>
        private bool CutPoint(int a, int b, out Vec3 p)
        {
            VirtualNodeMesh mesh = _model.Mesh;
            if (a > b) (a, b) = (b, a);
            p = Vec3.Zero;
            if (!mesh.EdgeCut(a, b, out float s)) return false;
            p = Vec3.Lerp(mesh.Rest[a], mesh.Rest[b], s);
            return true;
        }

        /// <summary>
        /// The point where three cut lines meet inside a face whose corners are in three pieces: the mean of the face's
        /// three cut points, summed in edge key order (the same float values from both tetrahedra on the face).
        /// </summary>
        private bool FacePoint(int na, int nb, int nc, out Vec3 f)
        {
            if (na > nb) (na, nb) = (nb, na);
            if (nb > nc) (nb, nc) = (nc, nb);
            if (na > nb) (na, nb) = (nb, na);
            f = Vec3.Zero;
            if (!CutPoint(na, nb, out Vec3 p) || !CutPoint(na, nc, out Vec3 q) || !CutPoint(nb, nc, out Vec3 r)) return false;
            f = (p + q + r) * (1f / 3f);
            return true;
        }

        /// <summary>A plane through p and q at right angles to a face (normal fn), with inside on its negative side; made from the points in a fixed order so both sides get the same plane.</summary>
        private static void LinePlane(Vec3 p, Vec3 q, Vec3 fn, Vec3 inside, out Vec3 n, out float d)
        {
            if (Before(q, p)) (p, q) = (q, p);
            n = Unit(Vec3.Cross(fn, q - p));
            d = Vec3.Dot(n, p);
            if (Vec3.Dot(n, inside) - d > 0f) { n = -n; d = -d; }
        }

        private static bool Before(Vec3 a, Vec3 b) => a.x != b.x ? a.x < b.x : a.y != b.y ? a.y < b.y : a.z < b.z;

        /// <summary>
        /// Copy c's part of face (sa, sb, sc) of tetrahedron t (not all its corners real, at least one): as convex parts,
        /// each the face cut by up to two planes (in _partN, _partD, _partPlanes). When the face's corners are in two
        /// pieces, one part: the side of the line through the two cut points. When they are in three pieces, the corner's
        /// quadrilateral (corner, cut point, face point, cut point) as two triangles split at the corner-to-face-point line.
        /// Returns the number of parts (0 when a needed cut point is missing).
        /// </summary>
        private int FaceParts(VnCopy c, int t, int sa, int sb, int sc, Vec3 fn)
        {
            VirtualNodeMesh mesh = _model.Mesh;
            int oa = _own[sa], ob = _own[sb], oc = _own[sc];
            int na = mesh.Node(t, sa), nb = mesh.Node(t, sb), nc = mesh.Node(t, sc);
            if (oa != ob && ob != oc && oa != oc)
            {
                // Three pieces: this copy has one corner r; x and y are the others.
                int r, x, y;
                if (c.IsReal(sa)) { r = na; x = nb; y = nc; }
                else if (c.IsReal(sb)) { r = nb; x = nc; y = na; }
                else { r = nc; x = na; y = nb; }
                if (!FacePoint(na, nb, nc, out Vec3 f) || !CutPoint(r, x, out Vec3 cx) || !CutPoint(r, y, out Vec3 cy)) return 0;
                Vec3 pr = mesh.Rest[r];
                // Triangle (r, cx, f): the planes along cx-f and r-f. Triangle (r, f, cy): along f-cy and r-f.
                LinePlane(cx, f, fn, pr, out _partN[0], out _partD[0]);
                LinePlane(pr, f, fn, cx, out _partN[1], out _partD[1]);
                LinePlane(cy, f, fn, pr, out _partN[2], out _partD[2]);
                LinePlane(pr, f, fn, cy, out _partN[3], out _partD[3]);
                _partPlanes[0] = 2; _partPlanes[1] = 2;
                return 2;
            }
            // Two pieces: the two edges between this copy's corners and the others.
            Vec3 p1 = Vec3.Zero, p2 = Vec3.Zero, inside = Vec3.Zero;
            int found = 0;
            int[] sl = { sa, sb, sc };
            for (int k = 0; k < 3; k++)
            {
                int s0 = sl[k], s1 = sl[(k + 1) % 3];
                if (c.IsReal(s0) == c.IsReal(s1)) continue;
                int n0 = mesh.Node(t, s0), n1 = mesh.Node(t, s1);
                if (!CutPoint(n0, n1, out Vec3 p)) return 0;
                if (found == 0) p1 = p; else p2 = p;
                found++;
                inside = mesh.Rest[c.IsReal(s0) ? n0 : n1];
            }
            if (found != 2) return 0;
            LinePlane(p1, p2, fn, inside, out _partN[0], out _partD[0]);
            _partPlanes[0] = 1;
            return 1;
        }

        private readonly List<Vec3> _rim = new List<Vec3>(16), _seg = new List<Vec3>(8);
        private readonly List<(int a, int b, int flip)> _fan = new List<(int, int, int)>(16);

        /// <summary>
        /// The cut surface of copy c: on each face of the tetrahedron, the cut lines between this copy's part and the
        /// other pieces' (one line through two cut points, or two lines through the face point when the face's corners
        /// are in three pieces), each joined to the tetrahedron's cut centre (the mean of the cut points on edges between
        /// pieces) by a fan. Every other piece next to that line uses the same points (in this tetrahedron and the one
        /// across the face), so the surfaces meet exactly. Triangles face away from the copy's material.
        /// </summary>
        private void AddCutSurface(Piece piece, VnCopy c, int t, float tol, Vec3 r0, Vec3 r1, Vec3 r2, Vec3 r3)
        {
            VirtualNodeMesh mesh = _model.Mesh;
            // The cut centre (edges in a fixed order: the same for every copy of the tetrahedron).
            Vec3 m = Vec3.Zero;
            int count = 0;
            for (int i = 0; i < 4; i++)
                for (int j = i + 1; j < 4; j++)
                {
                    if (_own[i] == _own[j]) continue;
                    if (CutPoint(mesh.Node(t, i), mesh.Node(t, j), out Vec3 p)) { m += p; count++; }
                }
            if (count < 3) return;
            m *= 1f / count;
            _rim.Clear();
            _fan.Clear();
            Vec3 normal = Vec3.Zero;
            for (int f = 0; f < 4; f++)
            {
                int sa = FaceSlots[f, 0], sb = FaceSlots[f, 1], sc = FaceSlots[f, 2];
                int realCount = (c.IsReal(sa) ? 1 : 0) + (c.IsReal(sb) ? 1 : 0) + (c.IsReal(sc) ? 1 : 0);
                if (realCount == 0 || realCount == 3) continue;
                int oa = _own[sa], ob = _own[sb], oc = _own[sc];
                int na = mesh.Node(t, sa), nb = mesh.Node(t, sb), nc = mesh.Node(t, sc);
                if (oa != ob && ob != oc && oa != oc)
                {
                    int r, x, y;
                    if (c.IsReal(sa)) { r = na; x = nb; y = nc; }
                    else if (c.IsReal(sb)) { r = nb; x = nc; y = na; }
                    else { r = nc; x = na; y = nb; }
                    if (!FacePoint(na, nb, nc, out Vec3 fp) || !CutPoint(r, x, out Vec3 cx) || !CutPoint(r, y, out Vec3 cy)) continue;
                    AddCutLine(t, cx, fp, mesh.Rest[r], m, tol, ref normal);
                    AddCutLine(t, fp, cy, mesh.Rest[r], m, tol, ref normal);
                }
                else
                {
                    Vec3 p1 = Vec3.Zero, p2 = Vec3.Zero, inside = Vec3.Zero;
                    int found = 0;
                    int[] sl = { sa, sb, sc };
                    for (int k = 0; k < 3; k++)
                    {
                        int s0 = sl[k], s1 = sl[(k + 1) % 3];
                        if (c.IsReal(s0) == c.IsReal(s1)) continue;
                        int n0 = mesh.Node(t, s0), n1 = mesh.Node(t, s1);
                        if (!CutPoint(n0, n1, out Vec3 p)) { found = -9; break; }
                        if (found == 0) p1 = p; else p2 = p;
                        found++;
                        inside = mesh.Rest[c.IsReal(s0) ? n0 : n1];
                    }
                    if (found == 2) AddCutLine(t, p1, p2, inside, m, tol, ref normal);
                }
            }
            if (_fan.Count == 0) return;
            normal = Unit(normal);
            int start = piece.Rest.Count;
            AddVertex(piece, m, normal, r0, r1, r2, r3);
            foreach (Vec3 p in _rim) AddVertex(piece, DisplaceOnBoundary(t, p, tol, out _), normal, r0, r1, r2, r3);
            foreach (var (a, b, fl) in _fan)
            {
                if (fl != 0) AddTriangle(piece, piece.Cut, start, start + 1 + b, start + 1 + a);
                else AddTriangle(piece, piece.Cut, start, start + 1 + a, start + 1 + b);
            }
        }

        /// <summary>
        /// Adds cut line (p, q) of a face to the fan (with the grid crossings when the face is on the boundary): the rim
        /// points in _rim, the triangles (centre, a, b) in _fan, turned to face away from inside (a corner of the copy on
        /// the face, on the copy's side of the line).
        /// </summary>
        private void AddCutLine(int t, Vec3 p, Vec3 q, Vec3 inside, Vec3 m, float tol, ref Vec3 normal)
        {
            // The rim points in a fixed order (the same on both sides).
            bool swapped = Before(q, p);
            if (swapped) (p, q) = (q, p);
            _seg.Clear();
            _seg.Add(p);
            AddGridCrossings(t, p, q, tol, _seg);
            _seg.Add(q);
            int first = _rim.Count;
            _rim.AddRange(_seg);
            // Orientation from the whole line: the triangle (m, p, q) against the inside corner.
            Vec3 tn = Vec3.Cross(p - m, q - m);
            bool flip = Vec3.Dot(tn, inside - m) > 0f;
            for (int k = 0; k + 1 < _seg.Count; k++) _fan.Add((first + k, first + k + 1, flip ? 1 : 0));
            normal += flip ? -tn : tn;
        }

        /// <summary>
        /// The unit vector of v at any scale (Vec3.Normalized gives zero below its epsilon, and cross products of
        /// millimetre edges are smaller than that).
        /// </summary>
        private static Vec3 Unit(Vec3 v)
        {
            double x = v.x, y = v.y, z = v.z, l = Math.Sqrt(x * x + y * y + z * z);
            return l > 0 ? new Vec3((float)(x / l), (float)(y / l), (float)(z / l)) : Vec3.Zero;
        }

        /// <summary>A grid triangle (by sample indices), clipped by the first planes planes of _clipN, _clipD.</summary>
        private void EmitGridTriangle(Piece piece, FaceGrid g, int i0, int j0, int i1, int j1, int i2, int j2, bool flip, int planes, Vec3 r0, Vec3 r1, Vec3 r2, Vec3 r3)
        {
            VirtualNodeMesh mesh = _model.Mesh;
            Vec3 A = mesh.Rest[g.A], B = mesh.Rest[g.B], C = mesh.Rest[g.C];
            float inv = 1f / g.N;
            Vec3 f0 = A + (B - A) * (i0 * inv) + (C - A) * (j0 * inv);
            Vec3 f1 = A + (B - A) * (i1 * inv) + (C - A) * (j1 * inv);
            Vec3 f2 = A + (B - A) * (i2 * inv) + (C - A) * (j2 * inv);
            int s0 = g.Index(i0, j0), s1 = g.Index(i1, j1), s2 = g.Index(i2, j2);
            if (flip) { (f1, f2) = (f2, f1); (s1, s2) = (s2, s1); }
            if (planes == 0)
            {
                // Whole face: the samples are shared by the grid's triangles.
                int v0 = _gridVertex[s0] >= 0 ? _gridVertex[s0] : (_gridVertex[s0] = AddVertex(piece, g.P[s0], g.Nr[s0], r0, r1, r2, r3));
                int v1 = _gridVertex[s1] >= 0 ? _gridVertex[s1] : (_gridVertex[s1] = AddVertex(piece, g.P[s1], g.Nr[s1], r0, r1, r2, r3));
                int v2 = _gridVertex[s2] >= 0 ? _gridVertex[s2] : (_gridVertex[s2] = AddVertex(piece, g.P[s2], g.Nr[s2], r0, r1, r2, r3));
                piece.Outer.Add(v0); piece.Outer.Add(v1); piece.Outer.Add(v2);
                return;
            }
            _poly.Clear(); _poly.Add(f0); _poly.Add(f1); _poly.Add(f2);
            float tol = 1e-5f * Math.Max(1e-6f, Vec3.Distance(f0, f1));
            for (int k = 0; k < planes && _poly.Count >= 3; k++) ClipPolygon(_poly, _clipN[k], _clipD[k], tol);
            if (_poly.Count < 3) return;
            int start = piece.Rest.Count;
            foreach (Vec3 p in _poly)
            {
                // Barycentric in the flat triangle; interpolate the displaced samples.
                Vec3 w = MathUtil.Barycentric(p, f0, f1, f2);
                Vec3 q = g.P[s0] * w.x + g.P[s1] * w.y + g.P[s2] * w.z;
                Vec3 nq = (g.Nr[s0] * w.x + g.Nr[s1] * w.y + g.Nr[s2] * w.z).Normalized;
                AddVertex(piece, q, nq, r0, r1, r2, r3);
            }
            for (int k = 1; k + 1 < _poly.Count; k++) AddTriangle(piece, piece.Outer, start, start + k, start + k + 1);
        }

        /// <summary>Keeps the part of a convex polygon with dot(n, p) - d at most 0.</summary>
        private void ClipPolygon(List<Vec3> poly, Vec3 n, float d, float tol)
        {
            _tmp.Clear();
            int count = poly.Count;
            for (int i = 0; i < count; i++)
            {
                Vec3 a = poly[i], b = poly[(i + 1) % count];
                float da = Vec3.Dot(n, a) - d, db = Vec3.Dot(n, b) - d;
                bool ina = da <= tol, inb = db <= tol;
                if (ina) _tmp.Add(a);
                if (ina != inb)
                {
                    float s = MathUtil.Clamp(da / (da - db), 0f, 1f);
                    Vec3 x = a + (b - a) * s;
                    if (Vec3.DistanceSq(x, a) > 0f && Vec3.DistanceSq(x, b) > 0f) _tmp.Add(x);
                    else if (!ina) _tmp.Add(x); // the crossing is the outside end itself (on the plane within rounding)
                }
            }
            poly.Clear();
            poly.AddRange(_tmp);
        }

        /// <summary>Adds a triangle unless it has no area (a fan over points in a row).</summary>
        private static void AddTriangle(Piece piece, List<int> list, int a, int b, int c)
        {
            Vec3 pa = piece.Rest[a], pb = piece.Rest[b], pc = piece.Rest[c];
            float area2 = Vec3.Cross(pb - pa, pc - pa).LengthSq;
            float scale = Math.Max(Vec3.DistanceSq(pa, pb), Math.Max(Vec3.DistanceSq(pb, pc), Vec3.DistanceSq(pc, pa)));
            if (!(area2 > 1e-10f * scale * scale)) return;
            list.Add(a); list.Add(b); list.Add(c);
        }

        private int AddVertex(Piece piece, Vec3 rest, Vec3 normal, Vec3 r0, Vec3 r1, Vec3 r2, Vec3 r3)
        {
            piece.Rest.Add(rest);
            piece.RestNormal.Add(normal);
            if(_model.Mesh.GeometryKernels?.Bindings==null)
            {
                MathUtil.TetBarycentric(rest, r0, r1, r2, r3, out float w0, out float w1, out float w2, out float w3);
                piece.W.Add(w0); piece.W.Add(w1); piece.W.Add(w2); piece.W.Add(w3);
            }
            return piece.Rest.Count - 1;
        }

        /// <summary>The displaced sample grid of boundary face (a, b, c).</summary>
        private FaceGrid Grid(int a, int b, int c)
        {
            if (a > b) (a, b) = (b, a);
            if (b > c) (b, c) = (c, b);
            if (a > b) (a, b) = (b, a);
            var key = (a, b, c);
            if (_grids.TryGetValue(key, out FaceGrid g)) return g;
            VirtualNodeMesh mesh = _model.Mesh;
            int n = 1 << Math.Max(0, SubdivisionLevel);
            g = new FaceGrid { A = a, B = b, C = c, N = n };
            int count = (n + 1) * (n + 2) / 2;
            g.P = new Vec3[count];
            g.Nr = new Vec3[count];
            Vec3 A = mesh.Rest[a], B = mesh.Rest[b], C = mesh.Rest[c];
            Vec3 na = NodeNormal(a), nb = NodeNormal(b), nc = NodeNormal(c);
            for (int i = 0; i <= n; i++)
                for (int j = 0; i + j <= n; j++)
                {
                    float u = (float)i / n, v = (float)j / n, w = 1f - u - v;
                    // Points on an edge are made from that edge alone (the same on both faces that share it).
                    Vec3 x, nrm;
                    if (i == 0 && j == 0) { x = A; nrm = na; }
                    else if (i == n && j == 0) { x = B; nrm = nb; }
                    else if (i == 0 && j == n) { x = C; nrm = nc; }
                    else if (j == 0) { x = Vec3.Lerp(A, B, u); nrm = na * (1f - u) + nb * u; }
                    else if (i == 0) { x = Vec3.Lerp(A, C, v); nrm = na * (1f - v) + nc * v; }
                    else if (i + j == n) { x = Vec3.Lerp(B, C, v); nrm = nb * (1f - v) + nc * v; }
                    else { x = A * w + B * u + C * v; nrm = na * w + nb * u + nc * v; }
                    nrm = nrm.Normalized;
                    int idx = g.Index(i, j);
                    g.P[idx] = Displace(x, nrm, out Vec3 sn);
                    g.Nr[idx] = sn;
                }
            _grids[key] = g;
            return g;
        }

        /// <summary>Moves x along nrm onto the source surface (the nearer hit either way, within the limit); the surface normal there.</summary>
        private Vec3 Displace(Vec3 x, Vec3 nrm, out Vec3 surfaceNormal)
        {
            surfaceNormal = nrm;
            if (nrm.LengthSq < 0.5f) return x;
            int best = -1;
            float bestT = _maxDisplace;
            Vec3 hit = x;
            int tf = _bvh.Raycast(x, nrm, out float t1, _maxDisplace);
            if (tf >= 0 && t1 < bestT) { bestT = t1; best = tf; hit = x + nrm * t1; }
            int tb = _bvh.Raycast(x, -nrm, out float t2, _maxDisplace);
            if (tb >= 0 && t2 < bestT) { bestT = t2; best = tb; hit = x - nrm * t2; }
            // Where the normal runs past the surface at a slant (a sharp edge or a thin margin) the ray hit lies far
            // away or there is none: the nearest point of the surface then, when it is much nearer.
            // (Only needed when the hit is not already close: it cannot be much farther than the nearest point then.)
            Vec3 cp = x;
            int near = best >= 0 && bestT <= 0.05f * _maxDisplace ? -1 : _bvh.ClosestPoint(x, out cp, out _, _maxDisplace);
            if (near >= 0)
            {
                float dc = Vec3.Distance(cp, x);
                if (best < 0 || bestT > 2f * dc + 0.05f * _maxDisplace) { best = near; hit = cp; bestT = dc; }
            }
            if (best < 0) return x;
            int[] tri = _src.Triangles;
            Vec3 a = _src.Positions[tri[3 * best]], b = _src.Positions[tri[3 * best + 1]], c = _src.Positions[tri[3 * best + 2]];
            Vec3 w = MathUtil.Barycentric(hit, a, b, c);
            Vec3 sn = _srcNormals[tri[3 * best]] * w.x + _srcNormals[tri[3 * best + 1]] * w.y + _srcNormals[tri[3 * best + 2]] * w.z;
            Vec3 su = Unit(sn);
            surfaceNormal = su.LengthSq > 0f ? su : nrm;
            return hit;
        }

        private Vec3 NodeNormal(int node)
        {
            if (_nodeNormal.TryGetValue(node, out Vec3 n)) return n;
            Vec3 p = _model.Mesh.Rest[node];
            int t = _bvh.ClosestPoint(p, out _, out Vec3 bary);
            if (t >= 0)
            {
                int[] tri = _src.Triangles;
                n = (_srcNormals[tri[3 * t]] * bary.x + _srcNormals[tri[3 * t + 1]] * bary.y + _srcNormals[tri[3 * t + 2]] * bary.z).Normalized;
            }
            else n = Vec3.UnitY;
            _nodeNormal[node] = n;
            return n;
        }

        /// <summary>
        /// When segment (p, q) lies on a boundary face of tetrahedron t, appends (in order from p to q, both excluded) the
        /// points where it crosses the face's sample grid lines.
        /// </summary>
        private void AddGridCrossings(int t, Vec3 p, Vec3 q, float tol, List<Vec3> output)
        {
            VirtualNodeMesh mesh = _model.Mesh;
            if (!TouchesBoundary(t)) return;
            for (int f = 0; f < 4; f++)
            {
                int na = mesh.Node(t, FaceSlots[f, 0]), nb = mesh.Node(t, FaceSlots[f, 1]), nc = mesh.Node(t, FaceSlots[f, 2]);
                Vec3 a = mesh.Rest[na], b = mesh.Rest[nb], c = mesh.Rest[nc];
                Vec3 n = Vec3.Cross(b - a, c - a);
                float len = n.Length;
                if (len <= 0f) continue;
                n *= 1f / len;
                if (Math.Abs(Vec3.Dot(p - a, n)) > tol || Math.Abs(Vec3.Dot(q - a, n)) > tol) continue;
                if (!BoundaryFace(na, nb, nc)) continue;
                FaceGrid g = Grid(na, nb, nc);
                Vec3 A = mesh.Rest[g.A], B = mesh.Rest[g.B], C = mesh.Rest[g.C];
                Vec3 wp = MathUtil.Barycentric(p, A, B, C), wq = MathUtil.Barycentric(q, A, B, C);
                int N = g.N;
                _cross.Clear();
                // Lines u = k / N, v = k / N and u + v = k / N (u along A->B, v along A->C).
                for (int k = 1; k < N; k++)
                {
                    float line = (float)k / N;
                    AddCrossing(wp.y, wq.y, line);
                    AddCrossing(wp.z, wq.z, line);
                    AddCrossing(wp.y + wp.z, wq.y + wq.z, line);
                }
                _cross.Sort();
                float last = -1f;
                foreach (float sp in _cross)
                {
                    if (sp - last < 1e-5f) continue;
                    last = sp;
                    output.Add(Vec3.Lerp(p, q, sp));
                }
                return;
            }
        }

        private readonly List<float> _cross = new List<float>(8);

        private void AddCrossing(float a, float b, float line)
        {
            float da = a - line, db = b - line;
            if (da * db >= 0f) return;
            float sp = da / (da - db);
            if (sp > 1e-5f && sp < 1f - 1e-5f) _cross.Add(sp);
        }

        /// <summary>
        /// A point of a cut face, moved like the outer surface: when it lies on a boundary face of tetrahedron t, through
        /// that face's grid; when it lies on an edge of t that belongs to a boundary face of any tetrahedron, through that
        /// face's grid along the edge (the same for every tetrahedron around the edge); otherwise it stays.
        /// </summary>
        private Vec3 DisplaceOnBoundary(int t, Vec3 p, float tol, out bool moved)
        {
            moved = false;
            VirtualNodeMesh mesh = _model.Mesh;
            if (!TouchesBoundary(t)) return p;
            for (int f = 0; f < 4; f++)
            {
                int na = mesh.Node(t, FaceSlots[f, 0]), nb = mesh.Node(t, FaceSlots[f, 1]), nc = mesh.Node(t, FaceSlots[f, 2]);
                Vec3 a = mesh.Rest[na], b = mesh.Rest[nb], c = mesh.Rest[nc];
                Vec3 n = Vec3.Cross(b - a, c - a);
                float len = n.Length;
                if (len <= 0f || Math.Abs(Vec3.Dot(p - a, n / len)) > tol) continue;
                if (!BoundaryFace(na, nb, nc)) continue;
                moved = true;
                return OnGrid(Grid(na, nb, nc), p);
            }
            // On an edge of t that is an edge of some boundary face.
            for (int i = 0; i < 4; i++)
                for (int j = i + 1; j < 4; j++)
                {
                    int ni = mesh.Node(t, i), nj = mesh.Node(t, j);
                    Vec3 q = MathUtil.ClosestPointOnSegment(p, mesh.Rest[ni], mesh.Rest[nj], out _);
                    if (Vec3.Distance(q, p) > tol) continue;
                    foreach (int t2 in mesh.TetsOf(ni))
                    {
                        if (!mesh.IsAlive(t2)) continue;
                        int sj = -1;
                        for (int k = 0; k < 4; k++) if (mesh.Node(t2, k) == nj) sj = k;
                        if (sj < 0) continue;
                        for (int k = 0; k < 4; k++)
                        {
                            int nk = mesh.Node(t2, k);
                            if (nk == ni || nk == nj) continue;
                            if (!BoundaryFace(ni, nj, nk)) continue;
                            moved = true;
                            return OnGrid(Grid(ni, nj, nk), p);
                        }
                    }
                    return p;
                }
            return p;
        }

        /// <summary>The displaced position of flat point p of a face through its sample grid.</summary>
        private Vec3 OnGrid(FaceGrid g, Vec3 p)
        {
            VirtualNodeMesh mesh = _model.Mesh;
            Vec3 A = mesh.Rest[g.A], B = mesh.Rest[g.B], C = mesh.Rest[g.C];
            Vec3 w = MathUtil.Barycentric(p, A, B, C); // (A, B, C) weights
            int N = g.N;
            float u = MathUtil.Clamp(w.y, 0f, 1f) * N, v = MathUtil.Clamp(w.z, 0f, 1f) * N;
            if (u + v > N) { float sc = N / (u + v); u *= sc; v *= sc; }
            int i = Math.Min((int)Math.Floor(u), N - 1), j = Math.Min((int)Math.Floor(v), N - 1);
            if (i + j > N - 1) j = N - 1 - i;
            float fu = u - i, fv = v - j;
            if (fu + fv <= 1f || i + j > N - 2)
                return g.P[g.Index(i, j)] * (1f - fu - fv) + g.P[g.Index(i + 1, j)] * fu + g.P[g.Index(i, j + 1)] * fv;
            return g.P[g.Index(i + 1, j + 1)] * (fu + fv - 1f) + g.P[g.Index(i, j + 1)] * (1f - fu) + g.P[g.Index(i + 1, j)] * (1f - fv);
        }

        // ================================================================== output

        /// <summary>Drawn vertices: rest position, rest normal, particles and weights, and the triangles per submesh.</summary>
        public int VertexCount { get; private set; }
        public Vec3[] RestPositions = Array.Empty<Vec3>();
        public Vec3[] RestNormals = Array.Empty<Vec3>();
        public int[] Particles = Array.Empty<int>();
        public float[] Weights = Array.Empty<float>();
        /// <summary>Per vertex: its copy's index in CopyParticles (for the deformation of normals), and whether it is on a cut face.</summary>
        public int[] VertexCopy = Array.Empty<int>();
        public bool[] IsCut = Array.Empty<bool>();
        public List<int> OuterTriangles { get; private set; } = new List<int>();
        public List<int> CutTriangles { get; private set; } = new List<int>();
        /// <summary>Per copy (in Assemble order): its four particles and the inverse of its rest edge matrix (for F).</summary>
        public int[] CopyParticles = Array.Empty<int>();
        public int[] CopyTet = Array.Empty<int>();
        public VnCopy[] CopyRef = Array.Empty<VnCopy>();
        public Mat3[] CopyDmInv = Array.Empty<Mat3>();
        public int CopyCount { get; private set; }

        // Each piece owns a range of the flat vertex arrays and a copy slot; freed ranges are reused by later pieces of
        // the same or smaller size, and the arrays are compacted when too much of them is free.
        private readonly Dictionary<int, (int start, int count, int slot,int outer,int cut)> _placed = new Dictionary<int, (int, int, int,int,int)>();
        private int _outerIndexCount,_cutIndexCount;
        private readonly List<(int start, int count)> _free = new List<(int, int)>();
        private readonly Stack<int> _freeSlots = new Stack<int>();
        private int _used, _slotCount, _freeVertices;
        private bool _needsFullAssemble = true;
        private readonly List<int> _gone = new List<int>();
        private readonly List<(int id,Piece piece)> _pendingPlacement=new List<(int,Piece)>();
        private NativeCutGeometry.AllocationRange[] _allocationRanges=Array.Empty<NativeCutGeometry.AllocationRange>();
        private int[] _allocationSizes=Array.Empty<int>(),_allocationStarts=Array.Empty<int>();
        public double AssembleFreeMilliseconds { get; private set; }
        public double AssemblePlaceMilliseconds { get; private set; }
        public double AssembleBindingMilliseconds { get; private set; }
        public double AssembleIndicesMilliseconds { get; private set; }
        public int AssembleFreeRangeCount { get; private set; }
        public int AssemblePlacedCount { get; private set; }
        private static long AssemblyTicks => System.Diagnostics.Stopwatch.GetTimestamp();
        private static double AssemblyMs(long elapsed)=>elapsed*1000.0/System.Diagnostics.Stopwatch.Frequency;

        /// <summary>Lays out the pieces in flat arrays (after RebuildAll or a Sync that returned true): only new pieces are written.</summary>
        public void Assemble()
        {
            _bindingCount=0;
            AssembleFreeMilliseconds=0; AssemblePlaceMilliseconds=0; AssembleBindingMilliseconds=0; AssembleIndicesMilliseconds=0;
            AssemblePlacedCount=0; AssembleFreeRangeCount=0;
            if (_needsFullAssemble || _freeVertices > Math.Max(20000, _used / 2)) { FullAssemble(); return; }
            long phase=AssemblyTicks;
            // Free the ranges of pieces that are gone.
            var gone = _gone;
            gone.Clear();
            foreach (var kv in _placed) if (!_pieces.ContainsKey(kv.Key)) gone.Add(kv.Key);
            foreach (int id in gone)
            {
                var (start, count, slot,outer,cut) = _placed[id];
                _outerIndexCount-=outer; _cutIndexCount-=cut;
                for (int v = start; v < start + count; v++) { Weights[4 * v] = Weights[4 * v + 1] = Weights[4 * v + 2] = Weights[4 * v + 3] = 0f; }
                _free.Add((start, count));
                _freeVertices += count;
                _freeSlots.Push(slot);
                CopyRef[slot] = default;
                _placed.Remove(id);
            }
            AssembleFreeMilliseconds=AssemblyMs(AssemblyTicks-phase); phase=AssemblyTicks;
            AssembleFreeRangeCount=_free.Count;
            if(_model.Mesh.GeometryKernels?.Allocation!=null)
            {
                _pendingPlacement.Clear();
                foreach(var kv in _pieces) if(!_placed.ContainsKey(kv.Key)) _pendingPlacement.Add((kv.Key,kv.Value));
                int n=_pendingPlacement.Count;
                if(_allocationSizes.Length<n) { _allocationSizes=new int[n+n/2+64]; _allocationStarts=new int[_allocationSizes.Length]; }
                if(_allocationRanges.Length<_free.Count) _allocationRanges=new NativeCutGeometry.AllocationRange[_free.Count+_free.Count/2+64];
                for(int i=0;i<n;i++) _allocationSizes[i]=_pendingPlacement[i].piece.Rest.Count;
                for(int i=0;i<_free.Count;i++) _allocationRanges[i]=new NativeCutGeometry.AllocationRange { Start=_free[i].start,Count=_free[i].count };
                int freeCount=_free.Count;
                _freeVertices-=_model.Mesh.GeometryKernels.Allocate(_allocationRanges,freeCount,_allocationSizes,_allocationStarts,n);
                _free.Clear();
                for(int i=0;i<freeCount;i++) if(_allocationRanges[i].Count>0) _free.Add((_allocationRanges[i].Start,_allocationRanges[i].Count));
                for(int i=0;i<n;i++) Place(_pendingPlacement[i].id,_pendingPlacement[i].piece,_allocationStarts[i]);
                AssemblePlacedCount=n;
                _pendingPlacement.Clear();
            }
            else foreach (var kv in _pieces)
                if (!_placed.ContainsKey(kv.Key)) { Place(kv.Key, kv.Value); AssemblePlacedCount++; }
            AssemblePlaceMilliseconds=AssemblyMs(AssemblyTicks-phase); phase=AssemblyTicks;
            CompleteBindings(); AssembleBindingMilliseconds=AssemblyMs(AssemblyTicks-phase); phase=AssemblyTicks;
            RebuildIndices(); AssembleIndicesMilliseconds=AssemblyMs(AssemblyTicks-phase);
        }

        private void FullAssemble()
        {
            long phase=AssemblyTicks;
            _placed.Clear(); _free.Clear(); _freeSlots.Clear();
            _used = 0; _slotCount = 0; _freeVertices = 0;
            _outerIndexCount=0; _cutIndexCount=0;
            int nv = 0;
            foreach (Piece p in _pieces.Values) nv += p.Rest.Count;
            EnsureVertexCapacity(nv + nv / 4 + 256);
            EnsureSlotCapacity(_pieces.Count + _pieces.Count / 4 + 64);
            foreach (var kv in _pieces) Place(kv.Key, kv.Value);
            _needsFullAssemble = false;
            AssemblePlacedCount=_pieces.Count;
            AssemblePlaceMilliseconds=AssemblyMs(AssemblyTicks-phase); phase=AssemblyTicks;
            CompleteBindings(); AssembleBindingMilliseconds=AssemblyMs(AssemblyTicks-phase); phase=AssemblyTicks;
            RebuildIndices(); AssembleIndicesMilliseconds=AssemblyMs(AssemblyTicks-phase);
        }

        private void Place(int id, Piece p,int preparedStart=int.MinValue)
        {
            int count = p.Rest.Count;
            int start = preparedStart==int.MinValue ? -1 : preparedStart;
            for (int i = 0; preparedStart==int.MinValue && i < _free.Count; i++)
                if (_free[i].count >= count)
                {
                    start = _free[i].start;
                    int left = _free[i].count - count;
                    if (left > 0) _free[i] = (start + count, left); else _free.RemoveAt(i);
                    _freeVertices -= count;
                    break;
                }
            if (start < 0)
            {
                EnsureVertexCapacity(_used + count);
                start = _used;
                _used += count;
            }
            int slot;
            if (_freeSlots.Count > 0) slot = _freeSlots.Pop();
            else { EnsureSlotCapacity(_slotCount + 1); slot = _slotCount++; }
            VnCopy c = p.Copy;
            VirtualNodeMesh mesh = _model.Mesh;
            int t = c.Tet;
            for (int k = 0; k < 4; k++) CopyParticles[4 * slot + k] = c.P[k];
            Vec3 r0 = mesh.Rest[mesh.Node(t, 0)];
            Mat3 dm = Mat3.FromColumns(mesh.Rest[mesh.Node(t, 1)] - r0, mesh.Rest[mesh.Node(t, 2)] - r0, mesh.Rest[mesh.Node(t, 3)] - r0);
            CopyDmInv[slot] = dm.TryInverse(out Mat3 inv) ? inv : Mat3.Identity;
            CopyTet[slot] = t;
            CopyRef[slot] = c;
            _outerIndexCount+=p.Outer.Count; _cutIndexCount+=p.Cut.Count;
            if(_model.Mesh.GeometryKernels?.Indices!=null && _model.Mesh.GeometryKernels.CacheDrawingIndices) CacheOffsetIndices(p,start);
            if(_model.Mesh.GeometryKernels?.Bindings!=null)
            {
                if(_bindingCount==_bindingCommands.Length) Array.Resize(ref _bindingCommands,_bindingCommands.Length*2);
                _bindingCommands[_bindingCount++]=new NativeCutGeometry.BindingCommand { Start=start,Count=count,Slot=slot,Copy=c,
                    R0=r0,R1=mesh.Rest[mesh.Node(t,1)],R2=mesh.Rest[mesh.Node(t,2)],R3=mesh.Rest[mesh.Node(t,3)] };
                p.Rest.CopyTo(0,RestPositions,start,count); p.RestNormal.CopyTo(0,RestNormals,start,count);
                Array.Clear(IsCut,start,count);
                foreach(int i in p.Cut) IsCut[start+i]=true;
                _placed[id]=(start,count,slot,p.Outer.Count,p.Cut.Count);
                return;
            }
            for (int i = 0; i < count; i++)
            {
                int v = start + i;
                RestPositions[v] = p.Rest[i];
                RestNormals[v] = p.RestNormal[i];
                for (int k = 0; k < 4; k++) { Particles[4 * v + k] = c.P[k]; Weights[4 * v + k] = p.W[4 * i + k]; }
                VertexCopy[v] = slot;
                IsCut[v] = false;
            }
            foreach (int i in p.Cut) IsCut[start + i] = true;
            _placed[id] = (start, count, slot,p.Outer.Count,p.Cut.Count);
        }

        private void RebuildIndices()
        {
            if(_model.Mesh.GeometryKernels?.Indices!=null) { RebuildNativeIndices(); return; }
            OuterTriangles.Clear(); CutTriangles.Clear();
            foreach (var kv in _placed)
            {
                Piece p = _pieces[kv.Key];
                int start = kv.Value.start;
                foreach (int i in p.Outer) OuterTriangles.Add(start + i);
                foreach (int i in p.Cut) CutTriangles.Add(start + i);
            }
            VertexCount = _used;
            CopyCount = _slotCount;
        }

        private NativeCutGeometry.BindingCommand[] _bindingCommands=new NativeCutGeometry.BindingCommand[128];
        private int _bindingCount;
        private unsafe void CompleteBindings()
        {
            if(_bindingCount==0) return;
            fixed(NativeCutGeometry.BindingCommand* commands=_bindingCommands)
            fixed(Vec3* rest=RestPositions)
            fixed(int* particles=Particles,vertices=VertexCopy,copies=CopyParticles)
            fixed(float* weights=Weights)
            fixed(Mat3* inverse=CopyDmInv)
            {
                var work=new NativeCutGeometry.BindingWork { Commands=commands,Count=_bindingCount,Rest=rest,
                    Particles=particles,Weights=weights,VertexCopy=vertices,CopyParticles=copies,CopyDmInv=inverse };
                _model.Mesh.GeometryKernels.Bindings(&work);
            }
        }

        private int[] _indexSource=Array.Empty<int>(),_indexOutput=Array.Empty<int>();
        private NativeCutGeometry.IndexRange[] _indexRanges=Array.Empty<NativeCutGeometry.IndexRange>();
        private readonly ArraySlice<int> _indexSlice=new ArraySlice<int>();
        private unsafe void CacheOffsetIndices(Piece piece,int vertexStart)
        {
            int outer=piece.Outer.Count,cut=piece.Cut.Count,n=outer+cut;
            if(piece.OffsetIndices.Length<n) Array.Resize(ref piece.OffsetIndices,Math.Max(n,piece.OffsetIndices.Length*3/2+16));
            piece.Outer.CopyTo(0,piece.OffsetIndices,0,outer);
            piece.Cut.CopyTo(0,piece.OffsetIndices,outer,cut);
            fixed(int* indices=piece.OffsetIndices)
            {
                var range=new NativeCutGeometry.IndexRange { Source=0,Destination=0,Count=n,VertexStart=vertexStart };
                var work=new NativeCutGeometry.IndexWork { Source=indices,Destination=indices,Ranges=&range,Count=1 };
                _model.Mesh.GeometryKernels.Indices(&work);
            }
            piece.OffsetOuter.Set(piece.OffsetIndices,0,outer); piece.OffsetCut.Set(piece.OffsetIndices,outer,cut);
            piece.OffsetStart=vertexStart;
        }
        private unsafe void RebuildNativeIndices()
        {
            if(_model.Mesh.GeometryKernels.CacheDrawingIndices)
            {
                OuterTriangles.Clear(); CutTriangles.Clear();
                if(OuterTriangles.Capacity<_outerIndexCount) OuterTriangles.Capacity=Math.Max(_outerIndexCount,OuterTriangles.Capacity*3/2+256);
                if(CutTriangles.Capacity<_cutIndexCount) CutTriangles.Capacity=Math.Max(_cutIndexCount,CutTriangles.Capacity*3/2+256);
                foreach(var kv in _placed)
                {
                    Piece piece=_pieces[kv.Key];
                    if(piece.OffsetStart!=kv.Value.start) CacheOffsetIndices(piece,kv.Value.start);
                    OuterTriangles.AddRange(piece.OffsetOuter); CutTriangles.AddRange(piece.OffsetCut);
                }
                VertexCount=_used; CopyCount=_slotCount;
                return;
            }
            int outer=0,cut=0;
            foreach(var kv in _placed) { Piece piece=_pieces[kv.Key]; outer+=piece.Outer.Count; cut+=piece.Cut.Count; }
            int n=outer+cut;
            if(_indexSource.Length<n) { int capacity=n+n/4+256; _indexSource=new int[capacity]; _indexOutput=new int[capacity]; }
            if(_indexRanges.Length<_placed.Count*2) _indexRanges=new NativeCutGeometry.IndexRange[_placed.Count*2+64];
            int source=0,outerAt=0,cutAt=outer,ranges=0;
            foreach(var kv in _placed)
            {
                Piece piece=_pieces[kv.Key];
                piece.Outer.CopyTo(0,_indexSource,source,piece.Outer.Count);
                _indexRanges[ranges++]=new NativeCutGeometry.IndexRange { Source=source,Destination=outerAt,Count=piece.Outer.Count,VertexStart=kv.Value.start };
                source+=piece.Outer.Count; outerAt+=piece.Outer.Count;
                piece.Cut.CopyTo(0,_indexSource,source,piece.Cut.Count);
                _indexRanges[ranges++]=new NativeCutGeometry.IndexRange { Source=source,Destination=cutAt,Count=piece.Cut.Count,VertexStart=kv.Value.start };
                source+=piece.Cut.Count; cutAt+=piece.Cut.Count;
            }
            fixed(int* input=_indexSource,output=_indexOutput)
            fixed(NativeCutGeometry.IndexRange* commands=_indexRanges)
            {
                var work=new NativeCutGeometry.IndexWork { Source=input,Destination=output,Ranges=commands,Count=ranges };
                _model.Mesh.GeometryKernels.Indices(&work);
            }
            OuterTriangles.Clear(); OuterTriangles.AddRange(_indexSlice.Set(_indexOutput,0,outer));
            CutTriangles.Clear(); CutTriangles.AddRange(_indexSlice.Set(_indexOutput,outer,cut));
            VertexCount=_used; CopyCount=_slotCount;
        }

        private void EnsureVertexCapacity(int n)
        {
            if (RestPositions.Length >= n) return;
            int cap = Math.Max(n, RestPositions.Length * 3 / 2 + 256);
            Array.Resize(ref RestPositions, cap); Array.Resize(ref RestNormals, cap);
            Array.Resize(ref Particles, 4 * cap); Array.Resize(ref Weights, 4 * cap);
            Array.Resize(ref VertexCopy, cap); Array.Resize(ref IsCut, cap);
        }

        private void EnsureSlotCapacity(int n)
        {
            if (CopyTet.Length >= n) return;
            int cap = Math.Max(n, CopyTet.Length * 3 / 2 + 64);
            Array.Resize(ref CopyParticles, 4 * cap); Array.Resize(ref CopyDmInv, cap);
            Array.Resize(ref CopyTet, cap); Array.Resize(ref CopyRef, cap);
        }

        private float[] _particleF = Array.Empty<float>();
        private float[] _particleW = Array.Empty<float>();

        /// <summary>Current positions and normals of the drawn vertices from the particle positions.</summary>
        public void Evaluate(Vec3[] particles, Vec3[] outPositions, Vec3[] outNormals, Mat3[] scratchFInvT)
        {
            for (int ci = 0; ci < CopyCount; ci++)
            {
                if (!CopyRef[ci].IsValid) continue;
                Vec3 x0 = particles[CopyParticles[4 * ci]];
                Mat3 ds = Mat3.FromColumns(particles[CopyParticles[4 * ci + 1]] - x0, particles[CopyParticles[4 * ci + 2]] - x0, particles[CopyParticles[4 * ci + 3]] - x0);
                Mat3 f = ds * CopyDmInv[ci];
                scratchFInvT[ci] = f.TryInverse(out Mat3 fi) ? fi.Transposed : Mat3.Identity;
            }
            // Normals: F^-T per copy would change from one tetrahedron to the next (the skin looks faceted where the tissue
            // deforms, at a wound). Each particle takes the mean of its copies' F^-T (weighted by volume fraction), and a
            // vertex blends its particles' matrices with its weights: smooth across joined copies, separate across a cut.
            int np = particles.Length;
            if (_particleW.Length < np) { _particleF = new float[9 * (np + np / 2)]; _particleW = new float[np + np / 2]; }
            float[] pf = _particleF, pw = _particleW;
            for (int ci = 0; ci < CopyCount; ci++)
            {
                if (!CopyRef[ci].IsValid) continue;
                for (int k = 0; k < 4; k++) { int p = CopyParticles[4 * ci + k]; Array.Clear(pf, 9 * p, 9); pw[p] = 0f; }
            }
            for (int ci = 0; ci < CopyCount; ci++)
            {
                if (!CopyRef[ci].IsValid) continue;
                float w = Math.Max(0.05f, CopyRef[ci].Frac);
                Mat3 m = scratchFInvT[ci];
                for (int k = 0; k < 4; k++)
                {
                    int p = CopyParticles[4 * ci + k], o = 9 * p;
                    pf[o] += m.m00 * w; pf[o + 1] += m.m01 * w; pf[o + 2] += m.m02 * w;
                    pf[o + 3] += m.m10 * w; pf[o + 4] += m.m11 * w; pf[o + 5] += m.m12 * w;
                    pf[o + 6] += m.m20 * w; pf[o + 7] += m.m21 * w; pf[o + 8] += m.m22 * w;
                    pw[p] += w;
                }
            }
            for (int ci = 0; ci < CopyCount; ci++)
            {
                if (!CopyRef[ci].IsValid) continue;
                for (int k = 0; k < 4; k++)
                {
                    int p = CopyParticles[4 * ci + k];
                    if (!(pw[p] > 0f)) continue;
                    float inv = 1f / pw[p];
                    for (int q = 9 * p; q < 9 * p + 9; q++) pf[q] *= inv;
                    pw[p] = -1f; // done
                }
            }
            for (int v = 0; v < VertexCount; v++)
            {
                int b = 4 * v;
                int p0 = Particles[b], p1 = Particles[b + 1], p2 = Particles[b + 2], p3 = Particles[b + 3];
                float w0 = Weights[b], w1 = Weights[b + 1], w2 = Weights[b + 2], w3 = Weights[b + 3];
                Vec3 a0 = particles[p0], a1 = particles[p1], a2 = particles[p2], a3 = particles[p3];
                outPositions[v] = new Vec3(a0.x * w0 + a1.x * w1 + a2.x * w2 + a3.x * w3, a0.y * w0 + a1.y * w1 + a2.y * w2 + a3.y * w3, a0.z * w0 + a1.z * w1 + a2.z * w2 + a3.z * w3);
                Vec3 rn = RestNormals[v];
                int o0 = 9 * p0, o1 = 9 * p1, o2 = 9 * p2, o3 = 9 * p3;
                float nx = 0f, ny = 0f, nz = 0f;
                for (int r = 0; r < 3; r++)
                {
                    float val = w0 * (pf[o0 + 3 * r] * rn.x + pf[o0 + 3 * r + 1] * rn.y + pf[o0 + 3 * r + 2] * rn.z)
                              + w1 * (pf[o1 + 3 * r] * rn.x + pf[o1 + 3 * r + 1] * rn.y + pf[o1 + 3 * r + 2] * rn.z)
                              + w2 * (pf[o2 + 3 * r] * rn.x + pf[o2 + 3 * r + 1] * rn.y + pf[o2 + 3 * r + 2] * rn.z)
                              + w3 * (pf[o3 + 3 * r] * rn.x + pf[o3 + 3 * r + 1] * rn.y + pf[o3 + 3 * r + 2] * rn.z);
                    if (r == 0) nx = val; else if (r == 1) ny = val; else nz = val;
                }
                Vec3 n = new Vec3(nx, ny, nz);
                float len = n.Length;
                if (!(len > 1e-12f)) { n = scratchFInvT[VertexCopy[v]] * rn; len = n.Length; }
                outNormals[v] = len > 1e-12f ? n * (1f / len) : rn;
            }
            // Cut faces shade flat (their triangles have their own vertices).
            for (int i = 0; i + 2 < CutTriangles.Count; i += 3)
            {
                int a = CutTriangles[i], b = CutTriangles[i + 1], c = CutTriangles[i + 2];
                Vec3 n = Vec3.Cross(outPositions[b] - outPositions[a], outPositions[c] - outPositions[a]);
                float len = n.Length;
                if (len <= 1e-20f) continue;
                n *= 1f / len;
                outNormals[a] = n; outNormals[b] = n; outNormals[c] = n;
            }
        }

        /// <summary>Edges used by one triangle only, with vertices welded by position (tol): 0 when the drawn surface is closed.</summary>
        public int OpenEdges(Vec3[] positions, float tol)
        {
            // Weld within tol: cells of size tol, a vertex joins a representative in its own or a neighbouring cell.
            var cells = new Dictionary<(long, long, long), List<int>>();
            var vid = new int[VertexCount];
            var reps = new List<Vec3>();
            float q = 1f / Math.Max(1e-12f, tol);
            for (int v = 0; v < VertexCount; v++)
            {
                Vec3 r = positions[v];
                long cx = (long)Math.Floor(r.x * q), cy = (long)Math.Floor(r.y * q), cz = (long)Math.Floor(r.z * q);
                int found = -1;
                for (long dx = -1; dx <= 1 && found < 0; dx++)
                    for (long dy = -1; dy <= 1 && found < 0; dy++)
                        for (long dz = -1; dz <= 1 && found < 0; dz++)
                            if (cells.TryGetValue((cx + dx, cy + dy, cz + dz), out var list))
                                foreach (int rep in list) if (Vec3.DistanceSq(reps[rep], r) <= tol * tol) { found = rep; break; }
                if (found < 0)
                {
                    found = reps.Count;
                    reps.Add(r);
                    if (!cells.TryGetValue((cx, cy, cz), out var l)) cells[(cx, cy, cz)] = l = new List<int>(2);
                    l.Add(found);
                }
                vid[v] = found;
            }
            var edges = new Dictionary<long, int>();
            void Add(List<int> tris)
            {
                for (int i = 0; i + 2 < tris.Count; i += 3)
                    for (int k = 0; k < 3; k++)
                    {
                        int a = vid[tris[i + k]], b = vid[tris[i + (k + 1) % 3]];
                        if (a == b) continue;
                        long key = a < b ? ((long)a << 32) | (uint)b : ((long)b << 32) | (uint)a;
                        edges[key] = edges.TryGetValue(key, out int n) ? n + 1 : 1;
                    }
            }
            Add(OuterTriangles); Add(CutTriangles);
            int open = 0;
            foreach (var kv in edges) if (kv.Value == 1) open++;
            // Open edges that lie along other open edges (T junctions: no gap) do not count.
            var openList = new List<(Vec3 a, Vec3 b)>();
            _firstGap = (Vec3.Zero, Vec3.Zero);
            _gapList.Clear();
            foreach (var kv in edges) if (kv.Value == 1) { int a = (int)(kv.Key >> 32), b = (int)(kv.Key & 0xffffffffL); openList.Add((reps[a], reps[b])); }
            int gaps = 0;
            for (int i = 0; i < openList.Count; i++)
            {
                var (a, b) = openList[i];
                Vec3 mid = (a + b) * 0.5f;
                bool covered = false;
                for (int j = 0; j < openList.Count && !covered; j++)
                {
                    if (j == i) continue;
                    var (c, d) = openList[j];
                    // Collinear and overlapping: both ends of edge i within tol of segment j, or mid of i on j.
                    Vec3 cq = MathUtil.ClosestPointOnSegment(mid, c, d, out float tq);
                    if (Vec3.Distance(cq, mid) <= tol * 4f && tq > 0f && tq < 1f) covered = true;
                }
                if (!covered) { gaps++; if (_firstGap.a == _firstGap.b) _firstGap = (a, b); if (_gapList.Count < 12) _gapList.Add((a, b)); }
            }
            LastGapEdges = gaps;
            if (Debug != null)
            {
                // Which kind of triangle each open edge belongs to.
                int outerOpen = 0, cutOpen = 0;
                void Count(List<int> tris, ref int n)
                {
                    for (int i = 0; i + 2 < tris.Count; i += 3)
                        for (int k = 0; k < 3; k++)
                        {
                            int a = vid[tris[i + k]], b = vid[tris[i + (k + 1) % 3]];
                            if (a == b) continue;
                            long key = a < b ? ((long)a << 32) | (uint)b : ((long)b << 32) | (uint)a;
                            if (edges[key] == 1) { n++; if (n <= 3) { Vec3 ea = RestPositions[tris[i + k]], eb = RestPositions[tris[i + (k + 1) % 3]]; Debug("open edge of copy " + Particles[4 * tris[i + k]] + "," + Particles[4 * tris[i + k] + 1] + "," + Particles[4 * tris[i + k] + 2] + "," + Particles[4 * tris[i + k] + 3] + " at (" + (ea.x * 1000).ToString("0.000") + ", " + (ea.y * 1000).ToString("0.000") + ", " + (ea.z * 1000).ToString("0.000") + ") - (" + (eb.x * 1000).ToString("0.000") + ", " + (eb.y * 1000).ToString("0.000") + ", " + (eb.z * 1000).ToString("0.000") + ") mm, weights " + Weights[4 * tris[i + k]].ToString("0.000") + " " + Weights[4 * tris[i + k] + 1].ToString("0.000") + " " + Weights[4 * tris[i + k] + 2].ToString("0.000") + " " + Weights[4 * tris[i + k] + 3].ToString("0.000")); } }
                        }
                }
                Count(OuterTriangles, ref outerOpen); Count(CutTriangles, ref cutOpen);
                Debug("open edges: outer " + outerOpen + ", cut " + cutOpen);
                // The first open edge: every triangle at its end points.
                int ea = -1, eb = -1;
                for (int r = 0; r < reps.Count; r++) { if (Vec3.DistanceSq(reps[r], _firstGap.a) < 1e-20f) ea = r; if (Vec3.DistanceSq(reps[r], _firstGap.b) < 1e-20f) eb = r; }
                Debug("first gap edge " + _firstGap.a + " - " + _firstGap.b);
                foreach (var (ga, gb) in _gapList)
                {
                    int ra = -1, rb = -1;
                    for (int r = 0; r < reps.Count; r++) { if (Vec3.DistanceSq(reps[r], ga) < 1e-20f) ra = r; if (Vec3.DistanceSq(reps[r], gb) < 1e-20f) rb = r; }
                    var owners = new System.Text.StringBuilder("gap " + (Vec3.Distance(ga, gb) * 1000).ToString("0.00") + " mm:");
                    void Own(List<int> tris, string kind)
                    {
                        for (int i = 0; i + 2 < tris.Count; i += 3)
                        {
                            bool ha = false, hb = false;
                            for (int k = 0; k < 3; k++) { if (vid[tris[i + k]] == ra) ha = true; if (vid[tris[i + k]] == rb) hb = true; }
                            if (!(ha && hb)) continue;
                            VnCopy c = CopyRef[VertexCopy[tris[i]]];
                            owners.Append(" " + kind + " tet " + c.Tet + " real " + Convert.ToString(c.Real, 2).PadLeft(4, '0') + " frac " + c.Frac.ToString("0.000") + " copies " + _model.Mesh.Copies(c.Tet).Count);
                        }
                    }
                    Own(OuterTriangles, "outer"); Own(CutTriangles, "cut");
                    Debug(owners.ToString());
                    // For a cut gap: the face of the owner's tetrahedron the gap edge lies on, and the neighbour across it.
                    for (int i = 0; i + 2 < CutTriangles.Count; i += 3)
                    {
                        bool ha = false, hb = false; int ia = -1, ib = -1;
                        for (int k = 0; k < 3; k++) { if (vid[CutTriangles[i + k]] == ra) { ha = true; ia = CutTriangles[i + k]; } if (vid[CutTriangles[i + k]] == rb) { hb = true; ib = CutTriangles[i + k]; } }
                        if (!(ha && hb)) continue;
                        VnCopy c = CopyRef[VertexCopy[ia]];
                        VirtualNodeMesh mesh = _model.Mesh;
                        Vec3 pa = RestPositions[ia], pb = RestPositions[ib];
                        for (int f = 0; f < 4; f++)
                        {
                            int na = mesh.Node(c.Tet, FaceSlots[f, 0]), nb = mesh.Node(c.Tet, FaceSlots[f, 1]), nc = mesh.Node(c.Tet, FaceSlots[f, 2]);
                            Vec3 A = mesh.Rest[na], B = mesh.Rest[nb], C = mesh.Rest[nc];
                            Vec3 n = Unit(Vec3.Cross(B - A, C - A));
                            float da = Vec3.Dot(pa - A, n), db = Vec3.Dot(pb - A, n);
                            if (Math.Abs(da) > 1e-6f || Math.Abs(db) > 1e-6f) continue;
                            var sb2 = new System.Text.StringBuilder("   on face (" + na + "," + nb + "," + nc + ") boundary " + mesh.IsBoundaryFace(na, nb, nc) + "; tets on it:");
                            foreach (int t2 in mesh.TetsOf(na))
                            {
                                if (!mesh.IsAlive(t2)) continue;
                                bool hasB = false, hasC = false;
                                for (int k = 0; k < 4; k++) { if (mesh.Node(t2, k) == nb) hasB = true; if (mesh.Node(t2, k) == nc) hasC = true; }
                                if (!hasB || !hasC) continue;
                                sb2.Append(" tet " + t2 + " [");
                                foreach (VnCopy o in mesh.Copies(t2)) sb2.Append(Convert.ToString(o.Real, 2).PadLeft(4, '0') + " P" + o.P[0] + "," + o.P[1] + "," + o.P[2] + "," + o.P[3] + "; ");
                                sb2.Append("]");
                            }
                            Debug(sb2.ToString());
                        }
                        break;
                    }
                }
                if (ea >= 0)
                {
                    void Show(List<int> tris, string kind)
                    {
                        for (int i = 0; i + 2 < tris.Count; i += 3)
                        {
                            bool hasA = false, hasB = false;
                            for (int k = 0; k < 3; k++) { if (vid[tris[i + k]] == ea) hasA = true; if (vid[tris[i + k]] == eb) hasB = true; }
                            if (!hasA && !hasB) continue;
                            int v0 = tris[i];
                            int tet = CopyTet[VertexCopy[v0]];
                            var sb = new System.Text.StringBuilder("  " + kind + " tri tet " + tet + " copy " + VertexCopy[v0] + (hasA ? " A" : "") + (hasB ? " B" : "") + ":");
                            for (int k = 0; k < 3; k++) { Vec3 r = positions[tris[i + k]]; sb.Append(" (" + (r.x * 1000).ToString("0.000") + "," + (r.y * 1000).ToString("0.000") + "," + (r.z * 1000).ToString("0.000") + ")"); }
                            Debug(sb.ToString());
                        }
                    }
                    Show(OuterTriangles, "outer"); Show(CutTriangles, "cut");
                }
            }
            return open;
        }

        public Action<string> Debug;
        public int DebugTet = -1;
        public byte DebugReal;
        /// <summary>Open edges of the last OpenEdges call that are not T junctions (real gaps).</summary>
        public int LastGapEdges { get; private set; }
        private (Vec3 a, Vec3 b) _firstGap;
        private readonly List<(Vec3 a, Vec3 b)> _gapList = new List<(Vec3 a, Vec3 b)>();

        /// <summary>Debug: live copies on the boundary that have no piece, and pieces of copies no longer live.</summary>
        public string CheckPieces()
        {
            VirtualNodeMesh mesh = _model.Mesh;
            int missing = 0, stale = 0, live = 0;
            var ids = new HashSet<int>();
            var drawn=new HashSet<int>();
            if(_publishedSpare!=null) { for(int i=0;i<CopyCount;i++) if(CopyRef[i].IsValid) drawn.Add(CopyRef[i].Id); }
            else foreach(int id in _pieces.Keys) drawn.Add(id);
            for (int t = 0; t < mesh.TetSlotCount; t++)
            {
                if (!mesh.IsAlive(t)) continue;
                bool boundary = false;
                for (int f = 0; f < 4; f++) if (mesh.IsBoundaryFace(mesh.Node(t, FaceSlots[f, 0]), mesh.Node(t, FaceSlots[f, 1]), mesh.Node(t, FaceSlots[f, 2]))) boundary = true;
                foreach (VnCopy c in mesh.Copies(t))
                {
                    ids.Add(c.Id); live++;
                    if (boundary && !drawn.Contains(c.Id)) missing++;
                }
            }
            foreach (int id in drawn) if (!ids.Contains(id)) stale++;
            return "live copies " + live + ", pieces " + drawn.Count + ", boundary copies without a piece " + missing + ", stale pieces " + stale;
        }

        /// <summary>Debug: the cut triangles of the piece of the copy of tetrahedron t with mask real (rest positions, mm).</summary>
        public string CutTrianglesOf(int t, byte real)
        {
            foreach (VnCopy c in _model.Mesh.Copies(t))
            {
                if (c.Real != real) continue;
                if(_publishedSpare!=null)
                {
                    bool found=false; for(int slot=0;slot<CopyCount;slot++) if(CopyRef[slot].IsValid && CopyRef[slot].Id==c.Id) { found=true; break; }
                    if(!found) return "no piece";
                    var text=new System.Text.StringBuilder();
                    for(int i=0;i+2<CutTriangles.Count;i+=3)
                    {
                        if(CopyRef[VertexCopy[CutTriangles[i]]].Id!=c.Id) continue;
                        text.Append("\n     ");
                        for(int k=0;k<3;k++) { Vec3 r=RestPositions[CutTriangles[i+k]]; text.Append("("+(r.x*1000).ToString("0.000")+","+(r.y*1000).ToString("0.000")+","+(r.z*1000).ToString("0.000")+") "); }
                    }
                    return text.ToString();
                }
                if (!_pieces.TryGetValue(c.Id, out Piece p)) return "no piece";
                var sb = new System.Text.StringBuilder();
                for (int i = 0; i + 2 < p.Cut.Count; i += 3)
                {
                    sb.Append("\n     ");
                    for (int k = 0; k < 3; k++) { Vec3 r = p.Rest[p.Cut[i + k]]; sb.Append("(" + (r.x * 1000).ToString("0.000") + "," + (r.y * 1000).ToString("0.000") + "," + (r.z * 1000).ToString("0.000") + ") "); }
                }
                return sb.ToString();
            }
            return "no copy";
        }

        /// <summary>Debug: writes the triangles within radius of point x (rest) as lines "kind slot tet real ax ay az bx by bz cx cy cz".</summary>
        public void DumpNear(Vec3 x, float radius, string path)
        {
            using (var w = new System.IO.StreamWriter(path))
            {
                void Dump(List<int> tris, string kind)
                {
                    for (int i = 0; i + 2 < tris.Count; i += 3)
                    {
                        Vec3 a = RestPositions[tris[i]], b = RestPositions[tris[i + 1]], c = RestPositions[tris[i + 2]];
                        if (Vec3.Distance((a + b + c) * (1f / 3f), x) > radius) continue;
                        int slot = VertexCopy[tris[i]];
                        VnCopy cp = CopyRef[slot];
                        w.WriteLine(kind + " " + slot + " " + cp.Tet + " " + cp.Real + " " + a.x + " " + a.y + " " + a.z + " " + b.x + " " + b.y + " " + b.z + " " + c.x + " " + c.y + " " + c.z);
                    }
                }
                Dump(OuterTriangles, "outer"); Dump(CutTriangles, "cut");
            }
        }

        /// <summary>First real gap edge of the last OpenEdges call.</summary>
        public (Vec3 a, Vec3 b) FirstGap => _firstGap;

        /// <summary>Debug: what the piece of copy c holds.</summary>
        public string DescribeCopy(VnCopy c)
        {
            bool h = c.Real != 0xF && _model.Mesh.Region(c.Tet, c.Real, _hull);
            string hs = h ? ("hull " + _hull.Points.Count + " points " + _hull.Faces.Count + " faces vol " + _hull.Volume.ToString("E2")) : "no hull";
            if(_publishedSpare!=null)
            {
                int vertices=0,outer=0,cut=0;
                for(int v=0;v<VertexCount;v++) if(CopyRef[VertexCopy[v]].IsValid && CopyRef[VertexCopy[v]].Id==c.Id) vertices++;
                for(int i=0;i<OuterTriangles.Count;i+=3) if(CopyRef[VertexCopy[OuterTriangles[i]]].Id==c.Id) outer++;
                for(int i=0;i<CutTriangles.Count;i+=3) if(CopyRef[VertexCopy[CutTriangles[i]]].Id==c.Id) cut++;
                return vertices==0 ? "no piece; "+hs : "piece: "+vertices+" vertices, outer "+outer+", cut "+cut+"; "+hs;
            }
            if (!_pieces.TryGetValue(c.Id, out Piece p)) return "no piece; " + hs;
            return "piece: " + p.Rest.Count + " vertices, outer " + p.Outer.Count / 3 + ", cut " + p.Cut.Count / 3 + "; " + hs;
        }

        /// <summary>Largest distance from the outer surface's rest vertices to the source surface.</summary>
        public float MaxDistanceToSource(out float mean)
        {
            float max = 0f; double sum = 0; int n = 0;
            var seen = new HashSet<int>();
            foreach (int v in OuterTriangles)
            {
                if (!seen.Add(v)) continue;
                _bvh.ClosestPoint(RestPositions[v], out Vec3 c, out _);
                float d = Vec3.Distance(c, RestPositions[v]);
                max = Math.Max(max, d); sum += d; n++;
            }
            mean = n > 0 ? (float)(sum / n) : 0f;
            return max;
        }
    }
}
