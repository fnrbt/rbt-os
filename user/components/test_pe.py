"""Run with python3 -B test_pe.py <linked fixture.dll>."""

from pathlib import Path
from struct import pack, pack_into, unpack_from
import sys
import unittest

from pe import adapt


class PeTest(unittest.TestCase):
    fixture = None
    key = ('port.dll', 'emit')
    thunk = 0x8000020000

    @classmethod
    def setUpClass(cls):
        if cls.fixture is None:
            raise unittest.SkipTest('pass the linked PE fixture path on the command line')
        cls.data = cls.fixture.read_bytes()
        pe, = unpack_from('<I', cls.data, 0x3C)
        cls.optional = pe + 24
        count, = unpack_from('<H', cls.data, pe + 6)
        optional_size, = unpack_from('<H', cls.data, pe + 20)
        first_section = cls.optional + optional_size
        cls.sections = {
            cls.data[offset:offset + 8].rstrip(b'\0'): offset
            for offset in range(first_section, first_section + count * 40, 40)
        }
        cls.bindings = {cls.key: cls.thunk}

    def directory(self, index):
        return unpack_from('<II', self.data, self.optional + 112 + index * 8)

    def section(self, name):
        return unpack_from('<IIII', self.data, self.sections[name] + 8)

    def file_offset(self, rva):
        for name in self.sections:
            size, start, raw_size, raw = self.section(name)
            if start <= rva < start + min(size, raw_size):
                return raw + rva - start
        self.fail(f'fixture RVA {rva:#x} has no file data')

    def changed(self, fmt, offset, *values):
        data = bytearray(self.data)
        pack_into(fmt, data, offset, *values)
        return bytes(data)

    def test_run_and_exact_iat_patch(self):
        text_size, text_rva, _, text_raw = self.section(b'.text')
        const_size, const_rva, _, const_raw = self.section(b'.rdata')
        bss_size, bss_rva, bss_raw_size, _ = self.section(b'.data')
        iat, _ = self.directory(12)
        pos = iat - const_rva
        original = self.data[const_raw:const_raw + const_size]
        self.assertGreater(bss_size, 0)
        self.assertEqual(bss_raw_size, 0)
        for address in (self.thunk, self.thunk + 0x123):
            with self.subTest(address=address):
                patched = original[:pos] + pack('<Q', address) + original[pos + 8:]
                self.assertEqual(adapt(self.data, {self.key: address}), (text_rva, {
                    text_rva: ('rx', self.data[text_raw:text_raw + text_size]),
                    const_rva: ('r', patched),
                    bss_rva: ('rw', b''),
                }))

    def test_requires_exact_explicit_binding(self):
        for bindings in ({}, {('other.dll', 'emit'): self.thunk}, {'emit': self.thunk},
                         {self.key: 0}, {self.key: 1 << 64}):
            with self.subTest(bindings=bindings), self.assertRaises(ValueError):
                adapt(self.data, bindings)

    def test_rejects_out_of_bounds_ranges(self):
        iat_field = self.optional + 112 + 12 * 8
        for name, data in {
            'DOS header': self.data[:63],
            'section file range': self.data[:-1],
            'image size': self.changed('<I', self.optional + 56, 0x11000),
            'section RVA': self.changed('<I', self.sections[b'.data'] + 12, 0x10000),
            'header overlap': self.changed('<I', self.sections[b'.text'] + 12, 0),
            'IAT RVA': self.changed('<I', iat_field, 0x10000),
        }.items():
            with self.subTest(name=name), self.assertRaises(ValueError):
                adapt(data, self.bindings)

    def test_requires_fixed_base_and_non_writable_code(self):
        text_flags = self.sections[b'.text'] + 36
        flags, = unpack_from('<I', self.data, text_flags)
        for data in (self.changed('<Q', self.optional + 24, 0x8000010000),
                     self.changed('<I', text_flags, flags | 0x80000000)):
            with self.assertRaises(ValueError):
                adapt(data, self.bindings)

    def test_rejects_unsupported_imports(self):
        desc, _ = self.directory(1)
        desc = self.file_offset(desc)
        lookup, _, _, dll_name, iat = unpack_from('<IIIII', self.data, desc)
        lookup = self.file_offset(lookup)
        iat_offset = self.file_offset(iat)
        symbol, = unpack_from('<Q', self.data, lookup)
        ordinal = self.changed('<Q', lookup, (1 << 63) | 1)
        ordinal = bytearray(ordinal)
        pack_into('<Q', ordinal, iat_offset, (1 << 63) | 1)
        for name, data in {
            'DLL': self.changed('<B', self.file_offset(dll_name), ord('x')),
            'symbol': self.changed('<B', self.file_offset(symbol) + 2, ord('x')),
            'ordinal': bytes(ordinal),
            'second descriptor': self.changed('<I', desc + 20, 1),
            'second import': self.changed('<Q', lookup + 8, symbol),
            'unrelated IAT': self.changed('<I', desc + 16, iat + 8),
            'delay imports': self.changed('<II', self.optional + 112 + 13 * 8, iat, 16),
        }.items():
            with self.subTest(name=name), self.assertRaises(ValueError):
                adapt(data, self.bindings)

    def test_requires_direct_run_export(self):
        export, _ = self.directory(0)
        funcs, names = unpack_from('<II', self.data, self.file_offset(export) + 28)
        name, = unpack_from('<I', self.data, self.file_offset(names))
        _, bss, _, _ = self.section(b'.data')
        for label, data in {
            'wrong name': self.changed('<B', self.file_offset(name), ord('x')),
            'forwarder': self.changed('<I', self.file_offset(funcs), name),
            'non-code address': self.changed('<I', self.file_offset(funcs), bss),
        }.items():
            with self.subTest(label=label), self.assertRaises(ValueError):
                adapt(data, self.bindings)


if __name__ == '__main__':
    if len(sys.argv) < 2:
        sys.exit(f'usage: {sys.argv[0]} <linked fixture.dll> [unittest options]')
    PeTest.fixture = Path(sys.argv.pop(1))
    unittest.main()
