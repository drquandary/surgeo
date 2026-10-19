#!/usr/bin/env python3
"""Gate a clip audit (clip_audit.json from -surgeo-clip-audit) against a baseline audit, or against zero.

  clip_gate.py RUN.json                 the goal: nothing passes through anything (every count 0) and real time
  clip_gate.py RUN.json BASELINE.json   no worse than the baseline: per step, each count at most the baseline's
                                        plus the noise allowance, frame median and frames over 100 ms no higher

Runs are not deterministic, so "no worse" allows max(--noise-abs, --noise-rel x baseline) more per count.
Steps are matched by index; a step in the run missing from the baseline is checked against zero.
Exit code 0 pass, 1 fail. Prints one line per failure and a table of the totals.
"""
import argparse
import json
import sys

COUNTS = [
    ("in_organ_new", "soft inside an organ, deeper than as built"),
    ("behind_lining_new", "soft behind the lining, deeper than as built"),
    ("soft_in_tool", "soft in a shaft or cannula"),
    ("anatomy_in_tool", "anatomy in a shaft"),
    ("jumps", "drawn jumps"),
]
GOAL_ONLY = [
    ("in_organ", "soft inside an organ (against zero)"),
    ("behind_lining", "soft behind the lining (against zero)"),
]


def load(path):
    with open(path, encoding="utf-8") as f:
        return json.load(f)


def main():
    ap = argparse.ArgumentParser()
    ap.add_argument("run")
    ap.add_argument("baseline", nargs="?")
    ap.add_argument("--noise-abs", type=float, default=10)
    ap.add_argument("--noise-rel", type=float, default=0.25)
    ap.add_argument("--frame-ms", type=float, default=33.3, help="real-time budget for a step's median frame (11.1 for VR)")
    ap.add_argument("--frame-slack", type=float, default=1.1, help="a step's median may be this times the baseline's")
    args = ap.parse_args()

    run = load(args.run)
    base = load(args.baseline) if args.baseline else None
    base_steps = {s["step"]: s for s in base["steps"]} if base else {}
    fails = []
    for s in run["steps"]:
        b = base_steps.get(s["step"])
        tag = "step %s '%s'" % (s["step"], s["name"])
        checks = COUNTS if base else COUNTS + GOAL_ONLY
        for key, label in checks:
            got = s.get(key, 0)
            allowed = 0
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
    print("totals: " + ", ".join("%s %d" % (k, t.get(k, 0)) for k, _ in COUNTS + GOAL_ONLY)
          + ", inverted most %d, longest extension %.1f mm, frames over 100 ms %d, longest frame %.0f ms"
          % (t.get("inverted_most", 0), t.get("extension_most_mm", 0), t.get("frames_over_100ms", 0), t.get("frame_longest_ms", 0)))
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
