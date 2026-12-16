"""Replay logged points against nearby audit triangles. All distances unsigned, mm."""
from collections import defaultdict
import csv
import json
from pathlib import Path
import re
import sys

sys.path.insert(0, str(Path(__file__).resolve().parent))
from peak_mesh_report import parse_lines
from pose_report import positions, ac, np


def measure(root, folder, name, point):
    step, trial, _ = map(int, folder.name.split("_"))
    phase = "start" if trial <= 1 else f"replay_{trial:02}_start"
    meta, = [m for p in root.glob(f"{step:02}_*/meta.json")
             if (m := json.loads(p.read_text(encoding="utf-8-sig")))["phase"] == phase]
    st, = [s for s in meta["statics"] if s["name"] == name]
    key = Path(st["tris"]).stem
    tris = np.fromfile(root / st["tris"], "<i4").reshape(-1, 3)
    if not tris.size or tris.min() < 0 or tris.max() >= st["vertices"]:
        raise ValueError("Invalid topology")
    with (folder / "layers.csv").open(encoding="utf-8-sig") as stream:
        row, = [x for x in csv.DictReader(stream) if x["key"] == key]
    if row["placed"] != "1":
        raise ValueError("No placed layer")
    for kind in ("basis", "placed", "shown"):
        k = kind if kind == "basis" or float(row[kind + "_delta_mm"]) else "basis"
        v = positions(folder / f"{key}_{k}.f32", st["vertices"])
        mesh = ac.Surface(name, v, tris, "static")
        yield mesh.distance(point) * 1000


def nearest(frame, audits):
    return min(audits, key=lambda item: (abs(item[0]-frame), item[0], item[1]))


def replay(run):
    log, = run.glob("lprobe*.log")
    lines = log.read_text(encoding="utf-8", errors="replace").splitlines()
    frames = defaultdict(set)
    for line in lines:
        match = re.search(r"Pose audit frame=(\d+) .*path=(.*)", line)
        if match:
            frames[Path(match[2].replace(chr(92), "/")).name].add(int(match[1]))
    root = run / "snap"
    audits = [(next(iter(frames[f.name])), f) for f in (root/"audit").glob("*_*_*")
              if len(frames[f.name]) == 1]
    if not audits:
        raise ValueError("Missing unambiguous pose audits")
    groups = defaultdict(list)
    rows = parse_lines(lines)["pairs"]
    if not rows:
        raise ValueError("No matched mesh peaks")
    for row in rows:
        recorded, folder = nearest(row["frame"], audits)
        groups[recorded, folder, row["organ"]].append(row)
    for (recorded, folder, name), samples in groups.items():
        points = np.asarray([r["point"] for r in samples], dtype=float)
        layers = list(measure(root, folder, name, points))
        for row, distances in zip(samples, zip(*layers)):
            print(run.name, name, row["check"], row["frame"], folder.name,
                  f"delta={recorded-row['frame']:+d}", "runtime=", row["mesh_unsigned"],
                  "radius=", row["radius"], "guard_clearance=", row["guard_clearance"],
                  "basis/placed/shown=", np.round(distances, 3))


if __name__ == "__main__":
    if not sys.argv[1:]:
        raise SystemExit("Supply regression directories")
    print("Unsigned mm. Different frames cannot establish live clearance.")
    for arg in sys.argv[1:]:
        replay(Path(arg))
