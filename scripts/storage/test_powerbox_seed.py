"""Opt-in Documents provisioning. Run with python3 -IB scripts/storage/test_powerbox_seed.py.

Takes no arguments: every image is a new file in a private temporary directory."""
import os
from pathlib import Path
import struct
import subprocess
import sys
import tempfile
import unittest
import zlib

sys.path.insert(0, str(Path(__file__).resolve().parent))
from jfs2 import (DOCUMENT_BYTES, DOCUMENT_DEPTH, DOCUMENT_ENTRIES, DOCUMENTS, GRANTED, INODE, REVOKED,
                  SECTOR, Builder, Volume, record, seal, u64)
from root_disk import BASE, provision

TOKENS = {'grants': GRANTED, 'powerbox-tree': GRANTED, 'powerbox': GRANTED}


class PowerboxSeedTests(unittest.TestCase):
    def setUp(self):
        directory = tempfile.TemporaryDirectory()
        self.addCleanup(directory.cleanup)
        self.top = Path(directory.name)
        self.image = self.top / 'disk.img'
        self.seed = self.top / 'seed'
        self.documents = self.top / 'input'
        self.seed.mkdir()
        self.documents.mkdir()
        (self.seed / 'grants').write_bytes(GRANTED)

    def snapshot(self, **options):
        with self.image.open('rb') as disk:
            return Volume(disk, BASE).snapshot(**options)

    def opt_in(self, documents=None, **options):
        provision(self.image, self.seed, powerbox_documents=documents or self.documents, **options)

    def rejected(self, message, documents=None):
        with self.assertRaisesRegex(ValueError, message):
            self.opt_in(documents)
        self.assertFalse(self.image.exists())

    # ---- default provisioning ----

    def test_default_layout_is_unchanged(self):
        # Spelled out by hand rather than through Builder: root inode, file
        # inode, directory index pages, data sector, then the file's index.
        provision(self.image, self.seed)
        name = b'grants'
        depth = max(1, ((zlib.crc32(name) & 0xfffff).bit_length() + 4) // 5)
        fields = 'IIQQQQIIQQQQ'
        root = record(fields, INODE, 2, 1, 1, 1, 3, depth, 0, 0, 0, 0, 2)
        file = record(fields, INODE, 1, 2, 2, 1, 4 + depth, 1, len(name), 0, 0, 0, 0)
        file[96:96 + len(name)] = name
        with self.image.open('rb') as disk:
            volume = Volume(disk, BASE)
            physical = volume.geo.physical
            self.assertEqual(volume.read(physical(1)), seal(physical(1), root))
            self.assertEqual(volume.read(physical(2)), seal(physical(2), file))
            self.assertEqual(volume.read(physical(3 + depth)), GRANTED.ljust(SECTOR, b'\0'))
            self.assertEqual(int.from_bytes(volume.bitmap(0), 'little'), (1 << (4 + depth)) - 1)
        self.assertEqual(self.snapshot(), {'grants': GRANTED})

    def test_default_adds_and_requires_nothing(self):
        (self.seed / 'grants').write_bytes(b'\1\0')
        # Without the option these are ordinary seed files, as before.
        (self.seed / 'powerbox').write_bytes(b'x')
        (self.seed / 'Documents').write_bytes(b'y')
        provision(self.image, self.seed, powerbox_documents=None)
        self.assertEqual(self.snapshot(), {'grants': b'\1\0', 'powerbox': b'x', 'Documents': b'y'})
        with self.assertRaisesRegex(ValueError, 'not a provisioned Documents tree'):
            self.snapshot(powerbox_documents=True)

    def test_default_rejects_marker_and_directories(self):
        (self.seed / 'powerbox-tree').write_bytes(GRANTED)
        with self.assertRaisesRegex(ValueError, 'reserved seed name'):
            provision(self.image, self.seed)
        (self.seed / 'powerbox-tree').unlink()
        (self.seed / 'Documents').mkdir()
        with self.assertRaisesRegex(ValueError, 'expected a regular file'):
            provision(self.image, self.seed)
        self.assertFalse(self.image.exists())

    # ---- valid opt-in ----

    def test_nested_round_trip(self):
        big = bytes(range(256)) * 140   # crosses a 32-sector leaf
        (self.seed / 'app.elf').write_bytes(b'program')
        nested = self.documents / 'work' / 'deep er'
        nested.mkdir(parents=True)
        (self.documents / 'empty').mkdir()
        (self.documents / 'zero').touch()
        (self.documents / 'work' / 'big').write_bytes(big)
        (nested / 'note.txt').write_bytes(b'note')
        # Names that mean something in the root are only documents here.
        for name in ('grants', 'powerbox', 'powerbox-tree'):
            (self.documents / name).write_bytes(b'document ' + name.encode())
        (nested / 'Documents').mkdir()
        self.opt_in()
        self.assertEqual(self.snapshot(powerbox_documents=True), {
            **TOKENS, 'app.elf': b'program',
            'Documents/': None,
            'Documents/empty/': None,
            'Documents/zero': b'',
            'Documents/work/': None,
            'Documents/work/big': big,
            'Documents/work/deep er/': None,
            'Documents/work/deep er/note.txt': b'note',
            'Documents/work/deep er/Documents/': None,
            'Documents/grants': b'document grants',
            'Documents/powerbox': b'document powerbox',
            'Documents/powerbox-tree': b'document powerbox-tree'})
        with self.assertRaisesRegex(ValueError, 'not a flat seed file'):
            self.snapshot()

    def test_empty_documents(self):
        self.opt_in()
        self.assertEqual(self.snapshot(powerbox_documents=True), {**TOKENS, 'Documents/': None})

    def test_snapshot_checks_nested_metadata(self):
        (self.documents / 'folder').mkdir()
        (self.documents / 'folder' / 'file').write_bytes(b'data')
        self.opt_in()
        with self.image.open('rb') as disk:
            volume = Volume(disk, BASE)
            node = volume.directory(1, lambda _: None)[b'Documents']
            for name in (b'folder', b'file'):
                parent = u64(node, 8)
                node = volume.directory(parent, lambda _: None)[name]
                self.assertEqual(u64(node, 24), parent)

            def corrupt(sector, offset, data, message):
                raw = bytearray(volume.read(sector))
                raw[offset:offset + len(data)] = data
                with self.assertRaisesRegex(ValueError, message):
                    # Freeze the sector: disk reads return hashable bytes.
                    Volume(disk, BASE, {sector: bytes(seal(sector, raw))}).snapshot(powerbox_documents=True)

            inode = volume.geo.physical(u64(node, 8))
            corrupt(inode, 24, struct.pack('<Q', 1), 'bad entry')
            corrupt(inode, 48, struct.pack('<Q', 1), 'wrong directory length')
            corrupt(volume.geo.map_start, 495, b'\x80', 'orphan or free object')

    def rewrite(self, records):
        """Replace the provisioned volume with these root records and one document."""
        with self.image.open('r+b') as disk:
            builder = Builder(Volume(disk, BASE).geo)
            for name, data in records.items():
                if data is not None:
                    builder.add(name.encode(), data)
            builder.add(b'note', b'note', builder.mkdir(DOCUMENTS))
            builder.write(disk, BASE)

    def test_snapshot_accepts_revoked_records(self):
        self.opt_in()
        for grants in (GRANTED, REVOKED):
            for powerbox in (GRANTED, REVOKED):
                with self.subTest(grants=grants, powerbox=powerbox):
                    records = {**TOKENS, 'grants': grants, 'powerbox': powerbox}
                    self.rewrite(records)
                    self.assertEqual(self.snapshot(powerbox_documents=True),
                                     {**records, 'Documents/': None, 'Documents/note': b'note'})

    def test_snapshot_rejects_malformed_records(self):
        self.opt_in()
        malformed = (None, b'', b'\1', b'\0\0', b'\0\1', b'\1\2', b'\2\1', b'\1\0\0', b'\1\1\n', b'11')
        for name in TOKENS:
            # The marker is immutable, so for it alone revoked is malformed too.
            for data in malformed + ((REVOKED,) if name == 'powerbox-tree' else ()):
                for others in (GRANTED, REVOKED):
                    with self.subTest(name=name, data=data, others=others):
                        self.rewrite({'grants': others, 'powerbox-tree': GRANTED, 'powerbox': others, name: data})
                        with self.assertRaisesRegex(ValueError, 'not a provisioned Documents tree'):
                            self.snapshot(powerbox_documents=True)

    # ---- rejected opt-in ----

    def test_reject_missing_or_malformed_grants(self):
        grants = self.seed / 'grants'
        for data in (b'', b'\1', b'\1\0', b'\0\1', b'\1\1\n', b'11'):
            with self.subTest(data=data):
                grants.write_bytes(data)
                self.rejected('"grants"')
        grants.unlink()
        self.rejected('"grants"')
        # A document of that name is no substitute.
        (self.documents / 'grants').write_bytes(GRANTED)
        self.rejected('"grants"')
        grants.symlink_to(self.documents / 'grants')
        self.rejected('expected a regular file')

    def test_reject_seed_collisions(self):
        for name in ('powerbox-tree', 'powerbox', 'Documents'):
            with self.subTest(name=name):
                (self.seed / name).write_bytes(GRANTED)
                self.rejected('reserved seed name')
                (self.seed / name).unlink()

    def test_reject_links_and_special_files(self):
        secret = self.top / 'secret'
        secret.mkdir()
        (secret / 'key').write_bytes(b'secret')
        (self.documents / 'folder').mkdir()
        for parent in (self.documents, self.documents / 'folder'):
            entry = parent / 'entry'
            for target in (secret, secret / 'key', self.top / 'absent'):
                with self.subTest(parent=parent.name, target=target.name):
                    entry.symlink_to(target)
                    self.rejected('expected a regular file or directory')
                    entry.unlink()
            with self.subTest(parent=parent.name, target='fifo'):
                os.mkfifo(entry)
                self.rejected('expected a regular file or directory')
                entry.unlink()

    def test_reject_bad_source(self):
        link = self.top / 'link'
        link.symlink_to(self.documents)
        file = self.top / 'file'
        file.touch()
        for source in (link, file, self.top / 'absent'):
            with self.subTest(source=source.name):
                self.rejected('expected a directory', source)

    def test_reject_source_overlapping_seed(self):
        self.rejected('must not include the seed', self.seed)
        self.rejected('must not include the seed', self.top)
        inside = self.seed / 'inside'
        inside.mkdir()
        self.rejected('expected a regular file', inside)

    def test_reject_invalid_names(self):
        (self.documents / 'folder').mkdir()
        for name in (b'back\\slash', b'new\nline', b'\x01', b'del\x7f', 'é'.encode()):
            for prefix in (b'', b'folder/'):
                path = os.fsencode(self.documents) + b'/' + prefix + name
                with self.subTest(path=prefix + name, kind='file'):
                    os.close(os.open(path, os.O_CREAT | os.O_EXCL | os.O_WRONLY, 0o600))
                    self.rejected('invalid document name')
                    os.unlink(path)
                with self.subTest(path=prefix + name, kind='directory'):
                    os.mkdir(path)
                    self.rejected('invalid document name')
                    os.rmdir(path)

    def test_depth_limit(self):
        # Documents is the first component.
        path = self.documents.joinpath(*['d'] * (DOCUMENT_DEPTH - 1))
        path.mkdir(parents=True)
        self.opt_in()
        self.assertIn('Documents/' + 'd/' * (DOCUMENT_DEPTH - 1), self.snapshot(powerbox_documents=True))
        self.image.unlink()
        (path / 'f').touch()
        self.rejected('exceed depth')

    def test_entry_limit(self):
        # Nested entries and directories count; Documents itself does not.
        folder = self.documents / 'folder'
        folder.mkdir()
        for i in range(DOCUMENT_ENTRIES - 1):
            (folder / str(i)).touch()
        self.opt_in()
        self.assertEqual(len(self.snapshot(powerbox_documents=True)), len(TOKENS) + 1 + DOCUMENT_ENTRIES)
        self.image.unlink()
        (self.documents / 'extra').touch()
        self.rejected('exceed 1024 entries')

    def test_byte_limit(self):
        (self.documents / 'folder').mkdir()
        for path in (self.documents / 'one', self.documents / 'folder' / 'two'):
            with path.open('wb') as file:
                file.truncate(DOCUMENT_BYTES // 2)
        self.opt_in(mib=32)
        files = self.snapshot(powerbox_documents=True)
        self.assertEqual(len(files['Documents/one']) + len(files['Documents/folder/two']), DOCUMENT_BYTES)
        self.image.unlink()
        (self.documents / 'z').write_bytes(b'x')
        with self.assertRaisesRegex(ValueError, 'exceed 16777216 bytes'):
            self.opt_in(mib=32)
        self.assertFalse(self.image.exists())

    def test_never_replaces_an_image(self):
        self.image.write_bytes(b'existing environment')
        with self.assertRaises(FileExistsError):
            self.opt_in()
        self.assertEqual(self.image.read_bytes(), b'existing environment')

    def test_command_line(self):
        (self.documents / 'note').write_bytes(b'note')

        def run(*options):
            return subprocess.run([sys.executable, '-IB', str(Path(__file__).resolve().with_name('root_disk.py')),
                                   str(self.image), str(self.seed), *options],
                                  cwd=self.documents, capture_output=True, text=True)

        # An unset shell variable must not provision the current directory.
        self.assertNotEqual(run('--powerbox-documents', '').returncode, 0)
        self.assertFalse(self.image.exists())
        result = run('--powerbox-documents', str(self.documents))
        self.assertEqual(result.returncode, 0, result.stderr)
        self.assertEqual(self.snapshot(powerbox_documents=True),
                         {**TOKENS, 'Documents/': None, 'Documents/note': b'note'})
        self.image.unlink()
        self.assertEqual(run().returncode, 0)
        self.assertEqual(self.snapshot(), {'grants': GRANTED})


if __name__ == '__main__':
    unittest.main()
