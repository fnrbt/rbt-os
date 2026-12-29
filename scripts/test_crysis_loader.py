"""Check the Crysis preflight and the engine's packing against genuinely linked PEs.

Run with pefile on PYTHONPATH. Needs clang and an lld-link that can merge manifests.
The harmless images are only read, never executed, and nothing bootable is built.

    Crysis.exe -> CryInput.dll -> xinput1_3.dll (by ordinal only)
               -> CryRenderD3D9.dll -> d3d9.dll
                                    -> d3dx9_34.dll -> d3dhelper.dll (through forwarders only)

The D3D9, D3DX and XInput names and the XInput ordinals are real. The graph is synthetic:
the real d3dx9_34.dll need not forward anything, nor the real renderer import all of this.
"""
from contextlib import redirect_stdout
import io
from pathlib import Path
import shutil
import struct
import subprocess
import sys
import tempfile
import unittest

import pefile

sys.path.insert(0, str(Path(__file__).resolve().parent))
import test_crysis_inventory as fixtures  # noqa: E402

ci = fixtures.ci
PAGE = 4096
READ_ONLY, EXECUTABLE = 1, 2  # Page kinds in the engine's page map.

# Each leaf returns its own constant, so its code identifies it without any export
# table. Each pointer needs a DIR64 fixup when the image moves.
SOURCES = {
    'helper': '''
        int HelperCreate(void) { return 0x11c0de01; }
        int HelperTexture(void) { return 0x11c0de02; }
        int (*Relocated)(void) = HelperCreate;''',
    'd3d9': '''
        int Direct3DCreate9(void) { return 0x11c0de03; }
        int (*Relocated)(void) = Direct3DCreate9;''',
    'd3dx9': '''
        int NotExported(void) { return 0x11c0de07; }  /* Every export is a forwarder. */
        int (*Relocated)(void) = NotExported;''',
    'xinput': '''
        int XInputGetState(void) { return 0x11c0de04; }
        int XInputSetState(void) { return 0x11c0de05; }
        int XInputGetCapabilities(void) { return 0x11c0de06; }
        int (*Relocated)(void) = XInputGetState;''',
    'input': '''
        __declspec(dllimport) int XInputGetState(void), XInputSetState(void), XInputGetCapabilities(void);
        int PollInput(void) { return XInputGetState() + XInputSetState() + XInputGetCapabilities(); }
        int (*Relocated)(void) = PollInput;''',
    'render': '''
        __declspec(dllimport) int Direct3DCreate9(void), D3DXCreateBuffer(void), D3DXCreateTexture(void);
        int RenderFrame(void) { return Direct3DCreate9() + D3DXCreateBuffer() + D3DXCreateTexture(); }
        int (*Relocated)(void) = RenderFrame;''',
    'crysis': '''
        __declspec(dllimport) int PollInput(void), RenderFrame(void);
        int Start(void) { return PollInput() + RenderFrame(); }
        int (*Relocated)(void) = Start;''',
}
HELPER_DEF = 'HelperCreate @12', 'HelperTexture @77 NONAME'
D3DX9_DEF = 'D3DXCreateBuffer=d3dhelper.HelperCreate', 'D3DXCreateTexture=d3dhelper.#77'
XINPUT_DEF = 'XInputGetState @2 NONAME', 'XInputSetState @3 NONAME', 'XInputGetCapabilities @4 NONAME'


def returns(value):
    return b'\xb8' + struct.pack('<I', value) + b'\xc3'  # mov eax, value; ret


