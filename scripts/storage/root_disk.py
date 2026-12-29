#!/usr/bin/env python3
"""Provision a NEW GPT JFS2 disk from a directory of regular files."""
import argparse
from pathlib import Path
import subprocess
import sys

sys.path.insert(0, str(Path(__file__).resolve().parent))
from jfs2 import Builder, Geometry, SECTOR, valid_name

PARTITION_MIB = 16
BASE = 1 << 20


def provision(image, directory, mib=PARTITION_MIB):
    if mib < 1:
        raise ValueError('partition must be at least 1 MiB')
    geometry = Geometry((mib << 20) // SECTOR)
    builder = Builder(geometry)
    for file in sorted(directory.iterdir()):
        if file.is_symlink() or not file.is_file():
            raise ValueError(f'expected a regular file: {file}')
        name = file.name.encode()
        if not valid_name(name):
            raise ValueError(f'expected a name of at most 255 bytes: {file}')
        if file.stat().st_size > (geometry.total - geometry.pool) * SECTOR:
            raise ValueError(f'file exceeds partition capacity: {file}')
        builder.add(name, file.read_bytes())
    # Never reset an existing environment, even if the caller passes a device.
    with image.open('xb') as disk:
        subprocess.run([sys.executable, str(Path(__file__).with_name('gptmake.py')),
                        str(image), str(mib + 2), str(SECTOR), f'FSCROOT-JFS:linux:1:{mib}'], check=True)
        builder.write(disk, BASE)


if __name__ == '__main__':
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument('image', type=Path)
    parser.add_argument('directory', type=Path)
    parser.add_argument('--mib', type=int, default=PARTITION_MIB, help='JFS partition size in MiB')
    args = parser.parse_args()
    try:
        provision(args.image, args.directory, args.mib)
    except (OSError, ValueError, subprocess.CalledProcessError) as error:
        parser.error(str(error))
