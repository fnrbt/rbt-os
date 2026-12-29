#!/usr/bin/env python3
"""Guest-free checks: python3 -IB scripts/test_crysis_guest.py"""
from contextlib import redirect_stderr, redirect_stdout
import io
import json
import os
from pathlib import Path
import subprocess
import sys
import tempfile
import time
import unittest
from unittest import mock

from PIL import Image

sys.path.insert(0, str(Path(__file__).resolve().parent))
import crysis_guest as guest


SIZE = (64, 48)
BOX = (8, 4, 32, 24)
DESKTOP = b'[COMP-LOG] 10: Desktop: '
LAUNCH = DESKTOP + b'C:\\Games\\Crysis 1\\Bin32\\Crysis.exe launched pid 123\r\n'
ADMIT = DESKTOP + b'admitted C:\\ReactOS\\System32\\Crysis.exe root 7\r\n'
PRESENT = b'[NT-GPU] presented root=7 surface=9 w=1920 h=1080\r\n'
EXIT = DESKTOP + b'Crysis.exe exited status 00000000\n'
CRASH = DESKTOP + b'crysis.exe exited status c0000005\n'
PCM = bytes(range(1, 129)).hex().encode()
SUBMIT = b'[COMP-LOG] 10: RBT Wave: submit claim=2 pid=123 seq=1 bytes=4096 pcm=' + PCM + b'\r\n'
COMPLETE = b'[COMP-LOG] 10: RBT Wave: complete claim=2 pid=123 seq=1 bytes=4096\r\n'
EXEC = (b'[NT-METRIC] exec pid=40 id=3 root=7 end=1 presents=900 '
        b'probe=0 reload=0 control=1 render=443 tcp=0 resource=0 other=4600\r\n')
EXEC_CUT = EXEC.index(b'cp=0')


def picture(seed, size=SIZE):
    return Image.frombytes('RGB', size, bytes((i * 7 + seed) % 256 for i in range(size[0] * size[1] * 3)))


