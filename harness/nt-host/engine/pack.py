"""Pack one private ReactOS engine component from the repository root."""

from contextlib import chdir
from pathlib import Path
import struct
import re
import pefile
import subprocess
import sys
from tempfile import TemporaryDirectory

from closure import plan_closure
from native import pack_native
from compose import BASE, PAGE, NLS_INPUTS, emit, link, layout

ARTIFACTS = (
    'ntoskrnl/ntoskrnl.exe',
    'hal/halx86/hal.dll',
    'drivers/base/bootvid/bootvid.dll',
    'win32ss/win32k.sys',
    'win32ss/drivers/font/ftfd/ftfd.dll',
    'win32ss/drivers/displays/framebuf/framebuf.dll',
    'win32ss/reactx/dxg/dxg.sys',
    'win32ss/reactx/dxgthk/dxgthk.sys',
)
MODULES = tuple(Path(artifact).name for artifact in ARTIFACTS)
KERNEL = MODULES[0]
ENTRY = 0x1000
INVENTORY = 0xe00000
CLOCK = 0xe01000
POOL_GRANTS = (4 << 20, 4 << 20)


def code_symbol(symbols, name, record, pages):
    matches = [int(fields[0], 16) for line in symbols.splitlines()
               if len(fields := line.split()) == 3 and fields[2] == name
               and fields[1] in ('T', 't')]
    if len(matches) != 1:
        raise ValueError(f'expected one {name} COFF code symbol in ntoskrnl.exe')
    rva = matches[0] - record['preferred_base']
    target = record['base'] + rva
    if not 0 < rva < record['size'] or pages.get((target - BASE) & -PAGE, (0,))[0] != 2:
        raise ValueError(f'{name} is not in mapped executable kernel code')
    return target


def bind_debug(pages, base, target):
    stub = bytes.fromhex('89 c8 48 89 d1 44 89 c2 4d 89 c8 4c 8b 4c 24 28 cd 2d cc c3')
    offset = base - BASE
    kind, data = pages[offset & -PAGE]
    index = offset % PAGE
    if kind != 2 or data[index:index + len(stub)] != stub:
        raise ValueError('unexpected AMD64 DebugService entry')
    struct.pack_into('<Bi', data, index, 0xe9, target - (base + 5))


