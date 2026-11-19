"""One player run, waiting for the PC and holding its lock (used by the Surgeo MCP server).

    python play.py OUTDIR PLAYER.exe FRAMES LOCKNAME [player flags...]

Writes OUTDIR\\player.log and OUTDIR\\summary.txt; holds C:\\Users\\jeffr\\SurgeoTest\\pc_busy_<LOCKNAME>.txt while it runs.
"""
import datetime, os, subprocess, sys

HERE = os.path.dirname(os.path.abspath(__file__))
sys.path.insert(0, os.path.join(HERE, "..", "Regress"))
import pcutil  # noqa: E402


def main():
    od, exe, frames, lock = sys.argv[1:5]
    flags = sys.argv[5:]
    os.makedirs(od, exist_ok=True)
    summ = os.path.join(od, "summary.txt")

    def log(s):
        with open(summ, "a", encoding="utf-8") as f:
            f.write(s + "\n")

    log("play %s waiting %s" % (exe, datetime.datetime.now()))
    busy = os.path.join(pcutil.TEST, "pc_busy_%s.txt" % lock)
    pcutil.wait_free(own=os.path.basename(busy))
    with open(busy, "w", encoding="utf-8") as f:
        f.write("play.py %s %s\n" % (od, datetime.datetime.now()))
    try:
        a = ["-screen-fullscreen", "0", "-screen-width", "1280", "-screen-height", "720", "-surgeo-hud", "0",
             "-surgeo-demo-surgery", "-surgeo-fixed-fps", "30", "-surgeo-demo-limit", frames, "-surgeo-quit",
             "-logFile", os.path.join(od, "player.log")] + flags
        log("  args: " + subprocess.list2cmdline(a))
        p = subprocess.Popen([exe] + a)
        try:
            rc = p.wait(timeout=5400)
        except subprocess.TimeoutExpired:
            pcutil.kill(p.pid); rc = "timeout (90 min)"
        log("  player exit %s %s" % (rc, datetime.datetime.now()))
    finally:
        try:
            os.remove(busy)
        except OSError:
            pass
        log("done %s" % datetime.datetime.now())


if __name__ == "__main__":
    main()
