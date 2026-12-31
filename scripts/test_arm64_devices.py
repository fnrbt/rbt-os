#!/usr/bin/env python3
"""Host-only tests: python3 scripts/test_arm64_devices.py [--linked ARM64_VIRT_OUT]"""
import fcntl
from functools import partial
from pathlib import Path
import socket
import struct
import sys
import tempfile
import time
import unittest

sys.path.insert(0, str(Path(__file__).resolve().parent))
from arm64_devices import ManagedImage, check_workdir, file_lock, managed_images, qemu_args, verify

# Binary format vectors, not executable payloads. Each pair has identical layouts, even identical
# entry addresses. The fingerprints include a different byte in the program, not in the trailer.
SMALL_IMAGES = (ManagedImage(0x1800, 0x600, 0xcba40065f15f5e62), ManagedImage(0x1800, 0x600, 0x116d009df929e6a1))
LARGE_IMAGES = (ManagedImage(0x8000, 0x7fec, 0xc9b1bb185f20391d), ManagedImage(0x8000, 0x7fec, 0x83e8bae05755b0de))


def slot(role, image):
    data = bytearray(0xa020)
    struct.pack_into('<QQ', data, 0, 0x4000020010 + image.program_bytes, 0x4000020010)
    data[16] = role
    struct.pack_into('<QQ8sQ', data, 0xa000, image.text_end, image.program_bytes, b'RBTEL0V%d' % role, image.fingerprint)
    return bytes(data)


def check_selected(kernel, client, service):
    """Compare the actual Image with both independent linker outputs, not just the wrapper's metadata."""
    images = managed_images(kernel)
    for binary, marker in ((client, b'RBTEL0V1'), (service, b'RBTEL0V2')):
        start = kernel.index(marker) - 0xa010
        if len(binary) != 0xa008 or not kernel.startswith(binary, start):
            raise ValueError(f'{marker!r} was not selected from its linked binary')
    return images


def check_linked(kernel, client, service):
    images = check_selected(kernel, client, service)
    for wrong in ((service, client), (client, client), (service, service), (b'', service), (client, b'')):
        try:
            check_selected(kernel, *wrong)
        except ValueError:
            continue
        raise AssertionError('wrong or missing linked image was accepted')
    return images


class ImageTest(unittest.TestCase):
    client = slot(1, SMALL_IMAGES[0])
    service = slot(2, SMALL_IMAGES[1])
    first = client.ljust(0xb000, b'\0')
    pair = first + service

    def test_images(self):
        self.assertEqual(check_linked(self.pair, self.client[:0xa008], self.service[:0xa008]), SMALL_IMAGES)
        # Page-aligned embedded pair with unrelated kernel data on both sides.
        large = slot(1, LARGE_IMAGES[0]).ljust(0xb000, b'\0') + slot(2, LARGE_IMAGES[1])
        self.assertEqual(managed_images(bytes(4096) + large + b'other'), LARGE_IMAGES)

    def test_selection(self):
        for bad in (b'', self.client, self.service, self.pair[:-1], self.pair[1:], b'x' + self.pair,
                    self.first + bytes(4096) + self.service, self.service.ljust(0xb000, b'\0') + self.client,
                    self.first + self.client, self.pair * 2, self.pair + b'RBTEL0V2',
                    self.pair.replace(b'RBTEL0V1', b'RBTEL0V3'), self.pair.replace(b'RBTEL0V2', b'RBTEL0V1'),
                    self.service[:0xa000] + self.pair[0xa000:],
                    self.first + self.client.replace(b'RBTEL0V1', b'RBTEL0V2')):
            with self.assertRaises(ValueError):
                managed_images(bad)

    def test_wrong_mapped_bytes(self):
        for base in (0, 0xb000):
            # Program, runtime, constants, last data byte, stored fingerprint.
            for offset in (16, 0x610, 0x8000, 0x9fff, 0xa018):
                altered = bytearray(self.pair)
                altered[base + offset] ^= 1
                with self.subTest(base=base, offset=offset), self.assertRaisesRegex(ValueError, 'fingerprint'):
                    managed_images(altered)
        # Both fingerprints are valid and distinct but only private data differs.
        altered = bytearray(self.client.replace(b'RBTEL0V1', b'RBTEL0V2'))
        altered[0x9fff] = 1
        struct.pack_into('<Q', altered, 0xa018, 0xcba40165f15f6015)
        with self.assertRaisesRegex(ValueError, 'same program text'):
            managed_images(self.first + altered)

    def test_layout_and_entries(self):
        for base in (0, 0xb000):
            for offset, reason, *values in (
                    (0, 'runtime entry', 0x400002060c, 0x4000020611, 0x4000021800),
                    (8, 'main entry', 0x400002000c, 0x4000020011, 0x4000020610),
                    (0xa000, 'text extent', 0, 0x610, 0x615, 0x8004),
                    (0xa008, 'program length', 0, 0x602, 0x17f0, 0xfffffffffffffffc)):
                for value in values:
                    altered = bytearray(self.pair)
                    struct.pack_into('<Q', altered, base + offset, value)
                    with self.subTest(base=base, offset=offset, value=value), self.assertRaisesRegex(ValueError, reason):
                        managed_images(altered)

