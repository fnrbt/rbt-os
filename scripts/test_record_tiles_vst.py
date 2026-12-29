#!/usr/bin/env python3
"""Test the timing gate of record_tiles_vst.py on synthetic recordings, without a VM.

python3 -IB scripts/test_record_tiles_vst.py
"""
from pathlib import Path
import re
import sys
import unittest

sys.path.insert(0, str(Path(__file__).resolve().parent))
from record_tiles_vst import (APP_TRAVEL, EDITOR_DROP, FINAL_REST, SNAPS, SPINE_GRIP, SPRING_BUDGET, TILES, WindowTour,
                              add)

HOME = TILES[0][:2]
HELD = HOME[0] + EDITOR_DROP[0] - SPINE_GRIP[0], HOME[1] + EDITOR_DROP[1] - SPINE_GRIP[1]
GOAL = add(HOME, SNAPS[1][:2])
BOOT_NS = 5_000_000_000_000     # The monotonic time of the first capture,
TRIGGER = 10.0                  # and the release, in seconds after it.
END = 2.3                       # The last frame. This and all times below are seconds after the release.

# Each change of the picture: when, and which part of the way the window has gone, or None if it is not in view.
FAST = [(0, 0), (.25, .06), (.31, .34), (.37, .71), (.43, .97), (.49, 1.04), (.55, 1.02), (.62, 1)]


def place(part):
    return None if part is None else tuple(round(a + (b - a) * part) for a, b in zip(HELD, GOAL))


