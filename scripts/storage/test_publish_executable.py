#!/usr/bin/env python3
"""Check that only the options for executables make a published package executable, and --desktop-art.

Also check both versions of the boot envelope, the versions of packages, the signed app catalog, and how
test_installed_boot.py validates its releases.

    python3 scripts/storage/test_publish_executable.py

Needs .NET 10 and OpenSSL 3. Build output, throwaway keys and releases all live in temporary
directories: publish_desktop's fixed paths are redirected there, so real keys and releases are
never opened.
"""
from contextlib import redirect_stderr, redirect_stdout
from pathlib import Path
from unittest import mock
import hashlib
import io
import itertools
import os
import shutil
import struct
import subprocess
import tempfile
import unittest
import zlib

import publish_desktop as desktop
import test_installed_boot as installed

DOTNET_RUN = ['dotnet', 'run', '--project', 'tools/package-release', '--']
real_run = subprocess.run
DLL = None


def setUpModule():
    global DLL
    unittest.addModuleCleanup(os.umask, os.umask(0o077))
    build = tempfile.TemporaryDirectory()
    unittest.addModuleCleanup(build.cleanup)
    real_run(['dotnet', 'build', 'tools/package-release/package-release.fsproj', '--artifacts-path', build.name,
              '-o', f'{build.name}/host', '--nologo', '-v:q', '-m:1', '--disable-build-servers'], cwd=desktop.REPO, check=True)
    DLL = f'{build.name}/host/package-release.dll'


def bundle(segments=(3, 4, 5), magic=b'RBP1', extra=0):
    return magic + struct.pack('<3i', *segments) + bytes(max(0, sum(segments) + extra))


def bad_bundles(magic, other):
    """Malformed `magic` files, and a well-formed one with the `other` magic."""
    return {
        'magic': bundle(magic=magic[:3] + b'X'),
        'other magic': bundle(magic=other),
        'policy magic': b'RBTAOTM1' + bytes(32),
        'short header': bundle(magic=magic)[:15],
        'truncated': bundle(magic=magic, extra=-1),
        'trailing': bundle(magic=magic, extra=1),
        'zero segment': bundle((0, 4, 5), magic),
        'negative segment': bundle((-1, 8, 5), magic),
        'overflow': magic + struct.pack('<3i', 0x7FFFFFFF, 0x7FFFFFFF, 14) + bytes(12),
    }


COMPOSITOR = bundle(magic=b'RMC1')
LARGE_COMPOSITOR = bundle((desktop.MAX_OBJECT, 4, 5), b'RMC1')  # Over the limit of every other package.


def userspace(code=9, entry=8, version=1, magic=b'RBU1', extra=0):
    return magic + struct.pack('<3i', version, code, entry) + bytes(max(0, code + extra))


BAD_USERSPACE = {
    'magic': userspace(magic=b'RBUX'),
    'app bundle': bundle(),
    'short header': userspace()[:15],
    'version 0': userspace(version=0),
    'version 2': userspace(version=2),
    'big-endian version': userspace(version=1 << 24),
    'no code': userspace(code=0, entry=0),
    'negative code': userspace(code=-1, entry=0, extra=10),
    'huge code': b'RBU1' + struct.pack('<3i', 1, 0x7FFFFFFF, 0) + bytes(9),
    'truncated': userspace(extra=-1),
    'trailing': userspace(extra=1),
    'negative entry': userspace(entry=-1),
    'entry at end': userspace(entry=9),
}

BASE = 0x400000  # Address of the first byte of elf().


def header(kind=1, flags=5, offset=0, address=BASE, size=512, memory=None):
    """An ELF program header, by default a readable and executable PT_LOAD of the whole file."""
    return struct.pack('<IIQQQQQQ', kind, flags, offset, address, address, size, size if memory is None else memory, 1)


def elf(*headers, ident=b'\x7fELF\x02\x01\x01', kind=2, machine=62, entry=BASE + 256, table=64, entsize=56,
        count=None, size=512):
    count = len(headers) if count is None else count
    return (struct.pack('<7s9xHHIQQQIHHHHHH', ident, kind, machine, 1, entry, table, 0, 0, 64, entsize, count, 0, 0, 0)
            + b''.join(headers)).ljust(size, b'\0')


WORKER = elf(header(),
             header(7, 4, 300, BASE + 300, 8, 16),  # TLS
             header(0x6474E550, 4, 308, BASE + 308, 8),  # GNU_EH_FRAME
             header(0x6474E551, 6, 0, 0, 0))  # GNU_STACK
LARGEST_WORKER = elf(header(size=desktop.MAX_WORKER), size=desktop.MAX_WORKER)
BAD_WORKER = {
    'magic': elf(header(), ident=b'\x7fELX\x02\x01\x01'),
    'app bundle': bundle(),
    'short header': WORKER[:63],
    '32-bit': elf(header(), ident=b'\x7fELF\x01\x01\x01'),
    'big-endian': elf(header(), ident=b'\x7fELF\x02\x02\x01'),
    'ET_DYN': elf(header(), kind=3),
    'other machine': elf(header(), machine=183),
    'no program headers': elf(header(), count=0),
    'program header size': elf(header(), entsize=64),
    'program headers outside file': elf(header(), table=512 - 55),
    'dynamic': elf(header(), header(2, 6, 300, BASE + 300, 16)),
    'interpreter': elf(header(), header(3, 4, 300, BASE + 300, 16)),
    'writable and executable': elf(header(flags=7)),
    'executable stack': elf(header(), header(0x6474E551, 7, 0, 0, 0)),
    'no executable segment': elf(header(flags=4)),
    'entry outside segments': elf(header(), entry=BASE + 512),
    'entry in data': elf(header(size=256), header(flags=6, offset=256, address=BASE + 256, size=256)),
    'entry not in file': elf(header(size=256, memory=512)),
    'truncated': WORKER[:-1],
    'note outside file': elf(header(), header(4, 4, 512, 0, 1)),
    'offset overflow': elf(header(), header(4, 4, (1 << 64) - 1, 0, 2)),
    'file size over memory size': elf(header(memory=511)),
    'address overflow': elf(header(), header(flags=4, address=(1 << 64) - 1)),
}

# Option, package, its asset and entrypoint, good contents, bad contents, and the format errors name.
KINDS = (
    ('--notes-rbo', 'pkg-notes', 'app.rbo', bundle(), bad_bundles(b'RBP1', b'RMC1'), 'RBP1'),
    ('--compositor', 'rbt-compositor', 'Composit.rbo', COMPOSITOR, bad_bundles(b'RMC1', b'RBP1'), 'RMC1'),
    ('--gpu-worker', 'rbt-gpu-worker', 'worker.elf', WORKER, BAD_WORKER, 'ELF64'),
    ('--userspace', 'rbt-init', 'init.rbu', userspace(), BAD_USERSPACE, 'RBU1'),
)

# Package -> its asset and contents, which differ so that a mix-up is noticed.
ART = {name: (filename, bytes((i, 2, 3, 255)) * desktop.ART_PIXELS)
       for i, (name, filename) in enumerate(desktop.DESKTOP_ART.items())}
PRISM = ART['rbt-art-prism'][1]
BAD_ART = {'short': PRISM[:-4], 'long': PRISM + PRISM[:4], 'not opaque': PRISM[:-1] + b'\xfe'}


