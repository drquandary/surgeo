import subprocess
import sys
import tempfile
import unittest
from pathlib import Path


SCRIPT = Path(__file__).resolve().with_name("compare_bakes.py")
LOG_NAME = "lprobe_player.log"

SESSION_HEADER = (
    "[2025-04-03 09:15:20.001] [info] Player log opened",
    "[2025-04-03 09:15:21.482] [info] Static level-set bake report",
)

LIVER_STATS = "voxels=184233, volume=1452.7 mL, mean=58.2 HU"
LIVER_GRID = (
    "512x512x256 grid spacing=(0.703,0.703,2.5) mm, origin=(-180.0,-180.0,-320.0)"
)
KIDNEY_STATS = "voxels=39214, volume=312.4 mL, mean=41.7 HU"
KIDNEY_GRID = (
    "512x512x256 grid spacing=(0.703,0.703,2.5) mm, origin=(-180.0,-180.0,-320.0)"
)
SPLEEN_STATS = "voxels=22108, volume=176.9 mL, mean=49.3 HU"
SPLEEN_GRID = (
    "512x512x256 grid spacing=(0.703,0.703,2.5) mm, origin=(-180.0,-180.0,-320.0)"
)


def bake_line(organ, stats, milliseconds, grid):
    return (
        "[2025-04-03 09:15:22.123] [info] static-levelset: "
        f"'{organ}': {stats} in {milliseconds} ms; {grid}"
    )


def session(*bake_lines):
    return list(SESSION_HEADER) + list(bake_lines)


def write_log(folder, lines):
    content = "\n".join(lines)
    if lines:
        content += "\n"
    path = Path(folder) / LOG_NAME
    with path.open("w", encoding="ascii", newline="\n") as stream:
        stream.write(content)


class CompareBakesCliTests(unittest.TestCase):
    def run_compare(self, first_lines, second_lines):
        with (
            tempfile.TemporaryDirectory(prefix="compare-bakes-first-") as first_dir,
            tempfile.TemporaryDirectory(prefix="compare-bakes-second-") as second_dir,
        ):
            write_log(first_dir, first_lines)
            write_log(second_dir, second_lines)
            return subprocess.run(
                [sys.executable, str(SCRIPT), first_dir, second_dir],
                stdout=subprocess.PIPE,
                stderr=subprocess.PIPE,
                text=True,
                timeout=10,
                check=False,
            )

    def assert_success(self, first_lines, second_lines):
        result = self.run_compare(first_lines, second_lines)
        self.assertEqual(
            result.returncode,
            0,
            msg=f"stdout:\n{result.stdout}\nstderr:\n{result.stderr}",
        )

    def assert_failure(self, first_lines, second_lines):
        result = self.run_compare(first_lines, second_lines)
        self.assertNotEqual(
            result.returncode,
            0,
            msg=f"stdout:\n{result.stdout}\nstderr:\n{result.stderr}",
        )

    def test_extra_organ_in_second_log_succeeds(self):
        first = session(
            bake_line("Liver", LIVER_STATS, 412, LIVER_GRID),
            bake_line("Right kidney", KIDNEY_STATS, 188, KIDNEY_GRID),
        )
        second = session(
            bake_line("Liver", LIVER_STATS, 390, LIVER_GRID),
            bake_line("Right kidney", KIDNEY_STATS, 201, KIDNEY_GRID),
            bake_line("Spleen", SPLEEN_STATS, 95, SPLEEN_GRID),
        )
        self.assert_success(first, second)

    def test_missing_subset_fails(self):
        a = bake_line("Liver", LIVER_STATS, 412, LIVER_GRID)
        b = bake_line("Right kidney", KIDNEY_STATS, 188, KIDNEY_GRID)
        self.assert_failure(session(a, b), session(a))

    def test_changed_stats_fails(self):
        changed_stats = "voxels=184233, volume=1453.9 mL, mean=58.2 HU"
        first = session(bake_line("Liver", LIVER_STATS, 412, LIVER_GRID))
        second = session(bake_line("Liver", changed_stats, 412, LIVER_GRID))
        self.assert_failure(first, second)

    def test_changed_grid_fails(self):
        changed_grid = (
            "512x512x256 grid spacing=(0.703,0.703,3.0) mm, "
            "origin=(-180.0,-180.0,-320.0)"
        )
        first = session(bake_line("Liver", LIVER_STATS, 412, LIVER_GRID))
        second = session(bake_line("Liver", LIVER_STATS, 412, changed_grid))
        self.assert_failure(first, second)

    def test_logs_without_common_organs_fail(self):
        first = session(bake_line("Liver", LIVER_STATS, 412, LIVER_GRID))
        second = session(bake_line("Spleen", SPLEEN_STATS, 95, SPLEEN_GRID))
        self.assert_failure(first, second)

    def test_empty_logs_fail(self):
        self.assert_failure([], [])

    def test_duplicate_bake_in_either_log_fails(self):
        original = bake_line("Liver", LIVER_STATS, 412, LIVER_GRID)
        duplicate = bake_line("Liver", LIVER_STATS, 388, LIVER_GRID)
        cases = (
            ("first log", session(original, duplicate), session(original)),
            ("second log", session(original), session(original, duplicate)),
        )
        for label, first, second in cases:
            with self.subTest(location=label):
                self.assert_failure(first, second)


if __name__ == "__main__":
    unittest.main()
