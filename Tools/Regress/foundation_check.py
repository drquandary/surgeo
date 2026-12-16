"""Offline geometry experiments. Never modifies Unity assets. Distances in metres."""

import argparse
import json
import sys
import struct
import time
from pathlib import Path
import manifold3d as md
import numpy as np
from scipy import ndimage


def manifold_edges(v, t):
    _, inv = np.unique(np.round(v, 6), axis=0, return_inverse=True)
    faces = inv.ravel()[t]
    edges = np.sort(
        np.concatenate([faces[:, [0, 1]], faces[:, [1, 2]], faces[:, [2, 0]]]), axis=1
    )
    _, counts = np.unique(edges, axis=0, return_counts=True)
    return bool(len(counts) and np.all(counts == 2))


def solid(v, t):
    _, idx, inv = np.unique(
        np.round(v, 6), axis=0, return_index=True, return_inverse=True
    )
    mesh = md.Mesh64(
        np.ascontiguousarray(v[idx], np.float64),
        np.ascontiguousarray(inv.ravel()[t], np.uint64),
    )
    obj = md.Manifold(mesh)
    if obj.is_empty() or obj.volume() <= 0:
        raise ValueError(f"Invalid input solid: {obj.status()}")
    return obj


def tube(name):
    return any(w in name.lower() for w in ("artery", "vein", "duct"))


def exempt(a, b):
    # Reproduce the original audit's exclusions, not a clinical classification.
    return (
        a.partition(" ")[2] == b.partition(" ")[2]
        or ("Liver" in a and tube(b))
        or ("Liver" in b and tube(a))
    )


def priority(name):
    return (
        0
        if tube(name)
        else 1
        if "(CT " in name
        else 3
        if "meso" in name.lower() or "mesentery" in name.lower()
        else 2,
        name,
    )


def partition(organs, pairs):
    names = [o["name"] for o in organs]
    src = [solid(o["rest"], o["T"]) for o in organs]
    out = src.copy()
    losses = {}
    contacts = {frozenset((a, b)) for _, a, b in pairs}
    order = sorted(range(len(src)), key=lambda i: priority(names[i]))
    for rank, i in enumerate(order):
        a = names[i]
        # A tube intersection may represent an anastomosis. Do not carve
        # a branch away or split an organ just to improve a contact count.
        # Do not boolean a non-manifold sheet. Splitting its vertices can
        # itself create fresh penetrations in neighbouring bowel loops.
        if tube(a) or not manifold_edges(organs[i]["rest"], organs[i]["T"]):
            continue
        cutters = [src[j] for j in order[:rank] if frozenset((a, names[j])) in contacts]
        if not cutters:
            continue
        before = src[i].volume()
        parts = len(src[i].decompose())

        def allowed(candidate):
            return (
                not candidate.is_empty()
                and 0.95 * before <= candidate.volume() <= before * 1.00001
                and len(candidate.decompose()) == parts
            )

        result = md.Manifold.batch_boolean([src[i], *cutters], md.OpType.Subtract)
        if allowed(result):
            out[i] = result
        else:
            for cutter in cutters:
                trial = out[i] - cutter
                if allowed(trial):
                    out[i] = trial
        loss = 1 - out[i].volume() / before
        if loss > 1e-6:
            losses[a] = round(loss * 100, 4)
    v = [o["rest"] for o in organs]
    t = [o["T"] for o in organs]
    for i, a in enumerate(names):
        if a not in losses:
            continue
        m = out[i].to_mesh64()
        v[i] = np.array(m.vert_properties[:, :3])
        t[i] = np.array(m.tri_verts, dtype=np.int32)
    return v, t, losses


