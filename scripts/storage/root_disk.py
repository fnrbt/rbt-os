#!/usr/bin/env python3
"""Provision a NEW GPT disk for -fw_cfg name=opt/fsc/root-env,string=1.

Usage: python3 scripts/storage/root_disk.py NEW_IMAGE SEED_DIR
Attach as a writable, 512-byte-sector NVMe or AHCI disk. Reuse the image
unchanged on subsequent boots. SEED_DIR contains only flat regular files.
"""
import argparse
from pathlib import Path
import struct
import subprocess
import sys

SECTOR = 512
JFS_MAGIC, LOG_MAGIC = 0x4A465331, 0x4A4C4F47
JOURNAL_SECTORS, DATA_START = 1024, 2060
PARTITION_MIB = 16
BASE = 1 << 20
SECTORS = (PARTITION_MIB << 20) // SECTOR
DATA_SECTORS = SECTORS - DATA_START
INODE_BITMAP, BLOCK_BITMAP, INODE_TABLE = 1026, 1027, 1036
DIRECT = 12
INDIRECT = SECTOR // 4
MAX_FILE = (DIRECT + INDIRECT + INDIRECT * INDIRECT) * SECTOR


def words(*values):
    return struct.pack(f'<{len(values)}I', *values)


def mark(bitmap, n):
    bitmap[n // 8] |= 1 << (n % 8)


def seed(disk, files):
    def put(sector, data, offset=0):
        disk.seek(BASE + sector * SECTOR + offset)
        disk.write(data)

    imap = bytearray(SECTOR)
    bmap = bytearray(9 * SECTOR)
    mark(imap, 0)
    allocated = 0

    def allocate(data):
        nonlocal allocated
        block = allocated
        if block >= DATA_SECTORS:
            raise ValueError('seed files exceed partition capacity')
        allocated += 1
        mark(bmap, block)
        put(DATA_START + block, data)
        return block

    def inode(ino, kind, data):
        mark(imap, ino)
        blocks = [allocate(data[i:i + SECTOR]) for i in range(0, len(data), SECTOR)]
        raw = bytearray(128)
        struct.pack_into('<HHIII', raw, 0, kind, 0, 1, len(data) if kind == 1 else 0, len(blocks))
        refs = blocks[:DIRECT]
        if len(blocks) > DIRECT:
            refs.append(allocate(words(*blocks[DIRECT:DIRECT + INDIRECT])))
        if len(blocks) > DIRECT + INDIRECT:
            leaves = [allocate(words(*blocks[i:i + INDIRECT]))
                      for i in range(DIRECT + INDIRECT, len(blocks), INDIRECT)]
            refs.append(allocate(words(*leaves)))
        raw[32:32 + 4 * len(refs)] = words(*refs)
        put(INODE_TABLE + ino // 4, raw, (ino % 4) * 128)

    entries = [(1, 2, b'.'), (1, 2, b'..')]
    for ino, file in enumerate(files, 2):
        entries.append((ino, 1, file.name.encode('ascii')))
    # Block 0 is special in JFS: only the root directory can address it.
    inode(1, 2, b''.join(struct.pack('<IHH56s', i, t, len(n), n) for i, t, n in entries))
    for ino, file in enumerate(files, 2):
        with file.open('rb') as source:
            data = source.read(MAX_FILE + 1)
        if len(data) > MAX_FILE:
            raise ValueError(f'file exceeds {MAX_FILE} bytes: {file}')
        inode(ino, 1, data)
    put(INODE_BITMAP, imap)
    put(BLOCK_BITMAP, bmap)
    put(1, words(LOG_MAGIC, 0, 0, 0, 0))
    put(0, words(JFS_MAGIC, 1, SECTORS, INODE_BITMAP, BLOCK_BITMAP, 9, INODE_TABLE, 1024,
                 DATA_START, DATA_SECTORS, 2, JOURNAL_SECTORS, 4096, 4096 - len(entries),
                 DATA_SECTORS - allocated, 1, SECTOR, 0, 0))


def provision(image, directory):
    files = sorted(directory.iterdir())
    if len(files) + 2 > (DIRECT + INDIRECT) * 8:
        raise ValueError('too many directory entries for direct and single-indirect blocks')
    def blocks(size):
        count = (size + SECTOR - 1) // SECTOR
        extra = max(0, count - DIRECT - INDIRECT)
        return count + (count > DIRECT) + (extra > 0) + (extra + INDIRECT - 1) // INDIRECT

    used = blocks((len(files) + 2) * 64)
    for file in files:
        if file.is_symlink() or not file.is_file():
            raise ValueError(f'expected a regular file: {file}')
        if len(file.name) > 56 or not file.name.isascii() or not file.name.isprintable():
            raise ValueError(f'expected a printable ASCII name of at most 56 bytes: {file}')
        size = file.stat().st_size
        if size > MAX_FILE:
            raise ValueError(f'file exceeds {MAX_FILE} bytes: {file}')
        used += blocks(size)
    if used > DATA_SECTORS:
        raise ValueError('seed files exceed partition capacity')
    # Exclusive creation is intentional: provisioning must never reset an
    # existing environment or touch a device passed as the output path.
    with image.open('xb') as disk:
        subprocess.run([sys.executable, str(Path(__file__).with_name('gptmake.py')),
                        str(image), str(PARTITION_MIB + 2), str(SECTOR),
                        f'FSCROOT-JFS:linux:1:{PARTITION_MIB}'], check=True)
        seed(disk, files)


if __name__ == '__main__':
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument('image', type=Path)
    parser.add_argument('directory', type=Path)
    args = parser.parse_args()
    try:
        provision(args.image, args.directory)
    except (OSError, ValueError, subprocess.CalledProcessError) as error:
        parser.error(str(error))
