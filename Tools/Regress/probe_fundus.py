"""Find patch candidates from post-lift diagnostic captures. Do not certify unsettled frames."""

from pathlib import Path
import json
import sys
import numpy as np

sys.path.insert(0, str(Path(__file__).resolve().parent))
import authored_check as ac

case = Path(__file__).resolve().parents[1] / "Harness/cases/cholecystectomy"
man, flags = ac.manifest_flags(str(case / "frozen_N7.json"))
desc = ac.read_description(str(case / "procedure_authored.json"))
scene = ac.load_scene(
    man["project"], man["scene"], ac.effects_before_exposure(desc), flags
)
spec = ac.specs_from_authored(scene, desc, ac.default_tool_map(scene))[0]
target = spec["target"]
rest = scene["tissues"][target]["V"]
pivot = scene["ports"][spec["port"]]["pivot"]
worlds = []
for tag in ("rootN8", "rootN9"):
    path = next((Path("D:/SurgeoArchive/regress") / tag / "snap").glob("07_*_end"))
    meta = json.loads((path / "meta.json").read_text())
    worlds.append(ac.World(scene, dict(meta=meta, dir=str(path))))


def facing(w, i):
    p, n = ac.servo_normal(rest, w.tissue_now[target], i)
    return float(n @ ac.unit(pivot - p))


dist = np.linalg.norm(rest - rest[spec["vertex"]], axis=1) * 1000
pool = []
for i in np.flatnonzero(dist <= 14):
    score = min(facing(w, i) for w in worlds)
    if score > 0.32:
        pool.append((float(dist[i]) - score * 4, int(i), score))
print(len(pool), "anchors face the port", sorted(pool)[:3], flush=True)


# Check the current approach against post-lift captures. Always report discrepancies
# with the analytical liver-lift approximation separately.
for i in [7474, 8240]:
    for key, world in zip(("N8", "N9", "approximation"), worlds + [ac.World(scene)]):
        result = []
        for offset in ac.START_OFFSETS:
            out = {}
            ac.check_grasp(
                world,
                dict(spec, vertex=i, anchor_rest=rest[i], start_offset=offset),
                out,
            )
            result.append(
                [float(offset), out["facing"], out.get("pull_mm"), out["fails"]]
            )
        print(i, key, result, flush=True)
