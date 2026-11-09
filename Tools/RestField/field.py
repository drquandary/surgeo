"""Rest-space narrow-band SDF of the gall bladder wall, every voxel embedded in an XPBD tet (barycentric).
The field never moves: drawing skins points from it through the tets each frame."""
import numpy as np, numba as nb, time

@nb.njit(cache=True)
def _pt_tri(p, a, b, c):
    # Ericson, closest point on triangle; returns squared distance
    ab = b - a; ac = c - a; ap = p - a
    d1 = (ab * ap).sum(); d2 = (ac * ap).sum()
    if d1 <= 0 and d2 <= 0: q = a
    else:
        bp = p - b; d3 = (ab * bp).sum(); d4 = (ac * bp).sum()
        if d3 >= 0 and d4 <= d3: q = b
        else:
            vc = d1 * d4 - d3 * d2
            if vc <= 0 and d1 >= 0 and d3 <= 0: q = a + ab * (d1 / (d1 - d3))
            else:
                cp = p - c; d5 = (ab * cp).sum(); d6 = (ac * cp).sum()
                if d6 >= 0 and d5 <= d6: q = c
                else:
                    vb = d5 * d2 - d1 * d6
                    if vb <= 0 and d2 >= 0 and d6 <= 0: q = a + ac * (d2 / (d2 - d6))
                    else:
                        va = d3 * d6 - d5 * d4
                        if va <= 0 and (d4 - d3) >= 0 and (d5 - d6) >= 0: q = b + (c - b) * ((d4 - d3) / ((d4 - d3) + (d5 - d6)))
                        else:
                            den = 1.0 / (va + vb + vc); v = vb * den; w = vc * den
                            q = a + ab * v + ac * w
    d = p - q
    return (d * d).sum()

@nb.njit(cache=True)
def _bary(p, a, b, c, d):
    m = np.empty((3, 3)); m[:, 0] = b - a; m[:, 1] = c - a; m[:, 2] = d - a
    r = np.linalg.solve(m, p - a)
    return np.array([1 - r[0] - r[1] - r[2], r[0], r[1], r[2]])

@nb.njit(cache=True)
def _unsigned(P, btris, origin, h, dims, band, dist, near):
    for t in range(btris.shape[0]):
        a = P[btris[t, 0]]; b = P[btris[t, 1]]; c = P[btris[t, 2]]
        lo = np.minimum(np.minimum(a, b), c) - band; hi = np.maximum(np.maximum(a, b), c) + band
        i0 = np.maximum(((lo - origin) / h).astype(np.int64), 0); i1 = np.minimum(((hi - origin) / h).astype(np.int64) + 1, dims - 1)
        for i in range(i0[0], i1[0] + 1):
            for j in range(i0[1], i1[1] + 1):
                for k in range(i0[2], i1[2] + 1):
                    p = origin + np.array([i, j, k]) * h
                    d2 = _pt_tri(p, a, b, c)
                    if d2 < dist[i, j, k]: dist[i, j, k] = d2; near[i, j, k] = t

@nb.njit(cache=True)
def _inside(P, tets, origin, h, dims, inside, tet_of, bary):
    for t in range(tets.shape[0]):
        a = P[tets[t, 0]]; b = P[tets[t, 1]]; c = P[tets[t, 2]]; d = P[tets[t, 3]]
        lo = np.minimum(np.minimum(a, b), np.minimum(c, d)); hi = np.maximum(np.maximum(a, b), np.maximum(c, d))
        i0 = np.maximum(((lo - origin) / h).astype(np.int64), 0); i1 = np.minimum(((hi - origin) / h).astype(np.int64) + 1, dims - 1)
        for i in range(i0[0], i1[0] + 1):
            for j in range(i0[1], i1[1] + 1):
                for k in range(i0[2], i1[2] + 1):
                    p = origin + np.array([i, j, k]) * h
                    w = _bary(p, a, b, c, d)
                    if w.min() >= -1e-9:
                        inside[i, j, k] = True; tet_of[i, j, k] = t; bary[i, j, k] = w

@nb.njit(cache=True)
def _embed_points(P, tets, pts, seed_tet, adj_tets, adj_ptr, out_tet, out_bary):
    """Each point: the tet among the seed tet and its node neighbours with the largest minimum barycentric."""
    for q in range(pts.shape[0]):
        best = -1e9; bt = seed_tet[q]; bw = np.zeros(4)
        t0 = seed_tet[q]
        for n in range(4):
            v = tets[t0, n]
            for s in range(adj_ptr[v], adj_ptr[v + 1]):
                t = adj_tets[s]
                w = _bary(pts[q], P[tets[t, 0]], P[tets[t, 1]], P[tets[t, 2]], P[tets[t, 3]])
                m = w.min()
                if m > best: best = m; bt = t; bw = w
        out_tet[q] = bt; out_bary[q] = bw

