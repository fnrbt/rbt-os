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


SECTOR = 512
FAT_SECTORS = 32768
HIVE_OFFSET = FAT_SECTORS + 1
HIVE_SECTORS = 1024
BANK_SECTORS = HIVE_SECTORS // 2
SLOT_SECTORS = 128
SLOTS = (('SYSTEM', 1), ('SOFTWARE', 129), ('DEFAULT', 257))
HIVE_BYTES = HIVE_SECTORS * SECTOR
HBLOCK = 4096
PART_SECTORS = HIVE_OFFSET + HIVE_SECTORS
LINUX_DATA = '0FC63DAF-8483-4772-8E79-3D69D8477DE4'
# Marker, GPT start, FAT volume ID, and the desktop mode that owns the grant.
VOLUMES = (('A', 2048, 0x4E54000A, 10), ('B', 36864, 0x4E54000B, 11))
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


def create(image):
    # Publish only fully formatted media, and never replace a prior backing file.
    with TemporaryDirectory(prefix='.nt-disks-', dir=image.parent) as temporary:
        candidate = Path(temporary) / IMAGE
        with candidate.open('wb') as disk:
            disk.truncate(35 * 1024 * 1024)
        gpt = []
        for idx, (marker, start, _, _) in enumerate(VOLUMES, 1):
            gpt += ['-n', f'{idx}:{start}:{start + PART_SECTORS - 1}',
                    '-t', f'{idx}:8300', '-c', f'{idx}:{gpt_name(marker)}']
        tool('sgdisk', '-o', *gpt, candidate)
        for marker, start, serial, _ in VOLUMES:
            # mkfs.fat's size argument is in KiB; the proof and hive sectors are outside FAT.
            tool('mkfs.fat', '-F', '16', '-S', str(SECTOR), '-s', '4', '-h', '0',
                 '-i', f'{serial:08x}', '-n', f'NT-{marker}', '--offset', str(start),
                 candidate, str(FAT_SECTORS * SECTOR // 1024))
        with candidate.open('r+b') as disk:
            for marker, start, _, _ in VOLUMES:
                disk.seek((start + FAT_SECTORS) * SECTOR)
                disk.write(proof_sector(marker))
        check_media(candidate)
        os.link(candidate, image)


def check_media(image):
    table = json.loads(tool('sfdisk', '--json', image))['partitiontable']
    entries = [(p['name'], p['start'], p['size'], p['type']) for p in table['partitions']]
    expected = [(gpt_name(marker), start, PART_SECTORS, LINUX_DATA)
                for marker, start, _, _ in VOLUMES]
    if table['label'] != 'gpt' or table['sectorsize'] != SECTOR or entries != expected:
        raise ValueError(f'{image}: incorrect FSCVM GPT layout: {entries}')
    with image.open('rb') as disk:
        for marker, start, serial, _ in VOLUMES:
            disk.seek(start * SECTOR)
            boot = disk.read(SECTOR)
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


def snapshot(image):
    # Keep only the small hive grants; hash all other bytes (including restored proof sectors).
    immutable = hashlib.sha256()
    grants = []
    with image.open('rb') as disk:
        for _, start, _, _ in VOLUMES:
            remaining = (start + HIVE_OFFSET) * SECTOR - disk.tell()
            while remaining:
                data = disk.read(min(remaining, 1024 * 1024))
                if not data:
                    raise ValueError(f'{image}: truncated before the hive grant')
                immutable.update(data)
                remaining -= len(data)
            grant = disk.read(HIVE_BYTES)
            if len(grant) != HIVE_BYTES:
                raise ValueError(f'{image}: truncated hive grant')
            grants.append(grant)
        for data in iter(lambda: disk.read(1024 * 1024), b''):
            immutable.update(data)
    return immutable.hexdigest(), grants


@dataclass(frozen=True)
class Checkpoint:
    generation: int
    manifest: int
    images: tuple[range, ...]
    documents: dict[str, memoryview] | None

    def regions(self):
        return (range(self.manifest, self.manifest + 1), *self.images)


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
            # A reused disk can still carry a pre-D: older bank. The
            # caller requires the expected values in the tested generation.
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


def verify_hive(image, identity, generation, name, *, pending=False, documents=None):
    signature, seq1, seq2 = struct.unpack_from('<4sII', image)
    major, minor, typ, fmt, root, length, cluster = struct.unpack_from('<7I', image, 20)
    checksum = 0
    for word in struct.unpack_from('<127I', image):
        checksum ^= word
    checksum = {0: 1, 0xffffffff: 0xfffffffe}.get(checksum, checksum)
    if (signature != b'regf' or seq1 != seq2 + int(pending) or seq1 < 2 or not 3 <= minor <= 5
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
            if size < 0 and (name == 'SYSTEM' or documents is not None or pos - HBLOCK == root):
                cells[pos - HBLOCK] = image[pos + 4:pos + length]
            pos += length
        start = end
    if cells[root][:2] != b'nk':
        raise ValueError('invalid Cmlib hive root cell')
    if name == 'SYSTEM':
        verify_probe(cells, root, identity, generation)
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


def active_hives():
    with open(IMAGE, 'rb') as disk:
        return [os.pread(disk.fileno(), HIVE_BYTES, (start + HIVE_OFFSET) * SECTOR)
                for _, start, _, _ in VOLUMES]


def check_pending(i, generation, before, after):
    # No bytes except the inactive SYSTEM image may change. Validate the
    # actual dirty header and BootCount, not just a pause on any NVMe flush.
    _, start, _, mode = VOLUMES[i]
    bank = (generation - 1) % 2 * BANK_SECTORS
    first = (bank + SLOTS[0][1]) * SECTOR
    size = HBLOCK + struct.unpack_from('<I', after[i], first + 40)[0]
    if size > SLOT_SECTORS * SECTOR:
        raise ValueError('oversized pending SYSTEM hive')
    end = first + size
    old, new = memoryview(before[i]), memoryview(after[i])
    if (after[1-i] != before[1-i] or old[:first] != new[:first] or old[end:] != new[end:]
            or old[first:end] == new[first:end]):
        raise ValueError(f'desktop {mode}: missing or unconfined pending checkpoint')
    verify_hive(new[first:end], mode, generation, 'SYSTEM', pending=True)
    lba = start + HIVE_OFFSET + first // SECTOR
    return range(lba, lba + size // SECTOR)


def checkpoints(grant, start, mode, *, read_documents=False):
    banks = {}
    view = memoryview(grant)
    for i in range(2):
        bank = i * BANK_SECTORS
        manifest = bytes(view[bank * SECTOR:(bank + 1) * SECTOR])
        if manifest == bytes(SECTOR):
            if any(view[bank * SECTOR:(bank + BANK_SECTORS) * SECTOR]):
                raise ValueError(f'desktop {mode}: nonblank hive data without a manifest in bank {i}')
            continue
        magic, generation, identity, *fields, crc = struct.unpack_from('<8s9I', manifest)
        if (magic != b'RBTHIVE1' or identity != mode or not generation
                or (generation - 1) % 2 != i or any(manifest[44:])
                or zlib.crc32(manifest[:40] + bytes(SECTOR - 40)) != crc):
            raise ValueError(f'desktop {mode}: invalid hive manifest in bank {i}')
        images = []
        documents = {} if read_documents else None
        for j, (name, slot) in enumerate(SLOTS):
            size, crc = fields[2 * j:2 * j + 2]
            lba = bank + slot
            if not 2 * HBLOCK <= size <= SLOT_SECTORS * SECTOR or size % HBLOCK:
                raise ValueError(f'desktop {mode}: invalid {name} image length in generation {generation}')
            image = view[lba * SECTOR:lba * SECTOR + size]
            try:
                if zlib.crc32(image) != crc:
                    raise ValueError('image CRC mismatch')
                verify_hive(image, identity, generation, name, documents=documents if name == 'DEFAULT' else None)
            except (ValueError, KeyError, struct.error) as error:
                raise ValueError(f'desktop {mode}: {name} in generation {generation}: {error}') from error
            images.append(range(start + lba, start + lba + size // SECTOR))
        banks[generation] = Checkpoint(generation, start + bank, tuple(images), documents)

    newest = max(banks, default=0)
    if sorted(banks) != list(range(max(1, newest - 1), newest + 1)):
        raise ValueError(f'desktop {mode}: nonconsecutive checkpoint generations {sorted(banks)}')
    return banks


def prepare(work, *, recovery=False):
    image = work / IMAGE
    if image.exists():
        check_media(image)
    else:
        create(image)
    immutable, grants = snapshot(image)
    if recovery:
        verify_interrupt(work, immutable, grants)
    else:
        for (_, start, _, mode), grant in zip(VOLUMES, grants):
            checkpoints(grant, start + HIVE_OFFSET, mode)
    (work / BASELINE).write_text(immutable + '\n', encoding='ascii')
    with (work / BASELINE_HIVES).open('wb') as baseline:
        for grant in grants:
            baseline.write(grant)
    (work / 'nt-disks.events').write_text('\n'.join(TRACE_EVENTS) + '\n', encoding='ascii')
    (work / TRACE).unlink(missing_ok=True)


def verify_unchanged(old, new, start, banks):
    old, new = memoryview(old), memoryview(new)
    pos = 0
    for bank in sorted(banks.values(), key=lambda bank: bank.manifest):
        for region in bank.regions():
            lo, hi = ((lba - start) * SECTOR for lba in (region.start, region.stop))
            if old[pos:lo] != new[pos:lo]:
                raise ValueError(f'hive padding changed between LBAs {start + pos // SECTOR} and {region.start}')
            pos = hi
    if old[pos:] != new[pos:]:
        raise ValueError(f'hive padding changed after LBA {start + pos // SECTOR - 1}')


def verify_volume_trace(proof, prior, saved, reads, writes, flush_windows, end, pending):
    last_write = 0

    def next_read(sector, before):
        times = reads.get(sector, ())
        i = bisect_right(times, last_write)
        if i == len(times) or times[i] >= before:
            raise ValueError(f'missing NVMe read at LBA {sector} before trace line {before}')
        return times[i]

    def write(sector, flushed=False):
        nonlocal last_write
        if not writes:
            raise ValueError(f'missing NVMe write at LBA {sector}')
        line, actual = writes.popleft()
        if actual != sector:
            raise ValueError(f'NVMe trace line {line}: wrote LBA {actual}, expected {sector}')
        if flushed:
            flush_windows.append((last_write, line))
        last_write = line

    def next_write_line():
        return writes[0][0] if writes else end

    for loaded, checkpoint in zip((prior, saved[0]), saved):
        # These reads must precede the disk proof, not be checkpoint readbacks.
        grant = proof + 1
        restore = (range(grant, grant + HIVE_SECTORS),) if loaded is None else loaded.regions()
        boundary = next_write_line()
        first_read = min(next_read(sector, boundary) for region in restore for sector in region)
        for bank in range(2):
            first_read = min(first_read, next_read(grant + bank * BANK_SECTORS, boundary))
        if last_write:
            flush_windows.append((last_write, first_read))

        next_read(proof, boundary)
        write(proof)
        flush_windows.append((last_write, next_read(proof, next_write_line())))
        write(proof)
        flush_windows.append((last_write, next_read(proof, next_write_line())))

        if checkpoint is None:
            # The interrupted boot got as far as the first SYSTEM flush on
            # the left. The right only performed its normal disk proof.
            for sector in pending:
                write(sector)
            break

        for image in checkpoint.images:
            # HvWriteHive writes the incomplete header, all stable bins, then
            # the completed header. Its two flushes enclose the second header.
            header_end = image.start + HBLOCK // SECTOR
            for sector in image:
                write(sector)
            for sector in range(image.start, header_end):
                write(sector, flushed=sector == image.start)
            # Finish this hive before starting the next hive or the manifest.
            flush_windows.append((last_write, next_write_line()))
        write(checkpoint.manifest)

    if saved[-1] is not None or pending:
        flush_windows.append((last_write, end))
    if writes:
        raise ValueError(f'unexpected extra NVMe write at trace line {writes[0][0]}')


def verify_trace(path, runs, pending=()):
    # The controller trace, not guest output, witnesses proof and hive I/O.
    request = re.compile(r"pci_nvme_(read|write) cid \d+ (?:opname '([^']+)' )?"
                         r'nsid (\d+) nlb (\d+) count (\d+) lba 0x([0-9a-fA-F]+)$')
    flush = re.compile(r'pci_nvme_flush_ns nsid 0x0*1$')
    failed = re.compile(r'pci_nvme_err_req_status (?:.* opc 0x0*1|.* nsid 1 .* opc 0x0+)$')
    owners = {lba: mode for _, start, _, mode in VOLUMES
              for lba in range(start + FAT_SECTORS, start + PART_SECTORS)}
    reads = defaultdict(list)
    writes = defaultdict(deque)
    flushes = []
    line = 0
    with path.open(encoding='ascii', errors='replace') as trace:
        for line, record in enumerate(trace, 1):
            record = record.rstrip()
            if failed.search(record) or any(event in record for event in OTHER_MUTATIONS):
                raise ValueError(f'unexpected NVMe media operation: {record}')
            if f'{FLUSH} ' in record:
                if not flush.search(record):
                    raise ValueError(f'unexpected NVMe flush: {record}')
                flushes.append(line)
            if 'pci_nvme_read ' not in record and 'pci_nvme_write ' not in record:
                continue
            match = request.search(record)
            if match is None:
                raise ValueError(f'unrecognized NVMe trace record: {record}')
            op, verb, nsid, nlb, size, lba = match.groups()
            sector = int(lba, 16)
            mode = owners.get(sector)
            single = nsid == '1' and nlb == '1' and size == str(SECTOR)
            if op == 'read':
                if single and mode is not None:
                    reads[sector].append(line)
            else:
                if not single or verb != 'NVME_NVM_CMD_WRITE' or mode is None:
                    raise ValueError(f'unexpected NVMe write: {record}')
                writes[mode].append((line, sector))

    flush_windows = []
    for _, start, _, mode in VOLUMES:
        prior, saved = runs[mode]
        verify_volume_trace(start + FAT_SECTORS, prior, saved, reads, writes[mode],
                            flush_windows, line + 1, pending if mode == 10 else ())
    # Flushes are namespace-wide. Match distinct events to each required fence,
    # even when the two desktops' command streams interleave.
    for start, end in sorted(flush_windows, key=lambda window: window[1]):
        i = bisect_right(flushes, start)
        if i == len(flushes) or flushes[i] >= end:
            raise ValueError(f'missing NVMe flush between trace lines {start} and {end}')
        del flushes[i]


def verify_logs(serial, runs):
    reports = defaultdict(list)
    expected = {}
    for marker, _, volume, mode in VOLUMES:
        prior, saved = runs[mode]
        loaded = prior.generation if prior else 0
        proof = f'RBT disk proof PASS id={volume:08x} marker={marker}'.encode()
        expected[str(mode).encode()] = [
            f'RBT hive loaded generation={loaded} identity={mode}'.encode(),
            proof,
            f'RBT hive saved generation={saved[0].generation} identity={mode}'.encode(),
            f'RBT hive loaded generation={saved[0].generation} identity={mode}'.encode(),
            proof,
        ]
        if saved[1] is not None:
            expected[str(mode).encode()].append(
                f'RBT hive saved generation={saved[1].generation} identity={mode}'.encode())
    for mode, message in re.findall(
            rb'(?m)^\[COMP-LOG\] (\d+): (RBT (?:hive\b|disk proof PASS\b)[^\r\n]*)\r?$', serial):
        disk = re.fullmatch(rb'(RBT disk proof PASS id=)([0-9a-fA-F]{8})( marker=[AB])', message)
        if disk:
            prefix, volume, marker = disk.groups()
            message = prefix + volume.lower() + marker
        reports[mode].append(message)
    if reports != expected:
        raise ValueError(f'unexpected NT disk/hive proof reports: {dict(reports)}; expected {expected}')


def verify_interrupt(work, immutable, grants):
    # This path is only for a fresh pair whose first checkpoint survived a
    # power cut during the left's second one. Never admit torn normal media.
    cut = work / 'interrupt'
    if immutable != (cut / BASELINE).read_text(encoding='ascii').strip():
        raise ValueError('media outside hive grants changed during interruption')
    if (cut / BASELINE_HIVES).read_bytes() != bytes(len(VOLUMES) * HIVE_BYTES):
        raise ValueError('interruption requires fresh media')
    half = BANK_SECTORS * SECTOR
    committed = [bytes(grant[:half]) + bytes(half) for grant in grants]
    pending = check_pending(0, 2, committed, grants)
    runs = {}
    for (_, start, _, mode), grant in zip(VOLUMES, committed):
        start += HIVE_OFFSET
        banks = checkpoints(grant, start, mode)
        if list(banks) != [1]:
            raise ValueError(f'desktop {mode}: lost generation one during interruption')
        verify_unchanged(bytes(HIVE_BYTES), grant, start, banks)
        runs[mode] = None, [banks[1], None]
    verify_trace(cut / TRACE, runs, pending)
    verify_logs((cut / 'serial.log').read_bytes(), runs)
    return committed


def verify(work, *, recovery=False):
    image = work / IMAGE
    check_media(image)
    immutable, grants = snapshot(image)
    if immutable != (work / BASELINE).read_text(encoding='ascii').strip():
        raise ValueError(f'{image}: raw media changed outside the hive grants (including GPT/FAT16/proof)')
    baseline = memoryview((work / BASELINE_HIVES).read_bytes())
    if len(baseline) != len(VOLUMES) * HIVE_BYTES:
        raise ValueError('incorrect hive baseline size')
    old_grants = [baseline[i * HIVE_BYTES:(i + 1) * HIVE_BYTES] for i in range(len(VOLUMES))]
    prior_grants = verify_interrupt(work, immutable, old_grants) if recovery else old_grants
    runs = {}
    for i, ((_, start, _, mode), new) in enumerate(zip(VOLUMES, grants)):
        start += HIVE_OFFSET
        old = old_grants[i]
        before = checkpoints(prior_grants[i], start, mode)
        prior = before[max(before)] if before else None
        generation = prior.generation if prior else 0
        after = checkpoints(new, start, mode, read_documents=os.getenv('NT_DOCUMENTS') == '1')
        expected = [generation + 1, generation + 2]
        if sorted(after) != expected:
            raise ValueError(f'desktop {mode}: saved generations {sorted(after)}, expected {expected}')
        first, last = (after[g].documents for g in expected)
        if first is not None:
            if not {'draft.txt', 'notes.txt', 'snapshot.clp'} <= first.keys():
                raise ValueError(f'desktop {mode}: missing saved document')
            kept = first.keys() - {'snapshot.clp'} if i == 0 else first.keys()
            if last.keys() != kept or any(first[key] != last[key] for key in kept):
                raise ValueError(f'desktop {mode}: unexpected D: contents after Clipboard Viewer deletion')
        verify_unchanged(old, new, start, after)
        runs[mode] = prior, [after[generation] for generation in expected]

    verify_trace(work / TRACE, runs)
    verify_logs((work / 'serial.log').read_bytes(), runs)
    if recovery:
        print('PASS: interrupted left SYSTEM generation 2 remained unpublished; '
              'both desktops cold-loaded their own committed generation 1')
    spans = ', '.join(f'{mode}: {prior.generation if prior else 0}->{saved[-1].generation}'
                      for mode, (prior, saved) in runs.items())
    print(f'PASS: both desktops proved their own NT disk and saved two Cmlib checkpoints ({spans}); '
          'NVMe witnessed the restores and confined writes to the proof and active hive sectors; '
          'proof sectors restored and all other media bytes unchanged')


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
                for name in (BASELINE, BASELINE_HIVES, 'nt-disks.events'):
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
