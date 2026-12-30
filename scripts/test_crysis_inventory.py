"""Run with pefile on PYTHONPATH; RBT_NT_CACHE enables the genuine ReactOS PE tests."""
import base64
from contextlib import contextmanager, redirect_stderr, redirect_stdout
import hashlib
import io
import json
import os
from pathlib import Path
import shutil
import struct
import subprocess
import sys
import tempfile
import unittest
from unittest import mock

import pefile

sys.path.insert(0, str(Path(__file__).resolve().parent))
import crysis_inventory as ci  # noqa: E402

CACHE = os.environ.get('RBT_NT_CACHE')
OUT = Path(CACHE).resolve() / 'out' if CACHE else None
CALC = OUT / 'base/applications/calc/calc.exe' if OUT else None


def link(source, target):
    source = source.resolve()
    try:
        os.link(source, target)
    except OSError:
        shutil.copyfile(source, target)
    return target


@contextmanager
def fresh_native():
    """Let launch_profile import its own native.py, then put back whatever was loaded before.

    native.py reads NT_CAPDLLS when imported, so another test module's copy may not fit.
    """
    absent = object()
    previous = sys.modules.pop('native', absent)
    try:
        yield
    finally:
        sys.modules.pop('native', None)
        if previous is not absent:
            sys.modules['native'] = previous


class TempCase(unittest.TestCase):
    def setUp(self):
        temp = tempfile.TemporaryDirectory()
        self.addCleanup(temp.cleanup)
        self.root = Path(temp.name).resolve()


class LocateTest(TempCase):
    def install(self):
        bin64 = self.root / 'bIn64'
        bin64.mkdir()
        exe = bin64 / 'CRYSIS.exe'
        exe.touch()
        return bin64, exe

    def test_root_or_bin64(self):
        bin64, exe = self.install()
        for start in (self.root, bin64):
            self.assertEqual(ci.locate(start), (self.root, bin64, exe))

    def test_invalid_root(self):
        with self.assertRaises(ValueError):
            ci.locate(self.root)
        with redirect_stderr(io.StringIO()):
            self.assertEqual(ci.main([str(self.root)]), 2)
            self.assertEqual(ci.main([str(self.root / 'absent')]), 2)

    def test_ambiguous_exe(self):
        bin64, _ = self.install()
        other = bin64 / 'crysis.EXE'
        if other.exists():
            self.skipTest('case-insensitive filesystem')
        other.touch()
        with self.assertRaisesRegex(ValueError, 'ambiguous'):
            ci.locate(self.root)

    def test_symlink_exe(self):
        _, exe = self.install()
        real = exe.rename(self.root / 'real.exe')
        exe.symlink_to(real)
        with self.assertRaisesRegex(ValueError, 'symlink'):
            ci.locate(self.root)

    def test_invalid_pe(self):
        _, exe = self.install()
        exe.write_bytes(b'not a PE')
        with self.assertRaises(ValueError):
            ci.validate_exe(exe)


class AudioLookupTest(unittest.TestCase):
    def test_import_file_and_dynamic_evidence(self):
        def ok(symbol):
            return {'symbol': symbol, 'status': 'resolved'}

        gap = {'kind': 'ungranted-module', 'module': 'xaudio2_7.dll'}
        audio = ci.audio_lookup({
            'files': [{'path': '/g/Bin64/Crysis.exe', 'source': 'exe'},
                      {'path': '/g/Bin64/CrySoundSystem.dll', 'source': 'local'},
                      {'path': '/g/Bin64/Broken.dll', 'source': 'local', 'invalid': 'bad'},
                      {'path': '/p/dsound.dll', 'source': 'provider'},
                      {'path': '/p/winmm.dll', 'source': 'provider'},
                      {'path': '/p/helper.dll', 'source': 'provider'},
                      {'path': '/p/OpenAL32.dll', 'source': 'provider'}],
            'eager': {
                'modules': {'crysis.exe': '', 'winmm.dll': '', 'helper.dll': ''},
                'imports': {
                    'crysis.exe': {'winmm.dll': [ok('timeGetTime')]},
                    'helper.dll': {'openal32.dll': [ok('alGetError')],
                                   'kernel32.dll': [ok('LoadLibraryW')]}}},
            'delay_imports': {},
            'optional': {
                'modules': {'crysoundsystem.dll': ''},
                'imports': {'crysoundsystem.dll': {
                    'kernel32.dll': [ok('LoadLibraryA'), ok(7)],
                    'xaudio2_7.dll': [{'symbol': 1, 'status': 'missing', 'gap': gap},
                                      {'symbol': 2, 'status': 'missing', 'gap': gap}]}},
                'delay_imports': {}},
        })
        apis = audio['apis']
        self.assertEqual({name: row['status'] for name, row in apis.items()}, {
            'WinMM': 'imported', 'DirectSound': 'file-only', 'WASAPI': 'absent',
            'XAudio2': 'imported', 'OpenAL': 'imported-by-provider-only'})
        self.assertEqual(apis['WinMM']['imports'][0]['symbols'], {'resolved': ['timeGetTime']})
        self.assertEqual(apis['XAudio2']['imports'], [{
            'importer': 'crysoundsystem.dll', 'importer_source': 'local', 'reach': 'optional',
            'provider': 'xaudio2_7.dll', 'symbols': {'missing': [1, 2]}, 'gaps': [gap]}])
        self.assertIn('not a proven requirement', apis['DirectSound']['note'])
        self.assertEqual(audio['dynamic_lookups']['modules'],
                         {'crysoundsystem.dll': ['LoadLibraryA']})
        self.assertEqual(audio['uninspected_bin64'], ['broken.dll'])


