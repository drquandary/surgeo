"""Measure recorded seam positions against the target mesh and particle cloud."""

from pathlib import Path
import re
import argparse
import time
import json
import sys
import numpy as np
from scipy.spatial import cKDTree

sys.path.insert(0, str(Path(__file__).resolve().parent))
import authored_check as ac


def coverage(counts):
    a = np.asarray(counts)
    if a.ndim != 1:
        raise ValueError("counts must be one-dimensional")
    clear = a > 0
    points = int(a.size)
    segments = max(0, points - 1)
    reachable = clear[:-1] & clear[1:] if segments else np.zeros(0, dtype=bool)
    candidate_segments = int(np.count_nonzero(reachable))
    longest_segment_run = 0
    run = 0
    blocked_ranges = []
    start = None
    for i, ok in enumerate(reachable):
        if ok:
            run += 1
            longest_segment_run = max(longest_segment_run, run)
            if start is not None:
                blocked_ranges.append([start, i - 1])
                start = None
        else:
            run = 0
            if start is None:
                start = i
    if start is not None:
        blocked_ranges.append([start, segments - 1])
    return {
        "points": points,
        "reachable_points": int(np.count_nonzero(clear)),
        "segments": segments,
        "candidate_segments": candidate_segments,
        "longest_segment_run": int(longest_segment_run),
        "blocked_ranges": blocked_ranges,
    }


def seams(man):
    raw = (Path(man["project"]) / man["scene"]).read_text()
    block = raw.split("  - seam_cystic_duct\n", 1)[1].split("--- !u!", 1)[0]
    coords, counts = block.split("  SeamFlat:\n")[1].split("  SeamCounts: ")
    points = np.array(re.findall(r"x: ([^,]+), y: ([^,]+), z: ([^}]+)", coords), float)
    sizes = np.frombuffer(bytes.fromhex(counts.splitlines()[0]), "<i4")
    assert len(sizes) == 2 and sum(sizes) == len(points)
    return points, sizes


def longest_clear_candidate_chain(bad, candidates, current):
    bad = np.asarray(bad, dtype=bool)
    candidates = np.asarray(candidates, dtype=float)
    current = np.asarray(current, dtype=float)
    vectors = candidates - current[:, None, :]
    if (
        candidates.shape != (*bad.shape, 3)
        or current.shape != (len(bad), 3)
        or not np.isfinite(vectors).all()
    ):
        raise ValueError("Invalid offset geometry")
    offset = np.linalg.norm(vectors, axis=-1)
    n_points, n_offsets = bad.shape
    length = np.zeros((n_points, n_offsets), dtype=np.int64)
    cost = np.full((n_points, n_offsets), np.inf, dtype=float)
    prev = np.full((n_points, n_offsets), -1, dtype=np.int64)
    best = None

    for p in range(n_points):
        for o in np.flatnonzero(~bad[p]):
            length[p, o] = 1
            cost[p, o] = offset[p, o] ** 2
            if p:
                valid = (~bad[p - 1]) & (length[p - 1] > 0)
                valid &= (
                    np.linalg.norm(vectors[p - 1] - vectors[p, o], axis=1) <= 0.0015
                )
                choices = np.flatnonzero(valid)
                if choices.size:
                    longest = length[p - 1, choices].max()
                    choices = choices[length[p - 1, choices] == longest]
                    q = choices[np.argmin(cost[p - 1, choices])]
                    length[p, o] = length[p - 1, q] + 1
                    cost[p, o] = cost[p - 1, q] + offset[p, o] ** 2
                    prev[p, o] = q
            if (
                best is None
                or length[p, o] > length[best]
                or (length[p, o] == length[best] and cost[p, o] < cost[best])
            ):
                best = (p, o)

    if best is None:
        return []
    chain = []
    p, o = best
    while p >= 0 and o >= 0:
        chain.append((int(p), int(o)))
        o = int(prev[p, o])
        p -= 1
    return chain[::-1]


def screen(current, pivot, r, surfaces, active):
    axis = current - pivot
    length = np.linalg.norm(axis, axis=1)
    if np.any(length < 1e-8):
        raise ValueError("Degenerate simulated pivot")
    axis /= length[:, None]
    x = np.cross(axis, [0.0, 1.0, 0.0])
    vertical = np.linalg.norm(x, axis=1) < 1e-8
    x[vertical] = np.cross(axis[vertical], [1.0, 0.0, 0.0])
    x /= np.linalg.norm(x, axis=1)[:, None]
    y = np.cross(axis, x)
    angles = np.arange(32) * np.pi / 16
    unit = (
        x[:, None] * np.cos(angles)[None, :, None]
        + y[:, None] * np.sin(angles)[None, :, None]
    )
    candidates = np.concatenate(
        [
            current[:, None],
            *[current[:, None] + unit * radius for radius in (0.001, 0.002, 0.003)],
        ],
        axis=1,
    )
    delta = candidates - pivot
    rays = (
        candidates[:, :, None, :]
        - delta[:, :, None, :]
        / np.linalg.norm(delta, axis=2)[:, :, None, None]
        * np.arange(0.008, 0.061, 0.001)[None, None, :, None]
    )
    lo = rays.min((0, 1, 2)) - r
    hi = rays.max((0, 1, 2)) + r
    bad = np.zeros(candidates.shape[:2], bool)
    blocked_by = {}
    for surf, kind in surfaces:
        if (
            kind != "static"
            or surf.name in active
            or (surf.hi < lo).any()
            or (surf.lo > hi).any()
        ):
            continue
        mask = ((rays >= surf.lo - r) & (rays <= surf.hi + r)).all(-1)
        if not mask.any():
            continue
        hits = np.zeros(mask.shape, bool)
        hits[mask] = surf.inside_depth(rays[mask]) + r > 0.0005
        blocked = hits.any(2)
        if blocked.any():
            blocked_by.setdefault(surf.name, np.zeros_like(bad))[:] |= blocked
        bad |= blocked
    clear = (~bad).sum(1)
    # Necessary endpoint screen only. Two candidates need not form a continuous path.
    stats = coverage(clear)
    stats["chain"] = longest_clear_candidate_chain(bad, candidates, current)
    return stats, blocked_by, clear, bad


