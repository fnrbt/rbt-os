#!/usr/bin/env python3
"""Acceptance of the environments and their providers under real nested KVM on vst.

test_environment.py EFI [process|vm|cpu|block|link|memory|window|device|device-denied|all]

Each mode is one cold boot of EFI with its own firmware variables and logs:
  process/  opt/rbt-os/env-process: a ring-3 process environment
  vm/       opt/rbt-os/env-vm: a nested VM that boots the same EFI (opt/rbt-os/env-image)
  cpu/      opt/rbt-os/env-cpu: the CPU provider
  block/    opt/rbt-os/env-block: the scoped block provider
  link/     opt/rbt-os/env-link: the hypervisor link
  memory/   opt/rbt-os/env-memory: environment memory
  window/   opt/rbt-os/env-window: the window provider
  device/   opt/rbt-os/env-device: an edu device behind the IOMMU, granted to both
  device-denied/  the device boot without interrupt remapping: it must panic and grant nothing
all (the default) runs them in this order, and the first failure ends the run.

Everything is in a new private directory under /tmp, which is printed and kept. No user
disk is attached: the guest gets only firmware and a discarded overlay of a FAT directory.
Each boot takes /tmp/vst-qemu.lock separately, so the caller must not hold that lock.
Optional: TIMEOUT (seconds for each boot once it has the lock, default 180).
Exit: 0 PASS, 1 FAIL, 2 bad usage or host, 3 lock busy for 180 s, 128+N signal N.
"""
import argparse
import os
from pathlib import Path
import re
import shutil
import signal
import subprocess
import sys
import tempfile
import time


QEMU = '/usr/bin/qemu-system-x86_64'
LOCK = '/tmp/vst-qemu.lock'
LOCK_WAIT = 180
SETTLE = 2  # Seconds that QEMU must run on, with nothing rejected, after the last marker.
IMAGE = '../esp/EFI/BOOT/BOOTX64.EFI'  # From a mode's directory.

# The serial records each mode must print, in this order.
MARKERS = {
    'process': (b'ENV-PROCESS PASS',),
    'vm': (b'[RBT-NATIVE] kernel', b'[RBT-NATIVE] dispatch', b'[RBT-NATIVE] work OK',
           b'[RBT-NATIVE] retired', b'ENV-VM PASS'),
    'cpu': (b'ENV-CPU PASS',),
    'block': (b'ENV-BLOCK PASS',),
    'link': (b'ENV-LINK PASS',),
    'memory': (b'ENV-MEMORY PASS',),
    'window': (b'ENV-WINDOW PASS',),
    'device': (b'[ENV-EDU] ring3 ok', b'[RBT-NATIVE] device OK', b'[ENV-EDU] vm ok',
               b'[ENV-EDU] revoked'),
    'device-denied': (b'KERNEL PANIC: VT-d: interrupt remapping requires QI and IR',),
}
# As in os_kvm.sh. A panic may never finish its line.
PANIC = re.compile(rb'[^\n]*(?:KERNEL PANIC|\[PANIC\]|\*\*\* system halted|'
                   rb'#(?:GP|PF|UD|DF|TS|NP|SS|MC)[^+\n]*vector=|\[HV\] stop:)[^\n]*')
# A probe may say that something fails closed, which is not a failure.
FAILED = re.compile(rb'[^\n]*(?:ENV-(?:PROCESS|VM|CPU|BLOCK|LINK|MEMORY|WINDOW|EDU|DEVICE|PROBE)|\[RBT-NATIVE\]|\[USER-PROC-PROBE\])[^\n]*'
                    rb'\b(?:FAIL(?:ED|URE)?|[Ff]ail(?:ed|ure)?)\b(?![ -]closed)[^\n]*')


class Failure(Exception):
    pass


def usage(message):
    print(f'test_environment.py: {message}', file=sys.stderr)
    sys.exit(2)


def interrupted(number, _frame):
    """Unwind once, so that the boot's cleanup runs undisturbed."""
    for each in (signal.SIGTERM, signal.SIGINT, signal.SIGHUP):
        signal.signal(each, signal.SIG_IGN)
    sys.exit(128 + number)


def text(data):
    return data.decode('utf-8', 'replace').strip()


