#!/usr/bin/env python3
"""Side by side video of two recorded runs of the same case, lined up step by step.

    side_by_side.py BEFORE AFTER CASE OUT.mp4 [--left-label TEXT] [--right-label TEXT] [--root DIR]

BEFORE and AFTER are run tags under the regress root (D:/SurgeoArchive/regress) with video/frame_*.jpg and
shots_<CASE>/NN_*.png (CASE as in the shots folder's name, e.g. data_left_adrenalectomy). Each step's screenshot
time marks where that step ends in each run's frames; between two marks the BEFORE run is stretched to the AFTER
run's length, so the same step plays on both sides at once. The output follows the AFTER run frame for frame
(10 fps when it was recorded with -surgeo-record-every 3 at 30 fps).

Also writes OUT.map.tsv (output frame, before frame, after frame; the run tags in the header): flag.py takes
the side by side video with --side left|right and finds the run and frame there.
"""
import argparse
import bisect
import glob
import os
import subprocess

from PIL import Image, ImageDraw, ImageFont


def load(root, run, case):
    fr = sorted(glob.glob(os.path.join(root, run, "video", "frame_*.jpg")))
    ft = [os.path.getmtime(p) for p in fr]
    steps = {}
    for p in glob.glob(os.path.join(root, run, "shots_" + case, "[0-9][0-9]_*.png")):
        k = int(os.path.basename(p)[:2])
        i = min(len(ft) - 1, bisect.bisect_left(ft, os.path.getmtime(p)))
        steps[k] = (i, os.path.basename(p)[3:-4].replace("_", " "))
    return fr, steps


def main():
    ap = argparse.ArgumentParser()
    ap.add_argument("before"); ap.add_argument("after"); ap.add_argument("case"); ap.add_argument("out")
    ap.add_argument("--left-label", default=None); ap.add_argument("--right-label", default=None)
    ap.add_argument("--root", default="D:/SurgeoArchive/regress"); ap.add_argument("--fps", type=float, default=10.0)
    a = ap.parse_args()
    fb, sb = load(a.root, a.before, a.case)
    fa, sa = load(a.root, a.after, a.case)
    if not fb or not fa:
        raise SystemExit("no frames")
    keys = sorted(set(sb) & set(sa))
    ka = [0] + [sa[k][0] for k in keys] + [len(fa) - 1]
    kb = [0] + [sb[k][0] for k in keys] + [len(fb) - 1]
    names = ["start"] + [sa[k][1] for k in keys] + ["end"]
    W, H, T = 960, 540, 44
    f = ImageFont.truetype("arial.ttf", 24); fs = ImageFont.truetype("arial.ttf", 22)
    lb, la = a.left_label or "BEFORE: " + a.before, a.right_label or "AFTER: " + a.after
    ff = subprocess.Popen(["ffmpeg", "-loglevel", "error", "-y", "-f", "rawvideo", "-pix_fmt", "rgb24", "-s", "%dx%d" % (2 * W, H + 2 * T),
                           "-r", str(a.fps), "-i", "-", "-c:v", "libx264", "-crf", "24", "-pix_fmt", "yuv420p", a.out], stdin=subprocess.PIPE)
    mp = ["out_frame\tbefore_frame\tafter_frame\t# before=%s after=%s case=%s fps=%g" % (a.before, a.after, a.case, a.fps)]
    for i in range(len(fa)):
        s = min(max(0, bisect.bisect_right(ka, i) - 1), len(ka) - 2)
        a0, a1, b0, b1 = ka[s], ka[s + 1], kb[s], kb[s + 1]
        j = max(0, min(len(fb) - 1, b0 + (round((i - a0) * (b1 - b0) / (a1 - a0)) if a1 > a0 else 0)))
        o = Image.new("RGB", (2 * W, H + 2 * T), (0, 0, 0)); d = ImageDraw.Draw(o)
        o.paste(Image.open(fb[j]).convert("RGB").resize((W, H)), (0, T)); o.paste(Image.open(fa[i]).convert("RGB").resize((W, H)), (W, T))
        d.text((10, 10), lb, fill=(255, 120, 120), font=f); d.text((W + 10, 10), la, fill=(120, 255, 120), font=f)
        d.text((10, H + T + 10), "step: " + names[s], fill=(255, 255, 0), font=fs)
        ff.stdin.write(o.tobytes())
        mp.append("%d\t%d\t%d" % (i, j, i))
    ff.stdin.close(); ff.wait()
    with open(a.out + ".map.tsv", "w", newline="\n") as fh:
        fh.write("\n".join(mp) + "\n")
    print(a.out, len(fa), "frames;", len(keys), "steps aligned; map", a.out + ".map.tsv")


if __name__ == "__main__":
    main()
