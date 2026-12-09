using System;
using System.Collections.Generic;
using UnityEngine;

namespace Surgeo.Runtime
{
    // -surgeo-world-levelset-own-mesh 1 (default off; with -surgeo-world-levelset N): DEVIATION D-OM (the label only; the redistance, band, push and quad are
    // the paper's, unchanged). LevelSetBake cuts each world organ's label to the lattice cells its own particles own: a sub-voxel inside the organ's mesh
    // whose 2 mm cell a neighbour owns is left out (run L1: 3603301 of them). Where two organs touch (the liver and the gall bladder glued on, a sheet's
    // rim on an organ) the drawn edge then follows the 2 mm cell steps, and where the two meshes do not overlap, no one draws the sub-voxel at all: notches.
    // With the switch, such a sub-voxel is decided by the organs' own surfaces: it is kept when it lies OUTSIDE the cell owner's mesh (the same two of
    // three ray-parity votes, on this organ's own sub-voxel grid) and outside every other neighbour's mesh of a lower organ index (a tie-break, so two
    // organs never both keep one in a third organ's cell), and when a cell of this organ is within one lattice cell (so a splat there binds to this
    // organ's particles). Inside the owner's mesh it stays the owner's, as before: no double surface. A kept band splat in a neighbour's cell is bound to
    // this organ's particles only (LsBindOwnCell): the neighbour's particles are dropped from its eight and the weights renormalised, or the nearest own
    // particle within two cells carries it (Bind's own fallback), or it is not drawn (counted).
    public sealed partial class DissectWorld
    {
        static readonly bool s_LsOwnMesh = SurgeoCommandLine.RawValue("-surgeo-world-levelset-own-mesh") == "1";
        long _lsOwnLost, _lsOwnFar, _lsOwnBound, _lsOwnBindDropped;

        void LsOwnMeshBegin()
        {
            _lsOwnLost = 0; _lsOwnFar = 0; _lsOwnBound = 0; _lsOwnBindDropped = 0;
            if (!s_LsOwnMesh) return;
            Debug.Log("[Surgeo] levelset-own-mesh: on (-surgeo-world-levelset-own-mesh 1): a sub-voxel inside an organ's mesh in a neighbour's lattice cell is kept when it lies outside that neighbour's mesh (and a cell of its own organ is next to it); its splats bind to its own organ's particles only.");
        }

        int LsOwnerOf(int[][] cellOf, Lat L, int i, int j, int k)
        {
            int li = cellOf[0][i], lj = cellOf[1][j], lk = cellOf[2][k];
            int a = li >= 0 && lj >= 0 && lk >= 0 && li < L.Nx && lj < L.Ny && lk < L.Nz ? L.NodeAt[li + L.Nx * (lj + L.Ny * lk)] : -1;
            return a >= 0 ? (_info[a] >> 16) & 0xFFF : -1;
        }

        bool LsOwnCellNear(int[][] cellOf, Lat L, int i, int j, int k, int organIndex)
        {
            int li = cellOf[0][i], lj = cellOf[1][j], lk = cellOf[2][k];
            for (int dz = -1; dz <= 1; dz++) for (int dy = -1; dy <= 1; dy++) for (int dx = -1; dx <= 1; dx++)
            {
                int a2 = li + dx, b2 = lj + dy, c2 = lk + dz;
                if (a2 < 0 || b2 < 0 || c2 < 0 || a2 >= L.Nx || b2 >= L.Ny || c2 >= L.Nz) continue;
                int a = L.NodeAt[a2 + L.Nx * (b2 + L.Ny * c2)];
                if (a >= 0 && ((_info[a] >> 16) & 0xFFF) == organIndex) return true;
            }
            return false;
        }