# What the sources and definitions above say each (provider, symbol) import reaches:
# the final module, its export, the forwarders on the way, and the code there.
RESOLVED = {
    'cryinput.dll': {
        ('xinput1_3.dll', 2): ('xinput1_3.dll', 2, [], returns(0x11c0de04)),
        ('xinput1_3.dll', 3): ('xinput1_3.dll', 3, [], returns(0x11c0de05)),
        ('xinput1_3.dll', 4): ('xinput1_3.dll', 4, [], returns(0x11c0de06))},
    'cryrenderd3d9.dll': {
        ('d3d9.dll', 'Direct3DCreate9'): ('d3d9.dll', 'Direct3DCreate9', [], returns(0x11c0de03)),
        ('d3dx9_34.dll', 'D3DXCreateBuffer'): (
            'd3dhelper.dll', 'HelperCreate', ['d3dhelper.HelperCreate'], returns(0x11c0de01)),
        ('d3dx9_34.dll', 'D3DXCreateTexture'): ('d3dhelper.dll', 77, ['d3dhelper.#77'], returns(0x11c0de02))},
}
IMPORTS = {'crysis.exe': [('cryinput.dll', 'PollInput'), ('cryrenderd3d9.dll', 'RenderFrame')],
           **{name: list(rows) for name, rows in RESOLVED.items()}}
# The EXE is first, as it must be when staging.
IMAGES = ('Crysis.exe', 'CryInput.dll', 'CryRenderD3D9.dll', 'd3d9.dll', 'd3dx9_34.dll', 'xinput1_3.dll',
          'd3dhelper.dll')
LINKED = {name.lower() for name in IMAGES}
# Who is left wanting without each helper export.
NEEDS_CREATE = ['cryrenderd3d9.dll needs d3dx9_34.dll!D3DXCreateBuffer',
                'd3dx9_34.dll forwards D3DXCreateBuffer to d3dhelper.HelperCreate']
NEEDS_TEXTURE = ['cryrenderd3d9.dll needs d3dx9_34.dll!D3DXCreateTexture',
                 'd3dx9_34.dll forwards D3DXCreateTexture to d3dhelper.#77']


def build(work):
    """Link every image once, as VARIANT/NAME below work."""
    def run(*command):
        done = subprocess.run(command, cwd=work, stdin=subprocess.DEVNULL, capture_output=True, text=True, timeout=60)
        if done.returncode:
            raise RuntimeError(f'{" ".join(command)}\n{done.stdout}{done.stderr}')

    def compile_c(name, output, target='x86_64'):
        run('clang', f'--target={target}-pc-windows-msvc', '-ffreestanding', '-fno-stack-protector', '-O2',
            '-Wall', '-Wextra', '-Werror', '-c', f'{name}.c', '-o', output)

    def link(variant, name, *options, machine='x64', subsystem='windows'):
        (work / variant).mkdir(exist_ok=True)
        run('lld-link', '/nologo', f'/machine:{machine}', f'/subsystem:{subsystem}', '/nodefaultlib', '/dynamicbase',
            '/nxcompat', '/timestamp:0', f'/out:{variant}/{name}', *options)

    def dll(variant, name, exports, *options, **settings):
        stem = f'{variant}-{Path(name).stem}'
        (work / f'{stem}.def').write_text('\n'.join(('EXPORTS', *exports, '')))
        link(variant, name, '/dll', '/noentry', f'/def:{stem}.def', f'/implib:{stem}.lib', *options, **settings)

    def exe(variant, manifest='vc80.manifest', resource=1, **settings):
        link(variant, 'Crysis.exe', '/entry:Start', f'/manifest:embed,id={resource}', '/manifestuac:no',
             f'/manifestinput:{manifest}', 'crysis.obj', 'good-CryInput.lib', 'good-CryRenderD3D9.lib', **settings)

    for name, source in SOURCES.items():
        (work / f'{name}.c').write_text(source + '\n')
        compile_c(name, f'{name}.obj')
    compile_c('helper', 'helper32.obj', 'i686')
    (work / 'vc80.manifest').write_bytes(fixtures.requesting())
    (work / 'old.manifest').write_bytes(fixtures.requesting(fixtures.IDENTITY.replace('50727.762', '50608.0')))

    dll('good', 'd3dhelper.dll', HELPER_DEF, '/manifest:no', 'helper.obj')
    dll('good', 'd3d9.dll', ['Direct3DCreate9'], '/manifest:no', 'd3d9.obj')
    dll('good', 'd3dx9_34.dll', D3DX9_DEF, '/manifest:no', 'd3dx9.obj')
    dll('good', 'xinput1_3.dll', XINPUT_DEF, '/manifest:no', 'xinput.obj')
    for name, export, *inputs in (('CryInput.dll', 'PollInput', 'input.obj', 'good-xinput1_3.lib'),
                                  ('CryRenderD3D9.dll', 'RenderFrame', 'render.obj', 'good-d3d9.lib',
                                   'good-d3dx9_34.lib')):
        dll('good', name, [export], '/manifest:embed,id=2', '/manifestuac:no', '/manifestinput:vc80.manifest', *inputs)
    exe('good')

    # One defect each.
    dll('stale', 'd3dhelper.dll', ('OldCreate=HelperCreate @12', 'HelperTexture @78 NONAME'), '/manifest:no', 'helper.obj')
    # Every ordinal is explicit, or the linker could assign the missing 4 to another export.
    dll('stale', 'xinput1_3.dll', (*XINPUT_DEF[:2], 'XInputGetCapabilities @14 NONAME'), '/manifest:no', 'xinput.obj')
    dll('i386', 'd3dhelper.dll', HELPER_DEF, '/manifest:no', '/safeseh:no', 'helper32.obj', machine='x86')
    dll('native', 'd3dhelper.dll', HELPER_DEF, '/manifest:no', 'helper.obj', subsystem='native')
    exe('native', subsystem='native')
    exe('identity', manifest='old.manifest')
    exe('resource', resource=2)


