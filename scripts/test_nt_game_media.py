#!/usr/bin/env python3
"""Test nt_game_media.py with an independent reader: test_nt_game_media.py CONSUMER [unittest args]."""
from concurrent.futures import ThreadPoolExecutor
import errno
import hashlib
import os
from pathlib import Path
import struct
import subprocess
import sys
from tempfile import TemporaryDirectory
import unittest
from unittest import mock
import uuid
import zlib

import engine_nt_disks
import nt_game_media
import nt_profile_media


BUILDER = Path(__file__).resolve().with_name('nt_game_media.py')
ROOT = BUILDER.parent.parent
CONSUMER = None
SECTOR = 512
# Spelled out rather than imported, so a layout change in the builder fails here.
A_START = 2048
FAT = 32768
OLD_PART = 33793
PROFILE = A_START + OLD_PART
PROFILE_SECTORS = 262144
INSTALL = PROFILE + PROFILE_SECTORS
# 4 KiB blocks of private files; one trailer sector follows them.
GAME_BLOCKS = 49152
DESKTOP_BLOCKS = 4096
NEW_DESKTOP = OLD_PART + 8 * DESKTOP_BLOCKS + 1
OLD_B_START = 36864
NEW_B_START = 69632
LINUX_DATA = uuid.UUID('0FC63DAF-8483-4772-8E79-3D69D8477DE4').bytes_le

LEVEL = bytes(range(256)) * 12
TAIL = b'tail-marker'
TAIL_OFFSET = (1 << 32) - 1
HUGE_SIZE = (1 << 32) + 10
FILES = {
    'Game/Empty.dat': 0,
    'Game/Huge.pak': HUGE_SIZE,
    'Game/Levels/Island/Level.cfg': 3,
    'Game/Levels/Island/Level.pak': len(LEVEL),
}
DIRECTORIES = {'Game', 'Game/Levels', 'Game/Levels/Island', 'Game/Mods'}
PROFILE_PATHS = ('Documents', 'AppData', 'AppData/Local', 'AppData/Roaming', 'Temp')
BENCHMARK_LOG = 'Game/Levels/island/benchmark_gpu.log'
STATE_FILE = 'Hives/game-profile.state'
IMPORTING, COMPLETE = 1, 2


def make_install(root):
    for path in DIRECTORIES:
        (root / path).mkdir(parents=True, exist_ok=True)
    (root / 'Game/Empty.dat').touch()
    (root / 'Game/Levels/Island/Level.pak').write_bytes(LEVEL)
    (root / 'Game/Levels/Island/Level.cfg').write_bytes(b'cfg')
    with (root / 'Game/Huge.pak').open('wb') as huge:
        huge.seek(TAIL_OFFSET)
        huge.write(TAIL)


def run_builder(root, output, *options):
    return subprocess.run([sys.executable, BUILDER, *options, root, output], capture_output=True, text=True)


def read(fd, sector, size=SECTOR):
    data = os.pread(fd, size, sector * SECTOR)
    if len(data) != size:
        raise AssertionError(f'short read at sector {sector}')
    return data


def trailer(legacy, blocks):
    return (b'RBTNTFS1' + legacy.to_bytes(8, 'little') + blocks.to_bytes(8, 'little')).ljust(SECTOR, b'\0')


def import_record(state, slot=0, source=0x1234567890abcdef, magic=b'RBTGPIM1'):
    return struct.pack('<8sIIQ', magic, state, slot, source)


def patch(image, sector, data):
    with image.open('r+b') as disk:
        disk.seek(sector * SECTOR)
        disk.write(data)


