"""Check AHCI's test commands and real block DMA in the Q35 IOMMU trace."""
import re
import sys
from pathlib import Path


def require(ok, detail):
    if not ok:
        sys.exit(f'AHCI DMA FAIL: {detail}')


model, path = sys.argv[1:]
if model == 'vtd':
    translation = r'vtd_dmar_translate dev 00:1f\.02 iova (0x[0-9a-f]+) -> gpa (0x[0-9a-f]+)'
    faults = r'vtd_dmar_fault|vtd_fault_disabled'
    fault = r'vtd_dmar_fault sid 0xfa fault ([56]) addr (0x[0-9a-f]+) write ([01])\b'
elif model == 'amdvi':
    translation = (r'amdvi_(?:translation_result devid:|iotlb_hit hit iotlb devid) '
                   r'00:1f\.2 gpa (0x[0-9a-f]+) hpa (0x[0-9a-f]+)')
    faults = r'amdvi_(?:page_fault|invalid_dte|mode_invalid|dte_get_fail|get_pte_hwerror)'
    fault = r'amdvi_page_fault error: page fault accessing guest physical address (0x[0-9a-f]+)\b'
else:
    sys.exit('unknown IOMMU model')

trace = Path(path).read_text(errors='replace')
# OVMF also uses slot zero. Start at the first command sent after FSC programs
# the high half of the controller's command list to its 16 GiB IOVA window.
setup = re.search(r'^.*ahci_port_write .*\[0\]: .*\[reg:PxCLBU\].*: 0x00000004$', trace, re.M)
require(setup, 'no translated port 0 command list')
fault_line = re.compile(rf'^.*\b(?:{faults})\b.*$', re.M)
require(not fault_line.search(trace[:setup.start()]), 'unexpected fault before translated AHCI setup')
issue = r'^.*\bahci_port_write .*\[0\]: .*\[reg:PxCI\].*: 0x00000001$'
commands = re.split(issue, trace[setup.end():], flags=re.M)
require(len(commands) > 6, 'missing AHCI commands following domain setup')
require(not fault_line.search(commands[0]), 'unexpected fault before issuing IDENTIFY')

payload = 0x400003000
write_only_table = 0x400800000


def translated(body, addr):
    return {int(pa, 16) for iova, pa in re.findall(translation, body)
            if int(iova, 16) == addr and 0 < int(pa, 16) < 512 * 1024 * 1024}


before, ro, stale, wo, after, *runtime = commands[1:]
for body, base, writes in ((ro, payload, 1), (stale, payload, 1), (wo, write_only_table, 0)):
    denied = list(fault_line.finditer(body))
    require(denied, f'no permission fault at {base:#x}')
    for index, line in enumerate(denied):
        match = re.search(fault, line[0])
        require(match, f'unexpected IOMMU fault: {line[0]}')
        if model == 'vtd':
            reason, addr, direction = match.groups()
            require(int(direction) == writes and int(reason) == 6 - writes, line[0])
        else:
            addr = match[1]  # AMD-Vi direction is checked in the guest event log.
        require(0 <= int(addr, 16) - base < 4096 and (index != 0 or int(addr, 16) == base), line[0])
    if writes:
        require(not translated(body, base), 'denied payload still translated')

for body in (before, after, *runtime):
    match = fault_line.search(body)
    require(not match, match and f'unexpected IOMMU fault: {match[0]}')
a, b = translated(before, payload), translated(after, payload)
require(len(a) == len(b) == 1 and a.isdisjoint(b), f'IDENTIFY did not move to a new backing page: {a}, {b}')

# Successful QEMU block requests in both directions must actually map a data
# page inside the translated window between submission and completion.
directions = set()
for body in runtime:
    for start in re.finditer(r'\bdma_blk_io dbs=(\S+) bs=\S+ offset=\d+ to_dev=([01])\b', body):
        done = re.search(rf'\bdma_complete dbs={re.escape(start[1])} ret=0\b', body[start.end():])
        if done and translated(body[start.end():start.end() + done.start()], payload):
            directions.add(start[2])
    if len(directions) == 2:
        break
require(directions == {'0', '1'}, 'missing translated disk read or write')
print(f'{model}: AHCI permission and stale mapping faults, non-identity remap, and translated disk read/write')
