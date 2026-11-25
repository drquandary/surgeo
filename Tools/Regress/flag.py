#!/usr/bin/env python3
"""A dossier on one moment of a recorded run: what happened at 1:15 in the video.

    flag.py RUN TIME [--side left|right] [--window 2] [--root DIR] [--out DIR]

RUN   a run tag under the regress root (D:/SurgeoArchive/regress), a run folder, or a side by side video made by
      side_by_side.py (its .map.tsv gives the run and frame of --side; right is the AFTER run).
TIME  m:ss(.s) or seconds of the video, or fNNNN for a recorded frame.

Writes <run>/flag_<m-ss>/ with strip.jpg (the frames from WINDOW s before to WINDOW s after, every half second, the
moment framed in red) and dossier.md:
  - the procedure step, the frame, and with -surgeo-record-meta 1 the world's step, the game time, the camera, the
    instruments' tips and their distance from the camera;
  - the organs inside each other in the window: "MC sample" lines (-surgeo-record-meta with -surgeo-selfcheck), the
    worst particle pairs per pair of world organs and the world organs deeper in static ones; without them the
    self-check's per-step lines of that step (organ_pair, static_overlap, lens);
  - the lens's clearance in the window ("MC lens");
  - the log lines of the window, cut at the "REC frame" markers (-surgeo-record-meta), else the log of the whole
    step (from the previous step's screenshot to this step's), with the per-step timing noise left out.
"""
import argparse
import glob
import math
import os
import re

from PIL import Image, ImageDraw, ImageFont

# the lines that say what changed: tissue pushed aside, cut, clipped, grasped, torn, a static organ moved, the camera re-placed
EVENTS = re.compile(r"Organ give: push|Organ give: the lining off|re-merged .* moved up to (\d{2,}|[5-9])\.\d mm|cut across|blade sweeps|"
                    r"Dissect world: clip \d|clip snap|Clip follow|grasp|hold (on|off|slot)|torn|tear|let go|Scope clear view|far from rest")
NOISE = re.compile(r"long step \d+ before the GPU|main thread by part|\[Surgeo\] REC frame|\[Surgeo\] MC (lens|sample)|^\s*$|"
                   r"UnityEngine\.|^\(Filename:|Debug:Log")


def parse_time(t, fps):
    if t.startswith("f"):
        return int(t[1:])
    if ":" in t:
        m, s = t.split(":", 1)
        return int(round((int(m) * 60 + float(s)) * fps))
    return int(round(float(t) * fps))


