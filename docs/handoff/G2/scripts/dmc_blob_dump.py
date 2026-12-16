#!/usr/bin/env python3
"""Dump an i915 DMC firmware package: per DMC id the program start address and the
MMIO writes of its v3 header (layout: i915 intel_dmc.c intel_css_header,
intel_package_header v2, intel_fw_info, intel_dmc_header_v3).
Usage: zstd -dc /lib/firmware/i915/mtl_dmc.bin.zst > X; python3 -I dmc_blob_dump.py X
MTL result (2026-12-16): main 0x80000 (MMIO 0x8F0xx), pipe A 0x90000 / B 0x98000 /
C 0x52000 / D 0x59000, pipe MMIO 0x5F000 + 0x400 n: same windows as ADL-P."""
import struct, sys
b = open(sys.argv[1], 'rb').read()
hl = struct.unpack_from('<I', b, 4)[0] * 4          # CSS header_len (dwords)
p = hl; phl = b[p] * 4; n = struct.unpack_from('<I', b, p + 12)[0]
for i in range(n):
    r1, dmc_id, step, sub, off, r2 = struct.unpack_from('<BBccII', b, p + 16 + i * 12)
    base = hl + phl + off * 4
    sig, hlen, hver, dver, proj, fsz, fver = struct.unpack_from('<IBBHIII', b, base)
    if hver != 3:
        print('dmc', dmc_id, 'header ver', hver, '(not parsed)'); continue
    q = base + 20; start = struct.unpack_from('<I', b, q)[0]; q += 4 + 36 + 32
    mc = struct.unpack_from('<I', b, q)[0]; q += 4
    addrs = struct.unpack_from('<%dI' % mc, b, q); data = struct.unpack_from('<%dI' % mc, b, q + 20 * 4)
    print('dmc', dmc_id, step, sub, 'ver %x' % fver, 'start 0x%x' % start, 'size', fsz,
          ' '.join('%x=%x' % (a, d) for a, d in zip(addrs, data)))
