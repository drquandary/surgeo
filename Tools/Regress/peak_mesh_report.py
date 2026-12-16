#!/usr/bin/env python3
"""Offline PeakMesh/WirePeak unsigned surface-intersection diagnostic.

Usage: python peak_mesh_report.py LOG_OR_RUN_DIR [MORE ...] [-]

PeakMesh rows are matched to WirePeak rows on frame, check, the three
coordinates in at=(...), and organ (the WirePeak live organ).  A matched row
confirms only that the unsigned mesh distance is less than the tool radius.
Guard readings and field age are reported as context; neither can turn the
unsigned distance into a signed depth.  No inside/outside inference is made.
"""

import argparse
import json
import math
import re
import sys
from collections import defaultdict
from pathlib import Path

PEAK_MARKER = "[Surgeo] PeakMesh"
WIRE_MARKER = "[Surgeo] WirePeak"
TOKEN_RE = re.compile(r"([A-Za-z_][A-Za-z0-9_]*)=('(?:[^']*)'|\([^)]*\)|\S+)")


def _fields(text):
    """Read key=value diagnostics without requiring a fixed field order."""
    found = {}
    for match in TOKEN_RE.finditer(text):
        value = match.group(2)
        if len(value) >= 2 and value[0] == "'" and value[-1] == "'":
            value = value[1:-1]
        found[match.group(1)] = value
    return found


def _number(value):
    try:
        number = float(value)
    except (TypeError, ValueError):
        return None
    return number if math.isfinite(number) else None


def _integer(value):
    try:
        return int(value)
    except (TypeError, ValueError):
        return None


def _boolean(value):
    if value == "True":
        return True
    if value == "False":
        return False
    return None


def _point(value):
    """Return (match coordinate tuple, display text), or (None, text)."""
    if value is None:
        return None, ""
    text = value.strip()
    if len(text) >= 2 and text[0] == "(" and text[-1] == ")":
        text = text[1:-1]
    parts = text.split(",")
    if len(parts) != 3:
        return None, text
    try:
        xyz = tuple(float(part) for part in parts)
    except ValueError:
        return None, text
    if not all(math.isfinite(v) for v in xyz):
        return None, text
    # Equal decimal spellings such as 0.1 and 0.100000 compare equal as floats;
    # distinct coordinates stay distinct (no spatial tolerance is applied).
    return xyz, text


def _peak_record(fields, order):
    point, at_text = _point(fields.get("at"))
    unsigned = _number(fields.get("mesh_unsigned_mm"))
    mesh_status = "ok"
    if unsigned is None or unsigned < 0:
        if "mesh_unsigned_mm" in fields:
            mesh_status = "invalid"
        elif "mesh" in fields:
            mesh_status = fields["mesh"] or "missing"
        else:
            mesh_status = "missing"
        unsigned = None
    return {
        "kind": "PeakMesh",
        "order": order,
        "frame": _integer(fields.get("frame")),
        "check": fields.get("check"),
        "organ": fields.get("organ"),
        "point": point,
        "at_text": at_text,
        "radius": _number(fields.get("radius_mm")),
        "radius_raw": fields.get("radius_mm"),
        "mesh_unsigned": unsigned,
        "mesh_unsigned_raw": fields.get("mesh_unsigned_mm"),
        "mesh_status": mesh_status,
        "field_age_frames": _integer(fields.get("field_age_frames")),
        "field_age_raw": fields.get("field_age_frames"),
        "mesh_version": _integer(fields.get("mesh_version")),
        "field_version": _integer(fields.get("field_version")),
    }


