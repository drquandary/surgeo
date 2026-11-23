"""PAPER2 batch run: the J chain plus the batch switches and the self-check lines (selfcheck_summary.py) in the summary.
Writes D:/SurgeoArchive/paper6_summary.txt at the end. Launch (detached):
  python D:/SurgeoWork/Surgeo-world/Tools/Regress/detach.py D:/SurgeoArchive/paper6_chain.log -- python -u D:/SurgeoWork/Surgeo-world/Tools/Regress/paper6_chain.py 0"""
import glob, json, os, re, subprocess, sys, time
sys.path.insert(0, r"D:/SurgeoWork/Surgeo-world/Tools/Regress")
import pcutil
import selfcheck_summary
W = int(sys.argv[1])
while W > 0 and any(p == W for p, _, _ in pcutil.processes()):
    time.sleep(60)
pcutil.wait_free(own="pc_busy_paper6.txt")
WT = r"D:/SurgeoWork/Surgeo-world"
RR = WT + "/Tools/Regress/regress_run.py"
r = subprocess.run(["git", "-C", WT, "-c", "gc.auto=0", "merge", "--ff-only", "one-world-dev"], capture_output=True, text=True)
print("ff:", r.returncode, r.stdout.strip()[-300:], r.stderr.strip()[-200:], flush=True)
if r.returncode != 0:
    msg = (r.stderr.strip() or r.stdout.strip())[-300:]
    open("D:/SurgeoArchive/paper6_summary.txt", "w", newline="\n").write("PAPER2 batch: ff-only merge FAILED (exit %d): %s\nNo runs were made.\n" % (r.returncode, msg))
    sys.exit(1)
SX = "-surgeo-world-clean -surgeo-data-auto-ports"
F4 = "-surgeo-world-fill-solid 1 -surgeo-world-contact-skin 1 -surgeo-world-fill-depth 1.0"
CH = "data:cholecystectomy@s1233"
BATCH = F4 + " -surgeo-world-rt-clean 1 -surgeo-world-paper-f 1 -surgeo-lap-tip-colliders 2 -surgeo-scope-clear-view 1 -surgeo-selfcheck 1 -surgeo-static-levelset 1 -surgeo-static-levelset-thin 2 -surgeo-census-depth 1 -surgeo-static-levelset-ondemand 1 -surgeo-static-solid 1 -surgeo-scope-free 1 -surgeo-world-auto-add 25 -surgeo-world-clip-snap 1 -surgeo-scope-clip-view 2 -surgeo-world-divide-bridges 30 -surgeo-world-bag-dissect-joins 4 -surgeo-plan-stable-names 1 -surgeo-world-clip-follow-group 1 -surgeo-world-add-hold-edge 1 -surgeo-world-bag-ignore-divided 1 -surgeo-world-cut-split 1 -surgeo-world-levelset 4 -surgeo-world-levelset-organs all -surgeo-world-levelset-cut 1 -surgeo-world-levelset-max 6000000 -surgeo-rt-skip reflections"
# by-name list, replaced by -surgeo-world-auto-add 25 (NEEDS item 8):
ADD_CHOLE_OLD = " -surgeo-world-add Hepatic_artery_proper:r80+Common_hepatic_artery:r80+Trunk_of_right_hepatic_artery:r80+Trunk_of_left_hepatic_artery:r80+Right_hepatic_duct:r80+Left_hepatic_duct:r80+FJ1853:r80+gastroduodenal:coarse"
VID = "-surgeo-record D:/SurgeoArchive/regress/paper6_ls/video -surgeo-record-every 3 -surgeo-record-size 960x540"
RUNS = [("paper6_ls", CH, "build", SX, BATCH, VID),
        ("paper6_adrenal", "data:left_adrenalectomy", "build", SX, BATCH, "")]
