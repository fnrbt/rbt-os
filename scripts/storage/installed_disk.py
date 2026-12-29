#!/usr/bin/env python3
"""Build a NEW persistent development disk for KVM, and read its boot state on the host.

  python3 scripts/storage/installed_disk.py --trusted-bootstrap SELECTOR_EFI DESKTOP_EFI NEW_DISK

The bootstrap trusts its local inputs: slot A gets DESKTOP_EFI as generation 1 with an
empty package closure, and no signature is checked. Requires .NET 10, dosfstools and mtools.
NEW_DISK must not exist. It is built in a private directory beside it, then hard-linked
into place, so nothing is ever overwritten and no partial disk is published.
--legacy-app-pool builds the old layout, with a 16 MiB application pool instead of 256 MiB.

  python3 scripts/storage/installed_disk.py --signed-generation \\
      SELECTOR_EFI RELEASE_DIR PACKAGE_PUB BOOT_PUB NEW_DISK

This builds the version 2 layout, with one package store shared by both slots, and installs
the release that `package-release publish-boot` wrote to RELEASE_DIR in slot A, after checking
both signatures. The keys are raw 32-byte Ed25519 public keys and must differ. SELECTOR_EFI is
still trusted. Also requires OpenSSL 3.
--retain-candidate G2_DIR also preloads a newer release, signed with the same keys, into the
package store as the update candidate. It is not staged: slot A still boots RELEASE_DIR.

Either way the ESP also gets the desktop art and its credits in /firmware, if ffmpeg and
../rbt-composit/assets/wallpapers exist. Without them the disk is built with a note.
"""
from contextlib import contextmanager
from dataclasses import dataclass
from hashlib import sha256
from pathlib import Path
import argparse
import os
import shutil
import stat
import struct
import subprocess
import sys
import tempfile

REPO = Path(__file__).resolve().parents[2]
MIB = 1 << 20
CHUNK = 64 << 10
ZEROS = bytes(CHUNK)
FONT_LICENSES = ('Inter-LICENSE.txt', 'JetBrainsMono-OFL.txt', 'Lucida-LICENSE.txt')  # In assets/fonts.
ART_SOURCE = REPO.parent / 'rbt-composit/assets/wallpapers'  # Optional.
ART_FILES = ('prism.rbta', 'sumi.rbta', 'solstice.rbta', 'art-credits.txt')  # From mk_desktop_art.py.

APP_POOL_MIB = 256
LEGACY_APP_POOL_MIB = 16
APPS_START_MIB = 642


def _partitions(app_pool_mib):
    return (
        # name, gptmake.py type, start MiB, size MiB
        ('EFI system', 'esp', 1, 64),
        ('RBT-BOOT', 'data', 65, 1),
        ('RBT-A', 'data', 66, 256),
        ('RBT-B', 'data', 322, 256),
        ('FSCPKG-BLOCKS', 'package-blocks', 578, 64),
        ('FSCAPP-BLOCKS', 'app-blocks', APPS_START_MIB, app_pool_mib),
        ('FSCPKG-BLOCKS-B', 'package-blocks', APPS_START_MIB + app_pool_mib, 64),
    )


def _disk_mib(partitions):
    _, _, start, size = partitions[-1]
    return start + size + 1  # The last MiB holds the backup GPT.


ESP, BOOT, SLOT_A, SLOT_B, PACKAGES_A, APPS, PACKAGES_B = PARTITIONS = _partitions(APP_POOL_MIB)
DISK_MIB = _disk_mib(PARTITIONS)  # 963, or 723 with the legacy pool.
GENERATION_PARTITIONS = (  # Version 2, 2435 MiB. Entries 1-4 and 6 are the same.
    ESP, BOOT, SLOT_A, SLOT_B,
    ('RBT-STATE', 'data', 578, 64),
    APPS,
    ('RBT-CAS', 'package-blocks', 898, 1536),
)
SLOTS = (SLOT_A, SLOT_B)
PUBLIC_KEY_BYTES = 32
DEDICATED_PADDING_MIB = 1  # On both sides of the partition in a dedicated_image.fsx image.

