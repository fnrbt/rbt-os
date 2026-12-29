#!/usr/bin/env python3
"""Stage the verified Linux Mesa probe tree for scripts/waydroid_initrd.sh --mesa-probe.

Usage: python3 -I -B scripts/waydroid_initrd_probe.py PROBE_DIR DEST

PROBE_DIR.sha256, beside PROBE_DIR, is the approved producer's sha256sum output: one line
for every file, relative to PROBE_DIR, with an optional ./ prefix.  PROBE_DIR must hold
exactly those files: the x86_64 executable "probe", and its loader and shared libraries
below lib, lib64, usr/lib or usr/lib64.  Only lib/mesa.json, the optional GLVND vendor
file, may be something other than ELF.  Links are not allowed.

DEST must be an existing empty directory that only the caller can reach.  Each file is
read once, in chunks, and the bytes written are the bytes that were hashed.  DEST is
therefore unverified until this program succeeds: after any failure, the caller must
remove it.  The payload is never executed.
"""
import argparse
import hashlib
import os
from pathlib import Path, PurePosixPath
import re
import stat
import sys

MANIFEST_MAX = 64 << 10
FILES_MAX = 256
TOTAL_MAX = 256 << 20
CHUNK = 1 << 20

# The only file that is data instead of ELF.
DATA_NAME = 'lib/mesa.json'
DATA_MAX = 4096

OPEN_DIRECTORY = os.O_RDONLY | os.O_DIRECTORY | os.O_NOFOLLOW
OPEN_SOURCE = os.O_RDONLY | os.O_NOFOLLOW | os.O_NONBLOCK
OPEN_TARGET = os.O_WRONLY | os.O_CREAT | os.O_EXCL | os.O_NOFOLLOW

# A name cannot start with a dot, which also excludes "." and "..".
NAME = r'[A-Za-z0-9_][A-Za-z0-9+_.-]*'
LINE = re.compile(rf'([0-9a-f]{{64}}) [ *](?:\./)?(probe|(?:usr/)?lib(?:64)?(?:/{NAME})+)')

ET_EXEC, ET_DYN = 2, 3
EM_X86_64 = 62


def check_directory(path):
    if not stat.S_ISDIR(path.lstat().st_mode):
        raise ValueError(f'{path}: not a plain directory')


def check_mode(name, mode):
    if mode & (stat.S_ISUID | stat.S_ISGID):
        raise ValueError(f'{name}: setuid or setgid')


def open_beneath(root, name, flags):
    """Open name below the directory descriptor root, without following any link."""
    *parents, last = name.split('/')
    parent = os.dup(root)
    try:
        for part in parents:
            child = os.open(part, OPEN_DIRECTORY, dir_fd=parent)
            os.close(parent)
            parent = child
        return os.open(last, flags, 0o600, dir_fd=parent)
    finally:
        os.close(parent)


def read_chunks(name, source, limit):
    """Yield the contents of a regular file of at most limit bytes, even if it is growing."""
    mode = os.fstat(source.fileno()).st_mode
    if not stat.S_ISREG(mode):
        raise ValueError(f'{name}: not a regular file')
    check_mode(name, mode)
    size = 0
    while chunk := source.read(min(CHUNK, limit + 1 - size)):
        size += len(chunk)
        if size > limit:
            raise ValueError(f'{name}: exceeds the limit of {limit} bytes')
        yield chunk


def read_manifest(path):
    """Return {relative file name: SHA256}."""
    with open(os.open(path, OPEN_SOURCE), 'rb') as source:
        text = b''.join(read_chunks(path, source, MANIFEST_MAX)).decode('ascii')
    if not text.endswith('\n'):
        raise ValueError(f'{path}: empty, or the last line is incomplete')
    lines = text[:-1].split('\n')
    if len(lines) > FILES_MAX:
        raise ValueError(f'{path}: lists more than {FILES_MAX} files')
    pins = {}
    for number, line in enumerate(lines, 1):
        match = LINE.fullmatch(line)
        if not match:
            raise ValueError(f'{path}:{number}: malformed line or path not allowed')
        digest, name = match.groups()
        if name in pins:
            raise ValueError(f'{path}:{number}: duplicate {name}')
        pins[name] = digest
    if 'probe' not in pins:
        raise ValueError(f'{path}: does not list probe')
    return pins


