#!/usr/bin/env python3
"""Sign and publish desktop-dev boot releases into a fixed local tree, or verify the current one.

  publish_desktop.py publish GENERATION EFI --sha256 EXPECTED [--bootstrap-sha256 HASH]
                             [--asset NAME:FILE.rbo ...] [--notes-rbo FILE] [--compositor FILE]
                             [--gpu-rbo FILE] [--userspace FILE] [--desktop-art DIR]
                             [--desktop-fonts FILE] [--legacy-boot]
                             [--app ID:LABEL:WIDTH:HEIGHT:sans|mono[+render]:FILE ...]
                             [--package-version NAME:VERSION ...]
  publish_desktop.py verify GENERATION

At least one --asset, --app, --desktop-art, --desktop-fonts or executable is required. These options
authorize FILE as executable, each as the only asset and entrypoint of one package:

  --app         RBP1 app bundle                 ID              app.rbo
  --notes-rbo   RBP1 app bundle                 pkg-notes       app.rbo
  --compositor  RMC1 compositor image           rbt-compositor  Composit.rbo
  --gpu-rbo     RBTAOTM1 (.rbo) GPU module      rbt-gpu         Rbt.Gpu.rbo
  --userspace   RBU1 userspace image            rbt-init        init.rbu

Both signatures cover those exact bytes, so give them only code you trust to run. An --asset is never
executable, whatever its name or contents.

The apps and then Notes, at most 6 in all, are listed in the signed catalog, the package rbt-apps, in the
order given. +render signs a request for GPU rendering, which by itself grants nothing.

A release has a version 2 boot envelope, which signs an index of the EFI's chunks. The version of a package
is then the first 24 hex digits of its file's SHA-256, unless --package-version gives another, so a package
stays the same until its file changes. An EFI may be released again with different packages. --legacy-boot
writes a version 1 envelope instead, for systems that accept nothing else: every package has the generation
as its version, there is no catalog, and neither --app nor --package-version is allowed.

--desktop-art releases prism.rbta, sumi.rbta and solstice.rbta from DIR (see scripts/mk_desktop_art.py) as
the non-executable packages rbt-art-prism, rbt-art-sumi and rbt-art-solstice. All three are required; other
files in DIR are ignored.

--desktop-fonts releases FILE, a font pack from scripts/mk_font_pack.py --desktop, as fonts.rbtf in the
non-executable package rbt-fonts.

KEYS must already hold package.pem and boot.pem (private), *.public.pem (public) and *.pub (raw
32-byte public keys, as given to the guest); this tool never creates keys and only OpenSSL and
tools/package-release open the private ones. RELEASES/current is a symlink to generations/N.
Generation 1 is installed locally, so the first published generation is 2. Publishing it requires
--bootstrap-sha256, the digest of the generation 1 EFI, which is kept in BOOTSTRAP so that no
release, of either envelope version, can repeat that EFI.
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
INDEX_ENTRY = 64  # A version 2 envelope adds one per chunk: raw SHA-256, then package digest.
CHUNK_PREFIX = 'rbt-os.boot.'  # Of a chunk's package name, before 26 bytes of the raw digest in hex.
RESERVED_PREFIX = 'rbt-os.'  # No package of a version 2 release may use it.
BLOB= struct.Struct('<4sIIIII')  # magic, version, provenance, payload length, assets, CRC-32
CHUNK = 1 << 20
MAX_EFI = 256 * CHUNK
MAX_ENVELOPE = ENVELOPE.size + 256 * INDEX_ENTRY
MAX_OBJECT = 2 * CHUNK  # Raw and encoded limit of every package without a limit below.
MAX_COMPOSITOR = 8 * CHUNK  # Raw, as in GenerationLoader.
MAX_COMPOSITOR_OBJECT = 9 * CHUNK  # Encoded, as in PackageRelease.
MAX_GPU_RBO = 16 * CHUNK  # Raw (unified shared-.text Rbt.Gpu.rbo with all frontends & backends).
MAX_GPU_RBO_OBJECT = 17 * CHUNK  # Encoded, as in PackageRelease.
MAX_APP = 8 * CHUNK  # Raw, as in SignedApps.
MAX_APP_OBJECT = 9 * CHUNK  # Encoded, as in PackageRelease.
MAX_DRIVER = 8 * CHUNK  # Raw loadable .rpk1 driver bundle.
MAX_DRIVER_OBJECT = 9 * CHUNK  # Encoded loadable .rpk1 driver bundle.
ART_PIXELS = 1280 * 800
ART_BYTES = 4 * ART_PIXELS  # Raw and exact.
MAX_ART_OBJECT = 4 * CHUNK  # Encoded.
MAX_FONTS = 3 * CHUNK // 2  # Raw, as in GenerationLoader. The encoded limit is MAX_OBJECT.
MAX_MANIFEST = 1 << 18
MAX_PACKAGES = 128
MARKER = '[INSTALLED-EFI]'  # Printed only by diagnostic EFI images.
# Reject leading '-' so package names and versions can never inject CLI flags into package-release.
NAME = re.compile(r'(?!\.\.?\Z)(?!-)[A-Za-z0-9._-]{1,64}')
VERSION = re.compile(r'(?!-)[!-.0-\[\]-~]{1,32}')  # Printable ASCII but space, / and \, no leading '-'.
VERSION_DIGITS = 24  # Of the file's SHA-256, in a default version.
RBO = re.compile(r'(?!-)[A-Za-z0-9._-]{1,251}\.rbo')
RPK1 = re.compile(r'(?!-)[A-Za-z0-9._-]{1,250}\.rpk1')
RBO_MAGICS = (b'RBP1', b'RBTAOTM1')  # App and policy formats.
RPK1_MAGIC = b'RPK1'


def check(condition, message):
    if not condition:
        raise RuntimeError(message)


def sha256(data):
    return hashlib.sha256(data).hexdigest()


def content_version(data):
    """Return the default version of a package made from the file `data` in a version 2 release."""
    return sha256(data)[:VERSION_DIGITS]


def package_digest(name, version, filename, data, executable=False):
    """Return the canonical digest of a package with one asset and no dependencies, as in Packages.fs."""
    def framed(part):
        return len(part).to_bytes(4, 'little') + part

    none, one = (count.to_bytes(4, 'little') for count in (0, 1))
    path = framed(filename.encode('ascii'))
    return sha256(b''.join((
        framed(b'RBTPKG1'), framed(name.encode('ascii')), framed(version.encode('ascii')),
        none,  # dependencies
        one + path if executable else none,  # entrypoints
        one, path, framed(data))))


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


Envelope = namedtuple('Envelope', 'indexed closure digest length index')  # Raw digests; one index entry per chunk.
Package = namedtuple('Package', 'name version digest length')


def chunk_count(length):
    return -(-length // CHUNK)


def chunk_length(length, index):
    return min(CHUNK, length - index * CHUNK)


def parse_envelope(data, manifest, label):
    """Validate a version 1 or 2 boot.manifest, as PackageRelease does, and that it pins `manifest`."""
    check(ENVELOPE.size <= len(data) <= MAX_ENVELOPE, f'{label}: bad boot.manifest length')
    magic, version, closure, digest, length = ENVELOPE.unpack_from(data)
    check(magic == b'RBT-BOOT:' and version in (1, 2) and 0 < length <= MAX_EFI, f'{label}: bad boot.manifest')
    count = chunk_count(length) if version == 2 else 0
    check(len(data) == ENVELOPE.size + count * INDEX_ENTRY, f'{label}: bad boot.manifest length')
    index = [data[at:at + INDEX_ENTRY] for at in range(ENVELOPE.size, len(data), INDEX_ENTRY)]
    seen = {}  # Entries that share a package name or package digest must be equal, for equal lengths.
    for i, entry in enumerate(index):
        chunk = entry, chunk_length(length, i)
        for key in (('name', entry[:26]), ('digest', entry[32:])):
            check(seen.setdefault(key, chunk) == chunk, f'{label}: conflicting boot.manifest index entries')
    check(closure == hashlib.sha256(manifest).digest(), f'{label}: boot.manifest pins another manifest')
    return Envelope(version == 2, closure, digest, length, index)


def chunk_commitment(data):
    """Return the index entry of one EFI chunk, as PackageRelease.chunkCommitment does."""
    raw = hashlib.sha256(data).digest()
    return raw + bytes.fromhex(package_digest(CHUNK_PREFIX + raw[:26].hex(), '1', 'data', data))


def check_image(envelope, read_chunk, label):
    """Check every chunk, which `read_chunk(i)` returns, and the whole EFI against the envelope."""
    whole = hashlib.sha256()
    for i in range(chunk_count(envelope.length)):
        chunk = read_chunk(i)
        check(len(chunk) == chunk_length(envelope.length, i), f'{label}/boot/{i}: wrong chunk length')
        if envelope.indexed:
            check(chunk_commitment(chunk) == envelope.index[i], f'{label}/boot/{i}: does not match its index entry')
        whole.update(chunk)
    check(whole.digest() == envelope.digest, f'{label}: boot chunks do not match boot.manifest')


def parse_manifest(data, generation):
    """Return (name, digest, length) for each package of a version 1 release, all versioned by generation."""
    return [(name, digest, length) for name, _, digest, length in parse_packages(data, generation, indexed=False)]


def parse_packages(data, generation, indexed):
    """Return each Package. Its version is the generation, or any valid one if the envelope is `indexed`."""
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
        if indexed:
            valid = VERSION.fullmatch(version) and not name.startswith(RESERVED_PREFIX)
        else:
            valid = version == str(generation)
        check(valid and NAME.fullmatch(name) and re.fullmatch('[0-9a-f]{64}', digest)
              and BLOB.size < length <= object_limit(name, indexed), f'bad manifest entry {name!r}')
        check(not packages or packages[-1].name < name, 'manifest entries are not strictly sorted')
        packages.append(Package(name, version, digest, length))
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


def check_gpu_rbo(data, label):
    """Check a Pure-PIC RBTAOTM1 (.rbo) shared-.text GPU module."""
    check(len(data) > 16 and data[:8] == b'RBTAOTM1', f'{label}: not an RBTAOTM1 (.rbo) module')


def check_rpk1(data, label):
    """Validate a loadable driver .rpk1 bundle (RPK1 magic, safe unique asset names, exact length)."""
    check(8 <= len(data) <= MAX_DRIVER and data[:4] == RPK1_MAGIC, f'{label}: not an RPK1 driver bundle')
    count = struct.unpack_from('<I', data, 4)[0]
    check(1 <= count <= 64, f'{label}: invalid RPK1 asset count {count}')
    pos, seen = 8, set()
    for _ in range(count):
        check(pos + 4 <= len(data), f'{label}: truncated RPK1 asset name length')
        name_len = struct.unpack_from('<I', data, pos)[0]
        pos += 4
        check(1 <= name_len <= 256 and pos + name_len + 4 <= len(data), f'{label}: invalid RPK1 asset name')
        raw_name = data[pos:pos + name_len]
        pos += name_len
        try:
            name = raw_name.decode('ascii')
        except UnicodeDecodeError as exc:
            raise RuntimeError(f'{label}: non-ASCII RPK1 asset name') from exc
        segs = name.split('/')
        check(not name.startswith('/') and '\\' not in name and all(s not in ('', '.', '..') for s in segs),
              f'{label}: unsafe RPK1 asset path {name!r}')
        check(name not in seen, f'{label}: duplicate RPK1 asset path {name!r}')
        seen.add(name)
        data_len = struct.unpack_from('<I', data, pos)[0]
        pos += 4
        check(pos + data_len <= len(data), f'{label}: truncated RPK1 asset payload')
        pos += data_len
    check(pos == len(data), f'{label}: trailing bytes in RPK1 driver bundle')


def check_art(data, label):
    check(len(data) == ART_BYTES and data[3::4] == b'\xff' * ART_PIXELS,
          f'{label}: not 1280x800 opaque BGRA pixels')


def check_fonts(data, label):
    """Check an RBTF version 1 font pack, as package-release does.

    TrueType or PCF faces must exactly fill the file, and no two may share family, weight and slant.
    """
    check(12 <= len(data) <= MAX_FONTS and data[:4] == b'RBTF', f'{label}: not an RBTF font pack')
    version, count = struct.unpack_from('<II', data, 4)
    check(version == 1 and 1 <= count <= 64, f'{label}: bad RBTF version or face count')
    at, seen = 12, set()
    for _ in range(count):
        check(len(data) - at >= 12, f'{label}: truncated RBTF font pack')
        generic, italic, weight, family_size, pad, size = struct.unpack_from('<BBHHHI', data, at)
        at += 12
        check(generic <= 3 and italic <= 1 and 1 <= weight <= 1000 and pad == 0 and 1 <= family_size <= 256
              and 12 <= size <= MAX_OBJECT, f'{label}: bad RBTF face header')
        check(family_size + size <= len(data) - at, f'{label}: truncated RBTF font pack')
        face = data[at:at + family_size].lower(), weight, italic
        check(face not in seen, f'{label}: duplicate RBTF face')
        seen.add(face)
        at += family_size
        check(data[at:at + 4] in (b'\0\1\0\0', b'true', b'\1fcp'), f'{label}: RBTF face is not TrueType or PCF')
        at += size
    check(at == len(data), f'{label}: trailing data in RBTF font pack')


Executable = namedtuple('Executable', 'option entrypoint format check max_file max_object')
# The only packages that may be executable, each through its own option alone, besides those of --app.
EXECUTABLES = {
    'pkg-notes': Executable('--notes-rbo', 'app.rbo', 'RBP1 bundle', partial(check_segments, 'RBP1'),
                            MAX_OBJECT, MAX_OBJECT),
    'rbt-compositor': Executable('--compositor', 'Composit.rbo', 'RMC1 image', partial(check_segments, 'RMC1'),
                                 MAX_COMPOSITOR, MAX_COMPOSITOR_OBJECT),
    'rbt-gpu': Executable('--gpu-rbo', 'Rbt.Gpu.rbo', 'RBTAOTM1 (.rbo) GPU module', check_gpu_rbo,
                          MAX_GPU_RBO, MAX_GPU_RBO_OBJECT),
    'rbt-init': Executable('--userspace', 'init.rbu', 'RBU1 image', check_userspace, MAX_OBJECT, MAX_OBJECT),
}
# Historical executables read only when validating archived Gen 1/2 releases (never published for new generations).
LEGACY_EXECUTABLES = {
    'rbt-gpu-worker': Executable(None, 'worker.elf', 'legacy ELF worker',
                                 lambda data, name: check(data[:4] == b'\x7fELF', f'{name}: not an ELF'),
                                 MAX_GPU_RBO, MAX_GPU_RBO_OBJECT),
}
# The packages of --desktop-art and their single assets, never executable.
DESKTOP_ART = {
    'rbt-art-prism': 'prism.rbta',
    'rbt-art-solstice': 'solstice.rbta',
    'rbt-art-sumi': 'sumi.rbta',
}
# The package of --desktop-fonts and its single asset, never executable.
FONTS_PACKAGE, FONTS_ASSET = 'rbt-fonts', 'fonts.rbtf'


# ---- apps -------------------------------------------------------------------

# A package that the signed catalog of a version 2 release lists. Its name is the app's ID.
APP_KIND = Executable('--app', 'app.rbo', 'RBP1 bundle', partial(check_segments, 'RBP1'), MAX_APP, MAX_APP_OBJECT)
APP_SPEC = 'ID:LABEL:WIDTH:HEIGHT:sans|mono[+render]:FILE'
APP_ID = re.compile(r'(?!rbt-)[A-Za-z0-9][A-Za-z0-9_-]{0,55}')
APP_LABEL = re.compile(r'[ -9;-~]{1,32}')
APP_FONTS = {'sans': (False, False), 'mono': (True, False), 'sans+render': (False, True), 'mono+render': (True, True)}
MAX_APPS = 6
MAX_CATALOG = 1157  # 5 + 6 * 192
CATALOG_PACKAGE, CATALOG_ASSET = 'rbt-apps', 'apps.bin'
NOTES_PACKAGE = 'pkg-notes'

# `render` only records a request for GPU rendering.
App = namedtuple('App', 'name version digest label width height mono render')
NOTES_APP = App(NOTES_PACKAGE, '', '', 'Notes', 540, 380, False, False)  # As --notes-rbo lists it, without its ref.


def check_app(app):
    """Check everything but the app's ref."""
    check(APP_ID.fullmatch(app.name), f'invalid or reserved app ID {app.name!r}')
    check(APP_LABEL.fullmatch(app.label), f'{app.name}: invalid app label {app.label!r}')
    check(240 <= app.width <= 1280 and 180 <= app.height <= 800, f'{app.name}: invalid app size')


