"""Pack the upstream native child against this executive's mapped NTDLL."""

from bisect import bisect_right
import hashlib
import os
from pathlib import Path
from shutil import copyfile
import stat
import struct
import subprocess
from tempfile import TemporaryDirectory

import pefile

import bootmedia
from closure import IMAGE_ALIGNMENT, bind_iat, plan_closure
from compose import (BASE, ENGINE_FILES, ENGINE_FILES_END, ENGINE_IMAGE_END, ENGINE_IMAGE_START,
                     FIXED_EXE_BASE, FIXED_EXE_LIMIT, NLS_INPUTS, PAGE, layout, page_offset)

AUTOCHK = 'base/system/autochk/autochk.exe'
CSRSS = 'subsystems/csr/csrss/csrss.exe'
CSRSRV = 'subsystems/csr/csrsrv/csrsrv.dll'
BASESRV = 'subsystems/win/basesrv/basesrv.dll'
NTDLL = 'dll/ntdll/ntdll.dll'
KBDUS = 'kbdus.dll'
KBDUS_ARTIFACT = f'dll/keyboard/{KBDUS}'
AUTOCHK_BASE = BASE + 0x1800000
CSRSS_BASE = AUTOCHK_BASE
SMSS_BASE = AUTOCHK_BASE
SESSION_CSRSS_BASE = BASE + 0x1900000
CSRSRV_BASE = BASE + 0x1a00000
BASESRV_BASE = BASE + 0x1b00000
NTDLL_BASE = BASE + 0x1400000
IMAGE_LIMIT = BASE + 0x2000000
GUI_DLL_BASE = BASE + 0x1c00000
GUI_IMAGE_LIMIT = BASE + 0x4000000
KBDUS_BASE_MIN = BASE + 0x2400000 + IMAGE_ALIGNMENT
# Ordinary external PEs live beyond the raw file aperture. The planner picks
# their bases; nothing external may land between the system images. Only this
# window bounds an image's size; its raw file must still fit the file aperture.
EXTERNAL_BASE = BASE + ENGINE_IMAGE_START
EXTERNAL_LIMIT = BASE + ENGINE_IMAGE_END
MEDIA_FILE_MAX = bootmedia.FILE_MAX  # volume.h's RBT_FILE_MAX.
MEDIA_NAME_MAX = bootmedia.NAME_MAX

# CSRSRV and BASESRV keep their native-profile placements. WINSRV is the
# next ServerDLL, followed on the boot device by its eager dependencies.
GUI_ARTIFACTS = (
    CSRSRV,
    BASESRV,
    'win32ss/user/winsrv/winsrv.dll',
    'dll/win32/advapi32/advapi32.dll',
    'dll/win32/advapi32_vista/advapi32_vista.dll',
    'win32ss/gdi/gdi32/gdi32.dll',
    'dll/win32/kernel32/kernel32.dll',
    'dll/win32/kernel32/kernel32_vista/kernel32_vista.dll',
    'dll/win32/msvcrt/msvcrt.dll',
    'dll/ntdll/nt_0600/ntdll_vista.dll',
    'dll/win32/rpcrt4/rpcrt4.dll',
    'win32ss/user/user32/user32.dll',
    'dll/win32/ws2_32/ws2_32.dll',
)


def client_out(cache: Path, unsplit: Path | None = None) -> Path:
    """Return the tree that supplies the stock client images.

    These are NTDLL, CSRSS, GUI_ARTIFACTS, KBDUS and DESKTOP_EXTRAS except CAP_DLL.

    Without a desktop split this is unsplit, by default CACHE/out. A file
    missing from the chosen tree is an error, never a fallback.
    """
    if os.getenv('RBT_NT_DESKTOP_SPLIT') == '1':
        # build.sh builds this tree without the engine's GS-to-FS override.
        return Path(os.getenv('RBT_ENGINE_CACHE') or cache / 'engine-amd64') / 'client-amd64'
    return unsplit or cache / 'out'


def ntdll_path(cache: Path) -> Path:
    """Return the NTDLL to map and stage."""
    return client_out(cache) / NTDLL


def _page_kind(pages, address):
    return pages.get(page_offset(address) & -PAGE, (0,))[0]


def _native_headers(pe, name, dll, subsystem):
    opt = pe.OPTIONAL_HEADER
    if (not (pe.is_dll() if dll else pe.is_exe())
            or opt.Subsystem != pefile.SUBSYSTEM_TYPE[subsystem]
            or not pe.sections or len(pe.sections) != pe.FILE_HEADER.NumberOfSections
            or pe.sections[-1].get_file_offset() + pe.sections[-1].sizeof() > opt.SizeOfHeaders):
        raise ValueError(f'{name}: invalid native PE headers')
    return opt


def _layout_native(pe, name, record, pages, providers=None, *, dll=False, bind=False,
                   subsystem='IMAGE_SUBSYSTEM_NATIVE', importless=False):
    if providers is not None and ({patch['provider'] for patch in record['imports']} != providers
                                  or record['delay_imports'] or record['tls_rva']):
        raise ValueError(f'{name}: unexpected native imports or TLS')

    opt = _native_headers(pe, name, dll, subsystem)
    entry = opt.AddressOfEntryPoint
    code = pe.get_section_by_rva(entry)
    # A DLL may export functions without a DllMain (e.g. Shcore).
    if (entry or not dll) and (code is None or not 0 <= entry - code.VirtualAddress < code.SizeOfRawData):
        raise ValueError(f'{name}: entry is not backed by section data')

    base = record['base']
    try:
        image = layout(pe, base, record['size'], pages)
    except ValueError as error:
        raise ValueError(f'{name}: {error}') from error
    if entry and _page_kind(pages, base + entry) != 2:
        raise ValueError(f'{name}: entry is not mapped executable code')
    if importless:
        if not dll or record['imports']:
            raise ValueError(f'{name}: expected an importless DLL')
        struct.pack_into('<Q', image, opt.get_field_absolute_offset('ImageBase'), base)
        return image

    iat = opt.DATA_DIRECTORY[pefile.DIRECTORY_ENTRY['IMAGE_DIRECTORY_ENTRY_IAT']]
    rva, size = iat.VirtualAddress, iat.Size
    end = rva + size
    data = pe.get_section_by_rva(rva)
    # LLD can leave the 8-byte slots from GNU import records only DWORD-aligned.
    # The planner has already rejected slots that partially overlap.
    if (not rva or not size or rva % 4 or size % 8 or end > len(image)
            or data is None or end > data.VirtualAddress + data.SizeOfRawData):
        raise ValueError(f'{name}: invalid file-backed IAT at RVA {rva:#x}, size {size:#x}')
    # LdrpSnapIAT temporarily makes the whole extent RW, not just the slots.
    for page in range(rva & -PAGE, end, PAGE):
        kind = _page_kind(pages, base + page)
        if kind not in (1, 3):
            raise ValueError(f'{name}: IAT page {base + page:#x} is not read-only/rw data (kind {kind})')

    for patch in record['imports']:
        provider, symbol = patch['provider'], patch['symbol']
        target = patch['target']
        if providers is not None and (target['module'] != provider
                                      or _page_kind(pages, target['va']) != 2):
            raise ValueError(f'{name}: import is not mapped {provider} code: {symbol}')
        if not rva <= patch['iat_rva'] <= end - 8:
            raise ValueError(f'{name}: import slot is not in the read-only IAT: {symbol}')

    if bind:
        bind_iat(image, record)
    else:
        # Check the whole mapped IAT still holds the on-disk bytes, and that
        # those are lookup thunks for stock NTDLL to resolve and protect.
        if memoryview(image)[rva:end] != pe.get_data(rva, size):
            raise ValueError(f'{name}: relocated bytes differ from the on-disk IAT')
        pe.parse_data_directories(directories=[pefile.DIRECTORY_ENTRY['IMAGE_DIRECTORY_ENTRY_IMPORT']])
        for desc in pe.DIRECTORY_ENTRY_IMPORT:
            for symbol in desc.imports:
                slot = symbol.address - opt.ImageBase
                initial, = struct.unpack_from('<Q', image, slot)
                if initial != symbol.struct_table.AddressOfData:
                    raise ValueError(f'{name}: IAT slot at RVA {slot:#x} is not an unsnapped thunk')

    # layout applied the DIR64 fixups. Advertise the mapped base in the PE
    # header so MM derives the actual entry and Ldr does not relocate again.
    struct.pack_into('<Q', image, opt.get_field_absolute_offset('ImageBase'), base)
    return image


