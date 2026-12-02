"""Fast targeted replay (FAST_ITERATION_PLAN.md): one case, probe run only (regress_run --quick), cut at a wall-clock limit,
with a video and a contact sheet, plus the self-check summary. Takes the batch switches from a chain file so the replay
matches the batch's settings; --add / --drop change single switches for an A/B.

  python fast_replay.py TAG [--chain paper6_chain.py] [--case data:cholecystectomy@s1233] [--limit 900]
                            [--mode build|player] [--config switches_chole.txt] [--add "-x 1 -y 2"] [--drop "-x -y"]
                            [--gate 1] [--print-flags] [--ram-min GB]

Writes D:/SurgeoArchive/regress/TAG/{video/video.mp4, sheet.jpg, fast_summary.txt}. Respects the pc_busy locks (regress_run).
--ram-min GB: regress_run.py's memory limit for this run (its own default, 16, when not given). Exit 4 when the run was
refused for memory, with or without the option: nothing ran, and the summary says "regress_run exit 4".
--config FILE: switches one a line (# comments) added after the chain's BATCH; --drop and --add apply after it.
--print-flags: print the flags line and exit, launching nothing. --gate 1: exit 3 when the summary ends "GATE: FAIL (...)".
"""
import argparse, glob, os, re, subprocess, sys, time
HERE = os.path.dirname(os.path.abspath(__file__))
sys.path.insert(0, HERE)
import selfcheck_summary

ap = argparse.ArgumentParser()
ap.add_argument("tag")
ap.add_argument("--chain", default="paper6_chain.py")
ap.add_argument("--case", default="data:cholecystectomy@s1233")
ap.add_argument("--limit", type=int, default=900)
ap.add_argument("--mode", default="build")
ap.add_argument("--add", default="")
ap.add_argument("--drop", default="")
ap.add_argument("--scene-add", default="", help="more switches for the scene's build only (editor side, e.g. -surgeo-data-moves 1); --add reaches the player")
ap.add_argument("--config", default="", help="switch file (one a line, # comments), added after the chain's BATCH and before --drop/--add")
ap.add_argument("--print-flags", action="store_true", help="print the flags line and exit without launching anything")
ap.add_argument("--gate", type=int, default=0, help="1: exit 3 when the summary's last line is GATE: FAIL")
ap.add_argument("--ram-min", dest="ram_min", default="", help="GB of free memory the run needs, passed to regress_run.py (its default when not given)")
a = ap.parse_args()

src = open(os.path.join(HERE, a.chain), encoding="utf-8").read()
SX = re.search(r'^SX = "([^"]*)"', src, re.M).group(1)
SX = (SX + " " + a.scene_add).strip()
batch = re.search(r'^BATCH = (F4 \+ )?"([^"]*)"', src, re.M)
F4 = re.search(r'^F4 = "([^"]*)"', src, re.M)
flags = ((F4.group(1) if F4 and batch.group(1) else "") + batch.group(2)).split()
if a.config:
    cfg = a.config if os.path.exists(a.config) else os.path.join(HERE, a.config)
    for ln in open(cfg, encoding="utf-8"):
        flags += ln.split("#", 1)[0].split()
for d in a.drop.split():                       # drop a switch and its value
    while d in flags:
        i = flags.index(d)
        del flags[i:i + (2 if i + 1 < len(flags) and not flags[i + 1].startswith("-") else 1)]
flags += a.add.split()
if a.print_flags:
    print("flags: " + " ".join(flags))
    print("scene: " + SX)
    sys.exit(0)
out = "D:/SurgeoArchive/regress/" + a.tag
vid = out + "/video"
t0 = time.time()
cmd = [sys.executable, "-u", os.path.join(HERE, "regress_run.py"), a.tag, a.case, a.mode, "", "--busy", a.tag, "--quick", "--limit", str(a.limit),
       "--scene-extra", SX, "--extra=" + " ".join(flags), "--probe-extra=-surgeo-record " + vid + " -surgeo-record-every 3 -surgeo-record-size 960x540"] \
    + (["--ram-min", a.ram_min] if a.ram_min else [])
print("fast replay:", a.tag, a.case, "limit", a.limit, "s; flags:", " ".join(flags), "| scene:", SX, flush=True)
rc = subprocess.run(cmd).returncode
lines = ["fast replay %s (%s), regress_run exit %d, %.1f min" % (a.tag, a.case, rc, (time.time() - t0) / 60.0), "flags: " + " ".join(flags)]
if os.path.isdir(vid):
    subprocess.run([sys.executable, os.path.join(HERE, "frames_to_mp4.py"), vid, "--fps", "10"], capture_output=True, text=True)
    n = len(glob.glob(vid + "/frame_*.jpg"))
    step = max(1, n // 30)
    subprocess.run(["ffmpeg", "-v", "error", "-y", "-i", vid + "/video.mp4", "-vf", "select='not(mod(n\\,%d))',scale=320:180,tile=6x5" % step,
                    "-frames:v", "1", out + "/sheet.jpg"])
    lines.append("video: %d frames, sheet %s/sheet.jpg" % (n, out))
lines += selfcheck_summary.summary_lines(glob.glob(out + "/lprobe_*.log"), flags)
open(out + "/fast_summary.txt", "w", newline="\n").write("\n".join(lines) + "\n")
print("\n".join(lines[:4]), flush=True)
print(lines[-1], flush=True)                   # the GATE line, always
if rc == 4:                                    # pcutil.RAM_EXIT: the memory check refused the run, nothing was launched
    sys.exit(4)
if a.gate == 1 and lines[-1].startswith("GATE: FAIL"):
    sys.exit(3)
