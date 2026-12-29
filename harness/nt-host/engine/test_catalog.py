"""NT package catalog checks. Run with python3 -IB harness/nt-host/engine/test_catalog.py.

No test builds an engine image or starts QEMU.
"""
import json
import os
from pathlib import Path
import struct
import subprocess
import sys
import tempfile
import unittest

HERE = Path(__file__).resolve().parent
sys.path.insert(0, str(HERE))
import app
import bootmedia
import catalog

GOOD = [('org.example.one', 'One', 2), ('org.example.two', 'Two', 3)]
# catalog.py's documented recipe, then every argument with a NUL after it.
SHELL = '''lines=$("$1" -B "$2" args "$3") || exit
mapfile -t grants <<<"$lines"
printf '%s\\0' "${grants[@]}"'''


def image(pages, fill):
    return b'RBP7' + fill * (pages * 4096 - 4)


def raw_index(*records, count=None):
    """Encode (ID, label, pages) records of bytes without catalog.py's checks."""
    data = struct.pack('<4sBBH', b'RNTC', 1, len(records) if count is None else count, 0)
    for identifier, label, pages in records:
        data += struct.pack('<IBB', pages, len(identifier), len(label)) + identifier + label
    return data


RVA = 0x10230000
DLL_RVA = 0x10200000


def boot_record(offset, size, rva, name, reserved=0):
    return struct.pack('<IIII96s', offset, size, rva, reserved, name.encode('utf-16-le'))


def portable(rva, flags=0x22, entry=0x1000, machine=0x8664, base=None, length=0x3000):
    """Return the headers of a PE file linked at an engine RVA."""
    data = bytearray(0x400)
    data[:2] = b'MZ'
    struct.pack_into('<I', data, 0x3c, 0x80)
    struct.pack_into('<4sH', data, 0x80, b'PE\0\0', machine)
    struct.pack_into('<HH', data, 0x80 + 22, flags, 0x20b)
    struct.pack_into('<I', data, 0x80 + 24 + 16, entry)
    struct.pack_into('<Q', data, 0x80 + 24 + 24, 0x8000000000 + rva if base is None else base)
    struct.pack_into('<I', data, 0x80 + 24 + 56, length)
    return bytes(data)


def launch(name='app.exe', arguments='', package=True):
    return app.launch_record(app.External((Path('/') / name,), (), arguments, app.SYSTEM, package))


def program_files(rva=RVA):
    """Return (name, bytes, image RVA) for a system DLL, a private DLL, the EXE and its launch record."""
    return [('ntdll_vista.dll', b'system', 0x2030000), ('private.dll', portable(DLL_RVA, 0x2022), DLL_RVA),
            ('App.exe', portable(rva), rva), ('rbtlaunch.bin', launch('App.exe'), 0)]


def many_files(count):
    """Pad program_files() to count, keeping the EXE and its launch record last."""
    files = program_files()
    padding = [(f'data{number}.bin', b'data', 0) for number in range(count - len(files))]
    return [*files[:2], *padding, *files[2:]]


def directory(records):
    return struct.pack('<II', len(records), 0) + b''.join(records)


def program_pages(files, records=None):
    """Return {RVA: (tag kind, bytes)} for a boot volume and its external images."""
    pages, made, offset = {0x1000: (2, b''), 0x20000: (2, b'')}, [], 0xc000000
    for name, data, rva in files:
        made.append(boot_record(offset, len(data), rva, name))
        for at in range(0, len(data), 4096):
            pages[offset] = 0, data[at:at + 4096]
            offset += 4096
        if rva >= 0x10200000:
            pages[rva & -4096], pages[(rva & -4096) + 4096] = (1, b''), (2, b'')
    bootmedia.map_directory(directory(made if records is None else records), pages)
    return pages


def program_image(pages, tags=None):
    """Encode pages as compose.py's emit does for RBP7, with two grants."""
    order = sorted(pages)
    tags = [rva | pages[rva][0] for rva in order] if tags is None else tags
    header = struct.pack('<4sIHHHH', b'RBP7', 0x1000, 2, 1024, 1024, 0) + struct.pack(f'<{len(tags)}I', *tags)
    return header.ljust(128 * 4096, b'\0') + b''.join(pages[rva][1].ljust(4096, b'\0') for rva in order)


