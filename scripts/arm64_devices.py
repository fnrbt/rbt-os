#!/usr/bin/env python3
"""Boot the arm64 Image once on QEMU virt with virtio block, network and GPU, and check all of them.

python3 scripts/arm64_devices.py [--accel ACCEL] QEMU IMAGE RAM CPUS WORKDIR    (RAM and CPUS: 256M 2, or 384M 4)

ACCEL is tcg (the default), hvf, or hvf,kernel-irqchip=off (HVF with QEMU's userspace GIC). QEMU gets
exactly that accelerator: if it is unavailable, the run fails.
WORKDIR must be an existing empty directory. It keeps serial.log and qemu.log. The disposable disk is in
a fresh private blk-* directory there, which is removed before the VM lock is released, whether the run
passes, fails, times out or is interrupted by SIGTERM, SIGINT or SIGHUP.
The raw guest serial output goes to stdout, and diagnostics go to stderr. The run holds a lock on
/tmp/vst-qemu.lock, or on this script itself on macOS, so do not call this with that lock held.
"""
import argparse
from contextlib import ExitStack, contextmanager
import fcntl
import os
from pathlib import Path
import re
import shutil
import signal
import socket
import struct
import subprocess
import sys
import tempfile
import time
from typing import NamedTuple

SCRIPTS = str(Path(__file__).resolve().parent)
if SCRIPTS not in sys.path:  # python3 -I leaves out the script's directory.
    sys.path.insert(0, SCRIPTS)
from storage.qemu_session import stop_process

PROFILES = {'256M': 2, '384M': 4}
ACCELERATORS = 'tcg', 'hvf', 'hvf,kernel-irqchip=off'
DARWIN = sys.platform == 'darwin'
LOCK = str(Path(__file__).resolve()) if DARWIN else '/tmp/vst-qemu.lock'
LOCK_SECONDS = 600
RUN_SECONDS = 20
RAM_BASE, PAGE, SCRATCH_BYTES = 0x40000000, 4096, 16 << 20
SIGNALS = signal.SIGTERM, signal.SIGINT, signal.SIGHUP
IPC_FIELDS = ('fsharpPreempt0', 'fsharpPreempt1', 'exit0', 'exit1', 'state0', 'state1', 'sends', 'receives',
              'blockedSend', 'blockedReceive', 'wakes', 'closes', 'denied', 'eof', 'digits', 'syncSwitches',
              'packedOutput', 'deniedSend', 'deniedRecv', 'deniedClose', 'deniedOutput',
              'postCloseLanes')
GRANT_PROBES = {'service preacquire load': 0x92000007, 'client postpublish store': 0x92000047,
                'service read-only store': 0x9200004f, 'service postrelease load': 0x92000007}
GRANT_FIELDS = ('backing', 'clientPA', 'servicePA', 'targetMapping', 'committedMapping', 'hardwareMask',
                'publishes', 'acquires', 'releases', 'deniedPublish', 'deniedAcquire', 'deniedRelease',
                'blocks', 'wakes', 'probeMask', *(f'{name} {reg}' for name in GRANT_PROBES for reg in ('ESR', 'FAR')),
                'digits', 'digest', 'retirement')
SWITCH_FIELDS = ('mainCtx', 'workerCtx', 'mainSP', 'workerSP', 'mainBefore', 'mainAfter', 'workerBefore',
                 'workerAfter', 'served', 'completed', 'workerGC', 'workerSum', 'answer')
SWITCH_ROUNDS = 32
# Offsets in the scratch allocation of each managed process's runtime window, its stack and the stack's end.
SWITCH_WINDOWS = {'main': (0, 5 << 20, 6 << 20), 'worker': (6 << 20, 7 << 20, 8 << 20)}
CONTEXT_OFFSET = PAGE - 1584  # The context is at the end of the window's header page.
# The managed EL0 processes: the byte lengths of their physical extents, then the fields of the MEL0 line. "Before"
# and "After" are relative to the process's collection.
MANAGED_EXTENTS = {'image0': 10 * PAGE, 'image1': 10 * PAGE, 'window0': 2 << 20, 'window1': 2 << 20}
MANAGED_TASK_FIELDS = ('PreemptBefore', 'PreemptAfter', 'HeartbeatBefore', 'HeartbeatAfter', 'PCBefore', 'PCAfter',
                       'SPBefore', 'SPAfter', 'Ctx', 'GraphBefore', 'GraphAfter', 'GC', 'Result',
                       'HeapBaseBefore', 'HeapBaseAfter')
MANAGED_FIELDS = (*MANAGED_EXTENTS, 'translated0', 'translated1', 'textEnd', 'programBytes',
                  *(task + field for task in ('client', 'service') for field in MANAGED_TASK_FIELDS))