DIAG = []
lines = ["PAPER2 batch 5 run (batch 4 fixed: lining thickens outward only with consistent orientation, sheets taken whole, auto-add over all tissue meshes with remainders drawn, census depth read fixed and gated, lens 15 mm / 4 mm tiers, clip snap at clip time, bag dissect variants)"]
for tag, cases, mode, sx, extra, pex in RUNS:
    a = [sys.executable, "-u", RR, tag, cases, mode, "", "--busy", "paper6", "--scene-extra", sx, "--extra=" + extra] + (["--probe-extra=" + pex] if pex else [])
    print("start", tag, flush=True)
    rr = subprocess.run(a, stdout=sys.stdout, stderr=subprocess.STDOUT)
    print("end", tag, rr.returncode, flush=True)
    d = "D:/SurgeoArchive/regress/" + tag
    lines.append("")
    lines.append("%s (%s): exit code %d" % (tag, cases, rr.returncode))
    ms = None
    for f in glob.glob(d + "/regress_*.md"):
        m = re.search(r'"frame_median_worst_ms":\s*([0-9.]+)', open(f, encoding="utf-8", errors="replace").read())
        if m:
            ms = m.group(1)
    lines.append("  frame_median_worst_ms: %s" % ms)
    nerr, first = 0, None
    for lf in glob.glob(d + "/lprobe_*.log") + glob.glob(d + "/unity_build_*.log"):
        for ln in open(lf, encoding="utf-8", errors="replace"):
            if "Shader error" in ln or ("error" in ln.lower() and ".compute" in ln):
                nerr += 1
                if first is None:
                    first = ln.strip()[:200]
    lines.append("  shader/compute error lines in lprobe+build logs: %d" % nerr + (" (first: %s)" % first if first else ""))
    dl = ["", "diagnostic lines from %s:" % tag]
    for lf in glob.glob(d + "/lprobe_*.log"):
        grab = 0
        for ln in open(lf, encoding="utf-8", errors="replace"):
            if "auto-add" in ln or "StaticSolid" in ln or "static-solid" in ln or "converted on demand" in ln or "census self-test" in ln or "re-route" in ln or "snap" in ln.lower() or "bridges" in ln or "clip view" in ln.lower() or "dissect" in ln or "every" in ln or "SELFCHECK depth" in ln or "clipped to" in ln or "fine box now" in ln or "left out inside" in ln or "levelset cut" in ln or "world-add:" in ln or "finePinned" in ln or "fine lattice" in ln or "needs a" in ln or "would pass the budget" in ln or "rt-clean" in ln or "paper-f" in ln or "lap-tip-colliders" in ln or "levelset" in ln or "HDRP camera:" in ln or "shadow casters" in ln or "ights with shadows" in ln or "Contact shadows off" in ln or "Shadow level" in ln or "Scope lights only" in ln or "shadows only renderers" in ln or "shadows-proxies-off" in ln or "Lights with shadows at scene start" in ln or "atlas shadows off" in ln:
                grab = 1; dl.append(ln.rstrip()[:240]); continue
            if grab and ln.startswith("    "):
                dl.append(ln.rstrip()[:240]); continue
            grab = 0
    DIAG.extend(dl[:150])
    lines.extend(selfcheck_summary.summary_lines(glob.glob(d + "/lprobe_*.log")))
    if pex and os.path.isdir(d + "/video"):
        vr = subprocess.run([sys.executable, WT + "/Tools/Regress/frames_to_mp4.py", d + "/video", "--fps", "10"], capture_output=True, text=True)
        lines.append("  video: exit %d %s" % (vr.returncode, (vr.stdout.strip() or vr.stderr.strip())[-200:]))
    shots = glob.glob(d + "/shots_*")
    if not shots:
        lines.append("  no shots folder")
        continue
    hc = subprocess.run([sys.executable, "-I", WT + "/Tools/Regress/hollow_count.py", shots[0]], capture_output=True, text=True)
    print(hc.stdout[-3000:], hc.stderr[-500:], flush=True)
    try:
        j = json.load(open(shots[0] + "/hollow.json"))
    except Exception as e:
        lines.append("  hollow_count failed: %r" % (e,))
        continue
    lines.append("  totals: green %d  magenta %d  cyan %d  blue %d  (%d shots)" % (j["green_total"], j["magenta_total"], j["cyan_total"], j["blue_total"], len(j["shots"])))
    for kind in ("green", "magenta", "cyan", "blue"):
        worst = sorted(j["shots"], key=lambda s: -s[kind])[:3]
        lines.append("  worst %s:" % kind)
        for s in worst:
            lines.append("    %7d  %s" % (s[kind], s["file"].replace("\\", "/")))
open("D:/SurgeoArchive/paper6_diag.txt", "w", newline="\n").write("\n".join(DIAG) + "\n")
open("D:/SurgeoArchive/paper6_summary.txt", "w", newline="\n").write("\n".join(lines) + "\n")
print("summary written", flush=True)