def bind_client(cache, symbols, record, pages):
    # Preserve the stock service numbers and Win64 ABI. All calls jump to
    # the same in-component ReactOS entry, never an RBT service or proxy.
    entry = code_symbol(symbols, 'KiSystemCallEntry64', record, pages)
    base = BASE + 0x1400000
    with pefile.PE(str(cache / 'out/dll/ntdll/ntdll.dll'), fast_load=True) as dll:
        dll.parse_data_directories(directories=[0, 1])
        if getattr(dll, 'DIRECTORY_ENTRY_IMPORT', None) or dll.OPTIONAL_HEADER.AddressOfEntryPoint:
            raise ValueError('unexpected NTDLL dependencies')
        image = layout(dll, base, BASE + 0x1800000 - base, pages)
        struct.pack_into('<Q', image, dll.OPTIONAL_HEADER.get_field_absolute_offset('ImageBase'), base)
        output = code_symbol(symbols, 'RbtDebugService', record, pages)
        bind_debug(pages, code_symbol(symbols, 'DebugService', record, pages), output)
        client_symbols = subprocess.check_output(['llvm-nm', '--defined-only', cache / 'out/dll/ntdll/ntdll.dll'], text=True)
        client = {'base': base, 'preferred_base': dll.OPTIONAL_HEADER.ImageBase, 'size': len(image)}
        bind_debug(pages, code_symbol(client_symbols, 'DebugService', client, pages), output)
        # FS holds this instance's PCR. Restoring a legacy segment selector
        # on an AMD64 unwind would clear its MSR base before the next call.
        restore = code_symbol(client_symbols, 'RtlpRestoreContextInternal', client, pages) - base
        segments = bytes.fromhex('8e 59 3a 8e 41 3c 8e 61 3e')
        if image[restore + 0x6e:restore + 0x77] != segments:
            raise ValueError('unexpected AMD64 unwind segment restore')
        image[restore + 0x74:restore + 0x77] = b'\x0f\x1f\x00'
        body = re.compile(rb'\xb8(....)\x49\x89\xca\x0f\x05\xc3', re.DOTALL)
        entries = {}
        for section in dll.sections:
            start = section.VirtualAddress
            if pages.get(base - BASE + start, (0,))[0] == 2:
                for match in body.finditer(image, start, start + section.SizeOfRawData):
                    entries[match.start()] = int.from_bytes(match[1], 'little')
        table = (cache / 'src/ntoskrnl/include/sysfuncs.h').read_text()
        names = re.findall(r'^\s*SVC_\((\w+),\s*\d+\)', table, re.MULTILINE)
        if sorted(entries.values()) != list(range(len(names))):
            raise ValueError('NTDLL and ntoskrnl service inventories differ')
        for export in dll.DIRECTORY_ENTRY_EXPORT.symbols:
            if export.name and re.fullmatch(rb'(Nt|Zw)[A-Z]\w*', export.name) and export.name != b'NtGetTickCount':
                index = entries.get(export.address)
                if index is None or names[index] != export.name.decode('ascii')[2:]:
                    raise ValueError(f'NTDLL service number mismatch: {export.name}')
        for rva in entries:
            struct.pack_into('<BiB', image, rva + 5, 0xe9, entry - (base + rva + 10), 0xcc)
    return entry


def boot_trampoline(kernel, record, pages, cache):
    symbols = subprocess.check_output(['llvm-nm', '--defined-only', kernel], text=True)
    target = code_symbol(symbols, 'RbtBoot', record, pages)
    for name, local in [('HalRequestSoftwareInterrupt', 'RbtRequestInterrupt'),
                        ('HalClearSoftwareInterrupt', 'RbtClearInterrupt')]:
        slot, = [patch['iat_rva'] for patch in record['imports']
                 if patch['provider'] == 'hal.dll' and patch['symbol'] == name]
        offset = record['base'] - BASE + slot
        kind, data = pages[offset & -PAGE]
        if kind != 1 or offset & 7:
            raise ValueError(f'invalid kernel HAL import: {name}')
        struct.pack_into('<Q', data, offset % PAGE, code_symbol(symbols, local, record, pages))
    service_entry = bind_client(cache, symbols, record, pages)

    # Tail-jump so the bridge's Win64 arguments, return address and shadow space
    # reach the private kernel entry unchanged.
    jump = struct.pack('<Bi', 0xe9, target - (BASE + ENTRY + 5))
    pages[ENTRY] = (2, jump.ljust(PAGE, b'\0'))
    return code_symbol(symbols, 'RbtFault', record, pages), service_entry