def firmware():
    """OVMF_CODE and OVMF_VARS, from the only script that may name them."""
    script = 'set -euo pipefail; source "$1"; printf "%s\\0" "$OVMF_CODE" "$OVMF_VARS"'
    hostfiles = Path(__file__).resolve().with_name('hostfiles.sh')
    result = subprocess.run(['bash', '-c', script, 'bash', hostfiles], stdout=subprocess.PIPE)
    if result.returncode:
        usage(f'{hostfiles} failed')
    paths = [Path(os.fsdecode(path)) for path in result.stdout.split(b'\0')[:-1]]
    for path in paths:
        if not path.is_file():
            usage(f'missing firmware: {path}')
    return paths


def command(mode, code):
    """The QEMU command line, to run in the mode's directory."""
    machine = 'q35,accel=kvm'
    intremap = 'on'
    if mode == 'device-denied':
        mode, intremap = 'device', 'off'  # Otherwise the same boot.
    grants = ['-fw_cfg', 'name=opt/fsc/user-process-probe,string=1',
              '-fw_cfg', f'name=opt/rbt-os/env-{mode},string=1']
    if mode in ('vm', 'device'):
        grants += ['-fw_cfg', f'name=opt/rbt-os/env-image,file={IMAGE}']
    if mode == 'link':  # Also exercise the large Window image transport.
        grants += ['-fw_cfg', 'name=opt/rbt-os/env-link-bulk,string=1']
    if mode == 'device':
        machine += ',kernel-irqchip=split'  # Interrupt remapping needs it.
        grants += ['-device', f'intel-iommu,intremap={intremap},caching-mode=on',
                   '-device', 'edu,bus=pcie.0,addr=06.0,dma_mask=0x400ffffff']
    # QEMU's option parser reads a doubled comma as a literal one. The FAT directory is
    # read-only. IDE disks must be writable, so writes to it go to a discarded overlay.
    code = str(code).replace(',', ',,')
    return [QEMU, '-machine', machine, '-cpu', 'host', '-m', '4096', '-smp', '4',
            '-nodefaults', '-display', 'none', '-nic', 'none', '-no-reboot',
            '-drive', f'if=pflash,format=raw,readonly=on,file={code}',
            '-drive', 'if=pflash,format=raw,file=vars.fd',
            '-drive', 'if=ide,format=raw,snapshot=on,file=fat:../esp',
            '-serial', 'file:serial.log', *grants]


def progress(log, markers):
    """How many markers were printed, in order. A later one must not precede its turn."""
    start = 0
    for count, marker in enumerate(markers):
        found = log.find(marker, start)
        end = len(log) if found < 0 else found
        for later in markers[count + 1:]:
            if log.find(later, start, end) >= 0:
                raise Failure(f'"{text(later)}" came before "{text(marker)}"')
        if found < 0:
            return count
        start = found + len(marker)
    return len(markers)


def rejected(mode, log, final):
    """The output that fails the mode, or None. After a final log, no more is read."""
    lines = log if final else log[:log.rfind(b'\n') + 1]
    if mode == 'device-denied':
        for marker in MARKERS['device']:
            if marker in log:
                return b'despite no interrupt remapping: ' + marker
        # Only the required panic may appear. An unfinished line may still become it.
        for panic in PANIC.finditer(lines):
            if MARKERS[mode][0] not in panic.group():
                return panic.group()
    elif panic := PANIC.search(log):
        return panic.group()
    failed = FAILED.search(lines)
    return failed.group() if failed else None


def watch(process, serial, mode, seconds):
    """Return once every marker was printed and QEMU then ran on for SETTLE seconds."""
    markers = MARKERS[mode]
    log = b''
    deadline = time.monotonic() + seconds
    passed = None
    while True:
        # In this order, so that the last output of an exited QEMU is still read.
        status, now = process.poll(), time.monotonic()
        log += serial.read()
        over = status is not None or now >= deadline
        settled = passed is not None and now - passed >= SETTLE
        if bad := rejected(mode, log, over or settled):
            exited = '' if status is None else f' (QEMU exited with status {status})'
            raise Failure(text(bad) + exited)
        count = progress(log, markers)
        if status is not None:
            raise Failure(f'QEMU exited with status {status} after {count} of {len(markers)} markers')
        if count == len(markers):
            if passed is None:
                passed = now
                deadline = max(deadline, now + SETTLE + 1)
            elif settled:
                return
        elif over:
            raise Failure(f'no "{text(markers[count])}" within {seconds:g} s')
        time.sleep(.1)


