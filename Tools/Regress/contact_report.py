#!/usr/bin/env python3
"""Dependency-free motion-diagnostic summary for Surgeo lprobe logs.

Usage: python contact_report.py LOG_OR_RUN_DIR [MORE ...] [-]

Reports only what the log contains. Missing/truncated sections are not
interpreted as success, and no procedure verdict is produced.
"""

import argparse
import json
import re
import sys
from collections import Counter
from pathlib import Path

REJECTIONS = (
    "reach", "particle_overlap", "particle_tunnel", "static", "tool",
    "burn", "unknown",
)
ROUTE_RE = re.compile(
    r"\[Surgeo\] Contact route (?P<tool>.*?) arrived=(?P<arrived>\d+)/"
    r"(?P<total>\d+) result=(?P<result>[^\r\n]*)")
NO_CHOICES_RE = re.compile(r"\[Surgeo\] Contact search no choices(?:\s|$)")
INT_FIELD_RE = {k: re.compile(r"\b" + k + r"=(-?\d+)") for k in ("tested",) + REJECTIONS}
WIRE_RE = re.compile(
    r"\[Surgeo\] WirePeak check=(?P<check>\S+) step=(?P<step>-?\d+) "
    r"frame=(?P<frame>-?\d+) tool='(?P<tool>[^']*)'.*?"
    r"\bradius_mm=(?P<radius>\S+)\s+live_mm=(?P<live>\S+) "
    r"live='(?P<live_name>[^']*)' built_mm=(?P<built>\S+) "
    r"built='(?P<built_name>[^']*)'"
    r"(?: guard_mm=(?P<guard>\S+))?"
    r"(?: guard_active=(?P<guard_active>\S+))?"
    r"(?: guard_missing=(?P<guard_missing>\S+))?")
JOIN_RE = re.compile(
    r"\[Surgeo\] Plan \(world\): (?P<tissue>.*?) along '(?P<line>[^']*)' "
    r"\(join line to (?P<other>.*?), (?P<strokes>\d+) strokes?, radius "
    r"(?P<radius>[\d.]+) mm\): joins before (?P<before>\d+), "
    r"let go (?P<released>\d+), left (?P<left>\d+)"
    r"(?:, slivers (?P<slivers>\d+))?(?P<tail>[^\r\n]*)")
PLAN_FAIL_RE = re.compile(r"\[Surgeo\] Plan: NOT DONE: (?P<reason>[^\r\n]*)")


def _number(text):
    try:
        return float(text)
    except (TypeError, ValueError):
        return None


def _int_fields(line):
    line = line.replace(" other_tool=", " tool=")
    found = {}
    for key, pattern in INT_FIELD_RE.items():
        match = pattern.search(line)
        if match:
            found[key] = int(match.group(1))
    return found


def new_summary():
    return {
        "routes": [],
        "failed_reasons": Counter(),
        "edge_blocks": Counter(),
        "diagnostic_rows": 0,
        "candidate_rows": 0,
        "setup_rows": 0,
        "setup_unknown": 0,
        "tested": 0,
        "rejections": Counter(),
        "peaks": {},
        "joins": [],
        "plan_failures": [],
    }


