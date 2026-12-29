"""Argument, timedemo and audio evidence tests; needs neither pefile nor a game install."""
import contextlib
import io
import json
import os
from pathlib import Path
import struct
import sys
import tempfile
import unittest
from unittest import mock
import wave

sys.path.insert(0, str(Path(__file__).resolve().parent))
import crysis  # noqa: E402
from crysis import audio_status, inspect_audio, parse_args, parse_timedemo, valid_excerpt  # noqa: E402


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


PASSED = {'status': 'passed', 'findings': [], 'private_dlls': ['/a.dll', '/b.dll'], 'manifest': None,
          'expected_from_system': ['kernel32.dll'], 'absent_likely_runtime_dlls': []}
BLOCKED = {**PASSED, 'status': 'blocked', 'absent_likely_runtime_dlls': ['crygame.dll'], 'findings': [
    {'kind': 'ungranted-module', 'module': 'dbghelp.dll', 'required_by': ['crysis.exe needs dbghelp.dll!X']}]}


class ExecuteCase(unittest.TestCase):
    """execute() with a stand-in for the install and for every tool it runs."""
    def execute(self, *extra, mode='benchmark', sound=False, visual='passed', runs=(0, 1, 2, 3),
                preflight=PASSED):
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
                    'visual_matches': [{'stage': mode}], 'audio': {'game': game}}))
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