# Their user addresses, the same in both. The program follows the image's header, and the runtime's text follows it.
MANAGED_HEADER_BYTES, MANAGED_TEXT_LIMIT = 16, 0x8000
MANAGED_PROGRAM = 0x4000020000 + MANAGED_HEADER_BYTES
MANAGED_WINDOW, MANAGED_STACK, MANAGED_STACK_END = 0x4000400000, 0x4000500000, 0x4000600000
# The IPC that the managed programs do themselves: the fields of the MIPC line. All but Calls are from the Exit call.
MANAGED_IPC_TASK_FIELDS = 'Calls', 'ReturnPC', 'SP', 'HeapBase', 'Result', 'SvcReturn'
MANAGED_IPC_FIELDS = tuple(task + field for task in ('client', 'service') for field in MANAGED_IPC_TASK_FIELDS)
# IPC SVCs without the queries. A blocked call is retried in the kernel, so it counts once.
MANAGED_IPC_CALLS = {
    'client': 16 + 2 + 2 + 1 + 1 + 2 + 1,  # Sends, closes, denied receive and output, stale send, foreign acquire,
                                           # publishes, exit.
    'service': 18 + 24 + 1 + 2 + 1}        # Receives with 2 EOFs, output digits, acquire, releases with a stale one, exit.
MANAGED_STUB = 0x4000000000  # The page with the only SVC instruction that the programs use.
REAP_FIELDS = ('epoch', 'endpointGen', 'grantGen', 'clientStale', 'serviceStale', 'before', 'active', 'after',
               'base', 'pages', 'zeroed')
# Each address space ends in the one-page trampoline, followed by the peer's root or the single grant.
TASK_PAGES = 0x214
ARENA_PAGES = 2 * TASK_PAGES + 1


class ManagedImage(NamedTuple):
    text_end: int
    program_bytes: int
    fingerprint: int


def managed_images(kernel: bytes) -> tuple[ManagedImage, ManagedImage]:
    """Identify the two separately linked EL0 payloads in the Image supplied to QEMU.

    Only the ten mapped pages contribute to the fingerprint. The trailer following those pages
    describes the layout and role; neither it nor the serial report supplies the expected fingerprint.
    """
    size = MANAGED_EXTENTS['image0']
    mapped = memoryview(kernel)
    base = MANAGED_PROGRAM - MANAGED_HEADER_BYTES

    def read_image(role, marker):
        pos = kernel.find(marker)
        start = pos - size - 16
        if start < 0 or start % PAGE or pos + 16 > len(kernel) or kernel.find(marker, pos + 1) != -1:
            raise ValueError(f'expected a unique page-aligned {role} image with a complete trailer')
        text_end, length = struct.unpack_from('<QQ', kernel, start + size)
        runtime, main = struct.unpack_from('<QQ', kernel, start)
        program_end = MANAGED_PROGRAM + length
        if (text_end % 4 or length % 4 or text_end > MANAGED_TEXT_LIMIT
                or not 0 < length < text_end - MANAGED_HEADER_BYTES):
            raise ValueError(f'invalid {role} text extent {text_end:x} or program length {length:x}')
        if runtime % 4 or not program_end <= runtime < base + text_end:
            raise ValueError(f'{role} runtime entry {runtime:x} is not in the runtime')
        if main % 4 or not MANAGED_PROGRAM <= main < program_end:
            raise ValueError(f'{role} main entry {main:x} is not in the program')
        fingerprint = 14695981039346656037
        for byte in mapped[start:start + size]:
            fingerprint = ((fingerprint ^ byte) * 1099511628211) & 0xffffffffffffffff
        if fingerprint != struct.unpack_from('<Q', kernel, pos + 8)[0]:
            raise ValueError(f'{role} fingerprint does not match its mapped bytes')
        return start, ManagedImage(text_end, length, fingerprint)

    client_base, client = read_image('client', b'RBTEL0V1')
    service_base, service = read_image('service', b'RBTEL0V2')
    if service_base != client_base + size + PAGE:
        raise ValueError('the service image does not immediately follow the client image and trailer page')
    if client.fingerprint == service.fingerprint:
        raise ValueError('client and service have the same image fingerprint')
    c, s = client_base + MANAGED_HEADER_BYTES, service_base + MANAGED_HEADER_BYTES
    if mapped[c:c + client.program_bytes] == mapped[s:s + service.program_bytes]:
        raise ValueError('client and service have the same program text')
    return client, service