# ---- boot state -------------------------------------------------------------

STABLE, PENDING, TRIED = range(3)
RECORD_SECTORS = (0, 8)  # Relative to RBT-BOOT; seq 1 is at the first, then they alternate.
RECORD_BYTES = 512
MAGIC = b'RBTBOOT1'
HEADER = struct.Struct('<8sQQBB6x')  # magic, seq, high, good, phase
SLOT = struct.Struct('<QQ32s32s')    # At 32 and 112.
HASHED_BYTES = 480                   # Followed by their SHA-256.
INT64_MAX = (1 << 63) - 1            # The selector reads seq, high and generations as signed.


@dataclass(frozen=True)
class Slot:
    """An absent slot is all zero."""
    generation: int = 0
    length: int = 0
    digest: bytes = bytes(32)
    closure: bytes = bytes(32)


@dataclass(frozen=True)
class State:
    seq: int
    high: int
    good: int   # 0 = A, 1 = B
    phase: int  # STABLE, PENDING or TRIED
    slots: tuple[Slot, Slot]


def encode_state(state):
    body = HEADER.pack(MAGIC, state.seq, state.high, state.good, state.phase)
    body += b''.join(SLOT.pack(s.generation, s.length, s.digest, s.closure) for s in state.slots)
    body = body.ljust(HASHED_BYTES, b'\0')
    return body + sha256(body).digest()


def _valid_slot(slot, high):
    if slot.generation == 0:
        return slot == Slot()
    return (slot.generation <= high and 0 < slot.length <= SLOT_A[3] * MIB and any(slot.digest)
            and (slot.generation == 1 or any(slot.closure)))  # Generation 1 may have no packages.


def _valid_state(state):
    """Apply the selector's rules for the fields. `high` bounds the generations."""
    if not (0 < state.seq <= INT64_MAX and 0 < state.high <= INT64_MAX
            and state.good < len(SLOTS) and state.phase <= TRIED
            and all(_valid_slot(slot, state.high) for slot in state.slots)):
        return False
    a, b = (slot.generation for slot in state.slots)
    return (a != b and state.slots[state.good].generation != 0
            and (state.phase == STABLE or (a != 0 and b != 0)))


def decode_state(record):
    """Return the State, or None if the selector would refuse the record wherever it is stored.

    encode_state does not check the fields, so that fixtures can hold invalid ones.
    """
    if len(record) != RECORD_BYTES:
        return None
    _, seq, high, good, phase = HEADER.unpack_from(record)
    slots = tuple(Slot(*SLOT.unpack_from(record, HEADER.size + i * SLOT.size)) for i in range(2))
    state = State(seq, high, good, phase, slots)
    # Re-encoding checks the magic, zero padding and checksum together.
    return state if encode_state(state) == record and _valid_state(state) else None


def read_state(path):
    """Return the valid State with the highest seq; raise ValueError if there is none."""
    states = []
    with _open_regular(path) as disk:
        for sector, parity in zip(RECORD_SECTORS, (1, 0)):  # Odd seqs at the first, even at the second.
            disk.seek(BOOT[2] * MIB + sector * 512)
            state = decode_state(disk.read(RECORD_BYTES))
            if state and state.seq % 2 == parity:
                states.append(state)
    if not states:
        raise ValueError(f'{path}: no valid boot state')
    return max(states, key=lambda state: state.seq)


def verify_slot(path, index, slot):
    """Raise ValueError unless slot `index` (0 = A, 1 = B) holds the image `slot` describes."""
    if index not in range(len(SLOTS)):
        raise ValueError(f'invalid slot index {index}')
    name, _, start, size = SLOTS[index]
    if not 0 < slot.length <= size * MIB:
        raise ValueError(f'{name}: invalid image length {slot.length}')
    with _open_regular(path) as disk:
        disk.seek(start * MIB)
        if _copy(disk, slot.length) != slot.digest:
            raise ValueError(f'{name}: image does not match its SHA-256')


