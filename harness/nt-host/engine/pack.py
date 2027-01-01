"""Pack one private ReactOS engine component from the repository root."""

from contextlib import chdir
import os
from pathlib import Path
import struct
import re
import pefile
import subprocess
import sys
from tempfile import TemporaryDirectory

import bootmedia
from closure import plan_closure
from native import SXS_COMMON_CONTROLS, SXS_PROBE, ntdll_path, pack_native, pack_sxs
from compose import (BASE, ENGINE_FILES, ENGINE_FILES_END, ENGINE_IMAGE_END, ENGINE_IMAGE_START, PAGE,
                     NLS_INPUTS, emit, link, layout)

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
# The inventory page holds two u32s, the modules, the session kind with win32k's
# entry points, and then volume.h's RBT_SXS_MEDIA, which is zero if absent.
MODULE = struct.Struct('<QII32s')
SESSION, SESSION_RECORD = 0x1fc, struct.Struct('<IQQQQQQQ')
SXS = SESSION + SESSION_RECORD.size
CLOCK = 0xe01000
POOL_GRANTS = (4 << 20, 4 << 20)
CLIENT_LIMIT = 0x1800000
FAST = 0x17ff000  # The isolated NTDLL's ring entry, in that window's last page.
FAST_QPC = 0x400  # NtQueryPerformanceCounter's own entry there, in a synchronous desktop split.
RING_ARGUMENTS = 5
LAUNCHES = 'launches'  # In WORK, only after a successful RBT_NT_DOMAIN_PROOF pack.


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