def _layout_keyboard(pe, record, pages, file_size):
    opt = _native_headers(pe, KBDUS, True, 'IMAGE_SUBSYSTEM_NATIVE')
    iat = opt.DATA_DIRECTORY[pefile.DIRECTORY_ENTRY['IMAGE_DIRECTORY_ENTRY_IAT']]
    if (opt.AddressOfEntryPoint or record['imports'] or record['delay_imports']
            or record['tls_rva'] or iat.VirtualAddress or iat.Size):
        raise ValueError(f'{KBDUS}: expected an entryless, importless layout DLL')
    if max(file_size, opt.SizeOfImage) > 1 << 20 or not record['dir64_count']:
        raise ValueError(f'{KBDUS}: invalid keyboard image size or missing DIR64 relocations')

    pe.parse_data_directories(directories=[pefile.DIRECTORY_ENTRY['IMAGE_DIRECTORY_ENTRY_EXPORT']])
    exports = getattr(pe, 'DIRECTORY_ENTRY_EXPORT', None)
    descriptor = next((symbol for symbol in exports.symbols if symbol.ordinal == 1), None) if exports else None
    if descriptor is None or descriptor.forwarder or descriptor.name != b'KbdLayerDescriptor':
        raise ValueError(f'{KBDUS}: missing KbdLayerDescriptor at ordinal 1')
    data = pe.get_section_by_rva(descriptor.address)
    if (data is None or data.Name != b'.data\0\0\0'
            or not 0 <= descriptor.address - data.VirtualAddress
            < min(data.Misc_VirtualSize or data.SizeOfRawData, data.SizeOfRawData)):
        raise ValueError(f'{KBDUS}: descriptor is not backed by the merged .data section')

    # Win32k reads the original file and its preferred-base pointers. Only
    # the rebased client projection makes the merged code/tables section RX.
    data.Characteristics = (data.Characteristics | 0x60000000) & ~0x80000000
    base = record['base']
    image = layout(pe, base, record['size'], pages)
    if _page_kind(pages, base + descriptor.address) != 2:
        raise ValueError(f'{KBDUS}: descriptor is not mapped executable code')
    struct.pack_into('<I', image, data.get_field_absolute_offset('Characteristics'), data.Characteristics)
    struct.pack_into('<Q', image, opt.get_field_absolute_offset('ImageBase'), base)


def _pack_raw_file(pages, name, raw, offset, image_rva):
    """Map read-only boot device bytes and return the RBT_FILE and next offset."""
    if not 0 < len(raw) <= ENGINE_FILES_END - offset:
        raise ValueError(f'{name}: raw file does not fit the private boot device aperture')
    end = (offset + len(raw) + PAGE - 1) & -PAGE
    if any(at in pages for at in range(offset, end, PAGE)):
        raise ValueError(f'{name}: raw file overlaps mapped pages')
    view = memoryview(raw)
    for at in range(offset, end, PAGE):
        start = at - offset
        data = view[start:start + PAGE] if start + PAGE <= len(raw) else raw[start:].ljust(PAGE, b'\0')
        pages[at] = (1, data)
    return struct.pack('<IIII96s', offset, len(raw), image_rva, 0, name.encode('utf-16le')), end


def _directory(pe, kind):
    entry = pe.OPTIONAL_HEADER.DATA_DIRECTORY[pefile.DIRECTORY_ENTRY[f'IMAGE_DIRECTORY_ENTRY_{kind}']]
    return entry.VirtualAddress, entry.Size


def _idata_conflict(pe, section):
    """Say why a writable .idata holds more than import tables, or return None."""
    start, size = section.VirtualAddress, section.SizeOfRawData
    end = start + max(size, section.Misc_VirtualSize)
    if section.Characteristics & 0x20000000:
        return 'it is executable'
    if section.Misc_VirtualSize > size:
        return 'it has zero-filled storage'
    rva, length = _directory(pe, 'IAT')
    if rva < start or rva + length > start + size:
        return 'the IAT leaves the section'

    kinds = pefile.DIRECTORY_ENTRY
    allowed = {kinds['IMAGE_DIRECTORY_ENTRY_IMPORT'], kinds['IMAGE_DIRECTORY_ENTRY_IAT'],
               kinds['IMAGE_DIRECTORY_ENTRY_SECURITY']}  # The last is a file offset.
    for index, entry in enumerate(pe.OPTIONAL_HEADER.DATA_DIRECTORY):
        if (index not in allowed and entry.Size and entry.VirtualAddress < end
                and start < entry.VirtualAddress + entry.Size):
            return f'it also holds data directory {index}'

    pe.parse_data_directories(directories=[
        kinds[f'IMAGE_DIRECTORY_ENTRY_{kind}'] for kind in ('EXPORT', 'IMPORT', 'BASERELOC', 'DELAY_IMPORT')])
    for block in getattr(pe, 'DIRECTORY_ENTRY_BASERELOC', ()):
        if any(reloc.type and start - 8 < reloc.rva < end for reloc in block.entries):
            return 'it holds relocated pointers'
    exports = getattr(pe, 'DIRECTORY_ENTRY_EXPORT', None)
    if exports and any(start <= symbol.address < end for symbol in exports.symbols):
        return 'it holds exported data'
    for desc in getattr(pe, 'DIRECTORY_ENTRY_DELAY_IMPORT', ()):
        if start <= desc.struct.pIAT < end:
            return 'it holds a delay-load IAT'

    # Clear every known import record. Anything left belongs to someone else.
    data = bytearray(section.get_data())

    def clear(rva, length):
        first, last = max(rva - start, 0), min(rva - start + length, len(data))
        if first < last:
            data[first:last] = bytes(last - first)

    descriptors, _ = _directory(pe, 'IMPORT')
    for i, desc in enumerate(getattr(pe, 'DIRECTORY_ENTRY_IMPORT', ())):
        clear(descriptors + 20 * i, 20)
        clear(desc.struct.Name, len(desc.dll) + 1)
        for table in (desc.struct.FirstThunk, desc.struct.OriginalFirstThunk):
            if table:
                clear(table, 8 * len(desc.imports))
        for symbol in desc.imports:
            if not symbol.import_by_ordinal:
                clear(symbol.struct_table.AddressOfData, 2 + len(symbol.name) + 1)
    return 'it holds data outside the import tables' if any(data) else None


def _seal_idata(name, raw):
    """Make a staged MinGW .idata read-only, as LdrpSnapIAT's window expects."""
    with pefile.PE(data=bytes(raw), fast_load=True) as pe:
        rva, size = _directory(pe, 'IAT')
        section = pe.get_section_by_rva(rva) if size else None
        if section is None or not section.Characteristics & 0x80000000:
            return False
        label = section.Name.rstrip(b'\0').decode('ascii', 'replace')
        reason = ('it is not a dedicated .idata section' if label != '.idata'
                  else _idata_conflict(pe, section))
        if reason:
            raise ValueError(f'{name}: cannot seal the IAT in writable section {label!r}: {reason}; '
                             'relink with a read-only IAT')
        struct.pack_into('<I', raw, section.get_field_absolute_offset('Characteristics'),
                         section.Characteristics & ~0x80000000)
        struct.pack_into('<I', raw, pe.OPTIONAL_HEADER.get_field_absolute_offset('CheckSum'), 0)
    return True


