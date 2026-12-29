"""Flatten an import-free, fixed-base PE32+ for ../../d3d11/tests/run.c: flatten.py EXE OUT."""

from pathlib import Path
from struct import pack, unpack_from
import sys

PAGE = 4096
EXECUTE, WRITE = 0x20000000, 0x80000000  # Section characteristics


def main(exe, out):
    data = Path(exe).read_bytes()
    header, = unpack_from('<I', data, 0x3c)
    optional = header + 24
    if data[header:header + 4] != b'PE\0\0' or unpack_from('<H', data, optional)[0] != 0x20b:
        sys.exit(f'{exe}: not a PE32+ image')
    count, = unpack_from('<H', data, header + 6)
    sections = optional + unpack_from('<H', data, header + 20)[0]
    entry, = unpack_from('<I', data, optional + 16)
    base, = unpack_from('<Q', data, optional + 24)
    if any(unpack_from('<II', data, optional + 112 + 8)):
        sys.exit(f'{exe}: the image has imports')

    pages = []
    for i in range(count):
        size, address, raw_size, raw = unpack_from('<IIII', data, sections + 40 * i + 8)
        flags, = unpack_from('<I', data, sections + 40 * i + 36)
        content = data[raw:raw + min(size, raw_size)].ljust(size, b'\0')
        protection = 1 | (2 if flags & WRITE else 0) | (4 if flags & EXECUTE else 0)
        for offset in range(0, size, PAGE):
            page = content[offset:offset + PAGE].ljust(PAGE, b'\0')
            pages.append(pack('<QQ', base + address + offset, protection) + page)
    Path(out).write_bytes(pack('<QQ', base + entry, len(pages)) + b''.join(pages))


if __name__ == '__main__':
    if len(sys.argv) != 3:
        sys.exit(__doc__)
    main(*sys.argv[1:])