def encode_catalog(apps):
    """Encode valid apps as SignedApps does."""
    def short(value):
        return bytes([len(value)]) + value.encode('ascii')

    return b'RBA1' + bytes([len(apps)]) + b''.join(
        short(app.name) + short(app.version) + app.digest.encode('ascii') + short(app.label)
        + struct.pack('<HHB', app.width, app.height, app.mono | app.render << 1) for app in apps)


def decode_catalog(data):
    """Return the apps of a canonical catalog, in display order."""
    check(len(data) <= MAX_CATALOG, 'app catalog is too large')
    cursor = Cursor(data)
    check(cursor.take(4) == b'RBA1', 'not an app catalog')
    count = cursor.int(1)
    check(1 <= count <= MAX_APPS, 'bad app count')
    apps = []
    for _ in range(count):
        name, version, digest = cursor.text(1), cursor.text(1), cursor.take(64).decode('ascii')
        label, width, height, flags = cursor.text(1), cursor.int(2), cursor.int(2), cursor.int(1)
        check(flags <= 3, f'{name!r}: unknown app flags {flags}')
        app = App(name, version, digest, label, width, height, bool(flags & 1), bool(flags & 2))
        check_app(app)
        check(VERSION.fullmatch(version) and re.fullmatch('[0-9a-f]{64}', digest), f'{name}: bad app version or digest')
        check(all(other.name != name for other in apps), f'duplicate app ID {name}')
        apps.append(app)
    cursor.end()
    return apps


