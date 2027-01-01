"""Package explicitly supplied AMD64 modules. The native EXE imports remain unbound."""
from closure import PAGE, plan_closure, bind_iat, KERNEL32_ARTIFACTS
from pathlib import Path
import json
import struct
import pefile

BASE = 0x8000000000
DLL = BASE + 0x1000000
GRANT_LIMIT = 16
GRANT_MAX_BYTES = 0x1400000
GRANT_APERTURE_BYTES = 0x4000000
RAW_FILE_START = 0x3000000
RAW_FILE_LIMIT = 0x4000000
ENGINE_FILES = 0xc000000  # Beyond private VAD and session grants.
ENGINE_FILES_END = 0x10000000
ENGINE_IMAGE_START = 0x10200000  # Extended engine images, half-open; RBP7 only.
ENGINE_IMAGE_END = 0x3fc00000
FIXED_EXE_BASE = 0x140000000  # Fixed-base Win64 EXE window in PML4[0] PDPT[5].
FIXED_EXE_RVA = 0x3fc00000    # Pseudo-RVA in RBP7 tags (2 MiB, fits in 18-bit page IDs).
FIXED_EXE_END = 0x3fe00000
FIXED_EXE_LIMIT = FIXED_EXE_BASE + (FIXED_EXE_END - FIXED_EXE_RVA)
RBP7_MAX_PAGES = 131068  # Host decoder limit, even where one grant leaves room for 131069 tags.


def page_offset(address, origin=BASE):
    """Return the RBP page-map offset for virtual address `address`."""
    if origin == BASE and FIXED_EXE_BASE <= address < FIXED_EXE_LIMIT:
        return FIXED_EXE_RVA + (address - FIXED_EXE_BASE)
    return address - origin
MODULES = ('dll/ntdll/ntdll.dll', 'dll/win32/kernel32/kernel32.dll',
           'win32ss/win32k.sys', 'win32ss/user/user32/user32.dll',
           'win32ss/gdi/gdi32/gdi32.dll', 'win32ss/drivers/displays/framebuf/framebuf.dll',
           'subsystems/csr/csrss/csrss.exe', 'subsystems/csr/csrsrv/csrsrv.dll',
           'subsystems/win/basesrv/basesrv.dll', 'win32ss/user/winsrv/winsrv.dll')


def inventory():
    report = {}
    for path in MODULES:
        with pefile.PE('out/' + path) as pe:
            edges = {}
            for table in ('DIRECTORY_ENTRY_IMPORT', 'DIRECTORY_ENTRY_DELAY_IMPORT'):
                for entry in getattr(pe, table, ()):
                    key = entry.dll.decode().lower()
                    if table == 'DIRECTORY_ENTRY_DELAY_IMPORT':
                        key += ' (delay)'
                    edges[key] = [s.name.decode() if s.name else f'#{s.ordinal}' for s in entry.imports]
            report[path] = edges
            print(path, {k: len(v) for k, v in edges.items()})
    Path('imports.json').write_text(json.dumps(report, indent=2, sort_keys=True) + '\n')


