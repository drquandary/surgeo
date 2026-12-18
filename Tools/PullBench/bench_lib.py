"""Helpers for the bench measurements (copied from n36_gap.py): distance to a triangle mesh, inside test, closed test."""
import numpy as np


def tri_dist(P, V, T):
    """Unsigned distance from points P to the triangle mesh (V, T)."""
    out = np.empty(len(P))
    A = V[T[:, 0]][None]; B = V[T[:, 1]][None]; C = V[T[:, 2]][None]
    ab = B - A; ac = C - A
    for s in range(0, len(P), 256):
        p = P[s:s + 256, None, :]
        ap = p - A
        d1 = (ab * ap).sum(-1); d2 = (ac * ap).sum(-1)
        bp = p - B; d3 = (ab * bp).sum(-1); d4 = (ac * bp).sum(-1)
        cp = p - C; d5 = (ab * cp).sum(-1); d6 = (ac * cp).sum(-1)
        va = d3 * d6 - d5 * d4; vb = d5 * d2 - d1 * d6; vc = d1 * d4 - d3 * d2
        n, m = d1.shape
        Q = np.zeros((n, m, 3)); done = np.zeros((n, m), bool)
        Ab = np.broadcast_to(A, (n, m, 3)); Bb = np.broadcast_to(B, (n, m, 3)); Cb = np.broadcast_to(C, (n, m, 3))
        abb = np.broadcast_to(ab, (n, m, 3)); acb = np.broadcast_to(ac, (n, m, 3))

        def put(mask, val):
            mk = mask & ~done
            Q[mk] = val[mk]
            done[mk] = True

        put((d1 <= 0) & (d2 <= 0), Ab)
        put((d3 >= 0) & (d4 <= d3), Bb)
        put((d6 >= 0) & (d5 <= d6), Cb)
        with np.errstate(divide='ignore', invalid='ignore'):
            v = d1 / (d1 - d3)
            put((vc <= 0) & (d1 >= 0) & (d3 <= 0), Ab + v[..., None] * abb)
            w = d2 / (d2 - d6)
            put((vb <= 0) & (d2 >= 0) & (d6 <= 0), Ab + w[..., None] * acb)
            w2 = (d4 - d3) / ((d4 - d3) + (d5 - d6))
            put((va <= 0) & ((d4 - d3) >= 0) & ((d5 - d6) >= 0), Bb + w2[..., None] * (Cb - Bb))
            den = 1.0 / (va + vb + vc)
            put(~done, Ab + abb * (vb * den)[..., None] + acb * (vc * den)[..., None])
        out[s:s + 256] = np.linalg.norm(p - Q, axis=-1).min(1)
    return out


def inside(P, V, T):
    """Ray parity in three directions, majority vote. Only meaningful for a closed mesh."""
    votes = np.zeros(len(P), int)
    A = V[T[:, 0]]; e1 = V[T[:, 1]] - A; e2 = V[T[:, 2]] - A
    for d in ((0.577, 0.577, 0.578), (-0.3, 0.9, 0.316), (0.8, -0.1, -0.59)):
        d = np.array(d); d = d / np.linalg.norm(d)
        h = np.cross(d, e2); a = (e1 * h).sum(-1)
        ok = np.abs(a) > 1e-14
        f = np.where(ok, 1.0 / np.where(ok, a, 1), 0)
        par = np.zeros(len(P), int)
        for s in range(0, len(P), 256):
            sv = P[s:s + 256, None, :] - A[None]
            u = f * (sv * h).sum(-1)
            q = np.cross(sv, e1[None])
            v = f * (q * d).sum(-1)
            t = f * (q * e2[None]).sum(-1)
            par[s:s + 256] = (ok[None] & (u >= 0) & (v >= 0) & (u + v <= 1) & (t > 1e-9)).sum(1) % 2
        votes += par
    return votes >= 2


def closed(T):
    E = np.sort(np.concatenate([T[:, [0, 1]], T[:, [1, 2]], T[:, [2, 0]]]), axis=1)
    return bool((np.unique(E, axis=0, return_counts=True)[1] == 2).all())