def fmt(frame, fps):
    s = frame / fps
    return "%d:%04.1f" % (int(s // 60), s % 60)


def read_tsv(path):
    if not os.path.exists(path):
        return None
    lines = open(path, encoding="utf-8", errors="replace").read().splitlines()
    head = lines[0].split("\t")
    return [dict(zip(head, ln.split("\t"))) for ln in lines[1:] if ln.strip()]


def main():
    ap = argparse.ArgumentParser()
    ap.add_argument("run"); ap.add_argument("time")
    ap.add_argument("--side", choices=["left", "right"], default="right")
    ap.add_argument("--window", type=float, default=2.0)
    ap.add_argument("--fps", type=float, default=10.0)
    ap.add_argument("--root", default="D:/SurgeoArchive/regress")
    ap.add_argument("--out", default=None)
    a = ap.parse_args()

    fps = a.fps
    if a.run.lower().endswith(".mp4"):
        mp = open(a.run + ".map.tsv", encoding="utf-8").read().splitlines()
        tags = dict(kv.split("=", 1) for kv in mp[0].split("#", 1)[1].split())
        fps = float(tags.get("fps", fps))
        of = parse_time(a.time, fps)
        row = mp[1 + max(0, min(of, len(mp) - 2))].split("\t")
        run = tags["before"] if a.side == "left" else tags["after"]
        frame = int(row[1] if a.side == "left" else row[2])
        src = "%s %s side at %s (output frame %d)" % (os.path.basename(a.run), a.side, fmt(of, fps), of)
    else:
        run = a.run
        frame = parse_time(a.time, fps)
        src = "%s at %s" % (run, a.time)
    rd = run if os.path.isdir(run) else os.path.join(a.root, run)
    vd = os.path.join(rd, "video")
    frames = sorted(glob.glob(os.path.join(vd, "frame_*.jpg")))
    if not frames:
        raise SystemExit("no frames in " + vd)
    frame = max(0, min(frame, len(frames) - 1))
    w = int(round(a.window * fps))
    f0, f1 = max(0, frame - w), min(len(frames) - 1, frame + w)

    steps = read_tsv(os.path.join(vd, "frames.txt")) or []
    step = steps[frame]["step"] if frame < len(steps) else "?"
    meta = read_tsv(os.path.join(vd, "frames_meta.tsv"))
    m = meta[frame] if meta and frame < len(meta) else None
    ws0 = int(meta[f0]["world_step"]) if m else None
    ws1 = int(meta[f1]["world_step"]) if m else None

    out = a.out or os.path.join(rd, "flag_" + fmt(frame, fps).replace(":", "-"))
    os.makedirs(out, exist_ok=True)

    # the strip: every half second across the window, the moment framed in red
    pick = sorted(set(list(range(f0, f1 + 1, max(1, int(round(fps / 2))))) + [frame]))
    tw, th = 480, 270
    cols = 3
    rows = int(math.ceil(len(pick) / cols))
    strip = Image.new("RGB", (cols * tw, rows * th), (0, 0, 0))
    dr = ImageDraw.Draw(strip)
    ft = ImageFont.truetype("arial.ttf", 20)
    for k, fi in enumerate(pick):
        x, y = (k % cols) * tw, (k // cols) * th
        strip.paste(Image.open(frames[fi]).convert("RGB").resize((tw, th)), (x, y))
        dr.text((x + 6, y + 4), "%s  f%d" % (fmt(fi, fps), fi), fill="yellow", font=ft)
        if fi == frame:
            dr.rectangle([x + 1, y + 1, x + tw - 2, y + th - 2], outline="red", width=4)
    strip.save(os.path.join(out, "strip.jpg"), quality=88)

    logs = glob.glob(os.path.join(rd, "lprobe_*.log"))
    lines = open(logs[0], encoding="utf-8", errors="replace").read().splitlines() if logs else []

    # the log lines of the window: REC markers, else the whole step
    cut = "none"
    lo, hi = 0, 0
    rec = [(i, int(mm.group(1))) for i, ln in enumerate(lines) for mm in [re.search(r"\[Surgeo\] REC frame (\d+)", ln)] if mm]
    if rec:
        before = [i for i, fr in rec if fr <= f0]
        after = [i for i, fr in rec if fr >= f1]
        lo = before[-1] if before else 0
        hi = after[0] if after else len(lines)
        cut = "REC markers, frames %d to %d" % (f0, f1)
    else:
        num = re.match(r"step (\d+)", step)
        shots = [(i, int(mm.group(1))) for i, ln in enumerate(lines) for mm in [re.search(r"step screenshot .*[\\/](\d\d)_[^\\/]*\.png", ln)] if mm]
        if num and shots:
            n = int(num.group(1))
            prev = [i for i, k in shots if k < n]
            this = [i for i, k in shots if k == n]
            lo = prev[-1] if prev else 0
            hi = this[0] if this else len(lines)
            cut = "the whole step %d (no REC markers: recorded without -surgeo-record-meta 1)" % n
    excerpt = [ln for ln in lines[lo:hi] if not NOISE.search(ln)]

    # organs inside each other
    pairs, static, lens = {}, {}, []
    if m:
        for ln in lines:
            mm = re.search(r"\[Surgeo\] MC sample world_step=(\d+) pairs=(.*) static=(.*)$", ln)
            if mm and ws0 - 10 <= int(mm.group(1)) <= ws1 + 10:
                for part in mm.group(2).split("; "):
                    q = re.match(r"(.*) n=(\d+) mm=([\d.]+)$", part)
                    if q:
                        n0, d0 = pairs.get(q.group(1), (0, 0.0))
                        pairs[q.group(1)] = (max(n0, int(q.group(2))), max(d0, float(q.group(3))))
                for part in mm.group(3).split("; "):
                    q = re.match(r"(.*) n=(\d+) mm=([\d.]+)$", part)
                    if q:
                        n0, d0 = static.get(q.group(1), (0, 0.0))
                        static[q.group(1)] = (max(n0, int(q.group(2))), max(d0, float(q.group(3))))
            ml = re.search(r"\[Surgeo\] MC lens world_step=(\d+) mm=([\d.-]+) organ='(.*)'", ln)
            if ml and ws0 - 10 <= int(ml.group(1)) <= ws1 + 10:
                lens.append((float(ml.group(2)), ml.group(3)))
    stepname = re.sub(r"^step \d+ ", "", step)
    perstep = [ln.split("SELFCHECK ", 1)[1] for ln in lines if "SELFCHECK" in ln and ("step='" + stepname + "'") in ln
               and re.search(r"SELFCHECK (organ_pair|static_overlap|lens) ", ln)]

    md = ["# Flag: %s" % src, "", "![strip](strip.jpg)", "",
          "- run: `%s`, recorded frame %d (%s of its video), window %s to %s" % (rd, frame, fmt(frame, fps), fmt(f0, fps), fmt(f1, fps)),
          "- procedure step: **%s**" % step]
    if m:
        md.append("- world step %s (window %d to %d), game time %s s" % (m["world_step"], ws0, ws1, m["game_s"]))
        cam = [float(m[k]) for k in ("cam_x", "cam_y", "cam_z")]
        md.append("- camera at (%.4f, %.4f, %.4f) facing (%s, %s, %s)" % (cam[0], cam[1], cam[2], m["fwd_x"], m["fwd_y"], m["fwd_z"]))
        parked = 0
        for t in filter(None, m.get("tips", "").split("|")):
            name, xyz = t.split("@")
            p = [float(v) for v in xyz.split(",")]
            dist = 1000 * math.dist(p, cam)
            if dist > 300:
                parked += 1
                continue
            md.append("  - %s tip at (%.4f, %.4f, %.4f), %.0f mm from the camera" % (name, p[0], p[1], p[2], dist))
        if parked:
            md.append("  - (%d more instruments over 300 mm away: parked outside)" % parked)
    else:
        md.append("- no frames_meta.tsv (recorded without -surgeo-record-meta 1): no world step, camera or tips")
    md += ["", "## Organs inside each other"]
    if m and (pairs or static):
        md.append("World organ pairs, the most particle pairs closer than half a spacing in any sample of the window (n) and the deepest (mm):")
        for k, (n, d) in sorted(pairs.items(), key=lambda kv: -kv[1][0])[:10]:
            md.append("- %s: n %d, %.2f mm" % (k, n, d))
        if static:
            md.append("World organs deeper in a static organ than their baseline:")
            for k, (n, d) in sorted(static.items(), key=lambda kv: -kv[1][0]):
                md.append("- %s: %d particles, %.2f mm" % (k, n, d))
    elif m:
        md.append("No MC sample lines in the window (was -surgeo-selfcheck on?).")
    else:
        md.append("No per-moment samples; the self-check's lines for the whole step:")
        md += ["- " + ln for ln in perstep] or ["- none found"]
    if lens:
        worst = min(lens)
        md += ["", "Lens clearance in the window: least %.1f mm (%s), %d samples." % (worst[0], worst[1], len(lens))]
    events = [ln for ln in excerpt if EVENTS.search(ln)]
    md += ["", "## Key events in the window (%d)" % len(events), ""]
    md += ["- " + ln.replace("[Surgeo] ", "")[:300] for ln in events[:40]] or ["- none"]
    md += ["", "## Log (%s, %d lines, timing noise left out)" % (cut, len(excerpt)), "", "```"]
    md += excerpt[:150] + (["... %d more lines" % (len(excerpt) - 150)] if len(excerpt) > 150 else []) + ["```", ""]
    with open(os.path.join(out, "dossier.md"), "w", encoding="utf-8", newline="\n") as fh:
        fh.write("\n".join(md))
    print(os.path.join(out, "dossier.md"))
    print("step:", step, "| frame", frame, "| log:", cut)
    for ln in events[:12]:
        print("  event:", ln.replace("[Surgeo] ", "")[:200])


if __name__ == "__main__":
    main()
