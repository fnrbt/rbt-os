#!/usr/bin/env python3
"""Install and run your own persistent RBT-OS desktop guest under KVM, as your user.

  persistent_vm.py init-keys                         create the signing keys, once
  persistent_vm.py install SELECTOR_EFI RELEASE_DIR  create the guest from signed generation 1
  persistent_vm.py start  [--trial]                  power on, and wait until QEMU answers
  persistent_vm.py ready  [--trial]                  wait until the latest boot's desktop is ready
  persistent_vm.py status [--trial]                  show the unit and the boot state on the disk
  persistent_vm.py stop   [--trial]                  CUT THE POWER: the guest is not shut down
  persistent_vm.py clone-trial                       copy the stopped guest to a new trial guest
  persistent_vm.py notes-save  [--trial]             change the Notes counter of the stopped guest, and keep it
  persistent_vm.py notes-check [--trial]             after an update, require that same counter in Notes

Everything is in ~/.local/share/rbt-os-dev: the guest in vm/ and its copy in trial/. Nothing existing is
ever overwritten, and nothing here deletes a guest. To see and use the desktop:

  vncviewer ~/.local/share/rbt-os-dev/vm/desktop.sock      (or trial/desktop.sock)

First run init-keys. Then sign generation 1 with those keys, which publish_desktop.py describes:

  umask 077; dotnet run --project tools/package-release -- publish-boot RELEASE_DIR \\
      KEYS/package.pem KEYS/boot.pem desktop-dev 1 DESKTOP_EFI --notes-rbo FILE --userspace FILE ...

RELEASE_DIR needs a version 2 envelope, pkg-notes and rbt-init; running a machine as a VM also needs
--compositor. No symlink is accepted in its path or in it. install prints the bootstrap digest that
`publish_desktop.py publish 2` requires. The guest gets copies of the public keys only.

The guest looks for updates at 10.0.2.2:18764, which is port 18764 on this host's loopback. Nothing here
listens there. To rehearse an update, stop the guest, run clone-trial, and use --trial from then on.

A running guest is the transient user unit rbt-os-dev-vm or rbt-os-dev-trial; nothing is enabled at login.
It holds /srv/rbt/dev/locks/qemu.lock until it stops, so only one guest runs at a time. QEMU's own messages are in
`journalctl --user -u UNIT`. serial.log covers every reboot since the last start, which renames the
previous one to serial.N.log. Every command on an existing guest but status holds its operation.lock while it
works, so stop is refused while ready still waits: interrupt ready first. An update tool gets the lock and
qmp.sock, which serves one client at a time, from control().

notes-save and notes-check are optional. Each cold boots the guest's own disk once, offline and straight into
the signed Notes, and powers it off again. notes-save adds one to the counter there and keeps a picture of it
in notes.card. notes-check passes only on a newer generation that shows exactly the same picture, and then
renames it to notes.N.card. Do not touch the counter in between.

A guest renders with the host's Intel iGPU, resolved via /dev/dri/by-path/pci-0000:00:02.0-render. QEMU_BIN, OVMF_CODE and OVMF_VARS override
the host's files, and QEMU gets QEMU_MODULE_DIR if it is set. install needs what installed_disk.py needs, and
the Notes commands need Pillow.
"""
from contextlib import ExitStack, chdir, contextmanager
from pathlib import Path
import argparse
import fcntl
import itertools
import os
import re
import shutil
import signal
import stat
import subprocess
import sys
import tempfile
import time

from installed_disk import ESP, MIB, STABLE, Slot, build_generation, read_state
from installed_ui import read_log
from publish_desktop import (NOTES_PACKAGE, check, check_private, fsync, package_refs, private_dir, read, read_input,
                             sha256)
from qemu_session import qmp, qmp_session
from test_installed_boot import (GENERATION_BYTES, GENERATION_PACKAGES, PERSISTENT, BootRelease, boot,
                                 check_generation, load_packages, package_objects, release_packages)
from test_package_boot import host_files
import publish_desktop

BASE = publish_desktop.SHARE / 'rbt-os-dev'
VM, TRIAL = BASE / 'vm', BASE / 'trial'
FILES = ('disk.raw', 'vars.fd', 'package.pub', 'boot.pub', 'source.bin', 'operation.lock')  # And g1/.
SOURCE = bytes((10, 0, 2, 2)) + (18764).to_bytes(2, 'big')
RELEASE_FILES = {'manifest': publish_desktop.MAX_MANIFEST, 'manifest.sig': 64,
                 'boot.manifest': publish_desktop.MAX_ENVELOPE, 'boot.sig': 64}