# ---- files ------------------------------------------------------------------

@contextmanager
def _open_regular(path):
    # O_NONBLOCK keeps a FIFO from hanging the open before it can be rejected.
    with open(path, 'rb', opener=lambda name, flags: os.open(name, flags | os.O_NONBLOCK)) as file:
        if not stat.S_ISREG(os.fstat(file.fileno()).st_mode):
            raise ValueError(f'{path}: not a regular file')
        yield file


def _create(path, size=0):
    """Create a private file that reads as zeros. The caller closes it."""
    file = open(os.open(path, os.O_RDWR | os.O_CREAT | os.O_EXCL, 0o600), 'r+b')
    os.fchmod(file.fileno(), 0o600)  # Whatever the umask is.
    file.truncate(size)
    return file


def _copy(source, length, target=None, offset=0):
    """Hash exactly `length` bytes, also writing the nonzero chunks to `target`, if any."""
    digest = sha256()
    while length:
        chunk = source.read(min(CHUNK, length))
        if not chunk:
            raise ValueError(f'{source.name}: truncated')
        digest.update(chunk)
        if target and chunk != ZEROS[:len(chunk)]:  # The target already reads as zeros.
            target.seek(offset)
            target.write(chunk)
        offset += len(chunk)
        length -= len(chunk)
    return digest.digest()


def _copy_input(path, limit, target, offset=0):
    """Copy a whole input file that must not change meanwhile. Return its length and SHA-256."""
    def version(file):
        info = os.fstat(file.fileno())
        return info.st_size, info.st_mtime_ns, info.st_ctime_ns

    with _open_regular(path) as source:
        before = version(source)
        length = before[0]
        if not 0 < length <= limit:
            raise ValueError(f'{path}: size {length} is not in 1..{limit} bytes')
        digest = _copy(source, length, target, offset)
        if source.read(1) or version(source) != before:
            raise ValueError(f'{path}: changed while being copied')
    return length, digest


# ---- build ------------------------------------------------------------------

def _run(*args):
    subprocess.run([str(arg) for arg in args], cwd=REPO, check=True, stdout=subprocess.DEVNULL,
                   env={**os.environ, 'MTOOLS_SKIP_CHECK': '1'})


def _make_esp(scratch, selector):
    esp, staged, fonts = scratch / 'esp.raw', scratch / 'selector.efi', scratch / 'fonts.rbtf'
    size = ESP[3] * MIB
    with _create(staged) as target:
        length, _ = _copy_input(selector, size, target)
        target.truncate(length)  # Restore any skipped zero tail.
    _run(sys.executable, '-B', 'scripts/mk_font_pack.py', '--desktop', fonts)
    _create(esp, size).close()
    _run('mkfs.fat', '-F', '32', '-s', '1', '-S', '512', '-n', 'RBT-ESP', esp)
    _run('mmd', '-i', esp, '::/EFI', '::/EFI/BOOT', '::/firmware', '::/licenses')
    _run('mcopy', '-i', esp, staged, '::/EFI/BOOT/BOOTX64.EFI')
    _run('mcopy', '-i', esp, fonts, '::/firmware/fonts.rbtf')
    _run('mcopy', '-i', esp, *(REPO / 'assets/fonts' / name for name in FONT_LICENSES), '::/licenses/')
    if ART_SOURCE.is_dir() and shutil.which('ffmpeg'):
        art = scratch / 'art'
        _run(sys.executable, '-B', 'scripts/mk_desktop_art.py', '--source', ART_SOURCE, art)
        _run('mcopy', '-i', esp, *(art / name for name in ART_FILES), '::/firmware/')
    else:
        print(f'Note: no desktop art on the ESP, it needs {ART_SOURCE} and ffmpeg', file=sys.stderr)
    return esp


