"""Bench runner (RECOVERY_PLAN.md 2.1): runs a bench case (Tools/Harness/cases/bench_*) N times through fast_replay.py,
the first run --mode build and the rest --mode player (all player with --no-build), then prints one table of the self-checks: a row per check line
of fast_summary.txt, a column per run, and a last column "same" or "differs" (by the line's verdict, PASS or FAIL).

    python Tools/Regress/bench.py NAME N [--chain FILE] [--config FILE] [--drop "FLAGS"] [--add "FLAGS"] [--gate 1]
                                         [--limit S] [--patient s1233] [--tag PREFIX] [--state-mm 1.0] [--state-min-n 100] [--no-build]
    python Tools/Regress/bench.py --table-only TAG1 TAG2 ... [--state-mm 1.0] [--state-min-n 100]

  The usual call, with the accepted switches (paper4_chain.py plus switches_chole.txt):
    python Tools/Regress/bench.py bench_clip 3 --chain paper4_chain.py --config switches_chole.txt --drop "..." --add "..."

  NAME          a case folder under Tools/Harness/cases (bench_clip, bench_sheet, bench_sheet_lift)
  --chain, --config, --drop, --add, --gate, --limit, --ram-min   passed to fast_replay.py as they are, when given (its defaults
                otherwise); --drop and --add take a quoted list of switches
  --patient     the CT patient (default s1233; "" for the atlas body): the run's case is data:NAME@PATIENT
  --tag         the runs' tag prefix (default NAME_MMDDHHMM); the runs are PREFIX_r1 .. PREFIX_rN
  --table-only  no run: the table from stored runs, D:/SurgeoArchive/regress/TAG/fast_summary.txt (or TAG a folder)
  --state-mm    how far apart (mm) two runs' mean positions of an organ may be before a state step counts (default 1.0)
  --state-min-n organs with fewer particles than this are left out of the state distances (default 100): a mean of a
                few particles jumps; they are named on the "runs stay within" line
  --no-build    every run --mode player, the first included: it needs the scene built by an earlier call of the same
                bench (and patient), e.g. the second to fourth variants of one bench with other switches. Without that
                scene the first run makes no probe log and the bench stops.

bench_sheet: read two lines of the run's lprobe log first. "[Surgeo] world auto-add: N tool points ..." must show
points, and the line naming 'FJ3398 Transverse mesocolon' says whether the sheet was taken. The bench's tool points
are its two retractions and a retract of 0 mm naming the gall bladder's middle (about 13 mm from the mesocolon, by a
review's estimate), so the sheet may still lie outside the 25 mm radius. If it was not taken, run again with
--drop "-surgeo-world-auto-add" --add "-surgeo-world-auto-add R" with a larger R (mm); the --drop stops the
chain's earlier value from winning.

A row is keyed by the line's kind and subject: the text before its first ": ", without bracketed notes and from the
first measured number on (so "(e) Atraumatic grasper 2 deepest in a static organ" is one row whatever the depth).
A cell is the verdict, with the line's [tags] when it has any; "-" when the run has no such line. A kind with more
than one row also gets an "all lines" row (how many of its lines fail): (g) and (h) name different organs from run to
run, so their single rows come and go, and the "all lines" row is the one to compare.
Last come the state checksums (TONIGHT_1130 section 5; runs with -surgeo-world-readback-wait 1), read from the run's
lprobe_*.log: a row per "[Surgeo] SELFCHECK checksum step=K ..." line, the cell "SUM sim=N", compared whole. The
first checksum row that differs is the first procedure step where the runs' particle states part; its last column
says "differs: sum" (same solver step, other state) or "differs: sum and sim" (the frame pacing was not fixed).
The checksum is likely to differ at every step (GPU float noise), so the state section after it measures how much:
from the "[Surgeo] SELFCHECK state step=K sim=N organ='NAME' n=P mx= my= mz= rms=" lines (mean position and rms of
each world organ, and '*' for the whole world, in micrometres), one row per step: over every pair of runs and every
organ, the largest distance between an organ's means, its organ, and the largest rms difference, in mm. The closing
line "runs stay within X mm (worst step K, organ 'NAME')" is the measured noise. A state step counts as a difference
(exit 1) only when that distance is over --state-mm, or when a run lacks the step or an organ (shown as MISSING).
The bench stops when a run was refused by the RAM preflight (regress_run exit 4) or when the first (build) run made no
probe log. After a bench the table is also written to D:/SurgeoArchive/regress/PREFIX_r1/bench_table.txt.
Exit: 0 every row the same, 1 some row differs or a state step counts, 2 usage error or no summary, 4 refused by the
RAM preflight.
"""
import argparse, glob, math, os, re, subprocess, sys, time

