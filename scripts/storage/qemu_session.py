#!/usr/bin/env python3
"""Run storage QEMU inside its acquired VM slot; drive the optional I/O stall."""
import json
import filecmp
import os
import re
import signal
import socket
import subprocess
import sys
import time
from collections import Counter
from contextlib import ExitStack
from pathlib import Path


PROBE = b'[STOR-RECOVERY] issuing probe write\n'
DURABILITY_PROBE = b'[STOR-DURABILITY] issuing probe flush\n'
DURABILITY_FINAL = b'[STOR-DURABILITY] issuing final flush\n'
TIMEOUT = {
    'nvme': rb'\[NVME0\] I/O timeout cid=[0-9]+\n',
    'ahci': rb'\[AHCI0 p0\] command error st=0x[fF]+[eE]\n',
}
RESET = {
    'nvme': rb'pci_nvme_mmio_stopped\b',
    'ahci': rb'ahci_reset_port\b[^\n]*\[0\]: reset port',
}


def connect(proc, stack, deadline):
    sock = stack.enter_context(socket.socket(socket.AF_UNIX))
    while proc.poll() is None and time.monotonic() < deadline:
        try:
            sock.connect('qmp.sock')
        except (FileNotFoundError, ConnectionRefusedError):
            time.sleep(0.05)
        else:
            sock.settimeout(5)
            return stack.enter_context(sock.makefile('rwb'))
    raise RuntimeError('QEMU did not open its QMP socket')


def qmp(stream, command, **args):
    stream.write(json.dumps({'execute': command, 'arguments': args}).encode() + b'\n')
    stream.flush()
    while True:
        line = stream.readline()
        if not line:
            raise RuntimeError(f'QMP closed during {command}')
        reply = json.loads(line)
        if 'event' in reply:
            continue
        if 'error' in reply:
            raise RuntimeError(f'{command}: {reply["error"]}')
        return reply['return']


def qmp_session(proc, stack, deadline):
    stream = connect(proc, stack, deadline)
    greeting = stream.readline()
    if not greeting or 'QMP' not in json.loads(greeting):
        raise RuntimeError('bad QMP greeting')
    qmp(stream, 'qmp_capabilities')
    return stream


def io_break(stream, command, tag='recovery', optional=False):
    result = qmp(stream, 'human-monitor-command',
                 **{'command-line': f'qemu-io test-drive "{command} {tag}"'}).strip()
    if optional and result == 'Could not resume request: No such file or directory':
        return False
    if result:
        raise RuntimeError(f'blkdebug {command}: {result}')
    return True


def sector_size(image):
    with open(image, 'rb') as disk:
        disk.seek(4096)
        return 4096 if disk.read(8) == b'EFI PART' else 512


def check_writers_held(image):
    # The raw test partition starts at 1 MiB. None of the younger writes
    # may reach the backing disk while the first flush is still suspended.
    bs = sector_size(image)
    with open(image, 'rb') as disk:
        for worker in range(4):
            disk.seek((1 << 20) + (8 + 16 * worker) * bs)
            if disk.read(4 * bs) != bytes(4 * bs):
                raise RuntimeError(f'writer {worker} passed a suspended flush')


def check_cache_writes(image):
    # Observe real NBD writes entering QEMU's host backend, not guest logs
    # or a read from the cache. A timed-out FLUSH may already have stored the
    # old bytes: equality alone cannot prove the dirty line was reissued.
    phases = [[]]
    trace = Path('fault.out').read_bytes()
    for op, offset, length in re.findall(rb'\.type = 0x([0-9a-f]+), from = (\d+), len = (\d+)', trace):
        if int(op, 16) == 1:
            phases[-1].append((int(offset), int(length)))
        elif int(op, 16) == 3:
            phases.append([])
    bs = sector_size(image)
    def write(lba):
        return ((1 << 20) + lba * bs, bs)
    expected = [[write(128)],
                [write(128)] + [write(8 + 16 * worker + i) for worker in range(4) for i in range(4)],
                [write(256)], []]
    if list(map(Counter, phases)) != list(map(Counter, expected)):
        raise RuntimeError(f'cache write/flush ordering or dirty replay mismatch: {phases}')
    print('cache: dirty probe was reissued before the retry fence; eviction fenced separately')


