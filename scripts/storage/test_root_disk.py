"""JFS provisioning edge cases. Run with python3 -IB scripts/storage/test_root_disk.py."""
from pathlib import Path
import random
import sys
import tempfile
import unittest

sys.path.insert(0, str(Path(__file__).resolve().parent))
from root_disk import PARTITION_MIB, SECTOR, provision
from jfs2 import Geometry
from root_resource import snapshot


class RootDiskTests(unittest.TestCase):
    def setUp(self):
        directory = tempfile.TemporaryDirectory()
        self.addCleanup(directory.cleanup)
        self.image = Path(directory.name) / 'disk.img'
        self.folder = Path(directory.name) / 'seed'
        self.folder.mkdir()

    def test_radix_boundaries(self):
        # Different sectors (including both sides of each tree boundary)
        # must survive a round trip through the independently decoded disk.
        sizes = [0, 1, 32 * SECTOR, 32 * SECTOR + 1, 1024 * SECTOR,
                 1024 * SECTOR + 1, 9 << 20]
        rng = random.Random(1)
        files = {str(n): rng.randbytes(n) for n in sizes}
        for name, data in files.items():
            (self.folder / name).write_bytes(data)
        provision(self.image, self.folder)
        with self.image.open('rb') as disk:
            actual = snapshot(disk)
        self.assertEqual(files.keys(), actual.keys())
        for name, data in files.items():
            self.assertTrue(actual[name] == data, f'wrong contents: {name}')

    def test_long_names_and_large_directory(self):
        names = [f'unit-{i:05d}.fs' for i in range(4200)] + ['é' * 127 + 'x']
        for name in names:
            (self.folder / name).touch()
        provision(self.image, self.folder)
        with self.image.open('rb') as disk:
            self.assertEqual(snapshot(disk), dict.fromkeys(names, b''))

    def test_reject_unaddressable_file_before_creation(self):
        with (self.folder / 'oversized').open('wb') as f:
            f.truncate(PARTITION_MIB << 20)
        with self.assertRaisesRegex(ValueError, 'file exceeds'):
            provision(self.image, self.folder)
        self.assertFalse(self.image.exists())

    def test_space_includes_radix_nodes(self):
        # Both payloads and the root would fit, but not the pointer pages.
        geometry = Geometry((PARTITION_MIB << 20) // SECTOR)
        size = (geometry.total - geometry.pool - 4) * SECTOR
        for name, n in [('one', size // 2), ('two', size - size // 2)]:
            with (self.folder / name).open('wb') as f:
                f.truncate(n)
        with self.assertRaisesRegex(ValueError, 'partition capacity'):
            provision(self.image, self.folder)
        self.assertFalse(self.image.exists())


if __name__ == '__main__':
    unittest.main()
