"""Adapt the freestanding x86-64 ELF component subset without a host linker."""

from struct import Struct
from typing import NamedTuple

_PAGE = 4096
_LIMIT = 0x10000
_R, _RX, _RW = 4, 5, 6
_PERMISSIONS = {_R: "r", _RX: "rx", _RW: "rw"}
_PT_LOAD, _PT_DYNAMIC, _PT_PHDR = 1, 2, 6
_PT_GNU_STACK, _PT_GNU_RELRO = 0x6474E551, 0x6474E552
_DT_PLTRELSZ, _DT_PLTGOT, _DT_HASH = 2, 3, 4
_DT_STRTAB, _DT_SYMTAB, _DT_RELA = 5, 6, 7
_DT_STRSZ, _DT_SYMENT, _DT_PLTREL, _DT_JMPREL = 10, 11, 20, 23
_DT_FLAGS, _DT_FLAGS_1 = 30, 0x6FFFFFFB
_REQUIRED_TAGS = frozenset({
    _DT_PLTRELSZ, _DT_PLTGOT, _DT_HASH, _DT_STRTAB, _DT_SYMTAB,
    _DT_STRSZ, _DT_SYMENT, _DT_PLTREL, _DT_JMPREL,
})
_ALLOWED_TAGS = _REQUIRED_TAGS | {_DT_FLAGS, _DT_FLAGS_1}
_R_X86_64_JUMP_SLOT = 7

_EHDR = Struct("<16sHHIQQQIHHHHHH")
_PHDR = Struct("<II6Q")
_DYN = Struct("<qQ")
_HASH = Struct("<II")
_SYM = Struct("<IBBHQQ")
_RELA = Struct("<QQq")
_ADDR = Struct("<Q")


class _Segment(NamedTuple):
    kind: int
    flags: int
    offset: int
    vaddr: int
    paddr: int
    filesz: int
    memsz: int
    align: int

    @property
    def page(self):
        return self.vaddr & -_PAGE

    @property
    def end(self):
        return self.vaddr + self.memsz


def _load_at(loads, addr, size, flags, *, file_backed=False):
    for load in loads:
        extent = load.filesz if file_backed else load.memsz
        if load.flags == flags and load.vaddr <= addr <= load.vaddr + extent - size:
            return load
    raise ValueError("ELF address range outside the required load segment")


def _check_backing(load, segment):
    relative = segment.vaddr - load.vaddr
    if segment.offset != load.offset + relative or relative + segment.filesz > load.filesz:
        raise ValueError("ELF program header does not match its load segment")