def field(organs, verts, faces, label, ovl, h=0.003):
    """One displacement along a common axis. Limit compression along that axis."""
    mobile = [i for i, o in enumerate(organs) if label in o["per"]]
    samples = np.concatenate([organs[i]["per"][label] for i in mobile])
    peak = np.linalg.norm(samples, axis=1).max()
    axis = samples[np.linalg.norm(samples, axis=1) > 0.9 * peak].mean(0)
    axis /= np.linalg.norm(axis)
    side = np.cross(axis, np.eye(3)[np.argmin(abs(axis))])
    side /= np.linalg.norm(side)
    basis = np.stack([axis, side, np.cross(axis, side)])
    points = [v @ basis.T for v in verts]
    lo = np.min([points[i].min(0) for i in mobile], 0) - 0.06
    hi = np.max([points[i].max(0) for i in mobile], 0) + 0.06
    dims = np.ceil((hi - lo) / h).astype(int) + 1
    occupied = np.zeros(dims, bool)
    den = np.zeros(dims, np.float32)
    num = np.zeros_like(den)
    for i, p in enumerate(points):
        if i in mobile:
            g = np.rint((organs[i]["rest"] @ basis.T - lo) / h).astype(int)
            np.add.at(den, tuple(g.T), 1)
            np.add.at(num, tuple(g.T), np.clip(organs[i]["per"][label] @ axis, 0, peak))
            continue
        g = (p - lo) / h
        low = np.maximum(0, np.floor(g.min(0)).astype(int))
        high = np.minimum(dims, np.ceil(g.max(0)).astype(int) + 1)
        if (low >= high).any():
            continue
        idx = np.rint(g).astype(int)
        idx = idx[((idx >= 0) & (idx < dims)).all(1)]
        occupied[tuple(idx.T)] = True
        grid = tuple(slice(a, b) for a, b in zip(low, high))
        q = np.moveaxis(np.mgrid[grid], 0, -1)
        sc = ovl.scene_of(p, faces[i])
        occupied[grid] |= (
            sc.compute_occupancy(
                ovl.o3d.core.Tensor(np.ascontiguousarray(q * h + lo, np.float32)),
                nsamples=3,
            ).numpy()
            > 0.5
        )

    def smooth(x):
        return ndimage.gaussian_filter(x, 0.008 / h, mode="constant")

    u = smooth(num) / np.maximum(smooth(den), 1e-6)
    dist = ndimage.distance_transform_edt(~occupied) * h
    ramp = np.clip((dist - 2 * h) / 0.012, 0, 1)
    u *= ramp * ramp * (3 - 2 * ramp)
    for i in range(len(u) - 2, -1, -1):
        np.minimum(u[i], u[i + 1] + 0.7 * h, out=u[i])
    # Limit expansion and transverse shear as well as compression.
    for ax, limit in enumerate((0.27, 0.42, 0.42)):
        lines = np.moveaxis(u, ax, 0)
        for k in range(1, len(lines)):
            np.minimum(lines[k], lines[k - 1] + limit * h, out=lines[k])
        for k in range(len(lines) - 2, -1, -1):
            np.minimum(lines[k], lines[k + 1] + limit * h, out=lines[k])
    jac = float(1 + np.diff(u, axis=0).min() / h)
    if jac < 0.299:
        raise ValueError("compression bound violated")
    delta = [
        ndimage.map_coordinates(u, ((v - lo) / h).T, order=1)[:, None] * axis
        for v in points
    ]
    fixed = max(float(np.abs(x).max()) for i, x in enumerate(delta) if i not in mobile)
    if fixed > 1e-6:
        raise ValueError(f"fixed tissue drift {fixed}")
    print(
        label,
        "min directional Jacobian",
        round(jac, 3),
        "max mm",
        round(max(np.linalg.norm(x, axis=1).max() for x in delta) * 1000, 2),
        flush=True,
    )
    return delta


def measure(verts, faces, names, ovl):
    result, _ = ovl.overlap(verts, faces, [True] * len(names))
    pairs = ovl.pair_depths(result)
    return sorted(
        [
            (round(p["depth"] * 1000, 4), names[a], names[b])
            for (a, b), p in pairs.items()
            if p["depth"] > 0.001 and not exempt(names[a], names[b])
        ],
        reverse=True,
    )


def export_tilt(path, organs, end):
    """Only export matching uncut topology. Include both original endpoints
    so another scene or coordinate frame cannot silently use this field."""
    moving = [i for i, o in enumerate(organs) if "Table tilt" in o["per"]]
    with path.open("wb") as f:
        f.write(struct.pack("<4sI", b"ST01", len(moving)))
        for i in moving:
            o = organs[i]
            name = o["name"].encode("utf8")
            xyz = np.hstack((o["rest"], o["rest"] + o["per"]["Table tilt"], end[i]))
            if not np.isfinite(xyz).all():
                raise ValueError("nonfinite coordinates")
            f.write(struct.pack("<I", len(name)) + name + struct.pack("<I", len(xyz)))
            f.write(xyz.astype("<f4").tobytes())


