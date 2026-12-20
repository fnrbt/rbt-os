"""JFS provisioning edge cases. Run with python3 -IB scripts/storage/test_root_disk.py."""
from pathlib import Path
import random
import sys
import tempfile
import unittest

sys.path.insert(0, str(Path(__file__).resolve().parent))
from root_disk import DATA_SECTORS, MAX_FILE, SECTOR, provision
from root_resource import snapshot


class RootDiskTests(unittest.TestCase):
    def setUp(self):
        directory = tempfile.TemporaryDirectory()
        self.addCleanup(directory.cleanup)
        self.image = Path(directory.name) / 'disk.img'
        self.folder = Path(directory.name) / 'seed'
        self.folder.mkdir()

    def test_direct_and_indirect_boundaries(self):
        # Different sectors (including both sides of each tree boundary)
        # must survive a round trip through the independently decoded disk.
        sizes = [0, 1, 12 * SECTOR, 12 * SECTOR + 1, 65536, 140 * SECTOR,
                 140 * SECTOR + 1, 268 * SECTOR + 1, MAX_FILE]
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

    def test_reject_unaddressable_file_before_creation(self):
        with (self.folder / 'oversized').open('wb') as f:
            f.truncate(MAX_FILE + 1)
        with self.assertRaisesRegex(ValueError, 'file exceeds'):
            provision(self.image, self.folder)
        self.assertFalse(self.image.exists())

    def test_space_includes_double_indirect_tables(self):
        # Both payloads and the root would fit, but not the pointer pages.
        for name, n in [('one', MAX_FILE), ('two', (DATA_SECTORS - 4) * SECTOR - MAX_FILE)]:
            with (self.folder / name).open('wb') as f:
                f.truncate(n)
        with self.assertRaisesRegex(ValueError, 'partition capacity'):
            provision(self.image, self.folder)
        self.assertFalse(self.image.exists())


if __name__ == '__main__':
    unittest.main()
