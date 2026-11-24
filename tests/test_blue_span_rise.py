"""The blue "the limit rises" blink of a tail wait announces the LOWEST limit over the train's span when the tail leaves the current lowest zone (Owner 2026-11-24).

Why: leaving Yoyogi-Uehara (train 160 m; 75 up to 3570, 90 from 3570, no limit ('---') from 3710, 90 from 3925, 80 from 4060) the blue said 90 while the head was in the 90 zone, but when the head
entered the '---' zone the blue switched to '---' with the distance until the tail clears 3710 (about 160 m). At that moment the tail is still in 75 and leaves it 20 m later (head 3730): the limit
then rises to 90 (the 90 zone is still in the span), not to '---'. The senders send only the elements ahead of the head, so the elements between the tail and the head are remembered from earlier lines.

Contract:
  S-1  the pure rule (span_limit_rise with remember_ground_limits): Yoyogi-Uehara, the same without the limits after 3710, and 60 -> 80 -> 100 within one train length
  S-2  without the elements of the span (nothing remembered, e.g. right after a jump) the rule says None and the blue is what it was (head value, CLEARDIST)
  S-3  the real Overlay (UDP stubbed): Yoyogi-Uehara shows blue 90 up to head 3730, then no blue (option B: the rise to '---' at 3870 lies inside the red range of 80 at 4060), the red 80 is the same
       as without the fix; without the limits after 3710: blue 90, then blue '---' up to head 3870, then white; 60 -> 80 -> 100: blue 80 up to 1160, blue 100 up to 1240, then white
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
NO_LIMIT = 1000.0

YOYOGI = [(3000.0, 75.0), (3570.0, 90.0), (3710.0, NO_LIMIT), (3925.0, 90.0), (4060.0, 80.0)]
YOYOGI_NO_AFTER = [(3000.0, 75.0), (3570.0, 90.0), (3710.0, NO_LIMIT)]
RISE_RISE = [(800.0, 60.0), (1000.0, 80.0), (1080.0, 100.0)]
HIGH_THEN_HEAD = [(800.0, 60.0), (1000.0, 120.0), (1080.0, 100.0)]
TRAIN = 160.0


def sender(layout, location, train):
    """What the senders write for this layout (Class1.cs / LegacyGroundLimits.cs): MAPHEAD, MAPTAIL (the lowest value in (tail, head] with the value at the tail), CLEARDIST, MAPLIMITS."""
    tail = location - train
    at_tail = [v for l, v in layout if l <= tail]
    at_head = [v for l, v in layout if l <= location]
    head_val = at_head[-1] if at_head else NO_LIMIT
    low = at_tail[-1] if at_tail else NO_LIMIT
    for l, v in layout:
        if tail < l <= location:
            low = min(low, v)
    clear = 0.0
    if low < head_val:
        clear_loc = location
        for l, v in reversed([(l, v) for l, v in layout if tail < l <= location]):
            if v == head_val:
                clear_loc = l
            else:
                break
        clear = clear_loc - tail
    ahead = [(l, v) for l, v in layout if location < l <= location + 3000.0]
    return head_val, low, clear, ahead


def walk(layout, start, end, step=2.0, train=TRAIN, sig=1000.0, effective=None):
    """The pure rule along the layout: {head: span_limit_rise(...) or None} for every head location with a tail wait."""
    import scoring_logic as S
    memory, out = None, {}
    loc = start
    while loc <= end:
        head_val, tail_val, clear, ahead = sender(layout, loc, train)
        memory = S.remember_ground_limits(memory, 7, loc, ahead)
        if tail_val < head_val:
            eff = min(tail_val, sig)
            targets = [(l, v, "map") for l, v in ahead]
            out[loc] = S.span_limit_rise(memory, loc, train, head_val, tail_val, clear, sig, eff, targets)
        loc += step
    return out


class S_Rule(unittest.TestCase):
    def assertRise(self, got, val, dist):
        self.assertIsNotNone(got)
        self.assertEqual(got[0], val)
        self.assertAlmostEqual(got[1], dist, places=6)
        self.assertEqual(got[2], "map")

    def test_S_1_yoyogi_uehara(self):
        r = walk(YOYOGI, 3300.0, 4100.0)
        for head in (3600.0, 3650.0, 3708.0):                 # head in 90, tail in 75: 90 when the tail clears 3570 (as before)
            self.assertRise(r[head], 90.0, 3730.0 - head)
        for head in (3710.0, 3716.0, 3728.0):                 # head in '---', tail still in 75: still 90 (the 90 zone is in the span when the tail leaves 75), 20 m at 3710
            self.assertRise(r[head], 90.0, 3730.0 - head)
        for head in (3730.0, 3800.0, 3868.0):                 # tail in 90, head in '---': '---' when the tail clears 3710
            self.assertRise(r[head], NO_LIMIT, 3870.0 - head)
        self.assertNotIn(3870.0, r)                            # no tail wait after the tail cleared 3710

    def test_S_1_yoyogi_uehara_without_the_limits_after_3710(self):
        r = walk(YOYOGI_NO_AFTER, 3300.0, 4100.0)
        self.assertRise(r[3710.0], 90.0, 20.0)
        self.assertRise(r[3730.0], NO_LIMIT, 140.0)
        self.assertEqual(sorted(h for h in r if h >= 3870.0), [])

    def test_S_1_rise_rise_within_one_train(self):
        r = walk(RISE_RISE, 700.0, 1400.0)
        self.assertRise(r[1000.0], 80.0, 160.0)
        self.assertRise(r[1080.0], 80.0, 80.0)                 # head in 100, tail in 60: 80 first (the head value 100 was announced before the fix)
        self.assertRise(r[1158.0], 80.0, 2.0)
        self.assertRise(r[1160.0], 100.0, 80.0)
        self.assertRise(r[1238.0], 100.0, 2.0)
        self.assertEqual(sorted(h for h in r if h >= 1240.0), [])

    def test_S_2_without_the_span_the_rule_says_none(self):
        import scoring_logic as S
        head_val, tail_val, clear, ahead = sender(YOYOGI, 3710.0, TRAIN)
        targets = [(l, v, "map") for l, v in ahead]
        self.assertIsNone(S.span_limit_rise(None, 3710.0, TRAIN, head_val, tail_val, clear, 1000.0, tail_val, targets))
        # first line right at 3710 (a jump): only the elements ahead are known
        memory = S.remember_ground_limits(None, 7, 3710.0, ahead)
        self.assertIsNone(S.span_limit_rise(memory, 3710.0, TRAIN, head_val, tail_val, clear, 1000.0, tail_val, targets))
        # another scenario forgets the memory
        memory = None
        for loc in range(3300, 3712, 2):
            memory = S.remember_ground_limits(memory, 7, float(loc), sender(YOYOGI, float(loc), TRAIN)[3])
        self.assertIsNotNone(S.span_limit_rise(memory, 3710.0, TRAIN, head_val, tail_val, clear, 1000.0, tail_val, targets))
        memory = S.remember_ground_limits(memory, 8, 3710.0, ahead)
        self.assertIsNone(S.span_limit_rise(memory, 3710.0, TRAIN, head_val, tail_val, clear, 1000.0, tail_val, targets))

    def test_S_2_a_jump_past_the_remembered_range_forgets_it(self):
        # seen at 0 .. 10 (elements up to 3010), then a jump to 5000: 4950 (80) was never seen, 5050 (100) is seen from 5000 on
        import scoring_logic as S
        layout = [(100.0, 60.0), (4000.0, 60.0), (4950.0, 80.0), (5050.0, 100.0), (7000.0, 60.0)]
        memory = None
        for loc in (0.0, 5.0, 10.0, 5000.0, 5030.0, 5060.0):
            memory = S.remember_ground_limits(memory, 7, loc, sender(layout, loc, TRAIN)[3])
        head_val, tail_val, clear, ahead = sender(layout, 5060.0, TRAIN)
        self.assertEqual((head_val, tail_val), (100.0, 60.0))
        self.assertIsNone(S.span_limit_rise(memory, 5060.0, TRAIN, head_val, tail_val, clear, 1000.0, tail_val, [(l, v, "map") for l, v in ahead]),
                          "4950 lies between the tail and the head but was never seen: not established (the old blue is kept)")

    def test_S_1_a_higher_zone_then_the_head_value(self):
        # 60, 120 from 1000, 100 from 1080: the tail leaves 60 at head 1160; by then the head is past 1080, so 100 rises at 1160 - head (before the fix: 100 at 1080 - head, the head reaching 100)
        r = walk(HIGH_THEN_HEAD, 700.0, 1400.0)
        self.assertRise(r[1000.0], 100.0, 160.0)
        self.assertRise(r[1078.0], 100.0, 82.0)
        self.assertRise(r[1080.0], 100.0, 80.0)
        self.assertRise(r[1158.0], 100.0, 2.0)
        self.assertEqual(sorted(h for h in r if h >= 1160.0), [])


def lines(G, layout, start, end, step=2.0, speed=45.0, train=TRAIN):
    out, locs = [], []
    loc, i = start, 0
    while loc <= end:
        head_val, tail_val, clear, ahead = sender(layout, loc, train)
        limits = "_".join("%.1f=%.1f" % (l, v) for l, v in ahead)
        out.append(G.line(loc, speed, tail_val, head_val, limits, clear=clear, train=train, sig=1000, t=36000000 + 200 * i))
        locs.append(loc)
        loc += step
        i += 1
    return out, locs


@unittest.skipUnless(HAS_QT, "PyQt6 is not importable by this interpreter")
class S_Behaviour(unittest.TestCase):
    @classmethod
    def setUpClass(cls):
        import test_ground_limits_si1 as G
        import speed_limit_probe
        seqs, cls.locs = {}, {}
        for name, layout, a, b in (("yoyogi", YOYOGI, 3300.0, 4100.0), ("no_after", YOYOGI_NO_AFTER, 3300.0, 4100.0), ("rise_rise", RISE_RISE, 700.0, 1400.0),
                                   ("high_then_head", HIGH_THEN_HEAD, 700.0, 1400.0)):
            seqs[name], cls.locs[name] = lines(G, layout, a, b)
        cls.notes = []
        saved = speed_limit_probe.note

        def record(o, current_time, dt, is_waiting_tail, target_val, target_loc, future_targets, active_reds, active_red, active_blue, blink_cycle, blue_suppressed=False):
            cls.notes.append({"loc": o.bve_location, "blue": dict(active_blue) if active_blue else None, "suppressed": blue_suppressed, "red": active_red['val'] if active_red else None})

        speed_limit_probe.note = record
        try:
            cls.res = G.run_probe(seqs)
        finally:
            speed_limit_probe.note = saved
        # the notes come in the order of the sequences (one per line)
        cls.by, k = {}, 0
        for name in seqs:
            n = len(seqs[name])
            cls.by[name] = cls.notes[k:k + n]
            k += n

    def rows(self, name):
        return list(zip(self.locs[name], self.res[name], self.by[name]))

    def test_S_3_yoyogi_uehara(self):
        first_red = None
        for loc, s, n in self.rows("yoyogi"):
            self.assertEqual(n["loc"], loc)
            if 3570.0 <= loc < 3730.0:
                self.assertEqual((s["color"], s["disp"]), ("blue", 90.0), loc)
                self.assertAlmostEqual(n["blue"]["dist"], max(1.0, 3730.0 - loc), places=6, msg=loc)
            elif 3730.0 <= loc < 3870.0:
                self.assertNotEqual(s["color"], "blue", loc)
                self.assertTrue(n["suppressed"], loc)            # option B: the rise to '---' at 3870 is inside the red range of 80 at 4060
                self.assertEqual(s["blue"], "None")
            if s["color"] == "red" and first_red is None:
                first_red = loc
                self.assertEqual(s["red"], "80.0")
        self.assertIsNotNone(first_red)
        self.assertTrue(3800.0 < first_red < 3870.0, first_red)

    def test_S_3_without_the_limits_after_3710(self):
        for loc, s, n in self.rows("no_after"):
            if 3570.0 <= loc < 3730.0:
                self.assertEqual((s["color"], s["disp"]), ("blue", 90.0), loc)
                self.assertAlmostEqual(n["blue"]["dist"], max(1.0, 3730.0 - loc), places=6, msg=loc)
            elif 3730.0 <= loc < 3870.0:
                self.assertEqual((s["color"], s["disp"]), ("blue", NO_LIMIT), loc)
                self.assertAlmostEqual(n["blue"]["dist"], max(1.0, 3870.0 - loc), places=6, msg=loc)
            elif loc >= 3870.0:
                self.assertEqual((s["color"], s["blink"], s["disp"]), ("white", False, NO_LIMIT), loc)

    def test_S_3_rise_rise(self):
        for loc, s, n in self.rows("rise_rise"):
            if 1000.0 <= loc < 1160.0:
                self.assertEqual((s["color"], s["disp"]), ("blue", 80.0), loc)
                self.assertAlmostEqual(n["blue"]["dist"], max(1.0, 1160.0 - loc), places=6, msg=loc)
            elif 1160.0 <= loc < 1240.0:
                self.assertEqual((s["color"], s["disp"]), ("blue", 100.0), loc)
                self.assertAlmostEqual(n["blue"]["dist"], max(1.0, 1240.0 - loc), places=6, msg=loc)
            elif loc >= 1240.0:
                self.assertEqual((s["color"], s["blink"], s["disp"]), ("white", False, 100.0), loc)

    def test_S_3_a_higher_zone_then_the_head_value(self):
        for loc, s, n in self.rows("high_then_head"):
            if 1000.0 <= loc < 1160.0:
                self.assertEqual((s["color"], s["disp"]), ("blue", 100.0), loc)
                self.assertAlmostEqual(n["blue"]["dist"], max(1.0, 1160.0 - loc), places=6, msg=loc)
            elif loc >= 1160.0:
                self.assertEqual((s["color"], s["blink"], s["disp"]), ("white", False, 100.0), loc)


if __name__ == "__main__":
    unittest.main()
