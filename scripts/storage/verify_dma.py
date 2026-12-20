"""Validate the NVMe DMA negative control independently of the kernel log."""
import re
import sys

if len(sys.argv) not in (3, 4):
    sys.exit('usage: verify_dma.py vtd|amdvi TRACE [RAM_MiB]')
model, trace = sys.argv[1:3]
ram_mib = sys.argv[3] if len(sys.argv) == 4 else '512'
if not ram_mib.isdecimal() or int(ram_mib) <= 0:
    sys.exit('RAM_MiB must be a positive integer')
ram_bytes = int(ram_mib) << 20
if model == 'vtd':
    translated = re.compile(r'vtd_dmar_translate dev 00:06\.0+ iova (0x\w+) -> gpa (0x\w+)')
    fault = re.compile(r'vtd_dmar_fault sid 0x30 fault 5 addr (0x[0-9a-f]+) write 1\b')
    faults = ('vtd_dmar_fault ', 'vtd_fault_disabled ')
elif model == 'amdvi':
    translated = re.compile(r'amdvi_(?:translation_result devid:|iotlb_hit hit iotlb devid) 00:06\.0+ gpa (0x\w+) hpa (0x\w+)')
    fault = re.compile(r'amdvi_page_fault error: page fault accessing guest physical address (0x[0-9a-f]+)\b')
    faults = ('amdvi_page_fault ', 'amdvi_invalid_dte ', 'amdvi_mode_invalid ', 'amdvi_dte_get_fail ')
else:
    sys.exit('unknown IOMMU model')

# The test profile has one NVMe function, contiguous low RAM, an identify
# slot at 16 GiB + 8 KiB, then per-command windows beginning at +2 MiB.
ident = 0x400002000
before = after = None
denied = False
pending = set()
seen = set()
with open(trace, errors='replace') as source:
    for line in source:
        if any(event in line for event in faults):
            # QEMU splits a denied page write into word-sized accesses.
            # Require the first byte and confine every later fault to that page.
            match = fault.search(line)
            offset = int(match[1], 16) - ident if match else -1
            if after is not None or before is None or not 0 <= offset < 4096 or (not denied and offset):
                sys.exit(f'unexpected IOMMU fault: {line.strip()}')
            denied = True
        if m := re.search(r'pci_nvme_map_prp .*\bprp1 (0x\w+)', line):
            addr = int(m[1], 16)
            if 0x400200000 <= addr < 0x400a00000:
                pending.add(addr)
        if m := translated.search(line):
            addr, phys = (int(v, 16) for v in m.groups())
            if addr == ident or addr in pending:
                if addr == ident and denied and after is None and phys == 0:
                    continue  # AMD-Vi also traces the failed walk with HPA=0.
                if not 0 < phys < ram_bytes:
                    sys.exit(f'translation outside RAM: {line.strip()}')
                if addr == ident:
                    if not denied:
                        before = phys
                    elif after is None:
                        after = phys
                else:
                    seen.add(addr)
                    pending.remove(addr)
if not denied or after is None or before == after or not seen or pending:
    sys.exit(f'incomplete DMA proof: {before=} {denied=} {after=} {seen=} {pending=}')
print(f'{model}: identify {ident:#x} -> {before:#x}, denied, -> {after:#x}; {len(seen)} translated data windows')
