"""Prepare and pack the hosted native autochk process before it is mapped."""

import argparse
import os
from pathlib import Path
import re
import struct
import subprocess

import pefile

from compose import BASE, DLL, NLS_INPUTS, PAGE, emit, layout


EXE = BASE + 0x1200000
NTDLL_PATH = 'out/dll/ntdll/ntdll.dll'
AUTOCHK_PATH = 'out/base/system/autochk/autochk.exe'
BRIDGE = 0x20000
SHARED_DATA = 0xe00000
PRIVATE_NAMES = SHARED_DATA + PAGE
NLS_NAMES = ('NLS_ANSI', 'NLS_OEM', 'NLS_CASE')
NLS = NLS_INPUTS[:len(NLS_NAMES)]
STARTUP_EXPORTS = ('RtlInitNlsTables', 'RtlResetRtlTranslations',
                   'RtlCreateHeap', 'RtlInitializeCriticalSection')
STARTUP_PRIVATE = ('RtlInitializeHeapManager', 'RtlpInitDeferredCriticalSection', 'LdrpLoaderLock')
SERVICE_NAME = re.compile(r'(?:Nt|Zw)[A-Z]\w*')
# Pinned ReactOS AMD64: mov eax, number; mov r10, rcx; syscall; ret.
SERVICE_CODE = re.compile(rb'\xb8....\x49\x89\xca\x0f\x05\xc3', re.DOTALL)


def defined_symbols(nm, path, kinds):
    output = subprocess.check_output([nm, '--defined-only', path], text=True)
    symbols = {}
    for line in output.splitlines():
        address, kind, name = line.split(maxsplit=2)
        if kind in kinds:
            symbols[name] = int(address, 16)
    return symbols


def open_dll(path):
    dll = pefile.PE(str(path), fast_load=True)
    dll.parse_data_directories(directories=[0, 1])
    if getattr(dll, 'DIRECTORY_ENTRY_IMPORT', None) or dll.OPTIONAL_HEADER.AddressOfEntryPoint:
        raise ValueError('NTDLL now requires loader initialization')
    return dll


def open_exe(path):
    exe = pefile.PE(str(path), fast_load=True)
    opt = exe.OPTIONAL_HEADER
    if opt.Subsystem != 1 or not opt.AddressOfEntryPoint or any(opt.DATA_DIRECTORY[i].Size for i in (9, 13)):
        raise ValueError('expected a native EXE without TLS or delay imports')
    return exe


def dll_symbols(cache, kinds='Tt'):
    return defined_symbols(cache / 'tools/usr/bin/x86_64-w64-mingw32-nm', cache / NTDLL_PATH, kinds)


def prepare(cache, work):
    with open_dll(cache / NTDLL_PATH) as dll, open_exe(cache / AUTOCHK_PATH) as exe:
        exported = {s.name.decode('ascii'): s.address for s in dll.DIRECTORY_ENTRY_EXPORT.symbols
                    if s.name and not s.forwarder}
        private = dll_symbols(cache, 'TtDdBb')
        macros = {'ENTRY': EXE + exe.OPTIONAL_HEADER.AddressOfEntryPoint, 'IMAGE': EXE, 'NTDLL': DLL}
        macros.update((name, DLL + exported[name]) for name in STARTUP_EXPORTS)
        macros.update((name, DLL + private[name] - dll.OPTIONAL_HEADER.ImageBase) for name in STARTUP_PRIVATE)
        macros.update((name, BASE + item[0]) for name, item in zip(NLS_NAMES, NLS))
    work.mkdir(parents=True, exist_ok=True)
    header = '#pragma once\n' + ''.join(f'#define USER_{name} {address:#x}ULL\n' for name, address in macros.items())
    (work / 'user_exports.h').write_text(header, encoding='ascii')