def make_pe(path, imports=None, exports=(), *, delay=None, manifest=None, own_name=None, flags=None):
    """Write a synthetic AMD64 PE with one section. A dict of exports maps names to forwarders or None."""
    body, directories = bytearray(b'\xc3'), [(0, 0)] * 16  # Every real export is the RET at RVA 0x1000.
    exe = path.suffix.lower() == '.exe'

    def align():
        body.extend(bytes(-len(body) % 16))
        return 0x1000 + len(body)

    def put(data):
        rva = align()
        body.extend(data)
        return rva

    def thunks(symbols):
        return struct.pack(f'<{len(symbols) + 1}Q', *(
            1 << 63 | symbol if isinstance(symbol, int) else put(bytes(2) + symbol.encode() + b'\0')
            for symbol in symbols), 0)

    if imports:
        rows = b''
        for provider, symbols in imports.items():
            table = thunks(symbols)
            rows += struct.pack('<5I', put(table), 0, 0, put(provider.encode() + b'\0'), put(table))
        directories[1] = put(rows + bytes(20)), len(rows) + 20
    if delay:
        rows = b''
        for provider, symbols in delay.items():
            table = thunks(symbols)
            rows += struct.pack('<8I', 1, put(provider.encode() + b'\0'), 0, put(table), put(table), 0, 0, 0)
        directories[13] = put(rows + bytes(32)), len(rows) + 32
    if exports:
        exports = dict(sorted((exports if isinstance(exports, dict) else dict.fromkeys(exports)).items()))
        rva, count, strings = align(), len(exports), bytearray()

        def text(value):
            at = rva + 40 + 10 * count + len(strings)
            strings.extend(value.encode() + b'\0')
            return at

        module = text(own_name or path.name)
        addresses = [text(forwarder) if forwarder else 0x1000 for forwarder in exports.values()]
        block = struct.pack('<IIHH7I', 0, 0, 0, 0, module, 1, count, count,
                            rva + 40, rva + 40 + 4 * count, rva + 40 + 8 * count)
        block += struct.pack(f'<{count}I', *addresses) + struct.pack(f'<{count}I', *map(text, exports))
        block += struct.pack(f'<{count}H', *range(count)) + strings
        directories[0] = put(block), len(block)
    if manifest is not None:
        rva, level = align(), struct.pack('<IIHHHH', 0, 0, 0, 0, 0, 1)
        block = level + struct.pack('<II', 24, 1 << 31 | 24)
        block += level + struct.pack('<II', 1 if exe else 2, 1 << 31 | 48)
        block += level + struct.pack('<II', 1033, 72)
        block += struct.pack('<IIII', rva + 88, len(manifest), 0, 0) + manifest
        directories[2] = put(block), len(block)

    body.extend(bytes(-len(body) % 0x1000))
    header = bytearray(0x400)
    header[:2] = b'MZ'
    struct.pack_into('<I', header, 0x3c, 0x80)
    flags = (0x22 if exe else 0x2022) if flags is None else flags
    struct.pack_into('<4sHHIIIHH', header, 0x80, b'PE\0\0', 0x8664, 1, 0, 0, 0, 0xf0, flags)
    struct.pack_into('<H14xIIQII', header, 0x98, 0x20b, 0x1000, 0x1000,
                     0x140000000 if exe else 0x180000000, 0x1000, 0x200)
    struct.pack_into('<II4xH', header, 0x98 + 56, 0x1000 + len(body), 0x400, 2)
    struct.pack_into('<I32I', header, 0x98 + 108, 16, *(value for entry in directories for value in entry))
    struct.pack_into('<8sIIIIIIHHI', header, 0x188, b'.data', len(body), 0x1000, len(body), 0x400,
                     0, 0, 0, 0, 0xe0000060)
    path.write_bytes(header + body)
    return path


IDENTITY = ('type="win32" name="Microsoft.VC80.CRT" version="8.0.50727.762" '
            'processorArchitecture="amd64" publicKeyToken="1fc8b3b9a1e18e3b"')
ASSEMBLY = '<assembly xmlns="urn:schemas-microsoft-com:asm.v1" manifestVersion="1.0">{}</assembly>'
MANIFEST = ('<?xml version="1.0" encoding="UTF-8" standalone="yes"?>\n' + ASSEMBLY.format(
    f'<noInheritable/><assemblyIdentity {IDENTITY}/><file name="msvcr80.dll"/>'
    '<file name="msvcp80.dll"/><file name="msvcm80.dll"/>'))


def requesting(identity=IDENTITY):
    return ASSEMBLY.format('<dependency><dependentAssembly><assemblyIdentity '
                           f'{identity}/></dependentAssembly></dependency>').encode()


