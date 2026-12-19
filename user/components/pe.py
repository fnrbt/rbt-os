"""Adapt a fixed-base x86-64 PE32+ DLL with one port.dll!emit import."""

from struct import pack, unpack_from
from typing import NamedTuple

_PAGE = 0x1000
_LIMIT = 0x10000
_BASE = 0x8000000000
_IMPORT = ('port.dll', 'emit')
_PERMISSIONS = {0x40000000: 'r', 0x60000000: 'rx', 0xC0000000: 'rw'}


class _Section(NamedTuple):
    rva: int
    end: int  # Page-rounded end of the mapping.
    raw: int
    initialized: int
    perm: str


def _align_up(size, alignment):
    return (size + alignment - 1) & -alignment


def _backed(sections, rva, size):
    for section in sections:
        offset = rva - section.rva
        if 0 <= offset and offset + size <= section.initialized:
            return section.raw + offset, section.perm
    raise ValueError('PE RVA range is not backed by section data')


def _image(data):
    if len(data) < 64 or not data.startswith(b'MZ'):
        raise ValueError('invalid PE DOS header')
    pe, = unpack_from('<I', data, 0x3C)
    if pe < 64 or pe + 24 > len(data) or not data.startswith(b'PE\0\0', pe):
        raise ValueError('invalid PE signature')
    machine, count, _, symbols, nsymbols, opt_size, flags = unpack_from('<HHIIIHH', data, pe + 4)
    # Executable image, DLL, and base relocations stripped.
    if (machine != 0x8664 or (flags & 0x2003) != 0x2003 or symbols or nsymbols
            or not 1 <= count < _LIMIT // _PAGE):
        raise ValueError('expected a fixed x86-64 PE DLL')

    opt = pe + 24
    table = opt + opt_size
    table_end = table + count * 40
    if opt_size < 112 or table_end > len(data):
        raise ValueError('truncated PE headers')
    magic, = unpack_from('<H', data, opt)
    entry, _, base, align, file_align = unpack_from('<IIQII', data, opt + 16)
    if magic != 0x20B or entry or base != _BASE:
        raise ValueError('expected PE32+ at the fixed base with no DLL entry point')
    image_size, header_size = unpack_from('<II', data, opt + 56)
    if (align != _PAGE or not 0x200 <= file_align <= _PAGE or file_align & (file_align - 1)
            or not 0 < image_size <= _LIMIT or image_size % _PAGE
            or not table_end <= header_size <= len(data) or header_size % file_align):
        raise ValueError('invalid PE image or header bounds')

    ndirs, = unpack_from('<I', data, opt + 108)
    if not 13 <= ndirs <= 16 or opt_size != 112 + ndirs * 8:
        raise ValueError('invalid PE data directories')
    directories = {}
    for index in range(ndirs):
        rva, size = unpack_from('<II', data, opt + 112 + index * 8)
        if index in (0, 1, 12):  # Export directory, import directory, and IAT.
            if not rva or not size:
                raise ValueError('missing PE export or import metadata')
            directories[index] = rva, size
        elif rva or size:
            raise ValueError('unsupported PE data directory')

    sections = []
    raw_ranges = []
    header_end = _align_up(header_size, _PAGE)
    for offset in range(table, table_end, 40):
        size, rva, raw_size, raw, relocs, lines, nrelocs, nlines, attrs = unpack_from(
            '<IIIIIIHHI', data, offset + 8)
        end = _align_up(rva + size, _PAGE)
        if (not size or rva < header_end or rva % _PAGE or end > image_size
                or any(rva < s.end and s.rva < end for s in sections)):
            raise ValueError('invalid or overlapping PE section RVA range')
        perm = _PERMISSIONS.get(attrs & 0xE0000000)
        if perm is None or attrs & ~0xE00000E0 or relocs or lines or nrelocs or nlines:
            raise ValueError('unsupported PE section flags or metadata')
        if raw_size:
            raw_end = raw + raw_size
            if (raw < header_size or raw % file_align or raw_size % file_align
                    or raw_end > len(data) or raw_size > _align_up(size, file_align)
                    or any(raw < hi and lo < raw_end for lo, hi in raw_ranges)):
                raise ValueError('invalid or overlapping PE section file range')
            raw_ranges.append((raw, raw_end))
        elif raw:
            raise ValueError('invalid file offset for a zero-fill PE section')
        sections.append(_Section(rva, end, raw, min(size, raw_size), perm))

    spans = []
    for rva, size in directories.values():
        _, perm = _backed(sections, rva, size)
        if perm == 'rx' or any(rva < hi and lo < rva + size for lo, hi in spans):
            raise ValueError('executable or overlapping PE data directories')
        spans.append((rva, rva + size))
    return sections, directories


def _entry(data, sections, directory):
    export, size = directory
    start, _ = _backed(sections, export, size)
    if size < 40:
        raise ValueError('truncated PE export directory')
    nfunc, nname, funcs, names, ordinals = unpack_from('<IIIII', data, start + 20)

    def table_offset(rva, length):
        if rva < export + 40 or rva + length > export + size:
            raise ValueError('PE export table extends outside its directory')
        return start + rva - export

    if not 1 <= nname <= nfunc:
        raise ValueError('missing named PE exports')
    funcs = table_offset(funcs, nfunc * 4)
    names = table_offset(names, nname * 4)
    ordinals = table_offset(ordinals, nname * 2)
    last_nul = data.rfind(b'\0', start + 40, start + size)
    entry = None
    for index in range(nname):
        name, = unpack_from('<I', data, names + index * 4)
        ordinal, = unpack_from('<H', data, ordinals + index * 2)
        name = table_offset(name, 1)
        if name >= last_nul or data[name] == 0 or ordinal >= nfunc:
            raise ValueError('invalid PE export name or ordinal')
        if data.startswith(b'run\0', name, start + size):
            if entry is not None:
                raise ValueError('duplicate PE run export')
            entry, = unpack_from('<I', data, funcs + ordinal * 4)
    if entry is None or export <= entry < export + size:
        raise ValueError('expected a direct PE run export')
    if _backed(sections, entry, 1)[1] != 'rx':
        raise ValueError('PE run export is not executable')
    return entry


def _iat(data, sections, imports, iat):
    rva, size = imports
    desc, _ = _backed(sections, rva, size)
    if size != 40 or any(data[desc + 20:desc + 40]):
        raise ValueError('expected one PE import descriptor and its terminator')
    lookup, timestamp, forwarder, dll, slots = unpack_from('<IIIII', data, desc)
    if (timestamp or forwarder or lookup % 8 or slots % 8 or iat != (slots, 16)
            or (lookup < slots + 16 and slots < lookup + 16)):
        raise ValueError('unsupported PE import table layout')

    dll_offset, _ = _backed(sections, dll, len(b'port.dll\0'))
    if not data.startswith(b'port.dll\0', dll_offset):
        raise ValueError('unsupported PE import DLL')
    lookup_offset, _ = _backed(sections, lookup, 16)
    slots_offset, _ = _backed(sections, slots, 16)
    name, terminator = unpack_from('<QQ', data, lookup_offset)
    if terminator or unpack_from('<QQ', data, slots_offset) != (name, 0) or name & (1 << 63):
        raise ValueError('expected one unbound PE import by name')
    name_offset, _ = _backed(sections, name, 2 + len(b'emit\0'))  # Skip the hint.
    if not data.startswith(b'emit\0', name_offset + 2):
        raise ValueError('unsupported PE import symbol')
    return slots


def adapt(data: bytes, imports: dict) -> tuple[int, dict[int, tuple[str, bytes]]]:
    sections, directories = _image(data)
    entry = _entry(data, sections, directories[0])
    slot = _iat(data, sections, directories[1], directories[12])
    address = imports.get(_IMPORT)
    if type(address) is not int or not 0 < address < 1 << 64:
        raise ValueError('missing or invalid PE binding for port.dll!emit')

    pages = {}
    view = memoryview(data)
    for rva, end, raw, initialized, perm in sections:
        for page in range(rva, end, _PAGE):
            offset = page - rva
            start = raw + offset
            stop = raw + min(offset + _PAGE, initialized)
            if page <= slot < page + _PAGE:
                patch = start + slot - page
                contents = b''.join((view[start:patch], pack('<Q', address), view[patch + 8:stop]))
            else:
                contents = bytes(view[start:stop]) if start < stop else b''
            pages[page] = perm, contents
    return entry, pages
