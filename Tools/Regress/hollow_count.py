#!/usr/bin/env python
"""Count the hollow-probe colours in a folder of screenshots (-surgeo-hollow-probe 1).

Green   (G > 150, G > 2R, G > 2B)      : a world organ's skin seen from inside (DissectWorld.compute SkinWorld).
Magenta (R > 150, B > 150, G < R/2)    : a static organ's skin seen from inside (DissectSplat.compute SkinStatic).
Only pixels inside the scope circle count: centred, radius = RADIUS * half the shorter side (default 1.0).

usage: hollow_count.py <shots dir> [--radius 1.0] [--out hollow.json]
Prints a table and writes hollow.json (in the shots dir unless --out). Needs Pillow and numpy.
"""
import argparse, glob, json, os, sys
import numpy as np
from PIL import Image


def count(path, radius):
    im = np.asarray(Image.open(path).convert("RGB")).astype(np.int32)
    h, w = im.shape[:2]
    yy, xx = np.mgrid[0:h, 0:w]
    r = radius * min(h, w) / 2.0
    scope = (xx - (w - 1) / 2.0) ** 2 + (yy - (h - 1) / 2.0) ** 2 <= r * r
    R, G, B = im[..., 0], im[..., 1], im[..., 2]
    green = scope & (G > 150) & (G > 2 * R) & (G > 2 * B)
    magenta = scope & (R > 150) & (B > 150) & (G < R / 2)
    cyan = scope & (G > 150) & (B > 150) & (R < G / 3)
    blue = scope & (B > 150) & (R < B / 3) & (G < B / 3)
    return int(green.sum()), int(magenta.sum()), int(cyan.sum()), int(blue.sum()), int(scope.sum())


def main():
    ap = argparse.ArgumentParser()
    ap.add_argument("shots")
    ap.add_argument("--radius", type=float, default=1.0)
    ap.add_argument("--out", default=None)
    a = ap.parse_args()
    files = sorted(glob.glob(os.path.join(a.shots, "*.png")))
    if not files:
        print("hollow_count: no PNG in " + a.shots)
        return 1
    rows = []
    print("%-40s %8s %8s %8s %8s" % ("screenshot", "green", "magenta", "cyan", "blue"))
    for f in files:
        g, m, c, b, n = count(f, a.radius)
        rows.append({"file": f, "green": g, "magenta": m, "cyan": c, "blue": b, "scope_px": n})
        print("%-40s %8d %8d %8d %8d" % (os.path.basename(f)[:40], g, m, c, b))
    tg, tm = sum(r["green"] for r in rows), sum(r["magenta"] for r in rows)
    tc, tb = sum(r["cyan"] for r in rows), sum(r["blue"] for r in rows)
    print("%-40s %8d %8d %8d %8d" % ("TOTAL (%d shots)" % len(rows), tg, tm, tc, tb))
    out = a.out or os.path.join(a.shots, "hollow.json")
    with open(out, "w", newline="\n") as fh:
        json.dump({"shots": rows, "green_total": tg, "magenta_total": tm, "cyan_total": tc, "blue_total": tb}, fh, indent=1)
        fh.write("\n")
    print("wrote " + out)
    return 0


if __name__ == "__main__":
    sys.exit(main())
