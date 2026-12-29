"""Run with pefile on PYTHONPATH. Every PE here is a synthetic file on disk."""
from contextlib import redirect_stderr
import io
import json
from pathlib import Path
import sys
import unittest

SCRIPTS = Path(__file__).resolve().parent
sys.path[:0] = [str(SCRIPTS), str(SCRIPTS.parent / 'user/nt/modules')]
import crysis_delay as cd  # noqa: E402
import test_crysis_inventory as fixtures  # noqa: E402

BASE = [('a.dll', 'A')]
RET = 0x1000  # Every real export of make_pe.


class RecursiveDelayTest(fixtures.TempCase):
    def pe(self, name, *args, **options):
        return fixtures.make_pe(self.root / name, *args, **options)

    def closure(self, max_depth=16, extras=()):
        """Plan every file in the root, with a baseline that lacks the extras."""
        selected, files = {}, {}
        for path in sorted(self.root.iterdir()):
            cd.add_file(files, path, 'stock')
            if path.name not in extras:
                cd.add_file(selected, path, 'stock')
        requests = list(BASE)
        report = cd.recursive_delay(files, requests, max_depth, cd.Planner(selected, requests))
        self.assertEqual(requests, BASE)
        json.dumps(report)
        return report

    def test_truncation_and_fixpoint(self):
        self.pe('a.dll', None, ['A'], delay={'b.dll': ['B']})
        self.pe('b.dll', None, ['B'], delay={'c.dll': ['C']})
        path = self.pe('c.dll', None, ['C'], delay={'a.dll': ['A']})

        report = self.closure(1)
        self.assertEqual((report['termination'], report['clean']), ('truncated', False))
        self.assertEqual(report['blockers'], [])
        self.assertEqual({name: image['depth'] for name, image in report['images'].items()},
                         {'a.dll': 0, 'b.dll': 1})
        pending = report['pending_frontier']
        self.assertEqual((pending['depth'], pending['consumers'], pending['new_pairs']),
                         (2, ['b.dll'], [{'provider': 'c.dll', 'symbol': 'C'}]))
        self.assertEqual(report['counts']['iat_slots']['total'], 1)

        # The last image only asks for a pair already requested, so two rounds are enough.
        report = self.closure(2)
        self.assertEqual((report['termination'], report['clean']), ('fixpoint', True))
        self.assertIsNone(report['pending_frontier'])
        self.assertEqual(report['images']['c.dll'], {
            'path': str(path), 'sha256': cd.sha256(path), 'layer': 'stock', 'depth': 2})
        self.assertEqual([(slot['consumer'], slot['provider'], slot['depth']) for slot in report['slots']],
                         [('a.dll', 'b.dll', 1), ('b.dll', 'c.dll', 2), ('c.dll', 'a.dll', 3)])
        self.assertEqual([(row['new_images'], row['new_pairs'], row['iat_slots']['resolved'])
                          for row in report['depths']],
                         [(['a.dll'], 0, 0), (['b.dll'], 1, 1), (['c.dll'], 1, 1), ([], 0, 1)])
        self.assertEqual([cycle['modules'] for cycle in report['module_cycles']],
                         [['a.dll', 'b.dll', 'c.dll']])
        self.assertEqual({**self.closure(16), 'max_depth': 2}, report)

    def test_eager_provider_lacks_delay_symbol(self):
        self.pe('a.dll', {'b.dll': ['B']}, ['A'], delay={'b.dll': ['B', 'Missing']})
        self.pe('b.dll', None, ['B'])
        report = self.closure()
        self.assertEqual((report['termination'], report['clean']), ('fixpoint', False))
        self.assertEqual(report['images']['b.dll']['depth'], 0)
        good, missing = report['slots']
        self.assertEqual(good['target'], {'module': 'b.dll', 'rva': RET})
        self.assertNotIn('blocker', good)
        self.assertIsNone(missing['target'])
        self.assertEqual(missing['iat_rva'], good['iat_rva'] + 8)
        self.assertEqual(missing['blocker'],
                         {'kind': 'missing-export', 'module': 'b.dll', 'symbol': 'Missing'})
        self.assertEqual(missing['chain'][-1]['end'], 'missing-export')
        self.assertEqual(report['unresolved_eager'], {})

    def test_self_delay_and_forwarder_cycle(self):
        self.pe('a.dll', None, ['A'], delay={'a.dll': ['A'], 'b.dll': ['X']})
        self.pe('b.dll', None, {'X': 'c.Y'})
        self.pe('c.dll', None, {'Y': 'b.X'})
        report = self.closure()
        self.assertEqual(report['module_cycles'], [
            {'modules': ['b.dll', 'c.dll'], 'delay_edges': []},
            {'modules': ['a.dll'], 'delay_edges': [['a.dll', 'a.dll']]}])
        self.assertEqual(report['forwarder_cycles'], [
            {'kind': 'forwarder-cycle', 'module': 'b.dll', 'cycle': (('b.dll', 1), ('c.dll', 1))}])
        self.assertEqual(report['slots'][1]['blocker'], report['forwarder_cycles'][0])
        self.assertEqual(report['slots'][1]['chain'][-1]['end'], 'forwarder-cycle')

    def test_ordinal_forwarder_and_blocked_chain(self):
        # Exports are numbered from 1 in name order.
        self.pe('a.dll', None, ['A'], delay={'b.dll': [2, 'Blocked']})
        self.pe('b.dll', None, {'Blocked': 'gone.X', 'Good': 'c.#1'})
        self.pe('c.dll', None, ['C'])
        report = self.closure()
        good, blocked = report['slots']
        self.assertEqual(good['target'], {'module': 'c.dll', 'rva': RET})
        self.assertEqual(good['chain'], [
            {'module': 'b.dll', 'symbol': 2, 'ordinal': 2, 'forwarder': 'c.#1'},
            {'module': 'c.dll', 'symbol': 1, 'ordinal': 1, 'rva': RET, 'end': 'export'}])
        self.assertEqual(blocked['blocker'], {'kind': 'ungranted-module', 'module': 'gone'})
        self.assertEqual(blocked['chain'][-1]['end'], 'forwarder-blocked')
        expected = {'total': 2, 'resolved': 1, 'forwarded': 2, 'ordinal': 1}
        for counts in (report['counts'], report['depths'][1]):
            self.assertEqual((counts['iat_slots'], counts['pairs']), (expected, expected))
        self.assertEqual(report['images']['c.dll']['depth'], 1)

    def test_missing_provider(self):
        self.pe('a.dll', None, ['A'], delay={'b.dll': ['B'], 'gone.dll': ['G']})
        self.pe('b.dll', {'gone.dll': ['X']}, ['B'])
        report = self.closure()
        gap = {'kind': 'ungranted-module', 'module': 'gone.dll'}
        self.assertEqual((report['termination'], report['clean']), ('fixpoint', False))
        self.assertEqual(report['blockers'], [gap])
        self.assertEqual(report['slots'][1]['blocker'], gap)
        self.assertEqual(report['slots'][1]['chain'][-1]['end'], 'module-unavailable')
        self.assertEqual([slot['symbol'] for slot in report['unresolved_eager']['b.dll']['gone.dll']], ['X'])
        self.assertEqual(report['counts']['unresolved_eager_iat_slots'], 1)
        self.assertEqual(report['module_cycles'], [])

    def test_extra_changes_baseline_target(self):
        self.pe('a.dll', None, {'A': 'b.B'})
        self.pe('b.dll', None, ['B'])
        self.assertEqual(self.closure()['baseline_targets_changed'], [])
        self.pe('b.drv', None, ['B'])
        report = self.closure(extras=('b.drv',))
        self.assertEqual(report['baseline_targets_changed'], [
            {'provider': 'a.dll', 'symbol': 'A', 'before': {'module': 'b.dll', 'rva': RET}, 'after': None}])
        self.assertEqual(report['blockers'][0]['kind'], 'ambiguous-forwarder-module')