def efi(tag):
    """The smallest image check_efi accepts, made unique by `tag`."""
    data = bytearray(256)
    data[:2], data[60:64], data[64:68] = b'MZ', (64).to_bytes(4, 'little'), b'PE\0\0'
    struct.pack_into('<H14xHH', data, 68, 0x8664, 112, 0x2)
    struct.pack_into('<H66xH', data, 88, 0x20B, 10)
    data[-1] = tag
    return bytes(data)


def text(value):
    return struct.pack('<I', len(value)) + value.encode()


def package(name, entrypoints, filename, data, deps=(), provenance=0, version='2'):
    """Encode a package as Packages.serializeBlob does; return it and its digest."""
    payload = b''.join((
        text(name), text(version),
        struct.pack('<I', len(deps)), *(text(field) for dep in deps for field in dep),
        struct.pack('<I', len(entrypoints)), *map(text, entrypoints),
        struct.pack('<I', 1), text(filename), struct.pack('<I', len(data)), data))
    header = desktop.BLOB.pack(b'RBTP', 1, provenance, len(payload), 1, zlib.crc32(payload))
    return header + payload, desktop.sha256(text('RBTPKG1') + payload)


def content(data):
    """The default version of a package made from `data`."""
    return desktop.sha256(data)[:24]


def app_entry(name, data, label, width, height, flags=0, version=None):
    """A catalog entry, as a tuple in the order of its fields, for the app package holding `data`."""
    version = content(data) if version is None else version
    return name, version, package(name, ('app.rbo',), 'app.rbo', data, version=version)[1], label, width, height, flags


def notes_entry(data, **options):
    return app_entry('pkg-notes', data, 'Notes', 540, 380, **options)


def catalog(*entries):
    """Encode a catalog as SignedApps does, whether or not it is valid."""
    def short(value):
        return bytes([len(value)]) + value.encode()

    return b'RBA1' + bytes([len(entries)]) + b''.join(
        short(name) + short(version) + digest.encode() + short(label) + struct.pack('<HHB', width, height, flags)
        for name, version, digest, label, width, height, flags in entries)


def app_of(entry):
    *fields, flags = entry
    return desktop.App(*fields, bool(flags & 1), bool(flags & 2))


def index_entry(chunk):
    raw = hashlib.sha256(chunk).digest()
    return raw + bytes.fromhex(package(f'rbt-os.boot.{raw[:26].hex()}', (), 'data', chunk, version='1')[1])


def boot_envelope(manifest, image, version=2, index=None, length=None):
    """Encode a boot.manifest. `index` replaces the right list of entries."""
    if index is None:
        chunks = [image[at:at + desktop.CHUNK] for at in range(0, len(image), desktop.CHUNK)]
        index = [index_entry(chunk) for chunk in chunks] if version == 2 else []
    return (b'RBT-BOOT:' + struct.pack('<I', version) + hashlib.sha256(manifest).digest()
            + hashlib.sha256(image).digest() + struct.pack('<I', len(image) if length is None else length)
            + b''.join(index))


class Fixture(unittest.TestCase):
    def setUp(self):
        temporary = tempfile.TemporaryDirectory()
        self.addCleanup(temporary.cleanup)
        self.root = Path(temporary.name).resolve()
        self.keys = self.root / 'keys'
        self.keys.mkdir()
        for role in desktop.ROLES:
            private, public = self.keys / f'{role}.pem', self.keys / f'{role}.public.pem'
            real_run(['openssl', 'genpkey', '-algorithm', 'ed25519', '-out', private], check=True, capture_output=True)
            real_run(['openssl', 'pkey', '-in', private, '-pubout', '-out', public], check=True)
            der = real_run(['openssl', 'pkey', '-pubin', '-in', public, '-outform', 'DER'],
                           check=True, stdout=subprocess.PIPE).stdout
            (self.keys / f'{role}.pub').write_bytes(der[-32:])
            for path in self.keys.iterdir():
                path.chmod(0o600)
        # Names unlike the packaged ones, which must not come from the input path.
        self.inputs = {'--notes-rbo': self.file('input.rbo', bundle()),
                       '--compositor': self.file('input.rmc', COMPOSITOR),
                       '--gpu-worker': self.file('input.elf', WORKER),
                       '--userspace': self.file('input.rbu', userspace())}
        self.policy = self.file('policy.rbo', b'RBTAOTM1' + bytes(8))

    def file(self, name, data):
        path = self.root / name
        path.write_bytes(data)
        return path

    def patch(self, patcher):
        patcher.start()
        self.addCleanup(patcher.stop)

    def use_build(self):
        """Make scripts run the build in the temporary directory, not the one in the checkout."""
        def run(args, **options):
            if args[:len(DOTNET_RUN)] == DOTNET_RUN:
                args = ['dotnet', DLL, *args[len(DOTNET_RUN):]]
            return real_run(args, **options)
        self.patch(mock.patch.object(subprocess, 'run', run))

    def art(self, prism=PRISM):
        """Create a --desktop-art directory with this prism.rbta, or without one if it is None."""
        directory = Path(tempfile.mkdtemp(dir=self.root))
        (directory / 'art-credits.txt').write_text('ignored')
        for filename, data in (ART | {'rbt-art-prism': ('prism.rbta', prism)}).values():
            if data is not None:
                (directory / filename).write_bytes(data)
        return directory


