#!/usr/bin/env python3
"""Provision a NEW GPT JFS2 disk from a directory of regular files."""
import argparse
import os
from pathlib import Path
import stat
import subprocess
import sys

sys.path.insert(0, str(Path(__file__).resolve().parent))
from jfs2 import (Builder, DOCUMENTS, DOCUMENT_BYTES, DOCUMENT_DEPTH, DOCUMENT_ENTRIES, GRANTED, GRANTS,
                  Geometry, POWERBOX, SECTOR, TREE_MARKER, require, valid_name, valid_scope_name)

PARTITION_MIB = 16
BASE = 1 << 20


def add_documents(builder, source, seed):
    """Copy the directory `source` to Documents, rejecting anything it cannot hold.

    Everything is opened relative to its parent without following links, so a
    concurrent rename cannot redirect the copy outside `source`."""
    flags = os.O_RDONLY | os.O_NOFOLLOW | os.O_NONBLOCK | os.O_CLOEXEC
    seed_info = os.stat(seed)
    entries = size = 0

    def copy(fd, parent, depth):
        nonlocal entries, size
        # Also catches a source that is an ancestor of the seed.
        require(not os.path.samestat(os.fstat(fd), seed_info), 'documents must not include the seed directory')
        names = []
        with os.scandir(fd) as scan:
            for entry in scan:
                entries += 1
                require(entries <= DOCUMENT_ENTRIES, f'documents exceed {DOCUMENT_ENTRIES} entries')
                names.append(os.fsencode(entry.name))
        for name in sorted(names):
            require(valid_scope_name(name), f'invalid document name: {name!r}')
            require(depth < DOCUMENT_DEPTH, f'documents exceed depth {DOCUMENT_DEPTH}: {name!r}')
            info = os.stat(name, dir_fd=fd, follow_symlinks=False)
            is_dir = stat.S_ISDIR(info.st_mode)
            require(is_dir or stat.S_ISREG(info.st_mode), f'expected a regular file or directory: {name!r}')
            child = os.open(name, flags, dir_fd=fd)
            try:
                opened = os.fstat(child)
                require(os.path.samestat(info, opened) and stat.S_IFMT(info.st_mode) == stat.S_IFMT(opened.st_mode),
                        f'document replaced while reading: {name!r}')
                if is_dir:
                    copy(child, builder.mkdir(name, parent), depth + 1)
                else:
                    with os.fdopen(child, 'rb', closefd=False) as file:
                        data = file.read(DOCUMENT_BYTES - size + 1)
                    size += len(data)
                    require(size <= DOCUMENT_BYTES, f'documents exceed {DOCUMENT_BYTES} bytes')
                    require(len(data) == opened.st_size, f'document changed while reading: {name!r}')
                    builder.add(name, data, parent)
            finally:
                os.close(child)

    require(not source.is_symlink() and source.is_dir(), f'expected a directory: {source}')
    root = os.open(source, flags | os.O_DIRECTORY)
    try:
        copy(root, builder.mkdir(DOCUMENTS), 1)
    finally:
        os.close(root)


def provision(image, directory, mib=PARTITION_MIB, *, powerbox_documents=None):
    """Create `image` from the flat seed `directory`.

    powerbox_documents names a separate directory to copy to Documents, and opts
    the root in to serving it. The seed must already grant the document."""
    if mib < 1:
        raise ValueError('partition must be at least 1 MiB')
    geometry = Geometry((mib << 20) // SECTOR)
    builder = Builder(geometry)
    # The marker is never taken from a seed: only the explicit option adds it.
    reserved = {TREE_MARKER} if powerbox_documents is None else {TREE_MARKER, POWERBOX, DOCUMENTS}
    grants = None
    for file in sorted(directory.iterdir()):
        if file.is_symlink() or not file.is_file():
            raise ValueError(f'expected a regular file: {file}')
        name = file.name.encode()
        if not valid_name(name):
            raise ValueError(f'expected a name of at most 255 bytes: {file}')
        if name in reserved:
            raise ValueError(f'reserved seed name: {file}')
        if file.stat().st_size > (geometry.total - geometry.pool) * SECTOR:
            raise ValueError(f'file exceeds partition capacity: {file}')
        data = file.read_bytes()
        if name == GRANTS:
            grants = data
        builder.add(name, data)
    if powerbox_documents is not None:
        if grants != GRANTED:
            raise ValueError('powerbox documents need a seed file "grants" of exactly the bytes 1, 1')
        builder.add(TREE_MARKER, GRANTED)
        builder.add(POWERBOX, GRANTED)
        add_documents(builder, Path(powerbox_documents), directory)
    # Never reset an existing environment, even if the caller passes a device.
    with image.open('xb') as disk:
        subprocess.run([sys.executable, str(Path(__file__).with_name('gptmake.py')),
                        str(image), str(mib + 2), str(SECTOR), f'FSCROOT-JFS:linux:1:{mib}'], check=True)
        builder.write(disk, BASE)


def documents_argument(text):
    # Path('') is the current directory, so an unset shell variable would copy it.
    if not text:
        raise argparse.ArgumentTypeError('expected a directory')
    return Path(text)


if __name__ == '__main__':
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument('image', type=Path)
    parser.add_argument('directory', type=Path)
    parser.add_argument('--mib', type=int, default=PARTITION_MIB, help='JFS partition size in MiB')
    parser.add_argument('--powerbox-documents', type=documents_argument, metavar='DIRECTORY',
                        help='copy DIRECTORY to Documents and let the powerbox serve it (default: neither)')
    args = parser.parse_args()
    try:
        provision(args.image, args.directory, args.mib, powerbox_documents=args.powerbox_documents)
    except (OSError, ValueError, subprocess.CalledProcessError) as error:
        parser.error(str(error))
