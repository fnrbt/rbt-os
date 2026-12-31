"""Test the GUI PE profile: test_pe.py client.exe user32.dll WIN64.bin [RUNTIME.dll...].

The runtimes select the profile: d3d9.dll, d3d9.dll kernel32.dll (the SDK
Vertices sample), or d3d11.dll dxgi.dll.
"""

from pathlib import Path
from struct import pack_into, unpack_from
import sys
import unittest

sys.path.insert(0, str(Path(__file__).resolve().parents[1] / 'nt'))
from pe import BASE, D3D_LIMIT, LIMIT, load, load_win

PROFILES = ((), ('d3d9',), ('d3d9', 'kernel32'), ('d3d11', 'dxgi'))
SLOTS = {
    'd3d9': (0xe00000, D3D_LIMIT), 'd3d11': (0xe00000, D3D_LIMIT),
    'dxgi': (0xe80000, D3D_LIMIT), 'kernel32': (0xf00000, LIMIT),
}


def with_field(data, format, offset, value):
    """Replace one optional-header field."""
    pe, = unpack_from('<I', data, 0x3c)
    result = bytearray(data)
    pack_into(format, result, pe + 24 + offset, value)
    return bytes(result)


def with_subsystem(data, subsystem):
    return with_field(data, '<H', 68, subsystem)


def renamed(data, name, replacement):
    # A shorter replacement ends at its own terminator.
    start = data.index(name + b'\0')
    replacement = replacement.ljust(len(name), b'\0')
    assert len(replacement) == len(name)
    return data[:start] + replacement + data[start + len(name):]