def verify(transcript: bytes, ram: str, cpus: int, nonce: int, images: tuple[ManagedImage, ManagedImage]) -> None:
    """Raise ValueError unless `transcript` is exactly the report of a guest with this configuration.

    `nonce` is the 64-bit number that the host gave to this guest. `images` comes from the kernel Image.
    Neither may come from the transcript.
    """
    if not 0 < nonce < 1 << 64:
        raise ValueError(f'host nonce {nonce:x} is not a nonzero 64-bit number')
    challenge = nonce & 0xffffffff or nonce >> 32
    seed = nonce >> 32
    mib = int(ram.removesuffix('M'))
    size = mib << 20
    pages = size // PAGE
    positive = '[1-9a-f][0-9a-f]{0,15}'
    value = f'(0|{positive})'
    smp_sum = (cpus - 1) * (256 + cpus) * (257 + 2 * cpus) // 2
    # Every secondary publishes 128 rounds to the primary, which adds up what it receives in 64 bits.
    exchanges = 128 * (cpus - 1)
    checksum = sum(((mpidr << 8) + r) * 0x100000001 + mpidr for mpidr in range(1, cpus) for r in range(1, 129)) % 2**64
    gc_sum = 32 * mib + 528 * cpus
    # The worker's running answer after the main process's last request.
    answer = challenge
    for i in range(1, SWITCH_ROUNDS + 1):
        answer = ((answer + mib + i) * 33 + (nonce >> 32) + cpus * i) & 0xffffffff
    backing = ' '.join([f'({positive})'] * 6)
    faults = ' '.join([f'([1-9a-f][0-9a-f]{{0,7}}) ({positive})'] * 5)
    epoch_patterns = [
        'OUT ([0-9a-f]{24})',
        # Timer ticks, the client's and the service's progress, timer switches, interrupt ID 30.
        f'IRQ ({positive}) ({positive}) ({positive}) ({positive}) 1e',
        f'EL0 {backing} 1 1 1 1 7 7',  # TTBR0s, data and code pages; good SVCs, ENOSYS SVCs, checked stages.
        f'ABT {faults}',  # ESR (32 bits) and FAR of each expected abort.
        ' '.join(['IPC', *[value] * len(IPC_FIELDS)]),
        ' '.join(['GRANT', *[value] * len(GRANT_FIELDS)]),
        ' '.join(['MEL0', *[value] * len(MANAGED_FIELDS)]),
        ' '.join(['IMGS', *[value] * 6]),
        ' '.join(['MIPC', *[value] * len(MANAGED_IPC_FIELDS)]),
        ' '.join(['REAP', *[value] * len(REAP_FIELDS)]),
        f'\\[TLS\\] tpidr0=({positive}) tpidr1=({positive}) checks=({positive}) asid_tlbi=({positive})',
    ]
    patterns = [
        f'RBT arm64 uart=9000000 ram={RAM_BASE:x} size={size:x} cpus={cpus:x} pages={pages:x}',
        f'MEM {value} {value} {value} {value}',
        f'\\[HAL\\] console=pl011 irq=gicv3 granule=4k ttbr1=({positive}) par=({positive}) tcr=({positive})',
        *epoch_patterns, *epoch_patterns,
        f'SMP {cpus - 1:x} {smp_sum:x} (?:0|80000000) {exchanges:x} {checksum:x}',
        f'GC 1 {gc_sum:x}',
        ' '.join(['SWITCH', *[value] * len(SWITCH_FIELDS)]),
        'BLK 7',
        'NET 525400123456',
        'GPU1',
        'GPU2',
        'GPU 1e00280',
        f'\\[PCIE\\] ecam=({positive}) size=({positive}) mmio=({positive}) mmiosize=({positive}) devs=({positive}) host=({positive}) vpci=({positive}) input=({positive}) inputok={value} ev=({positive})',
    ]
    *lines, tail = transcript.split(b'\n')
    if tail or len(lines) != len(patterns):
        raise ValueError(f'expected {len(patterns)} LF-terminated lines, got {len(lines)} and {len(tail)} more bytes')
    matches = []
    for number, (pattern, line) in enumerate(zip(patterns, lines), 1):
        match = re.fullmatch(pattern.encode(), line)
        if not match:
            raise ValueError(f'serial line {number} is {line!r}, expected {pattern!r}')
        matches.append(match)

    scratch, ttbr, free, sctlr = (int(field, 16) for field in matches[1].groups())
    end = RAM_BASE + size
    if scratch % PAGE or not RAM_BASE <= scratch <= end - SCRATCH_BYTES:
        raise ValueError(f'scratch {scratch:x} is not 16 MiB of page-aligned guest RAM')
    if ttbr % PAGE or not RAM_BASE <= ttbr < end:
        raise ValueError(f'TTBR {ttbr:x} is not a page of guest RAM')
    if scratch <= ttbr < scratch + SCRATCH_BYTES:
        raise ValueError(f'TTBR {ttbr:x} is inside the scratch allocation at {scratch:x}')
    if not 0 < free < pages - SCRATCH_BYTES // PAGE:
        raise ValueError(f'free page count {free:x} is impossible with {pages:x} pages')
    if not sctlr & 1:
        raise ValueError(f'SCTLR {sctlr:x} has the MMU off')

    hal_ttbr1, hal_par, hal_tcr = (int(field, 16) for field in matches[2].groups())
    if hal_ttbr1 != ttbr:
        raise ValueError(f'HAL ttbr1 {hal_ttbr1:x} does not match kernel TTBR {ttbr:x}')
    if hal_par != 0x40200000:
        raise ValueError(f'HAL upper-half PAR {hal_par:x} is not kernel _start 40200000')
    if (hal_tcr & 0x3f) != 25 or ((hal_tcr >> 16) & 0x3f) != 25 or ((hal_tcr >> 23) & 1) != 0:
        raise ValueError(f'HAL TCR_EL1 {hal_tcr:x} does not have T0SZ=T1SZ=25 and EPD1=0')

    restart = 3 + len(epoch_patterns)
    smp = restart + len(epoch_patterns)
    first = _verify_epoch(1, matches[3:restart], challenge, seed, size, scratch, ttbr, free, images)
    second = _verify_epoch(2, matches[restart:smp], (challenge ^ 0x80000000) or 1, seed ^ 0x80000000,
                           size, scratch, ttbr, free, images)
    if first != second:
        raise ValueError(f'REAP reallocated {second:x}, expected the original range at {first:x}')
    _verify_switch(matches[smp + 2], scratch, gc_sum, answer)

    ecam, ecam_size, mmio, mmio_size, devs, host_id, vpci_id, input_base, input_ok, ev_bits = (
        int(field, 16) for field in matches[-1].groups())
    if ecam_size < 0x100000 or mmio_size == 0:
        raise ValueError(f'PCIE invalid window ecam_size={ecam_size:x} mmio_size={mmio_size:x}')
    if devs < 2 or host_id != 0x00081b36 or (vpci_id & 0xffff) != 0x1af4:
        raise ValueError(f'PCIE unexpected devices devs={devs:x} host={host_id:x} vpci={vpci_id:x}')
    if input_ok != 1 or ev_bits == 0:
        raise ValueError(f'PCIE VirtIO-input failed input={input_base:x} ok={input_ok:x} ev={ev_bits:x}')