        /// <summary>
        /// The own-mesh rule over the label (occ: 0 outside the mesh, 1 kept, 2 in the mesh but another organ's cell). Turns the 2s that pass into 1s
        /// and returns how many. Only a 2 in a cell some other organ owns is looked at (a sheet's unowned 2s stay as they are).
        /// </summary>
        long LsOwnMeshCarve(Organ o, int organIndex, byte[] occ, int nx, int ny, int nz, Vector3 O, float s, int[][] cellOf, Lat L)
        {
            int nxy = nx * ny;
            int i0 = nx, i1 = -1, j0 = ny, j1 = -1, k0 = nz, k1 = -1;
            var nbrs = new SortedSet<int>();
            long cand = 0;
            for (int k = 0; k < nz; k++) for (int j = 0; j < ny; j++) for (int i = 0; i < nx; i++)
            {
                if (occ[i + nx * j + nxy * k] != 2) continue;
                int ow = LsOwnerOf(cellOf, L, i, j, k);
                if (ow < 0 || ow == organIndex) continue;
                nbrs.Add(ow); cand++;
                if (i < i0) i0 = i; if (i > i1) i1 = i; if (j < j0) j0 = j; if (j > j1) j1 = j; if (k < k0) k0 = k; if (k > k1) k1 = k;
            }
            if (cand == 0) return 0;
            int bx = i1 - i0 + 1, by = j1 - j0 + 1, bz = k1 - k0 + 1, bxy = bx * by;
            var inv = new byte[(long)bx * by * bz];
            var names = new System.Text.StringBuilder();
            foreach (int x in nbrs)
            {
                Organ ox = x < _organs.Count ? _organs[x] : null;
                int[] tx = ox == null ? null : (ox.Tris != null && ox.Tris.Length > 0 ? ox.Tris : ox.AllTris);
                bool noMesh = ox == null || ox.V == null || ox.V.Length == 0 || tx == null || tx.Length < 3;
                if (names.Length < 600) names.Append(names.Length > 0 ? ", " : "").Append(ox != null ? ox.Name : "organ " + x).Append(noMesh ? " (no mesh: its cells kept)" : "");
                if (!noMesh) { Array.Clear(inv, 0, inv.Length); LsParityBox(ox.V, tx, O, s, i0, j0, k0, bx, by, bz, inv); }
                for (int k = k0; k <= k1; k++) for (int j = j0; j <= j1; j++) for (int i = i0; i <= i1; i++)
                {
                    int c = i + nx * j + nxy * k;
                    if (occ[c] != 2) continue;
                    int ow = LsOwnerOf(cellOf, L, i, j, k);
                    if (ow < 0 || ow == organIndex) continue;
                    if (noMesh) { if (ow == x) occ[c] = 3; continue; }
                    bool inX = inv[(i - i0) + bx * (j - j0) + bxy * (k - k0)] >= 2;
                    if (inX && (ow == x || x < organIndex)) occ[c] = 3;      // 3: stays the neighbour's (put back to 2 below)
                }
            }
            long kept = 0, lost = 0, far = 0;
            for (int k = k0; k <= k1; k++) for (int j = j0; j <= j1; j++) for (int i = i0; i <= i1; i++)
            {
                int c = i + nx * j + nxy * k;
                if (occ[c] == 3) { occ[c] = 2; lost++; continue; }
                if (occ[c] != 2) continue;
                int ow = LsOwnerOf(cellOf, L, i, j, k);
                if (ow < 0 || ow == organIndex) continue;
                if (!LsOwnCellNear(cellOf, L, i, j, k, organIndex)) { far++; continue; }
                occ[c] = 1; kept++;
            }
            _lsCarved += kept; _lsOwnLost += lost; _lsOwnFar += far;
            Debug.Log("[Surgeo] levelset-own-mesh: " + o.Name + ": of " + cand + " sub-voxels inside its mesh in a neighbour's cell, " + kept + " kept (outside the neighbour's mesh), " + lost + " left to the neighbour (inside its mesh), " + far + " left out (no cell of its own next to them); neighbours: " + names + ".");
            return kept;
        }

