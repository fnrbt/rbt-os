#!/usr/bin/env python3
"""KVM: move a version 1 installed disk from conventional to executable packages, and back.

1. On a build host with .NET 10, OpenSSL, dosfstools and mtools, create the fixture
   (OUT must not exist):
     python3 scripts/storage/test_v1_transition.py prepare SELECTOR EFI1 EFI2 EFI3 ASSET_DIR NOTES3 INIT3 OUT
   OUT gets disk.raw (963 MiB, EFI1 installed as generation 1), package.pub and boot.pub, notes.rbo
   (the seed, from ASSET_DIR) and two signed releases:
     g2/  EFI2 with home.rbo, notes.rbo and studio.rbo from ASSET_DIR as the plain packages
          home, notes and studio
     g3/  EFI3 with the executable packages pkg-notes (NOTES3) and rbt-init (INIT3)
   The three EFI images must differ, and so must the two Notes bundles. The signing keys are
   made for this fixture and only ever exist in a temporary directory that is removed.
2. Ship this checkout's scripts/ and harness/hv/ and OUT to the KVM host.
3. There (needs KVM, QEMU, Python 3.11 and Pillow, not .NET):
     python3 scripts/storage/test_v1_transition.py run OUT [--lock PATH]
   OVMF, QEMU_BIN and WORKDIR work as in test_package_boot.py. --lock holds an exclusive flock
   on PATH during each boot, and releases it between boots.

A version 1 disk cannot authorize native code from a signed release, so every generation starts
Notes from the same seed, as pkg-notes@1.0.0. Generation 3 must do so too, although its own
release holds a newer pkg-notes. Notes data must survive the update and the rollback.

Every boot is cold and shares one private copy of the disk; OUT is never modified.
"""
from contextlib import contextmanager
from pathlib import Path
import argparse
import fcntl
import hashlib
import os
import re
import shutil
import signal
import sys

from installed_disk import PENDING, STABLE, build, read_state
from publish_desktop import parse_manifest, parse_package
from test_installed_boot import (PERSISTENT, BootRelease, boot, check_installed, check_started, new_fixture,
                                 package_objects, private_copy, publish, regular)
from test_package_boot import check, host_files

DISK_BYTES = 963 << 20  # The whole version 1 disk.
ASSETS = ('home', 'notes', 'studio')
INPUTS = ('package.pub', 'boot.pub', 'notes.rbo')
SEED_VERSION = '1.0.0'  # What DesktopHome stages the seed as.
SHAPES = {  # Generation -> package name -> (asset, executable)
    2: {name: (f'{name}.rbo', False) for name in ASSETS},
    3: {'pkg-notes': ('app.rbo', True), 'rbt-init': ('init.rbu', True)},
}
DIGEST_CHARS = 12  # PkgAppHost prints this much of the package digest.
NOTES_DIGEST = re.compile(r'\[PKG-APP\] dynamic \.rbo ready sha256=([0-9a-f]*) gen=\d+ blocks=64\n')


# ---- fixture ----------------------------------------------------------------

def notes_digest(version, data):
    """Return the canonical digest of pkg-notes@`version` holding `data`, as in Packages.fs."""
    def framed(part):
        return len(part).to_bytes(4, 'little') + part

    none, one = (count.to_bytes(4, 'little') for count in (0, 1))
    return hashlib.sha256(b''.join((
        framed(b'RBTPKG1'), framed(b'pkg-notes'), framed(version.encode('ascii')),
        none,                         # dependencies
        one, framed(b'app.rbo'),      # entrypoints
        one, framed(b'app.rbo'), framed(data)))).hexdigest()


def load_packages(release):
    """Return {package name: contents}, requiring exactly the packages in SHAPES."""
    package_objects(release)  # The manifest must list exactly the objects present.
    generation, shape, contents = release.generation, {}, {}
    for name, digest, length in parse_manifest(release.files['/manifest'], generation):
        blob = release.files[f'/objects/{digest}']
        check(len(blob) == length, f'g{generation}: {name} has the wrong object length')
        asset, contents[name], executable = parse_package(blob, name, str(generation), digest)
        shape[name] = asset, executable
    check(shape == SHAPES[generation], f'g{generation}: packages are {shape}, expected {SHAPES[generation]}')
    return contents


