"""Turns the frames of a -surgeo-record folder (frame_00000.jpg ...) into an mp4 with ffmpeg.

  python Tools/Regress/frames_to_mp4.py FOLDER [--fps 10] [--out FOLDER/video.mp4] [--label]

ffmpeg is looked for on PATH, then at the WinGet link of this machine (C:/Users/jeffr/AppData/Local/Microsoft/WinGet/Links/ffmpeg.exe).
--label burns the step names of frames.txt (written by the recorder) into the lower left corner, one drawtext a step.
Recording at about 10 fps, 960x540, without changing the simulation's timing (the run's -surgeo-fixed-fps 30 stays):
  -surgeo-record FOLDER -surgeo-fixed-fps 30 -surgeo-record-every 3 -surgeo-record-size 960x540
(the video is then 30 / 3 = 10 fps; use --fps 10).
"""
import argparse
import glob
import os
import shutil
import subprocess
import sys


def find_ffmpeg():
    p = shutil.which("ffmpeg")
    if p:
        return p
    for c in ("C:/Users/jeffr/AppData/Local/Microsoft/WinGet/Links/ffmpeg.exe", "C:/ProgramData/chocolatey/bin/ffmpeg.exe"):
        if os.path.exists(c):
            return c
    return None


def main():
    ap = argparse.ArgumentParser()
    ap.add_argument("folder")
    ap.add_argument("--fps", type=float, default=10.0)
    ap.add_argument("--out", default=None)
    ap.add_argument("--label", action="store_true")
    a = ap.parse_args()
    ff = find_ffmpeg()
    if not ff:
        print("ffmpeg not found (PATH, WinGet links, chocolatey)", file=sys.stderr)
        return 2
    frames = sorted(glob.glob(os.path.join(a.folder, "frame_*.jpg")))
    if not frames:
        print("no frame_*.jpg in", a.folder, file=sys.stderr)
        return 2
    out = a.out or os.path.join(a.folder, "video.mp4")
    cmd = [ff, "-y", "-framerate", str(a.fps), "-i", os.path.join(a.folder, "frame_%05d.jpg")]
    vf = []
    if a.label and os.path.exists(os.path.join(a.folder, "frames.txt")):
        steps = []
        for ln in open(os.path.join(a.folder, "frames.txt"), encoding="utf-8", errors="replace").read().splitlines()[1:]:
            parts = ln.split("\t")
            if len(parts) == 2:
                steps.append((int(parts[0]), parts[1]))
        last, start = None, 0
        for i, (f, s) in enumerate(steps + [(10 ** 9, None)]):
            if s != last:
                if last is not None:
                    txt = last.replace("'", "").replace(":", " ")
                    vf.append("drawtext=text='%s':x=10:y=h-30:fontsize=18:fontcolor=white:box=1:boxcolor=black@0.5:enable='between(n,%d,%d)'" % (txt, start, f - 1))
                last, start = s, f
    cmd += ["-vf", ",".join(vf)] if vf else []
    cmd += ["-c:v", "libx264", "-pix_fmt", "yuv420p", "-crf", "20", out]
    print(" ".join(cmd[:6]), "...", flush=True)
    r = subprocess.run(cmd)
    print("wrote", out, "from", len(frames), "frames at", a.fps, "fps" if r.returncode == 0 else "(ffmpeg failed)")
    return r.returncode


if __name__ == "__main__":
    sys.exit(main())
