"""Gall bladder wall: parse the Unity mesh asset and build the layered XPBD shell like LayeredTissueModel.Build."""
import re, numpy as np, numba as nb

@nb.njit(cache=True)
def _ray_tris(o, d, P, T, maxd):
    best = maxd; hit = -1
    for t in range(T.shape[0]):
        a = P[T[t, 0]]; e1 = P[T[t, 1]] - a; e2 = P[T[t, 2]] - a
        pv = np.cross(d, e2); det = (e1 * pv).sum()
        if abs(det) < 1e-18: continue
        inv = 1.0 / det; tv = o - a; u = (tv * pv).sum() * inv
        if u < 0 or u > 1: continue
        qv = np.cross(tv, e1); v = (d * qv).sum() * inv
        if v < 0 or u + v > 1: continue
        tt = (e2 * qv).sum() * inv
        if tt > 0 and tt < best: best = tt; hit = t
    return hit, best

def shell_thickness_scale(pos, tris, wall, max_fraction=0.4, smoothing=2):
    """Port of LayeredTissueModel.ShellThicknessScale (rays inward to the opposite wall)."""
    n = len(pos)
    nrm = np.zeros_like(pos)
    fn = np.cross(pos[tris[:, 1]] - pos[tris[:, 0]], pos[tris[:, 2]] - pos[tris[:, 0]])
    for k in range(3): np.add.at(nrm, tris[:, k], fn)
    ln = np.linalg.norm(nrm, axis=1); nrm = nrm / np.maximum(ln, 1e-30)[:, None]
    nbrs = [set() for _ in range(n)]
    for a, b, c in tris: nbrs[a] |= {b, c}; nbrs[b] |= {a, c}; nbrs[c] |= {a, b}
    scale = np.ones(n)
    for i in range(n):
        start = 1e-3 * wall
        o = pos[i] - nrm[i] * start
        h, d = _ray_tris(o, -nrm[i], pos, tris, 50 * wall)
        if h < 0:
            ring = pos[list(nbrs[i])].mean(0) - pos[i]
            ring -= nrm[i] * ring.dot(nrm[i])
            start = 0.05 * wall
            o = pos[i] - nrm[i] * start + ring * 0.1
            h, d = _ray_tris(o, -nrm[i], pos, tris, 50 * wall)
            if h < 0: continue
        scale[i] = min(1.0, max_fraction * (d + start) / wall)
    for _ in range(smoothing):
        nxt = scale.copy()
        for i in range(n):
            nb_ = list(nbrs[i]); nxt[i] = min(scale[i], (scale[i] + scale[nb_].sum()) / (len(nb_) + 1))
        scale = nxt
    return scale

def load_asset(path):
    t = open(path).read()
    ib = re.search(r"m_IndexBuffer: ([0-9a-f]+)", t).group(1)
    idx = np.frombuffer(bytes.fromhex(ib), dtype=np.uint16).astype(np.int32)
    vc = int(re.search(r"m_VertexCount: (\d+)", t).group(1))
    vd = re.search(r"_typelessdata: ([0-9a-f]+)", t).group(1)
    raw = np.frombuffer(bytes.fromhex(vd), dtype=np.float32)
    stride = raw.size // vc
    v = raw.reshape(vc, stride)
    return v[:, :3].astype(np.float64), idx.reshape(-1, 3)

