#!/usr/bin/env python3
"""Offline model of the world blade-cut rule on a filled rod: does a cut made of N adjacent strips divide a thick tube?

Rules modelled (all in Assets/Surgeo/Runtime/Tissue/DissectWorld.cs):
  blocks   4x4x4 cells at stride 2: each particle sits in 8 blocks, block origin (c & ~1) - 2*bit  (LatticePieces, ~2790-2800)
  sweep    quad (B0,T0,B1,T1) = two triangles (B0,T0,T1) and (B0,T1,B1) (Crosses ~2374; CrossTri ~2355, t strictly in (0,1))
  parting  per block with >=2 members left: centroid = mean of its REMAINING members' current positions; every member whose
           segment centroid->member crosses the quad leaves the block (ApplySweep ~2437-2452; LatticePieces ~2812-2821)
  pieces   particles joined when they share a block that still holds both; a particle in no block is loose and not counted
           (LatticePieces ~2823-2840, BodyPieces ~2870)
Not modelled: near-blade reach/slab/fine-reach margins (they only choose which blocks are looked at; every block that can be
parted lies within 7 spacings of the quad, so none is missed), alt (bed-broken) blocks, mixed-organ blocks, deformation.
Strips (LapSurgeonBase.PlanWorld.cs WorldDivide ~795-804): half=(r+CutHalf)*(1+0.5*round); steps=clamp(CutSteps/3,3,12);
strip k spans u in [lerp(-half,half,k/steps), lerp(..,(k+1)/steps)], full depth -half..+half along v, in the plane
perpendicular to the tube axis; strips abut exactly (no overlap), one Cut() per frame.
"""
import numpy as np

H = 0.5  # fine lattice, mm


def build_rod(radius, length, h, rng):
    n = int(np.ceil(2 * radius / h)) + 8
    nz = int(round(length / h))
    o = rng.uniform(0, h, 2)
    cx, cy = n * h / 2 + o[0], n * h / 2 + o[1]
    I, J, K = np.meshgrid(np.arange(n), np.arange(n), np.arange(nz), indexing="ij")
    px, py, pz = I * h, J * h, K * h
    m = (px - cx) ** 2 + (py - cy) ** 2 <= radius ** 2
    pos = np.stack([px[m], py[m], pz[m]], 1).astype(np.float64)
    cell = np.stack([I[m], J[m], K[m]], 1)
    return pos, cell, np.array([cx, cy])


def build_blocks(cell):
    """pairs (block id, particle id) as in LatticePieces."""
    pa, pb = [], []
    for q in range(8):
        bit = np.array([q & 1, (q >> 1) & 1, (q >> 2) & 1])
        pb.append((cell & ~1) - 2 * bit)
        pa.append(np.arange(len(cell)))
    b = np.concatenate(pb); a = np.concatenate(pa)
    b = b - b.min(0)
    key = (b[:, 0] * (b[:, 1].max() + 1) + b[:, 1]) * (b[:, 2].max() + 1) + b[:, 2]
    _, bid = np.unique(key, return_inverse=True)
    return bid, a


def cross_tri(p, d, a, b, c):
    """Moller-Trumbore as CrossTri. p,d: (N,3); a,b,c: (3,)"""
    e1, e2 = b - a, c - a
    h = np.cross(d, e2)
    det = h @ e1
    ok = np.abs(det) > 1e-14
    inv = np.where(ok, 1.0 / np.where(ok, det, 1), 0)
    sv = p - a
    u = np.einsum("ij,ij->i", sv, h) * inv
    qv = np.cross(sv, e1)
    v = np.einsum("ij,ij->i", d, qv) * inv
    t = (qv @ e2) * inv
    return ok & (u >= 0) & (u <= 1) & (v >= 0) & (u + v <= 1) & (t > 0) & (t < 1)


def crosses(p, q, quad):
    b0, t0, b1, t1 = quad
    d = q - p
    return cross_tri(p, d, b0, t0, t1) | cross_tri(p, d, b0, t1, b1)


def apply_sweep(pos, bid, par, alive, nb, quad):
    w = alive.astype(float)
    cnt = np.bincount(bid, weights=w, minlength=nb)
    cen = np.stack([np.bincount(bid, weights=w * pos[par, k], minlength=nb) for k in range(3)], 1) / np.maximum(cnt, 1)[:, None]
    idx = np.nonzero(alive & (cnt[bid] >= 2))[0]
    hit = crosses(cen[bid[idx]], pos[par[idx]], quad)
    alive[idx[hit]] = False   # centroid fixed per block per sweep, as in the C# (xm computed before the member loop)


