"""Wildcard-architecture CRT requests at the AMD64 launch gate. Run with pefile on PYTHONPATH."""
from pathlib import Path
import sys
import unittest

sys.path.insert(0, str(Path(__file__).resolve().parent))
import crysis_inventory as ci  # noqa: E402
from test_crysis_inventory import (  # noqa: E402
    ASSEMBLY, IDENTITY, MANIFEST, LaunchCase, file_entry, make_pe, requesting)

# Spelled out, so that no replacement can silently leave amd64 behind.
WILDCARD = ('type="win32" name="Microsoft.VC80.CRT" version="8.0.50727.762" '
            'processorArchitecture="*" publicKeyToken="1fc8b3b9a1e18e3b"')
COMMON_CONTROLS = ('type="win32" name="Microsoft.Windows.Common-Controls" version="6.0.0.0" '
                   'processorArchitecture="*" publicKeyToken="6595b64144ccf1df" language="*"')
EXE, DLL = 'crysis.exe', 'crynetwork.dll'


class WildcardArchitectureTest(LaunchCase):
    def embed(self, name, manifest, imports=None):
        """Rewrite a CRT consumer with this embedded manifest, or none."""
        path = self.exe if name == EXE else self.bin64 / name
        make_pe(path, {'msvcr80.dll': ['malloc'], **(imports or {})},
                () if name == EXE else ['CreateInterface'], manifest=manifest)

    def gate(self):
        return ci.launch_gate(self.game, self.bin64, self.exe, self.dlls, self.manifest, self.projected, 100)

    def assert_passes(self):
        report = self.gate()
        self.assertEqual((report['findings'], report['status']), ([], 'passed'))
        return report

    def blocked(self, kind, module=None):
        """Return the only finding, which must be of this kind and module."""
        report = self.gate()
        self.assertEqual(report['status'], 'blocked')
        self.assertEqual([(row['kind'], row.get('module')) for row in report['findings']], [(kind, module)])
        return report['findings'][0]

    def test_exe_and_dll_requests_accept_wildcard(self):
        for consumers in ((EXE,), (DLL,), (EXE, DLL)):
            with self.subTest(consumers=consumers):
                for name in (EXE, DLL):
                    self.embed(name, requesting(WILDCARD if name in consumers else IDENTITY))
                report = self.assert_passes()
                for name in consumers:
                    self.assertTrue(report['activation']['consumers'][name]['own_request'])

    def test_common_controls_request_stays_blocked(self):
        self.projected.append(make_pe(self.system / 'comctl32.dll', None, ['InitCommonControlsEx']))
        imports = {'comctl32.dll': ['InitCommonControlsEx']}
        # The import itself resolves, so only the assembly request can block.
        self.embed(EXE, requesting(WILDCARD), imports)
        self.assertIn('comctl32.dll', self.assert_passes()['system_modules'])

        for identities in ((COMMON_CONTROLS, WILDCARD), (WILDCARD, COMMON_CONTROLS)):
            with self.subTest(first=identities[0]):
                self.embed(EXE, ASSEMBLY.format(''.join(
                    f'<dependency><dependentAssembly><assemblyIdentity {identity}/></dependentAssembly></dependency>'
                    for identity in identities)).encode(), imports)
                report = self.gate()
                self.assertEqual(report['status'], 'blocked')
                self.assertEqual(report['findings'], [{
                    'kind': 'unsupported-assembly-request', 'module': EXE, 'request': {
                        'type': 'win32', 'name': 'microsoft.windows.common-controls', 'version': '6.0.0.0',
                        'processorarchitecture': '*', 'publickeytoken': '6595b64144ccf1df', 'language': '*'}}])
                self.assertEqual(report['imports']['exe']['comctl32.dll'], 1)
                self.assertIn('comctl32.dll', report['system_modules'])

    def test_other_architecture_requests_fail(self):
        attribute = 'processorArchitecture="*"'
        for name in (EXE, DLL):
            for value in (None, '', 'x86', 'ia64', 'msil', 'amd64*', '**'):
                with self.subTest(name, value=value):
                    changed = '' if value is None else f'processorArchitecture="{value}"'
                    self.embed(name, requesting(WILDCARD.replace(attribute, changed)))
                    self.assertIn('processorarchitecture', self.blocked('mismatched-crt-request', name)['reason'])
            self.embed(name, requesting(WILDCARD))

    def test_wildcard_architecture_excuses_no_other_mismatch(self):
        for name in (EXE, DLL):
            for attribute, identity in (
                    ('version', WILDCARD.replace('8.0.50727.762', '8.0.50608.0')),
                    ('version', WILDCARD.replace('8.0.50727.762', '*')),
                    ('publickeytoken', WILDCARD.replace('1fc8b3b9a1e18e3b', '0' * 16)),
                    ('publickeytoken', WILDCARD.replace('1fc8b3b9a1e18e3b', '*')),
                    ('type', WILDCARD.replace('win32', '*')),
                    ('language', WILDCARD + ' language="en-us"')):
                with self.subTest(name, identity=identity):
                    self.embed(name, requesting(identity))
                    reason = self.blocked('mismatched-crt-request', name)['reason']
                    self.assertIn(attribute, reason)
                    self.assertNotIn('processorarchitecture', reason)
            self.embed(name, requesting(WILDCARD))

    def test_supplied_definition_must_be_amd64(self):
        for request in (IDENTITY, WILDCARD):
            self.embed(EXE, requesting(request))
            for architecture in ('*', 'x86'):
                with self.subTest(request=request, architecture=architecture):
                    self.manifest.write_text(MANIFEST.replace('"amd64"', f'"{architecture}"'))
                    self.assertIn('processorarchitecture', self.blocked('invalid-crt-manifest')['reason'])

    def test_wildcard_does_not_replace_the_supplied_manifest(self):
        self.embed(EXE, requesting(WILDCARD))
        self.manifest = None
        self.blocked('missing-crt-manifest', ci.CRT_MANIFEST)

    def test_wildcard_request_does_not_cover_another_consumer(self):
        for asking, silent in ((EXE, DLL), (DLL, EXE)):
            with self.subTest(silent=silent):
                self.embed(asking, requesting(WILDCARD))
                self.embed(silent, None)
                self.blocked('missing-crt-request', silent)

    def test_wildcard_still_needs_activation_support(self):
        self.embed(EXE, requesting(WILDCARD))
        make_pe(self.projected[0], None, ['RtlSleep'])
        self.blocked('missing-activation-support', 'ntdll.dll')

    def test_wildcard_still_needs_matching_digest(self):
        self.embed(EXE, requesting(WILDCARD))
        self.manifest.write_text(file_entry(f'hash="{"0" * 40}" hashalg="SHA1"'))
        self.blocked('crt-digest-mismatch', 'msvcr80.dll')


if __name__ == '__main__':
    unittest.main()