def _tls_tail_conflict(pe, start, end, index, callbacks, zero_fill):
    """Say why the template cannot grow over its zero fill, or return None. Takes RVAs."""
    section = next((s for s in pe.sections if s.VirtualAddress <= start <= end
                    and start < s.VirtualAddress + max(s.Misc_VirtualSize, s.SizeOfRawData) >= end), None)
    if section is None:
        return 'the template is not inside one section'
    if section.Characteristics & 0x62000040 != 0x40000040:
        return 'its section is not plain initialized data'
    base, last = section.VirtualAddress, end + zero_fill
    limit = base + ((max(section.Misc_VirtualSize, section.SizeOfRawData) + PAGE - 1) & -PAGE)
    if last > limit:
        return f'only {limit - end:#x} mapped bytes follow the template'
    # Past the virtual size there is only padding. Before it, only a dedicated
    # .tls section says that the zeros belong to the template.
    if (section.Name.rstrip(b'\0') != b'.tls'
            and end < base + (section.Misc_VirtualSize or section.SizeOfRawData)):
        return 'other section data follows the template'
    data = section.get_data()
    if any(data[end - base:last - base]):
        return 'nonzero bytes follow the template'

    if index < last and end < index + 4:
        return 'it holds the TLS index'
    if base <= callbacks < last:
        at = callbacks - base
        while any(data[at:at + 8]):
            at += 8
        if end < base + at + 8:
            return 'it holds the TLS callback array'
    kinds = pefile.DIRECTORY_ENTRY
    for i, entry in enumerate(pe.OPTIONAL_HEADER.DATA_DIRECTORY):
        if (i != kinds['IMAGE_DIRECTORY_ENTRY_SECURITY'] and entry.Size  # A file offset.
                and entry.VirtualAddress < last and end < entry.VirtualAddress + entry.Size):
            return f'it holds data directory {i}'
    pe.parse_data_directories(directories=[
        kinds['IMAGE_DIRECTORY_ENTRY_EXPORT'], kinds['IMAGE_DIRECTORY_ENTRY_BASERELOC']])
    for block in getattr(pe, 'DIRECTORY_ENTRY_BASERELOC', ()):
        if any(reloc.type and end - 8 < reloc.rva < last for reloc in block.entries):
            return 'it holds relocated pointers'
    exports = getattr(pe, 'DIRECTORY_ENTRY_EXPORT', None)
    if exports and any(end <= symbol.address < last for symbol in exports.symbols):
        return 'it holds exported data'
    return None


def _fold_tls_zero_fill(name, raw):
    """Grow a staged TLS template over its zero fill and return the bytes added.

    Stock LdrpAllocateTls allocates and copies only the template, ignoring
    SizeOfZeroFill, and aligns each block to no more than 16 bytes.
    """
    with pefile.PE(data=bytes(raw), fast_load=True) as pe:
        opt = pe.OPTIONAL_HEADER
        rva, size = _directory(pe, 'TLS')
        if not rva or opt.Magic != 0x20b:  # The planner rejects other formats.
            return 0
        holder = next((s for s in pe.sections if s.VirtualAddress <= rva
                       and rva + 40 <= s.VirtualAddress + s.SizeOfRawData), None)
        at = holder.PointerToRawData + rva - holder.VirtualAddress if holder else len(raw)
        if size < 40 or at + 40 > len(raw) or holder.PointerToRawData % 512:
            raise ValueError(f'{name}: TLS directory at RVA {rva:#x}, size {size:#x} is not file-backed')
        start, end, index, callbacks, zero_fill, flags = struct.unpack_from('<4Q2I', raw, at)
        align = flags >> 20 & 15  # IMAGE_SCN_ALIGN_*: log2 + 1, or 0 if unspecified.
        if align > 7:
            raise ValueError(f'{name}: unsupported TLS alignment {1 << align - 1:#x}; '
                             'the loader supports up to 64 bytes')
        if not zero_fill:
            return 0
        reason = _tls_tail_conflict(pe, *(va - opt.ImageBase for va in (start, end, index, callbacks)),
                                    zero_fill)
        if reason:
            raise ValueError(f'{name}: cannot fold {zero_fill:#x} bytes of TLS zero fill into the template: '
                             f'{reason}; relink with the zeros in the TLS template')
        struct.pack_into('<Q', raw, at + 8, end + zero_fill)
        struct.pack_into('<I', raw, at + 32, 0)
        struct.pack_into('<I', raw, opt.get_field_absolute_offset('CheckSum'), 0)
    return zero_fill


def _taken_names(images, reserved=()):
    """Return the casefolded boot volume names that external files may not use."""
    from app import LAUNCH_FILE

    return {*(name.casefold() for name in images), 'smss.exe', 'autochk.exe', LAUNCH_FILE, *reserved,
            *(font.casefold() for font in FONTS),
            *(Path(path).name.casefold() for _, path, _ in NLS_INPUTS)}


def _check_data(sources, images):
    """Require data file names the volume accepts and no other file uses."""
    taken = _taken_names(images)
    for source in sources:
        name = source.name
        if name.casefold() in taken:
            raise ValueError(f'{source}: {name} collides with another boot volume file')
        if not name.isascii() or len(name) > MEDIA_NAME_MAX or name.endswith(('.', ' ')):
            raise ValueError(f'{source}: name must be ASCII, at most {MEDIA_NAME_MAX} characters, '
                             'and not end in a dot or space')
        taken.add(name.casefold())


def _read_data(source, room):
    """Read a regular file of at most room bytes, checking its size first."""
    # The file may have changed since app.py checked it. Never block on a FIFO.
    with open(os.open(source, os.O_RDONLY | os.O_CLOEXEC | os.O_NONBLOCK), 'rb') as file:
        info = os.fstat(file.fileno())
        if not stat.S_ISREG(info.st_mode):
            raise ValueError(f'{source}: not a regular file')
        if not 0 < info.st_size <= room:
            raise ValueError(f'{source}: {info.st_size} bytes; need 1 to {room}, '
                             'the space left in the boot device aperture')
        raw = file.read(info.st_size + 1)
    if len(raw) != info.st_size:
        raise ValueError(f'{source}: size changed while reading')
    return raw


def _user_subsystem(name, pe):
    """Return an external image's subsystem name. Only GUI and CUI are user mode."""
    subsystem = pefile.SUBSYSTEM_TYPE.get(pe.OPTIONAL_HEADER.Subsystem)
    if subsystem not in ('IMAGE_SUBSYSTEM_WINDOWS_GUI', 'IMAGE_SUBSYSTEM_WINDOWS_CUI'):
        raise ValueError(f'{name}: expected a GUI or CUI image, not {subsystem}')
    return subsystem


def _check_noninteractive(name, raw):
    """Require a console program, the only kind a noninteractive launch is for."""
    with pefile.PE(data=bytes(raw), fast_load=True) as pe:
        subsystem = _user_subsystem(name, pe)
    if subsystem != 'IMAGE_SUBSYSTEM_WINDOWS_CUI':
        raise ValueError(f'{name}: a noninteractive launch requires a CUI program, not {subsystem}')


def _check_user_dll(name, raw):
    """Require an AMD64 user-mode DLL, whatever the file is called."""
    with pefile.PE(data=bytes(raw), fast_load=True) as pe:
        if pe.FILE_HEADER.Machine != 0x8664 or pe.OPTIONAL_HEADER.Magic != 0x20b:
            raise ValueError(f'{name}: expected AMD64 PE32+')
        if not pe.is_dll():
            raise ValueError(f'{name}: expected a DLL, but IMAGE_FILE_DLL is clear')
        _user_subsystem(name, pe)


def _stage_external(sources, stage, system, reserved=(), trusted=None):
    """Stage private copies of external PEs in order and return their names.

    With trusted, every source must hold exactly those bytes.
    """
    from app import SPOOLER_DLL

    taken = _taken_names(system, reserved)
    names = []
    for source in sources:
        name = source.name.casefold()
        if name in taken:
            raise ValueError(f'{source}: {name} collides with another boot volume file')
        if not name.isascii() or len(name) > MEDIA_NAME_MAX or name.endswith(('.', ' ')):
            raise ValueError(f'{source}: name must be ASCII, at most {MEDIA_NAME_MAX} characters, '
                             'and not end in a dot or space')
        if name.endswith(('.drv', '.sys')) and name != SPOOLER_DLL:
            raise ValueError(f'{source}: driver file type; only {SPOOLER_DLL} is allowed')
        taken.add(name)
        raw = bytearray(source.read_bytes())
        if trusted is not None and raw != trusted:
            raise ValueError(f'{source}: differs from the trusted build of {SXS_EXE}')
        if name == SPOOLER_DLL:
            _check_user_dll(name, raw)
        if _seal_idata(name, raw):
            print(f'external {name}: sealed writable .idata in the staged copy')
        folded = _fold_tls_zero_fill(name, raw)
        if folded:
            print(f'external {name}: folded {folded:#x} bytes of TLS zero fill in the staged copy')
        (stage / name).write_bytes(raw)
        names.append(name)
    return tuple(names)