def file_entry(attributes='', content=''):
    """Return the manifest with these additions to its msvcr80.dll entry."""
    return MANIFEST.replace('<file name="msvcr80.dll"/>', f'<file name="msvcr80.dll" {attributes}>{content}</file>')


def digest_element(value, method='http://www.w3.org/2000/09/xmldsig#sha1',
                   transform='urn:schemas-microsoft-com:HashTransforms.Identity'):
    return ('<v2:hash xmlns:v2="urn:schemas-microsoft-com:asm.v2" xmlns:d="http://www.w3.org/2000/09/xmldsig#">'
            f'<d:Transforms><d:Transform Algorithm="{transform}"/></d:Transforms>'
            f'<d:DigestMethod Algorithm="{method}"/><d:DigestValue>{value}</d:DigestValue></v2:hash>')


class LaunchCase(TempCase):
    """A synthetic install, private grants and desktop projection that pass."""
    NTDLL = (*ci.ACTIVATION_EXPORTS['ntdll.dll'], 'RtlSleep')

    def setUp(self):
        super().setUp()
        self.game, self.grants, self.system = (self.root / name for name in ('game', 'grants', 'system'))
        self.bin64 = self.game / 'Bin64'
        for directory in (self.bin64, self.grants, self.system):
            directory.mkdir(parents=True)
        for name in ci.CLIENT_IMAGES:
            if name.startswith('cry'):
                self.client(name)
        self.exe = make_pe(self.bin64 / 'crysis.exe', {
            'msvcr80.dll': ['malloc', 'free'], 'MSVCP80.dll': ['cerr'], 'dbghelp.dll': ['SymInitialize']},
            manifest=requesting())
        self.client('cryrenderd3d9.dll', {'d3d9.dll': ['Direct3DCreate9'], 'd3dx9_34.dll': ['D3DXCreateTexture']})
        self.client('crysoundsystem.dll', {'fmod_event64.dll': ['Create'], 'fmod_event_net64.dll': ['Create']})
        for name in ('fmod_event64.dll', 'fmod_event_net64.dll'):
            make_pe(self.bin64 / name, {'fmodex64.dll': ['Init']}, ['Create'])
        make_pe(self.bin64 / 'fmodex64.dll', {'kernel32.dll': ['Sleep']}, ['Init'])

        self.dlls = [
            make_pe(self.grants / 'msvcr80.dll', {'kernel32.dll': ['Sleep']}, ['malloc', 'free']),
            make_pe(self.grants / 'msvcp80.dll', {'msvcr80.dll': ['malloc']}, ['cerr']),
            make_pe(self.grants / 'dbghelp.dll', None, ['SymInitialize']),
            make_pe(self.grants / 'd3d9.dll', None, ['Direct3DCreate9']),
            make_pe(self.grants / 'd3dx9_34.dll', None, ['D3DXCreateTexture']),
        ]
        self.manifest = self.grants / 'Microsoft.VC80.CRT.manifest'
        self.manifest.write_text(MANIFEST)
        # What only a system DLL's delay import or unused forwarder lacks is optional.
        self.projected = [
            make_pe(self.system / 'ntdll.dll', None, self.NTDLL),
            make_pe(self.system / 'kernel32.dll', None,
                    {'CreateActCtxW': None, 'Sleep': 'ntdll.RtlSleep', 'Old': 'gone.Old'},
                    delay={'absent.dll': ['Optional']}),
        ]

    def client(self, name, imports=None, manifest=None, **options):
        return make_pe(self.bin64 / name, {'msvcr80.dll': ['malloc'], 'kernel32.dll': ['Sleep'], **(imports or {})},
                       ['CreateInterface'], manifest=requesting() if manifest is None else manifest, **options)


