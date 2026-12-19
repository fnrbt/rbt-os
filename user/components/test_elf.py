"""Run with: python3 -B test_elf.py <component.so>."""

from pathlib import Path
import struct
import sys
import unittest

from elf import adapt


_BINDING = 0x8000020000


def _program_headers(data):
    start, size, count = struct.unpack_from("<Q14xHH", data, 32)
    for offset in range(start, start + size * count, size):
        yield offset, struct.unpack_from("<II6Q", data, offset)


def _dynamic_entries(data):
    _, dynamic = next(item for item in _program_headers(data) if item[1][0] == 2)
    for offset in range(dynamic[2], dynamic[2] + dynamic[5], 16):
        tag, value = struct.unpack_from("<qQ", data, offset)
        if tag == 0:
            break
        yield offset, tag, value


def _file_offset(data, address):
    for _, (kind, _, offset, vaddr, _, filesz, _, _) in _program_headers(data):
        if kind == 1 and vaddr <= address < vaddr + filesz:
            return offset + address - vaddr
    raise AssertionError("fixture RVA is not file-backed")


class ElfTests(unittest.TestCase):
    def test_maps_run_got_and_zero_filled_state(self):
        entry, pages = adapt(self.image, {"emit": _BINDING})
        self.assertNotIn(0, pages)
        self.assertTrue(all(page % 4096 == 0 and 0 <= page < 0x10000 for page in pages))
        self.assertTrue(all(perm in {"r", "rx", "rw"} and len(blob) <= 4096
                            for perm, blob in pages.values()))
        code_page = entry & -4096
        perm, code = pages[code_page]
        self.assertEqual(perm, "rx")
        offset = _file_offset(self.image, entry)
        self.assertEqual(code[entry - code_page:entry - code_page + 8], self.image[offset:offset + 8])

        relocation, = (value for _, tag, value in _dynamic_entries(self.image) if tag == 23)
        slot, = struct.unpack_from("<Q", self.image, _file_offset(self.image, relocation))
        got_page = slot & -4096
        address_offset = slot - got_page
        perm, got = pages[got_page]
        self.assertEqual(perm, "r")  # The fixture's GOT is in PT_GNU_RELRO.
        self.assertEqual(struct.unpack_from("<Q", got, address_offset)[0], _BINDING)
        _, rebound = adapt(self.image, {"emit": _BINDING + 0x1000})
        self.assertEqual(struct.unpack_from("<Q", rebound[got_page][1], address_offset)[0],
                         _BINDING + 0x1000)

        bss, = (vaddr for _, (kind, _, _, vaddr, _, filesz, memsz, _) in _program_headers(self.image)
                if kind == 1 and not filesz and memsz)
        self.assertEqual(pages[bss & -4096], ("rw", b""))

    def test_rejects_missing_or_extra_bindings(self):
        for imports in ({}, {"other": _BINDING}, {"emit": _BINDING, "other": _BINDING}):
            with self.subTest(imports=imports), self.assertRaises(ValueError):
                adapt(self.image, imports)

    def test_rejects_truncated_load(self):
        end = max(offset + filesz for _, (kind, _, offset, _, _, filesz, _, _)
                  in _program_headers(self.image) if kind == 1)
        with self.assertRaises(ValueError):
            adapt(self.image[:end - 1], {"emit": _BINDING})

    def test_rejects_load_past_rva_limit(self):
        offset, = (offset for offset, (kind, _, _, _, _, filesz, memsz, _)
                   in _program_headers(self.image) if kind == 1 and not filesz and memsz)
        image = bytearray(self.image)
        # Keep the load aligned as before, but make its in-memory range too large.
        struct.pack_into("<Q", image, offset + 40, 0x10000)
        with self.assertRaises(ValueError):
            adapt(bytes(image), {"emit": _BINDING})

    def test_rejects_writable_code(self):
        offset, = (offset for offset, (kind, flags, *_) in _program_headers(self.image)
                   if kind == 1 and flags == 5)
        image = bytearray(self.image)
        struct.pack_into("<I", image, offset + 4, 7)
        with self.assertRaises(ValueError):
            adapt(bytes(image), {"emit": _BINDING})

    def test_rejects_metadata_outside_header_page(self):
        hash_entry, = (offset for offset, tag, _ in _dynamic_entries(self.image) if tag == 4)
        image = bytearray(self.image)
        struct.pack_into("<Q", image, hash_entry + 8, 0x10000)
        with self.assertRaises(ValueError):
            adapt(bytes(image), {"emit": _BINDING})

    def test_rejects_unknown_relocation(self):
        relocation, = (value for _, tag, value in _dynamic_entries(self.image) if tag == 23)
        image = bytearray(self.image)
        struct.pack_into("<I", image, _file_offset(image, relocation) + 8, 0xFFFF)
        with self.assertRaises(ValueError):
            adapt(bytes(image), {"emit": _BINDING})

    def test_rejects_dependency(self):
        flags, = (offset for offset, tag, _ in _dynamic_entries(self.image) if tag == 30)
        strings, = (value for _, tag, value in _dynamic_entries(self.image) if tag == 5)
        string_offset = _file_offset(self.image, strings)
        emit_name = self.image.index(b"emit\0", string_offset) - string_offset
        image = bytearray(self.image)
        struct.pack_into("<qQ", image, flags, 1, emit_name)  # DT_NEEDED
        with self.assertRaises(ValueError):
            adapt(bytes(image), {"emit": _BINDING})


if __name__ == "__main__":
    if len(sys.argv) < 2:
        sys.exit(__doc__)
    ElfTests.image = Path(sys.argv.pop(1)).read_bytes()
    unittest.main()
