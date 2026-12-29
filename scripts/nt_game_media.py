#!/usr/bin/env python3
"""Build a private NT disk pair whose A partition also carries a game.

With --upgrade, copy a stopped machine's older desktop or game disk to a new image
which also has private files. The source is only read, and its partition contents
are kept unchanged.
"""
import argparse
from contextlib import contextmanager
from dataclasses import dataclass
import errno
import os
from pathlib import Path
import re
import stat
import struct
import subprocess
import sys
from tempfile import TemporaryDirectory

from engine_nt_disks import (DESKTOP_SECTORS, FAT_HEADS, FAT_SECTORS, FAT_TRACK, IMAGE, LINUX_DATA, PART_SECTORS,
                             SECTOR, VOLUMES, align, check_volume, create_partitions, format_fat, gpt_name,
                             partitions, proof_sector)
import nt_profile_media
from nt_profile_media import (DESKTOP_BLOCKS, GAME_BLOCKS, format_volumes, partition_sectors, read_file,
                              read_trailer)


MAGIC = b'RBTGAME1'
INSTALL, PROFILE = 0, 1
FILE, DIRECTORY = 1, 2
# Magic, volume kind (the C contract's profile bool), slot count, sectors, first data LBA, flags.
HEADER = struct.Struct('<8s5I')
BENCHMARK_LOG = 1  # Installation header flag; the profile's flags are always zero.
# Parent ID, kind, start LBA, sectors, bytes, name length, reserved, UTF-16LE name.
SLOT = struct.Struct('<4IQ2I480s')
NAME_MAX = 240
# Profile and install follow A's FAT16 volume, proof sector and hive grant.
# Every LBA inside a game volume is relative to that volume's header.
PROFILE_START = VOLUMES[0][1] + PART_SECTORS
PROFILE_SECTORS = 262144
PROFILE_SLOTS = 1024
PROFILE_DIRECTORIES = ((0, 'Documents'), (0, 'AppData'), (2, 'Local'), (2, 'Roaming'), (0, 'Temp'))
# Appended to PROFILE_DIRECTORIES, so Game is slot 6.
BENCHMARK_DIRECTORIES = ((0, 'Game'), (6, 'Levels'), (7, 'island'))
BENCHMARK_DIRECTORY = 'Game/Levels/island'
BENCHMARK_FILE = BENCHMARK_DIRECTORY + '/benchmark_gpu.log'
INSTALL_START = PROFILE_START + PROFILE_SECTORS
# The record of the OS's import of the old profile into P:, as in game_volume.h:
# magic, state, slot being copied, and a hash of the old slot table or 0 if there was none.
STATE_PATH = 'Hives/game-profile.state'
STATE = struct.Struct('<8s2IQ')
STATE_MAGIC = b'RBTGPIM1'
IMPORTING, COMPLETE = 1, 2
MAX_SLOTS = 131072
# Limits profile and install. The OS takes the private files off the partition first.
MAX_EXTRA = 0x7fffffff
CHUNK = 1024 * 1024

# Printable ASCII without NT wildcards, separators or the ADS colon.
UNSAFE = re.compile(r'[^ -~]|[<>:"/\\|?*]')
RESERVED = re.compile(r'(con|prn|aux|nul|com[1-9]|lpt[1-9]|conin\$|conout\$|clock\$) *(\..*)?', re.I)
# NONBLOCK keeps a FIFO swapped in after the type check from hanging the open.
OPEN = os.O_RDONLY | os.O_NOFOLLOW | os.O_NONBLOCK | os.O_CLOEXEC


@dataclass(frozen=True)
class Entry:
    parent: int
    path: str
    directory: bool
    signature: tuple[int, ...]

    @property
    def name(self):
        return self.path.rpartition('/')[2]

    @property
    def size(self):
        return 0 if self.directory else self.signature[3]


@dataclass(frozen=True)
class Layout:
    """Partitions A and B: start LBA, legacy sectors and CowFs blocks, zero on older disks."""
    starts: tuple[int, int]
    legacy: tuple[int, int]
    blocks: tuple[int, int]

    @property
    def extents(self):
        return [(start, partition_sectors(legacy, blocks) if blocks else legacy)
                for start, legacy, blocks in self.volumes]

    @property
    def volumes(self):
        return list(zip(self.starts, self.legacy, self.blocks))

    @property
    def is_game(self):
        return self.legacy[0] != PART_SECTORS


