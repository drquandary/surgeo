"""build_patient.py -- one command from a CT scan to a Surgeo patient (Phase 3a of Docs/PLAN-ONE-WORLD.md).

    python Tools/Patient/build_patient.py SCAN [--name NAME] [--seg-dir DIR] [--ct2mesh DIR] [--work DIR]
                                         [--layers liver,gallbladder,...] [--anchor gallbladder:FJ2817]

SCAN is a CT (.nii/.nii.gz, a DICOM folder or a .zip), or a folder holding ct.nii.gz and segmentations/ (the
TotalSegmentator dataset's layout: its own segmentations are used, no model is run).

Steps:
  1. ct2mesh (C:\\Users\\jeffr\\ct2mesh) with the per-organ surgical layers (Tools/Patient/ct2mesh_surgical.yaml merged
     onto ct2mesh's defaults): segmentation (the given masks, or TotalSegmentator when installed), one closed surface
     per organ, density from Hounsfield units, a QA verdict per organ.
  2. Tools/CtPatient/ct_case_to_surgeo.py: RAS to the BodyParts3D frame, the anchor organ onto the atlas's, each organ's
     largest piece, SampleModels/CtPatients/NAME/ (OBJ per organ, surgeo_patient.tsv, conversion_report.json).
  3. QA: patient_report.json and patient_preview.png in the patient folder: which organs came from the scan and are
     usable, which fall back to the atlas, and the organ volumes against the atlas's.

Then a scene: regress_run.py / the Surgeo MCP server build the lap scenes with -surgeo-patient SampleModels/CtPatients/NAME.
"""
from __future__ import annotations

import argparse
import copy
import json
import os
import subprocess
import sys

import yaml

HERE = os.path.dirname(os.path.abspath(__file__))
ROOT = os.path.abspath(os.path.join(HERE, "..", ".."))
DEFAULT_LAYERS = "liver,gallbladder,stomach,duodenum,pancreas,spleen,kidney_left,kidney_right,adrenal_gland_left,adrenal_gland_right"
CATALOG = os.path.join(ROOT, "Assets", "Surgeo", "Generated", "BodyParts3D", "BodyPartCatalog.tsv")
# the atlas parts each CT organ stands in for (volumes compared in the report)
ATLAS = {"gallbladder": ["FJ2817"], "spleen": None, "stomach": None, "pancreas": None, "liver": None}


def deep_merge(base, over):
    out = copy.deepcopy(base)
    for k, v in (over or {}).items():
        out[k] = deep_merge(out[k], v) if isinstance(v, dict) and isinstance(out.get(k), dict) else copy.deepcopy(v)
    return out


def surgical_config(ct2mesh: str, work: str) -> str:
    with open(os.path.join(ct2mesh, "config", "default.yaml"), encoding="utf-8") as f:
        base = yaml.safe_load(f)
    with open(os.path.join(HERE, "ct2mesh_surgical.yaml"), encoding="utf-8") as f:
        over = yaml.safe_load(f)
    out = os.path.join(work, "ct2mesh_surgical_full.yaml")
    with open(out, "w", encoding="utf-8", newline="\n") as f:
        yaml.safe_dump(deep_merge(base, over), f, sort_keys=False)
    return out


def run_ct2mesh(ct2mesh: str, scan: str, seg: str | None, out: str, cfg: str, name: str) -> None:
    args = ["run", "-i", scan, "-o", out, "-c", cfg, "--case-id", name]
    if seg:
        args += ["--backend", "mock", "--seg-dir", seg]
    else:
        args += ["--backend", "local"]
    env = dict(os.environ, PYTHONPATH=os.path.join(ct2mesh, "src") + os.pathsep + os.environ.get("PYTHONPATH", ""),
               PYTHONIOENCODING="utf-8", PYTHONUTF8="1")
    code = "import sys; from ct2mesh.cli import cli; cli(sys.argv[1:])"
    r = subprocess.run([sys.executable, "-c", code] + args, env=env, cwd=ct2mesh)
    if r.returncode != 0 or not os.path.exists(os.path.join(out, "manifest.json")):
        raise SystemExit("ct2mesh failed (exit %d); see %s" % (r.returncode, out))