def map_fast(stage, pages):
    # A desktop split stores this code one page below FAST. Only an isolated
    # root maps it at FAST; bind_client puts the trusted trampoline there and
    # must run later, since it also fills in the ring service's number.
    desktop = os.getenv('RBT_NT_DESKTOP_SPLIT') == '1'
    slot = FAST - PAGE if desktop else FAST
    source = Path(__file__).resolve().with_name('probe_fast.S')
    obj, code = stage / 'probe_fast.o', stage / 'probe_fast.bin'
    flags = ['-DRBT_NT_DESKTOP_SPLIT=1'] if desktop else []
    if os.getenv('RBT_NT_ASYNC', '') not in ('', '0', '1'):
        raise ValueError(f'RBT_NT_ASYNC must be 0 or 1, not {os.environ["RBT_NT_ASYNC"]!r}')
    asynchronous = os.getenv('RBT_NT_ASYNC') == '1'
    if asynchronous:
        if not desktop:
            raise ValueError('RBT_NT_ASYNC=1 requires RBT_NT_DESKTOP_SPLIT=1')
        flags.append('-DRBT_NT_ASYNC=1')
    subprocess.run(['clang', '-target', 'x86_64-linux-gnu', *flags, '-c', source, '-o', obj], check=True)
    subprocess.run(['llvm-objcopy', '-O', 'binary', '-j', '.text', obj, code], check=True)
    data = code.read_bytes()
    if not 0 < len(data) <= PAGE or slot in pages or FAST in pages:
        raise ValueError('invalid NTDLL ring entry')
    if desktop:
        # +0:  cmp eax, placeholder; je +43; mov r10, rcx; syscall; ret
        # +32: mov r10, rcx; mov eax, 0x71000001; syscall; ret
        valid = (data[:13] == bytes.fromhex('3d ff ff ff 7f 74 24 49 89 ca 0f 05 c3')
                 and data[32:43] == bytes.fromhex('49 89 ca b8 01 00 00 71 0f 05 c3'))
        doorbell = bytes.fromhex('b8 00 00 00 71')
        release = bytes.fromhex('41 c7 82 00 01 00 00 00 00 00 00')
        if asynchronous:
            # +43:  jump to +7 unless rcx names eight bytes in one page of a
            #       client window: 2 MiB units 10..31, 52..95 and 129..509 from
            #       0x8000000000, and the 8 GiB from 0x8100000000
            # +127: mov r10, ring; lock bts dword [r10+256], 0; jc +7
            # Then no doorbell but one wait, mov edi, 1; mov esi, 1;
            # mov eax, 0x71000005; syscall, and one release, mov dword [r10+256], 0;
            # test eax, eax; jns +0x300; ret. Only these three syscalls exist.
            # +0x300: mov [r8], rcx; ret
            # +0x310: mov eax, 0xc0000005; ret
            tail = release + bytes.fromhex('85 c0 0f 89')
            end = data.find(tail) + len(tail) + 4
            valid = (valid
                     and data[43:153] == bytes.fromhex(
                         '41 89 cb 41 81 e3 ff 0f 00 00 41 81 fb f8 0f 00 00 77 c9'
                         '49 89 ca 49 c1 ea 15'
                         '4d 8d 9a f6 ff fb ff 49 83 fb 16 72 2d'
                         '4d 8d 9a cc ff fb ff 49 83 fb 2c 72 20'
                         '4d 8d 9a 7f ff fb ff 49 81 fb 7d 01 00 00 72 10'
                         '4d 8d 9a 00 f8 fb ff 49 81 fb 00 00 02 00 73 88'
                         '49 ba 00 00 00 0c 80 00 00 00'
                         'f0 41 0f ba aa 00 01 00 00 00 0f 82 6e ff ff ff')
                     and doorbell not in data
                     and data.count(b'\x0f\x05') == 3
                     and data.count(bytes.fromhex('bf 01 00 00 00 be 01 00 00 00 b8 05 00 00 71 0f 05')) == 1
                     and data.count(release) == data.count(tail) == 1
                     and data[end - 4:end + 1] == struct.pack('<i', 0x300 - end) + b'\xc3'
                     and data[0x300:0x304] == bytes.fromhex('49 89 08 c3')
                     and data[0x310:] == bytes.fromhex('b8 05 00 00 c0 c3'))
        else:
            # +43: mov r10, ring; lock bts dword [r10+256], 0; jc +7
            # Then one doorbell, mov eax, 0x71000000; syscall, and one release,
            # mov dword [r10+256], 0; ret.
            # +0x400 is checked whole: it holds no syscall, no ring access and
            # no store but the two below, and leaves only for +7 or +0x630.
            qpc = bytes.fromhex(
                # Unless rcx and rdx are distinct, aligned and in one page: +7
                '49 89 ca 49 31 d2 0f 84 fb fb ff ff'
                '49 81 fa ff 0f 00 00 0f 87 ee fb ff ff'
                '41 89 cb 41 09 d3 41 f6 c3 07 0f 85 de fb ff ff'
                # Unless in a client window, as for the asynchronous +43: +7
                '49 89 ca 49 c1 ea 15'
                '4d 8d 9a f6 ff fb ff 49 83 fb 16 72 31'
                '4d 8d 9a cc ff fb ff 49 83 fb 2c 72 24'
                '4d 8d 9a 7f ff fb ff 49 81 fb 7d 01 00 00 72 14'
                '4d 8d 9a 00 f8 fb ff 49 81 fb 00 00 02 00 0f 83 99 fb ff ff'
                # mov r11, ring+0x2000; r10 = [r11+64], nonzero; [r11+96] == 'QPC1'
                '49 bb 00 20 00 0c 80 00 00 00 4d 8b 53 40 4d 85 d2 0f 84 82 fb ff ff'
                '41 81 7b 60 51 50 43 31 0f 85 74 fb ff ff'
                # Save eax and rdx in r8d and r9; lfence; rdtsc; lfence
                '41 89 c0 49 89 d1 0f ae e8 0f 31 0f ae e8 48 c1 e2 20 48 09 d0'
                # Unless [r11+88] <= rax <= [r11+88] + 5000 * [r11+80]: +0x630
                '49 3b 43 58 0f 82 7e 01 00 00 49 69 53 50 88 13 00 00 49 03 53 58'
                '48 39 d0 0f 87 69 01 00 00'
                # rax -= [r11+72], not negative; r11 = [r11+80], 1..1000000; div r11
                '49 2b 43 48 0f 88 5f 01 00 00'
                '4d 8b 5b 50 49 8d 53 ff 48 81 fa 3f 42 0f 00 0f 87 4a 01 00 00 31 d2 49 f7 f3'
                # rax = max(rax, [r11+104]); recheck [r11+96] and r10; jmp +0x610
                '49 bb 00 20 00 0c 80 00 00 00 49 8b 53 68 48 39 d0 48 0f 4c c2'
                '41 81 7b 60 51 50 43 31 0f 85 22 01 00 00 4d 3b 53 40 0f 85 18 01 00 00'
                'e9 f3 00 00 00').ljust(0x610 - FAST_QPC, b'\xcc')
            # The executive knows these addresses.
            # +0x610: mov [rcx], rax; jmp +0x620
            # +0x620: mov qword [r9], 1000000; xor eax, eax; ret
            # +0x630: mov eax, r8d; mov rdx, r9; jmp +7
            qpc += bytes.fromhex('48 89 01 eb 0b').ljust(16, b'\xcc')
            qpc += bytes.fromhex('49 c7 01 40 42 0f 00 31 c0 c3').ljust(16, b'\xcc')
            qpc += bytes.fromhex('44 89 c0 4c 89 ca e9 cc f9 ff ff')
            valid = (valid
                     and data[43:65] == bytes.fromhex('49 ba 00 00 00 0c 80 00 00 00'
                                                      'f0 41 0f ba aa 00 01 00 00 00 72 c6')
                     and data.count(doorbell + b'\x0f\x05') == 1
                     and data.count(release + b'\xc3') == 1
                     and data[FAST_QPC:] == qpc)
        if not valid:
            raise ValueError('unexpected isolated NTDLL entry layout')
        data = bytearray(data)
    pages[slot] = (2, data.ljust(PAGE, b'\xcc'))