HERE = os.path.dirname(os.path.abspath(__file__))
sys.path.insert(0, HERE)
import pcutil  # noqa: E402

ARCHIVE = "D:/SurgeoArchive/regress"
CHECK = re.compile(r"^\s*\(([a-z])\)\s+(.*)$")
VERDICT = re.compile(r"\b(PASS|FAIL)\b")
# TONIGHT_1130 section 5 (T5, -surgeo-world-readback-wait 1): no verdict, compared between runs; step is a key only
CHECKSUM = re.compile(r"\[Surgeo\] SELFCHECK checksum step=(\S+) sim=(\S+) n=(\S+) sum=([0-9a-f]{8})")
# T5, at the same moments: one line per world organ and organ='*' for the whole world; mean and rms in micrometres
STATE = re.compile(r"\[Surgeo\] SELFCHECK state step=(\S+) sim=(\S+) organ='([^']*)' n=(\d+) mx=(-?\d+) my=(-?\d+) mz=(-?\d+) rms=(-?\d+)")
STATE_MM = 1.0
STATE_MIN_N = 100     # organs with fewer particles are left out of the state distances (their mean jumps)


def summary_path(tag):
    return os.path.join(tag if os.path.isdir(tag) else os.path.join(ARCHIVE, tag), "fast_summary.txt")


def row_key(letter, body):
    head = body.split(": ", 1)[0]
    head = re.sub(r"\s*\([^()]*\)", "", head)                       # (FJ.. organ; limit 1.0), (info ...)
    head = re.sub(r"\s+(-?\d+\.\d+|at the clamp)\b.*$", "", head)   # from the first measured number on
    return "(%s) %s" % (letter, head.strip())


def read_summary(path):
    """(first line, {row key: cell}, {letter: [lines, failing]}, {step: {organ: (mx, my, mz, rms)}}) of one
    fast_summary.txt and the lprobe logs beside it."""
    with open(path, encoding="utf-8", errors="replace") as f:
        lines = f.read().splitlines()
    cells, kinds = {}, {}
    m = re.search(r"regress_run exit (-?\d+)", lines[0]) if lines else None
    cells["regress_run exit"] = m.group(1) if m else "?"
    for ln in lines:
        if ln.startswith("GATE:"):
            cells["GATE"] = (ln[5:].split() or ["?"])[0]
            continue
        c = CHECK.match(ln)
        if not c:
            continue
        letter, body = c.groups()
        v = VERDICT.findall(body)
        verdict = v[-1] if v else ("n/a" if "n/a" in body else "?")
        tags = re.findall(r"\[([^\]]+)\]", body)
        key = row_key(letter, body)
        cell = verdict + ("[" + "; ".join(tags) + "]" if tags else "")
        if key in cells:                 # two lines with one key: keep both, so a change in either shows
            cell = cells[key] + "," + cell
        cells[key] = cell
        k = kinds.setdefault(letter, [0, 0])
        k[0] += 1
        k[1] += verdict == "FAIL"
    # the state checksums and state lines are in the player's log beside the summary, not in the summary
    states = {}
    for lg in sorted(glob.glob(os.path.join(os.path.dirname(path), "lprobe_*.log"))):
        with open(lg, "rb") as f:
            text = f.read().decode("utf-8", "replace")
        for m in CHECKSUM.finditer(text):
            key, cell = "checksum step=" + m.group(1), "%s sim=%s" % (m.group(4), m.group(2))
            cells[key] = cells[key] + "," + cell if key in cells else cell
        for m in STATE.finditer(text):
            states.setdefault(m.group(1), {})[m.group(3)] = tuple(int(m.group(g)) for g in (5, 6, 7, 8, 4))   # mx my mz rms n
    return (lines[0] if lines else ""), cells, kinds, states


