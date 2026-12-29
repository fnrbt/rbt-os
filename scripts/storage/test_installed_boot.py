#!/usr/bin/env python3
"""KVM: update, confirm, roll back and recover an installed A/B disk across cold boots.

1. On a build host with .NET 10, OpenSSL, dosfstools and mtools, create the fixture
   (OUTDIR must not exist):
     python3 scripts/storage/test_installed_boot.py prepare SELECTOR_EFI DESKTOP_EFI OUTDIR
         [CANDIDATE_EFI] [--notes NOTES_RBO]
   OUTDIR gets disk.raw (generation 1 installed), package.pub and boot.pub (raw Ed25519
   keys), releases g2/, g3/ and g4/, and notes.rbo if given. The private keys only ever
   exist in a temporary directory that is removed.
2. Ship this checkout's scripts/ and harness/hv/ and OUTDIR to VST.
3. There, inside a VM slot (needs KVM, QEMU and Python 3.11, not .NET; --notes also needs Pillow):
     tools/build/b run python3 scripts/storage/test_installed_boot.py run OUTDIR
   OVMF, QEMU_BIN and WORKDIR work as in test_package_boot.py.

Dual-image mode: with CANDIDATE_EFI, whose contents must differ from DESKTOP_EFI, generation
2 carries CANDIDATE_EFI and generations 1, 3 and 4 carry DESKTOP_EFI. DESKTOP_EFI must print
"[INSTALLED-EFI] build=A" on serial at every boot, and CANDIDATE_EFI "[INSTALLED-EFI] build=B".
Each boot must show exactly the identity of the generation expected to run. Without
CANDIDATE_EFI every generation is DESKTOP_EFI and the running image is not identified.

Notes mode: NOTES_RBO is pkg-notes.rbo, built for these EFI images. A counter changed in
Notes on generation 2 must survive the later update, rollback and failed trial.

Legacy mode: check that Notes data persists on a disk with the old 16 MiB application pool:
     tools/build/b run python3 scripts/storage/test_installed_boot.py run-legacy OUTDIR LEGACY_RAW
OUTDIR must have been prepared with both CANDIDATE_EFI and --notes. LEGACY_RAW is a 723 MiB disk
from installed_disk.py --legacy-app-pool, built with the same DESKTOP_EFI. It replaces disk.raw
for two offline cold boots of generation 1: one changes a Notes counter, the next must show it.

Generation mode: boot a version 2 disk whose Notes comes only from its signed OS generation:
     python3 scripts/storage/test_installed_boot.py prepare-generation SELECTOR_EFI DESKTOP_EFI
         NOTES_RBO INIT_RBU OUTDIR [--compositor FILE] [--gpu-worker FILE]
         [--desktop-art DIR] [--desktop-fonts FILE] [--retain-candidate]
         [--app ID:LABEL:WIDTH:HEIGHT:sans|mono[+render]:FILE ...] [--package-version NAME:VERSION ...]
     tools/build/b run python3 scripts/storage/test_installed_boot.py run-generation OUTDIR
OUTDIR must not exist. It gets package.pub, boot.pub, the signed releases g1/ and g2/, each with
pkg-notes and rbt-init, and disk.raw with g1 installed. --compositor also publishes FILE,
the same one, in both releases as rbt-compositor. --gpu-worker likewise adds rbt-gpu-worker, and
--desktop-art adds rbt-art-prism, rbt-art-sumi and rbt-art-solstice from DIR. --desktop-fonts adds
rbt-fonts from FILE, a font pack from scripts/mk_font_pack.py --desktop. Each --app adds an app, in
display order before Notes. The boot envelopes are version 2, and a package's version comes from its
contents or from --package-version. Only pkg-notes has its generation as version, unless given
another, so the releases differ in Notes and the app catalog, rbt-apps, and share every other
package. Fixtures from before that, with version 1 envelopes and every package versioned by its
generation, still run. --retain-candidate also preloads g2 into the disk's package store as
the update candidate. The one offline boot must open the Notes window from g1, at its version, and
leave the boot record alone. No Notes seed file exists in OUTDIR or is given to QEMU. Needs Pillow.

Generation upgrade mode: update that disk to g2 over loopback, then roll it back:
     tools/build/b run python3 scripts/storage/test_installed_boot.py run-generation-upgrade OUTDIR
OUTDIR comes from prepare-generation, WITHOUT --retain-candidate, which would leave nothing to download,
and WITHOUT --package-version pkg-notes:VERSION, which would make both releases the same. The envelopes
must be version 2. The update must request the signed metadata and the new pkg-notes and rbt-apps once
each, and no shared package or EFI chunk. A Notes counter changed on g1 must show on g2, and changed
again there, must show on g1 after the offline rollback. A replay of g2 must then be refused from its
metadata alone. Eight cold boots; needs what run-generation needs. The offline checks of its fixture and
request rules, which need only OpenSSL 3:
     python3 scripts/storage/test_generation_upgrade.py

The other modes sign version 1 envelopes, which the kernels they start from need. Loading any release
checks both of its signatures, so every command also needs OpenSSL 3.

Every boot shares one private copy of the disk image, the only disk; OUTDIR and LEGACY_RAW are
never modified.
"""
from collections import Counter
from contextlib import ExitStack, chdir, contextmanager
from pathlib import Path
import argparse
import filecmp
import os
import re
import shutil
import signal
import stat
import subprocess
import sys
import tempfile
import time

from installed_disk import PENDING, STABLE, TRIED, Slot, build, read_state, verify_slot
from publish_desktop import (CATALOG_PACKAGE, NOTES_PACKAGE, chunk_count, check_image, package_refs, parse_apps,
                             parse_envelope, parse_packages, parse_versions, read_packages)