RELEASE_DIRECTORIES = {'objects': publish_desktop.MAX_APP_OBJECT, 'boot': publish_desktop.CHUNK}
MAX_VARS = 64 * MIB

CARD = 'notes.card'  # The generation that showed it, in 8 bytes, then the RGB pixels.
CARD_BYTES = 410 * 43 * 3  # What test_profile_boot.notes_card crops.

QEMU = '/usr/bin/qemu-system-x86_64'
RENDER_NODE_BY_PATH = '/dev/dri/by-path/pci-0000:00:02.0-render'
INTEL_VK_ICD = '/usr/share/vulkan/icd.d/intel_icd.json'
LOCK = '/srv/rbt/dev/locks/qemu.lock'
# The file must exist: it is never created here. This shell keeps the lock until QEMU has exited, because QEMU
# may close descriptors that it inherits. So the shell must not exec QEMU, nor die first when the unit is
# stopped, which signals both. QEMU does not inherit the trap.
HOLD_LOCK = ('exec 9<"$1" || exit 1; flock -n 9 || { echo "$1: in use by another VM" >&2; exit 1; }; '
             'shift; trap : TERM; "$@"; exit $?')
STOPPED = ('inactive', 'failed')
START_SECONDS = 30
READY_SECONDS = 180

# Lines of a nested VM start with [G<number>], and say nothing about this guest.
HOST_LINE = r'^(?!\[G\d+\]).*'
NEW_BOOT = re.compile(HOST_LINE + r'(?:RBT-SELECTOR: |\[UPDATES\] restarting$)', re.M)
READY = re.compile(HOST_LINE + r'\[HOME-UPDATE\] ready$', re.M)
PANIC = re.compile(HOST_LINE + r'(?:KERNEL PANIC|\[PANIC\]).*', re.M)


# ---- files ------------------------------------------------------------------

def absent(path):
    check(not os.path.lexists(path), f'{path}: already exists')


def write(path, data):
    with open(path, 'xb') as file:  # Private through the umask, which check_vm verifies.
        file.write(data)


def set_aside(path):
    """Rename NAME.EXT to the first free NAME.N.EXT."""
    names = (path.with_name(f'{path.stem}.{n}{path.suffix}') for n in itertools.count(1))
    path.rename(next(name for name in names if not os.path.lexists(name)))


def private_file(path):
    info = path.lstat()
    check_private(path, info, stat.S_ISREG, 0o600)
    check(info.st_nlink == 1, f'{path}: has other hard links')
    return info


def check_vm(root):
    """Require a complete guest directory that only this user can reach."""
    for path in (BASE, root, root / 'g1'):
        private_dir(path)
    for name in FILES:
        private_file(root / name)
    check((root / 'disk.raw').lstat().st_size == GENERATION_BYTES, f'{root}/disk.raw: wrong size')


@contextmanager
def new_vm(target):
    """Yield a private directory to fill. It becomes `target`, which must not exist, only if the body succeeds."""
    BASE.mkdir(mode=0o700, parents=True, exist_ok=True)
    private_dir(BASE)
    absent(target)
    with tempfile.TemporaryDirectory(prefix='.new-', dir=BASE) as temporary:
        stage = Path(temporary) / target.name
        stage.mkdir(mode=0o700)
        yield stage
        check_vm(stage)
        for path in (*stage.rglob('*'), stage):
            fsync(path)
        target.mkdir(mode=0o700)  # Fails if it exists; the rename can then only replace this empty directory.
        os.rename(stage, target)
    fsync(BASE)


@contextmanager
def operating(root):
    """Hold the guest's operation lock, and require its files to be safe to use."""
    private_dir(BASE)
    private_dir(root)
    path = root / 'operation.lock'
    private_file(path)
    fd = os.open(path, os.O_RDONLY | os.O_NOFOLLOW | os.O_CLOEXEC)
    try:
        try:
            fcntl.flock(fd, fcntl.LOCK_EX | fcntl.LOCK_NB)
        except BlockingIOError:
            raise RuntimeError(f'{root}: in use by another operation') from None
        check_vm(root)
        yield
    finally:
        os.close(fd)


# ---- keys and installation --------------------------------------------------