def by_step(k):
    return (0, int(k), "") if k.lstrip("-").isdigit() else (1, 0, k)


def state_section(runs, state_mm, min_n=STATE_MIN_N):
    """The state rows (T5's per-organ mean and rms, every pair of runs) and how many steps are over state_mm or miss
    something. A step or organ one run lacks is reported as missing (and counts), never skipped. An organ with fewer
    than min_n particles in a run is left out of the distances: the mean of a few particles jumps (run B, 12-02: the
    pre-hepatic portal vein, 5 particles, 10.8 mm while the gall bladder was 2.3 mm)."""
    have = [r[4] for r in runs]
    steps = sorted({k for st in have for k in st}, key=by_step)
    if not steps:
        return [], 0
    out = ["state: per organ, the largest distance between two runs' mean positions and between their rms (all pairs"
           " of runs); threshold --state-mm %.3f mm; organs under %d particles left out (--state-min-n)" % (state_mm, min_n)]
    worst, bad, small = None, 0, set()
    for k in steps:
        miss = []
        present = [i for i, st in enumerate(have) if k in st]
        if len(present) < len(have):
            miss.append("step missing in " + ", ".join("r%d" % (i + 1) for i in range(len(have)) if i not in present))
        organs = []
        for i in present:
            organs += [o for o in have[i][k] if o not in organs]
        for o in organs:
            lack = [i for i in present if o not in have[i][k]]
            if lack:
                miss.append("organ '%s' missing in %s" % (o, ", ".join("r%d" % (i + 1) for i in lack)))
        mean = rms = None
        for o in organs:
            idx = [i for i in present if o in have[i][k]]
            if any(have[i][k][o][4] < min_n for i in idx):
                small.add(o)
                continue
            for a in range(len(idx)):
                for b in range(a + 1, len(idx)):
                    p, q = have[idx[a]][k][o], have[idx[b]][k][o]
                    d = math.sqrt(sum((p[t] - q[t]) ** 2 for t in range(3))) / 1000.0
                    r = abs(p[3] - q[3]) / 1000.0
                    if mean is None or d > mean[0]:
                        mean = (d, o)
                    if rms is None or r > rms[0]:
                        rms = (r, o)
        if mean is None:
            row = "state step=%s  no two runs to compare" % k
        else:
            row = "state step=%s  worst organ '%s'  mean apart %.3f mm  rms apart %.3f mm" % (k, mean[1], mean[0], rms[0])
            if rms[1] != mean[1] and rms[0] > 0:
                row += " (organ '%s')" % rms[1]
            if worst is None or mean[0] > worst[0]:
                worst = (mean[0], k, mean[1])
        over = mean is not None and mean[0] > state_mm
        if over:
            row += "  OVER %.3f mm" % state_mm
        if miss:
            row += "  MISSING: " + "; ".join(miss)
        bad += over or bool(miss)
        out.append(row)
    out.append("runs stay within %.3f mm (worst step %s, organ '%s')" % worst if worst else "runs stay within: not measured (no step has two runs)")
    if small:
        out[-1] += "; left out as under %d particles: %s" % (min_n, ", ".join("'%s'" % o for o in sorted(small)))
    return out, bad


def verdicts(cell):
    return re.sub(r"\[[^\]]*\]", "", cell)


