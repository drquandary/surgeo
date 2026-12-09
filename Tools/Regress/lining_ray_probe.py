#!/usr/bin/env python3
"""Where the lining's shapes lie in front of the scope at a step still (offline, no Unity).

Reads the scene's lining mesh assets (Unity YAML .asset meshes) and the step's camera pose from the player log
("Lap surgeon finished '...' (NN_name); view from (...) along (...) up (...)"), casts rays in a 30 degree cone from the
lens and prints, for each shape, how many rays meet it nearer than --near mm and the median first hit.

Shapes (generated folder of the scene): built = PeritonealLining (gas 1, moves done), flat = PeritonealLining_Flat
(before the gas), and with -surgeo-data-moves-embed 1: cur = LiningBeforeMoves/PeritonealLining_BeforeMoves (gas 1, before
the moves), pflat = LiningBeforeMoves/PeritonealLining_Flat_BeforeMoves (before the gas and the moves).

Example (run N3, the survey):
  python Tools/Regress/lining_ray_probe.py --gen D:/SurgeoWork/Surgeo-world/Assets/Surgeo/Generated/FullBodyLapData_cholecystectomy_CT_s1233
      --log D:/SurgeoArchive/regress/rootN3/lprobe_data_cholecystectomy@s1233.log --shot 04_ --near 35
"""
import argparse, os, re
import numpy as np


def load_mesh(path):
    txt = open(path, encoding="utf-8").read()
    vc = int(re.search(r"m_VertexData:\s*\n\s*serializedVersion: \d+\s*\n\s*m_VertexCount: (\d+)", txt).group(1))
    ch = re.search(r"m_Channels:\n((?:\s+- stream:.*\n(?:\s+\w+: .*\n){3})+)", txt).group(1)
    chans = [tuple(map(int, c)) for c in re.findall(r"stream: (\d+)\s*\n\s*offset: (\d+)\s*\n\s*format: (\d+)\s*\n\s*dimension: (\d+)", ch)]
    raw = bytes.fromhex(re.search(r"_typelessdata: ([0-9a-f]+)", txt).group(1))
    size = {0: 4, 1: 2, 2: 1, 3: 1, 4: 2, 5: 2, 6: 1, 7: 1, 8: 2, 9: 2, 10: 4, 11: 4}
    streams = {}
    for i, (s, o, f, d) in enumerate(chans):
        if d & 0xF:
            streams.setdefault(s, []).append((i, o, f, d & 0xF))
    off, pos = 0, None
    for s in sorted(streams):
        stride = max(o + size[f] * d for (_, o, f, d) in streams[s])
        for (i, o, f, d) in streams[s]:
            if i == 0 and f == 0:
                rows = np.frombuffer(raw, dtype=np.uint8, count=stride * vc, offset=off).reshape(vc, stride)
                pos = rows[:, o:o + 12].copy().view(np.float32).reshape(vc, 3)
        off = (off + stride * vc + 15) // 16 * 16
    fmt = int(re.search(r"m_IndexFormat: (\d+)", txt).group(1))
    idx = np.frombuffer(bytes.fromhex(re.search(r"m_IndexBuffer: ([0-9a-f]+)", txt).group(1)), dtype=np.uint32 if fmt == 1 else np.uint16)
    return pos.astype(np.float64), idx.astype(np.int64).reshape(-1, 3)


def first_hit(P, T, o, d):
    A, B, C = P[T[:, 0]], P[T[:, 1]], P[T[:, 2]]
    e1, e2 = B - A, C - A
    h = np.cross(d, e2)
    a = (e1 * h).sum(1)
    ok = np.abs(a) > 1e-14
    f = np.where(ok, 1.0 / np.where(ok, a, 1.0), 0.0)
    s = o - A
    u = f * (s * h).sum(1)
    q = np.cross(s, e1)
    v = f * (q @ d)
    t = f * (e2 * q).sum(1)
    m = ok & (u >= 0) & (v >= 0) & (u + v <= 1) & (t > 0)
    return t[m].min() if m.any() else np.inf


def main():
    ap = argparse.ArgumentParser()
    ap.add_argument("--gen", required=True, help="the scene's Generated folder")
    ap.add_argument("--log", required=True, help="player log (lprobe_*.log)")
    ap.add_argument("--shot", required=True, help="step still prefix, e.g. 04_")
    ap.add_argument("--near", type=float, default=35.0, help="mm")
    ap.add_argument("--rays", type=int, default=400)
    a = ap.parse_args()
    log = open(a.log, encoding="utf-8", errors="ignore").read()
    m = re.search(r"\(" + re.escape(a.shot) + r"[^)]*\); view from \(([^)]*)\) along \(([^)]*)\) up \(([^)]*)\)", log)
    if not m:
        raise SystemExit("no camera pose for " + a.shot + " in the log")
    L, d0, up = [np.array([float(x) for x in g.split(",")]) for g in m.groups()]
    d0 /= np.linalg.norm(d0)
    up -= d0 * (up @ d0)
    up /= np.linalg.norm(up)
    rt = np.cross(d0, up)
    print("lens", L, "view", np.round(d0, 3))
    rng = np.random.default_rng(1)
    dirs = []
    for _ in range(a.rays):
        t, b = rng.uniform(0, np.radians(30)), rng.uniform(0, 2 * np.pi)
        dirs.append(np.cos(t) * d0 + np.sin(t) * (np.cos(b) * up + np.sin(b) * rt))
    shapes = [("built", "PeritonealLining.asset"), ("flat", "PeritonealLining_Flat.asset"),
              ("cur", "LiningBeforeMoves/PeritonealLining_BeforeMoves.asset"), ("pflat", "LiningBeforeMoves/PeritonealLining_Flat_BeforeMoves.asset")]
    for name, rel in shapes:
        p = os.path.join(a.gen, rel)
        if not os.path.exists(p):
            continue
        P, T = load_mesh(p)
        hits = np.array([first_hit(P, T, L, d) for d in dirs]) * 1000.0
        print("%-6s rays nearer than %.0f mm: %3d / %d, median first hit %.1f mm" % (name, a.near, (hits < a.near).sum(), len(dirs), np.median(hits)))


if __name__ == "__main__":
    main()