class LaunchGateTest(LaunchCase):
    """The passing launch, then one defect at a time."""
    def gate(self, room=100, reactos=()):
        return ci.launch_gate(self.game, self.bin64, self.exe, self.dlls, self.manifest,
                              self.projected, room, reactos)

    def blocked(self, kind, module=None, **options):
        """Return the only finding, which must be of this kind and module."""
        report = self.gate(**options)
        self.assertEqual(report['status'], 'blocked')
        self.assertEqual([(row['kind'], row.get('module')) for row in report['findings']], [(kind, module)])
        return report['findings'][0]

    def test_complete_launch_passes(self):
        report = self.gate()
        self.assertEqual((report['findings'], report['status']), ([], 'passed'))
        names = {Path(path).name for path in report['private_dlls']}
        self.assertEqual(names, set(ci.CLIENT_IMAGES) - {'crysis.exe'} | {path.name for path in self.dlls})
        self.assertEqual(report['system_modules'], ['kernel32.dll', 'ntdll.dll'])
        self.assertEqual(report['expected_from_system'], ['kernel32.dll'])
        self.assertEqual(report['absent_likely_runtime_dlls'], [])
        self.assertEqual(report['system_optional_gaps'], ['absent.dll', 'gone'])
        self.assertEqual(report['imports']['exe'], {'dbghelp.dll': 1, 'msvcp80.dll': 1, 'msvcr80.dll': 2})
        # All game images with the EXE. The malloc that they share counts once.
        self.assertEqual(report['imports']['game_modules'], {
            'd3d9.dll': 1, 'd3dx9_34.dll': 1, 'dbghelp.dll': 1, 'fmod_event64.dll': 1, 'fmod_event_net64.dll': 1,
            'fmodex64.dll': 1, 'kernel32.dll': 1, 'msvcp80.dll': 1, 'msvcr80.dll': 2})
        self.assertEqual(report['manifest'], str(self.manifest))
        self.assertEqual(report['activation']['files']['msvcm80.dll'], {'granted': False, 'digest': None})
        self.assertTrue(report['unverified'])
        json.dumps(report)

    def test_missing_grant_symbol_and_forwarder(self):
        path = self.dlls.pop(2)
        finding = self.blocked('ungranted-module', 'dbghelp.dll')
        self.assertEqual(finding['required_by'], ['crysis.exe needs dbghelp.dll!SymInitialize'])
        self.dlls.append(path)
        make_pe(path, None, ['Other'])
        self.assertEqual(self.blocked('missing-export', 'dbghelp.dll')['symbol'], 'SymInitialize')
        make_pe(path, None, {'SymInitialize': 'elsewhere.SymInitialize'})
        self.blocked('ungranted-module', 'elsewhere')
        # Nothing imports this forwarder, but it belongs to a selected image.
        make_pe(path, None, {'SymInitialize': None, 'Unused': 'elsewhere.Unused'})
        self.assertEqual(self.blocked('ungranted-module', 'elsewhere')['required_by'],
                         ['dbghelp.dll forwards Unused to elsewhere.Unused'])

    def test_absent_explicit_file_is_invalid_input(self):
        self.dlls[2].unlink()
        with self.assertRaises(FileNotFoundError):
            self.gate()

    def test_delay_import_does_not_grant_a_local_file(self):
        local = make_pe(self.bin64 / 'helper.dll', None, ['Help'])
        self.client('crygame.dll', delay={'helper.dll': ['Help']})
        self.assertEqual(self.blocked('ungranted-module', 'helper.dll')['in_install'], str(local))
        self.assertNotIn(str(local), self.gate()['private_dlls'])
        self.dlls.append(local)
        self.assertEqual(self.gate()['findings'], [])

    def test_spooler_must_be_an_unambiguous_user_dll(self):
        spooler = self.grants / 'winspool.drv'
        self.dlls.append(spooler)
        make_pe(spooler, exports=['OpenPrinterW'], flags=0x22)
        self.blocked('not-a-dll', spooler.name)
        make_pe(spooler, exports=['OpenPrinterW'], own_name='other.dll')
        self.blocked('unapproved-substitution', spooler.name)
        make_pe(spooler, exports=['OpenPrinterW'])
        with spooler.open('r+b') as file:
            file.seek(0x98 + 68)  # Optional header Subsystem.
            file.write(struct.pack('<H', 1))  # IMAGE_SUBSYSTEM_NATIVE
        self.blocked('unsupported-subsystem', spooler.name)
        make_pe(spooler, exports=['OpenPrinterW'])
        local = make_pe(self.bin64 / 'WinSpool.DRV', exports=['OpenPrinterW'])
        with self.assertRaisesRegex(ValueError, 'ambiguous DLL winspool.drv'):
            self.gate()
        spooler.unlink()
        spooler.symlink_to(local)
        with self.assertRaisesRegex(ValueError, 'symlink'):
            self.gate()

    def test_client_images_must_be_selected(self):
        self.client('crysoundsystem.dll', {'fmod_event64.dll': ['Create']})
        finding = self.blocked('missing-client-image', 'fmod_event_net64.dll')
        self.assertEqual(finding['in_install'], str(self.bin64 / 'fmod_event_net64.dll'))
        self.dlls.append(self.bin64 / 'fmod_event_net64.dll')
        self.assertEqual(self.gate()['findings'], [])
        (self.bin64 / 'crynetwork.dll').unlink()
        self.assertIsNone(self.blocked('missing-client-image', 'crynetwork.dll')['in_install'])
        self.client('crynetwork.dll')
        (self.bin64 / 'crygame.dll').unlink()
        self.blocked('missing-client-image', 'crygame.dll')
        self.assertEqual(self.gate()['absent_likely_runtime_dlls'], ['crygame.dll'])

    def test_client_image_from_elsewhere(self):
        (self.bin64 / 'cryfont.dll').unlink()
        self.dlls.append(make_pe(self.grants / 'cryfont.dll', None, ['CreateInterface']))
        self.assertIn('Bin64', self.blocked('unapproved-substitution', 'cryfont.dll')['reason'])

    def test_local_runtime_needs_a_grant(self):
        for index, name in enumerate(('msvcr80.dll', 'msvcp80.dll', 'dbghelp.dll')):
            with self.subTest(name):
                granted = self.dlls[index]
                self.dlls[index] = link(granted, self.bin64 / name)
                self.assertEqual(self.gate()['findings'], [])
                local = self.dlls.pop(index)
                self.assertEqual(self.blocked('ungranted-local-dll', name)['path'], str(local))
                local.unlink()
                self.dlls.insert(index, granted)

    def test_invalid_client_image(self):
        (self.bin64 / 'crynetwork.dll').write_bytes(b'not a PE')
        self.blocked('invalid-image', 'crynetwork.dll')
        self.client('crynetwork.dll', flags=0x22)
        self.blocked('not-a-dll', 'crynetwork.dll')

    def test_desktop_projection(self):
        spare = make_pe(self.system / 'spare.dll', None, ['Spare'])
        self.projected.append(spare)
        self.assertEqual(self.gate()['findings'], [])
        make_pe(self.bin64 / 'Spare.dll', None, ['Spare'])
        self.blocked('desktop-provider-collision', 'spare.dll')
        (self.bin64 / 'Spare.dll').unlink()
        spare.unlink()
        self.blocked('missing-system-provider', 'spare.dll')

    def test_unprojected_file_beside_system_is_not_used(self):
        self.dlls.pop(2)
        make_pe(self.system / 'dbghelp.dll', None, ['SymInitialize'])
        self.blocked('ungranted-module', 'dbghelp.dll')

    def test_boot_volume_room(self):
        files = len(ci.CLIENT_IMAGES) + len(self.dlls) + 1
        self.assertEqual(self.gate(room=files)['findings'], [])
        finding = self.blocked('boot-volume-file-limit', room=files - 1)
        self.assertEqual((finding['files'], finding['available']), (files, files - 1))

    def test_substitutions(self):
        self.assertIn('ReactOS', self.blocked('unapproved-substitution', 'd3d9.dll',
                                              reactos=(self.grants,))['reason'])
        make_pe(self.dlls[4], None, ['D3DXCreateTexture'], own_name='d3dx9_43.dll')
        self.assertIn('d3dx9_43.dll', self.blocked('unapproved-substitution', 'd3dx9_34.dll')['reason'])
        make_pe(self.dlls[4], None, ['D3DXCreateTexture'])
        # Being in the install does not vouch for a renamed or anonymous file.
        helper = make_pe(self.bin64 / 'helper.dll', None, ['Help'], own_name='other.dll')
        self.dlls.append(helper)
        self.assertIn('other.dll', self.blocked('unapproved-substitution', 'helper.dll')['reason'])
        make_pe(helper)
        self.assertIn('no export table', self.blocked('unapproved-substitution', 'helper.dll')['reason'])

    def test_ambiguous_or_relative_grant(self):
        make_pe(self.bin64 / 'dbghelp.dll', None, ['SymInitialize'])
        with self.assertRaisesRegex(ValueError, 'ambiguous DLL dbghelp.dll'):
            self.gate()
        self.dlls[2] = Path('dbghelp.dll')
        with self.assertRaisesRegex(ValueError, 'must be absolute'):
            self.gate()

    def test_manifest_contents(self):
        for old, new, reason in (
                ('8.0.50727.762', '8.0.50608.0', 'version'), ('"amd64"', '"x86"', 'processorarchitecture'),
                ('1fc8b3b9a1e18e3b', '0' * 16, 'publickeytoken'), ('"win32"', '"win64"', 'type'),
                ('Microsoft.VC80.CRT', 'Microsoft.VC90.CRT', 'name'), ('asm.v1', 'asm.v3', 'assembly manifest'),
                ('<file name="msvcp80.dll"/>', '<file name="msvcr80.dll"/>', 'duplicate'),
                ('<file name="msvcp80.dll"/>', '<file name="msvcp80.dll" loadFrom="x"/>', 'loadFrom'),
                ('type="win32"', 'type="win32" TYPE="win32"', "ambiguous attribute 'TYPE'"),
                ('<file name="msvcp80.dll"/>', '<file name="msvcp80.dll" hash="0" Hash="1"/>',
                 "ambiguous attribute 'Hash'"),
                ('<noInheritable/>', '<dependency/>', 'depend'), ('</assembly>', '', 'XML'),
                ('<assembly ', '<!DOCTYPE assembly [<!ENTITY a "b">]><assembly ', 'document type')):
            with self.subTest(reason):
                self.manifest.write_text(MANIFEST.replace(old, new))
                self.assertIn(reason, self.blocked('invalid-crt-manifest')['reason'])
        self.manifest.write_text(MANIFEST.replace('<file name="msvcp80.dll"/>', ''))
        self.blocked('unbound-crt-file', 'msvcp80.dll')

    def test_manifest_grant(self):
        path, self.manifest = self.manifest, None
        self.blocked('missing-crt-manifest', ci.CRT_MANIFEST)
        self.manifest = path.rename(path.with_name('other.manifest'))
        self.assertIn('must be named', self.blocked('invalid-crt-manifest')['reason'])
        self.manifest = Path('Microsoft.VC80.CRT.manifest')
        with self.assertRaisesRegex(ValueError, 'must be absolute'):
            self.gate()

    def test_manifest_and_exe_request_are_required_without_crt_imports(self):
        imports = {'cryrenderd3d9.dll': {'d3d9.dll': ['Direct3DCreate9']},
                   'crysoundsystem.dll': {'fmod_event64.dll': ['Create'], 'fmod_event_net64.dll': ['Create']}}
        for name in ci.CLIENT_IMAGES:
            if name.startswith('cry') and name != 'crysis.exe':
                make_pe(self.bin64 / name, imports.get(name), ['CreateInterface'])
        self.dlls = [self.dlls[3]]
        make_pe(self.exe, manifest=requesting())
        report = self.gate()
        self.assertEqual(report['findings'], [])
        self.assertEqual(report['activation']['consumers'], {'crysis.exe': {'files': [], 'own_request': True}})

        for embedded in (None, ASSEMBLY.format('').encode()):
            with self.subTest(embedded=embedded):
                make_pe(self.exe, manifest=embedded)
                self.assertEqual(self.blocked('missing-crt-request', 'crysis.exe')['needs'], [])
        path, self.manifest = self.manifest, None
        self.assertEqual([(row['kind'], row['module']) for row in self.gate()['findings']],
                         [('missing-crt-request', 'crysis.exe'), ('missing-crt-manifest', ci.CRT_MANIFEST)])
        make_pe(self.exe, manifest=requesting())
        self.blocked('missing-crt-manifest', ci.CRT_MANIFEST)
        self.manifest = path
        self.manifest.write_text(MANIFEST.replace('8.0.50727.762', '8.0.50608.0'))
        self.blocked('invalid-crt-manifest')
        self.manifest.write_text(MANIFEST)
        make_pe(self.projected[0], None, ['RtlSleep'])
        self.blocked('missing-activation-support', 'ntdll.dll')

    def test_manifest_digests(self):
        data = self.dlls[0].read_bytes()
        sha1, sha256 = hashlib.sha1(data), hashlib.sha256(data)
        encoded = base64.b64encode(sha1.digest()).decode()
        wrong = base64.b64encode(bytes(20)).decode()
        legacy = f'hash="{sha1.hexdigest().upper()}" hashalg="SHA1"'
        xmlenc = 'http://www.w3.org/2001/04/xmlenc#sha256'
        for attributes, content in (
                (legacy, ''), (f'hash="{sha256.hexdigest()}" hashalg="SHA256"', ''),
                ('', digest_element(f' {encoded[:9]}\n{encoded[9:]} ')), (legacy, digest_element(encoded)),
                ('', digest_element(base64.b64encode(sha256.digest()).decode(), xmlenc))):
            with self.subTest(attributes=attributes, content=content):
                self.manifest.write_text(file_entry(attributes, content))
                report = self.gate()
                self.assertEqual(report['findings'], [])
                self.assertEqual(report['activation']['files']['msvcr80.dll']['digest'], 'match')
        for kind, attributes, content in (
                ('crt-digest-mismatch', f'hash="{"0" * 40}" hashalg="SHA1"', ''),
                ('crt-digest-mismatch', '', digest_element(wrong)),
                ('crt-digest-mismatch', legacy, digest_element(wrong)),  # One match does not excuse the other.
                ('unverifiable-crt-digest', f'hash="{"0" * 32}" hashalg="MD5"', ''),
                ('unverifiable-crt-digest', f'hash="{"0" * 39}" hashalg="SHA1"', ''),
                ('unverifiable-crt-digest', 'hash=""', ''),
                ('unverifiable-crt-digest', 'hashalg="SHA1"', ''),
                ('unverifiable-crt-digest', '', digest_element(encoded[:-1])),
                ('unverifiable-crt-digest', '', digest_element('*' + encoded)),
                ('unverifiable-crt-digest', '', digest_element(encoded, xmlenc)),
                ('unverifiable-crt-digest', '', digest_element(encoded, 'urn:unknown')),
                ('unverifiable-crt-digest', '', digest_element(encoded, transform='urn:unknown')),
                ('unverifiable-crt-digest', legacy, '<hash/>')):
            with self.subTest(kind, attributes=attributes, content=content):
                self.manifest.write_text(file_entry(attributes, content))
                self.blocked(kind, 'msvcr80.dll')

    def test_digest_of_an_ungranted_file_is_not_checked(self):
        self.manifest.write_text(MANIFEST.replace('"msvcm80.dll"', f'"msvcm80.dll" hash="{"0" * 40}"'))
        report = self.gate()
        self.assertEqual(report['findings'], [])
        self.assertEqual(report['activation']['files']['msvcm80.dll'], {'granted': False, 'digest': None})

    def test_consumer_requests(self):
        for kind, manifest in (
                ('missing-crt-request', ASSEMBLY.format('').encode()),
                ('mismatched-crt-request', requesting(IDENTITY.replace('50727.762', '50608.0'))),
                ('invalid-embedded-manifest', requesting(IDENTITY + ' Version="8.0.50727.762"')),
                ('invalid-embedded-manifest', b'<assembly')):
            with self.subTest(kind):
                self.client('crynetwork.dll', manifest=manifest)
                self.blocked(kind, 'crynetwork.dll')
        self.client('crynetwork.dll')
        make_pe(self.bin64 / 'fmodex64.dll', None, ['Init'],
                manifest=requesting(IDENTITY.replace('VC80.CRT', 'VC80.MFC')))
        self.blocked('unsupported-assembly-request', 'fmodex64.dll')

    def test_missing_activation_support(self):
        make_pe(self.projected[0], None, ['RtlSleep'])
        finding = self.blocked('missing-activation-support', 'ntdll.dll')
        self.assertEqual(finding['symbols'], list(ci.ACTIVATION_EXPORTS['ntdll.dll']))

    def test_forwarded_activation_support(self):
        def forward(target):
            make_pe(self.projected[1], None, {'CreateActCtxW': target, 'Sleep': 'ntdll.RtlSleep'})

        forward('ntdll.RtlSleep')
        self.assertEqual(self.gate()['findings'], [])
        for target, reason in (('gone.CreateActCtxW', 'ungranted-module'), ('ntdll.Absent', 'missing-export')):
            with self.subTest(target):
                forward(target)
                finding = self.blocked('missing-activation-support', 'kernel32.dll')
                self.assertEqual(finding['symbols'], ['CreateActCtxW'])
                self.assertEqual(finding['unresolved_forwarders']['CreateActCtxW']['kind'], reason)


