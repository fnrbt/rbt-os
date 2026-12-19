"""Test native PE packaging: test_pe.py client.exe ntdll.dll WIN64.bin."""

import ctypes
import mmap
from pathlib import Path
from struct import pack_into, unpack_from
import subprocess
import sys
from tempfile import TemporaryDirectory
import unittest

from pe import BASE, BRIDGE, DLL, PAGE, load


class Fixture:
    def __init__(self, data):
        self.data = data
        self.pe, = unpack_from('<I', data, 0x3c)
        self.count, = unpack_from('<H', data, self.pe + 6)
        optional_size, = unpack_from('<H', data, self.pe + 20)
        self.opt = self.pe + 24
        self.table = self.opt + optional_size
        self.sections = [self.table + 40 * i for i in range(self.count)]

    def section(self, offset):
        return unpack_from('<IIII', self.data, offset + 8)

    def file(self, rva):
        for section in self.sections:
            size, va, raw_size, raw = self.section(section)
            if va <= rva < va + min(size, raw_size):
                return raw + rva - va
        raise AssertionError(f'fixture RVA {rva:#x} is not file-backed')

    def dir_field(self, index):
        return self.opt + 112 + 8 * index

    def directory(self, index):
        return unpack_from('<II', self.data, self.dir_field(index))

    def name(self, rva):
        at = self.file(rva)
        return self.data[at:self.data.index(0, at)].decode('ascii')


def changed(data, fmt, offset, *values):
    result = bytearray(data)
    pack_into(fmt, result, offset, *values)
    return bytes(result)


def with_dir64(pe, preferred):
    """Add an initialized pointer and a relocation block to the linked image."""
    new_section = pe.table + pe.count * 40
    file_align, = unpack_from('<I', pe.data, pe.opt + 36)
    va, headers = unpack_from('<II', pe.data, pe.opt + 56)
    if new_section + 40 > headers:
        raise AssertionError('linked fixture has no room for a synthetic section header')
    raw = (len(pe.data) + file_align - 1) & -file_align
    data = bytearray(raw + file_align)
    data[:len(pe.data)] = pe.data
    pack_into('<H', data, pe.pe + 6, pe.count + 1)
    flags, = unpack_from('<H', data, pe.pe + 22)
    pack_into('<H', data, pe.pe + 22, flags & ~1)
    pack_into('<Q', data, pe.opt + 24, preferred)
    pack_into('<I', data, pe.opt + 56, va + PAGE)
    pack_into('<II', data, pe.dir_field(5), va, 12)
    pack_into('<8sIIIIIIHHI', data, new_section, b'.fixups', file_align + 16, va, file_align, raw,
              0, 0, 0, 0, 0x42000040)
    code = pe.section(pe.sections[0])[1]
    pack_into('<IIHH', data, raw, va, 12, 0xa018, 0)
    pack_into('<BQB', data, raw + 23, 0x56, preferred + code, 0x78)
    return bytes(data), raw, va, code