def _system_gaps(stage, placements):
    """Return the holes around placed system images, up to the external window."""
    gaps = []
    cursor = NTDLL_BASE
    for name, base in sorted(placements.items(), key=lambda item: item[1]):
        with pefile.PE(str(stage / name), fast_load=True) as pe:
            end = (base + pe.OPTIONAL_HEADER.SizeOfImage + PAGE - 1) & -PAGE
        if cursor < base:
            gaps.append((cursor, base))
        cursor = max(cursor, end)
    if cursor < EXTERNAL_BASE:
        gaps.append((cursor, EXTERNAL_BASE))
    return gaps


def _rebase_file(pe, name, raw, base):
    """Return the PE file as if linked at base. Every fixup must be file-backed."""
    opt = pe.OPTIONAL_HEADER
    delta = base - opt.ImageBase
    if not delta:
        return raw
    sections = sorted((s.VirtualAddress, s.SizeOfRawData, s.PointerToRawData) for s in pe.sections
                      if s.SizeOfRawData and not s.Characteristics & 0x02000000)
    if any(pointer % 512 for _, _, pointer in sections):
        raise ValueError(f'{name}: unaligned section file offset')
    starts = [start for start, _, _ in sections]
    output = bytearray(raw)
    # layout has parsed the directory and admitted only ABSOLUTE and DIR64.
    for block in getattr(pe, 'DIRECTORY_ENTRY_BASERELOC', ()):
        for reloc in block.entries:
            if reloc.type == 0:
                continue
            i = bisect_right(starts, reloc.rva) - 1
            if i < 0 or reloc.rva + 8 > starts[i] + sections[i][1]:
                raise ValueError(f'{name}: DIR64 fixup at RVA {reloc.rva:#x} is not backed by mapped file data')
            at = sections[i][2] + reloc.rva - starts[i]
            value, = struct.unpack_from('<Q', output, at)
            struct.pack_into('<Q', output, at, (value + delta) & 0xffffffffffffffff)
    struct.pack_into('<Q', output, opt.get_field_absolute_offset('ImageBase'), base)
    struct.pack_into('<I', output, opt.get_field_absolute_offset('CheckSum'), 0)
    return bytes(output)


def _mapped(pages, base, image, rva, size, kinds):
    return (0 <= rva and 0 < size <= len(image) - rva
            and all(_page_kind(pages, base + at) in kinds for at in range(rva & -PAGE, rva + size, PAGE)))


def _check_unwind(pe, name, image, base, pages):
    """Validate the function table NT unwinds with and return its length."""
    rva, size = _directory(pe, 'EXCEPTION')
    if not rva and not size:
        return 0
    if rva % 4 or size % 12 or not _mapped(pages, base, image, rva, size, (1,)):
        raise ValueError(f'{name}: invalid .pdata at RVA {rva:#x}, size {size:#x}')
    last = 0
    for begin, end, unwind in struct.iter_unpack('<III', memoryview(image)[rva:rva + size]):
        if begin < last or not _mapped(pages, base, image, begin, end - begin, (2,)):
            raise ValueError(f'{name}: invalid or unsorted .pdata function {begin:#x}-{end:#x}')
        last = end
        if unwind & 1:  # Indirect: another RUNTIME_FUNCTION.
            valid = _mapped(pages, base, image, unwind - 1, 12, (1,))
        else:
            valid = unwind % 4 == 0 and _mapped(pages, base, image, unwind, 4, (1, 2))
            if valid:
                flags = image[unwind] >> 3
                tail = unwind + 4 + 2 * ((image[unwind + 2] + 1) & ~1)
                extra = 12 if flags & 4 else 4 if flags & 3 else 0
                valid = (image[unwind] & 7 in (1, 2)
                         and _mapped(pages, base, image, unwind, tail + extra - unwind, (1, 2)))
                if valid and extra == 4:
                    handler, = struct.unpack_from('<I', image, tail)
                    valid = _mapped(pages, base, image, handler, 1, (2,))
        if not valid:
            raise ValueError(f'{name}: invalid unwind data {unwind:#x} for function {begin:#x}')
    return size // 12


def _check_tls(pe, name, image, base, pages):
    """Validate the relocated TLS directory. Return a summary for the inventory."""
    rva, size = _directory(pe, 'TLS')
    if not rva and not size:
        return 'none'
    if size < 40 or not _mapped(pages, base, image, rva, 40, (1, 3)):
        raise ValueError(f'{name}: invalid TLS directory at RVA {rva:#x}, size {size:#x}')
    start, end, index, callbacks, zero_fill, _ = struct.unpack_from('<4Q2I', image, rva)
    if zero_fill:  # _fold_tls_zero_fill must have moved it into the template.
        raise ValueError(f'{name}: the loader would ignore {zero_fill:#x} bytes of TLS zero fill')
    if start != end and not _mapped(pages, base, image, start - base, end - start, (1, 3)):
        raise ValueError(f'{name}: TLS template {start:#x}-{end:#x} is not mapped data')
    if not _mapped(pages, base, image, index - base, 4, (3,)):
        raise ValueError(f'{name}: TLS index {index:#x} is not mapped writable data')
    count = 0
    while callbacks:
        slot = callbacks - base + 8 * count
        if slot % 8 or not _mapped(pages, base, image, slot, 8, (1, 3)):
            raise ValueError(f'{name}: TLS callback array {callbacks:#x} is not mapped or terminated')
        callback, = struct.unpack_from('<Q', image, slot)
        if not callback:
            break
        if not _mapped(pages, base, image, callback - base, 1, (2,)):
            raise ValueError(f'{name}: TLS callback {callback:#x} is not mapped executable code')
        count += 1
    return f'{end - start:#x} bytes, {count} callbacks'


def _check_rebased(pe, name, rebased, image):
    """Require the rebased file to hold exactly the relocated image's bytes."""
    # _rebase_file admits only fixups inside these ranges, so the rest of the
    # image is untouched zero fill.
    ranges = [(0, 0, pe.OPTIONAL_HEADER.SizeOfHeaders)]
    ranges += [(s.VirtualAddress, s.PointerToRawData, s.SizeOfRawData) for s in pe.sections
               if s.SizeOfRawData and not s.Characteristics & 0x02000000]
    mapped, file = memoryview(image), memoryview(rebased)
    for rva, offset, size in ranges:
        if mapped[rva:rva + size] != file[offset:offset + size]:
            raise ValueError(f'{name}: rebased file and relocated image differ in the range at RVA {rva:#x}')