class CrysisGuestTest(unittest.TestCase):
    def setUp(self):
        directory = tempfile.TemporaryDirectory()
        self.addCleanup(directory.cleanup)
        self.addCleanup(os.chdir, os.getcwd())
        self.work = Path(directory.name).resolve()
        os.chdir(self.work)
        output = redirect_stdout(io.StringIO())
        output.__enter__()
        self.addCleanup(output.__exit__, None, None, None)

    def driver(self, **options):
        """A driver without a session: only its parser, matcher and recorder are used."""
        progress = guest.Progress(self.work / 'progress.json')
        return guest.Crysis(None, None, io.BytesIO(), time.monotonic() + 100, progress, **options)

    def reference(self, stages, mode):
        path = self.work / 'reference.json'
        path.write_text(json.dumps({'scanout': SIZE, 'stages': stages}))
        return guest.load_reference(str(path), mode)

    def crop(self, name, image):
        image.save(self.work / name)
        return [{'png': name, 'at': BOX[:2]}]

    def staged(self, mode, **options):
        """A driver whose first_frame crop is in picture(1) and mode's crop in picture(2)."""
        scanout, stages = self.reference({'first_frame': self.crop('first.png', picture(1).crop(BOX)),
                                          mode: self.crop('goal.png', picture(2).crop(BOX))}, mode)
        return self.driver(scanout=scanout, stages=stages, **options)

    def matched(self, mode, **options):
        """A staged driver that has already seen both stages."""
        driver = self.staged(mode, **options)
        driver.feed(LAUNCH + ADMIT + PRESENT)
        self.assertEqual(driver.match(picture(1)), 'first_frame')
        driver.input_since_match = True
        self.assertEqual(driver.match(picture(2)), mode)
        return driver

    def test_launch_needs_one_complete_line(self):
        for line in (LAUNCH, DESKTOP + b'CRYSIS.EXE launched pid 123\n'):
            driver = self.driver()
            driver.feed(line[:-2])
            self.assertIsNone(driver.launched)
            driver.feed(line[-2:])
            self.assertIsNotNone(driver.launched)
            self.assertEqual(driver.progress.data['process']['pid'], 123)

    def test_misleading_lines_are_ignored(self):
        driver = self.driver()
        for line in (LAUNCH.replace(b'10:', b'11:'), LAUNCH.replace(b'Crysis.exe', b'captest.exe'),
                     LAUNCH.replace(b'Crysis.exe', b'NotCrysis.exe'), LAUNCH.replace(b'Crysis.exe', b'Crysis.exe.bak'),
                     b'echo ' + LAUNCH, LAUNCH.replace(b'123', b'123 soon'), LAUNCH.replace(b' 123', b''),
                     DESKTOP + b'captest.exe exited status c0000005\n',
                     DESKTOP + b'Crysis.exe exited status 0000\n'):
            driver.feed(line)
        self.assertIsNone(driver.launched)
        self.assertEqual(driver.progress.data['process'], {'state': 'not-observed'})

    def test_process_failures(self):
        failed = DESKTOP + b'Crysis.exe launch failed: 2 status abcdef12\n'
        for log, message, state in ((failed, 'launch failed', 'launch-failed'),
                                    (LAUNCH + CRASH, 'c0000005', 'exited'),
                                    (LAUNCH + EXIT, 'before the visual goal', 'exited'),
                                    (ADMIT + EXIT, 'without an observed launch', 'exited'),
                                    (LAUNCH + LAUNCH, 'more than once', 'launched'),
                                    (LAUNCH + b'KERNEL PANIC', 'panic', 'launched')):
            with self.subTest(message):
                driver = self.driver()
                with self.assertRaisesRegex(RuntimeError, message):
                    driver.feed(log)
                self.assertEqual(driver.progress.data['process']['state'], state)

    def test_presentation_correlates_in_either_launch_order(self):
        basename = DESKTOP + b'admitted CRYSIS.EXE root 7\n'
        for log in (LAUNCH + ADMIT + PRESENT, ADMIT + LAUNCH + PRESENT, basename + PRESENT + LAUNCH):
            with self.subTest(log):
                driver = self.driver()
                driver.feed(log[:-2])
                self.assertFalse(driver.correlated())
                driver.feed(log[-2:])
                self.assertTrue(driver.correlated())
                driver.feed(PRESENT.replace(b'surface=9', b'surface=10'))
                presentation = driver.progress.data['presentation']
                self.assertEqual((presentation['root'], presentation['count']), (7, 2))
                self.assertEqual(presentation['first']['surface'], 9)
                self.assertGreaterEqual(presentation['first']['t'], presentation['admitted_at'])

    def test_unrelated_presents_are_only_counted(self):
        zero = PRESENT.replace(b'root=7', b'root=0')
        for log, count in ((PRESENT + ADMIT, 1),  # before the admission
                           (ADMIT + PRESENT.replace(b'root=7', b'root=70'), 1),
                           (ADMIT + zero, 1),
                           (ADMIT + PRESENT.replace(b'w=1920', b'w=0'), 1),
                           (ADMIT.replace(b'root 7', b'root 0') + zero, 1),
                           (ADMIT.replace(b'10:', b'11:') + PRESENT, 1),
                           (ADMIT.replace(b'Crysis.exe', b'captest.exe') + PRESENT, 1),
                           (ADMIT + PRESENT.replace(b'root=7', b'root=0x7'), 0),
                           (ADMIT + PRESENT[:-6], 0)):
            with self.subTest(log):
                driver = self.driver()
                driver.feed(LAUNCH + log)
                self.assertFalse(driver.correlated())
                self.assertEqual(driver.progress.data['presentation']['count'], 0)
                self.assertEqual(driver.progress.data['unattributed_presents'], {'count': count})

    def test_surface_is_a_nonzero_signed_int32(self):
        for text, surface in ((b'-1', 0xffffffff), (b'-2147483648', 0x80000000), (b'2147483647', 0x7fffffff),
                              (b'0', None), (b'-0', None), (b'-2147483649', None), (b'2147483648', None),
                              (b'4294967297', None), (b'9' * 5000, None), (b'--1', None), (b'-1x', None)):
            with self.subTest(text[:12]):
                driver = self.driver()
                driver.feed(LAUNCH + ADMIT + b'[NT-GPU] presented root=7 surface=' + text + b' w=1920 h=1080\r\n')
                first = driver.progress.data['presentation']['first']
                self.assertEqual(first and first['surface'], surface)
                self.assertEqual(driver.correlated(), surface is not None)

    def test_root_and_dimensions_stay_positive_int32(self):
        for old, new in ((b'root=7', b'root=-7'), (b'w=1920', b'w=-1920'), (b'h=1080', b'h=-1080'),
                         (b'h=1080', b'h=0'), (b'w=1920', b'w=2147483648'), (b'h=1080', b'h=4294967297')):
            with self.subTest(new):
                driver = self.driver()
                driver.feed(LAUNCH + ADMIT + PRESENT.replace(b'surface=9', b'surface=-9').replace(old, new))
                self.assertFalse(driver.correlated())

    def test_duplicate_admission_fails(self):
        for second in (ADMIT, ADMIT.replace(b'root 7', b'root 8')):
            driver = self.driver()
            driver.feed(ADMIT)
            with self.assertRaisesRegex(RuntimeError, 'admitted more than once'):
                driver.feed(second)

    def test_wave_records_first_submit_and_complete(self):
        driver = self.driver()
        driver.feed(b'RBT Wave: first submit bytes=4096 ms=1200\r\nRBT Wave: first complete ms=12')
        audio = driver.progress.data['audio']
        self.assertIsNone(audio['first_complete'])
        driver.feed(b'34\r\nRBT Wave: first submit bytes=1 ms=9999\n')
        self.assertEqual((audio['first_submit']['bytes'], audio['first_submit']['guest_ms']), (4096, 1200))
        self.assertEqual(audio['first_complete']['guest_ms'], 1234)
        self.assertGreaterEqual(audio['first_complete']['t'], audio['first_submit']['t'])
        self.assertFalse(driver.correlated())

    def test_game_audio_needs_its_own_completion(self):
        driver = self.driver()
        driver.feed(LAUNCH + SUBMIT + COMPLETE[:-2])
        audio = driver.progress.data['audio']
        self.assertEqual(audio['game'], [])
        driver.feed(COMPLETE[-2:] + COMPLETE)  # The repeat adds nothing.
        entry, = audio['game']
        self.assertEqual([entry[name] for name in ('claim', 'pid', 'seq', 'bytes', 'pcm')],
                         [2, 123, 1, 4096, PCM.decode()])
        self.assertIsNone(audio['first_submit'])

    def test_game_audio_may_repeat_frames(self):
        square = (b'e02ee02e' * 8 + b'20d120d1' * 8) * 2  # +-12000, 8 frames per half period
        driver = self.driver()
        driver.feed(LAUNCH + SUBMIT.replace(PCM, square) + COMPLETE)
        entry, = driver.progress.data['audio']['game']
        self.assertEqual(entry['pcm'], square.decode())

    def test_game_audio_may_complete_after_exit(self):
        # Another process's claim retires what the game left behind, then plays its own.
        def other(line):
            return line.replace(b'claim=2 pid=123', b'claim=3 pid=200')

        driver = self.staged('menu')
        driver.feed(LAUNCH + ADMIT + PRESENT)
        self.assertEqual([driver.match(picture(1)), driver.match(picture(2))], ['first_frame', 'menu'])
        driver.feed(SUBMIT + EXIT + COMPLETE + other(SUBMIT) + other(COMPLETE))
        audio = driver.progress.data['audio']
        self.assertEqual([entry['pid'] for entry in audio['game']], [123])
        self.assertEqual(audio['unattributed'], 1)

    def test_unrelated_audio_is_not_promoted(self):
        def both(old, new):
            return LAUNCH + SUBMIT.replace(old, new) + COMPLETE.replace(old, new)

        legacy = b'RBT Wave: first submit bytes=4096 ms=1\nRBT Wave: first complete bytes=4096 ms=2\n'
        for name, log in (('legacy events', LAUNCH + legacy),
                          ('no launch', SUBMIT + COMPLETE),
                          ('submitted before launch', SUBMIT + LAUNCH + COMPLETE),
                          ('another launch', LAUNCH.replace(b'Crysis.exe', b'captest.exe') + SUBMIT + COMPLETE),
                          ('another process', both(b'pid=123', b'pid=124')),
                          ('another desktop', both(b'10:', b'11:')),
                          ('silent', LAUNCH + SUBMIT.replace(PCM, b'0' * 256) + COMPLETE),
                          ('constant level', LAUNCH + SUBMIT.replace(PCM, b'e02e' * 64) + COMPLETE),
                          ('short excerpt', LAUNCH + SUBMIT.replace(PCM, PCM[:-2]) + COMPLETE),
                          ('embedded line', LAUNCH + b'echo ' + SUBMIT + COMPLETE),
                          ('no completion', LAUNCH + SUBMIT),
                          ('completion first', LAUNCH + COMPLETE + SUBMIT),
                          ('other claim', LAUNCH + SUBMIT + COMPLETE.replace(b'claim=2', b'claim=3')),
                          ('other submitter', LAUNCH + SUBMIT + COMPLETE.replace(b'pid=123', b'pid=124')),
                          ('other submission', LAUNCH + SUBMIT + COMPLETE.replace(b'seq=1', b'seq=2')),
                          ('other size', LAUNCH + SUBMIT + COMPLETE.replace(b'4096', b'2048'))):
            with self.subTest(name):
                driver = self.driver()
                driver.feed(log)
                self.assertEqual(driver.progress.data['audio']['game'], [])
                self.assertIsNone(driver.audio_at)

    def test_pager_failure_stops_the_run(self):
        driver = self.driver()
        driver.feed(b'[PAGER] \n[PAGER] report mode=10 fai')
        with self.assertRaisesRegex(RuntimeError,
                                    r'guest pager failure: \[PAGER\] report mode=10 failed argument=10'):
            driver.feed(b'led argument=10\n')

    def test_reference_validation(self):
        good = self.crop('good.png', picture(1).crop(BOX))
        other = self.crop('other.png', picture(2).crop(BOX))
        nearly = Image.new('RGB', (24, 20))
        nearly.putpixel((3, 3), (255, 0, 0))
        for stages, message in (
                ({'gameplay': good, 'menu': other}, 'order'),
                ({'menu': good, 'credits': other}, 'unknown'),
                ({'first_frame': good}, 'no menu'),
                ({'menu': good}, 'needs a first_frame'),
                ({'first_frame': good, 'menu': good}, 'same templates'),
                ({'first_frame': good, 'menu': []}, 'one or more'),
                ({'first_frame': good, 'menu': self.crop('blank.png', nearly)}, 'blank'),
                ({'first_frame': good, 'menu': self.crop('small.png', picture(1, (15, 40)))}, 'smaller'),
                ({'first_frame': good, 'menu': self.crop('large.png', picture(1))}, 'outside')):
            with self.subTest(message), self.assertRaisesRegex(ValueError, message):
                self.reference(stages, 'menu')
        third = self.crop('third.png', picture(3).crop(BOX))
        _, stages = self.reference({'first_frame': good, 'menu': other, 'gameplay': third}, 'menu')
        self.assertEqual([stage for stage, _ in stages], ['first_frame', 'menu'])

    def test_input_validation(self):
        path = self.work / 'input.json'
        good = [{'at': 1, 'key': 'ret'}, {'at': 1.5, 'click': [5, 6], 'button': 'right'}]
        path.write_text(json.dumps(good))
        self.assertEqual(guest.load_inputs(str(path)), good)
        for bad in ([], good[::-1], [{'at': 0, 'move': [1920, 0]}], [{'at': 0, 'key': 'a', 'move': [0, 0]}],
                    [{'at': float('nan'), 'key': 'a'}]):
            path.write_text(json.dumps(bad))
            with self.subTest(bad), self.assertRaises(ValueError):
                guest.load_inputs(str(path))
        with self.assertRaisesRegex(ValueError, 'absolute'):
            guest.load_inputs('input.json')

    def test_match_is_exact_after_correlation_and_input(self):
        first, play = picture(1), picture(2)
        driver = self.staged('gameplay')
        for log in (LAUNCH, ADMIT, PRESENT.replace(b'root=7', b'root=8')):
            driver.feed(log)
            self.assertIsNone(driver.match(first))
        driver.feed(PRESENT)
        changed = first.copy()
        changed.putpixel((BOX[2] - 1, BOX[3] - 1), (0, 0, 0))
        driver.input_since_match = True
        for image in (changed, play, picture(1, (64, 49))):
            self.assertIsNone(driver.match(image))
        self.assertEqual(driver.match(first), 'first_frame')
        self.assertIsNone(driver.match(play))  # the earlier input does not count
        driver.input_since_match = True
        self.assertEqual(driver.match(play), 'gameplay')
        self.assertTrue(driver.finished(time.monotonic()))  # without any sound
        self.assertEqual(driver.progress.data['ended'], 'goal')

    def test_required_audio_extends_menu_and_gameplay(self):
        for mode in ('menu', 'gameplay'):
            with self.subTest(mode):
                driver = self.matched(mode, require_audio=True)
                self.assertFalse(driver.finished(time.monotonic()))
                driver.feed(SUBMIT)
                self.assertFalse(driver.finished(time.monotonic()))
                driver.feed(COMPLETE)
                self.assertFalse(driver.finished(driver.audio_at))
                self.assertTrue(driver.finished(driver.audio_at + guest.AUDIO_SETTLE))
                self.assertEqual(driver.progress.data['ended'], 'goal')

    def test_required_audio_that_never_comes_ends_the_run(self):
        # The guest only waits; failing the run is up to the audio check in crysis.py.
        driver = self.matched('menu', require_audio=True)
        self.assertTrue(driver.finished(driver.deadline))
        self.assertEqual(driver.progress.data['ended'], 'deadline')
        driver = self.matched('menu', require_audio=True)
        driver.feed(EXIT)
        self.assertFalse(driver.finished(driver.exited_at))
        self.assertTrue(driver.finished(driver.exited_at + guest.AUDIO_SETTLE))
        self.assertEqual(driver.progress.data['ended'], 'exit')

    def test_required_audio_does_not_end_a_benchmark(self):
        driver = self.matched('benchmark', require_audio=True)
        driver.feed(SUBMIT + COMPLETE)
        self.assertFalse(driver.finished(driver.audio_at + guest.AUDIO_SETTLE))
        driver.feed(EXIT)
        self.assertTrue(driver.finished(driver.audio_at + guest.AUDIO_SETTLE))
        self.assertEqual(driver.progress.data['ended'], 'exit')

    def test_no_input_after_the_visual_goal(self):
        # The goal shows in the dump taken just before an input that is already due.
        for required in (False, True):
            with self.subTest(required=required):
                driver = self.staged('menu', require_audio=required, inputs=[{'at': 0, 'key': 'ret'}])
                driver.feed(LAUNCH + ADMIT + PRESENT)
                images = iter((picture(1), picture(2)))

                def grab():
                    driver.sample = driver.stamp()
                    return next(images)

                def update():  # The game plays its first sound only after the match.
                    if driver.matched() and driver.audio_at is None:
                        driver.feed(SUBMIT + COMPLETE)

                with mock.patch.multiple(driver, grab=grab, update=update, until=mock.Mock(), key=mock.Mock()), \
                        mock.patch.object(guest, 'AUDIO_SETTLE', .1):
                    driver.collect()
                    driver.key.assert_not_called()
                self.assertEqual(driver.progress.data['inputs'], [])
                self.assertEqual(driver.progress.data['ended'], 'goal')
                self.assertEqual(len(driver.progress.data['audio']['game']), int(required))

    def test_benchmark_runs_past_its_match(self):
        for log, ended in ((EXIT, 'exit'), (b'', 'deadline'), (CRASH, None)):
            with self.subTest(ended):
                driver = self.staged('benchmark')
                driver.feed(LAUNCH + ADMIT + PRESENT)
                self.assertEqual([driver.match(picture(1)), driver.match(picture(2))], ['first_frame', 'benchmark'])
                self.assertFalse(driver.finished(time.monotonic()))
                if ended is None:
                    with self.assertRaisesRegex(RuntimeError, 'c0000005'):
                        driver.feed(log)
                    continue
                driver.feed(log)
                self.assertTrue(driver.finished(time.monotonic() if log else driver.deadline))
                self.assertEqual(driver.progress.data['ended'], ended)

    def test_benchmark_exit_before_match_fails(self):
        driver = self.staged('benchmark')
        driver.feed(LAUNCH + ADMIT + PRESENT)
        self.assertEqual(driver.match(picture(1)), 'first_frame')
        with self.assertRaisesRegex(RuntimeError, 'before the visual goal'):
            driver.feed(EXIT)

    def test_deadline_before_goal_fails(self):
        for driver, log, message in ((self.driver(), LAUNCH, 'without CRYSIS_REFERENCE'),
                                     (self.staged('menu'), LAUNCH + PRESENT, 'correlated'),
                                     (self.staged('benchmark'), LAUNCH + ADMIT + PRESENT, 'stage first_frame')):
            driver.feed(log)
            with self.subTest(message), self.assertRaisesRegex(RuntimeError, message):
                driver.finished(driver.deadline)

    def test_shots_record_image_and_wav_size(self):
        driver = self.driver()
        driver.sample = driver.stamp()
        driver.shoot(picture(1), 'launch')
        (self.work / 'movie.wav').write_bytes(bytes(144))
        driver.sample = driver.stamp()
        driver.shoot(picture(2), None, 'first_frame')
        data = json.loads((self.work / 'progress.json').read_text())
        self.assertEqual([shot['wav_bytes'] for shot in data['shots']], [None, 144])
        self.assertEqual([(m['stage'], m['wav_bytes']) for m in data['visual_matches']], [('first_frame', 144)])
        with Image.open(data['visual_matches'][0]['file']) as image:
            self.assertEqual(image.tobytes(), picture(2).tobytes())

    def finish(self, value, status):
        """The saved report of a run that ended with this status and CRYSIS_NT_METRICS value."""
        progress = guest.Progress(self.work / 'progress.json')
        progress.data['presentation']['root'] = 7
        with mock.patch.dict(os.environ, {'CRYSIS_NT_METRICS': value}):
            progress.finish(status, None if status == 'passed' else 'reason')
        data = json.loads(progress.path.read_text())
        self.assertEqual((data['status'], data['error']), (status, None if status == 'passed' else 'reason'))
        return data

    def test_metrics_are_reported_for_either_outcome(self):
        header = b'pid=40 id=3 root=7 end=1 presents=2 '
        (self.work / 'serial.log').write_bytes(
            LAUNCH + b'[NT-METRIC] app ' + header + b'nt=4 gui=0 submit=2 readback=0 bell=0 park=0 other=0\r\n'
            b'[NT-METRIC] gpu ' + header + b'queued=2 waits=0 wait_us=0\r\n'
            b'[NT-METRIC] exec ' + header + b'probe=0 reload=0 control=0 render=9 tcp=0 resource=0 other=0\r\n')
        for status in ('passed', 'failed'):
            with self.subTest(status):
                metrics = self.finish('1', status)['nt_metrics']
                self.assertEqual((metrics['status'], metrics['partial']), ('attributed', False))
                self.assertEqual(metrics['game']['per_present']['trap_total'], 3)
                for value in ('', '0', 'yes'):
                    self.assertNotIn('nt_metrics', self.finish(value, status))

    def test_metrics_without_a_usable_game(self):
        def snapshot(header):
            return (b'[NT-METRIC] app %s nt=4 gui=0 submit=2 readback=0 bell=0 park=0 other=0\r\n'
                    b'[NT-METRIC] gpu %s queued=2 waits=0 wait_us=0\r\n'
                    b'[NT-METRIC] exec %s probe=0 reload=0 control=0 render=9 tcp=0 resource=0 other=0\r\n'
                    % (header, header, header))

        idle = snapshot(b'pid=40 id=3 root=0 end=1 presents=0')
        final = snapshot(b'pid=40 id=3 root=7 end=1 presents=2')
        for log, status, partial, root in ((idle, 'no_match', False, 0), (final * 2, 'reused_identity', True, 7)):
            with self.subTest(status):
                (self.work / 'serial.log').write_bytes(log)
                metrics = self.finish('1', 'passed')['nt_metrics']
                self.assertEqual((metrics['status'], metrics['partial'], metrics['game']), (status, partial, None))
                self.assertEqual([app['root'] for app in metrics['apps']], [root])

    def test_metrics_never_change_the_outcome(self):
        for status in ('passed', 'failed'):  # There is no serial.log.
            self.assertEqual(self.finish('1', status)['nt_metrics']['status'], 'unavailable')
        (self.work / 'serial.log').write_bytes(b'\xff[NT-METRIC] app pid=')
        self.assertEqual(self.finish('1', 'passed')['nt_metrics']['issues'], {'malformed': 1})

    def test_failed_metrics_save_keeps_the_saved_outcome(self):
        (self.work / 'serial.log').write_bytes(b'')
        write_text, replace = Path.write_text, os.replace

        def partial_write(path, text):
            write_text(path, text[:10])
            raise OSError('disk full')

        failures = (
            ('write', mock.patch.object(Path, 'write_text', autospec=True), write_text, partial_write),
            ('replace', mock.patch.object(guest.os, 'replace'), replace, OSError('disk full')))
        for name, patch, real, failure in failures:
            for status in ('passed', 'failed'):
                with self.subTest(name, status=status):
                    calls = []

                    def second_fails(*args):
                        calls.append(args)
                        if len(calls) == 1:
                            return real(*args)
                        if isinstance(failure, OSError):
                            raise failure
                        return failure(*args)

                    stderr = io.StringIO()
                    with patch as patched, redirect_stderr(stderr):
                        patched.side_effect = second_fails
                        data = self.finish('1', status)  # Also checks the saved status and error.
                    self.assertEqual(len(calls), 2)
                    self.assertNotIn('nt_metrics', data)
                    self.assertIn('warning: nt_metrics not saved', stderr.getvalue())
                    self.assertIn('OSError: disk full', stderr.getvalue())

    def run_logged(self, driver, log, later=(), value='1', left=100):
        """Run driver on a fake clock; each sleep appends the next later bytes to serial.log.

        collect() reads log at once, with left seconds of observation remaining.
        Return the error, if any, and the sleeps.
        """
        path = self.work / 'serial.log'
        path.write_bytes(log)
        later, sleeps, start = iter(later), [], time.monotonic()
        driver.observe_until = start + left

        def sleep(seconds):
            sleeps.append(seconds)
            with path.open('ab') as output:
                output.write(next(later, b''))

        clock = mock.Mock(monotonic=lambda: start + sum(sleeps), sleep=sleep)
        with path.open('rb') as serial:
            def collect():
                driver.feed(serial.read())
                self.assertTrue(driver.finished(clock.monotonic()))

            with mock.patch.dict(os.environ, {'CRYSIS_NT_METRICS': value}), \
                    mock.patch.object(guest, 'time', clock), \
                    mock.patch.multiple(driver, serial=serial, collect=collect, grab=mock.Mock(side_effect=OSError)):
                try:
                    driver.run()
                except RuntimeError as exc:
                    return str(exc), sleeps
        return None, sleeps

    def test_final_metrics_split_after_exit_are_awaited(self):
        rest = EXEC[EXEC_CUT:]
        self.assertTrue(EXEC[:EXEC_CUT].endswith(b'render=443 t'))
        self.assertEqual(rest, b'cp=0 resource=0 other=4600\r\n')
        lf = EXEC.replace(b'\r', b'')
        for name, log, later, count in (
                ('split', EXEC[:EXEC_CUT], [rest], 1),
                ('split before newline', EXEC[:EXEC_CUT], [rest[:-2], b'\r', b'\n'], 3),
                ('late', b'', [b'', EXEC], 2),
                ('late LF', b'', [lf], 1),
                ('already read', EXEC, [], 0),
                ('evidence is not parsed again', b'', [b'KERNEL PANIC\r\n' + CRASH, EXEC], 2)):
            with self.subTest(name, outcome='passed'):
                driver = self.matched('menu')
                error, sleeps = self.run_logged(driver, EXIT + log, later)
                self.assertEqual((error, len(sleeps)), (None, count))
                self.assertEqual(driver.progress.data['ended'], 'exit')
                self.assertEqual(driver.progress.data['process']['status'], '00000000')
            with self.subTest(name, outcome='failed'):
                driver = self.driver()
                error, sleeps = self.run_logged(driver, LAUNCH + ADMIT + EXIT + log, later)
                self.assertRegex(error, 'before the visual goal')
                self.assertEqual(len(sleeps), count)
                self.assertEqual(driver.progress.data['process']['status'], '00000000')

    def test_final_metrics_lookback_is_bounded(self):
        noise = b'x' * 99 + b'\n'
        blocks = guest.METRICS_LOOKBACK // len(noise)
        for log, found in ((noise * 2 * blocks + EXIT + EXEC, True),
                           (EXIT + EXEC + noise * 2 * blocks, False),
                           # The window starts inside a line, just where a record seems to begin.
                           (EXIT + b'x' * guest.METRICS_LOOKBACK + EXEC
                            + b'x' * (guest.METRICS_LOOKBACK - len(EXEC)), False)):
            error, sleeps = self.run_logged(self.matched('menu'), log)
            self.assertIsNone(error)
            self.assertEqual(not sleeps, found)

    def test_final_metrics_wait_is_bounded(self):
        for name, log in (('nothing', b''), ('unfinished', EXEC[:-1]),
                          ('wrong root', EXEC.replace(b'root=7', b'root=70')),
                          ('not final', EXEC.replace(b'end=1', b'end=0')),
                          ('embedded', b'x' + EXEC), ('malformed', EXEC.replace(b'render=443', b'render=')),
                          ('other kind', b'[NT-METRIC] gpu pid=40 id=3 root=7 end=1 presents=2 '
                                         b'queued=2 waits=0 wait_us=0\r\n')):
            for left, bound in ((100, guest.METRICS_WAIT), (.1, .1), (-1, 0)):
                with self.subTest(name, left=left):
                    error, sleeps = self.run_logged(self.matched('menu'), EXIT + log, left=left)
                    self.assertIsNone(error)
                    self.assertAlmostEqual(sum(sleeps), bound)
                    self.assertLessEqual(len(sleeps), 30)

    def test_final_metrics_are_awaited_only_after_a_game_exit_if_enabled(self):
        cut = EXEC[:EXEC_CUT]
        for value in ('', '0', 'yes'):
            with self.subTest(value):
                self.assertEqual(self.run_logged(self.matched('menu'), EXIT + cut, value=value), (None, []))
                error, sleeps = self.run_logged(self.driver(), LAUNCH + ADMIT + EXIT + cut, value=value)
                self.assertRegex(error, 'before the visual goal')
                self.assertEqual(sleeps, [])
        driver = self.matched('menu')
        self.assertEqual(self.run_logged(driver, cut), (None, []))  # no exit
        self.assertEqual(driver.progress.data['ended'], 'goal')
        error, sleeps = self.run_logged(self.driver(), LAUNCH + EXIT + cut)  # no admitted root
        self.assertRegex(error, 'before the visual goal')
        self.assertEqual(sleeps, [])

    def test_final_metrics_read_errors_are_ignored(self):
        driver = self.matched('menu')
        driver.feed(EXIT)
        for name in ('tell', 'seek', 'read'):
            serial = mock.Mock(**{'tell.return_value': 0, 'read.return_value': EXEC, f'{name}.side_effect': OSError})
            with self.subTest(name), mock.patch.dict(os.environ, {'CRYSIS_NT_METRICS': '1'}), \
                    mock.patch.multiple(driver, serial=serial, collect=mock.Mock()):
                driver.run()
                getattr(serial, name).assert_called_once()

    def test_cli_reports_errors_and_requires_fresh_workdir(self):
        command = [sys.executable, '-IB', guest.__file__, str(self.work), '5', 'unused-qemu']
        for message in ('CRYSIS_MODE must be', 'not fresh'):
            result = subprocess.run(command, env={**os.environ, 'CRYSIS_MODE': 'credits'},
                                    capture_output=True, text=True, timeout=60)
            self.assertEqual(result.returncode, 1)
            self.assertIn(message, result.stderr)
        self.assertEqual(json.loads((self.work / 'progress.json').read_text())['status'], 'failed')

    def test_cli_rejects_invalid_audio_requirement(self):
        result = subprocess.run([sys.executable, '-IB', guest.__file__, str(self.work), '5', 'unused-qemu'],
                                env={**os.environ, 'CRYSIS_MODE': 'menu', 'CRYSIS_REQUIRE_AUDIO': 'yes'},
                                capture_output=True, text=True, timeout=60)
        self.assertEqual(result.returncode, 1)
        self.assertIn('CRYSIS_REQUIRE_AUDIO must be', result.stderr)


if __name__ == '__main__':
    unittest.main()