def bind_client(cache, symbols, record, pages, split=False):
    # Preserve the stock service numbers and Win64 ABI. Normally all calls
    # jump to the same in-component ReactOS entry, never an RBT service or
    # proxy. An isolated NTDLL has no executive in its address space: its
    # veneers enter the ring code, and nothing in it binds to the executive.
    # A desktop split shares one NTDLL between both kinds of root. Every veneer
    # enters FAST, where a trusted root has jumps to the executive and an
    # isolated root has map_fast's page instead. The returned entry is the one
    # the GUI veneers must use too. Without RBT_NT_ASYNC, the veneer of
    # NtQueryPerformanceCounter alone enters FAST + FAST_QPC, in either root.
    desktop = os.getenv('RBT_NT_DESKTOP_SPLIT') == '1'
    fast_counter = desktop and os.getenv('RBT_NT_ASYNC') != '1'
    if desktop and (not split or FAST in pages or pages.get(FAST - PAGE, (0,))[0] != 2):
        raise ValueError('a desktop split requires RBT_NT_SPLIT=1 and map_fast before bind_client')
    # An unsplit build never runs map_fast, which checks this otherwise.
    if not desktop and os.getenv('RBT_NT_ASYNC', '') not in ('', '0'):
        raise ValueError('RBT_NT_ASYNC=1 requires RBT_NT_DESKTOP_SPLIT=1')
    entry = code_symbol(symbols, 'KiSystemCallEntry64', record, pages)
    base = BASE + 0x1400000
    ntdll = ntdll_path(cache)
    with pefile.PE(str(ntdll), fast_load=True) as dll:
        dll.parse_data_directories(directories=[0, 1])
        if getattr(dll, 'DIRECTORY_ENTRY_IMPORT', None) or dll.OPTIONAL_HEADER.AddressOfEntryPoint:
            raise ValueError('unexpected NTDLL dependencies')
        limit = FAST - PAGE if desktop else FAST if split else CLIENT_LIMIT
        image = layout(dll, base, BASE + limit - base, pages)
        struct.pack_into('<Q', image, dll.OPTIONAL_HEADER.get_field_absolute_offset('ImageBase'), base)
        output = code_symbol(symbols, 'RbtDebugService', record, pages)
        bind_debug(pages, code_symbol(symbols, 'DebugService', record, pages), output)
        client_symbols = subprocess.check_output(['llvm-nm', '--defined-only', ntdll], text=True)
        client = {'base': base, 'preferred_base': dll.OPTIONAL_HEADER.ImageBase, 'size': len(image)}
        if desktop:
            trusted = bytearray(b'\xcc' * PAGE)
            jumps = [(0, entry), (32, output)] + ([(FAST_QPC, entry)] if fast_counter else [])
            for offset, destination in jumps:
                struct.pack_into('<Bi', trusted, offset, 0xe9, destination - (BASE + FAST + offset + 5))
            pages[FAST] = (2, trusted)
        if desktop or not split:
            bind_debug(pages, code_symbol(client_symbols, 'DebugService', client, pages),
                       BASE + FAST + 32 if desktop else output)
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
        services = re.findall(r'^\s*SVC_\((\w+),\s*(\d+)\)', table, re.MULTILINE)
        names = [name for name, _ in services]
        if sorted(entries.values()) != list(range(len(names))):
            raise ValueError('NTDLL and ntoskrnl service inventories differ')
        for export in dll.DIRECTORY_ENTRY_EXPORT.symbols:
            if export.name and re.fullmatch(rb'(Nt|Zw)[A-Z]\w*', export.name) and export.name not in (b'NtGetTickCount', b'NtOpenKeyEx'):
                index = entries.get(export.address)
                if index is None or names[index] != export.name.decode('ascii')[2:]:
                    raise ValueError(f'NTDLL service number mismatch: {export.name}')
        if desktop:
            # The only service which may use the ring, in either mode.
            service, = [i for i, item in enumerate(services) if item == ('QuerySystemTime', '1')]
            struct.pack_into('<I', pages[FAST - PAGE][1], 1, service)
        target = BASE + FAST if split else entry
        counter = None
        if fast_counter:
            counter, = [i for i, item in enumerate(services) if item == ('QueryPerformanceCounter', '2')]
        for rva, index in entries.items():
            # A ring request holds five arguments. Leave wider services as
            # stock syscalls instead of silently dropping their stack tail.
            # A desktop split's FAST page keeps the whole frame for any width.
            if split and not desktop and int(services[index][1]) > RING_ARGUMENTS:
                continue
            destination = target + FAST_QPC if index == counter else target
            struct.pack_into('<BiB', image, rva + 5, 0xe9, destination - (base + rva + 10), 0xcc)
    return target if desktop else entry


