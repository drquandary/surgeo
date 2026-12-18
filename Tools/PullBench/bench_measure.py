"""Retraction bench: what did the pulls move? Read only, CPU only.

From a run's saved snapshots, against the state just before the first grasp:
  - how far the pulled organ moved, near the jaws and far from them;
  - how far the organ it lies on moved: all of it, and its part next to the pulled organ (the edge that has to rise);
  - the gap between a thin tissue and a static neighbour (the space that has to open), and particles inside it;
  - how far each holding tool's tip went.
Usage: python -I bench_measure.py <run snap dir> [pulled=gall] [base=liver] [thin=duct] [neighbour="common hepatic duct"]
Names are arguments (matched as lower-case parts of the snapshot's own names); none is built into the logic.
"""
import json, os, sys
import numpy as np
from scipy.spatial import cKDTree

sys.path.insert(0, os.path.dirname(os.path.abspath(__file__)))
from bench_lib import tri_dist, inside, closed  # noqa: E402

S = sys.argv[1]
A = sys.argv[2:] + [None] * 4
PULLED = (A[0] or 'gall').lower(); BASE = (A[1] or 'liver').lower(); THIN = (A[2] or 'duct').lower(); NEIGH = (A[3] or 'common hepatic duct').lower()


def f32(p):
    return np.fromfile(p, '<f4').reshape(-1, 3).astype(np.float64)


def i32(p):
    return np.fromfile(p, '<i4')


def load(sn):
    d = os.path.join(S, sn)
    m = json.load(open(os.path.join(d, 'meta.json')))
    return m, f32(os.path.join(d, 'particles.f32')), i32(os.path.join(d, 'organ.i32'))


def organ_id(m, part, tissue_first=True):
    if tissue_first:
        for t in m['tissues']:
            if part in t['name'].lower() or part in t['object'].lower():
                return t['organ'], t['object']
    for i, n in enumerate(m['organs']):
        if part in n.lower():
            return i, n
    return None, None


snaps = sorted(n for n in os.listdir(S) if n[:2].isdigit() and os.path.isfile(os.path.join(S, n, 'meta.json')))
# order in time
metas = {n: json.load(open(os.path.join(S, n, 'meta.json'))) for n in snaps}
snaps.sort(key=lambda n: metas[n]['time'])
grasps = [n for n in snaps if '_grasp_' in n]
if not grasps:
    print('no grasp snapshot in', S); sys.exit(1)
first = grasps[0]
base_name = [n for n in snaps if metas[n]['time'] <= metas[first]['time'] and n.endswith('_start')][-1]
m0, P0, O0 = load(base_name)
ax = m0['frame_axes']; L = np.array(ax['left']); C = np.array(ax['cranial']); An = np.array(ax['anterior'])
gid, gname = organ_id(m0, PULLED)
lid, lname = organ_id(m0, BASE, tissue_first=False)
tid, tname = organ_id(m0, THIN)
print('baseline: %s (t=%.1f s, settled %s)' % (base_name, m0['time'], m0.get('settled')))
print('pulled: %s (organ %s)   base: %s (organ %s)   thin: %s (organ %s)' % (gname, gid, lname, lid, tname, tid))
G = np.nonzero(O0 == gid)[0]; Lv = np.nonzero(O0 == lid)[0]; Lpin = np.nonzero(O0 == -1 - lid)[0]
print('particles: pulled %d, base %d free + %d fixed (pinned anchors)' % (len(G), len(Lv), len(Lpin)))
dl = cKDTree(P0[G]).query(P0[Lv])[0] * 1000
edge = Lv[dl < 25]
dpin = cKDTree(P0[Lpin]).query(P0[Lv])[0] * 1000 if len(Lpin) else np.full(len(Lv), np.nan)
print('base particles within 25 mm of the pulled organ ("the edge"): %d; their distance to the nearest fixed base particle: median %.0f mm' % (
    len(edge), np.nanmedian(dpin[dl < 25]) if len(edge) else float('nan')))

