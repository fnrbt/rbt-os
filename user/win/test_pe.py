"""Test the GUI PE profile: test_pe.py client.exe user32.dll WIN64.bin."""

from pathlib import Path
from struct import pack_into, unpack_from
import sys
import unittest

sys.path.insert(0, str(Path(__file__).resolve().parents[1] / 'nt'))
from pe import load, load_win


def with_subsystem(data, subsystem):
    pe, = unpack_from('<I', data, 0x3c)
    result = bytearray(data)
    pack_into('<H', result, pe + 24 + 68, subsystem)
    return result


def renamed(data, name, replacement):
    start = data.index(name + b'\0')
    return data[:start] + replacement + data[start + len(name):]


class GuiPeTest(unittest.TestCase):
    paths = None

    @classmethod
    def setUpClass(cls):
        cls.exe, cls.dll, cls.bridge = (path.read_bytes() for path in cls.paths)

    def test_profiles_require_their_own_subsystems(self):
        with self.assertRaisesRegex(ValueError, 'expected native PE32'):
            load(self.exe, self.dll, self.bridge)
        for exe, dll in ((with_subsystem(self.exe, 1), self.dll),
                         (self.exe, with_subsystem(self.dll, 1))):
            with self.assertRaisesRegex(ValueError, 'expected Windows GUI PE32'):
                load_win(exe, dll, self.bridge)

    def test_rejects_wrong_library_and_unknown_names(self):
        for exe, dll, error in (
            (renamed(self.exe, b'user32.dll', b'kernel.dll'), self.dll, 'import DLL'),
            (self.exe, renamed(self.dll, b'user32.dll', b'kernel.dll'), 'export DLL'),
            (renamed(self.exe, b'FillRect', b'FakeRect'), self.dll, 'import name'),
            (self.exe, renamed(self.dll, b'FillRect', b'FakeRect'), 'export name'),
        ):
            with self.assertRaisesRegex(ValueError, error):
                load_win(exe, dll, self.bridge)


if __name__ == '__main__':
    if len(sys.argv) != 4:
        sys.exit(__doc__)
    GuiPeTest.paths = tuple(map(Path, sys.argv[1:]))
    unittest.main(argv=sys.argv[:1])
