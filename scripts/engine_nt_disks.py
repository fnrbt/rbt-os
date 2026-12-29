#!/usr/bin/env python3
"""Check stopped NT runs with verify WORKDIR or verify-recovery WORKDIR after a power cut."""
from bisect import bisect_right
from collections import defaultdict, deque
from dataclasses import dataclass
import fcntl
import hashlib
import json
import os
from pathlib import Path
import re
import struct
import subprocess
import sys
from tempfile import TemporaryDirectory
import zlib

# The drivers run under python3 -I, which leaves this directory out.
sys.path.insert(0, str(Path(__file__).resolve().parent))
from nt_profile_media import DESKTOP_BLOCKS, format_volumes, partition_sectors, read_trailer


SECTOR = 512
FAT_SECTORS = 32768
HIVE_OFFSET = FAT_SECTORS + 1
HIVE_SECTORS = 1024
BANK_SECTORS = HIVE_SECTORS // 2
SLOT_SECTORS = 128
SLOTS = (('SYSTEM', 1), ('SOFTWARE', 129), ('DEFAULT', 257))
HIVE_BYTES = HIVE_SECTORS * SECTOR
HBLOCK = 4096
# The legacy sectors only: FAT16, proof and hives. Private files and a trailer follow.
PART_SECTORS = HIVE_OFFSET + HIVE_SECTORS
DESKTOP_SECTORS = partition_sectors(PART_SECTORS, DESKTOP_BLOCKS)
ALIGN = 2048
# mkfs.fat otherwise derives 63-sector tracks from the whole image's size and
# rounds the volume down to 32760 sectors. FAT_SECTORS is a multiple of 32.
FAT_HEADS, FAT_TRACK = 64, 32
LINUX_DATA = '0FC63DAF-8483-4772-8E79-3D69D8477DE4'
# Marker, GPT start, FAT volume ID, and the desktop mode that owns the grant.
VOLUMES = (('A', 2048, 0x4E54000A, 10), ('B', 69632, 0x4E54000B, 11))
IMAGE = 'nt-disks.raw'
BASELINE = 'nt-disks.before.sha256'
BASELINE_HIVES = 'nt-disks.before.hives'
TRACE = 'nt-disks.trace'
FLUSH = 'pci_nvme_flush_ns'
OTHER_MUTATIONS = ('pci_nvme_copy', 'pci_nvme_dsm_deallocate', 'pci_nvme_format_set')
TRACE_EVENTS = ('pci_nvme_read', 'pci_nvme_write', FLUSH, 'pci_nvme_err_req_status', *OTHER_MUTATIONS)


def gpt_name(marker):
    return f'FSCVM-nt-{marker.lower()}'


def proof_sector(marker):
    return f'FSC-NT-DISK-{marker}\n'.encode().ljust(SECTOR, b'\0')


def tool(*args):
    return subprocess.run(args, check=True, capture_output=True, text=True).stdout


def align(sector):
    return (sector + ALIGN - 1) // ALIGN * ALIGN


def create_partitions(image, extents):
    """Create a new sparse image with A and B at the given [(start, sectors)]."""
    fd = os.open(image, os.O_WRONLY | os.O_CREAT | os.O_EXCL | os.O_CLOEXEC, 0o600)
    with open(fd, 'wb') as disk:
        os.fchmod(fd, 0o600)
        # The last aligned unit holds the backup GPT.
        disk.truncate((align(sum(extents[-1])) + ALIGN) * SECTOR)
    gpt = []
    for idx, ((marker, *_), (start, size)) in enumerate(zip(VOLUMES, extents), 1):
        gpt += ['-n', f'{idx}:{start}:{start + size - 1}',
                '-t', f'{idx}:8300', '-c', f'{idx}:{gpt_name(marker)}']
    tool('sgdisk', '-o', *gpt, image)