class PeTest(unittest.TestCase):
    paths = None

    @classmethod
    def setUpClass(cls):
        exe, dll, cls.bridge = (path.read_bytes() for path in cls.paths)
        cls.exe, cls.dll = Fixture(exe), Fixture(dll)

    def rejected(self, message, *, exe=None, dll=None):
        with self.assertRaisesRegex(ValueError, message):
            load(self.exe.data if exe is None else exe, self.dll.data if dll is None else dll, self.bridge)

    def test_linked_entry_permissions_and_exact_iat_patch(self):
        e, d = self.exe, self.dll
        entry, pages = load(e.data, d.data, self.bridge)
        self.assertEqual(entry, unpack_from('<I', e.data, e.opt + 16)[0])
        expected = {BRIDGE: ('Code', self.bridge.ljust(PAGE, b'\0'))}
        for pe, offset in ((e, 0), (d, DLL)):
            for field in pe.sections:
                size, va, raw_size, raw = pe.section(field)
                attrs, = unpack_from('<I', pe.data, field + 36)
                kind = 'Code' if attrs & 0x20000000 else 'PrivateData' if attrs & 0x80000000 else 'Constant'
                for p in range(0, size, PAGE):
                    init = pe.data[raw + p:raw + min(p + PAGE, size, raw_size)]
                    expected[offset + va + p] = kind, bytearray(init.ljust(PAGE, b'\0'))
        export = d.file(d.directory(0)[0])
        n, funcs, names, ords = unpack_from('<IIII', d.data, export + 24)
        exports = {}
        for i in range(n):
            named, = unpack_from('<I', d.data, d.file(names) + 4 * i)
            ordinal, = unpack_from('<H', d.data, d.file(ords) + 2 * i)
            code, = unpack_from('<I', d.data, d.file(funcs) + 4 * ordinal)
            exports[d.name(named)] = BASE + DLL + code
        iat, length = e.directory(12)
        for offset in range(0, length - 8, 8):
            slot = iat + offset
            named, = unpack_from('<Q', e.data, e.file(slot))
            pack_into('<Q', expected[slot & -PAGE][1], slot % PAGE, exports[e.name(named + 2)])
        self.assertEqual([rva for rva, _, _ in pages], sorted(expected))
        self.assertEqual({rva: (kind, bytes(data).ljust(PAGE, b'\0')) for rva, kind, data in pages}, expected)

    def test_rejects_bad_header_roles_and_section_extents(self):
        e, d = self.exe, self.dll
        text, metadata = e.sections[:2]
        _, text_rva, _, text_raw = e.section(text)
        metadata_rva = e.section(metadata)[1]
        for message, field, fmt, values in (
            ('signature', 0x3c, '<I', (0xfffffff0,)),
            ('machine', e.pe + 4, '<H', (0x14c,)),
            ('PE32\\+', e.opt + 68, '<H', (3,)),
            ('not executable', e.opt + 16, '<I', (metadata_rva,)),
            ('directory', e.dir_field(3), '<II', (metadata_rva, 12)),
            ('directory', e.dir_field(9), '<II', (metadata_rva, 12)),
            ('section flags', text + 36, '<I', (0xe0000020,)),
            ('section RVA', metadata + 12, '<I', (text_rva,)),
            ('section RVA', text + 12, '<I', (0,)),
            ('section file', metadata + 20, '<I', (text_raw,)),
            ('section file', text + 16, '<I', (0x10000,)),
            ('section data', e.dir_field(1), '<I', (1,)),
        ):
            with self.subTest(field=field, values=values):
                self.rejected(message, exe=changed(e.data, fmt, field, *values))
        self.rejected('header', exe=e.data[:63])
        self.rejected('file size', exe=e.data.ljust(0x10000, b'\0'))
        self.rejected('no DLL entry', dll=changed(d.data, '<I', d.opt + 16, d.section(d.sections[0])[1]))
        self.rejected('directory is absent', exe=changed(e.data, '<Q', e.opt + 24, BASE + 0x50000))

    def test_rejects_malformed_or_ungranted_imports(self):
        e = self.exe
        desc = e.file(e.directory(1)[0])
        lookup, _, _, library, slots = unpack_from('<IIIII', e.data, desc)
        lookup, slots = e.file(lookup), e.file(slots)
        named, = unpack_from('<Q', e.data, lookup)
        size = e.directory(12)[1]
        for message, field, fmt, value in (
            ('descriptor', desc + 4, '<I', 1),
            ('descriptor', desc + 20, '<I', 1),
            ('IAT extent', e.dir_field(12) + 4, '<I', size - 8),
            ('lookup table', slots, '<Q', BASE),
            ('import DLL', e.file(library), '<B', ord('x')),
            ('import name', e.file(named) + 2, '<B', ord('x')),
            ('overlapping PE metadata', desc, '<I', e.directory(12)[0]),
        ):
            with self.subTest(field=field):
                self.rejected(message, exe=changed(e.data, fmt, field, value))
        for value, message in ((1 << 63, 'ordinal'), (0, 'invalid PE import'), (named, 'unterminated')):
            offset = size - 8 if value == named else 0
            mutated = changed(e.data, '<Q', lookup + offset, value)
            self.rejected(message, exe=changed(mutated, '<Q', slots + offset, value))

    def test_rejects_forwarders_and_invalid_exports(self):
        d = self.dll
        rva, size = d.directory(0)
        export = d.file(rva)
        funcs, names, ords = unpack_from('<III', d.data, export + 28)
        first, = unpack_from('<H', d.data, d.file(ords))
        for message, field, fmt, value in (
            ('forwarded', d.file(funcs), '<I', rva + 39),
            ('section data', d.file(funcs), '<I', 1),
            ('ordinal', d.file(ords) + 2, '<H', first),
            ('name outside', d.file(names), '<I', rva + size),
            ('metadata outside', export + 32, '<I', rva + size - 1),
            ('table shape', export + 20, '<I', 0xffffffff),
        ):
            with self.subTest(field=field, value=value):
                self.rejected(message, dll=changed(d.data, fmt, field, value))

    def test_rebases_both_modules_and_preserves_neighbor_bytes(self):
        exe, _, exe_va, exe_code = with_dir64(self.exe, BASE + 0x60000)
        dll, _, dll_va, dll_code = with_dir64(self.dll, BASE + DLL - 0x30000)
        _, pages = load(exe, dll, self.bridge)
        relocated = {rva: data for rva, _, data in pages}
        for rva, address in ((exe_va, BASE + exe_code), (DLL + dll_va, BASE + DLL + dll_code)):
            with self.subTest(rva=rva):
                self.assertEqual(unpack_from('<BQB', relocated[rva], 23), (0x56, address, 0x78))

    def test_rejects_invalid_relocation_blocks_and_fixup_spans(self):
        # Even at the preferred base, the full relocation directory must validate.
        e = self.exe
        exe, raw, va, _ = with_dir64(e, BASE)
        align, = unpack_from('<I', exe, e.opt + 36)
        iat = e.directory(12)[0]
        for message, fmt, field, values in (
            ('marked stripped', '<H', e.pe + 22, (0x23,)),
            ('truncated', '<I', e.dir_field(5) + 4, (6,)),
            ('invalid PE relocation block', '<I', raw, (va + 1,)),
            ('invalid PE relocation block', '<I', raw + 4, (16,)),
            ('relocation type', '<H', raw + 8, (0x3018,)),
            ('relocation type', '<H', raw + 8, (0xaffc,)),
            ('section data', '<H', raw + 8, (0xa000 | align,)),
            ('section data', '<Q', raw + 24, (BASE + BRIDGE,)),
            ('overlapping PE relocation', '<H', raw + 10, (0xa018,)),
            ('no DIR64', '<H', raw + 8, (0,)),
        ):
            with self.subTest(field=field, values=values):
                self.rejected(message, exe=changed(exe, fmt, field, *values))
        bad = changed(exe, '<IIH', raw, iat & -PAGE, 12, 0xa000 | (iat % PAGE))
        self.rejected('relocation type or target span', exe=bad)


