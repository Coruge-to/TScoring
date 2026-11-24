"""In a no-limit zone ('---') the red of the limit ahead is warned from max(actual speed, limit + 1) only (Owner 2026-11-24, D4 of the audit).

Why: since 2026-04-22 (539d279) the assumed speed inside '---' was raised to the limit BEFORE the '---' zone when the train ran slower than it
(calc_v = max(calc_v, prev_base_limit)). 85 -> End() -> 60 at 45 km/h warned the 60 from about 319 m instead of about 86 m. The Owner's requirement is
calc_v = max(actual speed, limit + 1) (the real speed is used while the current limit is undefined); everything else of 539d279 stays.

Contract:
  D-1  85 -> '---' (1000 m) -> 60, train 120 m, 45 km/h: the red 60 starts at the warning distance of max(45, 61) -> 60 (one 2 m step), not of 85 -> 60
  D-2  the same at 80 km/h: the warning distance of 80 -> 60 (not of 85 -> 60)
  D-3  a concrete current limit (75 -> 60 at 45 km/h) is not touched: the red starts at the warning distance of 75 -> 60 (the zone value, as before)
  D-4  source pin: the '---' branch has no lower bound from the previous limit
"""
import importlib.util
import os
import sys
import unittest

HERE = os.path.dirname(os.path.abspath(__file__))
ROOT = os.path.dirname(HERE)
for _p in (ROOT, HERE):
    if _p not in sys.path:
        sys.path.insert(0, _p)

HAS_QT = importlib.util.find_spec("PyQt6") is not None
P = 2000.0
L = 120.0
GAP = [(0.0, 85.0), (P, 1000.0), (P + 1000.0, 60.0)]
CONCRETE = [(0.0, 85.0), (P, 75.0), (P + 1000.0, 60.0)]
STEP = 2.0


@unittest.skipUnless(HAS_QT, "PyQt6 is not importable by this interpreter")
class D_Behaviour(unittest.TestCase):
    @classmethod
    def setUpClass(cls):
        import test_ground_limits_si1 as G
        import test_blue_span_rise as S
        seqs, cls.locs = {}, {}
        for name, layout, speed, start in (("gap45", GAP, 45.0, P - 300.0), ("gap80", GAP, 80.0, P - 300.0), ("concrete45", CONCRETE, 45.0, P + 200.0)):
            seqs[name], cls.locs[name] = S.lines(G, layout, start, P + 1000.0, step=STEP, speed=speed, train=L)
        cls.res = G.run_probe(seqs)

    def first_red(self, name):
        for loc, s in zip(self.locs[name], self.res[name]):
            if s["color"] == "red":
                return loc, s
        self.fail("no red in " + name)

    def check(self, name, calc_v):
        import scoring_logic
        warn = scoring_logic.calculate_warning_distance(calc_v, 60.0)[1]
        loc, s = self.first_red(name)
        self.assertEqual(s["red"], "60.0")
        self.assertLessEqual(P + 1000.0 - loc, warn, name)
        self.assertGreater(P + 1000.0 - loc, warn - STEP - 1e-6, "the first step inside the warning distance of %s -> 60 (%.1f m)" % (calc_v, warn))

    def test_D_1_slow_in_no_limit_uses_limit_plus_one(self):
        self.check("gap45", 61.0)

    def test_D_2_fast_in_no_limit_uses_the_actual_speed(self):
        self.check("gap80", 80.0)

    def test_D_3_a_concrete_limit_is_not_touched(self):
        self.check("concrete45", 75.0)

    def test_D_4_source_pin(self):
        with open(os.path.join(ROOT, "scoring_logic.py"), encoding="utf-8") as f:
            src = f.read()
        self.assertIn("                if running_base_speed >= 999.0:\n                    calc_v = max(self.bve_speed, val + 1.0)\n                else:\n", src)
        self.assertNotIn("calc_v = max(calc_v, self.prev_base_limit)", src)


if __name__ == "__main__":
    unittest.main()
