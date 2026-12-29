"""sxs_probe.py checks. Run with python3 -IB harness/nt-host/engine/test_sxs_probe.py."""
import json
from pathlib import Path
import subprocess
import sys
import tempfile
import unittest

HERE = Path(__file__).resolve().parent
sys.path.insert(0, str(HERE))
import sxs_probe

LOG = '[COMP-LOG] 10: '
EXE = LOG + 'Desktop: C:\\ReactOS\\System32\\sxsprobe.exe '
BOOT = LOG + 'Desktop: Win32 client started'
REQUEST = EXE + 'noninteractive, launching without a console'
ADMIT = LOG + 'Desktop: admitted sxsprobe.exe root 7'
GPU = LOG + 'Desktop: GPU unavailable for sxsprobe.exe root 7'
LAUNCH = EXE + 'launched pid 123'
# Written out, so that a change of the validator's own table shows.
BEGIN, SEVEN = LOG + '[SXS] BEGIN', LOG + '[SXS] 7.0 rejected 14001'
FIVE = LOG + '[SXS] 5.82.2600.2982 SysListView32 comctl32.dll policy=none'
SIX = LOG + '[SXS] 6.0.2600.2982 6.0.2600.2982!SysListView32 comctl32.dll policy=none'
PASS = LOG + '[SXS] PASS'
MARKERS = [BEGIN, SEVEN, FIVE, SIX, PASS]
ABSENT = [BEGIN, SEVEN, LOG + '[SXS] 5.82 missing 14001', LOG + '[SXS] 6.0 missing 14001', LOG + '[SXS] MISSING']
GOOD = [BOOT, REQUEST, ADMIT, GPU, LAUNCH, *MARKERS, EXE + 'exited status 00000000']
MISSING = [BOOT, REQUEST, ADMIT, GPU, LAUNCH, *ABSENT, EXE + 'exited status 00000002']
MODES = ((GOOD, 'positive', '00000000'), (MISSING, 'missing-control', '00000002'))


def on(instance, line):
    return line.replace(LOG, f'[COMP-LOG] {instance}: ')


# Another instance may do anything that does not concern the probe.
NOISE = ['BdsDxe: starting Boot0001', on(11, BOOT), '[COMP-LOG] 11: Desktop: no external program in this instance',
         LOG + 'Mapped comctl32.dll at 0000008010200000', '[NT-PROFILE] provisioned nt:org.rbt.sxsprobe/default', '\xff']


def text(lines, end='\n'):
    return ''.join(line + end for line in lines).encode('latin-1')


def swap(lines, old, new):
    return [new if line == old else line for line in lines]