import publish_desktop
from qemu_session import qmp_session
from test_package_boot import (BOOT_SECONDS, PANIC, READY, REPO, SETTLE_SECONDS, SPKI_PREFIX, TARGET,
                               check, host_files, load_release, serving, stop)

GENERATIONS = (2, 3, 4)
BUILDS = {1: 'A', 2: 'B', 3: 'A', 4: 'A'}  # EFI identity by generation, in dual-image mode.
LEGACY_BYTES = 723 << 20  # The whole disk, with the old 16 MiB application pool.
GENERATION_BYTES = 2435 << 20  # The whole version 2 disk.
GENERATION_PACKAGES = {'pkg-notes', 'rbt-init'}  # Required in every release of a generation fixture.
COMPOSITOR = 'rbt-compositor'
# The packages each publish-boot option adds: all or none of them, and the same in both releases.
OPTIONAL_PACKAGES = {
    '--compositor': {COMPOSITOR},
    '--gpu-worker': {'rbt-gpu-worker'},
    '--desktop-art': {'rbt-art-prism', 'rbt-art-sumi', 'rbt-art-solstice'},
    '--desktop-fonts': {'rbt-fonts'},
}
METADATA = {'/boot.manifest', '/boot.sig', '/manifest', '/manifest.sig'}
UPDATE_SECONDS = 300  # Boot plus a whole EFI download and slot write.
FAILED = '[HOME-UPDATE] update failed'
WITHHELD = '[HOME-UPDATE] confirmation withheld'
PERSISTENT = '[APP-MGR] BlockPool ready (persistent FSCAPP-BLOCKS)'
# Other processes can write to the serial line first, so no pattern anchors its start.
LAUNCH = re.compile(r'RBT-SELECTOR: starting slot ([AB])\b')
DURABLE = re.compile(r'RBT-SELECTOR: durable tried seq=0x[0-9A-Fa-f]+')
IDENTITY = re.compile(r'\[INSTALLED-EFI\] build=(\w*)[^\n]*\n')
STATE = re.compile(r'\[BOOT\] (active=\d+ trial=\d+ high=\d+ state=\w+)[^\n]*\n')
PROBE = re.compile(r'\[PKG-RELEASE\] (probe\b[^\n]*)\n')
NOTES_READY = re.compile(r'\[PKG-APP\] dynamic [^\n]+ blocks=64\n')
NOTES_VERSION = re.compile(r'\[PKG-VERSION\] started version=([^\n]*)\n')


def regular(path):
    """Require a non-empty regular file, not a symlink or device."""
    info = path.lstat()
    check(stat.S_ISREG(info.st_mode) and info.st_size > 0, f'{path}: not a non-empty regular file')
    return path


# ---- releases ---------------------------------------------------------------

def key_directory(root):
    """Return the directory holding package.pub and boot.pub for the release in `root`.

    A fixture keeps them beside its releases. Those of publish_desktop.py have their own directory.
    """
    published = root.parent.resolve() == publish_desktop.GENERATIONS.resolve()
    return publish_desktop.KEYS if published else root.parent


def check_signature(public, message, signature, label):
    """Check an Ed25519 signature with the raw public key in the file `public`."""
    key = regular(public).read_bytes()
    check(len(key) == 32, f'{public}: not a raw 32-byte public key')
    with tempfile.TemporaryDirectory() as temporary:
        paths = [Path(temporary) / name for name in ('key', 'message', 'signature')]
        for path, data in zip(paths, (SPKI_PREFIX + key, message, signature)):
            path.write_bytes(data)
        result = subprocess.run(['openssl', 'pkeyutl', '-verify', '-rawin', '-pubin', '-keyform', 'DER',
                                 '-inkey', paths[0], '-in', paths[1], '-sigfile', paths[2]],
                                stdin=subprocess.DEVNULL, stdout=subprocess.DEVNULL, stderr=subprocess.DEVNULL)
    check(result.returncode == 0, f'{label}: bad signature')


class BootRelease:
    """A release with a validated envelope, signatures and EFI image, of either envelope version.

    Serves only known paths and reads EFI chunks on demand. package_objects checks the package manifest,
    and load_generations the packages themselves.
    """

    def __init__(self, root, generation):
        for name in METADATA:
            regular(root / name[1:])
        self.files = load_release(root)
        for name in ('/boot.manifest', '/boot.sig'):
            self.files[name] = (root / name[1:]).read_bytes()
        manifest, data = self.files['/manifest'], self.files['/boot.manifest']
        check(len(self.files['/boot.sig']) == 64, f'{root}: boot signature is not 64 bytes')
        keys = key_directory(root)
        check((keys / 'package.pub').read_bytes() != (keys / 'boot.pub').read_bytes(),
              f'{keys}: the package and boot keys must differ')
        check_signature(keys / 'package.pub', manifest, self.files['/manifest.sig'], f'{root}/manifest')
        check_signature(keys / 'boot.pub', data, self.files['/boot.sig'], f'{root}/boot.manifest')

        envelope = parse_envelope(data, manifest, root)
        self.indexed, self.closure, self.digest, self.length, _ = envelope
        self.generation = int.from_bytes(manifest[16:24], 'little')
        check(self.generation == generation, f'{root}: wrong boot release')

        count = chunk_count(self.length)
        check({item.name for item in (root / 'boot').iterdir()} == {str(i) for i in range(count)},
              f'{root}: unexpected set of boot chunks')
        self.chunks = {f'/boot/{i}': regular(root / 'boot' / str(i)) for i in range(count)}
        check_image(envelope, lambda i: self.chunks[f'/boot/{i}'].read_bytes(), root)

    def get(self, path):  # The lookup ReleaseServer's handler makes.
        chunk = self.chunks.get(path)
        return chunk.read_bytes() if chunk else self.files.get(path)

    def paths(self):
        return self.files.keys() | self.chunks.keys()

    def forge_boot_signature(self):
        signature = self.files['/boot.sig']
        self.files['/boot.sig'] = bytes([signature[0] ^ 1]) + signature[1:]
        return self