@unittest.skipUnless(shutil.which('clang') and shutil.which('lld-link'), 'needs clang and lld-link')
class LinkedLoaderTest(fixtures.PreflightCase):
    @classmethod
    def setUpClass(cls):
        temp = tempfile.TemporaryDirectory()
        cls.addClassCleanup(temp.cleanup)
        cls.work = Path(temp.name).resolve()
        build(cls.work)
        ci._engine_path()
        with fixtures.fresh_native(), ci._environment(NT_CAPDLLS=None, NT_PUZZLES=None):
            import native
        cls.native = native

    def setUp(self):
        super().setUp()
        for name in IMPORTS:
            (self.bin64 / name).unlink()  # The linked files differ in case.
        self.images = [self.install(name) for name in IMAGES]
        self.exe, self.helper = self.bin64 / 'Crysis.exe', self.grants / 'd3dhelper.dll'
        # d3d9.dll and d3dx9_34.dll replaced placeholders that are already granted.
        self.dlls += [self.grants / 'xinput1_3.dll', self.helper]

    def install(self, name, variant='good'):
        target = (self.bin64 if name.startswith('Cry') else self.grants) / name
        shutil.copyfile(self.work / variant / name, target)
        return target

    def blocked(self, *expected):
        """Require exactly these (kind, module, symbol) findings and return them."""
        report = self.preflight(1)
        self.assertEqual(report['status'], 'blocked')
        self.assertCountEqual([(row['kind'], row['module'], row.get('symbol')) for row in report['findings']], expected)
        return report['findings']

    def pack(self, sources, manifest):
        """Stage, plan, project and pack as native._pack_gui does. Return (records, pages, directory)."""
        native = self.native
        stage = Path(tempfile.mkdtemp(dir=self.root))
        pages, directory, offset = {}, b'', native.ENGINE_FILES
        with redirect_stdout(io.StringIO()):
            names = native._stage_external(sources, stage, ())
            records = native._plan_native(stage, names, names, {}, native.EXTERNAL_LIMIT, external=names,
                                          reserved=native._system_gaps(stage, {}))
            for index, name in enumerate(names):
                raw = native._project_external(name, (stage / name).read_bytes(), records[name], pages, dll=index > 0)
                entry, offset = native._pack_raw_file(pages, name, raw, offset, records[name]['base'] - native.BASE)
                directory += entry
        native._check_data((manifest,), records)
        raw = native._read_data(manifest, native.ENGINE_FILES_END - offset)
        entry, _ = native._pack_raw_file(pages, manifest.name, raw, offset, 0)
        return records, pages, directory + entry

    def read(self, pages, offset, size, kind):
        """Return packed bytes, requiring every page they touch to be of this kind."""
        first = offset & -PAGE
        found = [pages[at] for at in range(first, offset + size, PAGE)]
        self.assertEqual({page[0] for page in found}, {kind})
        return b''.join(bytes(page[1]) for page in found)[offset - first:][:size]

    def moved(self, original, base):
        """Relocate a linked file independently of the engine."""
        output = bytearray(original)
        with pefile.PE(data=original) as pe:
            opt = pe.OPTIONAL_HEADER
            self.assertNotEqual(opt.ImageBase, base)
            slots = [reloc.rva for block in pe.DIRECTORY_ENTRY_BASERELOC for reloc in block.entries if reloc.type == 10]
            self.assertTrue(slots)
            for rva in slots:
                at = pe.get_offset_from_rva(rva)
                value, = struct.unpack_from('<Q', original, at)
                struct.pack_into('<Q', output, at, value - opt.ImageBase + base)
            struct.pack_into('<Q', output, opt.get_field_absolute_offset('ImageBase'), base)
            struct.pack_into('<I', output, opt.get_field_absolute_offset('CheckSum'), 0)
        return bytes(output)

    def test_imports_reach_the_intended_code(self):
        local = [path for path in self.images if path.parent == self.bin64 and path != self.exe]
        eager = ci.inventory(self.exe, local, [path for path in self.images if path.parent == self.grants])['eager']
        self.assertEqual(eager['gaps'], [])
        self.assertEqual(eager['modules'].keys(), LINKED)
        self.assertEqual(eager['imports'].keys(), IMPORTS.keys())
        for importer, providers in eager['imports'].items():
            rows = [((provider, row['symbol']), row) for provider, found in providers.items() for row in found]
            self.assertCountEqual([key for key, _ in rows], IMPORTS[importer])
            self.assertEqual({row['status'] for _, row in rows}, {'resolved'})
            if importer not in RESOLVED:
                continue  # The EXE reaches code that is no constant leaf.
            actual = {}
            for key, row in rows:
                with pefile.PE(eager['modules'][row['module']], fast_load=True) as pe:
                    code = pe.get_data(row['rva'], 6)
                actual[key] = row['module'], row['export'], row.get('forwarders', []), code
            self.assertEqual(actual, RESOLVED[importer])

    def test_preflight_selection_packs_read_only(self):
        originals = {path: path.read_bytes() for path in (*self.images, self.manifest)}
        report = self.preflight(0)
        self.assertEqual((report['status'], report['findings']), ('passed', []))
        self.assertEqual(report['imports']['exe'], {'cryinput.dll': 1, 'cryrenderd3d9.dll': 1})
        for name in IMPORTS:  # Manifest resource 1 in the EXE, 2 in the DLLs.
            self.assertEqual(report['activation']['consumers'][name], {'files': [], 'own_request': True})

        # The other selected images are placeholders that no engine could map.
        selected = [Path(path) for path in (report['exe'], *report['private_dlls'])]
        sources = [path for path in selected if path.name.lower() in LINKED]
        manifest = Path(report['manifest'])
        self.assertEqual({*sources, manifest}, originals.keys())
        records, pages, directory = self.pack(sources, manifest)

        native = self.native
        files = list(struct.iter_unpack('<IIII96s', directory))
        self.assertEqual([entry[4].decode('utf-16le').rstrip('\0') for entry in files],
                         [*(path.name.lower() for path in sources), 'Microsoft.VC80.CRT.manifest'])
        for path, (offset, size, image_rva, reserved, _) in zip((*sources, manifest), files):
            name, expected = path.name.lower(), originals[path]
            with self.subTest(name):
                if path == manifest:
                    self.assertEqual(image_rva, 0)  # Never an image.
                else:
                    base = records[name]['base']
                    self.assertEqual(image_rva, base - native.BASE)
                    expected = self.moved(expected, base)
                self.assertEqual((size, reserved), (len(expected), 0))
                padded = (size + PAGE - 1) & -PAGE
                self.assertEqual(self.read(pages, offset, padded, READ_ONLY), expected.ljust(padded, b'\0'))
                if name in IMPORTS:
                    self.check_unsnapped(pages, image_rva, originals[path],
                                         [symbol for _, symbol in IMPORTS[name]])

        for importer, resolved in RESOLVED.items():
            patches = {(patch['provider'], patch['symbol']): patch['target'] for patch in records[importer]['imports']}
            self.assertEqual(patches.keys(), resolved.keys())
            for key, (module, _, _, code) in resolved.items():
                self.assertEqual(patches[key]['module'], module)
                self.assertEqual(self.read(pages, patches[key]['va'] - native.BASE, len(code), EXECUTABLE), code)
        self.assertEqual({path: path.read_bytes() for path in originals}, originals)

    def check_unsnapped(self, pages, image_rva, original, expected):
        """Require a mapped read-only IAT that still names exactly the expected imports."""
        with pefile.PE(data=original, fast_load=True) as pe:
            directory = pe.OPTIONAL_HEADER.DATA_DIRECTORY[12]
            iat = self.read(pages, image_rva + directory.VirtualAddress, directory.Size, READ_ONLY)
            self.assertEqual(iat, pe.get_data(directory.VirtualAddress, directory.Size))
            thunks = [thunk for thunk, in struct.iter_unpack('<Q', iat) if thunk]
            symbols = [thunk & 0xffff if thunk >> 63 else pe.get_string_at_rva(thunk + 2).decode() for thunk in thunks]
        self.assertCountEqual(symbols, expected)

    def test_ungranted_helper_is_not_searched_for(self):
        # It stays beside d3dx9_34.dll, and also appears beside a projected system DLL.
        self.dlls.remove(self.helper)
        shutil.copyfile(self.helper, self.projected['kernel32.dll'].with_name(self.helper.name))
        finding, = self.blocked(('ungranted-module', 'd3dhelper', None))
        self.assertCountEqual(finding['required_by'], NEEDS_CREATE + NEEDS_TEXTURE)

    def test_defective_images_block(self):
        for variant, name, expected in (
                ('stale', 'd3dhelper.dll', {
                    ('missing-export', 'd3dhelper.dll', 'HelperCreate'): {'required_by': NEEDS_CREATE},
                    ('missing-export', 'd3dhelper.dll', 77): {'required_by': NEEDS_TEXTURE}}),
                ('stale', 'xinput1_3.dll', {
                    ('missing-export', 'xinput1_3.dll', 4): {'required_by': ['cryinput.dll needs xinput1_3.dll!4']}}),
                ('i386', 'd3dhelper.dll', {('invalid-image', 'd3dhelper.dll', None): {
                    'reason': 'expected AMD64 PE32+', 'required_by': NEEDS_CREATE + NEEDS_TEXTURE}}),
                ('identity', 'Crysis.exe', {('mismatched-crt-request', 'crysis.exe', None): {
                    'reason': "version is '8.0.50608.0', not '8.0.50727.762'"}}),
                ('resource', 'Crysis.exe', {('missing-crt-request', 'crysis.exe', None): {'needs': []}})):
            with self.subTest(variant, name=name):
                self.install(name, variant)
                try:
                    for finding in self.blocked(*expected):
                        fields = expected[finding['kind'], finding['module'], finding.get('symbol')]
                        for field, value in fields.items():
                            check = self.assertCountEqual if field == 'required_by' else self.assertEqual
                            check(finding[field], value)
                finally:
                    self.install(name)

    def test_native_subsystem_blocks_as_in_the_engine(self):
        for name in ('Crysis.exe', 'd3dhelper.dll'):
            with self.subTest(name):
                self.install(name, 'native')
                try:
                    finding, = self.blocked(('unsupported-subsystem', name.lower(), None))
                    with self.assertRaises(ValueError) as caught:
                        self.pack(self.images, self.manifest)
                finally:
                    self.install(name)
                self.assertEqual(finding['reason'], str(caught.exception))
                self.assertEqual(finding['reason'], f'{name.lower()}: expected a GUI or CUI image, '
                                                    'not IMAGE_SUBSYSTEM_NATIVE')


if __name__ == '__main__':
    unittest.main()