def read_component(work):
    data = memoryview((work / 'guest.pages').read_bytes())
    if len(data) < 2 * PAGE or len(data) % PAGE:
        raise ValueError('invalid component image size')
    magic, entry = struct.unpack_from('<4sI', data)
    count = len(data) // PAGE - 1
    tag_end = 8 + 2 * count
    if magic != b'RBP2' or tag_end > PAGE or any(data[tag_end:PAGE]):
        raise ValueError('invalid component RBP2 header')
    pages = {}
    previous = -1
    for index, (tag,) in enumerate(struct.iter_unpack('<H', data[8:tag_end]), 1):
        offset, kind = (tag & ~3) << 10, tag & 3
        if not previous < offset <= BRIDGE or kind == 0:
            raise ValueError('invalid component page tag')
        previous = offset
        pages[offset] = kind, data[index * PAGE:(index + 1) * PAGE]
    if not 0 <= entry < BRIDGE or pages.get(entry & -PAGE, (0,))[0] != 2:
        raise ValueError('invalid component entry')
    bridge = (work / 'bridge.bin').read_bytes()
    if pages.pop(BRIDGE, None) != (2, bridge.ljust(PAGE, b'\0')):
        raise ValueError('component bridge does not match bridge.bin')
    return pages, entry


def add_readonly(pages, offset, content):
    for start in range(0, len(content), PAGE):
        at = offset + start
        if at in pages:
            raise ValueError(f'overlapping read-only page at {BASE + at:#x}')
        pages[at] = 1, content[start:start + PAGE].ljust(PAGE, b'\0')


def launch_pages(cache, pages):
    # The RBT loader can alias this page at the native AMD64 KUSER address.
    shared = bytearray(PAGE)
    root = r'C:\ReactOS'.encode('utf-16le')
    shared[0x30:0x30 + len(root)] = root
    struct.pack_into('<II', shared, 0x26c, 5, 2)
    add_readonly(pages, SHARED_DATA, shared)
    for offset, path, size in NLS:
        content = (cache / path).read_bytes()
        if len(content) != size:
            raise ValueError(f'unexpected NLS input size: {path}')
        add_readonly(pages, offset, content)


def bind_imports(exe, image, dll, pages):
    exports = {key: export for export in dll.DIRECTORY_ENTRY_EXPORT.symbols
               for key in (export.name, export.ordinal) if key is not None}
    exe.parse_data_directories(directories=[1])
    for module in exe.DIRECTORY_ENTRY_IMPORT:
        if module.dll.lower() != b'ntdll.dll':
            raise ValueError(f'unmapped autochk import module: {module.dll!r}')
        for imp in module.imports:
            key = imp.name if imp.name is not None else imp.ordinal
            symbol = exports.get(key)
            if symbol is None or symbol.forwarder:
                raise ValueError(f'unresolved autochk import: {key!r}')
            target = DLL + symbol.address
            offset = imp.address - exe.OPTIONAL_HEADER.ImageBase
            page = EXE - BASE + (offset & -PAGE)
            if (pages.get((target - BASE) & -PAGE, (0,))[0] != 2 or
                    offset % 8 or pages.get(page, (0,))[0] not in (1, 3)):
                raise ValueError(f'invalid autochk import locations for {key!r}')
            struct.pack_into('<Q', image, offset, target)