# ---- prepare ----------------------------------------------------------------

def tool(*args):
    subprocess.run([str(a) for a in args], cwd=REPO, check=True)


@contextmanager
def new_fixture(out):
    """Create `out` with new public keys. Yield a private directory with package.pem and boot.pem.

    The private directory is always removed, and `out` too if the body fails.
    """
    out.mkdir(mode=0o700)  # Raises if anything, even a dangling symlink, is there.
    try:
        with tempfile.TemporaryDirectory() as temporary:
            tmp = Path(temporary)
            for name in ('package', 'boot'):
                private, der = tmp / f'{name}.pem', tmp / f'{name}.der'
                tool('openssl', 'genpkey', '-algorithm', 'ED25519', '-out', private)
                tool('openssl', 'pkey', '-in', private, '-pubout', '-outform', 'DER', '-out', der)
                public = der.read_bytes()
                check(len(public) == 44 and public.startswith(SPKI_PREFIX), 'unexpected Ed25519 public key encoding')
                (out / f'{name}.pub').write_bytes(public[len(SPKI_PREFIX):])
            yield tmp
    except BaseException:
        shutil.rmtree(out, ignore_errors=True)
        raise
    print(f'Prepared {out}')


def publish(out, keys, generation, efi, *packages, indexed=False):
    """Sign a release into its own directory in `out`, and return it validated.

    Its envelope is version 1, for disks whose kernel accepts nothing else, unless it is to be `indexed`.
    """
    root = out / f'g{generation}'
    tool('dotnet', 'run', '--project', 'tools/package-release', '--', 'publish-boot',
         root, keys / 'package.pem', keys / 'boot.pem', TARGET, generation, efi,
         *(() if indexed else ('--legacy-boot',)), *packages)
    release = BootRelease(root, generation)
    check(release.indexed == indexed, f'{root}: wrong boot envelope version')
    return release


def prepare(selector, desktop, out, candidate=None, notes=None):
    selector, desktop = (regular(path.absolute()) for path in (selector, desktop))
    if candidate:
        candidate = regular(candidate.absolute())
        check(not filecmp.cmp(desktop, candidate, shallow=False), 'CANDIDATE_EFI has the same contents as DESKTOP_EFI')
    if notes:
        notes = regular(notes.absolute())
    out = out.absolute()
    with new_fixture(out) as tmp:
        if notes:
            shutil.copyfile(notes, out / 'notes.rbo')
        build(out / 'disk.raw', selector, desktop)
        digests = {}
        for generation in GENERATIONS:
            efi = candidate if candidate and generation == 2 else desktop
            # publish-boot names the asset after the file's basename; the guest probe opens demo.bin.
            demo = tmp / f'g{generation}' / 'demo.bin'
            demo.parent.mkdir()
            demo.write_bytes(bytes([64 + generation]))  # B, C, D
            digests[generation] = publish(out, tmp, generation, efi, f'demo:{generation}:{demo}').digest
        check_installed(out / 'disk.raw')
        check(dual_images(out / 'disk.raw', digests) == bool(candidate), 'generation 2 carries the wrong EFI image')


def prepare_generation(selector, desktop, notes, userspace, out, retain_candidate=False, compositor=None,
                       gpu_worker=None, desktop_art=None, desktop_fonts=None, app_specs=(), version_specs=()):
    """Create the version 2 fixture. `app_specs` and `version_specs` are operands of --app and --package-version."""
    selector, desktop, notes, userspace = (
        regular(path.absolute()) for path in (selector, desktop, notes, userspace))
    packages = ['--notes-rbo', notes, '--userspace', userspace]
    expected = GENERATION_PACKAGES | {CATALOG_PACKAGE}
    apps, versions = parse_apps(app_specs), parse_versions(version_specs)
    for app, path in apps:
        packages += ['--app', publish_desktop.app_spec(app, regular(Path(path).absolute()))]
        expected.add(app.name)
    for name, version in versions.items():
        packages += ['--package-version', f'{name}:{version}']
    if compositor:
        packages += ['--compositor', regular(compositor.absolute())]
        expected |= OPTIONAL_PACKAGES['--compositor']
    if gpu_worker:
        packages += ['--gpu-worker', regular(gpu_worker.absolute())]
        expected |= OPTIONAL_PACKAGES['--gpu-worker']
    if desktop_art:
        desktop_art = desktop_art.absolute()
        check(desktop_art.is_dir(), f'{desktop_art}: not a directory')
        packages += ['--desktop-art', desktop_art]
        expected |= OPTIONAL_PACKAGES['--desktop-art']
    if desktop_fonts:
        packages += ['--desktop-fonts', regular(desktop_fonts.absolute())]
        expected |= OPTIONAL_PACKAGES['--desktop-fonts']
    unknown = versions.keys() - (expected - {CATALOG_PACKAGE})
    check(not unknown, f'--package-version names packages that are not published: {sorted(unknown)}')
    out = out.absolute()
    with new_fixture(out) as tmp:
        for generation in (1, 2):
            # Notes reports its version on the serial line, which tells the generations apart.
            salt = () if NOTES_PACKAGE in versions else ('--package-version', f'{NOTES_PACKAGE}:{generation}')
            publish(out, tmp, generation, desktop, *packages, *salt, indexed=True)
        release = load_generations(out)
        refs = package_refs(release_packages(release))  # load_generations requires the same names in g2.
        check(refs.keys() == expected, f'{out}: published packages are {sorted(refs)}, expected {sorted(expected)}')
        for name, version in ({NOTES_PACKAGE: '1'} | versions).items():
            check(refs[name][0] == version, f'{out}: {name} has version {refs[name][0]}, expected {version}')
        tool(sys.executable, 'scripts/storage/installed_disk.py', '--signed-generation', selector,
             out / 'g1', out / 'package.pub', out / 'boot.pub', out / 'disk.raw',
             *(('--retain-candidate', out / 'g2') if retain_candidate else ()))
        check_generation(out / 'disk.raw', release)


