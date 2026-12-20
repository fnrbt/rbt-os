"""Pack the upstream native child against this executive's mapped NTDLL."""

import os
from pathlib import Path
from shutil import copyfile
import struct
import subprocess
from tempfile import TemporaryDirectory

import pefile

from closure import IMAGE_ALIGNMENT, bind_iat, plan_closure
from compose import BASE, ENGINE_FILES, ENGINE_FILES_END, NLS_INPUTS, PAGE, layout

AUTOCHK = 'base/system/autochk/autochk.exe'
CSRSS = 'subsystems/csr/csrss/csrss.exe'
CSRSRV = 'subsystems/csr/csrsrv/csrsrv.dll'
BASESRV = 'subsystems/win/basesrv/basesrv.dll'
NTDLL = 'dll/ntdll/ntdll.dll'
KBDUS = 'kbdus.dll'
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
    'dll/win32/ws2help/ws2help.dll',
)


def _page_kind(pages, address):
    return pages.get((address - BASE) & -PAGE, (0,))[0]


def _native_headers(pe, name, dll, subsystem):
    opt = pe.OPTIONAL_HEADER
    if (not (pe.is_dll() if dll else pe.is_exe())
            or opt.Subsystem != pefile.SUBSYSTEM_TYPE[subsystem]
            or not pe.sections or len(pe.sections) != pe.FILE_HEADER.NumberOfSections
            or pe.sections[-1].get_file_offset() + pe.sections[-1].sizeof() > opt.SizeOfHeaders):
        raise ValueError(f'{name}: invalid native PE headers')
    return opt


def _layout_native(pe, name, record, pages, providers=None, *, dll=False, bind=False,
                   subsystem='IMAGE_SUBSYSTEM_NATIVE'):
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
    image = layout(pe, base, record['size'], pages)
    if entry and _page_kind(pages, base + entry) != 2:
        raise ValueError(f'{name}: entry is not mapped executable code')

    iat = opt.DATA_DIRECTORY[pefile.DIRECTORY_ENTRY['IMAGE_DIRECTORY_ENTRY_IAT']]
    rva, size = iat.VirtualAddress, iat.Size
    end = rva + size
    data = pe.get_section_by_rva(rva)
    if (not rva or not size or rva % 8 or size % 8 or end > len(image)
            or data is None or end > data.VirtualAddress + data.SizeOfRawData):
        raise ValueError(f'{name}: invalid file-backed IAT at RVA {rva:#x}, size {size:#x}')
    # LdrpSnapIAT temporarily makes the whole extent RW, not just the slots.
    for page in range(rva & -PAGE, end, PAGE):
        kind = _page_kind(pages, base + page)
        if kind != 1:
            raise ValueError(f'{name}: IAT page {base + page:#x} is not read-only data (kind {kind})')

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


def _plan_native(out, roots, artifacts, placements, limit):
    plan = plan_closure(out, roots, artifacts, base=NTDLL_BASE, limit=limit,
                        placements=placements, eager_forwarders=False)
    if plan['blockers']:
        raise ValueError(f"unresolved native image closure: {plan['blockers']}")
    records = plan['images']
    if records.keys() != placements.keys():
        raise ValueError(f'{roots[0]}: unexpected native image closure: {tuple(records)}')
    return records


FONTS = ('tahoma.ttf', 'tahomabd.ttf', 'Marlett.ttf')
APPLICATIONS = {
    'base/applications/games/winmine/winmine.exe': BASE + 0x2600000,
    'base/applications/calc/calc.exe': BASE + 0x2800000,
    'base/applications/clipbrd/clipbrd.exe': BASE + 0x2900000,
    'base/applications/notepad/notepad.exe': BASE + 0x2a00000,
}
if os.getenv('NT_PUZZLES') == '1':
    APPLICATIONS['fifteen.exe'] = BASE + 0x3e00000