def boot_trampoline(kernel, record, pages, cache, split=False):
    symbols = subprocess.check_output(['llvm-nm', '--defined-only', kernel], text=True)
    target = code_symbol(symbols, 'RbtBoot', record, pages)
    for name, local in [('HalRequestSoftwareInterrupt', 'RbtRequestInterrupt'),
                        ('HalClearSoftwareInterrupt', 'RbtClearInterrupt'),
                        ('KeQueryPerformanceCounter', 'RbtQueryPerformanceCounter')]:
        slot, = [patch['iat_rva'] for patch in record['imports']
                 if patch['provider'] == 'hal.dll' and patch['symbol'] == name]
        offset = record['base'] - BASE + slot
        kind, data = pages[offset & -PAGE]
        if kind not in (1, 3) or offset & 7:
            raise ValueError(f'invalid kernel HAL import: {name}')
        struct.pack_into('<Q', data, offset % PAGE, code_symbol(symbols, local, record, pages))
    service_entry = bind_client(cache, symbols, record, pages, split)

    # Tail-jump so the bridge's Win64 arguments, return address and shadow space
    # reach the private kernel entry unchanged.
    jump = struct.pack('<Bi', 0xe9, target - (BASE + ENTRY + 5))
    pages[ENTRY] = (2, jump.ljust(PAGE, b'\0'))
    return code_symbol(symbols, 'RbtFault', record, pages), service_entry


def place_sxs(inventory, modules, descriptor=b''):
    """Check a filled inventory's layout, then store an RBT_SXS_MEDIA if there is one."""
    end = SXS + bootmedia.SXS_SIZE
    if 8 + modules * MODULE.size > SESSION or SXS % 8 or end > len(inventory) or len(inventory) != PAGE:
        raise ValueError(f'{modules} modules do not fit the inventory layout')
    if any(inventory[SXS:end]):
        raise ValueError('the reserved side-by-side bytes of the inventory are in use')
    if descriptor:
        if len(descriptor) != bootmedia.SXS_SIZE:
            raise ValueError(f'side-by-side descriptor of {len(descriptor)} bytes, not {bootmedia.SXS_SIZE}')
        inventory[SXS:end] = descriptor


def launch_inputs(cache, images, pages, stage, media, session, sxs=b''):
    inventory = bytearray(PAGE)
    struct.pack_into('<II', inventory, 0, len(images), 0)
    record = MODULE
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
    rl_resolve = code_symbol(symbols, 'RbtRootlessResolveGpu', images['win32k.sys'], pages)
    # Only a desktop split has the external input.c; otherwise grant no caller.
    rl_input = (code_symbol(symbols, 'RbtRootlessResolveInput', images['win32k.sys'], pages)
                if os.getenv('RBT_NT_DESKTOP_SPLIT') == '1' else 0)
    SESSION_RECORD.pack_into(inventory, SESSION, int(session), probe, rl_enable, rl_selftest, rl_composite,
                             rl_pack, rl_resolve, rl_input)  # rl_resolve is at 0x228, rl_input at 0x230.
    place_sxs(inventory, len(images), sxs)
    bootmedia.map_directory(media, pages)
    pages[INVENTORY] = (1, inventory)
    pages[CLOCK] = (3, bytes(PAGE))

    for offset, path, size in NLS_INPUTS[:3]:
        data = (cache / path).read_bytes()
        if len(data) != size:
            raise ValueError(f'{path}: unexpected NLS size ({len(data)}, expected {size})')
        for start in range(0, size, PAGE):
            if offset + start in pages:
                raise ValueError(f'{path}: overlaps the mapped page at RVA {offset + start:#x}')
            pages[offset + start] = (1, data[start:start + PAGE].ljust(PAGE, b'\0'))


