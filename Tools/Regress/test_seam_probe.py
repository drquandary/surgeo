from pathlib import Path
import sys
import unittest
import numpy as np

sys.path.insert(0, str(Path(__file__).resolve().parent))
from seam_probe import longest_clear_candidate_chain as chain, screen, coverage


class TestScreen(unittest.TestCase):
    def test_no_segments(self):
        for x in ([], [1], [1, 0, 1], [0, 0, 0]):
            self.assertEqual(coverage(x)["candidate_segments"], 0)

    def test_partial(self):
        self.assertEqual(coverage([3, 1, 2, 0, 1, 1])["blocked_ranges"], [[2, 3]])

    def test_equal_opposite_offsets(self):
        current = np.zeros((2, 3))
        options = np.zeros((2, 1, 3))
        options[:, 0, 0] = [0.002, -0.002]
        self.assertEqual(len(chain([[False], [False]], options, current)), 1)

    def test_longest_then_nearest(self):
        grid = np.zeros((4, 2, 3))
        grid[:, 0, 0] = 0.001
        bad = np.zeros((4, 2), bool)
        bad[1] = True
        self.assertEqual(chain(bad, grid, np.zeros((4, 3))), [(2, 1), (3, 1)])
        self.assertFalse(chain(~np.zeros_like(bad), grid, np.zeros((4, 3))))

    def test_vertical(self):
        stats, _, clear, _ = screen(
            np.array([[0.0, 0.1, 0], [0.0, 0.11, 0]]), np.zeros(3), 0.0025, [], []
        )
        self.assertEqual(clear.tolist(), [97, 97])
        self.assertEqual(stats["chain"], [(0, 0), (1, 0)])


if __name__ == "__main__":
    unittest.main()