class CatalogTests(unittest.TestCase):
    def setUp(self):
        directory = tempfile.TemporaryDirectory()
        self.addCleanup(directory.cleanup)
        self.root = Path(directory.name).resolve()

    def publish(self, name='out'):
        """Publish GOOD with synthetic images."""
        out = self.root / name
        digests = []
        for number, (_, _, pages) in enumerate(GOOD):
            path = out / str(number) / 'engine.pages'
            path.parent.mkdir(parents=True)
            path.write_bytes(image(pages, b'a'))
            digests.append(catalog.inspect_image(path)[1])
        catalog.publish(out, GOOD, digests)
        return out

    def manifest(self, name, identifier, label, **changes):
        folder = self.root / name
        folder.mkdir()
        (folder / 'app.exe').write_bytes(b'MZ')
        path = folder / 'app.json'
        path.write_text(json.dumps({'id': identifier, 'label': label, 'exe': 'app.exe', **changes}),
                        encoding='utf-8')
        return path

    def run_app(self, **settings):
        """Run app.py --dialogs, as build.sh does, with only these settings."""
        environment = {name: value for name, value in os.environ.items() if not name.startswith(('RBT_NT_', 'NT_'))}
        environment.update((name, str(value)) for name, value in settings.items())
        return subprocess.run([sys.executable, '-B', str(HERE / 'app.py'), '--dialogs'], env=environment,
                              stdin=subprocess.DEVNULL, capture_output=True, text=True, timeout=60)

    def assert_dialogs(self, expected, **settings):
        result = self.run_app(**settings)
        self.assertEqual((result.returncode, result.stdout, result.stderr), (0, expected + '\n', ''))

    def run_cli(self, *arguments):
        return subprocess.run([sys.executable, '-B', str(HERE / 'catalog.py'), *map(str, arguments)],
                              stdin=subprocess.DEVNULL, capture_output=True, timeout=60)

    def assert_granted(self, out):
        result = self.run_cli('args', out)
        self.assertEqual((result.returncode, result.stderr), (0, b''))

    def assert_refused(self, out, message):
        result = self.run_cli('args', out)
        self.assertNotEqual(result.returncode, 0)
        self.assertEqual(result.stdout, b'')
        self.assertIn(message, result.stderr)

    def test_id_policy(self):
        for identifier in ('a', 'a.b', 'a-.b', 'org.example.app-2', 'a' * 63):
            with self.subTest(identifier):
                package = (identifier, 'App', 2)
                self.assertEqual(catalog.decode(catalog.encode([package])), [package])
        for identifier in ('', 'a.', 'a..b', 'a...b', '.a', '-a', '1a', 'A', 'a_b', 'a/b', 'a:b',
                           'a b', 'a\n', 'a' * 64):
            with self.subTest(identifier):
                with self.assertRaisesRegex(ValueError, 'invalid package ID'):
                    catalog.encode([(identifier, 'App', 2)])
                with self.assertRaisesRegex(ValueError, 'invalid package ID'):
                    catalog.decode(raw_index((identifier.encode(), b'App', 2)))

    def test_ambiguous_labels(self):
        for first, second in (('App', 'App'), ('App', 'aPP'), ('App', 'Fresh App'), ('fresh app', 'App')):
            with self.subTest(first=first, second=second):
                with self.assertRaisesRegex(ValueError, 'ambiguous label'):
                    catalog.encode([('a', first, 2), ('b', second, 2)])
                with self.assertRaisesRegex(ValueError, 'ambiguous label'):
                    catalog.decode(raw_index((b'a', first.encode(), 2), (b'b', second.encode(), 2)))
        packages = [('a', 'App', 2), ('b', 'App 2', 2), ('c', 'Fresh', 2)]
        self.assertEqual(catalog.decode(catalog.encode(packages)), packages)

    def test_invalid_entries(self):
        good = (b'a', b'App', 2)
        cases = (
            ('no packages', []),
            ('nine packages', [(b'a%d' % n, b'App %d' % n, 2) for n in range(9)]),
            ('duplicate ID', [good, (b'a', b'Other', 2)]),
            ('empty label', [(b'a', b'', 2)]),
            ('long label', [(b'a', b'x' * 64, 2)]),
            ('control character', [(b'a', b'A\tB', 2)]),
            ('not ASCII', [(b'a', b'\xff', 2)]),
            ('one page', [(b'a', b'App', 1)]),
            ('too many pages', [(b'a', b'App', 16393)]),
            ('top bit in pages', [(b'a', b'App', 0x80000002)]))
        for name, records in cases:
            with self.subTest(name), self.assertRaises(ValueError):
                catalog.decode(raw_index(*records))

    def test_malformed_index(self):
        good = catalog.encode(GOOD)
        self.assertEqual(catalog.decode(good), GOOD)
        for size in range(len(good)):
            with self.subTest(size=size), self.assertRaises(ValueError):
                catalog.decode(good[:size])
        cases = (
            ('trailing byte', good + b'\0'),
            ('uncounted record', raw_index((b'a', b'App', 2), (b'b', b'Other', 2), count=1)),
            ('oversized', good + bytes(2000)),
            ('magic', b'X' + good[1:]),
            ('version', good[:4] + b'\2' + good[5:]),
            ('reserved', good[:6] + b'\1' + good[7:]))
        for name, data in cases:
            with self.subTest(name), self.assertRaises(ValueError):
                catalog.decode(data)

    def test_same_length_image_substitution(self):
        out = self.publish()
        self.assert_granted(out)
        path = out / '1' / 'engine.pages'
        path.write_bytes(image(3, b'b'))
        self.assert_refused(out, b'changed since the build')
        path.write_bytes(image(3, b'a'))
        self.assert_granted(out)

    def test_same_length_index_substitution(self):
        out = self.publish()
        (out / 'index').write_bytes(catalog.encode([('org.example.one', 'Won', 2), GOOD[1]]))
        self.assert_refused(out, b'changed since the build')

    def test_missing_digests(self):
        out = self.publish()
        (out / 'digests').unlink()
        self.assert_refused(out, b'digests')

    def test_failed_build_withdraws_catalog(self):
        one = self.manifest('one', 'org.example.one', 'One')
        same = self.manifest('same', 'org.example.same', 'ONE')
        dots = self.manifest('dots', 'org..example', 'Dots')
        # catalog.py looks for the cache last. Without one it never runs build.sh.
        cache = self.root / 'no-cache'
        for name, manifests, message in (
                ('label', (one, same), b'ambiguous label'),
                ('id', (one, dots), b'org..example'),
                ('cache', (one,), b'no-cache')):
            with self.subTest(name):
                out = self.publish(name)
                self.assert_granted(out)
                result = self.run_cli('build', cache, out, *manifests)
                self.assertNotEqual(result.returncode, 0)
                self.assertIn(message, result.stderr)
                self.assert_refused(out, b'index')

    def test_dialogs(self):
        default = self.manifest('default', 'org.example.default', 'Default')
        self.assertEqual(app.package_manifest(default)['dialogs'], 'explorer')
        self.assert_dialogs('explorer', RBT_NT_PACKAGE=default)
        for value in ('explorer', 'private'):
            with self.subTest(value):
                path = self.manifest(value, 'org.example.app', 'App', dialogs=value)
                self.assertEqual(app.package_manifest(path)['dialogs'], value)
                self.assert_dialogs(value, RBT_NT_PACKAGE=path)
        # Without a manifest there is no choice.
        self.assert_dialogs('explorer')
        self.assert_dialogs('explorer', RBT_NT_APP=default.parent / 'app.exe')

    def test_invalid_dialogs(self):
        for number, value in enumerate(('', 'Private', 'EXPLORER', 'private ', 'private\n', 'stock',
                                        None, True, 1, ['private'], {})):
            with self.subTest(value=value):
                path = self.manifest(f'bad{number}', 'org.example.app', 'App', dialogs=value)
                with self.assertRaisesRegex(ValueError, 'dialogs must be'):
                    app.package_manifest(path)
                result = self.run_app(RBT_NT_PACKAGE=path)
                self.assertNotEqual(result.returncode, 0)
                self.assertEqual(result.stdout, '')

    def test_domain_dialogs(self):
        """Both programs of a domain proof share one comdlg32."""
        paths = {}
        for side in ('a', 'b'):
            for value in (None, 'explorer', 'private'):
                changes = {} if value is None else {'dialogs': value}
                path = self.manifest(f'{side}-{value}', f'org.example.{side}', side, exe=f'{side}.exe', **changes)
                (path.parent / 'app.exe').rename(path.parent / f'{side}.exe')
                paths[side, value] = path
        for first in (None, 'explorer', 'private'):
            for second in (None, 'explorer', 'private'):
                with self.subTest(first=first, second=second):
                    settings = {'RBT_NT_PACKAGE': paths['a', first], 'RBT_NT_DOMAIN_PROOF': paths['b', second],
                                'RBT_NT_SPLIT': '1'}
                    if (first or 'explorer') == (second or 'explorer'):
                        self.assert_dialogs(first or 'explorer', **settings)
                    else:
                        result = self.run_app(**settings)
                        self.assertNotEqual(result.returncode, 0)
                        self.assertEqual(result.stdout, '')
                        self.assertIn('must use the same dialogs', result.stderr)

    def test_shell_arguments(self):
        out = self.publish('a,b \'c\' "d" $(e) `f` * ; \\g ')
        result = subprocess.run(['bash', '-c', SHELL, 'bash', sys.executable, str(HERE / 'catalog.py'), str(out)],
                                stdin=subprocess.DEVNULL, capture_output=True, timeout=60)
        self.assertEqual((result.returncode, result.stderr), (0, b''))
        expected = []
        for key, path in (('opt/fsc/home-nt', out / 'index'),
                          ('opt/fsc/home-nt-0', out / '0' / 'engine.pages'),
                          ('opt/fsc/home-nt-1', out / '1' / 'engine.pages')):
            expected += ['-fw_cfg', f'name={key},file=' + str(path).replace(',', ',,')]
        self.assertEqual(result.stdout.decode().split('\0'), expected + [''])

    def test_newline_in_path(self):
        self.assert_refused(self.publish('a\nb'), b'a line cannot hold this path')

    def publish_programs(self, *images, name='out'):
        """Publish org.example.p0, p1, ... with these image bytes and true digests."""
        out = self.root / name
        packages, digests = [], []
        for number, data in enumerate(images):
            path = out / str(number) / 'engine.pages'
            path.parent.mkdir(parents=True, exist_ok=True)
            path.write_bytes(data)
            pages, digest = catalog.inspect_image(path)
            packages.append((f'org.example.p{number}', f'P{number}', pages))
            digests.append(digest)
        catalog.publish(out, packages, digests)
        return out

    def assert_no_selector(self, out, number, expected, message):
        result = self.run_cli('selector', out, number, expected)
        self.assertNotEqual(result.returncode, 0)
        self.assertEqual(result.stdout, b'')
        self.assertIn(message, result.stderr)

    def test_selector_output(self):
        other = 0x3fbf0000
        out = self.publish_programs(program_image(program_pages(program_files())),
                                    program_image(program_pages(program_files(other))))
        before = {path: path.read_bytes() for path in out.rglob('*') if path.is_file()}
        for number, rva in enumerate((RVA, other)):
            identifier = f'nt:org.example.p{number}'
            result = self.run_cli('selector', out, number, identifier)
            self.assertEqual((result.returncode, result.stdout, result.stderr),
                             (0, struct.pack('<H', rva >> 16) + identifier.encode(), b''))
        # A selector is only ever output: it leaves no file, and args grants no more than before.
        self.assertEqual({path: path.read_bytes() for path in out.rglob('*') if path.is_file()}, before)
        result = self.run_cli('args', out)
        expected = []
        for key, path in (('home-nt', 'index'), ('home-nt-0', '0/engine.pages'), ('home-nt-1', '1/engine.pages')):
            expected += ['-fw_cfg', f'name=opt/fsc/{key},file={out / path}']
        self.assertEqual((result.returncode, result.stdout.decode().splitlines()), (0, expected))

    def test_selector_identity(self):
        good = program_image(program_pages(program_files()))
        out = self.publish_programs(good, good)
        first = 'nt:org.example.p0'
        for expected in ('nt:org.example.p1', 'org.example.p0', 'NT:org.example.p0', 'nt:org.example.P0',
                         first + ' ', first + '\n', 'nt:nt:org.example.p0', 'nt:', '', 'App.exe', 'P0'):
            with self.subTest(expected=expected):
                self.assert_no_selector(out, 0, expected, b'package 0 is nt:org.example.p0, not ')
        self.assert_no_selector(out, 1, first, b'package 1 is nt:org.example.p1, not ')
        for number in ('', '00', '01', '+0', '-0', ' 0', '0 ', '0\n', '0x0', '1_0', '\u0660', '0.0', '9' * 5000):
            with self.subTest(number=number[:8]):
                self.assert_no_selector(out, number, first, b'not a canonical package number')
        self.assert_no_selector(out, 2, 'nt:org.example.p2', b'no package 2')

    def test_selector_usage(self):
        out = self.publish_programs(program_image(program_pages(program_files())))
        for arguments in ((), (out,), (out, 0), (out, 0, 'nt:org.example.p0', 'more')):
            with self.subTest(count=len(arguments)):
                result = self.run_cli('selector', *arguments)
                self.assertNotEqual(result.returncode, 0)
                self.assertEqual(result.stdout, b'')
                self.assertIn(b'usage:', result.stderr)

    def test_selector_checks_whole_catalog(self):
        good = program_image(program_pages(program_files()))
        out = self.publish_programs(good, good)
        identifier = 'nt:org.example.p0'
        expected = struct.pack('<H', RVA >> 16) + identifier.encode()
        for number in (0, 1):
            path = out / str(number) / 'engine.pages'
            for name, data, message in (('changed', good[:-1] + b'x', b'changed since the build'),
                                        ('grown', good + bytes(4096), b'but the index gives'),
                                        ('missing', None, b'No such file')):
                with self.subTest(name, number=number):
                    path.unlink() if data is None else path.write_bytes(data)
                    self.assert_no_selector(out, 0, identifier, message)
                    path.write_bytes(good)
                    self.assertEqual(catalog.selector(out, '0', identifier), expected)
        digests = (out / 'digests').read_bytes()
        (out / 'digests').write_bytes(digests[:-1])
        self.assert_no_selector(out, 0, identifier, b'changed since the build')
        (out / 'digests').write_bytes(digests)
        (out / 'index').unlink()
        self.assert_no_selector(out, 0, identifier, b'index')

    def test_selector_ignores_unselected_content(self):
        """An intact package without a program is refused only when it is selected."""
        out = self.publish_programs(image(2, b'a'), program_image(program_pages(program_files())))
        self.assertEqual(catalog.selector(out, '1', 'nt:org.example.p1'),
                         struct.pack('<H', RVA >> 16) + b'nt:org.example.p1')
        self.assert_no_selector(out, 0, 'nt:org.example.p0', b'not an RBP7 image')

    def assert_bad_image(self, data, message):
        """Give an image true digests, so that only its contents can refuse it."""
        out = self.publish_programs(data)
        with self.assertRaisesRegex(ValueError, message):
            catalog.selector(out, '0', 'nt:org.example.p0')

    def test_selector_page_directory(self):
        pages = program_pages(program_files())
        good = program_image(pages)
        tags = [rva | pages[rva][0] for rva in sorted(pages)]
        raw = tags.index(0xc000000)

        def patched(offset, value):
            return good[:offset] + value + good[offset + len(value):]

        def retagged(at, *values):
            return program_image(pages, tags[:at] + list(values) + tags[at + len(values):])

        for name, data, message in (
                ('RBP6', b'RBP6' + good[4:], 'not an RBP7 image'),
                ('only a header', good[:128 * 4096], 'not an RBP7 image'),
                ('no grants', patched(8, bytes(2)), 'directory counts'),
                ('too many grants', patched(8, b'\x11\0'), 'directory counts'),
                ('one grant', patched(8, b'\1\0'), 'invalid page tag|padding'),
                ('grant padding', patched(14, b'\1'), 'padding'),
                ('missing page', good[:-4096], 'padding'),
                ('extra page', good + bytes(4096), 'invalid page tag'),
                ('unaligned tag', retagged(0, tags[0] + 4), 'invalid page tag'),
                ('repeated tag', retagged(1, tags[0]), 'invalid page tag'),
                ('unordered tags', retagged(0, tags[1], tags[0]), 'invalid page tag'),
                ('writable boot file', retagged(raw, tags[raw] | 3), 'invalid page tag'),
                ('file kind outside the files', retagged(0, tags[0] & ~3), 'invalid page tag')):
            with self.subTest(name):
                self.assert_bad_image(data, message)
        # The directory's capacity, without building that many pages.
        path = self.root / 'large'
        with open(path, 'wb') as file:
            file.write(good[:128 * 4096])
            file.truncate((128 + 131069) * 4096)
        with self.assertRaisesRegex(ValueError, 'directory counts'):
            catalog.program_unit(path)

    def test_selector_boot_volume(self):
        files = program_files()
        base = program_pages(files)
        media = base[0xe02000][1]
        records = [media[8 + 112 * n:120 + 112 * n] for n in range(len(files))]
        exe = struct.unpack_from('<III', records[2])

        def changed(*replacement):
            return program_pages(files, [*records[:2], *replacement, records[3]])

        def patched(data):
            return {**base, 0xe02000: (1, data + media[len(data):])}

        for name, pages, message in (
                ('no directory', {rva: page for rva, page in base.items() if rva != 0xe02000}, 'not mapped'),
                ('half a directory', {rva: page for rva, page in base.items() if rva != 0xe03000}, 'not mapped'),
                ('writable directory', {**base, 0xe02000: (3, media)}, 'not mapped'),
                ('no files', patched(bytes(4)), 'malformed boot volume'),
                ('110 files', patched(struct.pack('<I', 110)), 'malformed boot volume'),
                ('huge count', patched(b'\xff' * 4), 'malformed boot volume'),
                ('uncounted file', patched(struct.pack('<I', 3)), 'malformed boot volume'),
                ('reserved header', patched(struct.pack('<II', 4, 1)), 'malformed boot volume'),
                ('counted blank', patched(struct.pack('<I', 5)), 'invalid boot file name'),
                ('reserved field', changed(boot_record(*exe, 'App.exe', 1)), 'invalid boot file record'),
                ('unaligned file', changed(boot_record(exe[0] + 1, *exe[1:], 'App.exe')), 'invalid boot file record'),
                ('file outside', changed(boot_record(0x1000, *exe[1:], 'App.exe')), 'invalid boot file record'),
                ('empty file', changed(boot_record(exe[0], 0, exe[2], 'App.exe')), 'invalid boot file record'),
                ('oversized file', changed(boot_record(exe[0], 0x4000000, exe[2], 'App.exe')),
                 'invalid boot file record'),
                ('unaligned unit', changed(boot_record(*exe[:2], RVA + 4096, 'App.exe')), 'invalid boot file record'),
                ('unit between windows', changed(boot_record(*exe[:2], 0x4000000, 'App.exe')),
                 'invalid boot file record'),
                ('unit past the window', changed(boot_record(*exe[:2], 0x3fc00000, 'App.exe')),
                 'invalid boot file record'),
                ('unterminated name', changed(boot_record(*exe, 'a' * 44 + '.exe')), 'invalid boot file name'),
                ('text after the name', changed(boot_record(*exe, 'App.exe\0x')), 'invalid boot file name'),
                ('same name', changed(records[2], boot_record(*exe[:2], 0x10300000, 'APP.EXE')), 'ambiguous'),
                ('same unit', changed(records[2], boot_record(*exe, 'other.exe')), 'ambiguous'),
                ('missing EXE', changed(), 'external programs are'),
                ('EXE without an image', changed(boot_record(*exe[:2], 0, 'App.exe')), 'external programs are'),
                ('EXE in a system image', changed(boot_record(*exe[:2], 0x2100000, 'App.exe')),
                 'external programs are'),
                ('unmapped file', changed(boot_record(0xcf00000, *exe[1:], 'App.exe')), 'not mapped')):
            with self.subTest(name):
                self.assert_bad_image(program_image(pages), message)

    def test_directory_pages(self):
        """Up to 73 files keep the two-page layout. Record 74 adds the third page."""
        records = [boot_record(0xc000000 + 4096 * number, 1, 0, f'f{number}') for number in range(110)]
        self.assertEqual(bootmedia.FILE_MAX, 109)
        for count, size in ((0, 2), (1, 2), (65, 2), (73, 2), (74, 3), (109, 3)):
            with self.subTest(count=count):
                media, pages = directory(records[:count]), {}
                bootmedia.map_directory(media, pages)
                self.assertEqual(sorted(pages), [0xe02000, 0xe03000, 0xe04000][:size])
                self.assertEqual({kind for kind, _ in pages.values()}, {1})
                self.assertEqual(b''.join(pages[rva][1] for rva in sorted(pages)), media.ljust(size * 4096, b'\0'))

        good = directory(records[:74])
        for name, media, message in (
                ('110 files', directory(records), 'exceed the limit of 109'),
                ('huge count', b'\xff' * 4 + good[4:], 'exceed the limit of 109'),
                ('no header', good[:7], 'no header'),
                ('reserved header', good[:4] + b'\1' + good[5:], 'malformed'),
                ('truncated', good[:-1], 'malformed'),
                ('uncounted record', good + records[74], 'malformed')):
            with self.subTest(name):
                pages = {}
                with self.assertRaisesRegex(ValueError, message):
                    bootmedia.map_directory(media, pages)
                self.assertEqual(pages, {})
        # A small directory reserves the third page too.
        for count in (1, 74):
            for rva in (0xe02000, 0xe03000, 0xe04000):
                with self.subTest(count=count, rva=hex(rva)):
                    pages = {rva: (1, bytes(4096))}
                    with self.assertRaisesRegex(ValueError, 'overlaps the mapped page'):
                        bootmedia.map_directory(directory(records[:count]), pages)
                    self.assertEqual(list(pages), [rva])

    def test_selector_large_volume(self):
        for count in (65, 73, 74, 75, 109):
            with self.subTest(count=count):
                pages = program_pages(many_files(count))
                self.assertEqual(0xe04000 in pages, count > 73)
                out = self.publish_programs(program_image(pages))
                self.assertEqual(catalog.selector(out, '0', 'nt:org.example.p0'),
                                 struct.pack('<H', RVA >> 16) + b'nt:org.example.p0')

    def test_selector_third_page(self):
        small, large = (program_pages(many_files(count)) for count in (73, 109))
        first, third = large[0xe02000][1], large[0xe04000][1]

        def without(pages, rva):
            return {at: page for at, page in pages.items() if at != rva}

        def recount(pages, count):
            return {**pages, 0xe02000: (1, struct.pack('<I', count) + pages[0xe02000][1][4:])}

        for name, pages, message in (
                ('missing', without(large, 0xe04000), 'not mapped'),
                ('executable', {**large, 0xe04000: (2, third)}, 'not mapped'),
                ('writable', {**large, 0xe04000: (3, third)}, 'not mapped'),
                ('second page missing', without(large, 0xe03000), 'not mapped'),
                ('blank', {**large, 0xe04000: (1, b'')}, 'invalid boot file name'),
                ('tail', {**large, 0xe04000: (1, third[:-1] + b'x')}, 'malformed boot volume'),
                ('uncounted record', recount(large, 108), 'malformed boot volume'),
                ('110 files', recount(large, 110), 'malformed boot volume'),
                ('reserved header', {**large, 0xe02000: (1, first[:4] + b'\1' + first[5:])}, 'malformed boot volume'),
                ('not needed', {**small, 0xe04000: (1, b'')}, 'does not need'),
                ('needed by the count alone', recount(small, 74), 'not mapped'),
                ('tail of two pages', {**small, 0xe03000: (1, small[0xe03000][1][:-1] + b'x')},
                 'malformed boot volume')):
            with self.subTest(name):
                self.assert_bad_image(program_image(pages), message)

    def test_selector_launch_record(self):
        good = launch('App.exe')

        def patched(field, value):
            data = bytearray(good)
            struct.pack_into('<I', data, 4 * field, value)
            return bytes(data)

        for name, record, message in (
                ('magic', patched(0, 0), 'invalid header'),
                ('version', patched(1, 1), 'invalid header'),
                ('size', patched(2, len(good) + 2), 'invalid header'),
                ('no package flag', launch('App.exe', package=False), 'invalid header'),
                ('unknown flag', patched(3, 5), 'invalid header'),
                ('empty application', patched(4, 0), 'invalid header'),
                ('huge length', patched(5, 0xffffffff), 'invalid header'),
                ('trailing bytes', good + b'\0\0', 'invalid header'),
                ('truncated', good[:27], 'invalid boot file record'),
                ('no terminator', good[:-2] + b'x\0', 'invalid string'),
                ('other directory', good.replace('System32\\App'.encode('utf-16-le'),
                                                 'System32\\..\\'.encode('utf-16-le')), 'invalid application'),
                ('other command', good.replace('"C:'.encode('utf-16-le'), '"D:'.encode('utf-16-le')),
                 'another program'),
                ('a DLL', launch('private.dll'), 'invalid application'),
                ('another EXE', launch('other.exe'), 'launches other.exe, but')):
            with self.subTest(name):
                files = [*program_files()[:3], ('rbtlaunch.bin', record, 0)]
                self.assert_bad_image(program_image(program_pages(files)), message)
        self.assert_bad_image(program_image(program_pages(program_files()[:3])), 'no external launch')
        peer = ('rbtpeer.bin', good, 0)
        self.assert_bad_image(program_image(program_pages([*program_files(), peer])), 'two programs')
        # The record's name matches in any case, and arguments may span pages.
        files = [*program_files()[:3], ('rbtlaunch.bin', launch('APP.exe', 'x' * 9000), 0)]
        out = self.publish_programs(program_image(program_pages(files)))
        self.assertEqual(catalog.selector(out, '0', 'nt:org.example.p0')[:2], struct.pack('<H', RVA >> 16))

    def test_selector_program(self):
        good = portable(RVA)
        for name, data, message in (
                ('a DLL named EXE', portable(RVA, 0x2022), 'external programs are'),
                ('not executable', portable(RVA, 0x20), 'not an AMD64 PE'),
                ('i386', portable(RVA, machine=0x14c), 'not an AMD64 PE'),
                ('no PE signature', good.replace(b'PE\0\0', b'NE\0\0'), 'not an AMD64 PE'),
                ('no DOS signature', b'ZM' + good[2:], 'not a PE file'),
                ('header past the end', good[:0x3c] + b'\xff' * 4 + good[0x40:], 'not a PE file'),
                ('short file', good[:0x20], 'not a PE file'),
                ('linked elsewhere', portable(RVA, base=0x140000000), 'not mapped at its RVA'),
                ('past the window', portable(RVA, length=0x3fc00000 - RVA + 1), 'not mapped at its RVA'),
                ('no entry', portable(RVA, entry=0), 'entry point'),
                ('entry in the header', portable(RVA, entry=0x10), 'entry point'),
                ('entry on an unmapped page', portable(RVA, entry=0x2000), 'entry point'),
                ('entry past the image', portable(RVA, entry=0x3000), 'entry point')):
            with self.subTest(name):
                files = program_files()
                files[2] = 'App.exe', data, RVA
                self.assert_bad_image(program_image(program_pages(files)), message)

        base = program_pages(program_files())
        for name, at, page, message in (('unmapped image', RVA, None, 'not mapped at its RVA'),
                                        ('unmapped code', RVA + 4096, None, 'entry point'),
                                        ('read-only code', RVA + 4096, (1, b''), 'entry point'),
                                        ('writable code', RVA + 4096, (3, b''), 'entry point')):
            with self.subTest(name):
                pages = {rva: value for rva, value in base.items() if rva != at}
                if page:
                    pages[at] = page
                self.assert_bad_image(program_image(pages), message)
        second = ('second.exe', portable(0x10300000), 0x10300000)
        self.assert_bad_image(program_image(program_pages([*program_files(), second])), 'external programs are')


if __name__ == '__main__':
    unittest.main()
