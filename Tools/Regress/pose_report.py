"""Compare simulated mesh poses recorded by -PoseAudit at actual stroke frames.

Static-only geometry screen. Layer vertices approximate the collision grid input.
Never treat a candidate as a successful whole-tool movement.
"""

import csv
import json
from pathlib import Path
import sys

import numpy as np

sys.path.insert(0, str(Path(__file__).resolve().parent))
from seam_probe import ac, screen


def positions(path, count=None):
    points = np.fromfile(path, "<f4").reshape(-1, 3).astype(float)
    if (
        not len(points)
        or (count is not None and len(points) != count)
        or not np.isfinite(points).all()
    ):
        raise ValueError(f"Invalid geometry in {path}")
    return points


def contact_screen(points, pivot, layers, hook):
    """Approximate HookContactPose rings against static triangle meshes only.
    Sample the last 60 mm including the working end at 1 mm intervals.
    Ignores moving particles, other instruments and grid interpolation.
    """
    reach = max(0.002, float(hook["jaw_reach"]))
    shaft = float(hook["shaft_radius"])
    tip_radius = float(hook["working_end"][2])
    behind = float(
        np.dot(np.subtract(hook["tip"], hook["working_end"][0]), hook["axis"])
    )
    axis = points - pivot
    if not np.isfinite(axis).all() or np.any(np.linalg.norm(axis, axis=1) < 1e-8):
        raise ValueError("Invalid candidate axis")
    axis /= np.linalg.norm(axis, axis=1)[:, None]
    ref = np.where(
        (np.abs(axis[:, 1]) < 0.9)[:, None], [0.0, 1.0, 0.0], [1.0, 0.0, 0.0]
    )
    x = np.cross(axis, ref)
    x /= np.linalg.norm(x, axis=1)[:, None]
    y = np.cross(axis, x)
    angle = np.arange(8) * np.pi / 4
    unit = (
        x[:, None] * np.cos(angle)[None, :, None]
        + y[:, None] * np.sin(angle)[None, :, None]
    )
    tol = 0.00285
    radial = np.concatenate(
        [np.zeros_like(points[:, None]), unit * tol * 0.5, unit * tol], axis=1
    )
    centers = points[:, None] + radial
    d = centers - pivot
    d /= np.linalg.norm(d, axis=2)[:, :, None]
    spare = np.sqrt(np.maximum(0.0, tol**2 - np.sum(radial**2, axis=2)))
    along = np.arange(61) * 0.001
    radius = np.where(along < behind + reach, tip_radius, shaft)
    rays = centers[:, :, None, None, :] - d[:, :, None, None, :] * (
        along[None, None, None, :, None]
        + spare[:, :, None, None, None]
        * np.array([1.0, 0.5, 0.0])[None, None, :, None, None]
    )
    rays = rays.reshape(len(points), -1, len(along), 3)
    bad = np.zeros(rays.shape[:2], bool)
    counts = {}
    shaft_hit = np.zeros_like(bad)
    end_hit = np.zeros_like(bad)
    end_region = along < behind + reach
    for surface, _ in layers:
        r = max(shaft, tip_radius)
        if (surface.hi < rays.min((0, 1, 2)) - r).any() or (
            surface.lo > rays.max((0, 1, 2)) + r
        ).any():
            continue
        mask = ((rays >= surface.lo - r) & (rays <= surface.hi + r)).all(-1)
        if not mask.any():
            continue
        hits = np.zeros_like(mask)
        hits[mask] = (
            surface.inside_depth(rays[mask]) + np.broadcast_to(radius, mask.shape)[mask]
            > 0.0005
        )
        shaft_hit |= hits[:, :, ~end_region].any(2)
        end_hit |= hits[:, :, end_region].any(2)
        blocked = hits.any(2)
        if blocked.any():
            counts[surface.name] = int(blocked.sum())
        bad |= blocked
    # Mutually exclusive counts for attribution only. A candidate must clear both.
    return {
        "clear_samples_of_51": (~bad).sum(1).tolist(),
        "blocked_samples": counts,
        "shaft_only": (shaft_hit & ~end_hit).sum(1).tolist(),
        "end_only": (end_hit & ~shaft_hit).sum(1).tolist(),
        "both": (shaft_hit & end_hit).sum(1).tolist(),
    }


