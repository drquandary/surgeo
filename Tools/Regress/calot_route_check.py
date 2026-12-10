#!/usr/bin/env python3
"""Offline model of -surgeo-data-route (FullBodySurgerySceneBuilder.LapDataRoute.cs) on a data case, and checks of what it makes.

    python Tools/Regress/calot_route_check.py [--case cholecystectomy] [--patient s1233] [--project DIR] [--png OUT.png] [--old]

Reads the case's case.json (its organ's ClearStaticsMm, its tubes' RouteRoot / RouteAround / RouteClearMm / RouteMinMm / RouteNeckMm),
the organ and part meshes of the built project (Generated/Patients/P/Meshes, else Generated/BodyParts3D/Meshes; an atlas id the patient's
catalog replaced by a CT organ resolves to the CT part of its look, as the builder's StandInFor), the static vessels and ducts named in the
built scene, and re-does the builder's two steps with numpy and open3d:
  (1) the static vessels and ducts (Artery, Vein, Bile looks) in the organ or within ClearStaticsMm of it pushed out to that far, the push
      spread over each part (the largest within 3 mm, fading to none at 9 mm), 3 rounds;
  (2) each routed tube: the end and root candidates, the pair search (150 ends, 40 roots each, cost length + 20 x the length not clear), the
      200 rounds of relaxing, as the C# does (its signed distance by nearest triangle and winding; here open3d's exact one).
Then it measures: each tube's rod (swept as the builder sweeps it, its end 2.5 mm on into the organ) inside the organ, the liver and the
statics; the Calot sheet's grid (the builder's stations: the band of the Of tube's rod nearest its far part, Viterbi picks) inside the organ.
--old: the same measures on the built scene's World/*.asset (what the last scene build made), for comparison.
Exit 0; 1 when a routed tube lies in the organ before 0.85 of its length, the sheet in it more than 5 mm from its tube's end, or a moved static is still in it.
"""
import argparse
import csv
import json
import os
import re
import sys

import numpy as np

HERE = os.path.dirname(os.path.abspath(__file__))
sys.path.insert(0, HERE)
from world_build_check import load_mesh  # noqa: E402

try:
    import open3d as o3d
except ImportError:  # pragma: no cover
    print("needs open3d (pip install open3d)")
    sys.exit(2)

FLAT, FALL, STEP, RAMP, ROUNDS, ENDS, ROOTS = 0.003, 0.006, 0.001, 0.004, 200, 150, 40
SMOOTH, PUSH = 0.3, 0.0005


class Mesh:
    def __init__(s, V, T, name=""):
        s.V = np.asarray(V, np.float64)
        s.T = np.asarray(T, np.int64)
        s.name = name
        s.sc = o3d.t.geometry.RaycastingScene()
        s.sc.add_triangles(o3d.core.Tensor(s.V.astype(np.float32)), o3d.core.Tensor(s.T.astype(np.uint32)))
        a, b, c = s.V[s.T[:, 0]], s.V[s.T[:, 1]], s.V[s.T[:, 2]]
        s.facing = 1.0 if np.einsum("ij,ij->i", a, np.cross(b, c)).sum() >= 0 else -1.0

    def sd(s, P):  # + inside
        P = o3d.core.Tensor(np.asarray(P, np.float32).reshape(-1, 3))
        return -s.sc.compute_signed_distance(P).numpy().astype(np.float64)

    def closest(s, P):
        r = s.sc.compute_closest_points(o3d.core.Tensor(np.asarray(P, np.float32).reshape(-1, 3)))
        return r["points"].numpy().astype(np.float64)

    def vertex_normals(s):
        f = np.cross(s.V[s.T[:, 1]] - s.V[s.T[:, 0]], s.V[s.T[:, 2]] - s.V[s.T[:, 0]])
        n = np.zeros_like(s.V)
        for k in range(3):
            np.add.at(n, s.T[:, k], f)
        L = np.linalg.norm(n, axis=1)
        out = np.tile([0.0, 1.0, 0.0], (len(n), 1))
        ok = L > 1e-20
        out[ok] = n[ok] * (s.facing / L[ok])[:, None]
        return out


