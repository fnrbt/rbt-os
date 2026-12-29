"""Assembly requests at the AMD64 launch gate. Run with pefile on PYTHONPATH.

RBT_NT_CACHE enables the --common-controls tests that need the pinned split client. They only read it.
"""
import json
import os
from pathlib import Path
import subprocess
import sys
import unittest

sys.path.insert(0, str(Path(__file__).resolve().parent))
import crysis_inventory as ci  # noqa: E402
from test_crysis_inventory import (  # noqa: E402
    ASSEMBLY, CACHE, IDENTITY, MANIFEST, LaunchCase, PreflightCase, file_entry, make_pe, requesting)

# Spelled out, so that no replacement can silently leave amd64 behind.
WILDCARD = ('type="win32" name="Microsoft.VC80.CRT" version="8.0.50727.762" '
            'processorArchitecture="*" publicKeyToken="1fc8b3b9a1e18e3b"')
COMMON_CONTROLS = ('type="win32" name="Microsoft.Windows.Common-Controls" version="6.0.0.0" '
                   'processorArchitecture="*" publicKeyToken="6595b64144ccf1df" language="*"')
COMMON_CONTROLS_AMD64 = ('type="win32" name="Microsoft.Windows.Common-Controls" version="6.0.0.0" '
                         'processorArchitecture="amd64" publicKeyToken="6595b64144ccf1df" language="neutral"')
EXE, DLL = 'crysis.exe', 'crynetwork.dll'
CONSUMER = 'SynthPanel.dll'  # An arbitrary private DLL, unknown to the launcher.
OPT_IN = '--common-controls'
# Neither may opt a launch in.
SXS_ENV = ('RBT_NT_SXS_COMMON_CONTROLS', 'RBT_NT_SXS_PROBE')
REAL_CACHE = Path(CACHE).resolve() if CACHE else None
REAL_COMCTL32 = REAL_CACHE / 'engine-amd64/client-amd64/dll/win32/comctl32/comctl32.dll' if CACHE else None


def requesting_all(*identities, extra=''):
    return ASSEMBLY.format(''.join(
        f'<dependency><dependentAssembly><assemblyIdentity {identity}/></dependentAssembly></dependency>'
        for identity in identities) + extra).encode()


def unsupported(module, **changes):
    """Return the finding for a COMMON_CONTROLS request with these changes, which is reported normalized."""
    return {'kind': 'unsupported-assembly-request', 'module': module, 'request': {
        'type': 'win32', 'name': 'microsoft.windows.common-controls', 'version': '6.0.0.0',
        'processorarchitecture': '*', 'publickeytoken': '6595b64144ccf1df', 'language': '*', **changes}}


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
                self.embed(EXE, requesting_all(*identities), imports)
                report = self.gate()
                self.assertEqual(report['status'], 'blocked')
                self.assertEqual(report['findings'], [unsupported(EXE)])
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


class CommonControlsMixin:
    """Common Controls consumers for the real command, always with --preflight."""
    def consume(self, exe=(COMMON_CONTROLS,), dll=None, *, extra=''):
        """Embed these requests, besides the CRT's, in the EXE and optionally in a granted private DLL.

        extra is further XML for the end of the EXE's manifest.
        """
        imports = {'msvcr80.dll': ['malloc'], 'comctl32.dll': ['InitCommonControlsEx']}
        make_pe(self.exe, imports, manifest=requesting_all(WILDCARD, *exe, extra=extra))
        if dll is not None:
            path = make_pe(self.grants / CONSUMER, imports, ['Panel'], manifest=requesting_all(WILDCARD, *dll))
            if path not in self.dlls:
                self.dlls.append(path)

    def preflight(self, code, *options, **settings):
        """Return the report, or the error text for exit status 2."""
        command = [sys.executable, '-B', str(Path(ci.__file__).with_name('crysis.py')), str(self.game),
                   '--cache', str(self.cache), '--preflight', '--manifest', str(self.manifest), *options]
        for path in self.dlls:
            command += ['--dll', str(path)]
        env = {name: value for name, value in os.environ.items() if name not in ('RBT_ENGINE_CACHE', *SXS_ENV)}
        done = subprocess.run(command, env=env | settings, stdin=subprocess.DEVNULL, capture_output=True,
                              text=True, timeout=300)
        self.assertEqual(done.returncode, code, done.stdout + done.stderr)
        if code == 2:
            self.assertEqual(done.stdout, '')
            return done.stderr
        return json.loads(done.stdout)

    def assert_not_opted_in(self, report, *consumers):
        """Require one unsupported request from each consumer, and nothing else."""
        self.assertEqual(report['status'], 'blocked')
        self.assertCountEqual([(row['kind'], row.get('module')) for row in report['findings']],
                              [('unsupported-assembly-request', name) for name in consumers])
        for row in report['findings']:
            self.assertEqual(row['request']['name'], 'microsoft.windows.common-controls')
        self.assertFalse(report['activation'].get('common_controls'))


