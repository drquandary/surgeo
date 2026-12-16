#!/usr/bin/env python3
"""Synthetic, stdlib-only tests for peak_mesh_report.py."""

import io
import json
import sys
import tempfile
import unittest
from contextlib import redirect_stdout
from pathlib import Path

sys.path.insert(0, str(Path(__file__).resolve().parent))
import peak_mesh_report as pmr


N28_PEAK = (
    "[Surgeo] PeakMesh frame=6047 check=shaft organ='FJ2573 Duodenum (CT s1233)' "
    "at=(0.263938, 1.005259, 0.460983) radius_mm=2.50 mesh_unsigned_mm=0.018 "
    "field_age_frames=4 mesh_version=840 field_version=836"
)
N28_WIRE = (
    "[Surgeo] WirePeak check=shaft step=10070 frame=6047 tool='L hook electrode 1' "
    "at=(0.263938, 1.005259, 0.460983) radius_mm=2.50 live_mm=9.75 "
    "live='FJ2573 Duodenum (CT s1233)' built_mm=-5.92 "
    "built='FJ2573 Duodenum (CT s1233)' guard_mm=-5.50 guard_active=True "
    "guard_missing=False tip=(0.271653, 0.992831, 0.474565) "
    "axis=(0.362280, -0.679626, 0.637858) up=(0.335644, 0.733559, 0.590961)"
)
N29_PEAK = (
    "[Surgeo] PeakMesh frame=5669 check=shaft organ='FJ2573 Duodenum (CT s1233)' "
    "at=(0.258335, 1.014713, 0.458525) radius_mm=2.50 mesh_unsigned_mm=1.723 "
    "field_age_frames=0 mesh_version=838 field_version=838"
)
N29_WIRE = (
    "[Surgeo] WirePeak check=shaft step=9440 frame=5669 tool='L hook electrode 1' "
    "at=(0.258335, 1.014713, 0.458525) radius_mm=2.50 live_mm=9.25 "
    "live='FJ2573 Duodenum (CT s1233)' built_mm=-1.57 "
    "built='FJ2573 Duodenum (CT s1233)' guard_mm=-2.26 guard_active=True "
    "guard_missing=False tip=(0.276957, 0.983088, 0.481848) "
    "axis=(0.412345, -0.750514, 0.516431) up=(0.468288, 0.660855, 0.586496)"
)


def peak_line(frame=10, check="shaft", organ="organ", at="0.1, 0.2, 0.3",
              radius="2.50", unsigned="1.000", age="4", tail=None):
    if tail is None:
        tail = "mesh_unsigned_mm={} field_age_frames={} mesh_version=8 field_version=7".format(
            unsigned, age)
    return ("[Surgeo] PeakMesh frame={} check={} organ='{}' at=({}) "
            "radius_mm={} {}".format(frame, check, organ, at, radius, tail))


def wire_line(frame=10, check="shaft", organ="organ", at="0.1, 0.2, 0.3",
              radius="2.50", live="9.00", built="-1.00", guard="-5.00",
              guard_active="True", guard_missing="False", include_guard=True):
    text = ("[Surgeo] WirePeak check={} step=20 frame={} tool='L hook electrode 1' "
            "at=({}) radius_mm={} live_mm={} live='{}' built_mm={} built='{}'".format(
                check, frame, at, radius, live, organ, built, organ))
    if include_guard:
        text += " guard_mm={} guard_active={} guard_missing={}".format(
            guard, guard_active, guard_missing)
    return text + " tip=(0,0,0) axis=(1,0,0) up=(0,1,0)"