def layout(pe, base, limit, pages, *, origin=BASE, keep_init=False):
    """Map one PE into a sparse origin-relative page map, without initializing it."""
    opt = pe.OPTIONAL_HEADER
    offset = page_offset(base, origin)
    if (pe.FILE_HEADER.Machine != 0x8664 or opt.Magic != 0x20b or
            opt.SectionAlignment != PAGE or offset < 0 or offset % PAGE or
            not 0 < opt.SizeOfHeaders <= len(pe.header) or
            not opt.SizeOfHeaders <= opt.SizeOfImage <= limit or opt.SizeOfImage % PAGE):
        raise ValueError('unsupported AMD64 image layout')
    delta = base - opt.ImageBase
    if delta and pe.FILE_HEADER.Characteristics & 1:
        raise ValueError('cannot move fixed image')

    last = (opt.SizeOfHeaders + PAGE - 1) & -PAGE
    spans = [(0, last, 1)]
    image = bytearray(opt.SizeOfImage)
    image[:opt.SizeOfHeaders] = memoryview(pe.header)[:opt.SizeOfHeaders]
    for section in pe.sections:
        start = section.VirtualAddress
        size = max(section.Misc_VirtualSize, section.SizeOfRawData)
        if not size:
            continue
        end = start + ((size + PAGE - 1) & -PAGE)
        if start % PAGE or start < last or end > len(image):
            raise ValueError('invalid section range')
        last = end
        flags = section.Characteristics
        if flags & 0x02000000 and not (keep_init and section.Name.startswith(b'INIT')):
            continue
        kind = (flags >> 29) & 1 | ((flags >> 31) & 1) << 1
        if kind == 3 or not flags & 0x40000000:
            raise ValueError('invalid access rights')
        if section.SizeOfRawData:
            data = section.get_data()
            if len(data) != section.SizeOfRawData:
                raise ValueError('truncated section data')
            image[start:start + len(data)] = data
        spans.append((start, end, kind + 1))

    if any(offset + at in pages for start, end, _ in spans for at in range(start, end, PAGE)):
        raise ValueError('overlapping image pages')
    if delta and opt.DATA_DIRECTORY[5].Size:
        if not hasattr(pe, 'DIRECTORY_ENTRY_BASERELOC'):
            pe.parse_data_directories(directories=[5])
        consumed = 0
        for block in getattr(pe, 'DIRECTORY_ENTRY_BASERELOC', ()):
            size = block.struct.SizeOfBlock
            if size != 8 + 2 * len(block.entries):
                raise ValueError('incomplete relocation block')
            consumed += size
            for reloc in block.entries:
                if reloc.type == 0:
                    continue
                if reloc.type != 10 or reloc.rva + 8 > len(image):
                    raise ValueError('unsupported relocation')
                value, = struct.unpack_from('<Q', image, reloc.rva)
                struct.pack_into('<Q', image, reloc.rva, (value + delta) & 0xffffffffffffffff)
        if consumed != opt.DATA_DIRECTORY[5].Size:
            raise ValueError('incomplete relocation directory')
    view = memoryview(image)
    for start, end, kind in spans:
        for at in range(start, end, PAGE):
            pages[offset + at] = (kind, view[at:at + PAGE])
    return image


# The native NLS services publish these exact per-instance read-only views.
NLS_INPUTS = (
    (0xe10000, 'out/media/nls/c_1252.nls', 66082),
    (0xe30000, 'out/media/nls/c_437.nls', 66594),
    (0xe50000, 'src/media/nls/l_intl.nls', 5654),
    (0xe60000, 'src/media/nls/locale.nls', 795254),
    (0x1a00000, 'src/media/nls/sortdefault.nls', 3396708),
    (0x1e00000, 'src/media/nls/normnfc.nls', 60706),
    (0x1e10000, 'out/media/nls/c_20127.nls', 66082),
)


def launch_inputs(cache, pages, thunk):
    shared = bytearray(PAGE)
    root = r'C:\ReactOS'.encode('utf-16le')
    shared[0x30:0x30 + len(root)] = root
    struct.pack_into('<II', shared, 0x26c, 5, 2)
    if 0xe00000 in pages or 0xe01000 in pages:
        raise ValueError('image overlaps shared launch inputs')
    pages[0xe00000] = (1, shared)
    pages[0xe01000] = (1, struct.pack('<Q', thunk).ljust(PAGE, bytes(1)))
    for offset, path, size in NLS_INPUTS:
        content = (cache / path).read_bytes()
        if len(content) != size:
            raise ValueError('NLS grant size does not match the pinned ABI')
        for i in range(0, len(content), PAGE):
            if offset + i in pages:
                raise ValueError(f'image overlaps {path}')
            pages[offset + i] = (1, content[i:i+PAGE].ljust(PAGE, bytes(1)))