def launch_units(media, pages):
    """Return the contents of LAUNCHES for a domain proof's volume directory.

    These are the two programs' image RVAs in 64 KiB units, as u16s in directory
    order. native.py writes that in source order, RBT_NT_PACKAGE's program first.
    Programs are found by placement and checked against their mapped boot files,
    never by name.
    """
    if len(media) < 8:
        raise ValueError('domain proof: malformed volume directory')
    count, reserved = struct.unpack_from('<II', media)
    if reserved or len(media) != 8 + 112 * count:
        raise ValueError('domain proof: malformed volume directory')
    programs = []
    for offset, size, rva, reserved, _ in struct.iter_unpack('<IIII96s', memoryview(media)[8:]):
        if rva < ENGINE_IMAGE_START:
            continue  # A system image, or zero for a file that is not an image.
        if (rva >= ENGINE_IMAGE_END or rva % 0x10000 or reserved or offset % PAGE
                or not ENGINE_FILES <= offset < ENGINE_FILES_END or not 0 < size <= ENGINE_FILES_END - offset):
            raise ValueError(f'domain proof: invalid external image record at RVA {rva:#x}')
        chunks = [pages.get(at, (0, b'')) for at in range(offset, offset + size, PAGE)]
        if any(kind != 1 or len(data) != PAGE for kind, data in chunks):
            raise ValueError(f'domain proof: the boot file for RVA {rva:#x} is not mapped read-only')
        try:
            with pefile.PE(data=b''.join(data for _, data in chunks)[:size], fast_load=True) as pe:
                program, opt = pe.is_exe(), pe.OPTIONAL_HEADER
                base, end, entry = opt.ImageBase, rva + opt.SizeOfImage, rva + opt.AddressOfEntryPoint
        except pefile.PEFormatError as error:
            raise ValueError(f'domain proof: the boot file for RVA {rva:#x} is not a PE: {error}') from None
        if (not program or base != BASE + rva or not rva < entry < end <= ENGINE_IMAGE_END
                or pages.get(entry & -PAGE, (0,))[0] != 2):
            raise ValueError(f'domain proof: RVA {rva:#x} does not hold its boot file as a mapped executable')
        programs.append((rva, end))
    if len(programs) != 2:
        raise ValueError(f'domain proof: need two external programs, not {len(programs)}')
    (first, first_end), (second, second_end) = programs
    if first < second_end and second < first_end:
        raise ValueError('domain proof: the external programs overlap')
    return struct.pack('<HH', first >> 16, second >> 16)


