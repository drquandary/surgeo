#!/usr/bin/env python3
"""Synthetic, stdlib-only tests for contact_report.py."""

import io
import tempfile
import unittest
from contextlib import redirect_stdout
from pathlib import Path

import sys
sys.path.insert(0, str(Path(__file__).resolve().parent))
import contact_report as cr


NO_CHOICES_1 = (
    "[Surgeo] Contact search no choices tool='hook' phase='cut' "
    "seam=(1.0, 2.0, 3.0) tested=4 reach=1 particle_overlap=1 "
    "particle_tunnel=1 static=1 tool=0 burn=0 unknown=0\n")
NO_CHOICES_2 = (
    "[Surgeo] Contact search no choices tool='hook' phase='cut' "
    "seam=(1.0, 2.0, 4.0) tested=6 reach=2 particle_overlap=1 "
    "particle_tunnel=1 static=0 other_tool=1 burn=1 unknown=0\n")


class ContactReportTests(unittest.TestCase):
    def test_zero_releases_and_first_target_warning(self):
        data = ["[Surgeo] Contact route tool arrived=0/4 result=blocked approach",
                "[Surgeo] Contact edge blocked approach last rejection=shaft static organ='test' at=(0,0,0)",
                "[Surgeo] Plan (world): sheet along 'seam' (join line to other, 1 strokes, radius 1 mm): joins before 7, let go 0, left 7, slivers 0: not through."]
        report = cr.format_report(cr.parse_lines(data))
        self.assertIn("No recorded stroke reached", report)
        self.assertIn("Zero releases", report)
        self.assertIn("1 x shaft static organ='test'", report)
        self.assertNotIn("WARNING:", cr.format_report(cr.parse_lines([])))

    def test_only_no_choice_tallies_and_candidate_percentages(self):
        text = (
            "[Surgeo] Contact search roll=90 result=no contact candidate at point 1 "
            "tested=999 reach=999\n"
            + NO_CHOICES_1 + NO_CHOICES_2
            # Setup-only unknown is diagnostic, but is not a candidate.
            + "[Surgeo] Contact search no choices tool='hook' phase='cut' "
              "seam=(0,0,0) tested=0 reach=0 particle_overlap=0 "
              "particle_tunnel=0 static=0 tool=0 burn=0 unknown=1\n")
        s = cr.parse_lines(text.splitlines())
        self.assertEqual(s["diagnostic_rows"], 3)
        self.assertEqual(s["candidate_rows"], 2)
        self.assertEqual(s["setup_rows"], 1)
        self.assertEqual(s["tested"], 10)
        self.assertEqual(s["setup_unknown"], 1)
        self.assertEqual(s["rejections"]["reach"], 3)
        self.assertEqual(s["rejections"]["particle_overlap"], 2)
        self.assertEqual(s["rejections"]["particle_tunnel"], 2)
        self.assertEqual(s["rejections"]["static"], 1)
        self.assertEqual(s["rejections"]["tool"], 1)
        self.assertEqual(s["rejections"]["burn"], 1)
        report = cr.format_report(s, "synthetic")
        self.assertIn("reach=3/10 (30.0%)", report)
        self.assertIn("particle_overlap=2/10 (20.0%)", report)
        self.assertIn("setup unknown=1", report)
        self.assertNotIn("999", report)

    def test_failures_and_arrivals_keep_log_order(self):
        text = (
            "[Surgeo] Contact route hook arrived=4/5 result=missed live contact\n"
            "[Surgeo] Contact route hook arrived=0/6 result=no contact candidate at point 1\n"
            "[Surgeo] Contact route hook arrived=0/6 result=no contact candidate at point 1\n"
            "[Surgeo] Contact route hook arrived=0/2 result=no contact candidate at point 1\n"
            "[Surgeo] Contact route hook arrived=3/3 result=complete\n")
        s = cr.parse_lines(text.splitlines())
        self.assertEqual(s["failed_reasons"]["no contact candidate at point 1"], 3)
        self.assertEqual(s["failed_reasons"]["missed live contact"], 1)
        self.assertNotIn("complete", s["failed_reasons"])
        report = cr.format_report(s)
        self.assertIn("Ordered arrivals (route log order): 4/5, 0/6, 0/6, 0/2, 3/3", report)
        self.assertIn("0/6=2", report)
        self.assertLess(report.index("4/5"), report.index("0/6"))

    def test_peak_uses_same_row_for_built_and_guard(self):
        text = (
            "[Surgeo] WirePeak check=shaft step=1 frame=10 tool='hook' "
            "at=(0,0,0) radius_mm=2.50 live_mm=3.00 live='live A' "
            "built_mm=99.00 built='wrong independent peak' tip=(0,0,0) "
            "axis=(1,0,0) up=(0,1,0)\n"
            "[Surgeo] WirePeak check=shaft step=2 frame=20 tool='hook' "
            "at=(0,0,0) radius_mm=2.50 live_mm=9.00 live='live B' "
            "built_mm=-1.97 built='built B' guard_mm=-2.50 "
            "guard_active=True guard_missing=False tip=(0,0,0) "
            "axis=(1,0,0) up=(0,1,0)\n"
            "[Surgeo] WirePeak check=static step=2 frame=20 tool='hook' "
            "at=(0,0,0) radius_mm=2.50 live_mm=8.00 live='live C' "
            "built_mm=-1.00 built='built C' guard_mm=missing "
            "guard_active=True guard_missing=True tip=(0,0,0) "
            "axis=(1,0,0) up=(0,1,0)\n")
        s = cr.parse_lines(text.splitlines())
        shaft = s["peaks"]["shaft"]
        self.assertEqual(shaft["frame"], 20)
        self.assertEqual(shaft["built"], -1.97)
        self.assertEqual(shaft["guard"], -2.50)
        report = cr.format_report(s)
        self.assertIn("live=9.00 mm", report)
        self.assertIn("built=-1.97 mm", report)
        self.assertIn("guard=-2.50 mm", report)
        self.assertIn("live-built=+10.97", report)
        self.assertIn("live-guard=+11.50", report)
        self.assertIn("guard=missing (active=True, missing=True)", report)
        self.assertNotIn("wrong independent peak", report)

    def test_old_wirepeak_without_guard_fields_is_supported(self):
        text = (
            "[Surgeo] WirePeak check=shaft step=9630 frame=5783 tool='hook' "
            "at=(0,0,0) radius_mm=2.50 live_mm=9.00 live='duodenum' "
            "built_mm=-1.97 built='duodenum' tip=(0,0,0) axis=(1,0,0) up=(0,1,0)\n")
        report = cr.summarize(text.splitlines(), "old synthetic")
        self.assertIn("guard=not logged", report)
        self.assertIn("live-built=+10.97", report)

    def test_join_rows_are_independent_and_incomplete_input_is_safe(self):
        text = (
            "[Surgeo] Plan (world): sheet along 'seam_a' (join line to duct, "
            "4 strokes, radius 9.7 mm): joins before 267, let go 169, left 98, "
            "slivers 141: not through.\n"
            "[Surgeo] Plan (world): sheet along 'seam_b' (join line to bag, "
            "1 strokes, radius 5.7 mm): joins before 7, let go 0, left 7, "
            "slivers 0: not through.\n"
            "[Surgeo] Plan: NOT DONE: divide_sheet: 4 strokes lacked continuous contact\n"
            "[Surgeo] Contact route hook arrived=0/6 result=no contact candidate")
        s = cr.parse_lines(text.splitlines())
        self.assertEqual(len(s["joins"]), 2)
        self.assertEqual(s["joins"][0]["slivers"], 141)
        self.assertEqual(s["joins"][1]["left"], 7)
        report = cr.format_report(s)
        self.assertIn("before=267 released=169 (slivers=141 other_released=28) left=98", report)
        self.assertIn("before=7 released=0 (slivers=0 other_released=0) left=7", report)
        self.assertIn("overlapping lines are never summed", report)
        self.assertNotIn("PASS", report)
        self.assertIn("Procedure completion: not evaluated.", report)

    def test_empty_and_truncated_logs_do_not_crash_or_pass(self):
        for text in ("", "[Surgeo] WirePeak check=shaft step=12", "garbage\n"):
            report = cr.summarize(text.splitlines(), "partial")
            self.assertIn("Failed stroke reasons:", report)
            self.assertIn("none logged", report)
            self.assertIn("Procedure completion: not evaluated.", report)
            self.assertNotIn("PASS", report)

    def test_json_command_on_file(self):
        with tempfile.TemporaryDirectory() as td:
            path = Path(td) / "lprobe_synthetic.log"
            path.write_text(NO_CHOICES_1, encoding="ascii")
            out = io.StringIO()
            with redirect_stdout(out):
                rc = cr.main([str(path), "--json"])
            self.assertEqual(rc, 0)
            self.assertIn('"tested": 4', out.getvalue())
            self.assertIn('"reach": 1', out.getvalue())


if __name__ == "__main__":
    unittest.main()