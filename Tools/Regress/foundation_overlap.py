"""ovl.py: pairwise overlap of closed meshes. For each ordered pair (A in B) whose boxes meet: the vertices of A inside B (open3d
RaycastingScene occupancy, 3 rays, majority) and their depth = unsigned distance to B's surface."""

import numpy as np
import time
import open3d as o3d


def scene_of(V, T):
    sc = o3d.t.geometry.RaycastingScene()
    sc.add_triangles(
        o3d.core.Tensor(np.ascontiguousarray(V, np.float32)),
        o3d.core.Tensor(np.ascontiguousarray(T, np.uint32)),
    )
    return sc


def overlap(shapes, tris, usable, margin=0.0, nsamples=3, also=None):
    """shapes: list of V (n,3) float64; tris: list of T; usable[j]: B may be used as a container (closed).
    Returns ({(a, b): (idx, depth_m)} for vertices of a inside b (only pairs with at least one), stats)."""
    t0 = time.time()
    n = len(shapes)
    lo = np.array([v.min(0) for v in shapes])
    hi = np.array([v.max(0) for v in shapes])
    out = {}
    npairs = 0
    nq = 0
    tbuild = 0.0
    tquery = 0.0
    for b in range(n):
        if not usable[b]:
            continue
        meet = np.all((lo <= hi[b] + margin) & (hi >= lo[b] - margin), axis=1)
        meet[b] = False
        cand = np.where(meet)[0]
        if len(cand) == 0:
            continue
        P = []
        own = []
        vid = []
        for a in cand:
            m = np.all(
                (shapes[a] >= lo[b] - margin) & (shapes[a] <= hi[b] + margin), axis=1
            )
            npairs += 1
            if m.any():
                ii = np.where(m)[0]
                P.append(shapes[a][ii])
                own.append(np.full(len(ii), a))
                vid.append(ii)
        if not P:
            continue
        P = np.concatenate(P).astype(np.float32)
        own = np.concatenate(own)
        vid = np.concatenate(vid)
        t1 = time.time()
        sc = scene_of(shapes[b], tris[b])
        tbuild += time.time() - t1
        t1 = time.time()
        occ = sc.compute_occupancy(o3d.core.Tensor(P), nsamples=nsamples).numpy() > 0.5
        nq += len(P)
        if occ.any():
            d = sc.compute_distance(o3d.core.Tensor(P[occ])).numpy().astype(np.float64)
            oa = own[occ]
            va = vid[occ]
            for a in np.unique(oa):
                k = oa == a
                out[(int(a), b)] = (va[k], d[k])
        tquery += time.time() - t1
    return out, dict(
        seconds=time.time() - t0,
        ordered_pairs_boxes_meet=npairs,
        points_queried=nq,
        build_s=tbuild,
        query_s=tquery,
    )


def pair_depths(res):
    """unordered pair -> dict(dab, dba, nab, nba, depth) in metres"""
    P = {}
    for (a, b), (idx, d) in res.items():
        k = (min(a, b), max(a, b))
        e = P.setdefault(k, dict(d={}, n={}))
        e["d"][(a, b)] = float(d.max())
        e["n"][(a, b)] = int(len(d))
    for k, e in P.items():
        e["depth"] = max(e["d"].values())
    return P