def bind_services(dll, image, private, host, pages):
    # Include private assembler entries callable from inside ntdll as well as
    # exports. Check the original image before replacing any entry bytes.
    stubs = set()
    for section in dll.sections:
        start = section.VirtualAddress
        if section.Characteristics & 0x20000000 and pages.get(DLL - BASE + start, (0,))[0] == 2:
            stubs.update(m.start() for m in SERVICE_CODE.finditer(image, start, start + section.SizeOfRawData))
    services = {}
    image_base = dll.OPTIONAL_HEADER.ImageBase
    for name, address in private.items():
        if not SERVICE_NAME.fullmatch(name):
            continue
        rva = address - image_base
        if rva not in stubs:
            raise ValueError(f'unrecognized NTDLL service body: {name}')
        canonical = 'Nt' + name[2:]
        if services.setdefault(rva, canonical) != canonical:
            raise ValueError(f'inconsistent NTDLL service aliases: {name}')
    if not stubs or stubs != services.keys():
        raise ValueError('unidentified NTDLL service bodies')

    name_offsets = {}
    for symbol in dll.DIRECTORY_ENTRY_EXPORT.symbols:
        name = symbol.name.decode('ascii') if symbol.name else ''
        if not SERVICE_NAME.fullmatch(name):
            continue
        if name == 'NtGetTickCount' and symbol.address == private['RtlGetTickCount'] - image_base:
            continue  # Genuine Rtl function; not a syscall entry.
        if symbol.forwarder or services.get(symbol.address) != 'Nt' + name[2:]:
            raise ValueError(f'unrecognized NTDLL service export: {name}')
        if name.startswith('Nt'):
            name_offsets[name] = DLL - BASE + dll.get_rva_from_offset(symbol.name_offset)

    reject = host.pop('HostNtUnsupported')
    private_names = bytearray()
    bound = 0
    for rva, name in sorted(services.items()):
        source = DLL + rva
        target = host.pop('Host' + name, None)
        if target is None:
            offset = name_offsets.get(name)
            if offset is None:
                offset = PRIVATE_NAMES + len(private_names)
                private_names.extend(name.encode('ascii') + b'\0')
            # RCX is now the BASE-relative address of the canonical name.
            patch = struct.pack('<BI', 0xb9, offset)
            target = reject
        else:
            patch = b''
            bound += 1
        patch += struct.pack('<Bi', 0xe9, target - (source + len(patch) + 5))
        image[rva:rva + 11] = patch.ljust(11, b'\xcc')
    if host:
        raise ValueError(f'host bindings without NTDLL services: {", ".join(sorted(host))}')
    add_readonly(pages, PRIVATE_NAMES, private_names)
    print(f'NTDLL: {bound} direct services; {len(services) - bound} report unsupported')


def pack(cache, work):
    pages, entry = read_component(work)
    host = {name: address for name, address in defined_symbols('nm', work / 'guest.elf', 'Tt').items()
            if name.startswith('HostNt')}
    if 'HostNtUnsupported' not in host:
        raise ValueError('guest.elf needs the Win64 HostNtUnsupported(name_offset) handler')
    for name, address in host.items():
        offset = address - BASE
        if not 0 <= offset < BRIDGE or pages.get(offset & -PAGE, (0,))[0] != 2:
            raise ValueError(f'host binding is not in the component code: {name}')
    launch_pages(cache, pages)
    with open_dll(cache / NTDLL_PATH) as dll, open_exe(cache / AUTOCHK_PATH) as exe:
        # The COFF debug sections extend past EXE, but their discarded pages
        # must not be emitted; all live ntdll pages precede EXE.
        dll_image = layout(dll, DLL, 0x400000, pages)
        if max(pages) >= EXE - BASE:
            raise ValueError('NTDLL live pages extend into the EXE aperture')
        exe_image = layout(exe, EXE, BASE + 0x2000000 - EXE, pages)
        at = EXE - BASE + exe.OPTIONAL_HEADER.AddressOfEntryPoint
        if pages.get(at & -PAGE, (0,))[0] != 2:
            raise ValueError('autochk entry outside executable pages')
        bind_imports(exe, exe_image, dll, pages)
        bind_services(dll, dll_image, dll_symbols(cache), host, pages)
    # The common emitter owns the bridge page and takes bridge.bin from cwd.
    os.chdir(work)
    emit('native.pages', pages, entry)


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument('cache', type=Path)
    parser.add_argument('work', type=Path)
    parser.add_argument('action', choices=('prepare', 'pack'))
    args = parser.parse_args()
    (prepare if args.action == 'prepare' else pack)(args.cache, args.work)


if __name__ == '__main__':
    main()
