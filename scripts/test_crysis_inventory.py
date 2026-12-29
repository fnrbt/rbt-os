"""Run with pefile on PYTHONPATH; RBT_NT_CACHE enables the genuine ReactOS PE tests."""
from contextlib import redirect_stderr, redirect_stdout
import io
import json
import os
from pathlib import Path
import shutil
import sys
import tempfile
import unittest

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