def _provision(scratch, script, *defines, options=()):
    image = scratch / f'{script}.raw'
    _run('dotnet', 'fsi', *(f'--define:{name}' for name in defines), f'scripts/storage/{script}',
         *options, image)
    return image


def _copy_partition(image, disk, partition, padding_mib=0):
    _, _, start, size = partition
    with _open_regular(image) as source:
        if os.fstat(source.fileno()).st_size != (size + 2 * padding_mib) * MIB:
            raise ValueError(f'{image}: unexpected image size')
        source.seek(padding_mib * MIB)
        _copy(source, size * MIB, disk, start * MIB)


@contextmanager
def _publishing(destination):
    """Yield a private directory and the path in it at which to build and fsync the disk.

    The disk is published at `destination` only if the body succeeds.
    """
    # Fail early; os.link below is what guarantees that nothing is replaced.
    if os.path.lexists(destination):
        raise FileExistsError(f'{destination}: already exists')
    with tempfile.TemporaryDirectory(prefix='.rbt-disk-', dir=destination.parent) as temporary:
        scratch = Path(temporary).absolute()  # Tools run in REPO.
        image = scratch / 'disk.raw'
        yield scratch, image
        os.link(image, destination)  # Atomic; fails if any entry has this name, even a dangling symlink.
        directory = os.open(destination.parent, os.O_RDONLY | os.O_DIRECTORY)
        try:
            os.fsync(directory)
        finally:
            os.close(directory)


def _make_gpt(image, partitions):
    _run(sys.executable, REPO / 'scripts/storage/gptmake.py', image, _disk_mib(partitions), 512,
         *(':'.join(map(str, partition)) for partition in partitions))


def build(destination: Path, selector: Path, efi: Path, *, legacy: bool = False) -> State:
    """Create the disk at `destination`, which must not exist, and return its boot state.

    `legacy` selects the old layout with a 16 MiB application pool.
    """
    partitions = _partitions(LEGACY_APP_POOL_MIB) if legacy else PARTITIONS
    *_, apps_partition, packages_b = partitions
    with _publishing(Path(destination)) as (scratch, image):
        with _create(image) as disk:
            _make_gpt(image, partitions)

            # Copy the inputs first: bad ones should fail before the slow provisioners.
            length, digest = _copy_input(efi, SLOT_A[3] * MIB, disk, SLOT_A[2] * MIB)
            _copy_partition(_make_esp(scratch, selector), disk, ESP)
            packages = _provision(scratch, 'package_disk.fsx', 'RBO_HOST', 'VFS_SCOPE_HOST', 'HOST_TEST')
            for partition in (PACKAGES_A, packages_b):
                _copy_partition(packages, disk, partition, DEDICATED_PADDING_MIB)
            apps = _provision(scratch, 'app_disk.fsx', 'HOST_TEST',
                              options=('--legacy-app-pool',) if legacy else ())
            _copy_partition(apps, disk, apps_partition, DEDICATED_PADDING_MIB)

            state = State(seq=1, high=1, good=0, phase=STABLE, slots=(Slot(1, length, digest), Slot()))
            disk.seek(BOOT[2] * MIB + RECORD_SECTORS[0] * 512)
            disk.write(encode_state(state))
            disk.flush()
            os.fsync(disk.fileno())
    return state


def _read_public_key(path):
    with _open_regular(path) as file:
        key = file.read(PUBLIC_KEY_BYTES + 1)
    if len(key) != PUBLIC_KEY_BYTES or not any(key):
        raise ValueError(f'{path}: not a raw {PUBLIC_KEY_BYTES}-byte public key')
    return key


def _release_directory(path):
    path = Path(path).resolve(strict=True)
    if not path.is_dir():
        raise ValueError(f'{path}: not a directory')
    return path