def plan(a_legacy, a_blocks):
    """The layout of a new disk whose A partition has this many legacy sectors."""
    a_start = VOLUMES[0][1]
    b_start = align(a_start + partition_sectors(a_legacy, a_blocks))
    return Layout((a_start, b_start), (a_legacy, PART_SECTORS), (a_blocks, DESKTOP_BLOCKS))


def signature(info):
    return (info.st_dev, info.st_ino, info.st_mode, info.st_size, info.st_mtime_ns, info.st_ctime_ns)


def sectors_for(size):
    return (size + SECTOR - 1) // SECTOR


def unsafe_name(name):
    return (not name or UNSAFE.search(name) or name[-1] in '. ' or len(name) > NAME_MAX
            or RESERVED.fullmatch(name))


def children(directory, path):
    names = {}
    for name in os.listdir(directory):
        if unsafe_name(name):
            raise ValueError(f'not an NT-safe name: {path + name!r}')
        other = names.setdefault(name.lower(), name)
        if other != name:
            raise ValueError(f'names differ only in case: {path + other!r} and {path + name!r}')
    for _, name in sorted(names.items()):
        yield name


def walk(root):
    """Yield (Entry, open descriptor) in preorder; an entry's slot ID is its 1-based position."""
    fd = os.open('.', OPEN | os.O_DIRECTORY, dir_fd=root)
    stack = [(fd, 0, '', signature(os.fstat(fd)), children(fd, ''))]
    slot = 0
    try:
        while stack:
            directory, parent, prefix, before, names = stack[-1]
            name = next(names, None)
            if name is None:
                if signature(os.fstat(directory)) != before:
                    raise ValueError(f'install changed while reading directory {prefix!r}')
                stack.pop()
                os.close(directory)
                continue
            slot += 1
            path = prefix + name
            info = os.stat(name, dir_fd=directory, follow_symlinks=False)
            is_dir = stat.S_ISDIR(info.st_mode)
            if not is_dir and not stat.S_ISREG(info.st_mode):
                raise ValueError(f'not a regular file or directory: {path!r}')
            fd = os.open(name, OPEN | (os.O_DIRECTORY if is_dir else 0), dir_fd=directory)
            opened = signature(os.fstat(fd))
            if is_dir:
                stack.append((fd, slot, path + '/', opened, children(fd, path + '/')))
            try:
                if opened != signature(info):
                    raise ValueError(f'install changed while opening {path!r}')
                yield Entry(parent, path, is_dir, opened), fd
            finally:
                if not is_dir:
                    os.close(fd)
    finally:
        for fd, *_ in stack:
            os.close(fd)


def scan(root, output_parent):
    """Return the install's entries and volume size, before anything is written."""
    def outside(info):
        if info[:2] == output_parent[:2]:
            raise ValueError('output must not be inside the install root')

    outside(signature(os.fstat(root)))
    entries = []
    data = 0
    for entry, _ in walk(root):
        if entry.directory:
            outside(entry.signature)
        entries.append(entry)
        if len(entries) > MAX_SLOTS:
            raise ValueError(f'install has more than {MAX_SLOTS} entries')
        data += sectors_for(entry.size)
    sectors = 1 + len(entries) + data
    if PROFILE_SECTORS + sectors > MAX_EXTRA:
        raise ValueError(f'install needs {sectors} sectors, limit is {MAX_EXTRA - PROFILE_SECTORS}')
    return entries, sectors


def check_benchmark(entries):
    """Require the benchmark's level directory, without a stock log to mistake for a fresh one."""
    paths = {entry.path.lower(): entry for entry in entries}
    level = paths.get(BENCHMARK_DIRECTORY.lower())
    if level is None or not level.directory:
        raise ValueError(f'benchmark log needs an install directory {BENCHMARK_DIRECTORY!r}')
    stock = paths.get(BENCHMARK_FILE.lower())
    if stock is not None:
        raise ValueError(f'install already contains the benchmark log: {stock.path!r}')


def rewalk(root, entries):
    """Walk again, requiring exactly the scanned tree."""
    expected = iter(entries)
    for entry, fd in walk(root):
        if entry != next(expected, None):
            raise ValueError(f'install changed since it was scanned: {entry.path!r}')
        yield entry, fd
    missing = next(expected, None)
    if missing is not None:
        raise ValueError(f'install changed since it was scanned: {missing.path!r}')


