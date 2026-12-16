"""Numerical checks of the wire pivot construction and sampled candidate screen."""

from pathlib import Path
import unittest
import sys
import numpy as np

sys.path.insert(0, str(Path(__file__).resolve().parent))
from pose_report import bend_screen, contact_screen


class WireTests(unittest.TestCase):
    def test_offset_tip_keeps_pivot_on_axis(self):
        rng = np.random.default_rng(25)
        line = rng.normal(size=(2048, 3))
        line /= np.linalg.norm(line, axis=1)[:, None]
        lateral = np.cross(line, rng.normal(size=line.shape))
        lateral /= np.linalg.norm(lateral, axis=1)[:, None]
        distance = rng.uniform(0.025, 0.4, size=(len(line), 1))
        depth = np.sqrt(distance**2 - 0.0015**2)
        shaft = (depth * line - 0.0015 * lateral) / distance
        up = (0.0015 * line + depth * lateral) / distance
        tip = line * distance
        bend = tip - 0.0015 * up
        np.testing.assert_allclose(np.cross(bend, shaft), 0, atol=1e-12)
        np.testing.assert_allclose(np.linalg.norm(shaft, axis=1), 1, atol=1e-12)
        np.testing.assert_allclose((shaft * up).sum(axis=1), 0, atol=1e-12)
        np.testing.assert_allclose(bend + 0.0015 * up, tip, atol=1e-12)

    def test_roll_matters_near_side_wall(self):
        class Wall:
            name = "synthetic"
            lo = np.array([-1.0, 0.001, -1.0])
            hi = np.array([1.0, 1.0, 1.0])

            def inside_depth(self, points):
                return points[:, 1] - 0.001

        layers = [(Wall(), "static")]
        hook = dict(
            jaw_reach=0.0,
            shaft_radius=0.0025,
            tip=[0.0, 0.0, 0.0],
            axis=[0.0, 0.0, 1.0],
            working_end=[[0.0, 0.0, -0.009], [0.0, 0.0, 0.002], 0.00375],
        )
        points = np.array([[0.0, 0.0, 0.14]])
        actual = bend_screen(points, np.zeros(3), layers, hook, matched=True)
        self.assertGreater(np.ptp(actual["by_roll"]), 0)
        self.assertEqual(len(actual["by_roll"]), 8)

    def test_matched_shaft_follows_the_offset_for_each_roll(self):
        class Probe:
            lo = np.full(3, -1.0)
            hi = np.full(3, 1.0)

            def __init__(self):
                self.samples = []

            def inside_depth(self, points):
                self.samples.append(points.copy())
                return np.full(len(points), -1.0)

        probe = Probe()
        target = np.array([[0.0, 0.0, 0.14]])
        bend_screen(target, np.zeros(3), [(probe, "static")],
                    dict(jaw_reach=0.0, shaft_radius=0.0025), matched=True)
        # First candidate for each roll. The tip stays fixed while the collar moves.
        tip = np.array([0.0, 0.0, 0.14 - 0.002 - 0.00285])
        roots = []
        for shaft, stem, terminal in zip(*[iter(probe.samples)] * 3):
            root, bend = shaft[0], stem[0]
            roots.append(root)
            np.testing.assert_allclose(root, stem[9], atol=1e-12)
            np.testing.assert_allclose(bend, terminal[0], atol=1e-12)
            np.testing.assert_allclose(np.linalg.norm(root - bend), 0.009)
            np.testing.assert_allclose(np.cross(root, bend), 0, atol=1e-12)
            np.testing.assert_allclose(bend + (terminal[4] - bend) * 0.375, tip, atol=1e-12)
        self.assertEqual(len(roots), 8)
        self.assertGreater(np.linalg.norm(roots[0] - roots[4]), 0.0025)

    def test_full_shaft_still_blocks(self):
        class Block:
            name = "synthetic"
            lo = np.array([-1.0, -1.0, 0.105])
            hi = np.array([1.0, 1.0, 0.115])

            def inside_depth(self, points):
                return 0.005 - np.abs(points[:, 2] - 0.11)

        layers = [(Block(), "static")]
        hook = dict(
            jaw_reach=0.0,
            shaft_radius=0.0025,
            tip=[0.0, 0.0, 0.0],
            axis=[0.0, 0.0, 1.0],
            working_end=[[0.0, 0.0, -0.009], [0.0, 0.0, 0.002], 0.00375],
        )
        points = np.array([[0.0, 0.0, 0.14]])
        self.assertEqual(
            bend_screen(points, np.zeros(3), layers, hook, matched=True)[
                "clear_and_in_reach"
            ],
            [0],
        )
        self.assertEqual(
            contact_screen(points, np.zeros(3), layers, hook)["clear_samples_of_51"],
            [0],
        )


if __name__ == "__main__":
    unittest.main()