def build_generation(destination: Path, selector: Path, release: Path,
                     package_public: Path, boot_public: Path, *,
                     retain_candidate: Path | None = None) -> State:
    """Create a version 2 disk at `destination`, which must not exist, and return its boot state.

    Slot A gets the signed release in the directory `release`. The keys are files.
    `retain_candidate` is the directory of a newer release, signed with the same keys, to keep
    in the package store as the update candidate. The boot state does not mention it.
    """
    release = _release_directory(release)
    candidate = () if retain_candidate is None else (_release_directory(retain_candidate),)
    keys = [_read_public_key(path) for path in (package_public, boot_public)]
    if keys[0] == keys[1]:
        raise ValueError('the package and boot public keys must differ')

    with _publishing(Path(destination)) as (scratch, image):
        # Private copies, so that the keys used are the keys checked above.
        key_paths = [scratch / 'package.pub', scratch / 'boot.pub']
        for path, key in zip(key_paths, keys):
            with _create(path) as file:
                file.write(key)
        with _create(image) as disk:
            _make_gpt(image, GENERATION_PARTITIONS)
            _copy_partition(_make_esp(scratch, selector), disk, ESP)
            apps = _provision(scratch, 'app_disk.fsx', 'HOST_TEST')
            _copy_partition(apps, disk, APPS, DEDICATED_PADDING_MIB)
            disk.flush()
            os.fsync(disk.fileno())

        # With the disk closed here, this fills RBT-CAS, RBT-A and RBT-BOOT, and fsyncs it.
        _run('dotnet', 'fsi', '--define:RBO_HOST', '--define:VFS_SCOPE_HOST', '--define:HOST_TEST',
             'scripts/storage/generation_disk.fsx', release, *key_paths, image, *candidate)

        state = read_state(image)
        slot = state.slots[0]
        # Provisioning writes the first state redundantly, as seq 1 and then seq 2.
        if (state.seq not in (1, 2)
                or state != State(seq=state.seq, high=slot.generation, good=0, phase=STABLE,
                                  slots=(slot, Slot()))
                or not any(slot.closure)):
            raise ValueError('unexpected boot state after provisioning')
        verify_slot(image, 0, slot)
    return state


def main():
    parser = argparse.ArgumentParser(description='Build a new persistent development disk for KVM.')
    mode = parser.add_mutually_exclusive_group(required=True)
    mode.add_argument('--trusted-bootstrap', nargs=3, type=Path,
                      metavar=('SELECTOR_EFI', 'DESKTOP_EFI', 'NEW_DISK'),
                      help='install local, unsigned inputs as generation 1 with no packages')
    mode.add_argument('--signed-generation', nargs=5, type=Path,
                      metavar=('SELECTOR_EFI', 'RELEASE_DIR', 'PACKAGE_PUB', 'BOOT_PUB', 'NEW_DISK'),
                      help='install a signed release on the version 2 layout; keys are raw Ed25519')
    parser.add_argument('--legacy-app-pool', action='store_true',
                        help='use the old layout with a 16 MiB application pool')
    parser.add_argument('--retain-candidate', type=Path, metavar='G2_DIR',
                        help='also preload a newer signed release as the update candidate')
    args = parser.parse_args()
    if args.signed_generation and args.legacy_app_pool:
        parser.error('--legacy-app-pool requires --trusted-bootstrap')
    if args.retain_candidate is not None and not args.signed_generation:
        parser.error('--retain-candidate requires --signed-generation')
    *inputs, destination = args.signed_generation or args.trusted_bootstrap
    try:
        if args.signed_generation:
            state = build_generation(destination, *inputs, retain_candidate=args.retain_candidate)
        else:
            state = build(destination, *inputs, legacy=args.legacy_app_pool)
    except (OSError, ValueError, subprocess.CalledProcessError) as error:
        sys.exit(f'Cannot create {destination}: {error}')
    slot = state.slots[0]
    print(f'Created {destination}: slot A generation {slot.generation}, {slot.length} bytes, '
          f'sha256 {slot.digest.hex()}')
    if args.retain_candidate is not None:
        print(f'Retained the release in {args.retain_candidate} as the update candidate')


if __name__ == '__main__':
    main()