class PeakMeshReportTests(unittest.TestCase):
    def test_inactive_guard_and_inconsistent_radii(self):
        pair = pmr.parse_lines([peak_line(), wire_line(guard_active="False")])["pairs"][0]
        self.assertIsNone(pair["guard_clearance"])
        result = pmr.parse_lines([peak_line(radius="0.5"), wire_line()])
        self.assertFalse(result["confirmed_intersections"])

    def test_n28_confirmation_despite_guard_clearance_and_field_age(self):
        summary = pmr.parse_lines([N28_PEAK, N28_WIRE])
        self.assertEqual(summary["peak_mesh_rows"], 1)
        self.assertEqual(summary["wire_peak_rows"], 1)
        self.assertEqual(len(summary["pairs"]), 1)
        self.assertEqual(len(summary["unmatched_peak_mesh"]), 0)
        self.assertEqual(len(summary["unmatched_wire_peak"]), 0)
        row = summary["confirmed_intersections"][0]
        self.assertEqual(row["frame"], 6047)
        self.assertEqual(row["check"], "shaft")
        self.assertEqual(row["mesh_unsigned"], 0.018)
        self.assertEqual(row["radius"], 2.50)
        self.assertEqual(row["guard_clearance"], 5.50)
        self.assertEqual(row["field_age_frames"], 4)
        report = pmr.format_report(summary, "N28 synthetic")
        self.assertIn("Confirmed surface intersections", report)
        self.assertIn("mesh_unsigned_mm=0.018", report)
        self.assertIn("field_age_frames=4", report)
        self.assertIn("clearance 5.50 mm", report)
        self.assertNotIn("signed_depth_mm", report)
        self.assertNotIn("inside=", report)

    def test_n29_current_field_confirmation(self):
        summary = pmr.parse_lines([N29_PEAK, N29_WIRE])
        row = summary["confirmed_intersections"][0]
        self.assertEqual(row["frame"], 5669)
        self.assertEqual(row["mesh_unsigned"], 1.723)
        self.assertEqual(row["field_age_frames"], 0)
        self.assertEqual(row["guard_clearance"], 2.26)
        self.assertIn("field_age_frames=0", pmr.format_report(summary))

    def test_match_uses_frame_check_coordinates_and_live_organ(self):
        mesh = peak_line(frame=1, check="shaft", organ="target organ",
                         at="0.1, 0.2, 0.3")
        wire = wire_line(frame=1, check="shaft", organ="target organ",
                         at="0.100000, 0.200000, 0.300000")
        # A built organ is not the organ used for the PeakMesh join.
        wire = wire.replace("built='target organ'", "built='another organ'")
        summary = pmr.parse_lines([mesh, wire])
        self.assertEqual(len(summary["pairs"]), 1)
        self.assertEqual(summary["pairs"][0]["organ"], "target organ")

    def test_mismatch_in_any_match_key_leaves_rows_unmatched(self):
        base_peak = peak_line()
        base_wire = wire_line()
        variants = [
            wire_line(frame=11),
            wire_line(check="static"),
            wire_line(at="0.1, 0.2, 0.300001"),
            wire_line(organ="other organ"),
        ]
        for changed in variants:
            with self.subTest(changed=changed):
                summary = pmr.parse_lines([base_peak, changed])
                self.assertEqual(len(summary["pairs"]), 0)
                self.assertEqual(len(summary["unmatched_peak_mesh"]), 1)
                self.assertEqual(len(summary["unmatched_wire_peak"]), 1)
                self.assertEqual(summary["confirmed_intersections"], [])
        self.assertEqual(len(pmr.parse_lines([base_peak, base_wire])["pairs"]), 1)

    def test_unsigned_must_be_strictly_less_than_radius(self):
        for unsigned, expected in (("2.499", 1), ("2.500", 0), ("2.572", 0)):
            with self.subTest(unsigned=unsigned):
                summary = pmr.parse_lines([
                    peak_line(unsigned=unsigned), wire_line()])
                self.assertEqual(len(summary["confirmed_intersections"]), expected)
        report = pmr.format_report(pmr.parse_lines([
            peak_line(unsigned="2.572"), wire_line()]))
        self.assertIn("mesh_unsigned_mm=2.572", report)
        self.assertIn("Confirmed surface intersections", report)
        self.assertIn("none", report)

    def test_missing_mesh_or_wire_is_explicit_and_not_success(self):
        wire_only = pmr.parse_lines([wire_line()])
        self.assertEqual(len(wire_only["unmatched_wire_peak"]), 1)
        self.assertEqual(wire_only["confirmed_intersections"], [])
        self.assertIn("WirePeak no PeakMesh", pmr.format_report(wire_only))

        mesh_only = pmr.parse_lines([peak_line()])
        self.assertEqual(len(mesh_only["unmatched_peak_mesh"]), 1)
        self.assertEqual(mesh_only["confirmed_intersections"], [])
        self.assertIn("PeakMesh no WirePeak", pmr.format_report(mesh_only))

        for tail, status in (("mesh=unavailable", "unavailable"),
                             ("mesh=unsupported", "unsupported"),
                             ("field_age_frames=3", "missing")):
            with self.subTest(status=status):
                summary = pmr.parse_lines([peak_line(tail=tail), wire_line()])
                self.assertEqual(len(summary["pairs"]), 1)
                self.assertEqual(summary["pairs"][0]["mesh_status"], status)
                self.assertEqual(summary["confirmed_intersections"], [])
                self.assertEqual(len(summary["mesh_unavailable"]), 1)
                self.assertIn("no intersection inferred", pmr.format_report(summary))

    def test_missing_guard_or_age_does_not_hide_confirmed_intersection(self):
        summary = pmr.parse_lines([
            peak_line(tail="mesh_unsigned_mm=1.250"),
            wire_line(include_guard=False),
        ])
        self.assertEqual(len(summary["confirmed_intersections"]), 1)
        report = pmr.format_report(summary)
        self.assertIn("guard=not logged", report)
        self.assertIn("field_age=not logged", report)

        missing_guard = pmr.parse_lines([
            peak_line(), wire_line(guard="missing", guard_missing="True")])
        row = missing_guard["confirmed_intersections"][0]
        self.assertIsNone(row["guard_clearance"])
        self.assertIn("guard=missing", pmr.format_report(missing_guard))

    def test_invalid_unsigned_or_radius_never_confirms(self):
        for unsigned in ("nan", "inf", "-1.0", "missing"):
            with self.subTest(unsigned=unsigned):
                summary = pmr.parse_lines([
                    peak_line(unsigned=unsigned), wire_line()])
                self.assertEqual(summary["pairs"][0]["mesh_status"], "invalid")
                self.assertEqual(summary["confirmed_intersections"], [])
        no_radius = pmr.parse_lines([
            peak_line(radius="nan"), wire_line(radius="nan")])
        self.assertEqual(no_radius["confirmed_intersections"], [])

    def test_duplicate_keys_are_one_to_one(self):
        summary = pmr.parse_lines([
            peak_line(), peak_line(unsigned="0.500"),
            wire_line(), wire_line(),
        ])
        self.assertEqual(len(summary["pairs"]), 2)
        self.assertEqual(len(summary["unmatched_peak_mesh"]), 0)
        self.assertEqual(len(summary["unmatched_wire_peak"]), 0)
        self.assertEqual(len(pmr.parse_lines([
            peak_line(), wire_line(), wire_line()])["unmatched_wire_peak"]), 1)

    def test_incomplete_and_truncated_lines_do_not_crash_or_pass(self):
        text = (
            "[Surgeo] PeakMesh frame=12 check=shaft\n"
            "[Surgeo] WirePeak check=shaft step=\n"
            "[Surgeo] PeakMesh frame=13 check=shaft organ='organ' at=(bad) "
            "radius_mm=2.5 mesh=unavailable\n"
            "garbage\n"
        )
        summary = pmr.parse_lines(text.splitlines())
        self.assertEqual(summary["peak_mesh_rows"], 2)
        self.assertEqual(summary["wire_peak_rows"], 1)
        self.assertEqual(summary["confirmed_intersections"], [])
        report = pmr.format_report(summary, "partial")
        self.assertIn("Unmatched/missing rows", report)
        self.assertIn("Procedure completion: not evaluated.", report)
        self.assertNotIn("PASS", report)

    def test_empty_input_has_no_verdict(self):
        report = pmr.summarize([], "empty")
        self.assertIn("matched pairs=0", report)
        self.assertIn("Closest matched unsigned sample: none", report)
        self.assertIn("Procedure completion: not evaluated.", report)
        self.assertNotIn("PASS", report)

    def test_json_command_on_file(self):
        with tempfile.TemporaryDirectory() as td:
            path = Path(td) / "lprobe_synthetic.log"
            path.write_text(N28_PEAK + "\n" + N28_WIRE + "\n", encoding="ascii")
            out = io.StringIO()
            with redirect_stdout(out):
                rc = pmr.main([str(path), "--json"])
            self.assertEqual(rc, 0)
            payload = json.loads(out.getvalue())
            self.assertEqual(payload["source"], str(path))
            self.assertEqual(len(payload["summary"]["confirmed_intersections"]), 1)
            self.assertEqual(
                payload["summary"]["confirmed_intersections"][0]["guard_clearance"],
                5.50)


if __name__ == "__main__":
    unittest.main()