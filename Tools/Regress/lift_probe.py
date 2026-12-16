"""Screen interpolated lift weights. Static paths and an approximate grasp only."""

from pathlib import Path
import sys
import json
import numpy as np

sys.path.insert(0, str(Path(__file__).resolve().parent))
import authored_check as ac
from seam_probe import seams


def main(root):
    case = Path(__file__).resolve().parents[1] / "Harness/cases/cholecystectomy"
    man, flags = ac.manifest_flags(str(case / "frozen_N7.json"))
    scene = ac.load_scene(man["project"], man["scene"], ["liver_lift"], flags)
    desc = ac.read_description(str(case / "procedure_postlift.json"))
    spec = ac.specs_from_authored(scene, desc, ac.default_tool_map(scene))[0]
    points, _ = seams(man)

    def load(pattern):
        p = next(root.glob(pattern))
        return ac.World(
            scene, dict(meta=json.loads((p / "meta.json").read_text()), dir=str(p))
        )

    a = load("07_*_start")
    b = load("07_*_grasp_01")
    pivot = scene["ports"]["Epigastric port 10 mm"]["pivot"]
    radius = scene["tools"]["L hook electrode 1"]["r"]
    for w in np.linspace(0, 1, 11):

        def blend(v, u):
            return v + (u - v) * w

        model = load("07_*_start")
        for k in a.tissue_now:
            model.tissue_now[k] = blend(a.tissue_now[k], b.tissue_now[k])
        current = np.array(
            [model.anchor_now("calot_peritoneum", p, 0.004) for p in points]
        )
        delta = current - pivot
        rays = (
            current[:, None, :]
            - delta[:, None, :]
            / np.linalg.norm(delta, axis=1)[:, None, None]
            * np.arange(0.008, 0.061, 0.001)[None, :, None]
        )
        blocked = np.zeros(len(points), bool)
        model.surfaces = []
        for (u, kind), (v, other) in zip(a.surfaces, b.surfaces, strict=True):
            assert kind == other and u.name == v.name
            if kind != "static":
                model.surfaces.append((ac.Cloud(u.name, blend(u.X, v.X), u.pr), kind))
                continue
            surf = ac.Surface(u.name, blend(u.V, v.V), u.T, kind)
            model.surfaces.append((surf, kind))
            mask = ((rays >= surf.lo - radius) & (rays <= surf.hi + radius)).all(-1)
            if mask.any():
                hits = np.zeros(mask.shape, bool)
                hits[mask] = surf.inside_depth(rays[mask]) + radius > 0.0005
                blocked |= hits.any(1)
        model.lining = ac.Surface(
            a.lining.name, blend(a.lining.V, b.lining.V), a.lining.T, "lining"
        )
        out = {}
        ac.check_grasp(model, spec, out)
        print(
            round(w, 2),
            "clear",
            int((~blocked).sum()),
            "of",
            len(blocked),
            "grasp",
            out["fails"][:2],
            flush=True,
        )


if __name__ == "__main__":
    main(Path(sys.argv[1]))
