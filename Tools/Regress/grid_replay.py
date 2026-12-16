"""Replay archived particle positions against conservative lower bounds on grid coverage."""

import json
import sys
from pathlib import Path
import numpy as np

sys.path.insert(0, str(Path(__file__).resolve().parent))
import authored_check as ac


def main():
    root = Path(sys.argv[1])
    case = Path(__file__).resolve().parents[1] / "Harness/cases/cholecystectomy"
    man, flags = ac.manifest_flags(str(case / "frozen_N7.json"))
    scene = ac.load_scene(man["project"], man["scene"], ["liver_lift"], flags)
    rest = np.concatenate([o["V"] for o in scene["tissues"].values()])
    lo, hi = rest.min(0) - 0.09, rest.max(0) + 0.09
    first = next(root.glob("06_*_start/meta.json"))
    meta = json.loads(first.read_text())
    b = [
        np.fromfile(root / s["file"], "<f4").reshape(-1, 3)
        for s in meta["statics"]
        if s["name"] in meta["organs"]
    ]
    for s in scene["statics"]:
        if s["name"] in meta["organs"]:
            b.extend([s["V"], s["V0"]])
    a = np.concatenate(b)
    left, right = np.minimum(lo, a.min(0)) - 0.02, np.maximum(hi, a.max(0)) + 0.02
    worst = 0

    def outside(x, lower, upper):
        return int(((x < lower) | (x > upper)).any(1).sum())

    for f in sorted(root.glob("*/particles.f32")):
        x = np.fromfile(f, "<f4").reshape(-1, 3)
        if not len(x) or not np.isfinite(x).all():
            raise ValueError(f)
        miss = outside(x, left, right)
        print(f.parent.name, len(x), outside(x, lo, hi), miss)
        if miss:
            ids = np.flatnonzero(((x < left) | (x > right)).any(1))
            print("  first outside particle IDs", ids[:8].tolist())
        worst = max(worst, miss)
    print("new lower bound mm", np.ceil((right - left) * 1000), "worst outside", worst)
    return int(worst > 0)


if __name__ == "__main__":
    sys.exit(main())