class PackageReleaseTest(Fixture):
    """tools/package-release publish-boot, with --legacy-boot unless `indexed`."""

    def cli(self, *rest, generation='7', command='publish-boot', indexed=False, image=efi(0)):
        self.out = Path(tempfile.mkdtemp(dir=self.root)) / 'release'
        keys = [self.keys / 'package.pem']
        contents, image = image, []
        if command == 'publish-boot':
            keys.append(self.keys / 'boot.pem')
            image.append(self.file('desktop.efi', contents))
            if not indexed:
                image.append('--legacy-boot')
        args = ['dotnet', DLL, command, self.out, *keys, desktop.TARGET, generation, *image, *rest]
        return real_run(list(map(str, args)), capture_output=True, text=True)

    def manifest(self, *rest, **options):
        """Publish; return the digest of each package."""
        result = self.cli(*rest, **options)
        self.assertEqual(result.returncode, 0, result.stderr)
        packages = desktop.parse_manifest((self.out / 'manifest').read_bytes(), 7)
        return {name: digest for name, digest, _ in packages}

    def published(self, *rest, **options):
        return {name: desktop.parse_package((self.out / 'objects' / digest).read_bytes(), name, '7', digest)
                for name, digest in self.manifest(*rest, **options).items()}

    def refused(self, *rest, message, **options):
        result = self.cli(*rest, **options)
        self.assertEqual(result.returncode, 1, result.stdout + result.stderr)
        self.assertIn(message, result.stderr)
        self.assertFalse(self.out.exists(), 'a refused release wrote files')

    def release(self, *rest, **options):
        """Publish; return the fully verified release."""
        result = self.cli(*rest, **options)
        self.assertEqual(result.returncode, 0, result.stderr)
        with mock.patch.object(desktop, 'KEYS', self.keys):
            return desktop.Release(self.out, 7)

    def test_envelopes(self):
        image = bytes(2 * desktop.CHUNK) + efi(1)  # Two equal chunks, then a short one.
        for indexed in (False, True):
            with self.subTest(indexed=indexed):
                release = self.release('--userspace', self.inputs['--userspace'], indexed=indexed, image=image)
                self.assertEqual(release.indexed, indexed)
                manifest = (self.out / 'manifest').read_bytes()
                self.assertEqual((self.out / 'boot.manifest').read_bytes(),
                                 boot_envelope(manifest, image, version=2 if indexed else 1))
                version = content(userspace()) if indexed else '7'
                digest = package('rbt-init', ('init.rbu',), 'init.rbu', userspace(), version=version)[1]
                self.assertEqual(release.refs, {'rbt-init': (version, digest)})
                self.assertEqual(release.apps, [])

    def test_indexed_apps(self):
        zeta, alpha = bundle((30, 4, 5)), bundle((40, 4, 5))
        release = self.release(
            '--package-version', 'zeta:2.1-rc:1', '--app', f"zeta:Zeta:320:240:mono+render:{self.file('z:1', zeta)}",
            '--notes-rbo', self.inputs['--notes-rbo'], '--app', f"Alpha:A & b:1280:800:sans:{self.file('a', alpha)}",
            '--package-version', 'pkg-notes:3', f'policy:1.0:{self.policy}', indexed=True)
        entries = [app_entry('zeta', zeta, 'Zeta', 320, 240, 3, '2.1-rc:1'),
                   app_entry('Alpha', alpha, 'A & b', 1280, 800), notes_entry(bundle(), version='3')]
        data = catalog(*entries)
        self.assertEqual(release.apps, [app_of(entry) for entry in entries])
        self.assertEqual(release.assets['rbt-apps'], ('apps.bin', desktop.sha256(data), False))
        self.assertEqual(release.refs, {
            **{name: (version, digest) for name, version, digest, *_ in entries},
            'policy': ('1.0', package('policy', (), 'policy.rbo', self.policy.read_bytes(), version='1.0')[1]),
            'rbt-apps': (content(data), package('rbt-apps', (), 'apps.bin', data, version=content(data))[1])})
        self.refused('--app', f'one:One:400:300:mono:{self.policy}', message='cannot be used with')

    def test_one_executable(self):
        # The version is the canonical decimal generation, not the argument's text.
        for option, name, asset, data, _, _ in KINDS:
            for generation in ('7', '007'):
                with self.subTest(option, generation=generation):
                    found = self.published(option, self.inputs[option], generation=generation)
                    self.assertEqual(found, {name: (asset, data, True)})

    def test_mixed_in_any_order(self):
        parts = [*self.inputs.items(), (f'policy:7:{self.policy}',)]
        for i in range(len(parts)):  # Rotations put each part in every position.
            order = parts[i:] + parts[:i]
            with self.subTest(order):
                self.assertEqual(self.published(*itertools.chain(*order)), {
                    'pkg-notes': ('app.rbo', bundle(), True),
                    'rbt-compositor': ('Composit.rbo', COMPOSITOR, True),
                    'rbt-gpu-worker': ('worker.elf', WORKER, True),
                    'rbt-init': ('init.rbu', userspace(), True),
                    'policy': ('policy.rbo', self.policy.read_bytes(), False)})

    def test_positional_is_never_executable(self):
        # Compare digests, because parse_package refuses a plain .rbu.
        specs, expected = {}, {}
        for _, name, asset, data, _, _ in KINDS:
            specs[name] = f'{name}:7:{self.file(asset, data)}'
            expected[name] = package(name, (), asset, data, version='7')[1]
        self.assertEqual(self.manifest(*specs.values()), expected)
        for option, name, asset, data, _, _ in KINDS:  # Authorizing one package does not authorize the others.
            with self.subTest(option):
                others = [spec for other, spec in specs.items() if other != name]
                authorized = package(name, (asset,), asset, data, version='7')[1]
                self.assertEqual(self.manifest(option, self.inputs[option], *others), expected | {name: authorized})

    def test_bad_arguments(self):
        spec = f'policy:7:{self.policy}'
        for option, name, *_ in KINDS:
            with self.subTest(option):
                path = self.inputs[option]
                self.refused(option, path, spec, option, path, message=f'{option} may be given only once')
                self.refused(spec, option, message=f'{option} requires a FILE')
                self.refused(option, '', message=f'{option} requires a FILE')
                for other, other_path in self.inputs.items():
                    self.refused(option, other, other_path, message=f'{option} requires a FILE')
                self.refused(f'{option}={path}', message=f'{option} FILE')
                self.refused(option[:-1], path, message='expected NAME:VERSION:FILE')
                self.refused(option, path, f'{name}:7:{path}', message='duplicate package name')
                self.refused(option, path, command='publish', message='expected NAME:VERSION:FILE')

    def test_bad_contents(self):
        for option, name, _, _, bad, magic in KINDS:
            for label, data in bad.items():
                with self.subTest(option, label=label):
                    self.refused(option, self.file('bad', data), message=f'not a well-formed {magic}')
            with self.subTest(option, label='size'):
                self.refused(option, self.file('empty', b''), message='non-empty')
                large = self.file('large', bytes(desktop.EXECUTABLES[name].max_file + 1))
                self.refused(option, large, message='file exceeds')

    def too_large(self, *rest):
        """Require a package over its encoded limit, which may be found after writing other objects."""
        result = self.cli(*rest)
        self.assertEqual(result.returncode, 1)
        self.assertIn('encoded object exceeds', result.stderr)
        self.assertFalse((self.out / 'manifest').exists())

    def test_large_executables(self):
        largest = bundle((1, 1, desktop.MAX_COMPOSITOR - 18), b'RMC1')
        self.assertEqual(len(largest), desktop.MAX_COMPOSITOR)
        for option, name, asset, data in (('--compositor', 'rbt-compositor', 'Composit.rbo', LARGE_COMPOSITOR),
                                          ('--compositor', 'rbt-compositor', 'Composit.rbo', largest),
                                          ('--gpu-worker', 'rbt-gpu-worker', 'worker.elf', LARGEST_WORKER)):
            with self.subTest(option, size=len(data)):
                path = self.file(asset, data)
                digest = package(name, (asset,), asset, data, version='7')[1]
                self.assertEqual(self.manifest(option, path), {name: digest})
                # The larger limits belong to the option, not to the package name.
                self.too_large(f'{name}:7:{path}')

    def test_desktop_art(self):
        art = {name: package(name, (), *asset, version='7')[1] for name, asset in ART.items()}
        self.assertEqual(self.manifest('--desktop-art', self.art()), art)
        policy = package('policy', (), 'policy.rbo', self.policy.read_bytes(), version='7')[1]
        worker = package('rbt-gpu-worker', ('worker.elf',), 'worker.elf', WORKER, version='7')[1]
        self.assertEqual(self.manifest(f'policy:7:{self.policy}', '--desktop-art', self.art(),
                                       '--gpu-worker', self.inputs['--gpu-worker']),
                         art | {'policy': policy, 'rbt-gpu-worker': worker})
        # The larger limit belongs to the option, not to the package name.
        self.too_large(f"rbt-art-prism:7:{self.art() / 'prism.rbta'}")

    def test_bad_desktop_art(self):
        option, path = '--desktop-art', self.art()
        self.refused(option, path, option, path, message=f'{option} may be given only once')
        self.refused(option, message=f'{option} requires a DIR')
        self.refused(option, '', message=f'{option} requires a DIR')
        self.refused(f'{option}={path}', message=f'use {option} DIR')
        self.refused(option, path, command='publish', message='expected NAME:VERSION:FILE')
        self.refused(option, path, f'rbt-art-prism:7:{self.policy}', message='duplicate package name')
        self.refused(option, self.art(None), message='prism.rbta')
        for label, data in BAD_ART.items():
            with self.subTest(label):
                message = 'file exceeds' if label == 'long' else 'not 1280x800 opaque BGRA pixels'
                self.refused(option, self.art(data), message=message)

    def test_encoded_object_limit(self):
        # Each file itself fits in 2 MiB, but its package does not.
        for option, data in (('--notes-rbo', bundle((1, 1, desktop.MAX_OBJECT - 18))),
                             ('--userspace', userspace(code=desktop.MAX_OBJECT - 16))):
            with self.subTest(option):
                self.assertEqual(len(data), desktop.MAX_OBJECT)
                self.too_large(option, self.file('full', data))


