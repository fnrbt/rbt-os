"""Private delay imports have to resolve; those of system DLLs are optional.

Run with pefile on PYTHONPATH. RBT_CRY_PRIVATE_DELAY enables the test of real pinned DLLs. It
names a folder with three sha256sum manifests of absolute paths: desktop.sha256, private.sha256
and delay.sha256. PEs are only parsed; nothing is executed.
"""
import os
from pathlib import Path
import sys
import unittest

import pefile

SCRIPTS = Path(__file__).resolve().parent
sys.path[:0] = [str(SCRIPTS), str(SCRIPTS.parent / 'user/nt/modules')]
import closure  # noqa: E402
import crysis_delay as cd  # noqa: E402
import crysis_inventory as ci  # noqa: E402
import test_crysis_inventory as fixtures  # noqa: E402

ENV = 'RBT_CRY_PRIVATE_DELAY'
DEMANDS = {
    'wininet.dll': {
        'secur32.dll': '''
            AcquireCredentialsHandleW DecryptMessage DeleteSecurityContext EncryptMessage
            FreeContextBuffer FreeCredentialsHandle InitializeSecurityContextW
            QueryContextAttributesW QueryCredentialsAttributesA QuerySecurityPackageInfoW
            '''.split(),
        'cryptui.dll': ['CryptUIDlgViewCertificateW'],
    },
    'crypt32.dll': {'cryptnet.dll': ['CryptGetObjectUrl', 'CryptRetrieveObjectByUrlW']},
}
SLOTS = [(consumer, provider, symbol) for consumer, delay in DEMANDS.items()
         for provider, symbols in delay.items() for symbol in symbols]
PROVIDERS = {provider for _, provider, _ in SLOTS}


def full_plan(system, private):
    """Plan like the full plan of ci.launch_gate, whose roots are all private images."""
    paths = [ci._real(entry['path']) for entry in (system | private).values()]
    out = os.path.commonpath([path.parent for path in paths])
    return closure.plan_closure(out, sorted(private), [path.relative_to(out) for path in paths],
                                base=ci.USER_BASE, limit=ci.USER_LIMIT,
                                bind_delay=True, eager_forwarders=True)


def private_delays(plan, private):
    """Return {(consumer, provider, symbol, IAT RVA): row} for all delay slots of private images."""
    return {(name, row['provider'], row['symbol'], row['iat_rva']): row
            for name in private for row in plan['images'][name]['delay_imports']}


class PrivateDelayCase(fixtures.TempCase):
    def expected_slots(self, plan, private):
        """Return the slots of the three providers, which must be exactly the 13 expected ones."""
        slots = {key: row for key, row in private_delays(plan, private).items() if key[1] in PROVIDERS}
        self.assertCountEqual([key[:3] for key in slots], SLOTS)
        self.assertEqual(len({(consumer, rva) for consumer, _, _, rva in slots}), 13)
        return slots

    def check_absent(self, plan, private):
        """Check that all 13 slots lack their whole provider. Return them, the findings and the optional gaps."""
        slots = self.expected_slots(plan, private)
        for (consumer, provider, symbol, _), row in slots.items():
            with self.subTest(consumer=consumer, provider=provider, symbol=symbol):
                self.assertIsNone(row['target'])
                self.assertEqual(plan['blockers'][row['blocker']],
                                 {'kind': 'ungranted-module', 'module': provider})
        findings, optional = ci._closure_findings(plan, private, {})
        self.assertCountEqual(
            [(row['kind'], row['module'], sorted(row['required_by']))
             for row in findings if row['module'] in PROVIDERS],
            [('ungranted-module', provider, sorted(
                f'{consumer} needs {provider}!{symbol}' for consumer, name, symbol in SLOTS if name == provider))
             for provider in PROVIDERS])
        self.assertTrue(PROVIDERS.isdisjoint(optional))
        return slots, findings, optional


