"""Argument, timedemo and audio evidence tests; needs neither pefile nor a game install."""
import contextlib
import io
import json
import os
from pathlib import Path
import shutil
import struct
import subprocess
import sys
import tempfile
import unittest
from unittest import mock
import wave

sys.path.insert(0, str(Path(__file__).resolve().parent))
import crysis  # noqa: E402
from crysis import (audio_status, inspect_audio, nt_metrics, parse_args, parse_timedemo,  # noqa: E402
                    valid_excerpt)


class GpuWorkerTest(unittest.TestCase):
    ARGV = ['/game', '--cache', '/cache', '--efi', '/os.efi', '--work', '/work', '--mode', 'menu']

    def parse(self, environment, *extra):
        with mock.patch.dict(os.environ, {'WIN_GPU_WORKER': environment}):
            return parse_args([*self.ARGV, *extra]).gpu_worker

    def test_required(self):
        errors = io.StringIO()
        with contextlib.redirect_stderr(errors), self.assertRaises(SystemExit) as caught:
            self.parse('')
        self.assertEqual(caught.exception.code, 2)
        self.assertIn('--gpu-worker', errors.getvalue().splitlines()[-1])

    def test_sources(self):
        self.assertEqual(self.parse('/env.elf'), Path('/env.elf'))
        self.assertEqual(self.parse('env.elf'), Path.cwd() / 'env.elf')
        self.assertEqual(self.parse('/env.elf', '--gpu-worker', '/flag.elf'), Path('/flag.elf'))
        self.assertEqual(self.parse('', '--gpu-worker', '/flag.elf'), Path('/flag.elf'))


def block(run, seconds='52.13', fps='38.37'):
    return (f'!TimeDemo Run {run} Finished.\r\n'
            f'    Play Time: {seconds}s, Average FPS: {fps}\r\n').encode()


def log(*runs):
    return b''.join(map(block, runs))


class TimedemoTest(unittest.TestCase):
    def reject(self, data, reason):
        with self.assertRaisesRegex(ValueError, reason):
            parse_timedemo(data)

    def test_complete(self):
        data = b'Loading \xff\r\n' + block(0) + b'    Min FPS: 1.00 at frame 2\r\n' + log(1, 2) + block(3, '50', '40.5')
        runs = parse_timedemo(data)
        self.assertEqual([run['run'] for run in runs], [0, 1, 2, 3])
        self.assertEqual(runs[0], {'run': 0, 'play_time_seconds': 52.13, 'average_fps': 38.37})
        self.assertEqual(runs[3], {'run': 3, 'play_time_seconds': 50.0, 'average_fps': 40.5})

    def test_run_sequence(self):
        for runs in ((), (0, 1, 2), (0, 1, 3), (1, 2, 3, 4), (0, 1, 1, 2, 3), (0, 2, 1, 3),
                     (0, 1, 2, 3, 3), (0, 1, 2, 3, 4)):
            with self.subTest(runs=runs):
                self.reject(b'start\r\n' + log(*runs), 'expected timedemo runs')

    def test_truncated(self):
        data = log(0, 1, 2, 3)
        for end in range(len(data)):
            with self.subTest(end=end), self.assertRaises(ValueError):
                parse_timedemo(data[:end])

    def test_invalid_scores(self):
        for value in ('nan', 'inf', '-1.0', '0.00', '1e3', '1.', '9' * 400):
            with self.subTest(value=value):
                self.reject(log(0, 1, 2) + block(3, fps=value), 'invalid score')
                self.reject(log(0, 1, 2) + block(3, seconds=value), 'invalid score')

    def test_malformed_blocks(self):
        self.reject(log(0, 1, 2) + block(3).replace(b'\r\n', b'\r\nother\r\n', 1), 'no complete score')
        self.reject(log(0, 1, 2, 3) + b'Play Time: 1.0s, Average FPS: 9.0\r\n', 'without a finished run')
        self.reject(log(0, 1, 2, 3) + block(4)[1:], 'malformed')


PCM = bytes(range(1, 129))  # 32 distinct stereo frames


