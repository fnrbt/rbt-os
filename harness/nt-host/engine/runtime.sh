#!/usr/bin/env bash
# Build the guest runtime test: runtime.sh CACHE OUT
# Leaves OUT/runtime.exe and OUT/workpool++.dll. The cache is only read. The guest
# needs both files in one directory, and must load both away from their preferred
# bases; success is one "RBT-RT: PASS" debug line.
set -euo pipefail
if [[ $# != 2 ]]; then
    echo 'usage: runtime.sh CACHE OUT' >&2
    exit 2
fi
here=$(cd "$(dirname "$0")" && pwd)
cache=$(realpath "$1")
include=$cache/engine-amd64/mingw-common/usr/share/mingw-w64/include
lib=$cache/tools/usr/x86_64-w64-mingw32/lib
for file in "$include/windows.h" "$lib/libkernel32.a" "$lib/libntdll.a" "$cache/pefile.whl"; do
    if [[ ! -f $file ]]; then
        echo "runtime.sh: missing $file" >&2
        exit 1
    fi
done
mkdir -p "$2"
out=$(realpath "$2")
stage=$(mktemp -d "$out/.runtime-XXXXXXXX")
trap 'rm -rf "$stage"' EXIT

# The driver may not use -fseh-exceptions for C; that is not an error.
cc=(clang --target=x86_64-w64-windows-gnu -std=gnu11 -fms-extensions -fseh-exceptions
    -ffreestanding -fno-stack-protector -fno-emulated-tls -fasynchronous-unwind-tables -O1
    -Wall -Wextra -Werror -Wno-unused-command-line-argument
    -DWIN32_LEAN_AND_MEAN -D_WIN32_WINNT=0x0502 -DWINVER=0x0502 -isystem "$include")
"${cc[@]}" -c "$here/runtime_dll.c" -o "$stage/workpool.obj"
"${cc[@]}" -c "$here/runtime.c" -o "$stage/runtime.obj"

# No /base: both images keep the linker's defaults and must be relocatable.
# NTDLL comes first so that the Rtl and SEH entries bind to it directly.
link=(lld-link /machine:x64 /subsystem:windows /nodefaultlib /dynamicbase /fixed:no /nxcompat
      /timestamp:0 /manifest:no /include:_tls_used)
"${link[@]}" /dll /entry:WorkpoolEntry /out:"$stage/workpool++.dll" /implib:"$stage/workpool.lib" \
    "$stage/workpool.obj" "$lib/libntdll.a" "$lib/libkernel32.a"
"${link[@]}" /entry:RuntimeEntry /out:"$stage/runtime.exe" \
    "$stage/runtime.obj" "$stage/workpool.lib" "$lib/libntdll.a" "$lib/libkernel32.a"

# The guest never maps discardable .reloc, so check its entries here, together
# with the TLS and unwind data that the runtime stages depend on.
python3 -I -B - "$cache/pefile.whl" "$stage/runtime.exe" "$stage/workpool++.dll" <<'PY'
from collections import Counter
from pathlib import Path
import struct
import sys

sys.path.insert(0, sys.argv[1])
import pefile

EXECUTE, WRITE, DISCARDABLE = 0x20000000, 0x80000000, 0x02000000
EHANDLER, UHANDLER, CHAINED = 1, 2, 4


def check(path, base, table, words, has_callback, handlers, raiser=None):
    """table: length of the only pointer table in writable data.
    words: initial TLS words. handlers: least number of functions with one.
    raiser: export that must have an unwind handler."""
    name = Path(path).name

    def require(condition, what):
        if not condition:
            raise SystemExit(f'runtime.sh: {name}: {what}')

    with pefile.PE(path, fast_load=True) as pe:
        opt = pe.OPTIONAL_HEADER

        def flags(rva, size, stored=True):
            """Characteristics of the section holding a range, by default in file data."""
            for section in pe.sections:
                extent = section.SizeOfRawData if stored else max(section.SizeOfRawData, section.Misc_VirtualSize)
                if size > 0 and section.VirtualAddress <= rva and rva + size <= section.VirtualAddress + extent:
                    return section.Characteristics
            require(False, f'RVA {rva:#x}, size {size:#x} is not in a section')

        def is_code(rva, size=1):
            return flags(rva, size) & (EXECUTE | WRITE | DISCARDABLE) == EXECUTE

        def read(layout, rva):
            size = struct.calcsize(layout)
            require(not flags(rva, size) & DISCARDABLE, f'data at RVA {rva:#x} is discardable')
            return struct.unpack(layout, pe.get_data(rva, size))

        def directory(kind):
            entry = opt.DATA_DIRECTORY[pefile.DIRECTORY_ENTRY[f'IMAGE_DIRECTORY_ENTRY_{kind}']]
            require(entry.VirtualAddress and entry.Size, f'no {kind} directory')
            return entry.VirtualAddress, entry.Size

        require(opt.ImageBase == base, f'preferred base is {opt.ImageBase:#x}, not {base:#x}')
        require(not pe.FILE_HEADER.Characteristics & 1 and opt.DllCharacteristics & 0x40, 'image is not relocatable')

        # Relocations: complete, only DIR64, and one for each pointer.
        rva, size = directory('BASERELOC')
        require(flags(rva, size) & DISCARDABLE, '.reloc is not discardable')
        pe.parse_data_directories(directories=[pefile.DIRECTORY_ENTRY['IMAGE_DIRECTORY_ENTRY_BASERELOC'],
                                               pefile.DIRECTORY_ENTRY['IMAGE_DIRECTORY_ENTRY_EXPORT']])
        blocks = getattr(pe, 'DIRECTORY_ENTRY_BASERELOC', [])
        require(all(block.struct.SizeOfBlock == 8 + 2 * len(block.entries) for block in blocks)
                and sum(block.struct.SizeOfBlock for block in blocks) == size, 'malformed relocation directory')
        entries = [entry for block in blocks for entry in block.entries if entry.type != 0]
        require(all(entry.type == 10 for entry in entries), 'relocation other than DIR64')
        dir64 = Counter(entry.rva for entry in entries)

        def pointer(slot):
            require(dir64[slot] == 1, f'{dir64[slot]} DIR64 relocations at RVA {slot:#x}, not 1')
            return read('<Q', slot)[0] - base

        for slot in dir64:
            flags(pointer(slot), 1, stored=False)

        # phase_table or operations: the only relocated pointers in writable data.
        slots = sorted(slot for slot in dir64 if flags(slot, 8) & WRITE)
        require(len(slots) == table and slots[0] % 8 == 0
                and slots == list(range(slots[0], slots[0] + 8 * table, 8)),
                f'expected one table of {table} relocated pointers in writable data, '
                f'not {[hex(slot) for slot in slots]}')
        targets = [pointer(slot) for slot in slots]
        require(len(set(targets)) == table and all(map(is_code, targets)), 'table does not hold distinct functions')

        # TLS
        rva, size = directory('TLS')
        require(size == 40, f'TLS directory size is {size}')
        start, end, index = (pointer(rva + at) for at in (0, 8, 16))
        flags(start, end - start)
        template = pe.get_data(start, end - start)
        require(template.count(struct.pack('<3Q', *words)) == 1, 'TLS template lacks the initial words')
        index_flags = flags(index, 4, stored=False)
        require(index_flags & WRITE and not index_flags & DISCARDABLE, 'TLS index is not writable data')
        if has_callback:
            callbacks = pointer(rva + 24)
            require(is_code(pointer(callbacks)), 'TLS callback is not code')
            terminator = callbacks + 8
        else:
            terminator = rva + 24
        require(read('<Q', terminator) == (0,) and not dir64[terminator], 'unexpected TLS callback')

        # Unwind data
        rva, size = directory('EXCEPTION')
        require(rva % 4 == 0 and size % 12 == 0, 'malformed .pdata')
        last, handled = 0, {}
        for at in range(rva, rva + size, 12):
            begin, end, unwind = read('<3I', at)
            require(last <= begin < end and is_code(begin, end - begin),
                    f'invalid or unsorted .pdata function {begin:#x}-{end:#x}')
            last = end
            require(unwind and unwind % 4 == 0 and not flags(unwind, 4) & WRITE, f'invalid unwind RVA {unwind:#x}')
            head, _, codes, _ = read('<4B', unwind)
            kind = head >> 3
            require(head & 7 in (1, 2), f'unknown unwind version at RVA {unwind:#x}')
            if kind & (EHANDLER | UHANDLER) and not kind & CHAINED:
                handler, = read('<I', unwind + 4 + 2 * ((codes + 1) & ~1))
                require(is_code(handler), f'handler of function {begin:#x} is not code')
                handled[begin] = kind
        require(len(handled) >= handlers, f'{len(handled)} functions have handlers, expected at least {handlers}')
        if raiser:
            exports = {symbol.name: symbol.address for symbol in pe.DIRECTORY_ENTRY_EXPORT.symbols}
            require(handled.get(exports.get(raiser), 0) & UHANDLER, f'{raiser.decode()} has no unwind handler')

    print(f'{name}: {len(dir64)} DIR64, table at RVA {slots[0]:#x} ({table} slots), '
          f'TLS template {len(template)} bytes, {size // 12} unwind entries, {len(handled)} with handlers')


# Keep these in step with runtime.c and runtime_dll.c.
check(sys.argv[2], 0x140000000, 5, (0xA5A55A5AC3C33C3C, 0x0123456789ABCDEF, 0xFEDCBA9876543210),
      has_callback=True, handlers=2)  # pass_through and catch_exception
check(sys.argv[3], 0x180000000, 4, (0x1122334455667788, 0x99AABBCCDDEEFF01, 0x0F1E2D3C4B5A6978),
      has_callback=False, handlers=1, raiser=b'WpRaise')
PY
mv "$stage/workpool++.dll" "$stage/runtime.exe" "$out/"