class RestField:
    def __init__(self, shell, h, band_cells=2.0, sdf_shell=None):
        """shell: the XPBD body (tets the field is bound to). sdf_shell: a finer rest surface to take the field's shape
        from (default: the physics shell itself)."""
        t0 = time.time()
        P = shell.rest; self.h = h; self.shell = shell
        G = sdf_shell if sdf_shell is not None else shell
        bt = shell.boundary_tris()
        pad = (band_cells + 2) * h
        self.origin = P.min(0) - pad
        dims = np.ceil((P.max(0) + pad - self.origin) / h).astype(np.int64) + 1
        self.dims = dims
        dist = np.full(tuple(dims), np.inf); near = np.full(tuple(dims), -1, np.int64)
        _unsigned(P, bt, self.origin, h, dims, band_cells * h, dist, near)
        inside = np.zeros(tuple(dims), np.bool_); tet_of = np.full(tuple(dims), -1, np.int64); bary = np.zeros(tuple(dims) + (4,))
        _inside(P, shell.tets, self.origin, h, dims, inside, tet_of, bary)
        if G is not shell:
            gd = np.full(tuple(dims), np.inf); gn = np.full(tuple(dims), -1, np.int64)
            _unsigned(G.rest, G.boundary_tris(), self.origin, h, dims, band_cells * h, gd, gn)
            gin = np.zeros(tuple(dims), np.bool_); gt = np.full(tuple(dims), -1, np.int64); gb = np.zeros(tuple(dims) + (4,))
            _inside(G.rest, G.tets, self.origin, h, dims, gin, gt, gb)
            sdf = np.sqrt(gd); sdf[gin] *= -1
            # voxels in the fine band with no coarse tet: seed from the coarse boundary triangle nearest (dist/near)
        else:
            sdf = np.sqrt(dist); sdf[inside] *= -1
        self.sdf = sdf.astype(np.float32)
        self.band = np.isfinite(self.sdf) & (np.abs(self.sdf) <= band_cells * h)
        self.inside = inside
        # tet adjacency (node -> tets)
        n = len(P); cnt = np.bincount(shell.tets.ravel(), minlength=n)
        self.adj_ptr = np.concatenate([[0], np.cumsum(cnt)]).astype(np.int64)
        order = np.argsort(shell.tets.ravel(), kind='stable')
        self.adj_tets = (order // 4).astype(np.int64)
        # boundary tri -> a tet using its nodes (seed for outside voxels)
        self.btri = bt
        node_first_tet = self.adj_tets[self.adj_ptr[:-1]]
        self.btri_tet = node_first_tet[bt[:, 0]]
        self.near = near; self.tet_of = tet_of
        self.build_ms = (time.time() - t0) * 1000

    def grad(self, p):
        """Rest-space gradient (central differences, trilinear) at points p."""
        e = self.h * 0.5
        g = np.stack([(self.sample(p + d) - self.sample(p - d)) / (2 * e) for d in np.eye(3) * e], 1)
        return g / np.maximum(np.linalg.norm(g, axis=1, keepdims=True), 1e-12)

    def sample(self, p):
        f = (p - self.origin) / self.h
        i = np.clip(np.floor(f).astype(np.int64), 0, self.dims - 2); u = f - i
        s = self.sdf; out = 0
        for dx in (0, 1):
            for dy in (0, 1):
                for dz in (0, 1):
                    w = (u[:, 0] if dx else 1 - u[:, 0]) * (u[:, 1] if dy else 1 - u[:, 1]) * (u[:, 2] if dz else 1 - u[:, 2])
                    v = s[i[:, 0] + dx, i[:, 1] + dy, i[:, 2] + dz]
                    out = out + w * np.where(np.isfinite(v), v, self.h * 3)
        return out

    def embed(self, pts):
        """Tet and barycentric of rest points (seed from the nearest voxel's tet or its nearest boundary triangle)."""
        f = np.clip(np.rint((pts - self.origin) / self.h).astype(np.int64), 0, self.dims - 1)
        seed = self.tet_of[f[:, 0], f[:, 1], f[:, 2]]
        nr = self.near[f[:, 0], f[:, 1], f[:, 2]]
        seed = np.where(seed >= 0, seed, self.btri_tet[np.maximum(nr, 0)])
        tet = np.zeros(len(pts), np.int64); bary = np.zeros((len(pts), 4))
        _embed_points(self.shell.rest, self.shell.tets.astype(np.int64), pts, seed, self.adj_tets, self.adj_ptr, tet, bary)
        # Points outside their tet: clamp the weights into the tet and keep the rest-space offset, which the tet's
        # deformation carries (pos = sum(w x) + F off). Plain extrapolated weights blow up in the 0.4 mm thin tets.
        bc = np.clip(bary, 0, None); bc /= bc.sum(1, keepdims=True)
        T = self.shell.tets[tet]; R = self.shell.rest
        base = np.einsum('nk,nkj->nj', bc, R[T])
        off = pts - base
        return tet, bc, off

    def extract_mesh(self, smooth_sigma=0.0):
        """Draw B: iso-surface in rest space (marching cubes here; GPU dual contouring per brick in Unity)."""
        from skimage.measure import marching_cubes
        s = np.where(np.isfinite(self.sdf), self.sdf, self.h * 3).astype(np.float32)
        if smooth_sigma > 0:
            from scipy.ndimage import gaussian_filter
            s = gaussian_filter(s, smooth_sigma / self.h)
        v, f, n, _ = marching_cubes(s, 0.0, spacing=(self.h,) * 3)
        v = v + self.origin
        f = np.ascontiguousarray(f)
        return v, f

    def surfels(self):
        """Draw A: one surfel per voxel the surface passes through, projected onto the surface."""
        s = self.sdf; h = self.h
        crossing = np.zeros(s.shape, bool)
        fin = np.isfinite(s)
        for ax in range(3):
            a = [slice(None)] * 3; b = [slice(None)] * 3
            a[ax] = slice(0, -1); b[ax] = slice(1, None)
            sa, sb = s[tuple(a)], s[tuple(b)]
            m = fin[tuple(a)] & fin[tuple(b)] & ((sa < 0) != (sb < 0))
            # keep the voxel nearer the surface
            pick_a = m & (np.abs(sa) <= np.abs(sb)); pick_b = m & ~pick_a
            crossing[tuple(a)] |= pick_a; crossing[tuple(b)] |= pick_b
        idx = np.argwhere(crossing)
        p = self.origin + idx * h
        for _ in range(2):
            g = self.grad(p)
            p = p - g * self.sample(p)[:, None]
        n = self.grad(p)
        return p, n