# The page table directly follows the scratch allocation. The challenge is the nonce's low half, and the granted
# page's seed is its high half. The digests, MEL0 results and SWITCH answers here were computed independently of
# verify().
SMALL_NONCE = 0xfeedface000a1b2c
SMALL = b'''\
RBT arm64 uart=9000000 ram=40000000 size=10000000 cpus=2 pages=10000
MEM 41000000 42000000 e000 30d0198d
[HAL] console=pl011 irq=gicv3 granule=4k ttbr1=42000000 par=40200000 tcr=2b5193519
OUT 000a1b2cfff5e4d386db725f
IRQ c 1a 1c 5 1e
EL0 1000042001000 2000042215000 42004000 42218000 42214000 42428000 1 1 1 1 7 7
ABT 9200004f 4000000000 92000047 4000012000 9200000e 40200000 9200000e 9000000 9200000f 42004000
IPC 3 4 0 0 3 3 10 10 5 2 7 2 3 2 10 8 a1b2cfff5e4d3 1 1 0 1 3
GRANT 42429000 42429000 42429000 0 0 f 1 1 1 1 1 1 0 0 f 92000007 4000019000 92000047 4000019000 9200004f 4000019000 92000007 4000019000 8 86db725f 1
MEL0 4200a000 4221e000 42014000 42228000 42014000 42228000 1800 600 1 1 1f40 3e80 4000020124 40000201a8 40005fff00 40005ffef0 40004009d0 4000402000 4000403000 1 e453e4bc 4000401000 4000401000 1 1 2000 5000 4000020128 40000201ac 40005fff10 40005ffee0 40004009d0 4000402000 4000403000 1 421c1820 4000401000 4000401000
IMGS 1800 600 cba40065f15f5e62 1800 600 116d009df929e6a1
MIPC 19 40000203c4 40005ffee0 4000401000 e453e4bc 4000000148 2e 40000203c4 40005ffec0 4000401000 421c1820 4000000148
REAP 1 1 1 0 0 e000 dbd7 e000 42001000 429 429
[TLS] tpidr0=4000011410 tpidr1=4000011520 checks=5a asid_tlbi=2
OUT 800a1b2c7ff5e4d386db705f
IRQ 9 2 6 4 1e
EL0 1000042001000 2000042215000 42004000 42218000 42214000 42428000 1 1 1 1 7 7
ABT 9200004f 4000000000 92000047 4000012000 9200000f 40200000 9200000e 9000000 9200000f 42004000
IPC 2 3 0 0 3 3 10 10 3 1 4 2 5 2 10 5 800a1b2c7ff5e4d3 2 2 0 1 1
GRANT 42429000 42429000 42429000 0 0 f 1 1 1 2 2 1 0 0 f 92000007 4000019000 92000047 4000019000 9200004f 4000019000 92000007 4000019000 8 86db705f 1
MEL0 4200a000 4221e000 42014000 42228000 42014000 42228000 1800 600 1 1 1000 3000 4000020124 40000201a8 40005fff00 40005ffef0 40004009d0 4000402000 4000403000 1 6453e4bc 4000401000 4000401000 1 1 2000 4000 4000020128 40000201ac 40005fff10 40005ffee0 40004009d0 4000402000 4000403000 1 421c1820 4000401000 4000401000
IMGS 1800 600 cba40065f15f5e62 1800 600 116d009df929e6a1
MIPC 1b 40000203c4 40005ffee0 4000401000 6453e4bc 4000000148 30 40000203c4 40005ffec0 4000401000 421c1820 4000000148
REAP 2 2 2 3 3 e000 dbd7 e000 42001000 429 429
[TLS] tpidr0=4000011410 tpidr1=4000011520 checks=5c asid_tlbi=4
SMP 1 8385 0 80 a0400000a0c0
GC 1 2420
SWITCH 410009d0 416009d0 415fff00 417fff00 41002000 41204000 41602000 41672000 20 20 1 2420 c3dbcf1c
BLK 7
NET 525400123456
GPU1
GPU2
GPU 1e00280
[PCIE] ecam=3f000000 size=1000000 mmio=10000000 mmiosize=2eff0000 devs=2 host=81b36 vpci=10521af4 input=a003800 inputok=1 ev=fe
'''
# The scratch allocation ends at the end of RAM, the page table is its first page, and
# the free page count is the highest allowed. The tasks' progress is the lowest and highest allowed, and
# the tick, preemption and block counts are the lowest allowed.
# The grant directly precedes scratch. Some ESRs have variable ISS bits set.
# The nonce's low half is zero, so its high half is both the challenge and the page's seed. Only IPC lane A had
# data after its close. The managed text lengths are the highest allowed, and the managed heartbeats, PCs, SPs and
# graphs are at both ends of their ranges. So are the return PCs and SPs of the managed exits, and their SVC return
# address is the lowest allowed.
LARGE_NONCE = 0x0123456700000000
LARGE = b'''\
RBT arm64 uart=9000000 ram=40000000 size=18000000 cpus=4 pages=18000
MEM 57000000 40000000 16fff 1
[HAL] console=pl011 irq=gicv3 granule=4k ttbr1=40000000 par=40200000 tcr=2b5193519
OUT 01234567fedcba98dd20cc6f
IRQ 8 2 fffffffffffffffe 4 1e
EL0 1000056bd7000 2000056deb000 56bda000 56dee000 56dea000 56ffe000 1 1 1 1 7 7
ABT 9380004f 4000000000 93c08047 4000012000 9200000f 40200000 9200000f 9000000 9200000e 56bda000
IPC 2 2 0 0 3 3 10 10 1 1 2 2 3 2 10 3 1234567fedcba98 1 1 0 1 1
GRANT 56fff000 56fff000 56fff000 0 0 f 1 1 1 1 1 1 0 0 f 93800007 4000019000 93c08047 4000019000 9380004f 4000019000 92000007 4000019000 8 dd20cc6f 1
MEL0 56be0000 56df4000 56bea000 56dfe000 56bea000 56dfe000 8000 7fec 1 1 1 2 4000020010 4000027ff8 4000500010 40005ffff0 40004009d0 4000401000 40004ffffc 1 417f4c57 4000401000 4000401000 1 1 fffffffe ffffffff 4000027ff8 4000020010 40005ffff0 4000500010 40004009d0 4000401000 40004ffffc 1 4a1c1820 4000401000 4000401000
IMGS 8000 7fec c9b1bb185f20391d 8000 7fec 83e8bae05755b0de
MIPC 19 4000020014 4000500010 4000401000 417f4c57 4000000008 2e 4000027ff8 40005ffff0 4000401000 4a1c1820 4000000008
REAP 1 1 1 0 0 16fff 16bd6 16fff 56bd7000 429 429
[TLS] tpidr0=4000011410 tpidr1=4000011520 checks=5a asid_tlbi=2
OUT 812345677edcba98dd20ce6f
IRQ 8 2 fffffffffffffffe 4 1e
EL0 1000056bd7000 2000056deb000 56bda000 56dee000 56dea000 56ffe000 1 1 1 1 7 7
ABT 9380004f 4000000000 93c08047 4000012000 9200000f 40200000 9200000f 9000000 9200000e 56bda000
IPC 2 2 0 0 3 3 10 10 1 1 2 2 5 2 10 3 812345677edcba98 2 2 0 1 1
GRANT 56fff000 56fff000 56fff000 0 0 f 1 1 1 2 2 1 0 0 f 93800007 4000019000 93c08047 4000019000 9380004f 4000019000 92000007 4000019000 8 dd20ce6f 1
MEL0 56be0000 56df4000 56bea000 56dfe000 56bea000 56dfe000 8000 7fec 1 1 1 2 4000020010 4000027ff8 4000500010 40005ffff0 40004009d0 4000401000 40004ffffc 1 c17f4c57 4000401000 4000401000 1 1 fffffffe ffffffff 4000027ff8 4000020010 40005ffff0 4000500010 40004009d0 4000401000 40004ffffc 1 4a1c1820 4000401000 4000401000
IMGS 8000 7fec c9b1bb185f20391d 8000 7fec 83e8bae05755b0de
MIPC 1b 4000020014 4000500010 4000401000 c17f4c57 4000000008 30 4000027ff8 40005ffff0 4000401000 4a1c1820 4000000008
REAP 2 2 2 3 3 16fff 16bd6 16fff 56bd7000 429 429
[TLS] tpidr0=4000011410 tpidr1=4000011520 checks=5c asid_tlbi=4
SMP 3 193b6 80000000 180 360c0000363c0
GC 1 3840
SWITCH 570009d0 576009d0 575fff00 577fff00 57002000 57204000 57602000 57672000 20 20 1 3840 69bc2e97
BLK 7
NET 525400123456
GPU1
GPU2
GPU 1e00280
[PCIE] ecam=3f000000 size=1000000 mmio=10000000 mmiosize=2eff0000 devs=2 host=81b36 vpci=10521af4 input=a003800 inputok=1 ev=fe
'''
# The same challenge as SMALL, but the nonce's high half is zero, which is a valid seed: only the digests and the
# SWITCH answer differ.
ZERO_SEED_NONCE = 0x00000000000a1b2c
ZERO_SEED = SMALL.replace(b'86db725f', b'59a62a8c').replace(b'86db705f', b'59a6288c').replace(b'c3dbcf1c', b'2db9915c')
LINES = SMALL.splitlines(keepends=True)
TASK_PAS = (b'42001000', b'42215000', b'42004000', b'42218000', b'42214000', b'42428000')
verify_small = partial(verify, ram='256M', cpus=2, nonce=SMALL_NONCE, images=SMALL_IMAGES)


