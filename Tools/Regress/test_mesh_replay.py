"""Synthetic geometry and timestamp controls for replay."""
import json
from pathlib import Path
import sys
import tempfile
import unittest

sys.path.insert(0, str(Path(__file__).resolve().parent))
from mesh_replay import measure, nearest, np


class TestReplay(unittest.TestCase):
    def test_nearest(self):
        audits = [(101, "later"), (99, "earlier")]
        self.assertEqual(nearest(100, audits)[0], 99)
        self.assertEqual(nearest(101, audits)[0], 101)
        with self.assertRaises(ValueError):
            nearest(100, [])

    def test_triangle_layers(self):
        with tempfile.TemporaryDirectory() as tmp:
            root = Path(tmp)
            folder = root / "audit/1_0_1"
            folder.mkdir(parents=True)
            start = root / "01_test"
            start.mkdir()
            meta = dict(phase="start", statics=[dict(name="surface", tris="0.i32", vertices=3)])
            (start / "meta.json").write_text(json.dumps(meta))
            np.array([0, 1, 2], "<i4").tofile(root / "0.i32")
            (folder / "layers.csv").write_text("key,placed,shown_delta_mm,placed_delta_mm\n0,1,2,0\n")
            tri = np.array([[0,0,0],[1,0,0],[0,1,0]], "<f4")
            tri.tofile(folder / "0_basis.f32")
            tri[:, 2] = .002
            tri.tofile(folder / "0_shown.f32")
            q = np.array([[.1,.1,.003],[.1,.1,-.003]])
            np.testing.assert_allclose(list(measure(root, folder, "surface", q)),
                                       [[3,3],[3,3],[1,5]], atol=.00001)


if __name__ == "__main__":
    unittest.main()