class PreflightCase(LaunchCase):
    """The real command, with a synthetic split cache as the desktop projection."""
    def setUp(self):
        super().setUp()
        self.cache = self.root / 'cache'
        self.cache.mkdir()
        (self.cache / 'pefile.whl').symlink_to(Path(pefile.__file__).resolve().parent)
        fixtures = {path.name: path for path in self.projected}
        with fresh_native():
            system, _, _ = ci.launch_profile(self.cache, self.cache / 'engine-amd64')
        self.projected = {path.name: path for path in system}
        for name, path in self.projected.items():
            path.parent.mkdir(parents=True, exist_ok=True)
            if name in fixtures:
                shutil.copyfile(fixtures[name], path)
            else:
                make_pe(path, None, ['Export'])

    def preflight(self, code):
        """Return the report, or the error text for exit status 2."""
        command = [sys.executable, '-B', str(Path(ci.__file__).with_name('crysis.py')), str(self.game),
                   '--cache', str(self.cache), '--preflight', '--manifest', str(self.manifest)]
        for path in self.dlls:
            command += ['--dll', str(path)]
        env = {name: value for name, value in os.environ.items() if name != 'RBT_ENGINE_CACHE'}
        done = subprocess.run(command, env=env, stdin=subprocess.DEVNULL, capture_output=True, text=True, timeout=60)
        self.assertEqual(done.returncode, code, done.stdout + done.stderr)
        return done.stderr if code == 2 else json.loads(done.stdout)