class ParsePackageTest(unittest.TestCase):
    """publish_desktop.parse_package, on packages that package-release would not write."""

    def parse(self, name, entrypoints, filename, data, **options):
        blob, digest = package(name, entrypoints, filename, data, **options)
        return desktop.parse_package(blob, name, '2', digest)

    def test_accepted(self):
        for _, name, asset, data, _, _ in KINDS:
            with self.subTest(name):
                self.assertEqual(self.parse(name, (asset,), asset, data), (asset, data, True))
        for name in (*(kind[1] for kind in KINDS), 'other'):
            with self.subTest(name, plain=True):
                self.assertEqual(self.parse(name, (), 'x.rbo', b'x'), ('x.rbo', b'x', False))

    def test_refused(self):
        for _, name, asset, data, bad, _ in KINDS:
            valid = dict(name=name, entrypoints=(asset,), filename=asset, data=data)
            cases = {
                'other package': dict(name='other'),
                'other executable package': dict(name=next(kind[1] for kind in KINDS if kind[1] != name)),
                'other asset': dict(filename='x.rbo'),
                'other entrypoint': dict(entrypoints=('x.rbo',)),
                'matching but wrong path': dict(entrypoints=('x.rbo',), filename='x.rbo'),
                'two entrypoints': dict(entrypoints=(asset, asset)),
                'dependency': dict(deps=(('dep', '1', '0' * 64),)),
                'trusted provenance': dict(provenance=1),
                **{label: dict(data=contents) for label, contents in bad.items()},
            }
            for label, changes in cases.items():
                with self.subTest(name, label=label), self.assertRaises(RuntimeError):
                    self.parse(**(valid | changes))
        with self.assertRaises(RuntimeError):  # A plain asset must be an .rbo file.
            self.parse('rbt-init', (), 'init.rbu', userspace())

    def test_size_limits(self):
        name, asset = 'rbt-compositor', 'Composit.rbo'
        # assertTrue, because assertEqual would print megabytes on failure.
        self.assertTrue(self.parse(name, (asset,), asset, LARGE_COMPOSITOR) == (asset, LARGE_COMPOSITOR, True))
        with self.assertRaisesRegex(RuntimeError, 'without an entrypoint exceeds'):
            self.parse(name, (), asset, LARGE_COMPOSITOR)
        with self.assertRaisesRegex(RuntimeError, 'Composit.rbo exceeds'):
            self.parse(name, (asset,), asset, bundle((1, 1, desktop.MAX_COMPOSITOR - 17), b'RMC1'))

    def test_desktop_art(self):
        name = 'rbt-art-prism'
        for other, (filename, data) in ART.items():
            self.assertTrue(self.parse(other, (), filename, data) == (filename, data, False))
        # The name alone changes nothing for an ordinary package.
        self.assertEqual(self.parse(name, (), 'x.rbo', b'x'), ('x.rbo', b'x', False))
        with self.assertRaisesRegex(RuntimeError, 'without an entrypoint exceeds'):
            self.parse(name, (), 'x.rbo', PRISM)
        valid = dict(name=name, entrypoints=(), filename='prism.rbta', data=PRISM)
        cases = {'entrypoint': dict(entrypoints=('prism.rbta',)), 'other package': dict(name='other'),
                 'other art': dict(filename='sumi.rbta'), 'trusted provenance': dict(provenance=1),
                 'dependency': dict(deps=(('dep', '1', '0' * 64),)),
                 **{label: dict(data=data) for label, data in BAD_ART.items()}}
        for label, changes in cases.items():
            with self.subTest(label), self.assertRaises(RuntimeError):
                self.parse(**(valid | changes))

    def test_desktop_art_set(self):
        art = {name: (filename, '0' * 64, False) for name, filename in desktop.DESKTOP_ART.items()}
        plain = {'rbt-art-prism': ('x.rbo', '0' * 64, False)}
        for assets in ({}, plain, art):
            desktop.check_art_set(assets)
        for assets in ({'rbt-art-sumi': art['rbt-art-sumi']}, art | plain):
            with self.assertRaisesRegex(RuntimeError, 'incomplete desktop art'):
                desktop.check_art_set(assets)

    def test_manifest_limits(self):
        def manifest(name, length):
            target, name = desktop.TARGET.encode(), name.encode()
            return b''.join((b'RBT-RELEASE:', struct.pack('<Iq', 1, 2), bytes([len(target)]), target,
                             struct.pack('<I', 1), bytes([len(name)]), name, b'\x012', b'0' * 64,
                             struct.pack('<I', length)))
        for name, mib in (('pkg-notes', 2), ('rbt-compositor', 9), ('rbt-gpu-worker', 9), ('rbt-init', 2),
                          ('rbt-art-prism', 4), ('other', 2)):
            with self.subTest(name):
                limit = mib << 20
                self.assertEqual(desktop.parse_manifest(manifest(name, limit), 2), [(name, '0' * 64, limit)])
                with self.assertRaisesRegex(RuntimeError, 'bad manifest entry'):
                    desktop.parse_manifest(manifest(name, limit + 1), 2)

    def test_manifest_versions(self):
        def manifest(name, version, length=100):
            return b''.join((b'RBT-RELEASE:', struct.pack('<Iq', 1, 2), b'\x0b', desktop.TARGET.encode(),
                             struct.pack('<I', 1), bytes([len(name)]), name.encode(),
                             bytes([len(version)]), version.encode(), b'0' * 64, struct.pack('<I', length)))
        for version in ('2', '1.4.0-rc.1+b7', 'a:b', '~' * 32):
            self.assertEqual(desktop.parse_packages(manifest('other', version), 2, indexed=True),
                             [desktop.Package('other', version, '0' * 64, 100)])
        for name, version in (('other', ''), ('other', '1/2'), ('other', '1\\2'), ('other', '1 2'), ('other', '1\n'),
                              ('other', '1' * 33), ('rbt-os.meta', '1'), ('..', '1')):
            with self.subTest(name, version=version), self.assertRaisesRegex(RuntimeError, 'bad manifest entry'):
                desktop.parse_packages(manifest(name, version), 2, indexed=True)
        with self.assertRaisesRegex(RuntimeError, 'bad manifest entry'):  # Version 1 stays strict.
            desktop.parse_manifest(manifest('other', '1.0'), 2)
        # Any name an app can have may need the larger limit; read_packages then holds it to its role.
        for name, mib in (('other', 9), ('pkg-notes', 2), ('rbt-init', 2), ('rbt-apps', 2), ('o.ther', 2)):
            with self.subTest(name):
                desktop.parse_packages(manifest(name, '1', mib << 20), 2, indexed=True)
                with self.assertRaisesRegex(RuntimeError, 'bad manifest entry'):
                    desktop.parse_packages(manifest(name, '1', (mib << 20) + 1), 2, indexed=True)

    def test_package_digest(self):
        for executable in (False, True):
            self.assertEqual(desktop.package_digest('a', '1.0', 'x', b'data', executable),
                             package('a', ('x',) if executable else (), 'x', b'data', version='1.0')[1])


