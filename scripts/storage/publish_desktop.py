#!/usr/bin/env python3
"""Sign and publish desktop-dev boot releases into a fixed local tree, or verify the current one.

  publish_desktop.py publish GENERATION EFI --sha256 EXPECTED [--bootstrap-sha256 HASH]
                             [--asset NAME:FILE.rbo ...] [--notes-rbo FILE] [--compositor FILE]
                             [--gpu-worker FILE] [--userspace FILE] [--desktop-art DIR]
  publish_desktop.py verify GENERATION

At least one --asset, --desktop-art or executable is required. These options authorize FILE as executable,
each as the only asset and entrypoint of one package:

  --notes-rbo   RBP1 app bundle                 pkg-notes       app.rbo
  --compositor  RMC1 compositor image           rbt-compositor  Composit.rbo
  --gpu-worker  static x86-64 ELF64 executable  rbt-gpu-worker  worker.elf
  --userspace   RBU1 userspace image            rbt-init        init.rbu

Both signatures cover those exact bytes, so give them only code you trust to run. An --asset is never
executable, whatever its name or contents.

--desktop-art releases prism.rbta, sumi.rbta and solstice.rbta from DIR (see scripts/mk_desktop_art.py) as
the non-executable packages rbt-art-prism, rbt-art-sumi and rbt-art-solstice. All three are required; other
files in DIR are ignored.

KEYS must already hold package.pem and boot.pem (private), *.public.pem (public) and *.pub (raw
32-byte public keys, as given to the guest); this tool never creates keys and only OpenSSL and
tools/package-release open the private ones. RELEASES/current is a symlink to generations/N.
Generation 1 is installed locally, so the first published generation is 2. Publishing it requires
--bootstrap-sha256, the digest of the generation 1 EFI, which is kept in BOOTSTRAP so that no
release can repeat that EFI.
"""
from collections import namedtuple
from contextlib import contextmanager
from functools import partial
from pathlib import Path
import argparse
import fcntl
import hashlib
import os
import pwd
import re
import stat
import struct
import subprocess
import sys
import tempfile
import zlib

REPO = Path(__file__).resolve().parents[2]
SHARE = Path(pwd.getpwuid(os.getuid()).pw_dir).resolve() / '.local/share'
KEYS = SHARE / 'rbt-os-vst-signing'
RELEASES = SHARE / 'rbt-os-vst-releases'
GENERATIONS = RELEASES / 'generations'
CURRENT = RELEASES / 'current'
BOOTSTRAP = SHARE / 'rbt-os-vst-bootstrap.sha256'  # Outside RELEASES, so it is never served.

TARGET = 'desktop-dev'
ROLES = ('package', 'boot')
SPKI_PREFIX = bytes.fromhex('302a300506032b6570032100')  # Ed25519 SubjectPublicKeyInfo
ENVELOPE = struct.Struct('<9sI32s32sI')  # magic, version, closure, EFI digest, EFI length
BLOB = struct.Struct('<4sIIIII')  # magic, version, provenance, payload length, assets, CRC-32
CHUNK = 1 << 20
MAX_EFI = 256 * CHUNK
MAX_OBJECT = 2 * CHUNK  # Raw and encoded limit of every package without a limit below.
MAX_COMPOSITOR = 8 * CHUNK  # Raw, as in GenerationLoader.
MAX_COMPOSITOR_OBJECT = 9 * CHUNK  # Encoded, as in PackageRelease.
MAX_WORKER = 8 * CHUNK  # Raw.
MAX_WORKER_OBJECT = 9 * CHUNK  # Encoded, as in PackageRelease.
ART_PIXELS = 1280 * 800
ART_BYTES = 4 * ART_PIXELS  # Raw and exact.
MAX_ART_OBJECT = 4 * CHUNK  # Encoded.
MAX_MANIFEST = 1 << 18
MAX_PACKAGES = 128
MARKER = '[INSTALLED-EFI]'  # Printed only by diagnostic EFI images.
NAME = re.compile(r'(?!\.\.?\Z)[A-Za-z0-9._-]{1,64}')
RBO = re.compile(r'[A-Za-z0-9._-]{1,251}\.rbo')
RBO_MAGICS = (b'RBP1', b'RBTAOTM1')  # App and policy formats.