def init_keys():
    keys = publish_desktop.KEYS
    # Any of these may depend on keys that are already in use somewhere.
    for path in (keys, publish_desktop.RELEASES, publish_desktop.BOOTSTRAP, VM, TRIAL):
        absent(path)
    keys.parent.mkdir(mode=0o700, parents=True, exist_ok=True)
    keys.mkdir(mode=0o700)
    try:
        for role in publish_desktop.ROLES:
            private, public = keys / f'{role}.pem', keys / f'{role}.public.pem'
            for args in (('genpkey', '-algorithm', 'ED25519', '-out', private),
                         ('pkey', '-in', private, '-pubout', '-out', public)):
                check(publish_desktop.openssl(*args).returncode == 0, f'openssl {args[0]} failed for the {role} key')
            der = publish_desktop.public_der(public, '-pubin')
            write(keys / f'{role}.pub', der[len(publish_desktop.SPKI_PREFIX):])
        publish_desktop.check_keys(signing=True)
        for path in (*keys.iterdir(), keys, keys.parent):
            fsync(path)
    except BaseException:
        shutil.rmtree(keys, ignore_errors=True)  # Made above, and never used.
        raise
    print(f'Created signing keys in {keys}')


def copy_release(source, target):
    """Copy the files of a release, following no symlink. BootRelease then checks the copy."""
    source = Path(os.path.abspath(source))
    check(set(os.listdir(source)) == RELEASE_FILES.keys() | RELEASE_DIRECTORIES.keys(),
          f'{source}: missing or unexpected files')
    target.mkdir(mode=0o700)
    for name, limit in RELEASE_FILES.items():
        write(target / name, read_input(source / name, limit))
    for directory, limit in RELEASE_DIRECTORIES.items():
        (target / directory).mkdir(mode=0o700)
        for name in os.listdir(source / directory):
            write(target / directory / name, read_input(source / directory / name, limit))


def add_release(stage, keys, source):
    """Copy the public keys in `keys` and the release in `source`. Return the release, fully verified."""
    for role in publish_desktop.ROLES:
        write(stage / f'{role}.pub', read(keys / f'{role}.pub', 32))
    copy_release(source, stage / 'g1')
    release = BootRelease(stage / 'g1', 1)
    check(release.indexed, f'{source}: needs a version 2 boot envelope')
    package_objects(release)
    assets, _ = load_packages(release)
    missing = GENERATION_PACKAGES - assets.keys()
    check(not missing, f'{source}: missing packages {sorted(missing)}')
    return release


def install(selector, source):
    publish_desktop.check_keys(signing=False)
    with new_vm(VM) as stage:
        release = add_release(stage, publish_desktop.KEYS, source)
        efi = stage.parent / 'selector.efi'  # A snapshot, removed with the staging directory.
        write(efi, read_input(selector, ESP[3] * MIB))
        host_files()
        write(stage / 'vars.fd', Path(os.environ['OVMF_VARS']).read_bytes())
        write(stage / 'source.bin', SOURCE)
        write(stage / 'operation.lock', b'')
        build_generation(stage / 'disk.raw', efi, stage / 'g1', stage / 'package.pub', stage / 'boot.pub')
        check_generation(stage / 'disk.raw', release)
    print(f'Installed generation 1 in {VM}\n'
          f'For publish_desktop.py publish 2: --bootstrap-sha256 {release.digest.hex()}')


def clone(source, target):
    """Copy a stopped guest, whose operation lock the caller holds, without its logs and sockets."""
    with new_vm(target) as stage:
        add_release(stage, source, source / 'g1')
        write(stage / 'vars.fd', read(source / 'vars.fd', MAX_VARS))
        write(stage / 'source.bin', read(source / 'source.bin', len(SOURCE)))
        write(stage / 'operation.lock', b'')
        subprocess.run(['cp', '--sparse=always', '--reflink=auto', '--',
                        str(source / 'disk.raw'), str(stage / 'disk.raw')], check=True)
        read_state(stage / 'disk.raw')  # Raises if there is no valid boot state.


def clone_trial():
    with operating(VM):
        check_stopped(VM)
        clone(VM, TRIAL)
    print(f'Copied {VM} to {TRIAL}')


# ---- unit -------------------------------------------------------------------

def unit_name(root):
    return f'rbt-os-dev-{root.name}.service'


def systemctl(*args):
    return subprocess.run(['systemctl', '--user', *args], stdin=subprocess.DEVNULL, capture_output=True, text=True)


def unit_state(root):
    result = systemctl('show', '--property=ActiveState', '--value', unit_name(root))
    state = result.stdout.strip()
    check(result.returncode == 0 and state, f'{unit_name(root)}: cannot read its state: {result.stderr.strip()}')
    return state


