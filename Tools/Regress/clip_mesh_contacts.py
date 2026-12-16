"""Approximate N10 closed-pose clearance against recorded meshes, not a clipping verdict."""

from pathlib import Path
import sys
import json
import numpy as np

sys.path.insert(0, str(Path(__file__).resolve().parent))
import authored_check as ac


def main():
    case = Path(__file__).resolve().parents[1] / "Harness/cases/cholecystectomy"
    man, flags = ac.manifest_flags(str(case / "frozen_N7.json"))
    scene = ac.load_scene(man["project"], man["scene"], ["liver_lift"], flags)
    path = Path(sys.argv[1])
    meta = json.loads((path / "meta.json").read_text())
    world = ac.World(scene, dict(meta=meta, dir=str(path)))
    port = scene["ports"]["Epigastric port 10 mm"]
    tool = scene["tools"]["Clip applier 10 mm 1"]
    pivot = port["pivot"]
    active = set(meta["organs"])
    surfaces = [
        s for s, kind in world.surfaces if kind == "static" and s.name not in active
    ]
    result = {}
    for name, shares in (
        ("cystic_artery", [0.32, 0.46, 0.72]),
        ("cystic_duct", [0.30, 0.45, 0.72]),
    ):
        line = scene["tissues"][name]["line"]
        if len(line) < 2:
            raise ValueError("No centerline")
        arc = np.r_[0, np.cumsum(np.linalg.norm(np.diff(line, axis=0), axis=1))]
        arc /= arc[-1]

        def point(u):
            p = np.array([np.interp(u, arc, v) for v in line.T])
            return world.anchor_now(name, p, 0.004)

        for share in shares:
            center = point(share)
            tip = center - 0.0008 * ac.unit(center - pivot)
            hits = []
            for role, a, b, r in ac.tool_capsules(
                tool, pivot, port["inside"], tip, 0, world.axes["anterior"], 0
            ):
                if role == "end":
                    r = 0.0035
                x = ac.capsule_points(a, b, 0.0005)
                for surface in surfaces:
                    if (x.min(0) > surface.hi + r).any() or (
                        x.max(0) < surface.lo - r
                    ).any():
                        continue
                    pen = float((r + surface.inside_depth(x).max()) * 1000)
                    if pen > 0:
                        hits.append((round(pen, 2), surface.name, role))
            key = f"{name} {share:.2f}"
            result[key] = sorted(hits, reverse=True)
            print(key, result[key][:3])
    (path.parent.parent / ("mesh_contacts_" + path.name + ".json")).write_text(
        json.dumps(result, indent=2)
    )


if __name__ == "__main__":
    main()
