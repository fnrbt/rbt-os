"""cow_compare.py checks. Run with python3 -IB harness/nt-host/engine/test_cow_compare.py."""
import hashlib
from pathlib import Path
import subprocess
import sys
import tempfile
import unittest

HERE = Path(__file__).resolve().parent
sys.path.insert(0, str(HERE))
import cow_compare

EXE = b'MZ program'
NTFS, COWFS = 'COWINFO volume 4e 54 46 53', 'COWINFO volume 43 6f 77 46 73'
BODY = ['COWDIFF root.create 0 0 2', NTFS, 'COWDIFF notify.denied_arm c0000022',
        'COWDIFF notify.denied_result deadbeef ffffffffffffffff 1',
        *(f'COWDIFF {category}.done 1' for category in cow_compare.CATEGORIES), 'COWDIFF END']
GUEST = [COWFS if line == NTFS else line for line in BODY]


def text(lines):
    return ''.join(line + '\n' for line in lines).encode()


def reference(lines=BODY, **changes):
    body = text(lines)
    meta = {'format': 2, 'windows_version': '10.0.19045', 'process_arch': 'x64', 'filesystem': 'NTFS',
            'root': 'local', 'exe_sha256': hashlib.sha256(EXE).hexdigest(),
            'transcript_sha256': hashlib.sha256(body).hexdigest(), 'transcript_lines': len(lines),
            'genuine_windows': 'operator-attested'} | changes
    return text(f'COWMETA {key}={value}' for key, value in meta.items()) + body


def serial(lines=GUEST):
    noise = ['BdsDxe: starting Boot0001', '[PAGER] snapshots mode=10 pages=3 held=0', '[COMP-LOG] 10: Mapped a.dll']
    return text([*noise, *(f'[COMP-LOG] 10: {line}' for line in lines), *noise])


class Compare(unittest.TestCase):
    def run_cli(self, log, data=None, exe=EXE):
        with tempfile.TemporaryDirectory() as directory:
            paths = [Path(directory, name) for name in ('reference.txt', 'serial.log', 'coworacle.exe')]
            for path, content in zip(paths, (reference() if data is None else data, log, exe)):
                path.write_bytes(content)
            result = subprocess.run([sys.executable, '-IB', str(HERE / 'cow_compare.py'), *map(str, paths)],
                                    capture_output=True, text=True)
        return result.returncode, result.stdout + result.stderr

    def check(self, code, expected, *args, **kwargs):
        status, output = self.run_cli(*args, **kwargs)
        self.assertEqual(status, code, output)
        self.assertIn(expected, output)
        self.assertNotIn('Traceback', output)

    def test_equal(self):
        for log in (serial(), text(GUEST), serial().replace(b'\n', b'\r\n')):
            self.check(0, 'PASS', log)

    def test_differences(self):
        self.check(1, 'DIFFERS notify.denied_arm: NTFS c0000022 | CowFs 103',
                   serial([line.replace('c0000022', '103') for line in GUEST]))
        self.check(1, 'MISSING notify.denied_arm', serial([line for line in GUEST if 'denied_arm' not in line]))
        self.check(1, 'EXTRA notify.other', serial([*GUEST[:-1], 'COWDIFF notify.other 0', GUEST[-1]]))
        self.check(1, 'ORDER', serial([*GUEST[:2], GUEST[3], GUEST[2], *GUEST[4:]]))

    def test_incomplete_still_compares(self):
        cut = serial([line.replace('c0000022', '103') for line in GUEST[:-1]])
        self.check(1, 'no COWDIFF END', cut)
        self.check(1, 'DIFFERS notify.denied_arm', cut)
        self.check(1, 'cut off', text(GUEST)[:-1])
        self.check(1, 'no COWDIFF END', b'')

    def test_bad_log_lines(self):
        for line in ('COWDIFF eof.x', 'COWDIFF eof.x 0A', 'COWDIFF eof.x 00', 'COWDIFF eof.x 1  2',
                     'COWDIFF END 1', 'x COWDIFF eof.x 1', 'COWMETA format=2'):
            with self.subTest(line):
                self.check(1, 'malformed', serial([*GUEST[:-1], line, GUEST[-1]]))
        self.check(1, 'repeats notify.denied_arm', serial([*GUEST[:3], *GUEST[2:]]))
        self.check(1, 'after COWDIFF END', serial([*GUEST, 'COWDIFF END']))
        self.check(1, 'more than one source', serial(GUEST[:4]) + text(GUEST[4:]))

    def test_volume(self):
        self.check(1, "the volume must be 'CowFs'", reference())
        self.check(1, "the volume must be 'CowFs'", serial(BODY))
        self.check(1, "the volume must be 'CowFs'", serial([line for line in GUEST if line != COWFS]))

    def test_bad_reference(self):
        bad = [reference(genuine_windows='no'), reference(format=1), reference(transcript_lines=3),
               reference(transcript_sha256='0' * 64), reference()[:-1], reference(GUEST),
               reference(BODY[:-1]), reference([*BODY[:3], *BODY[2:]]), reference([*BODY[:4], *BODY[5:]]),
               reference([line.replace('eof.done 1', 'eof.done 0') for line in BODY]), b'']
        for index, data in enumerate(bad):
            with self.subTest(index):
                self.check(2, 'bad reference', serial(), data)
        self.check(2, 'another coworacle.exe', serial(), exe=EXE + b'!')


if __name__ == '__main__':
    unittest.main()
