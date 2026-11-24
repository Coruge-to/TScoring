"""The warning distance of the speed limit advance never gets shorter for a higher speed (Owner 2026-11-24, plan B; Q2 of the audit).

Why: the assumed deceleration jumped from 2.5 to 3.5 km/h/s at a difference of 40 km/h, so 89 -> 50 warned from 425 m but 90 -> 50 from 347 m (121 such inversions
over 0-160 x 0-130 km/h). Plan B: deceleration = clamp(2.5 + (dv - 40) / 20, 2.5, 3.5) km/h/s with dv = v_from - v_to; the margin (5 s at v_from) is unchanged.
The ramp lies above the old step, so a warning is never shorter than before (no red starts later).

Contract:
  W-1  the values of the decision: 89->50 425 m, 90->50 436 m, 100->50 486 m, 110->50 534 m, 70->50 231 m, 80->50 328 m (rounded)
  W-2  unchanged where the old rule was continuous: dv < 40 (2.5 km/h/s) and dv >= 60 (3.5 km/h/s)
  W-3  monotone: for every target 0-130 km/h the warning distance does not decrease with v_from over 0-160 km/h (0.1 km/h steps); 89/90 -> 50 no longer inverts
  W-4  never shorter than the old step formula over the same grid
  W-5  nothing ahead that is not lower: (0, 0)
"""
import os
import sys
import unittest

ROOT = os.path.dirname(os.path.dirname(os.path.abspath(__file__)))
if ROOT not in sys.path:
    sys.path.insert(0, ROOT)

import utils  # noqa: E402


def old_rule(v0_kmh, v1_kmh):
    if not v1_kmh < v0_kmh:
        return 0.0, 0.0
    a = (3.5 if v0_kmh - v1_kmh >= 40.0 else 2.5) / 3.6
    v0, v1 = v0_kmh / 3.6, v1_kmh / 3.6
    d = (v0 ** 2 - v1 ** 2) / (2 * a)
    return d, d + v0 * 5.0


class W_Ramp(unittest.TestCase):
    def test_W_1_values(self):
        for v0, v1, warn in ((89, 50, 425), (90, 50, 436), (100, 50, 486), (110, 50, 534), (70, 50, 231), (80, 50, 328)):
            self.assertEqual(round(utils.calculate_warning_distance(float(v0), float(v1))[1]), warn, (v0, v1))

    def test_W_2_unchanged_outside_the_ramp(self):
        for v0, v1 in ((60, 45), (60, 40), (89, 50), (100, 61), (100, 40), (60, 0), (130, 25), (45.5, 25.5)):
            new, old = utils.calculate_warning_distance(float(v0), float(v1)), old_rule(v0, v1)
            self.assertAlmostEqual(new[0], old[0], places=9, msg=(v0, v1))
            self.assertAlmostEqual(new[1], old[1], places=9, msg=(v0, v1))

    def test_W_3_monotone_in_the_speed(self):
        bad = []
        for v1 in range(0, 131):
            prev = None
            for k in range(0, 1601):
                w = utils.calculate_warning_distance(k / 10.0, float(v1))[1]
                if prev is not None and w < prev - 1e-9:
                    bad.append((k / 10.0, v1, prev, w))
                prev = w
        self.assertEqual(bad[:5], [])
        self.assertLess(utils.calculate_warning_distance(89.0, 50.0)[1], utils.calculate_warning_distance(90.0, 50.0)[1])

    def test_W_4_never_shorter_than_the_old_step(self):
        shorter = []
        for v1 in range(0, 131):
            for k in range(0, 1601):
                v0 = k / 10.0
                if utils.calculate_warning_distance(v0, float(v1))[1] < old_rule(v0, float(v1))[1] - 1e-9:
                    shorter.append((v0, v1))
        self.assertEqual(shorter[:5], [])

    def test_W_5_nothing_lower_ahead(self):
        self.assertEqual(utils.calculate_warning_distance(60.0, 60.0), (0.0, 0.0))
        self.assertEqual(utils.calculate_warning_distance(50.0, 60.0), (0.0, 0.0))


if __name__ == "__main__":
    unittest.main()