def copy(source, disk, offset, size, begin=0):
    """Copy only data extents; the fresh image already reads as zero elsewhere."""
    pos = begin
    stop = begin + size
    while pos < stop:
        try:
            pos = os.lseek(source, pos, os.SEEK_DATA)
            end = min(stop, os.lseek(source, pos, os.SEEK_HOLE))
        except OSError as error:
            if error.errno == errno.ENXIO:
                return  # Only a hole remains.
            if error.errno not in (errno.EINVAL, errno.EOPNOTSUPP):
                raise
            end = stop  # No extent reporting on this filesystem.
        disk.seek(offset + pos - begin)
        while pos < end:
            data = os.pread(source, min(end - pos, CHUNK), pos)
            if not data:
                raise ValueError('source file was truncated while copying')
            disk.write(data)
            pos += len(data)


def volume_header(kind, slot_count, sectors, flags=0):
    return HEADER.pack(MAGIC, kind, slot_count, sectors, 1 + slot_count, flags).ljust(SECTOR, b'\0')


def write_volume(disk, start, header, slots):
    disk.seek(start * SECTOR)
    disk.write(header)
    for parent, name, directory, lba, size in slots:
        disk.write(SLOT.pack(parent, DIRECTORY if directory else FILE, lba, sectors_for(size), size,
                             len(name), 0, name.encode('utf-16-le')))


def check_geometry(disk, marker, start):
    """Require the BPB to record the requested geometry and the full FAT volume size."""
    disk.seek(start * SECTOR)
    boot = disk.read(SECTOR)
    # Total sectors may be in either the 16- or 32-bit field.
    small, = struct.unpack_from('<H', boot, 19)
    track, heads, hidden, large = struct.unpack_from('<HHII', boot, 24)
    actual = (heads, track, hidden, small or large)
    expected = (FAT_HEADS, FAT_TRACK, 0, FAT_SECTORS)
    if actual != expected:
        raise ValueError(f'NT-{marker}: FAT heads/track/hidden/total sectors are {actual}, expected {expected}')


def build(candidate, root, entries, sectors, benchmark_log):
    layout = plan(PART_SECTORS + PROFILE_SECTORS + sectors, GAME_BLOCKS)
    create_partitions(candidate, layout.extents)
    for (marker, _, serial, _), start in zip(VOLUMES, layout.starts):
        format_fat(candidate, marker, serial, start)

    with candidate.open('r+b') as disk:
        for (marker, *_), start in zip(VOLUMES, layout.starts):
            check_geometry(disk, marker, start)
            disk.seek((start + FAT_SECTORS) * SECTOR)
            disk.write(proof_sector(marker))
        directories = PROFILE_DIRECTORIES + (BENCHMARK_DIRECTORIES if benchmark_log else ())
        write_volume(disk, PROFILE_START, volume_header(PROFILE, PROFILE_SLOTS, PROFILE_SECTORS),
                     ((parent, name, True, 0, 0) for parent, name in directories))
        lbas = []
        lba = 1 + len(entries)
        for entry in entries:
            lbas.append(lba if entry.size else 0)
            lba += sectors_for(entry.size)
        flags = BENCHMARK_LOG if benchmark_log else 0
        write_volume(disk, INSTALL_START, volume_header(INSTALL, len(entries), sectors, flags),
                     ((entry.parent, entry.name, entry.directory, lba, entry.size)
                      for entry, lba in zip(entries, lbas)))
        for (entry, source), lba in zip(rewalk(root, entries), lbas):
            if entry.size:
                copy(source, disk, (INSTALL_START + lba) * SECTOR, entry.size)
        disk.flush()
        os.fsync(disk.fileno())
    format_volumes(candidate, layout.volumes)


@contextmanager
def unoccupied(output):
    """Yield the output's open parent directory and its path, if the output does not exist yet."""
    parent_path = output.parent.resolve(strict=True)
    parent = os.open(parent_path, OPEN | os.O_DIRECTORY)
    try:
        try:
            os.stat(output.name, dir_fd=parent, follow_symlinks=False)
        except FileNotFoundError:
            pass
        else:
            raise FileExistsError(errno.EEXIST, os.strerror(errno.EEXIST), str(output))
        yield parent, parent_path
    finally:
        os.close(parent)