def pieces(bid, par, alive, n):
    """components of particles joined through shared live blocks; particles in no block are loose."""
    parent = np.arange(n)

    def find(x):
        while parent[x] != x:
            parent[x] = parent[parent[x]]; x = parent[x]
        return x
    a = np.nonzero(alive)[0]
    order = np.argsort(bid[a], kind="stable")
    a = a[order]
    bb = bid[a]; pp = par[a]
    start = np.r_[0, np.nonzero(np.diff(bb))[0] + 1, len(bb)]
    has = np.zeros(n, bool); has[pp] = True
    for s, e in zip(start[:-1], start[1:]):
        r = find(pp[s])
        for x in pp[s + 1:e]:
            rx = find(x)
            if rx != r:
                parent[rx] = r
    roots = np.array([find(x) for x in np.nonzero(has)[0]])
    _, sizes = np.unique(roots, return_counts=True)
    return len(sizes), sorted(sizes.tolist(), reverse=True), int((~has).sum())


def strips(centre, z0, half, steps, shift=0.0):
    """quads in the plane z=z0 (normal = tube axis z), u = x, v = y. shift: the rod moves +z by shift*k before strip k."""
    out = []
    for k in range(steps):
        a0 = -half + 2 * half * k / steps
        a1 = -half + 2 * half * (k + 1) / steps
        z = z0 - shift * k
        cx, cy = centre
        out.append((np.array([cx + a0, cy - half, z]), np.array([cx + a0, cy + half, z]),
                    np.array([cx + a1, cy - half, z]), np.array([cx + a1, cy + half, z])))
    return out


def run(radius, quads_fn, rng, h=H, length=40.0, aim_err=0.3):
    pos, cell, c = build_rod(radius, length, h, rng)
    bid, par = build_blocks(cell)
    nb = bid.max() + 1
    alive = np.ones(len(bid), bool)
    z0 = length / 2 + rng.uniform(0, h)
    ang = rng.uniform(0, 2 * np.pi)
    centre = c + aim_err * rng.uniform(0, 1) * np.array([np.cos(ang), np.sin(ang)])
    for q in quads_fn(centre, z0):
        apply_sweep(pos, bid, par, alive, nb, q)
    return pieces(bid, par, alive, len(pos))


def trial(radius, mode, width, shift=0.0, trials=20, seed=1, steps=8):
    rng = np.random.default_rng(seed)
    res = []
    for _ in range(trials):
        if mode == "A":      # one quad, the whole square (width = square)
            f = lambda c, z: strips(c, z, width / 2, 1)
        else:                # the verb's strips (width = one strip)
            f = lambda c, z: strips(c, z, width * steps / 2, steps, shift)
        res.append(run(radius, f, rng))
    n = [r[0] for r in res]
    through = sum(1 for x in n if x >= 2)
    return through, trials, sorted(set(n)), res[0][1][:3]


def selftest():
    rng = np.random.default_rng(0)
    pos, cell, c = build_rod(2.5, 40, H, rng)
    bid, par = build_blocks(cell); nb = bid.max() + 1
    alive = np.ones(len(bid), bool)
    assert pieces(bid, par, alive, len(pos))[0] == 1
    apply_sweep(pos, bid, par, alive, nb, strips(c, 20.25, 10, 1)[0])
    n, sizes, loose = pieces(bid, par, alive, len(pos))
    print("selftest: one whole-square quad ->", n, "pieces", sizes[:3])
    assert n == 2


def main():
    selftest()
    print("through = trials with >=2 pieces; random lattice phase, plane phase, aim error up to 0.3 mm")
    print("A = one 23 mm square quad; B = 8 abutting strips of w mm (square = 8w); C = B with the rod shifted s mm per strip")
    for r in (2.5, 1.5, 1.0):
        print(f"\n== rod radius {r} mm (diameter {2*r} mm), lattice {H} mm")
        t = trial(r, "A", 23.0)
        print(f"A one 23 mm quad            : through {t[0]}/{t[1]}  piece counts {t[2]}")
        for w in (1.0, 1.5, 2.3, 2.9, 3.7, 4.4, 5.9):
            t = trial(r, "B", w)
            print(f"B 8 strips x {w:3.1f} mm (sq {8*w:4.1f}) : through {t[0]}/{t[1]}  piece counts {t[2]}")
        for s in (0.5, 1.0, 2.0):
            for w in (2.9, 5.9):
                t = trial(r, "B", w, shift=s)
                print(f"C shift {s:3.1f} mm/strip, strip {w:3.1f}: through {t[0]}/{t[1]}  piece counts {t[2]}")


if __name__ == "__main__":
    main()
