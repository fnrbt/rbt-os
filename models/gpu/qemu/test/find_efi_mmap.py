"""Find the UEFI memory map (array of EFI_MEMORY_DESCRIPTOR) in a guest RAM dump
(HMP pmemsave) and print it.  Anchors on the ACPI-NVS descriptor OVMF always
places at 0x800000.  Usage: python3 -I find_efi_mmap.py DUMP [MIN_ADDR_TO_PRINT]"""
import sys, struct, mmap
names = {0: "Reserved", 1: "LoaderCode", 2: "LoaderData", 3: "BootCode", 4: "BootData",
         5: "RtCode", 6: "RtData", 7: "Conventional", 8: "Unusable", 9: "AcpiReclaim",
         10: "AcpiNVS", 11: "MMIO", 12: "MMIOPort", 13: "PalCode", 14: "Persistent"}
_f = open(sys.argv[1], 'rb')
m = mmap.mmap(_f.fileno(), 0, access=mmap.ACCESS_READ)
lo = int(sys.argv[2], 0) if len(sys.argv) > 2 else 0
def ok(p):
    if p < 0 or p + 40 > len(m): return None
    t, _, ps, vs, n, at = struct.unpack_from('<IIQQQQ', m, p)
    return (ps, n, t) if t <= 15 and 0 < n < (1 << 32) and not ps & 0xfff else None
pos, found = m.find(struct.pack('<IIQ', 10, 0, 0x800000)), 0
while pos != -1:
    if pos % 8 == 0:
        for ds in (48, 40):
            s = pos
            while ok(s - ds) and ok(s - ds)[0] < ok(s)[0]: s -= ds
            rows, p = [], s
            while ok(p) and (not rows or ok(p)[0] > rows[-1][0]): rows.append(ok(p)); p += ds
            if len(rows) > 8:
                found += 1
                print(f"memory map at 0x{s:x}, descsize {ds}, {len(rows)} descriptors")
                for ps, n, t in rows:
                    if ps + n * 4096 > lo:
                        print(f"  [0x{ps:010x}-0x{ps + n * 4096 - 1:010x}] {names.get(t, t):12s} {n * 4096 >> 20} MiB")
                break
    pos = m.find(struct.pack('<IIQ', 10, 0, 0x800000), pos + 1)
print("maps found:", found)