# ---- disk state -------------------------------------------------------------

def verify_slots(disk, state):
    """Check the contents of every populated slot, so a known-good one can never rot unseen."""
    for index, slot in enumerate(state.slots):
        if slot.generation:
            verify_slot(disk, index, slot)


def check_record(state, expected):
    found = (state.high, state.good, state.phase)
    check(found == expected, f'boot record (high, good, phase) is {found}, expected {expected}')


def check_installed(disk):
    state = read_state(disk)
    check_record(state, (1, 0, STABLE))
    check(state.slots[0].generation == 1, 'slot A does not hold generation 1')
    verify_slots(disk, state)


def release_packages(release):
    """Return each Package of the manifest, with its actual version."""
    return parse_packages(release.files['/manifest'], release.generation, release.indexed)


def package_objects(release):
    """Return {package name: object path} from the manifest, which must list exactly the release's objects."""
    packages = {package.name: f'/objects/{package.digest}' for package in release_packages(release)}
    objects = {path for path in release.files if path.startswith('/objects/')}
    check(set(packages.values()) == objects, f'generation {release.generation}: objects do not match the manifest')
    return packages


def load_packages(release):
    """Validate every package. Return their assets by name, and the apps of the catalog in order."""
    return read_packages(release_packages(release), lambda package: release.files[f'/objects/{package.digest}'],
                         release.indexed)


def check_shared(out, first, second, ours, theirs):
    """Require two version 2 releases to differ in nothing but the version of Notes and so the catalog."""
    changed = {name for name in ours if ours[name] != theirs[name]}
    # With an explicit version, Notes is the same package too.
    check(changed in (set(), {NOTES_PACKAGE, CATALOG_PACKAGE}),
          f'{out}: g1 and g2 may differ only in {NOTES_PACKAGE} and {CATALOG_PACKAGE}, not in {sorted(changed)}')
    (assets, apps), (other_assets, other_apps) = load_packages(first), load_packages(second)
    for name in assets.keys() - {CATALOG_PACKAGE}:
        check(assets[name] == other_assets[name], f'{out}: g1 and g2 hold different files in {name}')
    check(apps and apps[-1].name == NOTES_PACKAGE, f'{out}: the app catalog does not end with {NOTES_PACKAGE}')
    # read_packages has matched each entry to its package, and the entry of Notes to its fixed metadata.
    check(apps[:-1] == other_apps[:-1] and other_apps[-1].name == NOTES_PACKAGE,
          f'{out}: g1 and g2 list different apps')
    return {app.name for app in apps}


def load_generations(out):
    """Return g1 of a generation fixture, after checking how g2 differs from it."""
    return load_generation_pair(out)[0]


def load_generation_pair(out):
    """Return g1 and g2 of a generation fixture, after checking how they differ."""
    check(not os.path.lexists(out / 'notes.rbo'), f'{out}: a generation fixture must not hold a Notes seed')
    first, second = (BootRelease(out / f'g{generation}', generation) for generation in (1, 2))
    check(first.indexed == second.indexed, f'{out}: g1 and g2 have different boot envelope versions')
    ours, theirs = package_objects(first), package_objects(second)
    check(ours.keys() == theirs.keys(),
          f'{out}: g1 and g2 hold different packages: {sorted(ours)} and {sorted(theirs)}')
    allowed = set(GENERATION_PACKAGES)
    if first.indexed:
        allowed |= check_shared(out, first, second, ours, theirs) | {CATALOG_PACKAGE}
    else:
        # A package's version is its generation, so the releases have no object in common.
        check(not set(ours.values()) & set(theirs.values()), f'{out}: g1 and g2 must each hold their own packages')
        for release in (first, second):
            load_packages(release)
    for option, names in OPTIONAL_PACKAGES.items():
        present = names & ours.keys()
        check(not present or present == names,
              f'{out}: {option} packages must be all or none of {sorted(names)}, found {sorted(present)}')
        allowed |= present
    check(ours.keys() == allowed,
          f'{out}: missing packages {sorted(allowed - ours.keys())}, unexpected {sorted(ours.keys() - allowed)}')
    return first, second


def upgrade_plan(first, second):
    """Return the Notes versions of g1 and g2 by generation, and the paths an update to g2 must request.

    Takes the result of load_generation_pair, and refuses a pair that differs in anything but the
    version of Notes and so the catalog, or not at all.
    """
    check(first.indexed and second.indexed, 'an upgrade fixture needs version 2 boot envelopes')
    check((first.digest, first.length) == (second.digest, second.length), 'g1 and g2 must carry the same EFI image')
    ours, theirs = (package_refs(release_packages(release)) for release in (first, second))
    versions = {release.generation: refs[NOTES_PACKAGE][0] for release, refs in ((first, ours), (second, theirs))}
    check(ours[NOTES_PACKAGE][0] != theirs[NOTES_PACKAGE][0],
          f'g1 and g2 both hold {NOTES_PACKAGE} {ours[NOTES_PACKAGE][0]}: '
          f'prepare the fixture without --package-version {NOTES_PACKAGE}:VERSION')
    changed = {name for name in ours.keys() | theirs.keys() if ours.get(name) != theirs.get(name)}
    check(changed == {NOTES_PACKAGE, CATALOG_PACKAGE},
          f'g1 and g2 must differ in exactly {NOTES_PACKAGE} and {CATALOG_PACKAGE}, not in {sorted(changed)}')
    return versions, METADATA | {f'/objects/{theirs[name][1]}' for name in changed}