def check_stopped(root):
    state = unit_state(root)
    check(state in STOPPED, f'{unit_name(root)} is {state}: stop it first')


class Unit:
    """The part of Popen that qmp_session uses, for a guest that systemd runs."""

    def __init__(self, root):
        self.root = root

    def poll(self):
        return 1 if unit_state(self.root) in STOPPED else None


@contextmanager
def monitor(root, deadline):
    """Yield a QMP session."""
    with ExitStack() as stack:
        try:
            with chdir(root):  # qmp_session connects to a relative socket path.
                stream = qmp_session(Unit(root), stack, deadline)
        except TimeoutError:
            raise RuntimeError(f'{root}/qmp.sock: no greeting; is another QMP client connected?') from None
        yield stream


def holding(lock):
    """Return the command prefix that runs the rest while holding `lock`, or fails if it is busy."""
    return ['/bin/bash', '-c', HOLD_LOCK, 'bash', str(lock)]


@contextmanager
def resource_lock():
    """Hold the same lock as `holding`, for a QEMU that this process runs."""
    with open(LOCK, 'rb') as file:
        try:
            fcntl.flock(file, fcntl.LOCK_EX | fcntl.LOCK_NB)
        except BlockingIOError:
            raise RuntimeError(f'{LOCK}: in use by another VM') from None
        yield


def qemu_binary():
    qemu = os.path.abspath(os.environ.get('QEMU_BIN') or QEMU)
    check(os.access(qemu, os.X_OK), f'{qemu}: not executable')
    return qemu


def resolve_render_node():
    """Resolve the Intel Arrow Lake iGPU render node via stable PCI by-path (never hardcoded renderD128)."""
    node = os.environ.get('RBT_RENDER_NODE') or RENDER_NODE_BY_PATH
    resolved = os.path.realpath(node)
    check(os.access(resolved, os.R_OK | os.W_OK), f'{node} ({resolved}): not accessible')
    return resolved


def qemu_command():
    """Return the command that runs a guest in its own directory."""
    qemu = qemu_binary()
    render_node = resolve_render_node()
    host_files()
    return [qemu, '-machine', 'q35,accel=kvm', '-cpu', 'host', '-m', '6144', '-smp', '4',
            '-drive', 'if=pflash,format=raw,readonly=on,file=' + os.environ['OVMF_CODE'],
            '-drive', 'if=pflash,format=raw,file=vars.fd',
            '-drive', 'if=none,id=disk,file=disk.raw,format=raw',
            '-device', 'nvme,drive=disk,serial=INSTALLED,bootindex=1',
            '-vga', 'none', '-device', 'virtio-gpu-gl-pci,xres=1024,yres=768',
            '-display', f'egl-headless,rendernode={render_node}', '-vnc', 'unix:desktop.sock',
            '-serial', 'file:serial.log', '-monitor', 'none', '-qmp', 'unix:qmp.sock,server=on,wait=off',
            '-netdev', 'user,id=net,ipv6=off', '-device', 'virtio-net-pci,netdev=net,romfile=',
            '-fw_cfg', 'name=opt/rbt-os/desktop-home,string=1',
            '-fw_cfg', 'name=opt/fsc/start-profile,string=desktop',
            '-fw_cfg', 'name=opt/fsc/app-blocks,string=1',
            '-fw_cfg', 'name=opt/fsc/theme,string=motif',  # The classic bar, where installed_ui.py clicks.
            '-fw_cfg', 'name=opt/fsc/package-key,file=package.pub',
            '-fw_cfg', 'name=opt/fsc/boot-key,file=boot.pub',
            '-fw_cfg', 'name=opt/fsc/package-source,file=source.bin']


def clear_run_files(root):
    """Remove the sockets of the previous run and set its serial log aside. Refuse anything else there."""
    for name in ('qmp.sock', 'desktop.sock'):
        path = root / name
        if os.path.lexists(path):
            info = path.lstat()
            check(stat.S_ISSOCK(info.st_mode) and info.st_uid == os.getuid(), f'{path}: not a socket that you own')
            path.unlink()
    log = root / 'serial.log'
    if os.path.lexists(log):
        private_file(log)
        set_aside(log)


