#!/usr/bin/env python3
"""Test the timing gate and the frame writer of record_tiles_vst.py on synthetic recordings, without a VM.

python3 -IB scripts/test_record_tiles_vst.py
"""
from concurrent.futures import Future
from contextlib import chdir, contextmanager, nullcontext
from functools import partial
from pathlib import Path
import re
import sys
import tempfile
from types import SimpleNamespace
import unittest
from unittest import mock

sys.path.insert(0, str(Path(__file__).resolve().parent))
import record_tiles_vst as tiles
from record_prism_vst import PERIOD, frame_bytes, ppm_header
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


PICTURE = 2, 1                  # The size of the frames below, each of which is a tuple of RGB pixels.
RED, GREEN, BLUE = (((255, 0, 0), (1, 2, 3)), ((0, 255, 0), (4, 5, 6)), ((0, 0, 255), (7, 8, 9)))


def bgrx(picture):
    return b''.join(bytes([b, g, r, 0xaa]) for r, g, b in picture)


def ppm(picture):
    return b'P6\n2 1\n255\n' + b''.join(map(bytes, picture))


def file(number):
    return Path(f'frames/{number:05d}.ppm')


class Later(Future):
    """A job which runs only once something waits for it."""
    def __init__(self, work):
        super().__init__()
        self.work = work

    def run(self):
        if not self.done():
            try:
                self.set_result(self.work())
            except Exception as exc:
                self.set_exception(exc)

    def result(self, timeout=None):
        self.run()
        return super().result(timeout)

    def exception(self, timeout=None):
        self.run()
        return super().exception(timeout)


def lazy_pool(max_workers):
    assert max_workers == 1
    return SimpleNamespace(submit=lambda work, *args: Later(partial(work, *args)), shutdown=lambda: None)