def check_requests(requests, paths):
    """Require one successful GET of each of `paths`, in any order, and no other request."""
    expected, found = Counter(('GET', path, 200) for path in paths), Counter(requests)
    check(found == expected, f'missing requests: {sorted((expected - found).elements())}; '
                             f'unexpected or repeated: {sorted((found - expected).elements())}')


def check_generation(disk, release):
    """Require a stable version 2 disk that boots exactly `release`. Return its boot state.

    A retained candidate is only in the package store: no slot may name it yet.
    """
    size = regular(disk).stat().st_size
    check(size == GENERATION_BYTES, f'{disk}: size is {size} bytes, expected {GENERATION_BYTES} (2435 MiB)')
    check_installed(disk)
    state = read_state(disk)
    expected = (Slot(release.generation, release.length, release.digest, release.closure), Slot())
    check(state.slots == expected, f'slot descriptors are {state.slots}, expected {expected}')
    return state


def dual_images(disk, digests):
    """Return whether generation 2 is a second EFI image. The later ones must reuse the installed one."""
    installed = read_state(disk).slots[0].digest
    check(digests[3] == digests[4] == installed, 'generations 3 and 4 must carry the EFI image of generation 1')
    return digests[2] != installed


def check_disk(disk, before, expected, release, refused):
    """Compare the stopped disk with its state before the boot."""
    state = read_state(disk)
    check_record(state, expected)
    if refused:
        check(state == before, f'refused update changed the boot record: {before} -> {state}')
    if release and not refused:
        good, slot = before.good, state.slots[1 - before.good]
        check(slot == Slot(release.generation, release.length, release.digest, release.closure),
              f'staged slot does not describe the served release: {slot}')
        check(state.slots[good] == before.slots[good], 'staging changed the known-good slot')
    else:
        slots = list(before.slots)
        if before.phase == TRIED:  # The selector falls back, and must forget the failed image.
            slots[1 - before.good] = Slot()
        check(state.slots == tuple(slots), f'slot descriptors are {state.slots}, expected {tuple(slots)}')
    verify_slots(disk, state)


# ---- boots ------------------------------------------------------------------

def observe(proc, serial, launch, trial, build, states, probe, marker, deadline):
    """Wait for every expected marker, then a quiet period for extras.

    `trial` requires the selector to report the durable tried record before it starts the slot.
    `build` is the identity the running EFI image must print, or None not to check it.
    """
    settled = None
    while True:
        log = serial.read_bytes().decode('ascii', 'replace').replace('\r', '') if serial.exists() else ''
        if panic := PANIC.search(log):
            raise RuntimeError(panic[0])
        launches = set(LAUNCH.findall(log))
        check(launches <= {launch}, f'selector launched {sorted(launches)}, expected {launch}')
        if trial and (started := LAUNCH.search(log)):
            check(DURABLE.search(log[:started.start()]), 'selector started a trial before its durable tried record')
        builds = set(IDENTITY.findall(log))
        check(build is None or builds <= {build}, f'running EFI identified as {sorted(builds)}, expected {build}')
        seen = list(dict.fromkeys(STATE.findall(log)))
        check(seen == states[:len(seen)], f'boot states were {seen}, expected {states}')
        check(marker == FAILED or FAILED not in log, 'update failed')
        if FAILED in log:  # The failed state, last in `states`, is reported first.
            check(states[-1] in STATE.findall(log[:log.index(FAILED)]), f'update failed before "{states[-1]}"')
        probes = {event.rstrip() for event in PROBE.findall(log)}
        check(probe is None or probes <= {probe}, f'package probes were {probes}, expected {probe}')

        missing = [name for name, found in (
            ('launch', launches), ('EFI identity', build is None or builds),
            ('provider ready', READY in log), ('boot states', seen == states),
            ('package probe', probe is None or probes), (marker, marker is None or marker in log)) if not found]
        now = time.monotonic()
        if settled is None and not missing:
            settled = now + SETTLE_SECONDS
        if settled is not None and now >= settled:
            return seen
        check(proc.poll() is None, f'QEMU exited early (rc={proc.returncode})')
        check(settled is not None or now < deadline, f'timed out waiting for {missing}; boot states={seen}')
        time.sleep(.1)


def check_started(serial, version):
    """Require exactly one Notes start, which reports `version` once the app is ready."""
    log = serial.read_bytes().decode('ascii', 'replace').replace('\r', '')
    ready, started = list(NOTES_READY.finditer(log)), list(NOTES_VERSION.finditer(log))
    versions = [found[1] for found in started]
    check(versions == [str(version)], f'Notes started as versions {versions}, expected only {version}')
    check(len(ready) == 1 and ready[0].end() <= started[0].start(),
          'Notes must become ready exactly once, before it reports its version')