def start(root):
    command = qemu_command()
    unit = unit_name(root)
    modules = os.environ.get('QEMU_MODULE_DIR')
    vk_icd = os.environ.get('VK_ICD_FILENAMES') or INTEL_VK_ICD
    with operating(root):
        check_stopped(root)
        clear_run_files(root)
        # HOLD_LOCK is full of $ signs, which are for the shell and not for systemd.
        result = subprocess.run(
            ['systemd-run', '--user', '--collect', '--quiet', '--expand-environment=no', f'--unit={unit}',
             '--property=Type=exec', '--property=UMask=0077', f'--working-directory={root}',
             f'--setenv=VK_ICD_FILENAMES={vk_icd}',
             *([f'--setenv=QEMU_MODULE_DIR={modules}'] if modules else []), '--', *holding(LOCK), *command],
            stdin=subprocess.DEVNULL)
        # Outside the try: a unit of this name is then not the one asked for here, and must not be stopped.
        check(result.returncode == 0, f'systemd-run did not start {unit}')
        try:
            with monitor(root, time.monotonic() + START_SECONDS) as stream:
                status = qmp(stream, 'query-status')['status']
            check(status == 'running', f'the guest is {status}')
        except BaseException:
            systemctl('stop', unit)  # Leave nothing half started. The unit may be gone already.
            print(f'{unit} did not start; see: journalctl --user -u {unit}', file=sys.stderr)
            raise
    print(f'Started {unit}; desktop: vncviewer {root}/desktop.sock')


def stop(root):
    """Cut the power. QEMU still writes out what the guest had already sent to its disk."""
    unit = unit_name(root)
    with operating(root):
        if unit_state(root) in STOPPED:
            print(f'{unit} is not running')
            return
        result = systemctl('stop', unit)
        check(result.returncode == 0, f'cannot stop {unit}: {result.stderr.strip()}')
        check_stopped(root)
    print(f'Stopped {unit}')


def desktop_ready(log):
    """Whether the latest boot in a serial log reached the desktop. Raise if it panicked."""
    boots = list(NEW_BOOT.finditer(log))
    if not boots:
        return False
    latest = log[boots[-1].end():]
    if panic := PANIC.search(latest):
        raise RuntimeError(panic[0])
    return READY.search(latest) is not None


@contextmanager
def control(root):
    """Yield the QMP stream of a running guest, once the desktop of its latest boot is ready.

    Holds the guest's operation lock throughout, also while waiting for the desktop.
    """
    with operating(root):
        state = unit_state(root)
        check(state == 'active', f'{unit_name(root)} is {state}')
        deadline = time.monotonic() + READY_SECONDS
        with monitor(root, deadline) as stream:
            while True:
                status = qmp(stream, 'query-status')['status']  # Also notices that QEMU has exited.
                if desktop_ready(read_log(root / 'serial.log')) and status == 'running':
                    break
                check(time.monotonic() < deadline, f'the desktop was not ready after {READY_SECONDS} s; '
                                                   f'the guest is {status}; see {root}/serial.log')
                time.sleep(.5)
            yield stream


def ready(root):
    with control(root):
        print(f'{unit_name(root)}: desktop ready')


def status(root):
    check_vm(root)
    state = read_state(root / 'disk.raw')
    phase = ('stable', 'pending', 'tried')[state.phase]
    slots = ' '.join(f'{name}={slot.generation or "empty"}' for name, slot in zip('AB', state.slots))
    print(f'{unit_name(root)}: {unit_state(root)}\n'
          f'{root}/disk.raw: generations {slots}, good={"AB"[state.good]} high={state.high} {phase}')


# ---- Notes across an update -------------------------------------------------

def notes_target(root):
    """Return the stable boot state, the generation it boots and the version of Notes signed in that release."""
    state = read_state(root / 'disk.raw')
    check(state.phase == STABLE, f'{root}: an update or rollback is not confirmed yet; start the guest first')
    slot = state.slots[state.good]
    generation = slot.generation
    # test_installed_boot.boot derives the slot from the generation, and would fail only after the click.
    check(state.good == (generation == 2),
          f'{root}: Notes cannot be checked on generation {generation} in slot {"AB"[state.good]}')
    source = root / 'g1' if generation == 1 else publish_desktop.GENERATIONS / str(generation)
    release = BootRelease(source, generation)
    check(slot == Slot(generation, release.length, release.digest, release.closure),
          f'{root}: slot {"AB"[state.good]} does not hold the release in {source}')
    refs = package_refs(release_packages(release))
    check(NOTES_PACKAGE in refs, f'{source}: has no {NOTES_PACKAGE}')
    return state, generation, refs[NOTES_PACKAGE][0]


