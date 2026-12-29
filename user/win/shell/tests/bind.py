"""Bind PE32+ images to each other and flatten them for ../../d3d11/tests/run.c.

bind.py OUT GUARD_PAGE EXE NAME=DLL...

Every image is mapped at its preferred base, and imports resolve only to the named DLLs' exports.
DLL entry points are not called. GUARD_PAGE is one more writable page.
"""

from pathlib import Path
from struct import pack, pack_into, unpack_from
import sys

PAGE = 4096
EXECUTE, WRITE = 0x20000000, 0x80000000  # Section characteristics


class Image:
    def __init__(self, path):
        self.path, data = path, Path(path).read_bytes()
        header, = unpack_from('<I', data, 0x3c)
        optional = header + 24
        if data[:2] != b'MZ' or data[header:header + 6] != b'PE\0\0\x64\x86':
            sys.exit(f'{path}: not an x86-64 PE image')
        count, = unpack_from('<H', data, header + 6)
        self.entry, = unpack_from('<I', data, optional + 16)
        self.base, = unpack_from('<Q', data, optional + 24)
        size, = unpack_from('<I', data, optional + 56)
        self.directory = lambda i: unpack_from('<II', data, optional + 112 + 8 * i)
        self.memory, self.sections = bytearray(size), []
        table = optional + unpack_from('<H', data, header + 20)[0]
        for at in range(table, table + 40 * count, 40):
            length, address, raw_size, raw = unpack_from('<IIII', data, at + 8)
            flags, = unpack_from('<I', data, at + 36)
            content = data[raw:raw + min(length, raw_size)]
            self.memory[address:address + len(content)] = content
            self.sections.append((address, length, flags))

    def text(self, at):
        return self.memory[at:self.memory.index(0, at)].decode('ascii')

    def exports(self):
        start, size = self.directory(0)
        if not size:
            return {}
        count, functions, names, ordinals = unpack_from('<4I', self.memory, start + 24)
        result = {}
        for i in range(count):
            name, = unpack_from('<I', self.memory, names + 4 * i)
            ordinal, = unpack_from('<H', self.memory, ordinals + 2 * i)
            address, = unpack_from('<I', self.memory, functions + 4 * ordinal)
            if start <= address < start + size:
                sys.exit(f'{self.path}: forwarded export')
            result[self.text(name)] = self.base + address
        return result

    def bind(self, dlls):
        at, size = self.directory(1)
        while size:
            lookup, _, _, name, slots = unpack_from('<5I', self.memory, at)
            if not name:
                break
            exports = dlls[self.text(name).lower()]
            while entry := unpack_from('<Q', self.memory, lookup)[0]:
                if entry >> 63:
                    sys.exit(f'{self.path}: import by ordinal')
                pack_into('<Q', self.memory, slots, exports[self.text(entry + 2)])
                lookup, slots = lookup + 8, slots + 8
            at += 20

    def pages(self):
        for address, length, flags in self.sections:
            protection = 1 | (2 if flags & WRITE else 0) | (4 if flags & EXECUTE else 0)
            for page in range(address, address + length, PAGE):
                content = bytes(self.memory[page:page + PAGE]).ljust(PAGE, b'\0')
                yield pack('<QQ', self.base + page, protection) + content


def main(out, guard, exe, *named):
    program = Image(exe)
    dlls = {name: Image(path) for name, path in (item.split('=', 1) for item in named)}
    exports = {name: dll.exports() for name, dll in dlls.items()}
    pages = [pack('<QQ', int(guard, 16), 3) + bytes(PAGE)]
    for image in (program, *dlls.values()):
        image.bind(exports)
        pages += image.pages()
    Path(out).write_bytes(pack('<QQ', program.base + program.entry, len(pages)) + b''.join(pages))


if __name__ == '__main__':
    if len(sys.argv) < 4:
        sys.exit(__doc__)
    main(*sys.argv[1:])
