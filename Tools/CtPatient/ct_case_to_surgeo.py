"""ct_case_to_surgeo.py -- a ct2mesh case (CT scan -> one surface per organ) as a Surgeo patient.

ct2mesh (https://github.com/drquandary/ct2mesh) writes one STL per organ in RAS+ millimetres (x to the patient's
right, y anterior, z superior) and a manifest.json with each layer's density and QA verdict. Surgeo's anatomy is
BodyParts3D: millimetres, x to the patient's left, y posterior, z superior. RAS to BodyParts3D is a half turn about z
(x and y negated): nothing is mirrored and the triangles keep their order. Checked on case s1086: the liver lands on
the patient's right, the stomach on the left.

The CT is then moved onto the BodyParts3D body by one translation: the anchor organ's centre onto the same BodyParts3D
part's centre (default the gall bladder, FJ2817, read from BodyPartCatalog.tsv). No scaling: the organs keep the
patient's sizes.

With --anchor-at neck the anchor is the gall bladder's neck instead of its centre: the end of its long axis that
points the way the atlas's neck does from the atlas's gall bladder (the atlas's neck: its vertex nearest the cystic
duct, as the scene builder takes it), the middle of its last 8 mm. The scene builder joins the atlas's common hepatic
duct to the neck it finds, so with the centres put together a larger CT gall bladder reached its neck almost to the
duct and the cystic duct came out 11 to 15 mm long (the atlas's: 21 mm) and barely showed at the critical view
(patients s1233, s0461, s1336, s0912, 2026-11-19). The atlas's meshes are read from the Unity assets the catalog
builder wrote (Assets/Surgeo/Generated/BodyParts3D/Meshes, text YAML).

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


def read_unity_mesh(path: str) -> np.ndarray:
    """A Unity mesh asset (text YAML) as BodyParts3D millimetres: Unity (x, y, z) metres is BodyParts3D (x, z, y)."""
    t = open(path, encoding="utf-8").read()
    vd = t[t.index("m_VertexData:"):]
    count = int(vd.split("m_VertexCount:")[1].split()[0])
    stride = 0
    for blk in vd.split("m_Channels:")[1].split("m_DataSize:")[0].split("- stream:")[1:]:
        f = dict(l.strip().split(": ", 1) for l in blk.strip().splitlines()[1:] if ": " in l)
        if int(f.get("dimension", 0)) > 0 and int(blk.split()[0]) == 0:
            # Unity's VertexAttributeFormat sizes (Float32, Float16, UNorm8, SNorm8, UNorm16, SNorm16, UInt8, SInt8,
            # UInt16, SInt16, UInt32, SInt32): a lining's colours are UNorm8 (read as 4 bytes each its stride came to 40, not 28).
            size = [4, 2, 1, 1, 2, 2, 1, 1, 2, 2, 4, 4][int(f["format"])] * int(f["dimension"])
            stride = max(stride, int(f["offset"]) + size)
    raw = bytes.fromhex(vd.split("_typelessdata:")[1].split()[0])
    pos = np.frombuffer(raw[:count * stride], dtype=np.uint8).reshape(count, stride)[:, :12].copy().view(np.float32).reshape(count, 3)
    return np.stack([pos[:, 0], pos[:, 2], pos[:, 1]], axis=1).astype(np.float64) * 1000.0


def neck_cap(verts: np.ndarray, toward: np.ndarray, cap_mm: float = 8.0) -> np.ndarray:
    """The middle of the last cap_mm of a gall bladder along its long axis, at the end that points along toward."""
    c = verts.mean(axis=0)
    _, _, vt = np.linalg.svd(verts - c, full_matrices=False)
    a = vt[0] if np.dot(vt[0], toward) >= 0 else -vt[0]
    t = (verts - c) @ a
    return verts[t >= t.max() - cap_mm].mean(axis=0)


def atlas_neck(meshes_dir: str, gb_id: str = "FJ2817", duct_id: str = "FJ3080") -> tuple:
    """The atlas gall bladder's neck cap and the way it points from the gall bladder's centre (BodyParts3D mm)."""
    gb = read_unity_mesh(os.path.join(meshes_dir, gb_id + ".asset"))
    duct = read_unity_mesh(os.path.join(meshes_dir, duct_id + ".asset"))
    near = gb[np.argmin(np.linalg.norm(gb - duct.mean(axis=0), axis=1))]
    toward = near - gb.mean(axis=0)
    return neck_cap(gb, toward), toward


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


def convert(case_dir: str, out_dir: str, layers: list[str], anchor: str, anchor_id: str, catalog_tsv: str,
            anchor_at: str = "centre", meshes_dir: str = "") -> dict:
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
    neck_note = None
    if anchor_at == "neck":
        a_neck, toward = atlas_neck(meshes_dir or os.path.join(os.path.dirname(catalog_tsv), "Meshes"), anchor_id)
        c_neck = neck_cap(np.asarray(meshes[anchor].vertices), toward)
        by_neck = a_neck - c_neck
        neck_note = {"atlas_neck_mm": np.round(a_neck, 1).tolist(), "ct_neck_mm": np.round(c_neck, 1).tolist(),
                     "shift_by_centre_mm": np.round(shift, 1).tolist(),
                     "neck_minus_centre_mm": round(float(np.linalg.norm(by_neck - shift)), 1)}
        shift = by_neck

    os.makedirs(out_dir, exist_ok=True)
    case_id = man.get("case_id", os.path.basename(os.path.normpath(case_dir)))
    rows = []
    report = {"case": case_id, "source": os.path.abspath(case_dir), "anchor": [anchor, anchor_id, anchor_at],
              "shift_mm": [round(float(s), 3) for s in shift], "missing_layers": missing, "layers": {}}
    if neck_note:
        report["neck"] = neck_note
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
        f.write(f"# case\t{case_id}\n# source\t{os.path.abspath(case_dir)}\n# anchor\t{anchor}\t{anchor_id}\t{anchor_at}\n")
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
    ap.add_argument("--anchor-at", default="centre", choices=["centre", "neck"],
                    help="put the anchor's centres together (default) or the gall bladder's necks")
    ap.add_argument("--meshes", default="", help="the atlas's Unity mesh assets (default: Meshes next to the catalog)")
    ap.add_argument("--catalog", default=os.path.join(ROOT, "Assets", "Surgeo", "Generated", "BodyParts3D", "BodyPartCatalog.tsv"))
    a = ap.parse_args(argv)
    anchor, anchor_id = a.anchor.split(":", 1)
    out = a.out or os.path.join(ROOT, "SampleModels", "CtPatients", os.path.basename(os.path.normpath(a.case_dir)))
    rep = convert(a.case_dir, out, [s.strip() for s in a.layers.split(",") if s.strip()], anchor, anchor_id, a.catalog,
                  a.anchor_at, a.meshes)
    print(f"case {rep['case']}: {len(rep['layers'])} organs to {out}, shift {rep['shift_mm']} mm"
          + (f", not in the case: {', '.join(rep['missing_layers'])}" if rep["missing_layers"] else ""))
    if rep.get("neck"):
        print(f"  neck anchor: atlas neck {rep['neck']['atlas_neck_mm']}, CT neck {rep['neck']['ct_neck_mm']}, "
              f"{rep['neck']['neck_minus_centre_mm']} mm from the centre anchor")
    for n, l in rep["layers"].items():
        print(f"  {n:20s} {l['volume_cm3']:8.1f} cm3  {'usable' if l['usable'] else 'NOT USABLE'}  {l['note']}")
    return 0


if __name__ == "__main__":
    sys.exit(main())