def check(condition, message):
    if not condition:
        raise RuntimeError(message)


def sha256(data):
    return hashlib.sha256(data).hexdigest()


# ---- files ------------------------------------------------------------------

def check_private(path, info, kind, mode):
    check(kind(info.st_mode) and info.st_uid == os.getuid() and stat.S_IMODE(info.st_mode) == mode,
          f'{path}: must be a real file or directory that you own, with mode {mode:04o}')


def private_dir(path):
    check_private(path, path.lstat(), stat.S_ISDIR, 0o700)
    check(path.resolve() == path, f'{path}: reached through a symlink')
    return path


def read(path, limit, private=True):
    """Read a non-empty regular file of at most `limit` bytes that has no other links."""
    with open(os.open(path, os.O_RDONLY | os.O_NOFOLLOW | os.O_NONBLOCK | os.O_CLOEXEC), 'rb') as file:
        info = os.fstat(file.fileno())
        check(stat.S_ISREG(info.st_mode) and info.st_nlink == 1, f'{path}: not a regular file with a single link')
        if private:
            check_private(path, info, stat.S_ISREG, 0o600)
        check(0 < info.st_size <= limit, f'{path}: size is not in 1..{limit}')
        data = file.read(info.st_size + 1)
        check(len(data) == info.st_size, f'{path}: changed while being read')
        return data


def read_input(path, limit):
    path = Path(os.path.abspath(path))
    check(path.resolve(strict=True) == path, f'{path}: symlinks are not accepted')
    check(not path.is_relative_to(KEYS), f'{path}: is in the signing directory')
    return read(path, limit, private=False)


def fsync(path):
    fd = os.open(path, os.O_RDONLY | os.O_NOFOLLOW | os.O_CLOEXEC)
    try:
        os.fsync(fd)
    finally:
        os.close(fd)


@contextmanager
def locked(mode):
    fd = os.open(private_dir(RELEASES), os.O_RDONLY | os.O_DIRECTORY | os.O_NOFOLLOW | os.O_CLOEXEC)
    try:
        try:
            fcntl.flock(fd, mode | fcntl.LOCK_NB)
        except BlockingIOError:
            raise RuntimeError(f'{RELEASES}: in use by another publish or verify') from None
        yield
    finally:
        os.close(fd)


# ---- keys -------------------------------------------------------------------

def openssl(*args):
    return subprocess.run(['openssl', *map(str, args)], stdin=subprocess.DEVNULL, stdout=subprocess.PIPE,
                          stderr=subprocess.DEVNULL, timeout=30)


def public_der(path, *options):
    result = openssl('pkey', *options, '-in', path, '-pubout', '-outform', 'DER')
    check(result.returncode == 0 and len(result.stdout) == 44 and result.stdout.startswith(SPKI_PREFIX),
          f'{path}: not a usable Ed25519 key')
    return result.stdout


def check_keys(signing):
    """Check the key files. Only `signing` has OpenSSL open the private ones."""
    private_dir(KEYS)
    raw = {}
    for role in ROLES:
        for suffix in ('pem', 'public.pem', 'pub'):
            path = KEYS / f'{role}.{suffix}'
            info = path.lstat()
            check_private(path, info, stat.S_ISREG, 0o600)
            check(info.st_nlink == 1, f'{path}: has other hard links')
        der = public_der(KEYS / f'{role}.public.pem', '-pubin')
        raw[role] = read(KEYS / f'{role}.pub', 32)
        check(der == SPKI_PREFIX + raw[role], f'{role}.pub and {role}.public.pem differ')
        if signing:  # An empty passphrase makes an encrypted key fail instead of prompting.
            check(public_der(KEYS / f'{role}.pem', '-passin', 'pass:') == der,
                  f'{role}.pem and {role}.public.pem are not a pair')
    check(raw['package'] != raw['boot'], 'the package and boot keys must be distinct')


def check_signature(role, message, signature):
    result = openssl('pkeyutl', '-verify', '-rawin', '-pubin', '-inkey', KEYS / f'{role}.public.pem',
                     '-in', message, '-sigfile', signature)
    check(result.returncode == 0, f'{signature}: bad {role} signature')


# ---- releases ---------------------------------------------------------------