def _verify_epoch(epoch, report, challenge, seed, size, scratch, ttbr, free, images):
    """Check the complete lifetime, including its teardown, and return its physical base."""
    out, irq, el0, abt, ipc_line, grant_line, mel0, imgs, mipc, reap_line, tls_line = report
    end = RAM_BASE + size
    retry = epoch - 1
    output = challenge << 32 | challenge ^ 0xffffffff
    # The client fills the granted page with these little-endian words, and the service hashes them.
    # Only the client gets their seed, which may be zero.
    word, digest = seed, 5381
    for _ in range(PAGE // 4):
        word = (1664525 * word + 1013904223) & 0xffffffff
        digest = (digest * 33 + word) & 0xffffffff
    digest ^= word >> 22  # The hash loses the seed's top 10 bits, and its low 10 bits ignore the seed: fill them.
    if int(out[1], 16) != output << 32 | digest:
        raise ValueError(f'serial line {4 + retry * len(report)} is {out.string!r}, expected OUT {output:016x}{digest:08x}')

    ticks, *progress, switches = (int(field, 16) for field in irq.groups())
    if switches > ticks:
        raise ValueError(f'{switches:x} timer switches are impossible with {ticks:x} timer ticks')
    ipc = dict(zip(IPC_FIELDS, (int(field, 16) for field in ipc_line.groups())))
    # Preemptions that found the managed programs progressing in their IPC phase, distinct from those in the MEL0 line.
    preemptions = ipc['fsharpPreempt0'], ipc['fsharpPreempt1']
    # A task's progress grows in steps of its tag, 1 or 2, with at least one step for each preemption.
    for tag, (count, preempted) in enumerate(zip(progress, preemptions), 1):
        if preempted < 2:
            raise ValueError(f'task {tag - 1} has {preempted:x} F# preemptions, expected at least 2')
        if count < preempted * tag or count % tag:
            raise ValueError(f'task {tag - 1} progress {count:x} is not at least {preempted:x} steps of {tag}')
    if sum(preemptions) > ticks:
        raise ValueError(f'{sum(preemptions):x} F# preemptions are impossible with {ticks:x} timer ticks')

    for name in 'blockedSend', 'blockedReceive':
        if not ipc[name]:
            raise ValueError(f'IPC {name} is 0, expected at least one block')
    wakes = ipc['blockedSend'] + ipc['blockedReceive']
    # Only the restarted pair has old tokens. Each task must also try its old endpoint and its old grant.
    expected = dict(exit0=0, exit1=0, state0=3, state1=3, sends=16, receives=16, wakes=wakes, closes=2,
                    denied=3 + 2 * retry, eof=2, digits=16, syncSwitches=wakes + 1, packedOutput=output,
                    deniedSend=1 + retry, deniedRecv=1 + retry, deniedClose=0, deniedOutput=1)
    for name, number in expected.items():
        if ipc[name] != number:
            raise ValueError(f'IPC {name} is {ipc[name]:x}, expected {number:x}')
    # Lanes with a data receive after the closing send: A (bit 0) must be there, B (bit 1) depends on timing.
    if ipc['postCloseLanes'] not in (1, 3):
        raise ValueError(f'IPC postCloseLanes is {ipc["postCloseLanes"]:x}, expected 1 or 3')

    addresses = [int(field, 16) for field in el0.groups()]
    for task in 0, 1:
        if addresses[task] >> 48 != task + 1:
            raise ValueError(f'task {task} TTBR0 {addresses[task]:x} does not have just ASID {task + 1} above its address')
        addresses[task] &= (1 << 48) - 1
    grant = dict(zip(GRANT_FIELDS, (int(field, 16) for field in grant_line.groups())))
    addresses.append(grant['backing'])
    used = {ttbr}
    names = [f'task {task} {kind}' for kind in ('TTBR0', 'data', 'code') for task in (0, 1)] + ['grant backing']
    for name, address in zip(names, addresses):
        if address % PAGE or not RAM_BASE <= address < end:
            raise ValueError(f'{name} address {address:x} is not a page of guest RAM')
        if scratch <= address < scratch + SCRATCH_BYTES:
            raise ValueError(f'{name} address {address:x} is inside the scratch allocation at {scratch:x}')
        if address in used:
            raise ValueError(f'{name} address {address:x} is already in use')
        used.add(address)

    # All are 32-bit-instruction data aborts from EL0 with a valid FAR. Reads may fault at a level 2 or 3 entry.
    read = 0x9200000e, 0x9200000f
    probes = [
        ('text store', (0x9200004f,), 0x4000000000),
        ('guard store', (0x92000047,), 0x4000012000),
        ('kernel read', read, 0x40200000),
        ('UART read', read, 0x9000000),
        ('peer data read', read, addresses[2]),  # Task 1 tries the physical address of task 0's data.
    ]
    reported = [int(field, 16) for field in abt.groups()]
    grant_probes = [(f'grant {name}', (syndrome,), 0x4000019000) for name, syndrome in GRANT_PROBES.items()]
    grant_reported = [grant[f'{name} {reg}'] for name in GRANT_PROBES for reg in ('ESR', 'FAR')]
    # Ignore ISV and the other variable ISS bits: 24 to 11, or 24 to 14 for a grant. Bits above 31 are never ignored.
    for ignored, expectations, fields in ((0x1fff800, probes, reported), (0x1ffc000, grant_probes, grant_reported)):
        for (name, syndromes, address), esr, far in zip(expectations, fields[::2], fields[1::2]):
            if esr & ~ignored not in syndromes:
                raise ValueError(f'{name} has ESR {esr:x}, expected {" or ".join(f"{s:x}" for s in syndromes)}')
            if far != address:
                raise ValueError(f'{name} has FAR {far:x}, expected {address:x}')

    # Hardware mask: client RW XN, both unmapped in transit, service RO XN, both unmapped after release.
    expected = dict(clientPA=grant['backing'], servicePA=grant['backing'], targetMapping=0, committedMapping=0,
                    hardwareMask=0xf, publishes=1, acquires=1, releases=1, deniedPublish=1 + retry, deniedAcquire=1 + retry,
                    deniedRelease=1, blocks=0, wakes=0, probeMask=0xf, digits=8, digest=digest, retirement=1)
    for name, number in expected.items():
        if grant[name] != number:
            raise ValueError(f'GRANT {name} is {grant[name]:x}, expected {number:x}')

    managed = dict(zip(MANAGED_FIELDS, (int(field, 16) for field in mel0.groups())))
    occupied = [('scratch', scratch, SCRATCH_BYTES), ('kernel TTBR', ttbr, PAGE),
                *((name, address, PAGE) for name, address in zip(names, addresses))]
    for name, length in MANAGED_EXTENTS.items():
        start = managed[name]
        if start % PAGE or not RAM_BASE <= start <= end - length:
            raise ValueError(f'MEL0 {name} {start:x} is not {length // PAGE} pages of guest RAM')
        for other, other_start, other_length in occupied:
            if start < other_start + other_length and other_start < start + length:
                raise ValueError(f'MEL0 {name} at {start:x} overlaps {other} at {other_start:x}')
        occupied.append((name, start, length))
    client, service = images
    if (managed['textEnd'], managed['programBytes']) != (client.text_end, client.program_bytes):
        raise ValueError('MEL0 text end or program length does not match the linked client')
    if tuple(int(field, 16) for field in imgs.groups()) != (*client, *service):
        raise ValueError(f'IMGS for epoch {epoch} does not match the linked client and service')

    expected = dict(translated0=managed['window0'], translated1=managed['window1'])
    program_ends = dict(client=MANAGED_PROGRAM + client.program_bytes, service=MANAGED_PROGRAM + service.program_bytes)
    heap = MANAGED_WINDOW + PAGE
    # The client's seed is the challenge, and the service's is the RAM size.
    for tag, (task, seed) in enumerate((('client', challenge), ('service', size)), 1):
        program_end = program_ends[task]
        result = seed
        for i in range(1, 33):
            result = (33 * result + seed + tag * i) & 0xffffffff
        expected[f'{task}Result'] = result or 1  # The guest reports 0 only for a wrong graph.
        expected[f'{task}GC'] = 1
        expected[f'{task}Ctx'] = MANAGED_WINDOW + CONTEXT_OFFSET
        for moment in 'Before', 'After':  # Managed code keeps the runtime's heap base in x22.
            expected[f'{task}HeapBase{moment}'] = heap
        beat = 0
        for moment in 'Before', 'After':
            count, new_beat = managed[f'{task}Preempt{moment}'], managed[f'{task}Heartbeat{moment}']
            if not count:
                raise ValueError(f'MEL0 {task}Preempt{moment} is 0, expected at least one preemption')
            # The kernel counts only preemptions that saw the heartbeat advance.
            if not beat < new_beat < 1 << 32 or count > new_beat - beat:
                raise ValueError(f'MEL0 {task}Heartbeat{moment} {new_beat:x} is not a 32-bit advance from {beat:x} '
                                 f'by at least {count:x}')
            beat = new_beat
            pc, sp = managed[f'{task}PC{moment}'], managed[f'{task}SP{moment}']
            if pc % 4 or not MANAGED_PROGRAM <= pc < program_end:
                raise ValueError(f'MEL0 {task}PC{moment} {pc:x} is not an instruction of the program '
                                 f'from {MANAGED_PROGRAM:x} to {program_end:x}')
            if sp % 16 or not MANAGED_STACK < sp < MANAGED_STACK_END:
                raise ValueError(f'MEL0 {task}SP{moment} {sp:x} is not 16-byte aligned '
                                 f'inside {MANAGED_STACK:x} to {MANAGED_STACK_END:x}')
            graph = managed[f'{task}Graph{moment}']
            if graph % 4 or not heap <= graph < MANAGED_STACK:
                raise ValueError(f'MEL0 {task}Graph{moment} {graph:x} is not 4-byte aligned in the heap '
                                 f'from {heap:x} to {MANAGED_STACK:x}')
        before, after = managed[f'{task}GraphBefore'], managed[f'{task}GraphAfter']
        if before >= after:
            raise ValueError(f'MEL0 {task}GraphAfter {after:x} is not above {task}GraphBefore {before:x}')
    for name, number in expected.items():
        if managed[name] != number:
            raise ValueError(f'MEL0 {name} is {managed[name]:x}, expected {number:x}')
    # Each preemption around a collection switches tasks. Those of the IPC phase need not, but every one of both kinds
    # takes its own tick.
    managed_preemptions = sum(managed[f'{task}Preempt{moment}'] for task in ('client', 'service')
                              for moment in ('Before', 'After'))
    if managed_preemptions > switches:
        raise ValueError(f'{managed_preemptions:x} managed preemptions are impossible with {switches:x} timer switches')
    if managed_preemptions + sum(preemptions) > ticks:
        raise ValueError(f'{managed_preemptions:x} managed and {sum(preemptions):x} F# preemptions are impossible '
                         f'with {ticks:x} timer ticks')

    managed_ipc = dict(zip(MANAGED_IPC_FIELDS, (int(field, 16) for field in mipc.groups())))
    expected = {}
    for task, calls in MANAGED_IPC_CALLS.items():
        program_end = program_ends[task]
        pc, sp, svc_return = (managed_ipc[task + field] for field in ('ReturnPC', 'SP', 'SvcReturn'))
        # The program's first instruction cannot be a return address: the call is before it.
        if pc % 4 or not MANAGED_PROGRAM < pc < program_end:
            raise ValueError(f'MIPC {task}ReturnPC {pc:x} is not after a call in the program '
                             f'from {MANAGED_PROGRAM:x} to {program_end:x}')
        if sp % 16 or not MANAGED_STACK < sp < MANAGED_STACK_END:
            raise ValueError(f'MIPC {task}SP {sp:x} is not 16-byte aligned '
                             f'inside {MANAGED_STACK:x} to {MANAGED_STACK_END:x}')
        # The guest compares it with the SVC's symbol. Here, only its page is known.
        if svc_return % 4 or not MANAGED_STUB + 4 < svc_return < MANAGED_STUB + PAGE:
            raise ValueError(f'MIPC {task}SvcReturn {svc_return:x} is not after an SVC in the stub page '
                             f'at {MANAGED_STUB:x}')
        expected[f'{task}Calls'] = calls + 2 * retry
        expected[f'{task}HeapBase'] = heap
        expected[f'{task}Result'] = managed[f'{task}Result']  # Checked above.
    expected['serviceSvcReturn'] = managed_ipc['clientSvcReturn']  # Both tasks use the same SVC.
    for name, number in expected.items():
        if managed_ipc[name] != number:
            raise ValueError(f'MIPC {name} is {managed_ipc[name]:x}, expected {number:x}')

    # Account for the entire allocation, not just the reported pages: the roots have subordinate tables
    # and private stacks. A free-count delta alone cannot prove that either task or the grant was reclaimed.
    base = addresses[0]
    limit = base + ARENA_PAGES * PAGE
    if limit > end or base <= ttbr < limit or (base < scratch + SCRATCH_BYTES and scratch < limit):
        raise ValueError(f'REAP range at {base:x} is not available guest RAM')
    for task in 0, 1:
        root = base + task * TASK_PAGES * PAGE
        layout = (addresses[task], addresses[2 + task], managed[f'image{task}'], managed[f'window{task}'],
                  addresses[4 + task])
        for address, offset in zip(layout, (0, 3, 9, 0x13, TASK_PAGES - 1)):
            if address != root + offset * PAGE:
                raise ValueError(f'REAP task {task} page {offset:x} is not at {root + offset * PAGE:x}')
    if grant['backing'] != limit - PAGE:
        raise ValueError(f'REAP grant is not at {limit - PAGE:x}')
    reap = dict(zip(REAP_FIELDS, (int(field, 16) for field in reap_line.groups())))
    expected = dict(epoch=epoch, endpointGen=epoch, grantGen=epoch, clientStale=3 * retry, serviceStale=3 * retry,
                    before=free, active=free - ARENA_PAGES, after=free, base=base, pages=ARENA_PAGES, zeroed=ARENA_PAGES)
    for name, number in expected.items():
        if reap[name] != number:
            raise ValueError(f'REAP {name} is {reap[name]:x}, expected {number:x}')

    tpidr0, tpidr1, tls_checks, asid_tlbi = (int(field, 16) for field in tls_line.groups())
    if tpidr0 != 0x4000011410 or tpidr1 != 0x4000011520:
        raise ValueError(f'TLS TPIDR_EL0 mismatch: tpidr0={tpidr0:x} tpidr1={tpidr1:x}')
    if tls_checks == 0 or asid_tlbi != 2 * epoch:
        raise ValueError(f'TLS checks={tls_checks:x} or asid_tlbi={asid_tlbi:x} invalid for epoch {epoch}')
    return base


def _verify_switch(line, scratch, gc_sum, answer):
    switch = dict(zip(SWITCH_FIELDS, (int(field, 16) for field in line.groups())))
    expected = dict(served=SWITCH_ROUNDS, completed=SWITCH_ROUNDS, workerGC=1, workerSum=gc_sum, answer=answer)
    for process, offsets in SWITCH_WINDOWS.items():
        base, stack, stack_end = (scratch + offset for offset in offsets)
        expected[f'{process}Ctx'] = base + CONTEXT_OFFSET
        sp = switch[f'{process}SP']
        if sp % 16 or not stack < sp < stack_end:
            raise ValueError(f'SWITCH {process}SP {sp:x} is not 16-byte aligned inside {stack:x} to {stack_end:x}')
        # The addresses of two live arrays, the second allocated later.
        before, after = switch[f'{process}Before'], switch[f'{process}After']
        for name, address in (f'{process}Before', before), (f'{process}After', after):
            if address % 4 or not base + PAGE <= address < stack:
                raise ValueError(f'SWITCH {name} {address:x} is not 4-byte aligned in the heap '
                                 f'from {base + PAGE:x} to {stack:x}')
        if before >= after:
            raise ValueError(f'SWITCH {process}After {after:x} is not above {process}Before {before:x}')
    for name, number in expected.items():
        if switch[name] != number:
            raise ValueError(f'SWITCH {name} is {switch[name]:x}, expected {number:x}')


def qemu_args(disk_path: Path, child_socket: socket.socket, ram: str, cpus: int, accel: str = 'tcg') -> list[str]:
    """The machine and its devices, without anything about how it boots or where its console goes."""
    import arm64_net_peer
    if accel not in ACCELERATORS:
        raise ValueError(f'unsupported accelerator {accel!r}')
    machine, cpu = 'virt,gic-version=3', 'cortex-a72'
    if accel != 'tcg':
        machine, cpu = machine + ',virtualization=off', 'host'
    disk = str(disk_path).replace(',', ',,')
    return ['-machine', machine, '-cpu', cpu, '-accel', accel, '-m', ram, '-smp', str(cpus),
            '-nodefaults', '-nographic', '-global', 'virtio-mmio.force-legacy=false',
            '-drive', f'if=none,id=rbtdisk,file={disk},format=raw',
            '-device', 'virtio-blk-device,drive=rbtdisk,write-cache=on',
            *arm64_net_peer.qemu_args(child_socket),
            '-device', 'virtio-gpu-device,xres=640,yres=480',
            '-device', 'virtio-keyboard-device',
            '-device', 'virtio-keyboard-pci']


@contextmanager
def file_lock(path, seconds):
    """Hold an exclusive flock on the existing file `path`, waiting at most `seconds` for it."""
    deadline = time.monotonic() + seconds
    fd = os.open(path, os.O_RDONLY)  # Python's descriptors are not inherited by default.
    try:
        while True:
            try:
                fcntl.flock(fd, fcntl.LOCK_EX | fcntl.LOCK_NB)
                break
            except BlockingIOError:
                left = deadline - time.monotonic()
                if left <= 0:
                    raise RuntimeError(f'could not lock {path} within {seconds} s') from None
                time.sleep(min(0.1, left))
        yield
    finally:
        os.close(fd)


@contextmanager
def vm_lock():
    """Hold the host's VM lock. QEMU does not inherit it."""
    # O_CREAT may be refused on another user's file in /tmp, so use it only if there is none.
    if not DARWIN and not os.path.exists(LOCK):
        os.close(os.open(LOCK, os.O_RDONLY | os.O_CREAT, 0o666))
    with file_lock(LOCK, LOCK_SECONDS):
        yield


def ignore_signals():
    for number in SIGNALS:
        signal.signal(number, signal.SIG_IGN)


def interrupt(signo, _):
    ignore_signals()  # Let the cleanup finish.
    sys.exit(128 + signo)


@contextmanager
def deferred_signals():
    """Delay the handlers of SIGNALS until the end of the block.

    Blocking or ignoring the signals instead would carry over to a child started in the block.
    """
    pending = []
    handlers = [signal.signal(number, lambda signo, _: pending.append(signo)) for number in SIGNALS]
    try:
        yield
    finally:
        for number, handler in zip(SIGNALS, handlers):
            signal.signal(number, handler)
        if pending:
            signal.raise_signal(pending[0])


def finish(proc, transcript):
    """Stop QEMU if it still runs, then keep all of its serial output."""
    ignore_signals()
    stop_process(proc)
    with proc:  # Closes the pipes.
        transcript += proc.stdout.read()  # QEMU is gone, so this is at most one full pipe.
    Path('serial.log').write_bytes(transcript)
    sys.stdout.buffer.write(transcript)
    sys.stdout.buffer.flush()


def run(qemu, image, ram, cpus, disk, accel='tcg'):
    """Boot and check the guest in the current directory, with the VM lock held.

    The caller owns the directory of `disk`, and removes it after this returns or raises.
    """
    import arm64_blk
    import arm64_display
    import arm64_net_peer

    images = managed_images(image.read_bytes())
    deadline = time.monotonic() + RUN_SECONDS
    os.umask(0o077)  # The QMP socket and the logs are for this user only.
    transcript = bytearray()
    with ExitStack() as stack:
        errors = stack.enter_context(open('qemu.log', 'xb'))  # Fails if another run took this directory.
        token = arm64_blk.seed(disk)
        parent, child = map(stack.enter_context, socket.socketpair(socket.AF_UNIX, socket.SOCK_STREAM))
        command = [qemu, *qemu_args(disk, child, ram, cpus, accel), '-monitor', 'none', '-serial', 'stdio',
                   '-qmp', 'unix:qmp.sock,server=on,wait=off', '-kernel', str(image), '-append', token]
        with deferred_signals():  # A signal must not end this run between QEMU's start and its cleanup's registration.
            proc = subprocess.Popen(command, stdin=subprocess.PIPE, stdout=subprocess.PIPE, stderr=errors,
                                    bufsize=0, pass_fds=(child.fileno(),))
            stack.callback(finish, proc, transcript)
        child.close()  # Now QEMU's exit is an end of file on `parent`.

        # The few serial bytes from before the network exchange wait in the pipe.
        arm64_net_peer.exchange(parent, deadline)
        parent.close()
        arm64_display.capture(Path('qmp.sock'), proc, deadline, transcript)
        # The last line fits in the pipe, so QEMU can exit before finish() reads it.
        if status := proc.wait(timeout=max(0, deadline - time.monotonic())):
            raise RuntimeError(f'QEMU exited with status {status}')
    arm64_blk.check(disk, token)
    verify(bytes(transcript), ram, cpus, int(token.removeprefix(arm64_blk.TOKEN_PREFIX), 16), images)


def check_workdir(path: Path) -> None:
    if path.is_symlink() or not path.is_dir() or any(path.iterdir()):
        raise ValueError(f'not an existing empty directory: {path}')


def qemu_errors(workdir):
    """The end of QEMU's stderr, to append to a failure message; empty if there is none."""
    try:
        with open(workdir / 'qemu.log', 'rb') as file:
            file.seek(max(0, file.seek(0, os.SEEK_END) - 4096))
            text = file.read(4096).decode(errors='replace').strip()
    except OSError:
        return ''
    return f'\nqemu.log:\n{text}' if text else ''


def main():
    parser = argparse.ArgumentParser(description=__doc__, formatter_class=argparse.RawDescriptionHelpFormatter)
    parser.add_argument('--accel', choices=ACCELERATORS, default='tcg', metavar='ACCEL',
                        help='tcg (default), hvf, or hvf,kernel-irqchip=off')
    parser.add_argument('qemu', help='qemu-system-aarch64, a path or a name on PATH')
    parser.add_argument('image', type=Path)
    parser.add_argument('ram', choices=PROFILES)
    parser.add_argument('cpus', type=int)
    parser.add_argument('workdir', type=Path)
    args = parser.parse_args()
    if args.cpus != PROFILES[args.ram]:
        parser.error(f'{args.ram} goes with {PROFILES[args.ram]} CPUs')
    qemu = shutil.which(args.qemu)
    if not qemu:
        parser.error(f'no executable {args.qemu}')
    if not args.image.is_file():
        parser.error(f'no Image at {args.image}')
    try:
        check_workdir(args.workdir)
    except ValueError as exc:
        parser.error(str(exc))
    # All may be relative to the old directory.
    qemu, image, workdir = os.path.abspath(qemu), args.image.resolve(), args.workdir.resolve()
    config = f'{args.ram}, {args.cpus} CPUs, accel {args.accel}'

    for number in SIGNALS:
        signal.signal(number, interrupt)
    try:
        os.chdir(workdir)
        with vm_lock(), ExitStack() as stack:
            with deferred_signals():  # A signal must not end this run between the directory's creation and registration.
                disk_dir = stack.enter_context(tempfile.TemporaryDirectory(dir='.', prefix='blk-'))
                stack.callback(ignore_signals)  # Runs before the directory's removal, so that a signal cannot stop it.
            run(qemu, image, args.ram, args.cpus, Path(disk_dir) / 'disk.img', args.accel)
    except (OSError, RuntimeError, ValueError, subprocess.SubprocessError) as exc:
        sys.exit(f'FAIL {config}: {exc} (see serial.log and qemu.log in {workdir}){qemu_errors(workdir)}')
    print(f'PASS {config}: block, network, display and serial report', file=sys.stderr)


if __name__ == '__main__':
    main()
