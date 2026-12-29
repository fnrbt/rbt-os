"""Boot volume capacity checks from native.py's packer to catalog.py's reader.

PYTHONPATH=CACHE/pefile.whl python3 -B harness/nt-host/engine/test_bootmedia.py

Only the pefile module is needed, not an engine build or the stock images.
"""
from contextlib import chdir, redirect_stdout
import hashlib
import io
import json
import os
from pathlib import Path
import struct
import subprocess
import sys
import tempfile
import unittest
from unittest import mock

HERE = Path(__file__).resolve().parent
sys.path[:0] = [str(HERE), str(HERE.parents[2] / 'user/nt/modules')]

import bootmedia
import catalog
from compose import emit
import native
import pack as packer
import pefile
from test_catalog import RVA, directory, many_files, portable

ENTRY = 0x1000
COMCTL_RVA = 0x2b00000
MANIFESTS = (('five.manifest', b'5' * 5000), ('six.manifest', b'6' * 1611))


def comctl(base=None):
    """Return a DLL's headers, linked at base or else at its place in the engine."""
    data = bytearray(portable(COMCTL_RVA, 0x2022, base=base))
    struct.pack_into('<I', data, 0x80 + 84, len(data))  # SizeOfHeaders.
    return bytes(data)


def sxs_volume(count=5):
    """Return a directory's records and the pages of a volume whose third file is comctl32.dll."""
    pages = {COMCTL_RVA: (1, comctl().ljust(native.PAGE, b'\0'))}
    files = many_files(count - 1)
    files.insert(2, ('comctl32.dll', comctl(0x140000000), COMCTL_RVA))
    records, offset = [], native.ENGINE_FILES
    for name, raw, rva in files:
        record, offset = native._pack_raw_file(pages, name, raw, offset, rva)
        records.append(record)
    return records, pages, offset