def _project_external(name, raw, record, pages, dll):
    """Map an external PE and return its file bytes, rebased to the mapped base."""
    base, size = record['base'], record['size']
    with pefile.PE(data=raw, fast_load=True) as pe:
        subsystem = _user_subsystem(name, pe)
        for kind in ('BOUND_IMPORT', 'COM_DESCRIPTOR'):
            if any(_directory(pe, kind)):
                raise ValueError(f'{name}: unsupported {kind} directory')
        # layout relocates the mapped image and _rebase_file relocates the file
        # independently. Compare them in place instead of mapping the file too.
        image = _layout_native(pe, name, record, pages, dll=dll, subsystem=subsystem,
                               importless=dll and not record['imports'])
        rebased = _rebase_file(pe, name, raw, base)
        if rebased is not raw:
            struct.pack_into('<I', image, pe.OPTIONAL_HEADER.get_field_absolute_offset('CheckSum'), 0)
            _check_rebased(pe, name, rebased, image)
        functions = _check_unwind(pe, name, image, base, pages)
        tls = _check_tls(pe, name, image, base, pages)

    entry = f"{base + record['entry_rva']:#x}" if record['entry_rva'] else 'none'
    providers = ', '.join(sorted({patch['provider'] for patch in record['imports']})) or 'none'
    delayed = ', '.join(sorted({patch['provider'] for patch in record['delay_imports']}))
    print(f"external {name}: {base:#x}-{base + size:#x} (linked at {record['preferred_base']:#x}, "
          f"{record['dir64_count']} DIR64), {subsystem[len('IMAGE_SUBSYSTEM_WINDOWS_'):]} "
          f"{'DLL' if dll else 'EXE'}, entry {entry}, {functions} unwind entries, TLS {tls}, "
          f"imports {providers}{f'; delay-loads {delayed}' if delayed else ''}")
    return rebased


def _plan_native(out, roots, artifacts, placements, limit, *, external=(), reserved=(), fixed_windows=()):
    plan = plan_closure(out, roots, artifacts, base=NTDLL_BASE, limit=limit,
                        placements=placements, eager_forwarders=False, reserved=reserved,
                        fixed_windows=fixed_windows)
    if plan['blockers']:
        importers = {}
        for name, record in plan['images'].items():
            for patch in record['imports']:
                if patch['target'] is None:
                    importers.setdefault(patch['blocker'], f"{name} needs {patch['provider']}!{patch['symbol']}")
        details = [f'{blocker} ({importers[i]})' if i in importers else str(blocker)
                   for i, blocker in enumerate(plan['blockers'])]
        raise ValueError(f"unresolved native image closure: {'; '.join(details)}")
    records = plan['images']
    if records.keys() != placements.keys() | set(external):
        raise ValueError(f'{roots[0]}: unexpected native image closure: {tuple(records)}')
    return records


FONTS = ('tahoma.ttf', 'tahomabd.ttf', 'Marlett.ttf')
APPLICATIONS = {
    'base/applications/games/winmine/winmine.exe': BASE + 0x2600000,
    'base/applications/calc/calc.exe': BASE + 0x2800000,
    'base/applications/clipbrd/clipbrd.exe': BASE + 0x2900000,
    'base/applications/notepad/notepad.exe': BASE + 0x2a00000,
    'base/applications/regedit/regedit.exe': BASE + 0x3f00000,
}
if os.getenv('NT_PUZZLES') == '1':
    APPLICATIONS['fifteen.exe'] = BASE + 0x3e00000
CAP_DLL = 'rbtcap.dll'
CAP_DLL_BASE = BASE + 0x3dc0000
CAPDLLS = os.getenv('NT_CAPDLLS') == '1'
if CAPDLLS:
    APPLICATIONS['captest.exe'] = BASE + 0x3d80000

# EDIT delay-loads Uniscribe when shaping nonempty text. Regedit needs the
# cyclic OLE/COM closure even with no COM classes installed.
DESKTOP_EXTRAS = {
    'dll/win32/usp10/usp10.dll': BASE + 0x2500000,
    'dll/win32/ole32/ole32.dll': BASE + 0x2740000,
    'dll/win32/comctl32/comctl32.dll': BASE + 0x2b00000,
    'win32ss/user/imm32/imm32.dll': BASE + 0x2d00000,
    'dll/win32/uxtheme/uxtheme.dll': BASE + 0x2e00000,
    'dll/win32/combase/combase.dll': BASE + 0x2e40000,
    'dll/win32/coml2/coml2.dll': BASE + 0x2e90000,
    'dll/win32/oleaut32/oleaut32.dll': BASE + 0x2f00000,
    'dll/win32/shell32/shell32.dll': BASE + 0x3000000,
    'dll/win32/shlwapi/shlwapi.dll': BASE + 0x3900000,
    'dll/win32/comdlg32/comdlg32.dll': BASE + 0x3a00000,
    'dll/win32/shcore/shcore.dll': BASE + 0x3b00000,
    'dll/win32/userenv/userenv.dll': BASE + 0x3c00000,
    'dll/win32/kernelbase/kernelbase_ros.dll': BASE + 0x3d00000,
}
if CAPDLLS:
    DESKTOP_EXTRAS[CAP_DLL] = CAP_DLL_BASE
# Without a desktop split these come from the desktop engine build and the other
# stock extras from cache/out. The split takes them all from client_out. CAP_DLL
# is RBT's own and always comes from the desktop engine build.
DESKTOP_BUILT = {'comdlg32.dll', 'shcore.dll'}


def _desktop_extras(out, desktop_out):
    """Return the source path and base of each extra desktop DLL."""
    cache = out.parent

    def tree(name):
        if name == CAP_DLL:
            return desktop_out
        return client_out(cache, desktop_out if name in DESKTOP_BUILT else out)

    return [(tree(Path(path).name) / path, base) for path, base in DESKTOP_EXTRAS.items()]


def desktop_providers(cache: Path) -> list[Path]:
    """Return the source paths of the client DLLs the desktop profile supplies."""
    out = cache / 'out'
    desktop_out = Path(os.getenv('RBT_ENGINE_CACHE', cache / 'engine-amd64')) / 'out'
    client = client_out(cache)
    return [*(client / artifact for artifact in (NTDLL, *GUI_ARTIFACTS)),
            client_out(cache, desktop_out) / KBDUS_ARTIFACT,
            *(source for source, _ in _desktop_extras(out, desktop_out))]


def _stage_cap_dll(source, target):
    """Stage the MinGW DLL byte for byte; its build already seals .idata."""
    copyfile(source, target)
    with pefile.PE(str(target), fast_load=True) as pe:
        # The planner treats an empty relocation directory as position
        # independent. Do not rely on that here: never move this image.
        base = pe.OPTIONAL_HEADER.ImageBase
        if base != CAP_DLL_BASE:
            raise ValueError(f'{CAP_DLL}: linked at {base:#x}, not {CAP_DLL_BASE:#x}')


def desktop_objcopy(cache: Path) -> Path:
    """Return the cache's PE objcopy, the only one that may strip a stock desktop DLL."""
    return cache / 'tools/usr/bin/x86_64-w64-mingw32-objcopy'


def _strip_desktop_extra(cache, source, target):
    """Strip a stock DLL with the cache's PE objcopy; a host one can make .idata writable."""
    subprocess.run([desktop_objcopy(cache), '--strip-debug', source, target], check=True)


# The side-by-side provider is the pinned comctl32.dll and its two manifests. An
# sxs argument is None, or the one setting that requested the provider:
# RBT_NT_SXS_PROBE=1 is for tests only, and admits sxs_probe.sh's own program and
# no other. RBT_NT_SXS_COMMON_CONTROLS=1 admits the one program of RBT_NT_APP.
SXS_PROBE, SXS_COMMON_CONTROLS = 'RBT_NT_SXS_PROBE', 'RBT_NT_SXS_COMMON_CONTROLS'
SXS_ID, SXS_LABEL, SXS_EXE = 'org.rbt.sxsprobe', 'SxS Probe', 'sxsprobe.exe'
SXS_IMAGE, SXS_IMAGE_RVA = 'comctl32.dll', 0x2b00000  # As in volume.c and volume.h.
SXS_ARTIFACT = 'dll/win32/comctl32/comctl32.dll'
SXS_IMAGE_SHA256 = '8588d3a512ca3c0d1dc8f534579d049378f0db2938221d17d8e47b867b16a37c'  # Before stripping.
SXS_SOURCE = 'src/dll/win32/comctl32'
SXS_MANIFESTS = (
    ('amd64_microsoft.windows.common-controls_6595b64144ccf1df_5.82.2600.2982_none_deadbeef.manifest', 2032,
     '638bf60f249078a99cf941c49ac35f59ecc5753ae858b21f6b89fed4d52f08a8'),
    ('amd64_microsoft.windows.common-controls_6595b64144ccf1df_6.0.2600.2982_none_deadbeef.manifest', 1611,
     '428118b8be5db36ed7d12c287e27312203fa648b952d08b8e4eff3dada9087be'),
)


