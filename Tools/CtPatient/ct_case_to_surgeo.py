"""ct_case_to_surgeo.py -- a ct2mesh case (CT scan -> one surface per organ) as a Surgeo patient.

ct2mesh (https://github.com/drquandary/ct2mesh) writes one STL per organ in RAS+ millimetres (x to the patient's
right, y anterior, z superior) and a manifest.json with each layer's density and QA verdict. Surgeo's anatomy is
BodyParts3D: millimetres, x to the patient's left, y posterior, z superior. RAS to BodyParts3D is a half turn about z
(x and y negated): nothing is mirrored and the triangles keep their order. Checked on case s1086: the liver lands on
the patient's right, the stomach on the left.

The CT is then moved onto the BodyParts3D body by one translation: the anchor organ's centre onto the same BodyParts3D
part's centre (default the gall bladder, FJ2817, read from BodyPartCatalog.tsv). No scaling: the organs keep the
patient's sizes.

Each layer keeps its largest piece (ct2mesh's QA fails a liver or a kidney on a stray island; that is fixed here) and
is marked usable when the result is closed. The output folder gets one OBJ per organ with the BodyParts3D header the
catalog reader parses, a surgeo_patient.tsv (read by Surgeo.Core.Anatomy.CtPatientCase) and a report.

    python Tools/CtPatient/ct_case_to_surgeo.py CASE_DIR [-o SampleModels/CtPatients/NAME] [--layers liver,gallbladder]
           [--anchor gallbladder:FJ2817] [--catalog Assets/Surgeo/Generated/BodyParts3D/BodyPartCatalog.tsv]

Needs numpy, trimesh, scipy and networkx (trimesh's piece split).
"""
from __future__ import annotations

import argparse
import json
import os
import sys

import numpy as np
import trimesh

ROOT = os.path.abspath(os.path.join(os.path.dirname(__file__), "..", ".."))
DEFAULT_LAYERS = ["liver", "gallbladder", "stomach", "duodenum", "pancreas", "spleen", "kidney_left", "kidney_right",
                  "adrenal_gland_left", "adrenal_gland_right"]


def ras_to_bp3d(v: np.ndarray) -> np.ndarray:
    out = v.copy()
    out[:, 0] *= -1.0
    out[:, 1] *= -1.0
    return out


def read_manifest(case_dir: str) -> dict:
    path = os.path.join(case_dir, "manifest.json")
    raw = open(path, "rb").read()
    for enc in ("utf-8", "cp1252"):  # ct2mesh on Windows wrote some manifests in the console code page
        try:
            return json.loads(raw.decode(enc))
        except UnicodeDecodeError:
            continue
    raise ValueError(f"{path}: not UTF-8 or cp1252")


def catalog_centre(catalog_tsv: str, part_id: str) -> np.ndarray:
    with open(catalog_tsv, encoding="utf-8") as fh:
        head = fh.readline().rstrip("\n").split("\t")
        col = {n: i for i, n in enumerate(head)}
        for line in fh:
            v = line.rstrip("\n").split("\t")
            if v[col["id"]].lower() == part_id.lower():
                lo = np.array([float(v[col[k]]) for k in ("min_x_mm", "min_y_mm", "min_z_mm")])
                hi = np.array([float(v[col[k]]) for k in ("max_x_mm", "max_y_mm", "max_z_mm")])
                return (lo + hi) / 2.0
    raise KeyError(f"{part_id} not in {catalog_tsv}")


def load_layer(case_dir: str, layer: dict) -> trimesh.Trimesh | None:
    rel = (layer.get("files") or {}).get("stl")
    if not rel:
        return None
    path = os.path.join(case_dir, rel.replace("\\", os.sep))
    if not os.path.exists(path):
        return None
    m = trimesh.load(path, process=True, force="mesh")
    return trimesh.Trimesh(ras_to_bp3d(np.asarray(m.vertices)), np.asarray(m.faces), process=False)


def write_obj(path: str, mesh: trimesh.Trimesh, file_id: str, name: str, extra: str) -> None:
    lo, hi = mesh.bounds
    vol = abs(mesh.volume) / 1000.0 if mesh.is_watertight else 0.0
    with open(path, "w", encoding="utf-8", newline="\n") as f:
        f.write(f"# File ID: {file_id}\n# English name: {name}\n")
        f.write(f"# Bounds(mm): ({lo[0]:.3f},{lo[1]:.3f},{lo[2]:.3f})-({hi[0]:.3f},{hi[1]:.3f},{hi[2]:.3f})\n")
        f.write(f"# Volume(cm3): {vol:.3f}\n# {extra}\n")
        for p in mesh.vertices:
            f.write(f"v {p[0]:.3f} {p[1]:.3f} {p[2]:.3f}\n")
        for t in mesh.faces:
            f.write(f"f {t[0] + 1} {t[1] + 1} {t[2] + 1}\n")