class CommonControlsOptionTest(CommonControlsMixin, PreflightCase):
    """With a synthetic split cache, which can never be the pinned one."""
    def setUp(self):
        super().setUp()
        make_pe(self.projected['comctl32.dll'], None, ['InitCommonControlsEx'])
        self.consume()

    def test_environment_alone_never_opts_in(self):
        for names in ((), *((name,) for name in SXS_ENV), SXS_ENV):
            with self.subTest(names=names):
                self.assert_not_opted_in(self.preflight(1, **dict.fromkeys(names, '1')), EXE)

    def test_unpinned_cache_is_refused(self):
        def tree():
            return sorted(self.root.rglob('*'))

        def refused():
            before = tree()
            # argparse also exits with 2, but the option itself must be accepted.
            self.assertNotIn('usage:', self.preflight(2, OPT_IN))
            self.assertEqual(tree(), before)

        with self.subTest('unpinned image, no manifests'):
            refused()
        self.projected['comctl32.dll'].unlink()
        with self.subTest('no image, no manifests'):
            refused()


@unittest.skipUnless(CACHE and REAL_COMCTL32.is_file() and (REAL_CACHE / 'pefile.whl').exists(),
                     'needs RBT_NT_CACHE with a built split client')
class GenuineCommonControlsTest(CommonControlsMixin, LaunchCase):
    """A synthetic game against the real split client, which is used in place."""
    cache = REAL_CACHE
    V5 = COMMON_CONTROLS.replace('6.0.0.0', '5.82.0.0')

    def test_default_stays_blocked(self):
        self.consume(dll=(self.V5,))
        self.assert_not_opted_in(self.preflight(1, **dict.fromkeys(SXS_ENV, '1')), EXE, CONSUMER.lower())

    def test_exact_requests_are_bound(self):
        v5, v6 = (self.V5, '5.82.2600.2982'), (COMMON_CONTROLS, '6.0.2600.2982')
        amd64_v5 = COMMON_CONTROLS_AMD64.replace('6.0.0.0', '5.82.0.0'), v5[1]
        amd64_v6 = COMMON_CONTROLS_AMD64, v6[1]
        for (exe, exe_version), (dll, dll_version) in ((v6, v5), (v5, v6), (v6, amd64_v5), (v5, amd64_v6)):
            with self.subTest(exe=exe, dll=dll):
                self.consume((exe,), (dll,))
                report = self.preflight(0, OPT_IN)
                self.assertEqual((report['findings'], report['status']), ([], 'passed'))
                bound = report['activation']['common_controls']
                self.assertEqual(bound['bindings'], {EXE: exe_version, CONSUMER.lower(): dll_version})
                self.assertEqual(Path(bound['image']).resolve(), REAL_COMCTL32.resolve())
                # The desktop supplies comctl32.dll. The option grants nothing.
                self.assertIn('comctl32.dll', report['system_modules'])
                self.assertEqual({Path(path).name for path in report['private_dlls']},
                                 set(ci.CLIENT_IMAGES) - {EXE} | {path.name for path in self.dlls})
                for name in (EXE, CONSUMER.lower()):
                    self.assertTrue(report['activation']['consumers'][name]['own_request'])

    def test_other_identities_stay_blocked(self):
        # One preflight for all: every rejected request is a finding of its own, in manifest order.
        wrong = (({'publickeytoken': '0' * 16}, COMMON_CONTROLS.replace('6595b64144ccf1df', '0' * 16)),
                 ({'processorarchitecture': 'x86'}, COMMON_CONTROLS.replace('Architecture="*"', 'Architecture="x86"')),
                 ({'language': 'en-us'}, COMMON_CONTROLS.replace('language="*"', 'language="en-us"')),
                 ({'type': 'win64'}, COMMON_CONTROLS.replace('win32', 'win64')),
                 # These differ from a supported request only before normalization.
                 ({}, COMMON_CONTROLS.replace('win32', 'Win32')),
                 *(({}, COMMON_CONTROLS.replace(f'{name}=', f'{name.capitalize()}=')) for name in
                   ('type', 'name', 'version', 'processorArchitecture', 'publicKeyToken', 'language')))
        # The loader reads neither of these two places.
        request = f'<dependentAssembly><assemblyIdentity {COMMON_CONTROLS}/></dependentAssembly>'
        misplaced = f'{request}<file name="panel.dll"><dependency>{request}</dependency></file>'
        self.consume([identity for _, identity in wrong], (COMMON_CONTROLS.replace('6.0.0.0', '7.0.0.0'),),
                     extra=misplaced)
        report = self.preflight(1, OPT_IN)
        self.assertEqual(report['status'], 'blocked')
        self.assertEqual(report['findings'], [
            *(unsupported(EXE, **changes) for changes, _ in wrong), unsupported(EXE), unsupported(EXE),
            unsupported(CONSUMER.lower(), version='7.0.0.0')])
        self.assertEqual(report['activation']['common_controls']['bindings'], {})

    def test_only_a_simple_reference_is_bound(self):
        identity = f'<assemblyIdentity {COMMON_CONTROLS}/>'
        redirect = '<bindingRedirect oldVersion="6.0.0.0" newVersion="5.82.0.0"/>'
        nested = f'<assemblyIdentity {COMMON_CONTROLS}>{identity}</assemblyIdentity>'
        # The last one has only formatting whitespace, so it alone is bound.
        self.consume((), extra=''.join(
            f'<dependency><dependentAssembly>{content}</dependentAssembly></dependency>'
            for content in (identity + redirect, nested, f'\n  {identity}\n')))
        report = self.preflight(1, OPT_IN)
        self.assertEqual(report['status'], 'blocked')
        self.assertEqual(report['findings'], [unsupported(EXE), unsupported(EXE)])
        self.assertEqual(report['activation']['common_controls']['bindings'], {EXE: '6.0.2600.2982'})

    def test_one_consumer_cannot_use_both_versions(self):
        self.consume((self.V5, COMMON_CONTROLS), (COMMON_CONTROLS,))
        report = self.preflight(1, OPT_IN)
        self.assertEqual(report['status'], 'blocked')
        self.assertEqual(report['findings'], [unsupported(EXE, version='5.82.0.0'), unsupported(EXE)])
        self.assertEqual(report['activation']['common_controls']['bindings'], {CONSUMER.lower(): '6.0.2600.2982'})

    def test_crt_definition_is_still_checked(self):
        self.consume(dll=(COMMON_CONTROLS,))
        for kind, module, manifest in (
                ('invalid-crt-manifest', None, MANIFEST.replace('8.0.50727.762', '8.0.50608.0')),
                ('crt-digest-mismatch', 'msvcr80.dll', file_entry(f'hash="{"0" * 40}" hashalg="SHA1"'))):
            with self.subTest(kind):
                self.manifest.write_text(manifest)
                report = self.preflight(1, OPT_IN)
                self.assertEqual(report['status'], 'blocked')
                self.assertEqual([(row['kind'], row.get('module')) for row in report['findings']], [(kind, module)])


if __name__ == '__main__':
    unittest.main()
