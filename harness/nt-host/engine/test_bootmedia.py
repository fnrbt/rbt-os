"""Boot volume capacity checks from native.py's packer to catalog.py's reader.

PYTHONPATH=CACHE/pefile.whl python3 -B harness/nt-host/engine/test_bootmedia.py

Only the pefile module is needed, not an engine build or the stock images.
"""
from contextlib import chdir, redirect_stdout
import io
import os
from pathlib import Path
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
from test_catalog import RVA, directory, many_files

ENTRY = 0x1000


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


if __name__ == '__main__':
    unittest.main()