def compose(exe, dll, *, desktop=False):
    if getattr(dll, 'DIRECTORY_ENTRY_IMPORT', None) or dll.OPTIONAL_HEADER.AddressOfEntryPoint:
        raise ValueError('NTDLL now requires initialization')
    pages = {}
    layout(dll, DLL, 0x400000, pages)
    layout(exe, BASE, 0x20000, pages)
    if not hasattr(exe, 'DIRECTORY_ENTRY_TLS'):
        raise ValueError('missing native EXE TLS directory')
    exports = {s.name: s.address for s in dll.DIRECTORY_ENTRY_EXPORT.symbols if s.name and not s.forwarder}
    for entry in exe.DIRECTORY_ENTRY_IMPORT:
        if entry.dll.lower() != b'ntdll.dll':
            raise ValueError('ungranted module')
        for symbol in entry.imports:
            rva = exports[symbol.name]
            if pages[DLL - BASE + (rva & -PAGE)][0] != 2:
                raise ValueError('non-code export')
            if pages[(symbol.address - BASE) & -PAGE][0] != 1:
                raise ValueError('IAT must start read-only')
    launch_inputs(Path.cwd(), pages, DLL + exports[b'LdrInitializeThunk'])
    entry = exe.OPTIONAL_HEADER.AddressOfEntryPoint
    if not desktop:
        emit('native.pages', pages, entry)
    plan = plan_closure(Path('out'), ['kernel32.dll'], KERNEL32_ARTIFACTS,
                        base=DLL, limit=BASE + 0x2000000,
                        placements={'ntdll.dll': DLL, 'ntdll_vista.dll': BASE + 0x1400000,
                                    'kernel32.dll': BASE + 0x1500000})
    startup = [DLL + exports[b'LdrInitializeThunk']]
    for name in ('ntdll_vista.dll', 'kernel32.dll'):
        record = plan['images'][name]
        startup.extend((record['base'], record['base'] + record['entry_rva']))
    link('out', plan, pages, skip='ntdll.dll')
    # Native server-process mode consumes BaseSrv's read-only launch data
    # directly. No host filesystem or object directory accompanies the names.
    table = 0xe02000
    data = bytearray(3 * PAGE)
    struct.pack_into('<Q', data, 8, BASE + table + PAGE)
    for slot, name in enumerate((r'C:\ReactOS', r'C:\ReactOS\System32', r'\BaseNamedObjects')):
        text = name.encode('utf-16le')
        at = 128 + 128 * slot
        data[at:at+len(text)] = text
        struct.pack_into('<HH4xQ', data, PAGE + 16 * slot, len(text), len(text)+2, BASE + table + at)
    struct.pack_into('<HHH', data, PAGE + 48, 5, 2, 3790)
    for at in range(0, len(data), PAGE):
        pages[table + at] = (1, memoryview(data)[at:at+PAGE])
    with pefile.PE('out/' + MODULES[1]) as kernel:
        exported = {s.name: s.address for s in kernel.DIRECTORY_ENTRY_EXPORT.symbols if not s.forwarder}
        startup.extend(startup[3] + exported[s] for s in (b'GetWindowsDirectoryW', b'GetSystemDirectoryW'))
    pages[0xe01000] = (1, struct.pack('<7Q', *startup).ljust(PAGE, bytes(1)))
    if desktop:
        return pages, entry
    emit('kernel32.pages', pages, entry)


def link(directory, plan, pages, skip=None, *, origin=BASE, keep_init=False, bind_delay=False):
    """Map and bind one instance's grants. The caller owns all runtime startup."""
    if plan['blockers']:
        raise ValueError(plan['blockers'])
    directory = Path(directory)
    images = {}
    for name, record in plan['images'].items():
        if name != skip:
            with pefile.PE(str(directory / record['path']), fast_load=True) as pe:
                images[name] = layout(pe, record['base'], record['size'], pages,
                                      origin=origin, keep_init=keep_init)
    for name, image in images.items():
        bind_iat(image, plan['images'][name], bind_delay=bind_delay)


