"""Turn the linked component and Win64 bridge into an RBP2 boot grant."""
from pathlib import Path
import struct
import sys

BASE = 0x8000000000
PAGE = 4096
work = Path(sys.argv[1])
elf = (work / 'guest.elf').read_bytes()
entry, table = struct.unpack_from('<QQ', elf, 24)
stride, count = struct.unpack_from('<HH', elf, 54)
pages = {}
for i in range(count):
    kind, flags, offset, va, _, size, span, _ = struct.unpack_from('<II6Q', elf, table + stride*i)
    if kind != 1 or not span:
        continue
    mode = {4: 1, 5: 2, 6: 3}[flags]
    if va % PAGE or va < BASE or va + span > BASE + 0x20000 or size > span or offset + size > len(elf):
        raise ValueError('invalid component segment')
    for start in range(0, span, PAGE):
        page = (va - BASE + start) // PAGE
        if page in pages:
            raise ValueError('overlapping component pages')
        data = elf[offset + start:offset + min(size, start + PAGE)]
        pages[page] = (mode, data.ljust(PAGE, b'\0'))
if pages[(entry - BASE) // PAGE][0] != 2:
    raise ValueError('entry outside code')
bridge = (work / 'bridge.bin').read_bytes()
if not 64 < len(bridge) <= PAGE:
    raise ValueError('invalid bridge')
pages[32] = (2, bridge.ljust(PAGE, b'\0'))
header = bytearray(PAGE)
struct.pack_into('<4sI', header, 0, b'RBP2', entry - BASE)
with (work / 'guest.pages').open('wb') as out:
    for i, page in enumerate(sorted(pages)):
        struct.pack_into('<H', header, 8 + 2*i, (page << 2) | pages[page][0])
    out.write(header)
    for page in sorted(pages):
        out.write(pages[page][1])
