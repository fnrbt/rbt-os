"""Exercise the closure planner against the pinned AMD64 Ninja products."""
from collections import Counter
from pathlib import Path
import shutil
from struct import pack, unpack_from
from tempfile import TemporaryDirectory
import unittest

import pefile

from closure import (IMAGE_ALIGNMENT, PAGE, KERNEL32_ARTIFACTS, WIN32K_ARTIFACTS, bind_iat,
                     plan_closure)
from compose import BASE, layout, link


USER_BASE = 0x8001000000
KERNEL_BASE = 0xffff800100000000
VISTA = 'ntdll_vista.dll'
NTDLL = 'ntdll.dll'
KERNEL32 = 'kernel32.dll'
WIN32K = 'win32k.sys'
NTOSKRNL = 'ntoskrnl.exe'
FRAMEBUF = 'win32ss/drivers/displays/framebuf/framebuf.dll'
PLACEMENTS = {NTDLL: USER_BASE, VISTA: 0x8001400000}
USER32 = 'win32ss/user/user32/user32.dll'


def _pe(path, directories):
    image = pefile.PE(path, fast_load=True)
    image.parse_data_directories(directories=directories)
    return image


def _imports(pe, table):
    return {symbol.address - pe.OPTIONAL_HEADER.ImageBase:
            (entry.dll.decode('ascii').lower(), symbol.ordinal if symbol.import_by_ordinal
             else symbol.name.decode('ascii'))
            for entry in getattr(pe, table, ()) for symbol in entry.imports}


