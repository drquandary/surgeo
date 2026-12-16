"""Synthetic controls for same-player diagnostic reporting. No live simulation."""

import json
from pathlib import Path
import tempfile
import unittest
import sys
import numpy as np

sys.path.insert(0, str(Path(__file__).resolve().parent))
from checkpoint_check import compare, review


class ReplayTest(unittest.TestCase):
    def setUp(self):
        tmp = tempfile.TemporaryDirectory()
        self.addCleanup(tmp.cleanup)
        self.root = Path(tmp.name) / "snap"
        self.root.mkdir()
        (self.root / "mesh").write_bytes(bytes(12))
        (self.root / "index").write_bytes(bytes(12))
        self.log = [
            "World checkpoint captured sim=3 buffers=4 gpu_bytes=192 hash=abcd ms=1"
        ]
        for i in (1, 2):
            if i == 2:
                self.log.append(
                    "World checkpoint restored sim=3 buffers=4 verified=4 hash=abcd ms=1"
                )
            self.log.extend(
                [
                    f"Replay: begin step=9 trial={i}",
                    "Plan (world): tissue along 'test' (stroke): joins before 4, let go 2, left 2, slivers 0",
                    f"Replay: end step=9 trial={i} failures=1",
                ]
            )
            for j, phase in enumerate(["start", "end"]):
                if i == 2:
                    phase = "replay_02_" + phase
                folder = self.root / ("09_test_" + phase)
                folder.mkdir()
                np.array([1, 2, 3 + j], dtype="<f4").tofile(folder / "particles.f32")
                (folder / "organ.i32").write_bytes(bytes(4))
                meta = dict(
                    step=9,
                    phase=phase,
                    frame=100 * i + j,
                    title="test",
                    particles=1,
                    organs=["fixture"],
                    tools=[dict(holds="test")],
                    frame_axes={},
                    tissues=[dict(read=True, file="particles.f32", points=1)],
                    statics=[dict(file="mesh", tris="index", vertices=1)],
                )
                (folder / "meta.json").write_text(json.dumps(meta))

    def test_rejects_single_trial(self):
        with self.assertRaises(ValueError):
            compare(self.root, 9, 1, self.log)

    def test_exact_repeat_requires_equal_elapsed_frames(self):
        meta_file = self.root / "09_test_replay_02_end" / "meta.json"
        meta = json.loads(meta_file.read_text())
        meta["frame"] += 1
        meta_file.write_text(json.dumps(meta))
        self.assertFalse(compare(self.root, 9, 2, self.log)["exact_repeat"])

    def test_end_mismatch_includes_particles(self):
        np.array([1, 2, 5], dtype="<f4").tofile(
            self.root / "09_test_replay_02_end/particles.f32"
        )
        result = compare(self.root, 9, 2, self.log)
        self.assertIn("particles", result["trials"][1]["end_mismatch"])

    def test_control(self):
        self.assertTrue(compare(self.root, 9, 2, self.log)["exact_repeat"])
        self.assertFalse(compare(self.root, 9, 2, self.log, True)["exact_repeat"])

    def test_mismatch(self):
        np.ones(3, dtype="<f4").tofile(
            self.root / "09_test_replay_02_start/particles.f32"
        )
        self.assertFalse(compare(self.root, 9, 2, self.log)["starts_match"])

    def test_divergence(self):
        self.log[-1] = self.log[-1].replace("failures=1", "failures=0")
        self.assertFalse(compare(self.root, 9, 2, self.log)["exact_repeat"])

    def test_incomplete_restore(self):
        with self.assertRaises(ValueError):
            compare(
                self.root,
                9,
                2,
                [s.replace("verified=4", "verified=3") for s in self.log],
            )
        with self.assertRaises(ValueError):
            compare(self.root, 9, 2, self.log + ["Replay: ABORT"])

    def test_cache(self):
        flags = [
            "-surgeo-static-cache-dir",
            "cache",
            "-surgeo-static-cache-verify",
            "1",
        ]
        with self.assertRaises(ValueError):
            review(
                self.root.parent,
                ["static-cache: hits=0 writes=3 verified=2 errors=0"],
                flags,
                True,
            )
        review(
            self.root.parent,
            ["static-cache: hits=0 writes=3 verified=3 errors=0"],
            flags,
            True,
        )


if __name__ == "__main__":
    unittest.main()