class Cursor:
    def __init__(self, data):
        self.data, self.pos = data, 0

    def take(self, count):
        data = self.data[self.pos:self.pos + count]
        check(len(data) == count, 'truncated data')
        self.pos += count
        return data

    def int(self, width):
        return int.from_bytes(self.take(width), 'little')

    def text(self, width):
        """Read ASCII text prefixed by its `width`-byte length."""
        return self.take(self.int(width)).decode('ascii')

    def end(self):
        check(self.pos == len(self.data), 'trailing data')


def parse_manifest(data, generation):
    """Return (name, digest, length) for each package."""
    cursor = Cursor(data)
    check(cursor.take(12) == b'RBT-RELEASE:' and cursor.int(4) == 1, 'not a v1 release manifest')
    check(cursor.int(8) == generation, f'manifest is not generation {generation}')
    check(cursor.text(1) == TARGET, f'manifest target is not {TARGET}')
    count = cursor.int(4)
    check(1 <= count <= MAX_PACKAGES, 'bad package count')
    packages = []
    for _ in range(count):
        name, version = cursor.text(1), cursor.text(1)
        digest, length = cursor.take(64).decode('ascii'), cursor.int(4)
        check(NAME.fullmatch(name) and version == str(generation) and re.fullmatch('[0-9a-f]{64}', digest)
              and BLOB.size < length <= object_limit(name), f'bad manifest entry {name!r}')
        check(not packages or packages[-1][0] < name, 'manifest entries are not strictly sorted')
        packages.append((name, digest, length))
    cursor.end()
    return packages


def check_segments(magic, data, label):
    """Check the outer framing shared by RBP1 (PkgAppHost.plan) and RMC1 (CompositImage.plan).

    Three non-empty segments must exactly fill the file.
    """
    check(len(data) >= 16 and data[:4] == magic.encode(), f'{label}: not an {magic} file')
    segments = struct.unpack_from('<3i', data, 4)
    check(min(segments) > 0 and sum(segments) == len(data) - 16, f'{label}: bad {magic} segment lengths')


def check_userspace(data, label):
    """Check an RBU1 image as GenerationLoader does: version 1 code fills the file and holds the entry."""
    check(len(data) > 16 and data[:4] == b'RBU1', f'{label}: not an RBU1 image')
    version, length, entry = struct.unpack_from('<3i', data, 4)
    check(version == 1, f'{label}: unsupported RBU1 version {version}')
    check(length == len(data) - 16 and 0 <= entry < length, f'{label}: bad RBU1 code length or entry offset')


def check_worker(data, label):
    """Check a static ELF64 little-endian x86-64 ET_EXEC, as package-release does.

    Every program header must have its file range in bounds and not be both writable and executable.
    The entry must be in the file-backed part of an executable PT_LOAD.
    """
    check(len(data) >= 64 and data[:7] == b'\x7fELF\x02\x01\x01', f'{label}: not a little-endian ELF64 file')
    kind, machine, version, entry, table, size, count = struct.unpack_from('<HHIQQ14xHH', data, 16)
    check((kind, machine, version) == (2, 62, 1), f'{label}: not an x86-64 ET_EXEC ELF64 file')
    check(size == 56 and 1 <= count <= 128 and 64 <= table <= len(data) - count * size,
          f'{label}: bad ELF64 program header table')
    has_entry = False
    for at in range(table, table + count * size, size):
        kind, flags, offset, address, file_size, memory_size = struct.unpack_from('<IIQQ8xQQ', data, at)
        check(kind not in (2, 3), f'{label}: ELF64 file is not static')  # PT_DYNAMIC, PT_INTERP
        check(flags & 3 != 3, f'{label}: ELF64 segment is writable and executable')
        check(offset + file_size <= len(data), f'{label}: ELF64 segment is outside the file')
        if kind == 1:  # PT_LOAD
            check(file_size <= memory_size and address + memory_size < 1 << 64, f'{label}: bad ELF64 segment size')
            has_entry |= bool(flags & 1) and address <= entry < address + file_size
    check(has_entry, f'{label}: ELF64 entry is not in an executable segment')


def check_art(data, label):
    check(len(data) == ART_BYTES and data[3::4] == b'\xff' * ART_PIXELS,
          f'{label}: not 1280x800 opaque BGRA pixels')