class VerifyTest(unittest.TestCase):
    def rejects(self, transcript, ram='256M', cpus=2, nonce=SMALL_NONCE):
        with self.subTest(transcript=transcript, ram=ram, cpus=cpus, nonce=nonce), self.assertRaises(ValueError):
            verify(transcript, ram, cpus, nonce, LARGE_IMAGES if ram == '384M' else SMALL_IMAGES)

    def rejects_lines(self, *lines):
        """Each of `lines` must fail in place of the valid line with the same first word."""
        for line in lines:
            index = next(i for i, valid in enumerate(LINES) if valid.split()[0] == line.split()[0])
            self.rejects(b''.join([*LINES[:index], line + b'\n', *LINES[index + 1:]]))

    def with_field(self, name, index, value, epoch=1):
        """SMALL with field `index` of occurrence `epoch` of line `name` replaced; the name itself is field 0."""
        lines = LINES.copy()
        pos = [i for i, line in enumerate(lines) if line.startswith(name + b' ')][epoch - 1]
        words = lines[pos].split()
        words[index] = value
        lines[pos] = b' '.join(words) + b'\n'
        return b''.join(lines)

    def rejects_field(self, name, index, message, *values, epoch=1):
        for value in values:
            with self.subTest(name=name, epoch=epoch, index=index, value=value), self.assertRaisesRegex(ValueError, message):
                verify_small(self.with_field(name, index, value, epoch))

    def rejects_grant(self, index, *values):
        for value in values:
            self.rejects(self.with_field(b'GRANT', index, value))

    def test_valid(self):
        verify_small(SMALL)
        verify(LARGE, '384M', 4, LARGE_NONCE, LARGE_IMAGES)
        verify_small(ZERO_SEED, nonce=ZERO_SEED_NONCE)

    def test_linked_images(self):
        for epoch in 1, 2:
            for i in range(1, 7):
                self.rejects_field(b'IMGS', i, 'serial line ', b'00', b'D', b'10000000000000000', b'1 1', epoch=epoch)
                self.rejects_field(b'IMGS', i, f'IMGS for epoch {epoch}', b'0', b'ffffffffffffffff', epoch=epoch)
            self.rejects_field(b'IMGS', 3, 'IMGS for epoch', b'116d009df929e6a1', epoch=epoch)
            self.rejects_field(b'IMGS', 6, 'IMGS for epoch', b'cba40065f15f5e62', epoch=epoch)
        with self.assertRaisesRegex(ValueError, 'IMGS for epoch'):
            verify_small(SMALL, images=SMALL_IMAGES[::-1])
        self.rejects(SMALL.replace(b'1800 600', b'1800 604'))  # MEL0 and IMGS agree on the wrong length.

    def test_per_role_program_bounds(self):
        # Test each role with shorter text than its peer. The first runtime PC fits only the peer's program.
        for role, short, pc, ret in ((1, ManagedImage(0x1400, 0x400, 0x1e772b51cb9831b8), 13, 2),
                                     (2, ManagedImage(0x1400, 0x400, 0x4d1c2aa9b43898fb), 28, 8)):
            images = list(SMALL_IMAGES)
            images[role - 1] = short
            pair = slot(1, images[0]).ljust(0xb000, b'\0') + slot(2, images[1])
            expected = managed_images(pair)

            def shorten(report):
                if role == 1:
                    return report.replace(b'1800 600 cba40065f15f5e62', b'1400 400 1e772b51cb9831b8').replace(
                        b'1800 600 1 1', b'1400 400 1 1')
                return report.replace(b'1800 600 116d009df929e6a1', b'1400 400 4d1c2aa9b43898fb')

            verify_small(shorten(SMALL), images=expected)
            for epoch in 1, 2:
                for name, index in ((b'MEL0', pc), (b'MEL0', pc + 1), (b'MIPC', ret)):
                    valid = self.with_field(name, index, b'400002040c', epoch)
                    verify_small(shorten(valid), images=expected)
                    invalid = self.with_field(name, index, b'4000020410', epoch)
                    with self.subTest(role=role, epoch=epoch, field=index), self.assertRaisesRegex(ValueError, 'program'):
                        verify_small(shorten(invalid), images=expected)

    def test_restart_order(self):
        head, first, second, tail = LINES[:3], LINES[3:14], LINES[14:25], LINES[25:]
        for middle in (first[:-1], first, second, first + first, second + first, second + second,
                       first + second[:-1], first[:-1] + second + first[-1:],
                       first + first[:-1] + second[-1:], first + second[:-1] + first[-1:]):
            self.rejects(b''.join(head + middle + tail))

    def test_restart_scope(self):
        for epoch, stale in ((1, b'2'), (2, b'1')):
            for index, field in enumerate(('epoch', 'endpointGen', 'grantGen'), 1):
                self.rejects_field(b'REAP', index, f'REAP {field} is', b'0', stale, b'3', b'100000001', epoch=epoch)
            for index, field in ((4, 'clientStale'), (5, 'serviceStale')):
                self.rejects_field(b'REAP', index, f'REAP {field} is', b'1', b'2', b'7', b'3' if epoch == 1 else b'0',
                                   epoch=epoch)
        # A matching denial mask cannot make up for an omitted SVC or its missing denial.
        for name, index, field, *wrong in (
                (b'IPC', 13, 'denied', b'3', b'4', b'6'), (b'IPC', 18, 'deniedSend', b'1', b'3'),
                (b'IPC', 19, 'deniedRecv', b'1', b'3'), (b'GRANT', 10, 'deniedPublish', b'1', b'3'),
                (b'GRANT', 11, 'deniedAcquire', b'1', b'3'), (b'MIPC', 1, 'clientCalls', b'19', b'1a', b'1c'),
                (b'MIPC', 7, 'serviceCalls', b'2e', b'2f', b'31')):
            self.rejects_field(name, index, f'{field} is', *wrong, epoch=2)

    def test_restart_nonce(self):
        for name, index, message, old in (
                (b'OUT', 1, 'serial line 15 ', b'000a1b2cfff5e4d386db705f'),
                (b'OUT', 1, 'serial line 15 ', b'800a1b2c7ff5e4d386db725f'),
                (b'IPC', 17, 'IPC packedOutput', b'a1b2cfff5e4d3'), (b'GRANT', 25, 'GRANT digest', b'86db725f'),
                (b'MEL0', 21, 'MEL0 clientResult', b'e453e4bc'), (b'MIPC', 5, 'MIPC clientResult', b'e453e4bc')):
            self.rejects_field(name, index, message, old, epoch=2)
        self.rejects(SMALL.replace(b'6453e4bc', b'e453e4bc'))
        # The new challenge must be nonzero even when the old one had only bit 31 set.
        transcript = (SMALL.replace(b'000a1b2cfff5e4d3', b'800000007fffffff')
                      .replace(b'a1b2cfff5e4d3', b'800000007fffffff').replace(b'e453e4bc', b'190e0c10')
                      .replace(b'800a1b2c7ff5e4d3', b'00000001fffffffe', 1)
                      .replace(b'800a1b2c7ff5e4d3', b'1fffffffe').replace(b'6453e4bc', b'bacf8e31')
                      .replace(b'c3dbcf1c', b'c49003f0'))
        verify_small(transcript, nonce=0xfeedface80000000)

    def test_restart_checks_both_processes(self):
        for name, index, message, wrong in (
                (b'IRQ', 1, 'preemptions are impossible', b'8'), (b'EL0', 1, 'ASID 1', b'3000042001000'),
                (b'ABT', 10, 'peer data read has FAR', b'42218000'), (b'IPC', 6, 'state1', b'2'),
                (b'GRANT', 26, 'retirement', b'0'), (b'MEL0', 35, 'serviceGC', b'0'),
                (b'MIPC', 11, 'serviceResult', b'6453e4bc')):
            self.rejects_field(name, index, message, wrong, epoch=2)

    def test_reap(self):
        for epoch in 1, 2:
            for index, field, wrong in ((6, 'before', b'e001'), (7, 'active', b'dbd8'), (8, 'after', b'dfff'),
                                        (9, 'base', b'42002000'), (10, 'pages', b'428'), (11, 'zeroed', b'428')):
                self.rejects_field(b'REAP', index, f'REAP {field} is', b'0', wrong, b'ffffffffffffffff', epoch=epoch)
            for i in range(1, 12):
                self.rejects_field(b'REAP', i, 'serial line ', b'00', b'0x1', b'F', b'10000000000000000', b'1 1',
                                   epoch=epoch)
        # Internally consistent but smaller allocation, or accounting starting at a different free count.
        self.rejects(SMALL.replace(b'dbd7', b'dbd8').replace(b'429 429', b'428 428'))
        self.rejects(SMALL.replace(b'e000 dbd7 e000', b'e001 dbd8 e001'))

    def test_reallocated_arena(self):
        # Move all physical addresses, including the ASID-tagged roots, translations and fault evidence.
        def move(report, base):
            for address in (*TASK_PAS, b'42429000', b'4200a000', b'4221e000', b'42014000', b'42228000'):
                report = report.replace(address, b'%x' % (int(address, 16) - 0x42001000 + base))
            return report
        # The entire range fits below scratch, or at the end of RAM.
        for base in (0x40bd7000, 0x4fbd7000):
            verify_small(move(SMALL, base))
            with self.assertRaisesRegex(ValueError, 'REAP reallocated'):
                verify_small(b''.join(LINES[:14]) + move(b''.join(LINES[14:]), base))
        # The kernel root is in an unreported table page between the task root and data.
        with self.assertRaisesRegex(ValueError, 'REAP range'):
            verify_small(SMALL.replace(b'MEM 41000000 42000000', b'MEM 41000000 42002000').replace(b'ttbr1=42000000', b'ttbr1=42002000'))
        # Correct translations, but not part of the arena; then an entirely different page inside it.
        for old, new in ((b'42014000', b'43000000'), (b'4221e000', b'43000000'), (b'42218000', b'42219000'),
                         (b'42215000', b'42216000'), (b'42214000', b'43000000'), (b'42429000', b'4242a000')):
            with self.subTest(old=old), self.assertRaisesRegex(ValueError, 'REAP '):
                verify_small(SMALL.replace(old, new))

    def test_wrong_configuration(self):
        self.rejects(SMALL, '384M', 4)
        self.rejects(LARGE, '256M', 2, LARGE_NONCE)
        self.rejects(SMALL, '256M', 4)
        self.rejects(SMALL, '384M', 2)

    def test_truncated(self):
        for length in range(len(SMALL)):
            self.rejects(SMALL[:length])

    def test_missing_duplicate_and_reordered_lines(self):
        for i, line in enumerate(LINES):
            self.rejects(b''.join(LINES[:i] + LINES[i + 1:]))
            self.rejects(b''.join(LINES[:i] + [line] + LINES[i:]))
            if i:
                self.rejects(b''.join(LINES[:i - 1] + [line, LINES[i - 1]] + LINES[i + 1:]))

    def test_unexpected_bytes(self):
        for extra in b'\n', b'\0', b' ', b'PANIC\n':
            self.rejects(SMALL + extra)
            self.rejects(extra + SMALL)
        self.rejects(b''.join(LINES[:5] + [b'PANIC\n'] + LINES[5:]))
        self.rejects(SMALL.replace(b'\n', b'\r\n'))

    def test_malformed_values(self):
        self.rejects_lines(
            b'IRQ c 01a 1c 5 1e', b'IRQ c 1a 01c 5 1e', b'IRQ c 1A 1c 5 1e', b'IRQ c 1a 1C 5 1e',
            b'IRQ c 0x1a 1c 5 1e', b'IRQ c -1a 1c 5 1e', b'IRQ 10000000000000000 1a 1c 5 1e',  # The last: 65 bits.
            b'IRQ c 10000000000000000 1c 5 1e', b'IRQ c 1a 10000000000000000 5 1e',
            b'IRQ 0c 1a 1c 5 1e', b'IRQ C 1a 1c 5 1e', b'IRQ c 1a 1c 05 1e', b'IRQ c 1a 1c 5 1E',
            b'IRQ c  1a 1c 5 1e', b'IRQ c\t1a 1c 5 1e', b'IRQ c 1a 1c 5 1e ', b'IRQ c 1a 5 1e', b'IRQ c 1a 1c 1c 5 1e',
            b'MEM 41000000 42000000 e000', b'MEM 41000000 42000000 0e000 30d0198d')

    def test_memory(self):
        self.rejects_lines(
            b'MEM 41000800 42000000 e000 30d0198d',  # Scratch: unaligned, below RAM, one page past its end.
            b'MEM 3ffff000 42000000 e000 30d0198d',
            b'MEM 4f001000 42000000 e000 30d0198d',
            b'MEM 41000000 42000800 e000 30d0198d',  # TTBR: unaligned, below RAM, at its end.
            b'MEM 41000000 3ffff000 e000 30d0198d',
            b'MEM 41000000 50000000 e000 30d0198d',
            b'MEM 41000000 41000000 e000 30d0198d',  # TTBR in the first and the last page of scratch.
            b'MEM 41000000 41fff000 e000 30d0198d',
            b'MEM 41000000 42000000 0 30d0198d',     # Free pages: none, and all but scratch.
            b'MEM 41000000 42000000 f000 30d0198d',
            b'MEM 41000000 42000000 e000 30d0198c')  # The MMU is off.

    def test_nonce(self):
        for nonce in 0, -1, 1 << 64, SMALL_NONCE + (1 << 64):
            with self.subTest(nonce=nonce), self.assertRaisesRegex(ValueError, 'nonce'):
                verify_small(SMALL, nonce=nonce)
        for nonce in SMALL_NONCE ^ 1, SMALL_NONCE >> 32, LARGE_NONCE:  # Another run's report.
            self.rejects(SMALL, nonce=nonce)
        self.rejects(LARGE, '384M', 4, SMALL_NONCE)

    def test_out(self):
        self.rejects_lines(*(line + b'86db725f' for line in (  # The digest is right.
            b'OUT 000a1b2dfff5e4d2', b'OUT feedface01120531',  # Wrong challenges with their right complements.
            b'OUT 000a1b2cfff5e4d2', b'OUT 000a1b2c000a1b2c', b'OUT 000a1b2c00000000',  # Wrong complements.
            b'OUT fff5e4d3000a1b2c', b'OUT a1b2cfff5e4d3', b'OUT 000A1B2CFFF5E4D3', b'OUT 0x000a1b2cfff5e4d3',
            b'OUT 000a1b2c fff5e4d3', b'OUT  000a1b2cfff5e4d3', b'OUT 000a1b2cfff5e4d3 ', b'OUT 000a1b2c', b'OUT ')))
        valid = b'OUT 000a1b2cfff5e4d386db725f'
        self.rejects_lines(b'OUT', valid[:-8], valid[:-1], valid + b'0', valid + b' ', valid[:-8] + b'86DB725F')

    def test_page_digest(self):
        # The page's first or last byte is off by one bit, another run's page, the digest byte-swapped, and
        # pages seeded with the challenge and with zero instead of the nonce's high half. The last is the raw hash,
        # without the last word's top bits.
        for wrong in (b'ffe36e7e', b'87db725b', b'dd20cc6f', b'5f72db86', b'3b767912', b'59a62a8c',
                      b'86db7305'):
            self.rejects(SMALL.replace(b'86db725f', wrong, 1))  # Only in OUT, only in GRANT, then in both.
            self.rejects_grant(25, wrong)
            self.rejects(SMALL.replace(b'86db725f', wrong))

    def test_page_seed(self):
        # The challenge is the same, so only the digest tells these runs apart. In the last, even the raw hash is the same.
        for transcript, nonce in ((SMALL, ZERO_SEED_NONCE), (ZERO_SEED, SMALL_NONCE),
                                  (SMALL, SMALL_NONCE ^ 1 << 32), (SMALL, SMALL_NONCE ^ 1 << 63)):
            with self.subTest(transcript=transcript, nonce=nonce), self.assertRaisesRegex(ValueError, 'serial line 4 '):
                verify_small(transcript, nonce=nonce)

    def test_digest_leading_zero(self):
        # OUT has all eight digits of the digest, but GRANT has canonical hex.
        nonce = 0x12000a1b2c
        report = (SMALL.replace(b'c3dbcf1c', b'5768ef9c').replace(b'86db705f', b'070d6263', 1)
                  .replace(b'86db705f', b'70d6263'))
        out = report.replace(b'86db725f', b'070d6063', 1)
        verify_small(out.replace(b'86db725f', b'70d6063'), nonce=nonce)
        self.rejects(out.replace(b'86db725f', b'070d6063'), nonce=nonce)
        self.rejects(report.replace(b'86db725f', b'70d6063'), nonce=nonce)

    def test_irq(self):
        self.rejects_field(b'IRQ', 1, 'serial line 5', b'0')
        self.rejects_field(b'IRQ', 4, 'serial line 5', b'0')  # The timer never switched tasks.
        self.rejects_field(b'IRQ', 4, 'timer switches', b'd', b'ffffffffffffffff')
        self.rejects_field(b'IRQ', 5, 'serial line 5', b'1b', b'30')  # Interrupt ID.

    def test_irq_progress(self):
        for index in 2, 3:
            self.rejects_field(b'IRQ', index, 'serial line 5', b'0')
        self.rejects_field(b'IRQ', 2, 'task 0 progress', b'1', b'2')
        self.rejects_field(b'IRQ', 3, 'task 1 progress', b'4', b'6')  # Less than two for each preemption.
        self.rejects_field(b'IRQ', 3, 'task 1 progress', b'9', b'1b', b'ffffffffffffffff')  # Odd.

    def test_irq_lowest_counts(self):
        # Seven preemptions in the IPC phase and four around the collections, of which only the latter must switch tasks.
        verify_small(SMALL.replace(b'IRQ c 1a 1c 5 ', b'IRQ b 3 8 4 '))

    def test_preemptions(self):
        self.rejects_field(b'IPC', 1, 'task 0 has', b'0', b'1')
        self.rejects_field(b'IPC', 2, 'task 1 has', b'0', b'1')
        # One more than the timer ticks in all, although both tasks progressed enough.
        self.rejects_field(b'IPC', 1, 'preemptions are impossible', b'9')
        self.rejects_field(b'IPC', 2, 'preemptions are impossible', b'a')
        self.rejects_field(b'IRQ', 1, 'preemptions are impossible', b'6')

    def test_ipc_counters(self):
        for index, name, *wrong in (
                (3, 'exit0', b'1', b'ffffffffffffffff'), (4, 'exit1', b'1', b'ffffffffffffffff'),
                (5, 'state0', b'0', b'2', b'4'), (6, 'state1', b'0', b'2', b'4'),
                (7, 'sends', b'0', b'f', b'11'), (8, 'receives', b'0', b'f', b'11'),
                (9, 'blockedSend', b'0'), (10, 'blockedReceive', b'0'), (11, 'wakes', b'0', b'6', b'8'),
                (12, 'closes', b'0', b'1', b'3'), (13, 'denied', b'0', b'2', b'4'), (14, 'eof', b'0', b'1', b'3'),
                (15, 'digits', b'0', b'f', b'11'), (16, 'syncSwitches', b'0', b'7', b'9'),
                (17, 'packedOutput', b'0', b'a1b2cfff5e4d2', b'fff5e4d3000a1b2c', b'1234567fedcba98'),
                (18, 'deniedSend', b'0', b'2'), (19, 'deniedRecv', b'0', b'2'),
                (20, 'deniedClose', b'1'), (21, 'deniedOutput', b'0', b'2')):
            self.rejects_field(b'IPC', index, f'IPC {name} is', *wrong)

    def test_ipc_post_close_lanes(self):
        for mask in b'1', b'3':  # Lane A, with or without lane B.
            with self.subTest(mask=mask):
                verify_small(self.with_field(b'IPC', 22, mask))
        self.rejects_field(b'IPC', 22, 'IPC postCloseLanes is',  # No lane A, then unknown bits.
                           b'0', b'2', b'4', b'5', b'7', b'9', b'100000001', b'8000000000000003', b'ffffffffffffffff')

    def test_ipc_consistent_but_wrong(self):
        self.rejects_lines(
            b'IPC 3 4 0 0 3 3 10 10 0 0 0 2 3 2 10 1 a1b2cfff5e4d3 1 1 0 1 3',  # Nothing blocked, so nothing woke.
            b'IPC 3 4 0 0 3 3 10 10 0 7 7 2 3 2 10 8 a1b2cfff5e4d3 1 1 0 1 3',  # Only one side blocked.
            b'IPC 3 4 0 0 3 3 10 10 7 0 7 2 3 2 10 8 a1b2cfff5e4d3 1 1 0 1 3',
            b'IPC 3 4 0 0 3 3 f f 5 2 7 2 3 2 f 8 a1b2cfff5e4d3 1 1 0 1 3',  # One digit is missing throughout.
            b'IPC 3 4 0 0 3 3 10 10 5 2 7 2 3 2 10 8 a1b2cfff5e4d3 1 1 1 0 3',  # Three denials, but of other calls.
            b'IPC 3 4 0 0 3 3 10 10 5 2 7 2 0 2 10 8 a1b2cfff5e4d3 0 0 0 0 3')

    def test_ipc_malformed(self):
        self.rejects_field(b'IPC', 1, 'serial line 8', b'03', b'0x3', b'-3', b'10000000000000000', b'3 3')
        self.rejects_field(b'IPC', 3, 'serial line 8', b'00')
        self.rejects_field(b'IPC', 17, 'serial line 8', b'000a1b2cfff5e4d3', b'A1B2CFFF5E4D3',
                           b'a1b2cfff5e4d386db725f')  # The last: with the page digest.
        self.rejects_field(b'IPC', 22, 'serial line 8', b'03', b'0x3', b'-3', b'10000000000000003')
        valid = b'IPC 3 4 0 0 3 3 10 10 5 2 7 2 3 2 10 8 a1b2cfff5e4d3 1 1 0 1 3'
        self.rejects_lines(valid[:-2], valid + b' 1', valid + b' ', valid.replace(b' ', b'  ', 1))

    def test_grant_page(self):
        for index in 1, 2, 3:  # The backing page and what the client and the service translate to must agree.
            self.rejects_grant(index, b'4242a000', b'0')
        for page in (b'42429001', b'42429800', b'3ffff000', b'50000000', b'1000042429000',  # Not a page of guest RAM.
                     b'41000000', b'41fff000',  # In scratch.
                     b'42000000', *TASK_PAS):  # The kernel's page table and the task pages.
            self.rejects(SMALL.replace(b'42429000', page))  # All three agree.

    def test_grant_counters(self):
        for index, *wrong in (
                (4, b'1'), (5, b'1'), (6, b'0', b'7', b'e', b'1f'),  # Mappings left, then the verified ones.
                *((i, b'0', b'2') for i in range(7, 13)),  # Successful, then denied publish, acquire and release.
                (13, b'1'), (14, b'1'),  # Blocks and wakes.
                (15, b'0', b'7', b'b', b'd', b'e', b'1f'),  # Each probe missing, then an unknown one.
                (24, b'0', b'7', b'9'), (26, b'0', b'2')):  # Digest digits and retirement.
            self.rejects_grant(index, *wrong)

    def test_grant_probes(self):
        # Service load before acquire, client store after publish, service store, service load after release.
        for index, esr in (16, 0x92000007), (18, 0x92000047), (20, 0x9200004f), (22, 0x92000007):
            for extra in 0, 0x4000, 0x01000000, 0x01ffc000:  # Variable ISS bits.
                with self.subTest(index=index, extra=extra):
                    verify_small(self.with_field(b'GRANT', index, b'%x' % (esr | extra)))
            # All other bits are fixed, such as fault status (0-5) and access direction (6). Bit 32 is too wide.
            self.rejects_grant(index, b'0', *(b'%x' % (esr ^ 1 << bit) for bit in (*range(14), *range(25, 33))))
            self.rejects_grant(index + 1, b'0', b'4000018000', b'4000019001', b'4000019008', b'400001a000')

    def test_grant_malformed(self):
        valid = next(line for line in LINES if line.startswith(b'GRANT ')).rstrip()
        for index, value in enumerate(valid.split()[1:], 1):
            self.rejects_grant(index, b'0' + value, b'0x' + value, b'-' + value)
        for index, value in (6, b'F'), (15, b'F'), (20, b'9200004F'), (25, b'86DB725F'):
            self.rejects_grant(index, value)
        self.rejects_lines(valid[:-2], valid + b' 1', valid + b' ', valid.replace(b' ', b'  ', 1))

    def with_managed(self, fields, name=b'MEL0'):
        """SMALL with several fields of the line `name` replaced, given as {index: value}."""
        line = next(line for line in LINES if line.startswith(name + b' '))
        words = line.split()
        for index, value in fields.items():
            words[index] = value
        return SMALL.replace(line, b' '.join(words) + b'\n')

    def accepts_managed(self, *changes, name=b'MEL0'):
        for fields in changes:
            with self.subTest(name=name, fields=fields):
                verify_small(self.with_managed(fields, name))

    def rejects_managed(self, message, *changes, name=b'MEL0'):
        for fields in changes:
            with self.subTest(name=name, fields=fields), self.assertRaisesRegex(ValueError, message):
                verify_small(self.with_managed(fields, name))

    def test_managed_malformed(self):
        valid = next(line for line in LINES if line.startswith(b'MEL0 ')).rstrip()
        words = valid.split()
        self.assertEqual(len(words), 1 + 38)
        for index, value in enumerate(words[1:], 1):
            self.rejects_field(b'MEL0', index, 'serial line 10 ', b'0' + value, b'0x' + value, b'-' + value)
            self.rejects_lines(b' '.join(words[:index] + words[index + 1:]))  # This field is missing.
        for index, value in (17, b'40004009D0'), (21, b'E453E4BC'), (21, b'100000000e453e4bc'):  # The last: 65 bits.
            self.rejects_field(b'MEL0', index, 'serial line 10 ', value)
        self.rejects_lines(b'MEL0', valid + b' 1', valid + b' ', valid.replace(b' ', b'  ', 1))

    def test_managed_extents(self):
        # Images are 10 pages and windows are 512. A window's translated address moves with it.
        # Valid stand-alone extents at the boundaries of scratch, the grant and RAM must now be in the arena too.
        self.rejects_managed('REAP task', {1: b'40ff6000'}, {1: b'4242a000'}, {3: b'4fe00000', 5: b'4fe00000'})
        # Unaligned, below RAM, only the last page past the end of RAM, and at its end.
        for index, name, tail in ((1, 'image0', b'4fff7000'), (2, 'image1', b'4fff7000'),
                                  (3, 'window0', b'4fe01000'), (4, 'window1', b'4fe01000')):
            self.rejects_field(b'MEL0', index, f'MEL0 {name} .* pages of guest RAM',
                               b'43600800', b'3ffff000', tail, b'50000000', b'0')

    def test_managed_extent_overlaps(self):
        self.rejects_field(b'MEL0', 1, 'image0 at .* overlaps scratch', b'40ff7000', b'41800000', b'41fff000')
        self.rejects_field(b'MEL0', 3, 'window0 at .* overlaps scratch', b'40e01000', b'41fff000')
        self.rejects_field(b'MEL0', 1, 'image0 at .* overlaps kernel TTBR', b'42000000')
        self.rejects_field(b'MEL0', 1, 'image0 at .* overlaps task 1 code', b'42428000')
        self.rejects_field(b'MEL0', 2, 'image1 at .* overlaps grant backing', b'42429000')
        self.rejects_field(b'MEL0', 4, 'window1 at .* overlaps grant backing', b'42429000')
        # The same extent, then only the last or the first page of the other one.
        for index, name, below in ((2, 'image1', b'42ff7000'), (3, 'window0', b'42e01000')):
            self.rejects_managed(f'{name} at .* overlaps image0', *({1: b'43000000', index: address}
                                 for address in (b'43000000', b'43009000', below)))
        self.rejects_managed('window1 at .* overlaps window0', {3: b'43200000', 4: b'43200000'},
                             {3: b'43200000', 4: b'433ff000'}, {3: b'43201000', 4: b'43400000'})
        self.rejects_field(b'MEL0', 1, 'image0 at .* overlaps task 0 data', b'42004000')

    def test_managed_translations(self):
        # Missing, off by one byte or page, and the other task's window.
        self.rejects_field(b'MEL0', 5, 'MEL0 translated0 is', b'0', b'42014001', b'42015000', b'42228000')
        self.rejects_field(b'MEL0', 6, 'MEL0 translated1 is', b'0', b'42228001', b'42229000', b'42014000')
        self.rejects_managed('MEL0 translated0 is', {5: b'42228000', 6: b'42014000'})

    def test_managed_text(self):
        # Valid text extents must agree with the linked client in both epochs.
        for text_end in (0x614, 0x8000):
            images = SMALL_IMAGES[0]._replace(text_end=text_end), SMALL_IMAGES[1]
            transcript = SMALL.replace(b'1800 600 1 1', b'%x 600 1 1' % text_end)
            transcript = transcript.replace(b'IMGS 1800 600', b'IMGS %x 600' % text_end)
            verify_small(transcript, images=images)
        self.rejects_field(b'MEL0', 8, 'MEL0 text end', b'17ec')
        # Empty, not whole instructions, no room for a runtime after the header and program, and too long.
        self.rejects_field(b'MEL0', 7, 'MEL0 text end', b'0', b'4', b'1802', b'600', b'610', b'8004')
        self.rejects_field(b'MEL0', 8, 'MEL0 text end', b'0', b'602', b'17f0', b'1800', b'fffffffffffffffc')

    def test_managed_preemptions(self):
        for index, name in ((9, 'clientPreemptBefore'), (10, 'clientPreemptAfter'),
                            (24, 'servicePreemptBefore'), (25, 'servicePreemptAfter')):
            self.rejects_field(b'MEL0', index, f'MEL0 {name} is 0', b'0')
            self.accepts_managed({index: b'2'})  # As many as there are switches, and in all as many as ticks.
            self.rejects_field(b'MEL0', index, 'managed preemptions are impossible', b'3')
        self.rejects_field(b'IRQ', 4, 'managed preemptions are impossible', b'3')
        # The IPC-phase preemptions alone still fit the ticks.
        self.rejects_field(b'IRQ', 1, 'managed and 7 F# preemptions are impossible', b'a', b'7')
        self.rejects_field(b'IPC', 1, 'managed and 9 F# preemptions are impossible', b'5')

    def test_managed_progress(self):
        for index, task in (11, 'client'), (26, 'service'):
            before, after = f'MEL0 {task}HeartbeatBefore', f'MEL0 {task}HeartbeatAfter'
            self.rejects_field(b'MEL0', index, before, b'0', b'100000000')
            self.rejects_managed(after, {index: b'2000', index + 1: b'2000'}, {index: b'2000', index + 1: b'1fff'},
                                 {index + 1: b'0'}, {index + 1: b'100000000'})
            # Two preemptions need two steps, before the collection and again after it.
            self.accepts_managed({index - 2: b'2', index: b'2'}, {index - 1: b'2', index: b'2000', index + 1: b'2002'})
            self.rejects_managed(before, {index - 2: b'2', index: b'1'})
            self.rejects_managed(after, {index - 1: b'2', index: b'2000', index + 1: b'2001'})

    def test_managed_pcs(self):
        for index, name in (13, 'clientPCBefore'), (14, 'clientPCAfter'), (28, 'servicePCBefore'), (29, 'servicePCAfter'):
            self.accepts_managed({index: b'4000020010'}, {index: b'400002060c'})
            self.rejects_field(b'MEL0', index, f'MEL0 {name} .* is not an instruction',
                               b'4000020000', b'400002000c',  # The image's header.
                               b'4000000000', b'4000000124',  # The trampoline that calls the image.
                               b'4000020610', b'40000217fc',  # The runtime's first and last instruction.
                               b'4000020012', b'4000020125',  # Unaligned.
                               b'4000028000', b'40200000', b'0')  # Constants, the kernel, and none.

    def test_managed_stacks(self):
        for index, name in (15, 'clientSPBefore'), (16, 'clientSPAfter'), (30, 'serviceSPBefore'), (31, 'serviceSPAfter'):
            self.accepts_managed({index: b'4000500010'}, {index: b'40005ffff0'})
            self.rejects_field(b'MEL0', index, f'MEL0 {name} .* is not 16-byte aligned',
                               b'4000500000', b'4000600000', b'40005fff01', b'40005fff08',
                               b'40004009d0', b'4000016ff0', b'415fff00')  # The context, and two other stacks.

    def test_managed_contexts(self):
        for index, name in (17, 'clientCtx'), (32, 'serviceCtx'):
            self.rejects_field(b'MEL0', index, f'MEL0 {name} is', b'0', b'4000400000', b'40004009c0', b'40004009e0',
                               b'4000401000',  # The heap base.
                               b'40005fff00', b'410009d0')  # An SP, and the kernel runtime's context.

    def test_managed_heap_bases(self):
        for index, name in ((22, 'clientHeapBaseBefore'), (23, 'clientHeapBaseAfter'),
                            (37, 'serviceHeapBaseBefore'), (38, 'serviceHeapBaseAfter')):
            self.rejects_field(b'MEL0', index, f'MEL0 {name} is', b'0', b'4000400000', b'4000400ff0', b'4000401010',
                               b'40004009d0',  # The context.
                               b'2000', b'4000402000', b'40005fff00',  # A heartbeat, a graph and an SP.
                               b'41001000')  # The kernel runtime's heap base.
        for ctx, task in (17, 'client'), (32, 'service'):
            before, after = ctx + 5, ctx + 6
            # Both samples agree, but on the context or another address.
            self.rejects_managed(f'MEL0 {task}HeapBaseBefore is', dict.fromkeys((before, after), b'40004009d0'),
                                 dict.fromkeys((before, after), b'4000402000'))
            # All three agree on the heap base, then the context and the heap base are swapped.
            self.rejects_managed(f'MEL0 {task}Ctx is', dict.fromkeys((ctx, before, after), b'4000401000'),
                                 {ctx: b'4000401000', before: b'40004009d0', after: b'40004009d0'})

    def test_managed_collection(self):
        for index, task in (18, 'client'), (33, 'service'):
            self.accepts_managed({index: b'4000401000'}, {index + 1: b'40004ffffc'})
            for field, moment in (index, 'Before'), (index + 1, 'After'):
                self.rejects_field(b'MEL0', field, f'MEL0 {task}Graph{moment} .* in the heap', b'0', b'4000400ffc',
                                   b'4000500000', b'4000402001', b'4000402002', b'41002000')
            # The graph did not move, then moved down.
            self.rejects_field(b'MEL0', index + 1, f'{task}GraphAfter .* is not above', b'4000402000', b'4000401ffc')
            self.rejects_field(b'MEL0', index + 2, f'MEL0 {task}GC is', b'0', b'2', b'ffffffffffffffff')

    def test_managed_results(self):
        # A failed run, off by one bit, the bare seed, the other task's, LARGE's, and with a bit above 31.
        self.rejects_field(b'MEL0', 21, 'MEL0 clientResult is', b'0', b'1', b'e453e4bd', b'a1b2c', b'421c1820',
                           b'417f4c57', b'1e453e4bc')
        self.rejects_field(b'MEL0', 36, 'MEL0 serviceResult is', b'0', b'1', b'421c1821', b'10000000', b'e453e4bc',
                           b'4a1c1820', b'1421c1820')
        self.rejects_managed('MEL0 clientResult is', {21: b'421c1820', 36: b'e453e4bc'})

    def test_managed_missing_or_replayed(self):
        line = next(line for line in LINES if line.startswith(b'MEL0 '))
        stale = next(line for line in LARGE.splitlines(keepends=True) if line.startswith(b'MEL0 '))
        # Keep this image's text bounds and PC samples; replay only the graph results.
        fields = line.split()
        fields[21], fields[36] = stale.split()[21], stale.split()[36]
        replay = b' '.join(fields) + b'\n'
        for transcript, message in ((SMALL.replace(line, b''), 'LF-terminated lines'),
                                    (SMALL.replace(line, stale), 'MEL0 image0'),
                                    (SMALL.replace(line, replay), 'MEL0 clientResult is'),
                                    # Only the service's result is from the other run.
                                    (SMALL.replace(line, replay.replace(b'417f4c57', b'e453e4bc')),
                                     'MEL0 serviceResult is')):
            with self.subTest(transcript=transcript), self.assertRaisesRegex(ValueError, message):
                verify_small(transcript)

    def test_managed_ipc_malformed(self):
        valid = next(line for line in LINES if line.startswith(b'MIPC ')).rstrip()
        words = valid.split()
        self.assertEqual(len(words), 1 + 12)
        for index, value in enumerate(words[1:], 1):
            self.rejects_field(b'MIPC', index, 'serial line 12 ', b'0' + value, b'0x' + value, b'-' + value,
                               b'1' + value.rjust(16, b'0'), value + b' ' + value)  # The first of these: 65 bits.
            self.rejects_field(b'MIPC', index, 'MIPC ', b'1' + value.rjust(15, b'0'))  # Its low bits are right.
            self.rejects_lines(b' '.join(words[:index] + words[index + 1:]))  # This field is missing.
        for index, value in (5, b'E453E4BC'), (7, b'2E'), (8, b'40000203C4'):
            self.rejects_field(b'MIPC', index, 'serial line 12 ', value)
        self.rejects_lines(b'MIPC', b' '.join(words[:7]), valid + b' 1', valid + b' ', valid.replace(b' ', b'  ', 1))

    def test_managed_ipc_calls(self):
        # None, one too few or too many, with two queries, and the other task's.
        self.rejects_field(b'MIPC', 1, 'MIPC clientCalls is', b'0', b'18', b'1a', b'1b', b'2e')
        self.rejects_field(b'MIPC', 7, 'MIPC serviceCalls is', b'0', b'2d', b'2f', b'30', b'19')
        self.rejects_managed('MIPC clientCalls is', {1: b'2e', 7: b'19'}, {1: b'1a', 7: b'2d'}, name=b'MIPC')

    def test_managed_ipc_return_pcs(self):
        for index, task in (2, 'client'), (8, 'service'):
            self.accepts_managed({index: b'4000020014'}, {index: b'400002060c'}, name=b'MIPC')
            self.rejects_field(b'MIPC', index, f'MIPC {task}ReturnPC .* is not after a call',
                               b'4000020010', b'400002000c',  # No call fits before it, and the image's header.
                               b'4000020610', b'40000217fc',  # The runtime's first and last instruction.
                               b'40000203c2', b'40000203c5',  # Unaligned.
                               b'4000000148', b'40200000', b'0')  # The stub, the kernel, and none.

    def test_managed_ipc_stacks(self):
        for index, task in (3, 'client'), (9, 'service'):
            self.accepts_managed({index: b'4000500010'}, {index: b'40005ffff0'}, name=b'MIPC')
            self.rejects_field(b'MIPC', index, f'MIPC {task}SP .* is not 16-byte aligned',
                               b'4000500000', b'4000600000', b'40005ffee1', b'40005ffee8',
                               b'40004009d0', b'4000016ff0', b'415fff00', b'0')  # The context, and two other stacks.

    def test_managed_ipc_heap_bases(self):
        for index, task in (4, 'client'), (10, 'service'):
            self.rejects_field(b'MIPC', index, f'MIPC {task}HeapBase is', b'0', b'4000400000', b'4000400ff0',
                               b'4000401010', b'40004009d0', b'4000403000', b'41001000')
        self.rejects_managed('MIPC clientHeapBase is', {4: b'40004009d0', 10: b'40004009d0'}, name=b'MIPC')

    def test_managed_ipc_results(self):
        # A failed check, off by one bit, the other task's, LARGE's, and with a bit above 31.
        self.rejects_field(b'MIPC', 5, 'MIPC clientResult is', b'0', b'1', b'e453e4bd', b'421c1820', b'417f4c57',
                           b'1e453e4bc')
        self.rejects_field(b'MIPC', 11, 'MIPC serviceResult is', b'0', b'1', b'421c1821', b'e453e4bc', b'4a1c1820',
                           b'1421c1820')
        self.rejects_managed('MIPC clientResult is', {5: b'421c1820', 11: b'e453e4bc'}, name=b'MIPC')
        # Both lines agree on a wrong graph.
        for task, right, wrong in ('client', b'e453e4bc', b'e453e4bd'), ('service', b'421c1820', b'421c1821'):
            with self.subTest(task=task), self.assertRaisesRegex(ValueError, f'MEL0 {task}Result is'):
                verify_small(SMALL.replace(right, wrong))

    def test_managed_ipc_svc_returns(self):
        self.accepts_managed(*(dict.fromkeys((6, 12), address) for address in (b'4000000008', b'4000000ffc')),
                             name=b'MIPC')
        wrong = (b'4000000000', b'4000000004', b'4000001000', b'4000001004',  # Both ends of the page.
                 b'4000000146', b'4000000149',  # Unaligned.
                 b'40000203c4', b'40200000', b'148', b'0')  # The program, the kernel, an offset, and none.
        for index, task in (6, 'client'), (12, 'service'):
            self.rejects_field(b'MIPC', index, f'MIPC {task}SvcReturn .* is not after an SVC', *wrong)
            # Another instruction of the same page, but only for one task.
            self.rejects_field(b'MIPC', index, 'MIPC serviceSvcReturn is', b'4000000144', b'400000014c')
        self.rejects_managed('MIPC clientSvcReturn .* is not after an SVC',
                             *(dict.fromkeys((6, 12), address) for address in wrong), name=b'MIPC')

    def test_managed_ipc_missing_or_replayed(self):
        line = next(line for line in LINES if line.startswith(b'MIPC '))
        stale = next(line for line in LARGE.splitlines(keepends=True) if line.startswith(b'MIPC '))
        words = line.split()
        client, service = words[1:7], words[7:]
        for vectors, message in (
                ((client, client), 'MIPC serviceCalls is'), ((service, service), 'MIPC clientCalls is'),
                ((service, client), 'MIPC clientCalls is'),
                # Only the count is the task's own.
                ((client, [service[0], *client[1:]]), 'MIPC serviceResult is'),
                (([client[0], *service[1:]], service), 'MIPC clientResult is')):
            with self.subTest(vectors=vectors), self.assertRaisesRegex(ValueError, message):
                verify_small(SMALL.replace(line, b' '.join([b'MIPC', *vectors[0], *vectors[1]]) + b'\n'))
        for transcript, message in (
                (SMALL.replace(line, b''), 'LF-terminated lines'), (SMALL.replace(line, line * 2), 'LF-terminated lines'),
                # Another run's line, whose service PC is outside this program, then with a PC that fits.
                (SMALL.replace(line, stale), 'MIPC serviceReturnPC'),
                (SMALL.replace(line, stale.replace(b'4000027ff8', b'40000203c4')), 'MIPC clientResult is')):
            with self.subTest(transcript=transcript), self.assertRaisesRegex(ValueError, message):
                verify_small(transcript)

    def test_el0_asids(self):
        self.rejects_field(b'EL0', 1, 'ASID 1', b'42001000', b'2000042001000', b'101000042001000')
        self.rejects_field(b'EL0', 2, 'ASID 2', b'42215000', b'1000042215000', b'102000042215000')

    def test_el0_pages(self):
        for index, tag in enumerate((b'10000', b'20000', b'', b'', b'', b''), 1):
            self.rejects_field(b'EL0', index, 'not a page of guest RAM',  # Unaligned, below RAM, at its end.
                               tag + b'42007001', tag + b'42007800', tag + b'3ffff000', tag + b'50000000')
            self.rejects_field(b'EL0', index, 'inside the scratch', tag + b'41000000', tag + b'41fff000')
            # The kernel's page table, then every other task page.
            pages = [b'42000000', *(page for other, page in enumerate(TASK_PAS, 1) if other != index)]
            self.rejects_field(b'EL0', index, 'already in use', *(tag + page for page in pages))
        self.rejects_field(b'EL0', 1, 'not a page of guest RAM', b'1800042001000')  # Address bit 47.

    def test_el0_services(self):
        for index in range(7, 11):
            self.rejects_field(b'EL0', index, 'serial line 6', b'0', b'2', b'01')
        for index in 11, 12:
            self.rejects_field(b'EL0', index, 'serial line 6', b'0', b'6', b'8', b'07')

    def test_el0_malformed(self):
        self.rejects_field(b'EL0', 3, 'serial line 6', b'042003000', b'0x42003000', b'0', b'42003000 42003000')
        self.rejects_field(b'ABT', 1, 'serial line 7', b'9200004F', b'09200004f', b'0', b'19200004f')  # The last: 33 bits.
        self.rejects_field(b'ABT', 2, 'serial line 7',b'04000000000', b'0', b'10000000000000000')

    def test_abort_syndromes(self):
        # In order: instruction abort, abort from EL1, 16-bit instruction, S1PTW, CM, EA, invalid FAR.
        flips = 0x04000000, 0x02000000, 0x80, 0x100, 0x200, 0x400
        for index, name, esr in ((1, 'text store', 0x9200004f), (3, 'guard store', 0x92000047),
                                 (5, 'kernel read', 0x9200000f), (7, 'UART read', 0x9200000f),
                                 (9, 'peer data read', 0x9200000f)):
            wrong = [0x82000000 | esr & 0x7ff, *(esr ^ flip for flip in flips),
                     esr ^ 0x40,      # The other access direction.
                     esr & ~63 | 5,   # Level 1 translation fault.
                     esr & ~63 | 13]  # Level 1 permission fault.
            self.rejects_field(b'ABT', index, f'{name} has ESR', *(b'%x' % value for value in wrong))
        self.rejects_field(b'ABT', 1, 'text store has ESR', b'92000047', b'9200004e')
        self.rejects_field(b'ABT', 3, 'guard store has ESR', b'9200004f', b'92000046')
        for index in 5, 7, 9:
            self.rejects_field(b'ABT', index, 'read has ESR', b'92000006', b'92000007')

    def test_abort_variable_syndrome_bits(self):
        for index, esrs in ((1, (0x9200004f,)), (3, (0x92000047,)), *((i, (0x9200000e, 0x9200000f)) for i in (5, 7, 9))):
            for esr in esrs:
                for extra in 0, 0x800, 0x01000000, 0x01fff800:
                    with self.subTest(index=index, esr=esr, extra=extra):
                        verify_small(self.with_field(b'ABT', index, b'%x' % (esr | extra)))

    def test_abort_addresses(self):
        self.rejects_field(b'ABT', 2, 'text store has FAR', b'4000000008', b'4000012000')
        self.rejects_field(b'ABT', 4, 'guard store has FAR', b'4000011000', b'4000012008')
        self.rejects_field(b'ABT', 6, 'kernel read has FAR', b'40200008', b'40000000')
        self.rejects_field(b'ABT', 8, 'UART read has FAR', b'9000018', b'40200000')
        self.rejects_field(b'ABT', 10, 'peer data read has FAR', b'42218000', b'42004008', b'42005000')  # First: own data.

    def test_smp(self):
        self.rejects_lines(
            b'SMP 0 8385 0 80 a0400000a0c0', b'SMP 2 8385 0 80 a0400000a0c0',  # Secondary count.
            b'SMP 1 8384 0 80 a0400000a0c0', b'SMP 1 193b6 0 80 a0400000a0c0',  # Sum.
            b'SMP 1 8385 1 80 a0400000a0c0', b'SMP 1 8385 80000001 80 a0400000a0c0')  # Primary MPIDR.

    def test_smp_exchanges(self):
        self.rejects_lines(
            b'SMP 1 8385 0 0 a0400000a0c0', b'SMP 1 8385 0 7f a0400000a0c0',  # Completed exchanges.
            b'SMP 1 8385 0 81 a0400000a0c0', b'SMP 1 8385 0 180 a0400000a0c0',
            b'SMP 1 8385 0 80 0', b'SMP 1 8385 0 80 a0400000a0bf',  # Checksum.
            b'SMP 1 8385 0 80 a0400000a0c1', b'SMP 1 8385 0 80 360c0000363c0',
            b'SMP 1 8385 0 080 a0400000a0c0', b'SMP 1 8385 0 80 0a0400000a0c0',  # Not canonical hex.
            b'SMP 1 8385 0 80 A0400000A0C0', b'SMP 1 8385 0 80 0xa0400000a0c0',
            b'SMP 1 8385 0', b'SMP 1 8385 0 80', b'SMP 1 8385 0 80 a0400000a0c0 0')  # Missing and extra fields.
        # With several secondaries, the results of just one are not enough.
        valid = b' 180 360c0000363c0\n'
        for wrong in b' 80 360c0000363c0\n', b' 180 a0400000a0c0\n', b' 80 a0400000a0c0\n':
            self.rejects(LARGE.replace(valid, wrong), '384M', 4, LARGE_NONCE)

    def test_gc(self):
        self.rejects_lines(b'GC 0 2420', b'GC 1 2421', b'GC 1 3840')
        self.rejects_field(b'GC', 1, 'serial line 27 ', b'2', b'ffffffffffffffff')  # Exactly one collection.
        self.rejects(LARGE.replace(b'GC 1 ', b'GC ffffffffffffffff '), '384M', 4, LARGE_NONCE)

    def test_switch_contexts(self):
        # The window's base, 16 bytes off either way, and the other process's context.
        self.rejects_field(b'SWITCH', 1, 'SWITCH mainCtx is', b'41000000', b'410009c0', b'410009e0', b'416009d0')
        self.rejects_field(b'SWITCH', 2, 'SWITCH workerCtx is', b'41600000', b'416009c0', b'416009e0', b'410009d0')

    def test_switch_stacks(self):
        for index, name, valid, wrong in (
                # Wrong: both ends of the stack, unaligned, and in the other process's stack.
                (3, 'mainSP', (b'41500010', b'415ffff0'),
                 (b'41500000', b'41600000', b'415fff01', b'415fff08', b'417fff00')),
                (4, 'workerSP', (b'41700010', b'417ffff0'),
                 (b'41700000', b'41800000', b'417fff01', b'417fff08', b'415fff00'))):
            for sp in valid:
                with self.subTest(name=name, sp=sp):
                    verify_small(self.with_field(b'SWITCH', index, sp))
            self.rejects_field(b'SWITCH', index, f'SWITCH {name} .* is not 16-byte aligned', *wrong)

    def test_switch_heaps(self):
        for index, name, first, last, wrong in (
                # Wrong: just below and above the heap, unaligned, and in the other process's heap.
                (5, 'main', b'41001000', b'414ffffc', (b'41000ffc', b'41500000', b'41002001', b'41002002', b'41602000')),
                (7, 'worker', b'41601000', b'416ffffc',
                 (b'41600ffc', b'41700000', b'41602001', b'41602002', b'41002000'))):
            for field, address in (index, first), (index + 1, last):
                with self.subTest(name=name, address=address):
                    verify_small(self.with_field(b'SWITCH', field, address))
            self.rejects_field(b'SWITCH', index, f'SWITCH {name}Before .* in the heap', *wrong)
            self.rejects_field(b'SWITCH', index + 1, f'SWITCH {name}After .* in the heap', *wrong)
        # The second array is at the first one, then below it.
        self.rejects_field(b'SWITCH', 6, 'mainAfter .* is not above', b'41002000', b'41001ffc')
        self.rejects_field(b'SWITCH', 8, 'workerAfter .* is not above', b'41602000', b'41601ffc')

    def test_switch_counts(self):
        for index, name, *wrong in (
                (9, 'served', b'0', b'1f', b'21'), (10, 'completed', b'0', b'1f', b'21'),
                (11, 'workerGC', b'0', b'2', b'ffffffffffffffff'), (12, 'workerSum', b'0', b'2421', b'3840')):
            self.rejects_field(b'SWITCH', index, f'SWITCH {name} is', *wrong)

    def test_switch_answer(self):
        # Off by one bit, the bare challenge, LARGE's answer, and answers to the same challenge with other seeds:
        # OUT and GRANT are right, so only the answer shows that the worker replayed another run's seed.
        self.rejects_field(b'SWITCH', 13, 'SWITCH answer is', b'0', b'c3dbcf1d', b'a1b2c', b'69bc2e97',
                           b'2db9915c', b'5768ef9c', b'1c3dbcf1c')  # The last: 33 bits.
        with self.assertRaisesRegex(ValueError, 'SWITCH answer is'):
            verify_small(ZERO_SEED.replace(b'2db9915c', b'c3dbcf1c'), nonce=ZERO_SEED_NONCE)

    def test_switch_missing_or_stale(self):
        line = next(line for line in LINES if line.startswith(b'SWITCH '))
        stale = next(line for line in LARGE.splitlines(keepends=True) if line.startswith(b'SWITCH '))
        for transcript, message in ((SMALL.replace(line, b''), 'LF-terminated lines'),
                                    (SMALL.replace(line, stale), 'SWITCH ')):
            with self.subTest(transcript=transcript), self.assertRaisesRegex(ValueError, message):
                verify_small(transcript)

    def test_switch_malformed(self):
        valid = next(line for line in LINES if line.startswith(b'SWITCH ')).rstrip()
        for index, value in enumerate(valid.split()[1:], 1):
            self.rejects_field(b'SWITCH', index, 'serial line 28 ', b'0' + value, b'0x' + value, b'-' + value)
        for index, value in (1, b'410009D0'), (13, b'C3DBCF1C'), (13, b'100000000c3dbcf1c'):  # The last: 65 bits.
            self.rejects_field(b'SWITCH', index, 'serial line 28 ', value)
        self.rejects_lines(valid.rsplit(b' ', 1)[0], valid + b' 1', valid + b' ', valid.replace(b' ', b'  ', 1))

    def test_devices(self):
        self.rejects_lines(b'BLK 6', b'NET 525400123457', b'GPU 1e00281')

    def test_hal_tls_pcie_markers(self):
        self.rejects(SMALL.replace(b'ttbr1=42000000', b'ttbr1=42001000'))
        self.rejects(SMALL.replace(b'par=40200000', b'par=40201000'))
        self.rejects(SMALL.replace(b'tcr=2b5193519', b'tcr=280993519'))
        self.rejects(SMALL.replace(b'tpidr0=4000011410', b'tpidr0=4000011520', 1))
        self.rejects(SMALL.replace(b'asid_tlbi=2', b'asid_tlbi=1'))
        self.rejects(SMALL.replace(b'host=81b36', b'host=deadbeef'))
        self.rejects(SMALL.replace(b'inputok=1', b'inputok=0'))