class EnvelopeTest(unittest.TestCase):
    """publish_desktop.parse_envelope and check_image, on envelopes of both versions."""

    MANIFEST = b'manifest'
    IMAGE = bytes(2 * desktop.CHUNK) + b'tail'

    def parse(self, data):
        return desktop.parse_envelope(data, self.MANIFEST, 'g2')

    def check(self, data, image=IMAGE):
        desktop.check_image(self.parse(data), lambda i: image[i * desktop.CHUNK:(i + 1) * desktop.CHUNK], 'g2')

    def test_accepted(self):
        for version, size in ((1, 81), (2, 81 + 3 * 64)):
            data = boot_envelope(self.MANIFEST, self.IMAGE, version)
            self.assertEqual(len(data), size)
            self.assertEqual(self.parse(data).indexed, version == 2)
            self.check(data)

    def test_refused(self):
        def envelope(**options):
            return boot_envelope(self.MANIFEST, self.IMAGE, **options)

        full, tail = index_entry(bytes(desktop.CHUNK)), index_entry(b'tail')
        other = index_entry(b'other')
        for label, data in {
            'empty': b'',
            'magic': b'X' + envelope()[1:],
            'version 0': envelope(version=0),
            'version 3': envelope(version=3),
            'truncated v1': envelope(version=1)[:-1],
            'trailing v1': envelope(version=1) + b'\0',
            'v1 with an index': envelope(version=1, index=[full, full, tail]),
            'v2 without an index': envelope(index=[]),
            'truncated index': envelope()[:-1],
            'missing entry': envelope(index=[full, full]),
            'extra entry': envelope(index=[full, full, tail, other]),
            'no image': envelope(length=0),
            'large image': envelope(length=desktop.MAX_EFI + 1),
            'other manifest': boot_envelope(b'other', self.IMAGE),
            'one name, two packages': envelope(index=[full, full[:32] + other[32:], tail]),
            'one package, two names': envelope(index=[full, other[:32] + full[32:], tail]),
            'one entry, two lengths': envelope(index=[full, other, full]),
        }.items():
            with self.subTest(label), self.assertRaises(RuntimeError):
                self.parse(data)

    def test_wrong_image(self):
        full, tail, other = index_entry(bytes(desktop.CHUNK)), index_entry(b'tail'), index_entry(b'other')
        for label, last in {'chunk': other, 'raw digest': other[:32] + tail[32:],
                            'package digest': tail[:32] + other[32:]}.items():
            with self.subTest(label), self.assertRaisesRegex(RuntimeError, 'does not match its index entry'):
                self.check(boot_envelope(self.MANIFEST, self.IMAGE, index=[full, full, last]))
        for version in (1, 2):
            data = boot_envelope(self.MANIFEST, self.IMAGE, version)
            for image in (self.IMAGE[:-1], self.IMAGE[:-1] + b'x', b'x' + self.IMAGE[1:]):
                with self.subTest(version), self.assertRaises(RuntimeError):
                    self.check(data, image)


class CatalogTest(unittest.TestCase):
    """The app catalog, alone and against the packages of a release."""

    ONE, TWO = bundle((10, 4, 5)), bundle((20, 4, 5))

    def setUp(self):
        self.one = app_entry('one', self.ONE, 'One', 240, 180, 1)
        self.two = app_entry('two', self.TWO, 'Two', 1280, 800, 2, '0.1')
        self.notes = notes_entry(bundle())

    def test_codec(self):
        for entries in ([self.one], [self.one, self.two, self.notes], [self.two, self.one]):
            data, apps = catalog(*entries), [app_of(entry) for entry in entries]
            self.assertEqual(desktop.decode_catalog(data), apps)
            self.assertEqual(desktop.encode_catalog(apps), data)
        digests = set()
        for flags in range(4):
            data = catalog((*self.one[:-1], flags))
            app, = desktop.decode_catalog(data)
            self.assertEqual((app.mono, app.render), (bool(flags & 1), bool(flags & 2)))
            digests.add(desktop.sha256(data))
        self.assertEqual(len(digests), 4)

    def test_bad_catalogs(self):
        good, name, version, digest = catalog(self.one, self.two), *self.one[:3]
        cases = {'empty': b'', 'magic': b'RBA2' + good[4:], 'truncated': good[:-1], 'trailing': good + b'\0',
                 'no apps': catalog(), 'duplicate': catalog(self.one, self.one),
                 'seven apps': catalog(*((f'a{i}', *self.one[1:]) for i in range(7)))}
        for flags in (4, 7, 0x80, 0xFF):
            cases[f'flags {flags}'] = catalog((*self.one[:-1], flags))
        for bad in ('', '-a', '_a', 'a.b', 'rbt-one', 'a' * 57):
            cases[f'id {bad}'] = catalog((bad, *self.one[1:]))
        for bad in ('', 'a:b', 'a\n', 'a' * 33):
            cases[f'label {bad!r}'] = catalog((name, version, digest, bad, 400, 300, 0))
        for size in ((239, 300), (1281, 300), (400, 179), (400, 801)):
            cases[f'size {size}'] = catalog((name, version, digest, 'One', *size, 0))
        cases['version'] = catalog((name, '1/2', *self.one[2:]))
        cases['digest'] = catalog((name, version, 'A' * 64, *self.one[3:]))
        for label, data in cases.items():
            with self.subTest(label), self.assertRaises((RuntimeError, ValueError)):
                desktop.decode_catalog(data)

    def read(self, *parts, indexed=True):
        """Read a release of these parts: name, entrypoints, file name, contents and version."""
        packages, blobs = [], {}
        for name, entrypoints, filename, data, version in sorted(parts):
            blobs[name], digest = package(name, entrypoints, filename, data, version=version)
            packages.append(desktop.Package(name, version, digest, len(blobs[name])))
        return desktop.read_packages(packages, lambda found: blobs[found.name], indexed)

    def test_release(self):
        def app(entry, data):
            return entry[0], ('app.rbo',), 'app.rbo', data, entry[1]

        def listing(*entries, **changes):
            data = catalog(*entries)
            part = dict(name='rbt-apps', entrypoints=(), filename='apps.bin', data=data, version=content(data))
            return tuple((part | changes).values())

        one, two, notes = app(self.one, self.ONE), app(self.two, self.TWO), app(self.notes, bundle())
        plain = ('plain', (), 'x.rbo', b'x', '1.0')
        entries = self.two, self.one, self.notes
        assets, apps = self.read(one, two, notes, plain, listing(*entries))
        self.assertEqual(apps, [app_of(entry) for entry in entries])
        self.assertEqual({name for name, (_, _, executable) in assets.items() if executable}, {'one', 'two', 'pkg-notes'})
        self.assertEqual(self.read(plain), ({'plain': ('x.rbo', desktop.sha256(b'x'), False)}, []))

        def as_notes(**changes):
            fields = dict(label='Notes', width=540, height=380, flags=0) | changes
            return *self.notes[:3], *fields.values()

        for label, parts in {
            'app without a catalog': [one],
            'Notes without a catalog': [notes],
            'app not listed': [one, two, listing(self.one)],
            'Notes not listed': [one, notes, listing(self.one)],
            'listed but absent': [one, listing(self.one, self.two)],
            'listed but plain': [(*one[:1], (), *one[2:]), listing(self.one)],
            'plain with its exact ref listed': [plain, listing(
                ('plain', '1.0', package('plain', (), 'x.rbo', b'x', version='1.0')[1], 'Plain', 400, 300, 0))],
            'other version': [one, listing(app_entry('one', self.ONE, 'One', 240, 180, 1, 'other'))],
            'other contents': [one, listing(app_entry('one', self.TWO, 'One', 240, 180, 1, self.one[1]))],
            'other app under its digest': [one, two, listing(self.one, (*self.two[:2], self.one[2], *self.two[3:]))],
            'Notes first': [one, notes, listing(self.notes, self.one)],
            'Notes label': [notes, listing(as_notes(label='Other'))],
            'Notes size': [notes, listing(as_notes(width=541))],
            'Notes render': [notes, listing(as_notes(flags=2))],
            'catalog version': [one, listing(self.one, version='1')],
            'catalog entrypoint': [one, listing(self.one, entrypoints=('apps.bin',))],
            'catalog path': [one, listing(self.one, filename='Apps.bin')],
            'plain package as catalog': [listing(self.one, filename='x.rbo')],
        }.items():
            with self.subTest(label), self.assertRaises(RuntimeError):
                self.read(*parts)
        # A listed package must be an app, whatever else is signed.
        image = ('one', ('app.rbo',), 'app.rbo', COMPOSITOR, '1')
        with self.assertRaisesRegex(RuntimeError, 'not an RBP1 file'):
            self.read(image, listing(app_entry('one', COMPOSITOR, 'One', 400, 300, version='1')))
        # Version 1 has no catalog, so it neither needs nor accepts one.
        self.assertEqual(self.read(notes, indexed=False)[1], [])
        for parts in ([one], [one, listing(self.one)], [notes, listing(self.notes)]):
            with self.assertRaises(RuntimeError):
                self.read(*parts, indexed=False)


