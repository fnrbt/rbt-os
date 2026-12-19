#!/usr/bin/env python3
"""Focused host-oracle regression tests; run with python3 scripts/storage/test_verify.py."""
import hashlib
import os
from pathlib import Path
import subprocess
import tempfile
import unittest
import zlib

ROOT = Path(__file__).resolve().parents[2]
VERIFY = ROOT / 'scripts/storage/verify.py'


class VerifyTests(unittest.TestCase):
    @classmethod
    def setUpClass(cls):
        (ROOT / '.cache').mkdir(exist_ok=True)
        cls.tmp = tempfile.TemporaryDirectory(dir=ROOT / '.cache')
        cls.work = Path(cls.tmp.name)
        cls.bin = cls.work / 'bin'
        cls.bin.mkdir()
        cls.data = cls.work / 'data'
        cls.data.mkdir()
        cls.img = cls.work / 'disk.img'
        cls.img.write_bytes(b'fixture')
        cls.parts = Path(str(cls.img) + '.parts')
        cls.parts.mkdir()
        cls.efi = cls.work / 'boot.efi'
        cls.efi.write_bytes(b'EFI fixture')
        cls.fw = cls.parts / 'Known-Firmware_Long.Name.bin'
        cls.fw.write_bytes(b'firmware fixture')
        cls.serial = cls.work / 'serial'
        cls.env = dict(os.environ, PATH=str(cls.bin) + os.pathsep + os.environ['PATH'], FIXTURE=str(cls.work))
        for name, body in {
            'fsck.fat': 'exit 0',
            'mdir': 'cat "$FIXTURE/listing"',
            'mtype': 'cat "$FIXTURE/data/${3#::}"',
        }.items():
            p = cls.bin / name
            p.write_text('#!/bin/sh\n' + body + '\n')
            p.chmod(0o755)
        cls.host = ['HOST.TXT', 'HBIG.BIN'] + [f'H{i:02d}.DAT' for i in range(10)]
        for name in cls.host:
            (cls.parts / name).write_bytes(name.encode())
        cls.writes = {}
        for k in range(4):
            cls.writes[f'W{k}BIG.BIN'] = (100 + k, 1048576 + k * 4099)
            for i in range(24):
                cls.writes[f'W{k}S{i:02d}.DAT'] = (1000 + k * 100 + i, 37 + i * 413 + k * 7)
        for name, (seed, n) in cls.writes.items():
            (cls.data / name).write_bytes(bytes((i * 31 + seed * 17 + (i >> 11)) & 255 for i in range(n)))

    @classmethod
    def tearDownClass(cls):
        cls.tmp.cleanup()

    def setUp(self):
        h = hashlib.sha256(self.img.read_bytes()).hexdigest()[:16]
        Path(str(self.img) + '.meta').write_text(f'FSCTEST-FAT 0 7 ignored\nEFI system 0 7 {h}\n')
        self.lines = []
        for name in self.host:
            base, ext = name.split('.')
            data = (self.parts / name).read_bytes()
            self.lines.append(f'[STOR] host file {base:8} {ext} size=0x{len(data):016x} crc=0x{zlib.crc32(data):08x}')
        self.lines += [line.replace('[STOR]', '[STRESS]') for line in self.lines] * 4
        data = self.efi.read_bytes()
        self.esp = f'[STOR] ESP part0 BOOTX64.EFI size=0x{len(data):016x} crc=0x{zlib.crc32(data):08x}'
        data = self.fw.read_bytes()
        self.firmware = [
            f'[FW] known file size=0x{len(data):016x} crc=0x{zlib.crc32(data):08x}',
            '[FW] two clients loaded independently; foreign connection and buffer rejected',
            '[FW] self-test PASS known=0 absent=-2 invalid=-22',
        ]
        self.completion = ['[STOR] lost-interrupts=0', '[STOR] DONE']
        self.lines += ['[STOR] self-test PASS', *self.completion, *self.firmware, self.esp]
        self.listing = list(self.writes)

    def verify(self, success):
        self.serial.write_text('\n'.join(self.lines) + '\n')
        (self.work / 'listing').write_text('\n'.join('::/' + n for n in self.listing) + '\n')
        result = subprocess.run(['python3', '-I', str(VERIFY), str(self.img), str(self.serial), str(self.efi)],
                                env=self.env, capture_output=True, text=True)
        self.assertEqual(result.returncode == 0, success, result.stdout + result.stderr)

    def test_hex_and_decimal_reads(self):
        self.verify(True)
        # Convert every size, including the EFI size, without changing CRCs.
        import re
        self.lines = [re.sub(r'size=0x([0-9a-f]+)', lambda m: 'size=' + str(int(m[1], 16)), line) for line in self.lines]
        self.verify(True)

    def test_missing_all_reads_and_writes(self):
        self.lines = []
        self.listing = []
        self.verify(False)

    def test_missing_reads_with_writes(self):
        self.lines = []
        self.verify(False)

    def test_missing_writes_without_worker_hint(self):
        self.listing = []
        self.verify(False)

    def test_missing_host_even_with_stress_report(self):
        self.lines[0] = self.lines[0].replace('[STOR]', '[STRESS]')
        self.verify(False)

    def test_duplicate_host(self):
        self.lines.append(self.lines[0])
        self.verify(False)

    def test_bad_host_crc(self):
        self.lines[1] = self.lines[1][:-8] + '00000000'
        self.verify(False)

    def test_missing_esp(self):
        self.lines.pop()
        self.verify(False)

    def test_bad_esp_crc(self):
        self.lines[-1] = self.lines[-1][:-8] + '00000000'
        self.verify(False)

    def test_missing_stress_read(self):
        self.lines.pop(len(self.host))
        self.verify(False)

    def test_missing_or_conflicting_storage_verdict(self):
        self.lines.remove('[STOR] self-test PASS')
        self.verify(False)
        self.lines += ['[STOR] self-test PASS', '[STOR] self-test FAIL']
        self.verify(False)

    def test_missing_firmware_witness(self):
        self.lines = [line for line in self.lines if line not in self.firmware]
        self.verify(False)

    def test_wrong_firmware_digest(self):
        index = self.lines.index(self.firmware[0])
        self.lines[index] = self.firmware[0][:-8] + '00000000'
        self.verify(False)

    def test_missing_disk_lookup_despite_registration(self):
        h = hashlib.sha256(self.img.read_bytes()).hexdigest()[:16]
        with Path(str(self.img) + '.meta').open('a') as meta:
            meta.write(f'FSCVM-selftest 0 7 {h}\n')
        self.lines.append('[PART] dev0 #4 FSCVM start=4096 blocks=8 rw name=FSCVM-selftest')
        self.verify(False)

    def test_wrong_names_same_count(self):
        self.listing[0] = 'W9BIG.BIN'
        self.verify(False)

    def test_bad_written_content(self):
        p = self.data / 'W0S00.DAT'
        original = p.read_bytes()
        try:
            p.write_bytes(b'bad')
            self.verify(False)
        finally:
            p.write_bytes(original)

    def test_foreign_layout_needs_no_host_reads_or_writes(self):
        h = hashlib.sha256(self.img.read_bytes()).hexdigest()[:16]
        Path(str(self.img) + '.meta').write_text(f'Basic data 0 7 {h}\nEFI system 0 7 {h}\n')
        self.lines = [self.esp, *self.firmware, *self.completion]
        self.listing = []
        self.verify(True)

    def test_raw_fat_needs_no_esp(self):
        Path(str(self.img) + '.meta').write_text('WHOLE 0 7 ignored\n')
        self.lines = [line for line in self.lines if line not in (*self.firmware, self.esp)]
        self.lines.append('[FW] self-test SKIP (no firmware/fsc-test on any volume) status=-19')
        self.verify(True)


if __name__ == '__main__':
    unittest.main()