def create(install, output, benchmark_log=False):
    root = os.open(install, OPEN | os.O_DIRECTORY)
    try:
        with unoccupied(output) as (parent, parent_path):
            entries, sectors = scan(root, signature(os.fstat(parent)))
            if benchmark_log:
                check_benchmark(entries)
            with TemporaryDirectory(prefix='.nt-game-', dir=parent_path) as temporary:
                candidate = Path(temporary) / IMAGE
                build(candidate, root, entries, sectors, benchmark_log)
                # An unchanged tree on both sides of the copy makes it one snapshot.
                for _ in rewalk(root, entries):
                    pass
                # Linking publishes atomically and fails if the name was taken meanwhile.
                os.link(candidate, output.name, dst_dir_fd=parent)
    finally:
        os.close(root)


def install_sectors(image):
    """Size of the installation volume, from its validated header."""
    with image.open('rb') as disk:
        header = os.pread(disk.fileno(), SECTOR, INSTALL_START * SECTOR)
    if len(header) != SECTOR:
        raise ValueError(f'{image}: truncated before the installation')
    _, _, count, sectors, _, flags = HEADER.unpack_from(header)
    if (count > MAX_SLOTS or flags not in (0, BENCHMARK_LOG) or header != volume_header(INSTALL, count, sectors, flags)
            or not 1 + count <= sectors <= MAX_EXTRA - PROFILE_SECTORS):
        raise ValueError(f'{image}: invalid installation header')
    return sectors


def read_layout(image):
    """Recognize a desktop or game disk, with or without private files. Refuse all others."""
    found = partitions(image)
    if [(name, kind) for name, _, _, kind in found] != [(gpt_name(marker), LINUX_DATA) for marker, *_ in VOLUMES]:
        raise ValueError(f'{image}: not an NT disk pair: {found}')
    (_, a_start, a_sectors, _), (_, b_start, b_sectors, _) = found
    if a_start != VOLUMES[0][1] or b_start != align(a_start + a_sectors):
        raise ValueError(f'{image}: partitions are misplaced: {found}')
    if image.stat().st_size < (b_start + b_sectors) * SECTOR:
        raise ValueError(f'{image}: truncated inside its partitions')

    a_legacy, a_blocks = PART_SECTORS, DESKTOP_BLOCKS
    if a_sectors not in (PART_SECTORS, DESKTOP_SECTORS):
        a_legacy, a_blocks = PART_SECTORS + PROFILE_SECTORS + install_sectors(image), GAME_BLOCKS
    older = Layout((a_start, b_start), (a_legacy, PART_SECTORS), (0, 0))
    current = Layout((a_start, b_start), (a_legacy, PART_SECTORS), (a_blocks, DESKTOP_BLOCKS))
    for layout in (older, current):
        if layout.extents == [(a_start, a_sectors), (b_start, b_sectors)]:
            break
    else:
        raise ValueError(f'{image}: unknown partition sizes: {found}')
    for (start, legacy, blocks), (_, sectors) in zip(layout.volumes, layout.extents):
        if blocks and read_trailer(image, start, sectors) != (legacy, blocks):
            raise ValueError(f'{image}: wrong private files layout at LBA {start}')
    return layout


def upgrade(source, output):
    """Copy an older disk of a stopped machine to a new image which also has private files.

    The legacy sectors of both partitions are copied unchanged, and the OS migrates
    from them. The disk and partition GUIDs are new.
    """
    fd = os.open(source, OPEN)
    try:
        before = signature(os.fstat(fd))
        if not stat.S_ISREG(before[2]):
            raise ValueError(f'{source}: not a regular file')
        with unoccupied(output) as (parent, parent_path):
            old = read_layout(source)
            if any(old.blocks):
                raise ValueError(f'{source}: already has private files')
            for (marker, _, serial, _), start in zip(VOLUMES, old.starts):
                check_volume(source, marker, serial, start)
            if old.is_game:
                read_legacy_nodes(fd, source)
            new = plan(old.legacy[0], GAME_BLOCKS if old.is_game else DESKTOP_BLOCKS)
            with TemporaryDirectory(prefix='.nt-upgrade-', dir=parent_path) as temporary:
                candidate = Path(temporary) / IMAGE
                create_partitions(candidate, new.extents)
                with candidate.open('r+b') as disk:
                    for old_start, new_start, sectors in zip(old.starts, new.starts, old.legacy):
                        copy(fd, disk, new_start * SECTOR, sectors * SECTOR, begin=old_start * SECTOR)
                    disk.flush()
                    os.fsync(disk.fileno())
                format_volumes(candidate, new.volumes)
                if read_layout(candidate) != new:
                    raise ValueError('the upgraded image has the wrong layout')
                for (marker, _, serial, _), start in zip(VOLUMES, new.starts):
                    check_volume(candidate, marker, serial, start)
                # The path was read as well as the descriptor, so both must be unchanged.
                if signature(os.fstat(fd)) != before or signature(os.stat(source)) != before:
                    raise ValueError(f'{source}: changed while it was copied; is its machine still running?')
                os.link(candidate, output.name, dst_dir_fd=parent)
    finally:
        os.close(fd)