def run(roots, phase, port_name):
    case = Path(__file__).resolve().parents[1] / "Harness/cases/cholecystectomy"
    man, flags = ac.manifest_flags(str(case / "frozen_N7.json"))
    scene = ac.load_scene(man["project"], man["scene"], ["liver_lift"], flags)
    points, sizes = seams(man)
    if port_name not in scene["ports"]:
        raise ValueError("Unknown port: " + port_name)
    for root in roots:
        paths = sorted(root.glob("0[6789]_*" if phase == "all" else "09_*_" + phase))
        if not paths or (phase != "all" and len(paths) != 1):
            raise ValueError(f"Missing or ambiguous snapshot in {root} ({phase})")
        for path in paths:
            print(root.parent.name, path.name, flush=True)
            measure(path, scene, points, sizes, port_name)


def measure(path, scene, points, sizes, port_name):
    meta = json.loads((path / "meta.json").read_text())
    world = ac.World(scene, dict(meta=meta, dir=str(path)))
    particles = np.fromfile(path / "particles.f32", "<f4").reshape(-1, 3)
    ids = np.fromfile(path / "organ.i32", "<i4")
    for name, line in zip(
        ["gall_bladder", "cystic_duct"], np.split(points, [sizes[0]])
    ):
        current = np.array(
            [world.anchor_now("calot_peritoneum", p, 0.004) for p in line]
        )
        # Approximate straight shafts ending just before the contact zone.
        # Excludes other tools, active particles and the lining. A clear line
        # here is insufficient to pass the live whole-tool guard.
        hook = scene["tools"]["L hook electrode 1"]
        r = hook["r"]
        for label, port in scene["ports"].items():
            pivot = port["pivot"]
            axes = current - pivot
            lengths = np.linalg.norm(axes, axis=1)
            axes /= lengths[:, None]
            distances = np.linspace(
                np.full(len(line), port["inside"]), lengths - 0.008, 160
            ).T
            rays = pivot + axes[:, None, :] * distances[:, :, None]
            lo = rays.min((0, 1)) - r
            hi = rays.max((0, 1)) + r
            blockers = []
            for surf, kind in world.surfaces:
                if (
                    kind != "static"
                    or surf.name in meta["organs"]
                    or (surf.hi < lo).any()
                    or (surf.lo > hi).any()
                ):
                    continue
                depth = (
                    surf.inside_depth(rays.reshape(-1, 3)).reshape(len(line), -1) + r
                ) * 1000
                count = int((depth.max(1) > 0.5).sum())
                if count:
                    i, j = np.unravel_index(depth.argmax(), depth.shape)
                    blockers.append(
                        (
                            count,
                            surf.name,
                            round(float(depth[i, j]), 1),
                            round(float((lengths[i] - distances[i, j]) * 1000), 1),
                        )
                    )
            print(
                label,
                "shaft radius mm",
                r * 1000,
                "blocked rays, mesh, max overlap mm, distance before seam mm",
                sorted(blockers, reverse=True)[:4],
                flush=True,
            )
        pivot = scene["ports"][port_name]["pivot"]
        stats, blocked_by, clear, bad = screen(
            current, pivot, r, world.surfaces, meta["organs"]
        )
        print(path.name, name, "static segment screen", json.dumps(stats))
        for mesh, blocked in sorted(blocked_by.items()):
            # Count only endpoints where this mesh alone rules out every sampled offset.
            print(
                path.name,
                name,
                "mesh",
                mesh,
                "fully blocked point indices",
                np.flatnonzero(blocked.all(axis=1)).tolist(),
                "blocked candidates",
                int(blocked.sum()),
            )
        print(
            f"{path.parent.parent.name} {name} {port_name}: {np.count_nonzero(clear)}/{len(clear)} points with a static path, {clear.sum()}/{clear.size * 97} offsets"
        )
        print(
            path.name,
            name,
            "static-only clear offsets out of 97 per point",
            (~bad).sum(1),
            flush=True,
        )
        organ = next(t["organ"] for t in meta["tissues"] if t["name"] == name)
        tissue = scene["tissues"][name]
        print(path.name, name, len(line))
        for label, v, q in [
            ("rest", tissue["V"], line),
            ("live", world.tissue_now[name], current),
        ]:
            mesh = ac.Surface(name, v, tissue["T"], "tissue")
            print(
                label,
                "signed mm (+inside)",
                np.round(mesh.inside_depth(q) * 1000, 1),
            )
        print(
            "nearest particle mm",
            np.round(cKDTree(particles[ids == organ]).query(current)[0] * 1000, 1),
        )


if __name__ == "__main__":
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument(
        "roots", nargs="+", type=Path, help="one or more recorded snap directories"
    )
    parser.add_argument(
        "--phase",
        choices=["start", "end", "all"],
        default="all",
        help="start/end select just step 9",
    )
    parser.add_argument(
        "--port",
        default="Epigastric port 10 mm",
        help="evaluate the offset grid from this recorded port",
    )
    args = parser.parse_args()
    print(
        "Offline static geometry only. Does not test particle motion, new C# code or tool contact."
    )
    start = time.perf_counter()
    run(args.roots, args.phase, args.port)
    print(f"Probe compute time {time.perf_counter() - start:.2f} s")