def supervise(proc, deadline, stop, fault, stream, image, expected):
    before = None
    resumed = False
    committed = False
    probe = DURABILITY_PROBE if expected else PROBE
    status = b'[STOR-DURABILITY] probe status=' if expected else b'[STOR-RECOVERY] probe status='
    while time.monotonic() < deadline:
        log = Path('serial.raw').read_bytes().replace(b'\r', b'')
        if re.search(rb'PANIC:|\[PANIC\]', log):
            raise RuntimeError('guest kernel panic')
        at_probe = log.find(probe)
        if fault and at_probe >= 0 and before is None:
            before = len(re.findall(RESET[fault], Path('qemu.out').read_bytes()))
        if fault and before is not None and not resumed:
            # NVMe disable drains outstanding requests synchronously. On a
            # single vCPU the serial worker cannot emit the queued timeout
            # until we let that reset finish. Observe CC.EN directly, then
            # still require the guest timeout report before accepting the run.
            resetting = fault == 'nvme' and len(re.findall(RESET[fault], Path('qemu.out').read_bytes())) > before
            if resetting or re.search(TIMEOUT[fault], log[at_probe + len(probe):]):
                if expected:
                    check_writers_held(image)
                    # Arm a second breakpoint before resuming the first one:
                    # a cache no-op must not pass as a successful final fence.
                    io_break(stream, 'break flush_to_disk', 'durable')
                io_break(stream, 'resume')
                resumed = True
                print(f'{fault}: resumed the stalled command after guest timeout')
            elif status in log:
                raise RuntimeError(f'{fault}: probe completed without timing out')
        if expected:
            if b'[STOR-DURABILITY] FAIL' in log:
                raise RuntimeError('guest durability workload failed')
            if resumed and not committed and DURABILITY_FINAL in log:
                committed = io_break(stream, 'resume', 'durable', optional=True)
                if committed:
                    print(f'{fault}: observed post-reset cache flush at the block backend')
        if stop and all(marker in log for marker in stop):
            if fault:
                resets = len(re.findall(RESET[fault], Path('qemu.out').read_bytes()))
                if at_probe < 0 or not re.search(TIMEOUT[fault], log[at_probe + len(probe):]):
                    raise RuntimeError(f'{fault}: missing guest command timeout')
                if not resumed or resets != before + 1:
                    raise RuntimeError(f'{fault}: expected one runtime reset; '
                                       f'observed {before} -> {resets} total')
                print(f'{fault}: QEMU traced one runtime reset')
            if expected:
                if not committed or b'[STOR-DURABILITY] PASS\n' not in log:
                    raise RuntimeError('missing successful post-reset flush')
                check_cache_writes(image)
                if not filecmp.cmp(image, expected, shallow=False):
                    raise RuntimeError('live raw disk differs from Linux reference contents')
                print(f'{fault}: live raw disk byte-exact against Linux before QEMU shutdown')
            return
        if proc.poll() is not None:
            if stop or proc.returncode != 0:
                raise RuntimeError(f'QEMU exited before completion (rc={proc.returncode})')
            return
        time.sleep(0.1)
    raise RuntimeError('storage VM deadline elapsed')


def stop_process(proc):
    if proc.poll() is None:
        proc.terminate()
        try:
            proc.wait(timeout=3)
        except subprocess.TimeoutExpired:
            proc.kill()
            proc.wait()


def start_backend(stack, exe, image, deadline, durability):
    # NVMe CC.EN=0 drains QEMU's block graph synchronously. Run the one-shot
    # breakpoint in a separate storage-only process so QMP remains responsive
    # while the controller is resetting. This process has no guest CPUs.
    output = stack.enter_context(open('fault.out', 'wb'))
    # HMP must use an existing named BlockBackend: attaching a temporary one
    # to a node while its coroutine is suspended would wait on the graph lock.
    drive = f'if=none,id=test-drive,node-name=test-media,format=raw,cache=writeback,file=blkdebug::{image}'
    proc = subprocess.Popen(
        [exe, '-machine', 'none', '-nodefaults', '-display', 'none',
         '-qmp', 'unix:qmp.sock,server=on,wait=off', '-drive', drive] +
        (['-trace', 'enable=nbd_receive_request'] if durability else []),
        stdout=output, stderr=subprocess.STDOUT)
    stack.callback(stop_process, proc)
    stream = qmp_session(proc, stack, deadline)
    io_break(stream, 'break flush_to_disk' if durability else 'break write_aio')
    qmp(stream, 'nbd-server-start', addr={'type': 'unix', 'data': {'path': 'fault-nbd.sock'}})
    qmp(stream, 'block-export-add', type='nbd', id='recovery', name='recovery',
        writable=True, **{'node-name': 'test-media'})
    return stream


def main():
    work, seconds, markers, fault, image, *command = sys.argv[1:]
    stop = [part.encode() for part in markers.split('|') if part]
    deadline = time.monotonic() + int(seconds)
    cwd = os.getcwd()
    os.chdir(work)
    screenshot = os.environ.get('STORAGE_SCREENDUMP') == '1'
    expected = os.environ.get('STORAGE_DURABILITY_IMAGE')
    if expected and (not fault or not stop):
        raise RuntimeError('durability test needs a stalled flush and a guest completion marker')
    if screenshot and (fault or not stop):
        raise RuntimeError('a screendump needs a live guest completion marker and no I/O stall')
    with ExitStack() as stack:
        stream = None
        if fault or screenshot:
            # Relative Unix socket names also work in deeply nested run dirs.
            for path in map(Path, ('qmp.sock', 'fault-nbd.sock') if fault else ('qmp.sock',)):
                path.unlink(missing_ok=True)
                stack.callback(path.unlink, missing_ok=True)
        if fault:
            stream = start_backend(stack, command[0], image, deadline, bool(expected))
        if screenshot:
            command += ['-qmp', 'unix:qmp.sock,server=on,wait=off']
        output = stack.enter_context(open('qemu.out', 'wb'))
        proc = subprocess.Popen(command, stdout=output, stderr=subprocess.STDOUT,
                                cwd=None if fault or screenshot else cwd)
        stack.callback(stop_process, proc)
        if screenshot:
            stream = qmp_session(proc, stack, deadline)
        supervise(proc, deadline, stop, fault, stream, image, expected)
        if screenshot:
            qmp(stream, 'screendump', filename='screen.ppm')
    if proc.returncode != 0:
        raise RuntimeError(f'QEMU shutdown failed (rc={proc.returncode})')


if __name__ == '__main__':
    # Let ExitStack reap both QEMUs if the slot owner is asked to stop.
    signal.signal(signal.SIGTERM, lambda signo, _: sys.exit(128 + signo))
    try:
        main()
    except (OSError, RuntimeError) as exc:
        sys.exit(f'QEMU storage run: {exc}')