def table(tags, state_mm=STATE_MM, min_n=STATE_MIN_N):
    """The table's lines and whether any row differs (or a state step is over state_mm or misses something)."""
    runs, missing = [], []
    for t in tags:
        p = summary_path(t)
        if os.path.exists(p):
            runs.append((t,) + read_summary(p))
        else:
            missing.append(p)
    out = ["bench table: %d runs; a cell is the line's verdict [its tags], '-' = no such line; last column by verdict" % len(runs)]
    out += ["  missing: " + p for p in missing]
    if not runs:
        return out, None
    for i, r in enumerate(runs):
        out.append("  r%d = %s: %s" % (i + 1, r[0], r[1]))
    order, letters = [], []
    for _, _, cells, kinds, _ in runs:
        for k in cells:
            if k not in order:
                order.append(k)
        for l in kinds:
            if l not in letters:
                letters.append(l)
    rows = []
    for k in order:
        if not k.startswith("(") and not k.startswith("checksum "):
            rows.append((k, [r[2].get(k, "-") for r in runs], True))
    for l in letters:
        keys = [k for k in order if k.startswith("(%s) " % l)]
        for k in keys:
            rows.append((k, [r[2].get(k, "-") for r in runs], True))
        if len(keys) > 1:
            rows.append(("(%s) all lines: failing of" % l, ["%d/%d FAIL" % tuple(reversed(r[3].get(l, [0, 0]))) for r in runs], False))
    cks = [k for k in order if k.startswith("checksum ")]
    cks.sort(key=lambda k: (0, int(k[14:]), 0) if k[14:].isdigit() else (1, 0, cks.index(k)))   # by step, so a line one run lacks stays in place
    for k in cks:
        rows.append((k, [r[2].get(k, "-") for r in runs], False))
    kw = min(72, max(len(k) for k, _, _ in rows))
    cw = [max(len("r%d" % (i + 1)), max(len(c[i]) for _, c, _ in rows)) for i in range(len(runs))]
    out.append("%-*s  %s" % (kw, "check", "  ".join("%-*s" % (w, "r%d" % (i + 1)) for i, w in enumerate(cw))))
    nd = sum_only = 0
    for k, c, by_verdict in rows:
        vals = [verdicts(x) for x in c] if by_verdict else c
        same = len(set(vals)) == 1
        nd += not same
        key = k if len(k) <= kw else k[:kw - 3] + "..."
        last = "same" if same else "differs"
        if not same and k.startswith("checksum "):
            # a sim that differs means the frame pacing was not fixed (T5): a real difference, named apart from the state
            parts = [x.replace(" sim=", ",").split(",") for x in c]
            what = [n for n, j in (("sum", 0), ("sim", 1)) if len(set(p[j] for p in parts if len(p) > 1)) > 1]
            last = "differs: " + ("line missing" if "-" in c else " and ".join(what or ["line"]))
            sum_only += last == "differs: sum"
        out.append("%-*s  %s  %s" % (kw, key, "  ".join("%-*s" % (w, x) for w, x in zip(cw, c)), last))
    st, bad = state_section(runs, state_mm, min_n)
    out += st
    # with state lines, a checksum that differs in its sum alone is the float noise the state rows measure: it does not
    # count for the exit code (a sim that differs, or a missing line, still does)
    counted = nd - (sum_only if st else 0)
    out.append("rows: %d, same %d, differs %d" % (len(rows), len(rows) - nd, nd)
               + ("; checksum rows differing in the sum alone, left to the state rows: %d; state steps over %.3f mm or"
                  " missing something: %d" % (sum_only, state_mm, bad) if st else ""))
    return out, counted > 0 or bad > 0


