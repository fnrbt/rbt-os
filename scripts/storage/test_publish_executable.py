#!/usr/bin/env python3
"""Check that only the options for executables make a published package executable, and --desktop-art.

    python3 scripts/storage/test_publish_executable.py

Needs .NET 10 and OpenSSL 3. Build output, throwaway keys and releases all live in temporary
directories: publish_desktop's fixed paths are redirected there, so real keys and releases are
never opened.
"""
from contextlib import redirect_stderr, redirect_stdout
from pathlib import Path
from unittest import mock
import io
import itertools
import os
import struct
import subprocess
import tempfile
import unittest
import zlib

import publish_desktop as desktop

DOTNET_RUN = ['dotnet', 'run', '--project', 'tools/package-release', '--']
real_run = subprocess.run
DLL = None


def setUpModule():
    global DLL
    unittest.addModuleCleanup(os.umask, os.umask(0o077))
    build = tempfile.TemporaryDirectory()
    unittest.addModuleCleanup(build.cleanup)
    real_run(['dotnet', 'build', 'tools/package-release/package-release.fsproj', '--artifacts-path', build.name,
              '-o', f'{build.name}/host', '--nologo', '-v:q'], cwd=desktop.REPO, check=True)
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

    def art(self, prism=PRISM):
        """Create a --desktop-art directory with this prism.rbta, or without one if it is None."""
        directory = Path(tempfile.mkdtemp(dir=self.root))
        (directory / 'art-credits.txt').write_text('ignored')
        for filename, data in (ART | {'rbt-art-prism': ('prism.rbta', prism)}).values():
            if data is not None:
                (directory / filename).write_bytes(data)
        return directory


class PackageReleaseTest(Fixture):
    """tools/package-release publish-boot."""

    def cli(self, *rest, generation='7', command='publish-boot'):
        self.out = Path(tempfile.mkdtemp(dir=self.root)) / 'release'
        keys = [self.keys / 'package.pem']
        image = []
        if command == 'publish-boot':
            keys.append(self.keys / 'boot.pem')
            image.append(self.file('desktop.efi', efi(0)))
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


class PublishDesktopTest(Fixture):
    """publish_desktop.py, with its fixed paths in the temporary directory."""

    def setUp(self):
        super().setUp()
        releases = self.root / 'releases'
        patch = mock.patch.multiple(
            desktop, SHARE=self.root, KEYS=self.keys, RELEASES=releases, GENERATIONS=releases / 'generations',
            CURRENT=releases / 'current', BOOTSTRAP=self.root / 'bootstrap.sha256')
        patch.start()
        self.addCleanup(patch.stop)

        def run(args, **options):  # Use the build in the temporary directory, not the one in the checkout.
            if args[:len(DOTNET_RUN)] == DOTNET_RUN:
                args = ['dotnet', DLL, *args[len(DOTNET_RUN):]]
            return real_run(args, **options)
        patch = mock.patch.object(subprocess, 'run', run)
        patch.start()
        self.addCleanup(patch.stop)

    def main(self, *args):
        """Run the command line; return its output, or raise SystemExit."""
        output = io.StringIO()
        with mock.patch('sys.argv', ['publish_desktop.py', *map(str, args)]), \
                redirect_stdout(output), redirect_stderr(io.StringIO()):
            desktop.main()
        return output.getvalue()

    def publish(self, generation, *args):
        image = self.file(f'{generation}.efi', efi(generation))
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

    def test_publish_and_verify(self):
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
            line = (f'generation={generation} packages={len(assets)} '
                    f'efi={desktop.sha256(efi(generation))}{suffix}\n')
            self.assertEqual(self.publish(generation, *args), f'published {line}')
            self.assertEqual(self.main('verify', generation), f'verified {line}')
            release = desktop.Release(desktop.GENERATIONS / str(generation), generation)
            self.assertEqual(release.assets, assets)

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


if __name__ == '__main__':
    unittest.main()