class Keep:
    """A keep-out: clearance = signed distance outside less extra (the tube's radius plus its own clearance less the tube's)."""

    def __init__(s, mesh, extra, ask_mm):
        s.m, s.extra, s.ask = mesh, extra, ask_mm

    def clear(s, P):
        return -s.m.sd(P) - s.extra

    def away(s, p):
        q = s.m.closest(p[None])[0]
        v = p - q
        L = np.linalg.norm(v)
        if L < 1e-9:
            return np.zeros(3)
        return v / L * (-1.0 if s.m.sd(p[None])[0] > 0 else 1.0)


def main_axis(D):
    # the builder's MainAxis: 60 rounds of power iteration on the scatter, from (0.577, 0.577, 0.577)
    S = D.T @ D
    a = np.array([0.577, 0.577, 0.577])
    for _ in range(60):
        a = S @ a
        a /= np.linalg.norm(a)
    return a


def push_statics(organ, statics, clear):
    lo = organ.V.min(0) - (clear + FLAT + FALL)
    hi = organ.V.max(0) + (clear + FLAT + FALL)
    out = {}
    from scipy.spatial import cKDTree
    for name, m in statics.items():
        V = m.V.copy()
        if not np.any(np.all((V >= lo) & (V <= hi), axis=1)):
            continue
        s0 = organ.sd(V)
        for _ in range(3):
            inbox = np.all((V >= lo) & (V <= hi), axis=1)
            s = organ.sd(V)
            need = inbox & (s > -clear + 1e-5)
            if not need.any():
                break
            src = np.where(need)[0]
            q = organ.closest(V[src])
            off = V[src] - q
            L = np.linalg.norm(off, axis=1)
            dirn = off / np.maximum(L, 1e-9)[:, None]
            dirn[s[src] > 0] *= -1
            mag = s[src] + clear
            u = dirn * mag[:, None]
            best = np.zeros(len(V))
            U = np.zeros_like(V)
            tree = cKDTree(V)
            for a, nb in enumerate(tree.query_ball_point(V[src], FLAT + FALL)):
                nb = np.asarray(nb, int)
                if len(nb) == 0:
                    continue
                rr = np.linalg.norm(V[nb] - V[src[a]], axis=1)
                fade = np.clip(1 - (rr - FLAT) / FALL, 0, 1)
                w = mag[a] * fade
                up = w > best[nb]
                best[nb[up]] = w[up]
                U[nb[up]] = u[a] * fade[up, None]
            V += U
        s1 = organ.sd(V)
        moved = np.linalg.norm(V - m.V, axis=1) > 1e-6
        if moved.any():
            print("  static %s: %d in the organ (deepest %.1f mm), %d within %.1f mm -> %d in it, %d within it; %d of %d vertices moved, up to %.1f mm"
                  % (name, (s0 > 0).sum(), max(0, s0.max()) * 1000, (s0 > -clear + 1e-5).sum(), clear * 1000, (s1 > 0).sum(), (s1 > -clear + 1e-4).sum(),
                     moved.sum(), len(V), np.linalg.norm(V - m.V, axis=1).max() * 1000))
            out[name] = Mesh(V, m.T, m.name)
    return out


def leg(a, b):
    n = max(2, int(np.ceil(np.linalg.norm(b - a) / STEP)))
    return a + (b - a) * np.linspace(0, 1, n + 1)[:, None]


