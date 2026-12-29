#!/usr/bin/env python3
"""Extract a JFS2 file: jfs_extract.py IMG PARTNAME FILENAME OUT."""
from pathlib import Path
import struct
import sys

sys.path.insert(0, str(Path(__file__).resolve().parents[2] / 'scripts/storage'))
from jfs2 import SECTOR, Volume, require, u32, u64


def extract(image, partition, filename, output):
    with open(image, 'rb') as disk:
        disk.seek(SECTOR)
        hdr = disk.read(92)
        require(hdr[:8] == b'EFI PART', 'no GPT')
        elba, count, size = struct.unpack_from('<QII', hdr, 72)
        disk.seek(elba * SECTOR)
        for _ in range(count):
            entry = disk.read(size)
            if entry[56:128].decode('utf-16-le').rstrip('\0') == partition:
                base = u64(entry, 32) * SECTOR
                break
        else:
            raise ValueError(f'partition {partition} not found')
        volume = Volume(disk, base)
        if volume.count:
            volume = Volume(disk, base, volume.redo())
        owners = {1}

        def claim(obj):
            require(obj not in owners, f'aliased object {obj}')
            owners.add(obj)

        obj = 1
        for part in filename.strip('/').split('/'):
            node = volume.directory(obj, claim)[part.encode()]
            obj = u64(node, 8)
        require(u32(node, 4) == 1, 'not a file')
        with open(output, 'wb') as dest:
            for offset, data in volume.contents(node, claim):
                dest.seek(offset)
                dest.write(data)
            dest.truncate(u64(node, 16))
        print(f'extracted {filename} ino={obj} {u64(node, 16)} bytes')


if __name__ == '__main__':
    extract(*sys.argv[1:])
