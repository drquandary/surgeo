"""Check replay diagnostics without starting the player."""

from pathlib import Path
import sys
import tempfile
import unittest

sys.path.insert(0, str(Path(__file__).resolve().parent))
from replay_trace import compare_samples, read_blocks


class ReplayTraceTests(unittest.TestCase):
    def setUp(self):
        d = tempfile.TemporaryDirectory()
        self.addCleanup(d.cleanup)
        self.path = Path(d.name) / "lprobe_case.log"
        self.sample = "[Surgeo] Replay sample age=1 sim=10 applied=9 hash=abc"

    def write(self, first, second):
        self.path.write_text(
            "".join(
                f"[Surgeo] Replay: begin step=9 trial={i}\n{line}\n[Surgeo] Replay: end step=9 trial={i} failures=0\n"
                for i, line in enumerate((first, second), 1)
            )
        )

    def test_hash(self):
        self.write(self.sample, self.sample.replace("abc", "def"))
        self.assertIn("first different hash age=1", compare_samples(self.path))

    def test_applied(self):
        self.write(self.sample, self.sample.replace("applied=9", "applied=8"))
        self.assertIn("first different applied age=1", compare_samples(self.path))

    def test_legacy(self):
        self.write("", "")
        self.assertEqual(len(read_blocks(self.path)), 2)
        self.assertIn("no samples", compare_samples(self.path))

    def test_bad_samples(self):
        for other in ("", self.sample + "\n" + self.sample):
            self.write(self.sample, other)
            with self.assertRaises(ValueError):
                compare_samples(self.path)

    def test_incomplete(self):
        self.path.write_text("[Surgeo] Replay: begin step=9 trial=1\n")
        with self.assertRaises(ValueError):
            read_blocks(self.path)


if __name__ == "__main__":
    unittest.main()