class GuiPeTest(unittest.TestCase):
    paths = None

    @classmethod
    def setUpClass(cls):
        cls.exe, cls.dll, cls.bridge = (path.read_bytes() for path in cls.paths[:3])
        cls.runtimes = {path.stem: path.read_bytes() for path in cls.paths[3:]}
        cls.main = next(iter(cls.runtimes), None)
        cls.sample = 'kernel32' in cls.runtimes
        # A USER32 name the client imports, long enough for any replacement.
        cls.imported = b'UpdateWindow' if cls.sample else b'DestroyWindow'

    def bind(self, *, exe=None, dll=None, **runtimes):
        return load_win(exe or self.exe, dll or self.dll, self.bridge, **{**self.runtimes, **runtimes})

    def rejects(self, error, **changes):
        with self.subTest(error=error, changed=sorted(changes)):
            with self.assertRaisesRegex(ValueError, error):
                self.bind(**changes)

    def require_d3d(self):
        if not self.runtimes:
            self.skipTest('D3D profiles only')
        return self.runtimes[self.main]

    def test_profiles_require_their_own_subsystems(self):
        with self.assertRaisesRegex(ValueError, 'expected native PE32'):
            load(self.exe, self.dll, self.bridge)
        self.rejects('expected Windows GUI PE32', exe=with_subsystem(self.exe, 1))
        self.rejects('expected Windows GUI PE32', dll=with_subsystem(self.dll, 1))
        for name, data in self.runtimes.items():
            self.rejects('expected Windows GUI PE32', **{name: with_subsystem(data, 1)})

    def test_rejects_wrong_library_and_unknown_names(self):
        self.rejects('import DLL', exe=renamed(self.exe, b'user32.dll', b'kernel.dll'))
        self.rejects('export DLL', dll=renamed(self.dll, b'user32.dll', b'kernel.dll'))
        self.rejects('import name', exe=renamed(self.exe, self.imported, b'BadWindow'))
        self.rejects('export name', dll=renamed(self.dll, b'EndPaint', b'BadPaint'))

    def test_only_d3d_runtimes_may_exceed_64k(self):
        # Trailing file bytes are not mapped, so padding isolates the size limit.
        def padded(data, size):
            return data.ljust(size, b'\0')

        images = [('exe', self.exe, LIMIT), ('dll', self.dll, LIMIT)]
        images += [(name, data, SLOTS[name][1]) for name, data in self.runtimes.items()]
        for name, data, limit in images:
            self.assertEqual(self.bind(**{name: padded(data, limit - 1)}), self.bind())
            self.rejects('PE file size', **{name: padded(data, limit)})
            self.rejects('base or header bounds', **{name: with_field(data, '<I', 56, limit)})

    def test_images_occupy_disjoint_slots(self):
        _, pages = self.bind()
        offsets = [offset for offset, _, _ in pages]
        self.assertEqual(len(offsets), len(set(offsets)))
        # The EXE, USER32 and the bridge lie below; everything above has a slot.
        remaining = [offset for offset in offsets if offset >= LIMIT * 3]
        for name in self.runtimes:
            start, size = SLOTS[name]
            mapped = [offset for offset in remaining if start <= offset < start + size]
            self.assertTrue(mapped, name)
            remaining = [offset for offset in remaining if offset not in mapped]
        self.assertEqual(remaining, [])

    def test_fixed_runtimes_require_their_slot(self):
        self.require_d3d()
        for name, data in self.runtimes.items():
            wrong = SLOTS['dxgi' if name == self.main else self.main][0]
            self.rejects('preferred base differs', **{name: with_field(data, '<Q', 24, BASE + wrong)})

    def test_rejects_invalid_runtime_combinations(self):
        runtime = self.require_d3d()
        for names, error in (
            (('d3d9', 'd3d11'), 'mutually exclusive'),
            (('dxgi',), 'requires D3D11'),
            (('d3d9', 'dxgi'), 'requires D3D11'),
            (('kernel32',), 'requires D3D9'),
            (('d3d11', 'kernel32'), 'requires D3D9'),
        ):
            with self.subTest(names=names), self.assertRaisesRegex(ValueError, error):
                load_win(self.exe, self.dll, self.bridge, **dict.fromkeys(names, runtime))
        # One API's runtime cannot stand in for another's.
        other = 'd3d11' if self.main == 'd3d9' else 'd3d9'
        with self.assertRaises(ValueError):
            load_win(self.exe, self.dll, self.bridge, **{other: runtime})

    def test_rejects_ungranted_or_misdirected_imports(self):
        runtime = self.require_d3d()
        with self.assertRaises(ValueError):
            load_win(self.exe, self.dll, self.bridge)
        library, wrong_library, factory, wrong_factory = {
            'd3d9': (b'd3d9.dll', b'd3d8.dll', b'Direct3DCreate9', b'Direct3DCreate8'),
            'd3d11': (b'd3d11.dll', b'd3d10.dll',
                      b'D3D11CreateDeviceAndSwapChain', b'D3D10CreateDeviceAndSwapChain'),
        }[self.main]
        self.rejects('export DLL', **{self.main: renamed(runtime, library, wrong_library)})
        self.rejects('export name', **{self.main: renamed(runtime, factory, wrong_factory)})
        self.rejects('import DLL', **{self.main: renamed(runtime, b'user32.dll', b'kernel.dll')})
        self.rejects('import DLL', exe=renamed(self.exe, library, wrong_library))
        self.rejects('import name', exe=renamed(self.exe, factory, wrong_factory))
        # These names exist in USER32, but each belongs to only one importer.
        self.rejects('import name', exe=renamed(self.exe, self.imported, b'IsWindow'))
        self.rejects('import name', exe=renamed(self.exe, self.imported, b'RbtSubmitGpu'))
        self.rejects('import name', **{self.main: renamed(runtime, b'IsWindow', b'EndPaint')})

    def test_d3d11_private_entries_belong_to_dxgi(self):
        if 'dxgi' not in self.runtimes:
            self.skipTest('D3D11 profile only')
        d3d11, dxgi = self.runtimes['d3d11'], self.runtimes['dxgi']
        for private, unknown in (
            (b'RbtD3D11CreateSwapChain', b'RbtD3D11CreateSwapChair'),
            (b'RbtD3D11CreateSwapChainHwnd', b'RbtD3D11CreateSwapChainHwnx'),
            (b'RbtD3D11RegisterDxgi', b'RbtD3D11RegisterDxgj'),
        ):
            with self.subTest(private=private):
                self.rejects('import name', exe=renamed(self.exe, b'D3D11CreateDeviceAndSwapChain', private))
                self.rejects('export name', d3d11=renamed(d3d11, private, unknown))
                # DXGI imports exactly these private entries: not even a public D3D11 entry replaces one.
                self.rejects('import name', dxgi=renamed(dxgi, private, b'D3D11CreateDevice'))
        self.rejects('import DLL', dxgi=renamed(dxgi, b'd3d11.dll', b'user3.dll'))
        self.rejects('export DLL', dxgi=renamed(dxgi, b'dxgi.dll', b'dxgj.dll'))
        self.rejects('export name', dxgi=renamed(dxgi, b'CreateDXGIFactory1', b'CreateDXGIFactory9'))

    def test_sdk_sample_imports_are_exact(self):
        if not self.sample:
            self.skipTest('Vertices profile only')
        kernel32 = self.runtimes['kernel32']
        # The extended USER32 and KERNEL32 exist only together.
        with self.assertRaises(ValueError):
            load_win(self.exe, self.dll, self.bridge, d3d9=self.runtimes['d3d9'])
        self.rejects('export DLL', kernel32=renamed(kernel32, b'kernel32.dll', b'kernel31.dll'))
        self.rejects('export name', kernel32=renamed(kernel32, b'GetModuleHandleW', b'GetModuleHandleA'))
        self.rejects('import DLL', exe=renamed(self.exe, b'kernel32.dll', b'kernel31.dll'))
        self.rejects('import name', exe=renamed(self.exe, b'GetModuleHandleW', b'GetModuleHandleA'))
        # USER32 exports BeginPaint to other D3D clients, but the sample never uses it.
        self.rejects('import name', exe=renamed(self.exe, b'ShowWindow', b'BeginPaint'))


if __name__ == '__main__':
    GuiPeTest.paths = tuple(map(Path, sys.argv[1:]))
    if len(GuiPeTest.paths) < 3 or tuple(path.stem for path in GuiPeTest.paths[3:]) not in PROFILES:
        sys.exit(__doc__)
    unittest.main(argv=sys.argv[:1])