def _segments(data):
    if len(data) < _EHDR.size:
        raise ValueError("truncated ELF header")
    ident, kind, machine, version, _, phoff, _, flags, ehsize, phentsize, phnum, *_ = (
        _EHDR.unpack_from(data)
    )
    if (ident[:7] != b"\x7fELF\x02\x01\x01" or ident[7] not in (0, 3) or ident[8]
            or (kind, machine, version, flags) != (3, 62, 1, 0)
            or (ehsize, phentsize) != (_EHDR.size, _PHDR.size)):
        raise ValueError("expected little-endian x86-64 ELF ET_DYN")
    phend = phoff + phnum * _PHDR.size
    if not phnum or phoff < _EHDR.size or phend > min(len(data), _PAGE):
        raise ValueError("ELF program headers out of bounds")

    loads = []
    special = {}
    for offset in range(phoff, phend, _PHDR.size):
        segment = _Segment(*_PHDR.unpack_from(data, offset))
        if segment.filesz > segment.memsz or segment.offset > len(data) - segment.filesz:
            raise ValueError("ELF segment file range out of bounds")
        if segment.kind == _PT_LOAD:
            align = segment.align
            if (segment.flags not in _PERMISSIONS or not segment.memsz or segment.end > _LIMIT
                    or (segment.vaddr - segment.offset) % _PAGE
                    or (align > 1 and (align & (align - 1)
                                       or (segment.vaddr - segment.offset) % align))):
                raise ValueError("unsupported ELF load permissions, alignment, or range")
            loads.append(segment)
        elif segment.kind in (_PT_DYNAMIC, _PT_PHDR, _PT_GNU_STACK, _PT_GNU_RELRO):
            if segment.kind in special:
                raise ValueError("duplicate ELF program header")
            special[segment.kind] = segment
        else:
            raise ValueError(f"unsupported ELF program header {segment.kind:#x}")

    loads.sort(key=lambda segment: segment.vaddr)
    if (not loads or loads[0].flags != _R or loads[0].offset or loads[0].vaddr
            or not phend <= loads[0].filesz <= loads[0].memsz <= _PAGE):
        raise ValueError("expected an ELF metadata-only header page")
    if any(loads[i - 1].end > loads[i].page for i in range(1, len(loads))):
        raise ValueError("ELF load segments share a page")
    header = loads[0]
    phdr = special.get(_PT_PHDR)
    if phdr and (phdr.flags != _R or phdr.vaddr != phoff or phdr.offset != phoff
                 or phdr.memsz != phend - phoff or phdr.filesz != phdr.memsz):
        raise ValueError("inconsistent ELF program header descriptor")
    stack = special.get(_PT_GNU_STACK)
    if stack and (stack.flags != _RW or stack.memsz):
        raise ValueError("unsupported ELF stack permissions or range")

    dynamic = special.get(_PT_DYNAMIC)
    if (dynamic is None or dynamic.flags != _RW or dynamic.filesz != dynamic.memsz
            or not dynamic.filesz or dynamic.filesz % _DYN.size):
        raise ValueError("invalid ELF dynamic table descriptor")
    _check_backing(_load_at(loads, dynamic.vaddr, dynamic.memsz, _RW), dynamic)

    relro = special.get(_PT_GNU_RELRO)
    if relro:
        load = _load_at(loads, relro.vaddr, relro.memsz, _RW)
        if (relro.flags != _R or not relro.memsz or relro.end % _PAGE
                or (relro.vaddr != load.vaddr and relro.vaddr % _PAGE)):
            raise ValueError("unsupported ELF RELRO range")
        _check_backing(load, relro)
    return loads, dynamic, relro, [(0, _EHDR.size), (phoff, phend), (header.filesz, header.filesz)]


def _dynamic_tags(data, dynamic):
    tags = {}
    end = dynamic.offset + dynamic.filesz
    for offset in range(dynamic.offset, end, _DYN.size):
        tag, value = _DYN.unpack_from(data, offset)
        if tag == 0:
            if value or any(memoryview(data)[offset + _DYN.size:end]):
                raise ValueError("invalid ELF dynamic table terminator")
            break
        if tag not in _ALLOWED_TAGS or tag in tags:
            raise ValueError(f"unsupported or duplicate ELF dynamic tag {tag:#x}")
        tags[tag] = value
    else:
        raise ValueError("unterminated ELF dynamic table")
    if (not _REQUIRED_TAGS <= tags.keys() or tags[_DT_SYMENT] != _SYM.size
            or tags[_DT_PLTREL] != _DT_RELA or tags[_DT_PLTRELSZ] != _RELA.size
            or tags.get(_DT_FLAGS, 0) & ~8 or tags.get(_DT_FLAGS_1, 0) & ~1):
        raise ValueError("unsupported ELF dynamic table layout or flags")
    return tags