def boot(root, label, active, states, record, release=None, action=None, marker=None, ui=False,
         build=None, notes=None, click=False, generation=False, demo_probe=True, notes_version=None,
         fetched=None):
    """Cold boot the shared disk, stop QEMU, then check the disk.

    `active` is the generation that must run, `states` its (trial, high, state) reports and
    `record` the resulting (high, good, phase). No `release` means no source and no NIC.
    `build` is the EFI identity to require, if any. `notes` starts Notes instead of the
    desktop and names its screenshots; the result is then what notes_card returns.
    `generation` means a version 2 disk: Notes gets no seed, so it must come from the signed
    generation `active`, and there is no demo.bin to probe. It must then report `notes_version`,
    or `active` if that is None. `demo_probe=False` likewise skips
    the probe, for version 1 releases without the demo package. `fetched` gives the paths of
    `release` that must be requested, exactly once each, instead of the usual rules.
    """
    print(f'== {label}', flush=True)
    disk, serial = root / 'disk.raw', root / f'{label}.log'
    before = read_state(disk)
    refused = marker == FAILED
    launch = 'B' if active == 2 else 'A'  # Generations 1, 3 and 4 each occupy slot A in turn.
    states = [f'active={active} trial={trial} high={high} state={state}' for trial, high, state in states]
    # The locally built generation 1 has no signed package release to probe.
    probed = active > 1 and not generation and demo_probe
    probe = f'probe version={active} bytes=1 first={64 + active} high={active}' if probed else None
    args = [os.getenv('QEMU_BIN', 'qemu-system-x86_64'), '-machine', 'q35,accel=kvm',
            '-cpu', 'host', '-m', '2048', '-smp', '2', '-display', 'none', '-no-reboot',
            '-drive', 'if=pflash,format=raw,readonly=on,file=' + os.environ['OVMF_CODE'],
            '-drive', 'if=pflash,format=raw,file=vars.fd',
            '-drive', 'if=none,id=disk,file=disk.raw,format=raw',
            '-device', 'nvme,drive=disk,serial=INSTALLED,bootindex=1',
            '-vga', 'none', '-device', 'virtio-gpu-pci,xres=1024,yres=768',
            '-serial', f'file:{serial.name}', '-monitor', 'none',
            '-fw_cfg', 'name=opt/rbt-os/desktop-home,string=1',
            '-fw_cfg', 'name=opt/fsc/start-profile,string=' + ('pkg-notes' if notes else 'desktop'),
            '-fw_cfg', 'name=opt/fsc/app-blocks,string=1',
            '-fw_cfg', 'name=opt/fsc/package-key,file=package.pub',
            '-fw_cfg', 'name=opt/fsc/boot-key,file=boot.pub']
    if demo_probe and not generation:
        args += ['-fw_cfg', 'name=opt/fsc/package-probe,string=1']
    if action:
        args += ['-fw_cfg', f'name=opt/fsc/{action},string=1']
    if notes and not generation:
        args += ['-fw_cfg', 'name=opt/fsc/pkg-notes,file=notes.rbo']
    if ui or notes:
        args += ['-qmp', 'unix:qmp.sock,server=on,wait=off']
    card = None

    def execute():
        nonlocal card
        deadline = time.monotonic() + (UPDATE_SECONDS if release else BOOT_SECONDS)
        with ExitStack() as stack:
            if ui:
                from installed_ui import drive
            if notes:
                from test_profile_boot import Desktop, notes_card  # Needs Pillow.
                serial.touch()  # QEMU truncates this same file, so it can be opened already.
                reader = stack.enter_context(serial.open('rb'))
            if ui or notes:
                (root / 'qmp.sock').unlink(missing_ok=True)
                stack.enter_context(chdir(root))  # qmp_session connects to a relative socket path.
            proc = subprocess.Popen(args, cwd=root)
            stack.callback(stop, proc)
            if ui:
                drive(qmp_session(proc, stack, deadline), serial, 'update', deadline)
            if notes:
                desktop = Desktop(proc, qmp_session(proc, stack, deadline), reader, deadline, Path.cwd())
                desktop.wait(r'\[PKG-APP\] dynamic .+ blocks=64$')
                card = notes_card(desktop, notes, click=click)
            return observe(proc, serial, launch, before.phase == PENDING, build, states, probe, marker, deadline)

    try:
        if release is None:
            args += ['-nic', 'none']
            seen = execute()
        else:
            with serving(release) as server:
                # Network order: IPv4 address, then TCP port.
                (root / 'source.bin').write_bytes(bytes((10, 0, 2, 2)) + server.server_port.to_bytes(2, 'big'))
                args += ['-netdev', 'user,id=net,ipv6=off', '-device', 'virtio-net-pci,netdev=net,romfile=',
                         '-fw_cfg', 'name=opt/fsc/package-source,file=source.bin']
                seen = execute()
            bad = [request for request in server.requests if request[0] != 'GET' or request[2] != 200]
            check(not bad, f'unsuccessful requests: {bad}')
            paths = {path for _, path, _ in server.requests}
            if fetched is not None:
                check_requests(server.requests, fetched)
            elif refused:
                check('/boot.sig' in paths and paths <= METADATA,
                      f'a refused release must fetch only metadata, got {sorted(paths)}')
            else:
                check(paths == release.paths(), f'missing requests: {sorted(release.paths() - paths)}')
        if notes and generation:
            check_started(serial, active if notes_version is None else notes_version)
        check_disk(disk, before, record, release, refused)
    except Exception as error:
        if serial.exists():
            print(serial.read_bytes()[-3000:].decode('ascii', 'replace'), file=sys.stderr)
        raise RuntimeError(f'{label}: {error}') from error
    for state in seen:
        print(f'   {state}', flush=True)
    return card


@contextmanager
def private_copy(source, out, inputs):
    """Yield a scratch directory with a copy of the disk `source`, the `inputs` in `out` and vars.fd."""
    with tempfile.TemporaryDirectory(dir=os.environ.get('WORKDIR')) as work:
        root = Path(work).resolve()
        # cp, unlike shutil, keeps the disk image sparse.
        subprocess.run(['cp', '--reflink=auto', '--sparse=always', '--',
                        str(source), str(root / 'disk.raw')], check=True)
        (root / 'disk.raw').chmod(0o600)  # cp copies the mode, and the source may be read-only.
        for name in inputs:
            shutil.copyfile(out / name, root / name)
        shutil.copyfile(os.environ['OVMF_VARS'], root / 'vars.fd')
        yield root


def run_generation(out):
    """Boot generation 1 of a version 2 disk offline, and require Notes from that generation."""
    out = out.absolute()
    source = regular(out / 'disk.raw')
    inputs = ('package.pub', 'boot.pub')
    for name in inputs:
        regular(out / name)
    release = load_generations(out)
    version, _ = package_refs(release_packages(release))[NOTES_PACKAGE]
    host_files()
    with private_copy(source, out, inputs) as root:
        disk = root / 'disk.raw'
        before = check_generation(disk, release)
        boot(root, '01-generation-notes', 1, [(0, 1, 'ready')], (1, 0, STABLE),
             marker=PERSISTENT, notes='generation-notes', generation=True, notes_version=version)
        after = check_generation(disk, release)
        check(after == before, f'the boot changed the boot record: {before} -> {after}')
    print(f'PASS: signed generation 1 booted offline; Notes version {version} started from it; boot record unchanged')