def _stage_gui(out, stage, session_image, desktop_out):
    for artifact in (NTDLL, CSRSS):
        copyfile(out / artifact, stage / Path(artifact).name)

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
        subprocess.run(['llvm-objcopy', '--strip-debug', out / artifact, stripped], check=True)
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
        copyfile(desktop_out / 'dll/keyboard' / KBDUS, stage / KBDUS)
        placements[KBDUS] = max(base, KBDUS_BASE_MIN, (end + IMAGE_ALIGNMENT - 1) & -IMAGE_ALIGNMENT)
        roots += (logon.name, KBDUS)
        artifacts += (logon.name, KBDUS)
        files.append(KBDUS)
        # EDIT delay-loads Uniscribe when shaping nonempty text.
        for path, rva in (('dll/win32/usp10/usp10.dll', 0x2500000),
                          ('dll/win32/comctl32/comctl32.dll', 0x2b00000),
                          ('win32ss/user/imm32/imm32.dll', 0x2d00000),
                          ('dll/win32/uxtheme/uxtheme.dll', 0x2e00000),
                          ('dll/win32/shell32/shell32.dll', 0x3000000),
                          ('dll/win32/shlwapi/shlwapi.dll', 0x3900000),
                          ('dll/win32/comdlg32/comdlg32.dll', 0x3a00000),
                          ('dll/win32/shcore/shcore.dll', 0x3b00000),
                          ('dll/win32/userenv/userenv.dll', 0x3c00000),
                          ('dll/win32/kernelbase/kernelbase_ros.dll', 0x3d00000)):
            name = Path(path).name
            source = desktop_out if name in ('comdlg32.dll', 'shcore.dll') else out
            subprocess.run(['objcopy', '--strip-debug', source / path, stage / name], check=True)
            placements[name] = BASE + rva
            files.append(name)
            roots += (name,)
            artifacts += (name,)
        for path, address in APPLICATIONS.items():
            name = Path(path).name
            if name == 'fifteen.exe':
                # This is the independent MinGW linker's output, byte for byte.
                copyfile(desktop_out / path, stage / name)
            else:
                subprocess.run(['llvm-objcopy', '--strip-debug', desktop_out / path, stage / name], check=True)
            placements[name] = address
            roots += (name,)
            artifacts += (name,)
    return files, _plan_native(stage, roots, artifacts, placements, GUI_IMAGE_LIMIT)


def _pack_gui(cache, out, pages, gui_entry, session_image, desktop_out):
    from veneers import bind_services

    with TemporaryDirectory(prefix='.native-', dir=Path.cwd()) as directory:
        stage = Path(directory)
        files, records = _stage_gui(out, stage, session_image, desktop_out)
        count = len(files) + len(NLS_INPUTS) + (session_image is not None)
        if desktop_out is not None:
            count += 1 + len(FONTS) + len(APPLICATIONS)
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
            for name in ('rbtlogon.exe', *(Path(path).name for path in APPLICATIONS)):
                record = records[name]
                raw = (stage / name).read_bytes()
                if record['preferred_base'] != record['base']:
                    raise ValueError(f'{name}: Win32 entry must match the file grant')
                with pefile.PE(data=raw, fast_load=True) as pe:
                    _layout_native(pe, name, record, pages, subsystem='IMAGE_SUBSYSTEM_WINDOWS_GUI')
                entry, offset = _pack_raw_file(pages, name, raw, offset, record['base'] - BASE)
                media.extend(entry)
            for font in FONTS:
                raw = (cache / 'src/media/fonts' / font).read_bytes()
                entry, offset = _pack_raw_file(pages, font, raw, offset, 0)
                media.extend(entry)

        # Only now are all members of the cyclic GUI closure mapped. Its
        # resolved eager exports may be data or reached through forwarders.
        for name, record in records.items():
            for patch in record['imports']:
                target = patch['target']
                if not _page_kind(pages, target['va']):
                    raise ValueError(f"{name}: unmapped export {target['module']}!{patch['symbol']}")
        return bytes(media)


def pack_native(cache, pages, csr=False, gui_entry=None, session_image=None, desktop_out=None):
    """Pack native startup images and return the used RBT_MEDIA bytes."""
    if session_image is not None:
        if not csr or gui_entry is None:
            raise ValueError('a session image requires the GUI CSR profile')
        if not session_image.is_absolute():
            raise ValueError('the session image must be an absolute path')
    if _page_kind(pages, NTDLL_BASE) != 1:
        raise ValueError('missing read-only NTDLL header page')

    out = cache / 'out'
    if gui_entry is not None:
        return _pack_gui(cache, out, pages, gui_entry, session_image, desktop_out)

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