class BootMediaTests(unittest.TestCase):
    def setUp(self):
        folder = tempfile.TemporaryDirectory()
        self.addCleanup(folder.cleanup)
        self.root = Path(folder.name).resolve()
        self.enterContext(chdir(self.root))
        self.enterContext(redirect_stdout(io.StringIO()))
        # Each test starts without a selection. The caller's environment comes back after it.
        self.enterContext(mock.patch.dict(os.environ))
        for name in list(os.environ):
            if name.startswith('RBT_NT_') or name in ('NT_CAPDLLS', 'NT_PUZZLES'):
                del os.environ[name]

    def test_packed_program(self):
        """Pack files, emit an RBP7 image and find its program again."""
        Path('bridge.bin').write_bytes(b'\xcc' * 65)
        for count in (4, 73, 74, 109):
            with self.subTest(count=count):
                pages = {ENTRY: (2, bytes(native.PAGE))}
                records, offset = [], native.ENGINE_FILES
                for name, raw, rva in many_files(count):
                    record, offset = native._pack_raw_file(pages, name, raw, offset, rva)
                    records.append(record)
                    if rva >= native.ENGINE_IMAGE_START:
                        pages[rva] = 1, bytes(native.PAGE)
                        pages[rva + native.PAGE] = 2, bytes(native.PAGE)
                bootmedia.map_directory(directory(records), pages)
                emit('engine.pages', pages, ENTRY, grants=(4 << 20, 4 << 20), engine=True)
                self.assertEqual(catalog.program_unit('engine.pages'), RVA >> 16)

    def test_external_capacity(self):
        self.assertEqual(native.MEDIA_FILE_MAX, 109)
        # NT_CAPDLLS adds a DLL. native.py reads it only at import, and this process
        # may have imported it with either setting.
        for value, expected in (('0', '67\n'), ('1', '66\n')):
            with self.subTest(NT_CAPDLLS=value):
                result = subprocess.run([sys.executable, '-B', '-c',
                                         'import native; print(native.desktop_external_capacity())'],
                                        env={**os.environ, 'NT_CAPDLLS': value,
                                             'PYTHONPATH': os.pathsep.join(sys.path)},
                                        capture_output=True, text=True, timeout=60)
                self.assertEqual((result.returncode, result.stdout, result.stderr), (0, expected, ''))

    def test_selection_limit(self):
        """The packer refuses a file too many before it stages the first system image."""
        capacity = native.desktop_external_capacity()
        names = ['app.exe', *(f'private{number}.dll' for number in range(40))]
        names += [f'data{number}.bin' for number in range(capacity + 1 - len(names))]
        for name in names:
            (self.root / name).write_bytes(b'MZ')
        missing = self.root / 'missing'

        def pack(count):
            paths = [str(self.root / name) for name in names[:count]]
            os.environ.update(RBT_NT_APP=paths[0], RBT_NT_DLLS=':'.join(paths[1:41]),
                              RBT_NT_DATA=':'.join(paths[41:]))
            native._pack_gui(missing, missing / 'out', {}, gui_entry=0, session_image=missing / 'smss.exe',
                             desktop_out=missing / 'desktop')

        # Without a cache, a selection that fits fails at the first system image.
        with self.assertRaises(FileNotFoundError):
            pack(capacity)
        with self.assertRaisesRegex(ValueError, '110 boot volume files exceed the limit of 109'):
            pack(capacity + 1)

    def test_sxs_opt_in(self):
        """A malformed or misplaced opt-in fails before anything is written."""
        work = self.root / 'work'
        split = {'RBT_NT_SPLIT': '1', 'RBT_NT_DESKTOP_SPLIT': '1'}
        package = {**split, 'RBT_NT_PACKAGE': str(self.root / 'app.json')}
        for value, settings, profile, message in (
                *((value, package, '--desktop', 'RBT_NT_SXS_PROBE must be 0 or 1')
                  for value in ('2', '01', ' 1', 'yes')),
                ('1', {}, None, 'RBT_NT_SXS_PROBE=1 requires'),
                ('1', {}, '--desktop', 'RBT_NT_SXS_PROBE=1 requires'),
                ('1', {**split, 'RBT_NT_APP': '/app.exe'}, '--desktop', 'RBT_NT_SXS_PROBE=1 requires'),
                ('1', {**package, 'RBT_NT_DOMAIN_PROOF': '/b.json'}, '--desktop', 'RBT_NT_SXS_PROBE=1 requires'),
                ('1', {**package, 'NT_CAPDLLS': '1'}, '--desktop', 'RBT_NT_SXS_PROBE=1 requires')):
            with (self.subTest(value=value, settings=settings, profile=profile),
                  mock.patch.dict(os.environ, {**settings, 'RBT_NT_SXS_PROBE': value}),
                  self.assertRaisesRegex(ValueError, message)):
                packer.pack(self.root / 'cache', self.root / 'out', work, profile)
        self.assertFalse(work.exists())

    def test_sxs_selection(self):
        """Only the probe's own package gets as far as its trusted build."""
        missing = self.root / 'missing'
        for name in ('sxsprobe.exe', 'SXSPROBE.exe', 'other.exe', 'private.dll', 'data.bin'):
            (self.root / name).write_bytes(b'MZ')
        path = self.root / 'app.json'
        good = {'id': 'org.rbt.sxsprobe', 'label': 'SxS Probe', 'exe': 'sxsprobe.exe', 'noninteractive': True}

        def pack(sxs=native.SXS_PROBE, settings=None, **changes):
            path.write_text(json.dumps({**good, **changes}), encoding='utf-8')
            with mock.patch.dict(os.environ, {'RBT_NT_PACKAGE': str(path)} if settings is None else settings):
                native._pack_gui(missing, missing / 'out', {}, gui_entry=0, session_image=missing / 'smss.exe',
                                 desktop_out=missing / 'desktop', sxs=sxs)

        # Without a cache the build fails, and nothing replaces it.
        with self.assertRaises(subprocess.CalledProcessError):
            pack()
        # The same package is an ordinary one without the opt-in.
        with self.assertRaises(FileNotFoundError):
            pack(sxs=None)
        for changes in ({'id': 'org.rbt.sxsprobe2'}, {'label': 'SxS probe'}, {'exe': 'SXSPROBE.exe'},
                        {'exe': 'other.exe'}, {'noninteractive': False}, {'args': 'x'}, {'cwd': 'C:\\'},
                        {'dlls': ['private.dll']}, {'data': ['data.bin']}, {'dialogs': 'private'},
                        {'settings': {}}, {'settings': {'RBT_NT_APP': str(self.root / 'sxsprobe.exe')}},
                        {'settings': {'RBT_NT_PACKAGE': str(path),
                                      'RBT_NT_DLLS': str(self.root / 'private.dll')}}):
            with (self.subTest(changes=changes),
                  self.assertRaisesRegex(ValueError, 'RBT_NT_SXS_PROBE=1 allows only')):
                pack(**changes)

    def test_common_controls_opt_in(self):
        """A malformed, misplaced or mixed request fails before anything is written."""
        work = self.root / 'work'
        split = {'RBT_NT_SPLIT': '1', 'RBT_NT_DESKTOP_SPLIT': '1'}
        app = {**split, 'RBT_NT_APP': '/app.exe'}
        package = {**split, 'RBT_NT_PACKAGE': '/app.json'}
        requires = 'RBT_NT_SXS_COMMON_CONTROLS=1 requires'
        for value, settings, profile, message in (
                *((value, app, '--desktop', 'RBT_NT_SXS_COMMON_CONTROLS must be 0 or 1')
                  for value in ('', '2', '01', ' 1', 'yes')),
                ('1', {}, None, requires),
                ('1', {}, '--desktop', requires),
                ('1', {'RBT_NT_APP': '/app.exe'}, '--desktop', 'RBT_NT_APP and RBT_NT_PACKAGE require'),
                ('1', package, '--desktop', requires),
                ('1', {**package, 'RBT_NT_APP': '/app.exe'}, '--desktop', requires),
                ('1', {**package, 'RBT_NT_DOMAIN_PROOF': '/b.json'}, '--desktop', requires),
                ('1', {**app, 'RBT_NT_DOMAIN_PROOF': '/b.json'}, '--desktop', 'RBT_NT_DOMAIN_PROOF requires'),
                ('1', {**app, 'NT_CAPDLLS': '1'}, '--desktop', requires),
                ('1', {**app, 'NT_PUZZLES': '1'}, '--desktop', requires),
                ('1', {**app, 'RBT_NT_SXS_PROBE': '2'}, '--desktop', 'RBT_NT_SXS_PROBE must be 0 or 1'),
                *(('1', {**settings, 'RBT_NT_SXS_PROBE': '1'}, '--desktop', 'mutually exclusive')
                  for settings in (app, package)),
                ('0', {**app, 'RBT_NT_SXS_PROBE': '1'}, '--desktop', 'RBT_NT_SXS_PROBE=1 requires')):
            with (self.subTest(value=value, settings=settings, profile=profile),
                  mock.patch.dict(os.environ, {**settings, 'RBT_NT_SXS_COMMON_CONTROLS': value}),
                  self.assertRaisesRegex(ValueError, message)):
                packer.pack(self.root / 'cache', self.root / 'out', work, profile)
        self.assertFalse(work.exists())

    def test_common_controls_selection(self):
        """native.py itself admits only a program of RBT_NT_APP, in the desktop split."""
        self.enterContext(mock.patch.object(native, 'CAPDLLS', False))
        missing = self.root / 'missing'
        for name in ('sxsprobe.exe', 'private.dll', 'data.bin', 'COMCTL32.DLL'):
            (self.root / name).write_bytes(b'MZ')
        path = self.root / 'app.json'
        path.write_text(json.dumps({'id': 'org.rbt.sxsprobe', 'label': 'SxS Probe', 'exe': 'sxsprobe.exe',
                                    'noninteractive': True}), encoding='utf-8')
        split = {'RBT_NT_DESKTOP_SPLIT': '1', 'RBT_ENGINE_CACHE': str(self.root / 'engine')}
        app = {**split, 'RBT_NT_APP': str(self.root / 'sxsprobe.exe')}

        def pack(settings, sxs=native.SXS_COMMON_CONTROLS):
            with mock.patch.dict(os.environ, settings):
                native._pack_gui(missing, missing / 'out', {}, gui_entry=0, session_image=missing / 'smss.exe',
                                 desktop_out=missing / 'desktop', sxs=sxs)

        # An ordinary selection gets as far as the first system image.
        with self.assertRaises(FileNotFoundError):
            pack({**app, 'RBT_NT_DLLS': str(self.root / 'private.dll'), 'RBT_NT_DATA': str(self.root / 'data.bin'),
                  'RBT_NT_ARGS': 'x', 'RBT_NT_CWD': 'C:\\'})
        for settings, message in (
                (split, 'allows only one program'),
                ({**split, 'RBT_NT_PACKAGE': str(path)}, 'allows only one program'),
                ({**app, 'RBT_NT_DESKTOP_SPLIT': '0'}, 'requires RBT_NT_DESKTOP_SPLIT=1')):
            with self.subTest(settings=settings), self.assertRaisesRegex(ValueError, message):
                pack(settings)
        # Not even the probe's own program passes for its package.
        with self.assertRaisesRegex(ValueError, 'RBT_NT_SXS_PROBE=1 allows only'):
            pack(app, native.SXS_PROBE)
        with self.assertRaisesRegex(ValueError, 'unknown side-by-side request'):
            pack(app, True)
        # A private DLL cannot take the provider's place.
        with self.assertRaisesRegex(ValueError, 'collides'):
            native._stage_external((self.root / 'COMCTL32.DLL',), self.root, ('comctl32.dll',))

    def test_common_controls_profile(self):
        """The static check has no substitute for a missing, changed or misplaced provider."""
        self.enterContext(mock.patch.object(native, 'CAPDLLS', False))
        os.environ.update(RBT_NT_DESKTOP_SPLIT='1', RBT_ENGINE_CACHE=str(self.root / 'engine'))
        artifact, base = 'dll/win32/comctl32/comctl32.dll', native.BASE + COMCTL_RVA
        stock, image = self.root / 'out' / artifact, self.root / 'engine/client-amd64' / artifact
        for file in (stock, image):
            file.parent.mkdir(parents=True)
        stock.write_bytes(comctl())
        with self.assertRaises(FileNotFoundError):
            native.common_controls_profile(self.root)
        image.symlink_to(stock)
        with self.assertRaisesRegex(ValueError, 'leads out of its place'):
            native.common_controls_profile(self.root)
        image.unlink()
        image.write_bytes(comctl())
        with self.assertRaisesRegex(ValueError, 'not the pinned file'):
            native.common_controls_profile(self.root)

        for settings in ({'RBT_NT_DESKTOP_SPLIT': ''}, {'RBT_NT_DESKTOP_SPLIT': '0'}, {'NT_CAPDLLS': '1'}):
            with (self.subTest(settings=settings), mock.patch.dict(os.environ, settings),
                  self.assertRaisesRegex(ValueError, 'requires RBT_NT_DESKTOP_SPLIT=1 without NT_CAPDLLS')):
                native.common_controls_profile(self.root)
        with (mock.patch.object(native, 'CAPDLLS', True),
              self.assertRaisesRegex(ValueError, 'without NT_CAPDLLS')):
            native.common_controls_profile(self.root)

        for label, extras in (
                ('missing', {}),
                ('other image', {artifact: base + 0x10000}),
                ('other case', {'dll/win32/comctl32/ComCtl32.dll': base}),
                ('other directory', {'dll/win32/other/comctl32.dll': base}),
                ('alias', {artifact: base, 'dll/win32/other/COMCTL32.DLL': base + 0x100000}),
                ('shared image', {artifact: base, 'dll/win32/other/other.dll': base})):
            with (self.subTest(label), mock.patch.dict(native.DESKTOP_EXTRAS, extras, clear=True),
                  self.assertRaisesRegex(ValueError, 'must be the only')):
                native.common_controls_profile(self.root)
        with (mock.patch.object(native, 'GUI_ARTIFACTS', (*native.GUI_ARTIFACTS, 'other/comctl32.dll')),
              self.assertRaisesRegex(ValueError, 'must be the only')):
            native.common_controls_profile(self.root)

    def test_sxs_inputs(self):
        """Every input must be the pinned or trusted one. None has a substitute."""
        stage = self.root / 'stage'
        stage.mkdir()
        source = self.root / 'comctl32.dll'
        with self.assertRaises(FileNotFoundError):
            native._stage_sxs_image(self.root, source, stage)
        source.write_bytes(comctl())
        with self.assertRaisesRegex(ValueError, 'not the pinned file'):
            native._stage_sxs_image(self.root, source, stage)

        probe = self.root / 'sxsprobe.exe'
        probe.write_bytes(b'not a PE file' * 16)
        with self.assertRaisesRegex(ValueError, 'differs from the trusted build'):
            native._stage_external((probe,), stage, (), trusted=probe.read_bytes() + b'\0')
        # Identical bytes still have to pass the ordinary checks.
        with self.assertRaises(pefile.PEFormatError):
            native._stage_external((probe,), stage, (), trusted=probe.read_bytes())
        self.assertEqual(list(stage.iterdir()), [])

        records, pages, _ = sxs_volume()
        before = dict(pages)
        with self.assertRaises(FileNotFoundError):
            native.pack_sxs(self.root, directory(records), pages)
        folder = self.root / 'src/dll/win32/comctl32'
        folder.mkdir(parents=True)
        for version, size in (('5.82', 2032), ('6.0', 1611)):
            name = f'amd64_microsoft.windows.common-controls_6595b64144ccf1df_{version}.2600.2982_none_deadbeef'
            (folder / f'{name}.manifest').write_bytes(b' ' * size)
        with self.assertRaisesRegex(ValueError, 'not the pinned file'):
            native.pack_sxs(self.root, directory(records), pages)
        self.assertEqual(pages, before)

    def test_sxs_containment(self):
        """The roots may be symlinks. Below them one is refused, even if it leads to the pinned bytes."""
        def digest(raw):
            return hashlib.sha256(raw).hexdigest()

        manifests = [(f'amd64_name_key_{version}_none.manifest', raw)
                     for version, raw in (('5.82', b'five'), ('6.0', b'six'))]
        self.enterContext(mock.patch.object(native, 'CAPDLLS', False))
        self.enterContext(mock.patch.object(native, 'SXS_IMAGE_SHA256', digest(comctl())))
        self.enterContext(mock.patch.object(native, 'SXS_MANIFESTS', tuple(
            (name, len(raw), digest(raw)) for name, raw in manifests)))
        os.environ.update(RBT_NT_DESKTOP_SPLIT='1', RBT_ENGINE_CACHE='engine')

        artifact = 'dll/win32/comctl32/comctl32.dll'
        image = self.root / 'real-engine/client-amd64' / artifact
        folder = self.root / 'real-cache/src/dll/win32/comctl32'
        for parent in (image.parent, folder):
            parent.mkdir(parents=True)
        image.write_bytes(comctl())
        for name, raw in manifests:
            (folder / name).write_bytes(raw)
        cache, engine = Path('cache'), Path('engine')
        cache.symlink_to('real-cache')
        engine.symlink_to('real-engine')

        # The packer compares this path with those of the extras to stage the pinned DLL.
        extras = native._desktop_extras(cache / 'out', engine / 'out')
        source = native._sxs_source(cache, extras)
        self.assertEqual(source, engine / 'client-amd64' / artifact)
        self.assertIn(source, [path for path, _ in extras])
        profile = native.common_controls_profile(cache)
        self.assertEqual(profile['image'], str(image))
        self.assertEqual([item['manifest'] for item in profile['assemblies'].values()],
                         [str(folder / name) for name, _ in manifests])
        records, pages, _ = sxs_volume()
        native.pack_sxs(cache, directory(records), pages)

        records, pages, _ = sxs_volume()
        before = dict(pages)
        elsewhere = self.root / 'elsewhere'
        for path, check in (
                (image, lambda: native._sxs_source(cache, extras)),
                (folder / manifests[0][0], lambda: native.pack_sxs(cache, directory(records), pages)),
                (folder, lambda: native.pack_sxs(cache, directory(records), pages))):
            with self.subTest(path=path):
                path.rename(elsewhere)
                path.symlink_to(elsewhere)
                with (mock.patch.object(native, '_read_pinned') as read,
                      self.assertRaisesRegex(ValueError, 'leads out of its place')):
                    check()
                read.assert_not_called()
                with self.assertRaisesRegex(ValueError, 'leads out of its place'):
                    native.common_controls_profile(cache)
                path.unlink()
                elsewhere.rename(path)
        self.assertEqual(pages, before)

    def test_sxs_nonregular_inputs(self):
        """A FIFO in an input's place is refused without waiting for a writer."""
        source = self.root / 'comctl32.dll'
        manifest = self.root / native.SXS_SOURCE / native.SXS_MANIFESTS[0][0]
        manifest.parent.mkdir(parents=True)
        for path in (source, manifest):
            os.mkfifo(path)
        stage = self.root / 'stage'
        stage.mkdir()
        with self.assertRaisesRegex(ValueError, 'not a regular file'):
            native._stage_sxs_image(self.root, source, stage)
        self.assertEqual(list(stage.iterdir()), [])
        records, pages, _ = sxs_volume()
        before = dict(pages)
        with self.assertRaisesRegex(ValueError, 'not a regular file'):
            native.pack_sxs(self.root, directory(records), pages)
        self.assertEqual(pages, before)

    def test_sxs_manifests(self):
        """The manifests follow the last file, even of a full volume, and change nothing else."""
        for count in (5, 109):
            with self.subTest(count=count):
                records, pages, end = sxs_volume(count)
                before = dict(pages)
                descriptor = native._map_sxs(directory(records), pages, MANIFESTS)
                self.assertEqual(descriptor, struct.pack('<4I', 0x31535853, 2, 2, 0)
                                 + struct.pack('<4I96x', end, 5000, 0, 0)
                                 + struct.pack('<4I96x', end + 0x2000, 1611, 0, 0))
                added = {at: page for at, page in pages.items() if at not in before}
                self.assertEqual(sorted(added), [end, end + 0x1000, end + 0x2000])
                self.assertEqual({kind for kind, _ in added.values()}, {1})
                self.assertEqual(b''.join(added[at][1] for at in sorted(added)),
                                 (b'5' * 5000).ljust(0x2000, b'\0') + (b'6' * 1611).ljust(0x1000, b'\0'))
                self.assertEqual({at: pages[at] for at in before}, before)

    def test_sxs_manifest_bounds(self):
        for at in (0, 0x1000, 0x2000):
            with self.subTest(at=at):
                records, pages, end = sxs_volume()
                pages[end + at] = 1, bytes(native.PAGE)
                with self.assertRaisesRegex(ValueError, 'overlaps mapped pages'):
                    native._map_sxs(directory(records), pages, MANIFESTS)
        # Leave two pages, enough for the first manifest only.
        records, pages, end = sxs_volume()
        filler = bytes(native.ENGINE_FILES_END - 0x2000 - end)
        records.append(native._pack_raw_file(pages, 'filler.bin', filler, end, 0)[0])
        with self.assertRaisesRegex(ValueError, 'six.manifest: raw file does not fit'):
            native._map_sxs(directory(records), pages, MANIFESTS)

    def test_sxs_image(self):
        """The descriptor names only the one real comctl32.dll, linked to its boot file."""
        records, base, end = sxs_volume()
        offset, size, rva, _, name = bootmedia.RECORD.unpack(records[2])

        def record(offset=offset, size=size, rva=rva, reserved=0, name='comctl32.dll'):
            return bootmedia.RECORD.pack(offset, size, rva, reserved, name.encode('utf-16le'))

        def replaced(new):
            return [*records[:2], new, *records[3:]]

        moved = bytearray(comctl())
        moved[0x90] ^= 1
        for label, changed, pages, message in (
                ('missing', replaced(record(rva=0, name='other.dll')), {}, 'need one'),
                ('alias', [*records, record(end, 1, 0, name='COMCTL32.DLL')], {}, 'need one'),
                ('shared image', [*records, record(end, 1, name='other.dll')], {}, 'need one'),
                ('other case', replaced(record(name='ComCtl32.dll')), {}, 'another name or image'),
                ('other name', replaced(record(name='other.dll')), {}, 'another name or image'),
                ('text after the name', replaced(record(name='comctl32.dll\0x')), {}, 'another name or image'),
                ('no image', replaced(record(rva=0)), {}, 'another name or image'),
                ('other image', replaced(record(rva=RVA)), {}, 'another name or image'),
                ('reserved field', replaced(record(reserved=1)), {}, 'invalid boot file record 2'),
                ('unaligned', replaced(record(offset + 1)), {}, 'invalid boot file record 2'),
                ('overlap', replaced(record(offset - 0x1000)), {}, 'invalid boot file record 2'),
                ('empty', replaced(record(size=0)), {}, 'invalid boot file record 2'),
                ('oversized', replaced(record(size=0x4000000)), {}, 'invalid boot file record 2'),
                ('unmapped file', records, {offset: (0, b'')}, 'not mapped read-only'),
                ('writable file', records, {offset: (3, base[offset][1])}, 'not mapped read-only'),
                ('unmapped image', records, {rva: (0, b'')}, 'not mapped read-only'),
                ('writable image', records, {rva: (3, base[rva][1])}, 'not mapped read-only'),
                ('not a PE', records, {offset: (1, bytes(native.PAGE))}, 'not a PE file'),
                ('unrelated image', records, {rva: (1, bytes(moved).ljust(native.PAGE, b'\0'))},
                 'is not the boot file'),
                ('image at another base', records, {rva: base[offset]}, 'is not the boot file')):
            with self.subTest(label):
                pages = {**base, **pages}
                before = dict(pages)
                with self.assertRaisesRegex(ValueError, message):
                    native._map_sxs(directory(changed), pages, MANIFESTS)
                self.assertEqual(pages, before)
        for media in (directory(records)[:-1], b'\5\0\0\0\1' + directory(records)[5:]):
            with self.assertRaisesRegex(ValueError, 'malformed'):
                native._map_sxs(media, dict(base), MANIFESTS)

    def test_sxs_inventory(self):
        """The descriptor has bytes of its own at +0x238, which stay zero without it."""
        filled = bytearray(b'\xa5' * 0x238 + bytes(240) + b'\xa5' * (native.PAGE - 0x238 - 240))
        modules = len(packer.MODULES)
        inventory = bytearray(filled)
        packer.place_sxs(inventory, modules)
        self.assertEqual(inventory, filled)
        descriptor = bytes(range(1, 241))
        packer.place_sxs(inventory, modules, descriptor)
        self.assertEqual(inventory, filled[:0x238] + descriptor + filled[0x238 + 240:])

        for size in (239, 241):
            with self.subTest(size=size), self.assertRaisesRegex(ValueError, 'descriptor of'):
                packer.place_sxs(bytearray(filled), modules, b'x' * size)
        for at in (0x238, 0x238 + 239):
            used = bytearray(filled)
            used[at] = 1
            for value in (b'', descriptor):
                with self.subTest(at=at, value=value), self.assertRaisesRegex(ValueError, 'are in use'):
                    packer.place_sxs(used, modules, value)
        packer.place_sxs(bytearray(filled), 10)  # 8 + 10 * 48 bytes end before 0x1fc.
        with self.assertRaisesRegex(ValueError, 'do not fit the inventory'):
            packer.place_sxs(bytearray(filled), 11)


if __name__ == '__main__':
    unittest.main()
