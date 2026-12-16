"""Compare recorded replay trials. A diagnostic match is never a procedure pass."""

import hashlib
import json
from pathlib import Path
import re
import sys
import numpy as np


def state(root, step, trial, phase):
    name = phase if trial == 1 else f"replay_{trial:02d}_{phase}"
    matches = []
    for path in root.glob(f"{step:02d}_*/meta.json"):
        meta = json.loads(path.read_text(encoding="utf-8-sig"))
        if meta["phase"] == name and meta["step"] == step:
            matches.append((path.parent, meta))
    if len(matches) != 1:
        raise ValueError(f"Expected one snapshot for step {step}, phase {name}")
    folder, m = matches[0]
    n = m["particles"]
    if n <= 0 or not m["tissues"] or not m["tools"] or not m["statics"]:
        raise ValueError("Missing simulation state")
    parts = {}

    def array(key, file, dtype, count):
        data = np.fromfile(file, dtype)
        if len(data) != count or not np.isfinite(data).all():
            raise ValueError(f"Invalid {file}")
        parts[key] = hashlib.sha256(data).hexdigest()
        return data

    x = array("particles", folder / "particles.f32", "<f4", n * 3).reshape(-1, 3)
    array("owners", folder / "organ.i32", "<i4", n)
    for i, t in enumerate(m["tissues"]):
        if not t["read"]:
            raise ValueError("Unavailable tissue readback")
        array(f"tissue_{i}", folder / t["file"], "<f4", t["points"] * 3)
    for i, s in enumerate(m["statics"]):
        array(f"static_{i}", root / s["file"], "<f4", s["vertices"] * 3)
        parts[f"triangles_{i}"] = hashlib.sha256(
            (root / s["tris"]).read_bytes()
        ).hexdigest()
        del s["file"], s["tris"]
    for k in ("title", "organs", "tissues", "statics", "frame_axes", "tools"):
        parts[k] = m[k]
    return parts, x, m["frame"]


def compare(root, step, count, log, variant=False):
    if count < 2:
        raise ValueError("At least two trials are required")
    text = "\n".join(log)
    if "Replay: ABORT" in text or "Exception:" in text:
        raise ValueError("Replay aborted or exception logged")
    captured = re.findall(
        r"World checkpoint captured sim=(\d+) buffers=(\d+) gpu_bytes=\d+ hash=(\w+)",
        text,
    )
    restored = re.findall(
        r"World checkpoint restored sim=(\d+) buffers=(\d+) verified=(\d+) hash=(\w+)",
        text,
    )
    if len(captured) != 1 or len(restored) != count - 1 or int(captured[0][1]) == 0:
        raise ValueError("Missing GPU checkpoint evidence")
    if any((s, n, h) != captured[0] or v != n for s, n, v, h in restored):
        raise ValueError("GPU verification mismatch")

    def mismatch_keys(reference, other):
        keys = list(reference)
        keys.extend(k for k in other if k not in reference)
        return [
            k
            for k in keys
            if k not in reference or k not in other or reference[k] != other[k]
        ]

    trials = []
    for i in range(1, count + 1):
        start, _, f0 = state(root, step, i, "start")
        end, x, f1 = state(root, step, i, "end")
        pattern = rf"Replay: begin step={step} trial={i}\n(.*?)Replay: end step={step} trial={i} failures=(\d+)"
        events = re.findall(pattern, text, re.S)
        if len(events) != 1 or f1 <= f0:
            raise ValueError("Missing trial boundary")
        chunk, failures = events[0]
        joins = re.findall(
            r"along '([^']+)'.*?joins before (\d+), let go (\d+), left (\d+), slivers (\d+)",
            chunk,
        )
        if not joins:
            raise ValueError("Missing join evidence")
        if i == 1:
            base = start
            control = end
            x0 = x
            result = (joins, failures)
        if x.shape != x0.shape:
            raise ValueError("Incompatible particle shapes")
        start_mismatch = mismatch_keys(base, start)
        end_mismatch = mismatch_keys(control, end)
        delta = np.linalg.norm(x - x0, axis=1) * 1000
        trials.append(
            dict(
                trial=i,
                frames=f1 - f0,
                failures=int(failures),
                joins=joins,
                start_mismatch=start_mismatch,
                end_mismatch=end_mismatch,
                exact_end=end == control,
                matching_outcome=result == (joins, failures),
                maximum_drift_mm=float(delta.max()),
                median_drift_mm=float(np.median(delta)),
            )
        )
    equivalent = all(
        not t["start_mismatch"]
        and not t["end_mismatch"]
        and t["matching_outcome"]
        and t["exact_end"]
        and t["frames"] == trials[0]["frames"]
        for t in trials
    )
    return dict(
        step=step,
        gpu_hash=captured[0][2],
        variant=variant,
        trials=trials,
        exact_repeat=equivalent and not variant,
        starts_match=all(not t["start_mismatch"] for t in trials),
    )


def review(out, log, flags, complete):
    report = {"player_finished": complete, "diagnostic_only": True}

    def option(key, default=None):
        return flags[flags.index(key) + 1] if key in flags else default

    try:
        if not complete:
            raise ValueError("Incomplete player run")
        if option("-surgeo-static-cache-dir"):
            lines = [line for line in log if "static-cache: hits=" in line]
            if not lines:
                raise ValueError("Cache counters missing")
            cache = {k: int(v) for k, v in re.findall(r"(\w+)=(\d+)", lines[-1])}
            report["cache"] = cache
            if (
                cache["errors"]
                or cache["hits"] + cache["writes"] == 0
                or (
                    option("-surgeo-static-cache-verify") == "1"
                    and cache["verified"] != cache["writes"]
                )
            ):
                raise ValueError("Cache incomplete or invalid")
        if option("-surgeo-lap-replay-step"):
            replay = compare(
                out / "snap",
                int(option("-surgeo-lap-replay-step")),
                int(option("-surgeo-lap-replay-count", "2")),
                log,
                "-surgeo-lap-replay-offset-mm" in flags,
            )
            report["replay"] = replay
            if not replay["starts_match"]:
                raise ValueError("Restored state differs from control")
            if not replay["variant"] and not replay["exact_repeat"]:
                raise ValueError("Unchanged trial diverged")
    except (ValueError, OSError, KeyError, IndexError) as exc:
        report["error"] = str(exc)
        raise
    finally:
        (out / "checkpoint_check.json").write_text(
            json.dumps(report, indent=2), encoding="ascii"
        )
        print(json.dumps(report), flush=True)


if __name__ == "__main__":
    folder = Path(sys.argv[1])
    summary = (folder / "summary.txt").read_text()
    flags = summary.split("args: ")[-1].splitlines()[0].split()
    log = next(folder.glob("lprobe_*.log")).read_text(errors="replace").splitlines()
    review(folder, log, flags, "player exit 0 " in summary and "worst exit" in summary)