def registration():
    directory = Path('registration')
    plan = plan_closure(directory, ['registration.exe'], ('registration.exe', 'registration.dll'),
                        base=BASE, limit=BASE + 0x2000000,
                        placements={'registration.exe': BASE, 'registration.dll': BASE + 0x1300000})
    pages = {0xe00000: (1, bytes(PAGE))}
    link(directory, plan, pages)
    emit('registration.pages', pages, plan['images']['registration.exe']['entry_rva'])


def emit(path, pages, entry, *, grants=(), engine=False):
    """Emit executable pages, optionally requesting packed private RW/RO data pairs."""
    grant_count = len(grants)
    if grant_count > GRANT_LIMIT:
        raise ValueError('too many private data grants')
    # RBP4 starts its tag stream after the u16 grant count and u16 page lengths.
    tag_start = 10 + 2 * grant_count if grant_count else 8
    count = len(pages) + 1
    bridge = Path('bridge.bin').read_bytes()
    # RBP6 uses tag kind zero for immutable file offsets beyond the
    # executable aperture, leaving all 14 bits for the relative page.
    if engine and not grants:
        raise ValueError('engine requires explicit grants')
    # RBP7 is RBP6 with aligned u32 tags holding whole byte offsets, used only
    # when an image page lies beyond what a 14-bit page number can name.
    wide = engine and any(ENGINE_IMAGE_START <= offset < FIXED_EXE_END for offset in pages)
    if wide:
        tag_start = (tag_start + 3) & ~3
    tag_format, tag_size = ('<I', 4) if wide else ('<H', 2)
    capacity = (128 if wide else 8 if engine else 2) * PAGE
    room = (capacity - tag_start) // tag_size
    if wide:
        room = min(room, RBP7_MAX_PAGES)
    if not 64 < len(bridge) <= PAGE or 0x20000 in pages or count > room:
        raise ValueError('invalid bridge or image too large')
    # The same page map can be emitted before and after binding Kernel32.
    records = sorted([*pages.items(), (0x20000, (2, bridge.ljust(PAGE, b'\0')))])
    extended = grant_count or count > (PAGE - 8) // 2
    header = bytearray(capacity if extended else PAGE)
    magic = b'RBP7' if wide else b'RBP6' if engine else b'RBP4' if grant_count else b'RBP3' if extended else b'RBP2'
    struct.pack_into('<4sI', header, 0, magic, entry)
    if grant_count:
        remaining = GRANT_APERTURE_BYTES
        struct.pack_into('<H', header, 8, grant_count)
        for i, size in enumerate(grants):
            if type(size) is not int or not 0 < size <= GRANT_MAX_BYTES or size % PAGE or size > remaining // 2:
                raise ValueError('invalid private data grant size')
            struct.pack_into('<H', header, 10 + 2 * i, size // PAGE)
            remaining -= 2 * size
        if not 0 <= entry < 0x20000 or pages.get(entry & -PAGE, (0,))[0] != 2:
            raise ValueError('invalid image entry')
    for i, (offset, (kind, data)) in enumerate(records):
        raw = engine and kind == 1 and ENGINE_FILES <= offset < ENGINE_FILES_END
        in_window = (raw or 0 <= offset <= 0x20000 or 0xe00000 <= offset < (0x4000000 if engine else 0x2000000) or
                     (wide and ENGINE_IMAGE_START <= offset < FIXED_EXE_END) or
                     (grant_count and kind == 1 and RAW_FILE_START <= offset < RAW_FILE_LIMIT))
        if offset % PAGE or not in_window or kind not in (1, 2, 3) or len(data) != PAGE:
            raise ValueError('invalid image page')
        if wide:
            tag = offset if raw else offset | kind
        else:
            tag = (offset - ENGINE_FILES) >> 10 if raw else (offset >> 10) | kind
        struct.pack_into(tag_format, header, tag_start + tag_size * i, tag)
    with open(path, 'wb') as output:
        output.write(header)
        for _, (_, data) in records:
            output.write(data)
    print(f'{path}: {len(records)} pages')


if __name__ == '__main__':
    inventory()
    registration()
    with pefile.PE('probe.exe') as exe, pefile.PE('out/' + MODULES[0]) as dll:
        compose(exe, dll)