def load_fixture(out):
    """Validate a fixture. Return its releases by generation and the contents of all their packages."""
    for name in INPUTS:
        regular(out / name)
    disk = regular(out / 'disk.raw')
    size = disk.stat().st_size
    check(size == DISK_BYTES, f'{disk}: size is {size} bytes, expected {DISK_BYTES} (963 MiB)')
    check_installed(disk)

    releases = {generation: BootRelease(out / f'g{generation}', generation) for generation in SHAPES}
    images = {read_state(disk).slots[0].digest, *(release.digest for release in releases.values())}
    check(len(images) == 3, f'{out}: the three generations must carry different EFI images')

    contents = {**load_packages(releases[2]), **load_packages(releases[3])}  # No name is in both.
    seed, notes = (out / 'notes.rbo').read_bytes(), contents['pkg-notes']
    check(contents['notes'] == seed, f'{out}: the seed is not the Notes bundle of generation 2')
    check(notes != seed, f'{out}: generation 3 has the same Notes bundle as the seed')
    # Prove notes_digest on a package that the real publisher encoded.
    check(package_objects(releases[3])['pkg-notes'] == f'/objects/{notes_digest("3", notes)}',
          f'{out}: notes_digest disagrees with the published pkg-notes')
    return releases, contents


def prepare(selector, efis, assets, notes, userspace, out):
    selector, notes, userspace, *efis = (
        regular(path.absolute()) for path in (selector, notes, userspace, *efis))
    sources = {name: regular(assets.absolute() / f'{name}.rbo') for name in ASSETS}
    seed = sources['notes']
    images = [hashlib.sha256(efi.read_bytes()).digest() for efi in efis]
    check(len(set(images)) == 3, 'EFI1, EFI2 and EFI3 must all have different contents')
    check(notes.read_bytes() != seed.read_bytes(), f'NOTES3 has the same contents as {seed}')

    out = out.absolute()
    with new_fixture(out) as keys:
        shutil.copyfile(seed, out / 'notes.rbo')
        build(out / 'disk.raw', selector, efis[0])
        publish(out, keys, 2, efis[1], *(f'{name}:2:{path}' for name, path in sources.items()))
        publish(out, keys, 3, efis[2], '--notes-rbo', notes, '--userspace', userspace)

        releases, contents = load_fixture(out)
        installed = [read_state(out / 'disk.raw').slots[0].digest, releases[2].digest, releases[3].digest]
        check(installed == images, 'a generation carries the wrong EFI image')
        for name, path in {**sources, 'pkg-notes': notes, 'rbt-init': userspace}.items():
            check(contents[name] == path.read_bytes(), f'package {name} does not hold {path}')


# ---- run --------------------------------------------------------------------

@contextmanager
def locked(path):
    """Hold an exclusive flock on `path`, if there is one."""
    if path is None:
        yield
        return
    with path.open('a') as file:  # Closing the file releases the lock.
        fcntl.flock(file, fcntl.LOCK_EX)
        yield


def check_seed_started(serial, digest, version):
    """Require exactly one Notes start, from the package `digest`.

    `version` is what the firmware must report, or None for firmware without a version marker.
    """
    log = serial.read_bytes().decode('ascii', 'replace').replace('\r', '')
    found = NOTES_DIGEST.findall(log)
    check(found == [digest[:DIGEST_CHARS]],
          f'{serial.stem}: Notes started from packages {found}, expected only {digest[:DIGEST_CHARS]}')
    if version is None:
        check('[PKG-VERSION]' not in log, f'{serial.stem}: unexpected Notes version marker')
    else:
        check_started(serial, version)