class WorkdirTest(unittest.TestCase):
    def test_only_an_empty_directory(self):
        with tempfile.TemporaryDirectory() as name:
            root = Path(name)
            empty, link, file = root / 'empty', root / 'link', root / 'file'
            empty.mkdir()
            link.symlink_to(empty)
            file.touch()
            check_workdir(empty)
            for path in root, link, file, root / 'missing':
                with self.subTest(path=path), self.assertRaises(ValueError):
                    check_workdir(path)


def values(args, option):
    return [value for name, value in zip(args, args[1:]) if name == option]


class AcceleratorTest(unittest.TestCase):
    HVF = 'hvf', 'hvf,kernel-irqchip=off'

    def setUp(self):
        self.parent, self.child = socket.socketpair(socket.AF_UNIX, socket.SOCK_STREAM)
        self.addCleanup(self.parent.close)
        self.addCleanup(self.child.close)

    def args(self, *accel):
        return qemu_args(Path('disk.img'), self.child, '256M', 2, *accel)

    def test_tcg_is_the_default(self):
        args = self.args()
        self.assertEqual(args, self.args('tcg'))
        self.assertEqual(values(args, '-accel'), ['tcg'])
        self.assertEqual(values(args, '-machine'), ['virt,gic-version=3'])
        self.assertEqual(values(args, '-cpu'), ['cortex-a72'])

    def test_hvf_has_no_fallback(self):
        for accel in self.HVF:
            with self.subTest(accel=accel):
                args = self.args(accel)
                self.assertEqual(values(args, '-accel'), [accel])
                self.assertEqual(values(args, '-machine'), ['virt,gic-version=3,virtualization=off'])
                self.assertEqual(values(args, '-cpu'), ['host'])
                self.assertFalse([arg for arg in args if 'tcg' in arg])

    def test_unsupported(self):
        for accel in ('', 'TCG', 'kvm', 'hvf ', 'hvf\n', 'hvf:tcg', 'hvf,tcg', 'tcg,hvf', 'tcg,thread=single',
                      'hvf,kernel-irqchip=on', 'hvf,kernel-irqchip=off,accel=tcg', None):
            with self.subTest(accel=accel), self.assertRaises(ValueError):
                self.args(accel)

    def test_devices_are_the_same_and_private(self):
        def devices(args):
            return args[args.index('-m'):]  # What follows the machine, CPU and accelerator.

        for accel in ('tcg', *self.HVF):
            with self.subTest(accel=accel):
                args = self.args(accel)
                self.assertEqual(devices(args), devices(self.args()))
                self.assertEqual(values(args, '-netdev'), [f'socket,id=armnet,fd={self.child.fileno()}'])
                self.assertEqual(len(values(args, '-drive')), 1)
                self.assertEqual([device.split(',')[0] for device in values(args, '-device')],
                                 ['virtio-blk-device', 'virtio-net-device', 'virtio-gpu-device',
                                  'virtio-keyboard-device', 'virtio-keyboard-pci'])
                self.assertIn('-nodefaults', args)
                self.assertTrue({'-nic', '-net', '-chardev', '-vnc', '-spice', '-display', '-gdb', '-s',
                                 '-qmp', '-monitor', '-serial'}.isdisjoint(args))