def _wire_record(fields, order):
    point, at_text = _point(fields.get("at"))
    return {
        "kind": "WirePeak",
        "order": order,
        "frame": _integer(fields.get("frame")),
        "step": _integer(fields.get("step")),
        "check": fields.get("check"),
        "tool": fields.get("tool"),
        "organ": fields.get("live"),
        "point": point,
        "at_text": at_text,
        "radius": _number(fields.get("radius_mm")),
        "radius_raw": fields.get("radius_mm"),
        "live": _number(fields.get("live_mm")),
        "live_raw": fields.get("live_mm"),
        "live_name": fields.get("live"),
        "built": _number(fields.get("built_mm")),
        "built_raw": fields.get("built_mm"),
        "built_name": fields.get("built"),
        "guard": _number(fields.get("guard_mm")),
        "guard_raw": fields.get("guard_mm"),
        "guard_active": _boolean(fields.get("guard_active")),
        "guard_missing": _boolean(fields.get("guard_missing")),
    }


def _match_key(record):
    if record["frame"] is None or not record["check"]:
        return None
    if record["point"] is None or not record["organ"]:
        return None
    return record["frame"], record["check"], record["point"], record["organ"]


def _guard_clearance(wire):
    """A negative guard reading is clearance; missing readings prove nothing."""
    if wire["guard"] is None or wire["guard"] >= 0:
        return None
    if wire["guard_missing"] is True or wire["guard_active"] is False:
        return None
    return -wire["guard"]


def _pair(mesh, wire):
    radius = wire["radius"]
    radius_source = "WirePeak"
    if radius is None:
        radius = mesh["radius"]
        radius_source = "PeakMesh"
    if radius is None:
        radius_source = "missing"

    mismatch = (mesh["radius"] is not None and wire["radius"] is not None and
                abs(mesh["radius"] - wire["radius"]) > 1e-9)
    unsigned = mesh["mesh_unsigned"] if mesh["mesh_status"] == "ok" else None
    confirmed = (not mismatch and unsigned is not None and radius is not None and radius > 0 and
                 unsigned < radius)
    return {
        "order": min(mesh["order"], wire["order"]),
        "frame": wire["frame"] if wire["frame"] is not None else mesh["frame"],
        "step": wire["step"],
        "check": wire["check"] or mesh["check"],
        "organ": wire["organ"] or mesh["organ"],
        "at_text": wire["at_text"] or mesh["at_text"],
        "point": wire["point"] or mesh["point"],
        "tool": wire["tool"],
        "radius": radius,
        "radius_source": radius_source,
        "radius_mismatch": mismatch,
        "mesh_radius": mesh["radius"],
        "mesh_unsigned": unsigned,
        "mesh_status": mesh["mesh_status"],
        "mesh_unsigned_raw": mesh["mesh_unsigned_raw"],
        "field_age_frames": mesh["field_age_frames"],
        "field_age_raw": mesh["field_age_raw"],
        "mesh_version": mesh["mesh_version"],
        "field_version": mesh["field_version"],
        "live": wire["live"],
        "live_raw": wire["live_raw"],
        "live_name": wire["live_name"],
        "built": wire["built"],
        "built_raw": wire["built_raw"],
        "built_name": wire["built_name"],
        "guard": wire["guard"],
        "guard_raw": wire["guard_raw"],
        "guard_active": wire["guard_active"],
        "guard_missing": wire["guard_missing"],
        "guard_clearance": _guard_clearance(wire),
        "confirmed": confirmed,
    }


def _unmatched(record, reason):
    row = dict(record)
    row["reason"] = reason
    return row


def new_summary():
    return {
        "peak_mesh_rows": 0,
        "wire_peak_rows": 0,
        "pairs": [],
        "unmatched_peak_mesh": [],
        "unmatched_wire_peak": [],
        "confirmed_intersections": [],
        "mesh_unavailable": [],
    }


