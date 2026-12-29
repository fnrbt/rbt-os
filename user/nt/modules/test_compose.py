"""Page tag encoding tests for the composer's emitter."""
from contextlib import chdir, redirect_stdout
from io import StringIO
from pathlib import Path
import struct
from tempfile import TemporaryDirectory
import unittest

from compose import (ENGINE_FILES, ENGINE_FILES_END, ENGINE_IMAGE_END, ENGINE_IMAGE_START,
                     PAGE, emit)

ENTRY = 0x1000
BRIDGE = 0x20000
GRANTS = (4 << 20, 4 << 20)
BRIDGE_CODE = b'\xcc' * 65


def page(value):
    return bytes([value]) * PAGE


class EmitTest(unittest.TestCase):
    def setUp(self):
        directory = TemporaryDirectory()
        self.addCleanup(directory.cleanup)
        self.enterContext(chdir(directory.name))
        self.enterContext(redirect_stdout(StringIO()))
        Path('bridge.bin').write_bytes(BRIDGE_CODE)

    def emit(self, extra, *, grants=GRANTS, engine=True):
        emit('test.pages', {ENTRY: (2, page(1)), **extra}, ENTRY, grants=grants, engine=engine)
        return Path('test.pages').read_bytes()

    def rejects(self, message, extra, **options):
        with self.assertRaisesRegex(ValueError, message):
            self.emit(extra, **options)
        self.assertFalse(Path('test.pages').exists())

    def test_rbp7_roundtrip(self):
        # Deliberately unsorted, covering both ends of each high range.
        extra = {
            ENGINE_IMAGE_END - PAGE: (3, page(8)),
            ENGINE_IMAGE_START + PAGE: (2, page(7)),
            ENGINE_IMAGE_START: (1, page(6)),
            ENGINE_FILES_END - PAGE: (1, page(5)),
            ENGINE_FILES: (1, page(4)),
            0x3fff000: (3, page(3)),
            0xe00000: (1, page(2)),
        }
        expected = {ENTRY: (2, page(1)), BRIDGE: (2, BRIDGE_CODE.ljust(PAGE, b'\0')), **extra}
        for offset in (ENGINE_FILES, ENGINE_FILES_END - PAGE):
            expected[offset] = (0, expected[offset][1])  # Raw files carry kind zero.
        for grants in (GRANTS[:1], GRANTS):
            with self.subTest(grants=len(grants)):
                output = self.emit(extra, grants=grants)
                magic, entry, count = struct.unpack_from('<4sIH', output)
                self.assertEqual((magic, entry, count), (b'RBP7', ENTRY, len(grants)))
                sizes = struct.unpack_from(f'<{count}H', output, 10)
                self.assertEqual(sizes, tuple(size // PAGE for size in grants))
                sizes_end = 10 + 2 * count
                start = (sizes_end + 3) & ~3
                self.assertEqual(output[sizes_end:start], bytes(start - sizes_end))

                header = 128 * PAGE
                self.assertEqual(len(output), header + len(expected) * PAGE)
                tags = struct.unpack_from(f'<{len(expected)}I', output, start)
                self.assertEqual(list(tags), sorted(tags))
                self.assertFalse(any(output[start + 4 * len(tags):header]))
                decoded = {}
                for i, tag in enumerate(tags):
                    at = header + i * PAGE
                    decoded[tag & -PAGE] = (tag & (PAGE - 1), output[at:at + PAGE])
                self.assertEqual(decoded, expected)

    def test_extended_range_accepts_every_kind_at_both_ends(self):
        for offset in (ENGINE_IMAGE_START, ENGINE_IMAGE_END - PAGE):
            for kind in (1, 2, 3):
                with self.subTest(offset=hex(offset), kind=kind):
                    output = self.emit({offset: (kind, page(9))})
                    tags = struct.unpack_from('<3I', output, 16)
                    self.assertEqual(tags, (ENTRY | 2, BRIDGE | 2, offset | kind))

    def test_rejects_holes_and_boundaries(self):
        holes = (BRIDGE + PAGE, 0xe00000 - PAGE, 0x4000000, ENGINE_FILES - PAGE,
                 ENGINE_FILES_END, ENGINE_IMAGE_START - PAGE, ENGINE_IMAGE_END, 1 << 32)
        for other in ({}, {ENGINE_IMAGE_START: (2, page(9))}):
            for offset in holes:
                with self.subTest(offset=hex(offset), extended=bool(other)):
                    self.rejects('invalid image page', {**other, offset: (1, page(2))})

    def test_rejects_malformed_extended_pages(self):
        at = ENGINE_IMAGE_START
        cases = {
            'unaligned': {at + 1: (2, page(2))},
            'kind zero': {at: (0, page(2))},
            'kind four': {at: (4, page(2))},
            'short data': {at: (2, bytes(PAGE - 1))},
            'writable raw file': {at: (2, page(2)), ENGINE_FILES: (3, page(3))},
        }
        for name, extra in cases.items():
            with self.subTest(name):
                self.rejects('invalid image page', extra)

    def test_rejects_collision_and_overcapacity(self):
        self.rejects('invalid bridge', {ENGINE_IMAGE_START: (2, page(2)), BRIDGE: (2, page(3))})
        # The entry and bridge pages also take tags, so this is one too many.
        # A single grant's header could hold 131069 tags, but the decoder cannot.
        room = 131068 - 2
        shared = page(2)
        extra = {ENGINE_IMAGE_START + i * PAGE: (2, shared) for i in range(room + 1)}
        for grants in (GRANTS[:1], GRANTS):
            with self.subTest(grants=len(grants)):
                self.rejects('too large', extra, grants=grants)

    def test_extended_pages_require_engine_and_grants(self):
        extra = {ENGINE_IMAGE_START: (2, page(2))}
        self.rejects('requires explicit grants', extra, grants=())
        self.rejects('invalid image page', extra, engine=False)
        self.rejects('invalid image page', extra, grants=(), engine=False)

    def test_legacy_encodings_are_unchanged(self):
        raw = {ENGINE_FILES + PAGE: (1, page(3))}
        common = {0xe00000: (1, page(2))}
        tags = [ENTRY >> 10 | 2, BRIDGE >> 10 | 2, 0xe00000 >> 10 | 1]
        grant_header = struct.pack('<H2H', 2, 1024, 1024)
        cases = (
            (b'RBP6', 8, grant_header, tags + [PAGE >> 10], {**common, **raw}, GRANTS, True),
            (b'RBP4', 2, grant_header, tags, common, GRANTS, False),
            (b'RBP2', 1, b'', tags, common, (), False),
        )
        for magic, pages, grants_header, expected, extra, grants, engine in cases:
            with self.subTest(magic):
                output = self.emit(extra, grants=grants, engine=engine)
                header = (struct.pack('<4sI', magic, ENTRY) + grants_header +
                          struct.pack(f'<{len(expected)}H', *expected))
                self.assertEqual(output[:pages * PAGE], header.ljust(pages * PAGE, b'\0'))
                self.assertEqual(len(output), (pages + len(expected)) * PAGE)


if __name__ == '__main__':
    unittest.main()
