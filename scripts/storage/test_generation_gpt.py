#!/usr/bin/env python3
"""Run the boot selector's real check_gpt() on intact and corrupted v1/v2 GPTs.

  python3 scripts/storage/test_generation_gpt.py

Host only: needs cc and zlib headers. Disks are sparse files in a temporary directory.
"""
from pathlib import Path
import os
import struct
import subprocess
import sys
import tempfile
import unittest
import zlib

REPO = Path(__file__).resolve().parents[2]
SECTOR = 512
MIB_SECTORS = 2048
HEADER, ENTRIES, ENTRY = SECTOR, 2 * SECTOR, 128
IMAGE_BYTES = 34 * SECTOR
FIRST, LAST = 32, 40  # Offsets of the extent within an entry.

# Written out rather than imported, so that this checks the on-disk contract.
COMMON = ('EFI system:esp:1:64', 'RBT-BOOT:data:65:1', 'RBT-A:data:66:256', 'RBT-B:data:322:256')
APPS = 'FSCAPP-BLOCKS:app-blocks:642:256'
V1 = (*COMMON, 'FSCPKG-BLOCKS:package-blocks:578:64', APPS, 'FSCPKG-BLOCKS-B:package-blocks:898:64')
V2 = (*COMMON, 'RBT-STATE:data:578:64', APPS, 'RBT-CAS:package-blocks:898:1536')
V1_MIB, V2_MIB = 963, 2435
LAYOUTS = {'v1': (V1_MIB, V1), 'v2': (V2_MIB, V2)}


def at(entry, offset=0):
    """Image offset of a field of the 1-based partition entry."""
    return ENTRIES + (entry - 1) * ENTRY + offset


def add(image, offset, delta):
    struct.pack_into('<Q', image, offset, struct.unpack_from('<Q', image, offset)[0] + delta)


def swap(image, left, right, size):
    image[left:left + size], image[right:right + size] = (
        image[right:right + size], image[left:left + size])


def edited(image, edit):
    """Apply `edit` to a copy, then make both CRCs valid again."""
    image = bytearray(image)
    edit(image)
    struct.pack_into('<I', image, HEADER + 88, zlib.crc32(image[ENTRIES:]))
    struct.pack_into('<I', image, HEADER + 16, 0)
    struct.pack_into('<I', image, HEADER + 16, zlib.crc32(image[HEADER:HEADER + 92]))
    return bytes(image)


class GenerationGpt(unittest.TestCase):
    @classmethod
    def setUpClass(cls):
        temp = tempfile.TemporaryDirectory(prefix='rbt-gpt-')
        cls.addClassCleanup(temp.cleanup)
        cls.work = Path(temp.name)
        cls.checker = cls.work / 'test_gpt'
        subprocess.run(
            [os.environ.get('CC', 'cc'), '-O2', '-fno-builtin', '-ffunction-sections',
             '-fdata-sections', REPO / 'tools/boot-selector/test_gpt.c', '-Wl,--gc-sections',
             '-lz', '-o', cls.checker], check=True)
        cls.intact = {name: cls.make(*layout) for name, layout in LAYOUTS.items()}

    @classmethod
    def make(cls, mib, partitions):
        """The first 34 sectors of a new sparse disk written by gptmake.py."""
        fd, name = tempfile.mkstemp(suffix='.raw', dir=cls.work)
        os.close(fd)
        subprocess.run([sys.executable, '-I', REPO / 'scripts/storage/gptmake.py', name,
                        str(mib), str(SECTOR), *partitions],
                       check=True, stdout=subprocess.DEVNULL)
        with open(name, 'rb') as disk:
            return disk.read(IMAGE_BYTES)

    def check(self, accepted, mib, image):
        result = subprocess.run([self.checker, str(mib)], input=image,
                                capture_output=True, timeout=10)
        self.assertEqual(result.returncode, 0 if accepted else 1, result.stderr.decode())

    def reject_edits(self, version, edits):
        for name, edit in edits.items():
            with self.subTest(version=version, edit=name):
                image = edited(self.intact[version], edit)
                self.assertNotEqual(image, self.intact[version])
                self.check(False, LAYOUTS[version][0], image)

    def test_intact(self):
        for version, (mib, _) in LAYOUTS.items():
            with self.subTest(version=version):
                self.check(True, mib, self.intact[version])
                # Control: edited() itself is not what gets the other images rejected.
                self.assertEqual(edited(self.intact[version], lambda image: None),
                                 self.intact[version])

    def test_bad_crc(self):
        for version, (mib, _) in LAYOUTS.items():
            for name, offset in {'header': HEADER + 16, 'entries': at(128, 127)}.items():
                with self.subTest(version=version, crc=name):
                    image = bytearray(self.intact[version])
                    image[offset] ^= 1
                    self.check(False, mib, bytes(image))

    def test_overlap(self):
        for version in LAYOUTS:
            self.reject_edits(version, {
                '5 runs into 6': lambda image: add(image, at(5, LAST), 1),
                '6 runs into 7': lambda image: add(image, at(6, LAST), MIB_SECTORS),
                '7 starts in 6': lambda image: add(image, at(7, FIRST), -1),
            })

    def test_swapped_types(self):
        for version in LAYOUTS:
            self.reject_edits(version, {
                'ESP and RBT-BOOT': lambda image: swap(image, at(1), at(2), 16)})
        self.reject_edits('v2', {
            'RBT-STATE and FSCAPP-BLOCKS': lambda image: swap(image, at(5), at(6), 16),
            'RBT-STATE and RBT-CAS': lambda image: swap(image, at(5), at(7), 16),
            'FSCAPP-BLOCKS and RBT-CAS': lambda image: swap(image, at(6), at(7), 16)})

    def test_substituted_layout(self):
        for version, other in (('v1', 'v2'), ('v2', 'v1')):
            mib, _ = LAYOUTS[version]
            with self.subTest(version=version, table=other):
                self.check(False, mib, self.make(mib, LAYOUTS[other][1]))
            with self.subTest(version=version, whole_gpt=other):
                self.check(False, mib, self.intact[other])

            def entry_from_other(entry):
                def edit(image):
                    image[at(entry):at(entry + 1)] = self.intact[other][at(entry):at(entry + 1)]
                return edit
            # Entry 5 has the same extent in both, so only its type and label differ.
            self.reject_edits(version, {f'entry {n}': entry_from_other(n) for n in (5, 7)})

    def test_size_mismatch(self):
        for version, (mib, partitions) in LAYOUTS.items():
            for delta in (-1, 1):
                with self.subTest(version=version, gpt_mib=mib + delta):
                    self.check(False, mib, self.make(mib + delta, partitions))
            self.reject_edits(version, {
                'backup header LBA': lambda image: add(image, HEADER + 32, -1)})


if __name__ == '__main__':
    unittest.main()