def _check_sxs_split():
    """Require the desktop split's client images, without the capability DLL."""
    if (os.getenv('RBT_NT_DESKTOP_SPLIT') != '1' or CAPDLLS
            or os.getenv('NT_CAPDLLS', '') not in ('', '0')):
        raise ValueError('side-by-side provider: requires RBT_NT_DESKTOP_SPLIT=1 without NT_CAPDLLS')


def _check_sxs_selection(sxs, selections):
    """Require the selection that the requesting setting admits.

    For the probe that is sxs_probe.sh's package, without DLLs, data or any other
    option. Otherwise it is any one program that RBT_NT_APP selects.
    """
    from app import SYSTEM, External, package_manifest

    if sxs == SXS_COMMON_CONTROLS:
        _check_sxs_split()
        if len(selections) != 1 or selections[0].package:
            raise ValueError(f'{SXS_COMMON_CONTROLS}=1 allows only one program, selected by RBT_NT_APP')
        return
    if sxs != SXS_PROBE:
        raise ValueError(f'unknown side-by-side request: {sxs!r}')
    path = os.getenv('RBT_NT_PACKAGE')
    manifest = package_manifest(path) if path else None
    if (manifest is None
            or (manifest['id'], manifest['label'], manifest['exe'].name) != (SXS_ID, SXS_LABEL, SXS_EXE)
            or selections != (External((manifest['exe'],), (), '', SYSTEM, package=True, noninteractive=True),)):
        raise ValueError(f'RBT_NT_SXS_PROBE=1 allows only the noninteractive package {SXS_ID}, labeled '
                         f'{SXS_LABEL!r}, with {SXS_EXE} and no other setting')


def _build_sxs_probe(cache):
    """Build the trusted probe afresh and return its bytes."""
    script = Path(__file__).resolve().with_name('sxs_probe.sh')
    with TemporaryDirectory(prefix='.sxs-', dir=Path.cwd()) as directory:
        subprocess.run(['bash', script, cache, directory], check=True)
        return (Path(directory) / SXS_EXE).read_bytes()


def _read_pinned(path, digest, size=None):
    """Read a regular file once and return its bytes, which must be the pinned ones."""
    # Never block on a FIFO.
    with open(path, 'rb', opener=lambda name, flags: os.open(name, flags | os.O_NONBLOCK)) as file:
        if not stat.S_ISREG(os.fstat(file.fileno()).st_mode):
            raise ValueError(f'{path}: not a regular file')
        raw = file.read()
    if size not in (None, len(raw)) or hashlib.sha256(raw).hexdigest() != digest:
        raise ValueError(f'{path}: not the pinned file')
    return raw


def _resolve_sxs(root, relative):
    """Resolve an input's path (pinned by SHA-256 in _read_pinned)."""
    return Path(os.path.realpath(root / relative, strict=True))


def _sxs_source(cache, extras):
    """Return the DLL's path from _desktop_extras, where nothing else may have its name or image.

    The path is checked but not resolved, so that it still equals the one in extras.
    """
    client = client_out(cache)
    source = client / SXS_ARTIFACT
    placed = [(path, base) for path, base in extras
              if path.name.casefold() == SXS_IMAGE or base == BASE + SXS_IMAGE_RVA]
    supplied = [path for path in desktop_providers(cache) if path.name.casefold() == SXS_IMAGE]
    if placed != [(source, BASE + SXS_IMAGE_RVA)] or supplied != [source]:
        raise ValueError(f'side-by-side provider: {source} must be the only {SXS_IMAGE} and '
                         f'the only image at RVA {SXS_IMAGE_RVA:#x}')
    _resolve_sxs(client, SXS_ARTIFACT)
    return source


def _read_sxs_manifests(cache):
    """Read each pinned manifest once. Return their resolved paths, bytes and digests in order."""
    manifests = []
    for name, size, digest in SXS_MANIFESTS:
        path = _resolve_sxs(cache, f'{SXS_SOURCE}/{name}')
        manifests.append((path, _read_pinned(path, digest, size), digest))
    return manifests


def common_controls_profile(cache: Path) -> dict:
    """Check the inputs of RBT_NT_SXS_COMMON_CONTROLS=1 in the cache and describe them.

    This is for a check before a launch. It needs RBT_NT_DESKTOP_SPLIT=1 but no
    selected program, and it grants nothing: the packer checks everything again.
    Any missing or different input raises OSError or ValueError.
    """
    _check_sxs_split()
    # Without NT_CAPDLLS the split takes no DLL from the engine's own output.
    source = _sxs_source(cache, _desktop_extras(cache / 'out', client_out(cache).with_name('out')))
    image = Path(os.path.realpath(source, strict=True))
    _read_pinned(image, SXS_IMAGE_SHA256)
    # The fourth part of a manifest's name is its assembly version.
    assemblies = {path.name.split('_')[3]: {'manifest': str(path), 'sha256': digest}
                  for path, _, digest in _read_sxs_manifests(cache)}
    return {'image': str(image), 'sha256': SXS_IMAGE_SHA256, 'rva': SXS_IMAGE_RVA, 'assemblies': assemblies}


def _stage_sxs_image(cache, source, stage):
    """Strip a private copy of the pinned DLL, so that no later change to source matters."""
    snapshot = stage / f'{SXS_IMAGE}.pinned'
    snapshot.write_bytes(_read_pinned(source, SXS_IMAGE_SHA256))
    _strip_desktop_extra(cache, snapshot, stage / SXS_IMAGE)


def _find_sxs_image(media, pages):
    """Return comctl32.dll's index in the directory and the end of the last boot file."""
    bootmedia.file_count(media)
    found, end = [], ENGINE_FILES
    for i, record in enumerate(bootmedia.RECORD.iter_unpack(memoryview(media)[bootmedia.HEADER.size:])):
        offset, size, rva, reserved, encoded = record
        # _pack_raw_file puts each file on the page after the last one.
        if reserved or offset != end or not 0 < size <= ENGINE_FILES_END - offset:
            raise ValueError(f'side-by-side provider: invalid boot file record {i}')
        end = (offset + size + PAGE - 1) & -PAGE
        name = encoded.decode('utf-16le', 'replace').partition('\0')[0]
        if name.casefold() == SXS_IMAGE or rva == SXS_IMAGE_RVA:
            found.append((i, record))
    if len(found) != 1:
        raise ValueError(f'side-by-side provider: need one {SXS_IMAGE} record, not {len(found)}')
    (index, (offset, size, rva, _, encoded)), = found
    if rva != SXS_IMAGE_RVA or encoded != SXS_IMAGE.encode('utf-16le').ljust(96, b'\0'):
        raise ValueError(f'side-by-side provider: the {SXS_IMAGE} record has another name or image')

    chunks = [pages.get(at, (0, b'')) for at in range(offset, offset + size, PAGE)]
    kind, mapped = pages.get(rva, (0, b''))
    if kind != 1 or len(mapped) != PAGE or any(kind != 1 or len(data) != PAGE for kind, data in chunks):
        raise ValueError(f'side-by-side provider: {SXS_IMAGE} is not mapped read-only')
    # The image's headers are the file's, except for the base that _layout_native sets.
    header = bytearray(chunks[0][1])
    at, = struct.unpack_from('<I', header, 0x3c)
    if header[:2] != b'MZ' or at > PAGE - 88 or header[at:at + 4] != b'PE\0\0':
        raise ValueError(f'side-by-side provider: {SXS_IMAGE} is not a PE file')
    struct.pack_into('<Q', header, at + 48, BASE + rva)
    length, = struct.unpack_from('<I', header, at + 84)  # SizeOfHeaders.
    if not at + 88 <= length <= min(size, PAGE) or header[:length] != mapped[:length]:
        raise ValueError(f'side-by-side provider: the image at RVA {rva:#x} is not the boot file {SXS_IMAGE}')
    return index, end