def profile_nodes(table):
    """Validate the whole slot table; return {(parent, lowercase name): (slot, kind, lba, size)}."""
    nodes = {}
    parents = {}
    directories = {0}
    extents = []
    for slot, fields in enumerate(SLOT.iter_unpack(table), 1):
        parent, kind, lba, sectors, size, length, reserved, name = fields
        if kind == 0:
            continue
        if kind not in (FILE, DIRECTORY) or reserved or not 0 < length <= NAME_MAX:
            raise ValueError(f'invalid profile slot {slot}')
        name = name[:2 * length].decode('utf-16-le')
        if unsafe_name(name):
            raise ValueError(f'profile slot {slot} has an unsafe name: {name!r}')
        if kind == DIRECTORY:
            if lba or sectors or size:
                raise ValueError(f'profile directory slot {slot} has an extent')
            directories.add(slot)
        else:
            if size > sectors * SECTOR or ((lba or sectors) and not (
                    1 + PROFILE_SLOTS <= lba <= PROFILE_SECTORS - sectors)):
                raise ValueError(f'profile slot {slot} has an invalid extent')
            if sectors:
                extents.append((lba, sectors))
        if nodes.setdefault((parent, name.lower()), (slot, kind, lba, size))[0] != slot:
            raise ValueError(f'ambiguous profile name in slot {slot}: {name!r}')
        parents[slot] = parent

    # Slots are reusable, so a parent may follow its child; it must still lead to the root.
    for slot in parents:
        ancestor = slot
        for _ in range(len(parents)):
            ancestor = parents[ancestor]
            if ancestor not in directories:
                raise ValueError(f'profile slot {slot} has an invalid parent')
            if not ancestor:
                break
        else:
            raise ValueError(f'profile slot {slot} is in a directory cycle')
    end = 0
    for lba, sectors in sorted(extents):
        if lba < end:
            raise ValueError(f'profile extents overlap at LBA {lba}')
        end = lba + sectors
    return nodes


def profile_names(relative_path):
    names = relative_path.split('/')
    for name in names:
        if unsafe_name(name):
            raise ValueError(f'not an NT-safe relative path: {relative_path!r}')
    return names


def read_legacy(fd, image, lba, size):
    # Unbuffered, so nothing past the requested profile bytes is read.
    data = os.pread(fd, size, (PROFILE_START + lba) * SECTOR)
    if len(data) != size:
        raise ValueError(f'{image}: truncated inside the profile')
    return data


def read_legacy_nodes(fd, image):
    if read_legacy(fd, image, 0, SECTOR) != volume_header(PROFILE, PROFILE_SLOTS, PROFILE_SECTORS):
        raise ValueError(f'{image}: invalid profile header')
    return profile_nodes(read_legacy(fd, image, 1, PROFILE_SLOTS * SECTOR))


def profile_imported(status, depth, record):
    """Whether the OS has completed its import into P:, from the answer for STATE_PATH.

    False means that it has not changed P: yet. An interrupted import and anything
    that is not a whole record are errors, since neither copy of P: can be trusted.
    """
    if status in (nt_profile_media.MISSING, nt_profile_media.MISSING_IN_EMPTY):
        # The OS creates all subtrees at once, so only an empty root may lack Hives.
        if depth == 0 and status != nt_profile_media.MISSING_IN_EMPTY:
            raise ValueError('damaged private files layout: no Hives')
        return False
    if status != nt_profile_media.FILE:
        raise ValueError(f'{STATE_PATH} is not a readable file')
    if not record:
        return False  # The OS creates the file before it writes the first record.
    if len(record) != STATE.size:
        raise ValueError(f'invalid {STATE_PATH}: {len(record)} bytes')
    magic, state, slot, _ = STATE.unpack(record)
    # The OS always completes with slot 0.
    if (magic != STATE_MAGIC or state not in (IMPORTING, COMPLETE)
            or slot > (PROFILE_SLOTS if state == IMPORTING else 0)):
        raise ValueError(f'invalid {STATE_PATH}: {record.hex()}')
    if state == IMPORTING:
        raise ValueError('the import of the old profile into P: was interrupted; boot the machine to finish it')
    return True