def boot_notes(root, label, target, click=False):
    """Cold boot the guest's own disk into Notes, offline. Return its counter card, or (before, after) if click."""
    state, generation, version = target
    os.environ['QEMU_BIN'] = qemu_binary()
    host_files()
    with tempfile.TemporaryDirectory(prefix='.notes-', dir=root) as temporary:
        # The log, socket and screenshots of this boot stay in here, away from those of the guest.
        work = Path(temporary)
        for name in ('disk.raw', 'vars.fd'):
            (work / name).symlink_to(root / name)
        for name in ('package.pub', 'boot.pub'):
            write(work / name, read(root / name, 32))
        result = boot(work, label, generation, [(0, state.high, 'ready')], (state.high, state.good, STABLE),
                      marker=PERSISTENT, notes=label, click=click, generation=True, notes_version=version)
    after = read_state(root / 'disk.raw')
    check(after == state, f'the boot changed the boot record: {state} -> {after}')
    return result


def check_no_card(root):
    check(not os.path.lexists(root / CARD), f'{root / CARD}: exists; notes-check has not passed since notes-save')


def save_card(root, generation, before, after):
    check(len(after) == CARD_BYTES and after != before, 'the click did not change the Notes counter')
    write(root / CARD, generation.to_bytes(8, 'little') + after)
    fsync(root / CARD)
    fsync(root)


def load_card(root, generation):
    """Return the saved card, which must be from a generation older than this one."""
    path = root / CARD
    check(os.path.lexists(path), f'{path}: missing; run notes-save before the update')
    data = read(path, 8 + CARD_BYTES)
    check(len(data) == 8 + CARD_BYTES, f'{path}: truncated')
    saved = int.from_bytes(data[:8], 'little')
    check(saved < generation, f'{path}: saved on generation {saved}, and the guest is on {generation}: not updated')
    return data[8:]


def accept_card(root, saved, card):
    """Require the saved card, and set its file aside. A mismatch leaves it in place."""
    check(card == saved, f'the Notes counter changed: sha256 {sha256(card)}, expected {sha256(saved)}')
    set_aside(root / CARD)
    fsync(root)


def notes_save(root):
    with operating(root):
        check_stopped(root)
        check_no_card(root)
        target = _, generation, version = notes_target(root)
        with resource_lock():
            before, after = boot_notes(root, 'notes-save', target, click=True)
        save_card(root, generation, before, after)
    print(f'Saved the counter of Notes {version} on generation {generation}: sha256 {sha256(after)}')


def notes_check(root):
    with operating(root):
        check_stopped(root)
        target = _, generation, version = notes_target(root)
        saved = load_card(root, generation)
        with resource_lock():
            card = boot_notes(root, 'notes-check', target)
        accept_card(root, saved, card)
    print(f'Notes {version} on generation {generation} kept the saved counter: sha256 {sha256(card)}')


def main():
    os.umask(0o077)
    signal.signal(signal.SIGTERM, lambda signo, _: sys.exit(128 + signo))  # Unwind the context managers.
    parser = argparse.ArgumentParser(description='Install and run your own persistent RBT-OS desktop guest.')
    commands = parser.add_subparsers(dest='command', required=True)
    commands.add_parser('init-keys', help='create the signing keys, if nothing uses any yet')
    command = commands.add_parser('install', help='create the guest from a signed generation 1')
    command.add_argument('selector', type=Path, metavar='SELECTOR_EFI')
    command.add_argument('release', type=Path, metavar='RELEASE_DIR')
    commands.add_parser('clone-trial', help='copy the stopped guest to a new trial guest')
    actions = {'start': (start, 'power on, and wait until QEMU answers'),
               'stop': (stop, 'cut the power, without shutting the guest down'),
               'status': (status, 'show the unit and the boot state on the disk'),
               'ready': (ready, "wait until the latest boot's desktop is ready"),
               'notes-save': (notes_save, 'boot the stopped guest offline, change its Notes counter and keep it'),
               'notes-check': (notes_check, 'after an update, boot the stopped guest offline and require that counter')}
    for name, (_, text) in actions.items():
        command = commands.add_parser(name, help=text)
        command.add_argument('--trial', action='store_true', help='use the trial guest')
    args = parser.parse_args()
    try:
        if args.command == 'init-keys':
            init_keys()
        elif args.command == 'install':
            install(args.selector, args.release)
        elif args.command == 'clone-trial':
            clone_trial()
        else:
            actions[args.command][0](TRIAL if args.trial else VM)
    except (OSError, RuntimeError, ValueError, subprocess.SubprocessError) as error:
        sys.exit(f'error: {error}')


if __name__ == '__main__':
    main()