def parse_lines(lines):
    """Parse complete or partial log lines into an insertion-ordered summary."""
    s = new_summary()
    for line in lines:
        if "[Surgeo] Contact edge " in line:
            # One recorded rejection per failed search or interrupted move.
            why = line.partition("rejection=")[2].partition(" at=")[0].strip()
            if why:
                s["edge_blocks"][why] += 1
        route = ROUTE_RE.search(line)
        if route:
            arrived, total = int(route.group("arrived")), int(route.group("total"))
            result = route.group("result").strip()
            s["routes"].append((arrived, total, result, route.group("tool")))
            if result != "complete":
                s["failed_reasons"][result] += 1

        # Deliberately not "Contact search roll=...": only no-choice tallies.
        if NO_CHOICES_RE.search(line):
            fields = _int_fields(line)
            s["diagnostic_rows"] += 1
            if "tested" not in fields:
                # A torn final line still does not invalidate earlier data.
                s["setup_rows"] += 1
                continue
            tested = max(0, fields["tested"])
            if tested == 0:
                # Setup failures (world/clearance/port/axis) have unknown=1 but
                # no candidates; do not let them distort candidate percentages.
                s["setup_rows"] += 1
                s["setup_unknown"] += fields.get("unknown", 0)
                continue
            s["candidate_rows"] += 1
            s["tested"] += tested
            for key in REJECTIONS:
                s["rejections"][key] += max(0, fields.get(key, 0))

        wire = WIRE_RE.search(line)
        if wire:
            row = {
                "check": wire.group("check"),
                "step": int(wire.group("step")),
                "frame": int(wire.group("frame")),
                "tool": wire.group("tool"),
                "live": _number(wire.group("live")),
                "live_name": wire.group("live_name"),
                "built": _number(wire.group("built")),
                "built_name": wire.group("built_name"),
                "guard": _number(wire.group("guard")),
                "guard_raw": wire.group("guard"),
                "guard_active": wire.group("guard_active"),
                "guard_missing": wire.group("guard_missing"),
            }
            if row["live"] is not None:
                old = s["peaks"].get(row["check"])
                if old is None or row["live"] > old["live"]:
                    s["peaks"][row["check"]] = row

        join = JOIN_RE.search(line)
        if join:
            slivers = join.group("slivers")
            s["joins"].append({
                "tissue": join.group("tissue"),
                "line": join.group("line"),
                "other": join.group("other"),
                "before": int(join.group("before")),
                "released": int(join.group("released")),
                "left": int(join.group("left")),
                "slivers": int(slivers) if slivers is not None else None,
                "tail": join.group("tail").strip(),
            })

        plan = PLAN_FAIL_RE.search(line)
        if plan:
            s["plan_failures"].append(plan.group("reason").strip())
    return s


def _pct(count, total):
    return "n/a" if total <= 0 else "{:.1f}%".format(100.0 * count / total)


def _signed(value):
    return "n/a" if value is None else "{:+.2f}".format(value)


def _reading(value, name=""):
    if value is None:
        return "missing/none"
    kind = "overlap" if value > 0 else "clearance" if value < 0 else "flush"
    return "{:.2f} mm ({}{}){}".format(
        value, kind, "" if abs(value) < 1e-9 else " {:.2f} mm".format(abs(value)),
        ", " + name if name else "")


def _peak_line(row):
    where = "check={} step={} frame={} tool='{}' live='{}'".format(
        row["check"], row["step"], row["frame"], row["tool"], row["live_name"])
    out = "live={:.2f} mm; matched built={}; ".format(row["live"], _reading(row["built"], row["built_name"]))
    if row["guard_raw"] is None:
        out += "guard=not logged"
    elif row["guard"] is None:
        flags = []
        if row["guard_active"] is not None:
            flags.append("active=" + row["guard_active"])
        if row["guard_missing"] is not None:
            flags.append("missing=" + row["guard_missing"])
        out += "guard=missing" + (" (" + ", ".join(flags) + ")" if flags else "")
    else:
        out += "guard=" + _reading(row["guard"])
    out += "; live-built=" + _signed(None if row["built"] is None else row["live"] - row["built"])
    if row["guard"] is not None:
        out += ", live-guard=" + _signed(row["live"] - row["guard"])
    return where + "; " + out


