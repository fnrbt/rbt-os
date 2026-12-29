"""Run with pefile on PYTHONPATH. All inputs are synthetic; cabextract is never run."""
import base64
from contextlib import redirect_stderr, redirect_stdout
import hashlib
import io
import json
import os
from pathlib import Path
import struct
import subprocess
import sys
import unittest
from unittest import mock

sys.path.insert(0, str(Path(__file__).resolve().parent))
import crysis_inventory as ci  # noqa: E402
import crysis_vc80 as vc80  # noqa: E402
import test_crysis_inventory as fixtures  # noqa: E402

VERSION = 8, 0, 50727, 762
REDIST = b'synthetic redistributable'
SUFFIX = '.8.0.50727.762.844EFBA7_1C24_93B2_FF1F_C8B3B9A1E18E'


def version_resource(version):
    major, minor, build, revision = version
    fixed = struct.pack('<13I', 0xfeef04bd, 0x10000, major << 16 | minor, build << 16 | revision, *[0] * 9)
    return struct.pack('<3H', 40 + len(fixed), len(fixed), 0) + 'VS_VERSION_INFO\0'.encode('utf-16-le') + bytes(2) + fixed


def entry(name, data):
    return f'<file name="{name}" hash="{hashlib.sha1(data).hexdigest()}" hashalg="SHA1"/>'


