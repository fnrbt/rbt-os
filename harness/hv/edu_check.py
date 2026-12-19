"""Require the assigned endpoint, not the VMM, to perform both transfers."""
import re
import sys
from pathlib import Path

root, boots, model = Path(sys.argv[1]), int(sys.argv[2]), sys.argv[3]
trace = (root / 'edu.trace').read_text()
serial = (root / 'serial.txt').read_text(errors='replace')
if model == 'vtd':
    translated = r'vtd_dmar_translate dev 00:06\.0+ iova (0x[0-9a-f]+) -> gpa (0x[0-9a-f]+)'
    denied = r'vtd_dmar_fault sid 0x30 fault 5 addr (0x[0-9a-f]+) write 1'
else:
    translated = r'amdvi_(?:translation_result devid:|iotlb_hit hit iotlb devid) 00:06\.0+ gpa (0x[0-9a-f]+) hpa (0x[0-9a-f]+)'
    denied = r'amdvi_page_fault error: page fault accessing guest physical address (0x[0-9a-f]+)'

def require(ok, reason):
    if not ok:
        sys.exit(f'EDU FAIL: {reason}')

runs = serial.split('[HV] guest start, RAM ')[1:]
require(len(runs) == boots, 'boot count')
events = []
for i, run in enumerate(runs, 1):
    grant = re.findall(r'^\[EDU\] grant read=(0x[0-9a-f]+) write=(0x[0-9a-f]+)$', run, re.M)
    require(len(grant) == 1, f'boot {i} grant')
    src, dst = (int(p, 16) for p in grant[0])
    require(src and dst == src + 4096 and src != 0x400000000, 'nonidentity pages')
    require(re.search(r'^\[G0\] (?:\[ *\d+\.\d{6}\] )?HV-INIT: EDU-DMA-OK 4096 seed=[0-9a-f]{8}$.*^\[EDU\] revoked write denied, guard unchanged$.*^\[EDU\] master off, grants revoked$.*^\[HV\] VM stopped', run, re.M | re.S), f'boot {i} transfer and drain')
    events.extend([(0x400000000, src), (0x400001000, dst)])
    # QEMU retries the denied bulk operation as consecutive 32-bit writes.
    # AMD also traces each failed walk as a zero translation result.
    for address in range(0x400002000, 0x400003000, 4):
        events.append((address, None))
        if model == 'amdvi':
            events.append((address, 0))
seen = []
for line in trace.splitlines():
    match = re.search(translated, line)
    if match:
        seen.append(tuple(int(s, 16) for s in match.groups()))
    elif fault := re.search(denied, line):
        seen.append((int(fault[1], 16), None))
    elif 'vtd_dmar_fault' in line or 'amdvi_page_fault' in line:
        sys.exit('unexpected DMA fault: ' + line)
require(len(seen) == len(events), f'expected {len(events)} trace events, observed {len(seen)}')
for index, (actual, expected) in enumerate(zip(seen, events)):
    require(actual == expected, f'trace event {index}: expected {expected}, observed {actual}')
print(f'EDU PASS {model}: {boots} guest DMA round trips, faults and revocations')
