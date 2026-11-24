"""Option B also covers with a limit ahead EQUAL to the current one (Owner 2026-11-24, narrowed D3 of the audit).

Why: option B (tests/test_blue_covered_by_red_range.py) hides the blue "the limit rises" blink when the point where the limit rises already lies inside the red range of a limit
ahead. Only limits LOWER than the current limit were looked at, so 60 -> End() (200 m) -> 60 blinked the blue '---' and turned red 60 right after the tail cleared.
Owner: in the option-B check only, the candidate condition is "val <= the current limit" (the red itself stays "val < the current limit"); 60 -> 90 -> 75 (blue 90, then red 75)
is intended and stays.

Contract:
  C-1  60 -> '---' (200 m) -> 60, train 120 m: no blue while the tail waits (suppressed, white 60), then red 60
  C-2  55 -> 90 (170 m) -> 55, train 120 m: the same with a concrete higher limit
  C-3  60 -> 90 -> 75 (the 75 is higher than the current 60): blue 90 while the tail waits, then red 75 (unchanged)
  C-4  60 -> '---' with the next 60 far away (1500 m): the blue '---' is shown as before
  C-5  source pin: an equal candidate never reaches the red (future_evals), only blue_covered_by_red_range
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
END_GAP = [(0.0, 60.0), (P, 1000.0), (P + 200.0, 60.0)]
NARROW_90 = [(0.0, 55.0), (P, 90.0), (P + 170.0, 55.0)]
MIDDLE_75 = [(0.0, 60.0), (P, 90.0), (P + L + 100.0, 75.0)]
FAR_END = [(0.0, 60.0), (P, 1000.0), (P + 1500.0, 60.0)]


@unittest.skipUnless(HAS_QT, "PyQt6 is not importable by this interpreter")
class C_Behaviour(unittest.TestCase):
    @classmethod
    def setUpClass(cls):
        import test_ground_limits_si1 as G
        import test_blue_span_rise as S
        import speed_limit_probe
        seqs, cls.locs = {}, {}
        for name, layout in (("end_gap", END_GAP), ("narrow_90", NARROW_90), ("middle_75", MIDDLE_75), ("far_end", FAR_END)):
            seqs[name], cls.locs[name] = S.lines(G, layout, P - 600.0, P + 400.0, speed=60.0, train=L)
        cls.notes = []
        saved = speed_limit_probe.note

        def record(o, current_time, dt, is_waiting_tail, target_val, target_loc, future_targets, active_reds, active_red, active_blue, blink_cycle, blue_suppressed=False):
            cls.notes.append({"wait": bool(is_waiting_tail), "suppressed": blue_suppressed})

        speed_limit_probe.note = record
        try:
            cls.res = G.run_probe(seqs)
        finally:
            speed_limit_probe.note = saved
        cls.by, k = {}, 0
        for name in seqs:
            cls.by[name] = cls.notes[k:k + len(seqs[name])]
            k += len(seqs[name])

    def rows(self, name):
        return list(zip(self.locs[name], self.res[name], self.by[name]))

    def check_covered(self, name, current, red):
        waiting = [(loc, s, n) for loc, s, n in self.rows(name) if P <= loc < P + L]
        self.assertTrue(waiting)
        for loc, s, n in waiting:
            self.assertTrue(n["wait"], loc)
            self.assertTrue(n["suppressed"], loc)
            self.assertEqual((s["color"], s["blink"], s["disp"]), ("white", False, current), loc)
        reds = [(loc, s["red"]) for loc, s, n in self.rows(name) if s["color"] == "red"]
        self.assertTrue(reds, "the red of the limit ahead is still shown")
        self.assertGreaterEqual(reds[0][0], P + L, "the red starts once the limit has risen (as before)")
        self.assertEqual(reds[0][1], red)

    def test_C_1_end_gap_between_two_60(self):
        self.check_covered("end_gap", 60.0, "60.0")

    def test_C_2_narrow_90_between_two_55(self):
        self.check_covered("narrow_90", 55.0, "55.0")

    def test_C_3_a_higher_limit_ahead_keeps_blue_then_red(self):
        rows = self.rows("middle_75")
        for loc, s, n in rows:
            if P <= loc < P + L:
                self.assertEqual((s["color"], s["disp"]), ("blue", 90.0), loc)
        reds = [loc for loc, s, n in rows if s["color"] == "red"]
        self.assertTrue(reds and reds[0] >= P + L and all(s["red"] == "75.0" for loc, s, n in rows if s["color"] == "red"))

    def test_C_4_a_far_equal_limit_keeps_the_blue(self):
        for loc, s, n in self.rows("far_end"):
            if P <= loc < P + L:
                self.assertEqual((s["color"], s["disp"]), ("blue", 1000.0), loc)

    def test_C_5_source_pin(self):
        with open(os.path.join(ROOT, "scoring_logic.py"), encoding="utf-8") as f:
            src = f.read()
        self.assertEqual(src.count("cover_evals"), 3, "created, filled with the equal candidates, read once by option B")
        self.assertIn("            if val < peak_speed and val <= self.effective_limit:\n", src)
        i = src.index("                if val == self.effective_limit:\n")
        j = src.index("                    cover_evals.append({'dist': dist_to_limit, 'warn_dist': warn_dist})\n                    continue\n", i)
        k = src.index("                future_evals.append({", j)
        self.assertTrue(i < j < k, "an equal candidate leaves before it can become a red")
        self.assertIn("blue_covered_by_red_range(future_evals + cover_evals, active_blue['dist'])", src)


if __name__ == "__main__":
    unittest.main()