def launch_inputs(cache, images, pages, stage, media, session):
    inventory = bytearray(PAGE)
    struct.pack_into('<II', inventory, 0, len(images), 0)
    record = struct.Struct('<QII32s')
    # Keep the kernel and HAL first, independent of placement order.
    for i, name in enumerate(MODULES):
        image = images[name]
        base, size, entry = image['base'], image['size'], image['entry_rva']
        record.pack_into(inventory, 8 + i * record.size, base, size, entry, name.encode('ascii'))
        print(f'{name}: {base:#014x}-{base + size:#014x} entry RVA {entry:#x}')
    symbols = subprocess.check_output(['llvm-nm', '--defined-only', stage / 'win32k.sys'], text=True)
    probe = code_symbol(symbols, 'RbtProbeDisplay', images['win32k.sys'], pages)
    rl_enable = code_symbol(symbols, 'RbtRootlessSetEnabled', images['win32k.sys'], pages)
    rl_selftest = code_symbol(symbols, 'RbtRootlessSelfTest', images['win32k.sys'], pages)
    rl_composite = code_symbol(symbols, 'RbtRootlessCompositeTo', images['win32k.sys'], pages)
    rl_pack = code_symbol(symbols, 'RbtRootlessPackFrame', images['win32k.sys'], pages)
    struct.pack_into('<IQQQQQ', inventory, 0x1fc, int(session), probe, rl_enable, rl_selftest, rl_composite, rl_pack)
    if len(media) > 8 + 64 * 112:
        raise ValueError('volume directory exceeds the file grant count')
    for offset in (0, PAGE):
        pages[INVENTORY + 2 * PAGE + offset] = (1, media[offset:offset + PAGE].ljust(PAGE, b'\0'))
    pages[INVENTORY] = (1, inventory)
    pages[CLOCK] = (3, bytes(PAGE))

    for offset, path, size in NLS_INPUTS[:3]:
        data = (cache / path).read_bytes()
        if len(data) != size:
            raise ValueError(f'{path}: unexpected NLS size ({len(data)}, expected {size})')
        for start in range(0, size, PAGE):
            pages[offset + start] = (1, data[start:start + PAGE].ljust(PAGE, b'\0'))


def pack(cache, out, work, profile):
    bridge = Path('user/components/bridge.S').resolve()
    work = work.resolve()
    work.mkdir(parents=True, exist_ok=True)
    with TemporaryDirectory(prefix='.pack-', dir=work) as directory:
        stage = Path(directory)
        # Strip DWARF without changing the build tree or dropping INIT and COFF symbols.
        for artifact, name in zip(ARTIFACTS, MODULES):
            subprocess.run(['llvm-objcopy', '--strip-debug', out / artifact, stage / name], check=True)
        plan = plan_closure(stage, MODULES, MODULES, base=BASE + 0xf00000,
                            limit=BASE + 0x2000000, bind_delay=True)
        pages = {}
        link(stage, plan, pages, keep_init=True, bind_delay=True)
        images = plan['images']
        fault, entry = boot_trampoline(stage / KERNEL, images[KERNEL], pages, cache)
        session = 2 if profile == '--desktop' else 1 if profile == '--session' else 0
        gui = session or profile == '--gui'
        media = pack_native(cache, pages, csr=bool(profile), gui_entry=entry if gui else None,
                            session_image=out / 'base/system/smss/smss.exe' if session else None,
                            desktop_out=out if session == 2 else None)
        launch_inputs(cache, images, pages, stage, media, session)

        obj = stage / 'bridge.o'
        adapter = stage / 'bridge.S'
        adapter.write_text(bridge.read_text() + f"""
.org 128, 0xcc
    sub $40, %rsp
    mov %rdi, %rcx
    mov %esi, %edx
    movabs ${fault:#x}, %rax
    call *%rax
    mov %eax, %edi
    mov $0x6e, %eax
    syscall
    ud2
.org 4096
""")
        subprocess.run(['clang', '-target', 'x86_64-linux-gnu', '-DWIN64', '-c', adapter,
                        '-o', obj], check=True)
        subprocess.run(['llvm-objcopy', '-O', 'binary', '-j', '.text', obj, work / 'bridge.bin'],
                       check=True)
        # The composer takes bridge.bin from its current directory.
        with chdir(work):
            emit(work / 'engine.pages', pages, ENTRY, grants=POOL_GRANTS, engine=True)


if __name__ == '__main__':
    if sys.argv[4:] not in ([], ['--csr'], ['--gui'], ['--session'], ['--desktop']) or len(sys.argv) < 4:
        raise SystemExit('usage: pack.py CACHE ENGINE_OUT WORK [--csr|--gui|--session|--desktop]')
    pack(*map(Path, sys.argv[1:4]), profile=sys.argv[4] if len(sys.argv) == 5 else None)
