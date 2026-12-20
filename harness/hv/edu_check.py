"""Correlate each Linux transfer with EDU's PCI command and remapper trace."""
import re
import sys
from pathlib import Path

root, boots, model = Path(sys.argv[1]), int(sys.argv[2]), sys.argv[3]
vfio = model in ('vfio', 'vfio-amdvi')
amd = model in ('amdvi', 'vfio-amdvi')
PAGE = 4096
IOVA = 0x400000000
result = r'EDU-DMA-OK 4096 seed=[0-9a-f]{8} zeroed fault-recovery='
serial = (root / ('serial.log' if vfio else 'serial.txt')).read_text(errors='replace')


def require(ok, reason):
    if not ok:
        sys.exit(f'EDU FAIL: {reason}')


def grants():
    if vfio:
        if amd:
            # QEMU can leave the event address at zero. Require the write
            # flag and requester here and every fault address in the trace.
            reports = re.findall(r'vfio-pci 0000:00:06\.0: AMD-Vi: Event logged '
                                 r'\[IO_PAGE_FAULT domain=\w+ address=(0x\w+) flags=(0x\w+)\]', serial)
            require(reports and all((int(flags, 16) & 2) and
                                    (not int(addr, 16) or IOVA + PAGE <= int(addr, 16) < IOVA + 2 * PAGE)
                                    for addr, flags in reports), 'missing or wrong AMD-Vi VFIO write fault')
        else:
            require(re.search(r'DMAR: \[DMA Write [^]]+\] Request device \[00:06\.0\] '
                              r'fault addr 0x0*400001000 \[fault reason 0x05\]', serial),
                    'Linux did not report the revoked VFIO write')
        require(re.search('^' + result + r'remapped$.*^EDU-VFIO-UNMAP-OK$', serial, re.M | re.S),
                'VFIO recovery and final unmap')
        yield None
        return

    runs = serial.split('[HV] guest start, RAM ')[1:]
    require(len(runs) == boots, 'boot count')
    for i, run in enumerate(runs, 1):
        records = re.findall(r'^\[EDU\] .*|^\[G0\] (?:\[ *\d+\.\d{6}\] )?HV-INIT: EDU-.*|'
                             r'^\[HV\] VM stopped .*', run, re.M)
        require(len(records) == 5, f'boot {i}: missing or duplicate lifecycle records')
        grant = re.fullmatch(r'\[EDU\] grant read=(0x[0-9a-f]+) write=(0x[0-9a-f]+)', records[0])
        require(grant, f'boot {i}: no initial grant')
        src, dst = (int(p, 16) for p in grant.groups())
        require(src and src % PAGE == 0 and dst == src + PAGE and src != IOVA,
                f'boot {i}: expected two nonidentity pages')
        require(re.search('HV-INIT: ' + result + 'live$', records[1]) and
                records[2] == '[EDU] revoked write denied, guard unchanged' and
                records[3] == '[EDU] master off, grants revoked' and
                records[4].startswith(f'[HV] VM stopped state={1 if i == boots else 2} '),
                f'boot {i}: transfer, drain or retirement out of order')
        yield src, dst


def trace_events(lines):
    if amd:
        # A cache hit also produces a translation_result. Count it only once.
        translated = r'amdvi_translation_result devid: 00:06\.0+ gpa (0x[0-9a-f]+) hpa (0x[0-9a-f]+)'
        denied = r'amdvi_page_fault error: page fault accessing guest physical address (0x[0-9a-f]+)'
    else:
        translated = r'vtd_dmar_translate dev 00:06\.0+ iova (0x[0-9a-f]+) -> gpa (0x[0-9a-f]+) mask 0xfff\b'
        denied = r'vtd_dmar_fault sid 0x30 fault 5 addr (0x[0-9a-f]+) write 1\b'
    started = readback = invalidating = False
    for line in lines:
        if m := re.search(translated, line):
            yield 'dma', int(m[1], 16), int(m[2], 16)
        elif m := re.search(denied, line):
            yield 'fault', int(m[1], 16)
        elif 'vtd_dmar_fault' in line or 'amdvi_page_fault' in line:
            sys.exit('EDU FAIL: unexpected DMA fault: ' + line)
        elif m := re.search(r'vtd_iotlb_page_update .* sid 0x30 iova (0x[0-9a-f]+) '
                            r'slpte (0x[0-9a-f]+) domain 0x1\b', line):
            yield 'leaf', int(m[1], 16), int(m[2], 16)
        elif m := re.search(r'pci_cfg_write edu 00:06\.0+ @0x4 <- (0x[0-9a-f]+)', line):
            cmd = int(m[1], 16) & 0xffff
            # OVMF configures the device before L1 takes ownership.
            if started or cmd == 0x406:
                started = True
                readback = cmd == 0x402
                yield 'command', cmd
        elif readback and (m := re.search(r'pci_cfg_read edu 00:06\.0+ @0x4 -> (0x[0-9a-f]+)', line)):
            readback = False
            yield 'readback', int(m[1], 16) & 0xffff
        # Domain 1 is the sole EDU domain. Ignore global startup waits and
        # repeated polling reads, not a missing wait on a domain flush.
        elif not vfio and ('vtd_reg_write addr 0xf8 size 0x8 value 0xa000000100000000' in line or
              'amdvi_pages_inval AMD-Vi pages for domain 0x1 invalidated' in line):
            invalidating = True
            yield ('invalidate',)
        elif invalidating and ('vtd_reg_read addr 0xfc size 0x4' in line or 'amdvi_completion_wait ' in line):
            invalidating = False
            yield ('wait',)


def check(lines):
    events = trace_events(lines)

    def expect(*wanted):
        actual = next(events, None)
        require(actual == wanted, f'boot {boot}: expected {wanted}, observed {actual}')

    def transfer(grant, initial):
        pages = []
        for slot in (0, 1):
            addr = IOVA + slot * PAGE
            if initial and model == 'vtd':
                # A fresh walk must install only read (1) or write (2), not RW.
                expect('leaf', addr, grant[slot] | (1 << slot))
            event = next(events, None)
            require(event and event[:2] == ('dma', addr), f'boot {boot}: expected DMA at {addr:#x}, saw {event}')
            pages.append(event[2])
        if grant:
            require(tuple(pages) == grant, f'boot {boot}: expected {grant}, observed DMA backing {pages}')
        else:
            require(all(p and p % PAGE == 0 for p in pages), f'unexpected VFIO DMA backing {pages}')
        return pages

    for boot, grant in enumerate(grants(), 1):
        if not vfio:
            # Guard installation, revocation and live grants precede BME.
            for _ in range(3):
                expect('invalidate')
                expect('wait')
            expect('command', 0x406)
        src, dst = transfer(grant, True)
        # QEMU retries the blocked page as consecutive 32-bit writes.
        target = IOVA + (1 if vfio else 2) * PAGE
        for address in range(target, target + PAGE, 4):
            expect('fault', address)
            if amd:
                expect('dma', address, 0)
        new_src, new_dst = transfer(grant, False)
        if vfio:
            require(len({src, dst, new_src, new_dst}) == 4,
                    'VFIO did not replace both revoked backing pages')
        else:
            expect('command', 0x402)
            expect('readback', 0x402)
            expect('invalidate')
            expect('wait')
    extra = next(events, None)
    require(extra is None, f'event after retirement: {extra}')


with (root / ('trace' if vfio else 'edu.trace')).open() as trace:
    check(trace)
print(f'EDU PASS {model}: boots={boots} round-trips={boots * 2} denied-pages={boots} recovery and retirement')