class Writing(unittest.TestCase):
    @contextmanager
    def tour(self, *shown, lazy=True):
        """Yield a tour in a new current directory. Its connection has these pictures, sized frames or errors."""
        self.reads, shown = 0, iter(shown)

        def read_frame():
            self.reads += 1
            item = next(shown)
            if isinstance(item, Exception):
                raise item
            return item if isinstance(item[1], bytes) else (PICTURE, bgrx(item))

        tour = WindowTour.__new__(WindowTour)
        tour.size, tour.header, tour.frame_bytes = PICTURE, ppm_header(PICTURE), frame_bytes(PICTURE)
        tour.files, tour.last = 0, None     # As in Recorder.__init__.
        self.assertIsNone(tour.last)
        tour.frames, tour.recording, tour.next, tour.end, tour.evidence = [], True, 0, None, {}
        with (tempfile.TemporaryDirectory() as name, chdir(name),
              mock.patch.object(tiles, 'raw_scanout_session', lambda: nullcontext(read_frame)),
              mock.patch.object(tiles, 'ThreadPoolExecutor', lazy_pool if lazy else tiles.ThreadPoolExecutor)):
            Path('frames').mkdir()
            yield tour

    def full_disk(self, number):
        """Let the write of one file fail when it has begun."""
        real = Path.write_bytes

        def write(path, data):
            if path == file(number):
                real(path, data[:5])
                raise OSError('disk full')
            return real(path, data)

        return mock.patch.object(Path, 'write_bytes', write)

    def test_files_and_repeats(self):
        for lazy in (True, False):
            with self.subTest(lazy=lazy), self.tour(RED, RED, GREEN, RED, lazy=lazy) as tour:
                with tour.one_connection():
                    for _ in range(4):
                        tour.frame()
                        stamp = tour.frames[-1][0]
                        self.assertEqual(tour.next % PERIOD, 0)     # On the grid,
                        self.assertTrue(stamp < tour.next <= stamp + PERIOD)    # at its next tick.
                self.assertEqual([number for _, number, _ in tour.frames], [0, 0, 1, 2])
                self.assertEqual((tour.files, self.reads), (3, 4))
                self.assertEqual([file(n).read_bytes() for n in range(3)], [ppm(RED), ppm(GREEN), ppm(RED)])
                self.assertEqual(len(list(Path('frames').iterdir())), 3)
                Path('usual').touch()
                self.assertEqual({file(n).stat().st_mode for n in range(3)}, {Path('usual').stat().st_mode})
                self.assertIsNone(tour.last)        # Nothing large is left.
                self.assertIsNone(tour.writer.raw)
                self.assertFalse(tour.writer.jobs)
                self.assertIs(tour.scanout, tiles.egl_scanout)
                self.assertNotIn('lost_frames', tour.evidence)

    def test_latest_picture(self):
        with self.tour(RED, RED, GREEN, BLUE) as tour, tour.one_connection():
            tour.frame()
            self.assertFalse(file(0).exists())      # Only on demand here.
            first = tour.screen()
            self.assertEqual(first, ppm(RED))
            tour.frame()
            self.assertIs(tour.screen(), first)     # `still` relies on this.
            tour.frame()
            self.assertEqual(tour.screen(), ppm(GREEN))
            self.assertEqual(self.reads, 3)         # None for `screen`.
            tour.capture('probe.ppm')               # Over the same connection.
            self.assertEqual(Path('probe.ppm').read_bytes(), ppm(BLUE))
            self.assertEqual((len(tour.frames), tour.files), (3, 2))

    def test_backlog(self):
        with self.tour(RED, GREEN, BLUE, BLUE, RED) as tour:
            with tour.one_connection():
                for unwritten, written in (1, 0), (2, 0), (2, 1), (2, 1), (2, 2):
                    tour.frame()
                    self.assertEqual(len(tour.writer.jobs), unwritten)
                    self.assertEqual([file(n).exists() for n in range(4)], [n < written for n in range(4)])
            self.assertEqual([file(n).read_bytes() for n in range(4)], [ppm(p) for p in (RED, GREEN, BLUE, RED)])

    def test_failed_write(self):
        with self.tour(RED, GREEN, BLUE) as tour, self.full_disk(1):
            with self.assertRaisesRegex(OSError, 'disk full'):
                with tour.one_connection():
                    for _ in range(3):
                        tour.frame()
                    stamps = [stamp for stamp, _, _ in tour.frames]
            self.assertFalse(file(1).exists())      # Nor a part of it.
            self.assertEqual([frame[:2] for frame in tour.frames], [(stamps[0], 0)])
            self.assertEqual((tour.files, tour.end), (1, stamps[1]))
            self.assertEqual(tour.evidence['lost_frames'], {'count': 2, 'error': 'disk full'})

    def test_no_frames_after_a_failed_write(self):
        with self.tour(RED, GREEN) as tour, self.full_disk(0):
            with self.assertRaisesRegex(OSError, 'disk full'):
                with tour.one_connection():
                    tour.frame()
                    with self.assertRaisesRegex(OSError, 'disk full'):
                        tour.screen()
                    for _ in range(2):
                        with self.assertRaisesRegex(OSError, 'disk full'):
                            tour.frame()
                    self.assertEqual((self.reads, len(tour.frames)), (1, 1))
            self.assertEqual((tour.frames, tour.files), ([], 0))

    def test_first_failure_is_kept(self):
        with self.tour(RED, GREEN) as tour, self.full_disk(1):
            with self.assertRaisesRegex(RuntimeError, 'lost the guest'):
                with tour.one_connection():
                    tour.frame()
                    tour.frame()
                    raise RuntimeError('lost the guest')
            self.assertEqual(tour.evidence['lost_frames'], {'count': 1, 'error': 'disk full'})
            self.assertEqual(file(0).read_bytes(), ppm(RED))

    def test_failed_tour_is_written_before_its_checks(self):
        with self.tour(RED, GREEN) as tour:
            found = []

            def play():
                tour.frame()
                self.assertFalse(file(1).exists())
                raise RuntimeError('lost the guest')

            tour.prepare, tour.start, tour.play_host = lambda: None, tour.frame, play
            tour.verify = lambda: found.extend(file(n).read_bytes() for n in range(2))
            with self.assertRaisesRegex(RuntimeError, 'lost the guest'):
                tour.tour()
            self.assertEqual(found, [ppm(RED), ppm(GREEN)])
            self.assertFalse(tour.recording)
            self.assertGreaterEqual(tour.end, tour.frames[-1][0])
            self.assertEqual(len(tour.frames), 2)

    def test_bad_frames(self):
        partial_update = RuntimeError('expected a full raw VNC frame')
        for bad, message in ((partial_update, 'full raw VNC frame'), (((1, 1), bytes(4)), 'no longer 2x1: 1x1')):
            with self.subTest(message), self.tour(RED, bad) as tour:
                with self.assertRaisesRegex(RuntimeError, message):
                    with tour.one_connection():
                        tour.frame()
                        tour.frame()
                self.assertEqual((len(tour.frames), tour.files), (1, 1))
                self.assertEqual([path.name for path in Path('frames').iterdir()], ['00000.ppm'])
                self.assertEqual(file(0).read_bytes(), ppm(RED))


if __name__ == '__main__':
    unittest.main()
