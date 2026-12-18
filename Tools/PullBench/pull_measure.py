"""Pull bench score (read-only). python -I pull_measure.py <run folder> [organ name part]

Reads the run's step snapshots (snap/NN_slug_start|end) and its player log. The first step with a "Pull bench: hold on"
line is the pull; its start snapshot is the rest state.

  A follow   the pulled organ's particles that are not held, by rest distance from the nearest held one: how much of the
             handle's move they made at full pull. PASS when the first ring (within 2.5 mm) made at least 80 %.
  B stretch  pairs of the organ's particles within 2.6 mm at rest: how many are over 3 times as far apart at full
             pull. PASS when none.
  C let go   the player's own "SELFCHECK let_go" lines from the pull on: PASS when every one passed.
  D return   the organ at the last snapshot after the hold let go: how far its particles are from rest. PASS when 95 %
             are within 1 mm.
"""
import glob, json, os, re, sys
import numpy as np
from scipy.spatial import cKDTree


def load(d):
    return np.fromfile(os.path.join(d, "particles.f32"), "<f4").reshape(-1, 3).astype(float)


def main():
    run = sys.argv[1].rstrip("/\\")
    pos = [a for i, a in enumerate(sys.argv[2:], 2) if a != "--rest" and sys.argv[i - 1] != "--rest"]
    part = (pos[0] if pos else "gall").lower()
    snap = os.path.join(run, "snap")
    logs = sorted(glob.glob(os.path.join(run, "lprobe_*.log")))
    log = open(logs[0], encoding="utf-8", errors="replace").read().splitlines() if logs else []
    hold = [l for l in log if "Pull bench: hold on" in l]
    moves = [l for l in log if "Pull bench: handle moved" in l]
    if not hold:
        print("no 'Pull bench: hold on' line in the log: the pull was not played"); return 2
    mh = re.search(r"at \(([-\d.]+), ([-\d.]+), ([-\d.]+)\), reach ([\d.]+) mm asked: (.*)\.$", hold[0])
    at = np.array([float(mh.group(k)) for k in (1, 2, 3)]); reach = float(mh.group(4)) * 1e-3
    total = 0.0; vec = np.zeros(3)
    for l in moves:
        mm = re.search(r"from \(([-\d.]+), ([-\d.]+), ([-\d.]+)\) to \(([-\d.]+), ([-\d.]+), ([-\d.]+)\)", l)
        a = np.array([float(mm.group(k)) for k in (1, 2, 3)]); b = np.array([float(mm.group(k)) for k in (4, 5, 6)])
        vec += b - a
    total = float(np.linalg.norm(vec))
    print("hold: %s" % hold[0].split("Pull bench: ")[1])
    print("handle moved in all %.1f mm, in %d moves" % (total * 1e3, len(moves)))

    dirs = sorted(d for d in os.listdir(snap) if re.match(r"\d\d_", d))
    starts = [d for d in dirs if d.endswith("_start")]
    ends = [d for d in dirs if d.endswith("_end")]
    pulled = [d for d in dirs if "pull" in d.lower() and d.endswith("_start")]
    if not pulled:
        print("no pull step among the snapshots: " + ", ".join(dirs)); return 2
    rest_dir = pulled[0]
    first = int(rest_dir[:2])
    meta = json.load(open(os.path.join(snap, rest_dir, "meta.json")))
    names = [o.get("name", str(o)) if isinstance(o, dict) else str(o) for o in meta["organs"]]
    oi = [i for i, n in enumerate(names) if part in n.lower()][0]
    O = np.fromfile(os.path.join(snap, rest_dir, "organ.i32"), "<i4")
    X0 = load(os.path.join(snap, rest_dir))
    g = np.nonzero(O == oi)[0]
    print("rest state: %s; organ '%s', %d free particles" % (rest_dir, names[oi], len(g)))

    # the full pull: the end snapshot of the last step that has a pull line before the release
    rel = [i for i, l in enumerate(log) if "Pull bench: let go" in l]
    step_of = {}
    for d in ends:
        step_of[int(d[:2])] = d
    pull_steps = [int(d[:2]) for d in dirs if "pull" in d.lower() and d.endswith("_end")]
    full_dir = step_of[max(pull_steps)]
    Xf = load(os.path.join(snap, full_dir))
    disp = Xf - X0
    # held: within reach of the hold point at rest and carried the whole move (kinematic)
    near = np.linalg.norm(X0[g] - at, axis=1) < reach + 0.0015
    # carried by the hold: at least 85 % of the move along it, and off it by no more than 15 % (a hold slips against
    # a wall, so its particles may lag the handle)
    al = (disp[g] @ (vec / total)) / total
    off = np.linalg.norm(disp[g] - np.outer(al * total, vec / total), axis=1) / total
    whole = (al >= 0.85) & (off <= 0.15)
    held = g[near & whole]
    print("full pull: %s; held (within reach at rest and carried at least 85 %% of the move): %d particles (within reach %d, carried it %d); they made a median %.1f of %.1f mm"
          % (full_dir, len(held), int(near.sum()), int(whole.sum()), (np.median(al[near & whole]) * total * 1e3) if (near & whole).any() else 0.0, total * 1e3))
    if len(held) < 3:
        print("too few held particles to score"); return 2
    free = np.setdiff1d(g, held)
    dn = cKDTree(X0[held]).query(X0[free])[0] * 1e3
    along = (disp[free] @ (vec / total)) / total       # share of the move, along the move
    print("\nA follow (share of the handle's %.1f mm made by particles that are not held, by rest distance from the nearest held one):" % (total * 1e3))
    ringA = None
    for lo, hi in ((0, 2.5), (2.5, 5), (5, 10), (10, 20), (20, 40), (40, 1e9)):
        m = (dn > lo) & (dn <= hi)
        if not m.any(): continue
        med = float(np.median(along[m]))
        if lo == 0: ringA = med
        print("   %5.1f to %-5s mm: %4d particles, median %3.0f %%  (10th to 90th centile %3.0f to %3.0f %%)"
              % (lo, ("%.1f" % hi) if hi < 1e8 else "more", int(m.sum()), med * 100, np.percentile(along[m], 10) * 100, np.percentile(along[m], 90) * 100))
    okA = ringA is not None and ringA >= 0.8
    print("   first ring %s %%: %s" % ("%.0f" % (ringA * 100) if ringA is not None else "none", "PASS" if okA else "FAIL"))

    # a cut before the pull ("Pull bench: cut across" in the log): the organ by the side of the cut's plane its particles
    # lay on at the rest state. The held side should follow as one piece; the other side is no longer joined to it.
    cut = [l for l in log if "Pull bench: cut across" in l]
    if cut:
        mc = re.search(r"at \(([-\d.]+), ([-\d.]+), ([-\d.]+)\), normal \(([-\d.]+), ([-\d.]+), ([-\d.]+)\): (.*)$", cut[0])
        cp = np.array([float(mc.group(k)) for k in (1, 2, 3)]); cn = np.array([float(mc.group(k)) for k in (4, 5, 6)])
        side = (X0[free] - cp) @ cn; hs = float(np.median((X0[held] - cp) @ cn))
        same = (side * hs) > 0
        print("\nA2 after a cut (%s): the organ's particles that are not held, by the side of the cut they lay on" % mc.group(7).rstrip("."))
        for nm, m in (("the held side", same), ("the other side", ~same)):
            if not m.any(): print("   %s: none" % nm); continue
            print("   %-14s %5d particles: made a median %3.0f %% of the move (10th to 90th centile %3.0f to %3.0f %%)"
                  % (nm + ":", int(m.sum()), np.median(along[m]) * 100, np.percentile(along[m], 10) * 100, np.percentile(along[m], 90) * 100))
            if True:
                for lo, hi in ((0, 5), (5, 10), (10, 20), (20, 40), (40, 1e9)):
                    mm2 = m & (dn > lo) & (dn <= hi)
                    if mm2.any(): print("      %4.0f to %-4s mm from the hold: %4d particles, median %3.0f %%" % (lo, ("%.0f" % hi) if hi < 1e8 else "more", int(mm2.sum()), np.median(along[mm2]) * 100))

    pairs = cKDTree(X0[g]).query_pairs(0.0026, output_type="ndarray")
    if cut:
        # neighbours that lay on two sides of the cut are no longer joined: their parting is the cut, not stretch
        # (or with an end within 1.5 mm of its plane: the snapshot is taken after the cut, so which side such a particle
        # was cut to cannot be told from where it lies)
        sd = (X0[g] - cp) @ cn
        sg = sd > 0
        across = (sg[pairs[:, 0]] != sg[pairs[:, 1]]) | (np.abs(sd[pairs[:, 0]]) < 0.0015) | (np.abs(sd[pairs[:, 1]]) < 0.0015)
        print("\n(%d pairs of neighbours lay on two sides of the cut or within 1.5 mm of its plane: left out of the stretch count)" % int(across.sum()))
        pairs = pairs[~across]
    r0 = np.linalg.norm(X0[g][pairs[:, 0]] - X0[g][pairs[:, 1]], axis=1)
    rf = np.linalg.norm(Xf[g][pairs[:, 0]] - Xf[g][pairs[:, 1]], axis=1)
    ratio = rf / np.maximum(r0, 1e-9)
    isheld = np.isin(g, held)
    both = isheld[pairs[:, 0]] & isheld[pairs[:, 1]]
    over3 = int((ratio > 3).sum()); over15 = int((ratio > 1.5).sum())
    okB = over3 == 0
    print("\nB stretch (%d pairs of neighbours at rest): over 1.5 times apart %d, over 3 times %d, the most %.1f times: %s"
          % (len(pairs), over15, over3, ratio.max(), "PASS" if okB else "FAIL"))

    lg = [l for l in log if "SELFCHECK let_go" in l]
    titles = {}
    okC = None
    print("\nC let go (the player's own count of particles that stopped following a block, by step):")
    if not lg:
        print("   no SELFCHECK let_go line (the switch -surgeo-selfcheck-letgo 1 was off, or the build has no counter)")
    else:
        okC = True
        for l in lg:
            m = re.search(r"step='([^']*)' limit_mm=([\d.]+) steps=(\d+) particles_now=(\d+) goals_now=(\d+) no_block_now=(\d+) particles_most=(\d+) goals_most=(\d+) no_block_most=(\d+).* (PASS|FAIL)$", l)
            if not m: print("   " + l); continue
            print("   %-34s limit %s mm: most in a step %5s particles (%s with no block left); now %5s: %s"
                  % (m.group(1)[:34], m.group(2), m.group(7), m.group(9), m.group(4), m.group(10)))
            if m.group(10) != "PASS": okC = False
        print("   %s" % ("PASS" if okC else "FAIL"))

    after = [d for d in ends if int(d[:2]) > max(pull_steps)]
    okD = None
    print("\nD return (how far the organ's particles are from rest, mm):")
    for d in [full_dir] + after:
        X = load(os.path.join(snap, d))
        e = np.linalg.norm(X[g] - X0[g], axis=1) * 1e3
        eh = np.linalg.norm(X[held] - X0[held], axis=1) * 1e3
        t = json.load(open(os.path.join(snap, d, "meta.json"))).get("time", float("nan"))
        print("   %-40s median %5.2f, 95th centile %5.2f, most %6.2f; the particles that were held: median %5.2f; over 1 mm: %d of %d"
              % (d[:40], np.median(e), np.percentile(e, 95), e.max(), np.median(eh), int((e > 1).sum()), len(g)))
        last = e
    if after:
        okD = float(np.percentile(last, 95)) <= 1.0
        print("   last state, 95th centile %.2f mm: %s" % (np.percentile(last, 95), "PASS" if okD else "FAIL"))
    else:
        print("   no snapshot after the pull")

    # the rest of the world, for information
    print("\nother organs at full pull and at the last state (median / most moved, mm):")
    Xl = load(os.path.join(snap, (after or [full_dir])[-1]))
    for i, n in enumerate(names):
        if i == oi: continue
        k = np.nonzero(O == i)[0]
        if len(k) == 0: continue
        a = np.linalg.norm(Xf[k] - X0[k], axis=1) * 1e3; b = np.linalg.norm(Xl[k] - X0[k], axis=1) * 1e3
        print("   %-44s full pull %5.2f / %6.2f;  last %5.2f / %6.2f" % (n[:44], np.median(a), a.max(), np.median(b), b.max()))

    # E comes along: the organ the pulled one lies on (the free organ with the most particles within 3 mm of it) should
    # be lifted with it. Its particles are taken by rest distance from the pulled organ; the share is of the move made
    # by the pulled organ's own particles that lie on it (its bed), since nothing can come along more than that.
    okE = None
    best = None
    tg = cKDTree(X0[g])
    for i, n in enumerate(names):
        if i == oi: continue
        k = np.nonzero(O == i)[0]
        if len(k) == 0: continue
        c = int((tg.query(X0[k])[0] < 0.003).sum())
        if best is None or c > best[0]: best = (c, i, k)
    print("\nE comes along (the organ the pulled one lies on):")
    if best is None or best[0] < 20:
        print("   no free organ lies against the pulled one")
    else:
        _, bi, k = best
        dk = tg.query(X0[k])[0] * 1e3
        bed = g[cKDTree(X0[k]).query(X0[g])[0] < 0.003]
        mb = np.linalg.norm(disp[bed], axis=1) * 1e3
        mk = np.linalg.norm(disp[k], axis=1) * 1e3
        fixed = np.nonzero(O == -1 - bi)[0]
        print("   '%s': %d free particles, %d fixed; the pulled organ's %d particles on it moved a median %.1f mm (%.0f %% of the handle)"
              % (names[bi], len(k), len(fixed), len(bed), np.median(mb), 100 * np.median(mb) / (total * 1e3)))
        edge = None
        for lo, hi in ((0, 5), (5, 15), (15, 30), (30, 60)):
            m = (dk >= lo) & (dk < hi)
            if not m.any(): continue
            if lo == 0: edge = float(np.median(mk[m]))
            print("   %2d to %2d mm from the pulled organ: %5d particles, moved median %5.2f mm, 90th centile %5.2f"
                  % (lo, hi, int(m.sum()), np.median(mk[m]), np.percentile(mk[m], 90)))
        if len(fixed):
            df = cKDTree(X0[fixed]).query(X0[k])[0] * 1e3
            m = (dk < 30) & (df < 6)
            if m.any(): print("   of those within 30 mm, the %d within 6 mm of one of its fixed particles moved median %.2f mm" % (int(m.sum()), np.median(mk[m])))
            print("   its fixed particles within 25 / 50 mm of the pulled organ: %d / %d"
                  % (int((tg.query(X0[fixed])[0] < 0.025).sum()), int((tg.query(X0[fixed])[0] < 0.050).sum())))
        wall = np.nonzero(O < 0)[0]
        wall = wall[O[wall] != -1 - bi]
        if len(wall):
            tw = cKDTree(X0[wall])
            print("   its particles within 1 mm of a fixed particle of the wall or another organ: at rest %d, at full pull %d, at the last state %d"
                  % (int((tw.query(X0[k])[0] < 0.001).sum()), int((tw.query(Xf[k])[0] < 0.001).sum()), int((tw.query(Xl[k])[0] < 0.001).sum())))
        if edge is not None and len(bed):
            okE = edge >= 0.5 * float(np.median(mb)) and float(np.median(mb)) >= 0.25 * total * 1e3
            print("   its first 5 mm moved %.1f mm against the bed's %.1f mm (wanted: at least half of it, and the bed at least a quarter of the handle): %s"
                  % (edge, np.median(mb), "PASS" if okE else "FAIL"))

    # F rest: with a second run folder given (--rest RUN), how far this run's rest state lies from that run's (the same
    # build, so the same particles): what gravity or a pin change did before anything was pulled.
    if "--rest" in sys.argv:
        other = sys.argv[sys.argv.index("--rest") + 1].rstrip("/\\")
        od = os.path.join(other, "snap", rest_dir)
        print("\nF rest (this run's rest state against %s):" % other)
        if not os.path.isdir(od):
            print("   no snapshot %s there" % rest_dir)
        else:
            Xo = load(od)
            if len(Xo) != len(X0): print("   particle counts differ (%d, %d): not the same build" % (len(Xo), len(X0)))
            else:
                for i, n in enumerate(names):
                    k = np.nonzero(O == i)[0]
                    if len(k) == 0: continue
                    e = np.linalg.norm(X0[k] - Xo[k], axis=1) * 1e3
                    print("   %-44s median %5.2f, 95th centile %5.2f, most %6.2f mm" % (n[:44], np.median(e), np.percentile(e, 95), e.max()))

    def word(v): return "not scored" if v is None else ("PASS" if v else "FAIL")
    print("\nPULL BENCH: follow %s, stretch %s, let go %s, return %s, comes along %s" % (word(okA), word(okB), word(okC), word(okD), word(okE)))
    return 0 if (okA and okB and okC and okD and okE is not False) else 1


if __name__ == "__main__":
    sys.exit(main())