def bend_screen(points, pivot, layers, hook, *, matched=False):
    """Offline diagnostic for LapInstrumentFactory.Hook. No Unity state changes.

    Screen centerlines against placed static triangles over the distal 60 mm.
    Use full shaft radius through the collar. Test 8 bend orientations. Add
    half the point spacing to each radius to cover between-sample distances.
    The default allows no overlap. Matched mode uses the existing 0.5 mm allowance and 1 mm sample spacing. A candidate is not a collision-free trajectory.
    """
    axis = points - pivot
    norm = np.linalg.norm(axis, axis=1)
    if not np.isfinite(axis).all() or (norm < 1e-8).any():
        raise ValueError("Invalid axis")
    axis = axis / norm[:, None]
    ref = np.where((abs(axis[:, 1]) < 0.9)[:, None], [0.0, 1.0, 0.0], [1.0, 0.0, 0.0])
    x = np.cross(axis, ref)
    x /= np.linalg.norm(x, axis=1)[:, None]
    y = np.cross(axis, x)
    ang = np.arange(8) * np.pi / 4
    unit = (
        x[:, None] * np.cos(ang)[None, :, None]
        + y[:, None] * np.sin(ang)[None, :, None]
    )
    radial = np.concatenate(
        [np.zeros_like(points[:, None]), unit * 0.001425, unit * 0.00285], axis=1
    )
    centers = points[:, None] + radial
    d = centers - pivot
    d /= np.linalg.norm(d, axis=2)[:, :, None]
    spare = np.sqrt(np.maximum(0.0, 0.00285**2 - np.sum(radial**2, axis=2)))
    reach = max(0.002, float(hook["jaw_reach"]))
    base = centers[:, :, None, :] - d[:, :, None, :] * (
        reach + spare[:, :, None, None] * np.array([1.0, 0.5, 0.0])[None, None, :, None]
    )
    base = base.reshape(len(points), 51, 3)
    d = np.repeat(d, 3, axis=1)

    def blocked(q, r):
        bad = np.zeros(q.shape[:-1], bool)
        for surf, _ in layers:
            mask = ((q >= surf.lo - r) & (q <= surf.hi + r)).all(-1)
            if mask.any():
                bad[mask] |= surf.inside_depth(q[mask]) + r > (0.0005 if matched else 0)
        return bad.any(-1)

    def back(a, b, n, r, origin, axis):
        return blocked(
            origin[:, :, None, :]
            - axis[:, :, None, :]
            * np.linspace(a, b, (n + 1) // 2 if matched else n)[None, None, :, None],
            r if matched else r + (b - a) / (2 * (n - 1)),
        )

    def shaft(origin, axis):
        return back(0.009, 0.060, 103, float(hook["shaft_radius"]), origin, axis) | back(
            0.0, 0.009 if matched else 0.010, 19 if matched else 21, 0.0006, origin, axis
        )

    if not matched:
        fixed = shaft(base, d)
    rows = []
    for i in range(8):
        up = unit[:, i, None, :]
        up = up - d * np.sum(up * d, axis=-1, keepdims=True)
        up /= np.linalg.norm(up, axis=-1, keepdims=True)
        origin = base
        if matched:
            # LapInstrument.WireRotation and WirePose for the factory hook.
            # The candidate is the offset tip, so each roll changes the shaft.
            distance = np.linalg.norm(base - pivot, axis=-1, keepdims=True)
            offset = 0.0015
            if np.any(distance <= offset):
                raise ValueError("Wire candidate too close to pivot")
            depth = np.sqrt(distance**2 - offset**2)
            axis = (depth * d - offset * up) / distance
            up = (offset * d + depth * up) / distance
            origin = base - offset * up
            fixed = shaft(origin, axis)
        bend = (
            origin[:, :, None, :]
            + up[:, :, None, :]
            * np.linspace(0.0, 0.004, 5 if matched else 9)[None, None, :, None]
        )
        touch = origin + up * np.clip(
            np.sum((points[:, None, :] - origin) * up, axis=-1, keepdims=True), 0.0, 0.004
        )
        reached = np.linalg.norm(touch - points[:, None, :], axis=-1) <= 0.003
        rows.append(reached & ~fixed & ~blocked(bend, 0.0006 if matched else 0.00085))
    poses = np.stack(rows)
    return {
        "clear_and_in_reach": poses.any(axis=0).sum(1).tolist(),
        "by_roll": poses.sum(2).tolist(),
    }


def analyze(root, folder, radius, ports=None):
    step, trial, stroke = map(int, folder.name.split("_"))
    phase = "start" if trial <= 1 else f"replay_{trial:02}_start"
    matches = [
        m
        for m in root.glob(f"{step:02}_*/meta.json")
        if json.loads(m.read_text(encoding="utf-8-sig"))["phase"] == phase
    ]
    if len(matches) != 1:
        raise ValueError(f"Missing or ambiguous start for {folder}")
    meta = json.loads(matches[0].read_text(encoding="utf-8-sig"))
    points = positions(folder / "points.f32")
    pivot = positions(folder / "pivot.f32", 1)[0]
    with (folder / "layers.csv").open(encoding="utf-8-sig") as f:
        rows = {row["key"]: row for row in csv.DictReader(f)}
    layers = {key: [] for key in ("basis", "shown", "placed")}
    diffs = []
    for st in meta["statics"]:
        if st["lining"] or st["name"] in meta["organs"]:
            continue
        key = Path(st["tris"]).stem
        row = rows[key]
        if row["placed"] != "1":
            continue
        tris = np.fromfile(root / st["tris"], "<i4").reshape(-1, 3).astype(np.int64)
        basis = positions(folder / f"{key}_basis.f32", st["vertices"])
        if tris.size and (tris.min() < 0 or tris.max() >= len(basis)):
            raise ValueError("Topology does not match recorded mesh")
        base = ac.Surface(st["name"], basis, tris, "static")
        layers["basis"].append((base, "static"))
        for kind in ("shown", "placed"):
            mesh = base
            if float(row[kind + "_delta_mm"]) > 0:
                pos = positions(folder / f"{key}_{kind}.f32", len(basis))
                mesh = ac.Surface(st["name"], pos, tris, "static")
            layers[kind].append((mesh, "static"))
        if (
            row["placed"] == "1"
            and max(
                float(row[x]) for x in ("lag_mm", "shown_delta_mm", "placed_delta_mm")
            )
            > 0.001
        ):
            diffs.append(dict(name=st["name"], **row))
    print(folder.name, "points", len(points))
    out = {"layers": diffs, "screens": {}}
    masks = {}
    for label, surfaces in layers.items():
        if not surfaces:
            raise ValueError(f"Missing {label} layers")
        stats, blockers, clear, masks[label] = screen(
            points, pivot, radius, surfaces, meta["organs"]
        )
        stats["clear_counts"] = clear.tolist()
        stats["meshes"] = len(surfaces)
        stats["blocked_candidates"] = {k: int(v.sum()) for k, v in blockers.items()}
        print(
            label,
            len(surfaces),
            stats["clear_counts"],
            "longest chain",
            len(stats["chain"]),
            sorted(stats["blocked_candidates"].items(), key=lambda x: -x[1])[:2],
        )
        out["screens"][label] = stats
    hook = next(tool for tool in meta["tools"] if tool["kind"] == "Hook")
    out["bend_matched"] = bend_screen(
        points, pivot, layers["placed"], hook, matched=True
    )
    out["bend_both"] = bend_screen(
        points, pivot, layers["placed"] + layers["shown"], hook, matched=True
    )
    out["bend"] = bend_screen(points, pivot, layers["placed"], hook)
    out["contact"] = contact_screen(points, pivot, layers["placed"], hook)
    out["contact_counts"] = {"placed": out["contact"]["clear_samples_of_51"]}
    for label in ("basis", "shown"):
        out["contact_counts"][label] = contact_screen(
            points, pivot, layers[label], hook
        )["clear_samples_of_51"]
    print("contact", out["contact_counts"])
    if ports:
        out["virtual_ports"] = {}
        for name, port in ports.items():
            # Diagnostic only. A geometric candidate does not imply a port is available.
            screen_result = contact_screen(
                points, port["pivot"], layers["placed"], hook
            )
            counts = screen_result["clear_samples_of_51"]
            out["virtual_ports"][name] = dict(
                counts=counts,
                occupied_by=[
                    t["name"]
                    for t in meta["tools"]
                    if t.get("port") == name and t["name"] != hook["name"]
                ],
                candidate_segments=sum(
                    a > 0 and b > 0 for a, b in zip(counts, counts[1:])
                ),
            )
            print("virtual", name, counts)
    out["candidate_changes"] = {
        label: int(np.count_nonzero(masks[label] != masks["placed"]))
        for label in ("basis", "shown")
    }
    return out


def main(folder, check_ports=False):
    root = folder / "snap"
    case = Path(__file__).resolve().parents[1] / "Harness/cases/cholecystectomy"
    man, flags = ac.manifest_flags(str(case / "frozen_N7.json"))
    scene = ac.load_scene(man["project"], man["scene"], ["liver_lift"], flags)
    radius = scene["tools"]["L hook electrode 1"]["r"]
    paths = sorted((root / "audit").glob("*_*_*"))
    if not paths:
        raise ValueError("No stroke geometry. Use -PoseAudit and -HookTrace.")
    report = {
        path.name: analyze(root, path, radius, scene["ports"] if check_ports else None)
        for path in paths
    }
    (folder / "pose_report.json").write_text(
        json.dumps(report, indent=2), encoding="ascii"
    )


if __name__ == "__main__":
    import argparse

    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("folder", type=Path)
    parser.add_argument(
        "--ports",
        action="store_true",
        help="Also screen virtual port origins, including occupied ones",
    )
    args = parser.parse_args()
    main(args.folder, args.ports)