def pack(cache, out, work, profile):
    # build.sh checks these too, but this file can also be run directly.
    for name in ('RBT_NT_SPLIT', 'RBT_NT_DESKTOP_SPLIT', SXS_PROBE):
        if os.getenv(name, '') not in ('', '0', '1'):
            raise ValueError(f'{name} must be 0 or 1, not {os.environ[name]!r}')
    if os.getenv(SXS_COMMON_CONTROLS, '0') not in ('0', '1'):  # Not even empty.
        raise ValueError(f'{SXS_COMMON_CONTROLS} must be 0 or 1, not {os.environ[SXS_COMMON_CONTROLS]!r}')
    split = os.getenv('RBT_NT_SPLIT') == '1'
    desktop_split = os.getenv('RBT_NT_DESKTOP_SPLIT') == '1'
    # app.py rejects both together. One engine.pages holds one program, or two
    # with the test-only RBT_NT_DOMAIN_PROOF.
    external = bool(os.getenv('RBT_NT_APP') or os.getenv('RBT_NT_PACKAGE'))
    if desktop_split and not (split and profile == '--desktop'):
        raise ValueError('RBT_NT_DESKTOP_SPLIT=1 requires RBT_NT_SPLIT=1 and --desktop')
    if split and profile and not desktop_split:
        raise ValueError(f'RBT_NT_SPLIT=1 with {profile} requires --desktop and RBT_NT_DESKTOP_SPLIT=1')
    # An external program never runs unsplit, and a desktop split runs only that.
    if external and not desktop_split:
        raise ValueError('RBT_NT_APP and RBT_NT_PACKAGE require --desktop, RBT_NT_SPLIT=1 and '
                         'RBT_NT_DESKTOP_SPLIT=1')
    if desktop_split and not external:
        raise ValueError('RBT_NT_DESKTOP_SPLIT=1 requires RBT_NT_APP or RBT_NT_PACKAGE')
    proof = bool(os.getenv('RBT_NT_DOMAIN_PROOF'))
    if proof and not (desktop_split and os.getenv('RBT_NT_PACKAGE')):
        raise ValueError('RBT_NT_DOMAIN_PROOF requires RBT_NT_PACKAGE, --desktop, RBT_NT_SPLIT=1 and '
                         'RBT_NT_DESKTOP_SPLIT=1')
    # At most one setting may request the side-by-side provider.
    requests = [name for name in (SXS_PROBE, SXS_COMMON_CONTROLS) if os.getenv(name) == '1']
    if len(requests) > 1:
        raise ValueError(f'{SXS_PROBE}=1 and {SXS_COMMON_CONTROLS}=1 are mutually exclusive')
    sxs = requests[0] if requests else None
    capdlls = os.getenv('NT_CAPDLLS', '') not in ('', '0')
    # For tests only. native.py admits just the one probe package, checked byte for byte.
    if sxs == SXS_PROBE and (not desktop_split or not os.getenv('RBT_NT_PACKAGE') or proof or capdlls):
        raise ValueError('RBT_NT_SXS_PROBE=1 requires RBT_NT_PACKAGE, --desktop, RBT_NT_SPLIT=1 and '
                         'RBT_NT_DESKTOP_SPLIT=1, without RBT_NT_DOMAIN_PROOF or NT_CAPDLLS')
    # For any one program of RBT_NT_APP. Nothing about the program itself requests this.
    if sxs == SXS_COMMON_CONTROLS and (
            not desktop_split or not os.getenv('RBT_NT_APP') or os.getenv('RBT_NT_PACKAGE') or proof
            or capdlls or os.getenv('NT_PUZZLES', '') not in ('', '0')):
        raise ValueError('RBT_NT_SXS_COMMON_CONTROLS=1 requires RBT_NT_APP, --desktop, RBT_NT_SPLIT=1 and '
                         'RBT_NT_DESKTOP_SPLIT=1, without RBT_NT_PACKAGE, RBT_NT_DOMAIN_PROOF, '
                         'NT_CAPDLLS or NT_PUZZLES')
    # The desktop split runs the external program, not the probe.
    probe = Path(os.environ['RBT_NT_PROBE']).resolve(strict=True) if split and not desktop_split else None
    bridge = Path('user/components/bridge.S').resolve()
    work = work.resolve()
    work.mkdir(parents=True, exist_ok=True)
    # An earlier proof's file must not describe this build, even if it fails.
    (work / LAUNCHES).unlink(missing_ok=True)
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
        if split:
            map_fast(stage, pages)
        fault, entry = boot_trampoline(stage / KERNEL, images[KERNEL], pages, cache, split)
        session = 2 if profile == '--desktop' else 1 if profile == '--session' else 0
        gui = session or profile == '--gui'
        media = pack_native(cache, pages, csr=bool(profile), gui_entry=entry if gui else None,
                            session_image=out / 'base/system/smss/smss.exe' if session else None,
                            desktop_out=out if session == 2 else None, probe=probe, sxs=sxs)
        launch_inputs(cache, images, pages, stage, media, session,
                      pack_sxs(cache, media, pages) if sxs is not None else b'')
        launches = launch_units(media, pages) if proof else None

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
        if launches is not None:
            (stage / LAUNCHES).write_bytes(launches)
            os.replace(stage / LAUNCHES, work / LAUNCHES)


if __name__ == '__main__':
    if sys.argv[4:] not in ([], ['--csr'], ['--gui'], ['--session'], ['--desktop']) or len(sys.argv) < 4:
        raise SystemExit('usage: pack.py CACHE ENGINE_OUT WORK [--csr|--gui|--session|--desktop]')
    pack(*map(Path, sys.argv[1:4]), profile=sys.argv[4] if len(sys.argv) == 5 else None)
