"""Per-frame skinning of the rest-space field's points through the XPBD tets (what the GPU pass does each frame)."""
import numpy as np, numba as nb

def rest_inverse(shell):
    P = shell.rest; T = shell.tets
    Dm = np.stack([P[T[:, 1]] - P[T[:, 0]], P[T[:, 2]] - P[T[:, 0]], P[T[:, 3]] - P[T[:, 0]]], 2)
    return np.linalg.inv(Dm)

@nb.njit(parallel=True, cache=True)
def tet_F(x, tets, DmInv, F):
    for t in nb.prange(tets.shape[0]):
        a = x[tets[t, 0]]
        Ds = np.empty((3, 3))
        for k in range(3):
            d = x[tets[t, k + 1]] - a
            Ds[0, k] = d[0]; Ds[1, k] = d[1]; Ds[2, k] = d[2]
        F[t] = Ds @ DmInv[t]

@nb.njit(parallel=True, cache=True)
def node_F(F, tets, vol, adj_ptr, adj_tets, Fn):
    for v in nb.prange(adj_ptr.shape[0] - 1):
        acc = np.zeros((3, 3)); ws = 0.0
        for s in range(adj_ptr[v], adj_ptr[v + 1]):
            t = adj_tets[s]; acc += F[t] * vol[t]; ws += vol[t]
        Fn[v] = acc / ws

@nb.njit(parallel=True, cache=True)
def skin_points(x, tets, ptet, pbary, out):
    for i in nb.prange(ptet.shape[0]):
        t = ptet[i]; b = pbary[i]
        out[i] = b[0] * x[tets[t, 0]] + b[1] * x[tets[t, 1]] + b[2] * x[tets[t, 2]] + b[3] * x[tets[t, 3]]

@nb.njit(parallel=True, cache=True)
def skin_points_off(x, tets, ptet, pbary, poff, Fp, out):
    for i in nb.prange(ptet.shape[0]):
        t = ptet[i]; b = pbary[i]
        out[i] = b[0] * x[tets[t, 0]] + b[1] * x[tets[t, 1]] + b[2] * x[tets[t, 2]] + b[3] * x[tets[t, 3]] + Fp[i] @ poff[i]

@nb.njit(parallel=True, cache=True)
def skin_frames(F, Fn, tets, ptet, pbary, smooth, out):
    """Per point deformation gradient: the tet's (flat) or barycentric blend of node averages (smooth)."""
    for i in nb.prange(ptet.shape[0]):
        t = ptet[i]
        if smooth:
            b = pbary[i]
            out[i] = b[0] * Fn[tets[t, 0]] + b[1] * Fn[tets[t, 1]] + b[2] * Fn[tets[t, 2]] + b[3] * Fn[tets[t, 3]]
        else:
            out[i] = F[t]

@nb.njit(parallel=True, cache=True)
def skin_normals(Fp, n0, out):
    for i in nb.prange(n0.shape[0]):
        Ci = np.linalg.inv(Fp[i]).T
        m = Ci @ n0[i]
        out[i] = m / np.sqrt((m * m).sum())

def mesh_normals(v, f):
    fn = np.cross(v[f[:, 1]] - v[f[:, 0]], v[f[:, 2]] - v[f[:, 0]])
    n = np.zeros_like(v)
    for k in range(3): np.add.at(n, f[:, k], fn)
    return n / np.maximum(np.linalg.norm(n, axis=1, keepdims=True), 1e-20)