def match_records(meshes, wires):
    """One-to-one match on frame/check/coordinates/organ, in log order."""
    mesh_by_key = defaultdict(list)
    wire_by_key = defaultdict(list)
    unmatched_mesh = []
    unmatched_wire = []

    for record in meshes:
        key = _match_key(record)
        if key is None:
            unmatched_mesh.append(_unmatched(record, "incomplete match key"))
        else:
            mesh_by_key[key].append(record)
    for record in wires:
        key = _match_key(record)
        if key is None:
            unmatched_wire.append(_unmatched(record, "incomplete match key"))
        else:
            wire_by_key[key].append(record)

    pairs = []
    for key, mesh_rows in mesh_by_key.items():
        wire_rows = wire_by_key.get(key, [])
        count = min(len(mesh_rows), len(wire_rows))
        pairs.extend(_pair(mesh_rows[i], wire_rows[i]) for i in range(count))
        unmatched_mesh.extend(
            _unmatched(row, "no WirePeak with same frame/check/coordinates/organ")
            for row in mesh_rows[count:])
    for key, wire_rows in wire_by_key.items():
        mesh_rows = mesh_by_key.get(key, [])
        count = min(len(mesh_rows), len(wire_rows))
        unmatched_wire.extend(
            _unmatched(row, "no PeakMesh with same frame/check/coordinates/organ")
            for row in wire_rows[count:])

    # Pair each key in log order, then restore the original interleaved order.
    pairs.sort(key=lambda row: row["order"])
    return pairs, unmatched_mesh, unmatched_wire


def parse_lines(lines):
    """Parse complete or partial log lines; missing data is never success."""
    summary = new_summary()
    meshes = []
    wires = []
    for order, line in enumerate(lines):
        if PEAK_MARKER in line:
            summary["peak_mesh_rows"] += 1
            meshes.append(_peak_record(
                _fields(line.split(PEAK_MARKER, 1)[1]), order))
        elif WIRE_MARKER in line:
            summary["wire_peak_rows"] += 1
            wires.append(_wire_record(
                _fields(line.split(WIRE_MARKER, 1)[1]), order))
    pairs, unmatched_mesh, unmatched_wire = match_records(meshes, wires)
    summary["pairs"] = pairs
    summary["unmatched_peak_mesh"] = unmatched_mesh
    summary["unmatched_wire_peak"] = unmatched_wire
    summary["confirmed_intersections"] = [row for row in pairs if row["confirmed"]]
    summary["mesh_unavailable"] = [row for row in pairs
                                   if row["mesh_status"] != "ok"]
    return summary


def _at(row):
    if row.get("point") is not None:
        return "at=(" + ", ".join("{:.6f}".format(v) for v in row["point"]) + ")"
    if row.get("at_text"):
        return "at=(" + row["at_text"] + ")"
    return "at=missing"


def _identity(row):
    return "frame={} check={} organ='{}' {}".format(
        row.get("frame") if row.get("frame") is not None else "missing",
        row.get("check") or "missing",
        row.get("organ") or "missing",
        _at(row),
    )


def _guard_text(row):
    if row.get("guard_raw") is None:
        return "guard=not logged"
    flags = []
    if row.get("guard_active") is not None:
        flags.append("active=" + str(row["guard_active"]))
    if row.get("guard_missing") is not None:
        flags.append("missing=" + str(row["guard_missing"]))
    if row.get("guard") is None or row.get("guard_missing") is True:
        return "guard=missing" + ((" (" + ", ".join(flags) + ")") if flags else "")
    text = "guard={:.2f} mm".format(row["guard"])
    if row["guard_clearance"] is not None:
        text += " (clearance {:.2f} mm".format(row["guard_clearance"])
        text += (", " + ", ".join(flags)) if flags else ""
        text += ")"
    elif flags:
        text += " (" + ", ".join(flags) + ")"
    return text


def _age_text(row):
    if row.get("field_age_raw") is None:
        return "field_age=not logged"
    if row.get("field_age_frames") is None:
        return "field_age=invalid({})"
    return "field_age_frames={}".format(row["field_age_frames"])


def _radius_text(row):
    if row.get("radius") is None:
        return "radius=missing"
    text = "radius_mm={:.3f}".format(row["radius"])
    if row.get("radius_source") != "WirePeak":
        text += " (from {})".format(row["radius_source"])
    return text