class SpringTiming(unittest.TestCase):
    def follow(self, changes, end=END, goal=GOAL):
        """Run the real check on frames which are just the place of the window. Return its report and error."""
        def stamp(at):
            return BOOT_NS + round((TRIGGER + at) * 1e9)

        tour = WindowTour.__new__(WindowTour)  # It needs no VM, only its frames.
        tour.evidence = {'pointer': [], 'moves': {}}
        tour.frames = [(BOOT_NS, 0, 0), (stamp(0), 1, 0), (stamp(end), len(changes), 0)]
        tour.frame_data = lambda span: [(stamp(at), place(part)) for at, part in changes]
        error = None
        try:
            tour.follow('the app', lambda data: data, HELD, (1, 3), APP_TRAVEL, TRIGGER, goal)
        except RuntimeError as exc:  # From `check`.
            error = str(exc)
        return tour.evidence['moves']['the app'], error

    def assert_over(self, changes, *parts):
        """Require that exactly these parts are over budget. Return the timing."""
        move, error = self.follow(changes)
        self.assertGreaterEqual(move['places_before_95'], 2)  # Its places alone are accepted.
        self.assertIsNotNone(error)
        self.assertEqual(re.findall(r'(\w+)=', error), list(parts), error)
        return move['timing']

    def assert_skipped(self, changes, between, before):
        """Require a failure only for the places before 95%, though there are enough with those after a return."""
        move, error = self.follow(changes)
        self.assertEqual((move['places_between'], move['places_before_95']), (between, before))
        self.assertEqual(len(move['travel']), between)  # The evidence keeps them all.
        self.assertIsNotNone(error)
        self.assertIn(f'only {before} of 2 places', error)
        self.assertIn('before it first reached 95%', error)

    def test_jump_to_the_goal_then_reverse(self):
        self.assert_skipped([(0, 0), (.25, 1), (.31, .7), (.37, .4), (.43, .8), (.49, 1)], 3, 0)

    def test_one_place_before_the_overshoot(self):
        self.assert_skipped([(0, 0), (.25, .5), (.31, 1.04), (.37, .9), (.43, 1)], 2, 1)

    def test_fast(self):
        move, error = self.follow(FAST)
        self.assertIsNone(error)
        self.assertEqual(move['timing'], {
            'trigger': TRIGGER, 'first_motion': .25, 'primary_travel': .12, 'motion_to_95': .18, 'trigger_to_95': .43,
            'primary_hold': .06, 'peak_hold': .07, 'trigger_to_goal': .62, 'trigger_to_settled': .62,
            'final_rest': 1.68,
            'budget': {'most': SPRING_BUDGET, 'least': {'final_rest': FINAL_REST}}})
        self.assertEqual([step['place'] for step in move['travel']], [place(part) for part in (.06, .34, .71)])
        self.assertEqual(len(move['seen']), len(FAST))

    def test_slow_with_six_positions(self):
        timing = self.assert_over(
            [(0, 0), (.3, .08), (.55, .25), (.8, .45), (1.05, .65), (1.3, .85), (1.55, 1)],
            'motion_to_95', 'trigger_to_95', 'primary_hold', 'trigger_to_settled')
        self.assertEqual((timing['primary_travel'], timing['primary_hold']), (1, .25))

    def test_long_initial_delay(self):
        timing = self.assert_over([FAST[0]] + [(at + .35, part) for at, part in FAST[1:]],
                                  'first_motion', 'trigger_to_95')
        self.assertEqual((timing['first_motion'], timing['motion_to_95']), (.6, .18))

    def test_hold_of_three_frames_on_the_way(self):
        move, error = self.follow([(0, 0), (.2, .1), (.3, .6), (.36, .98), (.42, 1.03), (.48, 1)])
        self.assertIsNone(error)
        self.assertEqual(move['timing']['primary_hold'], .1)

    def test_hold_of_two_old_samples_on_the_way(self):
        timing = self.assert_over([(0, 0), (.2, .1), (.32, .6), (.38, .98), (.44, 1.03), (.5, 1)], 'primary_hold')
        self.assertEqual(timing['primary_hold'], .12)

    def test_long_hold_in_the_overshoot(self):
        timing = self.assert_over(FAST[:6] + [(.87, 1)], 'peak_hold')
        self.assertEqual((timing['primary_hold'], timing['peak_hold']), (.06, .38))

    def test_transient_goal_then_late_settling(self):
        timing = self.assert_over(FAST[:4] + [(.43, 1), (.65, 1.04), (.85, 1.02), (1.05, 1.01), (1.25, 1)],
                                  'trigger_to_settled')
        self.assertEqual((timing['trigger_to_goal'], timing['trigger_to_settled']), (.43, 1.25))

    def test_return_does_not_extend_the_primary_travel(self):
        move, error = self.follow([(0, 0), (.25, .3), (.31, .7), (.37, 1), (.43, .9), (.49, 1)])
        self.assertIsNone(error)
        self.assertEqual((move['places_between'], move['places_before_95']), (3, 2))
        self.assertEqual([step['place'] for step in move['travel']], [place(part) for part in (.3, .7, .9)])
        timing = move['timing']
        self.assertEqual(timing['primary_travel'], .06)  # Not .18, which is until the return.
        self.assertEqual((timing['trigger_to_goal'], timing['trigger_to_settled']), (.37, .49))

    def test_lost_after_the_goal(self):
        move, error = self.follow(FAST + [(.7, None)])
        self.assertIn('final_rest=None', error)
        self.assertEqual(move['seen'][-1][1], GOAL)     # The places alone would look settled.
        self.assertIsNone(move['timing']['trigger_to_settled'])

    def test_lost_for_a_while_settles_only_when_back(self):
        move, error = self.follow(FAST + [(.7, None), (.8, 1)])
        self.assertIsNone(error)
        self.assertEqual(move['timing']['trigger_to_settled'], .8)

    def test_too_short_a_rest(self):
        _, error = self.follow(FAST, end=.75)
        self.assertIn('final_rest=0.13', error)

    def test_rest_beside_the_goal(self):
        move, error = self.follow(FAST, goal=add(GOAL, (1, 0)))
        self.assertIn('not at its goal', error)
        self.assertIsNone(move['timing']['trigger_to_goal'])
        self.assertIsNone(move['timing']['final_rest'])


if __name__ == '__main__':
    unittest.main()