class DependencyTest(unittest.TestCase):
    @classmethod
    def setUpClass(cls):
        cls.ntdll, cls.bridge = (path.resolve() for path in PeTest.paths[1:])
        scratch = TemporaryDirectory(prefix='pe-closure-', dir=cls.bridge.parent)
        cls.addClassCleanup(scratch.cleanup)
        work = cls.work = Path(scratch.name)
        source = Path(__file__).with_name('pe_fixture.c')
        libraries = {
            'alpha': ('AlphaReady', 'AlphaResult'),
            'beta': ('BetaReady', 'BetaLeafReady'),
            'leaf': ('LeafReady',),
            'omega': ('OmegaReady', 'OmegaMarkClient'),
        }
        for name, exports in libraries.items():
            definition = work / f'{name}.def'
            definition.write_text('EXPORTS\n' + '\n'.join(exports) + '\n', encoding='ascii')
            subprocess.run(['llvm-dlltool', '-m', 'i386:x86-64', '-D', f'{name}.dll',
                            '-d', definition, '-l', work / f'{name}.lib'], check=True)

        def build(name, offset, imports, *, reject=False):
            dll = name != 'client'
            obj = work / f'{name}.obj'
            options = ['-DREJECT_ATTACH'] if reject else []
            subprocess.run(['clang', '--target=x86_64-pc-windows-msvc', '-ffreestanding', '-O2',
                            '-fno-unwind-tables', '-fno-asynchronous-unwind-tables', '-fno-stack-protector',
                            '-Wall', '-Wextra', '-Werror', f'-D{name.upper()}', *options,
                            '-c', source, '-o', obj], check=True)
            folder = work / 'reject' if reject else work
            folder.mkdir(exist_ok=True)
            output = folder / f'{name}.{"dll" if dll else "exe"}'
            role = ['/dll', '/entry:DllMain'] if dll else ['/entry:ClientMain']
            subprocess.run(['lld-link', '/machine:x64', '/subsystem:native', '/nodefaultlib',
                            '/fixed', '/nxcompat', '/timestamp:0', *role, f'/base:{BASE + offset:#x}',
                            f'/out:{output}', obj, *(work / f'{dep}.lib' for dep in imports)], check=True)
            return output

        cls.exe = build('client', 0, ('omega', 'alpha'))
        cls.files = {
            'alpha.dll': build('alpha', 0x60000, ('beta',)),
            'beta.dll': build('beta', 0x70000, ('alpha', 'leaf')),
            'leaf.dll': build('leaf', 0x80000, ()),
            'omega.dll': build('omega', 0x90000, ('alpha',)),
        }
        cls.reject = build('beta', 0x70000, ('alpha', 'leaf'), reject=True)
        helper = work / 'host.so'
        subprocess.run(['cc', '-DHOST', '-shared', '-fPIC', '-Wall', '-Wextra', '-Werror',
                        source, '-o', helper], check=True)
        cls.host = ctypes.CDLL(str(helper))
        cls.host.run_entry.argtypes = (ctypes.c_size_t, ctypes.c_uint)
        cls.host.run_entry.restype = ctypes.c_int

    def image(self, grants):
        return load(self.exe.read_bytes(), self.ntdll.read_bytes(), self.bridge.read_bytes(), dependencies=grants)

    def run_entry(self, image, role):
        entry, pages = image
        observer = Fixture(self.files['omega.dll'].read_bytes())
        export = observer.file(observer.directory(0)[0])
        n, funcs, names, ords = unpack_from('<IIII', observer.data, export + 24)
        for i in range(n):
            named, = unpack_from('<I', observer.data, observer.file(names) + 4 * i)
            if observer.name(named) == 'OmegaReady':
                ordinal, = unpack_from('<H', observer.data, observer.file(ords) + 2 * i)
                ready, = unpack_from('<I', observer.data, observer.file(funcs) + 4 * ordinal)
                break
        else:
            self.fail('fixture did not export OmegaReady')
        omega_base, = unpack_from('<Q', observer.data, observer.opt + 24)
        length = pages[-1][0] + PAGE
        libc = ctypes.CDLL(None, use_errno=True)
        libc.mmap.argtypes = (ctypes.c_void_p, ctypes.c_size_t, ctypes.c_int, ctypes.c_int, ctypes.c_int, ctypes.c_long)
        libc.mmap.restype = ctypes.c_void_p
        libc.mprotect.argtypes = (ctypes.c_void_p, ctypes.c_size_t, ctypes.c_int)
        libc.munmap.argtypes = (ctypes.c_void_p, ctypes.c_size_t)
        # The shipped IATs contain actual PE virtual addresses. Do not replace
        # an existing host mapping, or adjust the generated image to run it.
        flags = mmap.MAP_PRIVATE | mmap.MAP_ANONYMOUS | 0x100000  # MAP_FIXED_NOREPLACE
        address = libc.mmap(BASE, length, 0, flags, -1, 0)
        self.assertEqual(address, BASE, f'mmap errno {ctypes.get_errno()}')
        try:
            for rva, kind, data in pages:
                va = BASE + rva
                rw = mmap.PROT_READ | mmap.PROT_WRITE
                self.assertEqual(libc.mprotect(va, PAGE, rw), 0)
                if data:
                    ctypes.memmove(va, bytes(data), len(data))
                prot = {'Code': mmap.PROT_READ | mmap.PROT_EXEC, 'Constant': mmap.PROT_READ, 'PrivateData': rw}
                self.assertEqual(libc.mprotect(va, PAGE, prot[kind]), 0)
            result = self.host.run_entry(BASE + entry, role)
            return result, self.host.run_entry(omega_base + ready, 0)
        finally:
            self.assertEqual(libc.munmap(BASE, length), 0)

    def test_cyclic_bindings_run_dependency_components_before_client(self):
        grants = [(name, path.read_bytes()) for name, path in self.files.items()]
        image = self.image(grants)
        # An unused grant must not occupy a slot, affect order, or be parsed.
        reordered = [(name.upper(), data) for name, data in reversed(grants)] + [('aardvark.dll', b'invalid PE')]
        self.assertEqual(image, self.image(reordered))
        self.assertEqual(self.run_entry(image, 71), (571, 3))

    def test_failed_attach_skips_later_initializers_and_client(self):
        grants = [(name, (self.reject if name == 'beta.dll' else path).read_bytes())
                  for name, path in self.files.items()]
        self.assertEqual(self.run_entry(self.image(grants), 71), (-1073741502, 0))  # STATUS_DLL_INIT_FAILED

    def test_missing_transitive_symbol_and_ambiguous_grants_are_rejected(self):
        grants = {name: path.read_bytes() for name, path in self.files.items()}
        grants['beta.dll'] = grants['beta.dll'].replace(b'\0LeafReady\0', b'\0GoneReady\0', 1)
        with self.assertRaisesRegex(ValueError, r'beta\.dll: unknown PE import name: leaf\.dll!GoneReady'):
            self.image(grants.items())
        with self.assertRaisesRegex(ValueError, r'duplicate PE DLL input: alpha\.dll'):
            self.image([*grants.items(), ('ALPHA.DLL', grants['alpha.dll'])])
        with self.assertRaisesRegex(ValueError, 'invalid PE import DLL name'):
            self.image([('../alpha.dll', grants['alpha.dll'])])

    def test_packager_does_not_search_next_to_exe_for_transitive_dll(self):
        args = [sys.executable, Path(__file__).with_name('package.py'), self.exe, self.ntdll, self.bridge]
        for name, path in self.files.items():
            if name != 'leaf.dll':
                args.extend(('--dll', f'{name}={path}'))
        missing = subprocess.run(args, cwd=self.work, capture_output=True, text=True)
        self.assertEqual(missing.returncode, 1)
        self.assertIn('beta.dll: unknown PE import DLL: leaf.dll', missing.stderr)
        self.assertEqual(missing.stdout, '')
        output = subprocess.run([*args, '--dll', f'leaf.dll={self.files["leaf.dll"]}'],
                                cwd=self.work, check=True, capture_output=True, text=True)
        entry, _ = self.image((name, path.read_bytes()) for name, path in self.files.items())
        self.assertIn(f'{{ Entry = {entry}<bytes>; Pages = [|', output.stdout)


if __name__ == '__main__':
    if len(sys.argv) != 4:
        sys.exit(__doc__)
    PeTest.paths = tuple(map(Path, sys.argv[1:]))
    unittest.main(argv=sys.argv[:1])