Executable = namedtuple('Executable', 'option entrypoint format check max_file max_object')
# The only packages that may be executable, each through its own option alone. They are in name order, like
# a manifest, so that publish and verify report them alike.
EXECUTABLES = {
    'pkg-notes': Executable('--notes-rbo', 'app.rbo', 'RBP1 bundle', partial(check_segments, 'RBP1'),
                            MAX_OBJECT, MAX_OBJECT),
    'rbt-compositor': Executable('--compositor', 'Composit.rbo', 'RMC1 image', partial(check_segments, 'RMC1'),
                                 MAX_COMPOSITOR, MAX_COMPOSITOR_OBJECT),
    'rbt-gpu-worker': Executable('--gpu-worker', 'worker.elf', 'static ELF64 executable', check_worker,
                                 MAX_WORKER, MAX_WORKER_OBJECT),
    'rbt-init': Executable('--userspace', 'init.rbu', 'RBU1 image', check_userspace, MAX_OBJECT, MAX_OBJECT),
}
# The packages of --desktop-art and their single assets, never executable.
DESKTOP_ART = {
    'rbt-art-prism': 'prism.rbta',
    'rbt-art-solstice': 'solstice.rbta',
    'rbt-art-sumi': 'sumi.rbta',
}


def object_limit(name):
    """Return the largest encoded size for `name`. parse_package holds plain packages to MAX_OBJECT."""
    if name in DESKTOP_ART:
        return MAX_ART_OBJECT
    return EXECUTABLES[name].max_object if name in EXECUTABLES else MAX_OBJECT


def parse_package(blob, name, version, digest):
    """Validate a package holding exactly one asset; return its file name, contents and executability.

    Only a package in EXECUTABLES may declare an entrypoint, which must be the one listed there and
    its one asset. The asset of any other package must be an .rbo file, or the DESKTOP_ART of that name.
    """
    payload = blob[BLOB.size:]
    check(BLOB.unpack_from(blob) == (b'RBTP', 1, 0, len(payload), 1, zlib.crc32(payload)), f'{name}: bad package header')
    check(sha256(b'\x07\0\0\0RBTPKG1' + payload) == digest, f'{name}: package digest mismatch')
    cursor = Cursor(payload)
    check((cursor.text(4), cursor.text(4)) == (name, version), f'{name}: package names another release')
    check(cursor.int(4) == 0, f'{name}: package has dependencies')
    count = cursor.int(4)
    check(count <= 1, f'{name}: package has {count} entrypoints')
    entrypoint = cursor.text(4) if count else None
    check(cursor.int(4) == 1, f'{name}: package is not a single asset')
    filename, data = cursor.text(4), cursor.take(cursor.int(4))
    cursor.end()
    check(data, f'{name}: package asset is empty')
    if entrypoint is None and filename == DESKTOP_ART.get(name):
        check_art(data, name)
    elif entrypoint is None:
        check(len(blob) <= MAX_OBJECT, f'{name}: package without an entrypoint exceeds {MAX_OBJECT} bytes')
        check(RBO.fullmatch(filename), f'{name}: package asset is not an .rbo file')
    else:
        kind = EXECUTABLES.get(name)
        check(kind and entrypoint == filename == kind.entrypoint,
              f'{name}: package may not declare entrypoint {entrypoint!r}')
        check(len(data) <= kind.max_file, f'{name}: {filename} exceeds {kind.max_file} bytes')
        kind.check(data, name)
    return filename, data, entrypoint is not None


def check_art_set(assets):
    """Require all of the desktop art or none. A plain .rbo package of the same name is not art."""
    found = {name for name, (filename, *_) in assets.items() if filename == DESKTOP_ART.get(name)}
    check(not found or found == set(DESKTOP_ART), f'incomplete desktop art: only {", ".join(sorted(found))}')