class LockTest(unittest.TestCase):
    def setUp(self):
        directory = tempfile.TemporaryDirectory()
        self.addCleanup(directory.cleanup)
        self.path = Path(directory.name) / 'lock'
        self.path.touch()

    def assert_held(self):
        with self.assertRaisesRegex(RuntimeError, 'could not lock'):
            with file_lock(self.path, 0):
                self.fail('acquired a held lock')

    def test_released_after_the_block(self):
        with file_lock(self.path, 0):
            self.assert_held()
        with file_lock(self.path, 0):
            self.assert_held()

    def test_released_on_exception(self):
        with self.assertRaises(KeyError):
            with file_lock(self.path, 0):
                raise KeyError
        with file_lock(self.path, 0):
            self.assert_held()

    def test_contended_deadline(self):
        with self.path.open('rb') as holder:
            fcntl.flock(holder, fcntl.LOCK_EX | fcntl.LOCK_NB)
            self.assert_held()
            start = time.monotonic()
            with self.assertRaises(RuntimeError), file_lock(self.path, 0.05):
                self.fail('acquired a held lock')
            self.assertGreaterEqual(time.monotonic() - start, 0.05)
        with file_lock(self.path, 0):  # The failed attempts left nothing locked.
            self.assert_held()

    def test_missing_file_is_not_created(self):
        self.path.unlink()
        with self.assertRaises(FileNotFoundError), file_lock(self.path, 0):
            self.fail('locked a missing file')
        self.assertFalse(self.path.exists())


if __name__ == '__main__':
    if sys.argv[1:2] == ['--linked']:
        if len(sys.argv) < 3:
            sys.exit(__doc__)
        root = Path(sys.argv[2])
        del sys.argv[1:3]
        pair = check_linked(*(root.joinpath(name).read_bytes() for name in ('Image', 'user_client.bin', 'user_service.bin')))
        print('Linked EL0 client and service:', *pair)
    unittest.main()
