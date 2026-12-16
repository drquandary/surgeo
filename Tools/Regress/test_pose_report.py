"""Regression controls for the static contact screen."""

from pathlib import Path
import sys
import unittest
import numpy as np

sys.path.insert(0, str(Path(__file__).resolve().parent))
from pose_report import contact_screen, bend_screen


class Plane:
    name = "synthetic"
    lo = np.array([-1.0, -1.0, 0.1])
    hi = np.array([1.0, 1.0, 0.2])

    @staticmethod
    def inside_depth(q):
        return q[:, 2] - 0.1


class ContactTests(unittest.TestCase):
    def run_screen(self, points):
        hook = dict(
            jaw_reach=0.0,
            shaft_radius=0.0025,
            tip=[0, 0, 0],
            axis=[0, 0, 1],
            working_end=[[0, 0, -0.009], [0, 0, 0.002], 0.00375],
        )
        return contact_screen(
            np.array(points, dtype=float), np.zeros(3), [(Plane(), "static")], hook
        )["clear_samples_of_51"]

    def test_bend_screen(self):
        xyz = np.array([[0.0, 0.0, 0.05], [0.0, 0.0, 0.11]])
        for matched in (False, True):
            result = bend_screen(
                xyz,
                np.zeros(3),
                [(Plane(), "static")],
                dict(jaw_reach=0.0, shaft_radius=0.0025),
                matched=matched,
            )
            first, second = result["clear_and_in_reach"]
            self.assertGreater(first, 0)
            self.assertEqual(second, 0)
            self.assertEqual(len(result["by_roll"]), 8)

    def test_bend_invalid_axis(self):
        with self.assertRaises(ValueError):
            bend_screen(np.zeros((1, 3)), np.zeros(3), [], {})

    def test_clear_and_blocked(self):
        self.assertEqual(self.run_screen([[0, 0, 0.05], [0, 0, 0.11]]), [51, 0])

    def test_contact_only(self):
        # The last 8 mm were excluded by the earlier shaft-only screen.
        self.assertEqual(self.run_screen([[0, 0, 0.101]]), [0])

    def test_axis(self):
        with self.assertRaises(ValueError):
            self.run_screen([[0, 0, 0]])

    def test_vertical(self):
        self.assertEqual(self.run_screen([[0, 0.1, 0]]), [51])


if __name__ == "__main__":
    unittest.main()