class PreflightCommandTest(PreflightCase):
    def test_complete_launch_passes(self):
        report = self.preflight(0)
        self.assertEqual((report['status'], report['findings']), ('passed', []))
        self.assertEqual({Path(path).name for path in report['private_dlls']},
                         set(ci.CLIENT_IMAGES) - {'crysis.exe'} | {path.name for path in self.dlls})
        files = report['boot_volume_files']
        self.assertEqual(files['needed'], len(report['private_dlls']) + 2)  # The EXE and the manifest.
        self.assertLessEqual(files['needed'], files['available'])
        self.assertLess(files['available'], files['media_file_max'])
        self.assertIn('unverified', files['note'])

    def test_explicit_spooler_resolves_private_setupapi_delay(self):
        name, symbol = 'winspool.drv', 'GetPrintProcessorDirectoryW'
        spooler = make_pe(self.bin64 / 'WinSpool.DRV', exports=[symbol])
        make_pe(self.projected['kernel32.dll'], exports={'CreateActCtxW': None, 'Sleep': 'ntdll.RtlSleep'},
                delay={name: ['OpenPrinterW']})
        optional = self.preflight(0)
        self.assertIn(name, optional['system_optional_gaps'])
        self.assertNotIn(str(spooler), optional['private_dlls'])

        self.dlls.append(make_pe(self.grants / 'setupapi.dll', exports=['SetupCloseFileQueue'],
                                 delay={name: [symbol]}))
        missing = self.preflight(1)
        self.assertEqual(missing['findings'], [{
            'kind': 'ungranted-module', 'module': name,
            'required_by': [f'setupapi.dll needs {name}!{symbol}']}])
        self.assertNotIn(str(spooler), missing['private_dlls'])
        self.dlls.append(spooler)
        self.assertIn(str(spooler), self.preflight(0)['private_dlls'])

        make_pe(spooler, exports=['OpenPrinterW'])
        self.assertEqual([(row['kind'], row['module'], row['symbol']) for row in self.preflight(1)['findings']],
                         [('missing-export', name, symbol)])

    def test_unsupported_driver_grants_are_invalid(self):
        for name in ('other.drv', 'winspool.sys', 'otherwinspool.drv'):
            with self.subTest(name=name):
                self.dlls.append(make_pe(self.grants / name, exports=['OpenPrinterW']))
                self.assertIn('--dll is not a DLL file', self.preflight(2))
                self.dlls.pop()

    def test_system_import_does_not_grant_a_local_file(self):
        helper = make_pe(self.bin64 / 'helper.dll', None, ['Help'])
        make_pe(self.projected['kernel32.dll'], {'helper.dll': ['Help']},
                {'CreateActCtxW': None, 'Sleep': 'ntdll.RtlSleep'})
        report = self.preflight(1)
        self.assertEqual([(row['kind'], row['module']) for row in report['findings']],
                         [('ungranted-module', 'helper.dll')])
        self.assertEqual(report['findings'][0]['required_by'], ['kernel32.dll needs helper.dll!Help'])
        self.assertEqual(report['findings'][0]['in_install'], str(helper))
        self.assertNotIn(str(helper), report['private_dlls'])

    def test_fifo_manifest_is_rejected_without_reading_it(self):
        self.manifest.unlink()
        os.mkfifo(self.manifest)
        self.assertIn('not a regular file', self.preflight(2))