def _linkage(data, loads, tags, header_ranges):
    # The supported linker layout puts these build-time tables on page zero.
    header = loads[0]

    def table(addr, size):
        if not 0 < size <= header.filesz - addr:
            raise ValueError("ELF metadata range out of bounds")
        header_ranges.append((addr, addr + size))
        return addr

    hash_addr = tags[_DT_HASH]
    if hash_addr > header.filesz - _HASH.size:
        raise ValueError("ELF hash header out of bounds")
    buckets, count = _HASH.unpack_from(data, hash_addr)
    if not buckets or count < 3:
        raise ValueError("invalid ELF SysV hash dimensions")
    table(hash_addr, _HASH.size + 4 * (buckets + count))
    symbols = table(tags[_DT_SYMTAB], count * _SYM.size)
    strings = table(tags[_DT_STRTAB], tags[_DT_STRSZ])
    strings_end = strings + tags[_DT_STRSZ]
    reloc = table(tags[_DT_JMPREL], _RELA.size)

    view = memoryview(data)
    cursor = 0
    for start, end in sorted(header_ranges):
        if start < cursor or any(view[cursor:start]):
            raise ValueError("overlapping ELF metadata or other contents on the header page")
        cursor = end
    if data[strings] or any(view[symbols:symbols + _SYM.size]):
        raise ValueError("invalid ELF null string or symbol")

    entry = emit = None
    for index in range(1, count):
        offset = symbols + index * _SYM.size
        name_off, info, vis, section, value, size = _SYM.unpack_from(data, offset)
        start = strings + name_off
        end = data.find(b"\0", start, strings_end)
        if not name_off or end <= start:
            raise ValueError("invalid ELF symbol name")
        name = data[start:end]
        if section == 0:
            if (name != b"emit" or emit is not None or info not in (0x10, 0x12)
                    or vis or value or size):
                raise ValueError("expected only the ELF function import emit")
            emit = index
        elif name == b"run":
            if entry is not None or info != 0x12 or vis or not size or section >= 0xFF00:
                raise ValueError("expected an exported ELF function run")
            _load_at(loads, value, size, _RX, file_backed=True)
            entry = value
    if entry is None or emit is None:
        raise ValueError("ELF component requires a run export and an emit import")

    slot, info, addend = _RELA.unpack_from(data, reloc)
    got = tags[_DT_PLTGOT]
    # The x86-64 PLT reserves the first three GOT entries before its import slots.
    if (info >> 32 != emit or info & 0xFFFFFFFF != _R_X86_64_JUMP_SLOT or addend
            or got % _ADDR.size or slot != got + 3 * _ADDR.size):
        raise ValueError("expected one x86-64 JUMP_SLOT relocation for emit in the PLT GOT")
    _load_at(loads, got, 4 * _ADDR.size, _RW, file_backed=True)
    return entry, slot


def adapt(data: bytes, imports: dict) -> tuple[int, dict[int, tuple[str, bytes]]]:
    """Return the run RVA and initialized guest pages after binding emit."""
    binding = imports.get("emit")
    if len(imports) != 1 or type(binding) is not int or not 0 < binding < 1 << 64:
        raise ValueError("expected one explicit uint64 address binding for emit")

    loads, dynamic, relro, header_ranges = _segments(data)
    tags = _dynamic_tags(data, dynamic)
    entry, slot = _linkage(data, loads, tags, header_ranges)
    view = memoryview(data)
    pages = {}
    for load in loads:
        if load.vaddr == 0:
            continue
        for page in range(load.page, load.end, _PAGE):
            start = max(load.vaddr, page)
            size = max(0, min(load.vaddr + load.filesz, page + _PAGE) - start)
            offset = load.offset + start - load.vaddr
            prefix = start - page
            if page <= slot < page + _PAGE:
                contents = bytearray(prefix + size)
                contents[prefix:] = view[offset:offset + size]
                _ADDR.pack_into(contents, slot - page, binding)
                initialized = bytes(contents)
            elif size and prefix:
                initialized = b"".join((bytes(prefix), view[offset:offset + size]))
            else:
                initialized = data[offset:offset + size]
            flags = _R if relro and relro.page <= page < relro.end else load.flags
            pages[page] = (_PERMISSIONS[flags], initialized)
    return entry, pages
