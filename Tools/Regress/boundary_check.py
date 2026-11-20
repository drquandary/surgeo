"""Option C's boundary: the clean path's files may not name the old soft-body layer's classes.

    python Tools/Regress/boundary_check.py

The clean path (the tissue handle, the data tissues, the surgeon's verbs on them) talks to tissue only through ITissue.
Files listed in Tools/Regress/clean_path.txt (paths from the repo root, one a line, # for comments) are scanned for the
old layer's type names; exit 1 and the lines found when any is named. Run it with csc_check.py before each commit.
"""
import os, re, sys

ROOT = os.path.abspath(os.path.join(os.path.dirname(__file__), "..", ".."))
OLD = ["SoftBodyObject", "SoftBodyState", "LayeredTissueBody", "LayeredTissueModel", "LayeredTissueRenderer", "SolidTissueBody",
       "SolidTissueModel", "CuttableObject", "AttachmentConstraintData", "SheetAnchors", "Ligature", "TissueBed",
       "SoftBodyRestSupport", "VolumetricOrganBody", "BladeSweep"]
PAT = re.compile(r"\b(" + "|".join(OLD) + r")\b")


def clean_files():
    listed = os.path.join(os.path.dirname(__file__), "clean_path.txt")
    out = []
    for line in open(listed, encoding="utf-8"):
        line = line.split("#", 1)[0].strip()
        if line: out.append(line)
    return out


def main():
    bad = 0
    for rel in clean_files():
        path = os.path.join(ROOT, rel)
        if not os.path.exists(path):
            print("missing:", rel); bad += 1; continue
        for n, text in enumerate(open(path, encoding="utf-8"), 1):
            code = text.split("//", 1)[0]
            m = PAT.search(code)
            if m: print(f"{rel}:{n}: names {m.group(1)}: {text.strip()[:120]}"); bad += 1
    print("boundary:", "clean" if bad == 0 else f"{bad} lines name the old layer")
    return 1 if bad else 0


if __name__ == "__main__":
    sys.exit(main())