def route(name, organ, root, around, r, clear_mm, min_mm, neck_mm):
    clear = clear_mm / 1000
    need = r + clear
    keeps = [Keep(root, r, clear_mm), Keep(organ, r, clear_mm)] + [Keep(m, r + (cm - clear_mm) / 1000, cm) for m, cm in around]
    V = organ.V
    mean = V.mean(0)
    ax = main_axis(V - mean)
    t = (V - mean) @ ax
    rootmid = root.V.mean(0)
    low = abs((V[t.argmin()] - rootmid) @ ax) <= abs((V[t.argmax()] - rootmid) @ ax)
    tip = V[t.argmin()] if low else V[t.argmax()]
    sel = np.where(t < t.min() + neck_mm / 1000)[0] if low else np.where(t > t.max() - neck_mm / 1000)[0]
    on = organ.vertex_normals()
    EA = V[sel] + on[sel] * (need + 0.0005)
    ok = np.all([k.clear(EA) >= clear for i, k in enumerate(keeps) if i != 1], axis=0)
    E, EA = V[sel][ok], EA[ok]
    rn = root.vertex_normals()
    RA = root.V + rn * (r + 0.0005)
    okr = np.all([k.clear(RA) >= clear for k in keeps[1:]], axis=0)
    R, RA = root.V[okr], RA[okr]
    print("  %s: %d end candidates within %.0f mm of the neck (of %d), %d root candidates (of %d)" % (name, len(E), neck_mm, len(sel), len(R), len(root.V)))
    if len(E) == 0 or len(R) == 0:
        return None

    def blocked(a, b):
        n = max(2, int(np.ceil(np.linalg.norm(b - a) / STEP)))
        S = a + (b - a) * (np.arange(1, n) / n)[:, None]
        bad = np.zeros(len(S), bool)
        for k in keeps[1:]:
            bad |= k.clear(S) < clear
        return bad.sum() * np.linalg.norm(b - a) / n

    best = None
    for j in range(0, len(E), max(1, len(E) // ENDS)):
        L = np.linalg.norm(RA - EA[j], axis=1)
        cand = np.where(L >= min_mm / 1000)[0]
        for i in cand[np.argsort(L[cand], kind="stable")][:ROOTS]:
            if best is not None and L[i] >= best[0]:
                break
            b = blocked(RA[i], EA[j])
            cost = L[i] + 20 * b
            if best is None or cost < best[0]:
                best = (cost, i, j, b)
    if best is None:
        return None
    _, i, j, b = best
    R0, E0 = R[i], E[j]
    P = np.vstack([R0, leg(RA[i], EA[j]), E0])
    for _ in range(ROUNDS):
        for p in range(1, len(P) - 1):
            P[p] = P[p] + SMOOTH * (0.5 * (P[p - 1] + P[p + 1]) - P[p])
            worst, wk = 0.0, -1
            for k, kp in enumerate(keeps):
                ask = clear
                if k == 0:
                    ask *= np.clip((np.linalg.norm(P[p] - R0) - r) / RAMP, 0, 1)
                if k == 1:
                    ask *= np.clip((np.linalg.norm(P[p] - E0) - r) / RAMP, 0, 1)
                d = ask + 0.0002 - kp.clear(P[p][None])[0]
                if d > worst:
                    worst, wk = d, k
            if wk >= 0:
                P[p] = P[p] + keeps[wk].away(P[p]) * min(PUSH, worst)
        s = np.concatenate([[0], np.cumsum(np.linalg.norm(np.diff(P, axis=0), axis=1))])
        ss = np.linspace(0, s[-1], len(P))
        P = np.stack([np.interp(ss, s, P[:, k]) for k in range(3)], 1)
    far = (np.linalg.norm(P - R0, axis=1) > RAMP + r) & (np.linalg.norm(P - E0, axis=1) > RAMP + r)
    gaps = ["%s %.1f (asked %.1f)" % (kp.m.name, (kp.clear(P[far]).min() + kp.extra - r) * 1000, kp.ask) for kp in keeps]
    ang = [np.degrees(np.arccos(np.clip(np.dot(P[k] - P[k - 1], P[k + 1] - P[k]) / np.linalg.norm(P[k] - P[k - 1]) / np.linalg.norm(P[k + 1] - P[k]), -1, 1))) for k in range(1, len(P) - 1)]
    print("    root %s, end %s (%.1f mm from the neck's tip); straight %.1f mm (%.1f not clear), laid %.1f mm in %d points, largest turn %.0f deg"
          % (np.round(R0 * 1000, 1), np.round(E0 * 1000, 1), abs((E0 - tip) @ ax) * 1000, np.linalg.norm(RA[i] - EA[j]) * 1000, b * 1000,
             np.linalg.norm(np.diff(P, axis=0), axis=1).sum() * 1000, len(P), max(ang)))
    print("    least gap (surface to surface, mm) past %.1f mm of either end: %s" % ((RAMP + r) * 1000, ", ".join(gaps)))
    return P


def sweep(line, r, step=0.0009):
    out = []
    for i in range(len(line)):
        a = line[min(len(line) - 1, i + 1)] - line[max(0, i - 1)]
        a /= np.linalg.norm(a)
        u = np.cross(a, [0, 1, 0] if abs(a[1]) < 0.9 else [1, 0, 0])
        u /= np.linalg.norm(u)
        v = np.cross(a, u)
        n = max(6, int(2 * np.pi * r / step))
        for k in range(n):
            th = 2 * np.pi * k / n
            out.append(line[i] + r * (np.cos(th) * u + np.sin(th) * v))
    return np.array(out)


def into(line, organ, into_m=0.002):
    """The builder's end: on along the last segment to the organ, then 2 mm in (BuildTubeClean's WorldInto)."""
    d = line[-1] - line[-2]
    d /= np.linalg.norm(d)
    for k in range(31):
        if organ.sd((line[-1] + d * k * 0.0005)[None])[0] > 0:
            return np.vstack([line, line[-1] + d * (k * 0.0005 + into_m)])
    return line


def sheet_grid(rod, far, band_mm, rows=9):
    """The builder's sheet stations (SheetStationsClean: band, main axis, Viterbi picks) and a flat grid with a 2 mm arch, rows across."""
    from scipy.spatial import cKDTree
    gap, other = cKDTree(far.V).query(rod)
    band = np.where(gap <= gap.min() + band_mm / 1000)[0]
    A = rod[band]
    mean = A.mean(0)
    axis = main_axis(A - mean)
    tt = (A - mean) @ axis
    t0, t1 = tt.min(), tt.max()
    along = int(np.clip(round((t1 - t0) / 0.003), 4, 48))
    step = (t1 - t0) / along
    cand = []
    for k in range(along + 1):
        c = band[np.abs(tt - (t0 + step * k)) <= step]
        cand.append(c if len(c) else band[[np.argmin(np.abs(tt - (t0 + step * k)))]])
    cost = [(gap[cand[0]] * 1000) ** 2]
    back = [None]
    for k in range(1, along + 1):
        dv = (rod[cand[k]][:, None, :] - rod[cand[k - 1]][None, :, :]) * 1000
        al = dv @ axis
        lat = np.maximum(0, (dv ** 2).sum(-1) - al ** 2)
        tot = cost[-1][None, :] + lat
        back.append(tot.argmin(1))
        cost.append(tot.min(1) + (gap[cand[k]] * 1000) ** 2)
    pick = int(np.argmin(cost[-1]))
    near, farp = [], []
    for k in range(along, -1, -1):
        i = cand[k][pick]
        near.append(rod[i])
        farp.append(far.V[other[i]])
        if k > 0:
            pick = back[k][pick]
    near, farp = np.array(near[::-1]), np.array(farp[::-1])
    G = np.array([near[k] * (1 - u) + farp[k] * u + np.array([0, 0, -1.0]) * min(0.002, 0.5 * np.linalg.norm(farp[k] - near[k])) * np.sin(np.pi * u)
                  for k in range(len(near)) for u in np.linspace(0, 1, rows)])
    return G, near, farp


def main():
    ap = argparse.ArgumentParser()
    ap.add_argument("--case", default="cholecystectomy")
    ap.add_argument("--patient", default="s1233")
    ap.add_argument("--project", default=os.environ.get("SURGEO_WORLD_PROJECT", "D:/SurgeoWork/Surgeo-world"))
    ap.add_argument("--png", default="")
    ap.add_argument("--save", default="", help="folder to write the routed lines and moved statics (npz) to")
    ap.add_argument("--old", action="store_true")
    a = ap.parse_args()
    gen = os.path.join(a.project, "Assets", "Surgeo", "Generated")
    case_dir = os.path.join(os.path.dirname(HERE), "Harness", "cases", a.case)
    case = json.load(open(os.path.join(case_dir, "case.json"), encoding="utf-8"))
    rows = {r["id"]: r for r in csv.DictReader(open(os.path.join(gen, "BodyParts3D", "BodyPartCatalog.tsv"), encoding="utf-8"), delimiter="\t")}
    pmesh = os.path.join(gen, "Patients", a.patient, "Meshes")
    ct = {f[3:-6].lower(): f for f in os.listdir(pmesh) if f.startswith("CT_") and f.endswith(".asset")} if os.path.isdir(pmesh) else {}

    def part(pid):
        p = os.path.join(pmesh, pid + ".asset")
        if os.path.exists(p):
            V, T = load_mesh(p)
            return Mesh(V, T, pid)
        look = (rows.get(pid) or {}).get("look", "").lower()
        if look in ct:      # a CT organ of several atlas parts (the builder's StandInFor by the rule's look)
            V, T = load_mesh(os.path.join(pmesh, ct[look]))
            return Mesh(V, T, "CT_" + look + " (for " + pid + ")")
        V, T = load_mesh(os.path.join(gen, "BodyParts3D", "Meshes", pid + ".asset"))
        return Mesh(V, T, pid)

    built = {}
    structs = case["Structures"]
    organ_spec = next(s for s in structs if s.get("Builder") == "organ")
    organ = part(organ_spec["Parts"][0])
    organ.name = organ_spec["Name"]
    built[organ_spec["Name"]] = organ
    scene = os.path.join(a.project, "Assets", "Surgeo", "Scenes", "FullBodyLapData_%s_CT_%s.unity" % (a.case, a.patient))
    names = sorted(set(re.findall(r"m_Name: (FJ\d+M?) ", open(scene, encoding="utf-8").read()))) if os.path.exists(scene) else []
    statics = {}
    for pid in names:
        r = rows.get(pid)
        if r is None or r["look"] not in ("Artery", "Vein", "Bile"):
            continue
        lo = np.array([float(r["min_x_mm"]), float(r["min_z_mm"]), float(r["min_y_mm"])]) / 1000
        hi = np.array([float(r["max_x_mm"]), float(r["max_z_mm"]), float(r["max_y_mm"])]) / 1000
        if np.any(hi < organ.V.min(0) - 0.02) or np.any(lo > organ.V.max(0) + 0.02):
            continue
        statics[pid] = part(pid)
    fails = []
    print("== (1) static vessels and ducts out of %s (ClearStaticsMm %s)" % (organ.name, organ_spec.get("ClearStaticsMm", 0)))
    moved = push_statics(organ, statics, organ_spec.get("ClearStaticsMm", 0) / 1000) if organ_spec.get("ClearStaticsMm", 0) > 0 else {}
    statics.update(moved)
    for pid in moved:
        if (organ.sd(statics[pid].V) > 0).any():
            fails.append("static %s still in %s" % (pid, organ.name))

    def resolve(n):
        return built[n] if n in built else statics[n] if n in statics else part(n)

    print("== (2) tubes")
    lines = {}
    for s in structs:
        if s.get("Builder") != "tube" or not s.get("RouteRoot"):
            continue
        r = s.get("RadiusMm", 1.0) / 1000
        around = []
        for n in s.get("RouteAround", []):
            cm = s.get("RouteClearMm", 1.5)
            if ":" in n:
                n, cm = n.rsplit(":", 1)
                cm = float(cm)
            around.append((resolve(n), cm))
        P = route(s["Name"], resolve(s["EndAt"]), resolve(s["RouteRoot"]), around, r, s.get("RouteClearMm", 1.5), s.get("RouteMinMm", 20), s.get("RouteNeckMm", 12))
        if P is None:
            fails.append("tube %s: no route" % s["Name"])
            continue
        P = into(P, resolve(s["EndAt"]))
        rod = sweep(P, r)
        lines[s["Name"]] = P
        tri = []
        n = max(6, int(2 * np.pi * r / 0.0009))
        for i in range(len(P) - 1):
            for k in range(n):
                a0, a1, b0, b1 = i * n + k, i * n + (k + 1) % n, (i + 1) * n + k, (i + 1) * n + (k + 1) % n
                tri += [(a0, b0, a1), (a1, b0, b1)]
        built[s["Name"]] = Mesh(rod, np.array(tri), s["Name"])
        org = resolve(s["EndAt"])
        arc = np.concatenate([[0], np.cumsum(np.linalg.norm(np.diff(P, axis=0), axis=1))])
        share = arc / arc[-1]
        ins = np.where(org.sd(P) > 0)[0]
        print("    rod: %d vertices, %d in %s (its centre line in it from share %s on, its end on into it), %d in the liver"
              % (len(rod), (org.sd(rod) > 0).sum(), s["EndAt"], ("%.2f" % share[ins].min()) if len(ins) else "-", (part("FJ2821").sd(rod) > 0).sum() if "FJ2821" in rows else -1))
        if len(ins) and share[ins].min() < 0.85:
            fails.append("tube %s in %s from share %.2f" % (s["Name"], s["EndAt"], share[ins].min()))
    print("== (3) sheets")
    for s in structs:
        if s.get("Builder") != "sheet" or s.get("Of") not in built:
            continue
        G, near, farp = sheet_grid(built[s["Of"]].V, resolve(s["Parts"][0]), s.get("BandMm", 12))
        d = organ.sd(G) * 1000
        print("  %s: %d stations, gaps %.1f to %.1f mm; grid %d points: in %s %d, closest %.1f mm (the slab's faces 1.25 mm off it); within 1.5 mm of each tube: %s"
              % (s["Name"], len(near), np.linalg.norm(near - farp, axis=1).min() * 1000, np.linalg.norm(near - farp, axis=1).max() * 1000, len(G), organ.name, (d > 0).sum(), -d.max(),
                 ", ".join("%s %d" % (n, (-built[n].sd(G) < 0.0015).sum()) for n in lines)))
        # the tube it is of runs into the organ at its end (by design): the grid there may touch it; elsewhere it must not
        endp = lines[s["Of"]][-1] if s["Of"] in lines else None
        bad = (d > 0) if endp is None else (d > 0) & (np.linalg.norm(G - endp, axis=1) > 0.005)
        if (d > 0).any():
            print("    in %s: %d grid points, %d of them more than 5 mm from %s's end (deepest %.1f mm)" % (organ.name, (d > 0).sum(), bad.sum(), s["Of"], d.max()))
        if bad.any():
            fails.append("sheet %s in %s" % (s["Name"], organ.name))
    if a.old:
        print("== the last scene build's World assets")
        w = os.path.join(gen, "FullBodyLapData_%s_CT_%s" % (a.case, a.patient), "World")
        for f in sorted(os.listdir(w)):
            if f.endswith(".asset") and not f.startswith("Gall"):
                V, T = load_mesh(os.path.join(w, f))
                print("  %s: %d of %d vertices in %s" % (f, (organ.sd(V) > 0).sum(), len(V), organ.name))
    if a.save:
        os.makedirs(a.save, exist_ok=True)
        np.savez(os.path.join(a.save, "routed.npz"), **{k: v for k, v in lines.items()}, **{"static_" + k: v.V for k, v in moved.items()})
    if a.png:
        import matplotlib
        matplotlib.use("Agg")
        import matplotlib.pyplot as plt
        fig, axs = plt.subplots(1, 3, figsize=(21, 7))
        lo = organ.V.min(0) - 0.03
        hi = organ.V.max(0) + 0.03
        for ax_, (i, j, title) in zip(axs, [(0, 1, "front: x (patient's left) right, y (cranial) up"), (2, 1, "side: z (posterior) right, y up"), (0, 2, "top: x right, z (posterior) up")]):
            ax_.scatter(organ.V[:, i] * 1000, organ.V[:, j] * 1000, s=0.3, c="#3a3", alpha=0.3)
            for k, m in statics.items():
                S = m.V[np.all((m.V > lo) & (m.V < hi), 1)]
                ax_.scatter(S[:, i] * 1000, S[:, j] * 1000, s=0.4, alpha=0.4, label=k if k in moved else None)
            for n, P in lines.items():
                ax_.plot(P[:, i] * 1000, P[:, j] * 1000, "-", lw=3, label=n)
            ax_.set_title(title)
            ax_.set_aspect("equal")
            ax_.grid(alpha=0.3)
        axs[0].legend(fontsize=7, loc="upper right")
        plt.tight_layout()
        plt.savefig(a.png, dpi=70)
        print("picture: " + a.png)
    print("FAIL: " + "; ".join(fails) if fails else "ok")
    return 1 if fails else 0


if __name__ == "__main__":
    sys.exit(main())
