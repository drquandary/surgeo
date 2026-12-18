"""Can a straight tool reach the pulled organ without going through the organ it lies on? Read only.
For each working port (pivots taken from a snapshot where the tools are in) and each surface point of the pulled organ,
the length of the straight line from the port that lies inside the base organ's particles (tool radius + particle radius).
usage: python -I reach_check.py <snapshot to test> <snapshot with the tools in their ports> [pulled=gall] [base=liver]
"""
import json, os, sys
import numpy as np
from scipy.spatial import cKDTree

S, SP = sys.argv[1], sys.argv[2]
A = sys.argv[3:] + [None, None]
PULLED = (A[0] or 'gall').lower(); BASE = (A[1] or 'liver').lower()
m = json.load(open(os.path.join(S, 'meta.json')))
P = np.fromfile(os.path.join(S, 'particles.f32'), '<f4').reshape(-1, 3).astype(float); O = np.fromfile(os.path.join(S, 'organ.i32'), '<i4')
t = [x for x in m['tissues'] if PULLED in x['name'].lower() or PULLED in x['object'].lower()][0]
T = np.fromfile(os.path.join(S, t['file']), '<f4').reshape(-1, 3).astype(float)
lid = [i for i, n in enumerate(m['organs']) if BASE in n.lower()][0]
base = P[(O == lid) | (O == -1 - lid)]
tree = cKDTree(base)
ax = m['frame_axes']; C = np.array(ax['cranial']); An = np.array(ax['anterior']); L = np.array(ax['left'])
mp = json.load(open(os.path.join(SP, 'meta.json')))
ports = {}
for tl in mp['tools']:
    if tl.get('port') and tl.get('pivot'):
        ports[tl['port']] = (np.array(tl['pivot']), tl.get('shaft_radius') or 0.0025)
print('test state: %s (t=%.1f s); %d surface points of %s; %d particles of %s' % (os.path.basename(S), m['time'], len(T), t['object'], len(base), m['organs'][lid]))
# the organ's long axis (first principal direction of its surface points), to say where along it a point lies
c0 = T.mean(0); u = np.linalg.svd(T - c0, full_matrices=False)[2][0]
s_along = (T - c0) @ u; s_along = (s_along - s_along.min()) / (s_along.max() - s_along.min())
idx = np.arange(0, len(T), max(1, len(T) // 1500))
for name, (piv, rad) in sorted(ports.items()):
    R = rad + 0.001
    blocked = np.empty(len(idx)); first = np.empty(len(idx))
    for k, i in enumerate(idx):
        d = T[i] - piv; ln = np.linalg.norm(d); d /= ln
        n = int(ln / 0.001)
        s = np.arange(n) * 0.001
        pts = piv + s[:, None] * d
        hit = tree.query(pts, distance_upper_bound=R)[0] < np.inf
        hit &= s < ln - 0.004          # the last 4 mm are the target's own bed
        blocked[k] = hit.sum()
        first[k] = ln * 1000 - s[hit][0] * 1000 if hit.any() else 0
    free = blocked == 0
    print('\nport "%s" (tool radius %.1f mm): %d of %d sampled points reached with no base-organ tissue on the line (%.0f %%)' % (name, rad * 1000, free.sum(), len(idx), 100 * free.mean()))
    print('   tissue on the line, mm: least %.0f, median %.0f, most %.0f' % (blocked.min(), np.median(blocked), blocked.max()))
    for lo, hi in ((0, .2), (.2, .4), (.4, .6), (.6, .8), (.8, 1.01)):
        s = (s_along[idx] >= lo) & (s_along[idx] < hi)
        if s.any():
            print('   along the organ %.1f-%.1f: reached clear %3.0f %%, tissue on the line median %4.0f mm, first met %3.0f mm before the point' % (lo, min(hi, 1), 100 * free[s].mean(), np.median(blocked[s]), np.median(first[s])))
    k7 = [(7474, 'vertex 7474'), (6034, 'vertex 6034')]
    for v, lab in k7:
        if v < len(T):
            d = T[v] - piv; ln = np.linalg.norm(d); d /= ln; s = np.arange(int(ln / 0.001)) * 0.001
            hit = (tree.query(piv + s[:, None] * d, distance_upper_bound=R)[0] < np.inf) & (s < ln - 0.004)
            print('   %s: %d mm of tissue on the straight line (at %.2f along the organ)' % (lab, hit.sum(), s_along[v]))