class PublishDesktopTest(Fixture):
    """publish_desktop.py, with its fixed paths in the temporary directory."""

    def setUp(self):
        super().setUp()
        releases = self.root / 'releases'
        self.patch(mock.patch.multiple(
            desktop, SHARE=self.root, KEYS=self.keys, RELEASES=releases, GENERATIONS=releases / 'generations',
            CURRENT=releases / 'current', BOOTSTRAP=self.root / 'bootstrap.sha256'))
        self.use_build()

    def main(self, *args):
        """Run the command line; return its output, or raise SystemExit."""
        output = io.StringIO()
        with mock.patch('sys.argv', ['publish_desktop.py', *map(str, args)]), \
                redirect_stdout(output), redirect_stderr(io.StringIO()):
            desktop.main()
        return output.getvalue()

    def publish(self, generation, *args, tag=None):
        """Publish with an EFI of its own, or with that of generation `tag`."""
        image = self.file(f'{generation}.efi', efi(generation if tag is None else tag))
        bootstrap = ['--bootstrap-sha256', '0' * 64] if generation == 2 else []
        return self.main('publish', generation, image, '--sha256', desktop.sha256(image.read_bytes()),
                         *bootstrap, *args)

    def refused(self, code, *args):
        """Require generation 2 to be refused: by argparse if `code` is 2, else with `code` in the message."""
        with self.assertRaises(SystemExit) as caught:
            self.publish(2, *args)
        if code == 2:
            self.assertEqual(caught.exception.code, 2)
        else:
            self.assertIn(code, str(caught.exception.code))
        self.assertFalse(os.path.lexists(desktop.CURRENT))

    def release(self, generation):
        return desktop.Release(desktop.GENERATIONS / str(generation), generation)

    def test_publish_and_verify(self):
        self.publish_and_verify(legacy=False)

    def test_publish_and_verify_legacy(self):
        self.publish_and_verify(legacy=True)

    def publish_and_verify(self, legacy):
        app = self.file('app.rbo', bundle())
        policy = ['--asset', f'policy:{self.policy}']
        plain = {'policy': ('policy.rbo', desktop.sha256(self.policy.read_bytes()), False)}
        releases, every_arg, every_asset, every_text = [], policy, plain, ''
        for option, name, asset, data, _, _ in KINDS:
            args, digest = [option, self.inputs[option]], desktop.sha256(data)
            assets, suffix = {name: (asset, digest, True)}, f' executable={name}:{digest}'
            releases.append((args, assets, suffix))
            # Given in reverse, but always reported in name order.
            every_arg, every_asset, every_text = args + every_arg, every_asset | assets, every_text + suffix
        releases.append((every_arg, every_asset, every_text))
        releases.append(([*policy, *(arg for kind in KINDS for arg in ('--asset', f'{kind[1]}:{app}'))],
                         plain | {kind[1]: ('app.rbo', desktop.sha256(bundle()), False) for kind in KINDS}, ''))
        for generation, (args, assets, suffix) in enumerate(releases, 2):
            apps = []
            if legacy:
                args = ['--legacy-boot', *args]
            elif assets.get('pkg-notes', (None, None, False))[2]:
                apps = [app_of(notes_entry(bundle()))]
                listed = catalog(notes_entry(bundle()))
                assets = assets | {'rbt-apps': ('apps.bin', desktop.sha256(listed), False)}
            line = (f'generation={generation} packages={len(assets)} '
                    f'efi={desktop.sha256(efi(generation))}{suffix}\n')
            self.assertEqual(self.publish(generation, *args), f'published {line}')
            self.assertEqual(self.main('verify', generation), f'verified {line}')
            release = self.release(generation)
            self.assertEqual((release.assets, release.apps, release.indexed), (assets, apps, not legacy))
            self.assertEqual({name: version for name, (version, _) in release.refs.items()},
                             {name: str(generation) if legacy else digest[:24]
                              for name, (_, digest, _) in assets.items()})

    def test_apps_and_versions(self):
        folder = self.root / 'a:b'
        folder.mkdir()
        zeta, alpha = bundle((30, 4, 5)), bundle((1, 1, desktop.MAX_OBJECT), b'RBP1')  # Over 2 MiB.
        files = {folder / 'zeta:1.rbo': zeta, folder / 'alpha.rbo': alpha, folder / 'policy.rbo': self.policy.read_bytes()}
        for path, data in files.items():
            path.write_bytes(data)
        zeta_file, alpha_file, policy_file = files
        args = ['--app', f'zeta:Zeta:320:240:mono+render:{zeta_file}', '--notes-rbo', self.inputs['--notes-rbo'],
                '--package-version', 'zeta:2.1-rc:1', '--app', f'Alpha_2:Alpha & co:1280:800:sans+render:{alpha_file}',
                '--asset', f'policy:{policy_file}', '--package-version', 'policy:1.0']
        entries = [app_entry('zeta', zeta, 'Zeta', 320, 240, 3, '2.1-rc:1'),
                   app_entry('Alpha_2', alpha, 'Alpha & co', 1280, 800, 2), notes_entry(bundle())]
        data = catalog(*entries)
        self.assertIn(' packages=5 ', self.publish(2, *args))
        self.assertIn(' packages=5 ', self.main('verify', 2))
        first = self.release(2)
        self.assertEqual(first.apps, [app_of(entry) for entry in entries])
        self.assertEqual(first.refs, {
            **{name: (version, digest) for name, version, digest, *_ in entries},
            'policy': ('1.0', package('policy', (), 'policy.rbo', self.policy.read_bytes(), version='1.0')[1]),
            'rbt-apps': (content(data), package('rbt-apps', (), 'apps.bin', data, version=content(data))[1])})
        for path, original in files.items():
            self.assertTrue(path.read_bytes() == original, f'{path} changed')

        # Order and a render request change the catalog and nothing else.
        plain = [arg.replace('mono+render', 'mono') if isinstance(arg, str) else arg for arg in args]
        self.publish(3, *plain, tag=2)
        self.publish(4, *args[6:8], *args[:6], *args[8:], tag=2)
        for generation, order in ((3, ['zeta', 'Alpha_2', 'pkg-notes']), (4, ['Alpha_2', 'zeta', 'pkg-notes'])):
            release = self.release(generation)
            self.assertEqual([app.name for app in release.apps], order)
            self.assertEqual({name for name in first.refs if first.refs[name] != release.refs[name]}, {'rbt-apps'})
        self.assertFalse(self.release(3).apps[0].render)

    def test_repeated_efi(self):
        def fails(message, generation, *args):
            with self.assertRaises(SystemExit) as caught:
                self.publish(generation, *args, tag=2)
            self.assertIn(message, str(caught.exception.code))
            self.assertEqual(desktop.current_generation(), generation - 1)

        policy, notes = ['--asset', f'policy:{self.policy}'], ['--notes-rbo', self.inputs['--notes-rbo']]
        self.publish(2, *policy)
        fails('generation 2 already has this EFI and these packages', 3, *policy)
        fails('generation 2 already has this EFI', 3, '--legacy-boot', *notes)
        self.publish(3, *policy, *notes, tag=2)
        fails('generation 2 already has this EFI and these packages', 4, *policy)
        fails('generation 3 already has this EFI and these packages', 4, *notes, *policy)
        self.publish(4, *policy, '--package-version', 'policy:2', tag=2)
        self.publish(5, '--legacy-boot', *policy)  # The other version may follow, with an EFI of its own.
        self.assertFalse(self.release(5).indexed)

    def test_bootstrap_efi(self):
        image = self.file('bootstrap.efi', efi(9))
        digest = desktop.sha256(image.read_bytes())
        for mode in ([], ['--legacy-boot']):
            with self.assertRaises(SystemExit) as caught:
                self.main('publish', 2, image, '--sha256', digest, '--bootstrap-sha256', digest, *mode,
                          '--asset', f'policy:{self.policy}')
            self.assertIn('bootstrap generation already has this EFI', str(caught.exception.code))

    def test_tampered(self):
        """Every signed file, object and chunk is covered by verify."""
        self.publish(2, '--notes-rbo', self.inputs['--notes-rbo'])
        root = desktop.GENERATIONS / '2'
        paths = [root / name for name in ('manifest', 'manifest.sig', 'boot.manifest', 'boot.sig', 'boot/0')]
        for path in paths + sorted((root / 'objects').iterdir()):
            data = path.read_bytes()
            for label, bad in {'changed': data[:-1] + bytes([data[-1] ^ 1]), 'longer': data + b'\0'}.items():
                with self.subTest(path.relative_to(root), label=label):
                    path.write_bytes(bad)
                    with self.assertRaises(SystemExit) as caught:
                        self.main('verify', 2)
                    self.assertIn('error: ', str(caught.exception.code))
            path.write_bytes(data)
        self.main('verify', 2)

    def test_bad_apps(self):
        path = self.file('app.rbo', bundle())

        def app(name='one', fields='One:400:300:mono'):
            return ['--app', f'{name}:{fields}:{path}']

        for message, args in (
                ('expected ID:LABEL', ['--app', f'one:400:300:mono:{path}']),
                ('expected ID:LABEL', ['--app', 'one:One:400:300:mono:']),
                ('published by --notes-rbo', app('pkg-notes')),
                ('reserved app ID', app('rbt-init')),
                ('reserved app ID', app('')),
                ('reserved app ID', app('o.ne')),
                ('invalid app label', app(fields=':400:300:mono')),
                ('invalid app label', app(fields='a' * 33 + ':400:300:mono')),
                ('invalid app size', app(fields='One:239:300:mono')),
                ('invalid app size', app(fields='One:400:801:mono')),
                ('invalid app size', app(fields='One:+400:300:mono')),
                *(('app font must be', app(fields=f'One:400:300:{font}'))
                  for font in ('', 'serif', 'render', '+render', 'mono+render+render', 'sans+gpu', 'Mono')),
                ('duplicate app ID', app() + app()),
                ('both name one', app() + ['--asset', f'one:{self.policy}']),
                ('more than 6 apps', sum((app(f'a{i}') for i in range(7)), [])),
                ('more than 6 apps', sum((app(f'a{i}') for i in range(6)), ['--notes-rbo', path])),
                ('reserved', ['--asset', f'rbt-apps:{self.policy}']),
                ('reserved', ['--asset', f'rbt-os.meta:{self.policy}']),
                ('No such file', ['--app', f'one:One:400:300:mono:{self.root}/absent'])):
            with self.subTest(args=args):
                self.refused(message, *args)
        self.refused(2, '--app')
        for label, data in bad_bundles(b'RBP1', b'RMC1').items():
            with self.subTest(label):
                self.refused('RBP1', '--app', f"one:One:400:300:mono:{self.file('bad', data)}")
        large = self.file('large', bytes(desktop.MAX_APP + 1))
        self.refused('size is not in', '--app', f'one:One:400:300:mono:{large}')

    def test_bad_versions(self):
        policy = ['--asset', f'policy:{self.policy}']
        for message, versions in (
                ('expected NAME:VERSION', ['policy']), ('expected NAME:VERSION', ['policy:']),
                ('expected NAME:VERSION', ['policy:1/2']), ('expected NAME:VERSION', ['policy:' + '1' * 33]),
                ('only once for policy', ['policy:1', 'policy:1']),
                ('no option given here', ['pkg-notes:1']), ('no option given here', ['rbt-apps:1']),
                ('cannot hold a colon', ['policy:1:2'])):
            with self.subTest(versions=versions):
                self.refused(message, *policy, *(arg for version in versions for arg in ('--package-version', version)))
        self.refused('no option given here', '--notes-rbo', self.inputs['--notes-rbo'], '--package-version', 'rbt-apps:1')
        self.refused(2, *policy, '--package-version')
        self.refused(2, *policy, '--legacy-boot', '--legacy-boot')
        self.refused(2, *policy, '--legacy-boot', '--package-version', 'policy:1')
        self.refused(2, '--legacy-boot', '--app', f"one:One:400:300:mono:{self.inputs['--notes-rbo']}")

    def test_large_compositor(self):
        path = self.file('large.rmc', LARGE_COMPOSITOR)
        line = (f'generation=2 packages=1 efi={desktop.sha256(efi(2))} '
                f'executable=rbt-compositor:{desktop.sha256(LARGE_COMPOSITOR)}\n')
        self.assertEqual(self.publish(2, '--compositor', path), f'published {line}')
        self.assertEqual(self.main('verify', 2), f'verified {line}')

    def test_desktop_art(self):
        digest = desktop.sha256(WORKER)
        line = f'generation=2 packages=5 efi={desktop.sha256(efi(2))} executable=rbt-gpu-worker:{digest}\n'
        self.assertEqual(self.publish(2, '--desktop-art', self.art(), '--asset', f'policy:{self.policy}',
                                      '--gpu-worker', self.inputs['--gpu-worker']), f'published {line}')
        self.assertEqual(self.main('verify', 2), f'verified {line}')
        self.assertEqual(desktop.Release(desktop.GENERATIONS / '2', 2).assets, {
            'policy': ('policy.rbo', desktop.sha256(self.policy.read_bytes()), False),
            'rbt-gpu-worker': ('worker.elf', digest, True),
            **{name: (filename, desktop.sha256(data), False) for name, (filename, data) in ART.items()}})
        # Art alone is enough for a release.
        self.assertIn(' packages=3 ', self.publish(3, '--desktop-art', self.art()))

    def test_bad_desktop_art(self):
        option, path = '--desktop-art', self.art()
        self.refused(2, option)
        self.refused(2, option, '')
        self.refused(2, option, path, option, path)
        self.refused('both name rbt-art-prism', option, path, '--asset', f'rbt-art-prism:{self.policy}')
        self.refused('prism.rbta', option, self.art(None))
        for label, data in BAD_ART.items():
            with self.subTest(label):
                message = 'size is not in' if label == 'long' else 'not 1280x800 opaque BGRA pixels'
                self.refused(message, option, self.art(data))

    def test_bad_arguments(self):
        self.refused(2)
        for option, name, *_ in KINDS:
            with self.subTest(option):
                path = self.inputs[option]
                self.refused(2, option)
                self.refused(2, option, path, option, path)
                self.refused(2, option[:-1], path)
                self.refused(f'both name {name}', option, path, '--asset', f'{name}:{self.policy}')
        self.refused('expected NAME:FILE.rbo', '--asset', f"rbt-init:{self.inputs['--userspace']}")

    def test_bad_contents(self):
        for option, name, _, _, bad, magic in KINDS:
            for label, data in bad.items():
                with self.subTest(option, label=label):
                    self.refused(magic, option, self.file('bad', data))
            with self.subTest(option, label='size'):
                large = self.file('large', bytes(desktop.EXECUTABLES[name].max_file + 1))
                self.refused('size is not in', option, large)


