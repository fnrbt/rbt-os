"""Check guest NVMe commands across controller reset, independently of disk contents."""
from collections import Counter
from pathlib import Path
import re


BLOCK_SIZE = {3: 512, 7: 4096, 9: 512, 11: 4096}
IO = re.compile(r"pci_nvme_(read|write) cid (\d+) (?:opname '[^']+' )?"
                r"nsid (\d+) nlb (\d+) count (\d+) lba (0x[\da-fA-F]+)")
FLUSH = re.compile(r'pci_nvme_flush_ns nsid (0x[\da-fA-F]+|\d+)')


def require(condition, message):
    if not condition:
        raise SystemExit(f'FAIL: {message}')


def verify(trace, serial):
    # OVMF scans on polled queues. The guest enables MSI-X on its I/O CQ.
    phase = 'firmware'
    scans = Counter()
    identities = []
    workload = {9: Counter(), 11: Counter()}
    for line in trace:
        if not line.startswith('pci_nvme_'):
            continue
        line = line.rstrip()
        if line.startswith('pci_nvme_create_cq ') and 'ien=1' in line:
            require(phase in ('firmware', 'stopped'), f'unexpected queue creation during {phase}')
            if phase == 'stopped':
                require(identities == ['controller', *BLOCK_SIZE],
                        f'wrong post-reset identifications before I/O queue reuse: {identities}')
            phase = 'scan' if phase == 'firmware' else 'recovered'
        elif phase == 'firmware':
            continue
        elif line == 'pci_nvme_identify_ctrl identify controller':
            require(phase == 'stopped', f'unexpected Identify Controller during {phase}')
            identities.append('controller')
        elif ns := re.fullmatch(r'pci_nvme_identify_ns nsid (\d+)', line):
            require(phase in ('scan', 'stopped'), f'unexpected Identify Namespace during {phase}')
            if phase == 'stopped':
                identities.append(int(ns[1]))
        elif phase == 'probe' and line.startswith('pci_nvme_mmio_stopped '):
            phase = 'stopped'
        elif phase == 'recovered' and (flush := FLUSH.fullmatch(line)):
            ns = int(flush[1], 0)
            require(ns in workload and workload[ns]['write'], f'unexpected flush: {line}')
            workload[ns]['flush'] += 1
        elif phase in ('scan', 'recovered') and (io := IO.fullmatch(line)):
            op, cid = io[1], io[2]
            ns, nlb, count = map(int, io.group(3, 4, 5))
            lba = int(io[6], 16)
            require(ns in BLOCK_SIZE and nlb > 0 and count == nlb * BLOCK_SIZE[ns],
                    f'ineligible namespace or wrong transfer size: {line}')
            if phase == 'recovered':
                # Only the 32 MiB test partitions, both starting at 1 MiB.
                start = lba * BLOCK_SIZE[ns]
                require(ns in workload and start >= 1 << 20 and start + count <= 33 << 20,
                        f'out-of-partition I/O: {line}')
                workload[ns][op] += 1
            elif op == 'read':
                require(nlb == 1, f'unexpected scan: {line}')
                scans[ns, lba] += 1
            else:
                require((ns, lba, nlb) == (11, 256, 1), f'wrong recovery probe: {line}')
                require(f'[NVME0] I/O timeout cid={cid}\n' in serial, 'probe CID did not time out')
                phase = 'probe'
        else:
            raise SystemExit(f'FAIL: unexpected NVMe event during {phase}: {line}')

    require(phase == 'recovered', f'missing reset or queue restoration (ended during {phase})')
    # Two interrupt probes on the first eligible namespace, plus LBA 0 and
    # both GPT headers on each blank disk and primary GPTs on both fixtures.
    expected = Counter({(3, 0): 3, (3, 1): 1, (3, 16383): 1, (7, 0): 1,
                        (7, 1): 1, (7, 2047): 1, (9, 1): 1, (11, 1): 1})
    require(not expected - scans, f'missing NVMe scans (namespace, LBA): {expected - scans}')
    require(workload[11] == Counter(read=256, write=256, flush=4),
            f'unexpected post-reset 4Kn raw I/O: {workload[11]}')
    require(all(workload[9][op] for op in ('read', 'write', 'flush')),
            f'missing post-reset 512B JFS I/O: {workload[9]}')
    for marker in ('[NVME0] ns 1 unsupported format', '[NVME0] ns 4 unsupported format',
                   '[NVME0] revalidated namespaces=4',
                   '[IOMMU] wrong-source interrupt blocked', '[IOMMU] remapped interrupt delivered',
                   '[STOR] nvme=1 ahci=0 bdevs=4'):
        require(marker in serial, f'missing guest report: {marker}')
    print(f'PASS: post-reset namespace operations: {workload}')


if __name__ == '__main__':
    with open('qemu.out', errors='replace') as trace:
        verify(trace, Path('serial.raw').read_text(errors='replace'))
