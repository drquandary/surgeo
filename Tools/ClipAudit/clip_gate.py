#!/usr/bin/env python3
"""Gate a clip audit (clip_audit.json from -surgeo-clip-audit) against a baseline audit, or against zero.

  clip_gate.py RUN.json                 the goal: nothing passes through anything (every count 0) and real time
  clip_gate.py RUN.json BASE.json [BASE2.json ...]   no worse than the baseline(s): per step, each count at most the baseline's
                                        plus the noise allowance, frame median and frames over 100 ms no higher

Runs are not deterministic, so "no worse" allows max(--noise-abs, --noise-rel x baseline) more per count.
Frame times are noisy per step: two runs of the same code differed by up to 37 % in a step's median (lap chole
step 2, 53.6 and 73.8 ms, runs cb1), so a step's median may be --frame-slack (1.25) times the baseline's, and the
whole run's median and p99 must be no higher than the baseline's by --total-slack (1.05).
Steps are matched by index; a step in the run missing from the baseline is checked against zero; a count the
baseline's audit did not have (an older audit) is not gated.
Exit code 0 pass, 1 fail. Prints one line per failure and a table of the totals.
"""
import argparse
import json
import sys

COUNTS = [
    ("in_organ_new", "soft inside an organ, deeper than as built"),
    ("behind_lining_new", "soft behind the lining, deeper than as built"),
    ("soft_in_soft_new", "soft inside another soft body, deeper than as built"),
    ("soft_through_soft", "soft through another soft surface (other side than first seen)"),
    ("soft_in_tool", "soft in a shaft or cannula"),
    ("anatomy_in_tool", "anatomy in a shaft"),
    ("jumps", "drawn jumps"),
    ("organ_push_frames_over_10mm", "frames an organ was pushed over 10 mm off an instrument"),
]
GOAL_ONLY = [
    ("in_organ", "soft inside an organ (against zero)"),
    ("behind_lining", "soft behind the lining (against zero)"),
    ("soft_in_soft", "soft inside another soft body (against zero)"),
]


def load(path):
    with open(path, encoding="utf-8") as f:
        return json.load(f)


def main():
    ap = argparse.ArgumentParser()
    ap.add_argument("run")
    ap.add_argument("baseline", nargs="*", help="one or more baseline runs of the same case: per step, each value the most of theirs (the spread of runs of the same code)")
    ap.add_argument("--noise-abs", type=float, default=10)
    ap.add_argument("--noise-rel", type=float, default=0.25)
    ap.add_argument("--frame-ms", type=float, default=33.3, help="real-time budget for a step's median frame (11.1 for VR)")
    ap.add_argument("--frame-slack", type=float, default=1.25, help="a step's median may be this times the baseline's")
    ap.add_argument("--total-slack", type=float, default=1.05, help="the run's median and p99 may be this times the baseline's")
    args = ap.parse_args()

    run = load(args.run)
    base = None
    for path in args.baseline:
        b = load(path)
        if base is None:
            base = b
            continue
        steps = {x["step"]: x for x in base["steps"]}
        for x in b["steps"]:
            if x["step"] not in steps:
                base["steps"].append(x)
                continue
            y = steps[x["step"]]
            for k, v in x.items():
                if isinstance(v, (int, float)) and k != "step":
                    y[k] = max(y.get(k, 0), v)
        for k, v in b["total"].items():
            if isinstance(v, (int, float)):
                base["total"][k] = max(base["total"].get(k, 0), v)
    base_steps = {s["step"]: s for s in base["steps"]} if base else {}
    fails = []
    for s in run["steps"]:
        b = base_steps.get(s["step"])
        tag = "step %s '%s'" % (s["step"], s["name"])
        checks = COUNTS if base else COUNTS + GOAL_ONLY
        for key, label in checks:
            got = s.get(key, 0)
            allowed = 0
            if b is not None and key not in b:
                continue  # a count the baseline's audit did not have yet
            if b is not None:
                allowed = b.get(key, 0) + max(args.noise_abs, args.noise_rel * b.get(key, 0))
            if got > allowed:
                fails.append("%s: %s %d (most %.1f mm), allowed %d" % (tag, label, got, s.get(key + "_most_mm", 0), allowed))
        med = s.get("frame_median_ms", 0)
        if b is not None:
            if med > max(args.frame_ms, b.get("frame_median_ms", 0) * args.frame_slack):
                fails.append("%s: frame median %.1f ms, baseline %.1f ms" % (tag, med, b.get("frame_median_ms", 0)))
            if s.get("frames_over_100ms", 0) > b.get("frames_over_100ms", 0) * 1.25 + 3:
                fails.append("%s: frames over 100 ms %d, baseline %d" % (tag, s.get("frames_over_100ms", 0), b.get("frames_over_100ms", 0)))
        elif med > args.frame_ms:
            fails.append("%s: frame median %.1f ms over %.1f ms" % (tag, med, args.frame_ms))

    t = run["total"]
    if base:
        bt = base["total"]
        for key in ("frame_median_ms", "frame_p99_ms"):
            if t.get(key, 0) > bt.get(key, 0) * args.total_slack:
                fails.append("whole run: %s %.1f, baseline %.1f" % (key, t.get(key, 0), bt.get(key, 0)))
    print("totals: " + ", ".join("%s %d" % (k, t.get(k, 0)) for k, _ in COUNTS + GOAL_ONLY)
          + ", inverted most %d, longest extension %.1f mm, frames over 100 ms %d, longest frame %.0f ms"
          % (t.get("inverted_most", 0), t.get("extension_most_mm", 0), t.get("frames_over_100ms", 0), t.get("frame_longest_ms", 0))
          + ", frame median %.1f ms, p99 %.1f ms" % (t.get("frame_median_ms", 0), t.get("frame_p99_ms", 0)))
    if base:
        bt = base["total"]
        print("baseline: " + ", ".join("%s %d" % (k, bt.get(k, 0)) for k, _ in COUNTS + GOAL_ONLY))
    if fails:
        print("FAIL")
        for f in fails:
            print("  " + f)
        return 1
    print("PASS")
    return 0


if __name__ == "__main__":
    sys.exit(main())