def parse_apps(specs):
    """Return (App without its ref, path) for each --app, in order. The path may contain colons."""
    apps = []
    for spec in specs:
        fields = spec.split(':', 5)
        check(len(fields) == 6 and fields[5], f'expected {APP_SPEC}, got {spec!r}')
        name, label, width, height, font, path = fields
        check(name != NOTES_PACKAGE, f'{NOTES_PACKAGE} is published by {EXECUTABLES[NOTES_PACKAGE].option}, not --app')
        check(all(re.fullmatch('[0-9]{1,9}', size) for size in (width, height)), f'{name}: invalid app size')
        check(font in APP_FONTS, f'{name}: app font must be one of {", ".join(APP_FONTS)}')
        app = App(name, '', '', label, int(width), int(height), *APP_FONTS[font])
        check_app(app)
        check(all(other.name != name for other, _ in apps), f'duplicate app ID {name}')
        apps.append((app, path))
    check(len(apps) <= MAX_APPS, f'more than {MAX_APPS} apps')
    return apps


def app_spec(app, path):
    """Return the --app operand for package-release."""
    font = next(font for font, flags in APP_FONTS.items() if flags == (app.mono, app.render))
    return f'{app.name}:{app.label}:{app.width}:{app.height}:{font}:{path}'


# ---- packages ---------------------------------------------------------------