def read_signed(root, generation):
    """Check the signed files only; return the packages and the EFI's SHA-256 and length."""
    private_dir(root)
    manifest, envelope = read(root / 'manifest', MAX_MANIFEST), read(root / 'boot.manifest', ENVELOPE.size)
    for role, message, signature in (('package', 'manifest', 'manifest.sig'), ('boot', 'boot.manifest', 'boot.sig')):
        check(len(read(root / signature, 64)) == 64, f'{root / signature}: not 64 bytes')
        check_signature(role, root / message, root / signature)

    check(len(envelope) == ENVELOPE.size, f'{root}: bad boot.manifest length')
    magic, version, closure, efi, length = ENVELOPE.unpack(envelope)
    check((magic, version) == (b'RBT-BOOT:', 1) and 0 < length <= MAX_EFI, f'{root}: bad boot.manifest')
    check(closure.hex() == sha256(manifest), f'{root}: boot.manifest pins another manifest')
    return parse_manifest(manifest, generation), efi.hex(), length


class Release:
    """A fully verified release directory."""

    def __init__(self, root, generation):
        self.root = root
        self.paths = ['manifest', 'manifest.sig', 'boot.manifest', 'boot.sig']  # Every file, for fsync.
        self.expect('.', {*self.paths, 'objects', 'boot'})
        packages, self.efi, length = read_signed(root, generation)
        self.expect('objects', {digest for _, digest, _ in packages})
        self.assets = {}  # Package name -> (file name, SHA-256 of the file, executable).
        for name, digest, size in packages:
            blob = self.read(f'objects/{digest}', object_limit(name))
            check(len(blob) == size, f'{name}: wrong object length')
            filename, data, executable = parse_package(blob, name, str(generation), digest)
            self.assets[name] = filename, sha256(data), executable
        check_art_set(self.assets)

        count = -(-length // CHUNK)
        self.expect('boot', {str(i) for i in range(count)})
        whole = hashlib.sha256()
        for i in range(count):
            chunk = self.read(f'boot/{i}', CHUNK)
            check(len(chunk) == min(CHUNK, length - i * CHUNK), f'{root}/boot/{i}: wrong chunk length')
            whole.update(chunk)
        check(whole.hexdigest() == self.efi, f'{root}: boot chunks do not match boot.manifest')

    def expect(self, directory, names):
        path = private_dir(self.root / directory)
        check(set(os.listdir(path)) == names, f'{path}: missing or unexpected files')

    def read(self, path, limit):
        self.paths.append(path)
        return read(self.root / path, limit)


def executable_note(assets):
    """Result-line suffix naming each executable package; empty for a release without any."""
    return ''.join(f' executable={name}:{digest}' for name, (_, digest, executable) in assets.items() if executable)


def current_generation():
    """Return the current generation, requiring exactly generations 2..current on disk."""
    current = 1
    if os.path.lexists(CURRENT):
        check(CURRENT.is_symlink(), f'{CURRENT}: not a symlink')
        match = re.fullmatch(r'generations/([1-9][0-9]{0,18})', os.readlink(CURRENT))
        check(match, f'{CURRENT}: unexpected target')
        current = int(match[1])
        check(current >= 2, f'{CURRENT}: generation 1 is never published')
    found = sorted(os.listdir(private_dir(GENERATIONS)))
    check(len(found) == current - 1 and found == sorted(map(str, range(2, current + 1))),
          f'{GENERATIONS}: does not hold exactly generations 2..{current} (current is {current}); '
          'an interrupted publish may have left the next one behind')
    return current


# ---- publish ----------------------------------------------------------------

def check_efi(data):
    """Require a PE32+ x64 EFI application that is not a diagnostic build."""
    pe = int.from_bytes(data[60:64], 'little')
    check(data[:2] == b'MZ' and pe >= 64 and pe + 24 + 112 <= len(data) and data[pe:pe + 4] == b'PE\0\0',
          'EFI: not a PE image')
    machine, optional, flags = struct.unpack_from('<H14xHH', data, pe + 4)
    magic, subsystem = struct.unpack_from('<H66xH', data, pe + 24)
    check((machine, magic, subsystem) == (0x8664, 0x20B, 10) and optional >= 112 and flags & 0x2002 == 2,
          'EFI: not an x64 PE32+ EFI application')
    check(MARKER.encode() not in data and MARKER.encode('utf-16-le') not in data, 'EFI: is a diagnostic build')


def parse_assets(specs):
    assets = {}
    for spec in specs:
        name, _, path = spec.partition(':')
        check(NAME.fullmatch(name) and RBO.fullmatch(os.path.basename(path)), f'expected NAME:FILE.rbo, got {spec!r}')
        check(name not in assets, f'duplicate asset name {name}')
        assets[name] = path
    check(len(assets) <= MAX_PACKAGES, f'more than {MAX_PACKAGES} assets')
    return assets


def check_bootstrap(bootstrap, expected):
    """Refuse the bootstrap EFI, whose digest is given on the first publish and retained after it."""
    if os.path.lexists(BOOTSTRAP):
        retained = read(BOOTSTRAP, 64).decode('ascii')
        check(re.fullmatch('[0-9a-f]{64}', retained), f'{BOOTSTRAP}: not a SHA-256 digest')
        check(bootstrap in (None, retained), f'--bootstrap-sha256 does not match {BOOTSTRAP}')
        bootstrap = retained
    check(bootstrap is not None, f'{BOOTSTRAP}: missing')
    check(bootstrap != expected, 'the bootstrap generation already has this EFI')


def publish(generation, efi, expected, bootstrap, specs, executables, art=None):
    """Publish `specs` as plain assets and `executables`, paths by EXECUTABLES name, as executable.

    `art` is the directory of the DESKTOP_ART files, if they are to be published.
    """
    assets = parse_assets(specs)
    for name in executables:
        check(name not in assets, f'{EXECUTABLES[name].option} and --asset both name {name}')
    art_files = {} if art is None else {name: Path(art) / filename for name, filename in DESKTOP_ART.items()}
    for name in art_files:
        check(name not in assets, f'--desktop-art and --asset both name {name}')
    count = len(assets) + len(executables) + len(art_files)
    check(1 <= count <= MAX_PACKAGES, f'expected 1..{MAX_PACKAGES} packages, got {count}')
    RELEASES.mkdir(mode=0o700, parents=True, exist_ok=True)
    with locked(fcntl.LOCK_EX):
        GENERATIONS.mkdir(mode=0o700, exist_ok=True)
        fsync(SHARE)
        previous = current_generation()
        check(generation == previous + 1, f'the next generation is {previous + 1}, not {generation}')
        check((bootstrap is not None) == (generation == 2),
              '--bootstrap-sha256 is required for generation 2 and not accepted after it')
        check_bootstrap(bootstrap, expected)
        check_keys(signing=True)
        for old in range(2, generation):
            _, old_efi, _ = read_signed(GENERATIONS / str(old), old)
            check(old_efi != expected, f'generation {old} already has this EFI')

        with tempfile.TemporaryDirectory(prefix='.stage-', dir=RELEASES) as temporary:
            # Sign private snapshots, so inputs cannot change after they are checked.
            stage = Path(temporary)
            data = read_input(efi, MAX_EFI)
            check(sha256(data) == expected, 'EFI does not match --sha256')
            check_efi(data)
            image = stage / 'desktop.efi'
            image.write_bytes(data)
            del data
            snapshots, packages = {}, []
            for name, path in assets.items():
                data = read_input(path, MAX_OBJECT)
                check(data.startswith(RBO_MAGICS), f'{path}: not an RBP1 or RBTAOTM1 file')
                copy = stage / 'assets' / name / os.path.basename(path)
                copy.parent.mkdir(parents=True)
                copy.write_bytes(data)
                snapshots[name] = copy.name, sha256(data), False
                packages.append(f'{name}:{generation}:{copy}')
            for name, path in executables.items():
                kind = EXECUTABLES[name]
                data = read_input(path, kind.max_file)
                kind.check(data, path)
                copy = stage / kind.entrypoint
                copy.write_bytes(data)
                snapshots[name] = kind.entrypoint, sha256(data), True
                packages += [kind.option, str(copy)]
            if art_files:
                copies = stage / 'art'
                copies.mkdir()
                for name, path in art_files.items():
                    data = read_input(path, ART_BYTES)
                    check_art(data, path)
                    (copies / path.name).write_bytes(data)
                    snapshots[name] = path.name, sha256(data), False
                packages += ['--desktop-art', str(copies)]

            out = stage / 'release'
            subprocess.run(['dotnet', 'run', '--project', 'tools/package-release', '--', 'publish-boot', str(out),
                            str(KEYS / 'package.pem'), str(KEYS / 'boot.pem'), TARGET, str(generation), str(image),
                            *packages], cwd=REPO, stdin=subprocess.DEVNULL, check=True)
            release = Release(out, generation)
            check(release.efi == expected, 'published EFI does not match --sha256')
            check(release.assets == snapshots, 'published packages do not match the given assets')

            for path in (*release.paths, 'objects', 'boot', '.'):
                fsync(out / path)
            check(current_generation() == previous, f'{CURRENT}: changed while publishing')
            if not os.path.lexists(BOOTSTRAP):
                check(bootstrap is not None, f'{BOOTSTRAP}: removed while publishing')
                pin = stage / 'bootstrap'
                pin.write_text(bootstrap)
                fsync(pin)
                os.rename(pin, BOOTSTRAP)
                fsync(SHARE)
            target = GENERATIONS / str(generation)
            target.mkdir(mode=0o700)  # Fails if it exists; the rename can then only replace this empty directory.
            os.rename(out, target)
            fsync(GENERATIONS)
            link = stage / 'current'
            link.symlink_to(f'generations/{generation}')
            os.replace(link, CURRENT)
            fsync(RELEASES)
    print(f'published generation={generation} packages={count} efi={expected}{executable_note(snapshots)}')


# ---- verify -----------------------------------------------------------------

def verify(generation):
    with locked(fcntl.LOCK_SH):
        current = current_generation()
        check(generation == current, f'the current generation is {current}, not {generation}')
        check(current >= 2, 'nothing has been published')
        check_keys(signing=False)
        release = Release(GENERATIONS / str(generation), generation)
    print(f'verified generation={generation} packages={len(release.assets)} efi={release.efi}'
          f'{executable_note(release.assets)}')


def generation_number(text):
    if not re.fullmatch('[1-9][0-9]{0,18}', text) or int(text) >= 1 << 63:
        raise ValueError
    return int(text)


def sha256_hex(text):
    if not re.fullmatch('[0-9a-f]{64}', text):
        raise ValueError
    return text


def main():
    os.umask(0o077)
    parser = argparse.ArgumentParser(description='Publish or verify signed desktop boot releases.')
    commands = parser.add_subparsers(dest='command', required=True)
    command = commands.add_parser('publish', help='sign the next generation and make it current',
                                  allow_abbrev=False)  # Executable opt-in must be spelled out.
    command.add_argument('generation', type=generation_number, metavar='GENERATION')
    command.add_argument('efi', metavar='EFI')
    command.add_argument('--sha256', type=sha256_hex, required=True, metavar='EXPECTED', help='lowercase EFI digest')
    command.add_argument('--bootstrap-sha256', type=sha256_hex, metavar='HASH',
                         help='generation 1 EFI digest; required for generation 2 only')
    command.add_argument('--asset', action='append', default=[], metavar='NAME:PATH',
                         help='.rbo file, never executable; repeatable')
    for name, kind in EXECUTABLES.items():
        command.add_argument(kind.option, dest=name, action='append', default=[], metavar='FILE',
                             help=f'authorize this exact {kind.format} to run, as {name}; at most once')
    command.add_argument('--desktop-art', action='append', default=[], metavar='DIR',
                         help=f'publish {", ".join(DESKTOP_ART.values())} from DIR, never executable; at most once')
    command = commands.add_parser('verify', help='check the current generation')
    command.add_argument('generation', type=generation_number, metavar='GENERATION')
    args = parser.parse_args()
    if args.command == 'publish':
        executables = {}
        for name, kind in EXECUTABLES.items():
            paths = getattr(args, name)
            if len(paths) > 1:
                parser.error(f'{kind.option} may be given only once')
            if paths:
                executables[name] = paths[0]
        if len(args.desktop_art) > 1:
            parser.error('--desktop-art may be given only once')
        if '' in args.desktop_art:  # It would mean the current directory.
            parser.error('--desktop-art requires a DIR')
        if not args.asset and not executables and not args.desktop_art:
            options = ', '.join(kind.option for kind in EXECUTABLES.values())
            parser.error(f'at least one --asset, {options} or --desktop-art is required')
    try:
        if args.command == 'publish':
            publish(args.generation, args.efi, args.sha256, args.bootstrap_sha256, args.asset, executables,
                    *args.desktop_art)
        else:
            verify(args.generation)
    except (OSError, RuntimeError, ValueError, subprocess.SubprocessError) as error:
        sys.exit(f'error: {error}')


if __name__ == '__main__':
    main()