def convert(case_dir: str, out_dir: str, layers: list[str], anchor: str, anchor_id: str, catalog_tsv: str) -> dict:
    man = read_manifest(case_dir)
    by_name = {l["name"]: l for l in man.get("layers", [])}
    meshes: dict[str, trimesh.Trimesh] = {}
    missing = []
    for n in layers:
        m = load_layer(case_dir, by_name.get(n, {}))
        if m is None:
            missing.append(n)
        else:
            meshes[n] = m
    if anchor not in meshes:
        raise SystemExit(f"anchor layer '{anchor}' is not in the case (layers found: {sorted(meshes)})")

    lo, hi = meshes[anchor].bounds
    shift = catalog_centre(catalog_tsv, anchor_id) - (lo + hi) / 2.0

    os.makedirs(out_dir, exist_ok=True)
    case_id = man.get("case_id", os.path.basename(os.path.normpath(case_dir)))
    rows = []
    report = {"case": case_id, "source": os.path.abspath(case_dir), "anchor": [anchor, anchor_id],
              "shift_mm": [round(float(s), 3) for s in shift], "missing_layers": missing, "layers": {}}
    for n, m in meshes.items():
        m.vertices = m.vertices + shift
        pieces = m.split(only_watertight=False)
        dropped = max(0, len(pieces) - 1)
        if dropped:
            m = max(pieces, key=lambda p: len(p.faces))
        lay = by_name[n]
        qa = lay.get("qa") or {}
        reasons = qa.get("reasons") or []
        usable = bool(m.is_watertight and m.is_winding_consistent)
        notes = []
        if not qa.get("passed", False) and reasons:
            notes.append("ct2mesh: " + "; ".join(reasons))
        if dropped:
            notes.append(f"kept the largest piece ({dropped} dropped)")
        if not usable:
            notes.append("not closed after the conversion")
        density = (lay.get("density") or {}).get("value") or 0.0
        fname = f"CT_{n}.obj"
        write_obj(os.path.join(out_dir, fname), m, f"CT_{n}", f"{n.replace('_', ' ').capitalize()} (CT {case_id})",
                  f"ct2mesh {case_id}/{lay['files']['stl']}, RAS -> BodyParts3D frame, shift {report['shift_mm']} mm")
        vol = abs(m.volume) / 1000.0 if m.is_watertight else 0.0
        rows.append([n, fname, f"{density:.4f}", f"{vol:.1f}", str(len(m.faces)), "1" if m.is_watertight else "0",
                     str(dropped), "1" if qa.get("passed") else "0", "1" if usable else "0", "; ".join(notes)])
        report["layers"][n] = {"faces": int(len(m.faces)), "volume_cm3": round(vol, 1), "dropped_pieces": dropped,
                               "usable": usable, "note": "; ".join(notes),
                               "bounds_mm": [np.round(m.bounds[0], 1).tolist(), np.round(m.bounds[1], 1).tolist()]}

    with open(os.path.join(out_dir, "surgeo_patient.tsv"), "w", encoding="utf-8", newline="\n") as f:
        f.write(f"# case\t{case_id}\n# source\t{os.path.abspath(case_dir)}\n# anchor\t{anchor}\t{anchor_id}\n")
        f.write("# shift_mm\t" + "\t".join(f"{s:.3f}" for s in shift) + "\n")
        f.write("layer\tfile\tdensity\tvolume_cm3\tfaces\twatertight\tdropped_pieces\tct_qa_passed\tusable\tnote\n")
        for r in rows:
            f.write("\t".join(r) + "\n")
    with open(os.path.join(out_dir, "conversion_report.json"), "w", encoding="utf-8") as f:
        json.dump(report, f, indent=1)
    return report


def main(argv=None) -> int:
    ap = argparse.ArgumentParser(description=__doc__.split("\n\n")[0])
    ap.add_argument("case_dir", help="ct2mesh case folder (manifest.json, meshes/)")
    ap.add_argument("-o", "--out", help="output folder (default SampleModels/CtPatients/<case>)")
    ap.add_argument("--layers", default=",".join(DEFAULT_LAYERS))
    ap.add_argument("--anchor", default="gallbladder:FJ2817", help="LAYER:BP3D_ID whose centres are put together")
    ap.add_argument("--catalog", default=os.path.join(ROOT, "Assets", "Surgeo", "Generated", "BodyParts3D", "BodyPartCatalog.tsv"))
    a = ap.parse_args(argv)
    anchor, anchor_id = a.anchor.split(":", 1)
    out = a.out or os.path.join(ROOT, "SampleModels", "CtPatients", os.path.basename(os.path.normpath(a.case_dir)))
    rep = convert(a.case_dir, out, [s.strip() for s in a.layers.split(",") if s.strip()], anchor, anchor_id, a.catalog)
    print(f"case {rep['case']}: {len(rep['layers'])} organs to {out}, shift {rep['shift_mm']} mm"
          + (f", not in the case: {', '.join(rep['missing_layers'])}" if rep["missing_layers"] else ""))
    for n, l in rep["layers"].items():
        print(f"  {n:20s} {l['volume_cm3']:8.1f} cm3  {'usable' if l['usable'] else 'NOT USABLE'}  {l['note']}")
    return 0


if __name__ == "__main__":
    sys.exit(main())