class Vc80Test(fixtures.TempCase):
    def setUp(self):
        super().setUp()
        self.build = self.root / 'build'
        self.build.mkdir()
        self.redist = self.root / 'vcredist_x64.exe'
        self.redist.write_bytes(REDIST)
        self.inventory = self.root / 'report.json'
        self.temp = self.root / 'temp'
        self.temp.mkdir()
        self.members = {'VCREDI~2.EXE': b'inner', 'vcredist.msi': b'msi'}
        self.dll('msvcr80.dll', ['free', 'malloc'])
        self.dll('msvcp80.dll', ['cerr'])
        self.manifest()
        self.code, self.commands = 0, []

        names = ci.CLIENT_IMAGES
        self.report = {
            'files': [{'path': f'/game/Bin64/{name}', 'source': 'exe' if name == 'crysis.exe' else 'local',
                       'machine': 'IMAGE_FILE_MACHINE_AMD64'} for name in names],
            'eager': {'modules': dict.fromkeys(names[:9], ''),
                      'imports': {'crysis.exe': {'msvcr80.dll': [{'symbol': 'malloc'}]},
                                  'helper.dll': {'msvcr80.dll': [{'symbol': 'NotForAClientImage'}],
                                                 'msvcm80.dll': [{'symbol': 'NotForAClientImage'}]}}},
            'delay_imports': {'cryaction.dll': {'msvcr80.dll': [{'symbol': 'free'}]}},
            'optional': {'modules': dict.fromkeys(names[9:], ''),
                         'imports': {'crysystem.dll': {'msvcp80.dll': [{'symbol': 'cerr'}]}},
                         'delay_imports': {'fmodex64.dll': {'msvcp80.dll': [{'symbol': 1}]}}},
        }

    def dll(self, name, exports, version=VERSION, machine=None, **options):
        """Make this the archive's DLL, turning make_pe's manifest resource into a version resource."""
        path = fixtures.make_pe(self.build / name, None, exports,
                                manifest=None if version is None else version_resource(version), **options)
        data = path.read_bytes()
        if version is not None:
            manifest_type = struct.pack('<II', 24, 1 << 31 | 24)
            self.assertEqual(data.count(manifest_type), 1)
            data = data.replace(manifest_type, struct.pack('<II', 16, 1 << 31 | 24))
        if machine is not None:
            data = data[:0x84] + struct.pack('<H', machine) + data[0x86:]
        self.members[name + SUFFIX] = data

    def manifest(self, **entries):
        """Declare a matching digest for each DLL, except for entries given by stem."""
        text = fixtures.MANIFEST
        for name in vc80.DLLS:
            text = text.replace(f'<file name="{name}"/>',
                                entries.get(Path(name).stem) or entry(name, self.members[name + SUFFIX]))
        self.members['manifest' + SUFFIX] = text.encode()

    def cabextract(self, command, *, stdout, **_):
        *_, member, archive = command
        self.assertEqual(Path(archive).parent.parent, self.temp)
        self.assertEqual(Path(archive).parent.stat().st_mode & 0o777, 0o700)
        parent = {'VCREDI~2.EXE': REDIST, 'vcredist.msi': b'inner'}.get(member, b'msi')
        self.assertEqual(Path(archive).read_bytes(), parent)
        self.commands.append(member)
        stdout.write(self.members[member])
        return subprocess.CompletedProcess(command, self.code, stderr=b'synthetic failure')

    def run_main(self, code):
        """Return the report, or the error text for exit status 2. No run may leave a file behind."""
        if self.report is not None:
            self.inventory.write_text(json.dumps(self.report))
        before = set(self.root.rglob('*'))
        out, err = io.StringIO(), io.StringIO()
        with mock.patch.multiple(vc80, REDIST_SIZE=len(REDIST), REDIST_SHA256=hashlib.sha256(REDIST).hexdigest()), \
                mock.patch.object(vc80.subprocess, 'run', self.cabextract), \
                mock.patch.object(vc80.tempfile, 'tempdir', str(self.temp)), \
                redirect_stdout(out), redirect_stderr(err):
            result = vc80.main(['--redist', str(self.redist), '--inventory', str(self.inventory)])
        self.assertEqual(result, code, out.getvalue() + err.getvalue())
        self.assertEqual(set(self.root.rglob('*')), before)
        if code == 2:
            self.assertEqual(out.getvalue(), '')
            return err.getvalue()
        return json.loads(out.getvalue())

    def blocked(self, name='msvcr80.dll'):
        """Return the evidence for one DLL of a blocked run."""
        report = self.run_main(1)
        self.assertEqual(report['status'], 'blocked')
        return report['dlls'][name]

    def invalid(self, reason):
        """Expect invalid input that is refused before anything is extracted."""
        self.commands.clear()
        self.assertIn(reason, self.run_main(2))
        self.assertEqual(self.commands, [])

    def test_report(self):
        report = self.run_main(0)
        self.assertEqual(report['status'], 'verified')
        self.assertTrue(report['unverified'])
        self.assertEqual(report['source'], {'sha256': hashlib.sha256(REDIST).hexdigest()})
        self.assertEqual(report['manifest'], {
            'sha256': hashlib.sha256(self.members['manifest' + SUFFIX]).hexdigest(),
            'identity': ci.CRT_IDENTITY, 'problems': []})
        for name, row in report['dlls'].items():
            data = self.members[name + SUFFIX]
            self.assertEqual(row, {
                'sha256': hashlib.sha256(data).hexdigest(), 'machine': 'IMAGE_FILE_MACHINE_AMD64',
                'version': '8.0.50727.762', 'internal_name': name, 'required_symbols': 2, 'missing_symbols': [],
                'declared_digests': [{'source': 'hash attribute', 'algorithm': 'sha1',
                                      'value': hashlib.sha1(data).hexdigest()}],
                'digest': 'match', 'problems': []})
        self.assertEqual(self.commands, ['VCREDI~2.EXE', 'vcredist.msi', *(
            name + SUFFIX for name in ('manifest', 'msvcr80.dll', 'msvcp80.dll'))])

    def test_imports_are_counted_once(self):
        self.report['optional']['imports']['crygame.dll'] = {'msvcr80.dll': [{'symbol': 'malloc'}] * 2}
        self.assertEqual(self.run_main(0)['dlls']['msvcr80.dll']['required_symbols'], 2)

    def test_missing_symbols(self):
        self.dll('msvcr80.dll', ['other'])
        self.manifest()
        self.report['delay_imports']['cryaction.dll']['msvcr80.dll'].append({'symbol': 9})
        row = self.blocked()
        self.assertEqual((row['required_symbols'], row['missing_symbols']), (3, [9, 'free', 'malloc']))
        self.assertEqual(row['digest'], 'match')

    def test_legacy_hash_mismatch_blocks_despite_matching_dsig(self):
        entries, actual = {}, {}
        for name in vc80.DLLS:
            digest = hashlib.sha1(self.members[name + SUFFIX])
            actual[name] = digest.hexdigest()
            dsig = fixtures.digest_element(base64.b64encode(digest.digest()).decode())
            entries[Path(name).stem] = f'<file name="{name}" hash="{"0" * 40}" hashalg="SHA1">{dsig}</file>'
        self.manifest(**entries)
        report = self.run_main(1)
        self.assertEqual((report['status'], report['manifest']['problems']), ('blocked', []))
        for name, row in report['dlls'].items():
            self.assertEqual((row['digest'], row['missing_symbols']), ('no match', []))
            self.assertEqual(row['declared_digests'], [
                {'source': 'hash attribute', 'algorithm': 'sha1', 'value': '0' * 40},
                {'source': 'DigestValue', 'algorithm': 'sha1', 'value': actual[name]}])
            self.assertEqual(row['problems'], [{
                'kind': 'crt-digest-mismatch',
                'reason': f'hash attribute is {"0" * 40}, but the file has sha1 {actual[name]}'}])

    def test_digest_must_be_declared_and_supported(self):
        for element, digest, declared, kind in (
                ('<file name="msvcr80.dll"/>', 'not declared', [], 'undeclared-crt-digest'),
                ('<file name="msvcr80.dll" hash="0" hashalg="MD5"/>', 'unverifiable', None, 'unverifiable-crt-digest'),
                ('<noInheritable/>', None, [], 'unbound-crt-file')):
            with self.subTest(kind):
                self.manifest(msvcr80=element)
                row = self.blocked()
                self.assertEqual((row['digest'], row['declared_digests']), (digest, declared))
                self.assertEqual([problem['kind'] for problem in row['problems']], [kind])

    def test_wrong_manifest(self):
        member = 'manifest' + SUFFIX
        self.members[member] = self.members[member].replace(b'50727.762', b'50608.0')
        report = self.run_main(1)
        self.assertIsNone(report['manifest']['identity'])
        problem, = report['manifest']['problems']
        self.assertEqual(problem['kind'], 'invalid-crt-manifest')
        self.assertIn('version', problem['reason'])
        self.assertEqual(report['dlls']['msvcr80.dll']['missing_symbols'], [])

    def test_wrong_dll(self):
        for reason, options in (('file version is 8.0.50727.42', {'version': (8, 0, 50727, 42)}),
                                ('file version is None', {'version': None}),
                                ('expected AMD64', {'machine': 0x14c}),
                                ('not an executable DLL', {'flags': 0x22}),
                                ('calls it msvcr90.dll', {'own_name': 'msvcr90.dll'})):
            with self.subTest(reason):
                self.dll('msvcr80.dll', ['free', 'malloc'], **options)
                self.manifest()
                row = self.blocked()
                self.assertIn(reason, '; '.join(problem['reason'] for problem in row['problems']))
                self.assertEqual(row['machine'], 'IMAGE_FILE_MACHINE_I386' if 'machine' in options
                                 else 'IMAGE_FILE_MACHINE_AMD64')
        self.members['msvcr80.dll' + SUFFIX] = b'not a PE'
        self.manifest()
        row = self.blocked()
        self.assertEqual((row['machine'], row['missing_symbols']), (None, ['free', 'malloc']))

    def test_redist_is_pinned(self):
        for data in (REDIST[:-1], REDIST[:-1] + b'!', REDIST + b'!'):
            with self.subTest(data):
                self.redist.write_bytes(data)
                self.invalid('exceeds' if len(data) > len(REDIST) else 'not the expected')

    def test_special_files(self):
        for name in ('redist', 'inventory'):
            with self.subTest(name):
                path = getattr(self, name)
                self.run_main(0)
                self.report = None  # Leave the saved inventory as it is.
                real = path.rename(self.root / 'real')
                path.symlink_to(real)
                self.invalid('symlink')
                path.unlink()
                os.mkfifo(path)
                self.invalid('not a regular file')
                path.unlink()
                self.invalid('No such file')
                real.rename(path)

    def test_inventory_must_cover_every_client_image(self):
        row = self.report['files'][3]
        name = Path(row['path']).name
        for change in ({'source': 'provider'}, {'invalid': 'synthetic'}, {'machine': 'IMAGE_FILE_MACHINE_I386'}):
            with self.subTest(change):
                self.report['files'][3] = row | change
                self.invalid(name)
        self.report['files'][3] = row
        del self.report['eager']['modules'][name]
        self.invalid(name)

    def test_unsupported_crt_import(self):
        for table in (self.report['eager']['imports'], self.report['optional']['delay_imports']):
            with self.subTest(table=table):
                table.setdefault('crysis.exe', {})['msvcm80.dll'] = [{'symbol': 1}]
                self.invalid('unsupported client import of msvcm80.dll')
                del table['crysis.exe']['msvcm80.dll']

    def test_malformed_symbol_equal_to_a_valid_one(self):
        rows = self.report['optional']['delay_imports']['fmodex64.dll']['msvcp80.dll']
        for symbol in (True, 1.0):
            with self.subTest(symbol=symbol):
                rows[1:] = [{'symbol': symbol}]
                self.invalid('invalid msvcp80.dll symbols')

    def test_invalid_inventory(self):
        rows = self.report['eager']['imports']['crysis.exe']['msvcr80.dll']
        for symbol in ('', None, True, 1.5, -1, 0x10000):
            with self.subTest(symbol=symbol):
                rows[0]['symbol'] = symbol
                self.invalid('invalid msvcr80.dll symbols')
        rows[0]['symbol'] = 'malloc'
        self.report['optional'].update(imports={}, delay_imports={})
        self.invalid('no client import of msvcp80.dll')
        for self.report in ([], {'status': 'passed', 'findings': []}):
            self.invalid('not a saved crysis_inventory.py report')
        self.report = None
        self.inventory.write_text('{')
        self.invalid('not a saved crysis_inventory.py report')

    def test_failed_extraction(self):
        self.code = 1
        self.assertIn('synthetic failure', self.run_main(2))
        self.assertEqual(self.commands, ['VCREDI~2.EXE'])
        self.code = 0
        self.members['msvcp80.dll' + SUFFIX] = b''
        self.assertIn('did not extract msvcp80.dll', self.run_main(2))
        with mock.patch.object(self, 'cabextract', side_effect=FileNotFoundError('no cabextract')):
            self.assertIn('no cabextract', self.run_main(2))


if __name__ == '__main__':
    unittest.main()