class Probe(unittest.TestCase):
    def rejects(self, reason, lines, mode='positive'):
        with self.subTest(reason=reason, lines=lines), self.assertRaisesRegex(sxs_probe.Invalid, reason):
            sxs_probe.validate(lines if isinstance(lines, bytes) else text(lines), mode)

    def test_authentic_framing(self):
        for lines, mode, status in MODES:
            noisy = [item for line in lines for item in (*NOISE, line)] + NOISE
            for end in ('\n', '\r\n'):
                facts = sxs_probe.validate(text(noisy, end), mode)
                self.assertEqual((facts['root'], facts['pid'], facts['exit_status']), (7, 123, status))
        sxs_probe.validate(text(line for line in GOOD if line not in (BOOT, GPU)))
        sxs_probe.validate(text(GOOD) + b'unrelated tail')

    def test_launch_race(self):
        rest = [line for line in GOOD if line != LAUNCH]
        for at in range(rest.index(ADMIT) + 1, len(rest)):
            sxs_probe.validate(text([*rest[:at], LAUNCH, *rest[at:]]))
        self.rejects('launch before the admission', [LAUNCH, *rest])
        self.rejects('launch before the admission', [BOOT, REQUEST, LAUNCH, *rest[2:]])
        self.rejects('exit before the launch', [*rest, LAUNCH])

    def test_launch_request(self):
        for lines, mode, _ in MODES:
            rest = [line for line in lines if line != REQUEST]
            self.rejects('admission before the launch request', rest, mode)
            self.rejects('admission before the launch request', [BOOT, ADMIT, REQUEST, *lines[3:]], mode)
            for at in range(lines.index(REQUEST), len(lines) + 1):
                self.rejects('repeated launch request', [*lines[:at + 1], REQUEST, *lines[at + 1:]], mode)
        for line in (REQUEST[:-1], REQUEST + ' ', REQUEST.replace('noninteractive', 'interactive'),
                     REQUEST.replace('System32', 'Temp')):
            self.rejects('malformed', swap(GOOD, REQUEST, line))

    def test_other_instance(self):
        reason = 'another instance'
        for lines, mode, _ in MODES:
            for instance in (0, 1, 11, 12, 123, '010'):
                # Consistent evidence is still another instance's.
                self.rejects(reason, [on(instance, line) for line in lines], mode)
                self.rejects(reason, [on(instance, line) if '[SXS]' in line else line for line in lines], mode)
            for line in lines[1:]:
                self.rejects(reason, swap(lines, line, on(11, line)), mode)
                for at in (0, lines.index(SEVEN), len(lines)):
                    self.rejects(reason, [*lines[:at], on(11, line), *lines[at:]], mode)
        for line in ('[SXS] FAIL 6.0 activate 14001', '[SXS] other', 'Mapped sxsprobe.exe'):
            self.rejects(reason, [*GOOD, '[COMP-LOG] 11: ' + line])

    def test_versions_and_classes(self):
        for old, new in ((FIVE, FIVE.replace('5.82.2600.2982', '5.82.2600.2180')),
                         (FIVE, FIVE.replace('5.82', '6.0')),
                         (FIVE, FIVE.replace('SysListView32', 'SysTreeView32')),
                         (FIVE, FIVE.replace('policy=none', 'policy=5.82.2600.2982')),
                         (SIX, SIX.replace('6.0.2600.2982!', '')),
                         (SIX, SIX.replace('SXS] 6.0.', 'SXS] 7.0.')),
                         (SIX, SIX.replace('comctl32.dll', 'other.dll')),
                         (SEVEN, SEVEN.replace('14001', '2')),
                         (SEVEN, SEVEN.replace('rejected', 'accepted'))):
            self.rejects('unknown probe marker', swap(GOOD, old, new))

    def test_dropped_and_duplicate(self):
        for lines, mode, _ in MODES:
            for at, line in enumerate(lines):
                if line not in (BOOT, GPU):
                    self.rejects('', [*lines[:at], *lines[at + 1:]], mode)
                self.rejects('', [*lines[:at], line, *lines[at:]], mode)
        self.rejects('absent or incomplete', b'')
        self.rejects('absent or incomplete', NOISE)
        self.rejects('no exit', GOOD[:-1])

    def test_reordered_and_mixed(self):
        # Only the launch may trade places, and the GPU line, which precedes it.
        for at in range(GOOD.index(BEGIN), len(GOOD) - 1):
            self.rejects('', [*GOOD[:at], GOOD[at + 1], GOOD[at], *GOOD[at + 2:]])
        self.rejects('before the admission', [BEGIN, *GOOD])
        self.rejects('after the exit', GOOD[1:] + [PASS])
        self.rejects('repeated launch request', GOOD[1:] + MISSING[1:])
        self.rejects('admitted root is 7', swap(GOOD, GPU, GPU.replace('root 7', 'root 8')))
        self.rejects('another program', [*GOOD, LAUNCH.replace('sxsprobe', 'calc')])

    def test_spliced_boot(self):
        self.rejects('started again', GOOD + GOOD)
        self.rejects('started again', [BOOT, *GOOD])
        # The first boot line is as wrong, once there is any probe evidence.
        for lines, mode, _ in MODES:
            rest = lines[1:]
            for at in range(1, len(rest) + 1):
                self.rejects('after probe evidence', [*rest[:at], BOOT, *rest[at:]], mode)
        self.rejects('cut off', text(GOOD[1:]) + BOOT.encode())

    def test_status_and_failures(self):
        for status in ('00000001', '00000002', 'c0000005'):
            self.rejects('needs exit status 00000000', swap(GOOD, GOOD[-1], EXE + 'exited status ' + status))
        self.rejects('needs exit status 00000002', swap(MISSING, MISSING[-1], GOOD[-1]), 'missing-control')
        self.rejects('malformed', swap(GOOD, GOOD[-1], EXE + 'exited status 0'))
        failures = (LOG + '[SXS] FAIL 6.0 activate 14001', LOG + 'Desktop client fault: x', '*** system halted',
                    EXE + 'launch failed: 2 status c0000034', LOG + 'Desktop: launch record failed: 11')
        for failure in failures:
            for at in (0, 7, len(GOOD)):
                self.rejects('guest failure|probe reported a failure', [*GOOD[:at], failure, *GOOD[at:]])

    def test_forged_fragments(self):
        for line in ('[SXS] PASS', 'x' + PASS, PASS[1:], LOG + PASS, LOG + 'x [SXS] PASS', PASS + ' ', PASS + '\r\r',
                     PASS[:-1], LOG + '[SXS', LOG + '[SX', LOG + '[sxs] PASS', LOG + '[SXS]', LOG + 'SXS] PASS',
                     ADMIT[:-2], ADMIT[:-5], ADMIT.replace('root 7', 'root 0'),
                     LAUNCH + 'x', LAUNCH.replace('123', '0'), LAUNCH.replace('System32', 'Temp')):
            for at in (GOOD.index(PASS), len(GOOD) - 1, len(GOOD)):
                self.rejects('', [*GOOD[:at], line, *GOOD[at:]])
        self.rejects('cut off', text(GOOD)[:-1])
        for tail in (PASS, PASS[:-6], LOG + '[SX', LAUNCH[:-20]):
            self.rejects('cut off', text(GOOD) + tail.encode())

    def test_modes_are_distinct(self):
        self.rejects('this is missing-control evidence', MISSING)
        self.rejects('this is positive evidence', GOOD, 'missing-control')

    def run_cli(self, data, *flags):
        with tempfile.TemporaryDirectory() as directory:
            path = Path(directory, 'serial.log')
            if data is not None:
                path.write_bytes(data)
            result = subprocess.run([sys.executable, '-IB', str(HERE / 'sxs_probe.py'), *flags, str(path)],
                                    capture_output=True, text=True)
        self.assertEqual(result.stderr, '')
        return result.returncode, json.loads(result.stdout)

    def test_cli(self):
        for lines, flags, code, valid, positive in (
                (GOOD, (), 0, True, True), (MISSING, ('--expect-missing',), 0, True, False),
                (MISSING, (), 1, False, False), (GOOD, ('--expect-missing',), 1, False, False)):
            status, result = self.run_cli(text(lines), *flags)
            self.assertEqual((status, result['valid'], result['positive']), (code, valid, positive))
            self.assertNotIn('approved', result)
            self.assertEqual('proves' in result and 'not_proven' in result, valid)
            self.assertEqual('reason' in result, not valid)
        for data, flags in ((None, ()), (text(GOOD), ('--bogus',))):
            status, result = self.run_cli(data, *flags)
            self.assertEqual((status, result['valid'], result['positive']), (2, False, False))
            self.assertIn('cannot validate', result['reason'])


if __name__ == '__main__':
    unittest.main()