def _confirmed_line(row):
    parts = [
        _identity(row),
        "tool='{}'".format(row["tool"] or "missing"),
        _radius_text(row),
        "mesh_unsigned_mm={:.3f}".format(row["mesh_unsigned"]),
        _age_text(row),
        _guard_text(row),
    ]
    if row.get("radius_mismatch"):
        parts.append("radius mismatch: PeakMesh={} WirePeak={}".format(
            row.get("mesh_radius"), row.get("radius")))
    if row.get("live_raw") is not None:
        parts.append("live_mm={}".format(row["live_raw"]))
    if row.get("built_raw") is not None:
        parts.append("built_mm={}".format(row["built_raw"]))
    if row.get("mesh_version") is not None or row.get("field_version") is not None:
        parts.append("mesh_version={} field_version={}".format(
            row.get("mesh_version") if row.get("mesh_version") is not None else "missing",
            row.get("field_version") if row.get("field_version") is not None else "missing"))
    return "  " + " ".join(parts)


def _closest_line(row):
    return "  {} {} mesh_unsigned_mm={:.3f} {}".format(
        _identity(row), _radius_text(row), row["mesh_unsigned"], _age_text(row))


def format_report(summary, source="log"):
    pairs = summary["pairs"]
    confirmed = summary["confirmed_intersections"]
    lines = [
        "PeakMesh/WirePeak diagnostics: " + source,
        "(unsigned check only: mesh_unsigned_mm < radius_mm confirms a surface "
        "intersection; guard/live/built readings and field age do not provide "
        "a signed depth or inside/outside inference)",
        "Rows: PeakMesh={} WirePeak={}; matched pairs={}".format(
            summary["peak_mesh_rows"], summary["wire_peak_rows"], len(pairs)),
    ]

    measured = [row for row in pairs if row["mesh_unsigned"] is not None]
    if measured:
        closest = min(measured, key=lambda row: row["mesh_unsigned"])
        lines.append("Closest matched unsigned sample:")
        lines.append(_closest_line(closest))
    else:
        lines.append("Closest matched unsigned sample: none")

    with_guard_clearance = sum(row["guard_clearance"] is not None for row in confirmed)
    with_age = sum(row["field_age_frames"] is not None and row["field_age_frames"] > 0
                   for row in confirmed)
    lines.append(
        "Confirmed surface intersections (mesh_unsigned_mm < radius_mm): {} "
        "(guard clearance reported={}; field_age_frames>0={})".format(
            len(confirmed), with_guard_clearance, with_age))
    if confirmed:
        lines.extend(_confirmed_line(row) for row in confirmed)
    else:
        lines.append("  none")

    unavailable = summary["mesh_unavailable"]
    lines.append("Matched rows without an unsigned mesh measurement: {}".format(
        len(unavailable)))
    for row in unavailable:
        lines.append("  {} mesh={} (no intersection inferred)".format(
            _identity(row), row["mesh_status"]))

    lines.append("Unmatched/missing rows:")
    if not summary["unmatched_peak_mesh"] and not summary["unmatched_wire_peak"]:
        lines.append("  none")
    for row in summary["unmatched_peak_mesh"]:
        lines.append("  PeakMesh {}: {}".format(row["reason"], _identity(row)))
    for row in summary["unmatched_wire_peak"]:
        lines.append("  WirePeak {}: {}".format(row["reason"], _identity(row)))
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
                parsed = parse_lines(sys.stdin)
                source = "stdin"
            else:
                with Path(path).open("r", encoding="utf-8", errors="replace") as handle:
                    parsed = parse_lines(handle)
                source = str(path)
            reports.append((source, parsed))
        except OSError as exc:
            print("error: {}: {}".format(path, exc), file=sys.stderr)
            status = 1
    for index, (source, parsed) in enumerate(reports):
        if index:
            print()
        if args.json:
            print(json.dumps({"source": source, "summary": parsed}, indent=2))
        else:
            print(format_report(parsed, source))
    return status


if __name__ == "__main__":
    raise SystemExit(main())