class Shell:
    """Columns of particles under the top surface: levels at depths 0, 0.4, 0.9 mm (serosa+muscle, mucosa)."""
    def __init__(self, pos, tris, depths=(0.0, 0.0004, 0.0009), layer_of_interval=(0, 1), thickness_scale=False):
        self.top = pos; self.tris = tris
        self.tscale = shell_thickness_scale(pos, tris, depths[-1]) if thickness_scale else np.ones(len(pos))
        nc = len(pos); L = len(depths)
        nrm = np.zeros_like(pos)
        fn = np.cross(pos[tris[:, 1]] - pos[tris[:, 0]], pos[tris[:, 2]] - pos[tris[:, 0]])
        for k in range(3): np.add.at(nrm, tris[:, k], fn)
        nrm /= np.linalg.norm(nrm, axis=1, keepdims=True)
        self.colnormal = nrm
        self.levels = L
        node = np.arange(nc * L).reshape(nc, L)          # node id = c*L + l
        self.colnodes = node
        rest = np.zeros((nc * L, 3))
        for l in range(L): rest[node[:, l]] = pos - nrm * (depths[l] * self.tscale)[:, None]
        self.rest = rest
        tets, tlay, edges, etype = [], [], {}, []
        for (c0, c1, c2) in tris:
            ca, cb, cc = sorted((c0, c1, c2))
            for l in range(L - 1):
                A, B, C = node[ca, l], node[cb, l], node[cc, l]
                A2, B2, C2 = node[ca, l + 1], node[cb, l + 1], node[cc, l + 1]
                for tt in ((A, B, C, C2), (A, B, B2, C2), (A, A2, B2, C2)):
                    a, b, c, d = tt
                    v = np.dot(np.cross(rest[b] - rest[a], rest[c] - rest[a]), rest[d] - rest[a]) / 6
                    if v < 0: c, d = d, c
                    if abs(v) > 1e-18: tets.append((a, b, c, d)); tlay.append(layer_of_interval[l])
                for (a, b, ty) in ((A, B, 0), (B, C, 0), (A, C, 0), (A2, B2, 0), (B2, C2, 0), (A2, C2, 0),
                                   (A, A2, 0), (B, B2, 0), (C, C2, 0), (A, B2, 1), (B, C2, 1), (A, C2, 1)):
                    k = (min(a, b), max(a, b))
                    if k not in edges: edges[k] = ty
        self.tets = np.array(tets, np.int32); self.tetlayer = np.array(tlay, np.int32)
        self.edges = np.array(list(edges.keys()), np.int32); self.edgetype = np.array(list(edges.values()), np.int32)
        P = rest
        self.restvol = np.einsum('ij,ij->i', np.cross(P[self.tets[:, 1]] - P[self.tets[:, 0]], P[self.tets[:, 2]] - P[self.tets[:, 0]]), P[self.tets[:, 3]] - P[self.tets[:, 0]]) / 6
        self.restlen = np.linalg.norm(P[self.edges[:, 0]] - P[self.edges[:, 1]], axis=1)
        mass = np.zeros(len(P)); dens = 1050.0
        for k in range(4): np.add.at(mass, self.tets[:, k], self.restvol * dens / 4)
        self.mass = mass
        # top surface triangles in node ids (today's drawn surface)
        self.toptris = node[tris, 0]

    def boundary_tris(self):
        """Closed boundary of the solid shell: top (outward), bottom (reversed), and the open rim's side quads."""
        node = self.colnodes; L = self.levels
        top = node[self.tris, 0]
        bot = node[self.tris, L - 1][:, ::-1]
        # rim edges: edges of the top mesh used by one triangle
        from collections import Counter
        cnt = Counter()
        for t in self.tris:
            for a, b in ((t[0], t[1]), (t[1], t[2]), (t[2], t[0])): cnt[(min(a, b), max(a, b))] += 1
        side = []
        for t in self.tris:
            for a, b in ((t[0], t[1]), (t[1], t[2]), (t[2], t[0])):
                if cnt[(min(a, b), max(a, b))] == 1:
                    for l in range(L - 1):
                        A, B, A2, B2 = node[a, l], node[b, l], node[a, l + 1], node[b, l + 1]
                        side.append((B, A, A2)); side.append((B, A2, B2))
        return np.concatenate([top, bot, np.array(side, np.int32).reshape(-1, 3)])

if __name__ == "__main__":
    p, t = load_asset("/home/claude/GallbladderWall_Mesh.asset")
    s = Shell(p, t)
    e = np.linalg.norm(p[t[:, 0]] - p[t[:, 1]], axis=1)
    print("top verts", len(p), "tris", len(t), "particles", len(s.rest), "tets", len(s.tets), "edges", len(s.edges))
    print("bbox mm", (p.max(0) - p.min(0)) * 1000, "edge mm mean/min/max", e.mean() * 1e3, e.min() * 1e3, e.max() * 1e3)
    print("mass g", s.mass.sum() * 1000, "bnd tris", len(s.boundary_tris()))