def run(out, lock=None):
    out = out.absolute()
    lock = lock.absolute() if lock else None  # boot changes the working directory.
    releases, contents = load_fixture(out)
    digest = notes_digest(SEED_VERSION, contents['notes'])
    host_files()

    with private_copy(out / 'disk.raw', out, INPUTS) as root:
        def step(label, *args, **options):
            with locked(lock):
                return boot(root, label, *args, demo_probe=False, **options)

        def notes(label, active, high, record, version=None):
            """Start Notes offline and click its counter. Return the card before and after."""
            cards = step(label, active, [(0, high, 'ready')], record,
                         marker=PERSISTENT, notes=label, click=True)
            report(label, active, version, cards)
            return cards

        def report(label, active, version, cards):
            check_seed_started(root / f'{label}.log', digest, version)
            shown = ' -> '.join(hashlib.sha256(card).hexdigest()[:DIGEST_CHARS] for card in cards)
            print(f'   Notes: generation={active} package=pkg-notes@{SEED_VERSION} '
                  f'sha256={digest[:DIGEST_CHARS]} reported-version={version or "none"} '
                  f'pool=persistent card={shown}', flush=True)

        step('01-stage-g2', 1, [(0, 1, 'ready'), (2, 2, 'staged')], (2, 0, PENDING),
             releases[2], 'boot-update')
        step('02-confirm-g2', 2, [(2, 2, 'trial'), (0, 2, 'confirmed')], (2, 1, STABLE))
        empty, first = notes('03-g2-notes-change', 2, 2, (2, 1, STABLE))

        step('04-ui-stage-g3', 2, [(0, 2, 'ready'), (3, 3, 'staged')], (3, 1, PENDING),
             releases[3], ui=True)
        step('05-confirm-g3', 3, [(3, 3, 'trial'), (0, 3, 'confirmed')], (3, 0, STABLE))
        kept, second = notes('06-g3-notes-change', 3, 3, (3, 0, STABLE), SEED_VERSION)
        check(kept == first, '06-g3-notes-change: the saved Notes counter changed across the update')
        check(second not in (empty, first), '06-g3-notes-change: the second click did not give a new counter')

        step('07-rollback-to-g2', 3, [(0, 3, 'ready'), (2, 3, 'rollback')], (3, 0, PENDING),
             action='boot-rollback')
        step('08-confirm-rollback', 2, [(2, 3, 'trial'), (0, 3, 'confirmed')], (3, 1, STABLE))
        label = '09-g2-notes-kept'
        card = step(label, 2, [(0, 3, 'ready')], (3, 1, STABLE), marker=PERSISTENT, notes=label)
        report(label, 2, None, (card,))
        check(card == second, f'{label}: the saved Notes counter changed across the rollback')
    print('PASS: version 1 disk updated to executable packages and rolled back; '
          f'Notes always ran the seed as {SEED_VERSION}; Notes data kept')


def main():
    os.umask(0o077)
    # Unwind the context managers (QEMU, scratch, private keys) when the slot owner stops us.
    signal.signal(signal.SIGTERM, lambda signo, _: sys.exit(128 + signo))
    parser = argparse.ArgumentParser(description='Test a version 1 disk across the move to executable packages.')
    commands = parser.add_subparsers(dest='command', required=True)
    command = commands.add_parser('prepare', help='create the fixture on a build host')
    command.add_argument('selector', type=Path, metavar='SELECTOR')
    for generation in (1, 2, 3):
        command.add_argument(f'efi{generation}', type=Path, metavar=f'EFI{generation}',
                             help=f'desktop EFI of generation {generation}')
    command.add_argument('assets', type=Path, metavar='ASSET_DIR',
                         help='holds home.rbo, notes.rbo and studio.rbo of generation 2')
    command.add_argument('notes', type=Path, metavar='NOTES3', help='pkg-notes of generation 3')
    command.add_argument('userspace', type=Path, metavar='INIT3', help='rbt-init of generation 3')
    command.add_argument('out', type=Path, metavar='OUT')
    command = commands.add_parser('run', help='boot a copy of the fixture')
    command.add_argument('out', type=Path, metavar='OUT')
    command.add_argument('--lock', type=Path, metavar='PATH', help='flock PATH exclusively during each boot')
    args = parser.parse_args()
    if args.command == 'prepare':
        prepare(args.selector, (args.efi1, args.efi2, args.efi3), args.assets, args.notes, args.userspace, args.out)
    else:
        run(args.out, args.lock)


if __name__ == '__main__':
    main()
