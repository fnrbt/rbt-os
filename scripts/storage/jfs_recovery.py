#!/usr/bin/env python3
"""Seed and inspect JFS2 recovery, interrupted checkpoint and exhaustion fixtures."""
from pathlib import Path
import struct
import sys

sys.path.insert(0, str(Path(__file__).resolve().parent))
from jfs2 import (ATTR, Builder, Geometry, SECTOR, Volume, descriptor, log_header,
                  require, seal, u64)

XATTR_KEY = b'user.recovery'
BEFORE = b'old home value'
AFTER = b'committed before checkpoint'


def partition_bounds(image):
    with open(image + '.parts/layout', encoding='utf-8') as f:
        for line in f:
            if line.startswith('FSCTEST-JFS='):
                offset, size = line.split('=', 1)[1].split(':')
                return int(offset), int(size)
    raise ValueError('FSCTEST-JFS partition missing')


def attribute(value):
    header = struct.pack('<IIBB', ATTR, 1, len(XATTR_KEY), len(value))
    return (header + XATTR_KEY + value).ljust(SECTOR, b'\0')


def seed(disk, base, geo, scenario):
    def put(sector, data):
        disk.seek(base + sector * SECTOR)
        disk.write(data)

    builder = Builder(geo)
    # Pre-create the file so the injected allocation-map failure interrupts
    # the first 1000-byte write, not a directory operation.
    if scenario == 'interrupted':
        builder.add(b'nvme.dat', b'')
        Path('fault.conf').write_text('[inject-error]\nevent = "write_aio"\niotype = "write"\n'
                                      f'sector = "{base // SECTOR + geo.map_start}"\nerrno = "5"\nonce = "on"\n')
    if scenario in ('invalid', 'recovery'):
        obj = builder.new(attribute(BEFORE))
        struct.pack_into('<Q', builder.root, 80, obj)
    # First allocation needs one inode and four hash levels. The first six
    # writes then need one radix node and twelve data blocks. A seventh write
    # needs two more blocks; one fits, and must be rolled back on failure.
    free = {'full': 5, 'nearfull': 19}.get(scenario)
    builder.write(disk, base, mounts=3, free=free)
    if scenario in ('invalid', 'recovery'):
        target = geo.physical(obj)
        data = seal(target, attribute(AFTER))
        put(2, descriptor(0, 350, target, data))
        put(3, data)
        # Even an intact second descriptor cannot authorize writing into the
        # journal. No prefix may be applied if included in the published count.
        put(4, descriptor(1, 350, 1, bytes(SECTOR)))
        put(5, bytes(SECTOR))
        put(1, log_header(350, 2 if scenario == 'invalid' else 1))


def verify(disk, base, geo, scenario):
    volume = Volume(disk, base)
    mounts = {'mkfs': 1, 'restart': 5}.get(scenario, 4)
    require(volume.mounts == mounts and volume.geo == geo, 'wrong mount count or geometry')
    expected = {'full': 1, 'nearfull': 7, 'mkfs': 41, 'recovery': 392, 'restart': 41, 'interrupted': 0}
    require(volume.seq == expected[scenario], f'wrong committed sequence: {volume.seq}')
    if scenario == 'interrupted':
        changes = volume.redo()
        require(geo.map_start in changes, 'missing interrupted allocation map')
        for lba, raw in changes.items():
            require((volume.read(lba) == raw) == (lba != geo.map_start), f'unexpected checkpoint at {lba}')
        volume = Volume(disk, base, changes)
    else:
        require(volume.count == 0, 'journal not clean')
    reserved = geo.total - geo.pool - {'full': 5, 'nearfull': 19}[scenario] if scenario in ('full', 'nearfull') else 0
    length = {'full': 0, 'nearfull': 6000, 'interrupted': 1000}.get(scenario, 40000)
    want = bytes((i * 31 + 7 * 17 + (i >> 11)) & 255 for i in range(length))
    require(volume.snapshot(reserved) == {'nvme.dat': want}, 'wrong data after VFS workload')
    if scenario == 'recovery':
        obj = u64(volume.meta(1), 80)
        require(volume.meta(obj) == seal(geo.physical(obj), attribute(AFTER)), 'published attribute not replayed')
    if scenario == 'nearfull':
        require(volume.read(geo.total - 1) == bytes(SECTOR), 'uncommitted allocation modified the final sector')
    if reserved:
        disk.seek(base + (geo.pool + 1) * SECTOR)
        remaining = (reserved - 1) * SECTOR
        while remaining:
            n = min(remaining, 1 << 20)
            require(disk.read(n) == bytes(n), 'write into reserved space')
            remaining -= n


def run(action, image, scenario):
    base, size = partition_bounds(image)
    with open(image, 'r+b' if action == 'seed' else 'rb') as disk:
        (seed if action == 'seed' else verify)(disk, base, Geometry(size // SECTOR), scenario)


if __name__ == '__main__':
    scenarios = {'seed': ('recovery', 'full', 'nearfull', 'invalid', 'interrupted'),
                 'verify': ('recovery', 'full', 'nearfull', 'mkfs', 'interrupted', 'restart')}
    if len(sys.argv) != 4 or sys.argv[3] not in scenarios.get(sys.argv[1], ()):
        raise SystemExit(f'usage: jfs_recovery.py ACTION IMAGE SCENARIO; supported: {scenarios}')
    try:
        run(*sys.argv[1:])
    except ValueError as exc:
        raise SystemExit(str(exc)) from exc
