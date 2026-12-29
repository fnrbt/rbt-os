#!/usr/bin/env python3
"""gptmake.py IMG TOTAL_MIB SECTOR_SIZE name:type:start_mib:size_mib ...
Writes protective MBR + primary/backup GPT (UEFI 2.x) into IMG (created/extended).
type: esp | data | linux | app-blocks | package-blocks.  Prints partition byte offsets as name=offset:size."""
import sys, struct, uuid, zlib, os
T = {'esp': 'C12A7328-F81F-11D2-BA4B-00A0C93EC93B',
     'app-blocks': '31425041-4252-4B54-8169-532B48613337',
     'package-blocks': '5E0C7A31-6D2F-4C83-9A17-3B64F1D20E5C',
     'data': 'EBD0A0A2-B9E5-4433-87C0-68B6B72699C7',
     'linux': '0FC63DAF-8483-4772-8E79-3D69D8477DE4'}
img, total_mib, ss = sys.argv[1], int(sys.argv[2]), int(sys.argv[3])
parts = [a.split(':') for a in sys.argv[4:]]
size = total_mib << 20
nsec = size // ss
with open(img, 'r+b' if os.path.exists(img) else 'w+b') as f:
    f.truncate(size)
    nent, esz = 128, 128
    ent_secs = (nent * esz + ss - 1) // ss
    ents = b''
    for i, (name, ty, start, sz) in enumerate(parts):
        first = (int(start) << 20) // ss
        last = first + ((int(sz) << 20) // ss) - 1
        guid = uuid.uuid5(uuid.NAMESPACE_DNS, f'fsc-trackV-{img}-{i}').bytes_le
        nm = name.encode('utf-16-le').ljust(72, b'\0')
        ents += uuid.UUID(T[ty]).bytes_le + guid + struct.pack('<QQQ', first, last, 0) + nm
        print(f'{name}={first * ss}:{(last - first + 1) * ss}')
    ents = ents.ljust(nent * esz, b'\0')
    ecrc = zlib.crc32(ents) & 0xffffffff
    disk_guid = uuid.uuid5(uuid.NAMESPACE_DNS, f'fsc-trackV-disk-{img}').bytes_le
    def hdr(my, alt, entlba):
        h = struct.pack('<8sIIIIQQQQ16sQIII', b'EFI PART', 0x10000, 92, 0, 0, my, alt,
                        2 + ent_secs, nsec - 2 - ent_secs, disk_guid, entlba, nent, esz, ecrc)
        crc = zlib.crc32(h) & 0xffffffff
        h = h[:16] + struct.pack('<I', crc) + h[20:]
        return h.ljust(ss, b'\0')
    mbr = bytearray(512)
    mbr[446:462] = struct.pack('<BBBBBBBBII', 0, 0, 2, 0, 0xEE, 0xFF, 0xFF, 0xFF, 1, min(nsec - 1, 0xffffffff))
    mbr[510:512] = b'\x55\xaa'
    f.seek(0); f.write(bytes(mbr).ljust(ss, b'\0'))
    f.seek(ss); f.write(hdr(1, nsec - 1, 2))
    f.seek(2 * ss); f.write(ents)
    f.seek((nsec - 1 - ent_secs) * ss); f.write(ents)
    f.seek((nsec - 1) * ss); f.write(hdr(nsec - 1, 1, nsec - 1 - ent_secs))