def run_generation_upgrade(out):
    """Update a version 2 disk from g1 to g2 and roll it back, with Notes data changed on both."""
    out = out.absolute()
    source = regular(out / 'disk.raw')
    inputs = ('package.pub', 'boot.pub')
    for name in inputs:
        regular(out / name)
    first, second = load_generation_pair(out)
    versions, requests = upgrade_plan(first, second)
    host_files()
    with private_copy(source, out, inputs) as root:
        check_generation(root / 'disk.raw', first)

        def step(label, active, *args, **options):
            return boot(root, label, active, *args, generation=True, **options)

        def notes(label, active, high, record, click=False):
            """Start Notes offline. Return its counter card, or (before, after) if click."""
            return step(label, active, [(0, high, 'ready')], record, marker=PERSISTENT,
                        notes=label, click=click, notes_version=versions[active])

        empty, saved = notes('01-g1-notes-change', 1, 1, (1, 0, STABLE), click=True)
        step('02-stage-g2', 1, [(0, 1, 'ready'), (2, 2, 'staged')], (2, 0, PENDING),
             second, 'boot-update', fetched=requests)
        step('03-confirm-g2', 2, [(2, 2, 'trial'), (0, 2, 'confirmed')], (2, 1, STABLE))
        kept, edited = notes('04-g2-notes-change', 2, 2, (2, 1, STABLE), click=True)
        check(kept == saved, '04-g2-notes-change: the Notes counter saved on g1 changed across the update')
        check(edited not in (empty, saved), '04-g2-notes-change: the second click did not give a new counter')

        step('05-rollback-to-g1', 2, [(0, 2, 'ready'), (1, 2, 'rollback')], (2, 1, PENDING),
             action='boot-rollback')
        step('06-confirm-g1', 1, [(1, 2, 'trial'), (0, 2, 'confirmed')], (2, 0, STABLE))
        card = notes('07-g1-notes-kept', 1, 2, (2, 0, STABLE))
        check(card != saved, '07-g1-notes-kept: the rollback brought back the stale Notes counter of g1')
        check(card == edited, '07-g1-notes-kept: the Notes counter saved on g2 changed across the rollback')
        step('08-replay-g2', 1, [(0, 2, 'ready'), (0, 2, 'failed')], (2, 0, STABLE),
             second, 'boot-update', FAILED, fetched=METADATA)
    print(f'PASS: signed g1 updated to g2 with {len(requests)} requests, only for metadata, {NOTES_PACKAGE} and '
          f'{CATALOG_PACKAGE}; Notes {versions[1]} and {versions[2]} shared their data both ways across '
          'update and rollback; replay refused')


def run(out, legacy=None):
    """Run the full update test, or only the Notes persistence test on a copy of the `legacy` disk."""
    out = out.absolute()
    source = regular(legacy.absolute() if legacy else out / 'disk.raw')
    notes = os.path.lexists(out / 'notes.rbo')
    inputs = ['package.pub', 'boot.pub'] + (['notes.rbo'] if notes else [])
    for name in inputs:
        regular(out / name)
    if legacy:
        check(notes, f'{out}: run-legacy needs a fixture prepared with --notes')
        size = source.stat().st_size
        check(size == LEGACY_BYTES, f'{source}: size is {size} bytes, expected {LEGACY_BYTES} (723 MiB)')
    host_files()

    def release(generation):  # Loaded per boot, so only one is ever in memory.
        return BootRelease(out / f'g{generation}', generation)

    digests = {generation: release(generation).digest for generation in GENERATIONS}

    with private_copy(source, out, inputs) as root:
        check_installed(root / 'disk.raw')
        dual = dual_images(root / 'disk.raw', digests)
        check(dual or not legacy, f'{out}: run-legacy needs a fixture prepared with CANDIDATE_EFI')
        print('EFI images: ' + ('A and B, identified at every boot' if dual else 'one, not identified'), flush=True)

        def step(label, active, *args, **options):
            return boot(root, label, active, *args, build=BUILDS[active] if dual else None, **options)

        if legacy:
            _, saved = step('01-legacy-notes-change', 1, [(0, 1, 'ready')], (1, 0, STABLE),
                            marker=PERSISTENT, notes='legacy-notes-change', click=True)
            card = step('02-legacy-notes-kept', 1, [(0, 1, 'ready')], (1, 0, STABLE),
                        marker=PERSISTENT, notes='legacy-notes-kept')
            check(card == saved, '02-legacy-notes-kept: the saved Notes counter changed across a cold boot')
            print('PASS: legacy 723 MiB disk; EFI identity at every boot; Notes data kept')
            return

        step('01-forged-g2', 1, [(0, 1, 'ready'), (0, 1, 'failed')], (1, 0, STABLE),
             release(2).forge_boot_signature(), 'boot-update', FAILED)
        step('02-ui-stage-g2', 1, [(0, 1, 'ready'), (2, 2, 'staged')], (2, 0, PENDING),
             release(2), ui=True)
        step('03-confirm-g2', 2, [(2, 2, 'trial'), (0, 2, 'confirmed')], (2, 1, STABLE))
        if notes:
            _, saved = step('03-notes-change', 2, [(0, 2, 'ready')], (2, 1, STABLE),
                            notes='notes-change', click=True)
        step('04-stage-g3', 2, [(0, 2, 'ready'), (3, 3, 'staged')], (3, 1, PENDING),
             release(3), 'boot-update')
        step('05-confirm-g3', 3, [(3, 3, 'trial'), (0, 3, 'confirmed')], (3, 0, STABLE))
        step('06-rollback-to-g2', 3, [(0, 3, 'ready'), (2, 3, 'rollback')], (3, 0, PENDING),
             action='boot-rollback')
        step('07-confirm-rollback', 2, [(2, 3, 'trial'), (0, 3, 'confirmed')], (3, 1, STABLE))
        step('08-replay-g3', 2, [(0, 3, 'ready'), (0, 3, 'failed')], (3, 1, STABLE),
             release(3), 'boot-update', FAILED)
        step('09-stage-g4', 2, [(0, 3, 'ready'), (4, 4, 'staged')], (4, 1, PENDING),
             release(4), 'boot-update')
        step('10-unconfirmed-g4', 4, [(4, 4, 'trial')], (4, 1, TRIED),
             action='boot-no-confirm', marker=WITHHELD)
        step('11-fallback-to-g2', 2, [(0, 4, 'ready')], (4, 1, STABLE))
        if notes:
            card = step('12-notes-kept', 2, [(0, 4, 'ready')], (4, 1, STABLE), notes='notes-kept')
            check(card == saved, '12-notes-kept: the saved Notes counter changed across update, rollback and fallback')
    print('PASS: signed A/B updates, confirmation, rollback, forgery and replay refusal, and fallback'
          + ('; EFI identity at every boot' if dual else '') + ('; Notes data kept' if notes else ''))


