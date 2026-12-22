#!/usr/bin/env python3
"""Focused regression tests for check_architecture.py; no OS build required."""
import importlib.util
from pathlib import Path
import tempfile
import unittest
from contextlib import redirect_stdout, redirect_stderr
from io import StringIO

HERE = Path(__file__).resolve().parent
spec = importlib.util.spec_from_file_location('architecture', HERE / 'check_architecture.py')
lint = importlib.util.module_from_spec(spec)
spec.loader.exec_module(lint)


class ArchitectureLint(unittest.TestCase):
    def test_candidate_rules_and_non_code(self):
        text = '''module Sample
let mutable service = 0
let cache = Array.create 8 0
let client () = fwsvcRing ()
let handle (guestAddr: int64) = guestAddr
let typed (addr: int<regoff>) = addr
let post r msg = ringTryWriteWake r msg
let get m = msgPayloadK m
let ptr p x = kWrPtr p 0<bytes> x
let ordinary () =
    let mutable local = 0
    local
// let mutable commented = 0
(* let mutable hidden = 0 (* fwsvcRing () *) *)
let s = "fwsvcRing () // msgPayloadK"
'''
        matches = lint.scan(text)
        rules = [m[0] for m in matches]
        self.assertEqual(rules.count('global-state'), 2)
        self.assertEqual(rules.count('ambient-lookup'), 1)
        self.assertEqual(rules.count('untyped-address'), 1)
        self.assertEqual(rules.count('raw-ipc-review'), 3)
        self.assertFalse(any(m[2] >= 13 for m in matches))

    def test_baseline_ratchet_new_duplicate_and_deletion(self):
        with tempfile.TemporaryDirectory(dir=HERE) as d:
            root = Path(d)
            base, work = root / 'base', root / 'work'
            base.mkdir(); work.mkdir()
            old = 'let mutable service = 0\n'
            (base / 'x.fs').write_text(old)
            (work / 'x.fs').write_text('\n' + old)
            args = ['--base', str(base), '--work', str(work), 'x.fs']
            with redirect_stdout(StringIO()), redirect_stderr(StringIO()):
                self.assertEqual(lint.main(args), 0)
                (work / 'x.fs').write_text(old + old)
                self.assertEqual(lint.main(args), 1)
                (work / 'x.fs').unlink()
                self.assertEqual(lint.main(args), 0)
                (base / 'x.fs').unlink()
                self.assertEqual(lint.main(args), 2)

    def test_new_file_and_explicit_path_safety(self):
        with tempfile.TemporaryDirectory(dir=HERE) as d:
            root = Path(d)
            base, work = root / 'base', root / 'work'
            base.mkdir(); work.mkdir()
            (work / 'new.fs').write_text('let x = partFind 1 0\n')
            args = ['--base', str(base), '--work', str(work)]
            with redirect_stdout(StringIO()), redirect_stderr(StringIO()):
                self.assertEqual(lint.main(args + ['new.fs']), 1)
                self.assertEqual(lint.main(args + ['../new.fs']), 2)
                self.assertEqual(lint.main(args + ['absent.fs']), 2)


    def test_kernel_has_no_demo_apps(self):
        kernel = (HERE.parent / 'os' / 'kernel.fs').read_text(encoding='utf-8')
        forbidden = [
            'DinahWispApp',
            'DinahReplApp',
            'MobileHome',
            'ContainersSvc',
            'AppCatalog',
            'OsPanel',
            'home-launcher',
            'mBrowserLane',
        ]
        for token in forbidden:
            self.assertNotIn(token, kernel, f'os/kernel.fs must not reference {token}')

    def test_os_has_no_panel(self):
        os_dir = HERE.parent / 'os'
        forbidden = ['OsPanel', 'HostedPanel', 'panelEnabled']
        for path in sorted(os_dir.glob('*.fs')):
            text = path.read_text(encoding='utf-8')
            for token in forbidden:
                self.assertNotIn(token, text, f'os/{path.name} must not reference {token}')


if __name__ == '__main__':
    unittest.main()