def format_fat(image, marker, serial, start):
    # mkfs.fat's size argument is in KiB; the proof and hive sectors are outside FAT.
    tool('mkfs.fat', '-F', '16', '-S', str(SECTOR), '-s', '4', '-h', '0',
         '-g', f'{FAT_HEADS}/{FAT_TRACK}', '-i', f'{serial:08x}', '-n', f'NT-{marker}', '--offset', str(start),
         image, str(FAT_SECTORS * SECTOR // 1024))


def create(image):
    # Publish only fully formatted media, and never replace a prior backing file.
    with TemporaryDirectory(prefix='.nt-disks-', dir=image.parent) as temporary:
        candidate = Path(temporary) / IMAGE
        create_partitions(candidate, [(start, DESKTOP_SECTORS) for _, start, _, _ in VOLUMES])
        for marker, start, serial, _ in VOLUMES:
            format_fat(candidate, marker, serial, start)
        with candidate.open('r+b') as disk:
            for marker, start, _, _ in VOLUMES:
                disk.seek((start + FAT_SECTORS) * SECTOR)
                disk.write(proof_sector(marker))
        format_volumes(candidate, [(start, PART_SECTORS, DESKTOP_BLOCKS) for _, start, _, _ in VOLUMES])
        check_media(candidate)
        os.link(candidate, image)


def partitions(image):
    """Return [(name, start, sectors, type)] from an intact GPT."""
    result = subprocess.run(['sfdisk', '--json', image], capture_output=True, text=True)
    # sfdisk only warns when it had to fall back to the backup table.
    if result.returncode or result.stderr.strip():
        raise ValueError(f'{image}: damaged partition table: {result.stderr.strip()}')
    table = json.loads(result.stdout)['partitiontable']
    if table['label'] != 'gpt' or table['sectorsize'] != SECTOR:
        raise ValueError(f'{image}: not a GPT disk with {SECTOR}-byte sectors')
    return [(p.get('name'), p['start'], p['size'], p['type']) for p in table.get('partitions', ())]


def check_volume(image, marker, serial, start):
    """Require the FAT16 volume and the restored proof sector of one partition."""
    with image.open('rb') as disk:
        disk.seek(start * SECTOR)
        boot = disk.read(SECTOR)
        if len(boot) != SECTOR:
            raise ValueError(f'{image}: truncated before {gpt_name(marker)}')
        # A FAT12/16 BPB: total sectors may be in either the 16- or 32-bit field.
        sector, spc, reserved, fats, roots, small, _, fatsz = struct.unpack_from('<HBHBHHBH', boot, 11)
        hidden, large = struct.unpack_from('<II', boot, 28)
        root_sectors = (roots * 32 + SECTOR - 1) // SECTOR
        data_sectors = FAT_SECTORS - reserved - fats * fatsz - root_sectors
        if (boot[510:] != b'\x55\xaa' or sector != SECTOR or (small or large) != FAT_SECTORS
                or hidden != 0 or not (reserved and spc and fats and roots and fatsz)
                or not 4085 <= data_sectors // spc < 65525
                or boot[38] != 0x29 or struct.unpack_from('<I', boot, 39)[0] != serial):
            raise ValueError(f'{image}: {gpt_name(marker)} is not the expected FAT16 volume {serial:08x}')
        disk.seek((start + FAT_SECTORS) * SECTOR)
        if disk.read(SECTOR) != proof_sector(marker):
            raise ValueError(f'{image}: {gpt_name(marker)} original proof sector differs')


def check_media(image):
    """Check a desktop pair, except for the contents of its hives and private files."""
    entries = partitions(image)
    if [size for _, _, size, _ in entries] == [PART_SECTORS] * len(VOLUMES):
        raise ValueError(f'{image}: this disk predates private files; '
                         'make an upgraded copy with nt_game_media.py --upgrade')
    expected = [(gpt_name(marker), start, DESKTOP_SECTORS, LINUX_DATA)
                for marker, start, _, _ in VOLUMES]
    if entries != expected:
        raise ValueError(f'{image}: incorrect FSCVM GPT layout: {entries}')
    for marker, start, serial, _ in VOLUMES:
        check_volume(image, marker, serial, start)
        if read_trailer(image, start, DESKTOP_SECTORS) != (PART_SECTORS, DESKTOP_BLOCKS):
            raise ValueError(f'{image}: {gpt_name(marker)} has the wrong private files layout')


# ---------------------------------------------------------------------------
# Verification
# ---------------------------------------------------------------------------

from concurrent.futures import ThreadPoolExecutor
from itertools import groupby

from nt_profile_media import BLOCK_SECTORS, NotFound, list_files

CHUNK = 1024 * 1024
COWFS_SECTORS = DESKTOP_BLOCKS * BLOCK_SECTORS
BANK_BYTES = BANK_SECTORS * SECTOR
# The magics, and the limit on all images of a bank file, are those of hive.c.
SECTOR_MAGIC, FILE_MAGIC, MARKER_MAGIC = b'RBTHIVE1', b'RBTHIVE2', b'RBTHIVES'
SET_BYTES = 1024 * 1024
BANK_FILES = ('hives.0', 'hives.1')
MARKER_FILE = 'hives.id'
IMPORT_FILE = 'documents.state'
# The record of documents.c for a complete import: phase 2 and no file name.
IMPORT_FIELDS = struct.pack('<8sII128s', b'RBTDOCS1', 2, 0, b'')
IMPORT_COMPLETE = IMPORT_FIELDS + struct.pack('<I', zlib.crc32(IMPORT_FIELDS))
BASELINE_IMAGE = 'nt-disks.before.raw'
# The sectors of a partition which the trace checks tell apart: offset and count.
PROOF, SECTOR_BANKS, FILES = 'proof', 'sector banks', 'CowFs'
AREAS = {PROOF: (FAT_SECTORS, 1), SECTOR_BANKS: (HIVE_OFFSET, HIVE_SECTORS), FILES: (PART_SECTORS, COWFS_SECTORS)}


def snapshot(image):
    """Hash everything outside the CowFs blocks: GPT, FAT16, proof, sector banks and trailers."""
    immutable = hashlib.sha256()
    with image.open('rb') as disk:
        for _, start, _, _ in VOLUMES:
            first = (start + PART_SECTORS) * SECTOR
            remaining = first - disk.tell()
            while remaining:
                data = disk.read(min(remaining, CHUNK))
                if not data:
                    raise ValueError(f'{image}: truncated before the CowFs blocks')
                immutable.update(data)
                remaining -= len(data)
            disk.seek(first + COWFS_SECTORS * SECTOR)
        for data in iter(lambda: disk.read(CHUNK), b''):
            immutable.update(data)
    return immutable.hexdigest()


def copy_image(source, target):
    tool('cp', '--sparse=always', source, target)


@dataclass(frozen=True)
class Checkpoint:
    generation: int
    images: tuple[range, ...]  # Byte ranges in the bank.
    documents: dict[str, memoryview] | None

    @property
    def end(self):
        return self.images[-1].stop

    @property
    def blocks(self):
        # However CowFs lays them out, the images can't fit in fewer blocks.
        return sum(map(len, self.images)) // HBLOCK


@dataclass(frozen=True)
class Volume:
    """What one desktop keeps. hives and documents are None until the OS first mounts it."""
    legacy: dict[int, Checkpoint]
    hives: dict[str, bytes] | None
    banks: dict[int, Checkpoint]
    documents: dict[str, bytes] | None

    def loaded(self):
        """The checkpoint that the next boot loads, and whether it migrates from the sector banks."""
        if self.banks:
            return self.banks[max(self.banks)], False
        if self.legacy:
            return self.legacy[max(self.legacy)], True
        return None, False


@dataclass(frozen=True)
class Run:
    prior: Checkpoint | None
    migrated: bool
    saved: tuple[Checkpoint, Checkpoint | None]


def offsets(cell, count, start=0, stride=4):
    if start + count * stride > len(cell):
        raise ValueError('out-of-bounds hive index')
    return (struct.unpack_from('<I', cell, start + i * stride)[0] for i in range(count))


def hive_name(cell, start, length, compressed):
    if start + length > len(cell):
        raise ValueError('out-of-bounds hive name')
    return bytes(cell[start:start + length]).decode('latin-1' if compressed else 'utf-16-le')


def hive_values(cells, root, path):
    # Follow live stable indexes: freed cells can still contain old names
    # and payloads after a value has been deleted or truncated.
    def children(index, allow_root=True):
        cell = cells[index]
        kind, count = struct.unpack_from('<2sH', cell)
        if kind == b'ri' and allow_root:
            for leaf in offsets(cell, count, start=4):
                yield from children(leaf, False)
        elif kind in (b'li', b'lf', b'lh'):
            yield from offsets(cell, count, start=4, stride=4 if kind == b'li' else 8)
        else:
            raise ValueError('invalid hive subkey index')

    cell = cells[root]
    for name in path:
        count = struct.unpack_from('<I', cell, 20)[0]
        index = struct.unpack_from('<I', cell, 28)[0]
        matches = []
        if count:
            for child in children(index):
                node = cells[child]
                kind, flags = struct.unpack_from('<2sH', node)
                length = struct.unpack_from('<H', node, 72)[0]
                if kind != b'nk' or flags & 1:
                    raise ValueError('invalid stable hive key')
                if hive_name(node, 76, length, flags & 0x20).casefold() == name:
                    matches.append(node)
        if not matches:
            # A sector bank can predate the Documents key. Callers require
            # whatever values the tested generation must have.
            return
        if len(matches) != 1:
            raise ValueError(f'ambiguous hive path component {name}')
        cell = matches[0]

    count, index = struct.unpack_from('<II', cell, 36)
    if not count:
        return
    for entry in offsets(cells[index], count):
        value = cells[entry]
        kind, length, size, data, typ, flags = struct.unpack_from('<2sHIIIH', value)
        if kind != b'vk':
            raise ValueError('invalid hive value')
        name = hive_name(value, 20, length, flags & 1).casefold()
        yield name, typ, size, data


def verify_probe(cells, root, identity, generation):
    expected = {'identity': identity, 'bootcount': generation}
    for name, typ, size, data in hive_values(cells, root, ('controlset001', 'control', 'rbt')):
        if name in ('identity', 'bootcount'):
            if size != 0x80000004 or typ != 4 or data != expected.pop(name, None):
                raise ValueError(f'incorrect SYSTEM probe {name}={data}')
    if expected:
        raise ValueError(f'missing SYSTEM probe value(s): {", ".join(expected)}')


def verify_regedit(cells, root, identity):
    path = ('software', 'microsoft', 'windows', 'currentversion', 'applets', 'regedit')
    branch = {10: r'hkey_classes_root\clsid', 11: r'hkey_current_config\software'}[identity]
    for name, typ, size, data in hive_values(cells, root, path):
        if name == 'lastkey' and typ == 1 and 0 < size <= len(cells[data]):
            # ReactOS stores LastKey without the terminating NUL. The
            # localized computer name precedes the canonical root name.
            selected = bytes(cells[data][:size]).decode('utf-16le').rstrip('\0')
            if selected.partition('\\')[2].casefold() == branch:
                return
    raise ValueError(f'Regedit did not persist selection {branch}')


def verify_hive(image, identity, generation, name, *, documents=None, regedit=False):
    signature, seq1, seq2 = struct.unpack_from('<4sII', image)
    major, minor, typ, fmt, root, length, cluster = struct.unpack_from('<7I', image, 20)
    checksum = 0
    for word in struct.unpack_from('<127I', image):
        checksum ^= word
    checksum = {0: 1, 0xffffffff: 0xfffffffe}.get(checksum, checksum)
    if (signature != b'regf' or seq1 != seq2 or seq1 < 2 or not 3 <= minor <= 5
            or (major, typ, fmt, cluster) != (1, 0, 1, 1) or length != len(image) - HBLOCK
            or checksum != struct.unpack_from('<I', image, 0x1fc)[0]):
        raise ValueError('invalid Cmlib regf header')

    cells = {}
    start = HBLOCK
    while start < len(image):
        signature, offset, size = struct.unpack_from('<4sII', image, start)
        end = start + size
        if (signature != b'hbin' or offset != start - HBLOCK
                or not size or size % HBLOCK or end > len(image)):
            raise ValueError('invalid Cmlib hive bin')
        pos = start + 32
        while pos < end:
            size = struct.unpack_from('<i', image, pos)[0]
            length = abs(size)
            if not length or length % 8 or pos + length > end:
                raise ValueError('invalid Cmlib hive cell extent')
            if size < 0 and (name == 'SYSTEM' or documents is not None or regedit or pos - HBLOCK == root):
                cells[pos - HBLOCK] = image[pos + 4:pos + length]
            pos += length
        start = end
    if cells[root][:2] != b'nk':
        raise ValueError('invalid Cmlib hive root cell')
    if name == 'SYSTEM':
        verify_probe(cells, root, identity, generation)
    if regedit:
        verify_regedit(cells, root, identity)
    if documents is not None:
        for filename, typ, size, data in hive_values(cells, root, ('documents',)):
            if typ != 3 or filename in documents:
                raise ValueError(f'invalid document value: {filename}')
            if size & 0x80000000:
                size &= 0x7fffffff
                value = memoryview(struct.pack('<I', data))
            else:
                value = cells[data] if size else image[:0]
            if size > len(value):
                raise ValueError(f'truncated document value: {filename}')
            documents[filename] = value[:size]


def read_bank(data, mode, index, magic, *, documents=None, check_regedit=False):
    """Validate one committed bank: a sector bank's fixed slots, or a file's consecutive images."""
    data = memoryview(data)
    manifest = bytes(data[:SECTOR])
    if len(manifest) != SECTOR:
        raise ValueError(f'desktop {mode}: truncated hive manifest in bank {index}')
    found, generation, identity, *fields, checksum = struct.unpack_from('<8s9I', manifest)
    if (found != magic or identity != mode or not generation or (generation - 1) % 2 != index or any(manifest[44:])
            or zlib.crc32(manifest[:40] + bytes(SECTOR - 40)) != checksum):
        raise ValueError(f'desktop {mode}: invalid hive manifest in bank {index}')
    images = []
    end = HBLOCK
    for i, (name, slot) in enumerate(SLOTS):
        size, checksum = fields[2 * i:2 * i + 2]
        if magic == FILE_MAGIC:
            first, limit = end, SET_BYTES - (end - HBLOCK)
        else:
            first, limit = slot * SECTOR, SLOT_SECTORS * SECTOR
        end = first + size
        if not 2 * HBLOCK <= size <= limit or size % HBLOCK or end > len(data):
            raise ValueError(f'desktop {mode}: invalid {name} image length in generation {generation}')
        image = data[first:end]
        try:
            if zlib.crc32(image) != checksum:
                raise ValueError('image CRC mismatch')
            verify_hive(image, identity, generation, name, documents=documents if name == 'DEFAULT' else None,
                        regedit=check_regedit and name == 'DEFAULT')
        except (ValueError, KeyError, struct.error) as error:
            raise ValueError(f'desktop {mode}: {name} in generation {generation}: {error}') from error
        images.append(range(first, end))
    return Checkpoint(generation, tuple(images), documents)


def check_consecutive(banks, mode, older=()):
    """The newest generation must still have its predecessor, if only in the older sector banks."""
    newest = max(banks, default=0)
    missing = set(range(max(1, newest - 1), newest + 1)) - banks.keys() - set(older)
    if missing:
        raise ValueError(f'desktop {mode}: nonconsecutive checkpoint generations {sorted(banks)}')


def read_sector_banks(image, start, mode):
    """The checkpoints of older versions. They stay in place, as the source of a migration."""
    with open(image, 'rb') as disk:
        grant = os.pread(disk.fileno(), HIVE_BYTES, (start + HIVE_OFFSET) * SECTOR)
    if len(grant) != HIVE_BYTES:
        raise ValueError(f'{image}: truncated sector banks')
    banks = {}
    for i in range(2):
        data = grant[i * BANK_BYTES:(i + 1) * BANK_BYTES]
        if data[:SECTOR] == bytes(SECTOR):
            if any(data):
                raise ValueError(f'desktop {mode}: nonblank hive data without a manifest in sector bank {i}')
            continue
        checkpoint = read_bank(data, mode, i, SECTOR_MAGIC, documents={})
        banks[checkpoint.generation] = checkpoint
    check_consecutive(banks, mode)
    return banks


def read_bank_files(hives, mode, legacy, *, check_regedit=False):
    """Validate everything in Hives and return its checkpoints. Never admit a withdrawn or torn bank."""
    if hives is None:
        return {}
    unknown = hives.keys() - {*BANK_FILES, MARKER_FILE, IMPORT_FILE}
    if unknown:
        raise ValueError(f'desktop {mode}: unexpected files on the hive volume: {sorted(unknown)}')
    banks = {}
    for i, name in enumerate(BANK_FILES):
        if name not in hives:
            continue
        data = hives[name]
        if not any(data[:SECTOR]):
            raise ValueError(f'desktop {mode}: {name} has no committed manifest')
        if any(data[SECTOR:HBLOCK]):
            raise ValueError(f'desktop {mode}: {name} has data between its manifest and images')
        checkpoint = read_bank(data, mode, i, FILE_MAGIC, check_regedit=check_regedit)
        banks[checkpoint.generation] = checkpoint
    check_consecutive(banks, mode, legacy)

    fields = struct.pack('<8sI', MARKER_MAGIC, mode)
    marker = fields + struct.pack('<I', zlib.crc32(fields)) if banks else None
    if hives.get(MARKER_FILE) != marker:
        raise ValueError(f'desktop {mode}: {MARKER_FILE} does not match the committed banks')
    # The import finishes before the first save. Only an aborted first boot has no record.
    record = hives.get(IMPORT_FILE)
    if record != IMPORT_COMPLETE and (banks or record is not None):
        raise ValueError(f'desktop {mode}: incomplete document import record')
    return banks


def list_private(image, start, path):
    """The files of one subtree, or None on a formatted volume which the OS has never mounted."""
    try:
        return list_files(image, start, DESKTOP_SECTORS, path)
    except NotFound as error:
        # All subtrees are created at once, so one alone can't be missing.
        if error.depth or not error.empty:
            raise ValueError(f'{image}: damaged private files layout at LBA {start}: no {path}') from error
        return None


def list_all(jobs):
    # Each listing starts dotnet, which takes far longer than the read itself.
    with ThreadPoolExecutor(4) as pool:
        return list(pool.map(lambda job: list_private(*job), jobs))


def fold_names(files, mode):
    # NT ignores case, and an application chose the spelling.
    if files is None:
        return None
    folded = {name.casefold(): data for name, data in files.items()}
    if len(folded) != len(files):
        raise ValueError(f'desktop {mode}: ambiguous names on D: {sorted(files)}')
    return folded


def read_media(image, *, check_regedit=False):
    """Read and validate the checkpoints and documents of both desktops on stopped media."""
    listings = iter(list_all([(image, start, path) for _, start, _, _ in VOLUMES for path in ('Hives', 'D')]))
    volumes = {}
    for _, start, _, mode in VOLUMES:
        hives, documents = next(listings), next(listings)
        if (hives is None) != (documents is None):
            raise ValueError(f'desktop {mode}: damaged private files layout')
        legacy = read_sector_banks(image, start, mode)
        banks = read_bank_files(hives, mode, legacy, check_regedit=check_regedit)
        volumes[mode] = Volume(legacy, hives, banks, fold_names(documents, mode))
    return volumes


# ---------------------------------------------------------------------------
# NVMe trace
# ---------------------------------------------------------------------------

@dataclass(frozen=True)
class Operation:
    """A flush of the namespace, or an access to one area of one desktop's partition."""
    line: int
    kind: str
    mode: int | None = None
    area: str | None = None
    lba: int = 0
    count: int = 0

    @property
    def sectors(self):
        return range(self.lba, self.lba + self.count)


REQUEST = re.compile(r"pci_nvme_(read|write) cid \d+ (?:opname '([^']+)' )?"
                     r'nsid (\d+) nlb (\d+) count (\d+) lba 0x([0-9a-fA-F]+)$')
FLUSH_RECORD = re.compile(r'pci_nvme_flush_ns nsid 0x0*1$')
FAILED = re.compile(r'pci_nvme_err_req_status (?:.* opc 0x0*1|.* nsid 1 .* opc 0x0+)$')


def locate(lba, count):
    """Return (mode, area, offset in the area) if the whole range lies in one area."""
    for _, start, _, mode in VOLUMES:
        for area, (first, size) in AREAS.items():
            offset = lba - start - first
            if 0 <= offset <= size - count:
                return mode, area, offset
    return None, None, 0


def read_trace(records):
    """Yield the operations of a trace. Any write outside the proof sectors and CowFs blocks is an error."""
    for line, record in enumerate(records, 1):
        record = record.rstrip()
        if FAILED.search(record) or any(event in record for event in OTHER_MUTATIONS):
            raise ValueError(f'unexpected NVMe media operation: {record}')
        if f'{FLUSH} ' in record:
            if not FLUSH_RECORD.search(record):
                raise ValueError(f'unexpected NVMe flush: {record}')
            yield Operation(line, 'flush')
        if 'pci_nvme_read ' not in record and 'pci_nvme_write ' not in record:
            continue
        match = REQUEST.search(record)
        if match is None:
            raise ValueError(f'unrecognized NVMe trace record: {record}')
        kind, verb, nsid, count, size, lba = match.groups()
        count, lba = int(count), int(lba, 16)
        mode, area, offset = locate(lba, count)
        whole = nsid == '1' and count > 0 and int(size) == count * SECTOR
        if kind == 'write':
            # CowFs only ever writes whole blocks of its own grid.
            if (not whole or verb != 'NVME_NVM_CMD_WRITE' or area not in (PROOF, FILES)
                    or (area == FILES and (offset % BLOCK_SECTORS or count % BLOCK_SECTORS))):
                raise ValueError(f'unexpected NVMe write: {record}')
        elif not whole or area is None:
            continue  # Firmware and partition scans may read anything.
        yield Operation(line, kind, mode, area, lba, count)


def touched(operations):
    return {sector for operation in operations for sector in operation.sectors}


def restored_sectors(start, run):
    """The sector bank reads of a first boot whose registry is not in files yet."""
    grant = start + HIVE_OFFSET
    if run.prior is None:
        return set(range(grant, grant + HIVE_SECTORS))
    bank = grant + (run.prior.generation - 1) % 2 * BANK_SECTORS
    sectors = {grant, grant + BANK_SECTORS}
    for image in run.prior.images:
        sectors.update(range(bank + image.start // SECTOR, bank + image.stop // SECTOR))
    return sectors


def verify_volume_trace(start, mode, run, operations, pending, flush_windows):
    lines = [operation.line for operation in operations]
    reads = [operation for operation in operations if operation.kind == 'read']
    writes = [operation for operation in operations if operation.kind == 'write']

    def following(line, items=lines):
        i = bisect_right(items, line)
        return items[i] if i < len(items) else sys.maxsize

    def between(items, area, after, before):
        return [item for item in items if item.area == area and after < item.line < before]

    def require_blocks(what, items, checkpoint):
        blocks = len(touched(items)) // BLOCK_SECTORS
        if blocks < checkpoint.blocks:
            raise ValueError(f'desktop {mode}: the {what} generation {checkpoint.generation} touched {blocks} '
                             f'CowFs blocks, fewer than the {checkpoint.blocks} of its images')

    # Two engine boots, each of which changes and restores the proof sector
    # with no other write between.
    proofs = [list(group) for area, group in groupby(writes, key=lambda write: write.area) if area == PROOF]
    if [len(proof) for proof in proofs] != [2, 2]:
        raise ValueError(f'desktop {mode}: expected two disk proofs of two writes, '
                         f'found {[len(proof) for proof in proofs]}')
    write_lines = [write.line for write in writes]
    for proof in proofs:
        previous = max((line for line in write_lines if line < proof[0].line), default=0)
        if not between(reads, PROOF, previous, proof[0].line):
            raise ValueError(f'desktop {mode}: disk proof at trace line {proof[0].line} did not read the original')
        for write in proof:
            readback = between(reads, PROOF, write.line, following(write.line, write_lines))
            if not readback:
                raise ValueError(f'desktop {mode}: missing proof readback after trace line {write.line}')
            flush_windows.append((write.line, readback[0].line))
    first, second = (proof[0].line for proof in proofs)

    # A commit writes its pages, flushes, writes one root and flushes again, before
    # the volume's owner does anything else. Wherever its blocks are, the last write
    # before a disk proof or the end is therefore a root with a fence on either side.
    committed = [write for write in writes if write not in pending]
    stages = [between(committed, FILES, *bounds) for bounds in ((0, first), (first, second), (second, sys.maxsize))]
    for stage in stages:
        if not stage:
            continue
        if len(stage) < 2:
            raise ValueError(f'desktop {mode}: lone CowFs write at trace line {stage[0].line}')
        root = stage[-1].line
        flush_windows += [(stage[-2].line, root), (root, following(root))]

    # The first boot loads its registry from exactly one place.
    bank_reads = [read for read in reads if read.area == SECTOR_BANKS]
    if run.prior is None or run.migrated:
        missing = restored_sectors(start, run) - touched(read for read in bank_reads if read.line < first)
        if missing:
            raise ValueError(f'desktop {mode}: missing sector bank read at LBA {min(missing)} before the disk proof')
        if any(read.line > first for read in bank_reads):
            raise ValueError(f'desktop {mode}: read the sector banks again after the first boot loaded them')
    else:
        if bank_reads:
            raise ValueError(f'desktop {mode}: read the sector banks despite committed bank files')
        require_blocks('load of', between(reads, FILES, 0, first), run.prior)

    require_blocks('save of', stages[1], run.saved[0])
    # Only reads after the last commit can be the second boot's own load.
    require_blocks('reload of', between(reads, FILES, stages[1][-1].line, second), run.saved[0])
    if run.saved[1] is not None:
        require_blocks('save of', stages[2], run.saved[1])


def verify_trace(path, runs, cut=None):
    """The controller trace, not guest output, witnesses proof and CowFs I/O.

    cut is the desktop whose last flush was still held when QEMU was killed.
    """
    flushes = []
    operations = defaultdict(list)
    with path.open(encoding='ascii', errors='replace') as trace:
        for operation in read_trace(trace):
            if operation.kind == 'flush':
                flushes.append(operation.line)
            else:
                operations[operation.mode].append(operation)

    pending = set()
    if cut is not None:
        if len(flushes) < 2:
            raise ValueError('interrupted trace has no held flush')
        held = flushes.pop()  # It never completed, so it fences nothing.
        pending = {operation for items in operations.values() for operation in items
                   if operation.kind == 'write' and operation.line > flushes[-1]}
        if not pending:
            raise ValueError('no CowFs write was pending at the interrupted flush')
        for write in pending:
            if write.mode != cut or write.area != FILES or write.line > held:
                raise ValueError(f'unexpected NVMe write at trace line {write.line} around the interrupted flush')

    flush_windows = []
    for _, start, _, mode in VOLUMES:
        verify_volume_trace(start, mode, runs[mode], operations[mode], pending, flush_windows)
    # Flushes are namespace-wide. Match distinct events to each required fence,
    # even when the two desktops' command streams interleave.
    for start, end in sorted(flush_windows, key=lambda window: window[1]):
        i = bisect_right(flushes, start)
        if i == len(flushes) or flushes[i] >= end:
            raise ValueError(f'missing NVMe flush between trace lines {start} and {end}')
        del flushes[i]


# ---------------------------------------------------------------------------
# Checks during a run, with the work directory as the current one
# ---------------------------------------------------------------------------

def trace_mark():
    """The end of the last complete record in the live trace."""
    return Path(TRACE).read_bytes().rfind(b'\n') + 1


def trace_since(mark):
    with open(TRACE, 'rb') as trace:
        trace.seek(mark)
        data = trace.read()
    return read_trace(data[:data.rfind(b'\n') + 1].decode('ascii', 'replace').splitlines())


def capture(name):
    """Copy the live image, which must be at rest: CowFs is only read from stopped media."""
    mark = trace_mark()
    copy_image(IMAGE, name)
    if any(operation.kind == 'write' for operation in trace_since(mark)):
        raise ValueError(f'{name}: the disk was written while it was copied')
    return Path(name)


def documents_image(mode):
    return f'nt-disks.documents-{mode}.raw'


def read_documents(image, mode):
    start = next(start for _, start, _, owner in VOLUMES if owner == mode)
    documents = fold_names(list_private(image, start, 'D'), mode)
    if documents is None:
        raise ValueError(f'desktop {mode}: no D: volume')
    return documents


def capture_documents(mode):
    """Keep the media as they are now for check_documents, and return the files on D:."""
    return read_documents(capture(documents_image(mode)), mode)


def pending_writes(i, mark):
    """The writes of desktop i which its next flush covers, or None before that flush.

    The first commit after a mount begins with a flush of its own. With nothing
    written QEMU completes that one without reaching the breakpoint, so skip it.
    """
    mode = VOLUMES[i][3]
    writes = []
    for operation in trace_since(mark):
        if operation.kind == 'flush' and writes:
            return writes
        if operation.kind == 'write':
            if operation.mode != mode or operation.area != FILES:
                raise ValueError(f'desktop {mode}: unexpected write at LBA {operation.lba} before its checkpoint')
            writes.append(operation)
    return None


def changed_sectors(before, after):
    changed = set()
    with open(before, 'rb') as old, open(after, 'rb') as new:
        first = 0
        while True:
            a, b = old.read(CHUNK), new.read(CHUNK)
            if len(a) != len(b):
                raise ValueError(f'{after}: size changed')
            if not a:
                return changed
            if a != b:
                changed.update(first + at // SECTOR for at in range(0, len(a), SECTOR)
                               if a[at:at + SECTOR] != b[at:at + SECTOR])
            first += CHUNK // SECTOR


def check_pending(i, pending, before, image):
    """Only the blocks that desktop i wrote before its held flush may differ, so nothing of its peer."""
    changed = changed_sectors(before, image)
    if not changed or not changed <= touched(pending):
        raise ValueError(f'desktop {VOLUMES[i][3]}: missing or unconfined pending checkpoint')


def check_unpublished(i, generation, before, held):
    """A volume with its first commit held must read exactly as before it."""
    _, start, _, mode = VOLUMES[i]
    listings = list_all([(image, start, path) for image in (before, held) for path in ('Hives', 'D')])
    if listings[:2] != listings[2:]:
        raise ValueError(f'desktop {mode}: files changed before the first flush of its checkpoint')
    legacy = read_sector_banks(held, start, mode)
    banks = read_bank_files(listings[2], mode, legacy)
    newest = max(banks or legacy, default=0)
    if newest != generation:
        raise ValueError(f'desktop {mode}: generation {newest} is committed with the checkpoint after '
                         f'{generation} still held')


# ---------------------------------------------------------------------------
# Checks of a stopped run
# ---------------------------------------------------------------------------

def prepare(work, *, recovery=False):
    image = work / IMAGE
    if image.exists():
        check_media(image)
    else:
        create(image)
    immutable = snapshot(image)
    if recovery:
        verify_interrupt(work, image)
    else:
        read_media(image)
    (work / BASELINE).write_text(immutable + '\n', encoding='ascii')
    copy_image(image, work / BASELINE_IMAGE)
    (work / 'nt-disks.events').write_text('\n'.join(TRACE_EVENTS) + '\n', encoding='ascii')
    # Nothing from an earlier run may pass for evidence of this one.
    for name in (TRACE, *(documents_image(mode) for _, _, _, mode in VOLUMES)):
        (work / name).unlink(missing_ok=True)


def exercised_documents():
    names = set()
    if os.getenv('NT_DOCUMENTS') == '1':
        names |= {'draft.txt', 'notes.txt', 'snapshot.clp'}
    if os.getenv('NT_PUZZLES') == '1':
        names.add('puzzle')
    return names


def check_documents(work, volumes):
    """Compare D: with its files after the first restart, before the left Clipboard Viewer deleted one."""
    names = exercised_documents()
    if not names:
        return
    for _, _, _, mode in VOLUMES:
        kept = read_documents(work / documents_image(mode), mode)
        if not names <= kept.keys():
            raise ValueError(f'desktop {mode}: missing saved document(s): {sorted(names - kept.keys())}')
        if mode == VOLUMES[0][3] and 'snapshot.clp' in names:
            del kept['snapshot.clp']
        if volumes[mode].documents != kept:
            raise ValueError(f'desktop {mode}: unexpected D: contents after Clipboard Viewer deletion')


def check_import(mode, prior, old, new):
    """Documents of an older version must now be on D:, unless this run replaced or already had them."""
    if old.hives and IMPORT_FILE in old.hives:
        return
    skipped = exercised_documents() | (old.documents or {}).keys()
    for name, data in prior.documents.items():
        if name not in skipped and new.documents.get(name) != bytes(data):
            raise ValueError(f'desktop {mode}: {name} was not imported from the DEFAULT hive')


def check_bank_tails(mode, old, new):
    # A bank file never shrinks. Past the new images only older bytes may remain.
    for checkpoint in new.banks.values():
        name = BANK_FILES[(checkpoint.generation - 1) % 2]
        before = (old.hives or {}).get(name, b'')
        if new.hives[name][checkpoint.end:] != before[checkpoint.end:]:
            raise ValueError(f'desktop {mode}: {name} changed beyond the images of generation {checkpoint.generation}')


def verify_logs(serial, runs):
    reports = defaultdict(list)
    expected = {}
    for marker, _, volume, mode in VOLUMES:
        run = runs[mode]
        loaded = run.prior.generation if run.prior else 0
        first, last = run.saved
        proof = f'RBT disk proof PASS id={volume:08x} marker={marker}'.encode()
        steps = expected[str(mode).encode()] = []
        if run.migrated:
            steps.append(f'RBT hive migrating generation={loaded} identity={mode}'.encode())
        steps += [
            f'RBT hive loaded generation={loaded} identity={mode}'.encode(),
            proof,
            f'RBT hive saved generation={first.generation} identity={mode}'.encode(),
            f'RBT hive loaded generation={first.generation} identity={mode}'.encode(),
            proof,
        ]
        if last is not None:
            steps.append(f'RBT hive saved generation={last.generation} identity={mode}'.encode())
    for mode, message in re.findall(
            rb'(?m)^\[COMP-LOG\] (\d+): (RBT (?:hive\b|disk proof PASS\b)[^\r\n]*)\r?$', serial):
        disk = re.fullmatch(rb'(RBT disk proof PASS id=)([0-9a-fA-F]{8})( marker=[AB])', message)
        if disk:
            prefix, volume, marker = disk.groups()
            message = prefix + volume.lower() + marker
        reports[mode].append(message)
    if reports != expected:
        raise ValueError(f'unexpected NT disk/hive proof reports: {dict(reports)}; expected {expected}')


def check_baseline(work, immutable):
    """Return the image from before a run, after checking that the run changed only CowFs blocks."""
    if immutable != (work / BASELINE).read_text(encoding='ascii').strip():
        raise ValueError(f'{work}: raw media changed outside the CowFs blocks '
                         '(GPT, FAT16, proof, sector banks or trailer)')
    baseline = work / BASELINE_IMAGE
    if snapshot(baseline) != immutable:
        raise ValueError(f'{baseline}: does not match its recorded digest')
    return baseline


def verify_interrupt(work, image):
    # This path is only for a fresh pair whose first checkpoint survived a
    # power cut during the left's second one. Never admit torn normal media.
    cut = work / 'interrupt'
    fresh = read_media(check_baseline(cut, snapshot(image)))
    if any(volume.legacy or volume.hives is not None for volume in fresh.values()):
        raise ValueError('interruption requires fresh media')
    volumes = read_media(image)
    runs = {}
    for mode, volume in volumes.items():
        if sorted(volume.banks) != [1]:
            raise ValueError(f'desktop {mode}: committed generations {sorted(volume.banks)} after the interruption, '
                             'expected only generation 1')
        check_bank_tails(mode, fresh[mode], volume)
        runs[mode] = Run(None, False, (volume.banks[1], None))
    check_documents(cut, volumes)
    verify_trace(cut / TRACE, runs, cut=VOLUMES[0][3])
    verify_logs((cut / 'serial.log').read_bytes(), runs)
    return volumes


def verify(work, *, recovery=False):
    image = work / IMAGE
    check_media(image)
    baseline = check_baseline(work, snapshot(image))
    before = verify_interrupt(work, baseline) if recovery else read_media(baseline)
    after = read_media(image, check_regedit=os.getenv('NT_REGEDIT') == '1')
    runs = {}
    for _, _, _, mode in VOLUMES:
        old, new = before[mode], after[mode]
        prior, migrated = old.loaded()
        generation = prior.generation if prior else 0
        expected = [generation + 1, generation + 2]
        if sorted(new.banks) != expected:
            raise ValueError(f'desktop {mode}: saved generations {sorted(new.banks)}, expected {expected}')
        check_bank_tails(mode, old, new)
        if migrated:
            check_import(mode, prior, old, new)
        runs[mode] = Run(prior, migrated, tuple(new.banks[saved] for saved in expected))
    check_documents(work, after)

    verify_trace(work / TRACE, runs)
    verify_logs((work / 'serial.log').read_bytes(), runs)
    if recovery:
        print('PASS: the left checkpoint with its first flush held at the power cut remained unpublished; '
              'both desktops cold-loaded their own committed generation 1')
    spans = ', '.join(f'{mode}: {run.prior.generation if run.prior else 0}'
                      f'{" (sector bank)" if run.migrated else ""}->{run.saved[-1].generation}'
                      for mode, run in runs.items())
    print(f'PASS: both desktops proved their own NT disk and saved two Cmlib checkpoints ({spans}); '
          'NVMe witnessed the restores and confined writes to the proof sectors and CowFs blocks; '
          'proof sectors restored and all other media bytes, including the sector banks, unchanged')


def main():
    if len(sys.argv) < 3:
        sys.exit(f'usage: {sys.argv[0]} prepare|verify|verify-recovery WORKDIR | run WORKDIR SECONDS QEMU [ARGS...]')
    action, directory, *args = sys.argv[1:]
    work = Path(directory).resolve()
    if action in ('prepare', 'run'):
        work.mkdir(parents=True, exist_ok=True)
    with (work / '.nt-disks.lock').open('a') as lock:
        fcntl.flock(lock, fcntl.LOCK_EX | fcntl.LOCK_NB)
        if action == 'prepare' and not args:
            prepare(work)
        elif action in ('verify', 'verify-recovery') and not args:
            verify(work, recovery=action == 'verify-recovery')
        elif action == 'run' and len(args) >= 2:
            sys.path.insert(0, str(Path(__file__).resolve().parent))
            from engine_windows import run_windows
            recovery = os.getenv('NT_RECOVERY') == '1'
            if recovery and (work / IMAGE).exists():
                raise ValueError('NT_RECOVERY needs a fresh work directory')
            prepare(work)
            if recovery:
                cut = work / 'interrupt'
                cut.mkdir()
                sys.argv = [sys.argv[0], str(cut), *args]
                for name in (BASELINE, BASELINE_IMAGE, 'nt-disks.events'):
                    (work / name).rename(cut / name)
                # Same disk, firmware and ESP on both boots. Keep the first
                # boot's trace separate and no alias to the recovered media.
                shared = (IMAGE, 'esp', 'vars.fd')
                for name in shared:
                    (cut / name).symlink_to(work / name)
                try:
                    run_windows('interrupt')
                finally:
                    for name in shared:
                        (cut / name).unlink()
                prepare(work, recovery=True)
            sys.argv = [sys.argv[0], str(work), *args]
            run_windows('recover' if recovery else None)
            verify(work, recovery=recovery)
        else:
            raise ValueError('expected prepare|verify|verify-recovery WORKDIR or run WORKDIR SECONDS QEMU [ARGS...]')


if __name__ == '__main__':
    try:
        main()
    except subprocess.CalledProcessError as error:
        sys.exit(f'NT disks: {error}\n{error.stdout}{error.stderr}')
    except (OSError, ValueError) as error:
        sys.exit(f'NT disks: {error}')
