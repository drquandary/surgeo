"""Locate particle drift in the first two step 9 trials, including skipped owners."""

import glob
import json
import os
import sys
import numpy as np


def load(path, meta):
    n = int(meta["particles"])
    names = list(meta["organs"])
    d = os.path.dirname(path)
    p = np.fromfile(os.path.join(d, "particles.f32"), dtype="<f4")
    raw = np.fromfile(os.path.join(d, "organ.i32"), dtype="<i4")
    if p.size != 3 * n or raw.size != n:
        raise ValueError("count mismatch: " + d)
    p = p.reshape(n, 3)
    if not np.isfinite(p).all():
        raise ValueError("non-finite coordinates: " + d)
    owner = np.where(raw >= 0, raw, -raw.astype(np.int64) - 1)
    if np.any(owner >= len(names)):
        raise ValueError("invalid owner: " + d)
    return names, p, raw, owner


def main():
    snaps = {}
    for path in glob.glob(os.path.join(sys.argv[1], "snap", "09_*", "meta.json")):
        with open(path, encoding="utf-8-sig") as f:
            meta = json.load(f)
        phase = meta.get("phase")
        if phase in ("end", "replay_02_end"):
            if phase in snaps:
                raise ValueError("duplicate phase: " + phase)
            snaps[phase] = load(path, meta)
    if set(snaps) != {"end", "replay_02_end"}:
        raise SystemExit("missing end or replay_02_end snapshot")
    names, end, end_raw, end_owner = snaps["end"]
    replay_names, replay, _, _ = snaps["replay_02_end"]
    if names != replay_names or not np.array_equal(end_raw, snaps["replay_02_end"][2]):
        raise SystemExit("organ names or owners differ")
    drift = (
        np.linalg.norm(replay.astype(np.float64) - end.astype(np.float64), axis=1)
        * 1000.0
    )
    for i, name in enumerate(names):
        idx = np.flatnonzero(end_owner == i)
        at = int(idx[np.argmax(drift[idx])]) if idx.size else -1
        maximum = drift[at] if at >= 0 else 0.0
        skipped = np.count_nonzero(end_raw[idx] < 0)
        print(
            f"organ={name} particles={idx.size} skipped={skipped} "
            f"drift_gt_0.1mm={np.count_nonzero(drift[idx] > 0.1)} "
            f"drift_gt_1mm={np.count_nonzero(drift[idx] > 1.0)} "
            f"max_drift_mm={maximum:.6f} max_global_index={at}"
        )


if __name__ == "__main__":
    main()