def _map_sxs(media, pages, manifests):
    """Map (name, bytes) manifests after the boot files and return the RBT_SXS_MEDIA."""
    index, offset = _find_sxs_image(media, pages)
    extents = []
    for name, raw in manifests:
        start = offset
        _, offset = _pack_raw_file(pages, name, raw, start, 0)  # The name does not fit in a record.
        extents.append((start, len(raw)))
    return bootmedia.sxs_descriptor(index, extents)


def pack_sxs(cache, media, pages):
    """Add the pinned manifests to a volume that pack_native packed with sxs."""
    return _map_sxs(media, pages, [(path.name, raw) for path, raw, _ in _read_sxs_manifests(cache)])


def _check_independent(external, records):
    """Require that no external program links to another."""
    for name in external:
        record = records[name]
        for patch in (*record['imports'], *record['delay_imports']):
            for provider in (patch['provider'], (patch.get('target') or {}).get('module')):
                if provider in external:
                    raise ValueError(f'{name}: imports from the external program {provider}')


def _stage_gui(out, stage, session_image, desktop_out, sources, reserved=(), sxs=None):
    """Return the system DLL names, external names in source order and image records.

    With sxs, comctl32.dll must be the pinned one. _check_sxs_selection must have
    admitted the sources.
    """
    # Stage the same NTDLL that pack.py's bind_client maps. out is CACHE/out.
    cache = out.parent
    client = client_out(cache)
    # Only the probe has expected bytes. An ordinary program is the caller's own.
    trusted = _build_sxs_probe(cache) if sxs == SXS_PROBE else None
    for source in (ntdll_path(cache), client / CSRSS):
        copyfile(source, stage / source.name)

    files = []
    placements = {'ntdll.dll': NTDLL_BASE, 'csrss.exe': CSRSS_BASE,
                  'csrsrv.dll': CSRSRV_BASE, 'basesrv.dll': BASESRV_BASE}
    if session_image is not None:
        copyfile(session_image, stage / 'smss.exe')
        placements.update({'smss.exe': SMSS_BASE, 'csrss.exe': SESSION_CSRSS_BASE})
    base = GUI_DLL_BASE
    for artifact in GUI_ARTIFACTS:
        name = Path(artifact).name
        files.append(name)
        stripped = stage / name
        subprocess.run(['llvm-objcopy', '--strip-debug', client / artifact, stripped], check=True)
        if name in placements:
            continue
        with pefile.PE(str(stripped), fast_load=True) as pe:
            end = base + pe.OPTIONAL_HEADER.SizeOfImage
        if end > GUI_IMAGE_LIMIT:
            raise ValueError(f'{name}: GUI image at {base:#x} exceeds the image aperture')
        placements[name] = base
        base = (end + IMAGE_ALIGNMENT - 1) & -IMAGE_ALIGNMENT

    # BASESRV and WINSRV are loaded by name at runtime. Follow eager imports
    # through their used forwarders, but leave optional delay loads to Ldr.
    roots = ('csrss.exe', 'basesrv.dll', 'winsrv.dll')
    artifacts = ('ntdll.dll', 'csrss.exe', *files)
    if session_image is not None:
        roots = ('smss.exe', *roots)
        artifacts += ('smss.exe',)
    if desktop_out is not None:
        logon = stage / 'rbtlogon.exe'
        subprocess.run(['llvm-objcopy', '--strip-debug', desktop_out / logon.name, logon], check=True)
        placements[logon.name] = BASE + 0x2300000
        with pefile.PE(str(logon), fast_load=True) as pe:
            end = placements[logon.name] + pe.OPTIONAL_HEADER.SizeOfImage

        # USER32 loads the layout by name, not through the static import graph.
        # Stage the untouched upstream file for Win32k's separate raw read.
        copyfile(client_out(cache, desktop_out) / KBDUS_ARTIFACT, stage / KBDUS)
        placements[KBDUS] = max(base, KBDUS_BASE_MIN, (end + IMAGE_ALIGNMENT - 1) & -IMAGE_ALIGNMENT)
        roots += (logon.name, KBDUS)
        artifacts += (logon.name, KBDUS)
        files.append(KBDUS)
        extras = _desktop_extras(out, desktop_out)
        pinned = _sxs_source(cache, extras) if sxs is not None else None
        for source, address in extras:
            name = source.name
            if name == CAP_DLL:
                _stage_cap_dll(source, stage / name)
            elif source == pinned:
                _stage_sxs_image(cache, source, stage)
            else:
                _strip_desktop_extra(cache, source, stage / name)
            placements[name] = address
            files.append(name)
            roots += (name,)
            artifacts += (name,)
        for path, address in ({} if sources else APPLICATIONS).items():
            name = Path(path).name
            if name == 'fifteen.exe':
                # This is the independent MinGW linker's output, byte for byte.
                copyfile(desktop_out / path, stage / name)
            else:
                subprocess.run(['llvm-objcopy', '--strip-debug', desktop_out / path, stage / name], check=True)
            placements[name] = address
            roots += (name,)
            artifacts += (name,)
    if not sources:
        return files, (), _plan_native(stage, roots, artifacts, placements, GUI_IMAGE_LIMIT)

    # Every external file is a root: DLLs may only be loaded by name.
    external = _stage_external(sources, stage, placements, reserved, trusted)
    records = _plan_native(stage, (*roots, *external), (*artifacts, *external), placements, EXTERNAL_LIMIT,
                           external=external, reserved=_system_gaps(stage, placements),
                           fixed_windows=((FIXED_EXE_BASE, FIXED_EXE_LIMIT),))
    return files, external, records


def _fixed_file_count(session, desktop, applications=0, launches=0):
    """Count the boot volume files that _pack_gui writes besides the external ones."""
    count = len(GUI_ARTIFACTS) + len(NLS_INPUTS) + session  # A session adds csrss.exe.
    if desktop:
        # Two more are KBDUS and rbtlogon.exe.
        count += 2 + len(DESKTOP_EXTRAS) + applications + len(FONTS) + launches
    return count


def desktop_external_capacity() -> int:
    """Return how many files one external program may bring to the desktop.

    That is its EXE, private DLLs and data files together. Its launch record is
    already counted.
    """
    return MEDIA_FILE_MAX - _fixed_file_count(True, True, launches=1)