def main():
    os.umask(0o077)
    # Unwind the context managers (QEMU, scratch, private keys) when the slot owner stops us.
    signal.signal(signal.SIGTERM, lambda signo, _: sys.exit(128 + signo))
    parser = argparse.ArgumentParser(description='Test updates of an installed A/B disk across KVM cold boots.')
    commands = parser.add_subparsers(dest='command', required=True)
    command = commands.add_parser('prepare', help='create the fixture on a build host')
    command.add_argument('selector', type=Path, metavar='SELECTOR_EFI')
    command.add_argument('desktop', type=Path, metavar='DESKTOP_EFI', help='generations 1, 3 and 4 (build=A)')
    command.add_argument('out', type=Path, metavar='NEW_OUTDIR')
    command.add_argument('candidate', type=Path, nargs='?', metavar='CANDIDATE_EFI', help='generation 2 (build=B)')
    command.add_argument('--notes', type=Path, metavar='NOTES_RBO', help='also test that Notes data persists')
    command = commands.add_parser('run', help='boot a copy of the fixture')
    command.add_argument('out', type=Path, metavar='OUTDIR')
    command = commands.add_parser('run-legacy', help='test Notes persistence on a copy of a legacy 723 MiB disk')
    command.add_argument('out', type=Path, metavar='OUTDIR', help='prepared with CANDIDATE_EFI and --notes')
    command.add_argument('legacy', type=Path, metavar='LEGACY_RAW', help='from installed_disk.py --legacy-app-pool')
    command = commands.add_parser('prepare-generation', help='create the version 2 fixture on a build host')
    command.add_argument('selector', type=Path, metavar='SELECTOR_EFI')
    command.add_argument('desktop', type=Path, metavar='DESKTOP_EFI', help='generations 1 and 2')
    command.add_argument('notes', type=Path, metavar='NOTES_RBO', help='pkg-notes of both generations')
    command.add_argument('userspace', type=Path, metavar='INIT_RBU', help='rbt-init of both generations')
    command.add_argument('out', type=Path, metavar='NEW_OUTDIR')
    command.add_argument('--compositor', type=Path, metavar='FILE',
                         help='also publish FILE as rbt-compositor of both generations')
    command.add_argument('--gpu-worker', type=Path, metavar='FILE',
                         help='also publish FILE as rbt-gpu-worker of both generations')
    command.add_argument('--desktop-art', type=Path, metavar='DIR',
                         help='also publish rbt-art-prism, rbt-art-sumi and rbt-art-solstice of both '
                              'generations from DIR')
    command.add_argument('--desktop-fonts', type=Path, metavar='FILE',
                         help='also publish this RBTF font pack as rbt-fonts of both generations')
    command.add_argument('--app', action='append', default=[], metavar='APP',
                         help=f'{publish_desktop.APP_SPEC}: also publish FILE as an app of both generations, listed '
                              'before Notes; repeatable, in display order')
    command.add_argument('--package-version', action='append', default=[], metavar='NAME:VERSION',
                         help='version of a package in both generations, instead of one from its contents, or for '
                              'pkg-notes the generation; repeatable')
    command.add_argument('--retain-candidate', action='store_true',
                         help='also preload generation 2 on the disk as the update candidate')
    command = commands.add_parser('run-generation', help='start Notes from the signed generation, on a copy')
    command.add_argument('out', type=Path, metavar='OUTDIR', help='from prepare-generation')
    command = commands.add_parser('run-generation-upgrade',
                                  help='update a copy to generation 2 and roll it back, keeping Notes data')
    command.add_argument('out', type=Path, metavar='OUTDIR',
                         help='from prepare-generation, without --retain-candidate or a version for pkg-notes')
    args = parser.parse_args()
    if args.command == 'prepare':
        prepare(args.selector, args.desktop, args.out, args.candidate, args.notes)
    elif args.command == 'prepare-generation':
        prepare_generation(args.selector, args.desktop, args.notes, args.userspace, args.out,
                           args.retain_candidate, args.compositor, args.gpu_worker, args.desktop_art,
                           args.desktop_fonts, args.app, args.package_version)
    elif args.command == 'run-generation':
        run_generation(args.out)
    elif args.command == 'run-generation-upgrade':
        run_generation_upgrade(args.out)
    elif args.command == 'run-legacy':
        run(args.out, args.legacy)
    else:
        run(args.out)


if __name__ == '__main__':
    main()