def main():
    parser = argparse.ArgumentParser()
    parser.add_argument("--motion-only", action="store_true")
    parser.add_argument("--out", type=Path, required=True)
    args = parser.parse_args()
    sys.path.insert(0, str(Path(__file__).resolve().parent))
    import foundation_overlap as ovl
    import authored_check as ac

    out = args.out
    out.mkdir(exist_ok=True, parents=True)
    start = time.monotonic()
    project = Path(__file__).resolve().parents[2]
    case = project / "Tools/Harness/cases/cholecystectomy"
    man, flags = ac.manifest_flags(str(case / "frozen_N7.json"))
    scene = ac.load_scene(str(project), man["scene"], ["liver_lift"], flags)
    organs = [
        dict(
            name=x["name"],
            rest=x["V0"],
            T=x["T"],
            per={x["move"]: x["V"] - x["V0"]} if x["move"] else {},
        )
        for x in scene["statics"]
    ]
    if len(organs) != 109:
        raise ValueError("unexpected frozen scene inventory")
    names = [o["name"] for o in organs]
    raw = [o["rest"] for o in organs]
    triangles = [o["T"] for o in organs]
    report = {}
    baseline = {}
    changes = {}
    topology = [o["name"] for o in organs if not manifold_edges(o["rest"], o["T"])]
    lining = scene["lining"]
    if not manifold_edges(lining["V"], lining["T"]):
        topology.append(lining["name"])
    report["nonmanifold"] = topology

    def check(key, v, t):
        report[key] = measure(v, t, names, ovl)
        current = {(a, b): depth for depth, a, b in report[key]}
        if key == "partition":
            baseline.update(current)
        elif key != "source":
            changes[key] = {
                "new_pairs": [
                    list(x) for x in sorted(current.keys() - baseline.keys())
                ],
                "max_depth_increase_mm": max(
                    [0.0]
                    + [
                        round(d - baseline.get(pair, 0.0), 4)
                        for pair, d in current.items()
                    ]
                ),
            }
        print(key, len(report[key]), "over 1 mm", report[key][:1], flush=True)
        (out / "results.json").write_text(json.dumps(report, indent=2))

    check("source", raw, triangles)
    v, t, loss = (
        (raw, triangles, {})
        if args.motion_only
        else partition(organs, report["source"])
    )
    report["loss_percent"] = loss
    print(
        "largest volume losses",
        sorted(loss.items(), key=lambda x: -x[1])[:5],
        flush=True,
    )
    check("partition", v, t)

    def volumes(verts):
        values = []
        for pts, tri in zip(verts, t):
            a, b, c = (pts[tri] - pts.mean(axis=0)).transpose(1, 0, 2)
            values.append(np.sum(a * np.cross(b, c)) / 6)
        return np.array(values)

    initial = volumes(v)
    report["worst_volume_loss"] = {}
    states = {"rest": v}
    for label in ("Table tilt", "liver_lift"):
        move = field(organs, v, t, label, ovl)
        for w in (0.25, 0.5, 0.75, 1.0):
            state = [a + w * b for a, b in zip(v, move)]
            key = f"{label}_{w}"
            report["worst_volume_loss"][key] = float(max(1 - volumes(state) / initial))
            check(key, state, t)
        states[label] = state
        v = state
    arrays = {
        f"{k}_{i}": a
        for k, arr in dict(states, faces=t).items()
        for i, a in enumerate(arr)
    }
    np.savez(out / "candidate.npz", names=names, **arrays)
    report["motion_changes"] = changes
    report["motion_pass"] = bool(
        max(report["worst_volume_loss"].values()) <= 0.31
        and all(
            not x["new_pairs"] and x["max_depth_increase_mm"] <= 1.0
            for x in changes.values()
        )
    )
    if args.motion_only and report["motion_pass"]:
        export_tilt(out / "tilt.bin", organs, states["Table tilt"])
    report["geometry_pass"] = bool(
        not topology and not report["partition"] and report["motion_pass"]
    )
    (out / "results.json").write_text(json.dumps(report, indent=2))
    print(
        "motion check", report["motion_pass"], "geometry check", report["geometry_pass"]
    )
    print("worst volume loss", max(report["worst_volume_loss"].values()))
    print("elapsed", round(time.monotonic() - start, 1))
    return int(not report["geometry_pass"])


if __name__ == "__main__":
    sys.exit(main())