def atlas_volumes() -> dict:
    """cm3 of each atlas part by name (BodyPartCatalog.tsv), summed per name."""
    vols = {}
    if not os.path.exists(CATALOG):
        return vols
    with open(CATALOG, encoding="utf-8") as f:
        head = f.readline().rstrip("\n").split("\t")
        col = {n: i for i, n in enumerate(head)}
        for line in f:
            v = line.rstrip("\n").split("\t")
            try:
                vols[v[col["name"]].lower()] = vols.get(v[col["name"]].lower(), 0.0) + float(v[col["volume_cm3"]] or 0)
            except (ValueError, IndexError):
                pass
    return vols


def preview(patient: str, out_png: str, name: str = "") -> bool:
    """Three views (front, side, top) of the organ surfaces' vertices, coloured by organ."""
    try:
        import matplotlib
        matplotlib.use("Agg")
        import matplotlib.pyplot as plt
        import numpy as np
    except ImportError:
        return False
    objs = sorted(f for f in os.listdir(patient) if f.endswith(".obj"))
    fig, ax = plt.subplots(1, 3, figsize=(15, 5.5))
    cmap = plt.get_cmap("tab20")
    for k, fn in enumerate(objs):
        pts = []
        with open(os.path.join(patient, fn), encoding="utf-8") as f:
            for line in f:
                if line.startswith("v "):
                    pts.append([float(x) for x in line.split()[1:4]])
        if not pts:
            continue
        p = np.asarray(pts)[:: max(1, len(pts) // 4000)]
        c = cmap(k % 20)
        lab = fn[3:-4]
        ax[0].scatter(p[:, 0], p[:, 2], s=0.3, color=c, label=lab)
        ax[1].scatter(p[:, 1], p[:, 2], s=0.3, color=c)
        ax[2].scatter(p[:, 0], p[:, 1], s=0.3, color=c)
    for a, t in zip(ax, ("front (x left, z up)", "side (y back, z up)", "top (x left, y back)")):
        a.set_title(t); a.set_aspect("equal"); a.tick_params(labelsize=7)
    ax[0].legend(markerscale=12, fontsize=7, loc="upper left")
    fig.suptitle((name or os.path.basename(patient)) + ": CT organs in the BodyParts3D frame (mm)")
    fig.tight_layout()
    fig.savefig(out_png, dpi=90)
    plt.close(fig)
    return True


def main(argv=None) -> int:
    ap = argparse.ArgumentParser(description=__doc__.split("\n\n")[0])
    ap.add_argument("scan")
    ap.add_argument("--name", default=None, help="patient name (default: the scan's folder or file name)")
    ap.add_argument("--seg-dir", default=None, help="TotalSegmentator masks (default: SCAN/segmentations when it exists)")
    ap.add_argument("--ct2mesh", default=r"C:\Users\jeffr\ct2mesh")
    ap.add_argument("--work", default=r"D:\SurgeoData\patients_work")
    ap.add_argument("--layers", default=DEFAULT_LAYERS)
    ap.add_argument("--anchor", default="gallbladder:FJ2817")
    ap.add_argument("--anchor-at", default="centre", choices=["centre", "neck"],
                    help="the CT goes onto the atlas by the gall bladder's centre (default) or its neck (the cystic duct "
                         "then has the atlas's length)")
    ap.add_argument("--reuse", nargs="?", const="", default=None, metavar="NAME",
                    help="keep the ct2mesh meshes already in the work folder (of patient NAME: another build of one scan)")
    ap.add_argument("--out", default=None, help="patient folder (default SampleModels/CtPatients/NAME)")
    a = ap.parse_args(argv)

    scan, seg = a.scan, a.seg_dir
    if os.path.isdir(scan) and os.path.exists(os.path.join(scan, "ct.nii.gz")):
        if not seg and os.path.isdir(os.path.join(scan, "segmentations")):
            seg = os.path.join(scan, "segmentations")
        scan = os.path.join(scan, "ct.nii.gz")
    name = a.name or os.path.basename(os.path.normpath(a.scan)).replace(".nii.gz", "").replace(".nii", "")
    if not seg:
        try:
            import totalsegmentator  # noqa: F401
        except ImportError:
            raise SystemExit("no masks given and TotalSegmentator is not installed: pip install TotalSegmentator "
                             "(GPU torch), or pass --seg-dir with its masks")
    work = os.path.join(a.work, name)
    os.makedirs(work, exist_ok=True)
    cfg = surgical_config(a.ct2mesh, work)
    meshdir = os.path.join(work, "ct2mesh")
    print("[1/3] ct2mesh: %s -> %s (%s)" % (scan, meshdir, "masks " + seg if seg else "TotalSegmentator"), flush=True)
    if a.reuse is not None:
        meshdir = os.path.join(a.work, a.reuse or name, "ct2mesh")
    if a.reuse is not None and os.path.exists(os.path.join(meshdir, "manifest.json")):
        print("      reusing " + meshdir, flush=True)
    else:
        run_ct2mesh(a.ct2mesh, scan, seg, meshdir, cfg, name)

    patient = a.out or os.path.join(ROOT, "SampleModels", "CtPatients", name)
    print("[2/3] to the Surgeo frame: " + patient, flush=True)
    sys.path.insert(0, os.path.join(ROOT, "Tools", "CtPatient"))
    import ct_case_to_surgeo as conv  # noqa: E402
    anchor, anchor_id = a.anchor.split(":", 1)
    rep = conv.convert(meshdir, patient, [s.strip() for s in a.layers.split(",") if s.strip()], anchor, anchor_id, CATALOG,
                       a.anchor_at)

    print("[3/3] QA", flush=True)
    with open(os.path.join(meshdir, "manifest.json"), "rb") as f:
        man = json.loads(f.read().decode("utf-8", "replace"))
    atlas = atlas_volumes()
    organs = {}
    for n, l in rep["layers"].items():
        ref = atlas.get({"gallbladder": "gallbladder", "kidney_left": "left kidney", "kidney_right": "right kidney"}.get(n, n.replace("_", " ")), 0.0)
        organs[n] = {"from_scan": True, "usable": l["usable"], "volume_cm3": l["volume_cm3"], "atlas_cm3": round(ref, 1) if ref else None,
                     "ratio_to_atlas": round(l["volume_cm3"] / ref, 2) if ref else None, "note": l["note"]}
    for n in rep["missing_layers"]:
        organs[n] = {"from_scan": False, "usable": False, "note": "not in the scan's segmentation: the atlas part stays"}
    report = {
        "patient": name, "scan": os.path.abspath(scan), "segmentation": seg or "TotalSegmentator (local)",
        "shift_mm": rep["shift_mm"], "anchor": rep["anchor"], "neck": rep.get("neck"), "organs": organs,
        "from_scan_usable": sorted(k for k, v in organs.items() if v.get("usable")),
        "atlas_fallback": sorted(k for k, v in organs.items() if not v.get("usable")),
        "not_from_any_ct": ["cystic duct", "cystic artery", "common bile duct", "Calot's peritoneum", "omentum",
                            "mesentery", "abdominal wall lining"],
        "ct2mesh_qa": {l["name"]: (l.get("qa") or {}).get("passed") for l in man.get("layers", [])},
    }
    with open(os.path.join(patient, "patient_report.json"), "w", encoding="utf-8") as f:
        json.dump(report, f, indent=1)
    shot = preview(patient, os.path.join(patient, "patient_preview.png"), name)
    print("patient %s: %d organs from the scan usable (%s); atlas fallback: %s%s" % (
        name, len(report["from_scan_usable"]), ", ".join(report["from_scan_usable"]), ", ".join(report["atlas_fallback"]) or "none",
        "; preview patient_preview.png" if shot else ""))
    return 0


if __name__ == "__main__":
    sys.exit(main())