# the neighbour static (for the gap)
nb = None
for i, s in enumerate(m0['statics']):
    if NEIGH in s['name'].lower():
        nb = i; break


def gap(m, P, O):
    if nb is None or tid is None:
        return None
    s = m['statics'][nb]
    V = f32(os.path.join(S, s['file'])); T = i32(os.path.join(S, 'statics', '%d.i32' % nb)).reshape(-1, 3)
    Q = P[O == tid]
    if not len(Q):
        return None
    dd = tri_dist(Q, V, T) * 1000
    ins = int(inside(Q, V, T).sum()) if closed(T) else -1
    return np.median(dd), dd.min(), int((dd < 1).sum()), ins, len(Q)


def comp(v):
    return '%+.1f cranial, %+.1f anterior, %+.1f to the left' % (v @ C * 1000, v @ An * 1000, v @ L * 1000)


g0 = gap(m0, P0, O0)
if g0:
    print('gap %s -> static "%s" at baseline: median %.1f mm, min %.1f, within 1 mm %d, inside %s (of %d)' % (tname, m0['statics'][nb]['name'], g0[0], g0[1], g0[2], g0[3], g0[4]))
tips0 = {}      # a holding tool's tip when it was first seen holding

for sn in snaps:
    if metas[sn]['time'] <= m0['time']:
        continue
    m, P, O = load(sn)
    if len(P) != len(P0):
        print('\n== %s: particle count changed (%d -> %d), skipped' % (sn, len(P0), len(P))); continue
    D = P - P0; d = np.linalg.norm(D, axis=1) * 1000
    print('\n== %s  t=%.1f s' % (sn, m['time']))
    hold = [(t['name'], np.array(t['tip'])) for t in m['tools'] if t.get('holds')]
    for name, tip in hold:
        if name not in tips0:
            tips0[name] = tip
            print('   %s holds (first seen holding here)' % name)
        else:
            mv = tip - tips0[name]
            print('   %s holds; its tip has gone %.1f mm since it took hold (%s)' % (name, np.linalg.norm(mv) * 1000, comp(mv)))
    print('   pulled organ moved: median %.1f mm, p95 %.1f, max %.1f; mean %s' % (np.median(d[G]), np.percentile(d[G], 95), d[G].max(), comp(D[G].mean(0))))
    if hold:
        k = G[np.argmax(d[G])]
        r = np.linalg.norm(P0[G] - P0[k], axis=1) * 1000
        row = []
        for lo, hi in ((0, 5), (5, 10), (10, 20), (20, 30), (30, 50), (50, 80)):
            s = (r >= lo) & (r < hi)
            if s.any():
                row.append('%d-%d mm: %.1f' % (lo, hi, np.median(d[G][s])))
        print('   pulled organ, by distance from its most-moved particle (median moved, mm): ' + '; '.join(row))
    print('   base organ moved: median %.2f mm, p95 %.1f, max %.1f' % (np.median(d[Lv]), np.percentile(d[Lv], 95), d[Lv].max()))
    if len(edge):
        print('   base organ edge (within 25 mm of the pulled organ) moved: median %.1f mm, p95 %.1f; mean %s' % (np.median(d[edge]), np.percentile(d[edge], 95), comp(D[edge].mean(0))))
        row = []
        for lo, hi in ((0, 10), (10, 25), (25, 50), (50, 80), (80, 120), (120, 400)):
            s = (dl >= lo) & (dl < hi)
            if s.any():
                row.append('%d-%d: %.1f' % (lo, hi, np.median(d[Lv][s])))
        print('   base organ, by distance from the pulled organ (median moved, mm): ' + '; '.join(row))
    g = gap(m, P, O)
    if g:
        print('   gap %s -> static neighbour: median %.1f mm (was %.1f), min %.1f (was %.1f), within 1 mm %d (was %d), inside %s (was %s)' % (
            tname, g[0], g0[0], g[1], g0[1], g[2], g0[2], g[3], g0[3]))
