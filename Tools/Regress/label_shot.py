#!/usr/bin/env python3
"""Draw the organ labels of a step still onto a copy of it.

A run with -surgeo-shot-labels 1 writes, next to each step still NN_name.png, a NN_name.labels.json (ShotLabels.cs): the organs and
instruments seen in it, each with its name and its centre in pixels (x from the left, y from the top). This draws each name at its
centre (a dot and the name on a dark box) onto a copy, NN_name_labels.png, next to the still. The still itself is not changed.

Usage:
    python Tools/Regress/label_shot.py PNG_OR_FOLDER [PNG_OR_FOLDER ...] [--min-share 0.01] [--out FOLDER]

A folder: every *.png in it that has a .labels.json (and is not itself a *_labels.png).
"""
import argparse
import glob
import json
import os
import sys

from PIL import Image, ImageDraw, ImageFont

COLORS = [(255, 230, 0), (0, 230, 255), (255, 120, 200), (140, 255, 120), (255, 160, 60), (180, 160, 255), (255, 255, 255)]


def font_of(size):
    for name in ("arial.ttf", "DejaVuSans.ttf", "LiberationSans-Regular.ttf"):
        try:
            return ImageFont.truetype(name, size)
        except OSError:
            pass
    try:
        return ImageFont.load_default(size=size)
    except TypeError:
        return ImageFont.load_default()


def overlaps(a, b):
    return not (a[2] <= b[0] or b[2] <= a[0] or a[3] <= b[1] or b[3] <= a[1])


def label_one(png, min_share, out_dir):
    stem = os.path.splitext(png)[0]
    js = stem + ".labels.json"
    if not os.path.exists(js):
        print("no labels for", png)
        return None
    with open(js, "r", encoding="utf-8") as f:
        data = json.load(f)
    img = Image.open(png).convert("RGB")
    sx = img.width / float(data.get("width") or img.width)
    sy = img.height / float(data.get("height") or img.height)
    draw = ImageDraw.Draw(img)
    fnt = font_of(max(11, int(img.height / 40)))
    placed = []
    organs = [o for o in data.get("organs", []) if float(o.get("share", 0)) >= min_share]
    for i, o in enumerate(organs):
        x, y = float(o["x"]) * sx, float(o["y"]) * sy
        col = COLORS[i % len(COLORS)]
        r = max(3, int(img.height / 160))
        draw.ellipse((x - r, y - r, x + r, y + r), fill=col, outline=(0, 0, 0))
        text = o["name"] + ("  [tool]" if o.get("kind") == "tool" else "") + "  " + ("%.0f" % (100 * float(o.get("share", 0)))) + " %"
        tb = draw.textbbox((0, 0), text, font=fnt)
        tw, th = tb[2] - tb[0], tb[3] - tb[1]
        # beside the dot; moved down (then up) in steps of a line while it overlaps a label already placed
        box = None
        for k in range(0, 24):
            dy = (k // 2 + 1) * (th + 4) * (1 if k % 2 == 0 else -1) if k > 0 else 0
            bx = min(max(2, x + r + 4), img.width - tw - 6)
            by = min(max(2, y - th / 2 + dy), img.height - th - 6)
            cand = (bx - 3, by - 2, bx + tw + 3, by + th + 4)
            if not any(overlaps(cand, p) for p in placed):
                box = cand
                break
        if box is None:
            box = cand
        if abs((box[1] + box[3]) / 2 - y) > th:
            draw.line((x, y, box[0], (box[1] + box[3]) / 2), fill=col, width=1)
        draw.rectangle(box, fill=(0, 0, 0))
        draw.text((box[0] + 3, box[1] + 2 - tb[1]), text, fill=col, font=fnt)
        placed.append(box)
    if not organs:
        note = data.get("note") or "no organs listed"
        draw.text((8, 8), note, fill=(255, 255, 255), font=fnt)
    out = os.path.join(out_dir or os.path.dirname(png), os.path.basename(stem) + "_labels.png")
    img.save(out)
    print(out, len(organs), "labels")
    return out


def main():
    ap = argparse.ArgumentParser(description=__doc__, formatter_class=argparse.RawDescriptionHelpFormatter)
    ap.add_argument("paths", nargs="+")
    ap.add_argument("--min-share", type=float, default=0.0, help="leave out what fills less than this share of the rays (0 to 1)")
    ap.add_argument("--out", default=None, help="folder for the labelled copies (default: next to each still)")
    a = ap.parse_args()
    pngs = []
    for p in a.paths:
        if os.path.isdir(p):
            pngs += [q for q in sorted(glob.glob(os.path.join(p, "*.png"))) if not q.endswith("_labels.png") and os.path.exists(os.path.splitext(q)[0] + ".labels.json")]
        else:
            pngs.append(p)
    if a.out:
        os.makedirs(a.out, exist_ok=True)
    done = [label_one(p, a.min_share, a.out) for p in pngs]
    return 0 if any(done) else 1


if __name__ == "__main__":
    sys.exit(main())