class InstalledFixtureTest(Fixture):
    """How test_installed_boot.py publishes and validates its releases. Nothing is booted."""

    def setUp(self):
        super().setUp()
        self.use_build()
        self.image = self.file('desktop.efi', bytes(2 * desktop.CHUNK) + efi(1))

    def fixture(self):
        out = Path(tempfile.mkdtemp(dir=self.root))
        for role in desktop.ROLES:
            shutil.copyfile(self.keys / f'{role}.pub', out / f'{role}.pub')
        return out

    def publish(self, out, generation, *extra, version=None, userspace_file=None, indexed=True):
        args = ['--notes-rbo', self.inputs['--notes-rbo'],
                '--userspace', userspace_file or self.inputs['--userspace'], *extra]
        if indexed:
            args += ['--package-version', f'pkg-notes:{version or generation}']
        return installed.publish(out, self.keys, generation, self.image, *args, indexed=indexed)

    def app(self, label='One', font='mono+render'):
        return '--app', f"one:{label}:400:300:{font}:{self.inputs['--notes-rbo']}"

    def test_generations(self):
        out = self.fixture()
        first, second = (self.publish(out, generation, *self.app()) for generation in (1, 2))
        loaded = installed.load_generations(out)
        self.assertEqual((loaded.generation, loaded.indexed, loaded.closure), (1, True, first.closure))
        ours, theirs = installed.package_objects(first), installed.package_objects(second)
        self.assertEqual(ours.keys(), {'one', 'pkg-notes', 'rbt-apps', 'rbt-init'})
        self.assertEqual({name for name in ours if ours[name] != theirs[name]}, {'pkg-notes', 'rbt-apps'})
        _, apps = installed.load_packages(second)
        self.assertEqual(apps, [app_of(app_entry('one', bundle(), 'One', 400, 300, 3)),
                                app_of(notes_entry(bundle(), version='2'))])

    def test_explicit_notes_version(self):
        out = self.fixture()
        for generation in (1, 2):
            self.publish(out, generation, version='1.5')
        packages = installed.release_packages(installed.load_generations(out))
        self.assertEqual({package.name: package.version for package in packages}['pkg-notes'], '1.5')

    def test_other_differences(self):
        other = self.file('other.rbu', userspace(code=10))
        for label, first, second in (
                ('userspace', {}, dict(userspace_file=other)),
                ('app label', dict(extra=self.app()), dict(extra=self.app(label='Two'))),
                ('app render', dict(extra=self.app()), dict(extra=self.app(font='mono'))),
                ('app only in g2', {}, dict(extra=self.app())),
                ('unexpected package', *[dict(extra=(f'policy:1:{self.policy}',))] * 2),
                ('envelope', {}, dict(indexed=False))):
            with self.subTest(label):
                out = self.fixture()
                for generation, options in ((1, first), (2, second)):
                    options = dict(options)
                    self.publish(out, generation, *options.pop('extra', ()), **options)
                with self.assertRaises(RuntimeError):
                    installed.load_generations(out)

    def test_legacy(self):
        out = self.fixture()
        for generation in (1, 2):
            release = self.publish(out, generation, indexed=False)
            self.assertFalse(release.indexed)
            self.assertEqual({package.version for package in installed.release_packages(release)}, {str(generation)})
        self.assertEqual(installed.package_objects(installed.load_generations(out)).keys(), {'pkg-notes', 'rbt-init'})

    def test_tampered(self):
        for indexed in (False, True):
            out = self.fixture()
            self.publish(out, 1, indexed=indexed)
            root = out / 'g1'
            for name, message in (('manifest', 'bad signature'), ('manifest.sig', 'bad signature'),
                                  ('boot.manifest', 'bad signature'), ('boot.sig', 'bad signature'),
                                  ('boot/1', 'does not match its index entry' if indexed else 'do not match')):
                with self.subTest(name, indexed=indexed):
                    data = (root / name).read_bytes()
                    (root / name).write_bytes(data[:-1] + bytes([data[-1] ^ 1]))
                    with self.assertRaisesRegex(RuntimeError, message):
                        installed.BootRelease(root, 1)
                    (root / name).write_bytes(data)
            installed.BootRelease(root, 1)
            with self.assertRaisesRegex(RuntimeError, 'wrong boot release'):
                installed.BootRelease(root, 2)
            for role, other in (('package', 'boot'), ('boot', 'package')):  # Swapped, not equal, keys.
                shutil.copyfile(self.keys / f'{role}.pub', out / f'{other}.pub')
            with self.assertRaisesRegex(RuntimeError, 'bad signature'):
                installed.BootRelease(root, 1)


if __name__ == '__main__':
    unittest.main()