def digest(fd, first, last):
    """Hash nonzero 4 KiB blocks with their offsets, skipping holes, for sectors [first, last)."""
    result = hashlib.sha256()
    start, stop = first * SECTOR, last * SECTOR
    pos = start
    while pos < stop:
        try:
            pos = os.lseek(fd, pos, os.SEEK_DATA)
        except OSError as error:
            if error.errno != errno.ENXIO:
                raise
            break
        if pos >= stop:
            break
        end = min(stop, (pos // 4096 + 1) * 4096)
        pos = max(start, pos // 4096 * 4096)
        block = os.pread(fd, end - pos, pos)
        if any(block):
            result.update(struct.pack('<QI', pos, len(block)) + block)
        pos = end
    return result.hexdigest()


def partitions(fd):
    header = read(fd, 1)
    magic, _, size, crc, _, here, backup, _, _, _, table, count, stride, table_crc = struct.unpack_from(
        '<8s4sIIIQQQQ16sQIII', header)
    entries = read(fd, table, count * stride)
    if (magic != b'EFI PART' or here != 1 or zlib.crc32(entries) != table_crc
            or zlib.crc32(header[:16] + bytes(4) + header[20:size]) != crc):
        raise AssertionError('invalid primary GPT')
    if (backup != os.fstat(fd).st_size // SECTOR - 1 or read(fd, backup)[:8] != b'EFI PART'):
        raise AssertionError('invalid backup GPT')
    found = []
    for i in range(count):
        kind, _, first, last, _, name = struct.unpack_from('<16s16sQQQ72s', entries, i * stride)
        if kind != bytes(16):
            found.append((kind, first, last - first + 1, name.decode('utf-16-le').rstrip('\0')))
    return found


def volume(fd, start):
    """Decode a game volume into its header and {path: (slot, kind, lba, sectors, size)}."""
    sector = read(fd, start)
    magic, kind, count, sectors, data_start, flags = struct.unpack_from('<8s5I', sector)
    if magic != b'RBTGAME1' or any(sector[28:]) or data_start != 1 + count:
        raise AssertionError('invalid game volume header')
    paths = {0: ''}
    found = {}
    for slot in range(1, count + 1):
        sector = read(fd, start + slot)
        parent, node, lba, allocated, size, length, reserved = struct.unpack_from('<4IQ2I', sector)
        if node == 0:
            if any(sector):
                raise AssertionError(f'free slot {slot} is not blank')
            continue
        if reserved or not 0 < length <= 240 or any(sector[32 + 2 * length:]) or parent >= slot:
            raise AssertionError(f'invalid slot {slot}')
        path = paths[parent] + sector[32:32 + 2 * length].decode('utf-16-le')
        if node == 2:
            paths[slot] = path + '/'
        found[path] = slot, node, lba, allocated, size
    return (kind, count, sectors, data_start, flags), found


class Image(unittest.TestCase):
    OPTIONS = ()
    FLAGS = 0
    PROFILE_PATHS = PROFILE_PATHS

    @classmethod
    def setUpClass(cls):
        temporary = TemporaryDirectory(prefix='nt-game-test-')
        cls.addClassCleanup(temporary.cleanup)
        work = Path(temporary.name)
        root = work / 'install'
        root.mkdir()
        make_install(root)
        cls.out = work / 'out'
        cls.out.mkdir()
        cls.image = cls.out / 'game.raw'
        result = run_builder(root, cls.image, *cls.OPTIONS)
        if result.returncode:
            raise AssertionError(result.stderr)
        cls.fd = os.open(cls.image, os.O_RDONLY)
        cls.addClassCleanup(os.close, cls.fd)
        data = sum((size + SECTOR - 1) // SECTOR for size in FILES.values())
        cls.install_sectors = 1 + len(FILES) + len(DIRECTORIES) + data
        cls.a_legacy = OLD_PART + PROFILE_SECTORS + cls.install_sectors
        cls.a_sectors = cls.a_legacy + 8 * GAME_BLOCKS + 1
        cls.b_start = -(-(A_START + cls.a_sectors) // 2048) * 2048

    def test_published_file(self):
        info = os.fstat(self.fd)
        self.assertEqual(info.st_mode & 0o7777, 0o600)
        self.assertEqual(info.st_nlink, 1)
        self.assertEqual([path.name for path in self.out.iterdir()], ['game.raw'])
        self.assertLess(info.st_blocks * 512, 64 * 1024 * 1024, 'holes were not preserved')

    def test_gpt(self):
        self.assertEqual(partitions(self.fd), [
            (LINUX_DATA, A_START, self.a_sectors, 'FSCVM-nt-a'),
            (LINUX_DATA, self.b_start, NEW_DESKTOP, 'FSCVM-nt-b'),
        ])

    def test_private_files(self):
        for start, legacy, blocks in ((A_START, self.a_legacy, GAME_BLOCKS), (self.b_start, OLD_PART, DESKTOP_BLOCKS)):
            with self.subTest(start=start):
                sectors = legacy + 8 * blocks + 1
                self.assertEqual(read(self.fd, start + sectors - 1), trailer(legacy, blocks))
                # The volume starts right behind the legacy sectors.
                self.assertTrue(any(read(self.fd, start + legacy, 8192)))
                with self.assertRaises(nt_profile_media.NotFound) as caught:
                    nt_profile_media.read_file(self.image, start, sectors, 'P/missing')
                self.assertEqual(caught.exception.depth, 0)

    def test_fat_proof_and_hive(self):
        for marker, start, serial in ((b'A', A_START, 0x4E54000A), (b'B', self.b_start, 0x4E54000B)):
            with self.subTest(marker=marker):
                boot = read(self.fd, start)
                small = struct.unpack_from('<H', boot, 19)[0]
                large = struct.unpack_from('<I', boot, 32)[0]
                self.assertEqual(boot[510:], b'\x55\xaa')
                self.assertEqual(boot[54:62], b'FAT16   ')
                self.assertEqual(small or large, FAT)
                self.assertEqual(struct.unpack_from('<I', boot, 39)[0], serial)
                self.assertEqual(read(self.fd, start + FAT),
                                 (b'FSC-NT-DISK-' + marker + b'\n').ljust(SECTOR, b'\0'))
                self.assertFalse(any(read(self.fd, start + FAT + 1, 1024 * SECTOR)))

    def test_volumes(self):
        header, profile = volume(self.fd, PROFILE)
        self.assertEqual(header, (1, 1024, PROFILE_SECTORS, 1025, 0))
        self.assertEqual(profile, {
            path: (slot, 2, 0, 0, 0) for slot, path in enumerate(self.PROFILE_PATHS, 1)})
        with self.assertRaises(FileNotFoundError):
            nt_game_media.read_profile(self.image, BENCHMARK_LOG)

        header, install = volume(self.fd, INSTALL)
        count = len(FILES) + len(DIRECTORIES)
        self.assertEqual(header, (0, count, self.install_sectors, 1 + count, self.FLAGS))
        self.assertEqual({path for path, node in install.items() if node[1] == 2}, DIRECTORIES)
        self.assertEqual({path: node[4] for path, node in install.items() if node[1] == 1}, FILES)
        self.assertEqual([node[0] for node in install.values()], list(range(1, count + 1)))
        lba = 1 + count
        for path, (_, _, start, allocated, size) in install.items():
            self.assertEqual(allocated, (size + SECTOR - 1) // SECTOR, path)
            self.assertEqual(start, lba if size else 0, path)
            lba += allocated
        self.assertEqual(lba, self.install_sectors)

        def content(path, offset, size):
            return os.pread(self.fd, size, (INSTALL + install[path][2]) * SECTOR + offset)

        self.assertEqual(content('Game/Levels/Island/Level.pak', 0, len(LEVEL)), LEVEL)
        self.assertEqual(content('Game/Levels/Island/Level.cfg', 0, SECTOR), b'cfg'.ljust(SECTOR, b'\0'))
        self.assertEqual(content('Game/Huge.pak', 0, 4096), bytes(4096))
        self.assertEqual(content('Game/Huge.pak', TAIL_OFFSET - 1, 12), b'\0' + TAIL)


class BenchmarkImage(Image):
    """Repeat the layout checks on an opt-in image, then let the consumer mutate it."""
    OPTIONS = ('--benchmark-log',)
    FLAGS = 1
    PROFILE_PATHS = PROFILE_PATHS + ('Game', 'Game/Levels', 'Game/Levels/island')

    def test_volumes(self):
        # The pristine layout, including the absent log, must be checked before the consumer runs.
        super().test_volumes()

        # The consumer may mutate the profile, and nothing else on the disk.
        end = os.fstat(self.fd).st_size // SECTOR
        regions = {'GPT and original A': (0, PROFILE), 'profile': (PROFILE, INSTALL),
                   'install': (INSTALL, A_START + self.a_legacy),
                   'private files': (A_START + self.a_legacy, A_START + self.a_sectors),
                   'disk B and backup GPT': (A_START + self.a_sectors, end)}
        before = {name: digest(self.fd, *region) for name, region in regions.items()}
        result = subprocess.run([CONSUMER, self.image], capture_output=True, text=True, errors='replace')
        self.assertEqual(result.returncode, 0, result.stdout + result.stderr)
        self.assertEqual(os.fstat(self.fd).st_size // SECTOR, end)
        after = {name: digest(self.fd, *region) for name, region in regions.items()}
        self.assertNotEqual(before.pop('profile'), after.pop('profile'),
                            'consumer did not mutate the profile, so isolation was not exercised')
        self.assertEqual(before, after)
        # The OS has not imported anything, so P: is still the legacy volume.
        self.assertEqual(nt_game_media.read_profile(self.image, BENCHMARK_LOG), b'fresh')


class LegacyProfileReader(unittest.TestCase):
    """The reader for older disks, and for P: before its migration."""
    HEADER = (b'RBTGAME1', 1, 1024, PROFILE_SECTORS, 1025, 0)
    LAST = PROFILE_SECTORS - 1
    # Parent, kind, LBA, sectors, bytes, name. The file reused a slot below its parent's.
    GAME = (0, 2, 0, 0, 0, 'Game')
    LOG = (9, 1, LAST, 1, 5, 'Log.txt')

    def setUp(self):
        temporary = TemporaryDirectory(prefix='nt-game-test-')
        self.addCleanup(temporary.cleanup)
        self.image = Path(temporary.name) / 'game.raw'

    def write(self, slots, header=HEADER, end=INSTALL):
        """Write a sparse image that stops where the installation would start."""
        with self.image.open('wb') as disk:
            disk.seek(PROFILE * SECTOR)
            disk.write(struct.pack('<8s5I', *header))
            for slot, (*fields, name) in slots.items():
                disk.seek((PROFILE + slot) * SECTOR)
                disk.write(struct.pack('<4IQ2I480s', *fields, len(name), 0, name.encode('utf-16-le')))
            disk.seek((PROFILE + self.LAST) * SECTOR)
            disk.write(b'fresh, then slack')
            disk.truncate(end * SECTOR)

    def read(self, path='Game/Log.txt'):
        return nt_game_media.read_legacy_profile(self.image, path)

    def test_reads(self):
        self.write({5: self.LOG, 9: self.GAME, 1024: (9, 1, 0, 0, 0, 'empty')})
        for path in ('Game/Log.txt', 'GAME/lOG.TXT'):
            self.assertEqual(self.read(path), b'fresh')
        self.assertEqual(self.read('Game/Empty'), b'')
        for path in ('Log.txt', 'Game/missing', 'missing/Log.txt', 'Game/Log.txt/child'):
            with self.subTest(path=path), self.assertRaises(FileNotFoundError):
                self.read(path)
        with self.assertRaises(IsADirectoryError):
            self.read('Game')

    def test_rejects_paths(self):
        self.write({5: self.LOG, 9: self.GAME})
        for path in ('', '/Game/Log.txt', 'Game//Log.txt', 'Game/', './Game/Log.txt', 'Game/../Game/Log.txt',
                     'Game\\Log.txt', 'Game/Log.txt:stream', 'P:/Game/Log.txt', 'Game/Log.txt.', 'Game/NUL'):
            with self.subTest(path=path), self.assertRaisesRegex(ValueError, 'relative path'):
                self.read(path)

    def test_rejects_headers(self):
        for i, value in enumerate((b'RBTGAME2', 0, 1023, PROFILE_SECTORS + 1, 1024, 1)):
            header = list(self.HEADER)
            header[i] = value
            with self.subTest(field=i):
                self.write({5: self.LOG, 9: self.GAME}, header)
                with self.assertRaisesRegex(ValueError, 'invalid profile header'):
                    self.read()
        self.write({5: self.LOG, 9: self.GAME}, end=PROFILE + 1000)
        with self.assertRaisesRegex(ValueError, 'truncated'):
            self.read()

    def test_rejects_slots(self):
        parent, _, lba, sectors, size, name = self.LOG
        cases = {
            'kind': {5: (parent, 3, lba, sectors, size, name)},
            'empty name': {5: self.LOG[:-1] + ('',)},
            'long name': {5: self.LOG[:-1] + ('n' * 241,)},
            'separator': {5: self.LOG[:-1] + ('a/b',)},
            'backslash': {5: self.LOG[:-1] + ('a\\b',)},
            'dot dot': {5: self.LOG[:-1] + ('..',)},
            'stream': {5: self.LOG[:-1] + ('Log.txt:x',)},
            'embedded NUL': {5: self.LOG[:-1] + ('Log\0',)},
            'case alias': {6: (9, 1, 0, 0, 0, 'LOG.TXT')},
            'directory alias': {6: (0, 2, 0, 0, 0, 'GAME')},
            'free parent': {5: (8, *self.LOG[1:])},
            'parent out of range': {5: (1025, *self.LOG[1:])},
            'file as parent': {6: (5, 1, 0, 0, 0, 'child')},
            'self parent': {9: (9, *self.GAME[1:])},
            'cycle': {9: (10, *self.GAME[1:]), 10: (9, 2, 0, 0, 0, 'loop')},
            'directory extent': {9: (0, 2, lba, 1, 0, 'Game')},
            'extent in slots': {5: (parent, 1, 1024, 1, size, name)},
            'extent past profile': {5: (parent, 1, lba, 2, size, name)},
            'extent in install': {5: (parent, 1, PROFILE_SECTORS, 1, size, name)},
            'size past extent': {5: (parent, 1, lba, 1, SECTOR + 1, name)},
            'size without extent': {5: (parent, 1, 0, 0, size, name)},
            'shared extent': {6: (0, 1, lba, 1, 1, 'other')},
        }
        for label, slots in cases.items():
            with self.subTest(case=label):
                self.write({5: self.LOG, 9: self.GAME} | slots)
                with self.assertRaises(ValueError):
                    self.read()


# Creates files (PATH=HEX) and directories (PATH) as the OS does: OFFSET BLOCKS (IMAGE ITEM... :)...
SEED = '''
#load {sources}
open System
open System.IO
open System.Text

let ok (result: Result<'a, VfsScope.ScopeError>) : 'a =
    match result with
    | Ok value -> value
    | Error error -> failwithf "%A" error

let args : string[] = fsi.CommandLineArgs
let offset = Int64.Parse (args.[1])
let blocks = Int64.Parse (args.[2])
let device (stream: FileStream) : BlockClient.Device =
    {{ Capacity = blocks
      BlockSize = 4096
      Writable = true
      IsLive = fun () -> true
      Read = fun block data ->
          stream.Position <- offset + block * 4096L
          stream.ReadExactly (data, 0, 4096)
          Ok ()
      Write = fun block data ->
          stream.Position <- offset + block * 4096L
          stream.Write (data, 0, 4096)
          Ok ()
      Flush = fun () ->
          stream.Flush true
          Ok () }}

let create (tx: CowFs.Tx) (item: string) : unit =
    let fields = item.Split '='
    let parts = fields.[0].Split '/'
    let mutable at = CowFs.rootId
    for i = 0 to parts.Length - 1 do
        let name = Encoding.Unicode.GetBytes (parts.[i])
        match CowFs.lookupEntry tx at name NtFileNames.fold |> ok with
        | Some entry -> at <- entry.Info.Id
        | None ->
            let directory = i < parts.Length - 1 || fields.Length = 1
            at <- (CowFs.createObject tx at name NtFileNames.fold directory |> ok).Id
    if fields.Length = 2 then CowFs.writeStream tx at 0L (Convert.FromHexString (fields.[1])) |> ok

let seed (image: string) (items: string list) : unit =
    use stream = new FileStream (image, FileMode.Open, FileAccess.ReadWrite)
    let volume =
        match CowFs.openVolume (device stream) with
        | VfsScope.Ok volume -> volume
        | VfsScope.Err error -> failwithf "%A" error
    for item in items do
        CowFs.atomic volume true (fun tx -> Ok (create tx item)) |> ok
    CowFs.close volume

let rec run (rest: string list) : unit =
    match rest with
    | [] -> ()
    | image :: rest ->
        let items = rest |> List.takeWhile (fun item -> item <> ":")
        seed image items
        run (List.skip (items.Length + 1) rest)

run (List.ofArray args.[3..])
'''


def seed(start, legacy, blocks, images):
    """Create the items of {image: items}, with one start of dotnet for all images."""
    sources = ('lib/storage/BlockClient.fs', 'lib/storage/block_tree.fs', 'lib/storage/VfsScope.fs',
               'lib/storage/CowFs.fs', 'user/nt/NtFileNames.fs')
    args = []
    for image, items in images.items():
        args += [image, *items, ':']  # No item is just a colon.
    with TemporaryDirectory(prefix='nt-game-seed-') as temporary:
        script = Path(temporary) / 'seed.fsx'
        script.write_text(SEED.format(sources=' '.join(f'"{ROOT / source}"' for source in sources)))
        result = subprocess.run(['dotnet', 'fsi', '--define:HOST_TEST', '--exec', script,
                                 str((start + legacy) * SECTOR), str(blocks), *args],
                                capture_output=True, text=True)
    if result.returncode:
        raise AssertionError(result.stdout + result.stderr)


class ProfileState(unittest.TestCase):
    """The import record alone, as answered by the reader of the private files."""
    def imported(self, record):
        return nt_game_media.profile_imported(nt_profile_media.FILE, 0, record)

    def test_accepts(self):
        self.assertIs(self.imported(import_record(COMPLETE)), True)
        self.assertIs(self.imported(import_record(COMPLETE, source=0)), True)
        self.assertIs(self.imported(b''), False)
        for status, depth in ((nt_profile_media.MISSING_IN_EMPTY, 0), (nt_profile_media.MISSING_IN_EMPTY, 1),
                              (nt_profile_media.MISSING, 1)):
            with self.subTest(status=status, depth=depth):
                self.assertIs(nt_game_media.profile_imported(status, depth, b''), False)

    def test_rejects_interrupted(self):
        for slot, source in ((0, 0), (0, 1), (1, 1), (1024, 1)):
            with self.subTest(slot=slot, source=source), self.assertRaisesRegex(ValueError, 'interrupted'):
                self.imported(import_record(IMPORTING, slot, source))

    def test_rejects_invalid(self):
        good = import_record(COMPLETE)
        cases = {'one byte': good[:1], 'short': good[:-1], 'long': good + b'\0', 'blank': bytes(24),
                 'magic': import_record(COMPLETE, magic=b'RBTGPIM2'), 'state 0': import_record(0),
                 'state 3': import_record(3), 'big endian state': import_record(COMPLETE << 24),
                 'importing slot': import_record(IMPORTING, 1025), 'complete slot': import_record(COMPLETE, 1)}
        for label, record in cases.items():
            with self.subTest(case=label), self.assertRaisesRegex(ValueError, 'invalid Hives/game-profile.state'):
                self.imported(record)

    def test_rejects_other_answers(self):
        for status, depth in ((nt_profile_media.MISSING, 0), (nt_profile_media.IS_DIRECTORY, 0),
                              (nt_profile_media.NOT_DIRECTORY, 1), (nt_profile_media.TOO_LARGE, 0), (99, 0)):
            with self.subTest(status=status), self.assertRaises(ValueError):
                nt_game_media.profile_imported(status, depth, b'')


class PrivateFiles(unittest.TestCase):
    """Reads of a real CowFs, on a game disk whose legacy P: holds a stale file."""
    def setUp(self):
        temporary = TemporaryDirectory(prefix='nt-game-test-')
        self.addCleanup(temporary.cleanup)
        work = Path(temporary.name)
        (work / 'install').mkdir()
        (work / 'install/game.exe').write_bytes(b'MZ')
        self.image = work / 'game.raw'
        nt_game_media.create(work / 'install', self.image)
        # Header, one slot and one data sector.
        self.legacy = OLD_PART + PROFILE_SECTORS + 3
        self.sectors = self.legacy + 8 * GAME_BLOCKS + 1
        name = 'Stale.txt'
        patch(self.image, PROFILE + 1000,
              struct.pack('<4IQ2I480s', 0, 1, 1025, 1, 5, len(name), 0, name.encode('utf-16-le')))
        patch(self.image, PROFILE + 1025, b'stale')

    def seed(self, *items):
        seed(A_START, self.legacy, GAME_BLOCKS, {self.image: items})

    def test_import_state(self):
        roots = ('W', 'D', 'P', 'Hives')

        def state(record):
            return f'{STATE_FILE}={record.hex()}'

        complete = state(import_record(COMPLETE))
        new = 'P/Documents/New.txt=6e6577'
        # What reading Stale.txt must give: the legacy bytes, no such file (None), or an error message.
        cases = {
            'never mounted': ((), b'stale'),
            'mounted': (roots, b'stale'),
            'state created': ((*roots, state(b'')), b'stale'),
            'complete': ((*roots, new, complete), None),
            'complete, empty P': ((*roots, complete), None),
            'complete, no old profile': ((*roots, state(import_record(COMPLETE, source=0))), None),
            'interrupted, empty P': ((*roots, state(import_record(IMPORTING))), 'interrupted'),
            'interrupted in a file': ((*roots, 'P/Stale.txt=7374', state(import_record(IMPORTING, 1000))),
                                      'interrupted'),
            'torn state': ((*roots, new, state(import_record(COMPLETE)[:-1])), 'invalid Hives'),
            'state is a directory': ((*roots, STATE_FILE), 'not a readable file'),
            'files without a state': ((*roots, new), 'does not record an import'),
            'the file without a state': ((*roots, 'P/Stale.txt=6e6577'), 'does not record an import'),
            'files with an empty state': ((*roots, new, state(b'')), 'does not record an import'),
            'directory without a state': ((*roots, 'P/Temp'), 'does not record an import'),
            'complete without P': (('W', 'D', complete), 'no directory P'),
            'P is a file': (('W', 'D', 'P=61', complete), 'no directory P'),
            'no Hives': (('W', 'D', 'P'), 'no Hives'),
        }
        images = {label: self.image.with_name(f'case-{i}.raw') for i, label in enumerate(cases)}
        for image in images.values():
            engine_nt_disks.copy_image(self.image, image)
        seed(A_START, self.legacy, GAME_BLOCKS, {images[label]: items for label, (items, _) in cases.items()})

        # Every read starts dotnet, so run a few at a time.
        with ThreadPoolExecutor(4) as pool:
            reads = {label: pool.submit(nt_game_media.read_profile, image, 'Stale.txt')
                     for label, image in images.items()}
        for label, (_, expected) in cases.items():
            with self.subTest(case=label):
                if isinstance(expected, bytes):
                    self.assertEqual(reads[label].result(), expected)
                elif expected is None:
                    with self.assertRaises(FileNotFoundError):
                        reads[label].result()
                else:
                    with self.assertRaisesRegex(ValueError, expected):
                        reads[label].result()

        done = images['complete']
        with mock.patch.object(nt_profile_media, 'run_script', wraps=nt_profile_media.run_script) as run:
            self.assertEqual(nt_game_media.read_profile(done, 'documents/NEW.txt'), b'new')
        self.assertEqual(run.call_count, 1)
        with self.assertRaises(IsADirectoryError):
            nt_game_media.read_profile(done, 'Documents')
        self.assertEqual(nt_game_media.read_legacy_profile(done, 'Stale.txt'), b'stale')

    def test_desktop_disk(self):
        # A disk without a game has no old profile, and so never a record of its import.
        desktop = self.image.with_name('desktop.raw')
        engine_nt_disks.create(desktop)
        seed(A_START, OLD_PART, DESKTOP_BLOCKS, {desktop: ('W', 'D', 'P/New.txt=6e6577', 'Hives')})
        self.assertEqual(nt_game_media.read_profile(desktop, 'New.txt'), b'new')
        with self.assertRaises(FileNotFoundError):
            nt_game_media.read_profile(desktop, 'Stale.txt')

    def test_reads(self):
        large = bytes(range(1, 252)) * 100
        self.seed('W/Sub/Large.bin=' + large.hex(), 'D/\u00c4.txt=61', 'D/b.txt=', 'Hives/SYSTEM=72656766')
        with self.image.open('rb') as disk:
            before = digest(disk.fileno(), 0, self.image.stat().st_size // SECTOR)
        where = self.image, A_START, self.sectors
        self.assertEqual(nt_profile_media.read_file(*where, 'w\\sub\\LARGE.BIN'), large)
        self.assertEqual(nt_profile_media.read_files(*where, ['D/\u00e4.TXT', 'hives/system']),
                         {'D/\u00e4.TXT': b'a', 'hives/system': b'regf'})
        self.assertEqual(nt_profile_media.list_files(*where, 'D'), {'\u00c4.txt': b'a', 'b.txt': b''})
        for path, error in (('D/none', FileNotFoundError), ('P/none', FileNotFoundError), ('D', IsADirectoryError),
                            ('D/b.txt/child', NotADirectoryError), ('X/none', ValueError), ('D/../W', ValueError),
                            ('D/b.txt:stream', ValueError), ('/D/b.txt', ValueError), ('', ValueError)):
            with self.subTest(path=path), self.assertRaises(error):
                nt_profile_media.read_file(*where, path)
        with self.assertRaises(IsADirectoryError):
            nt_profile_media.list_files(*where, 'W')
        with self.assertRaises(NotADirectoryError):
            nt_profile_media.list_files(*where, 'D/b.txt')
        with self.image.open('rb') as disk:
            self.assertEqual(digest(disk.fileno(), 0, self.image.stat().st_size // SECTOR), before)

    def test_rejects_corruption(self):
        # Never fall back to the stale file.
        last = A_START + self.sectors - 1
        good = trailer(self.legacy, GAME_BLOCKS)
        for label, bad in (('blank', bytes(SECTOR)), ('magic', b'X' + good[1:]), ('padding', good[:-1] + b'x'),
                           ('legacy', trailer(self.legacy + 8, GAME_BLOCKS - 1)),
                           ('blocks', trailer(self.legacy, GAME_BLOCKS - 1))):
            patch(self.image, last, bad)
            with self.subTest(trailer=label), self.assertRaises(ValueError):
                nt_game_media.read_profile(self.image, 'Stale.txt')
        patch(self.image, last, good)
        self.assertEqual(nt_game_media.read_profile(self.image, 'Stale.txt'), b'stale')
        for value in (b'\0', b'\xff'):
            patch(self.image, A_START + self.legacy, value * 8192)
            with self.subTest(superblocks=value), self.assertRaises(ValueError):
                nt_game_media.read_profile(self.image, 'Stale.txt')


class Upgrade(unittest.TestCase):
    def setUp(self):
        temporary = TemporaryDirectory(prefix='nt-game-test-')
        self.addCleanup(temporary.cleanup)
        self.work = Path(temporary.name)
        self.out = self.work / 'out'
        self.out.mkdir()
        self.source = self.work / 'old.raw'
        self.output = self.out / 'new.raw'

    def make_old(self, current, a_legacy):
        """Lay the legacy sectors of a current disk out as before."""
        layout = nt_game_media.read_layout(current)
        self.b_start = -(-(A_START + a_legacy) // 2048) * 2048
        engine_nt_disks.create_partitions(self.source, [(A_START, a_legacy), (self.b_start, OLD_PART)])
        with current.open('rb') as old, self.source.open('r+b') as disk:
            for start, target, sectors in zip(layout.starts, (A_START, self.b_start), (a_legacy, OLD_PART)):
                nt_game_media.copy(old.fileno(), disk, target * SECTOR, sectors * SECTOR, begin=start * SECTOR)
        # Contents in FAT, in the last hive sector and in both partitions.
        for start in (A_START, self.b_start):
            patch(self.source, start + FAT - 1, b'fat')
            patch(self.source, start + OLD_PART - 1, b'hive')

    def make_desktop(self):
        current = self.work / 'desktop.raw'
        engine_nt_disks.create(current)
        engine_nt_disks.check_media(current)
        self.make_old(current, OLD_PART)
        self.assertEqual(self.b_start, OLD_B_START)

    def make_game(self):
        install = self.work / 'install'
        install.mkdir()
        (install / 'game.exe').write_bytes(b'MZ')
        current = self.work / 'game.raw'
        nt_game_media.create(install, current)
        self.make_old(current, OLD_PART + PROFILE_SECTORS + 3)

    def hash_source(self):
        return hashlib.sha256(self.source.read_bytes()).hexdigest()

    def check(self, a_legacy, a_blocks):
        before = self.hash_source()
        result = subprocess.run([sys.executable, BUILDER, '--upgrade', self.source, self.output],
                                capture_output=True, text=True)
        self.assertEqual(result.returncode, 0, result.stderr)
        self.assertEqual(self.hash_source(), before)
        self.assertEqual(list(self.out.iterdir()), [self.output])
        a_sectors = a_legacy + 8 * a_blocks + 1
        b_start = -(-(A_START + a_sectors) // 2048) * 2048
        with self.source.open('rb') as old, self.output.open('rb') as new:
            self.assertEqual(partitions(new.fileno()), [
                (LINUX_DATA, A_START, a_sectors, 'FSCVM-nt-a'), (LINUX_DATA, b_start, NEW_DESKTOP, 'FSCVM-nt-b')])
            for start, target, legacy, blocks in ((A_START, A_START, a_legacy, a_blocks),
                                                  (self.b_start, b_start, OLD_PART, DESKTOP_BLOCKS)):
                self.assertEqual(read(old.fileno(), start, legacy * SECTOR), read(new.fileno(), target, legacy * SECTOR))
                self.assertEqual(read(new.fileno(), target + legacy + 8 * blocks), trailer(legacy, blocks))
                with self.assertRaises(nt_profile_media.NotFound):
                    nt_profile_media.read_file(self.output, target, legacy + 8 * blocks + 1, 'W/none')
        return b_start

    def rejects(self, message, output=None):
        before = self.hash_source()
        with self.assertRaisesRegex((ValueError, OSError), message):
            nt_game_media.upgrade(self.source, output or self.output)
        self.assertEqual(self.hash_source(), before)

    def test_desktop(self):
        self.make_desktop()
        with self.assertRaisesRegex(ValueError, '--upgrade'):
            engine_nt_disks.check_media(self.source)
        self.assertEqual(self.check(OLD_PART, DESKTOP_BLOCKS), NEW_B_START)
        engine_nt_disks.check_media(self.output)
        with self.assertRaisesRegex(ValueError, 'already has private files'):
            nt_game_media.upgrade(self.output, self.out / 'again.raw')

        published = self.output.read_bytes()
        self.rejects('File exists')
        self.rejects('File exists', output=self.source)
        self.assertEqual(self.output.read_bytes(), published)

    def test_game(self):
        self.make_game()
        patch(self.source, PROFILE + 1000,
              struct.pack('<4IQ2I480s', 0, 1, 1025, 1, 4, 4, 0, 'Save'.encode('utf-16-le')))
        patch(self.source, PROFILE + 1025, b'save')
        self.assertEqual(nt_game_media.read_profile(self.source, 'Save'), b'save')
        self.check(OLD_PART + PROFILE_SECTORS + 3, GAME_BLOCKS)
        self.assertEqual(nt_game_media.read_profile(self.output, 'Save'), b'save')

    def test_rejects_desktop(self):
        self.make_desktop()
        good = self.source.read_bytes()
        cases = {
            'FAT16': lambda: patch(self.source, A_START, bytes(SECTOR)),
            'proof': lambda: patch(self.source, self.b_start + FAT, bytes(SECTOR)),
            'partition table': lambda: patch(self.source, 1, b'\xff' * SECTOR),
            'truncated|partition table': lambda: os.truncate(self.source, (self.b_start + 100) * SECTOR),
        }
        for message, damage in cases.items():
            with self.subTest(message=message):
                self.source.write_bytes(good)
                damage()
                self.rejects(message)
                self.assertEqual(list(self.out.iterdir()), [])

    def test_rejects_game(self):
        self.make_game()
        for sector, message in ((INSTALL, 'installation header'), (PROFILE, 'profile header')):
            with self.source.open('rb') as disk:
                good = read(disk.fileno(), sector)
            patch(self.source, sector, bytes(SECTOR))
            with self.subTest(message=message):
                self.rejects(message)
            patch(self.source, sector, good)
        # Another installation size no longer fits the partition.
        patch(self.source, INSTALL, struct.pack('<8s5I', b'RBTGAME1', 0, 1, 4, 2, 0))
        self.rejects('unknown partition sizes')
        self.assertEqual(list(self.out.iterdir()), [])

    def test_source_changes(self):
        self.make_desktop()
        copy = nt_game_media.copy

        def racing(*args, **kwargs):
            copy(*args, **kwargs)
            patch(self.source, A_START + 100, b'late')

        with mock.patch.object(nt_game_media, 'copy', racing), self.assertRaisesRegex(ValueError, 'changed while'):
            nt_game_media.upgrade(self.source, self.output)
        self.assertEqual(list(self.out.iterdir()), [])


class Rejection(unittest.TestCase):
    def setUp(self):
        temporary = TemporaryDirectory(prefix='nt-game-test-')
        self.addCleanup(temporary.cleanup)
        self.work = Path(temporary.name)
        self.root = self.work / 'install'
        self.root.mkdir()
        (self.root / 'game.exe').write_bytes(b'MZ')
        self.out = self.work / 'out'
        self.out.mkdir()
        self.image = self.out / 'game.raw'

    def rejects(self, message, *options, root=None, output=None):
        result = run_builder(root or self.root, output or self.image, *options)
        self.assertEqual(result.returncode, 1, result.stderr)
        self.assertIn(message, result.stderr)
        self.assertNotIn('Traceback', result.stderr)

    def assert_clean(self):
        self.assertEqual(list(self.out.iterdir()), [])

    def test_names(self):
        for name in ('a:b', 'a?b', 'a\\b', 'a|b', 'a"b', 'a\x01b', 'a\x7fb', 'caf\u00e9', 'dot.', '...',
                     'space ', 'CON', 'nul.txt', 'Com1.log', 'aux .x', 'n' * 241):
            with self.subTest(name=name):
                path = self.root / name
                path.touch()
                self.rejects('not an NT-safe name')
                path.unlink()
        self.assert_clean()

    def test_accepts_safe_names(self):
        names = {'n' * 240, '.hidden', 'console.txt', 'com10', 'a b.c.d'}
        for name in names:
            (self.root / name).touch()
        result = run_builder(self.root, self.image)
        self.assertEqual(result.returncode, 0, result.stderr)
        with self.image.open('rb') as disk:
            _, found = volume(disk.fileno(), INSTALL)
        self.assertEqual(set(found), names | {'game.exe'})

    def test_benchmark_directory(self):
        self.rejects('needs an install directory', '--benchmark-log')
        levels = self.root / 'Game/Levels'
        levels.mkdir(parents=True)
        self.rejects('needs an install directory', '--benchmark-log')
        (levels / 'island').touch()
        self.rejects('needs an install directory', '--benchmark-log')
        with self.assertRaisesRegex(ValueError, 'needs an install directory'):
            nt_game_media.create(self.root, self.image, benchmark_log=True)
        self.assert_clean()

    def test_stock_benchmark_log(self):
        island = self.root / 'GAME/levels/Island'
        island.mkdir(parents=True)
        for name in ('benchmark_gpu.log', 'Benchmark_GPU.LOG'):
            path = island / name
            for make, remove in ((path.touch, path.unlink), (path.mkdir, path.rmdir)):
                with self.subTest(name=name, make=make.__name__):
                    make()
                    self.rejects('already contains the benchmark log', '--benchmark-log')
                    remove()
        self.assert_clean()

        # A stock log is ordinary install data unless the benchmark is enabled.
        (island / 'benchmark_gpu.log').write_bytes(b'stock')
        nt_game_media.create(self.root, self.image)
        with self.image.open('rb') as disk:
            header, found = volume(disk.fileno(), INSTALL)
            _, profile = volume(disk.fileno(), PROFILE)
        self.assertEqual(header[-1], 0)
        self.assertIn('GAME/levels/Island/benchmark_gpu.log', found)
        self.assertEqual(tuple(profile), PROFILE_PATHS)

    def test_case_ambiguity(self):
        (self.root / 'sub').mkdir()
        (self.root / 'sub/Readme').touch()
        (self.root / 'sub/README').touch()
        self.rejects('differ only in case')
        self.assert_clean()

    def test_links_and_special_files(self):
        path = self.root / 'extra'
        for make in (lambda: path.symlink_to('game.exe'), lambda: path.symlink_to(self.out),
                     lambda: path.symlink_to('missing'), lambda: os.mkfifo(path)):
            make()
            self.rejects('not a regular file or directory')
            path.unlink()
        alias = self.work / 'alias'
        alias.symlink_to(self.root)
        self.rejects('alias', root=alias)
        self.assert_clean()

    def test_output_inside_install(self):
        (self.root / 'sub').mkdir()
        alias = self.work / 'alias'
        alias.symlink_to(self.root / 'sub')
        for parent in (self.root, self.root / 'sub', alias):
            with self.subTest(parent=parent):
                self.rejects('inside the install root', output=parent / 'game.raw')
        self.assertEqual({path.name for path in self.root.rglob('*')}, {'game.exe', 'sub'})

    def test_never_overwrites(self):
        self.image.write_bytes(b'precious')
        self.rejects('File exists')
        self.assertEqual(self.image.read_bytes(), b'precious')
        self.image.unlink()
        self.image.symlink_to(self.work / 'missing')
        self.rejects('File exists')
        self.assertTrue(self.image.is_symlink())
        self.assertFalse((self.work / 'missing').exists())

    def test_limits(self):
        with mock.patch.object(nt_game_media, 'MAX_SLOTS', 0), self.assertRaisesRegex(ValueError, 'more than'):
            nt_game_media.create(self.root, self.image)
        with (self.root / 'large').open('wb') as large:
            large.truncate((0x7fffffff - PROFILE_SECTORS) * SECTOR)
        self.rejects('sectors, limit is')
        self.assert_clean()

    def test_source_changes(self):
        copy = nt_game_media.copy
        source = self.root / 'game.exe'

        def grow():
            with source.open('ab') as file:
                file.write(b'more')

        def replace():
            other = self.work / 'other'
            other.write_bytes(b'ZM')
            other.replace(source)

        for change in (grow, replace, (self.root / 'new').touch):
            def racing(*args):
                copy(*args)
                change()

            with (self.subTest(change=change), mock.patch.object(nt_game_media, 'copy', racing),
                  self.assertRaisesRegex(ValueError, 'install changed')):
                nt_game_media.create(self.root, self.image)
            self.assert_clean()

    def test_publication_failures(self):
        failure = subprocess.CalledProcessError(1, 'sgdisk')
        with (mock.patch.object(engine_nt_disks, 'tool', side_effect=failure),
              self.assertRaises(subprocess.CalledProcessError)):
            nt_game_media.create(self.root, self.image)
        self.assert_clean()

        failure = FileNotFoundError(errno.ENOENT, 'dotnet')
        with (mock.patch.object(nt_profile_media.subprocess, 'run', side_effect=failure),
              mock.patch.object(engine_nt_disks, 'tool'), mock.patch.object(nt_game_media, 'check_geometry'),
              self.assertRaisesRegex(ValueError, 'need dotnet')):
            nt_game_media.create(self.root, self.image)
        self.assert_clean()

        with (mock.patch.object(os, 'link', side_effect=OSError(errno.EIO, 'injected')),
              self.assertRaisesRegex(OSError, 'injected')):
            nt_game_media.create(self.root, self.image)
        self.assert_clean()

        link = os.link

        def lose_race(*args, **kwargs):
            self.image.write_bytes(b'rival')
            link(*args, **kwargs)

        with mock.patch.object(os, 'link', lose_race), self.assertRaises(FileExistsError):
            nt_game_media.create(self.root, self.image)
        self.assertEqual(self.image.read_bytes(), b'rival')
        self.assertEqual(list(self.out.iterdir()), [self.image])


if __name__ == '__main__':
    if len(sys.argv) < 2 or sys.argv[1].startswith('-'):
        sys.exit(f'usage: {sys.argv[0]} CONSUMER [unittest args]')
    CONSUMER = Path(sys.argv.pop(1)).resolve(strict=True)
    unittest.main()