        /// <summary>LevelSetBake's ray-parity votes for another mesh, on a box of this organ's sub-voxel grid (box index = grid index - (i0, j0, k0)).</summary>
        static void LsParityBox(Vector3[] V, int[] tris, Vector3 O, float s, int i0, int j0, int k0, int nx, int ny, int nz, byte[] votes)
        {
            var off = new Vector3(i0, j0, k0);
            var vc = new Vector3[V.Length];
            for (int i = 0; i < vc.Length; i++) vc[i] = (V[i] - O) / s - off;
            int nxy = nx * ny;
            int[] dims = { nx, ny, nz };
            for (int axis = 0; axis < 3; axis++)
            {
                int b = (axis + 1) % 3, cc = (axis + 2) % 3;
                int nb = dims[b], nc = dims[cc], na = dims[axis];
                var lines = new List<float>[nb * nc];
                for (int t = 0; t + 2 < tris.Length; t += 3)
                {
                    Vector3 A = vc[tris[t]], B = vc[tris[t + 1]], C = vc[tris[t + 2]];
                    float ab0 = A[b], ac0 = A[cc], bb0 = B[b], bc0 = B[cc], cb0 = C[b], cc0 = C[cc];
                    float det = (bb0 - ab0) * (cc0 - ac0) - (cb0 - ab0) * (bc0 - ac0);
                    if (Mathf.Abs(det) < 1e-12f) continue;
                    int ib0 = Mathf.Max(0, Mathf.CeilToInt(Mathf.Min(ab0, Mathf.Min(bb0, cb0)) - 1f)), ib1 = Mathf.Min(nb - 1, Mathf.FloorToInt(Mathf.Max(ab0, Mathf.Max(bb0, cb0))));
                    int ic0 = Mathf.Max(0, Mathf.CeilToInt(Mathf.Min(ac0, Mathf.Min(bc0, cc0)) - 1f)), ic1 = Mathf.Min(nc - 1, Mathf.FloorToInt(Mathf.Max(ac0, Mathf.Max(bc0, cc0))));
                    for (int ic = ic0; ic <= ic1; ic++) for (int ib = ib0; ib <= ib1; ib++)
                    {
                        // the same hair off the sample lines as LevelSetBake, in grid units (the box starts on whole samples)
                        float pb = ib + 0.00037f, pc = ic + 0.00061f;
                        float u = ((pb - ab0) * (cc0 - ac0) - (cb0 - ab0) * (pc - ac0)) / det;
                        float w = ((bb0 - ab0) * (pc - ac0) - (pb - ab0) * (bc0 - ac0)) / det;
                        if (u < 0f || w < 0f || u + w > 1f) continue;
                        (lines[ib + nb * ic] ??= new List<float>(4)).Add(A[axis] + u * (B[axis] - A[axis]) + w * (C[axis] - A[axis]));
                    }
                }
                for (int ic = 0; ic < nc; ic++) for (int ib = 0; ib < nb; ib++)
                {
                    List<float> l = lines[ib + nb * ic];
                    if (l == null || l.Count < 2) continue;
                    l.Sort();
                    for (int e = 0; e + 1 < l.Count; e += 2)
                    {
                        int a0 = Mathf.Max(0, Mathf.CeilToInt(l[e])), a1 = Mathf.Min(na - 1, Mathf.FloorToInt(l[e + 1]));
                        for (int ia = a0; ia <= a1; ia++)
                        {
                            int i = axis == 0 ? ia : (b == 0 ? ib : ic), j = axis == 1 ? ia : (b == 1 ? ib : ic), k = axis == 2 ? ia : (b == 2 ? ib : ic);
                            votes[i + nx * j + nxy * k]++;
                        }
                    }
                }
            }
        }

        /// <summary>
        /// Bind for a level-set splat; with -surgeo-world-levelset-own-mesh and the splat in a cell another organ owns: this organ's particles only
        /// (the others dropped from the eight, the weights renormalised; else the nearest own particle within two cells; else false).
        /// </summary>
        bool LsBindOwnCell(Vector3 at, Organ o, int[] nb8, float[] w8, int organIndex, int cellOwner)
        {
            bool ok = Bind(at, o.Group, nb8, w8, 0, o.Class, o.Fine, organIndex, 0f);
            if (cellOwner < 0 || cellOwner == organIndex) return ok;
            float sum = 0f;
            if (ok)
                for (int q = 0; q < 8; q++)
                {
                    if (nb8[q] >= 0 && ((_info[nb8[q]] >> 16) & 0xFFF) != organIndex) { nb8[q] = -1; w8[q] = 0f; }
                    if (nb8[q] >= 0) sum += w8[q];
                }
            if (ok && sum > 1e-4f) { for (int q = 0; q < 8; q++) w8[q] /= sum; _lsOwnBound++; return true; }
            for (int q = 0; q < 8; q++) { nb8[q] = -1; w8[q] = 0f; }
            Lat L = o.Fine && _fine != null ? _fine : _coarse;
            Vector3 g = (at - L.Origin) / L.H;
            int ci = Mathf.RoundToInt(g.x), cj = Mathf.RoundToInt(g.y), ck = Mathf.RoundToInt(g.z);
            int best = -1; float bd = float.MaxValue;
            for (int k = ck - 2; k <= ck + 2; k++) for (int j = cj - 2; j <= cj + 2; j++) for (int i = ci - 2; i <= ci + 2; i++)
            {
                if (i < 0 || j < 0 || k < 0 || i >= L.Nx || j >= L.Ny || k >= L.Nz) continue;
                int a = L.NodeAt[i + L.Nx * (j + L.Ny * k)];
                if (a < 0 || ((_info[a] >> 16) & 0xFFF) != organIndex) continue;
                if (((_info[a] & 255) == 1) != (o.Group == 1) || ((_info[a] >> 10) & 63) != o.Class) continue;
                float d = (_rest[a] - at).sqrMagnitude;
                if (d < bd) { bd = d; best = a; }
            }
            if (best >= 0) { nb8[0] = best; w8[0] = 1f; _lsOwnBound++; return true; }
            _lsOwnBindDropped++;
            return false;
        }

        string LsOwnMeshText()
        {
            return "; own-mesh (-surgeo-world-levelset-own-mesh): " + _lsCarved + " sub-voxels kept in a neighbour's cell, " + _lsOwnLost + " left to the neighbour (inside its mesh), " + _lsOwnFar + " left out (no own cell next to them); " +
                   _lsOwnBound + " band splats in a neighbour's cell bound to their own organ's particles only, " + _lsOwnBindDropped + " not drawn (no own particle within two cells)";
        }
    }
}
