"""Free room round a hold point (read-only). python -I free_room.py <run folder> [organ name part] [--r 16] [--at x,y,z]

For any case: where can the tissue round the hold point go before it meets something that cannot move? Reads the
run's rest snapshot (the first pull step's start, else the first snapshot) and the hold point from the log's
"Pull bench: hold on" line (or --at, metres). Takes the organ's particles within --r mm of the point and, for each of
26 directions in the patient's axes (left, cranial, anterior), how far each can travel before it comes within 3 mm of
  a fixed particle (the wall's, or an organ's pinned ones), or
  a vertex of a static mesh that is not the lining's.
Prints the directions by room (median travel, capped at 150 mm) and what stops each. No organ or case is named here.
"""
import glob, json, os, re, sys
import numpy as np
from scipy.spatial import cKDTree

CAP = 0.150
TUBE = 0.003


def travel(P, d, F):
    """for each point of P: the least t > 0 with a point of F within TUBE of P + t d (CAP when none)"""
    out = np.full(len(P), CAP)
    if len(F) == 0: return out, np.full(len(P), -1)
    who = np.full(len(P), -1)
    tree = cKDTree(F)
    # march in steps of TUBE along d; cheap and enough for a table of directions
    alive = np.ones(len(P), bool)
    t = 0.0
    while t < CAP and alive.any():
        t += TUBE
        idx = np.nonzero(alive)[0]
        dist, j = tree.query(P[idx] + t * d, distance_upper_bound=TUBE)
        hit = np.isfinite(dist)
        out[idx[hit]] = t; who[idx[hit]] = j[hit]
        alive[idx[hit]] = False
    return out, who


def main():
    run = sys.argv[1].rstrip("/\\")
    args = sys.argv[2:]
    r = 0.016; at = None; part = None
    i = 0
    while i < len(args):
        if args[i] == "--r": r = float(args[i + 1]) * 1e-3; i += 2
        elif args[i] == "--at": at = np.array([float(v) for v in args[i + 1].split(",")]); i += 2
        else: part = args[i].lower(); i += 1
    snap = os.path.join(run, "snap")
    dirs = sorted(d for d in os.listdir(snap) if re.match(r"\d\d_", d))
    pulled = [d for d in dirs if "pull" in d.lower() and d.endswith("_start")]
    rest = (pulled or dirs)[0]
    sd = os.path.join(snap, rest)
    meta = json.load(open(os.path.join(sd, "meta.json")))
    names = [o.get("name", str(o)) if isinstance(o, dict) else str(o) for o in meta["organs"]]
    if at is None:
        logs = sorted(glob.glob(os.path.join(run, "lprobe_*.log")))
        log = open(logs[0], encoding="utf-8", errors="replace").read().splitlines() if logs else []
        hold = [l for l in log if "Pull bench: hold on" in l]
        if not hold: print("no hold line in the log; give --at x,y,z"); return 2
        m = re.search(r"hold on (\S+) at \(([-\d.]+), ([-\d.]+), ([-\d.]+)\)", hold[0])
        at = np.array([float(m.group(k)) for k in (2, 3, 4)])
        if part is None: part = m.group(1).replace("_", " ").lower()
    X = np.fromfile(os.path.join(sd, "particles.f32"), "<f4").reshape(-1, 3).astype(float)
    O = np.fromfile(os.path.join(sd, "organ.i32"), "<i4")
    cand = [k for k, n in enumerate(names) if part in n.lower()] if part else []
    if not cand:
        # the organ with the most free particles within r of the point
        near = np.linalg.norm(X - at, axis=1) < r
        cand = [int(np.bincount(O[near & (O >= 0)]).argmax())]
    oi = cand[0]
    g = np.nonzero((O == oi) & (np.linalg.norm(X - at, axis=1) < r))[0]
    ax = meta["frame_axes"]
    L, C, A = (np.array(ax[k], float) for k in ("left", "cranial", "anterior"))
    print("rest state %s; organ '%s'; %d of its particles within %.0f mm of the hold point %s" % (rest, names[oi], len(g), r * 1e3, np.round(at, 4)))
    if len(g) < 3: print("too few particles"); return 2
    P = X[g]
    box = np.linalg.norm(X - at, axis=1) < CAP + r + 0.01
    fx = np.nonzero((O < 0) & box)[0]
    fxname = [names[-1 - o] for o in O[fx]]
    # static meshes that are not the lining's (the lining is in the world as fixed particles)
    SV = []; SN = []
    for s in meta.get("statics", []):
        if s.get("lining") or s.get("name") in names: continue      # a simulated organ's rest mesh is not an obstacle
        f = os.path.join(snap, s["file"]) if os.path.exists(os.path.join(snap, s["file"])) else os.path.join(sd, s["file"])
        if not os.path.exists(f): continue
        V = np.fromfile(f, "<f4").reshape(-1, 3).astype(float)
        V = V[np.linalg.norm(V - at, axis=1) < CAP + r + 0.01]
        if len(V): SV.append(V); SN += [s["name"]] * len(V)
    SV = np.vstack(SV) if SV else np.zeros((0, 3))
    other = np.nonzero((O >= 0) & (O != oi) & box)[0]
    print("within %.0f mm: %d fixed particles, %d static-mesh vertices (not the lining), %d free particles of other organs\n"
          % ((CAP + r) * 1e3, len(fx), len(SV), len(other)))
    rows = []
    for a in (-1, 0, 1):
        for b in (-1, 0, 1):
            for c in (-1, 0, 1):
                if a == b == c == 0: continue
                d = a * L + b * C + c * A; d = d / np.linalg.norm(d)
                tf, wf = travel(P, d, X[fx]); ts, ws = travel(P, d, SV)
                t = np.minimum(tf, ts)
                stop = {}
                for k in range(len(P)):
                    if t[k] >= CAP: continue
                    n = fxname[wf[k]] + " (fixed particles)" if tf[k] <= ts[k] else SN[ws[k]] + " (static)"
                    stop[n] = stop.get(n, 0) + 1
                to, _ = travel(P, d, X[other])
                rows.append((float(np.median(t)), float(np.percentile(t, 10)), (a, b, c), stop, float(np.median(to))))
    rows.sort(key=lambda q: -q[0])
    word = lambda v, neg, pos: "" if v == 0 else (pos if v > 0 else neg)
    print("direction (left, cranial, anterior)          median  10th   first free organ   stopped by")
    for med, p10, (a, b, c), stop, mo in rows:
        nm = " ".join(w for w in (word(a, "right", "left"), word(b, "feet", "head"), word(c, "back", "front")) if w)
        top = sorted(stop.items(), key=lambda kv: -kv[1])[:2]
        print("  (%2d,%2d,%2d) %-22s %5.0f  %5.0f   %5.0f              %s"
              % (a, b, c, nm, med * 1e3, p10 * 1e3, mo * 1e3, "; ".join("%s %d" % (n[:40], k) for n, k in top) or "nothing within %d mm" % (CAP * 1e3)))
    best = rows[0]
    print("\nmost room: (%d, %d, %d), median %.0f mm" % (best[2] + (best[0] * 1e3,)))
    return 0


if __name__ == "__main__":
    sys.exit(main())