def format_report(s, source="log"):
    lines = ["Motion diagnostics: " + source,
             "(positive mm = overlap/penetration; negative mm = clearance; no procedure verdict)"]

    if s["routes"]:
        completed = sum(result == "complete" and a == t and t > 0
                        for a, t, result, _ in s["routes"])
        lines.append(f"Complete strokes: {completed}/{len(s['routes'])}")
        if all(a == 0 for a, _, _, _ in s["routes"]):
            lines.append("WARNING: No recorded stroke reached its first target.")
    for row in s["joins"]:
        if row["before"] > 0 and row["released"] == 0:
            lines.append(f"WARNING: Zero releases on {row['tissue']} / {row['line']} ({row['left']} left).")
    if s["edge_blocks"]:
        lines.append("Last reported edge rejections (separate from candidate counts):")
        for why, count in s["edge_blocks"].most_common():
            lines.append(f"  {count} x {why}")
    lines.append("Failed stroke reasons:")
    if s["failed_reasons"]:
        for reason, count in s["failed_reasons"].items():
            lines.append("  {}: {}".format(reason, count))
    else:
        lines.append("  none logged (not evidence of a complete procedure)")

    lines.append("Ordered arrivals (route log order): " +
                 (", ".join("{}/{}".format(a, t) for a, t, _, _ in s["routes"]) or "none logged"))
    arrival_counts = Counter("{}/{}".format(a, t) for a, t, _, _ in s["routes"])
    lines.append("Arrival counts (first-seen order): " +
                 ("; ".join("{}={}".format(k, v) for k, v in arrival_counts.items()) or "none logged"))

    lines.append("No-choice candidate rejections: {} diagnostic rows, {} candidate rows, {} setup-only rows; {} tested candidates".format(
        s["diagnostic_rows"], s["candidate_rows"], s["setup_rows"], s["tested"]))
    if s["tested"]:
        for key in REJECTIONS:
            count = s["rejections"][key]
            lines.append("  {}={}/{} ({})".format(key, count, s["tested"], _pct(count, s["tested"])))
        classified = sum(s["rejections"].values())
        if classified != s["tested"]:
            lines.append("  note: categories sum to {}, not tested={}; log may be partial".format(classified, s["tested"]))
    else:
        lines.append("  no candidate diagnostics")
    if s["setup_unknown"]:
        lines.append("  setup unknown={} (no candidate; excluded from candidate percentages)".format(s["setup_unknown"]))

    lines.append("Peak WirePeak live readings (built/guard are matched to the same row):")
    if s["peaks"]:
        rows = list(s["peaks"].values())
        overall = max(rows, key=lambda row: row["live"])
        lines.append("  overall: " + _peak_line(overall))
        for row in rows:
            lines.append("  by check: " + _peak_line(row))
    else:
        lines.append("  none logged")

    lines.append("Joins cleanup vs left (per line; overlapping lines are never summed):")
    if s["joins"]:
        for j in s["joins"]:
            if j["slivers"] is None:
                cleanup = "slivers=not logged"
            else:
                other = j["released"] - j["slivers"]
                cleanup = "slivers={} other_released={}".format(
                    j["slivers"], other if other >= 0 else "inconsistent")
            status = j["tail"] or "status not logged"
            lines.append("  {} '{}' -> {}: before={} released={} ({}) left={} {}".format(
                j["tissue"], j["line"], j["other"], j["before"], j["released"],
                cleanup, j["left"], status))
    else:
        lines.append("  none logged")

    lines.append("Plan NOT DONE reasons (action-level, not a procedure verdict):")
    if s["plan_failures"]:
        lines.extend("  " + reason for reason in s["plan_failures"])
    else:
        lines.append("  none logged")
    lines.append("Procedure completion: not evaluated.")
    return "\n".join(lines)


def summarize(lines, source="log"):
    return format_report(parse_lines(lines), source)


def _paths(path):
    if path == "-":
        return [path]
    p = Path(path)
    if p.is_dir():
        found = sorted(p.glob("lprobe*.log"))
        if not found:
            found = sorted(p.glob("*lprobe*.log"))
        return found
    return [p]


def main(argv=None):
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("logs", nargs="+", help="lprobe log, run directory, or - for stdin")
    parser.add_argument("--json", action="store_true", help="machine-readable parsed values")
    args = parser.parse_args(argv)
    if "-" in args.logs and len(args.logs) > 1:
        parser.error("stdin (-) cannot be combined with file paths")
    paths = []
    for item in args.logs:
        paths.extend(_paths(item))
    if not paths:
        parser.error("no lprobe log found")
    status = 0
    reports = []
    for path in paths:
        try:
            if path == "-":
                text = sys.stdin.read()
                source = "stdin"
            else:
                text = Path(path).read_text(encoding="utf-8", errors="replace")
                source = str(path)
            parsed = parse_lines(text.splitlines())
            reports.append((source, parsed))
        except OSError as exc:
            print("error: {}: {}".format(path, exc), file=sys.stderr)
            status = 1
    for index, (source, parsed) in enumerate(reports):
        if index:
            print()
        if args.json:
            payload = dict(parsed)
            payload["failed_reasons"] = dict(parsed["failed_reasons"])
            payload["rejections"] = dict(parsed["rejections"])
            print(json.dumps({"source": source, "summary": payload}, indent=2))
        else:
            print(format_report(parsed, source))
    return status


if __name__ == "__main__":
    raise SystemExit(main())