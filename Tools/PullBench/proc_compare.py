"""Full procedure runs side by side: how far each worked-on organ and the organ under it moved, a step at a time.
Read only, CPU only.  python -I proc_compare.py <run> [<run> ...] [pulled=gall] [base=liver]
A run is a tag under D:/SurgeoArchive/regress or a path to a run folder. Displacement is measured against the run's
own first snapshot. Organ names are matched as lower-case parts of the snapshot's names; none is built into the logic."""
import json, os, sys
import numpy as np
from scipy.spatial import cKDTree

runs = [a for a in sys.argv[1:] if '=' not in a]
opt = dict(a.split('=', 1) for a in sys.argv[1:] if '=' in a)
PULLED = opt.get('pulled', 'gall').lower(); BASE = opt.get('base', 'liver').lower()


def load(d):
    m = json.load(open(os.path.join(d, 'meta.json')))
    return m, np.fromfile(os.path.join(d, 'particles.f32'), '<f4').reshape(-1, 3).astype(np.float64), np.fromfile(os.path.join(d, 'organ.i32'), '<i4')


def oid(m, part):
    for i, n in enumerate(m['organs']):
        if part in n.lower():
            return i
    return None


for r in runs:
    S = r if os.path.isdir(r) else 'D:/SurgeoArchive/regress/' + r
    S = os.path.join(S, 'snap') if os.path.isdir(os.path.join(S, 'snap')) else S
    snaps = sorted(n for n in os.listdir(S) if n[:2].isdigit() and os.path.isfile(os.path.join(S, n, 'meta.json')))
    metas = {n: json.load(open(os.path.join(S, n, 'meta.json'))) for n in snaps}
    snaps.sort(key=lambda n: metas[n]['time'])
    m0, P0, O0 = load(os.path.join(S, snaps[0]))
    g = oid(m0, PULLED); b = oid(m0, BASE)
    org = np.where(O0 < 0, -1 - O0, O0)
    G = np.where(org == g)[0]; B = np.where((org == b) & (O0 >= 0))[0]
    near = B[cKDTree(P0[G]).query(P0[B])[0] < 0.010]           # the base organ's free particles within 10 mm of the pulled organ
    on = G[cKDTree(P0[B]).query(P0[G])[0] < 0.003]             # the pulled organ's particles lying on the base organ
    pairs = np.array(sorted(cKDTree(P0[G]).query_pairs(metas[snaps[0]].get('spacing', 0.002) * 1.05)))
    rest = np.linalg.norm(P0[G][pairs[:, 0]] - P0[G][pairs[:, 1]], axis=1) if len(pairs) else np.zeros(0)
    print('== %s  (%s %d particles, %d on the %s; %s free %d, %d within 10 mm)' % (os.path.basename(os.path.dirname(S)) if S.endswith('snap') else r, m0['organs'][g], len(G), len(on), BASE, m0['organs'][b], len(B), len(near)))
    for n in snaps[1:]:
        if '_grasp_' in n: continue
        m, P, O = load(os.path.join(S, n))
        if len(P) != len(P0): print('   %-40s particle count changed (%d)' % (n[:40], len(P))); continue
        d = np.linalg.norm(P - P0, axis=1)
        st = ''
        if len(pairs):
            now = np.linalg.norm(P[G][pairs[:, 0]] - P[G][pairs[:, 1]], axis=1) / np.maximum(rest, 1e-9)
            st = '; pairs over 3x %d (most %.1fx)' % (int((now > 3).sum()), now.max())
        print('   %-40s pulled: median %5.1f, p95 %5.1f mm; its part on the %s %5.1f; %s within 10 mm: median %5.1f, p95 %5.1f; all of it p95 %4.1f%s' % (
            n[:40], np.median(d[G]) * 1e3, np.percentile(d[G], 95) * 1e3, BASE, (np.median(d[on]) * 1e3 if len(on) else 0), BASE,
            (np.median(d[near]) * 1e3 if len(near) else 0), (np.percentile(d[near], 95) * 1e3 if len(near) else 0), np.percentile(d[B], 95) * 1e3, st))