class SyntheticTest(PrivateDelayCase):
    def pe(self, layer, name, *args, **options):
        cd.add_file(layer, fixtures.make_pe(self.root / name, *args, **options), 'synthetic')

    def test_private_and_optional_demand(self):
        omitted = 'QueryCredentialsAttributesA'
        system, private, extra = {}, {}, {}
        for consumer, delay in DEMANDS.items():
            self.pe(private, consumer, {'desktop.dll': ['Base']}, delay=delay)
        # The system asks for one symbol that wininet.dll also needs, and for two of its own.
        self.pe(system, 'desktop.dll', None, ['Base'], delay={
            'secur32.dll': [omitted, 'SystemOnly'], 'optional.dll': ['Optional']})

        plan = full_plan(system, private)
        before, findings, optional = self.check_absent(plan, private)
        self.assertEqual((len(findings), optional), (3, ['optional.dll']))
        # wininet.dll and desktop.dll share a blocker, but the finding names only the private one.
        shared = next(row for key, row in before.items() if key[2] == omitted)
        self.assertEqual([row['blocker'] for row in plan['images']['desktop.dll']['delay_imports']
                          if row['provider'] == 'secur32.dll'], [shared['blocker']] * 2)

        for provider in sorted(PROVIDERS):
            self.pe(extra, provider, None, [symbol for _, name, symbol in SLOTS
                                            if name == provider and symbol != omitted])
        plan = full_plan(system, private | extra)
        after = self.expected_slots(plan, private)
        self.assertEqual(after.keys(), before.keys())
        self.assertEqual([key[2] for key, row in after.items() if row['target'] is None], [omitted])
        for key, row in after.items():
            if row['target']:
                self.assertEqual(row['target']['module'], key[1])
        # SystemOnly is a missing export too, but only the system wants it.
        self.assertIn({'kind': 'missing-export', 'module': 'secur32.dll', 'symbol': 'SystemOnly'},
                      plan['blockers'])
        self.assertEqual(ci._closure_findings(plan, private | extra, {}), ([{
            'kind': 'missing-export', 'module': 'secur32.dll', 'symbol': omitted,
            'required_by': [f'wininet.dll needs secur32.dll!{omitted}']}], ['optional.dll', 'secur32.dll']))


@unittest.skipIf(os.environ.get(ENV) is None, f'{ENV} is not set')
class PinnedTest(PrivateDelayCase):
    def layers(self):
        folder = Path(os.environ[ENV])
        labels = ('desktop', 'private', 'delay')
        self.assertEqual({path.name for path in folder.glob('*.sha256')},
                         {f'{label}.sha256' for label in labels})
        layers = [cd.read_layer(folder / f'{label}.sha256', label) for label in labels]
        system, private, extra = layers
        self.assertEqual((len(system), len(private), extra.keys()), (30, 19, PROVIDERS))
        self.assertLessEqual(DEMANDS.keys(), private.keys())
        self.assertEqual(len(system | private | extra), 52, 'a basename is in two layers')
        return layers

    def test_pinned_providers(self):
        system, private, extra = self.layers()
        plan = full_plan(system, private)
        # An unreadable private image would hide its delay imports.
        self.assertLessEqual(private.keys(), plan['images'].keys())
        before, _, _ = self.check_absent(plan, private)
        gap = {key for key, row in private_delays(plan, private).items() if row['target'] is None
               and plan['blockers'][row['blocker']]['kind'] not in ci.PLACEMENT_KINDS}
        self.assertEqual(gap, before.keys())

        # Read the same slots and the exports without the planner.
        slots = []
        for consumer, entry in private.items():
            with pefile.PE(entry['path'], fast_load=True) as pe:
                pe.parse_data_directories(
                    directories=[pefile.DIRECTORY_ENTRY['IMAGE_DIRECTORY_ENTRY_DELAY_IMPORT']])
                slots += [(consumer, table.dll.decode().lower(), symbol.name.decode(),
                           symbol.address - pe.OPTIONAL_HEADER.ImageBase)
                          for table in getattr(pe, 'DIRECTORY_ENTRY_DELAY_IMPORT', ())
                          if table.dll.decode().lower() in PROVIDERS for symbol in table.imports]
        self.assertCountEqual(slots, before)
        exports = {}
        for provider, entry in extra.items():
            with pefile.PE(entry['path'], fast_load=True) as pe:
                pe.parse_data_directories(directories=[pefile.DIRECTORY_ENTRY['IMAGE_DIRECTORY_ENTRY_EXPORT']])
                exports.update({(provider, symbol.name.decode()): (symbol.address, symbol.forwarder)
                                for symbol in pe.DIRECTORY_ENTRY_EXPORT.symbols if symbol.name})

        plan = full_plan(system, private | extra)
        after = self.expected_slots(plan, private)
        self.assertEqual(after.keys(), before.keys())
        self.assertEqual({key: plan['blockers'][row['blocker']]
                          for key, row in after.items() if row['target'] is None}, {})
        for (consumer, provider, symbol, _), row in after.items():
            with self.subTest(consumer=consumer, provider=provider, symbol=symbol):
                rva, forwarder = exports[provider, symbol]
                self.assertIsNone(forwarder)
                self.assertEqual((row['target']['module'], row['target']['rva']), (provider, rva))


if __name__ == '__main__':
    unittest.main()