def _pack_gui(cache, out, pages, gui_entry, session_image, desktop_out, sxs=None):
    from app import LAUNCH_FILE, PEER_FILE, external_selections, launch_record
    from veneers import bind_services

    # Read the settings once, so the launch records describe these very files.
    # Only RBT_NT_DOMAIN_PROOF selects two programs, and then nothing else.
    selections = external_selections()
    if sxs is not None:
        _check_sxs_selection(sxs, selections)
    proof = len(selections) > 1
    if proof and (len(selections) != 2 or any(len(item.images) != 1 or item.data for item in selections)):
        raise ValueError('RBT_NT_DOMAIN_PROOF requires two programs without DLLs or data')
    sources = tuple(image for item in selections for image in item.images)
    data_files = tuple(file for item in selections for file in item.data)
    if sources and desktop_out is None:
        raise ValueError('external images require the desktop profile')
    applications = () if sources else tuple(Path(path).name for path in APPLICATIONS)
    # Check this before staging anything: the images can be large.
    count = (_fixed_file_count(session_image is not None, desktop_out is not None, len(applications),
                               len(selections)) + len(sources) + len(data_files))
    if count > MEDIA_FILE_MAX:
        raise ValueError(f'{count} boot volume files exceed the limit of {MEDIA_FILE_MAX}')
    with TemporaryDirectory(prefix='.native-', dir=Path.cwd()) as directory:
        stage = Path(directory)
        files, external, records = _stage_gui(out, stage, session_image, desktop_out, sources,
                                              (PEER_FILE,) if proof else (), sxs)
        if proof:
            _check_independent(external, records)
        _check_data(data_files, records)
        media = bytearray(struct.pack('<II', count, 0))
        offset = ENGINE_FILES
        for name in files:
            record = records[name]
            base = record['base']
            raw = (stage / name).read_bytes()
            with pefile.PE(data=raw, fast_load=True) as pe:
                if name == KBDUS:
                    _layout_keyboard(pe, record, pages, len(raw))
                else:
                    subsystem = ('IMAGE_SUBSYSTEM_NATIVE' if name == 'csrsrv.dll'
                                 else 'IMAGE_SUBSYSTEM_WINDOWS_CUI')
                    image = _layout_native(pe, name, record, pages, dll=True, subsystem=subsystem)
                    bind_services(cache, name, pe, image, base, gui_entry)
            entry, offset = _pack_raw_file(pages, name, raw, offset, base - BASE)
            media.extend(entry)

        for _, path, size in NLS_INPUTS:
            raw = (cache / path).read_bytes()
            if len(raw) != size:
                raise ValueError(f'invalid NLS grant: {path}')
            entry, offset = _pack_raw_file(pages, Path(path).name, raw, offset, 0)
            media.extend(entry)
        if session_image is not None:
            with pefile.PE(str(stage / 'smss.exe'), fast_load=True) as pe:
                _layout_native(pe, 'smss.exe', records['smss.exe'], pages, {'ntdll.dll'})

        name = 'csrss.exe'
        record = records[name]
        base = record['base']
        raw = (stage / name).read_bytes()
        if session_image is not None and record['preferred_base'] != base:
            # SEC_IMAGE derives TransferAddress from the file's ImageBase.
            # Rebase the offline file before publishing its read-only pages.
            with pefile.PE(data=raw, fast_load=True) as pe:
                pe.relocate_image(base)
                # Position-independent PEs may have no relocation directory.
                pe.OPTIONAL_HEADER.ImageBase = base
                raw = pe.write()
        with pefile.PE(data=raw, fast_load=True) as pe:
            _layout_native(pe, name, record, pages, {'ntdll.dll', 'csrsrv.dll'})
        if session_image is not None:
            entry, offset = _pack_raw_file(pages, name, raw, offset, base - BASE)
            media.extend(entry)
        if desktop_out is not None:
            for name in ('rbtlogon.exe', *applications):
                record = records[name]
                raw = (stage / name).read_bytes()
                if record['preferred_base'] != record['base']:
                    raise ValueError(f'{name}: Win32 entry must match the file grant')
                with pefile.PE(data=raw, fast_load=True) as pe:
                    _layout_native(pe, name, record, pages, subsystem='IMAGE_SUBSYSTEM_WINDOWS_GUI')
                entry, offset = _pack_raw_file(pages, name, raw, offset, record['base'] - BASE)
                media.extend(entry)
            # One program and then its DLLs, or a proof's two programs.
            for i, name in enumerate(external):
                record = records[name]
                raw = (stage / name).read_bytes()
                if i < len(selections) and selections[i].noninteractive:
                    _check_noninteractive(name, raw)
                    print(f'external {name}: noninteractive launch, without a console')
                raw = _project_external(name, raw, record, pages, dll=i >= len(selections))
                entry, offset = _pack_raw_file(pages, name, raw, offset, page_offset(record['base']))
                media.extend(entry)
            for font in FONTS:
                raw = (cache / 'src/media/fonts' / font).read_bytes()
                entry, offset = _pack_raw_file(pages, font, raw, offset, 0)
                media.extend(entry)
            # Without an image RVA the volume refuses execute access.
            for name, selected in zip((LAUNCH_FILE, PEER_FILE), selections):
                raw = launch_record(selected)
                entry, offset = _pack_raw_file(pages, name, raw, offset, 0)
                media.extend(entry)
                print(f'external launch record {name}: {len(raw)} bytes, read-only')
            for source in data_files:
                raw = _read_data(source, ENGINE_FILES_END - offset)
                entry, offset = _pack_raw_file(pages, source.name, raw, offset, 0)
                media.extend(entry)
                print(f'external data {source.name}: {len(raw)} bytes, read-only')

        # Only now are all members of the cyclic GUI closure mapped. Its
        # resolved eager exports may be data or reached through forwarders.
        for name, record in records.items():
            for patch in record['imports']:
                target = patch['target']
                if not _page_kind(pages, target['va']):
                    raise ValueError(f"{name}: unmapped export {target['module']}!{patch['symbol']}")
        bootmedia.file_count(media)  # The records must match the count made before staging.
        return bytes(media)


def _pack_probe(out, pages, probe):
    """Map the split executive's client in autochk's place, bound without Ldr."""
    # The closure takes artifacts from one tree. Stage copies of both inputs.
    with TemporaryDirectory(prefix='.native-', dir=probe.parent) as directory:
        stage = Path(directory)
        copyfile(out / NTDLL, stage / 'ntdll.dll')
        copyfile(probe, stage / 'autochk.exe')
        records = _plan_native(stage, ('autochk.exe',), ('autochk.exe', 'ntdll.dll'),
                               {'autochk.exe': AUTOCHK_BASE, 'ntdll.dll': NTDLL_BASE}, IMAGE_LIMIT)
        with pefile.PE(str(stage / 'autochk.exe'), fast_load=True) as pe:
            _layout_native(pe, 'autochk.exe', records['autochk.exe'], pages, {'ntdll.dll'}, bind=True)
    return struct.pack('<II', 0, 0)


def pack_native(cache, pages, csr=False, gui_entry=None, session_image=None, desktop_out=None, probe=None,
                sxs=None):
    """Pack native startup images and return the used RBT_MEDIA bytes.

    sxs is SXS_PROBE or SXS_COMMON_CONTROLS to use the side-by-side provider.
    The caller must then call pack_sxs.
    """
    if sxs is not None and (gui_entry is None or desktop_out is None):
        raise ValueError('the side-by-side provider requires the desktop profile')
    if session_image is not None:
        if not csr or gui_entry is None:
            raise ValueError('a session image requires the GUI CSR profile')
        if not session_image.is_absolute():
            raise ValueError('the session image must be an absolute path')
    if _page_kind(pages, NTDLL_BASE) != 1:
        raise ValueError('missing read-only NTDLL header page')

    out = cache / 'out'
    if probe is not None:
        if csr or gui_entry is not None:
            raise ValueError('the split probe requires the non-CSR profile')
        return _pack_probe(out, pages, probe)
    if gui_entry is not None:
        return _pack_gui(cache, out, pages, gui_entry, session_image, desktop_out, sxs)

    name, path, base = ('csrss.exe', CSRSS, CSRSS_BASE) if csr else ('autochk.exe', AUTOCHK, AUTOCHK_BASE)
    roots = (name,)
    artifacts = (path, NTDLL)
    placements = {name: base, 'ntdll.dll': NTDLL_BASE}
    providers = {'ntdll.dll'}
    files = ()
    if csr:
        # CSRSS imports CSRSRV; CSRSRV loads BASESRV through Ldr at runtime.
        roots += ('basesrv.dll',)
        artifacts += (CSRSRV, BASESRV)
        placements.update({'csrsrv.dll': CSRSRV_BASE, 'basesrv.dll': BASESRV_BASE})
        providers.add('csrsrv.dll')
        files = (
            ('csrsrv.dll', {'ntdll.dll'}, 'IMAGE_SUBSYSTEM_NATIVE'),
            ('basesrv.dll', providers, 'IMAGE_SUBSYSTEM_WINDOWS_CUI'),
        )
    records = _plan_native(out, roots, artifacts, placements, IMAGE_LIMIT)

    media = bytearray(struct.pack('<II', len(files), 0))
    offset = ENGINE_FILES
    for dll_name, dll_providers, subsystem in files:
        record = records[dll_name]
        # Use the same pinned bytes for the relocated view and the boot device.
        raw = (out / record['path']).read_bytes()
        entry, offset = _pack_raw_file(pages, dll_name, raw, offset, record['base'] - BASE)
        with pefile.PE(data=raw, fast_load=True) as pe:
            _layout_native(pe, dll_name, record, pages, dll_providers, dll=True, subsystem=subsystem)
        media.extend(entry)
    with pefile.PE(str(out / path), fast_load=True) as pe:
        _layout_native(pe, name, records[name], pages, providers, bind=not csr)
    return bytes(media)