class ExtrasTest(fixtures.TempCase):
    def setUp(self):
        super().setUp()
        self.dll = fixtures.make_pe(self.root / 'x.dll', None, ['X'])

    def manifest(self, path, digest=None, name='extras.sha256'):
        result = self.root / name
        result.write_text(f'{digest or cd.sha256(self.dll)}  {path}\n')
        return result

    def test_verified_and_positional(self):
        other = fixtures.make_pe(self.root / 'y.drv', None, ['Y'])
        extras = cd.read_extras([self.manifest(self.dll)], [str(other)], {})
        self.assertEqual(extras, {path.name: {
            'path': str(path), 'sha256': cd.sha256(path), 'layer': 'experimental'}
            for path in (self.dll, other)})

    def test_rejected(self):
        good = self.manifest(self.dll)
        text = self.root / 'x.txt'
        text.write_bytes(self.dll.read_bytes())
        for reason, manifests, paths, selected in (
                ('duplicate experimental', [good], [self.dll], {}),
                ('duplicate experimental', [good, good], [], {}),
                ('collide', [good], [], {'x.dll': {}}),
                ('digest mismatch', [self.manifest(self.dll, '0' * 64, 'bad')], [], {}),
                ('not a .dll or .drv', [self.manifest(text, name='suffix')], [], {}),
                ('not a .dll or .drv', [], [text], {}),
                ('invalid experimental path', [self.manifest('x.dll', name='relative')], [], {})):
            with self.subTest(reason, manifests=manifests, paths=paths):
                with self.assertRaisesRegex(ValueError, reason):
                    cd.read_extras(manifests, paths, selected)


class ArgumentsTest(unittest.TestCase):
    REQUIRED = ['dx9', 'inventory', 'stock', 'dir', 'candidate']

    def test_defaults_and_intermixed(self):
        args = cd.parse_args(self.REQUIRED)
        self.assertEqual((args.extra, args.extra_sha256, args.max_delay_depth), ([], [], None))
        args = cd.parse_args([*self.REQUIRED, 'x.dll', '--max-delay-depth', '16', '--extra-sha256', 'one',
                              'y.drv', '--extra-sha256', 'two'])
        self.assertEqual((args.extra, args.extra_sha256, args.max_delay_depth),
                         (['x.dll', 'y.drv'], ['one', 'two'], 16))

    def test_depth_bounds(self):
        for depth in ('0', '17'):
            with self.subTest(depth), redirect_stderr(io.StringIO()), self.assertRaises(SystemExit):
                cd.parse_args([*self.REQUIRED, '--max-delay-depth', depth])


if __name__ == '__main__':
    unittest.main()