class LaunchProfileTest(TempCase):
    def test_split_client_whatever_the_environment_says(self):
        engine = self.root / 'engine'
        with mock.patch.dict(os.environ, {'NT_CAPDLLS': '1', 'RBT_ENGINE_CACHE': '/elsewhere'}):
            os.environ.pop('RBT_NT_DESKTOP_SPLIT', None)
            before = dict(os.environ)
            with fresh_native():
                system, room, limit = ci.launch_profile(self.root, engine)
            self.assertEqual(dict(os.environ), before)
        self.assertTrue(all(path.is_relative_to(engine / 'client-amd64') for path in system))
        names = {path.name for path in system}
        self.assertLessEqual({'ntdll.dll', 'kernel32.dll', 'shell32.dll'}, names)
        self.assertTrue(names.isdisjoint({'rbtcap.dll', 'dbghelp.dll', 'winmm.dll'}))
        self.assertGreater(room, 0)
        self.assertGreater(limit, room)


@unittest.skipUnless(CALC and CALC.is_file(), 'needs RBT_NT_CACHE with a built calc.exe')
class GenuineTest(TempCase):
    def setUp(self):
        super().setUp()
        self.providers = [(OUT / path).resolve() for path in ci.closure.KERNEL32_ARTIFACTS]
        self.bin64 = self.root / 'Bin64'
        self.bin64.mkdir()
        self.exe = link(CALC, self.bin64 / 'Crysis.exe')

    def test_missing_providers(self):
        report = ci.inventory(self.exe)
        imports = report['eager']['imports']['crysis.exe']
        self.assertIn('kernel32.dll', imports)
        for rows in imports.values():
            for row in rows:
                self.assertEqual(row['status'], 'missing')
                self.assertEqual(row['gap']['kind'], 'ungranted-module')
        self.assertTrue(report['eager']['gaps'])
        self.assertEqual(report['eager']['hypothetical_placement_errors'], [])

    def test_resolves_actual_exports(self):
        report = ci.inventory(self.exe, providers=self.providers)
        modules, imports = report['eager']['modules'], report['eager']['imports']
        exports = {}
        for name in ('kernel32.dll', 'ntdll.dll'):
            with pefile.PE(modules[name]) as pe:
                table = exports[name] = {}
                for symbol in pe.DIRECTORY_ENTRY_EXPORT.symbols:
                    table[symbol.ordinal] = symbol.address
                    if symbol.name:
                        table[symbol.name.decode()] = symbol.address
        rows = imports['crysis.exe']['kernel32.dll'] + imports['kernel32.dll']['ntdll.dll']
        self.assertTrue(rows)
        for row in rows:
            self.assertEqual(row['status'], 'resolved', row)
            if row['module'] in exports:
                self.assertEqual(row['rva'], exports[row['module']][row['export']], row)

    def test_unreached_local_is_optional(self):
        link(self.providers[0], self.bin64 / 'Unreached_Local.dll')
        before = ci.inventory(self.exe)
        report = ci.crysis_report(self.root)
        name = 'unreached_local.dll'
        self.assertEqual(report['eager'], before['eager'])
        self.assertEqual(report['optional']['unreached_local'], [name])
        rows = report['optional']['imports'][name]['ntdll.dll']
        self.assertTrue(all(row['status'] == 'missing' for row in rows))

    def test_local_copy_of_desktop_provider_blocks_launch(self):
        desktop = self.providers[0]

        def collisions():
            report = ci.crysis_report(self.root, desktop=[desktop])
            return [b['module'] for b in report['launch_blockers'] if b['kind'] == 'desktop-provider-collision']

        self.assertEqual(collisions(), [])
        link(desktop, self.bin64 / desktop.name.upper())
        self.assertEqual(collisions(), [desktop.name.lower()])

    def test_cli_reports_gaps(self):
        output = io.StringIO()
        with redirect_stdout(output):
            self.assertEqual(ci.main([str(self.root)]), 1)
        self.assertTrue(json.loads(output.getvalue())['eager']['gaps'])

    def test_validate_exe(self):
        ci.validate_exe(self.exe)
        with self.assertRaisesRegex(ValueError, 'non-DLL'):
            ci.validate_exe(self.providers[0])


if __name__ == '__main__':
    unittest.main()