def square(left, right, start, amplitude=12000):
    """32 frames of a stereo square wave with these half periods, from frame start."""
    return b''.join(struct.pack('<2h', *(-amplitude if n // half & 1 else amplitude for half in (left, right)))
                    for n in range(start, start + 32))


class ExcerptTest(unittest.TestCase):
    def test_repeated_frames(self):
        # The first three end on the second transition of the faster channel.
        for left, right, start in ((64, 24, 17), (96, 30, 29), (20, 48, 9), (4, 4, 0)):
            with self.subTest(left=left, right=right):
                self.assertTrue(valid_excerpt(square(left, right, start)))
        self.assertTrue(valid_excerpt(PCM))
        self.assertTrue(valid_excerpt(square(4, 4, 0, 256)))

    def test_rejected(self):
        for name, pcm in (('silence', bytes(128)), ('DC', struct.pack('<2h', 12000, -12000) * 32),
                          ('single step', square(40, 80, 20)), ('subthreshold', square(4, 4, 0, 255)),
                          ('change at the first frame', square(96, 30, 30)),
                          ('clipped', square(4, 4, 0, 0x7f00)), ('short', PCM[:-4])):
            with self.subTest(name):
                self.assertFalse(valid_excerpt(pcm))


class AudioTest(unittest.TestCase):
    def setUp(self):
        temp = tempfile.TemporaryDirectory()
        self.addCleanup(temp.cleanup)
        self.path = Path(temp.name) / 'movie.wav'

    def write(self, data, rate=48000, width=2, channels=2):
        with wave.open(str(self.path), 'wb') as output:
            output.setframerate(rate)
            output.setsampwidth(width)
            output.setnchannels(channels)
            output.writeframes(data)

    def test_first_nonzero_sample(self):
        # One right-channel sample, beyond the first read, with a zero low byte.
        self.write(bytes(4 * 96000) + b'\0\0\0\1' + bytes(4 * 47999))
        self.assertEqual(inspect_audio(self.path),
                         {'duration_seconds': 3.0, 'nonzero': True, 'first_nonzero_seconds': 2.0})

    def test_silence(self):
        self.write(bytes(4 * 48000))
        self.assertEqual(inspect_audio(self.path),
                         {'duration_seconds': 1.0, 'nonzero': False, 'first_nonzero_seconds': None})

    def test_wrong_format(self):
        for layout in ({'rate': 44100}, {'width': 1}, {'channels': 1}):
            with self.subTest(layout=layout):
                self.write(b'\1' * 400, **layout)
                with self.assertRaisesRegex(ValueError, 'expected 48000'):
                    inspect_audio(self.path)

    def test_empty_or_truncated(self):
        self.write(b'')
        with self.assertRaises(ValueError):
            inspect_audio(self.path)
        self.write(b'\1' * 4000)
        data = self.path.read_bytes()
        for size in (0, 20, len(data) - 2000, len(data) - 1):
            with self.subTest(size=size):
                self.path.write_bytes(data[:size])
                with self.assertRaises(ValueError):
                    inspect_audio(self.path)

    def status(self, pcm, pid=123, **report):
        """audio_status after pid completed the excerpt pcm, where 123 was launched."""
        entry = {'claim': 2, 'pid': pid, 'seq': 1, 'bytes': 4096, 'pcm': pcm.hex()}
        report = {'process': {'state': 'launched', 'pid': 123}, 'audio': {'game': [entry]}, **report}
        self.path.with_name('progress.json').write_text(json.dumps(report))
        return audio_status(self.path.parent)

    def test_attributed_pcm_is_found(self):
        # Any number of silent frames may precede it, and it may straddle two reads.
        for lead in (0, 1, 777, (1 << 16) - 31, (1 << 16) - 1, 1 << 16, 3 * (1 << 16) - 5):
            with self.subTest(lead=lead):
                self.write(bytes(4 * lead) + PCM + bytes(400))
                status = self.status(PCM)
                self.assertEqual((status['status'], status['error']), ('passed', None))
                self.assertEqual(status['match'], {'claim': 2, 'pid': 123, 'seq': 1, 'wav_seconds': lead / 48000})

    def test_any_completed_excerpt_suffices(self):
        self.write(bytes(400) + PCM)
        game = [{'claim': 1, 'pid': 123, 'seq': seq, 'pcm': pcm.hex()}
                for seq, pcm in ((1, square(64, 24, 17)), (49, PCM))]
        status = self.status(PCM, audio={'game': game})
        self.assertEqual((status['status'], status['match']['seq']), ('passed', 49))

    def test_unrelated_output_fails(self):
        for name, data in (('other sound', PCM[::-1]), ('one bit differs', PCM[:-1] + bytes([PCM[-1] ^ 1])),
                           ('cut short', PCM[:-4]), ('gap inside', PCM[:64] + bytes(4) + PCM[64:]),
                           ('silence', bytes(4096)), ('off the frame grid', b'\1\1' + PCM + b'\1\1')):
            with self.subTest(name):
                self.write(bytes(400) + data)
                status = self.status(PCM)
                self.assertEqual(status['status'], 'failed')
                self.assertIn('does not contain', status['error'])

    def test_sound_without_attribution_fails(self):
        self.write(PCM)
        for status in (self.status(PCM, pid=124), self.status(PCM, audio={'game': []}),
                       self.status(PCM, process={'state': 'not-observed'})):
            self.assertEqual((status['status'], status['nonzero']), ('failed', True))
            self.assertIn('no completed', status['error'])
        for status in (self.status(b''), self.status(bytes(128)), self.status(PCM, audio={})):
            self.assertEqual(status['status'], 'failed')
        self.path.unlink()
        self.assertEqual(self.status(PCM)['status'], 'failed')


def triplet(presents, scale=1, pid=40, app=3, root=7, end=0, newline='\r\n', engine=None):
    """The three lines of one snapshot, whose counters all grow with scale.

    engine is the exec line's engine-wide present count, by default the app's own.
    """
    header = f'pid={pid} id={app} root={root} end={end} presents='
    shown = {'exec': presents if engine is None else engine}
    return [f'[NT-METRIC] {kind} {header}{shown.get(kind, presents)} {counts}{newline}'.encode() for kind, counts in (
        ('app', f'nt={60 * scale} gui={30 * scale} submit={12 * scale} readback=0 bell=6 park=0 other=12'),
        ('gpu', f'queued={12 * scale} waits={6 * scale} wait_us={600 * scale}'),
        ('exec', f'probe=1 reload=2 control=3 render={100 * scale} tcp=0 resource=4 other=5'))]


class MetricsTest(unittest.TestCase):
    def check(self, lines, status, issues=(), root=7, partial=True):
        report = nt_metrics(lines, root)
        self.assertEqual((report['status'], set(report['issues']), report['partial']),
                         (status, set(issues), partial))
        self.assertEqual(report['game'] is not None, status == 'attributed')
        json.dumps(report, allow_nan=False)
        return report

    def test_last_snapshot_is_reported_not_a_sum(self):
        lines = [*triplet(0, root=0), b'other output\n', *triplet(1), *triplet(60, 2, newline='\n'),
                 *triplet(60, 5, end=1)]
        report = self.check(lines, 'attributed', partial=False)
        game = report['game']
        self.assertEqual([game[name] for name in ('pid', 'id', 'root', 'end', 'presents', 'samples')],
                         [40, 3, 7, 1, 60, 4])
        self.assertEqual(game['traps'], {'nt': 300, 'gui': 150, 'submit': 60, 'readback': 0, 'bell': 6,
                                         'park': 0, 'other': 12})
        self.assertEqual(game['trap_total'], 528)
        self.assertEqual(game['gpu'], {'queued': 60, 'waits': 30, 'wait_us': 3000})
        self.assertEqual((game['per_present']['trap_total'], game['per_present']['traps']['nt']), (8.8, 5))
        self.assertEqual(game['per_present']['gpu'], {'queued': 1, 'waits': .5, 'wait_us': 50})
        self.assertNotIn('exec', game)
        engine, = report['engine_exec']['engines']
        self.assertEqual((engine['pid'], engine['total'], engine['counts']['render']), (40, 515, 500))
        self.assertIn('not attributed', report['engine_exec']['note'])

    def test_unattributable(self):
        self.check([], 'no_metrics', partial=False)
        self.check([b'[NT-GPU] presented\n'], 'no_metrics', partial=False)
        for root in (None, 0, -7, True, '7'):
            for lines in (triplet(1, end=1), triplet(0, root=0, end=1)):
                self.check(lines, 'no_root', root=root, partial=False)
        self.check(triplet(1, end=1), 'no_match', root=8, partial=False)

    def test_app_without_a_present_is_kept_raw(self):
        # The exec line counts the engine's presents, so another app's may show there.
        for engine in (0, 60):
            with self.subTest(engine=engine):
                idle = triplet(0, app=4, root=0, end=1, engine=engine)
                app, = self.check(idle, 'no_match', partial=False)['apps']
                self.assertEqual([app[name] for name in ('id', 'root', 'end', 'presents', 'samples')], [4, 0, 1, 0, 1])
                self.assertEqual(app['app']['nt'], 60)
                report = self.check(idle + triplet(1, end=1, engine=engine + 1), 'attributed', partial=False)
                self.assertEqual((report['game']['id'], len(report['apps'])), (3, 2))

    def test_exec_presents_are_engine_wide(self):
        report = self.check(triplet(60, 5, end=1, engine=100), 'attributed', partial=False)
        engine, = report['engine_exec']['engines']
        self.assertEqual((engine['presents'], engine['total']), (100, 515))
        self.assertNotIn('presents', engine['counts'])
        self.assertEqual(engine['per_present'], {'total': 5.15, 'counts': {
            'probe': .01, 'reload': .02, 'control': .03, 'render': 5, 'tcp': 0, 'resource': .04, 'other': .05}})
        self.assertEqual((report['game']['presents'], report['game']['per_present']['trap_total']), (60, 8.8))
        self.check(triplet(60, end=1, engine=59), 'no_metrics', ['incomplete'])

    def test_engine_without_a_present_has_no_ratio(self):
        report = self.check(triplet(0, root=0, end=1), 'no_match', partial=False)
        engine, = report['engine_exec']['engines']
        self.assertEqual((engine['presents'], engine['total'], engine['per_present']), (0, 115, None))

    def test_engine_presents_never_decrease(self):
        # Only the engine's presents go back: the app's own and every trap count do not.
        report = self.check(triplet(1, engine=100) + triplet(2, 2, end=1, engine=99), 'attributed', ['decreasing'])
        engine, = report['engine_exec']['engines']
        self.assertEqual((engine['presents'], engine['counts']['render']), (100, 100))
        self.assertEqual((report['game']['presents'], report['game']['samples']), (1, 1))
        # Another app of the same engine is held to it, another engine is not.
        other = triplet(1, app=4, root=8, end=1, engine=99)
        self.check(triplet(1, end=1, engine=100) + other, 'attributed', ['decreasing'])
        other = triplet(1, pid=41, root=8, end=1, engine=99)
        report = self.check(triplet(1, end=1, engine=100) + other, 'attributed', partial=False)
        self.assertEqual([engine['presents'] for engine in report['engine_exec']['engines']], [100, 99])

    def test_root_exactly_when_presented(self):
        self.check(triplet(0, end=1), 'no_metrics', ['malformed'])
        self.check(triplet(1, root=0, end=1), 'no_metrics', ['malformed', 'incomplete'])
        report = self.check(triplet(1) + triplet(0, 2, end=1), 'attributed', ['malformed'])
        self.assertEqual(report['game']['presents'], 1)

    def test_second_app_on_the_root_is_ambiguous(self):
        for other in ({'app': 4}, {'pid': 41}):
            with self.subTest(other):
                report = self.check(triplet(1, end=1) + triplet(1, end=1, **other), 'ambiguous_root', partial=False)
                self.assertEqual(len(report['apps']), 2)
                self.check(triplet(1, end=1) + triplet(1, **other)[:1], 'ambiguous_root', ['incomplete'])
                # On another root it is no obstacle, and may still be running.
                self.check(triplet(1, end=1) + triplet(1, root=8, **other), 'attributed', partial=False)

    def test_interleaved_apps(self):
        pairs = zip(triplet(1, end=1), triplet(1, app=4, root=8, end=1))
        self.check([line for pair in pairs for line in pair], 'attributed', partial=False)

    def test_bad_snapshot_keeps_the_earlier_one(self):
        app, gpu, execs = triplet(60, 2)
        other_gpu = triplet(61, 2)[1]
        for name, lines, issues in (
                ('interrupted', [], []),
                ('missing gpu', [app, execs], ['incomplete']),
                ('missing app', [gpu, execs], ['incomplete']),
                ('missing exec', [app, gpu], ['incomplete']),
                ('wrong order', [gpu, app, execs], ['incomplete']),
                ('restarted', [app, app, gpu], ['incomplete']),
                ('header mismatch', [app, other_gpu, execs], ['incomplete']),
                ('truncated', [app, gpu, execs[:-2]], ['malformed', 'incomplete']),
                ('cut and joined', [app, gpu[:30] + execs], ['malformed', 'incomplete']),
                ('decreasing', triplet(60, 0), ['decreasing']),
                ('decreasing presents', triplet(1, 2), ['decreasing']),
                ('root changed', triplet(60, 2, root=8), ['root_changed']),
                ('root lost', triplet(0, 2, root=0), ['root_changed'])):
            with self.subTest(name):
                game = self.check(triplet(2) + lines, 'attributed', issues)['game']
                self.assertEqual((game['presents'], game['traps']['nt'], game['samples']), (2, 60, 1))

    def test_malformed_values(self):
        app, gpu, execs = triplet(1)
        for old, new in ((b'nt=60', b'nt=-1'), (b'nt=60', b'nt=060'), (b'nt=60', b'nt=0x3c'), (b'nt=60', b'nt='),
                         (b'nt=60', b'nt=%d' % (1 << 63)), (b'nt=60', b'nt=' + b'9' * 5000),
                         (b'pid=40', b'pid=0'), (b' id=3', b' id=0'), (b'root=7', b'root=0'),
                         (b'presents=1', b'presents=0'),
                         (b' gui', b'  gui'), (b'end=0', b'end=2'), (b'park=0 ', b''), (b'\r\n', b' x=1\r\n'),
                         (b'[NT', b'x [NT')):
            with self.subTest(new[:12]):
                self.check([app.replace(old, new), gpu, execs], 'no_metrics', ['malformed', 'incomplete'])

    def test_largest_counter(self):
        app, gpu, execs = triplet(1, end=1)
        largest = (1 << 63) - 1
        report = self.check([app.replace(b'nt=60', b'nt=%d' % largest), gpu, execs], 'attributed', partial=False)
        self.assertEqual(report['game']['traps']['nt'], largest)

    def test_identity_reused_after_end_is_not_attributed(self):
        final = triplet(1, end=1)
        for name, lines, issues in (
                ('repeated', final + final, ['after_end']),
                ('running again', final + triplet(60, 2), ['after_end']),
                ('not presented yet', final + triplet(0, 2, root=0), ['after_end']),
                ('on another root', final + triplet(60, 2, root=8), ['after_end']),
                ('first on another root', triplet(1, root=8, end=1) + triplet(60, 2), ['after_end']),
                ('only an app line', final + final[:1], ['incomplete']),
                ('only an exec line', final + final[2:], ['incomplete'])):
            with self.subTest(name):
                app, = self.check(lines, 'reused_identity', issues)['apps']
                self.assertEqual((app['presents'], app['end'], app['samples']), (1, 1, 1))
        with self.subTest('incomplete end'):
            self.check(final[:1] + triplet(60, 2, end=1), 'reused_identity', ['incomplete'])
        with self.subTest('damaged end is no reuse'):
            self.check(triplet(1) + final[1:], 'attributed', ['incomplete'])
        with self.subTest('unrelated app'):
            other = triplet(1, app=4, root=8, end=1)
            self.check(final + other + other, 'attributed', ['after_end'])

    def test_exec_counts_belong_to_the_engine(self):
        report = self.check(triplet(1, end=1) + triplet(1, 3, app=4, root=8, end=1), 'attributed', partial=False)
        engine, = report['engine_exec']['engines']
        self.assertEqual(engine['counts']['render'], 300)
        self.assertEqual(report['game']['traps']['nt'], 60)


PASSED = {'status': 'passed', 'findings': [], 'private_dlls': ['/a.dll', '/b.dll'], 'manifest': None,
          'expected_from_system': ['kernel32.dll'], 'absent_likely_runtime_dlls': []}
BLOCKED = {**PASSED, 'status': 'blocked', 'absent_likely_runtime_dlls': ['crygame.dll'], 'findings': [
    {'kind': 'ungranted-module', 'module': 'dbghelp.dll', 'required_by': ['crysis.exe needs dbghelp.dll!X']}]}


class ExecuteCase(unittest.TestCase):
    """execute() with a stand-in for the install and for every tool it runs."""
    def execute(self, *extra, mode='benchmark', sound=False, visual='passed', runs=(0, 1, 2, 3),
                preflight=PASSED, report=None):
        self.build = None
        temp = tempfile.TemporaryDirectory()
        self.addCleanup(temp.cleanup)
        root = Path(temp.name).resolve()
        work = root / 'work'
        work.mkdir()
        tool = root / 'tool'
        tool.write_bytes(b'x')
        args = parse_args(['/game', '--cache', str(root), '--efi', str(tool), '--gpu-worker', str(tool),
                           '--work', str(work), '--mode', mode, *extra])

        def run(command, log, **settings):
            if log.name == 'build.log':
                self.build = settings
                (work / 'image').mkdir()
                (work / 'image/engine.pages').write_bytes(b'x')
            elif log.name == 'media.log':
                (work / 'game.raw').write_bytes(b'x')
            else:
                self.settings = settings
                vm = work / 'vm'
                vm.mkdir()
                game = [{'claim': 2, 'pid': 123, 'seq': 1, 'bytes': 4096, 'pcm': PCM.hex()}] if sound else []
                (vm / 'progress.json').write_text(json.dumps({
                    'status': visual, 'error': None, 'mode': mode, 'process': {'state': 'exited', 'pid': 123},
                    'visual_matches': [{'stage': mode}], 'audio': {'game': game}, **(report or {})}))
                with wave.open(str(vm / 'movie.wav'), 'wb') as output:
                    output.setframerate(48000)
                    output.setsampwidth(2)
                    output.setnchannels(2)
                    output.writeframes(bytes(400) + (PCM if sound else b'') + bytes(400))
            return 0

        read_profile = mock.Mock(side_effect=[FileNotFoundError(), log(*runs)])
        result, error = {}, None
        with mock.patch.object(crysis, 'run', run), \
                mock.patch.object(crysis, 'static_preflight', return_value=preflight), \
                mock.patch.object(crysis, 'benchmark_reader', return_value=read_profile):
            try:
                crysis.execute(args, mock.Mock(), Path('/game'), Path('/game/Bin64'),
                               Path('/game/Bin64/Crysis.exe'), work, result, lambda: None)
            except RuntimeError as caught:
                error = str(caught)
        return result, error


class PreflightTest(ExecuteCase):
    def test_blocked_gate_stops_before_the_build(self):
        result, error = self.execute(mode='menu', preflight=BLOCKED)
        self.assertEqual(error, '1 static findings: ungranted-module: dbghelp.dll')
        self.assertIsNone(self.build)
        self.assertEqual(result['preflight'], BLOCKED)
        self.assertNotIn('stage', result)
        for name in ('private_dlls', 'expected_from_system', 'absent_likely_runtime_dlls'):
            self.assertEqual(result[name], BLOCKED[name])


class MetricsOptInTest(ExecuteCase):
    REPORT = {'nt_metrics': {'status': 'no_metrics'}}

    def launch(self, value, **options):
        with mock.patch.dict(os.environ, {'CRYSIS_NT_METRICS': value}):
            return self.execute(mode='menu', **options)

    def test_only_exactly_one_opts_in(self):
        for value in ('', '0', '01', 'yes'):
            with self.subTest(value):
                result, error = self.launch(value, report=self.REPORT)
                self.assertIsNone(error)
                self.assertNotIn('CRYSIS_NT_METRICS', self.settings)
                self.assertNotIn('nt_metrics', result)

    def test_forwarded_to_the_vm_only_and_reported(self):
        for visual in ('passed', 'failed'):
            with self.subTest(visual):
                result, error = self.launch('1', visual=visual, report=self.REPORT)
                self.assertEqual(error is None, visual == 'passed')
                self.assertEqual(self.settings['CRYSIS_NT_METRICS'], '1')
                self.assertNotIn('CRYSIS_NT_METRICS', self.build)
                self.assertEqual(result['nt_metrics'], self.REPORT['nt_metrics'])

    def test_missing_report_does_not_fail_the_run(self):
        result, error = self.launch('1')
        self.assertIsNone(error)
        self.assertEqual(result['nt_metrics']['status'], 'unavailable')
        self.assertEqual(crysis.reported_metrics(Path('/nonexistent'))['status'], 'unavailable')


class LauncherTest(unittest.TestCase):
    """crysis_vm.sh in a bare tree, standalone or broker-managed, with a driver that only prints its arguments."""
    def setUp(self):
        temp = tempfile.TemporaryDirectory()
        self.addCleanup(temp.cleanup)
        self.root = root = Path(temp.name).resolve()
        (root / 'scripts').mkdir()
        for name in ('crysis_vm.sh', 'hostfiles.sh'):
            shutil.copy(crysis.SCRIPTS / name, root / 'scripts')
        (root / 'dummy').write_bytes(b'x')
        (root / 'driver.py').write_text('import json, sys\nprint(json.dumps(sys.argv[1:]))\n')

    def start(self, name, **extra):
        # Only PATH is inherited: no build service, disk or GPU worker unless a test passes its settings in extra.
        root = self.root
        env = {'PATH': os.environ.get('PATH', os.defpath), 'HOME': str(root), 'WORKDIR': str(root / name),
               'GL': '0', 'QEMU_BIN': '/bin/true', 'CRYSIS_DRIVER': str(root / 'driver.py'),
               **dict.fromkeys(('OVMF_CODE', 'OVMF_VARS', 'OS_EFI', 'ENGINE_PAGES'), str(root / 'dummy')), **extra}
        return subprocess.run(['bash', str(root / 'scripts/crysis_vm.sh')], env=env, cwd=root,
                              stdin=subprocess.DEVNULL, capture_output=True, text=True, timeout=60)

    def refused(self, obstacle):
        """The real helper and `b vm hold`, copied into the tree, with slots and store of their own."""
        shutil.copy(crysis.SCRIPTS / 'engine_windows_vm.sh', self.root / 'scripts')
        (self.root / 'tools/build').mkdir(parents=True)
        shutil.copy(crysis.SCRIPTS.parent / 'tools/build/b', self.root / 'tools/build')
        result = self.start('refused', B_STORE=str(self.root / 'store'), B_VM_DIR=str(obstacle.parent),
                            B_BUILD_SLOT_DIR=str(self.root / 'build'), B_VM_SLOTS='2', B_VM_PRIO='1')
        self.assertNotEqual(result.returncode, 0, result.stderr)
        self.assertEqual(result.stdout, '')    # the driver always prints its arguments
        # b reports the obstacle but exits 0; the helper turns that into a refusal.
        self.assertIn(str(obstacle), result.stderr)
        self.assertIn('running without a slot', result.stderr)
        self.assertIn('did not confirm a VM slot; not starting the driver', result.stderr)

    def test_unavailable_queue_does_not_run_driver(self):
        slots = self.root / 'vm'
        slots.mkdir()
        (slots / 'waiters').write_text('')
        self.refused(slots / 'waiters')

    def test_unavailable_kvm_slot_does_not_run_driver(self):
        slots = self.root / 'vm'
        (slots / 'kvm.0').mkdir(parents=True)
        self.refused(slots / 'kvm.0')

    def test_metrics_argument(self):
        def launch(name, **extra):
            result = self.start(name, **extra)
            self.assertEqual(result.returncode, 0, result.stderr)
            work, *arguments = json.loads(result.stdout)
            self.assertEqual(work, str(self.root / name))
            return arguments

        default = launch('default')
        self.assertFalse([argument for argument in default if 'nt-metrics' in argument])
        self.assertEqual(launch('zero', CRYSIS_NT_METRICS='0'), default)
        self.assertEqual(launch('one', CRYSIS_NT_METRICS='1'),
                         [*default, '-fw_cfg', 'name=opt/fsc/nt-metrics,string=1'])


class RequireAudioTest(ExecuteCase):
    def test_silent_run_passes_unless_audio_is_required(self):
        for mode in ('menu', 'gameplay', 'benchmark'):
            for extra, required in (((), False), (('--require-audio',), True)):
                with self.subTest(mode=mode, required=required):
                    result, error = self.execute(*extra, mode=mode)
                    self.assertEqual(self.settings['CRYSIS_REQUIRE_AUDIO'], str(int(required)))
                    self.assertEqual(result['visual']['status'], 'passed')
                    self.assertEqual((result['audio']['status'], result['audio']['required']), ('failed', required))
                    self.assertIn('no completed', result['audio']['error'])
                    if required:
                        self.assertRegex(error, '^audio check failed: .*no completed')
                    else:
                        self.assertIsNone(error)

    def test_audible_run_passes_either_way(self):
        for extra in ((), ('--require-audio',)):
            with self.subTest(extra):
                result, error = self.execute(*extra, sound=True)
                self.assertIsNone(error)
                self.assertEqual((result['timedemo']['status'], result['audio']['status']), ('passed', 'passed'))

    def test_sound_does_not_replace_other_goals(self):
        for extra in ((), ('--require-audio',)):
            with self.subTest(extra):
                _, error = self.execute(*extra, sound=True, visual='failed')
                self.assertRegex(error, '^visual check failed')
                _, error = self.execute(*extra, sound=True, runs=(0, 1, 2))
                self.assertRegex(error, '^timedemo check failed')


if __name__ == '__main__':
    unittest.main()