class ClosureTest(unittest.TestCase):
    graphical_artifacts = ()

    def plan(self, root, artifacts, *, out=None, base=USER_BASE, **kwargs):
        return plan_closure(self.out if out is None else out, [root], artifacts, base=base,
                            limit=kwargs.pop('limit', base + 0x2000000), **kwargs)

    def verify_bindings(self, plan):
        self.assertEqual(plan['blockers'], [])
        images = plan['images']
        ranges = sorted((record['base'], record['base'] + record['size'])
                        for record in images.values())
        self.assertGreaterEqual(ranges[0][0], plan['base'])
        self.assertLessEqual(ranges[-1][1], plan['limit'])
        self.assertTrue(all(end <= start for (_, end), (start, _) in zip(ranges, ranges[1:])))
        exports = {}
        short_names = {Path(name).stem: name for name in images}
        for module, record in images.items():
            with _pe(self.out / record['path'], [0]) as pe:
                entries = getattr(pe, 'DIRECTORY_ENTRY_EXPORT', None)
                by_symbol = exports[module] = {}
                if entries is not None:
                    for entry in entries.symbols:
                        pair = (entry.address, entry.forwarder)
                        by_symbol[entry.ordinal] = pair
                        if entry.name is not None:
                            by_symbol[entry.name.decode('ascii')] = pair
                self.assertEqual({row['symbol'] for row in record['forwarders']},
                                 {entry.name.decode('ascii') if entry.name else entry.ordinal
                                  for entry in (() if entries is None else entries.symbols)
                                  if entry.forwarder is not None})

        def target(module, key):
            while True:
                rva, forward = exports[module][key]
                if forward is None:
                    return {'module': module, 'rva': rva, 'va': images[module]['base'] + rva}
                short, name = forward.decode('ascii').split('.', 1)
                module = short_names[short.lower()]
                key = int(name[1:]) if name.startswith('#') else name

        for module, record in images.items():
            with _pe(self.out / record['path'], [1, 5]) as pe:
                expected = _imports(pe, 'DIRECTORY_ENTRY_IMPORT')
                self.assertEqual({patch['iat_rva']: (patch['provider'], patch['symbol'])
                                  for patch in record['imports']}, expected)
                pe.relocate_image(record['base'])
                mapped = bytearray(pe.get_memory_mapped_image())
                mapped.extend(bytes(record['size'] - len(mapped)))
            bind_iat(mapped, record)
            for patch in record['imports']:
                rva = patch['iat_rva']
                ref = target(*expected[rva])
                self.assertEqual(patch['target'], ref)
                self.assertEqual(unpack_from('<Q', mapped, rva)[0], ref['va'])
            for entry in record['forwarders']:
                self.assertEqual(entry['target'], target(module, entry['symbol']))

    def test_kernel32_closure(self):
        plan = self.plan('KERNEL32.DLL', KERNEL32_ARTIFACTS, placements=PLACEMENTS)
        self.assertEqual(plan['load_groups'], [[NTDLL], [VISTA], [KERNEL32]])
        self.assertEqual(plan['cycles'], [])
        self.assertEqual({module: plan['images'][module]['base'] for module in PLACEMENTS}, PLACEMENTS)
        self.assertTrue(plan['images'][KERNEL32]['entry_rva'])
        self.verify_bindings(plan)

    def test_win32k_cycles_are_linkable(self):
        plan = self.plan(WIN32K, WIN32K_ARTIFACTS, base=KERNEL_BASE)
        self.assertEqual(set(plan['images']), {
            'bootvid.dll', 'ftfd.dll', 'hal.dll', 'ntoskrnl.exe', WIN32K,
        })
        self.assertEqual(plan['cycles'], [
            ['bootvid.dll', 'hal.dll', 'ntoskrnl.exe'], ['ftfd.dll', WIN32K],
        ])
        self.verify_bindings(plan)

    def test_kernel_desktop_maps_init_and_relocates_past_reserved_ranges(self):
        first = BASE + 0xe00000
        kernel_base = BASE + 0xf00000
        kernel_path = next(path for path in WIN32K_ARTIFACTS if Path(path).name == NTOSKRNL)
        with pefile.PE(self.out / kernel_path, fast_load=True) as pe:
            kernel_end = kernel_base + pe.OPTIONAL_HEADER.SizeOfImage
        # Leave no usable gap after the kernel, whatever its size. The reservation's
        # end is only page-aligned, and the window above it holds the other modules.
        second = (kernel_end + IMAGE_ALIGNMENT - 1) & -IMAGE_ALIGNMENT
        reserved = [(first, kernel_base), (second, second + 0x2701000)]
        plan = plan_closure(self.out, ['framebuf.dll'], WIN32K_ARTIFACTS + (FRAMEBUF,),
                            base=first, limit=reserved[1][1] + 0x1fff000, reserved=reserved,
                            placements={NTOSKRNL: kernel_base})
        self.assertEqual(plan['blockers'], [])
        self.assertTrue(any(record['base'] >= reserved[1][1]
                            for record in plan['images'].values()))
        for record in plan['images'].values():
            for start, end in reserved:
                self.assertTrue(record['base'] + record['size'] <= start or end <= record['base'])
        data = bytes(PAGE)
        pages = {start - BASE: (1, data) for start, _ in reserved}
        link(self.out, plan, pages, keep_init=True)
        for start, _ in reserved:
            self.assertIs(pages[start - BASE][1], data)
        for module in (WIN32K, 'hal.dll', NTOSKRNL, 'framebuf.dll'):
            record = plan['images'][module]
            offset = record['base'] - BASE
            self.assertEqual(pages[offset + (record['entry_rva'] & -PAGE)][0], 2)
        self.assertEqual(plan['images'][NTOSKRNL]['base'], kernel_base)
        with _pe(self.out / plan['images'][NTOSKRNL]['path'], [5]) as pe:
            init_data = next(section for section in pe.sections if section.Name == b'INITDATA')
            rva = next(reloc.rva for block in pe.DIRECTORY_ENTRY_BASERELOC for reloc in block.entries
                       if reloc.type == 10 and init_data.contains_rva(reloc.rva))
            mode, page = pages[kernel_base - BASE + (rva & -PAGE)]
            self.assertEqual(mode, 3)
            expected = pe.get_qword_at_rva(rva) + kernel_base - pe.OPTIONAL_HEADER.ImageBase
            self.assertEqual(unpack_from('<Q', page, rva % PAGE)[0], expected)
            self.assertNotIn(kernel_base - BASE + pe.OPTIONAL_HEADER.DATA_DIRECTORY[5].VirtualAddress,
                             pages)
            with self.assertRaisesRegex(ValueError, 'overlapping image pages'):
                layout(pe, kernel_base, pe.OPTIONAL_HEADER.SizeOfImage, pages, keep_init=True)
            self.assertIs(pages[kernel_base - BASE + (rva & -PAGE)][1], page)

    def test_user32_inventories_delay_slots_without_loading_providers(self):
        plan = self.plan('user32.dll', (USER32,))
        record = plan['images']['user32.dll']
        with _pe(self.out / USER32, [13]) as pe:
            expected = _imports(pe, 'DIRECTORY_ENTRY_DELAY_IMPORT')
        delayed = {row['iat_rva']: (row['provider'], row['symbol']) for row in record['delay_imports']}
        self.assertEqual(delayed, expected)
        self.assertEqual(Counter(provider for provider, _ in delayed.values()),
                         {'libpng.dll': 22, 'usp10.dll': 9})
        self.assertTrue({'libpng.dll', 'usp10.dll'}.isdisjoint(
            row['module'] for row in plan['blockers']))
        self.assertTrue(all('target' not in row for row in record['delay_imports']))

        opted_in = self.plan('user32.dll', (USER32,), bind_delay=True)
        for patch in opted_in['images']['user32.dll']['delay_imports']:
            self.assertIsNone(patch['target'])
            self.assertEqual(opted_in['blockers'][patch['blocker']],
                             {'kind': 'ungranted-module', 'module': patch['provider']})

    def test_graphical_delay_slots_point_to_real_exports(self):
        if not self.graphical_artifacts:
            self.skipTest('requires the explicit desktop-artifacts.txt grants')
        origin = BASE + 0x8000000
        plan = plan_closure(self.out, ['user32.dll', 'gdi32.dll'], self.graphical_artifacts,
                            base=origin + 0x4000000, limit=origin + 0x40000000,
                            bind_delay=True, eager_forwarders=False)
        self.assertEqual(plan['blockers'], [])
        records = plan['images']
        record = records['user32.dll']
        offset = record['base'] - origin
        with _pe(self.out / record['path'], [13]) as pe:
            expected = _imports(pe, 'DIRECTORY_ENTRY_DELAY_IMPORT')
            image = layout(pe, record['base'], record['size'], {}, origin=origin)
        previous = {rva: unpack_from('<Q', image, rva)[0] for rva in expected}
        bind_iat(image, record)
        self.assertEqual({rva: unpack_from('<Q', image, rva)[0] for rva in expected}, previous)
        pages = {}
        link(self.out, plan, pages, origin=origin, bind_delay=True)
        exports = {}
        for provider in {provider for provider, _ in expected.values()}:
            with _pe(self.out / records[provider]['path'], [0]) as pe:
                base = records[provider]['base']
                exports[provider] = {
                    entry.name.decode('ascii'): base + entry.address
                    for entry in pe.DIRECTORY_ENTRY_EXPORT.symbols
                    if entry.name is not None and entry.forwarder is None
                }
        for rva, (provider, symbol) in expected.items():
            va = unpack_from('<Q', pages[offset + (rva & -PAGE)][1], rva % PAGE)[0]
            self.assertEqual(va, exports[provider][symbol])
            self.assertNotEqual(va, previous[rva])
        gdi32 = records['gdi32.dll']
        with _pe(self.out / gdi32['path'], [1]) as pe:
            slots = _imports(pe, 'DIRECTORY_ENTRY_IMPORT')
        for provider, symbol, target, export in (
            ('user32.dll', 'GetDC', 'user32.dll', b'GetDC'),
            ('kernel32.dll', 'GetLastError', NTDLL, b'RtlGetLastWin32Error'),
        ):
            rva = next(rva for rva, key in slots.items() if key == (provider, symbol))
            with _pe(self.out / records[target]['path'], [0]) as pe:
                export_rva = next(entry.address for entry in pe.DIRECTORY_ENTRY_EXPORT.symbols
                                  if entry.name == export and entry.forwarder is None)
            page = pages[gdi32['base'] - origin + (rva & -PAGE)][1]
            self.assertEqual(unpack_from('<Q', page, rva % PAGE)[0],
                             records[target]['base'] + export_rva)

    def test_missing_grant_missing_artifact_and_address_exhaustion_differ(self):
        grants = KERNEL32_ARTIFACTS[:2]
        for artifacts, expected in ((grants, 'ungranted-module'),
                                    (grants + ('missing/' + VISTA,), 'missing-artifact')):
            with self.subTest(expected=expected):
                plan = self.plan(KERNEL32, artifacts)
                vita_imports = [patch for patch in plan['images'][KERNEL32]['imports']
                                if patch['provider'] == VISTA]
                self.assertTrue(vita_imports)
                for patch in vita_imports:
                    self.assertIsNone(patch['target'])
                    self.assertEqual(plan['blockers'][patch['blocker']]['kind'], expected)
        plan = self.plan(KERNEL32, KERNEL32_ARTIFACTS, limit=USER_BASE + 0x1000)
        self.assertEqual({row['kind'] for row in plan['blockers']}, {'address-space-exhausted'})
        plan = self.plan(KERNEL32, KERNEL32_ARTIFACTS, placements={NTDLL: USER_BASE, VISTA: USER_BASE})
        self.assertTrue(any(row['kind'] == 'requested-base-unavailable' for row in plan['blockers']))

    def test_dword_aligned_iat_is_valid_but_partial_overlap_is_not(self):
        normal = self.plan(KERNEL32, KERNEL32_ARTIFACTS)
        self.assertEqual(normal['blockers'], [])
        with TemporaryDirectory(dir=self.scratch) as scratch:
            out = Path(scratch)
            for artifact in KERNEL32_ARTIFACTS:
                dest = out / artifact
                dest.parent.mkdir(parents=True, exist_ok=True)
                shutil.copyfile(self.out / artifact, dest)
            path = out / KERNEL32_ARTIFACTS[0]
            with _pe(path, [1]) as pe:
                entries = pe.DIRECTORY_ENTRY_IMPORT
                self.assertGreaterEqual(len(entries), 2)
                # Lookup tables must be separate, so moving an IAT keeps its symbols.
                self.assertTrue(all(entry.struct.OriginalFirstThunk not in
                                    (0, entry.struct.FirstThunk) for entry in entries))
                first, second = entries[:2]
                overlap_at = second.struct.get_field_absolute_offset('FirstThunk')
                overlap_iat = first.struct.FirstThunk + 4
                # Shift the last IAT up, away from the others, to a DWORD-only boundary.
                last = max(entries, key=lambda entry: entry.struct.FirstThunk)
                last_at = last.struct.get_field_absolute_offset('FirstThunk')
                last_iat = last.struct.FirstThunk
                shift = 4 if last_iat % 8 == 0 else 8
                moved = {symbol.address - pe.OPTIONAL_HEADER.ImageBase for symbol in last.imports}
            original = path.read_bytes()

            def plan_with(offset, iat):
                data = bytearray(original)
                data[offset:offset + 4] = pack('<I', iat)
                path.write_bytes(data)
                return self.plan(KERNEL32, KERNEL32_ARTIFACTS, out=out)

            valid = plan_with(last_at, last_iat + shift)
            self.assertEqual((last_iat + shift) % 8, 4)
            self.assertEqual(valid['blockers'], [])
            self.assertEqual(valid['images'][KERNEL32]['imports'], [
                {**row, 'iat_rva': row['iat_rva'] + shift * (row['iat_rva'] in moved)}
                for row in normal['images'][KERNEL32]['imports']])

            malformed = plan_with(overlap_at, overlap_iat)
            self.assertNotIn(KERNEL32, malformed['images'])
            self.assertEqual(malformed['blockers'], [
                {'kind': 'invalid-image', 'module': KERNEL32,
                 'reason': 'partially overlapping import thunks'}])

    def test_ordinal_lookup_and_forwarder_cycle(self):
        with TemporaryDirectory(dir=self.scratch) as scratch:
            out = Path(scratch)
            for artifact in KERNEL32_ARTIFACTS:
                dest = out / artifact
                dest.parent.mkdir(parents=True, exist_ok=True)
                shutil.copyfile(self.out / artifact, dest)
            with _pe(out / KERNEL32_ARTIFACTS[1], [0]) as pe:
                native = {entry.name: entry.ordinal for entry in pe.DIRECTORY_ENTRY_EXPORT.symbols}
                self.assertNotIn(0xffff, native.values())
            path = out / KERNEL32_ARTIFACTS[0]
            with _pe(path, [0, 1]) as pe:
                symbols = {entry.name: entry for entry in pe.DIRECTORY_ENTRY_EXPORT.symbols}
                first, second = symbols[b'AddVectoredContinueHandler'], symbols[b'AddVectoredExceptionHandler']
                debug = symbols[b'DebugBreak']
                native_import = next(entry for entry in pe.DIRECTORY_ENTRY_IMPORT if entry.dll == b'ntdll.dll')
                kept, failed = native_import.imports[:2]
                kept_rva = kept.address - pe.OPTIONAL_HEADER.ImageBase
                failed_rva = failed.address - pe.OPTIONAL_HEADER.ImageBase
            with path.open('r+b') as stream:
                for entry, text in ((first, f'kernel32.#{second.ordinal}'),
                                    (second, f'kernel32.#{first.ordinal}'),
                                    (debug, f'ntdll.#{native[b"DbgBreakPoint"]}')):
                    replacement = text.encode('ascii') + b'\0'
                    self.assertLessEqual(len(replacement), len(entry.forwarder) + 1)
                    stream.seek(entry.forwarder_offset)
                    stream.write(replacement)
                for entry, ordinal in ((kept, native[kept.name]), (failed, 0xffff)):
                    stream.seek(entry.struct_table.get_file_offset())
                    stream.write(pack('<Q', 1 << 63 | ordinal))
            plan = self.plan(KERNEL32, KERNEL32_ARTIFACTS, out=out)
            record = plan['images'][KERNEL32]
            forwards = {row['symbol']: row for row in record['forwarders']}
            patches = {row['iat_rva']: row for row in record['imports']}
            self.assertEqual(patches[kept_rva]['symbol'], native[kept.name])
            self.assertEqual(patches[kept_rva]['target']['module'], NTDLL)
            self.assertEqual(plan['blockers'][patches[failed_rva]['blocker']],
                             {'kind': 'missing-export', 'module': NTDLL, 'symbol': 0xffff})
            self.assertEqual(forwards['DebugBreak']['target']['module'], NTDLL)
            loop = forwards[first.name.decode('ascii')]['blocker']
            self.assertEqual(forwards[second.name.decode('ascii')]['blocker'], loop)
            self.assertEqual(plan['blockers'][loop]['kind'], 'forwarder-cycle')
            self.assertEqual(plan['cycles'], [[KERNEL32]])
            self.assertIsNone(forwards[first.name.decode('ascii')]['target'])
            mapped = bytearray(record['size'])
            with self.assertRaisesRegex(ValueError, 'resolved imports'):
                bind_iat(mapped, record)
            self.assertEqual(unpack_from('<Q', mapped, kept_rva)[0], 0)


if __name__ == '__main__':
    import sys
    if len(sys.argv) not in (3, 4):
        raise SystemExit('usage: closure_test.py REACTOS_OUT SCRATCH_DIR [DESKTOP_ARTIFACTS]')
    ClosureTest.out, ClosureTest.scratch = map(Path, sys.argv[1:3])
    if len(sys.argv) == 4:
        ClosureTest.graphical_artifacts = Path(sys.argv[3]).read_text().splitlines()
        if not ClosureTest.graphical_artifacts:
            raise SystemExit('empty desktop artifact grant list')
    unittest.main(argv=sys.argv[:1])
