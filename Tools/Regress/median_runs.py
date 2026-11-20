r"""Median of several runs of one case, compared with a baseline (decide on medians of three, not on one noisy run).

    python median_runs.py CASE TAG1 TAG2 TAG3 [...] [--base TAGA TAGB TAGC] [--accept]

Reads D:\SurgeoArchive\regress\TAG\regress_CASE_TAG.md (the metrics block regress.py wrote). Prints, per metric, the
median, min and max over the runs. The medians are compared with the median of the --base runs, or with baseline.json
when there is no --base, by regress.py's RULES. Exit 1 = worse (or a run did not finish), 0 = not worse, 2 = usage error, missing run or no baseline.
Only metrics present in every run are compared and accepted; the others are listed as left out. An even number of runs
takes the worse of the two middle values, so no value that no run had reaches a baseline. A run that did not finish
makes the compare FAIL and --accept refuse.
--accept writes the medians as the case's baseline (baseline.json, or $REGRESS_BASELINE, which regress.py honours too, to test on a temp copy), as regress.py --accept
does: the better of old and new per metric, never looser.
"""
import json, os, re, statistics, sys

HERE = os.path.dirname(os.path.abspath(__file__))
sys.path.insert(0, HERE)
import regress  # noqa: E402

REG = r"D:\SurgeoArchive\regress"


def load(case, tag):
    p = os.path.join(REG, tag, "regress_%s_%s.md" % (case, tag))
    if not os.path.exists(p):
        print("error: run file not found: %s" % p); sys.exit(2)
    t = open(p, encoding="utf-8", errors="replace").read()
    m = re.search(r"Metrics:\s*```\s*(\{.*?\})\s*```", t, re.S)
    if not m:
        print("error: no metrics block in %s" % p); sys.exit(2)
    return json.loads(m.group(1)), ("did not finish" in t)


def medians(case, tags):
    """-> (stats of metrics present in every run, names left out, tags of runs that did not finish)"""
    loaded = [load(case, t) for t in tags]
    runs = [r for r, _ in loaded]
    unfinished = [t for t, (r, nf) in zip(tags, loaded) if nf or not r.get("finished")]
    numeric = lambda v: isinstance(v, (int, float)) and not isinstance(v, bool)
    keys = []
    for r in runs:
        for k, v in r.items():
            if k not in keys and numeric(v):
                keys.append(k)
    stats, left_out = {}, []
    for k in keys:
        vals = [r[k] for r in runs if numeric(r.get(k))]
        if len(vals) < len(runs):
            left_out.append("%s (in %d of %d runs)" % (k, len(vals), len(runs)))
            continue
        way = regress.RULES.get(k, ("low",))[0]
        # odd count: the middle run's own value; even: the worse of the middle two
        med = statistics.median_high(vals) if way == "low" else statistics.median_low(vals)
        stats[k] = (med, min(vals), max(vals), len(vals))
    return stats, left_out, unfinished


def main():
    args = sys.argv[1:]
    accept = "--accept" in args
    args = [a for a in args if a != "--accept"]
    base_tags = []
    if "--base" in args:
        i = args.index("--base")
        base_tags = args[i + 1:]
        args = args[:i]
    if len(args) < 2 or (base_tags is not None and "--base" in sys.argv and not base_tags):
        print(__doc__); sys.exit(2)
    case, tags = args[0], args[1:]
    st, left_out, unfinished = medians(case, tags)
    cur = {k: v[0] for k, v in st.items()}
    print("# %s: medians of %d runs (%s)" % (case, len(tags), ", ".join(tags)))
    print("%-26s %10s %10s %10s" % ("metric", "median", "min", "max"))
    for k, (med, lo, hi, n) in st.items():
        print("%-26s %10s %10s %10s" % (k, med, lo, hi))
    if left_out: print("left out (not in every run): " + ", ".join(left_out))
    if unfinished: print("DID NOT FINISH: " + ", ".join(unfinished))
    bpath = regress.BASE
    base_all = json.load(open(bpath)) if os.path.exists(bpath) else {}
    if base_tags:
        bst, bleft, _ = medians(case, base_tags)
        base = {k: v[0] for k, v in bst.items()}
        label = "median of " + ", ".join(base_tags)
    else:
        base = base_all.get(case, {}).get("metrics")
        label = "baseline.json"
    code = 0
    if base is None:
        print("\nNo baseline for case %s." % case)
        code = 2
    else:
        worse, better = regress.compare(case, cur, base)
        print("\nCompared with %s:" % label)
        print("RESULT: " + ("PASS (nothing got worse)" if not worse and not unfinished else "FAIL"))
        if worse: print("\nGot worse:\n" + "\n".join("- " + w for w in worse))
        if better: print("\nGot better:\n" + "\n".join("- " + b for b in better))
        code = 1 if (worse or unfinished) else 0
    if accept and unfinished:
        print("not accepted: run(s) did not finish: " + ", ".join(unfinished)); sys.exit(1)
    if accept:
        old = base_all.get(case, {}).get("metrics")
        new = dict(cur)
        if old is not None:
            for k, (way, _, _) in regress.RULES.items():
                if k in old and k in new:
                    new[k] = min(new[k], old[k]) if way == "low" else max(new[k], old[k])
        base_all[case] = {"tag": "median:" + "+".join(tags), "metrics": new}
        json.dump(base_all, open(bpath, "w"), indent=1)
        print("baseline for %s set from the medians, written to %s" % (case, bpath))
        code = 0
    sys.exit(code)


if __name__ == "__main__":
    main()