def read_profile(image: Path, relative_path: str) -> bytes:
    """Read one file of P:. Only valid once the machine using the image is shut down.

    On a game disk with private files, the OS's import record tells where P: is: in
    the legacy volume before the import, and in the private files once it is complete.
    From then on a missing file is missing, even if the legacy volume has a stale one.
    """
    profile_names(relative_path)
    image = Path(image)
    layout = read_layout(image)
    if not layout.blocks[0]:
        return read_legacy_profile(image, relative_path)
    start, sectors = layout.extents[0]
    path = 'P/' + relative_path
    if not layout.is_game:
        return read_file(image, start, sectors, path)  # There is no old profile to import.

    # One query, so one start of dotnet and one consistent view.
    (state, state_depth, _, record), (status, depth, _, data) = nt_profile_media.query(
        'read', image, start, sectors, [STATE_PATH, path])
    try:
        imported = profile_imported(state, state_depth, record)
    except ValueError as error:
        raise ValueError(f'{image}: {error}') from error
    missing = status in (nt_profile_media.MISSING, nt_profile_media.MISSING_IN_EMPTY)
    empty = status == nt_profile_media.MISSING_IN_EMPTY
    # A path always has a component below P, so depth 1 is an entry of P itself.
    if (missing and depth == 0 and (imported or not empty)) or (
            status == nt_profile_media.NOT_DIRECTORY and depth == 1):
        raise ValueError(f'{image}: damaged private files layout: no directory P')
    if imported:
        nt_profile_media.check_status(status, depth, path)
        return data
    if not (empty and depth <= 1):
        raise ValueError(f'{image}: P: is not empty, but {STATE_PATH} does not record an import')
    return read_legacy_profile(image, relative_path)


def read_legacy_profile(image: Path, relative_path: str) -> bytes:
    """Read one file from the legacy P: volume, which a migration leaves behind unchanged."""
    names = profile_names(relative_path)
    fd = os.open(image, os.O_RDONLY | os.O_NONBLOCK | os.O_CLOEXEC)
    try:
        nodes = read_legacy_nodes(fd, image)
        slot, kind, lba, size = 0, DIRECTORY, 0, 0
        for name in names:
            node = nodes.get((slot, name.lower()))
            if node is None:
                raise FileNotFoundError(errno.ENOENT, os.strerror(errno.ENOENT), relative_path)
            slot, kind, lba, size = node
        if kind == DIRECTORY:
            raise IsADirectoryError(errno.EISDIR, os.strerror(errno.EISDIR), relative_path)
        return read_legacy(fd, image, lba, size)
    finally:
        os.close(fd)


def main():
    parser = argparse.ArgumentParser(description=__doc__, formatter_class=argparse.RawDescriptionHelpFormatter)
    parser.add_argument('source', metavar='SOURCE', type=Path,
                        help='game install directory or, with --upgrade, an older disk image')
    parser.add_argument('output', metavar='OUTPUT.raw', type=Path, help='new image; must not exist')
    mode = parser.add_mutually_exclusive_group()
    mode.add_argument('--benchmark-log', action='store_true',
                      help=f'let the game write {BENCHMARK_FILE} to its private profile')
    mode.add_argument('--upgrade', action='store_true',
                      help='copy an older disk to a new image with private files')
    args = parser.parse_args()
    if args.upgrade:
        upgrade(args.source, args.output)
    else:
        create(args.source, args.output, benchmark_log=args.benchmark_log)


if __name__ == '__main__':
    try:
        main()
    except subprocess.CalledProcessError as error:
        sys.exit(f'NT game media: {error}\n{error.stdout}{error.stderr}')
    except (OSError, ValueError) as error:
        sys.exit(f'NT game media: {error}')