def boot(mode, work, code, variables, seconds):
    directory = work / mode
    directory.mkdir()
    shutil.copyfile(variables, directory / 'vars.fd')
    (directory / 'vars.fd').chmod(0o600)
    serial_path, errors_path = directory / 'serial.log', directory / 'qemu.stderr.log'
    serial_path.touch()

    print(f'Environment {mode}: {directory}', flush=True)
    # flock locks the open file, so the lock lasts until this process closes it. QEMU does
    # not inherit it.
    with open(os.open(LOCK, os.O_RDONLY | os.O_CREAT | os.O_NOCTTY, 0o666), 'rb') as lock:
        fd = lock.fileno()
        status = subprocess.run(['flock', '-w', str(LOCK_WAIT), '-E', '3', str(fd)], pass_fds=[fd]).returncode
        if status:
            print(f'FAIL: {mode}: cannot lock {LOCK} (flock status {status})', file=sys.stderr, flush=True)
            sys.exit(3 if status == 3 else 2)
        started = time.monotonic()
        process = failure = None
        try:
            with open(serial_path, 'rb') as serial, open(errors_path, 'wb') as errors:
                # setpriv becomes QEMU, which the kernel then kills if this process dies,
                # even by SIGKILL.
                process = subprocess.Popen(['setpriv', '--pdeathsig', 'KILL', *command(mode, code)],
                                           cwd=directory, stdin=subprocess.DEVNULL, stdout=errors, stderr=errors)
                watch(process, serial, mode, seconds)
        except Failure as error:
            failure = error
        finally:
            if process:
                process.kill()  # Nothing in the guest is worth a clean shutdown.
                process.wait()
        elapsed = time.monotonic() - started

    if errors := text(errors_path.read_bytes()):
        print(f'QEMU: {errors[-2000:]}', file=sys.stderr, flush=True)
    if failure:
        tail = text(b'\n'.join(serial_path.read_bytes().splitlines()[-20:]))
        print(f'{tail}\nFAIL: {mode}: {failure} ({elapsed:.1f} s, {serial_path})', file=sys.stderr, flush=True)
        sys.exit(1)
    print(f'PASS: {mode} ({elapsed:.1f} s, {serial_path})', flush=True)


def main():
    parser = argparse.ArgumentParser(description=__doc__, formatter_class=argparse.RawDescriptionHelpFormatter)
    parser.add_argument('efi', metavar='EFI', type=Path)
    parser.add_argument('mode', nargs='?', choices=(*MARKERS, 'all'), default='all')
    args = parser.parse_args()
    try:
        seconds = float(os.environ.get('TIMEOUT') or 180)
    except ValueError:
        seconds = 0
    if not 0 < seconds < float('inf'):
        usage('TIMEOUT must be a positive number of seconds')
    for number in (signal.SIGTERM, signal.SIGINT, signal.SIGHUP):
        signal.signal(number, interrupted)

    if not args.efi.is_file() or not args.efi.stat().st_size:
        usage(f'EFI is not a nonempty regular file: {args.efi}')
    if not os.access(QEMU, os.X_OK):
        usage(f'missing {QEMU}')
    for tool in ('flock', 'setpriv'):
        if not shutil.which(tool):
            usage(f'missing {tool}')
    if not os.access('/dev/kvm', os.R_OK | os.W_OK):
        usage('no usable /dev/kvm')
    code, variables = firmware()

    work = Path(tempfile.mkdtemp(prefix='rbt-environment.', dir='/tmp'))
    print(f'Environment: {work}', flush=True)
    # Every boot uses this one copy, so a rebuild during the run cannot change it.
    image = work / 'esp/EFI/BOOT/BOOTX64.EFI'
    image.parent.mkdir(parents=True)
    shutil.copyfile(args.efi, image)
    with open(image, 'rb') as file:
        if file.read(2) != b'MZ':
            usage(f'not an EFI image: {args.efi}')

    modes = tuple(MARKERS) if args.mode == 'all' else (args.mode,)
    for mode in modes:
        boot(mode, work, code, variables, seconds)
    print(f'PASS: environment {" ".join(modes)} ({work})', flush=True)


if __name__ == '__main__':
    main()