def check_tree(root, files, directories):
    """Require root to hold exactly these files and directories, and no links."""
    expected = {**dict.fromkeys(files, stat.S_IFREG), **dict.fromkeys(directories, stat.S_IFDIR)}
    found = set()
    for parent, subdirectories, others in os.walk(root):
        for entry in subdirectories + others:
            path = os.path.join(parent, entry)
            name = os.path.relpath(path, root)
            mode = os.lstat(path).st_mode
            if stat.S_IFMT(mode) != expected.get(name):
                raise ValueError(f'{name!r}: not in the manifest, or not a plain file or directory')
            check_mode(name, mode)
            found.add(name)
    if missing := expected.keys() - found:
        raise ValueError(f'{root}: missing {sorted(missing)}')


def check_elf(name, data):
    """Check the ELF header at the start of data."""
    types = (ET_EXEC, ET_DYN) if name == 'probe' else (ET_DYN,)
    if len(data) < 64 or data[:6] != b'\x7fELF\x02\x01':
        raise ValueError(f'{name}: not a little-endian ELF64 file')
    if int.from_bytes(data[18:20], 'little') != EM_X86_64:
        raise ValueError(f'{name}: not for x86_64')
    if int.from_bytes(data[16:18], 'little') not in types:
        raise ValueError(f'{name}: unexpected ELF type')


def copy_file(root, dest, name, digest, limit):
    """Copy and verify one file between directory descriptors, and return its size."""
    is_data = name == DATA_NAME
    if is_data:
        limit = min(limit, DATA_MAX)
    size = 0
    sha256 = hashlib.sha256()
    with open(open_beneath(root, name, OPEN_SOURCE), 'rb') as source, \
            open(open_beneath(dest, name, OPEN_TARGET), 'wb') as target:
        for chunk in read_chunks(name, source, limit):
            # A buffered read is short only at the end, so this holds the whole header.
            if size == 0 and not is_data:
                check_elf(name, chunk)
            size += len(chunk)
            sha256.update(chunk)
            target.write(chunk)
        if size == 0:
            raise ValueError(f'{name}: empty')
        if (found := sha256.hexdigest()) != digest:
            raise ValueError(f'{name}: SHA256 is {found}, expected {digest}')
        os.fchmod(target.fileno(), 0o444 if is_data else 0o555)
    return size


def copy_payload(root, dest, pins):
    """Copy every file, of at most TOTAL_MAX bytes together."""
    root_fd = os.open(root, OPEN_DIRECTORY)
    try:
        dest_fd = os.open(dest, OPEN_DIRECTORY)
        try:
            remaining = TOTAL_MAX
            for name, digest in pins.items():
                remaining -= copy_file(root_fd, dest_fd, name, digest, remaining)
        finally:
            os.close(dest_fd)
    finally:
        os.close(root_fd)


def stage(root, dest):
    check_directory(root)
    check_directory(dest)
    if os.listdir(dest):
        raise ValueError(f'{dest}: not empty')
    pins = read_manifest(Path(f'{root}.sha256'))
    directories = {str(parent) for name in pins for parent in PurePosixPath(name).parents} - {'.'}
    check_tree(root, pins, directories)

    # Set every mode explicitly, regardless of the umask.
    dest.chmod(0o755)
    for name in sorted(directories):  # Parents sort before their children.
        (dest / name).mkdir()
        (dest / name).chmod(0o755)
    copy_payload(root, dest, pins)
    return len(pins)


def main():
    parser = argparse.ArgumentParser(description=__doc__, allow_abbrev=False,
                                     formatter_class=argparse.RawDescriptionHelpFormatter)
    parser.add_argument('probe_dir', type=Path, metavar='PROBE_DIR')
    parser.add_argument('dest', type=Path, metavar='DEST')
    args = parser.parse_args()
    try:
        count = stage(args.probe_dir.absolute(), args.dest.absolute())
    except (OSError, ValueError) as error:
        print(f'waydroid_initrd_probe: {error}', file=sys.stderr)
        return 1
    print(f'{args.dest}: staged {count} verified files')
    return 0


if __name__ == '__main__':
    sys.exit(main())