def main():
    argv = list(sys.argv[1:])
    if "--table-only" in argv:
        opt = {"--state-mm": STATE_MM, "--state-min-n": STATE_MIN_N}
        for name in opt:
            for i, t in enumerate(argv):
                if t == name and i + 1 < len(argv):
                    opt[name] = float(argv[i + 1]); del argv[i:i + 2]; break
                if t.startswith(name + "="):
                    opt[name] = float(t.split("=", 1)[1]); del argv[i]; break
        tags = [t for t in argv if t != "--table-only"]
        if not tags:
            print(__doc__); return 2
        lines, differs = table(tags, opt["--state-mm"], int(opt["--state-min-n"]))
        print("\n".join(lines))
        return 2 if differs is None else int(differs)
    for flag in ("--add", "--drop"):         # "--add -flag" would read as an option to argparse: glue it (as regress_run.py)
        for i in range(len(argv) - 1):
            if argv[i] == flag:
                argv[i:i + 2] = [flag + "=" + argv[i + 1]]
                break
    ap = argparse.ArgumentParser(description=__doc__, formatter_class=argparse.RawDescriptionHelpFormatter)
    ap.add_argument("name")
    ap.add_argument("n", type=int)
    ap.add_argument("--add", default="")
    ap.add_argument("--patient", default="s1233")
    ap.add_argument("--chain", default="")
    ap.add_argument("--limit", default="")
    ap.add_argument("--config", default="")     # passed through to fast_replay.py (the checks worker's options, T2/T3)
    ap.add_argument("--drop", default="")
    ap.add_argument("--gate", default="")
    ap.add_argument("--ram-min", dest="ram_min", default="")    # passed through: regress_run.py's memory limit (GB)
    ap.add_argument("--tag", default="")
    ap.add_argument("--state-mm", dest="state_mm", type=float, default=STATE_MM)
    ap.add_argument("--state-min-n", dest="state_min_n", type=int, default=STATE_MIN_N)
    ap.add_argument("--no-build", dest="no_build", action="store_true")
    a = ap.parse_args(argv)
    if not os.path.exists(os.path.join(HERE, "..", "Harness", "cases", a.name, "case.json")) or a.n < 1:
        print("no case Tools/Harness/cases/%s/case.json, or N < 1" % a.name); return 2
    case = "data:%s%s" % (a.name, "@" + a.patient if a.patient else "")
    prefix = a.tag or "%s_%s" % (a.name, time.strftime("%m%d%H%M"))
    tags = []
    for i in range(a.n):
        tag = "%s_r%d" % (prefix, i + 1)
        cmd = [sys.executable, "-u", os.path.join(HERE, "fast_replay.py"), tag, "--case", case, "--mode", "build" if i == 0 and not a.no_build else "player"] \
            + (["--chain", a.chain] if a.chain else []) + (["--limit", str(a.limit)] if a.limit else []) \
            + (["--config", a.config] if a.config else []) + (["--drop=" + a.drop] if a.drop else []) \
            + (["--gate", a.gate] if a.gate else []) + (["--ram-min", a.ram_min] if a.ram_min else []) \
            + (["--add=" + a.add] if a.add else [])
        print("bench %s run %d of %d: %s" % (a.name, i + 1, a.n, subprocess.list2cmdline(cmd)), flush=True)
        subprocess.run(cmd)
        tags.append(tag)
        first = read_summary(summary_path(tag))[0] if os.path.exists(summary_path(tag)) else ""
        if ("regress_run exit %d," % pcutil.RAM_EXIT) in first:
            print("bench stopped: run %s was refused by the RAM preflight (see D:/SurgeoArchive/regress/%s/summary.txt)" % (tag, tag)); return pcutil.RAM_EXIT
        if i == 0 and not glob.glob(os.path.join(ARCHIVE, tag, "lprobe_*.log")):
            print("bench stopped: the %s run %s made no probe log (see D:/SurgeoArchive/regress/%s/summary.txt)%s" % (
                "first" if a.no_build else "build", tag, tag, "; --no-build needs the scene built by an earlier call of this bench" if a.no_build else "")); return 2
    lines, differs = table(tags, a.state_mm, a.state_min_n)
    print("\n".join(lines))
    out = os.path.join(ARCHIVE, tags[0], "bench_table.txt")
    with open(out, "w", encoding="utf-8", newline="\n") as f:
        f.write("\n".join(lines) + "\n")
    print("table written to " + out)
    return 2 if differs is None else int(differs)


if __name__ == "__main__":
    sys.exit(main())