def object_limit(name, indexed=False):
    """Return the largest encoded size for `name`, which in an `indexed` release may be that of an app or driver.

    parse_package holds plain packages to MAX_OBJECT.
    """
    if name in DESKTOP_ART:
        return MAX_ART_OBJECT
    if name in EXECUTABLES:
        return EXECUTABLES[name].max_object
    if name == 'rbt-gpu-worker':
        # Historical generations (1/2) shipped rbt-gpu-worker before direct shared-.text rbt-gpu.
        return MAX_GPU_RBO_OBJECT
    if indexed and name.startswith('drv-'):
        return MAX_DRIVER_OBJECT
    return MAX_APP_OBJECT if indexed and APP_ID.fullmatch(name) else MAX_OBJECT


def parse_package(blob, name, version, digest, role=None):
    """Validate a package holding exactly one asset; return its file name, contents and executability.

    Only a package in EXECUTABLES may declare an entrypoint, which must be the one listed there and
    its one asset. The asset of any other package must be an .rbo file, or the DESKTOP_ART of that name,
    or the font pack of FONTS_PACKAGE.

    `role` is 'app' for a package that the catalog lists, which must be an executable app, and
    'catalog' for the catalog itself.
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
    check(role != 'app' or entrypoint is not None, f'{name}: the catalog lists a package that is not executable')
    if role == 'catalog':
        check(entrypoint is None and (name, filename) == (CATALOG_PACKAGE, CATALOG_ASSET),
              f'{name}: not an app catalog package')
        decode_catalog(data)
        check(version == content_version(data), f'{name}: version is not that of the catalog')
    elif entrypoint is None and filename == DESKTOP_ART.get(name):
        check_art(data, name)
    elif entrypoint is None:
        if RPK1.fullmatch(filename):
            check(len(blob) <= MAX_DRIVER_OBJECT, f'{name}: driver package exceeds {MAX_DRIVER_OBJECT} bytes')
            check_rpk1(data, name)
        else:
            check(len(blob) <= MAX_OBJECT, f'{name}: package without an entrypoint exceeds {MAX_OBJECT} bytes')
            if (name, filename) == (FONTS_PACKAGE, FONTS_ASSET):
                check_fonts(data, name)
            else:
                check(RBO.fullmatch(filename), f'{name}: package asset is not an .rbo file')
    else:
        kind = EXECUTABLES.get(name, LEGACY_EXECUTABLES.get(name, APP_KIND if role == 'app' else None))
        check(kind and entrypoint == filename == kind.entrypoint,
              f'{name}: package may not declare entrypoint {entrypoint!r}')
        check(len(data) <= kind.max_file, f'{name}: {filename} exceeds {kind.max_file} bytes')
        kind.check(data, name)
    return filename, data, entrypoint is not None


def check_art_set(assets):
    """Require all of the desktop art or none. A plain .rbo package of the same name is not art."""
    found = {name for name, (filename, *_) in assets.items() if filename == DESKTOP_ART.get(name)}
    check(not found or found == set(DESKTOP_ART), f'incomplete desktop art: only {", ".join(sorted(found))}')


def package_refs(packages):
    """Return {package name: (version, package digest)}."""
    return {package.name: (package.version, package.digest) for package in packages}


def read_packages(packages, read_object, indexed):
    """Validate every package of a release, which `read_object(package)` returns encoded.

    Return {package name: (file name, SHA-256 of the file, executable)} and the apps of the catalog in
    order. Only an `indexed` release has a catalog. It must list exactly the executable apps, each by its
    exact ref, with Notes last as --notes-rbo lists it.
    """
    def load(package, role):
        blob = read_object(package)
        check(len(blob) == package.length, f'{package.name}: wrong object length')
        return parse_package(blob, package.name, package.version, package.digest, role)

    refs = package_refs(packages)
    catalog, apps = None, []
    for package in packages:
        if indexed and package.name == CATALOG_PACKAGE:
            catalog = load(package, 'catalog')
            apps = decode_catalog(catalog[1])
    for app in apps:
        check(refs.get(app.name) == (app.version, app.digest), f'{app.name}: the catalog lists another package')
        if app.name == NOTES_PACKAGE:
            check(app is apps[-1] and app._replace(version='', digest='') == NOTES_APP,
                  f'{app.name}: wrong position or metadata in the catalog')
    listed = {app.name for app in apps}
    assets = {}
    for package in packages:
        name = package.name
        if indexed and name == CATALOG_PACKAGE:
            filename, data, executable = catalog
        else:
            filename, data, executable = load(package, 'app' if name in listed else None)
        check(not indexed or name != NOTES_PACKAGE or executable == (name in listed),
              f'{name}: executable but not in the catalog')
        assets[name] = filename, sha256(data), executable
    check_art_set(assets)
    return assets, apps


def read_signed(root, generation):
    """Check the signed files only; return the packages and the Envelope."""
    private_dir(root)
    manifest, envelope = read(root / 'manifest', MAX_MANIFEST), read(root / 'boot.manifest', MAX_ENVELOPE)
    for role, message, signature in (('package', 'manifest', 'manifest.sig'), ('boot', 'boot.manifest', 'boot.sig')):
        check(len(read(root / signature, 64)) == 64, f'{root / signature}: not 64 bytes')
        check_signature(role, root / message, root / signature)

    envelope = parse_envelope(envelope, manifest, root)
    return parse_packages(manifest, generation, envelope.indexed), envelope


class Release:
    """A fully verified release directory."""

    def __init__(self, root, generation):
        self.root = root
        self.paths = ['manifest', 'manifest.sig', 'boot.manifest', 'boot.sig']  # Every file, for fsync.
        self.expect('.', {*self.paths, 'objects', 'boot'})
        packages, envelope = read_signed(root, generation)
        self.efi, self.indexed = envelope.digest.hex(), envelope.indexed
        self.refs = package_refs(packages)  # Package name -> (version, package digest).
        self.expect('objects', {package.digest for package in packages})
        # Package name -> (file name, SHA-256 of the file, executable), and the apps in catalog order.
        self.assets, self.apps = read_packages(
            packages, lambda package: self.read(f'objects/{package.digest}', package.length), self.indexed)

        self.expect('boot', {str(i) for i in range(chunk_count(envelope.length))})
        check_image(envelope, lambda i: self.read(f'boot/{i}', CHUNK), root)

    def expect(self, directory, names):
        path = private_dir(self.root / directory)
        check(set(os.listdir(path)) == names, f'{path}: missing or unexpected files')

    def read(self, path, limit):
        self.paths.append(path)
        return read(self.root / path, limit)


def executable_note(assets):
    """Result-line suffix naming each executable package in name order; empty for a release without any."""
    return ''.join(f' executable={name}:{digest}'
                   for name, (_, digest, executable) in sorted(assets.items()) if executable)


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


DRIVERS_RBO_PACKAGE, DRIVERS_RBO_ASSET = 'drv-rbo-modules', 'drivers-rbo.rpk1'


def check_pure_pic_v4(data, label):
    """Validate Pure-PIC v4 RBTAOTM1 header (magic, version=4, arch=x64, flags=1)."""
    check(len(data) >= 32 and data[:8] == b'RBTAOTM1', f'{label}: not an RBTAOTM1 module')
    ver, arch, flags, ro_off, got_off = struct.unpack_from('<5I', data, 8)
    check(ver == 4 and arch == 0 and flags == 1 and ro_off > 0 and ro_off % 4096 == 0
          and got_off >= ro_off and got_off % 4096 == 0,
          f'{label}: not a valid Pure-PIC v4 x64 .rbo (ver={ver} arch={arch} flags={flags})')


def pack_drivers_dir_rpk1(drivers_dir):
    """Validate a `drivers-rbo` directory (manifest.txt + Pure-PIC v4 *.rbo) and pack into RPK1 bytes."""
    root = Path(os.path.abspath(drivers_dir))
    check(root.is_dir() and root.resolve(strict=True) == root, f'{root}: invalid drivers directory')
    manifest_path = root / 'manifest.txt'
    manifest_bytes = read_input(manifest_path, MAX_MANIFEST)
    manifest_text = manifest_bytes.decode('ascii')
    entries = {'drivers/manifest.txt': manifest_bytes}
    for raw_line in manifest_text.splitlines():
        line = raw_line.strip()
        if not line or line.startswith('#'):
            continue
        parts = line.split()
        if parts[0] == 'RUNTIME' and len(parts) >= 4:
            rbo_rel = parts[2]
            kv = dict(p.split('=', 1) for p in parts[3:] if '=' in p)
            expected_sha = kv.get('sha256')
            check(rbo_rel.startswith('drivers/') and RBO.fullmatch(rbo_rel[8:]) and expected_sha,
                  f'bad RUNTIME manifest line: {line}')
            data = read_input(root / rbo_rel[8:], MAX_DRIVER)
            check(sha256(data) == expected_sha, f'{rbo_rel}: SHA-256 mismatch against manifest.txt')
            check_pure_pic_v4(data, rbo_rel)
            entries[rbo_rel] = data
        elif parts[0] == 'DRIVER' and len(parts) >= 4:
            kv = dict(p.split('=', 1) for p in parts[2:] if '=' in p)
            if kv.get('boot') == '1':
                continue
            rbo_rel = kv.get('path', '')
            expected_sha = kv.get('sha256')
            check(rbo_rel.startswith('drivers/') and RBO.fullmatch(rbo_rel[8:]) and expected_sha,
                  f'bad DRIVER manifest line: {line}')
            data = read_input(root / rbo_rel[8:], MAX_DRIVER)
            check(sha256(data) == expected_sha, f'{rbo_rel}: SHA-256 mismatch against manifest.txt')
            check_pure_pic_v4(data, rbo_rel)
            entries[rbo_rel] = data
    check('drivers/driver-stubs.rbo' in entries and 'drivers/driver-runtime.rbo' in entries,
          f'{root}: manifest.txt missing RUNTIME stubs/runtime entries')
    check(len(entries) >= 4, f'{root}: manifest.txt lists no loadable driver .rbo modules')
    chunks = [RPK1_MAGIC, struct.pack('<I', len(entries))]
    for rel in sorted(entries):
        name_b = rel.encode('ascii')
        payload = entries[rel]
        chunks.append(struct.pack('<I', len(name_b)) + name_b + struct.pack('<I', len(payload)) + payload)
    packed = b''.join(chunks)
    check_rpk1(packed, str(root))
    return packed


def parse_drivers(specs):
    """Return {driver package name: path} for each --driver NAME:FILE.rpk1."""
    drivers = {}
    for spec in specs:
        name, _, path = spec.partition(':')
        check(NAME.fullmatch(name) and RPK1.fullmatch(os.path.basename(path)), f'expected NAME:FILE.rpk1, got {spec!r}')
        check(name not in drivers, f'duplicate driver name {name}')
        drivers[name] = path
    check(len(drivers) <= MAX_PACKAGES, f'more than {MAX_PACKAGES} drivers')
    return drivers


def parse_versions(specs):
    """Return {package name: version} for each --package-version. A version may contain colons."""
    versions = {}
    for spec in specs:
        name, _, version = spec.partition(':')
        check(NAME.fullmatch(name) and VERSION.fullmatch(version), f'expected NAME:VERSION, got {spec!r}')
        check(name not in versions, f'--package-version may be given only once for {name}')
        versions[name] = version
    return versions


def check_bootstrap(bootstrap, expected):
    """Refuse the bootstrap EFI, whose digest is given on the first publish and retained after it."""
    if os.path.lexists(BOOTSTRAP):
        retained = read(BOOTSTRAP, 64).decode('ascii')
        check(re.fullmatch('[0-9a-f]{64}', retained), f'{BOOTSTRAP}: not a SHA-256 digest')
        check(bootstrap in (None, retained), f'--bootstrap-sha256 does not match {BOOTSTRAP}')
        bootstrap = retained
    check(bootstrap is not None, f'{BOOTSTRAP}: missing')
    check(bootstrap != expected, 'the bootstrap generation already has this EFI')


def publish(generation, efi, expected, bootstrap, specs, executables, art=None, fonts=None, app_specs=(),
            version_specs=(), legacy=False, driver_specs=(), drivers_dir=None):
    """Publish `specs` as plain assets, `driver_specs` as .rpk1 driver bundles, and `executables` as executable.

    `art` is the directory of the DESKTOP_ART files, `fonts` the font pack, and `drivers_dir` a
    `drivers-rbo` directory (manifest.txt + Pure-PIC v4 *.rbo), if they are to be published.
    `app_specs`, `driver_specs`, and `version_specs` are the operands of --app, --driver, and --package-version.
    `legacy` publishes a version 1 envelope, which allows none of those three.
    """
    check(not legacy or not (app_specs or driver_specs or drivers_dir or version_specs),
          '--legacy-boot allows neither --app, --driver, --drivers-dir, nor --package-version')
    assets, drivers, apps, versions = (
        parse_assets(specs), parse_drivers(driver_specs), parse_apps(app_specs), parse_versions(version_specs))
    check(drivers_dir is None or (DRIVERS_RBO_PACKAGE not in assets and DRIVERS_RBO_PACKAGE not in drivers),
          f'--drivers-dir conflicts with {DRIVERS_RBO_PACKAGE}')
    for name in drivers:
        check(name not in assets, f'--driver and --asset both name {name}')
        check(name not in executables, f'--driver and {EXECUTABLES[name].option} both name {name}')
    for name in executables:
        check(name not in assets, f'{EXECUTABLES[name].option} and --asset both name {name}')
    for app, _ in apps:
        check(app.name not in assets, f'--app and --asset both name {app.name}')
        check(app.name not in drivers, f'--app and --driver both name {app.name}')
    has_catalog = not legacy and bool(apps or NOTES_PACKAGE in executables)
    check(len(apps) + (NOTES_PACKAGE in executables) <= MAX_APPS, f'more than {MAX_APPS} apps, with Notes')
    if not legacy:
        for name in (*assets, *drivers):
            check(name != CATALOG_PACKAGE and not name.startswith(RESERVED_PREFIX), f'package name {name} is reserved')
    art_files = {} if art is None else {name: Path(art) / filename for name, filename in DESKTOP_ART.items()}
    for name in art_files:
        check(name not in assets and name not in drivers, f'--desktop-art conflicts with {name}')
    check(fonts is None or (FONTS_PACKAGE not in assets and FONTS_PACKAGE not in drivers),
          f'--desktop-fonts conflicts with {FONTS_PACKAGE}')
    made = {*assets, *drivers, *executables, *art_files, *(app.name for app, _ in apps)}
    if fonts is not None:
        made.add(FONTS_PACKAGE)
    if drivers_dir is not None:
        made.add(DRIVERS_RBO_PACKAGE)
    for name, version in versions.items():
        check(name in made, f'--package-version {name}: no option given here makes that package')
        # package-release takes these as NAME:VERSION:FILE.
        check((name not in assets and name not in drivers) or ':' not in version,
              f'--package-version {name}: an asset or driver version cannot hold a colon')
    count = len(made) + has_catalog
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
        repeated = {}  # Generation with this EFI -> its package refs.
        for old in range(2, generation):
            old_packages, envelope = read_signed(GENERATIONS / str(old), old)
            if envelope.digest.hex() == expected:
                check(not legacy, f'generation {old} already has this EFI')
                repeated[old] = package_refs(old_packages)

        with tempfile.TemporaryDirectory(prefix='.stage-', dir=RELEASES) as temporary:
            # Sign private snapshots, so inputs cannot change after they are checked.
            stage = Path(temporary)
            data = read_input(efi, MAX_EFI)
            check(sha256(data) == expected, 'EFI does not match --sha256')
            check_efi(data)
            image = stage / 'desktop.efi'
            image.write_bytes(data)
            del data
            snapshots, refs, packages = {}, {}, ['--legacy-boot'] if legacy else []

            def expect(name, filename, data, executable=False):
                """Record what the release must hold for one package; return its version."""
                version = str(generation) if legacy else versions.get(name, content_version(data))
                snapshots[name] = filename, sha256(data), executable
                refs[name] = version, package_digest(name, version, filename, data, executable)
                return version

            for name, version in versions.items():
                if name not in assets and name not in drivers:
                    packages += ['--package-version', f'{name}:{version}']
            for name, path in assets.items():
                data = read_input(path, MAX_OBJECT)
                check(data.startswith(RBO_MAGICS), f'{path}: not an RBP1 or RBTAOTM1 file')
                copy = stage / 'assets' / name / os.path.basename(path)
                copy.parent.mkdir(parents=True)
                copy.write_bytes(data)
                packages.append(f'{name}:{expect(name, copy.name, data)}:{copy}')
            for name, path in drivers.items():
                data = read_input(path, MAX_DRIVER)
                check_rpk1(data, path)
                copy = stage / 'drivers' / name / os.path.basename(path)
                copy.parent.mkdir(parents=True)
                copy.write_bytes(data)
                packages.append(f'{name}:{expect(name, copy.name, data)}:{copy}')
            if drivers_dir is not None:
                data = pack_drivers_dir_rpk1(drivers_dir)
                copy = stage / 'drivers' / DRIVERS_RBO_PACKAGE / DRIVERS_RBO_ASSET
                copy.parent.mkdir(parents=True)
                copy.write_bytes(data)
                packages.append(f'{DRIVERS_RBO_PACKAGE}:{expect(DRIVERS_RBO_PACKAGE, DRIVERS_RBO_ASSET, data)}:{copy}')
            for app, path in apps:
                data = read_input(path, APP_KIND.max_file)
                APP_KIND.check(data, path)
                copy = stage / 'apps' / app.name / APP_KIND.entrypoint
                copy.parent.mkdir(parents=True)
                copy.write_bytes(data)
                expect(app.name, APP_KIND.entrypoint, data, executable=True)
                packages += [APP_KIND.option, app_spec(app, copy)]
            for name, path in executables.items():
                kind = EXECUTABLES[name]
                data = read_input(path, kind.max_file)
                kind.check(data, path)
                copy = stage / kind.entrypoint
                copy.write_bytes(data)
                expect(name, kind.entrypoint, data, executable=True)
                packages += [kind.option, str(copy)]
            if art_files:
                copies = stage / 'art'
                copies.mkdir()
                for name, path in art_files.items():
                    data = read_input(path, ART_BYTES)
                    check_art(data, path)
                    (copies / path.name).write_bytes(data)
                    expect(name, path.name, data)
                packages += ['--desktop-art', str(copies)]
            if fonts is not None:
                data = read_input(fonts, MAX_FONTS)
                check_fonts(data, fonts)
                copy = stage / FONTS_ASSET
                copy.write_bytes(data)
                expect(FONTS_PACKAGE, FONTS_ASSET, data)
                packages += ['--desktop-fonts', str(copy)]
            catalog = []  # package-release lists Notes after the apps.
            if has_catalog:
                entries = [app for app, _ in apps] + ([NOTES_APP] if NOTES_PACKAGE in executables else [])
                for app in entries:
                    version, digest = refs[app.name]
                    catalog.append(app._replace(version=version, digest=digest))
                expect(CATALOG_PACKAGE, CATALOG_ASSET, encode_catalog(catalog))
            for old, old_refs in repeated.items():
                check(old_refs != refs, f'generation {old} already has this EFI and these packages')

            out = stage / 'release'
            subprocess.run(['dotnet', 'run', '--project', 'tools/package-release', '--', 'publish-boot', str(out),
                            str(KEYS / 'package.pem'), str(KEYS / 'boot.pem'), TARGET, str(generation), str(image),
                            *packages], cwd=REPO, stdin=subprocess.DEVNULL, check=True)
            release = Release(out, generation)
            check(release.efi == expected, 'published EFI does not match --sha256')
            check(release.indexed != legacy, 'published boot envelope has the wrong version')
            check(release.assets == snapshots, 'published packages do not match the given assets')
            check(release.refs == refs, 'published packages have the wrong versions or digests')
            check(release.apps == catalog, 'published app catalog does not match the given apps')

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
    command.add_argument('--driver', action='append', default=[], metavar='NAME:PATH',
                         help='.rpk1 loadable driver bundle, verified for safe unique assets; repeatable')
    command.add_argument('--drivers-dir', action='append', default=[], metavar='DIR',
                         help='publish Pure-PIC v4 drivers/*.rbo + manifest.txt from DIR as signed RPK1 package')
    for name, kind in EXECUTABLES.items():
        command.add_argument(kind.option, dest=name, action='append', default=[], metavar='FILE',
                             help=f'authorize this exact {kind.format} to run, as {name}; at most once')
    command.add_argument('--desktop-art', action='append', default=[], metavar='DIR',
                         help=f'publish {", ".join(DESKTOP_ART.values())} from DIR, never executable; at most once')
    command.add_argument('--desktop-fonts', action='append', default=[], metavar='FILE',
                         help=f'publish this RBTF font pack as {FONTS_PACKAGE}, never executable; at most once')
    command.add_argument(APP_KIND.option, action='append', default=[], metavar='APP',  # Brackets can break usage.
                         help=f'{APP_SPEC}: authorize this exact RBP1 bundle to run, as package ID, and list it in '
                              'the app catalog; repeatable, in display order')
    command.add_argument('--package-version', action='append', default=[], metavar='NAME:VERSION',
                         help='version of a package made here, instead of one from its contents; repeatable')
    command.add_argument('--legacy-boot', action='count', default=0,
                         help='write a version 1 envelope, with every package versioned by generation')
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
        if len(args.desktop_fonts) > 1:
            parser.error('--desktop-fonts may be given only once')
        if '' in args.desktop_fonts:
            parser.error('--desktop-fonts requires a FILE')
        if len(args.drivers_dir) > 1:
            parser.error('--drivers-dir may be given only once')
        if '' in args.drivers_dir:
            parser.error('--drivers-dir requires a DIR')
        if args.legacy_boot > 1:
            parser.error('--legacy-boot may be given only once')
        if args.legacy_boot and (args.app or args.driver or args.drivers_dir or args.package_version):
            parser.error('--legacy-boot allows neither --app, --driver, --drivers-dir, nor --package-version')
        if not (args.asset or args.driver or args.drivers_dir or args.app or executables or args.desktop_art or args.desktop_fonts):
            options = ', '.join(kind.option for kind in (APP_KIND, *EXECUTABLES.values()))
            parser.error(f'at least one --asset, --driver, --drivers-dir, {options}, --desktop-art or --desktop-fonts is required')
    try:
        if args.command == 'publish':
            publish(args.generation, args.efi, args.sha256, args.bootstrap_sha256, args.asset, executables,
                    art=next(iter(args.desktop_art), None), fonts=next(iter(args.desktop_fonts), None),
                    app_specs=args.app, version_specs=args.package_version, legacy=bool(args.legacy_boot),
                    driver_specs=args.driver, drivers_dir=next(iter(args.drivers_dir), None))
        else:
            verify(args.generation)
    except (OSError, RuntimeError, ValueError, subprocess.SubprocessError) as error:
        sys.exit(f'error: {error}')


if __name__ == '__main__':
    main()
